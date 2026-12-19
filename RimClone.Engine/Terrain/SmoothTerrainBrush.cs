namespace RimClone.Engine.Terrain;

internal sealed class SmoothTerrainBrush : ITerrainBrush
{
    public string Name => "Сгладить";
    public string Description => "Смешивает плотность с шестью соседними отсчётами.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Smooth;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new SmoothDensityOperation());
}
