using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainClipmapRegion(
    int TextureX,
    int TextureY,
    int TextureZ,
    int SizeX,
    int SizeY,
    int SizeZ,
    long WorldSampleX,
    long WorldSampleY,
    long WorldSampleZ)
{
    public long SampleCount => (long)SizeX * SizeY * SizeZ;
}

internal readonly record struct TerrainClipmapLevelUpdate(
    int SpacingMeters,
    long OriginSampleX,
    long OriginSampleY,
    long OriginSampleZ,
    int RingX,
    int RingY,
    int RingZ,
    int DeltaCellsX,
    int DeltaCellsY,
    int DeltaCellsZ,
    int RegionCount,
    long UpdatedSamples,
    bool FullRefresh);

internal readonly record struct TerrainClipmapUpdate(
    TerrainClipmapLevelUpdate Fine,
    TerrainClipmapLevelUpdate Coarse);

/// <summary>
/// CPU-side address planner for two nested 3D toroidal density clipmaps.
/// The input position is the orbit focus / terrain target, not the elevated camera eye.
/// This keeps the 3D window stable while orbiting and keeps its vertical range on the terrain.
/// It emits disjoint texture-space boxes and the world-space origin of each box.
/// Density evaluation and meshing are deliberately kept out of this class.
/// </summary>
internal sealed class TerrainClipmap3D
{
    public const int CellsPerAxis = 64;
    public const int SamplesPerAxis = CellsPerAxis + 1;
    public const int RegionCapacity = 64;
    public const int FineSpacingMeters = 1;
    public const int CoarseSpacingMeters = 2;

    private readonly Vector3 _worldOrigin;
    private LevelState _fine;
    private LevelState _coarse;

    private struct LevelState
    {
        public bool Initialized;
        public long OriginSampleX;
        public long OriginSampleY;
        public long OriginSampleZ;
        public int RingX;
        public int RingY;
        public int RingZ;
    }

    private readonly record struct AxisSegment(
        int TextureStart,
        int LogicalStart,
        int Length);

    public TerrainClipmap3D(Vector3 worldOrigin)
    {
        if (!IsFinite(worldOrigin))
            throw new ArgumentOutOfRangeException(nameof(worldOrigin));
        _worldOrigin = worldOrigin;
    }

    public TerrainClipmapUpdate Update(
        Vector3 focusPosition,
        Span<TerrainClipmapRegion> fineRegions,
        Span<TerrainClipmapRegion> coarseRegions)
    {
        if (!IsFinite(focusPosition))
            throw new ArgumentOutOfRangeException(nameof(focusPosition));
        if (fineRegions.Length < RegionCapacity || coarseRegions.Length < RegionCapacity)
            throw new ArgumentException($"Each clipmap region buffer must hold at least {RegionCapacity} boxes.");

        TerrainClipmapLevelUpdate fine = UpdateLevel(
            ref _fine, FineSpacingMeters, focusPosition, fineRegions);
        TerrainClipmapLevelUpdate coarse = UpdateLevel(
            ref _coarse, CoarseSpacingMeters, focusPosition, coarseRegions);
        return new TerrainClipmapUpdate(fine, coarse);
    }

    public Vector3 GetWorldPositionAtTexture(
        int spacingMeters,
        int textureX,
        int textureY,
        int textureZ)
    {
        if ((uint)textureX >= SamplesPerAxis ||
            (uint)textureY >= SamplesPerAxis ||
            (uint)textureZ >= SamplesPerAxis)
            throw new ArgumentOutOfRangeException(nameof(textureX));

        LevelState state = GetState(spacingMeters);
        if (!state.Initialized)
            throw new InvalidOperationException("Clipmap level has not been initialized.");

        long logicalX = textureX == CellsPerAxis
            ? CellsPerAxis
            : Mod(textureX - state.RingX, CellsPerAxis);
        long logicalY = textureY == CellsPerAxis
            ? CellsPerAxis
            : Mod(textureY - state.RingY, CellsPerAxis);
        long logicalZ = textureZ == CellsPerAxis
            ? CellsPerAxis
            : Mod(textureZ - state.RingZ, CellsPerAxis);

        return _worldOrigin + new Vector3(
            (float)(state.OriginSampleX + logicalX * spacingMeters),
            (float)(state.OriginSampleY + logicalY * spacingMeters),
            (float)(state.OriginSampleZ + logicalZ * spacingMeters));
    }

