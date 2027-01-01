using System.Diagnostics;
using System.Numerics;
using System.Text;

using Arch.Core;
using Arch.Core.Extensions;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Simulation;

using RimClone.Camera.Core;
using RimClone.Engine.Graphics;
using RimClone.Engine.Terrain;
using RimClone.Engine.WorldEnvironment;

int passed = 0;

void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"FAIL {name}");

    passed++;
    Console.WriteLine($"PASS {name}");
}

var structureBlueprint = StructureBlueprintGenerator.CreateDefault();
var robotBlueprint = UnitBlueprintGenerator.CreateRobot();
Check(structureBlueprint.Nodes.Length >= 10 &&
      structureBlueprint.Nodes.Count(static node => node.IsAnchor) == 1 &&
      structureBlueprint.Links.Any(static link => link.NodeA == 0 || link.NodeB == 0),
    "Procedural structure blueprint has one foundation anchor and connected structural nodes");
Check(robotBlueprint.Nodes.Length >= 8 &&
      robotBlueprint.Nodes.Count(static node => node.IsAnchor) == 1 &&
      robotBlueprint.Nodes[0].IsAnchor &&
      robotBlueprint.Nodes.Any(static node => node.Primitive == BlueprintPrimitive.Capsule) &&
      robotBlueprint.Nodes.Any(static node => node.Primitive == BlueprintPrimitive.Cylinder),
    "Procedural robot blueprint has an anchored torso and capsule-based articulated modules");

using (Arch.Core.World ecsWorld = Arch.Core.World.Create())
{
    Entity rootEntity = ecsWorld.Create(
        new WorldTransform(Vector3.Zero, Quaternion.Identity, Vector3.One),
        new PhysicsBodyLink(123u, true),
        new StructuralGraphRef(7));
    Entity childEntity = ecsWorld.Create(
        new WorldTransform(Vector3.UnitY, Quaternion.Identity, Vector3.One),
        new RenderModuleInstance(
            rootEntity, 3, (int)BlueprintPrimitive.Capsule, Vector4.One));

    ref RenderModuleInstance module = ref childEntity.Get<RenderModuleInstance>();
    module.Flags |= RenderModuleInstance.Damaged;
    Check(childEntity.Get<RenderModuleInstance>().Owner.Id == rootEntity.Id &&
          childEntity.Get<RenderModuleInstance>().NodeIndex == 3 &&
          (childEntity.Get<RenderModuleInstance>().Flags & RenderModuleInstance.Damaged) != 0 &&
          rootEntity.Get<PhysicsBodyLink>().BodyId == 123u &&
          rootEntity.Get<StructuralGraphRef>().GraphHandle == 7,
        "Arch stores transform, Jolt link, graph ref and render-module components");
    ecsWorld.Destroy(childEntity);
    ecsWorld.Destroy(rootEntity);
}

int diagnosticToolCount = 0;
foreach (ITerrainBrush brush in TerrainBrushCatalog.All)
{
    if (brush is ITerrainDiagnosticBrush diagnosticBrush)
    {
        diagnosticToolCount++;
        Check(diagnosticBrush.Apply(TerrainWorldData.CreateDefault(),
                new TerrainBrushStroke(Vector3.Zero, 2f, 1f, 1)).IsEmpty,
            $"Diagnostic tool '{brush.Name}' never changes terrain source data");
    }
}
Check(diagnosticToolCount == 3,
    "Three non-destructive diagnostic probes are available in the brush catalog");

Check(TerrainVolumeBenchSnapshot.SolidPageIndex == uint.MaxValue - 1u &&
      TerrainVolumeBenchSnapshot.AirPageIndex == uint.MaxValue,
    "SparseBrick page table reserves compact solid and air sentinels");

Check(TerrainVolumeBenchSnapshot.PageTableLength ==
      TerrainVolumeBenchSnapshot.PageCountX *
      TerrainVolumeBenchSnapshot.PageCountY *
      TerrainVolumeBenchSnapshot.PageCountZ &&
      TerrainVolumeBenchSnapshot.PageTableIndex(1, 0, 0) == 1 &&
      TerrainVolumeBenchSnapshot.PageTableIndex(0, 1, 0) ==
          TerrainVolumeBenchSnapshot.PageCountX &&
      TerrainVolumeBenchSnapshot.PageTableIndex(0, 0, 1) ==
          TerrainVolumeBenchSnapshot.PageCountX * TerrainVolumeBenchSnapshot.PageCountY &&
      TerrainVolumeBenchSnapshot.PageTableIndex(
          TerrainVolumeBenchSnapshot.PageCountX - 1,
          TerrainVolumeBenchSnapshot.PageCountY - 1,
          TerrainVolumeBenchSnapshot.PageCountZ - 1) <
          TerrainVolumeBenchSnapshot.PageTableLength,
    "Terrain volume page table uses collision-free X/Y/Z-major indexing");

bool invalidPageCoordinateRejected = false;
try
{
    TerrainVolumeBenchSnapshot.PageTableIndex(-1, 0, 0);
}
catch (ArgumentOutOfRangeException)
{
    invalidPageCoordinateRejected = true;
}
Check(invalidPageCoordinateRejected,
    "Terrain volume page table rejects negative page coordinates before buffer access");

short q8Negative = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(1.25f);
short q8Positive = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(-2.5f);
short q8ClampNegative = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(20f);
short q8ClampPositive = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(-20f);
Check(q8Negative == -320 && q8Positive == 640 &&
      q8ClampNegative == -2048 && q8ClampPositive == 2048 &&
      MathF.Abs(TerrainVolumeBenchSnapshot.DecodeSignedDistance(q8Negative) + 1.25f) < 1e-6f &&
      MathF.Abs(TerrainVolumeBenchSnapshot.DecodeSignedDistance(q8Positive) - 2.5f) < 1e-6f,
    "Terrain volume SDF preserves main's 1/256 m signed quantization and clamps to the 8 m narrow band");

Check(TerrainDensitySource.SurfaceDetailNoiseFrequency > 0f &&
      TerrainDensitySource.SurfaceDetailNoiseFrequency <=
          0.25f / TerrainGrid.SampleSpacingMeters,
    "Procedural surface detail stays below the conservative source-grid bandwidth limit");

float detailFadeStart = TerrainDensitySource.SurfaceDetailNoiseFadeStartMeters;
float detailFadeEnd = TerrainDensitySource.SurfaceDetailNoiseFadeEndMeters;
float detailWeightLeft = TerrainDensitySource.GetSurfaceDetailNoiseWeight(detailFadeStart - 0.001f);
float detailWeightAtStart = TerrainDensitySource.GetSurfaceDetailNoiseWeight(detailFadeStart);
float detailWeightRight = TerrainDensitySource.GetSurfaceDetailNoiseWeight(detailFadeStart + 0.001f);
Check(detailWeightLeft == 1f &&
      detailWeightAtStart == 1f &&
      MathF.Abs(detailWeightRight - detailWeightAtStart) < 0.00001f &&
      MathF.Abs(TerrainDensitySource.GetSurfaceDetailNoiseWeight((detailFadeStart + detailFadeEnd) * 0.5f) - 0.5f) < 1e-5f &&
      TerrainDensitySource.GetSurfaceDetailNoiseWeight(detailFadeEnd) == 0f &&
      TerrainDensitySource.GetSurfaceDetailNoiseWeight(detailFadeEnd + 0.001f) == 0f,
    "Surface detail noise fades continuously to zero instead of switching discontinuously at the surface band");

bool nonFiniteDensityRejected = false;
try
{
    TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(float.NaN);
}
catch (ArgumentOutOfRangeException)
{
    nonFiniteDensityRejected = true;
}
Check(nonFiniteDensityRejected,
    "Terrain volume conversion rejects NaN source density instead of writing corrupt GPU samples");

var benchmarkWorld = TerrainWorldData.CreateDefault();
TerrainDensitySnapshot benchmarkSource = benchmarkWorld.CaptureDensitySnapshot();

int sdfProbePageX = TerrainVolumeBenchSnapshot.PageCountX / 2;
int sdfProbePageZ = TerrainVolumeBenchSnapshot.PageCountZ / 2;
var sdfProbePages = new TerrainVolumeBenchTile[TerrainVolumeBenchSnapshot.PageCountY];
for (int pageY = 0; pageY < sdfProbePages.Length; pageY++)
{
    sdfProbePages[pageY] = new TerrainVolumeBenchTile(
        sdfProbePageX, pageY, sdfProbePageZ);
}
TerrainVolumeBenchSnapshot sdfProbeSnapshot = TerrainVolumeBenchSnapshot.Build(
    benchmarkSource, sdfProbePages);
Vector3 sdfProbePosition = benchmarkSource.OriginMeters + new Vector3(
    (sdfProbePageX * TerrainVolumeBenchSnapshot.BrickSize + 4) *
        TerrainVolumeBenchSnapshot.VoxelSizeMeters,
    50f,
    (sdfProbePageZ * TerrainVolumeBenchSnapshot.BrickSize + 4) *
        TerrainVolumeBenchSnapshot.VoxelSizeMeters);
Check(TerrainSparseBrickMesher.TryFindSurfaceY(
        benchmarkSource, sdfProbeSnapshot.PageTable,
        sdfProbePosition.X, sdfProbePosition.Z, sdfProbePosition.Y,
        out float sdfProbeSurfaceY),
    "SparseBrick SDF regression finds the terrain surface in the center resident page");
Check(TerrainSparseBrickMesher.TryFindSurfaceYNear(
        benchmarkSource, sdfProbeSnapshot.PageTable,
        sdfProbePosition.X, sdfProbePosition.Z, sdfProbeSurfaceY,
        4f, out float sdfProbeSurfaceYNear) &&
      MathF.Abs(sdfProbeSurfaceYNear - sdfProbeSurfaceY) <= 0.002f,
    "Local foothold bisection matches the global SparseBrick zero crossing");
Vector3 sdfProbeNormal = TerrainSparseBrickMesher.SampleSparseNormal(
    benchmarkSource, sdfProbeSnapshot.PageTable,
    new Vector3(sdfProbePosition.X, sdfProbeSurfaceYNear, sdfProbePosition.Z));
float sdfAtProbeSurface = TerrainSparseBrickMesher.SampleSparseDistance(
    benchmarkSource, sdfProbeSnapshot.PageTable,
    sdfProbePosition.X, sdfProbeSurfaceYNear, sdfProbePosition.Z);
Check(float.IsFinite(sdfAtProbeSurface) && MathF.Abs(sdfAtProbeSurface) <= 0.02f &&
      float.IsFinite(sdfProbeNormal.X) && float.IsFinite(sdfProbeNormal.Y) &&
      float.IsFinite(sdfProbeNormal.Z) &&
      MathF.Abs(sdfProbeNormal.LengthSquared() - 1f) <= 1e-3f,
    "Humanoid SDF foothold returns a zero-level point and normalized shader-matched normal");

Check(benchmarkSource is ITerrainDensityView &&
      TerrainPhysicsWorld.ChunkSizeMeters == 16 &&
      TerrainPhysicsWorld.HorizontalChunkRadius == 2,
    "Terrain physics consumes immutable SDF snapshots through the shared density view and keeps a bounded 16 m chunk window");

var densityProbe = new TerrainDiagnosticBrush(TerrainDiagnosticBrushKind.Density);
var gradientProbe = new TerrainDiagnosticBrush(TerrainDiagnosticBrushKind.Gradient);
var pageProbe = new TerrainDiagnosticBrush(TerrainDiagnosticBrushKind.PageTable);
var probeStroke = new TerrainBrushStroke(new Vector3(0f, 50f, 0f), 3f, 0f, 0);
Check(densityProbe.Inspect(benchmarkSource, null, probeStroke).Contains("density4m=", StringComparison.Ordinal) &&
      gradientProbe.Inspect(benchmarkSource, null, probeStroke).Contains("normalAngleDeg=", StringComparison.Ordinal) &&
      pageProbe.Inspect(benchmarkSource, null, probeStroke).Contains("gpuPage=unavailable", StringComparison.Ordinal),
    "Diagnostic probes report source density, normal mismatch and page availability without edits");
var benchmarkSurfacePage = new TerrainVolumeBenchTile(
    TerrainVolumeBenchSnapshot.PageCountX / 2,
    2,
    TerrainVolumeBenchSnapshot.PageCountZ / 2);
var benchmarkAirPage = benchmarkSurfacePage with
{
    Y = TerrainVolumeBenchSnapshot.PageCountY - 1
};
TerrainVolumeBenchSnapshot benchmarkSnapshot = TerrainVolumeBenchSnapshot.Build(
    benchmarkSource, [benchmarkSurfacePage, benchmarkAirPage]);
int benchmarkSurfacePageIndex = TerrainVolumeBenchSnapshot.PageTableIndex(
    benchmarkSurfacePage.X, benchmarkSurfacePage.Y, benchmarkSurfacePage.Z);
int benchmarkAirPageIndex = TerrainVolumeBenchSnapshot.PageTableIndex(
    benchmarkAirPage.X, benchmarkAirPage.Y, benchmarkAirPage.Z);
