#include <nanovdb/tools/CreatePrimitives.h>

#include <fstream>
#include <iostream>

int main(int argc, char** argv)
{
    if (argc != 2)
    {
        std::cerr << "Usage: nanovdb-fixture <output.rawgrid>\n";
        return 2;
    }

    auto grid = nanovdb::tools::createLevelSetSphere<float>(
        16.0,
        nanovdb::Vec3d(0.0),
        1.0,
        4.0,
        nanovdb::Vec3d(0.0),
        "rimclone_nanovdb_preview");

    if (!grid || grid.gridCount() != 1u || grid.gridSize(0) == 0u)
    {
        std::cerr << "NanoVDB failed to build the Float LevelSet fixture.\n";
        return 3;
    }

    std::ofstream output(argv[1], std::ios::binary | std::ios::trunc);
    if (!output)
    {
        std::cerr << "Could not open output file: " << argv[1] << "\n";
        return 4;
    }

    output.write(
        static_cast<const char*>(grid.data()),
        static_cast<std::streamsize>(grid.gridSize(0)));
    if (!output)
    {
        std::cerr << "Failed while writing the raw NanoVDB grid.\n";
        return 5;
    }

    std::cout << "Wrote " << grid.gridSize(0)
              << " bytes of raw NanoVDB Float LevelSet data to "
              << argv[1] << "\n";
    return 0;
}
