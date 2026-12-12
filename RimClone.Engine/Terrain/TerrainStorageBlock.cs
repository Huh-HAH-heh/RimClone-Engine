using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainStorageBlock
{
    private const int SampleCount =
        TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
    private const int MaskWordCount = SampleCount / 64;

    private readonly OverrideChannel<short>? _density;
    private readonly OverrideChannel<ushort>? _materials;
    private readonly OverrideChannel<ushort>? _flags;

    public long Revision { get; }
    public bool HasDensity => _density is not null;
    public bool HasMaterials => _materials is not null;
    public bool HasFlags => _flags is not null;
    public long DensityBytes => _density?.ByteCount ?? 0;
    public long MaterialBytes => _materials?.ByteCount ?? 0;
    public long FlagBytes => _flags?.ByteCount ?? 0;

    private TerrainStorageBlock(
        OverrideChannel<short>? density,
        OverrideChannel<ushort>? materials,
        OverrideChannel<ushort>? flags,
        long revision)
    {
        _density = density;
        _materials = materials;
        _flags = flags;
        Revision = revision;
    }

    public bool TryGetDensity(int index, out short value)
    {
        if (_density is not null)
            return _density.TryGetValue(index, out value);

        value = default;
        return false;
    }

    public bool TryGetMaterial(int index, out ushort value)
    {
        if (_materials is not null)
            return _materials.TryGetValue(index, out value);

        value = default;
        return false;
    }

    public bool TryGetFlags(int index, out ushort value)
    {
        if (_flags is not null)
            return _flags.TryGetValue(index, out value);

        value = default;
        return false;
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
            density.IsEmpty ? null : OverrideChannel<short>.FromDense(density),
            materials.IsEmpty ? null : OverrideChannel<ushort>.FromDense(materials),
            flags.IsEmpty ? null : OverrideChannel<ushort>.FromDense(flags),
            revision);
    }

    public static int GetLocalIndex(int x, int y, int z) =>
        (x & (TerrainGrid.StorageBlockSize - 1)) +
        (y & (TerrainGrid.StorageBlockSize - 1)) * TerrainGrid.StorageBlockSize +
        (z & (TerrainGrid.StorageBlockSize - 1)) * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;

    internal sealed class Builder
    {
        private OverrideChannel<short>? _density;
        private OverrideChannel<ushort>? _materials;
        private OverrideChannel<ushort>? _flags;

        private short[]? _densityValues;
        private ulong[]? _densityMask;
        private ushort[]? _materialValues;
        private ulong[]? _materialMask;
        private ushort[]? _flagValues;
        private ulong[]? _flagMask;

        public Builder(TerrainStorageBlock? source)
        {
            _density = source?._density;
            _materials = source?._materials;
            _flags = source?._flags;
        }

        public void SetDensity(int index, short value)
        {
            EnsureDensity();
            _densityValues![index] = value;
            _densityMask![index >> 6] |= 1UL << (index & 63);
        }

        public void SetMaterial(int index, ushort value)
        {
            EnsureMaterials();
            _materialValues![index] = value;
            _materialMask![index >> 6] |= 1UL << (index & 63);
        }

        public void SetFlags(int index, ushort value)
        {
            EnsureFlags();
            _flagValues![index] = value;
            _flagMask![index >> 6] |= 1UL << (index & 63);
        }

        public TerrainStorageBlock Build(long revision)
        {
            var result = new TerrainStorageBlock(
                _densityValues is null
                    ? _density
                    : OverrideChannel<short>.FromScratch(_densityValues, _densityMask!),
                _materialValues is null
                    ? _materials
                    : OverrideChannel<ushort>.FromScratch(_materialValues, _materialMask!),
                _flagValues is null
                    ? _flags
                    : OverrideChannel<ushort>.FromScratch(_flagValues, _flagMask!),
                revision);

            _densityValues = null;
            _densityMask = null;
            _materialValues = null;
            _materialMask = null;
            _flagValues = null;
            _flagMask = null;
            _density = null;
            _materials = null;
            _flags = null;
            return result;
        }

        private void EnsureDensity()
        {
            if (_densityValues is not null)
                return;

            _densityValues = new short[SampleCount];
            _densityMask = new ulong[MaskWordCount];
            _density?.CopyTo(_densityValues, _densityMask);
        }

        private void EnsureMaterials()
        {
            if (_materialValues is not null)
                return;

            _materialValues = new ushort[SampleCount];
            _materialMask = new ulong[MaskWordCount];
            _materials?.CopyTo(_materialValues, _materialMask);
        }

        private void EnsureFlags()
        {
            if (_flagValues is not null)
                return;

            _flagValues = new ushort[SampleCount];
            _flagMask = new ulong[MaskWordCount];
            _flags?.CopyTo(_flagValues, _flagMask);
        }
    }

    /// <summary>
    /// Hybrid immutable channel: sorted indices for tiny edits, a bitset plus
    /// rank table for larger sparse edits, and a dense array for full imports.
    /// Missing entries always fall through to the procedural source.
    /// </summary>
    private sealed class OverrideChannel<T> where T : unmanaged
    {
        private const int SparseLimit = 128;

        private readonly ushort[]? _indices;
        private readonly ulong[]? _presence;
        private readonly ushort[]? _prefix;
        private readonly T[] _values;
        private readonly T[]? _dense;

        public long ByteCount
        {
            get
            {
                if (_dense is not null)
                    return (long)_dense.Length * sizeof(T);

                if (_indices is not null)
                    return (long)_indices.Length * sizeof(ushort) +
                           (long)_values.Length * sizeof(T);

                return (long)(_presence?.Length ?? 0) * sizeof(ulong) +
                       (long)(_prefix?.Length ?? 0) * sizeof(ushort) +
                       (long)_values.Length * sizeof(T);
            }
        }

        private OverrideChannel(T[] dense)
        {
            _dense = dense;
            _values = [];
        }

        private OverrideChannel(ushort[] indices, T[] values)
        {
            _indices = indices;
            _values = values;
        }

        private OverrideChannel(ulong[] presence, ushort[] prefix, T[] values)
        {
            _presence = presence;
            _prefix = prefix;
            _values = values;
        }

        public bool TryGetValue(int index, out T value)
        {
            if (_dense is not null)
            {
                value = _dense[index];
                return true;
            }

            if (_indices is not null)
            {
                int found = Array.BinarySearch(_indices, (ushort)index);
                if (found >= 0)
                {
                    value = _values[found];
                    return true;
                }

                value = default;
                return false;
            }

            int wordIndex = index >> 6;
            ulong word = _presence![wordIndex];
            ulong bit = 1UL << (index & 63);
            if ((word & bit) == 0)
            {
                value = default;
                return false;
            }

            int rank = _prefix![wordIndex] +
                       BitOperations.PopCount(word & (bit - 1));
            value = _values[rank];
            return true;
        }

        public void CopyTo(T[] values, ulong[] presence)
        {
            if (_dense is not null)
            {
                Array.Copy(_dense, values, SampleCount);
                Array.Fill(presence, ulong.MaxValue);
                return;
            }

            if (_indices is not null)
            {
                for (int i = 0; i < _indices.Length; i++)
                {
                    int index = _indices[i];
                    values[index] = _values[i];
                    presence[index >> 6] |= 1UL << (index & 63);
                }

                return;
            }

            int valueIndex = 0;
            for (int wordIndex = 0; wordIndex < MaskWordCount; wordIndex++)
            {
                ulong bits = _presence![wordIndex];
                while (bits != 0)
                {
                    int bitIndex = BitOperations.TrailingZeroCount(bits);
                    values[wordIndex * 64 + bitIndex] = _values[valueIndex++];
                    bits &= bits - 1;
                }

                presence[wordIndex] = _presence[wordIndex];
            }
        }

        public static OverrideChannel<T> FromDense(ReadOnlySpan<T> values) =>
            new(values.ToArray());

        public static OverrideChannel<T>? FromScratch(T[] values, ulong[] presence)
        {
            int count = 0;
            for (int i = 0; i < presence.Length; i++)
                count += BitOperations.PopCount(presence[i]);

            if (count == 0)
                return null;

            if (count == SampleCount)
                return new OverrideChannel<T>(values);

            if (count <= SparseLimit)
            {
                var indices = new ushort[count];
                var packed = new T[count];
                int destination = 0;

                for (int wordIndex = 0; wordIndex < presence.Length; wordIndex++)
                {
                    ulong bits = presence[wordIndex];
                    while (bits != 0)
                    {
                        int bitIndex = BitOperations.TrailingZeroCount(bits);
                        int index = wordIndex * 64 + bitIndex;
                        indices[destination] = (ushort)index;
                        packed[destination] = values[index];
                        destination++;
                        bits &= bits - 1;
                    }
                }

                return new OverrideChannel<T>(indices, packed);
            }

            var storedPresence = (ulong[])presence.Clone();
            var prefix = new ushort[MaskWordCount + 1];
            var storedValues = new T[count];
            int running = 0;
            int packedIndex = 0;

            for (int wordIndex = 0; wordIndex < MaskWordCount; wordIndex++)
            {
                prefix[wordIndex] = (ushort)running;
                ulong bits = storedPresence[wordIndex];

                while (bits != 0)
                {
                    int bitIndex = BitOperations.TrailingZeroCount(bits);
                    storedValues[packedIndex++] = values[wordIndex * 64 + bitIndex];
                    bits &= bits - 1;
                }

                running += BitOperations.PopCount(storedPresence[wordIndex]);
            }

            prefix[MaskWordCount] = (ushort)running;
            return new OverrideChannel<T>(storedPresence, prefix, storedValues);
        }
    }
}
