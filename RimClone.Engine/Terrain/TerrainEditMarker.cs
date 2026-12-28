using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainEditMarker(
    Vector3 Center,
    float RadiusMeters,
    TerrainSampleBounds ChangedBounds,
    string BrushName,
    long WorldVersion);
