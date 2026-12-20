namespace RimClone.Engine.Terrain;

internal sealed class PaintTerrainBrush : ITerrainBrush
{
    public string Name => "Материал";
    public string Description => "Назначает MaterialId твёрдым отсчётам под кистью.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Paint;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.PaintMaterialSphere(stroke.Center, stroke.RadiusMeters, stroke.MaterialId);
}
