namespace RimClone.Engine.Terrain;

internal sealed class FillTerrainBrush : ITerrainBrush
{
    public string Name => "Заполнить";
    public string Description => "Добавляет сферический объём в существующий SDF.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Fill;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new FillDensityOperation());
}
