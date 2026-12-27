using UNotes.Core.Model;

namespace UNotes.Core.Camera;

public readonly record struct TileKey(int PageIndex, int TileX, int TileY, int LodBucket)
{
    public const int TileSizePx = 512;

    public RectD GetWorldRect()
    {
        double worldSpan = (double)TileSizePx / Math.Max(1, LodBucket);
        return new RectD(TileX * worldSpan, TileY * worldSpan, worldSpan, worldSpan);
    }

    public static IEnumerable<TileKey> EnumerateIntersectingTiles(int pageIndex, RectD worldRect, int lodBucket)
    {
        if (worldRect.IsEmpty) yield break;
        double worldSpan = (double)TileSizePx / Math.Max(1, lodBucket);
        int minTx = (int)Math.Floor(worldRect.MinX / worldSpan);
        int maxTx = (int)Math.Floor(worldRect.MaxX / worldSpan);
        int minTy = (int)Math.Floor(worldRect.MinY / worldSpan);
        int maxTy = (int)Math.Floor(worldRect.MaxY / worldSpan);

        for (int ty = minTy; ty <= maxTy; ty++)
        {
            for (int tx = minTx; tx <= maxTx; tx++)
            {
                yield return new TileKey(pageIndex, tx, ty, lodBucket);
            }
        }
    }

    public static void CollectIntersectingTiles(int pageIndex, RectD worldRect, int lodBucket, HashSet<TileKey> destination)
    {
        if (worldRect.IsEmpty) return;
        double worldSpan = (double)TileSizePx / Math.Max(1, lodBucket);
        int minTx = (int)Math.Floor(worldRect.MinX / worldSpan);
        int maxTx = (int)Math.Floor(worldRect.MaxX / worldSpan);
        int minTy = (int)Math.Floor(worldRect.MinY / worldSpan);
        int maxTy = (int)Math.Floor(worldRect.MaxY / worldSpan);

        for (int ty = minTy; ty <= maxTy; ty++)
        {
            for (int tx = minTx; tx <= maxTx; tx++)
            {
                destination.Add(new TileKey(pageIndex, tx, ty, lodBucket));
            }
        }
    }
}

/// <summary>
/// Bounded VRAM-budget LRU tile cache. Evicts least-recently-used tiles strictly whenever
/// total resident bytes would exceed <see cref="MaxBytes"/>.
/// </summary>
public sealed class LruTileCache<TValue> : IDisposable
{
    private sealed class Entry
    {
        public required TileKey Key { get; init; }
        public required TValue Value { get; set; }
        public required long SizeBytes { get; set; }
        public required LinkedListNode<TileKey> LruNode { get; init; }
    }

    private readonly Dictionary<TileKey, Entry> _map = new();
    private readonly LinkedList<TileKey> _lru = new();
    private readonly Action<TValue>? _onEvict;

    public long MaxBytes { get; }
    public long CurrentBytes { get; private set; }
    public int Count => _map.Count;
    public long EvictionCount { get; private set; }

    public LruTileCache(long maxBytes = 192L * 1024 * 1024, Action<TValue>? onEvict = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        MaxBytes = maxBytes;
        _onEvict = onEvict;
    }

    public bool TryGet(TileKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out var entry))
        {
            _lru.Remove(entry.LruNode);
            _lru.AddFirst(entry.LruNode);
            value = entry.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public bool TryPeek(TileKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out var entry))
        {
            value = entry.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public void Put(TileKey key, TValue value, long sizeBytes)
    {
        if (sizeBytes < 0) throw new ArgumentOutOfRangeException(nameof(sizeBytes));

        if (_map.TryGetValue(key, out var existing))
        {
            CurrentBytes -= existing.SizeBytes;
            if (!EqualityComparer<TValue>.Default.Equals(existing.Value, value))
            {
                _onEvict?.Invoke(existing.Value);
            }
            existing.Value = value;
            existing.SizeBytes = sizeBytes;
            CurrentBytes += sizeBytes;
            _lru.Remove(existing.LruNode);
            _lru.AddFirst(existing.LruNode);
        }
        else
        {
            var node = _lru.AddFirst(key);
            _map[key] = new Entry
            {
                Key = key,
                Value = value,
                SizeBytes = sizeBytes,
                LruNode = node
            };
            CurrentBytes += sizeBytes;
        }

        EvictIfNeeded();
    }

    public bool Invalidate(TileKey key)
    {
        if (_map.Remove(key, out var entry))
        {
            _lru.Remove(entry.LruNode);
            CurrentBytes -= entry.SizeBytes;
            _onEvict?.Invoke(entry.Value);
            return true;
        }
        return false;
    }

    public int InvalidateMany(IEnumerable<TileKey> keys)
    {
        int removed = 0;
        foreach (var k in keys)
        {
            if (Invalidate(k)) removed++;
        }
        return removed;
    }

    public int InvalidateMany(HashSet<TileKey> keys)
    {
        int removed = 0;
        foreach (var k in keys)
        {
            if (Invalidate(k)) removed++;
        }
        return removed;
    }

    public void Clear()
    {
        foreach (var entry in _map.Values)
        {
            _onEvict?.Invoke(entry.Value);
        }
        _map.Clear();
        _lru.Clear();
        CurrentBytes = 0;
    }

    private void EvictIfNeeded()
    {
        while (CurrentBytes > MaxBytes && _lru.Last is { } tail)
        {
            var key = tail.Value;
            _lru.RemoveLast();
            if (_map.Remove(key, out var entry))
            {
                CurrentBytes -= entry.SizeBytes;
                EvictionCount++;
                _onEvict?.Invoke(entry.Value);
            }
        }
    }

    public void Dispose() => Clear();
}
