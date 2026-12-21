using Brutal.Collections;
using System.Runtime.InteropServices;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainStorageBlock
{
    private const int SampleCount =
        TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;

    public NativeList<short>? Density { get; }
    public NativeList<ushort>? Materials { get; }
    public NativeList<ushort>? Flags { get; }
    public long Revision { get; }
    public ulong ContentHash { get; }
    public bool HasDensity => Density is not null;
    public bool HasMaterials => Materials is not null;
    public bool HasFlags => Flags is not null;
    public long DensityBytes => (long)(Density?.Count ?? 0) * sizeof(short);
    public long MaterialBytes => (long)(Materials?.Count ?? 0) * sizeof(ushort);
    public long FlagBytes => (long)(Flags?.Count ?? 0) * sizeof(ushort);

    internal TerrainStorageBlock(
        NativeList<short>? density,
        NativeList<ushort>? materials,
        NativeList<ushort>? flags,
        long revision)
    {
        Density = density;
        Materials = materials;
        Flags = flags;
        Revision = revision;
        ContentHash = CalculateContentHash(density, materials, flags);
    }

    private static ulong CalculateContentHash(
        NativeList<short>? density,
        NativeList<ushort>? materials,
        NativeList<ushort>? flags)
    {
        ulong hash = 14695981039346656037UL;
        hash = AppendHash(hash, density is null ? (byte)0 : (byte)1);
        if (density is not null)
            hash = AppendHash(hash, MemoryMarshal.AsBytes(density.AsSpan()));

        hash = AppendHash(hash, materials is null ? (byte)0 : (byte)1);
        if (materials is not null)
            hash = AppendHash(hash, MemoryMarshal.AsBytes(materials.AsSpan()));

        hash = AppendHash(hash, flags is null ? (byte)0 : (byte)1);
        if (flags is not null)
            hash = AppendHash(hash, MemoryMarshal.AsBytes(flags.AsSpan()));

        return hash;
    }

    private static ulong AppendHash(ulong hash, byte value)
    {
        hash ^= value;
        return hash * 1099511628211UL;
    }

    private static ulong AppendHash(ulong hash, ReadOnlySpan<byte> values)
    {
        foreach (byte value in values)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }

        return hash;
    }

    ~TerrainStorageBlock()
    {
        Density?.Dispose();
        Materials?.Dispose();
        Flags?.Dispose();
    }


    public static TerrainStorageBlock FromData(
        ReadOnlySpan<short> density,
        ReadOnlySpan<ushort> materials,
        ReadOnlySpan<ushort> flags,
        long revision)
    {
        if (!density.IsEmpty && density.Length != SampleCount)
            throw new ArgumentException("Density block must contain exactly 16³ samples.", nameof(density));
        if (!materials.IsEmpty && materials.Length != SampleCount)
            throw new ArgumentException("Material block must contain exactly 16³ samples.", nameof(materials));
        if (!flags.IsEmpty && flags.Length != SampleCount)
            throw new ArgumentException("Flags block must contain exactly 16³ samples.", nameof(flags));

        return new TerrainStorageBlock(
            density.IsEmpty ? null : new NativeList<short>(density),
            materials.IsEmpty ? null : new NativeList<ushort>(materials),
            flags.IsEmpty ? null : new NativeList<ushort>(flags),
            revision);
    }

    public static int GetLocalIndex(int x, int y, int z) =>
        (x & (TerrainGrid.StorageBlockSize - 1)) +
        (y & (TerrainGrid.StorageBlockSize - 1)) * TerrainGrid.StorageBlockSize +
        (z & (TerrainGrid.StorageBlockSize - 1)) * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;

    internal sealed class Builder
    {
        private readonly TerrainWorldData _world;
        private readonly TerrainStorageCoord _coordinate;
        private NativeList<short>? _density;
        private NativeList<ushort>? _materials;
        private NativeList<ushort>? _flags;

        public Builder(TerrainWorldData world, TerrainStorageCoord coordinate, TerrainStorageBlock? source)
        {
            _world = world;
            _coordinate = coordinate;

            if (source?.Density is not null)
                _density = new NativeList<short>(source.Density.AsSpan());
            if (source?.Materials is not null)
                _materials = new NativeList<ushort>(source.Materials.AsSpan());
            if (source?.Flags is not null)
                _flags = new NativeList<ushort>(source.Flags.AsSpan());
        }

        public void SetDensity(int index, short value) => EnsureDensity()[index] = value;
        public void SetMaterial(int index, ushort value) => EnsureMaterials()[index] = value;
        public void SetFlags(int index, ushort value) => EnsureFlags()[index] = value;

        public TerrainStorageBlock Build(long revision)
        {
            TerrainStorageBlock block = new(_density, _materials, _flags, revision);
            _density = null;
            _materials = null;
            _flags = null;
            return block;
        }

        private Span<short> EnsureDensity()
        {
            if (_density is null)
            {
                _density = new NativeList<short>(SampleCount);
                _density.Count = SampleCount;
                Span<short> values = _density.AsSpan();

                int originX = _coordinate.X * TerrainGrid.StorageBlockSize;
                int originY = _coordinate.Y * TerrainGrid.StorageBlockSize;
                int originZ = _coordinate.Z * TerrainGrid.StorageBlockSize;

                for (int z = 0; z < TerrainGrid.StorageBlockSize; z++)
                for (int y = 0; y < TerrainGrid.StorageBlockSize; y++)
                for (int x = 0; x < TerrainGrid.StorageBlockSize; x++)
                {
                    int index = x + y * TerrainGrid.StorageBlockSize +
                        z * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
                    values[index] = TerrainWorldData.QuantizeDensity(
                        _world.GetBaseDensity(originX + x, originY + y, originZ + z));
                }
            }

            return _density.AsSpan();
        }

        private Span<ushort> EnsureMaterials()
        {
            if (_materials is null)
            {
                _materials = new NativeList<ushort>(SampleCount);
                _materials.Count = SampleCount;
                Span<ushort> values = _materials.AsSpan();

                int originX = _coordinate.X * TerrainGrid.StorageBlockSize;
                int originY = _coordinate.Y * TerrainGrid.StorageBlockSize;
                int originZ = _coordinate.Z * TerrainGrid.StorageBlockSize;

                for (int z = 0; z < TerrainGrid.StorageBlockSize; z++)
                for (int y = 0; y < TerrainGrid.StorageBlockSize; y++)
                for (int x = 0; x < TerrainGrid.StorageBlockSize; x++)
                {
                    int index = x + y * TerrainGrid.StorageBlockSize +
                        z * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
                    values[index] = _world.GetMaterialId(originX + x, originY + y, originZ + z);
                }
            }

            return _materials.AsSpan();
        }

        private Span<ushort> EnsureFlags()
        {
            if (_flags is null)
            {
                _flags = new NativeList<ushort>(SampleCount);
                _flags.Count = SampleCount;
            }

            return _flags.AsSpan();
        }
    }
}
