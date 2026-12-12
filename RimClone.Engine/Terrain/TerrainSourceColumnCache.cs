using System.Collections.Concurrent;
using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal readonly struct TerrainSourceColumn
{
    public readonly float BaseHeight;
    public readonly float SurfaceNoise;
    public readonly float CliffEndDistance;
    public readonly float CliffFaceDistance;
    public readonly float CliffTop;
    public readonly bool HasCliff;

    public TerrainSourceColumn(
        float baseHeight,
        float surfaceNoise,
        float cliffEndDistance,
        float cliffFaceDistance,
        float cliffTop,
        bool hasCliff)
    {
        BaseHeight = baseHeight;
        SurfaceNoise = surfaceNoise;
        CliffEndDistance = cliffEndDistance;
        CliffFaceDistance = cliffFaceDistance;
        CliffTop = cliffTop;
        HasCliff = hasCliff;
    }
}

internal readonly record struct TerrainSourceCacheStatistics(
    int Pages,
    int Capacity,
    long Bytes,
    long Hits,
    long Misses,
    long Evictions);

/// <summary>
/// Bounded immutable cache of the procedural X/Z source columns.
/// The expensive landform noise is evaluated once per X/Z sample and reused
/// for every Y sample. Cached values are exact floats from the source formula.
/// </summary>
internal sealed class TerrainSourceColumnCache
{
    private const int PageShift = 3;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    private const int ColumnsPerPage = PageSize * PageSize;
    private const int ColumnPayloadBytes = 24;

    private readonly Vector3 _origin;
    private readonly float _widthMeters;
    private readonly float _depthMeters;
    private readonly int _capacity;

    private readonly ConcurrentDictionary<TerrainStorageCoord, TerrainSourceColumn[]> _pages = new();
    private readonly ConcurrentQueue<CacheEntry> _evictionOrder = new();

    private int _pageCount;
    private long _hits;
    private long _misses;
    private long _evictions;

    private readonly record struct CacheEntry(
        TerrainStorageCoord Key,
        TerrainSourceColumn[] Values);

    public TerrainSourceColumnCache(
        Vector3 origin,
        float widthMeters,
        float depthMeters,
        int capacity = 1_024)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));

        _origin = origin;
        _widthMeters = widthMeters;
        _depthMeters = depthMeters;
        _capacity = capacity;
    }

    public TerrainSourceColumn Get(int x, int z)
    {
        TerrainStorageCoord key = new(x >> PageShift, 0, z >> PageShift);
        int index = (x & PageMask) + (z & PageMask) * PageSize;

        if (_pages.TryGetValue(key, out TerrainSourceColumn[]? cached))
        {
            Interlocked.Increment(ref _hits);
            return cached[index];
        }

        Interlocked.Increment(ref _misses);
        TerrainSourceColumn[] created = BuildPage(key);

        if (!_pages.TryAdd(key, created))
        {
            if (_pages.TryGetValue(key, out cached))
            {
                Interlocked.Increment(ref _hits);
                return cached[index];
            }

            // A concurrent eviction may remove the winning page between
            // TryAdd and TryGetValue. The local page is still a valid result.
            return created[index];
        }

        _evictionOrder.Enqueue(new CacheEntry(key, created));
        Interlocked.Increment(ref _pageCount);
        Trim();
        return created[index];
    }

    public TerrainSourceCacheStatistics GetStatistics()
    {
        int pages = Math.Max(0, Volatile.Read(ref _pageCount));
        return new TerrainSourceCacheStatistics(
            pages,
            _capacity,
            (long)pages * ColumnsPerPage * ColumnPayloadBytes,
            Interlocked.Read(ref _hits),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _evictions));
    }

    private TerrainSourceColumn[] BuildPage(TerrainStorageCoord key)
    {
        var columns = new TerrainSourceColumn[ColumnsPerPage];
        int originX = key.X * PageSize;
        int originZ = key.Z * PageSize;
        float centerX = _widthMeters * 0.5f;
        float centerZ = _depthMeters * 0.5f;

        for (int z = 0; z < PageSize; z++)
        for (int x = 0; x < PageSize; x++)
        {
            int sampleX = originX + x;
            int sampleZ = originZ + z;

            // Keep the same world-position and origin subtraction order as
            // TerrainDensitySource.GetDensity to preserve float results.
            Vector3 p = _origin + new Vector3(sampleX, 0f, sampleZ) *
                TerrainGrid.SampleSpacingMeters;
            float localX = p.X - _origin.X;
            float localZ = p.Z - _origin.Z;

            float height = TerrainLandform.EvaluateBaseHeight(
                localX, localZ, _widthMeters, _depthMeters);
            float surfaceNoise = TerrainNoise.PerlinNoise(
                p.X * 0.8f, p.Z * 0.8f, 1207);

            float cliffX = localX - centerX;
            float cliffZ = localZ - centerZ;
            bool hasCliff = MathF.Abs(cliffX) < 62f && MathF.Abs(cliffZ) < 10f;

            float endDistance = 0f;
            float faceDistance = 0f;
            float wallTop = 0f;

            if (hasCliff)
            {
                float wallCenterZ = TerrainNoise.PerlinNoise(
                    cliffX * 0.027f, 0.31f, 1501) * 1.8f;
                endDistance = 58f - MathF.Abs(cliffX);
                faceDistance = 5.4f - MathF.Abs(cliffZ - wallCenterZ);
                wallTop = 91f + TerrainNoise.PerlinNoise(
                    cliffX * 0.025f, cliffZ * 0.06f, 1517) * 5f;
            }

            columns[x + z * PageSize] = new TerrainSourceColumn(
                height, surfaceNoise, endDistance, faceDistance, wallTop, hasCliff);
        }

        return columns;
    }

    private void Trim()
    {
        while (Volatile.Read(ref _pageCount) > _capacity &&
               _evictionOrder.TryDequeue(out CacheEntry oldest))
        {
            // Conditional removal prevents a stale queue entry from evicting
            // a newer page with the same key.
            var pair = new KeyValuePair<TerrainStorageCoord, TerrainSourceColumn[]>(
                oldest.Key, oldest.Values);

            if (((ICollection<KeyValuePair<TerrainStorageCoord, TerrainSourceColumn[]>>)_pages)
                .Remove(pair))
            {
                Interlocked.Decrement(ref _pageCount);
                Interlocked.Increment(ref _evictions);
            }
        }
    }
}
