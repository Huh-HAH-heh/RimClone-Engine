namespace RimClone.Engine.Terrain;

internal sealed class CarveTerrainBrush : ITerrainBrush
{
    public string Name => "Выкопать";
    public string Description => "Вычитает сферический объём из существующего SDF.";

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new CarveDensityOperation());
}
