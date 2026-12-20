using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainLodGeometry
{
    private const float TransitionWidthCells = 0.25f;

    public static Vector3 ApplySecondaryShift(
        Vector3 position,
        Vector3 normal,
        byte transitionMask,
        int chunkCells,
        int lodStep)
    {
        if (transitionMask == 0)
            return position;

        float cell = lodStep;
        float max = chunkCells * cell;
        Vector3 delta = Vector3.Zero;
        bool anyNear = false;

        for (int axis = 0; axis < 3; axis++)
        {
            float p = GetAxis(position, axis);
            if (p < cell)
            {
                anyNear = true;
                if ((transitionMask & (1 << (axis * 2))) == 0)
                    return position;
                delta = SetAxis(delta, axis, TransitionWidthCells * (cell - p));
            }
            else if (p > max - cell)
            {
                anyNear = true;
                if ((transitionMask & (1 << (axis * 2 + 1))) == 0)
                    return position;
                delta = SetAxis(delta, axis, TransitionWidthCells * (max - cell - p));
            }
        }

        if (!anyNear)
            return position;

        return position + (delta - normal * Vector3.Dot(normal, delta));
    }

    public static bool IsDegenerate(Vector3 a, Vector3 b, Vector3 c) =>
        Vector3.Cross(b - a, c - a).LengthSquared() < 1e-12f;

    public static float GetAxis(Vector3 value, int axis) =>
        axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;

    public static Vector3 SetAxis(Vector3 value, int axis, float component) =>
        axis switch
        {
            0 => new Vector3(component, value.Y, value.Z),
            1 => new Vector3(value.X, component, value.Z),
            _ => new Vector3(value.X, value.Y, component)
        };
}
