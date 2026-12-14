using System.Collections.Concurrent;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Bounded cache of exact procedural base-density samples. Edited values stay
/// in TerrainStorageBlock and never enter this cache. Pages are immutable once
/// published; snapshots may safely retain a page after it is evicted.
/// </summary>
internal sealed class TerrainBaseDensityPageCache
{
    private const int PageSide = TerrainGrid.StorageBlockSize;
    private const int SampleCount = PageSide * PageSide * PageSide;

    private readonly TerrainWorldData _world;
    private readonly int _capacity;
    private readonly ConcurrentDictionary<TerrainStorageCoord, TerrainBaseDensityPage> _pages = new();
    private readonly ConcurrentQueue<CacheEntry> _evictionOrder = new();

    private int _pageCount;
    private long _hits;
    private long _misses;
    private long _evictions;

    private readonly record struct CacheEntry(
        TerrainStorageCoord Coordinate,
        TerrainBaseDensityPage Page);

    public TerrainBaseDensityPageCache(TerrainWorldData world, int capacity = 512)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));

        _world = world;
        _capacity = capacity;
    }

    public TerrainBaseDensityPage Get(TerrainStorageCoord coordinate)
    {
        if (_pages.TryGetValue(coordinate, out TerrainBaseDensityPage? cached))
        {
            Interlocked.Increment(ref _hits);
            return cached;
        }

        Interlocked.Increment(ref _misses);
        TerrainBaseDensityPage created = Build(coordinate);

        if (!_pages.TryAdd(coordinate, created))
        {
            if (_pages.TryGetValue(coordinate, out cached))
            {
                Interlocked.Increment(ref _hits);
                return cached;
            }

            // A concurrent eviction may remove the winner before this lookup.
            // The local immutable page is still valid for the current snapshot.
            return created;
        }

        _evictionOrder.Enqueue(new CacheEntry(coordinate, created));
        Interlocked.Increment(ref _pageCount);
        Trim();
        return created;
    }

    public TerrainBaseDensityCacheStatistics GetStatistics()
    {
        int pages = Math.Max(0, Volatile.Read(ref _pageCount));
        return new TerrainBaseDensityCacheStatistics(
            pages,
            _capacity,
            (long)pages * SampleCount * sizeof(float),
            Interlocked.Read(ref _hits),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _evictions));
    }

    private TerrainBaseDensityPage Build(TerrainStorageCoord coordinate)
    {
        var values = new float[SampleCount];
        int originX = coordinate.X * PageSide;
        int originY = coordinate.Y * PageSide;
        int originZ = coordinate.Z * PageSide;

        for (int z = 0; z < PageSide; z++)
        for (int y = 0; y < PageSide; y++)
        for (int x = 0; x < PageSide; x++)
        {
            int worldX = originX + x;
            int worldY = originY + y;
            int worldZ = originZ + z;
            int index = x + y * PageSide + z * PageSide * PageSide;
            values[index] = _world.GetBaseDensity(worldX, worldY, worldZ);
        }

        return new TerrainBaseDensityPage(values);
    }

    private void Trim()
    {
        while (Volatile.Read(ref _pageCount) > _capacity &&
               _evictionOrder.TryDequeue(out CacheEntry oldest))
        {
            // Conditional removal prevents stale queue entries from evicting
            // a newer page installed under the same coordinate.
            var pair = new KeyValuePair<TerrainStorageCoord, TerrainBaseDensityPage>(
                oldest.Coordinate, oldest.Page);

            if (((ICollection<KeyValuePair<TerrainStorageCoord, TerrainBaseDensityPage>>)_pages)
                .Remove(pair))
            {
                Interlocked.Decrement(ref _pageCount);
                Interlocked.Increment(ref _evictions);
            }
        }
    }
}

internal sealed class TerrainBaseDensityPage
{
    public float[] Values { get; }

    public TerrainBaseDensityPage(float[] values)
    {
        Values = values;
    }
}

internal readonly record struct TerrainBaseDensityCacheStatistics(
    int Pages,
    int Capacity,
    long Bytes,
    long Hits,
    long Misses,
    long Evictions);