    public static int BuildFullRegions(
        in TerrainClipmapLevelUpdate state,
        Span<TerrainClipmapRegion> output)
    {
        if (output.Length < RegionCapacity)
            throw new ArgumentException($"Output must hold at least {RegionCapacity} regions.", nameof(output));

        return AddBox(
            output,
            0, SamplesPerAxis,
            0, SamplesPerAxis,
            0, SamplesPerAxis,
            state.OriginSampleX,
            state.OriginSampleY,
            state.OriginSampleZ,
            state.SpacingMeters,
            state.RingX,
            state.RingY,
            state.RingZ);
    }

    public bool TryMapWorldSampleToTexture(
        int spacingMeters,
        long worldSampleX,
        long worldSampleY,
        long worldSampleZ,
        out int textureX,
        out int textureY,
        out int textureZ)
    {
        LevelState state = GetState(spacingMeters);
        if (!state.Initialized)
        {
            textureX = textureY = textureZ = 0;
            return false;
        }

        long dx = worldSampleX - state.OriginSampleX;
        long dy = worldSampleY - state.OriginSampleY;
        long dz = worldSampleZ - state.OriginSampleZ;
        if (dx % spacingMeters != 0 ||
            dy % spacingMeters != 0 ||
            dz % spacingMeters != 0)
        {
            textureX = textureY = textureZ = 0;
            return false;
        }

        long logicalX = dx / spacingMeters;
        long logicalY = dy / spacingMeters;
        long logicalZ = dz / spacingMeters;
        if ((ulong)logicalX >= SamplesPerAxis ||
            (ulong)logicalY >= SamplesPerAxis ||
            (ulong)logicalZ >= SamplesPerAxis)
        {
            textureX = textureY = textureZ = 0;
            return false;
        }

        textureX = logicalX == CellsPerAxis
            ? CellsPerAxis
            : Mod(logicalX + state.RingX, CellsPerAxis);
        textureY = logicalY == CellsPerAxis
            ? CellsPerAxis
            : Mod(logicalY + state.RingY, CellsPerAxis);
        textureZ = logicalZ == CellsPerAxis
            ? CellsPerAxis
            : Mod(logicalZ + state.RingZ, CellsPerAxis);
        return true;
    }

