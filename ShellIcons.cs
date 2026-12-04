using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Corral;

/// <summary>Loads shell icons/thumbnails on a dedicated STA thread so slow paths never block the UI.</summary>
internal static class ShellIcons
{
    private sealed record Job(string Path, int Size, TaskCompletionSource<BitmapSource?> Result);

    private const int MaxCacheEntries = 512;

    private static readonly BlockingCollection<Job> Queue = new();
    // Bounded LRU keyed by (path, pixel size) storing (UTC last-write ticks, bitmap). A failed stat does not use this cache.
    private static readonly IconCache<BitmapSource> Cache = new(MaxCacheEntries);

    static ShellIcons()
    {
        var thread = new Thread(Worker) { IsBackground = true, Name = "ShellIcons" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static Task<BitmapSource?> GetIconAsync(string path, int size)
    {
        if (TryGetWriteTicks(path, out long ticks) &&
            Cache.TryGet(path, size, ticks, out var hit))
            return Task.FromResult<BitmapSource?>(hit);

        var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(new Job(path, size, tcs));
        return tcs.Task;
    }

    // False when the path cannot be stat'd, including the 1601-01-01 sentinel for a missing path.
    private static bool TryGetWriteTicks(string path, out long ticks)
    {
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(path);
            if (written == DateTime.FromFileTimeUtc(0))
            {
                ticks = 0;
                return false;
            }

            ticks = written.Ticks;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ticks = 0;
            return false;
        }
    }

    public static string GetDisplayName(string path)
    {
        string? name = Native.GetShellDisplayName(path);
        if (name != null) return name;
        string trimmed = path.TrimEnd('\\', '/');
        string file = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(file) ? trimmed : file;
    }

    private static void Worker()
    {
        foreach (var job in Queue.GetConsumingEnumerable())
        {
            BitmapSource? bmp = null;
            try
            {
                // Stat before the decode so a write during the load cannot be stored under the new time.
                bool canCache = TryGetWriteTicks(job.Path, out long ticks);
                if (canCache && Cache.TryGet(job.Path, job.Size, ticks, out var cached))
                {
                    bmp = cached;
                }
                else
                {
                    bmp = Load(job.Path, job.Size);
                    if (bmp != null && canCache)
                        Cache.Set(job.Path, job.Size, ticks, bmp);
                    else if (!canCache)
                        Cache.Remove(job.Path, job.Size);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Icon load failed for " + job.Path, ex);
            }
            job.Result.SetResult(bmp);
        }
    }

    // Only pictures and video get real thumbnails (like the desktop); everything else gets its icon.
    private static readonly HashSet<string> ThumbnailExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".ico",
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".pdf",
    };

    private static BitmapSource? Load(string path, int size)
    {
        Guid iid = typeof(Native.IShellItemImageFactory).GUID;
        if (Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) != 0)
            return null;

        IntPtr hbm = IntPtr.Zero;
        try
        {
            const int IconOnly = 0x4;
            int flags = ThumbnailExt.Contains(Path.GetExtension(path)) ? 0 : IconOnly;
            if (factory.GetImage(new Native.SIZE { cx = size, cy = size }, flags, out hbm) != 0 || hbm == IntPtr.Zero)
                return null;

            byte[]? pixels = Native.ReadBitmapPixels(hbm, out int w, out int h);
            if (pixels == null || w == 0 || h == 0) return null;

            // Some thumbnail handlers hand back 32bpp bitmaps with no alpha at all.
            bool anyAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0) { anyAlpha = true; break; }
            }
            if (!anyAlpha)
            {
                for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            }

            var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            source.Freeze();
            return source;
        }
        finally
        {
            if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
            System.Runtime.InteropServices.Marshal.ReleaseComObject(factory);
        }
    }
}
