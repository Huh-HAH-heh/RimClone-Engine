using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainBaseSampler
{
    public static float GetDensity(int x, int y, int z, Vector3 originMeters)
    {
        Vector3 p = originMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float height =
            1.25f +
            MathF.Sin(p.X * 0.34f) * 0.25f +
            MathF.Cos(p.Z * 0.29f) * 0.20f +
            MathF.Sin((p.X + p.Z) * 0.19f) * 0.12f;

        float density = height - p.Y;
        float tunnelZ = -1.15f + MathF.Sin(p.X * 0.12f) * 0.12f;
        float tunnelDistance = MathF.Sqrt(
            (p.Y - 0.16f) * (p.Y - 0.16f) +
            (p.Z - tunnelZ) * (p.Z - tunnelZ));
        density = MathF.Min(density, -(0.52f - tunnelDistance));

        float leftSupport = BoxInterior(p, new Vector3(-1.65f, 2.05f, 1.15f), new Vector3(0.30f, 1.05f, 0.46f));
        float rightSupport = BoxInterior(p, new Vector3(1.65f, 2.05f, 1.15f), new Vector3(0.30f, 1.05f, 0.46f));
        float lintel = BoxInterior(p, new Vector3(0f, 3.12f, 1.15f), new Vector3(1.95f, 0.34f, 0.46f));
        return MathF.Max(density, MathF.Max(leftSupport, MathF.Max(rightSupport, lintel)));
    }

    public static ushort GetMaterialId(int x, int y, int z, Vector3 originMeters)
    {
        Vector3 p = originMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float surfaceHeight =
            1.25f +
            MathF.Sin(p.X * 0.34f) * 0.25f +
            MathF.Cos(p.Z * 0.29f) * 0.20f +
            MathF.Sin((p.X + p.Z) * 0.19f) * 0.12f;

        if (MathF.Abs(p.X - 3.0f) < 0.55f &&
            MathF.Abs(p.Y - 0.20f) < 0.28f &&
            MathF.Abs(p.Z - 0.10f) < 0.50f)
            return 3;

        return surfaceHeight - p.Y < 0.42f ? (ushort)2 : (ushort)1;
    }

    private static float BoxInterior(Vector3 point, Vector3 center, Vector3 halfExtents)
    {
        Vector3 q = halfExtents - Vector3.Abs(point - center);
        return MathF.Min(q.X, MathF.Min(q.Y, q.Z));
    }
}