    private TerrainClipmapLevelUpdate UpdateLevel(
        ref LevelState state,
        int spacingMeters,
        Vector3 focusPosition,
        Span<TerrainClipmapRegion> output)
    {
        long focusSampleX = FloorToLong((focusPosition.X - _worldOrigin.X));
        long focusSampleY = FloorToLong((focusPosition.Y - _worldOrigin.Y));
        long focusSampleZ = FloorToLong((focusPosition.Z - _worldOrigin.Z));

        // Both levels must start on the 2 m lattice. Aligning the 1 m
        // level to 1 m alone can put its outer boundary halfway through a
        // coarse cell, making a watertight 2:1 transition impossible.
        long targetOriginX = AlignDown(
            focusSampleX - CellsPerAxis / 2L * spacingMeters, CoarseSpacingMeters);
        long targetOriginY = AlignDown(
            focusSampleY - CellsPerAxis / 2L * spacingMeters, CoarseSpacingMeters);
        long targetOriginZ = AlignDown(
            focusSampleZ - CellsPerAxis / 2L * spacingMeters, CoarseSpacingMeters);

        if (!state.Initialized)
        {
            state.Initialized = true;
            state.OriginSampleX = targetOriginX;
            state.OriginSampleY = targetOriginY;
            state.OriginSampleZ = targetOriginZ;
            state.RingX = state.RingY = state.RingZ = 0;

            int count = AddBox(
                output, 0, SamplesPerAxis, 0, SamplesPerAxis, 0, SamplesPerAxis,
                state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                spacingMeters, state.RingX, state.RingY, state.RingZ);
            return Snapshot(state, spacingMeters, 0, 0, 0, count, SumSamples(output, count), fullRefresh: true);
        }

        long deltaBaseX = targetOriginX - state.OriginSampleX;
        long deltaBaseY = targetOriginY - state.OriginSampleY;
        long deltaBaseZ = targetOriginZ - state.OriginSampleZ;
        int deltaX = checked((int)(deltaBaseX / spacingMeters));
        int deltaY = checked((int)(deltaBaseY / spacingMeters));
        int deltaZ = checked((int)(deltaBaseZ / spacingMeters));

        if (deltaX == 0 && deltaY == 0 && deltaZ == 0)
            return Snapshot(state, spacingMeters, 0, 0, 0, 0, 0, fullRefresh: false);

        state.RingX = Mod(state.RingX + deltaX, CellsPerAxis);
        state.RingY = Mod(state.RingY + deltaY, CellsPerAxis);
        state.RingZ = Mod(state.RingZ + deltaZ, CellsPerAxis);
        state.OriginSampleX = targetOriginX;
        state.OriginSampleY = targetOriginY;
        state.OriginSampleZ = targetOriginZ;

        bool fullRefresh =
            Math.Abs((long)deltaX) >= CellsPerAxis ||
            Math.Abs((long)deltaY) >= CellsPerAxis ||
            Math.Abs((long)deltaZ) >= CellsPerAxis;

        int regionCount;
        if (fullRefresh)
        {
            regionCount = AddBox(
                output, 0, SamplesPerAxis, 0, SamplesPerAxis, 0, SamplesPerAxis,
                state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                spacingMeters, state.RingX, state.RingY, state.RingZ);
        }
        else
        {
            GetOverlap(deltaX, out int overlapX, out int overlapSizeX);
            GetOverlap(deltaY, out int overlapY, out int overlapSizeY);
            GetOverlap(deltaZ, out int overlapZ, out int overlapSizeZ);

            regionCount = 0;
            if (deltaX != 0)
            {
                GetExposed(deltaX, out int start, out int length);
                regionCount += AddBox(
                    output[regionCount..], start, length, 0, SamplesPerAxis, 0, SamplesPerAxis,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }

            if (deltaY != 0)
            {
                GetExposed(deltaY, out int start, out int length);
                regionCount += AddBox(
                    output[regionCount..], overlapX, overlapSizeX, start, length, 0, SamplesPerAxis,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }

            if (deltaZ != 0)
            {
                GetExposed(deltaZ, out int start, out int length);
                regionCount += AddBox(
                    output[regionCount..], overlapX, overlapSizeX, overlapY, overlapSizeY, start, length,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }

            // Sample 64 is the non-periodic positive boundary plane. It does
            // not participate in the 64-cell torus and must be regenerated
            // whenever this axis moves. Split the three planes into disjoint
            // slabs to keep writes deterministic.
            if (deltaX != 0)
            {
                regionCount += AddBox(
                    output[regionCount..], CellsPerAxis, 1, 0, SamplesPerAxis, 0, SamplesPerAxis,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }
            if (deltaY != 0)
            {
                regionCount += AddBox(
                    output[regionCount..], 0, deltaX == 0 ? SamplesPerAxis : CellsPerAxis,
                    CellsPerAxis, 1, 0, SamplesPerAxis,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }
            if (deltaZ != 0)
            {
                regionCount += AddBox(
                    output[regionCount..], 0, deltaX == 0 ? SamplesPerAxis : CellsPerAxis,
                    0, deltaY == 0 ? SamplesPerAxis : CellsPerAxis, CellsPerAxis, 1,
                    state.OriginSampleX, state.OriginSampleY, state.OriginSampleZ,
                    spacingMeters, state.RingX, state.RingY, state.RingZ);
            }
        }

        return Snapshot(
            state, spacingMeters, deltaX, deltaY, deltaZ,
            regionCount, SumSamples(output, regionCount), fullRefresh);
    }

    private static TerrainClipmapLevelUpdate Snapshot(
        in LevelState state,
        int spacingMeters,
        int deltaX,
        int deltaY,
        int deltaZ,
        int regionCount,
        long updatedSamples,
        bool fullRefresh) =>
        new(
            spacingMeters,
            state.OriginSampleX,
            state.OriginSampleY,
            state.OriginSampleZ,
            state.RingX,
            state.RingY,
            state.RingZ,
            deltaX,
            deltaY,
            deltaZ,
            regionCount,
            updatedSamples,
            fullRefresh);

    private static int AddBox(
        Span<TerrainClipmapRegion> output,
        int logicalX,
        int sizeX,
        int logicalY,
        int sizeY,
        int logicalZ,
        int sizeZ,
        long originSampleX,
        long originSampleY,
        long originSampleZ,
        int spacingMeters,
        int ringX,
        int ringY,
        int ringZ)
    {
        Span<AxisSegment> xSegments = stackalloc AxisSegment[3];
        Span<AxisSegment> ySegments = stackalloc AxisSegment[3];
        Span<AxisSegment> zSegments = stackalloc AxisSegment[3];

        int xCount = SplitWrappedRange(logicalX, sizeX, ringX, xSegments);
        int yCount = SplitWrappedRange(logicalY, sizeY, ringY, ySegments);
        int zCount = SplitWrappedRange(logicalZ, sizeZ, ringZ, zSegments);
        int required = xCount * yCount * zCount;
        if (required > output.Length)
            throw new InvalidOperationException("Clipmap region output capacity was exceeded.");

        int written = 0;
        for (int z = 0; z < zCount; z++)
        for (int y = 0; y < yCount; y++)
        for (int x = 0; x < xCount; x++)
        {
            AxisSegment sx = xSegments[x];
            AxisSegment sy = ySegments[y];
            AxisSegment sz = zSegments[z];
            output[written++] = new TerrainClipmapRegion(
                sx.TextureStart, sy.TextureStart, sz.TextureStart,
                sx.Length, sy.Length, sz.Length,
                originSampleX + (long)sx.LogicalStart * spacingMeters,
                originSampleY + (long)sy.LogicalStart * spacingMeters,
                originSampleZ + (long)sz.LogicalStart * spacingMeters);
        }

        return written;
    }

    private static int SplitWrappedRange(
        int logicalStart,
        int length,
        int ringOffset,
        Span<AxisSegment> output)
    {
        if (length <= 0)
            return 0;
        if (logicalStart < 0 || length > SamplesPerAxis ||
            logicalStart + length > SamplesPerAxis)
            throw new ArgumentOutOfRangeException(nameof(length));

        int written = 0;
        int logicalEnd = logicalStart + length;
        int interiorStart = logicalStart;
        int interiorEnd = Math.Min(logicalEnd, CellsPerAxis);
        if (interiorStart < interiorEnd)
        {
            int interiorLength = interiorEnd - interiorStart;
            int textureStart = Mod(interiorStart + ringOffset, CellsPerAxis);
            int firstLength = Math.Min(interiorLength, CellsPerAxis - textureStart);
            output[written++] = new AxisSegment(textureStart, interiorStart, firstLength);
            if (firstLength < interiorLength)
            {
                output[written++] = new AxisSegment(
                    0,
                    interiorStart + firstLength,
                    interiorLength - firstLength);
            }
        }

        if (logicalStart <= CellsPerAxis && logicalEnd > CellsPerAxis)
            output[written++] = new AxisSegment(
                CellsPerAxis,
                CellsPerAxis,
                1);

        return written;
    }

    private static void GetExposed(int delta, out int start, out int length)
    {
        if (delta > 0)
        {
            start = CellsPerAxis - delta;
            length = delta;
        }
        else
        {
            start = 0;
            length = -delta;
        }
    }

    private static void GetOverlap(int delta, out int start, out int length)
    {
        if (delta > 0)
        {
            start = 0;
            length = CellsPerAxis - delta;
        }
        else if (delta < 0)
        {
            start = -delta;
            length = CellsPerAxis + delta;
        }
        else
        {
            start = 0;
            length = SamplesPerAxis;
        }
    }

    private static long SumSamples(ReadOnlySpan<TerrainClipmapRegion> regions, int count)
    {
        long total = 0;
        for (int i = 0; i < count; i++)
            total = checked(total + regions[i].SampleCount);
        return total;
    }

    private LevelState GetState(int spacingMeters) => spacingMeters switch
    {
        FineSpacingMeters => _fine,
        CoarseSpacingMeters => _coarse,
        _ => throw new ArgumentOutOfRangeException(nameof(spacingMeters))
    };

    private static long FloorToLong(float value)
    {
        if (!float.IsFinite(value) || value < long.MinValue || value > long.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value));
        return (long)Math.Floor(value);
    }

    private static long AlignDown(long value, int alignment) =>
        value - Mod(value, alignment);

    private static int Mod(long value, int modulus) =>
        (int)((value % modulus + modulus) % modulus);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}
