namespace RimClone.Engine.Terrain;

internal sealed class LowerTerrainBrush : ITerrainBrush
{
    public string Name => "Опустить";
    public string Description => "Уменьшает плотность под кистью и опускает поверхность.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Lower;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new LowerDensityOperation());
}
