using System.Numerics;

using RimClone.Camera.Core;

namespace RimClone.Engine.Terrain;

internal static class TerrainRaycaster
{
    private const float FocalLength = 2.25f;
    private const float MinimumStep = TerrainGrid.SampleSpacingMeters * 0.5f;
    private const float MaximumStep = 1.5f;
    private const int RefinementIterations = 8;

    internal static bool IsVisibleAtSectionHeight(float worldY, float sectionHeight) =>
        worldY <= sectionHeight;

    public static bool TryGetSurfaceHit(
        TerrainWorldData world,
        in CameraState camera,
        Vector2 cursor,
        Vector2 viewport,
        bool clipAboveHeight,
        float maximumVisibleY,
        out Vector3 hit,
        out Vector3 rayOrigin,
        out Vector3 rayDirection,
        out Vector3 hitNormal,
        out TerrainTriangleSide hitSide,
        out float hitDistance,
        out int sampleCount)
    {
        hit = default;
        rayOrigin = default;
        rayDirection = default;
        hitNormal = default;
        hitSide = TerrainTriangleSide.Front;
        hitDistance = 0f;
        sampleCount = 0;

        if (viewport.X <= 0f || viewport.Y <= 0f ||
            !float.IsFinite(cursor.X) || !float.IsFinite(cursor.Y) ||
            cursor.X < 0f || cursor.Y < 0f ||
            cursor.X >= viewport.X || cursor.Y >= viewport.Y ||
            !float.IsFinite(camera.Yaw) || !float.IsFinite(camera.Pitch) ||
            !float.IsFinite(camera.Distance) || camera.Distance <= 0f)
            return false;

        float ndcX = cursor.X / viewport.X * 2f - 1f;
        // The Vulkan viewport has a positive height: screen top maps to NDC -1.
        float ndcY = cursor.Y / viewport.Y * 2f - 1f;
        float aspect = viewport.X / viewport.Y;

        float sinPitch = MathF.Sin(camera.Pitch);
        float cosPitch = MathF.Cos(camera.Pitch);
        float sinYaw = MathF.Sin(camera.Yaw);
        float cosYaw = MathF.Cos(camera.Yaw);

        // Inverse of the exact yaw/pitch transform used by the terrain vertex shader.
        // Camera-space ray is (ndcX * aspect / focal, -ndcY / focal, -1).
        rayOrigin = camera.Target + new Vector3(
            -camera.Distance * cosPitch * sinYaw,
            camera.Distance * sinPitch,
            camera.Distance * cosPitch * cosYaw);

        float viewX = ndcX * aspect / FocalLength;
        // The vertex shader negates view Y for Vulkan's positive-height viewport.
        float viewY = -ndcY / FocalLength;
        float pitchDepth = viewY * sinPitch + cosPitch;
        Vector3 unnormalizedDirection = new(
            viewX * cosYaw + pitchDepth * sinYaw,
            viewY * cosPitch - sinPitch,
            viewX * sinYaw - pitchDepth * cosYaw);

        float directionLengthSquared = unnormalizedDirection.LengthSquared();
        if (!float.IsFinite(directionLengthSquared) || directionLengthSquared < 1e-12f)
            return false;

        rayDirection = unnormalizedDirection / MathF.Sqrt(directionLengthSquared);

        float maxDistance = Math.Min(camera.Distance + 512f, 10_000f);
        float previousT = 0f;
        float previousDensity = Sample(world, rayOrigin, ref sampleCount);
        bool previousSolid = previousDensity > 0f;

        for (float t = MinimumStep; t <= maxDistance;)
        {
            Vector3 point = rayOrigin + rayDirection * t;
            float density = Sample(world, point, ref sampleCount);
            bool solid = density > 0f;

            if (solid != previousSolid)
            {
                float low = previousT;
                float high = t;

                for (int i = 0; i < RefinementIterations; i++)
                {
                    float middle = (low + high) * 0.5f;
                    bool middleSolid =
                        Sample(world, rayOrigin + rayDirection * middle, ref sampleCount) > 0f;

                    if (middleSolid == previousSolid)
                        low = middle;
                    else
                        high = middle;
                }

                float candidateDistance = (low + high) * 0.5f;
                Vector3 candidate = rayOrigin + rayDirection * candidateDistance;
                if (!clipAboveHeight || IsVisibleAtSectionHeight(candidate.Y, maximumVisibleY))
                {
                    Vector3 gradient = new(
                        Sample(world, candidate + Vector3.UnitX, ref sampleCount) -
                        Sample(world, candidate - Vector3.UnitX, ref sampleCount),
                        Sample(world, candidate + Vector3.UnitY, ref sampleCount) -
                        Sample(world, candidate - Vector3.UnitY, ref sampleCount),
                        Sample(world, candidate + Vector3.UnitZ, ref sampleCount) -
                        Sample(world, candidate - Vector3.UnitZ, ref sampleCount));
                    float gradientLengthSquared = gradient.LengthSquared();
                    hitNormal = gradientLengthSquared > 1e-12f
                        ? -gradient / MathF.Sqrt(gradientLengthSquared)
                        : -rayDirection;
                    hitSide = ClassifyFacing(hitNormal, rayDirection);
                    hitDistance = candidateDistance;
                    hit = candidate;
                    return true;
                }
            }

            previousT = t;
            previousDensity = density;
            previousSolid = solid;
            t += Math.Clamp(MathF.Abs(previousDensity) * 0.65f, MinimumStep, MaximumStep);
        }

        return false;
    }

