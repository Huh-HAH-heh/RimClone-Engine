using System.Numerics;
using Arch.Core;
using Arch.Core.Extensions;
using Brutal.JoltApi;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Grids;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Gameplay;

internal readonly record struct Vector3I(int X, int Y, int Z)
{
    public static Vector3I operator +(Vector3I a, Vector3I b) =>
        new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public Vector3 ToVector3() => new(X, Y, Z);
}

internal enum GridBlockType : byte
{
    ArmorBlock,
    FrameScaffold,
    Thruster,
    Reactor,
    Storage,
    Cockpit,
    Wedge,
    ArmorWedge,
    DeckFloor,
    BulkheadWall,
    HullCeiling,
    CockpitGlass,
    InteriorConsole,
    CargoRack,
    ReactorCore
}

internal struct GridBlock
{
    public GridBlockType Type;
    public float Hp;
    public float BuildProgress;
    public int ShapeIndex;
    public Vector3I Facing;
    public Vector3 HalfExtents;
    public Vector3 LocalOffset;

    public GridBlock(
        GridBlockType type,
        float hp,
        float buildProgress,
        int shapeIndex,
        Vector3I facing = default,
        Vector3 halfExtents = default,
        Vector3 localOffset = default)
    {
        Type = type;
        Hp = hp;
        BuildProgress = buildProgress;
        ShapeIndex = shapeIndex;
        Facing = facing;
        HalfExtents = halfExtents;
        LocalOffset = localOffset;
    }
}

internal readonly record struct GridBuildTarget(
    int GridId,
    Vector3I Cell,
    Vector3 WorldPosition,
    float BuildProgress);

internal sealed class CubeGrid
{
    public int Id { get; }
    public uint BodyId { get; }
    public MutableCompoundShape Shape { get; }
    public Dictionary<Vector3I, GridBlock> Blocks { get; }
    public Entity RootEntity { get; }
    public Vector3 LastPinnedPosition { get; set; }
    public float LocalBoundsRadius { get; private set; }

    public CubeGrid(
        int id,
        uint bodyId,
        MutableCompoundShape shape,
        Dictionary<Vector3I, GridBlock> blocks,
        Vector3 rootPosition,
        Entity rootEntity)
    {
        Id = id;
        BodyId = bodyId;
        Shape = shape;
        Blocks = blocks;
        RootEntity = rootEntity;
        LastPinnedPosition = rootPosition;
        RefreshLocalBounds();
    }

    public void RefreshLocalBounds()
    {
        float maximumRadius = 0f;
        foreach ((Vector3I cell, GridBlock block) in Blocks)
        {
            Vector3 center = cell.ToVector3() * CubeGridSystem.CellSize + block.LocalOffset;
            Vector3 half = block.HalfExtents;
            if (half.X <= 0f || half.Y <= 0f || half.Z <= 0f ||
                !float.IsFinite(half.X) || !float.IsFinite(half.Y) || !float.IsFinite(half.Z))
                half = new Vector3(CubeGridSystem.CellSize * 0.5f);

            float radius = center.Length() + half.Length();
            if (float.IsFinite(radius) && radius > maximumRadius)
                maximumRadius = radius;
        }

        LocalBoundsRadius = maximumRadius;
    }
}

/// <summary>
/// Compact Space Engineers-style grid. Each grid owns one Jolt MutableCompoundShape
/// and one rigid body; block edits update the compound in-place.
/// </summary>
internal sealed class CubeGridSystem : IDisposable
{
    public const float CellSize = 2f;
    private const float BlockHalfExtent = CellSize * 0.5f;

