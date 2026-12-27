using System.Buffers.Binary;
using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct NanoVdbGridInfo(
    ulong GridBytes,
    uint MajorVersion,
    float VoxelSizeX,
    float VoxelSizeY,
    float VoxelSizeZ,
    Vector3 BoundsMin,
    Vector3 BoundsMax)
{
    public Vector3 BoundsCenter => (BoundsMin + BoundsMax) * 0.5f;
    public float BoundsRadius => Vector3.Distance(BoundsCenter, BoundsMax);
}

/// <summary>
/// Validates the single-grid, raw, uncompressed NanoVDB payload consumed by
/// PNanoVDB in the Vulkan benchmark. It deliberately does not parse .nvdb files.
/// </summary>
internal static class NanoVdbRawGrid
{
    private const ulong Magic = 0x314244566F6E614Eul; // "NanoVDB1"
    private const int HeaderSize = 672;
    private const int GridSizeOffset = 32;
    private const int WorldBoundsOffset = 560;
    private const int VoxelSizeOffset = 608;
    private const int GridClassOffset = 632;
    private const int GridTypeOffset = 636;
    private const uint FloatGridType = 1;
    private const uint LevelSetGridClass = 1;

    public static NanoVdbGridInfo ValidateFloatLevelSet(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize)
            throw new InvalidDataException("NanoVDB payload is shorter than GridData.");

        ulong magic = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        if (magic != Magic)
            throw new InvalidDataException("NanoVDB magic mismatch; expected one raw Float LevelSet grid.");

        ulong gridBytes = BinaryPrimitives.ReadUInt64LittleEndian(bytes[GridSizeOffset..]);
        if (gridBytes != (ulong)bytes.Length)
            throw new InvalidDataException(
                $"NanoVDB gridSize={gridBytes} does not match raw payload size={bytes.Length}.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        uint majorVersion = version & 0xFFu;
        if (majorVersion == 0)
            throw new InvalidDataException("NanoVDB version header is invalid.");

        uint gridClass = BinaryPrimitives.ReadUInt32LittleEndian(bytes[GridClassOffset..]);
        uint gridType = BinaryPrimitives.ReadUInt32LittleEndian(bytes[GridTypeOffset..]);
        if (gridClass != LevelSetGridClass || gridType != FloatGridType)
            throw new NotSupportedException(
                $"NanoVDB type/class not supported by this benchmark (type={gridType}, class={gridClass}).");

        float voxelX = ReadFiniteFloat64(bytes, VoxelSizeOffset);
        float voxelY = ReadFiniteFloat64(bytes, VoxelSizeOffset + sizeof(double));
        float voxelZ = ReadFiniteFloat64(bytes, VoxelSizeOffset + sizeof(double) * 2);
        if (voxelX <= 0f || voxelY <= 0f || voxelZ <= 0f)
            throw new InvalidDataException("NanoVDB voxel size must be positive.");

        Vector3 boundsMin = new(
            ReadFiniteFloat64(bytes, WorldBoundsOffset),
            ReadFiniteFloat64(bytes, WorldBoundsOffset + sizeof(double)),
            ReadFiniteFloat64(bytes, WorldBoundsOffset + sizeof(double) * 2));
        Vector3 boundsMax = new(
            ReadFiniteFloat64(bytes, WorldBoundsOffset + sizeof(double) * 3),
            ReadFiniteFloat64(bytes, WorldBoundsOffset + sizeof(double) * 4),
            ReadFiniteFloat64(bytes, WorldBoundsOffset + sizeof(double) * 5));

        if (boundsMin.X > boundsMax.X ||
            boundsMin.Y > boundsMax.Y ||
            boundsMin.Z > boundsMax.Z)
            throw new InvalidDataException("NanoVDB world bounding box is inverted.");

        return new NanoVdbGridInfo(
            gridBytes,
            majorVersion,
            voxelX,
            voxelY,
            voxelZ,
            boundsMin,
            boundsMax);
    }

    private static float ReadFiniteFloat64(ReadOnlySpan<byte> bytes, int offset)
    {
        double value = BitConverter.Int64BitsToDouble(
            BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]));
        if (!double.IsFinite(value) || value < -float.MaxValue || value > float.MaxValue)
            throw new InvalidDataException("NanoVDB header contains a non-finite or out-of-range value.");
        return (float)value;
    }
}
