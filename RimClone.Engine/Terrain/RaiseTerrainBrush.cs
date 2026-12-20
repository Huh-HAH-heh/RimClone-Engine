namespace RimClone.Engine.Terrain;

internal sealed class RaiseTerrainBrush : ITerrainBrush
{
    public string Name => "Поднять";
    public string Description => "Добавляет плотность под кистью, вытесняя поверхность наружу.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Raise;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new RaiseDensityOperation());
}
