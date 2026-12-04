using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Corral;

/// <summary>
/// Bounded, thread-safe LRU cache keyed by normalized file path and icon pixel size, storing the
/// file's last-write timestamp alongside the cached value so modified files replace stale entries
/// instead of accumulating unboundedly.
/// </summary>
internal sealed class IconCache<TValue> where TValue : class
{
    private readonly record struct CacheKey(string Path, int Size);
    private readonly record struct CacheEntry(CacheKey Key, long Ticks, TValue Value);

    private sealed class CacheKeyComparer : IEqualityComparer<CacheKey>
    {
        public static readonly CacheKeyComparer Instance = new();

        public bool Equals(CacheKey x, CacheKey y) =>
            x.Size == y.Size && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(CacheKey obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path), obj.Size);
    }

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lru = new();

    public IconCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, 0);
        _capacity = capacity;
        _map = new Dictionary<CacheKey, LinkedListNode<CacheEntry>>(CacheKeyComparer.Instance);
    }

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            lock (_gate) return _map.Count;
        }
    }

    public bool TryGet(string path, int size, long ticks, [NotNullWhen(true)] out TValue? value)
    {
        var key = new CacheKey(path, size);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (node.Value.Ticks == ticks)
                {
                    MoveToFront(node);
                    value = node.Value.Value;
                    return true;
                }

                // Timestamp changed: evict the stale entry immediately so it isn't retained.
                _lru.Remove(node);
                _map.Remove(key);
            }

            value = null;
            return false;
        }
    }

    public void Set(string path, int size, long ticks, TValue value)
    {
        var key = new CacheKey(path, size);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = new CacheEntry(existing.Value.Key, ticks, value);
                MoveToFront(existing);
                return;
            }

            while (_map.Count >= _capacity && _lru.Last is { } oldest)
            {
                _map.Remove(oldest.Value.Key);
                _lru.RemoveLast();
            }

            var node = _lru.AddFirst(new CacheEntry(key, ticks, value));
            _map[key] = node;
        }
    }

    public bool Remove(string path, int size)
    {
        var key = new CacheKey(path, size);
        lock (_gate)
        {
            if (!_map.Remove(key, out var node))
                return false;
            _lru.Remove(node);
            return true;
        }
    }

    private void MoveToFront(LinkedListNode<CacheEntry> node)
    {
        if (ReferenceEquals(_lru.First, node)) return;
        _lru.Remove(node);
        _lru.AddFirst(node);
    }
}
