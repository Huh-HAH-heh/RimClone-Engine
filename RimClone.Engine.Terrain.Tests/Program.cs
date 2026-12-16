using System.Diagnostics;
using System.Numerics;

using RimClone.Camera.Core;
using RimClone.Engine.Terrain;

int passed = 0;

void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"FAIL {name}");

    passed++;
    Console.WriteLine($"PASS {name}");
}

var movementCamera = new CameraController(
    new CameraState(0f, 0.92f, 32f, Vector3.Zero));
movementCamera.Update(
    new CameraInput(
        new Vector2(0f, -1f), Vector2.Zero, Vector2.Zero,
        0f, 0f, 900f, false),
    1f / 60f);
Check(movementCamera.Target.Target.Z < 0f,
    "W moves toward negative Z at yaw zero");

movementCamera.SetImmediate(new CameraState(0f, 0.92f, 32f, Vector3.Zero));
movementCamera.Update(
    new CameraInput(
        new Vector2(0f, 1f), Vector2.Zero, Vector2.Zero,
        0f, 0f, 900f, false),
    1f / 60f);
Check(movementCamera.Target.Target.Z > 0f,
    "S moves toward positive Z at yaw zero");

movementCamera.SetImmediate(new CameraState(0f, 0.92f, 32f, Vector3.Zero));
movementCamera.Update(
    new CameraInput(
        Vector2.Zero, Vector2.Zero, new Vector2(0f, 10f),
        0f, 0f, 900f, false),
    1f / 60f);
Check(movementCamera.Target.Target.Z < 0f,
    "Camera pan follows the projected screen-up direction");

Check(TerrainRaycaster.IsVisibleAtSectionHeight(0f, 35f) &&
      TerrainRaycaster.IsVisibleAtSectionHeight(35f, 35f) &&
      !TerrainRaycaster.IsVisibleAtSectionHeight(35.01f, 35f),
    "Horizontal section keeps the lower volume and discards geometry above the Y plane");

static int ToSample(float meters) =>
    (int)MathF.Round(meters / TerrainGrid.SampleSpacingMeters);

static short[] CreateBaseBlock(
    TerrainWorldData world,
    int blockX,
    int blockY,
    int blockZ,
    int islandMinX,
    int islandMaxX,
    int islandMinY,
    int islandMaxY,
    int islandMinZ,
    int islandMaxZ)
{
    const int side = TerrainGrid.StorageBlockSize;
    var values = new short[side * side * side];

    int originX = blockX * side;
    int originY = blockY * side;
    int originZ = blockZ * side;

    for (int z = 0; z < side; z++)
    for (int y = 0; y < side; y++)
    for (int x = 0; x < side; x++)
    {
        int worldX = originX + x;
        int worldY = originY + y;
        int worldZ = originZ + z;
        int index = x + y * side + z * side * side;

        values[index] = TerrainWorldData.QuantizeDensity(
            world.GetBaseDensity(worldX, worldY, worldZ));

        if (worldX >= islandMinX && worldX <= islandMaxX &&
            worldY >= islandMinY && worldY <= islandMaxY &&
            worldZ >= islandMinZ && worldZ <= islandMaxZ)
            values[index] = TerrainWorldData.QuantizeDensity(1f);
    }

    return values;
}

static TerrainSurfacePacket? BuildReferenceMesh(
    TerrainWorldData world,
    TerrainChunkCoord tile,
    string label)
{
    long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
    long started = Stopwatch.GetTimestamp();
    TerrainSurfacePacket? packet = TerrainChunkMesher.Build(
        world.CaptureTile(tile), tile);
    double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

    Console.WriteLine(
        $"REFERENCE {label} tile={tile} vertices={packet?.Positions.Length ?? 0} " +
        $"triangles={packet?.TriangleCount ?? 0} elapsed={elapsedMs:0.###}ms " +
        $"allocated={allocatedBytes:N0}B");

    return packet;
}

var world = new TerrainWorldData(
    widthSamples: 10_001,
    heightSamples: 501,
    depthSamples: 10_001,
    originMeters: new Vector3(-1_000f, 0f, -1_000f));