    internal static TerrainTriangleSide ClassifyFacing(
        Vector3 outwardNormal,
        Vector3 rayDirection) =>
        Vector3.Dot(outwardNormal, rayDirection) < 0f
            ? TerrainTriangleSide.Front
            : TerrainTriangleSide.Back;

    // Trilinear sampling avoids a one-metre staircase caused by rounding each ray
    // position to a single lattice point.
    private static float Sample(
        TerrainWorldData world,
        Vector3 position,
        ref int sampleCount)
    {
        Vector3 grid = (position - world.OriginMeters) / TerrainGrid.SampleSpacingMeters;

        int x0 = (int)MathF.Floor(grid.X);
        int y0 = (int)MathF.Floor(grid.Y);
        int z0 = (int)MathF.Floor(grid.Z);

        float tx = grid.X - x0;
        float ty = grid.Y - y0;
        float tz = grid.Z - z0;

        float d000 = Get(world, x0, y0, z0, ref sampleCount);
        float d100 = Get(world, x0 + 1, y0, z0, ref sampleCount);
        float d010 = Get(world, x0, y0 + 1, z0, ref sampleCount);
        float d110 = Get(world, x0 + 1, y0 + 1, z0, ref sampleCount);
        float d001 = Get(world, x0, y0, z0 + 1, ref sampleCount);
        float d101 = Get(world, x0 + 1, y0, z0 + 1, ref sampleCount);
        float d011 = Get(world, x0, y0 + 1, z0 + 1, ref sampleCount);
        float d111 = Get(world, x0 + 1, y0 + 1, z0 + 1, ref sampleCount);

        float z0Value = Lerp(
            Lerp(d000, d100, tx),
            Lerp(d010, d110, tx),
            ty);
        float z1Value = Lerp(
            Lerp(d001, d101, tx),
            Lerp(d011, d111, tx),
            ty);

        return Lerp(z0Value, z1Value, tz);
    }

    private static float Get(
        TerrainWorldData world,
        int x,
        int y,
        int z,
        ref int sampleCount)
    {
        sampleCount++;
        return world.GetDensity(x, y, z);
    }

    private static float Lerp(float a, float b, float t) =>
        a + (b - a) * t;
}
