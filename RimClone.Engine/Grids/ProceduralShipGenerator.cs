using RimClone.Engine.Gameplay;

namespace RimClone.Engine.Grids;

internal enum ProceduralStructureClass : byte
{
    ShuttleFighter,
    IndustrialHauler,
    PlanetaryOutpost
}

/// <summary>
/// Deterministic voxel layout generator. X is mirrored exactly around the keel,
/// Z runs bow(+Z) to stern(-Z), and all random decisions are derived only from seed.
/// </summary>
internal static class ProceduralShipGenerator
{
    public static Dictionary<Vector3I, GridBlock> Generate(
        int seed,
        ProceduralStructureClass structureClass,
        bool partiallyBuilt)
    {
        var random = new Random(seed);
        int halfWidth = structureClass switch
        {
            ProceduralStructureClass.IndustrialHauler => 4,
            ProceduralStructureClass.PlanetaryOutpost => 4,
            _ => 2
        };
        var blocks = new Dictionary<Vector3I, GridBlock>(256);

        void Put(Vector3I cell, GridBlockType type, Vector3I facing = default)
        {
            GridBlock block = new(type, 100f, 1f, -1, facing);
            if (!blocks.TryGetValue(cell, out GridBlock previous) ||
                Priority(type) >= Priority(previous.Type))
                blocks[cell] = block;
        }

        void PutSymmetric(int x, int y, int z, GridBlockType type, Vector3I facing = default)
        {
            int side = Math.Abs(x);
            Put(new Vector3I(side, y, z), type, facing);
            if (side != 0)
                Put(new Vector3I(-side, y, z), type, MirrorFacing(facing));
        }

        if (structureClass == ProceduralStructureClass.PlanetaryOutpost)
        {
            BuildOutpost();
        }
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
                if (block.Type != GridBlockType.ArmorBlock || cell.X == 0 && cell.Z == 0)
                    continue;

                // Use |X| so both sides always receive identical construction progress.
                if ((StableCellHash(seed, Math.Abs(cell.X), cell.Y, cell.Z) & 0xFFu) < 58u)
                {
                    block.BuildProgress = 0.25f;
                    blocks[cell] = block;
                }
            }
        }

        // Fail fast if a future generator rule breaks exact bilateral symmetry.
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
            int rear = structureClass == ProceduralStructureClass.IndustrialHauler ? -9 : -5;
            int nose = structureClass == ProceduralStructureClass.IndustrialHauler ? 7 : 5;
            int width = structureClass == ProceduralStructureClass.IndustrialHauler ? 4 : 2;

            // Reinforced central keel and protected engineering core.
            for (int z = rear + 1; z < nose; z++)
                Put(new Vector3I(0, -1, z), GridBlockType.ArmorBlock);
            Put(new Vector3I(0, 0, rear / 2), GridBlockType.Reactor);
            Put(new Vector3I(0, 0, rear / 2 - 1), GridBlockType.Storage);
            Put(new Vector3I(0, 0, rear / 2 + 1), GridBlockType.Storage);

            for (int z = rear; z <= nose; z++)
            {
                int taperedWidth = width;
                if (z >= nose - 2)
                    taperedWidth = Math.Max(0, width - (z - (nose - 2) + 1));

                for (int x = 0; x <= taperedWidth; x++)
                {
                    PutSymmetric(x, 0, z, GridBlockType.ArmorBlock);

                    // A lower stepped hull adds a real volume around the keel.
                    if (x <= Math.Max(0, taperedWidth - 1) && z < nose - 1)
                        PutSymmetric(x, -1, z, GridBlockType.ArmorBlock);

                    if (structureClass == ProceduralStructureClass.IndustrialHauler &&
                        x >= 2 && z >= -5 && z <= 2)
                    {
                        PutSymmetric(x, 1, z, GridBlockType.Storage);
                    }
                }
            }

            // Seed controls sponson length and cockpit placement without breaking bilateral symmetry.
            int wingTail = 3 + random.Next(2, 5);
            int wingNose = random.Next(2, 5);

            // Symmetric wings / sponsons with stepped leading and trailing edges.
            for (int wing = 0; wing < 2; wing++)
            {
                int x = width + 1 + wing;
                for (int z = -wingTail + wing; z <= wingNose - wing; z++)
                {
                    PutSymmetric(x, 0, z, GridBlockType.ArmorBlock);
                    if (random.NextDouble() < 0.18)
                        PutSymmetric(x, 1, z, GridBlockType.ArmorBlock);
                }

                PutSymmetric(x, -1, -2, GridBlockType.Storage);
                PutSymmetric(x, 0, -1, GridBlockType.Thruster, new Vector3I(0, 0, -1));
            }

            // Raised cockpit / command tower above the bow half of the hull.
            int cockpitStart = (structureClass == ProceduralStructureClass.IndustrialHauler ? 2 : 1) +
                random.Next(0, 2);
            for (int z = cockpitStart; z <= cockpitStart + 2; z++)
            {
                int cockpitWidth = z == cockpitStart + 2 ? 0 : 1;
                for (int x = 0; x <= cockpitWidth; x++)
                    PutSymmetric(x, 1, z, GridBlockType.ArmorBlock);
            }
            Put(new Vector3I(0, 2, cockpitStart + 1), GridBlockType.ArmorBlock);

            if (structureClass == ProceduralStructureClass.IndustrialHauler)
            {
                // Large mirrored cargo containers and a raised bridge.
                for (int x = 2; x <= 4; x++)
                for (int z = -5; z <= 1; z++)
                    PutSymmetric(x, 1, z, GridBlockType.Storage);
                for (int z = 3; z <= 5; z++)
                    Put(new Vector3I(0, 2, z), GridBlockType.ArmorBlock);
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

            // Four symmetric utility modules and a seed-varied elevated control beacon.
            for (int offset = 0; offset <= 2; offset++)
            {
                PutSymmetric(2, 1, offset, GridBlockType.Storage);
                PutSymmetric(2, 1, -offset, GridBlockType.Storage);
            }
            int extraModuleZ = 3 + random.Next(2);
            PutSymmetric(2, 1, extraModuleZ, GridBlockType.Storage);
            PutSymmetric(2, 1, -extraModuleZ, GridBlockType.Storage);

            Put(new Vector3I(0, 1, 0), GridBlockType.Reactor);
            int beaconHeight = 2 + random.Next(3);
            for (int y = 2; y <= beaconHeight; y++)
                Put(new Vector3I(0, y, 0), GridBlockType.ArmorBlock);
        }

        void AddSixAxisThrusters()
        {
            int aft = structureClass == ProceduralStructureClass.IndustrialHauler ? -10 : -6;
            int bow = structureClass == ProceduralStructureClass.IndustrialHauler ? 8 : 6;
            int lateral = halfWidth + 2;

            // Main engines point out of the stern (-Z), brake jets point forward (+Z).
            Put(new Vector3I(0, 0, aft), GridBlockType.Thruster, new Vector3I(0, 0, -1));
            Put(new Vector3I(0, 0, bow), GridBlockType.Thruster, new Vector3I(0, 0, 1));
            Put(new Vector3I(0, 1, aft + 1), GridBlockType.Thruster, new Vector3I(0, 0, -1));

            // Side attitude jets, mirrored on port/starboard.
            Put(new Vector3I(-lateral, 0, -2), GridBlockType.Thruster, new Vector3I(-1, 0, 0));
            Put(new Vector3I(lateral, 0, -2), GridBlockType.Thruster, new Vector3I(1, 0, 0));
            Put(new Vector3I(-lateral, 0, 2), GridBlockType.Thruster, new Vector3I(-1, 0, 0));
            Put(new Vector3I(lateral, 0, 2), GridBlockType.Thruster, new Vector3I(1, 0, 0));

            // Vertical translation jets (+Y lift / -Y landing brake), paired symmetrically.
            Put(new Vector3I(-1, 2, -1), GridBlockType.Thruster, new Vector3I(0, 1, 0));
            Put(new Vector3I(1, 2, -1), GridBlockType.Thruster, new Vector3I(0, 1, 0));
            Put(new Vector3I(-1, -2, 2), GridBlockType.Thruster, new Vector3I(0, -1, 0));
            Put(new Vector3I(1, -2, 2), GridBlockType.Thruster, new Vector3I(0, -1, 0));
        }
    }

    private static int Priority(GridBlockType type) => type switch
    {
        GridBlockType.Thruster => 5,
        GridBlockType.Reactor => 4,
        GridBlockType.Storage => 3,
        GridBlockType.ArmorBlock => 2,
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