var fallbackTopPages = new byte[TerrainVolumeBenchSnapshot.PageCountX * TerrainVolumeBenchSnapshot.PageCountZ];
Array.Fill(fallbackTopPages, (byte)1);
TerrainVolumeBenchSnapshot fallbackSnapshot = TerrainVolumeBenchSnapshot.Build(
    benchmarkSource,
    new TerrainVolumePageSelection([], fallbackTopPages));
Check(fallbackSnapshot.PageTable[TerrainVolumeBenchSnapshot.PageTableIndex(0, 0, 0)] ==
          TerrainVolumeBenchSnapshot.SolidPageIndex &&
      fallbackSnapshot.PageTable[TerrainVolumeBenchSnapshot.PageTableIndex(0, TerrainVolumeBenchSnapshot.PageCountY - 1, 0)] ==
          TerrainVolumeBenchSnapshot.AirPageIndex,
    "Full-map page table resolves solid and air without allocating interior bricks");

Check(benchmarkSnapshot.PageTable.Length == TerrainVolumeBenchSnapshot.PageTableLength &&
      benchmarkSnapshot.PageTable[benchmarkSurfacePageIndex] == 0u &&
      benchmarkSnapshot.PageTable[benchmarkAirPageIndex] == 1u &&
      benchmarkSnapshot.SignedDistanceQ8.Length == TerrainVolumeBenchSnapshot.ValuesPerBrick * 2 &&
      benchmarkSnapshot.MaterialFlags.Length == TerrainVolumeBenchSnapshot.ValuesPerBrick * 2 &&
      benchmarkSnapshot.SignedDistanceQ8.Any(static value => value < 0) &&
      benchmarkSnapshot.SignedDistanceQ8.Any(static value => value > 0) &&
      benchmarkSnapshot.SignedDistanceQ8.All(static value => value is >= -2048 and <= 2048),
    "Terrain volume snapshot preserves both solid and air samples in bounded 8^3 Q8 bricks");

int inBoundsMaterialZeros = 0;
int saturatedMaterialSamples = 0;
int saturatedMaterialZeros = 0;
for (int page = 0; page < benchmarkSnapshot.Tiles.Length; page++)
{
    TerrainVolumeBenchTile tile = benchmarkSnapshot.Tiles[page];
    int startX = (TerrainVolumeBenchSnapshot.StartTileX + tile.X) *
                 TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride;
    int startY = tile.Y * TerrainVolumeBenchSnapshot.BrickSize *
                 TerrainVolumeBenchSnapshot.SampleStride;
    int startZ = (TerrainVolumeBenchSnapshot.StartTileZ + tile.Z) *
                 TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride;
    for (int local = 0; local < TerrainVolumeBenchSnapshot.ValuesPerBrick; local++)
    {
        int x = local % TerrainVolumeBenchSnapshot.BrickSize;
        int y = local / TerrainVolumeBenchSnapshot.BrickSize %
                TerrainVolumeBenchSnapshot.BrickSize;
        int z = local / (TerrainVolumeBenchSnapshot.BrickSize *
                         TerrainVolumeBenchSnapshot.BrickSize);
        int globalX = startX + x * TerrainVolumeBenchSnapshot.SampleStride;
        int globalY = startY + y * TerrainVolumeBenchSnapshot.SampleStride;
        int globalZ = startZ + z * TerrainVolumeBenchSnapshot.SampleStride;
        if ((uint)globalX >= (uint)benchmarkSource.WidthSamples ||
            (uint)globalY >= (uint)benchmarkSource.HeightSamples ||
            (uint)globalZ >= (uint)benchmarkSource.DepthSamples)
            continue;

        int index = page * TerrainVolumeBenchSnapshot.ValuesPerBrick + local;
        uint material = benchmarkSnapshot.MaterialFlags[index] & 0xffffu;
        if (material == 0u)
            inBoundsMaterialZeros++;
        if (Math.Abs((int)benchmarkSnapshot.SignedDistanceQ8[index]) ==
            TerrainVolumeBenchSnapshot.DistanceBandQ8)
        {
            saturatedMaterialSamples++;
            if (material == 0u)
                saturatedMaterialZeros++;
        }
    }
}
Check(inBoundsMaterialZeros == 0 && saturatedMaterialSamples > 0 &&
      saturatedMaterialZeros == 0,
    "Every in-bounds SparseBrick node has a valid MaterialId, including saturated +/-8m Q8 samples");

int airSampleIndex = TerrainVolumeBenchSnapshot.ValuesPerBrick + TerrainVolumeBenchSnapshot.BrickSize;
float airSampleDensity = benchmarkSource.GetDensity(
    benchmarkAirPage.X * TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride,
    benchmarkAirPage.Y * TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride +
        TerrainVolumeBenchSnapshot.SampleStride,
    benchmarkAirPage.Z * TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride);
uint airSampleMaterial = benchmarkSnapshot.MaterialFlags[airSampleIndex] & 0xffffu;
Check(airSampleDensity < 0f && airSampleMaterial == 1u,
    "SparseBrick fills valid air-side samples with their base material instead of occupancy ID zero");

var paintWorld = TerrainWorldData.CreateDefault();
const int paintX = TerrainWorldData.WorldSizeMeters / 2;
const int paintZ = TerrainWorldData.WorldSizeMeters / 2;
int paintY = -1;
for (int y = 1; y < paintWorld.HeightSamples; y++)
{
    float below = paintWorld.GetDensity(paintX, y - 1, paintZ);
    float above = paintWorld.GetDensity(paintX, y, paintZ);
    if (below > 0f && above <= 0f)
    {
        paintY = y - 1;
        break;
    }
}
Check(paintY >= 0,
    "Paint compatibility fixture finds an in-bounds source surface crossing");

int paintPageX = paintX /
    (TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride);
int paintPageY = paintY /
    (TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride);
int paintPageZ = paintZ /
    (TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride);
var paintPages = new TerrainVolumeBenchTile[TerrainVolumeBenchSnapshot.PageCountY];
for (int y = 0; y < TerrainVolumeBenchSnapshot.PageCountY; y++)
    paintPages[y] = new TerrainVolumeBenchTile(paintPageX, y, paintPageZ);

var solidTopPageY = new byte[
    TerrainVolumeBenchSnapshot.PageCountX * TerrainVolumeBenchSnapshot.PageCountZ];
Array.Fill(solidTopPageY, byte.MaxValue);
int solidNeighbourColumn = paintPageZ * TerrainVolumeBenchSnapshot.PageCountX + paintPageX - 1;
solidTopPageY[solidNeighbourColumn] = checked((byte)paintPageY);

TerrainDensitySnapshot paintBeforeSource = paintWorld.CaptureDensitySnapshot();
TerrainVolumeBenchSnapshot paintActive = TerrainVolumeBenchSnapshot.Build(
    paintBeforeSource,
    new TerrainVolumePageSelection(paintPages, solidTopPageY));
int solidNeighbourTableIndex = TerrainVolumeBenchSnapshot.PageTableIndex(
    paintPageX - 1, paintPageY, paintPageZ);
Check(paintActive.PageTable[solidNeighbourTableIndex] ==
          TerrainVolumeBenchSnapshot.SolidPageIndex,
    "Paint fixture places an unallocated SolidPage beside the resident surface page");

Vector3 paintCenter = paintWorld.OriginMeters +
    new Vector3(paintX, paintY, paintZ) * TerrainGrid.SampleSpacingMeters;
TerrainSampleBounds paintedBounds = paintWorld.PaintMaterialSphere(
    paintCenter, 0.6f, 6);
TerrainDensitySnapshot paintAfterSource = paintWorld.CaptureDensitySnapshot();
TerrainVolumePagePatchBatch paintPatch =
    TerrainVolumeBenchSnapshot.BuildPagePatches(
        paintAfterSource, paintActive, [paintedBounds]);

int activePaintPage = checked((int)paintActive.PageTable[
    TerrainVolumeBenchSnapshot.PageTableIndex(paintPageX, paintPageY, paintPageZ)]);
int paintPatchSlot = Array.IndexOf(paintPatch.PageIndices, activePaintPage);
int paintLocalX = (paintX - paintPageX *
    TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride) /
    TerrainVolumeBenchSnapshot.SampleStride;
int paintLocalY = (paintY - paintPageY *
    TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride) /
    TerrainVolumeBenchSnapshot.SampleStride;
int paintLocalZ = (paintZ - paintPageZ *
    TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.SampleStride) /
    TerrainVolumeBenchSnapshot.SampleStride;
int paintLocalIndex = paintLocalX + paintLocalY * TerrainVolumeBenchSnapshot.BrickSize +
    paintLocalZ * TerrainVolumeBenchSnapshot.BrickSize * TerrainVolumeBenchSnapshot.BrickSize;
uint patchedPaintMaterial = paintPatchSlot >= 0
    ? paintPatch.MaterialFlags[
        paintPatchSlot * TerrainVolumeBenchSnapshot.ValuesPerBrick + paintLocalIndex] & 0xffffu
    : 0u;
bool solidNeighbourMaterialized = paintPatch.NewPages.Any(
    page => page.PageTableIndex == solidNeighbourTableIndex &&
            page.Tile.X == paintPageX - 1 &&
            page.Tile.Y == paintPageY &&
            page.Tile.Z == paintPageZ);
int airPaintY = Math.Min(paintWorld.HeightSamples - 1, paintY + 1);
bool airPaintSample = paintWorld.GetDensity(paintX, airPaintY, paintZ) < 0f;
ushort paintedAirMaterial = paintWorld.GetMaterialId(paintX, airPaintY, paintZ);
Check(!paintedBounds.IsEmpty && paintPatchSlot >= 0 && patchedPaintMaterial == 6u &&
      airPaintSample && paintedAirMaterial == 6u,
    "Paint writes the selected MaterialId through the +/-8m band on solid and air-side samples");
Check(solidNeighbourMaterialized && paintPatch.NewPageCount > 0 &&
      paintPatch.TotalAllocatedPageCount ==
          paintActive.AllocatedPageCount + paintPatch.NewPageCount,
    "Paint materializes the neighbouring SolidPage with a contiguous MaterialFlags page allocation");

short deepSolidQ8 = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(
    paintAfterSource.GetDensity(paintX, Math.Max(0, paintY - 12), paintZ));
ushort deepSolidMaterial = paintAfterSource.GetMaterialId(
    paintX, Math.Max(0, paintY - 12), paintZ, knownSolid: true);
Check(deepSolidQ8 == -TerrainVolumeBenchSnapshot.DistanceBandQ8 &&
      deepSolidMaterial != 0,
    "Q8-saturated interior nodes inherit a valid source MaterialId instead of the zero fallback");

long releasedBuildPayloadBytes = benchmarkSnapshot.ReleaseCpuBuildPayload();
Check(releasedBuildPayloadBytes ==
          2L * TerrainVolumeBenchSnapshot.ValuesPerBrick *
          (sizeof(short) + sizeof(uint)) &&
      benchmarkSnapshot.SignedDistanceQ8.Length == 0 &&
      benchmarkSnapshot.MaterialFlags.Length == 0 &&
      benchmarkSnapshot.PageTable.Length == TerrainVolumeBenchSnapshot.PageTableLength &&
      benchmarkSnapshot.Tiles.Length == 2 &&
      benchmarkSnapshot.CpuPayloadBytes ==
          (long)benchmarkSnapshot.PageTable.Length * sizeof(uint) +
          (long)benchmarkSnapshot.Tiles.Length * sizeof(int) * 3,
    "Sparse snapshot releases large CPU SDF/material arrays while retaining page metadata for incremental edits");

string sparseVolumeShader = Encoding.UTF8.GetString(
    VulkanTerrainRenderer.BuildTerrainVolumeFragmentShader());