var bottomBounds = new TerrainSampleBounds(0, 0, 0, 16, 4, 16);
TerrainNodeSummary bottomSummary = TerrainFieldBounds.Classify(
    world, new TerrainSourceNodeKey(0, 0, 0, 4), bottomBounds);
Check(bottomSummary.Classification == TerrainNodeClassification.ProvenSolid,
    "Global lower bound proves solid outside cave gates");
Check(world.GetDensity(0, 4, 0) > 0f,
    "Lower-bound proof agrees with source samples");

var topBounds = new TerrainSampleBounds(0, 497, 0, 16, 500, 16);
TerrainNodeSummary topSummary = TerrainFieldBounds.Classify(
    world, new TerrainSourceNodeKey(0, 497, 0, 2), topBounds);
Check(topSummary.Classification == TerrainNodeClassification.ProvenAir,
    "Global upper bound proves air");
Check(world.GetDensity(0, 497, 0) < 0f,
    "Upper-bound proof agrees with source samples");

var solidTree = TerrainSourceHierarchy.Build(
    world, bottomBounds, maxNodeCount: 64, minimumLevel: 0);
Check(solidTree.Leaves.Length == 1 &&
      solidTree.Statistics.ProvenSolidLeaves == 1,
    "Uniform solid volume collapses to one hierarchy leaf");

var surfaceBounds = new TerrainSampleBounds(0, 150, 0, 64, 220, 64);
var surfaceTree = TerrainSourceHierarchy.Build(
    world, surfaceBounds, maxNodeCount: 4_096, minimumLevel: 4);
Check(surfaceTree.Leaves.Length > 1 &&
      surfaceTree.Statistics.SurfaceCandidateLeaves > 0,
    "Unbounded landform band refines instead of being discarded");
Check(!surfaceTree.IsStale,
    "Hierarchy build reports a stable source revision");
Check(surfaceTree.Leaves.All(node =>
          node.Key.X % node.Key.IntervalSize == 0 &&
          node.Key.Y % node.Key.IntervalSize == 0 &&
          node.Key.Z % node.Key.IntervalSize == 0),
    "Hierarchy node addresses stay globally aligned");

var budgetTree = TerrainSourceHierarchy.Build(
    world, surfaceBounds, maxNodeCount: 2, minimumLevel: 0);
Check(budgetTree.Statistics.BudgetLimitedLeaves > 0 &&
      budgetTree.Leaves.Any(node =>
          (node.RefinementReason & TerrainNodeRefinementReason.NodeBudget) != 0),
    "Node budget leaves an explicit conservative fallback");

float centerX = world.WidthMeters * 0.5f;
float centerZ = world.DepthMeters * 0.5f;
int caveX = ToSample(centerX - 735f);
int caveY = ToSample(31f);
int caveZ = ToSample(centerZ + 12f);

var caveBounds = new TerrainSampleBounds(
    caveX - 32, caveY - 16, caveZ - 32,
    caveX + 32, caveY + 16, caveZ + 32);
TerrainNodeSummary caveSummary = TerrainFieldBounds.Classify(
    world, new TerrainSourceNodeKey(caveBounds.MinX, caveBounds.MinY, caveBounds.MinZ, 6),
    caveBounds);
Check(caveSummary.Classification == TerrainNodeClassification.Uncertain &&
      (caveSummary.RefinementReason & TerrainNodeRefinementReason.PotentialCave) != 0,
    "Lower through-gallery AABB forces refinement");
Check(world.GetDensity(caveX, caveY, caveZ) < 0f,
    "Reference sample lies inside the authored lower tunnel");

var caveTree = TerrainSourceHierarchy.Build(
    world, caveBounds, maxNodeCount: 4_096, minimumLevel: 3);
Check(caveTree.Leaves.Any(node =>
          (node.RefinementReason & TerrainNodeRefinementReason.PotentialCave) != 0),
    "Cave feature survives hierarchy subdivision");

