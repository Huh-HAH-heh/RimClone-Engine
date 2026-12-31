using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Allocation-free three-joint FABRIK solver for a hip-knee-ankle chain.
/// The endpoint remains the world-foot-lock target; the pole vector resolves
/// the otherwise ambiguous knee plane (model +Z is the humanoid forward axis).
/// </summary>
internal static class SporeFabrikSolver
{
    private const int IterationCount = 12;
    private const float SolveToleranceSquared = 1e-8f;

    public static void Solve(
        Vector3 root,
        Vector3 initialMiddle,
        Vector3 target,
        float upperLength,
        float lowerLength,
        Vector3 poleForward,
        out Vector3 solvedMiddle,
        out Vector3 solvedEnd)
    {
        upperLength = MathF.Max(upperLength, 1e-4f);
        lowerLength = MathF.Max(lowerLength, 1e-4f);

        Vector3 rootToTarget = target - root;
        float distance = rootToTarget.Length();
        Vector3 axis = NormalizeOr(rootToTarget, initialMiddle - root);
        if (axis.LengthSquared() < 1e-8f)
            axis = Vector3.UnitY;

        Vector3 pole = ProjectPole(poleForward, axis);
        Vector3 p0 = root;
        Vector3 p1 = initialMiddle;
        Vector3 p2 = target;

        // FABRIK backward/forward passes. The root is fixed to the hip and
        // the terminal point is kept on the locked foot target.
        for (int iteration = 0; iteration < IterationCount; iteration++)
        {
            p2 = target;
            p1 = p2 + NormalizeOr(p1 - p2, -axis) * lowerLength;
            p0 = p1 + NormalizeOr(root - p1, -axis) * upperLength;

            p0 = root;
            p1 = p0 + NormalizeOr(p1 - p0, pole) * upperLength;
            p2 = p1 + NormalizeOr(target - p1, axis) * lowerLength;

            if (Vector3.DistanceSquared(p2, target) <= SolveToleranceSquared)
                break;
        }

        // Resolve the knee around the hip-to-ankle axis. This final pole pass
        // preserves both segment lengths exactly on a reachable target while
        // preventing knee flips when the chain passes through vertical.
        float minReach = MathF.Abs(upperLength - lowerLength) + 1e-4f;
        float maxReach = upperLength + lowerLength;
        float reach = Math.Clamp(distance, minReach, maxReach);
        float along = (upperLength * upperLength - lowerLength * lowerLength +
                       reach * reach) / (2f * reach);
        float bend = MathF.Sqrt(MathF.Max(0f, upperLength * upperLength - along * along));

        solvedMiddle = root + axis * along + pole * bend;
        solvedEnd = target;
    }

    private static Vector3 ProjectPole(Vector3 pole, Vector3 axis)
    {
        Vector3 projected = pole - axis * Vector3.Dot(pole, axis);
        if (projected.LengthSquared() < 1e-6f)
        {
            projected = Vector3.Cross(axis, Vector3.UnitX);
            if (projected.LengthSquared() < 1e-6f)
                projected = Vector3.Cross(axis, Vector3.UnitY);
        }

        return NormalizeOr(projected, Vector3.UnitZ);
    }

    private static Vector3 NormalizeOr(Vector3 value, Vector3 fallback)
    {
        float lengthSquared = value.LengthSquared();
        if (lengthSquared > 1e-10f && float.IsFinite(lengthSquared))
            return value / MathF.Sqrt(lengthSquared);

        float fallbackLengthSquared = fallback.LengthSquared();
        return fallbackLengthSquared > 1e-10f && float.IsFinite(fallbackLengthSquared)
            ? fallback / MathF.Sqrt(fallbackLengthSquared)
            : Vector3.UnitY;
    }
}
