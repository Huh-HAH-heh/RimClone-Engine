using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainBrushStroke(
    Vector3 Center,
    float RadiusMeters,
    float Strength,
    ushort MaterialId);

internal interface ITerrainBrush
{
    string Name { get; }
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