int cliffX = ToSample(centerX);
int cliffY = ToSample(80f);
int cliffZ = ToSample(centerZ);
var cliffBounds = new TerrainSampleBounds(
    cliffX - 8, cliffY - 8, cliffZ - 8,
    cliffX + 8, cliffY + 8, cliffZ + 8);
TerrainNodeSummary cliffSummary = TerrainFieldBounds.Classify(
    world, new TerrainSourceNodeKey(cliffBounds.MinX, cliffBounds.MinY, cliffBounds.MinZ, 4),
    cliffBounds);
Check((cliffSummary.RefinementReason & TerrainNodeRefinementReason.PotentialCliff) != 0,
    "Cliff feature is explicitly identified as a refinement reason");

int surfaceY = 0;
while (surfaceY < world.HeightSamples - 1 && world.GetDensity(0, surfaceY, 0) > 0f)
    surfaceY++;
TerrainChunkCoord surfaceTile = new(
    0, surfaceY / TerrainGrid.RenderTileCells, 0);
TerrainSurfacePacket? surfacePacket = BuildReferenceMesh(
    world, surfaceTile, "procedural-surface");
Check(surfacePacket is { TriangleCount: > 0 },
    "Uniform Surface Nets reference captures a surface crossing");

// The tile containing the centerline may be fully inside the air volume.
TerrainChunkCoord caveTile = new(
    caveX / TerrainGrid.RenderTileCells,
    caveY / TerrainGrid.RenderTileCells,
    caveZ / TerrainGrid.RenderTileCells + 1);
TerrainSurfacePacket? cavePacket = BuildReferenceMesh(
    world, caveTile, "lower-through-tunnel");
Check(cavePacket is { TriangleCount: > 0 },
    "Uniform Surface Nets reference captures tunnel walls");

const int islandMinX = 14;
const int islandMaxX = 18;
const int islandMinY = 344;
const int islandMaxY = 348;
const int islandMinZ = 37;
const int islandMaxZ = 42;

short[] leftPage = CreateBaseBlock(
    world, 0, 21, 2,
    islandMinX, islandMaxX, islandMinY, islandMaxY, islandMinZ, islandMaxZ);
short[] rightPage = CreateBaseBlock(
    world, 1, 21, 2,
    islandMinX, islandMaxX, islandMinY, islandMaxY, islandMinZ, islandMaxZ);

world.LoadBlock(0, 21, 2, leftPage,
    ReadOnlySpan<ushort>.Empty, ReadOnlySpan<ushort>.Empty);
world.LoadBlock(1, 21, 2, rightPage,
    ReadOnlySpan<ushort>.Empty, ReadOnlySpan<ushort>.Empty);

Check(world.GetDensity(15, 346, 39) > 0f &&
      world.GetDensity(16, 346, 39) > 0f,
    "Detached solid crosses the 16-sample storage-page boundary");

var editedBounds = new TerrainSampleBounds(
    islandMinX, islandMinY, islandMinZ,
    islandMaxX, islandMaxY, islandMaxZ);
TerrainNodeSummary editedSummary = TerrainFieldBounds.Classify(
    world,
    new TerrainSourceNodeKey(islandMinX, islandMinY, islandMinZ, 3),
    editedBounds);
Check(editedSummary.Classification == TerrainNodeClassification.Uncertain &&
      (editedSummary.RefinementReason & TerrainNodeRefinementReason.EditedData) != 0,
    "Edited sparse pages cannot be pruned by procedural bounds");

TerrainChunkCoord islandTile = new(0, 10, 1);
TerrainSurfacePacket? islandPacket = BuildReferenceMesh(
    world, islandTile, "detached-solid-across-pages");
Check(islandPacket is { TriangleCount: > 0 },
    "Reference mesher retains a detached edited solid");

Console.WriteLine(
    $"PASS ALL {passed} checks; surfaceLeaves={surfaceTree.Leaves.Length}; " +
    $"caveLeaves={caveTree.Leaves.Length}; budgetFallbacks={budgetTree.Statistics.BudgetLimitedLeaves}");
