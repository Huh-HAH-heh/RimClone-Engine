#include <nanovdb/NanoVDB.h>
#include <nanovdb/tools/CreateNanoGrid.h>

#include <cstdint>
#include <cmath>
#include <fstream>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>

namespace
{
constexpr std::uint32_t InputMagic = 0x31564C52u; // RCLV1
constexpr std::int32_t ExpectedBrickSize = 8;
constexpr std::uint64_t MaximumInputBytes = 512ull * 1024ull * 1024ull;

struct InputHeader
{
    std::uint32_t magic{};
    std::int32_t version{};
    std::int32_t brickSize{};
    std::int32_t startTileX{};
    std::int32_t startTileZ{};
    std::int32_t pageCountX{};
    std::int32_t pageCountY{};
    std::int32_t pageCountZ{};
    std::int32_t pageCount{};
    float worldOriginX{};
    float worldOriginY{};
    float worldOriginZ{};
    float voxelSize{};
    float distanceBand{};
};

template<typename T>
void Read(std::istream& input, T& value)
{
    input.read(reinterpret_cast<char*>(&value), sizeof(T));
    if (!input)
        throw std::runtime_error("Unexpected end of terrain input.");
}

void ReadExact(std::istream& input, void* data, std::size_t size)
{
    input.read(static_cast<char*>(data), static_cast<std::streamsize>(size));
    if (!input)
        throw std::runtime_error("Unexpected end of terrain page payload.");
}

void Validate(const InputHeader& h)
{
    if (h.magic != InputMagic || h.version != 1)
        throw std::runtime_error("Unsupported RimClone terrain snapshot format.");
    if (h.brickSize != ExpectedBrickSize)
        throw std::runtime_error("RimClone snapshot does not use 8^3 pages.");
    if (h.pageCountX <= 0 || h.pageCountY <= 0 || h.pageCountZ <= 0 ||
        h.pageCount < 0)
        throw std::runtime_error("Invalid page table dimensions.");
    const std::uint64_t maximumPages =
        static_cast<std::uint64_t>(h.pageCountX) *
        static_cast<std::uint64_t>(h.pageCountY) *
        static_cast<std::uint64_t>(h.pageCountZ);
    if (static_cast<std::uint64_t>(h.pageCount) > maximumPages)
        throw std::runtime_error("Page count exceeds page table capacity.");
    if (!(h.voxelSize > 0.0f) || !(h.distanceBand > 0.0f))
        throw std::runtime_error("Invalid voxel size or distance band.");
}

void Convert(const std::string& inputPath, const std::string& outputPath)
{
    std::ifstream input(inputPath, std::ios::binary);
    if (!input)
        throw std::runtime_error("Cannot open input file: " + inputPath);

    InputHeader header;
    Read(input, header.magic);
    Read(input, header.version);
    Read(input, header.brickSize);
    Read(input, header.startTileX);
    Read(input, header.startTileZ);
    Read(input, header.pageCountX);
    Read(input, header.pageCountY);
    Read(input, header.pageCountZ);
    Read(input, header.pageCount);
    Read(input, header.worldOriginX);
    Read(input, header.worldOriginY);
    Read(input, header.worldOriginZ);
    Read(input, header.voxelSize);
    Read(input, header.distanceBand);
    Validate(header);

    const std::uint64_t valuesPerPage =
        static_cast<std::uint64_t>(ExpectedBrickSize) *
        ExpectedBrickSize * ExpectedBrickSize;
    const std::uint64_t expectedPayload =
        static_cast<std::uint64_t>(header.pageCount) *
        (3ull * sizeof(std::int32_t) + valuesPerPage * sizeof(std::int16_t));
    if (expectedPayload > MaximumInputBytes)
        throw std::runtime_error("Terrain snapshot exceeds the 512 MiB input safety limit.");

    // The source grid is a standard CPU-built NanoVDB Float LevelSet. Its
    // topology is built once from precisely the 8^3 pages used by the Vulkan
    // Sparse Brick backend. NanoVDB's world transform matches main's world.
    nanovdb::tools::build::FloatGrid source(
        header.distanceBand,
        "RimClone_Terrain_Benchmark",
        nanovdb::GridClass::LevelSet);
    source.setTransform(
        static_cast<double>(header.voxelSize),
        nanovdb::Vec3d(
            header.worldOriginX,
            header.worldOriginY,
            header.worldOriginZ));

    auto accessor = source.getAccessor();
    std::int16_t quantizedValues[ExpectedBrickSize * ExpectedBrickSize * ExpectedBrickSize];

    for (std::int32_t page = 0; page < header.pageCount; ++page)
    {
        std::int32_t localX{}, tileY{}, localZ{};
        Read(input, localX);
        Read(input, tileY);
        Read(input, localZ);

        if (localX < 0 || localX >= header.pageCountX ||
            tileY < 0 || tileY >= header.pageCountY ||
            localZ < 0 || localZ >= header.pageCountZ)
            throw std::runtime_error("Terrain page coordinate is outside the page table.");

        ReadExact(input, quantizedValues, sizeof(quantizedValues));

        const int baseX = (header.startTileX + localX) * ExpectedBrickSize;
        const int baseY = tileY * ExpectedBrickSize;
        const int baseZ = (header.startTileZ + localZ) * ExpectedBrickSize;

        int valueIndex = 0;
        for (int z = 0; z < ExpectedBrickSize; ++z)
        for (int y = 0; y < ExpectedBrickSize; ++y)
        for (int x = 0; x < ExpectedBrickSize; ++x)
        {
            const float value = static_cast<float>(quantizedValues[valueIndex++]) * (1.0f / 256.0f);
            if (!std::isfinite(value))
                throw std::runtime_error("Terrain snapshot contains a non-finite SDF sample.");

            const nanovdb::Coord coordinate(baseX + x, baseY + y, baseZ + z);
            accessor.setValue(coordinate, value);
            accessor.setValueOn(coordinate);
        }
    }

    char trailingByte{};
    if (input.read(&trailingByte, 1))
        throw std::runtime_error("Terrain snapshot has unexpected trailing bytes.");

    auto handle = nanovdb::tools::createNanoGrid(source);
    auto* grid = handle.grid<float>();
    if (!grid)
        throw std::runtime_error("NanoVDB builder did not produce a FloatGrid.");
    if (grid->gridClass() != nanovdb::GridClass::LevelSet ||
        grid->gridType() != nanovdb::GridType::Float)
        throw std::runtime_error("NanoVDB output is not a Float LevelSet.");
    const std::uint64_t gridBytes = grid->gridSize();
    if (gridBytes < 672ull || gridBytes > std::numeric_limits<std::uint32_t>::max())
        throw std::runtime_error("NanoVDB raw grid size is outside the Vulkan 32-bit range.");

    std::ofstream output(outputPath, std::ios::binary | std::ios::trunc);
    if (!output)
        throw std::runtime_error("Cannot open output file: " + outputPath);

    output.write(
        reinterpret_cast<const char*>(grid),
        static_cast<std::streamsize>(gridBytes));
    if (!output)
        throw std::runtime_error("Failed while writing NanoVDB raw grid.");

    std::cout << "NANOVDB_TERRAIN_READY bytes=" << gridBytes
              << " pages=" << header.pageCount
              << " activeVoxels=" << grid->activeVoxelCount()
              << " output=" << outputPath << '\n';
}
}

int main(int argc, char** argv)
{
    if (argc != 3)
    {
        std::cerr << "Usage: nanovdb-terrain-builder <terrain.rclvol> <terrain.rawgrid>\n";
        return 2;
    }

    try
    {
        Convert(argv[1], argv[2]);
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << "NanoVDB terrain conversion failed: " << error.what() << '\n';
        return 1;
    }
}
