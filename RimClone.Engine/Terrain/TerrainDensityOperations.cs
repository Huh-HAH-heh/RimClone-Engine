using System.Numerics;

namespace RimClone.Engine.Terrain;

internal interface ITerrainDensityOperation
{
    float Apply(
        TerrainWorldData world,
        int x,
        int y,
        int z,
        Vector3 position,
        float density,
        float distance,
        float falloff,
        in TerrainBrushStroke stroke);
}

internal readonly struct RaiseDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke) =>
        density + stroke.Strength * falloff;
}

internal readonly struct LowerDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke) =>
        density - stroke.Strength * falloff;
}

internal readonly struct CarveDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke)
    {
        float carved = MathF.Min(density, distance - stroke.RadiusMeters);
        float blend = Math.Clamp(stroke.Strength * falloff, 0f, 1f);
        return density + (carved - density) * blend;
    }
}

internal readonly struct FillDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke)
    {
        float filled = MathF.Max(density, stroke.RadiusMeters - distance);
        float blend = Math.Clamp(stroke.Strength * falloff, 0f, 1f);
        return density + (filled - density) * blend;
    }
}

internal readonly struct SmoothDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke)
    {
        float average =
            world.GetDensity(x - 1, y, z) +
            world.GetDensity(x + 1, y, z) +
            world.GetDensity(x, y - 1, z) +
            world.GetDensity(x, y + 1, z) +
            world.GetDensity(x, y, z - 1) +
            world.GetDensity(x, y, z + 1);

        average *= 1f / 6f;
        float blend = Math.Clamp(stroke.Strength * falloff, 0f, 1f);
        return density + (average - density) * blend;
    }
}

internal readonly struct FlattenDensityOperation : ITerrainDensityOperation
{
    public float Apply(TerrainWorldData world, int x, int y, int z, Vector3 position,
        float density, float distance, float falloff, in TerrainBrushStroke stroke)
    {
        float planeDensity = stroke.Center.Y - position.Y;
        float blend = Math.Clamp(stroke.Strength * falloff, 0f, 1f);
        return density + (planeDensity - density) * blend;
    }
}