Check(sparseVolumeShader.StartsWith("#version 450", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("BenchPageTable", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("uint benchDistance[]", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("float(quantized) * (1.0 / 256.0)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("TerrainEditMarkerBuffer", StringComparison.Ordinal),
    "SparseBrick shader composition binds the page table, Q8 density and edit-marker buffers");

Check(sparseVolumeShader.Contains(
          $"#define BENCH_PAGE_COUNT_X {TerrainVolumeBenchSnapshot.PageCountX}",
          StringComparison.Ordinal) &&
      sparseVolumeShader.Contains(
          $"#define BENCH_PAGE_COUNT_Y {TerrainVolumeBenchSnapshot.PageCountY}",
          StringComparison.Ordinal) &&
      sparseVolumeShader.Contains(
          $"#define BENCH_SAMPLE_COUNT_Z {TerrainVolumeBenchSnapshot.SampleCountZ}",
          StringComparison.Ordinal) &&
      sparseVolumeShader.Contains(
          $"#define BENCH_SAMPLE_STRIDE {TerrainVolumeBenchSnapshot.SampleStride}",
          StringComparison.Ordinal),
    "SparseBrick shader dimensions match the CPU page-table constants");

Check(sparseVolumeShader.Contains("for (int stepIndex = 0; stepIndex < 2048 && !hit; ++stepIndex)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("for (int refine = 0; refine < 7; ++refine)", StringComparison.Ordinal),
    "SparseBrick uses bounded ray marching and binary hit refinement");

Check(sparseVolumeShader.Contains("vec3 fraction = fract(localPosition)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("float v111 = sparseValueAt", StringComparison.Ordinal),
    "SparseBrick uses eight-corner trilinear interpolation of Q8 SDF samples");

Check(sparseVolumeShader.Contains("TerrainPbrSample sampleBlendedTerrainPbr", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("if (sameMaterial)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("materialWeights[terrainMaterialLayer(cornerIds[7])]", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("uint sampleMaterial(vec3 worldPosition)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("sampleNearestResidentMaterialAt", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("sampleSurfaceMaterial(materialPosition)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("vec3 materialPosition = hitPosition - normal * 0.5", StringComparison.Ordinal),
    "SparseBrick repairs missing material corners from the nearest surface sample and offsets hit lookup inward");

Check(sparseVolumeShader.Contains("uniform sampler2DArray terrainAlbedoArray", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("uniform sampler2DArray terrainNormalArray", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("uniform sampler2DArray terrainSurfaceArray", StringComparison.Ordinal),
    "SparseBrick shader composition binds three 2D-array PBR texture channels");

Check(sparseVolumeShader.Contains("sampleTerrainTriplanar(", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("sampleTerrainTriplanarNormal(", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("textureGrad(", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("distributionGgx(", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("geometrySchlickGgx(", StringComparison.Ordinal),
    "Terrain PBR uses triplanar near/far texture sampling, normal perturbation and GGX lighting");

Check(sparseVolumeShader.Contains("diagnosticMode == 1", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("diagnosticMode == 2", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("diagnosticMode == 3", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("diagnosticMode == 4", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("diagnosticMode == 5", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("diagnosticMode == 6", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("color = unlitMaterialColor", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("color = vec3(lighting)", StringComparison.Ordinal),
    "All six terrain visual diagnostic modes remain present after the PBR path");

Check(TerrainPbrTextureGenerator.TextureSize == 512 &&
      TerrainPbrTextureGenerator.LayerCount == 7 &&
      TerrainPbrTextureGenerator.MipLevels == 10 &&
      TerrainPbrTextureGenerator.TextureArrayCount == 3 &&
      TerrainPbrTextureGenerator.BytesPerArray == 9_786_700 &&
      TerrainPbrTextureGenerator.TotalGpuBytes == 29_360_100L,
    "Procedural terrain PBR arrays use seven 512² layers, complete mip chains and the expected 28 MiB GPU budget");

Check(sparseVolumeShader.Contains("if (samplePosition.y < 0)\n        return -8.0", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("if (brickIndex == 0xfffffffeu)\n        return -8.0", StringComparison.Ordinal),
    "SparseBrick uses a compact sentinel for omitted solid pages");

Check(sparseVolumeShader.Contains("void sampleDistanceAndGradient", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("mix(dx0, dx1, fraction.z)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("mix(dy0, dy1, fraction.z)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("z1 - z0", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("float localGradientMagnitude = max(length(distanceGradient), 1.0)", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("abs(distance) * 0.72 / localGradientMagnitude", StringComparison.Ordinal),
    "SparseBrick scales ray steps by the local field gradient rather than assuming an exact SDF");

Check(sparseVolumeShader.Contains("const float gradientFilterRadius = float(BENCH_SAMPLE_STRIDE) * 0.75", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("sampleDistance(hitPosition + vec3(gradientFilterRadius, 0.0, 0.0))", StringComparison.Ordinal) &&
      sparseVolumeShader.Contains("sampleDistance(hitPosition - vec3(0.0, 0.0, gradientFilterRadius))", StringComparison.Ordinal),
    "SparseBrick filters surface normals across sub-cell samples to suppress voxel-boundary contour bands");

var optimizerSourcePacket = new TerrainSurfacePacket(
    new TerrainChunkCoord(0, 0, 0),
    [
        Vector3.Zero,
        new Vector3(1f, 0f, 0f),
        new Vector3(0f, 0f, 1f),
        new Vector3(1f, 0f, 1f),
        new Vector3(99f, 99f, 99f)
    ],
    [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
    [0u, 1u, 2u, 1u, 3u, 2u],
    [2, 1],
    [7, 3],
    sourceVersion: 0);
TerrainGpuMeshData optimizerMesh = TerrainGpuMeshAdapter.Build(optimizerSourcePacket);
Check(optimizerMesh.Vertices.Length == 4 &&
      optimizerMesh.IndexCount == 6 &&
      optimizerMesh.Uses16BitIndices &&
      optimizerMesh.DrawRanges.Length == 2,
    "BRUTAL meshoptimizer preserves both material ranges and removes the unused vertex");
Check(optimizerMesh.DrawRanges[0].MaterialId == 1 &&
      optimizerMesh.DrawRanges[0].Flags == 3 &&
      optimizerMesh.DrawRanges[1].MaterialId == 2 &&
      optimizerMesh.DrawRanges[1].Flags == 7 &&
      optimizerMesh.DrawRanges.Sum(static range => range.IndexCount) == 6,
    "BRUTAL meshoptimizer keeps per-material draw ranges after overdraw reordering");
if (optimizerMesh.Indices16 is ushort[] optimizedIndexData)
{
    bool validOptimizedIndices = true;
    for (int i = 0; i < optimizedIndexData.Length; i++)
        validOptimizedIndices &= optimizedIndexData[i] < optimizerMesh.Vertices.Length;
    Check(validOptimizedIndices,
        "BRUTAL vertex-fetch remap keeps every packed terrain index in range");
}
else
{
    Check(false, "BRUTAL vertex-fetch remap emits packed indices for a small mesh");
}

Check(optimizerMesh.MeshletCount >= 2 &&
      optimizerMesh.Meshlets.Sum(static meshlet => meshlet.TriangleCount) ==
          optimizerSourcePacket.TriangleCount,
    "BRUTAL meshlet builder covers every source triangle exactly once");

Check(optimizerMesh.Meshlets.All(static meshlet =>
        meshlet.VertexCount is > 0 and <= 64 &&
        meshlet.TriangleCount is > 0 and <= 124 &&
        float.IsFinite(meshlet.Radius) && meshlet.Radius >= 0f &&
        float.IsFinite(meshlet.Center.X) &&
        float.IsFinite(meshlet.Center.Y) &&
        float.IsFinite(meshlet.Center.Z) &&
        float.IsFinite(meshlet.ConeAxis.X) &&
        float.IsFinite(meshlet.ConeAxis.Y) &&
        float.IsFinite(meshlet.ConeAxis.Z)),
    "BRUTAL meshlets respect limits and produce finite culling bounds");

Check(optimizerMesh.Meshlets
        .Where(static meshlet => meshlet.MaterialId == 1 && meshlet.Flags == 3)
        .Sum(static meshlet => meshlet.TriangleCount) == 1 &&
      optimizerMesh.Meshlets
        .Where(static meshlet => meshlet.MaterialId == 2 && meshlet.Flags == 7)
        .Sum(static meshlet => meshlet.TriangleCount) == 1,
    "BRUTAL meshlets never cross terrain material/flag ranges");

TerrainGpuMeshData previewMesh = TerrainGpuMeshAdapter.Build(
    optimizerSourcePacket,
    optimizeOverdraw: false,
    buildMeshlets: false);
Check(previewMesh.MeshletCount == 0 &&
      previewMesh.IndexCount == optimizerMesh.IndexCount,
    "Transient preview skips meshlet generation but retains indexed fallback geometry");

var preparedLodPacket = new TerrainLodMeshPacket(
    new TerrainLodNodeKey(0, 0, 0, 0),
    0,
    optimizerSourcePacket.Positions,
    optimizerSourcePacket.Normals,
    optimizerSourcePacket.Indices,
    optimizerSourcePacket.MaterialIds,
    optimizerSourcePacket.Flags,
    optimizerSourcePacket.SourceVersion,
    optimizerSourcePacket.GeometryHash)
{
    PreparedGpuMesh = optimizerMesh
};
TerrainSurfacePacket preparedSurface =
    TerrainLodPacketAdapter.ToSurfacePacket(preparedLodPacket);
preparedSurface.PreparedGpuMesh = preparedLodPacket.PreparedGpuMesh;
Check(ReferenceEquals(preparedSurface.PreparedGpuMesh, optimizerMesh) &&
      preparedSurface.GeometryHash == optimizerSourcePacket.GeometryHash,
    "Worker-prepared mesh data survives LOD packet publication without changing geometry identity");

var fastLodSourcePositions = new[]
{
    Vector3.Zero,
    Vector3.UnitX,
    Vector3.UnitZ
};
var fastLodSource = new TerrainSurfacePacket(
    new TerrainChunkCoord(0, 0, 0),
    fastLodSourcePositions,
    [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
    [0u, 1u, 2u],
    [1],
    [0],
    sourceVersion: 0);
var fastLodEdit = new TerrainFastLodEdit(
    1,
    TerrainLodFastEditMode.Raise,
    new TerrainBrushStroke(Vector3.Zero, 1f, 1f, 1),
    TerrainSampleBounds.Empty,
    CommittedSourceVersion: 0);
TerrainSurfacePacket fastLodPreview =
    TerrainFastLodDeformer.ApplyAll(fastLodSource, [fastLodEdit]);
Check(ReferenceEquals(fastLodPreview, fastLodSource) &&
      fastLodPreview.Positions[0].Y == fastLodSource.Positions[0].Y,
    "Geometry preview does not deform individual mesh packets before coherent SDF remeshing");

var fastLodPaintEdit = fastLodEdit with
{
    Mode = TerrainLodFastEditMode.Paint,
    Stroke = new TerrainBrushStroke(Vector3.Zero, 1f, 1f, 2)
};
TerrainSurfacePacket fastLodPaintPreview =
    TerrainFastLodDeformer.ApplyAll(fastLodSource, [fastLodPaintEdit]);
Check(!ReferenceEquals(fastLodPaintPreview, fastLodSource) &&
      fastLodPaintPreview.MaterialIds[0] == 2 &&
      fastLodSource.MaterialIds[0] == 1,
    "Topology-neutral paint preview creates a separate packet without mutating canonical data");

TerrainFastLodEdit committedFastLodEdit = fastLodEdit with { CommittedSourceVersion = 1 };
var committedFastLodSource = new TerrainSurfacePacket(
    new TerrainChunkCoord(0, 0, 0),
    fastLodSourcePositions,
    [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
    [0u, 1u, 2u],
    [1],
    [0],
    sourceVersion: 1);
Check(ReferenceEquals(
        committedFastLodSource,
        TerrainFastLodDeformer.ApplyAll(committedFastLodSource, [committedFastLodEdit])),
    "Fast LOD edit is not applied twice after the source version contains it");

void CheckAdjacentRing(int axis, TerrainSourceNodeKey[] keys)
{
    var leaves = new TerrainNodeSummary[4];
    var vertexByLeaf = new Dictionary<TerrainSourceNodeKey, int>(4);

    for (int i = 0; i < 4; i++)
    {
        leaves[i] = new TerrainNodeSummary(
            keys[i],
            TerrainNodeClassification.SurfaceCandidate,
            TerrainNodeRefinementReason.None,
            0,
            i);
        vertexByLeaf.Add(keys[i], i);
    }

    var hierarchy = new TerrainHierarchyBuildResult(
        leaves,
        new TerrainDensityCorners[4],
        new TerrainHierarchyStatistics(
            1, 4, 0, 0, 4, 0, 0, 0, 32, 64, 0f),
        sourceVersion: 0,
        isStale: false,
        rootKey: new TerrainSourceNodeKey(0, 0, 0, 2),
        minimumLevel: 0);

    Span<int> ring = stackalloc int[4];
    int count = TerrainAdaptiveChunkMesher.GetAdjacentVertices(
        hierarchy, vertexByLeaf, axis, 2, 2, 2, 1, ring);

    Check(
        count == 4 &&
        ring[0] == 0 &&
        ring[1] == 1 &&
        ring[2] == 2 &&
        ring[3] == 3,
        $"Adaptive {(axis == 0 ? "X" : axis == 1 ? "Y" : "Z")}-edge uses its four immediate adjacent leaves");
}

CheckAdjacentRing(0,
[
    new TerrainSourceNodeKey(2, 1, 1, 0),
    new TerrainSourceNodeKey(2, 2, 1, 0),
    new TerrainSourceNodeKey(2, 2, 2, 0),
    new TerrainSourceNodeKey(2, 1, 2, 0)
]);
CheckAdjacentRing(1,
[
    new TerrainSourceNodeKey(1, 2, 1, 0),
    new TerrainSourceNodeKey(1, 2, 2, 0),
    new TerrainSourceNodeKey(2, 2, 2, 0),
    new TerrainSourceNodeKey(2, 2, 1, 0)
]);
CheckAdjacentRing(2,
[
    new TerrainSourceNodeKey(1, 1, 2, 0),
    new TerrainSourceNodeKey(2, 1, 2, 0),
    new TerrainSourceNodeKey(2, 2, 2, 0),
    new TerrainSourceNodeKey(1, 2, 2, 0)
]);

var mixedRingKeys = new[]
{
    new TerrainSourceNodeKey(0, 0, 0, 3),
    new TerrainSourceNodeKey(4, 8, 4, 2),
    new TerrainSourceNodeKey(4, 8, 8, 2),
    new TerrainSourceNodeKey(4, 4, 8, 2)
};
var mixedRingLeaves = new TerrainNodeSummary[4];
var mixedRingLookup = new Dictionary<TerrainSourceNodeKey, int>(4);
for (int i = 0; i < mixedRingKeys.Length; i++)
{
    mixedRingLeaves[i] = new TerrainNodeSummary(
        mixedRingKeys[i], TerrainNodeClassification.SurfaceCandidate,
        TerrainNodeRefinementReason.None, 0, i);
    mixedRingLookup.Add(mixedRingKeys[i], i);
}
var mixedRingHierarchy = new TerrainHierarchyBuildResult(
    mixedRingLeaves, new TerrainDensityCorners[4],
    new TerrainHierarchyStatistics(5, 4, 0, 0, 4, 0, 0, 2, 32, 128, 0f),
    sourceVersion: 0, isStale: false,
    rootKey: new TerrainSourceNodeKey(0, 0, 0, 4), minimumLevel: 2);
Span<int> mixedRing = stackalloc int[4];
int mixedRingCount = TerrainAdaptiveChunkMesher.GetAdjacentVertices(
    mixedRingHierarchy, mixedRingLookup, axis: 0,
    x: 4, y: 8, z: 8, segmentLength: 4, ring: mixedRing);
Check(mixedRingCount == 4 &&
      mixedRing[0] == 0 && mixedRing[1] == 1 &&
      mixedRing[2] == 2 && mixedRing[3] == 3,
    "Adaptive primal-edge lookup supports a 2:1 ring with a four-metre segment");

static int ToSample(float meters) =>
    (int)MathF.Round(meters / TerrainGrid.SampleSpacingMeters);

static ulong BuildBruteCaveMask(
    float minX, float minZ, float maxX, float maxZ,
    float centerX, float centerZ, int tileCountY)
{
    float tileHeight = TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters;
    float halo = TerrainGrid.AdaptiveHierarchyHaloSamples * TerrainGrid.SampleSpacingMeters;
    ulong mask = 0UL;

    for (int y = 0; y < tileCountY; y++)
    {
        float minY = y * tileHeight - halo;
        float maxY = (y + 1) * tileHeight + halo;
        if (TerrainCaveField.IntersectsPotentialCave(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ))
            mask |= 1UL << y;
    }

    return mask;
}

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

var sourceResolutionScene = new TerrainWorldScene();
const int adaptiveMinimumLevel = TerrainGrid.AdaptiveMinimumLevel;
const int adaptiveMinimumCellSamples = 1 << adaptiveMinimumLevel;
Check(MathF.Abs(TerrainGrid.SampleSpacingMeters - 1f) < 1e-6f &&
      MathF.Abs(sourceResolutionScene.ActiveMeshStepMeters - 1f) < 1e-6f,
    "The authoritative source lattice and minimum adaptive geometry step are both 1 m");
Check(TerrainGrid.RenderTileCells == 8 &&
      MathF.Abs(TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters - 8f) < 1e-6f,
    "Render work is split into 8 m tiles along X, Y and Z");
Check(sourceResolutionScene.BuildInitial().Length == 0,
    "Scene does not create a coarse overview mesh");
Check(sourceResolutionScene.UseDetailedSurface && !sourceResolutionScene.IsBuildingOverview,
    "Scene never switches to an overview representation");

var world = new TerrainWorldData(
    widthSamples: 10_001,
    heightSamples: 501,
    depthSamples: 10_001,
    originMeters: new Vector3(-1_000f, 0f, -1_000f));

var firstSourceTile = world.CaptureTile(new TerrainChunkCoord(0, 0, 0));
var fifthVerticalTile = world.CaptureTile(new TerrainChunkCoord(0, 5, 0));
TerrainSampleBounds fifthTileBounds =
    TerrainAdaptiveChunkMesher.GetCoreBounds(fifthVerticalTile, new TerrainChunkCoord(0, 5, 0));
Check(fifthTileBounds.MinY == 5 * TerrainGrid.RenderTileCells &&
      fifthTileBounds.MaxY == 6 * TerrainGrid.RenderTileCells &&
      fifthTileBounds.MaxY - fifthTileBounds.MinY == TerrainGrid.RenderTileCells,
    "One mesh job is bounded to an 8 m cube on every axis");
static bool HasVerticalTile(ulong mask, int tileY) =>
    tileY is >= 0 and < 64 && (mask & (1UL << tileY)) != 0;

int worldTileCountY =
    (world.HeightCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
TerrainVerticalTileSelection exteriorSelection =
    world.GetProceduralVerticalTileSelection(0, 0, worldTileCountY);
Check(exteriorSelection.TileMask != 0UL &&
      BitOperations.PopCount(exteriorSelection.TileMask) <= 3 &&
      HasVerticalTile(exteriorSelection.TileMask, exteriorSelection.PreferredTileY),
    "Vertical selection keeps a tight exterior band instead of a full tile of extra padding");

int coveredExteriorSamples = 0;
for (int iz = 0; iz <= 8; iz++)
for (int ix = 0; ix <= 8; ix++)
{
    int sampleX = ix * TerrainGrid.RenderTileCells / 8;
    int sampleZ = iz * TerrainGrid.RenderTileCells / 8;
    float height = TerrainLandform.EvaluateBaseSolidDistance(
        sampleX * TerrainGrid.SampleSpacingMeters,
        0f,
        sampleZ * TerrainGrid.SampleSpacingMeters,
        world.WidthMeters,
        world.DepthMeters);
    int surfaceTileY = Math.Clamp(
        (int)MathF.Floor(height /
            (TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters)),
        0, 15);
    if (HasVerticalTile(exteriorSelection.TileMask, surfaceTileY))
        coveredExteriorSamples++;
}
Check(coveredExteriorSamples == 81,
    "Vertical mask covers all 1 m source samples along the tested tile footprint");

float caveCenterX = world.WidthMeters * 0.5f;
float caveCenterZ = world.DepthMeters * 0.5f;
int lowerCaveTileX = ToSample(caveCenterX - 735f) / TerrainGrid.RenderTileCells;
int lowerCaveTileZ = ToSample(caveCenterZ + 12f) / TerrainGrid.RenderTileCells;
TerrainVerticalTileSelection caveSelection =
    world.GetProceduralVerticalTileSelection(lowerCaveTileX, lowerCaveTileZ, worldTileCountY);
Check(HasVerticalTile(caveSelection.TileMask, 3) &&
      HasVerticalTile(caveSelection.TileMask, 5) &&
      !HasVerticalTile(caveSelection.TileMask, 8),
    "Vertical selection follows the lower through-gallery capsules instead of its broad AABB");

ulong emptyCaveColumnMask = TerrainCaveField.AddPotentialVerticalTiles(
    0UL,
    caveCenterX - 700f, caveCenterZ + 50f,
    caveCenterX - 693.6f, caveCenterZ + 56.4f,
    caveCenterX, caveCenterZ, worldTileCountY);
Check(emptyCaveColumnMask == 0UL,
    "A column inside the old cave AABB but outside every capsule and ellipsoid is skipped");

int[] caveProbeOffsetsX = [-735, -420, -120, 0, 160, 480, 735, 900];
int[] caveProbeOffsetsZ = [12, -8, 0, 39, 5, -10, -12, 80];
for (int i = 0; i < caveProbeOffsetsX.Length; i++)
{
    int tileX = Math.Clamp(
        ToSample(caveCenterX + caveProbeOffsetsX[i]) / TerrainGrid.RenderTileCells,
        0, (world.WidthCells - 1) / TerrainGrid.RenderTileCells);
    int tileZ = Math.Clamp(
        ToSample(caveCenterZ + caveProbeOffsetsZ[i]) / TerrainGrid.RenderTileCells,
        0, (world.DepthCells - 1) / TerrainGrid.RenderTileCells);
    float minX = tileX * TerrainGrid.RenderTileCells - TerrainGrid.MesherHalo;
    float minZ = tileZ * TerrainGrid.RenderTileCells - TerrainGrid.MesherHalo;
    float maxX = (tileX + 1) * TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo;
    float maxZ = (tileZ + 1) * TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo;

    ulong sparseMask = TerrainCaveField.AddPotentialVerticalTiles(
        0UL, minX, minZ, maxX, maxZ,
        caveCenterX, caveCenterZ, worldTileCountY);
    ulong referenceMask = BuildBruteCaveMask(
        minX, minZ, maxX, maxZ,
        caveCenterX, caveCenterZ, worldTileCountY);
    Check(sparseMask == referenceMask,
        $"Sparse cave Y candidate mask matches full scan for probe {i}");
}

int cliffTileX = ToSample(caveCenterX) / TerrainGrid.RenderTileCells;
int cliffTileZ = ToSample(caveCenterZ) / TerrainGrid.RenderTileCells;
TerrainVerticalTileSelection cliffSelection =
    world.GetProceduralVerticalTileSelection(cliffTileX, cliffTileZ, worldTileCountY);
Check(BitOperations.PopCount(cliffSelection.TileMask) == 13,
    "Vertical selection keeps every height layer inside the tall cliff feature");

Check(TerrainWorldScene.IntersectsCameraFrustum(
        new Vector3(-1f, -1f, -101f), new Vector3(1f, 1f, -99f),
        Vector3.Zero, 0f, 0f, 32f, 16f / 9f),
    "Camera frustum accepts a tile in front of the camera");
Check(!TerrainWorldScene.IntersectsCameraFrustum(
        new Vector3(-1f, -1f, 99f), new Vector3(1f, 1f, 101f),
        Vector3.Zero, 0f, 0f, 32f, 16f / 9f),
    "Camera frustum identifies a tile behind the camera");

TerrainCameraFrustum cameraFrustum = TerrainCameraFrustum.Create(
    Vector3.Zero, yaw: 0f, pitch: 0f, cameraDistance: 32f, aspectRatio: 16f / 9f);
Check(cameraFrustum.IsValid &&
      cameraFrustum.Intersects(
          new Vector3(-1f, -1f, -101f), new Vector3(1f, 1f, -99f)),
    "Renderer frustum accepts geometry inside the camera view");
Check(!cameraFrustum.Intersects(
          new Vector3(120f, -1f, -101f), new Vector3(122f, 1f, -99f)),
    "Renderer frustum rejects geometry beyond the horizontal camera edge");
Check(!cameraFrustum.Intersects(
          new Vector3(-1f, 100f, -101f), new Vector3(1f, 102f, -99f)),
    "Renderer frustum rejects geometry beyond the vertical camera edge");
Check(!cameraFrustum.Intersects(
          new Vector3(-1f, -1f, -13_001f), new Vector3(1f, 1f, -13_000f)),
    "Renderer frustum rejects geometry beyond the far plane");
TerrainCameraFrustum invalidCameraFrustum = TerrainCameraFrustum.Create(
    Vector3.Zero, yaw: 0f, pitch: 0f, cameraDistance: 0f, aspectRatio: 16f / 9f);
Check(!invalidCameraFrustum.IsValid &&
      invalidCameraFrustum.Intersects(
          new Vector3(100f, 100f, 100f), new Vector3(101f, 101f, 101f)),
    "Invalid camera values fail open instead of hiding terrain");

var prefetchWorld = new TerrainWorldData(
    widthSamples: 128,
    heightSamples: 64,
    depthSamples: 128,
    originMeters: Vector3.Zero);
var prefetchPriorities = new List<TerrainWorldScene.TerrainTilePriority>();
bool behindCameraVisible = TerrainWorldScene.TryAddTilePriority(
    prefetchWorld,
    prefetchPriorities,
    tileX: 0,
    tileY: 0,
    tileZ: 8,
    minSampleX: 0,
    maxSampleX: 8,
    minSampleZ: 64,
    maxSampleZ: 72,
    cameraPosition: new Vector3(4f, 4f, 52f),
    cameraTarget: new Vector3(4f, 4f, 20f),
    cameraYaw: 0f,
    cameraPitch: 0f,
    cameraDistance: 32f,
    aspectRatio: 16f / 9f,
    spacing: 1f,
    haloSamples: 2);
Check(!behindCameraVisible &&
      prefetchPriorities.Count == 1 &&
      !prefetchPriorities[0].FrustumVisible,
    "A tile outside the current frustum remains scheduled as a prefetch candidate");

Check(TerrainWorldScene.GetFullWorldRadiusTiles(prefetchWorld) == 16,
    "Terrain residency covers the entire world independently of camera distance and target");

Vector3 worldCameraPosition = TerrainWorldScene.GetCameraPosition(
    new Vector3(0f, 55f, 0f), 0f, 0.92f, 64f);
Check(worldCameraPosition.Y > TerrainWorldData.WorldHeightMeters,
    "Default world camera starts above the full terrain height");

Vector3 sliceCameraPosition = TerrainWorldScene.GetCameraPosition(
    Vector3.Zero, 0f, 1.18f, 128f);
Check(sliceCameraPosition.Y > TerrainWorldData.WorldHeightMeters,
    "Horizontal-slice camera stays above the full terrain height at Y=0");
Check(TerrainWorldScene.IntersectsCameraFrustum(
        new Vector3(-1f, -21f, -21f), new Vector3(1f, -19f, -19f),
        Vector3.Zero, 0f, 1.18f, 32f, 16f / 9f),
    "Above-ground camera frustum accepts geometry in its downward view");
Check(!TerrainWorldScene.IntersectsCameraFrustum(
        new Vector3(-1f, 39f, 39f), new Vector3(1f, 41f, 41f),
        Vector3.Zero, 0f, 1.18f, 32f, 16f / 9f),
    "Above-ground camera frustum rejects geometry behind the camera");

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

Vector3 cameraTarget = new(0f, 35f, 0f);
Vector3 cameraPosition = TerrainWorldScene.GetCameraPosition(
    cameraTarget, yaw: 0f, pitch: 0.92f, cameraDistance: 32f);
Check(cameraPosition.Y > cameraTarget.Y,
    "Positive camera pitch keeps the orbit camera above the world Y-up target");


float firstBaseDensity = world.GetBaseDensity(32, 30, 8);
float firstCachedDensity = firstSourceTile.GetDensity(32, 30, 8);
float outOfTileBaseDensity = world.GetBaseDensity(32, 30, 400);
float outOfTileCachedDensity = firstSourceTile.GetDensity(32, 30, 400);
Check(BitConverter.SingleToInt32Bits(outOfTileCachedDensity) ==
      BitConverter.SingleToInt32Bits(outOfTileBaseDensity),
    "Global hierarchy probes reuse exact base-density pages outside the local tile snapshot");
Check(BitConverter.SingleToInt32Bits(firstCachedDensity) ==
      BitConverter.SingleToInt32Bits(firstBaseDensity),
    "Base-density page cache preserves exact procedural float samples");

var cacheBeforeNeighbor = world.BaseDensityCacheStatistics;
var neighborSourceTile = world.CaptureTile(new TerrainChunkCoord(1, 0, 0));
float neighborBaseDensity = world.GetBaseDensity(32, 30, 8);
float neighborCachedDensity = neighborSourceTile.GetDensity(32, 30, 8);
var cacheAfterNeighbor = world.BaseDensityCacheStatistics;
Check(BitConverter.SingleToInt32Bits(neighborCachedDensity) ==
      BitConverter.SingleToInt32Bits(neighborBaseDensity),
    "Adjacent tile reuses the exact shared boundary sample");
Check(cacheAfterNeighbor.Hits > cacheBeforeNeighbor.Hits &&
      cacheAfterNeighbor.SampleHits > cacheBeforeNeighbor.SampleHits &&
      cacheAfterNeighbor.Bytes <= (long)cacheAfterNeighbor.Capacity * 16 * 16 * 16 * sizeof(float),
    "Overlapping tile snapshots reuse bounded density pages without locking");

float worldQueryDensity = world.GetDensity(32, 30, 8);
var cacheAfterWorldQuery = world.BaseDensityCacheStatistics;
Check(BitConverter.SingleToInt32Bits(worldQueryDensity) ==
      BitConverter.SingleToInt32Bits(firstBaseDensity) &&
      cacheAfterWorldQuery.SampleHits > cacheAfterNeighbor.SampleHits,
    "World density queries share the same cached samples");

Vector3 latticeWorldPosition = world.OriginMeters +
    new Vector3(32, 30, 8) * TerrainGrid.SampleSpacingMeters;
float continuousLatticeDensity = TerrainDensitySource.GetDensity(
    latticeWorldPosition, world.OriginMeters, world.WidthMeters, world.DepthMeters);
Check(BitConverter.SingleToInt32Bits(continuousLatticeDensity) ==
      BitConverter.SingleToInt32Bits(world.GetBaseDensity(32, 30, 8)),
    "Continuous density evaluation is bit-identical on the canonical source lattice");

Vector3 continuousProbe = world.OriginMeters + new Vector3(5f, 0f, 5f);
float densityAtZero = TerrainDensitySource.GetDensity(
    continuousProbe, world.OriginMeters, world.WidthMeters, world.DepthMeters);
float densityAtQuarter = TerrainDensitySource.GetDensity(
    continuousProbe + new Vector3(0f, 0.25f, 0f),
    world.OriginMeters, world.WidthMeters, world.DepthMeters);
Check(MathF.Abs((densityAtZero - densityAtQuarter) - 0.25f) < 1e-4f,
    "Continuous source evaluation preserves sub-metre vertical density changes");

var planeCorners = new TerrainDensityCorners(
    TerrainWorldData.QuantizeDensity(12f),
    TerrainWorldData.QuantizeDensity(12f),
    TerrainWorldData.QuantizeDensity(4f),
    TerrainWorldData.QuantizeDensity(4f),
    TerrainWorldData.QuantizeDensity(12f),
    TerrainWorldData.QuantizeDensity(12f),
    TerrainWorldData.QuantizeDensity(4f),
    TerrainWorldData.QuantizeDensity(4f));
float planeSurfaceError = planeCorners.SurfaceError(
    actual: 4.25f, interpolated: 4f,
    x: 0.5f, y: 0.5f, z: 0.5f, intervalMeters: 8f);
Vector3 planeGradient = planeCorners.Gradient(0.5f, 0.5f, 0.5f, 8f);
Check(MathF.Abs(planeGradient.Y + 1f) < 1e-4f &&
      MathF.Abs(planeGradient.X) < 1e-4f &&
      MathF.Abs(planeGradient.Z) < 1e-4f &&
      MathF.Abs(planeSurfaceError - 0.25f) < 1e-4f,
    "A linear SDF maps density residual directly to geometric surface displacement");

Span<Vector3> qefPoints = stackalloc Vector3[4]
{
    new(2f, 0f, 0f),
    new(2f, 1f, 0f),
    new(0f, 3f, 0f),
    new(1f, 3f, 1f)
};
Span<Vector3> qefNormals = stackalloc Vector3[4]
{
    Vector3.UnitX,
    Vector3.UnitX,
    Vector3.UnitY,
    Vector3.UnitY
};
Vector3 qefCorner = TerrainQefSolver.Solve(
    qefPoints, qefNormals,
    Vector3.Zero, new Vector3(4f),
    out Vector3 qefAverageNormal);
Check(MathF.Abs(qefCorner.X - 2f) < 1e-3f &&
      MathF.Abs(qefCorner.Y - 3f) < 1e-3f &&
      qefCorner.Z >= 0f && qefCorner.Z <= 4f &&
      qefAverageNormal.LengthSquared() > 0.99f,
    "Hermite QEF solves intersecting planes and keeps the unconstrained axis inside the cell");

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
Check(TerrainSourceHierarchy.TryClassifyUniformForLod(
        world, new TerrainSourceNodeKey(0, 496, 0, 2),
        out short uniformAirDensity, out bool uniformAirProven) &&
      uniformAirDensity < 0 && uniformAirProven,
    "LOD selector can prove an interior air node has no surface before mesh capture");

var hiddenValleyWorld = new HiddenValleyDensityView();
Check(!TerrainSourceHierarchy.TryClassifyUniformForLod(
        hiddenValleyWorld, new TerrainSourceNodeKey(0, 0, 0, 5), out _, out _),
    "LOD classification does not discard a narrow surface valley between the original 3x3x3 probes");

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

var sharedHierarchyCache = new TerrainSourceHierarchy.SharedNodeCache();
var firstCachedTree = TerrainSourceHierarchy.Build(
    world, surfaceBounds, maxNodeCount: 4_096, minimumLevel: 4,
    sharedNodeCache: sharedHierarchyCache);
var adjacentSurfaceBounds = new TerrainSampleBounds(32, 150, 32, 96, 220, 96);
var secondCachedTree = TerrainSourceHierarchy.Build(
    world, adjacentSurfaceBounds, maxNodeCount: 4_096, minimumLevel: 4,
    sharedNodeCache: sharedHierarchyCache);
Check(sharedHierarchyCache.Count > 0 &&
      sharedHierarchyCache.Hits > 0 &&
      firstCachedTree.Leaves.Length > 0 &&
      secondCachedTree.Leaves.Length > 0,
    "Overlapping tile hierarchies reuse shared global ancestor evaluations");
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

TerrainSurfacePacket? runtimeUniformPacket = TerrainWorldScene.BuildUniformTile(
    world.CaptureTile(surfaceTile), surfaceTile);
Check(runtimeUniformPacket is { TriangleCount: > 0 } &&
      runtimeUniformPacket.GeometryHash == surfacePacket!.GeometryHash,
    "Runtime tile builds use the uniform 1 m Surface Nets mesher");

int outwardTriangles = 0;
int inwardTriangles = 0;
for (int i = 0; i < runtimeUniformPacket!.Indices.Length; i += 3)
{
    Vector3 a = runtimeUniformPacket.Positions[(int)runtimeUniformPacket.Indices[i]];
    Vector3 b = runtimeUniformPacket.Positions[(int)runtimeUniformPacket.Indices[i + 1]];
    Vector3 c = runtimeUniformPacket.Positions[(int)runtimeUniformPacket.Indices[i + 2]];
    Vector3 averageNormal =
        runtimeUniformPacket.Normals[(int)runtimeUniformPacket.Indices[i]] +
        runtimeUniformPacket.Normals[(int)runtimeUniformPacket.Indices[i + 1]] +
        runtimeUniformPacket.Normals[(int)runtimeUniformPacket.Indices[i + 2]];
    float orientation = Vector3.Dot(Vector3.Cross(b - a, c - a), averageNormal);
    if (orientation > 1e-7f)
        outwardTriangles++;
    else if (orientation < -1e-7f)
        inwardTriangles++;
}
Check(outwardTriangles > 0 && inwardTriangles == 0,
    "Uniform Surface Nets triangle winding points from solid into air");

Check(TerrainRaycaster.ClassifyFacing(Vector3.UnitZ, -Vector3.UnitZ) == TerrainTriangleSide.Front &&
      TerrainRaycaster.ClassifyFacing(Vector3.UnitZ, Vector3.UnitZ) == TerrainTriangleSide.Back,
    "Ray picking distinguishes front-facing and back-facing terrain surfaces");

TerrainTileSnapshot adaptiveSnapshot = world.CaptureTile(surfaceTile);
TerrainSampleBounds adaptiveCore =
    TerrainAdaptiveChunkMesher.GetCoreBounds(adaptiveSnapshot, surfaceTile);
TerrainSampleBounds adaptiveQuery = adaptiveCore.Expand(adaptiveMinimumCellSamples);
TerrainHierarchyBuildResult adaptiveHierarchy = TerrainSourceHierarchy.Build(
    adaptiveSnapshot,
    adaptiveQuery,
    maxNodeCount: 32_768,
    minimumLevel: adaptiveMinimumLevel,
    maximumInterpolationErrorMeters: 0.35f,
    forceFineTileBounds: adaptiveCore);
TerrainSurfacePacket? adaptivePacket = TerrainAdaptiveChunkMesher.Build(
    adaptiveSnapshot, adaptiveHierarchy, surfaceTile);


TerrainChunkCoord adjacentSurfaceTile = new(
    surfaceTile.X + 1, surfaceTile.Y, surfaceTile.Z);
TerrainTileSnapshot adjacentSnapshot = world.CaptureTile(adjacentSurfaceTile);
TerrainSampleBounds adjacentCore =
    TerrainAdaptiveChunkMesher.GetCoreBounds(adjacentSnapshot, adjacentSurfaceTile);
TerrainSampleBounds adjacentQuery = adjacentCore.Expand(adaptiveMinimumCellSamples);
TerrainHierarchyBuildResult adjacentHierarchy = TerrainSourceHierarchy.Build(
    adjacentSnapshot, adjacentQuery,
    maxNodeCount: 32_768,
    minimumLevel: adaptiveMinimumLevel,
    maximumInterpolationErrorMeters: 0.35f,
    forceFineTileBounds: adjacentCore);

TerrainSampleBounds sharedQuery = new(
    Math.Max(adaptiveQuery.MinX, adjacentQuery.MinX),
    Math.Max(adaptiveQuery.MinY, adjacentQuery.MinY),
    Math.Max(adaptiveQuery.MinZ, adjacentQuery.MinZ),
    Math.Min(adaptiveQuery.MaxX, adjacentQuery.MaxX),
    Math.Min(adaptiveQuery.MaxY, adjacentQuery.MaxY),
    Math.Min(adaptiveQuery.MaxZ, adjacentQuery.MaxZ));

static TerrainSourceNodeKey[] GetSeamLeaves(
    TerrainHierarchyBuildResult hierarchy, int seamX, in TerrainSampleBounds overlap)
{
    var keys = new List<TerrainSourceNodeKey>();
    foreach (TerrainNodeSummary leaf in hierarchy.Leaves)
    {
        int size = leaf.Key.IntervalSize;
        if (leaf.Key.X > seamX || leaf.Key.X + size < seamX ||
            leaf.Key.Y >= overlap.MaxY || leaf.Key.Y + size <= overlap.MinY ||
            leaf.Key.Z >= overlap.MaxZ || leaf.Key.Z + size <= overlap.MinZ)
            continue;
        keys.Add(leaf.Key);
    }

    keys.Sort(static (a, b) =>
    {
        int c = a.X.CompareTo(b.X);
        if (c != 0) return c;
        c = a.Y.CompareTo(b.Y);
        if (c != 0) return c;
        c = a.Z.CompareTo(b.Z);
        return c != 0 ? c : a.Level.CompareTo(b.Level);
    });
    return keys.ToArray();
}

TerrainSourceNodeKey[] leftSeamLeaves =
    GetSeamLeaves(adaptiveHierarchy, adaptiveCore.MaxX, sharedQuery);
TerrainSourceNodeKey[] rightSeamLeaves =
    GetSeamLeaves(adjacentHierarchy, adaptiveCore.MaxX, sharedQuery);
Check(leftSeamLeaves.SequenceEqual(rightSeamLeaves),
    "Adjacent tiles use identical adaptive leaves throughout their shared seam window");

static TerrainSourceNodeKey[] GetSurfaceSeamLeaves(
    TerrainHierarchyBuildResult hierarchy,
    int seamX,
    in TerrainSampleBounds overlap)
{
    var keys = new List<TerrainSourceNodeKey>();
    foreach (TerrainNodeSummary leaf in hierarchy.Leaves)
    {
        if (!leaf.HasSurfaceData)
            continue;

        int size = leaf.Key.IntervalSize;
        if (leaf.Key.X > seamX || leaf.Key.X + size < seamX ||
            leaf.Key.Y >= overlap.MaxY || leaf.Key.Y + size <= overlap.MinY ||
            leaf.Key.Z >= overlap.MaxZ || leaf.Key.Z + size <= overlap.MinZ)
            continue;

        keys.Add(leaf.Key);
    }

    keys.Sort(static (a, b) =>
    {
        int c = a.X.CompareTo(b.X);
        if (c != 0) return c;
        c = a.Y.CompareTo(b.Y);
        if (c != 0) return c;
        c = a.Z.CompareTo(b.Z);
        return c != 0 ? c : a.Level.CompareTo(b.Level);
    });
    return keys.ToArray();
}

TerrainSourceNodeKey[] leftSurfaceSeamLeaves =
    GetSurfaceSeamLeaves(adaptiveHierarchy, adaptiveCore.MaxX, sharedQuery);
TerrainSourceNodeKey[] rightSurfaceSeamLeaves =
    GetSurfaceSeamLeaves(adjacentHierarchy, adaptiveCore.MaxX, sharedQuery);
Check(leftSurfaceSeamLeaves.Length > 0 &&
      leftSurfaceSeamLeaves.SequenceEqual(rightSurfaceSeamLeaves) &&
      leftSurfaceSeamLeaves.All(key =>
          key.IntervalSize == adaptiveMinimumCellSamples),
    "Both sides of a render-tile seam use the same 1 m surface leaves");

var seamVertexMap = new Dictionary<TerrainSourceNodeKey, int>(
    leftSurfaceSeamLeaves.Length + 16);
foreach (TerrainNodeSummary leaf in adaptiveHierarchy.Leaves)
{
    if (!leaf.HasSurfaceData)
        continue;

    TerrainDensityCorners corners = adaptiveHierarchy.GetDensityCorners(leaf);
    bool firstSolid = corners.Get(0) > 0f;
    bool hasCrossing = false;
    for (int corner = 1; corner < 8; corner++)
        hasCrossing |= (corners.Get(corner) > 0f) != firstSolid;

    if (hasCrossing)
        seamVertexMap.Add(leaf.Key, seamVertexMap.Count);
}

static (int Tested, int Missing) CountIncompleteSeamRings(
    TerrainTileSnapshot source,
    TerrainHierarchyBuildResult hierarchy,
    Dictionary<TerrainSourceNodeKey, int> vertexMap,
    int seamX,
    in TerrainSampleBounds overlap)
{
    int tested = 0;
    int missing = 0;
    int minY = Math.Max(overlap.MinY + 1, 1);
    int maxY = Math.Min(overlap.MaxY, source.HeightSamples - 1);
    int minZ = Math.Max(overlap.MinZ + 1, 1);
    int maxZ = Math.Min(overlap.MaxZ, source.DepthSamples - 1);
    Span<int> ring = stackalloc int[4];

    for (int edgeX = seamX - 1; edgeX <= seamX; edgeX++)
    {
        if (edgeX < 0 || edgeX + 1 >= source.WidthSamples)
            continue;

        for (int y = minY; y < maxY; y++)
        for (int z = minZ; z < maxZ; z++)
        {
            if ((source.GetDensity(edgeX, y, z) > 0f) ==
                (source.GetDensity(edgeX + 1, y, z) > 0f))
                continue;

            tested++;
            if (TerrainAdaptiveChunkMesher.GetAdjacentVertices(
                    hierarchy, vertexMap, 0, edgeX, y, z, 1, ring) != 4)
                missing++;
        }
    }

    if (seamX > 0 && seamX + 1 < source.WidthSamples)
    {
        for (int y = overlap.MinY; y < overlap.MaxY; y++)
        for (int z = minZ; z < maxZ; z++)
        {
            if ((source.GetDensity(seamX, y, z) > 0f) ==
                (source.GetDensity(seamX, y + 1, z) > 0f))
                continue;

            tested++;
            if (TerrainAdaptiveChunkMesher.GetAdjacentVertices(
                    hierarchy, vertexMap, 1, seamX, y, z, 1, ring) != 4)
                missing++;
        }

        for (int y = minY; y < maxY; y++)
        for (int z = overlap.MinZ; z < overlap.MaxZ; z++)
        {
            if ((source.GetDensity(seamX, y, z) > 0f) ==
                (source.GetDensity(seamX, y, z + 1) > 0f))
                continue;

            tested++;
            if (TerrainAdaptiveChunkMesher.GetAdjacentVertices(
                    hierarchy, vertexMap, 2, seamX, y, z, 1, ring) != 4)
                missing++;
        }
    }

    return (tested, missing);
}

var seamRings = CountIncompleteSeamRings(
    adaptiveSnapshot, adaptiveHierarchy, seamVertexMap,
    adaptiveCore.MaxX, sharedQuery);
Check(seamRings.Tested > 0 && seamRings.Missing == 0,
    $"All {seamRings.Tested} sign-changing 1 m edges at the tile seam have four incident surface vertices");
Check(adaptiveHierarchy.Statistics.BudgetLimitedLeaves == 0 &&
      adjacentHierarchy.Statistics.BudgetLimitedLeaves == 0,
    "Both sides of the seam stay on the adaptive path without uniform-tile fallback");

Console.WriteLine(
    $"ADAPTIVE tile={surfaceTile} nodes={adaptiveHierarchy.Statistics.GeneratedNodes} " +
    $"leaves={adaptiveHierarchy.Statistics.LeafNodes} " +
    $"surfaceLeaves={adaptiveHierarchy.Statistics.SurfaceCandidateLeaves + adaptiveHierarchy.Statistics.UncertainLeaves} " +
    $"corners={adaptiveHierarchy.Statistics.StoredCornerValues} " +
    $"denseSamples={adaptiveHierarchy.Statistics.DenseEquivalentSamples} " +
    $"triangles={adaptivePacket?.TriangleCount ?? 0} " +
    $"uniformTriangles={surfacePacket?.TriangleCount ?? 0} " +
    $"fallback={adaptiveHierarchy.Statistics.BudgetLimitedLeaves}");
Check(adaptiveHierarchy.Statistics.StoredCornerValues <
      adaptiveHierarchy.Statistics.DenseEquivalentSamples,
    "Adaptive field stores fewer surface corner samples than a dense tile");
Check(adaptivePacket is { TriangleCount: > 0 },
    "Adaptive density leaves produce a surface mesh");
Check(adaptiveHierarchy.Statistics.BudgetLimitedLeaves == 0,
    "Smooth surface tile stays within the adaptive node budget");
Check(adaptivePacket!.TriangleCount < surfacePacket!.TriangleCount,
    "Adaptive field emits fewer triangles than the uniform reference");
bool repeatedTriangleIndex = false;
for (int i = 0; i < adaptivePacket.Indices.Length; i += 3)
{
    uint a = adaptivePacket.Indices[i];
    uint b = adaptivePacket.Indices[i + 1];
    uint c = adaptivePacket.Indices[i + 2];
    if (a == b || b == c || c == a)
    {
        repeatedTriangleIndex = true;
        break;
    }
}
Check(!repeatedTriangleIndex,
    "Adaptive transition polygons do not emit triangles with repeated vertex indices");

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

ulong editedColumnMask = world.GetEditedVerticalTileMask(1, 4);
ulong adjacentEditedColumnMask = world.GetEditedVerticalTileMask(2, 4);
Check(HasVerticalTile(editedColumnMask, 43) &&
      HasVerticalTile(editedColumnMask, 44) &&
      HasVerticalTile(adjacentEditedColumnMask, 43) &&
      HasVerticalTile(adjacentEditedColumnMask, 44),
    "A 16 m edited storage page registers all overlapping 8 m render tiles and halo layers");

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

// This edited page belongs to the neighbouring tile and is outside the left
// snapshot's local block array. Its shared ancestors must still refine equally.
short[] remotePage = CreateBaseBlock(
    world, 3, 21, 2,
    48, 52, islandMinY, islandMaxY, islandMinZ, islandMaxZ);
world.LoadBlock(3, 21, 2, remotePage,
    ReadOnlySpan<ushort>.Empty, ReadOnlySpan<ushort>.Empty);

TerrainSurfacePacket? islandPacket = BuildReferenceMesh(
    world, islandTile, "detached-solid-across-pages");

TerrainChunkCoord adjacentIslandTile = new(1, islandTile.Y, islandTile.Z);
TerrainTileSnapshot editedLeftSnapshot = world.CaptureTile(islandTile);
TerrainTileSnapshot editedRightSnapshot = world.CaptureTile(adjacentIslandTile);
TerrainSampleBounds editedLeftCore =
    TerrainAdaptiveChunkMesher.GetCoreBounds(editedLeftSnapshot, islandTile);
TerrainSampleBounds editedRightCore =
    TerrainAdaptiveChunkMesher.GetCoreBounds(editedRightSnapshot, adjacentIslandTile);
TerrainSampleBounds editedLeftQuery = editedLeftCore.Expand(adaptiveMinimumCellSamples);
TerrainSampleBounds editedRightQuery = editedRightCore.Expand(adaptiveMinimumCellSamples);
TerrainHierarchyBuildResult editedLeftHierarchy = TerrainSourceHierarchy.Build(
    editedLeftSnapshot, editedLeftQuery,
    maxNodeCount: 32_768,
    minimumLevel: adaptiveMinimumLevel,
    maximumInterpolationErrorMeters: 0.35f,
    forceFineTileBounds: editedLeftCore);
TerrainHierarchyBuildResult editedRightHierarchy = TerrainSourceHierarchy.Build(
    editedRightSnapshot, editedRightQuery,
    maxNodeCount: 32_768,
    minimumLevel: adaptiveMinimumLevel,
    maximumInterpolationErrorMeters: 0.35f,
    forceFineTileBounds: editedRightCore);
TerrainSampleBounds editedSharedQuery = new(
    Math.Max(editedLeftQuery.MinX, editedRightQuery.MinX),
    Math.Max(editedLeftQuery.MinY, editedRightQuery.MinY),
    Math.Max(editedLeftQuery.MinZ, editedRightQuery.MinZ),
    Math.Min(editedLeftQuery.MaxX, editedRightQuery.MaxX),
    Math.Min(editedLeftQuery.MaxY, editedRightQuery.MaxY),
    Math.Min(editedLeftQuery.MaxZ, editedRightQuery.MaxZ));
Check(
    GetSeamLeaves(editedLeftHierarchy, editedLeftCore.MaxX, editedSharedQuery)
        .SequenceEqual(GetSeamLeaves(editedRightHierarchy, editedLeftCore.MaxX, editedSharedQuery)),
    "A sparse edit in the neighbouring page keeps both tiles' shared hierarchy identical");
Check(islandPacket is { TriangleCount: > 0 },
    "Reference mesher retains a detached edited solid");

// Experimental camera-driven volumetric LOD regression checks.
var lodWorld = new TerrainWorldData(
    widthSamples: 128,
    heightSamples: 128,
    depthSamples: 128,
    originMeters: Vector3.Zero);

var lodSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodCamera farLodCamera = new(
    Position: new Vector3(-100_000f, 100_000f, -100_000f),
    ViewportHeight: 1080,
    VerticalFovRadians: MathF.PI / 3f,
    TargetErrorPixels: 1.5f);

var bootstrapSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodSelectionResult bootstrapSelection =
    bootstrapSelector.SelectCoarseBootstrap(
        lodWorld.CaptureLodSelectionSnapshot(), farLodCamera);
Check(bootstrapSelection.Statistics.RootCount == 8 &&
      bootstrapSelection.Chunks.Length == 8 &&
      bootstrapSelection.Chunks.All(command =>
          command.Node.Lod == 2 && command.TransitionMask == 0) &&
      TerrainLodSelector.IsBalanced(bootstrapSelection.Chunks, maximumLod: 2),
    "Initial coarse bootstrap covers every world root without cross-root transitions");

var oneMeterSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 0);
TerrainLodSelectionResult oneMeterSelection =
    oneMeterSelector.Select(lodWorld, farLodCamera);
Check(oneMeterSelection.Statistics.RootCount == 512 &&
      oneMeterSelection.Chunks.Length == 512 &&
      oneMeterSelection.Chunks.All(command =>
          command.Node.Lod == 0 && command.TransitionMask == 0) &&
      TerrainLodSelector.IsBalanced(oneMeterSelection.Chunks, maximumLod: 0),
    "One-metre-only LOD covers the full world without coarse nodes or transition seams");

TerrainLodSelectionResult farLodSelection =
    lodSelector.Select(lodWorld, farLodCamera);

bool AllRootVolumesCovered()
{
    for (int z = 0; z < 2; z++)
    for (int y = 0; y < 2; y++)
    for (int x = 0; x < 2; x++)
    {
        var root = new TerrainLodNodeKey(2, x, y, z);
        bool covered = false;

        foreach (TerrainLodDrawCommand command in farLodSelection.Chunks)
        {
            TerrainLodNodeKey ancestor = command.Node;
            while (ancestor.Lod < 2)
                ancestor = ancestor.Parent;

            if (ancestor == root)
            {
                covered = true;
                break;
            }
        }

        if (!covered)
            return false;
    }

    return true;
}

Check(farLodSelection.Statistics.RootCount == 8 &&
      AllRootVolumesCovered(),
    "Camera-driven LOD keeps every world root even when the camera is far outside the map");
Check(TerrainLodSelector.IsBalanced(farLodSelection.Chunks, maximumLod: 2),
    "Far-world LOD selection remains balanced to the 2:1 Transvoxel rule");
Check(farLodSelection.CommandSet is { } farCommandSet &&
      farCommandSet.Count == farLodSelection.Chunks.Length &&
      farCommandSet.SetEquals(farLodSelection.Chunks),
    "The background selector publishes an immutable-ready command lookup with its ordered result");
Check(farLodSelection.NodeLookup is { } farNodeLookup &&
      farNodeLookup.Count == farLodSelection.Chunks.Length &&
      farLodSelection.Chunks.All(command =>
          farNodeLookup.TryGetValue(command.Node, out TerrainLodDrawCommand indexed) &&
          indexed == command),
    "The background selector publishes a node-to-command spatial lookup for local edits");

TerrainLodCamera nearLodCamera = farLodCamera with
{
    Position = new Vector3(32f, 32f, 32f)
};

var bootstrapIncrementalSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodSelectionResult bootstrapIncremental = bootstrapIncrementalSelector.SelectCoarseBootstrap(
    lodWorld.CaptureLodSelectionSnapshot(),
    farLodCamera);
TerrainLodSelectionResult refinedAfterBootstrap =
    bootstrapIncrementalSelector.SelectCameraIncremental(
        lodWorld.CaptureLodSelectionSnapshot(),
        nearLodCamera);
var freshNearSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodSelectionResult freshNearSelection =
    freshNearSelector.Select(lodWorld.CaptureLodSelectionSnapshot(), nearLodCamera);
Check(bootstrapIncremental.Chunks.All(command => command.Node.Lod == 2) &&
      refinedAfterBootstrap.Chunks.Any(command => command.Node.Lod < 2) &&
      refinedAfterBootstrap.Signature == freshNearSelection.Signature &&
      TerrainLodSelector.IsBalanced(refinedAfterBootstrap.Chunks, maximumLod: 2),
    "Camera refinement performs a full first error evaluation after coarse bootstrap");
 
TerrainLodSelectionResult nearLodSelection =
    lodSelector.Select(lodWorld, nearLodCamera);
Check(nearLodSelection.Chunks.Any(chunk => chunk.Node.Lod < 2) &&
      TerrainLodSelector.IsBalanced(nearLodSelection.Chunks, maximumLod: 2),
    "Moving the camera near the surface requests finer geometry without breaking 2:1 balance");
Check(nearLodSelection.Signature != farLodSelection.Signature,
    "Camera-driven topology changes produce a different stable selection signature");

var incrementalLodSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodSelectionResult incrementalFar =
    incrementalLodSelector.Select(lodWorld, farLodCamera);
TerrainLodCamera slightlyMovedFarCamera = farLodCamera with
{
    Position = farLodCamera.Position + new Vector3(1.5f, 0f, 0f)
};
TerrainLodSelectionResult unchangedIncremental =
    incrementalLodSelector.SelectCameraIncremental(
        lodWorld.CaptureLodSelectionSnapshot(),
        slightlyMovedFarCamera);
Check(ReferenceEquals(incrementalFar.Chunks, unchangedIncremental.Chunks) &&
      ReferenceEquals(incrementalFar.CommandSet, unchangedIncremental.CommandSet) &&
      unchangedIncremental.Statistics.CameraCandidateNodes == 0,
    "A distant camera move reuses the command snapshot without traversing the world");

TerrainLodSelectionResult incrementalNear =
    incrementalLodSelector.SelectCameraIncremental(
        lodWorld.CaptureLodSelectionSnapshot(),
        nearLodCamera);
Check(incrementalNear.Chunks.Any(chunk => chunk.Node.Lod < 2) &&
      TerrainLodSelector.IsBalanced(incrementalNear.Chunks, maximumLod: 2) &&
      incrementalNear.Statistics.CameraCandidateNodes > 0,
    "Camera-local LOD update refines nearby candidates and preserves 2:1 balance");

TerrainLodSelectionResult incrementalFarAgain =
    incrementalLodSelector.SelectCameraIncremental(
        lodWorld.CaptureLodSelectionSnapshot(),
        farLodCamera);
Check(TerrainLodSelector.IsBalanced(incrementalFarAgain.Chunks, maximumLod: 2) &&
      incrementalFarAgain.Chunks.Length <= incrementalNear.Chunks.Length,
    "Moving away merges camera-driven refinements without breaking 2:1 balance");

Check(TerrainLodDataTables.RegularCellClass.Length == 256 &&
      TerrainLodDataTables.RegularVertexData.Length == 256 &&
      TerrainLodDataTables.RegularCellDataTable.Length == 16 &&
      TerrainLodDataTables.TransitionCellClass.Length == 512 &&
      TerrainLodDataTables.TransitionVertexData.Length == 512 &&
      TerrainLodDataTables.TransitionCellDataTable.Length == 56 &&
      TerrainLodDataTables.TransitionCornerData.Length == 13,
    "All regular and transition Transvoxel lookup tables are present");

// A synthetic plane crosses a 64 m coarse node and its four vertical side faces.
// All source blocks are immutable snapshots; regular and transition cells read the
// exact same 1 m field.
var planeWorld = new TerrainWorldData(
    widthSamples: 65,
    heightSamples: 65,
    depthSamples: 65,
    originMeters: Vector3.Zero);
const int sourceBlockSide = TerrainGrid.StorageBlockSize;
for (int blockZ = 0; blockZ < 5; blockZ++)
for (int blockY = 0; blockY < 5; blockY++)
for (int blockX = 0; blockX < 5; blockX++)
{
    var density = new short[sourceBlockSide * sourceBlockSide * sourceBlockSide];
    for (int z = 0; z < sourceBlockSide; z++)
    for (int y = 0; y < sourceBlockSide; y++)
    for (int x = 0; x < sourceBlockSide; x++)
    {
        int globalY = blockY * sourceBlockSide + y;
        int index = x + y * sourceBlockSide +
            z * sourceBlockSide * sourceBlockSide;
        density[index] = TerrainWorldData.QuantizeDensity(16.25f - globalY);
    }

    planeWorld.LoadBlock(
        blockX, blockY, blockZ,
        density,
        ReadOnlySpan<ushort>.Empty,
        ReadOnlySpan<ushort>.Empty);
}

var coarsePlaneNode = new TerrainLodNodeKey(1, 0, 0, 0);
const byte verticalFaceTransitions =
    (byte)((1 << (int)TerrainCubeFace.NegativeX) |
           (1 << (int)TerrainCubeFace.PositiveX) |
           (1 << (int)TerrainCubeFace.NegativeZ) |
           (1 << (int)TerrainCubeFace.PositiveZ));
var planeCommand = new TerrainLodDrawCommand(
    coarsePlaneNode,
    verticalFaceTransitions);
TerrainTileSnapshot planeSnapshot = planeWorld.CaptureLodChunk(
    coarsePlaneNode,
    chunkCells: 32);
TerrainLodMeshPacket? planePacket = new TerrainLodTransvoxelMesher().Build(
    planeSnapshot,
    planeCommand,
    chunkCells: 32);

Check(planePacket is { TriangleCount: > 0 } &&
      planePacket.Positions.Length == planePacket.Normals.Length &&
      planePacket.MaterialIds.Length == planePacket.TriangleCount &&
      planePacket.Flags.Length == planePacket.TriangleCount &&
      planePacket.Indices.All(index => index < (uint)planePacket.Positions.Length),
    "Transvoxel regular and four transition faces produce a valid indexed plane packet");

// Check an actual coarse-to-fine seam: one 64 m coarse node borders two
// 32 m fine nodes on +X. The surface is an analytic plane at Y=16.25 m.
var seamWorld = new TerrainWorldData(
    widthSamples: 97,
    heightSamples: 65,
    depthSamples: 65,
    originMeters: Vector3.Zero);
for (int blockZ = 0; blockZ < 5; blockZ++)
for (int blockY = 0; blockY < 5; blockY++)
for (int blockX = 0; blockX < 7; blockX++)
{
    var density = new short[sourceBlockSide * sourceBlockSide * sourceBlockSide];
    for (int z = 0; z < sourceBlockSide; z++)
    for (int y = 0; y < sourceBlockSide; y++)
    for (int x = 0; x < sourceBlockSide; x++)
    {
        int globalY = blockY * sourceBlockSide + y;
        int index = x + y * sourceBlockSide +
            z * sourceBlockSide * sourceBlockSide;
        density[index] = TerrainWorldData.QuantizeDensity(16.25f - globalY);
    }

    seamWorld.LoadBlock(
        blockX, blockY, blockZ, density,
        ReadOnlySpan<ushort>.Empty, ReadOnlySpan<ushort>.Empty);
}

var seamMesher = new TerrainLodTransvoxelMesher();
var coarseSeamNode = new TerrainLodNodeKey(1, 0, 0, 0);
var coarseSeamPacket = seamMesher.Build(
    seamWorld.CaptureLodChunk(coarseSeamNode, 32),
    new TerrainLodDrawCommand(
        coarseSeamNode,
        (byte)(1 << (int)TerrainCubeFace.PositiveX)),
    32);
var fineSeamNodeA = new TerrainLodNodeKey(0, 2, 0, 0);
var fineSeamNodeB = new TerrainLodNodeKey(0, 2, 0, 1);
var fineSeamPacketA = seamMesher.Build(
    seamWorld.CaptureLodChunk(fineSeamNodeA, 32),
    new TerrainLodDrawCommand(fineSeamNodeA, 0),
    32);
var fineSeamPacketB = seamMesher.Build(
    seamWorld.CaptureLodChunk(fineSeamNodeB, 32),
    new TerrainLodDrawCommand(fineSeamNodeB, 0),
    32);

static (long X, long Y, long Z) QuantizeSeamPoint(Vector3 point) =>
    ((long)Math.Round(point.X * 10_000d),
     (long)Math.Round(point.Y * 10_000d),
     (long)Math.Round(point.Z * 10_000d));

var seamEdgeCounts = new Dictionary<(
    (long X, long Y, long Z) A,
    (long X, long Y, long Z) B), int>();

void CountSeamEdges(TerrainLodMeshPacket packet)
{
    for (int i = 0; i < packet.Indices.Length; i += 3)
    {
        for (int edge = 0; edge < 3; edge++)
        {
            Vector3 a = packet.Positions[checked((int)packet.Indices[i + edge])];
            Vector3 b = packet.Positions[checked((int)packet.Indices[i + ((edge + 1) % 3)])];

            if (MathF.Abs(a.X - 64f) > 0.001f ||
                MathF.Abs(b.X - 64f) > 0.001f ||
                MathF.Abs(a.Y - 16.25f) > 0.001f ||
                MathF.Abs(b.Y - 16.25f) > 0.001f ||
                a.Z <= 0.001f || b.Z <= 0.001f ||
                a.Z >= 63.999f || b.Z >= 63.999f)
                continue;

            var ka = QuantizeSeamPoint(a);
            var kb = QuantizeSeamPoint(b);
            if (ka.CompareTo(kb) > 0)
                (ka, kb) = (kb, ka);

            var key = (ka, kb);
            seamEdgeCounts.TryGetValue(key, out int count);
            seamEdgeCounts[key] = count + 1;
        }
    }
}

if (coarseSeamPacket is TerrainLodMeshPacket coarseSeam &&
    fineSeamPacketA is TerrainLodMeshPacket fineSeamA &&
    fineSeamPacketB is TerrainLodMeshPacket fineSeamB)
{
    CountSeamEdges(coarseSeam);
    CountSeamEdges(fineSeamA);
    CountSeamEdges(fineSeamB);
}

Check(coarseSeamPacket is { TriangleCount: > 0 } &&
      fineSeamPacketA is { TriangleCount: > 0 } &&
      fineSeamPacketB is { TriangleCount: > 0 } &&
      seamEdgeCounts.Count > 0 &&
      seamEdgeCounts.Values.All(count => count == 2),
    "A 2:1 +X coarse/fine plane seam has two incident triangles per shared boundary edge");

if (planePacket is TerrainLodMeshPacket validPlanePacket)
{
    TerrainSurfacePacket gpuReadyPlane =
        TerrainLodPacketAdapter.ToSurfacePacket(validPlanePacket);
    Check(gpuReadyPlane.GeometryHash == validPlanePacket.GeometryHash &&
          gpuReadyPlane.TriangleCount == validPlanePacket.TriangleCount &&
          gpuReadyPlane.Chunk.X >= 0 &&
          ReferenceEquals(gpuReadyPlane.Indices, validPlanePacket.Indices),
        "Transvoxel packets adapt without copying the immutable index array");

    Check(
        TerrainLodPacketAdapter.GetRendererKey(validPlanePacket, stagingGeneration: 0) !=
        TerrainLodPacketAdapter.GetRendererKey(validPlanePacket, stagingGeneration: 1),
        "LOD staging keys keep replacement meshes separate from the active coverage");

    TerrainChunkCoord encodedLodKey = TerrainLodPacketAdapter.GetRendererKey(
        new TerrainLodNodeKey(1, 5, 6, 7), transitionMask: 0b10_0101, stagingGeneration: 37);
    Check(TerrainLodPacketAdapter.TryDecodeRendererKey(
            encodedLodKey, out TerrainLodDrawCommand decodedCommand) &&
          decodedCommand.Node == new TerrainLodNodeKey(1, 5, 6, 7) &&
          decodedCommand.TransitionMask == 0b10_0101 &&
          TerrainLodPacketAdapter.GetRootKey(decodedCommand.Node, 3) ==
              new TerrainLodRootKey(1, 1, 1),
        "Renderer keys decode to their LOD node and root coverage group");

    var boundaryTransition = new TerrainLodDrawCommand(
        new TerrainLodNodeKey(2, 1, 0, 0),
        (byte)(1 << (int)TerrainCubeFace.PositiveX));
    Check(TerrainLodPacketAdapter.TryGetTransitionNeighbourRoot(
            boundaryTransition, 3, TerrainCubeFace.PositiveX,
            out TerrainLodRootKey positiveRoot) &&
          positiveRoot == new TerrainLodRootKey(1, 0, 0),
        "A transition on a root's positive face links publication to the adjacent root");

    var staleActiveTransition = new TerrainLodDrawCommand(
        new TerrainLodNodeKey(3, 0, 0, 0),
        (byte)(1 << (int)TerrainCubeFace.PositiveX));
    Check(!TerrainLodPacketAdapter.IsNodeWithinMaximumLod(
              staleActiveTransition.Node, maximumLod: 0) &&
          !TerrainLodPacketAdapter.TryGetTransitionNeighbourRoot(
              staleActiveTransition, 0, TerrainCubeFace.PositiveX, out _),
        "Old active LOD 3 transitions are ignored while replacing coverage with maximum LOD 0");

    var interiorTransition = new TerrainLodDrawCommand(
        new TerrainLodNodeKey(2, 0, 0, 0),
        (byte)(1 << (int)TerrainCubeFace.PositiveX));
    Check(!TerrainLodPacketAdapter.TryGetTransitionNeighbourRoot(
            interiorTransition, 3, TerrainCubeFace.PositiveX, out _),
        "An internal LOD transition does not add an unnecessary cross-root dependency");
}

// Edited sparse storage is never allowed to collapse to a coarser representation.
var editProtectedWorld = new TerrainWorldData(
    widthSamples: 128,
    heightSamples: 128,
    depthSamples: 128,
    originMeters: Vector3.Zero);
short[] editedLodBlock = new short[
    TerrainGrid.StorageBlockSize *
    TerrainGrid.StorageBlockSize *
    TerrainGrid.StorageBlockSize];
editProtectedWorld.LoadBlock(
    0, 0, 0, editedLodBlock,
    ReadOnlySpan<ushort>.Empty,
    ReadOnlySpan<ushort>.Empty);
Check(!TerrainSourceHierarchy.TryClassifyUniformForLod(
        editProtectedWorld, new TerrainSourceNodeKey(0, 0, 0, 4), out _, out _) &&
      editProtectedWorld.GetMaximumAllowedLod(
        new TerrainLodNodeKey(0, 0, 0, 0),
        chunkCells: 32,
        requestedMaximum: 3) == 0 &&
      editProtectedWorld.GetMaximumAllowedLod(
        new TerrainLodNodeKey(2, 0, 0, 0),
        chunkCells: 32,
        requestedMaximum: 3) == 0 &&
      editProtectedWorld.GetMaximumAllowedLod(
        new TerrainLodNodeKey(3, 0, 0, 0),
        chunkCells: 32,
        requestedMaximum: 3) == 0,
    "Camera LOD preserves edited source pages from fine leaves through coarse roots");

// Local edit LOD selection must refine the brush area without traversing/replacing
// unrelated roots, and it must rebalance any coarse neighbours touched by the edit.
var localLodWorld = new TerrainWorldData(
    widthSamples: 512,
    heightSamples: 512,
    depthSamples: 512,
    originMeters: Vector3.Zero);
var localLodSelector = new TerrainLodSelector(chunkCells: 16, maxLod: 2);
TerrainLodSelectionResult localLodBefore =
    localLodSelector.Select(localLodWorld, farLodCamera);
int fullRootTraversalCount = localLodSelector.LastVisitedRootCount;
TerrainLodDrawCommand[] remoteRootBefore = localLodBefore.Chunks
    .Where(static command =>
        command.Node.Lod == 2 &&
        command.Node.X == 7 &&
        command.Node.Y == 7 &&
        command.Node.Z == 7)
    .ToArray();

localLodWorld.LoadBlock(
    16, 16, 16,
    new short[TerrainGrid.StorageBlockSize *
              TerrainGrid.StorageBlockSize *
              TerrainGrid.StorageBlockSize],
    ReadOnlySpan<ushort>.Empty,
    ReadOnlySpan<ushort>.Empty);
var localChangedBounds = new TerrainSampleBounds(256, 256, 256, 272, 272, 272);
TerrainLodSelectionResult localLodAfter = localLodSelector.SelectLocal(
    localLodWorld.CaptureLodSelectionSnapshot(),
    farLodCamera,
    localChangedBounds);
int localRootTraversalCount = localLodSelector.LastVisitedRootCount;

bool HasFineLeafAtEditedPage() =>
    localLodAfter.Chunks.Any(command =>
    {
        if (command.Node.Lod != 0)
            return false;

        TerrainSampleBounds bounds = command.Node.Bounds(chunkCells: 16);
        return bounds.MinX <= 256 && bounds.MaxX > 256 &&
               bounds.MinY <= 256 && bounds.MaxY > 256 &&
               bounds.MinZ <= 256 && bounds.MaxZ > 256;
    });

TerrainLodDrawCommand[] remoteRootAfter = localLodAfter.Chunks
    .Where(static command =>
        command.Node.Lod == 2 &&
        command.Node.X == 7 &&
        command.Node.Y == 7 &&
        command.Node.Z == 7)
    .ToArray();

Check(localRootTraversalCount < fullRootTraversalCount,
    $"Local LOD selection revisits only {localRootTraversalCount} of {fullRootTraversalCount} world roots");
Check(HasFineLeafAtEditedPage(),
    "Local LOD selection refines the newly edited source page to the finest level");
Check(TerrainLodSelector.IsBalanced(localLodAfter.Chunks, maximumLod: 2),
    "Local LOD selection preserves the 2:1 balance across its edit boundary");
Check(remoteRootBefore.Length == 1 &&
      remoteRootAfter.SequenceEqual(remoteRootBefore),
    "Local LOD selection leaves a distant untouched root and its draw command unchanged");

TerrainLodSelectionResult stableLocalLod = localLodSelector.SelectLocal(
    localLodWorld.CaptureLodSelectionSnapshot(),
    farLodCamera,
    localChangedBounds);
Check(ReferenceEquals(localLodAfter.Chunks, stableLocalLod.Chunks) &&
      ReferenceEquals(localLodAfter.CommandSet, stableLocalLod.CommandSet) &&
      ReferenceEquals(localLodAfter.NodeLookup, stableLocalLod.NodeLookup),
    "Local LOD updates with unchanged topology reuse full-world command, set and lookup arrays");

var earthLikeRegion = PlanetRegionFrame.Create(
    PlanetRegionFrame.DefaultRadiusMeters,
    latitudeDegrees: 0f,
    longitudeDegrees: 0f);
Vector3 regionEastPoint = new(1_200f, 0f, 0f);
PlanetPosition eastPlanetPosition = earthLikeRegion.ToPlanetPosition(regionEastPoint);
Vector3 eastRoundTrip = earthLikeRegion.ToRegionCoordinates(eastPlanetPosition);
Check(Math.Abs(eastPlanetPosition.Length - PlanetRegionFrame.DefaultRadiusMeters) < 0.001d,
    "A region surface point remains on the configured planetary sphere");
Check(Vector3.Distance(eastRoundTrip, regionEastPoint) < 0.001f,
    "Double-precision ECEF coordinates round-trip back to exact local metre coordinates");

Vector3 curvedEastPoint = earthLikeRegion.ToCurvedLocalPosition(regionEastPoint);
Check(curvedEastPoint.X < regionEastPoint.X && curvedEastPoint.Y < 0f,
    "A flat local region maps to the correctly curved spherical surface without stretching its geodesic distance");
Check(MathF.Abs(
        PlanetRegionFrame.SurfaceDistanceMeters(regionEastPoint) - 1_200f) < 0.001f,
    "Local terrain distances remain measured in real metres along the planetary surface");

PlanetGeographicCoordinates eastCoordinates = earthLikeRegion.CoordinatesAt(regionEastPoint);
Check(eastCoordinates.LongitudeDegrees > 0f &&
      MathF.Abs(eastCoordinates.LatitudeDegrees) < 0.001f,
    "Positive local X moves eastward along the equator");

Vector3 transportedUp = earthLikeRegion.DirectionAt(
    Vector3.UnitY, regionEastPoint);
Check(transportedUp.X > 0f && transportedUp.Y < 1f &&
      MathF.Abs(transportedUp.Length() - 1f) < 1e-5f,
    "Local up is parallel-transported as the region follows planetary curvature");

Check(MathF.Abs(PlanetCompass.CameraHeadingDegrees(0f) - 180f) < 0.001f &&
      MathF.Abs(PlanetCompass.CameraHeadingDegrees(MathF.PI * 0.5f) - 90f) < 0.001f,
    "Camera orbit yaw maps to compass headings using the +Z north / +X east convention");
Check(PlanetCompass.CardinalName(0f) == "С" &&
      PlanetCompass.CardinalName(90f) == "В" &&
      PlanetCompass.CardinalName(180f) == "Ю" &&
      PlanetCompass.CardinalName(270f) == "З",
    "Compass bearings resolve to the four cardinal directions");

Check(MathF.Abs(
        new SolarLighting(Vector3.UnitZ, Vector3.One, 0f, 0f, 0f).AzimuthDegrees) < 0.001f &&
      MathF.Abs(
        new SolarLighting(Vector3.UnitX, Vector3.One, 0f, 0f, 0f).AzimuthDegrees - 90f) < 0.001f,
    "Solar azimuth is clockwise from north and increases toward east");

SolarLighting equinoxNoon = SolarModel.Evaluate(
    new DateTimeOffset(2026, 3, 20, 12, 0, 0, TimeSpan.Zero),
    latitudeDegrees: 0f,
    longitudeDegrees: 0f);
Check(equinoxNoon.ElevationRadians > 1.4f &&
      equinoxNoon.DirectIntensity > 0f &&
      equinoxNoon.Daylight > 0.9f,
    "Solar ephemeris produces high daylight and direct light near equatorial equinox noon");

Console.WriteLine(
    $"PASS ALL {passed} checks; surfaceLeaves={surfaceTree.Leaves.Length}; " +
    $"caveLeaves={caveTree.Leaves.Length}; budgetFallbacks={budgetTree.Statistics.BudgetLimitedLeaves}");

internal sealed class HiddenValleyDensityView : ITerrainDensityView
{
    public int WidthSamples => 513;
    public int HeightSamples => 256;
    public int DepthSamples => 513;
    public float WidthMeters => WidthSamples - 1;
    public float DepthMeters => DepthSamples - 1;
    public Vector3 OriginMeters => Vector3.Zero;
    public long Version => 1;

    public float GetDensity(int x, int y, int z)
    {
        float dx = x - 12f;
        float dz = z - 12f;
        float height = dx * dx + dz * dz <= 9f ? 20f : 40f;
        return height - y;
    }

    public ushort GetMaterialId(int x, int y, int z, bool knownSolid) =>
        knownSolid ? (ushort)1 : (ushort)0;

    public ushort GetFlags(int x, int y, int z) => 0;

    public bool IntersectsStoredBlocks(in TerrainSourceNodeKey key) => false;
}
