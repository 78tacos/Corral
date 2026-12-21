using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Corral;
using Xunit;

namespace CorralTests;

public sealed class RegressionTests
{
    // =========================================================================
    // Issue #10: Bounded LRU IconCache
    // =========================================================================

    [Fact]
    public void IconCacheReplacesStaleEntryWhenTimestampChanges()
    {
        var cache = new IconCache<string>(capacity: 4);
        cache.Set(@"C:\Portal\photo.png", 48, ticks: 100, "v1");

        Assert.True(cache.TryGet(@"c:\portal\PHOTO.PNG", 48, ticks: 100, out var hit));
        Assert.Equal("v1", hit);
        Assert.Equal(1, cache.Count);

        // File modified: lookup with new ticks misses and evicts stale entry.
        Assert.False(cache.TryGet(@"C:\Portal\photo.png", 48, ticks: 200, out _));
        Assert.Equal(0, cache.Count);

        // Storing updated ticks keeps a single slot for (path, size).
        cache.Set(@"C:\Portal\photo.png", 48, ticks: 200, "v2");
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet(@"C:\Portal\photo.png", 48, ticks: 200, out var updated));
        Assert.Equal("v2", updated);

        // Direct Set with newer ticks also replaces in place without growing.
        cache.Set(@"c:\portal\photo.png", 48, ticks: 300, "v3");
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet(@"C:\Portal\photo.png", 48, ticks: 300, out var latest));
        Assert.Equal("v3", latest);
    }

    [Fact]
    public void IconCacheEvictsLeastRecentlyUsedWhenAtCapacity()
    {
        var cache = new IconCache<string>(capacity: 3);
        cache.Set("a.lnk", 48, 1, "A");
        cache.Set("b.lnk", 48, 1, "B");
        cache.Set("c.lnk", 48, 1, "C");
        Assert.Equal(3, cache.Count);

        // Touch "a.lnk" so "b.lnk" becomes the least recently used entry.
        Assert.True(cache.TryGet("a.lnk", 48, 1, out var a));
        Assert.Equal("A", a);

        cache.Set("d.lnk", 48, 1, "D");
        Assert.Equal(3, cache.Count);
        Assert.False(cache.TryGet("b.lnk", 48, 1, out _));
        Assert.True(cache.TryGet("a.lnk", 48, 1, out _));
        Assert.True(cache.TryGet("c.lnk", 48, 1, out _));
        Assert.True(cache.TryGet("d.lnk", 48, 1, out _));
    }

    [Fact]
    public void IconCacheSeparatesSizesAndSupportsRemove()
    {
        var cache = new IconCache<string>(capacity: 4);
        cache.Set("app.exe", 32, 10, "small");
        cache.Set("app.exe", 64, 10, "large");

        Assert.Equal(2, cache.Count);
        Assert.True(cache.TryGet("app.exe", 32, 10, out var small));
        Assert.Equal("small", small);
        Assert.True(cache.TryGet("app.exe", 64, 10, out var large));
        Assert.Equal("large", large);

        Assert.True(cache.Remove("APP.EXE", 32));
        Assert.Equal(1, cache.Count);
        Assert.False(cache.TryGet("app.exe", 32, 10, out _));
        Assert.True(cache.TryGet("app.exe", 64, 10, out _));
    }

    [Fact]
    public void IconCacheRejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IconCache<string>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IconCache<string>(-5));
    }

    // =========================================================================
    // Issue #11: Bare relative --config filename and Log.FilePath
    // =========================================================================

    [Fact]
    public void ConfigStoreNormalizesBareRelativeFilenameAndPersists()
    {
        string bareName = $"corral-bare-{Guid.NewGuid():N}.json";
        string fullPath = Path.GetFullPath(bareName);
        try
        {
            var store = new ConfigStore(bareName);

            Assert.Equal(fullPath, store.Path);
            Assert.False(string.IsNullOrEmpty(store.Directory));
            Assert.Equal(Path.GetDirectoryName(fullPath), store.Directory);

            var cfg = new AppConfig { Opacity = 73, Tint = "#1B4FB8" };
            store.Save(cfg);

            Assert.True(File.Exists(fullPath));
            var reloaded = store.Load();
            Assert.Equal(73, reloaded.Opacity);
            Assert.Equal("#1B4FB8", reloaded.Tint);
        }
        finally
        {
            try { if (File.Exists(fullPath)) File.Delete(fullPath); } catch (IOException) { }
            try { if (File.Exists(fullPath + ".tmp")) File.Delete(fullPath + ".tmp"); } catch (IOException) { }
        }
    }

    [Fact]
    public void LogWriteHandlesBareRelativeFilename()
    {
        string bareLog = $"corral-bare-{Guid.NewGuid():N}.log";
        string fullLog = Path.GetFullPath(bareLog);
        string? previous = Log.FilePath;
        try
        {
            Log.FilePath = bareLog;
            Log.Write("bare relative log entry");

            Assert.True(File.Exists(fullLog));
            Assert.Contains("bare relative log entry", File.ReadAllText(fullLog));
        }
        finally
        {
            Log.FilePath = previous;
            try { if (File.Exists(fullLog)) File.Delete(fullLog); } catch (IOException) { }
        }
    }

    // =========================================================================
    // Issue #12: AppConfig.Normalize sanitizes null Tint, Fences, and Items
    // =========================================================================

    [Fact]
    public void ConfigLoadSanitizesNullTintFencesAndItems()
    {
        string dir = Path.Combine(Path.GetTempPath(), "corral-norm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "config.json");
            var store = new ConfigStore(file);

            File.WriteAllText(file, """
                {
                  "Tint": null,
                  "Fences": null
                }
                """);
            var cfg = store.Load();
            Assert.Equal(AppConfig.DefaultTint, cfg.Tint);
            Assert.NotNull(cfg.Fences);
            Assert.Empty(cfg.Fences);

            File.WriteAllText(file, """
                {
                  "Tint": "   ",
                  "Fences": [
                    null,
                    { "Id": null, "Title": null, "Tint": " ", "Items": null },
                    { "Title": "Apps", "Items": [ "C:\\a.lnk", null ] }
                  ]
                }
                """);
            var cfg2 = store.Load();
            Assert.Equal(AppConfig.DefaultTint, cfg2.Tint);
            Assert.Equal(2, cfg2.Fences.Count);
            Assert.False(string.IsNullOrWhiteSpace(cfg2.Fences[0].Id));
            Assert.Equal("New Fence", cfg2.Fences[0].Title);
            Assert.Null(cfg2.Fences[0].Tint);
            Assert.NotNull(cfg2.Fences[0].Items);
            Assert.Empty(cfg2.Fences[0].Items);
            Assert.Single(cfg2.Fences[1].Items);
            Assert.Equal(@"C:\a.lnk", cfg2.Fences[1].Items[0]);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    // =========================================================================
    // Issue #13: UnauthorizedAccessException in LinkStore.SameContent
    // =========================================================================

    [Fact]
    public void LinkStoreHandlesUnreadableShortcutWithoutThrowing()
    {
        string work = Path.Combine(Path.GetTempPath(), "corral-acl-" + Guid.NewGuid().ToString("N"));
        string desktop = Path.Combine(work, "desktop");
        string root = Path.Combine(work, "Links");
        Directory.CreateDirectory(desktop);

        const string body = "[InternetShortcut]\r\nURL=https://example.com/\r\n";
        string readable = Path.Combine(desktop, "Readable.url");
        string unreadable = Path.Combine(desktop, "Denied.url");
        File.WriteAllText(readable, body);
        File.WriteAllText(unreadable, body);

        var store = new LinkStore(root);
        string storedCopy = store.Adopt(readable, Array.Empty<string>());

        Action? restorePermissions = null;
        try
        {
            restorePermissions = DenyReadAccess(unreadable);

            // Confirm the OS actually rejects reads with UnauthorizedAccessException on this environment.
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(unreadable));

            // Neither FindStoredCopy nor Adopt may throw UnauthorizedAccessException when the source is unreadable.
            Assert.Null(store.FindStoredCopy(unreadable, new[] { storedCopy }));
            Assert.Equal(unreadable, store.Adopt(unreadable, new[] { storedCopy }));
        }
        finally
        {
            restorePermissions?.Invoke();
        }

        // Also ensure an unreadable stored copy does not throw during FindStoredCopy.
        restorePermissions = null;
        try
        {
            restorePermissions = DenyReadAccess(storedCopy);
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(storedCopy));
            Assert.Null(store.FindStoredCopy(readable, new[] { storedCopy }));
        }
        finally
        {
            restorePermissions?.Invoke();
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static Action DenyReadAccess(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            var rule = new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.ReadData,
                AccessControlType.Deny);
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return () =>
            {
                if (OperatingSystem.IsWindows())
                {
                    var restore = info.GetAccessControl();
                    restore.RemoveAccessRule(rule);
                    info.SetAccessControl(restore);
                }
            };
        }

        UnixFileMode original = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        return () =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, original);
        };
    }

    [Fact]
    public void ConfigNormalizeClampsOpacityAndSanitizesIconSize()
    {
        var cfg = new AppConfig
        {
            Opacity = 250,
            Fences =
            {
                new FenceData { Title = "Zero", IconSize = 0 },
                new FenceData { Title = "Negative", IconSize = -32 },
                new FenceData { Title = "Huge", IconSize = 999 },
                new FenceData { Title = "Valid", IconSize = 64 },
            }
        };
        cfg.Normalize();
        Assert.Equal(100, cfg.Opacity);
        Assert.Equal(48, cfg.Fences[0].IconSize);
        Assert.Equal(48, cfg.Fences[1].IconSize);
        Assert.Equal(48, cfg.Fences[2].IconSize);
        Assert.Equal(64, cfg.Fences[3].IconSize);

        cfg.Opacity = -10;
        cfg.Normalize();
        Assert.Equal(0, cfg.Opacity);
    }

    [Fact]
    public void LinkStoreIsStoredHandlesTrailingSeparatorOnRoot()
    {
        string temp = Path.Combine(Path.GetTempPath(), "corral-sep-" + Guid.NewGuid().ToString("N"));
        string rootWithSep = temp + Path.DirectorySeparatorChar;
        var store = new LinkStore(rootWithSep);
        Assert.True(store.IsStored(Path.Combine(temp, "app.lnk")));
        Assert.False(store.IsStored(temp + "-other" + Path.DirectorySeparatorChar + "app.lnk"));
    }
}
