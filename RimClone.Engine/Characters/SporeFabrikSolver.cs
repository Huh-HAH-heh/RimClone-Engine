using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Allocation-free 3-joint FABRIK solver. All vectors and segment lengths are
/// in rig/model-local units; callers must convert world foot locks first.
/// The model-space +Z pole vector keeps knees facing forward.
/// </summary>
internal static class SporeFabrikSolver
{
    private const int IterationCount = 12;
    private const float SolveToleranceSquared = 1e-8f;

    public static void Solve(
        Vector3 hipModel,
        Vector3 kneeModel,
        Vector3 ankleTargetModel,
        float upperLength,
        float lowerLength,
        Vector3 poleForwardModel,
        out Vector3 solvedKneeModel,
        out Vector3 solvedAnkleModel)
    {
        upperLength = MathF.Max(upperLength, 1e-4f);
        lowerLength = MathF.Max(lowerLength, 1e-4f);

        Vector3 hipToTarget = ankleTargetModel - hipModel;
        float distance = hipToTarget.Length();
        Vector3 axis = NormalizeOr(hipToTarget, kneeModel - hipModel);
        if (axis.LengthSquared() < 1e-8f)
            axis = Vector3.UnitY;

        float minReach = MathF.Abs(upperLength - lowerLength) + 1e-4f;
        float maxReach = MathF.Max(minReach, upperLength + lowerLength - 1e-4f);
        float reach = Math.Clamp(distance, minReach, maxReach);
        Vector3 reachableAnkle = hipModel + axis * reach;

        Vector3 pole = ProjectPole(poleForwardModel, axis);
        Vector3 p0 = hipModel;
        Vector3 p1 = kneeModel;
        Vector3 p2 = reachableAnkle;

        // Backward/forward passes keep the hip fixed and the endpoint in the
        // reachable annulus of the two-segment chain.
        for (int iteration = 0; iteration < IterationCount; iteration++)
        {
            p2 = reachableAnkle;
            p1 = p2 + NormalizeOr(p1 - p2, -axis) * lowerLength;
            p0 = p1 + NormalizeOr(hipModel - p1, -axis) * upperLength;

            p0 = hipModel;
            p1 = p0 + NormalizeOr(p1 - p0, pole) * upperLength;
            p2 = p1 + NormalizeOr(reachableAnkle - p1, axis) * lowerLength;

            if (Vector3.DistanceSquared(p2, reachableAnkle) <= SolveToleranceSquared)
                break;
        }

        float along = (upperLength * upperLength - lowerLength * lowerLength +
                       reach * reach) / (2f * reach);
        float bend = MathF.Sqrt(MathF.Max(0f, upperLength * upperLength - along * along));
        solvedKneeModel = hipModel + axis * along + pole * bend;
        solvedAnkleModel = reachableAnkle;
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
