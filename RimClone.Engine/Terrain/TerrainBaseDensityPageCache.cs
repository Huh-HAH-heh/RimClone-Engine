using System.Buffers;
using System.Collections.Concurrent;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Bounded cache of immutable 16³ pages. Values are computed lazily per sample
/// and published with CAS, so overlapping workers never wait on a page lock.
/// Page sample arrays are pooled; eviction retires a page only after its readers
/// release their leases.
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
    private long _sampleHits;
    private long _samplesComputed;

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

    public float GetDensity(
        TerrainStorageCoord coordinate,
        int localIndex,
        int x,
        int y,
        int z)
    {
        while (true)
        {
            if (_pages.TryGetValue(coordinate, out TerrainBaseDensityPage? cached) &&
                cached.TryAcquire())
            {
                Interlocked.Increment(ref _hits);
                try
                {
                    return cached.GetDensity(localIndex, x, y, z);
                }
                finally
                {
                    cached.Release();
                }
            }

            Interlocked.Increment(ref _misses);
            TerrainBaseDensityPage created = new(_world, this);
            if (!_pages.TryAdd(coordinate, created))
            {
                created.Retire();
                continue;
            }

            _evictionOrder.Enqueue(new CacheEntry(coordinate, created));
            Interlocked.Increment(ref _pageCount);

            if (!created.TryAcquire())
            {
                Trim();
                continue;
            }

            try
            {
                return created.GetDensity(localIndex, x, y, z);
            }
            finally
            {
                created.Release();
                Trim();
            }
        }
    }

    internal void RecordSampleHit() =>
        Interlocked.Increment(ref _sampleHits);

    internal void RecordSampleComputed() =>
        Interlocked.Increment(ref _samplesComputed);

    public TerrainBaseDensityCacheStatistics GetStatistics()
    {
        int pages = Math.Max(0, Volatile.Read(ref _pageCount));
        return new TerrainBaseDensityCacheStatistics(
            pages,
            _capacity,
            (long)pages * SampleCount * sizeof(int),
            Interlocked.Read(ref _hits),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _evictions),
            Interlocked.Read(ref _sampleHits),
            Interlocked.Read(ref _samplesComputed));
    }

    private void Trim()
    {
        while (Volatile.Read(ref _pageCount) > _capacity &&
               _evictionOrder.TryDequeue(out CacheEntry oldest))
        {
            var pair = new KeyValuePair<TerrainStorageCoord, TerrainBaseDensityPage>(
                oldest.Coordinate, oldest.Page);

            if (((ICollection<KeyValuePair<TerrainStorageCoord, TerrainBaseDensityPage>>)_pages)
                .Remove(pair))
            {
                Interlocked.Decrement(ref _pageCount);
                Interlocked.Increment(ref _evictions);
                oldest.Page.Retire();
            }
        }
    }
}

internal sealed class TerrainBaseDensityPage
{
    private const int Uninitialized = int.MinValue;
    private const int SampleCount =
        TerrainGrid.StorageBlockSize *
        TerrainGrid.StorageBlockSize *
        TerrainGrid.StorageBlockSize;

    private readonly int[] _densityBits;
    private readonly TerrainWorldData _world;
    private readonly TerrainBaseDensityPageCache _owner;

    private int _activeReaders;
    private int _retired;
    private int _bufferReturned;

    public TerrainBaseDensityPage(
        TerrainWorldData world,
        TerrainBaseDensityPageCache owner)
    {
        _world = world;
        _owner = owner;
        _densityBits = ArrayPool<int>.Shared.Rent(SampleCount);
        Array.Fill(_densityBits, Uninitialized, 0, SampleCount);
    }

    public bool TryAcquire()
    {
        Interlocked.Increment(ref _activeReaders);
        if (Volatile.Read(ref _retired) == 0)
            return true;

        Release();
        return false;
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _activeReaders) == 0 &&
            Volatile.Read(ref _retired) != 0)
            ReturnBuffer();
    }

    public void Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0 &&
            Volatile.Read(ref _activeReaders) == 0)
            ReturnBuffer();
    }

    private void ReturnBuffer()
    {
        if (Interlocked.Exchange(ref _bufferReturned, 1) == 0)
            ArrayPool<int>.Shared.Return(_densityBits, clearArray: false);
    }

    public float GetDensity(int localIndex, int x, int y, int z)
    {
        int cachedBits = Volatile.Read(ref _densityBits[localIndex]);
        if (cachedBits != Uninitialized)
        {
            _owner.RecordSampleHit();
            return BitConverter.Int32BitsToSingle(cachedBits);
        }

        float value = _world.GetBaseDensity(x, y, z);
        int valueBits = BitConverter.SingleToInt32Bits(value);
        int previousBits = Interlocked.CompareExchange(
            ref _densityBits[localIndex],
            valueBits,
            Uninitialized);

        if (previousBits == Uninitialized)
        {
            _owner.RecordSampleComputed();
            return value;
        }

        _owner.RecordSampleHit();
        return BitConverter.Int32BitsToSingle(previousBits);
    }
}

internal readonly record struct TerrainBaseDensityCacheStatistics(
    int Pages,
    int Capacity,
    long Bytes,
    long Hits,
    long Misses,
    long Evictions,
    long SampleHits,
    long SamplesComputed);
