using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainBrushStroke(
    Vector3 Center,
    float RadiusMeters,
    float Strength,
    ushort MaterialId);

internal enum TerrainLodFastEditMode : byte
{
    Raise, Lower, Carve, Fill, Smooth, Flatten, Paint
}

internal readonly record struct TerrainFastLodEdit(
    long Id,
    TerrainLodFastEditMode Mode,
    TerrainBrushStroke Stroke,
    TerrainSampleBounds SampleBounds,
    long CommittedSourceVersion);

internal readonly record struct TerrainPendingBrushEdit(
    long Id,
    ITerrainBrush Brush,
    TerrainBrushStroke Stroke);

internal readonly record struct TerrainBrushEditBuildResult(
    long Id,
    long ExpectedVersion,
    TerrainWorldData Fork,
    TerrainSampleBounds ChangedBounds);

internal interface ITerrainBrush
{
    string Name { get; }
    string Description { get; }
    TerrainLodFastEditMode FastLodMode { get; }
    TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke);
}
string Description { get; }
    TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke);
}

internal static class TerrainBrushCatalog
{
    private static readonly ITerrainBrush[] Brushes =
    [
        new RaiseTerrainBrush(),
        new LowerTerrainBrush(),
        new CarveTerrainBrush(),
        new FillTerrainBrush(),
        new SmoothTerrainBrush(),
        new FlattenTerrainBrush(),
        new PaintTerrainBrush()
    ];

    public static ReadOnlySpan<ITerrainBrush> All => Brushes;

    public static ITerrainBrush Get(int index) =>
        Brushes[Math.Clamp(index, 0, Brushes.Length - 1)];
}
