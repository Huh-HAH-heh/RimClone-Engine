using System.Numerics;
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
    private enum RoomKind : byte { Bridge, CargoHold, Engineering, Hangar }
    private readonly record struct ShipRoom(RoomKind Kind, int MinZ, int MaxZ);

    public static Dictionary<Vector3I, GridBlock> Generate(
        int seed, ProceduralStructureClass structureClass, bool partiallyBuilt)
    {
        var random = new Random(seed);
        var blocks = new Dictionary<Vector3I, GridBlock>(768);

        void Put(
            Vector3I cell, GridBlockType type,
            Vector3I facing = default,
            Vector3 halfExtents = default,
            Vector3 localOffset = default)
        {
            GridBlock next = new(type, 100f, 1f, -1, facing, halfExtents, localOffset);
            if (!blocks.TryGetValue(cell, out GridBlock previous) || Priority(type) >= Priority(previous.Type))
                blocks[cell] = next;
        }
        void PutSymmetric(
            int x, int y, int z, GridBlockType type,
            Vector3I facing = default, Vector3 halfExtents = default,
            Vector3 localOffset = default)
        {
            int side = Math.Abs(x);
            Put(new Vector3I(side, y, z), type, facing, halfExtents, localOffset);
            if (side != 0)
                Put(new Vector3I(-side, y, z), type, MirrorFacing(facing), halfExtents, localOffset);
        }
        void PutWedge(int x, int y, int z, Vector3I facing) =>
            PutSymmetric(x, y, z, GridBlockType.ArmorWedge, facing);

        if (structureClass == ProceduralStructureClass.PlanetaryOutpost)
            BuildOutpost();
        else
        {
            BuildShip();
            AddThrusters();
        }

        if (partiallyBuilt)
        {
            foreach (Vector3I cell in blocks.Keys.ToArray())
            {
                GridBlock block = blocks[cell];
                if (block.Type is not (GridBlockType.ArmorBlock or GridBlockType.ArmorWedge))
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
                mirrored.Facing != MirrorFacing(block.Facing) ||
                mirrored.HalfExtents != block.HalfExtents ||
                mirrored.LocalOffset != block.LocalOffset)
                throw new InvalidOperationException($"Procedural grid lost X symmetry at cell {cell} for seed {seed}.");
        }
        return blocks;

        void BuildShip()
        {
            const int sternZ = -8, bowZ = 8, sideX = 2;
            const int floorY = 0, ceilingY = 2;
            Vector3 deck = new(1.0f, 0.125f, 1.0f);
            Vector3 sideWall = new(0.125f, 1.0f, 1.0f);
            Vector3 crossWall = new(1.0f, 1.0f, 0.125f);

            ShipRoom[] rooms =
            [
                new(RoomKind.Bridge, 5, 7),
                new(RoomKind.CargoHold, 1, 4),
                new(RoomKind.Engineering, -3, 0),
                new(RoomKind.Hangar, -7, -4)
            ];
            for (int i = 0; i < rooms.Length - 1; i++)
            {
                if (rooms[i].MinZ <= rooms[i + 1].MaxZ)
                    throw new InvalidOperationException($"Overlapping ship compartments: {rooms[i].Kind}/{rooms[i + 1].Kind}.");
            }

            // 0.25m deck and ceiling slabs: interior space is intentionally empty.
            for (int z = sternZ + 1; z < bowZ; z++)
            for (int x = -sideX; x <= sideX; x++)
            {
                Put(new Vector3I(x, floorY, z), GridBlockType.DeckFloor, halfExtents: deck);
                Put(new Vector3I(x, ceilingY, z), GridBlockType.HullCeiling, halfExtents: deck);
            }

            // Port/starboard pressure walls (0.25m across X).
            for (int z = sternZ + 1; z < bowZ; z++)
            for (int y = 0; y < ceilingY; y++)
            {
                // Each row is 2m tall. Both rows are lifted by 1.125m so the
                // bottom row meets the deck and the upper row starts at 2.125m.
                Vector3 wallOffset = Vector3.UnitY * 1.125f;
                Put(new Vector3I(-sideX, y, z), GridBlockType.BulkheadWall, halfExtents: sideWall,
                    localOffset: wallOffset);
                Put(new Vector3I(sideX, y, z), GridBlockType.BulkheadWall, halfExtents: sideWall,
                    localOffset: wallOffset);
            }

            // Room chain bulkheads with a centered 2x2m opening at floor level.
            int[] bulkheads = [4, 0, -4];
            foreach (int z in bulkheads)
            {
                for (int x = -sideX; x <= sideX; x++)
                for (int y = 0; y < ceilingY; y++)
                {
                    if (x == 0 && y == 0)
                        continue;
                    Put(new Vector3I(x, y, z), GridBlockType.BulkheadWall, halfExtents: crossWall,
                        localOffset: Vector3.UnitY * 1.125f);
                }
            }

            // Rear pressure wall has the 2x2m open hangar throat; no door leaf.
            for (int x = -sideX; x <= sideX; x++)
            for (int y = 0; y < ceilingY; y++)
            {
                if (x == 0 && y == 0)
                    continue;
                Put(new Vector3I(x, y, sternZ), GridBlockType.BulkheadWall, halfExtents: crossWall,
                    localOffset: Vector3.UnitY * 1.125f);
            }

            // Glazed bridge viewport and bow armour wedges.
            for (int x = -1; x <= 1; x++)
                Put(new Vector3I(x, 1, bowZ - 1), GridBlockType.CockpitGlass, halfExtents: crossWall);
            for (int x = -1; x <= 1; x++)
            {
                PutWedge(x, 0, bowZ, new Vector3I(0, 0, -1));
                PutWedge(x, 2, bowZ, new Vector3I(0, 0, -1));
            }
            PutWedge(sideX, 1, bowZ - 1, new Vector3I(1, 0, 0));
            PutWedge(-sideX, 1, bowZ - 1, new Vector3I(-1, 0, 0));

            // Exterior armor skin, no bulk fill through the cabin.
            for (int z = sternZ + 1; z < bowZ; z++)
            for (int y = 0; y < ceilingY; y++)
            {
                Vector3 offset = Vector3.UnitY * 1.125f;
                Put(new Vector3I(-sideX - 1, y, z), GridBlockType.ArmorBlock,
                    halfExtents: new Vector3(0.125f, 1.0f, 1.0f), localOffset: offset);
                Put(new Vector3I(sideX + 1, y, z), GridBlockType.ArmorBlock,
                    halfExtents: new Vector3(0.125f, 1.0f, 1.0f), localOffset: offset);
            }

            // Bridge consoles, cargo racks and the reactor core are floor modules.
            Put(new Vector3I(-1, 0, 6), GridBlockType.InteriorConsole,
                halfExtents: new Vector3(0.40f, 0.48f, 0.34f),
                localOffset: Vector3.UnitY * 0.605f);
            Put(new Vector3I(1, 0, 6), GridBlockType.InteriorConsole,
                halfExtents: new Vector3(0.40f, 0.48f, 0.34f),
                localOffset: Vector3.UnitY * 0.605f);
            for (int z = 2; z <= 3; z++)
            {
                Put(new Vector3I(-1, 0, z), GridBlockType.CargoRack,
                    halfExtents: new Vector3(0.38f, 0.78f, 0.72f),
                    localOffset: Vector3.UnitY * 0.905f);
                Put(new Vector3I(1, 0, z), GridBlockType.CargoRack,
                    halfExtents: new Vector3(0.38f, 0.78f, 0.72f),
                    localOffset: Vector3.UnitY * 0.905f);
            }
            Put(new Vector3I(-1, 0, -2), GridBlockType.ReactorCore,
                halfExtents: new Vector3(0.34f, 0.84f, 0.34f),
                localOffset: Vector3.UnitY * 0.965f);
            Put(new Vector3I(1, 0, -2), GridBlockType.ReactorCore,
                halfExtents: new Vector3(0.34f, 0.84f, 0.34f),
                localOffset: Vector3.UnitY * 0.965f);
            Put(new Vector3I(0, 1, -2), GridBlockType.ReactorCore,
                halfExtents: new Vector3(0.44f, 0.90f, 0.44f),
                localOffset: Vector3.UnitY * -0.10f);

            PutSymmetric(1, 1, sternZ - 1, GridBlockType.Thruster, new Vector3I(0, 0, -1));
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

        void AddThrusters()
        {
            Put(new Vector3I(0, 1, -10), GridBlockType.Thruster, new Vector3I(0, 0, -1));
            PutSymmetric(1, 1, -9, GridBlockType.Thruster, new Vector3I(0, 0, -1));
            PutSymmetric(3, 0, -2, GridBlockType.Thruster, new Vector3I(1, 0, 0));
            PutSymmetric(3, 0, 2, GridBlockType.Thruster, new Vector3I(1, 0, 0));
            PutSymmetric(1, 4, 1, GridBlockType.Thruster, new Vector3I(0, 1, 0));
            PutSymmetric(1, -2, 1, GridBlockType.Thruster, new Vector3I(0, -1, 0));
        }
    }

    private static int Priority(GridBlockType type) => type switch
    {
        GridBlockType.Thruster => 10,
        GridBlockType.Cockpit or GridBlockType.CockpitGlass => 9,
        GridBlockType.Reactor or GridBlockType.ReactorCore => 8,
        GridBlockType.InteriorConsole => 7,
        GridBlockType.CargoRack or GridBlockType.Storage => 6,
        GridBlockType.ArmorWedge or GridBlockType.Wedge => 5,
        GridBlockType.ArmorBlock => 4,
        GridBlockType.HullCeiling => 3,
        GridBlockType.BulkheadWall => 2,
        GridBlockType.DeckFloor => 1,
        _ => 0
    };

    private static Vector3I MirrorFacing(Vector3I facing) => new(-facing.X, facing.Y, facing.Z);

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
