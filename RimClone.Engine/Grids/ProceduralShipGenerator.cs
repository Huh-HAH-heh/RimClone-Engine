using RimClone.Engine.Gameplay;

namespace RimClone.Engine.Grids;

internal enum ProceduralStructureClass : byte
{
    ShuttleFighter,
    IndustrialHauler,
    PlanetaryOutpost
}

internal static class ProceduralShipGenerator
{
    public static Dictionary<Vector3I, GridBlock> Generate(
        int seed,
        ProceduralStructureClass structureClass,
        bool partiallyBuilt)
    {
        var random = new Random(seed);
        var blocks = new Dictionary<Vector3I, GridBlock>(512);
        int maximumHalfWidth = 2;
        int maximumHeight = 3;
        int wingSpan = 4;
        int sternZ = -6;
        int bowZ = 6;

        void Put(Vector3I cell, GridBlockType type, Vector3I facing = default)
        {
            GridBlock next = new(type, 100f, 1f, -1, facing);
            if (!blocks.TryGetValue(cell, out GridBlock previous) ||
                Priority(type) >= Priority(previous.Type))
                blocks[cell] = next;
        }

        void PutSymmetric(int x, int y, int z, GridBlockType type, Vector3I facing = default)
        {
            int side = Math.Abs(x);
            Put(new Vector3I(side, y, z), type, facing);
            if (side != 0)
                Put(new Vector3I(-side, y, z), type, MirrorFacing(facing));
        }

        void PutWedge(int x, int y, int z, Vector3I facing) =>
            PutSymmetric(x, y, z, GridBlockType.Wedge, facing);

        if (structureClass == ProceduralStructureClass.PlanetaryOutpost)
            BuildOutpost();
        else
        {
            BuildShip();
            AddSixAxisThrusters();
        }

        if (partiallyBuilt)
        {
            foreach (Vector3I cell in blocks.Keys.ToArray())
            {
                GridBlock block = blocks[cell];
                if (block.Type != GridBlockType.ArmorBlock || (cell.X == 0 && cell.Z == 0))
                    continue;

                if ((StableCellHash(seed, Math.Abs(cell.X), cell.Y, cell.Z) & 0xFFu) < 58u)
                {
                    block.BuildProgress = 0.25f;
                    blocks[cell] = block;
                }
            }
        }

        foreach ((Vector3I cell, GridBlock block) in blocks)
        {
            Vector3I mirroredCell = new(-cell.X, cell.Y, cell.Z);
            if (!blocks.TryGetValue(mirroredCell, out GridBlock mirrored) ||
                mirrored.Type != block.Type ||
                mirrored.BuildProgress != block.BuildProgress ||
                mirrored.Facing != MirrorFacing(block.Facing))
                throw new InvalidOperationException(
                    $"Procedural grid lost X symmetry at cell {cell} for seed {seed}.");
        }

        return blocks;

        void BuildShip()
        {
            int sectionCount = random.Next(4, 8);
            maximumHalfWidth = random.Next(1, 3);
            maximumHeight = random.Next(2, 5);
            wingSpan = structureClass == ProceduralStructureClass.IndustrialHauler
                ? random.Next(4, 7)
                : random.Next(3, 6);

            sternZ = -sectionCount;
            bowZ = sectionCount - 1;
            int wingRootX = maximumHalfWidth + 1;

            // Each section is two blocks long and has its own width and height.
            for (int section = 0; section < sectionCount; section++)
            {
                int endDistance = Math.Min(section, sectionCount - 1 - section);
                int widthTaper = endDistance switch { 0 => 2, 1 => 1, _ => 0 };
                int halfWidth = Math.Max(1, maximumHalfWidth - widthTaper);
                int height = Math.Max(2, maximumHeight - (endDistance == 0 ? 1 : 0));
                int bottomY = -1;
                int topY = bottomY + height - 1;
                int zStart = sternZ + section * 2;

                for (int z = zStart; z <= zStart + 1; z++)
                {
                    for (int x = 0; x <= halfWidth; x++)
                    for (int y = bottomY; y <= topY; y++)
                        PutSymmetric(x, y, z, GridBlockType.ArmorBlock);

                    Put(new Vector3I(0, bottomY - 1, z), GridBlockType.ArmorBlock);
                    if (halfWidth >= 1)
                    {
                        Vector3I transition = section < sectionCount / 2
                            ? new Vector3I(0, 0, 1)
                            : new Vector3I(0, 0, -1);
                        PutWedge(halfWidth, topY, z, transition);
                        PutWedge(halfWidth, bottomY, z, transition);
                    }
                }

                if (section > 0 && section < sectionCount - 1 && widthTaper > 0)
                    PutWedge(Math.Max(1, halfWidth), 0, zStart, new Vector3I(0, 0, 1));
            }

            PutWedge(0, 0, bowZ + 1, new Vector3I(0, 0, -1));
            PutWedge(1, 0, bowZ + 1, new Vector3I(0, 0, -1));
            PutWedge(0, 0, sternZ - 1, new Vector3I(0, 0, 1));
            PutWedge(1, 0, sternZ - 1, new Vector3I(0, 0, 1));

            int coreZ = (sternZ + bowZ) / 2;
            Put(new Vector3I(0, -1, coreZ), GridBlockType.Reactor);
            Put(new Vector3I(0, -1, coreZ - 1), GridBlockType.Storage);
            Put(new Vector3I(0, -1, coreZ + 1), GridBlockType.Storage);

            // Wing chord and thickness reduce with each outward extrusion step.
            int wingCenterZ = -1;
            int wingHalfChord = structureClass == ProceduralStructureClass.IndustrialHauler
                ? 3
                : random.Next(2, 4);
            for (int xOffset = 0; xOffset < wingSpan; xOffset++)
            {
                int x = wingRootX + xOffset;
                int halfChord = Math.Max(1, wingHalfChord - xOffset / 2);
                int halfThickness = xOffset >= wingSpan - 2 ? 0 : 1;

                for (int z = wingCenterZ - halfChord; z <= wingCenterZ + halfChord; z++)
                for (int y = -halfThickness; y <= halfThickness; y++)
                    PutSymmetric(x, y, z, GridBlockType.ArmorBlock);

                PutWedge(x, 0, wingCenterZ + halfChord + 1, new Vector3I(0, 0, -1));
                PutWedge(x, 0, wingCenterZ - halfChord - 1, new Vector3I(0, 0, 1));
                if (xOffset == wingSpan - 1)
                    PutWedge(x + 1, 0, wingCenterZ, new Vector3I(1, 0, 0));
            }

            int podX = wingRootX + Math.Max(1, wingSpan / 2);
            PutSymmetric(podX, -1, sternZ + 2, GridBlockType.Storage);
            PutSymmetric(podX, -1, sternZ + 1, GridBlockType.Storage);
            PutWedge(podX, -1, sternZ, new Vector3I(0, 0, 1));
            PutSymmetric(podX, 1, sternZ + 2, GridBlockType.Storage);
            PutSymmetric(podX, 1, sternZ + 1, GridBlockType.Storage);
            PutWedge(podX, 1, sternZ, new Vector3I(0, 0, 1));

            int cockpitZ = Math.Max(1, bowZ - 2);
            Put(new Vector3I(0, maximumHeight, cockpitZ), GridBlockType.Cockpit);
            Put(new Vector3I(0, maximumHeight, cockpitZ + 1), GridBlockType.Cockpit);
            PutSymmetric(1, maximumHeight, cockpitZ, GridBlockType.Cockpit);

            if (structureClass == ProceduralStructureClass.IndustrialHauler)
            {
                for (int x = 1; x <= maximumHalfWidth; x++)
                for (int z = coreZ - 1; z <= coreZ + 1; z++)
                    PutSymmetric(x, 1, z, GridBlockType.Storage);
                Put(new Vector3I(0, maximumHeight + 1, cockpitZ), GridBlockType.Cockpit);
            }
        }

        void BuildOutpost()
        {
            const int radius = 4;
            for (int x = -radius; x <= radius; x++)
            for (int z = -radius; z <= radius; z++)
            {
                bool corner = Math.Abs(x) == radius && Math.Abs(z) == radius;
                Put(new Vector3I(x, 0, z),
                    (x == 0 && z == 0) ? GridBlockType.Reactor :
                    (Math.Abs(x) <= 1 && Math.Abs(z) <= 1) ? GridBlockType.Storage :
                    GridBlockType.ArmorBlock);

                if (corner || Math.Abs(x) == radius || Math.Abs(z) == radius)
                {
                    Put(new Vector3I(x, 1, z), GridBlockType.ArmorBlock);
                    if (corner)
                        Put(new Vector3I(x, 2, z), GridBlockType.ArmorBlock);
                }
            }

            for (int offset = 0; offset <= 2; offset++)
            {
                PutSymmetric(2, 1, offset, GridBlockType.Storage);
                PutSymmetric(2, 1, -offset, GridBlockType.Storage);
            }

            int moduleZ = 3 + random.Next(2);
            PutSymmetric(2, 1, moduleZ, GridBlockType.Storage);
            PutSymmetric(2, 1, -moduleZ, GridBlockType.Storage);
            Put(new Vector3I(0, 1, 0), GridBlockType.Reactor);

            int beaconHeight = 2 + random.Next(3);
            for (int y = 2; y <= beaconHeight; y++)
                Put(new Vector3I(0, y, 0), GridBlockType.Cockpit);
        }

        void AddSixAxisThrusters()
        {
            int lateral = maximumHalfWidth + wingSpan + 2;
            Put(new Vector3I(0, 0, sternZ - 2),
                GridBlockType.Thruster, new Vector3I(0, 0, -1));
            PutSymmetric(Math.Max(1, lateral / 2), -1, sternZ,
                GridBlockType.Thruster, new Vector3I(0, 0, -1));
            Put(new Vector3I(0, 0, bowZ + 2),
                GridBlockType.Thruster, new Vector3I(0, 0, 1));

            PutSymmetric(lateral, 0, -1, GridBlockType.Thruster, new Vector3I(1, 0, 0));
            PutSymmetric(lateral, 0, 2, GridBlockType.Thruster, new Vector3I(1, 0, 0));
            PutSymmetric(1, maximumHeight + 1, 0,
                GridBlockType.Thruster, new Vector3I(0, 1, 0));
            PutSymmetric(1, -3, 1,
                GridBlockType.Thruster, new Vector3I(0, -1, 0));
        }
    }

    private static int Priority(GridBlockType type) => type switch
    {
        GridBlockType.Thruster => 8,
        GridBlockType.Cockpit => 7,
        GridBlockType.Reactor => 6,
        GridBlockType.Storage => 5,
        GridBlockType.Wedge => 4,
        GridBlockType.ArmorBlock => 3,
        _ => 1
    };

    private static Vector3I MirrorFacing(Vector3I facing) =>
        new(-facing.X, facing.Y, facing.Z);

    private static uint StableCellHash(int seed, int x, int y, int z)
    {
        uint value = unchecked((uint)seed) ^ 2166136261u;
        value = (value ^ unchecked((uint)x)) * 16777619u;
        value = (value ^ unchecked((uint)y)) * 16777619u;
        value = (value ^ unchecked((uint)z)) * 16777619u;
        value ^= value >> 13;
        value *= 0x5bd1e995u;
        return value ^ (value >> 15);
    }
}
