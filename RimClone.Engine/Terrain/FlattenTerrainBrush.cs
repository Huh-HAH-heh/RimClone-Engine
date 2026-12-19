namespace RimClone.Engine.Terrain;

internal sealed class FlattenTerrainBrush : ITerrainBrush
{
    public string Name => "Выровнять";
    public string Description => "Плавно приближает плотность к горизонтальной плоскости через точку контакта.";
    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Flatten;

    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        world.ApplyDensityBrush(stroke, new FlattenDensityOperation());
}
