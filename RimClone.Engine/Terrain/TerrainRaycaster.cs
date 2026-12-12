using System.Numerics;

using RimClone.Camera.Core;

namespace RimClone.Engine.Terrain;

internal static class TerrainRaycaster
{
    private const float FocalLength = 2.25f;
    private const float MinimumStep = TerrainGrid.SampleSpacingMeters;
    private const float MaximumStep = 1.5f;
    private const int RefinementIterations = 6;

    public static bool TryGetSurfaceHit(
        TerrainWorldData world,
        in CameraState camera,
        Vector2 cursor,
        Vector2 viewport,
        out Vector3 hit)
    {
        hit = default;
        if (viewport.X <= 0f || viewport.Y <= 0f ||
            !float.IsFinite(cursor.X) || !float.IsFinite(cursor.Y))
            return false;

        float ndcX = cursor.X / viewport.X * 2f - 1f;
        float ndcY = 1f - cursor.Y / viewport.Y * 2f;
        float aspect = viewport.X / viewport.Y;

        float sinPitch = MathF.Sin(camera.Pitch);
        float cosPitch = MathF.Cos(camera.Pitch);
        float sinYaw = MathF.Sin(camera.Yaw);
        float cosYaw = MathF.Cos(camera.Yaw);

        Vector3 origin = camera.Target + new Vector3(
            -camera.Distance * cosPitch * sinYaw,
            -camera.Distance * sinPitch,
            camera.Distance * cosPitch * cosYaw);

        float viewX = ndcX * aspect / FocalLength;
        float viewY = ndcY / FocalLength;

        Vector3 direction = new(
            viewX * cosYaw - (viewY * sinPitch - cosPitch) * sinYaw,
            viewY * cosPitch + sinPitch,
            viewX * sinYaw + (viewY * sinPitch - cosPitch) * cosYaw);
        direction = Vector3.Normalize(direction);

        float maxDistance = Math.Min(camera.Distance + 512f, 10_000f);
        float previousT = 0f;
        float previousDensity = Sample(world, origin);
        bool previousSolid = previousDensity > 0f;

        for (float t = MinimumStep; t <= maxDistance;)
        {
            Vector3 point = origin + direction * t;
            float density = Sample(world, point);
            bool solid = density > 0f;

            if (solid != previousSolid)
            {
                float low = previousT;
                float high = t;

                for (int i = 0; i < RefinementIterations; i++)
                {
                    float middle = (low + high) * 0.5f;
                    bool middleSolid = Sample(world, origin + direction * middle) > 0f;
                    if (middleSolid == previousSolid)
                        low = middle;
                    else
                        high = middle;
                }

                hit = origin + direction * ((low + high) * 0.5f);
                return true;
            }

            previousT = t;
            previousDensity = density;
            previousSolid = solid;
            t += Math.Clamp(MathF.Abs(density) * 0.65f, MinimumStep, MaximumStep);
        }

        return false;
    }

    private static float Sample(TerrainWorldData world, Vector3 position)
    {
        Vector3 relative = (position - world.OriginMeters) /
            TerrainGrid.SampleSpacingMeters;

        int x = (int)MathF.Round(relative.X);
        int y = (int)MathF.Round(relative.Y);
        int z = (int)MathF.Round(relative.Z);
        return world.GetDensity(x, y, z);
    }
}