    private static readonly Vector3I[] Neighbours =
    [
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1)
    ];

    private readonly TerrainPhysicsWorld _physics;
    private readonly Arch.Core.World _entities;
    private readonly List<CubeGrid> _grids = new(16);
    private int _nextGridId;
    private long _lastTerrainRevision = -1;
    private int _supportFrame;
    private bool _disposed;

    public CubeGridSystem(TerrainPhysicsWorld physics, Arch.Core.World entities)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        _entities = entities ?? throw new ArgumentNullException(nameof(entities));
    }

    public int GridCount => _grids.Count;
    public int BlockCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _grids.Count; i++)
                total += _grids[i].Blocks.Count;
            return total;
        }
    }

    public bool ResolveVerletParticle(
        ref Vector3 worldPosition,
        float particleRadius,
        out Vector3 worldNormal)
    {
        worldNormal = Vector3.UnitY;
        if (!float.IsFinite(worldPosition.X) ||
            !float.IsFinite(worldPosition.Y) ||
            !float.IsFinite(worldPosition.Z) ||
            !float.IsFinite(particleRadius) || particleRadius <= 0f ||
            _grids.Count == 0)
            return false;

        float bestPenetration = 0f;
        Vector3 bestPosition = worldPosition;
        Vector3 bestNormal = Vector3.UnitY;

        for (int gridIndex = 0; gridIndex < _grids.Count; gridIndex++)
        {
            CubeGrid grid = _grids[gridIndex];
            GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
            float broadphaseRadius = grid.LocalBoundsRadius + particleRadius;
            if (Vector3.DistanceSquared(worldPosition, rootPosition) >
                broadphaseRadius * broadphaseRadius)
                continue;

            Quaternion inverseRotation = Quaternion.Inverse(rootRotation);
            Vector3 localPosition = Vector3.Transform(
                worldPosition - rootPosition, inverseRotation);

            foreach ((Vector3I cell, GridBlock block) in grid.Blocks)
            {
                if (block.BuildProgress < 0.5f)
                    continue;

                Vector3 center = GetBlockLocalCenter(cell, block);
                Vector3 half = GetBlockHalfExtents(block);
                Quaternion blockLocalRotation =
                    (block.Type == GridBlockType.Wedge ||
                     block.Type == GridBlockType.ArmorWedge) &&
                    block.Facing != default
                        ? RotationFromForward(block.Facing.ToVector3())
                        : Quaternion.Identity;
                Quaternion inverseBlockRotation = Quaternion.Inverse(blockLocalRotation);
                Vector3 relative = Vector3.Transform(
                    localPosition - center, inverseBlockRotation);
                Vector3 closest = Vector3.Clamp(relative, -half, half);
                Vector3 delta = relative - closest;
                float distanceSquared = delta.LengthSquared();
                Vector3 localNormal;
                Vector3 correctedLocal;
                float penetration;

                if (distanceSquared > 1e-8f)
                {
                    float distance = MathF.Sqrt(distanceSquared);
                    penetration = particleRadius - distance;
                    if (penetration <= bestPenetration)
                        continue;
                    localNormal = delta / distance;
                    correctedLocal = closest + localNormal * particleRadius;
                }
                else
                {
                    float faceX = half.X - MathF.Abs(relative.X);
                    float faceY = half.Y - MathF.Abs(relative.Y);
                    float faceZ = half.Z - MathF.Abs(relative.Z);
                    if (faceX <= faceY && faceX <= faceZ)
                    {
                        float sign = relative.X >= 0f ? 1f : -1f;
                        localNormal = new Vector3(sign, 0f, 0f);
                        correctedLocal = new Vector3(sign * (half.X + particleRadius), relative.Y, relative.Z);
                        penetration = faceX + particleRadius;
                    }
                    else if (faceY <= faceZ)
                    {
                        float sign = relative.Y >= 0f ? 1f : -1f;
                        localNormal = new Vector3(0f, sign, 0f);
                        correctedLocal = new Vector3(relative.X, sign * (half.Y + particleRadius), relative.Z);
                        penetration = faceY + particleRadius;
                    }
                    else
                    {
                        float sign = relative.Z >= 0f ? 1f : -1f;
                        localNormal = new Vector3(0f, 0f, sign);
                        correctedLocal = new Vector3(relative.X, relative.Y, sign * (half.Z + particleRadius));
                        penetration = faceZ + particleRadius;
                    }

                    if (penetration <= bestPenetration)
                        continue;
                }

                bestPenetration = penetration;
                Vector3 gridNormal = Vector3.Transform(localNormal, blockLocalRotation);
                bestNormal = Vector3.Normalize(Vector3.Transform(gridNormal, rootRotation));
                Vector3 gridCorrected = center +
                    Vector3.Transform(correctedLocal, blockLocalRotation);
                bestPosition = rootPosition + Vector3.Transform(gridCorrected, rootRotation);
            }
        }

        if (bestPenetration <= 0f)
            return false;

        worldPosition = bestPosition;
        worldNormal = bestNormal;
        return true;
    }

    public CubeGrid SpawnStarterShip(Vector3 surfacePosition, Vector3 surfaceNormal) =>
        SpawnProcedural(surfacePosition, surfaceNormal,
            ProceduralStructureClass.ShuttleFighter, seed: 20261230, partiallyBuilt: true);

    public CubeGrid SpawnProcedural(
        Vector3 surfacePosition,
        Vector3 surfaceNormal,
        ProceduralStructureClass structureClass,
        int seed,
        bool partiallyBuilt)
    {
        EnsureAlive();
        Vector3 normal = NormalizeOrUp(surfaceNormal);
        Quaternion rotation = RotationFromUp(normal);
        Dictionary<Vector3I, GridBlock> blocks =
            ProceduralShipGenerator.Generate(seed, structureClass, partiallyBuilt);
        if (blocks.Count == 0)
            throw new InvalidOperationException("Procedural grid generator returned an empty structure.");

        float lowestLocalBottom = float.PositiveInfinity;
        float colliderRadius = 14f;
        foreach ((Vector3I cell, GridBlock block) in blocks)
        {
            Vector3 local = GetBlockLocalCenter(cell, block);
            Vector3 half = GetBlockHalfExtents(block);
            lowestLocalBottom = MathF.Min(lowestLocalBottom, local.Y - half.Y);
            colliderRadius = MathF.Max(colliderRadius,
                new Vector2(local.X, local.Z).Length() + MathF.Max(half.X, half.Z) + 6f);
        }

        Vector3 root = surfacePosition - normal * lowestLocalBottom;
        _physics.EnsureTerrainCollidersAt(surfacePosition, colliderRadius, pinActorResident: true);
        CubeGrid grid = CreateGrid(blocks, root, rotation);
        TerrainDiagnostics.Grid(
            $"PROCEDURAL_GRID_SPAWNED id={grid.Id} class={structureClass} seed={seed} " +
            $"blocks={blocks.Count} minLocalBottom={lowestLocalBottom} partiallyBuilt={partiallyBuilt}");
        return grid;
    }

    public bool PlaceOrWeld(Vector3 worldPosition, Vector3 surfaceNormal, int rotationQuarterTurns)
    {
        EnsureAlive();
        CubeGrid? grid = FindGridNear(worldPosition, 14f);
        if (grid is null)
        {
            Vector3 normal = NormalizeOrUp(surfaceNormal);
            Quaternion rotation = Quaternion.Normalize(
                RotationFromUp(normal) *
                Quaternion.CreateFromAxisAngle(normal, rotationQuarterTurns * MathF.PI * 0.5f));
            _physics.EnsureTerrainCollidersAt(worldPosition, 14f, pinActorResident: true);
            var initial = new Dictionary<Vector3I, GridBlock>(1)
            {
                [new Vector3I(0, 0, 0)] = new GridBlock(
                    GridBlockType.FrameScaffold, 100f, 0f, 0)
            };
            grid = CreateGrid(initial, worldPosition + normal * BlockHalfExtent, rotation);
            TerrainDiagnostics.Grid($"BLOCK_PLACED grid={grid.Id} cell=(0,0,0) type=FrameScaffold progress=0");
            return true;
        }

        GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
        Quaternion inverse = Quaternion.Inverse(rootRotation);
        Vector3 localHit = Vector3.Transform(worldPosition - rootPosition, inverse);
        Vector3 localNormal = Vector3.Transform(NormalizeOrUp(surfaceNormal), inverse);

        Vector3I nearest = default;
        float nearestDistance = float.PositiveInfinity;
        foreach (Vector3I cell in grid.Blocks.Keys)
        {
            Vector3 center = GetBlockLocalCenter(cell, grid.Blocks[cell]);
            float distance = Vector3.DistanceSquared(center, localHit);
            if (distance >= nearestDistance)
                continue;
            nearestDistance = distance;
            nearest = cell;
        }

        if (nearestDistance <= 1.8f * 1.8f &&
            grid.Blocks.TryGetValue(nearest, out GridBlock existing) &&
            existing.BuildProgress < 1f)
        {
            existing.BuildProgress = MathF.Min(1f, existing.BuildProgress + 0.25f);
            if (existing.BuildProgress >= 0.5f &&
                existing.Type == GridBlockType.FrameScaffold)
                existing.Type = GridBlockType.ArmorBlock;
            grid.Blocks[nearest] = existing;
            TerrainDiagnostics.Grid($"BLOCK_WELDED grid={grid.Id} cell={nearest} progress={existing.BuildProgress:0.##}");
            return true;
        }

        Vector3I face = DominantFace(localNormal);
        Vector3I targetCell = nearest + face;
        if (grid.Blocks.ContainsKey(targetCell))
        {
            bool found = false;
            for (int i = 0; i < Neighbours.Length; i++)
            {
                Vector3I candidate = nearest + Neighbours[i];
                if (grid.Blocks.ContainsKey(candidate))
                    continue;
                targetCell = candidate;
                found = true;
                break;
            }
            if (!found)
                return false;
        }

        Vector3 localCenter = targetCell.ToVector3() * CellSize;
        int shapeIndex = checked((int)_physics.AddGridSubShape(
            grid.BodyId,
            grid.Shape,
            localCenter,
            new Vector3(BlockHalfExtent),
            checked((uint)grid.Blocks.Count)));
        grid.Blocks.Add(
            targetCell,
            new GridBlock(GridBlockType.FrameScaffold, 100f, 0f, shapeIndex));
        grid.RefreshLocalBounds();
        TerrainDiagnostics.Grid($"BLOCK_PLACED grid={grid.Id} cell={targetCell} type=FrameScaffold " +
            $"progress=0 shapeIndex={shapeIndex}");
        return true;
    }


    public bool DamageNearestBlock(Vector3 worldPosition, float damage)
    {
        if (damage <= 0f)
            return false;

        CubeGrid? bestGrid = null;
        Vector3I bestCell = default;
        float bestDistance = 4f * 4f;

        for (int gridIndex = 0; gridIndex < _grids.Count; gridIndex++)
        {
            CubeGrid grid = _grids[gridIndex];
            GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
            Quaternion inverse = Quaternion.Inverse(rootRotation);
            Vector3 local = Vector3.Transform(worldPosition - rootPosition, inverse);
            foreach (Vector3I cell in grid.Blocks.Keys)
            {
                float distance = Vector3.DistanceSquared(
                    GetBlockLocalCenter(cell, grid.Blocks[cell]), local);
                if (distance >= bestDistance)
                    continue;
                bestDistance = distance;
                bestGrid = grid;
                bestCell = cell;
            }
        }

        if (bestGrid is null || !bestGrid.Blocks.TryGetValue(bestCell, out GridBlock block))
            return false;

        block.Hp = MathF.Max(0f, block.Hp - damage);
        bestGrid.Blocks[bestCell] = block;
        TerrainDiagnostics.Grid(
            $"BLOCK_DAMAGED grid={bestGrid.Id} cell={bestCell} damage={damage:0.##} hp={block.Hp:0.##}");
        if (block.Hp <= 0f)
            RemoveBlock(bestGrid, bestCell);
        return true;
    }

    public bool RemoveNearestBlock(Vector3 worldPosition, float maximumDistance = 4f)
    {
        EnsureAlive();
        CubeGrid? bestGrid = null;
        Vector3I bestCell = default;
        float bestDistance = maximumDistance * maximumDistance;

        for (int gridIndex = 0; gridIndex < _grids.Count; gridIndex++)
        {
            CubeGrid grid = _grids[gridIndex];
            GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
            Quaternion inverse = Quaternion.Inverse(rootRotation);
            Vector3 local = Vector3.Transform(worldPosition - rootPosition, inverse);

            foreach (Vector3I cell in grid.Blocks.Keys)
            {
                float distance = Vector3.DistanceSquared(
                    GetBlockLocalCenter(cell, grid.Blocks[cell]), local);
                if (distance >= bestDistance)
                    continue;
                bestDistance = distance;
                bestGrid = grid;
                bestCell = cell;
            }
        }

        if (bestGrid is null)
            return false;

        RemoveBlock(bestGrid, bestCell);
        return true;
    }

    public bool TryGetNearestScaffold(Vector3 worldPosition, out GridBuildTarget target)
    {
        CubeGrid? bestGrid = null;
        Vector3I bestCell = default;
        Vector3 bestPosition = default;
        float bestDistance = float.PositiveInfinity;
        float bestProgress = 1f;

        for (int gridIndex = 0; gridIndex < _grids.Count; gridIndex++)
        {
            CubeGrid grid = _grids[gridIndex];
            GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
            foreach ((Vector3I cell, GridBlock block) in grid.Blocks)
            {
                if (block.BuildProgress >= 1f || block.Hp <= 0f)
                    continue;
                Vector3 local = GetBlockLocalCenter(cell, block);
                Vector3 world = rootPosition + Vector3.Transform(local, rootRotation);
                float distance = Vector3.DistanceSquared(worldPosition, world);
                if (distance >= bestDistance)
                    continue;
                bestDistance = distance;
                bestGrid = grid;
                bestCell = cell;
                bestPosition = world;
                bestProgress = block.BuildProgress;
            }
        }

        if (bestGrid is null)
        {
            target = default;
            return false;
        }

        target = new GridBuildTarget(
            bestGrid.Id, bestCell, bestPosition, bestProgress);
        return true;
    }

    public bool AdvanceBuild(
        int gridId,
        Vector3I cell,
        float deltaTime,
        out float progress,
        out Vector3 worldPosition)
    {
        CubeGrid? grid = FindGrid(gridId);
        if (grid is null || !grid.Blocks.TryGetValue(cell, out GridBlock block))
        {
            progress = 1f;
            worldPosition = default;
            return false;
        }

        block.BuildProgress = Math.Clamp(
            block.BuildProgress + 0.25f * MathF.Max(0f, deltaTime), 0f, 1f);
        if (block.BuildProgress >= 0.5f &&
            block.Type == GridBlockType.FrameScaffold)
            block.Type = GridBlockType.ArmorBlock;
        grid.Blocks[cell] = block;

        GetGridTransform(grid, out Vector3 root, out Quaternion rotation);
        worldPosition = root + Vector3.Transform(GetBlockLocalCenter(cell, block), rotation);
        progress = block.BuildProgress;
        return true;
    }

    public void RefreshTerrainSupport()
    {
        SyncGridEntities();
        long revision = _physics.TerrainColliderRevision;
        _supportFrame++;
        if (_lastTerrainRevision == revision && (_supportFrame % 15) != 0)
            return;
        _lastTerrainRevision = revision;
        for (int i = 0; i < _grids.Count; i++)
            RefreshGridSupport(_grids[i]);
    }

    public void RefreshTerrainSupport(in TerrainSampleBounds changedBounds)
    {
        if (changedBounds.IsEmpty)
            return;
        SyncGridEntities();
        _physics.GetWorldBounds(
            changedBounds, BlockHalfExtent + 3f,
            out Vector3 minimum, out Vector3 maximum);
        for (int i = 0; i < _grids.Count; i++)
        {
            CubeGrid grid = _grids[i];
            _physics.GetBodyTransform(grid.BodyId, out Vector3 position, out Quaternion rotation);
            if (GridIntersectsBounds(grid, position, rotation, minimum, maximum))
                RefreshGridSupport(grid, position, rotation);
        }

        _lastTerrainRevision = _physics.TerrainColliderRevision;
    }

    private bool GridIntersectsBounds(
        CubeGrid grid, Vector3 rootPosition, Quaternion rootRotation,
        Vector3 minimum, Vector3 maximum)
    {
        foreach ((Vector3I cell, GridBlock block) in grid.Blocks)
        {
            Vector3 worldCenter = rootPosition +
                Vector3.Transform(GetBlockLocalCenter(cell, block), rootRotation);
            Vector3 half = GetBlockHalfExtents(block);
            if (worldCenter.X + half.X >= minimum.X &&
                worldCenter.X - half.X <= maximum.X &&
                worldCenter.Y + half.Y >= minimum.Y &&
                worldCenter.Y - half.Y <= maximum.Y &&
                worldCenter.Z + half.Z >= minimum.Z &&
                worldCenter.Z - half.Z <= maximum.Z)
                return true;
        }
        return false;
    }

    private void RefreshGridSupport(CubeGrid grid)
    {
        _physics.GetBodyTransform(grid.BodyId, out Vector3 position, out Quaternion rotation);
        RefreshGridSupport(grid, position, rotation);
    }

    private void RefreshGridSupport(CubeGrid grid, Vector3 position, Quaternion rotation)
    {
        Vector3[] centers = GetLocalCenters(grid);
        bool hasContact = _physics.HasGridTerrainContact(centers, position, rotation);
        if (!hasContact && _physics.IsGridBodyStatic(grid.BodyId))
        {
            _physics.SetGridBodyDynamic(grid.BodyId);
            TerrainDiagnostics.Grid(
                $"GRID_SUPPORT_LOST id={grid.Id} body={grid.BodyId} blocks={grid.Blocks.Count} reason=terrain-edit");
        }
        else if (hasContact && !_physics.IsGridBodyStatic(grid.BodyId))
        {
            _physics.TrySetGridBodyStatic(grid.BodyId);
        }
    }

    public int CollectRenderInstances(
        Span<EntityRenderData> destination,
        ModelAssetCatalog models)
    {
        int count = 0;
        for (int gridIndex = 0; gridIndex < _grids.Count; gridIndex++)
        {
            CubeGrid grid = _grids[gridIndex];
            ref WorldTransform rootTransform = ref grid.RootEntity.Get<WorldTransform>();
            Vector3 rootPosition = rootTransform.Position;
            Quaternion rootRotation = rootTransform.Rotation;

            foreach ((Vector3I cell, GridBlock block) in grid.Blocks)
            {
                Vector3 localCenter = GetBlockLocalCenter(cell, block);
                Vector3 worldCenter = rootPosition + Vector3.Transform(localCenter, rootRotation);
                if (block.BuildProgress < 0.5f)
                {
                    AppendScaffold(destination, ref count, worldCenter, rootRotation, grid.RootEntity.Id, cell);
                    continue;
                }

                if (count >= destination.Length)
                    return count;

                Quaternion blockRotation = rootRotation;
                if ((block.Type == GridBlockType.Thruster ||
                     block.Type == GridBlockType.Wedge ||
                     block.Type == GridBlockType.ArmorWedge) &&
                    block.Facing != default)
                    blockRotation = Quaternion.Normalize(
                        rootRotation * RotationFromForward(block.Facing.ToVector3()));

                int meshType = models.GetMeshTypeForBlock(block.Type);
                float progress = Math.Clamp((block.BuildProgress - 0.5f) * 2f, 0f, 1f);
                Vector4 baseColor = Vector4.Lerp(
                    new Vector4(0.18f, 0.66f, 0.76f, 1f),
                    ColorFor(block.Type),
                    progress);

                destination[count++] = new EntityRenderData(
                    worldCenter,
                    blockRotation,
                    GetBlockHalfExtents(block) * 0.998f,
                    baseColor,
                    meshType,
                    0,
                    unchecked((uint)grid.RootEntity.Id),
                    CellHash(cell));
            }
        }

        return count;
    }

    private void AppendScaffold(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 center,
        Quaternion rotation,
        int gridId,
        Vector3I cell)
    {
        const float edge = 0.045f;
        const float extent = BlockHalfExtent * 0.84f;
        float halfLength = extent - edge;

        for (int axis = 0; axis < 3; axis++)
        for (int a = -1; a <= 1; a += 2)
        for (int b = -1; b <= 1; b += 2)
        {
            if (count >= output.Length)
                return;

            Vector3 offset = axis switch
            {
                0 => new Vector3(0f, a * extent, b * extent),
                1 => new Vector3(a * extent, 0f, b * extent),
                _ => new Vector3(a * extent, b * extent, 0f)
            };
            Vector3 half = axis switch
            {
                0 => new Vector3(halfLength, edge, edge),
                1 => new Vector3(edge, halfLength, edge),
                _ => new Vector3(edge, edge, halfLength)
            };

            output[count++] = new EntityRenderData(
                center + Vector3.Transform(offset, rotation),
                rotation,
                half,
                new Vector4(0.32f, 0.72f, 0.88f, 1f),
                0,
                0,
                unchecked((uint)gridId),
                CellHash(cell) + checked((uint)(axis * 4 + (a > 0 ? 2 : 0) + (b > 0 ? 1 : 0))));
        }
    }

    private static Quaternion RotationFromForward(Vector3 direction)
    {
        Vector3 forward = direction.LengthSquared() > 1e-8f
            ? Vector3.Normalize(direction)
            : Vector3.UnitZ;
        float dot = Math.Clamp(Vector3.Dot(Vector3.UnitZ, forward), -1f, 1f);
        if (dot > 0.9999f)
            return Quaternion.Identity;
        if (dot < -0.9999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        return Quaternion.CreateFromAxisAngle(
            Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, forward)),
            MathF.Acos(dot));
    }

    private CubeGrid CreateGrid(
        Dictionary<Vector3I, GridBlock> blocks,
        Vector3 rootPosition,
        Quaternion rootRotation,
        bool forceDynamic = false)
    {
        if (blocks.Count == 0)
            throw new ArgumentException("Cannot create an empty CubeGrid.", nameof(blocks));

        Vector3[] centers = new Vector3[blocks.Count];
        bool[] wedgeBlocks = new bool[blocks.Count];
        Quaternion[] localRotations = new Quaternion[blocks.Count];
        Vector3[] blockHalfExtents = new Vector3[blocks.Count];
        int cursor = 0;
        foreach ((Vector3I cell, GridBlock block) in blocks)
        {
            centers[cursor] = GetBlockLocalCenter(cell, block);
            wedgeBlocks[cursor] =
                block.Type == GridBlockType.Wedge || block.Type == GridBlockType.ArmorWedge;
            localRotations[cursor] =
                wedgeBlocks[cursor] && block.Facing != default
                    ? RotationFromForward(block.Facing.ToVector3())
                    : Quaternion.Identity;
            blockHalfExtents[cursor] = GetBlockHalfExtents(block);
            cursor++;
        }
        MutableCompoundShape shape = _physics.CreateGridShape(
            centers, wedgeBlocks, localRotations, blockHalfExtents, new Vector3(BlockHalfExtent));
        uint bodyId = uint.MaxValue;
        Entity rootEntity = default;
        bool rootCreated = false;
        try
        {
            MotionType motion = !forceDynamic && _physics.HasGridTerrainContact(
                centers, rootPosition, rootRotation)
                ? MotionType.Static
                : MotionType.Dynamic;
            bodyId = _physics.CreateGridBody(
                shape, blocks.Count, rootPosition, rootRotation, motion);
            if (bodyId == uint.MaxValue)
                throw new InvalidOperationException("Jolt could not allocate a CubeGrid body.");

            rootEntity = _entities.Create(
                new WorldTransform(rootPosition, Quaternion.Normalize(rootRotation), Vector3.One),
                new PhysicsBodyLink(bodyId, motion == MotionType.Dynamic));
            rootCreated = true;

            int index = 0;
            var normalized = new Dictionary<Vector3I, GridBlock>(blocks.Count);
            foreach ((Vector3I cell, GridBlock block) in blocks)
            {
                GridBlock current = block;
                current.ShapeIndex = index++;
                normalized.Add(cell, current);
            }

            var grid = new CubeGrid(
                ++_nextGridId, bodyId, shape, normalized, rootPosition, rootEntity);
            _grids.Add(grid);
            TerrainDiagnostics.Grid($"GRID_CREATED id={grid.Id} blocks={grid.Blocks.Count} " +
                $"cellSize={CellSize:0.##}m body={grid.BodyId} " +
                $"static={_physics.IsGridBodyStatic(grid.BodyId)}");
            return grid;
        }
        catch
        {
            if (rootCreated)
                _entities.Destroy(rootEntity);
            if (bodyId != uint.MaxValue)
                _physics.DestroyGridBody(bodyId, shape);
            else
                shape.Dispose();
            throw;
        }
    }

    private void RemoveBlock(CubeGrid grid, Vector3I cell)
    {
        if (!grid.Blocks.TryGetValue(cell, out GridBlock block))
            return;
        if (!_physics.RemoveGridSubShape(
                grid.BodyId, grid.Shape, checked((uint)block.ShapeIndex)))
            return;

        grid.Blocks.Remove(cell);
        grid.RefreshLocalBounds();
        foreach (Vector3I key in grid.Blocks.Keys.ToArray())
        {
            GridBlock item = grid.Blocks[key];
            if (item.ShapeIndex > block.ShapeIndex)
            {
                item.ShapeIndex--;
                grid.Blocks[key] = item;
            }
        }

        TerrainDiagnostics.Grid($"BLOCK_REMOVED grid={grid.Id} cell={cell} hp={block.Hp:0.##}");

        if (grid.Blocks.Count == 0)
        {
            _grids.Remove(grid);
            _entities.Destroy(grid.RootEntity);
            _physics.DestroyGridBody(grid.BodyId, grid.Shape);
            return;
        }

        List<List<Vector3I>> components = FindComponents(grid.Blocks);
        if (components.Count <= 1)
            return;

        GetGridTransform(grid, out Vector3 rootPosition, out Quaternion rootRotation);
        var fragments = new List<CubeGrid>(components.Count);
        for (int i = 0; i < components.Count; i++)
        {
            var part = new Dictionary<Vector3I, GridBlock>(components[i].Count);
            for (int j = 0; j < components[i].Count; j++)
            {
                Vector3I key = components[i][j];
                part.Add(key, grid.Blocks[key]);
            }
            fragments.Add(CreateGrid(part, rootPosition, rootRotation, forceDynamic: true));
        }

        _grids.Remove(grid);
        _entities.Destroy(grid.RootEntity);
        _physics.DestroyGridBody(grid.BodyId, grid.Shape);
        TerrainDiagnostics.Grid($"GRID_SPLIT source={grid.Id} fragments={fragments.Count} " +
            $"sizes={string.Join(",", fragments.Select(static item => item.Blocks.Count))}");
    }

    private static List<List<Vector3I>> FindComponents(Dictionary<Vector3I, GridBlock> blocks)
    {
        var components = new List<List<Vector3I>>(4);
        var visited = new HashSet<Vector3I>();
        var queue = new Queue<Vector3I>();

        foreach (Vector3I start in blocks.Keys)
        {
            if (!visited.Add(start))
                continue;

            var component = new List<Vector3I>(8);
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                Vector3I current = queue.Dequeue();
                component.Add(current);
                for (int i = 0; i < Neighbours.Length; i++)
                {
                    Vector3I next = current + Neighbours[i];
                    if (blocks.ContainsKey(next) && visited.Add(next))
                        queue.Enqueue(next);
                }
            }
            components.Add(component);
        }

        return components;
    }

    private CubeGrid? FindGridNear(Vector3 worldPosition, float maximumDistance)
    {
        float maxDistanceSquared = maximumDistance * maximumDistance;
        CubeGrid? best = null;
        float bestDistance = maxDistanceSquared;
        for (int i = 0; i < _grids.Count; i++)
        {
            CubeGrid grid = _grids[i];
            GetGridTransform(grid, out Vector3 position, out _);
            float distance = Vector3.DistanceSquared(position, worldPosition);
            if (distance >= bestDistance)
                continue;
            bestDistance = distance;
            best = grid;
        }
        return best;
    }

    private CubeGrid? FindGrid(int gridId)
    {
        for (int i = 0; i < _grids.Count; i++)
            if (_grids[i].Id == gridId)
                return _grids[i];
        return null;
    }

    private void GetGridTransform(
        CubeGrid grid,
        out Vector3 position,
        out Quaternion rotation) =>
        _physics.GetBodyTransform(grid.BodyId, out position, out rotation);

    private static Vector3 GetBlockLocalCenter(Vector3I cell, GridBlock block) =>
        cell.ToVector3() * CellSize + block.LocalOffset;

    private static Vector3 GetBlockHalfExtents(GridBlock block)
    {
        Vector3 value = block.HalfExtents;
        return value.X > 0f && value.Y > 0f && value.Z > 0f &&
               float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z)
            ? value
            : new Vector3(BlockHalfExtent);
    }

    private static Vector3[] GetLocalCenters(CubeGrid grid)
    {
        var centers = new Vector3[grid.Blocks.Count];
        int i = 0;
        foreach ((Vector3I cell, GridBlock block) in grid.Blocks)
            centers[i++] = GetBlockLocalCenter(cell, block);
        return centers;
    }

    private static Vector3I DominantFace(Vector3 normal)
    {
        Vector3 abs = Vector3.Abs(normal);
        if (abs.X >= abs.Y && abs.X >= abs.Z)
            return new Vector3I(Math.Sign(normal.X), 0, 0);
        if (abs.Y >= abs.Z)
            return new Vector3I(0, Math.Sign(normal.Y), 0);
        return new Vector3I(0, 0, Math.Sign(normal.Z));
    }

    private static uint CellHash(Vector3I cell) =>
        unchecked((uint)HashCode.Combine(cell.X, cell.Y, cell.Z));

    private static Vector4 ColorFor(GridBlockType type) => type switch
    {
        GridBlockType.Thruster => new Vector4(0.94f, 0.38f, 0.16f, 1f),
        GridBlockType.Reactor or GridBlockType.ReactorCore =>
            new Vector4(0.20f, 0.78f, 0.63f, 1f),
        GridBlockType.Storage or GridBlockType.CargoRack =>
            new Vector4(0.58f, 0.62f, 0.72f, 1f),
        GridBlockType.FrameScaffold => new Vector4(0.32f, 0.72f, 0.88f, 1f),
        GridBlockType.Cockpit or GridBlockType.CockpitGlass =>
            new Vector4(0.10f, 0.78f, 0.98f, 1f),
        GridBlockType.InteriorConsole => new Vector4(0.96f, 0.43f, 0.10f, 1f),
        GridBlockType.DeckFloor => new Vector4(0.23f, 0.28f, 0.32f, 1f),
        GridBlockType.BulkheadWall => new Vector4(0.34f, 0.39f, 0.43f, 1f),
        GridBlockType.HullCeiling => new Vector4(0.42f, 0.46f, 0.49f, 1f),
        GridBlockType.ArmorWedge or GridBlockType.Wedge =>
            new Vector4(0.46f, 0.52f, 0.58f, 1f),
        _ => new Vector4(0.42f, 0.52f, 0.62f, 1f)
    };

    private static Vector3 NormalizeOrUp(Vector3 value) =>
        value.LengthSquared() > 1e-8f ? Vector3.Normalize(value) : Vector3.UnitY;

    private static Quaternion RotationFromUp(Vector3 normal)
    {
        Vector3 up = NormalizeOrUp(normal);
        float dot = Vector3.Dot(Vector3.UnitY, up);
        if (dot > 0.9999f)
            return Quaternion.Identity;
        if (dot < -0.9999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, up));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(Math.Clamp(dot, -1f, 1f)));
    }


    private void SyncGridEntities()
    {
        for (int i = 0; i < _grids.Count; i++)
        {
            CubeGrid grid = _grids[i];
            _physics.GetBodyTransform(grid.BodyId, out Vector3 position, out Quaternion rotation);
            ref WorldTransform transform = ref grid.RootEntity.Get<WorldTransform>();
            transform.Position = position;
            transform.Rotation = rotation;
            transform.Scale = Vector3.One;

            ref PhysicsBodyLink physicsLink = ref grid.RootEntity.Get<PhysicsBodyLink>();
            physicsLink.BodyId = grid.BodyId;
            physicsLink.IsDynamic = !_physics.IsGridBodyStatic(grid.BodyId);
        }
    }

    private void EnsureAlive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int i = _grids.Count - 1; i >= 0; i--)
        {
            CubeGrid grid = _grids[i];
            _entities.Destroy(grid.RootEntity);
            _physics.DestroyGridBody(grid.BodyId, grid.Shape);
        }
        _grids.Clear();
        _physics.ClearActorTerrainPins();
    }
}
