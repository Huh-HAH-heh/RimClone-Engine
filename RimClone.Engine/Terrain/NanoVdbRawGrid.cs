using System.Buffers.Binary;

namespace RimClone.Engine.Terrain;

internal readonly record struct NanoVdbGridInfo(
    ulong GridBytes,
    uint GridClass,
    uint GridType,
    uint MajorVersion,
    double VoxelSizeX,
    double VoxelSizeY,
    double VoxelSizeZ);

internal static class NanoVdbRawGrid
{
    private const ulong Magic = 0x314244566f6e614EUL;
    private const int HeaderBytes = 672;
    private const int VersionOffset = 16;
    private const int GridSizeOffset = 32;
    private const int VoxelSizeOffset = 608;
    private const int GridClassOffset = 632;
    private const int GridTypeOffset = 636;

    public const uint FloatGridType = 1;
    public const uint LevelSetGridClass = 1;

    public static NanoVdbGridInfo ValidateFloatLevelSet(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderBytes)
            throw new InvalidDataException("NanoVDB grid is smaller than GridData.");
        if (BinaryPrimitives.ReadUInt64LittleEndian(data) != Magic)
            throw new InvalidDataException("Expected an uncompressed raw NanoVDB grid beginning with NanoVDB1.");

        ulong gridBytes = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(GridSizeOffset, sizeof(ulong)));
        if (gridBytes != (ulong)data.Length || gridBytes > uint.MaxValue)
            throw new NotSupportedException(
                $"Expected one raw grid payload no larger than 4 GiB; payload={data.Length}, gridSize={gridBytes}.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(VersionOffset, sizeof(uint)));
        uint gridClass = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(GridClassOffset, sizeof(uint)));
        uint gridType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(GridTypeOffset, sizeof(uint)));
        if (gridType != FloatGridType || gridClass != LevelSetGridClass)
            throw new NotSupportedException(
                $"Only Float LevelSet grids are supported; gridType={gridType}, gridClass={gridClass}.");

        double x = ReadDouble(data, VoxelSizeOffset);
        double y = ReadDouble(data, VoxelSizeOffset + 8);
        double z = ReadDouble(data, VoxelSizeOffset + 16);
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
            x <= 0d || y <= 0d || z <= 0d)
            throw new InvalidDataException("NanoVDB contains an invalid voxel size.");

        return new NanoVdbGridInfo(gridBytes, gridClass, gridType, version >> 24, x, y, z);
    }

    private static double ReadDouble(ReadOnlySpan<byte> data, int offset) =>
        BitConverter.Int64BitsToDouble(
            BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, sizeof(long))));
}
