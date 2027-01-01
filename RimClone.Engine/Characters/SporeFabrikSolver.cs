using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>Exact analytic two-bone IK for a thigh/lower-leg/ankle chain.</summary>
internal static class SporeFabrikSolver
{
    public static void Solve(
        Vector3 hipModel,
        Vector3 currentKneeModel,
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
        float distanceSquared = hipToTarget.LengthSquared();
        Vector3 axis = NormalizeOr(hipToTarget, currentKneeModel - hipModel);
        if (axis.LengthSquared() < 1e-8f)
            axis = Vector3.UnitY;

        float minimumReach = MathF.Abs(upperLength - lowerLength) + 1e-4f;
        float maximumReach = MathF.Max(minimumReach, upperLength + lowerLength - 1e-4f);
        float distance = float.IsFinite(distanceSquared)
            ? MathF.Sqrt(MathF.Max(distanceSquared, 0f))
            : minimumReach;
        float reach = Math.Clamp(distance, minimumReach, maximumReach);
        solvedAnkleModel = hipModel + axis * reach;

        Vector3 pole = poleForwardModel - axis * Vector3.Dot(poleForwardModel, axis);
        if (pole.LengthSquared() < 1e-8f)
        {
            pole = Vector3.Cross(axis, Vector3.UnitY);
            if (pole.LengthSquared() < 1e-8f)
                pole = Vector3.Cross(axis, Vector3.UnitX);
        }
        pole = NormalizeOr(pole, Vector3.UnitZ);

        float along = (
            upperLength * upperLength -
            lowerLength * lowerLength +
            reach * reach) / (2f * reach);
        float bendHeight = MathF.Sqrt(MathF.Max(
            0f,
            upperLength * upperLength - along * along));
        solvedKneeModel = hipModel + axis * along + pole * bendHeight;
    }

    private static Vector3 NormalizeOr(Vector3 value, Vector3 fallback)
    {
        float lengthSquared = value.LengthSquared();
        if (float.IsFinite(lengthSquared) && lengthSquared > 1e-10f)
            return value / MathF.Sqrt(lengthSquared);
        float fallbackLengthSquared = fallback.LengthSquared();
        return float.IsFinite(fallbackLengthSquared) && fallbackLengthSquared > 1e-10f
            ? fallback / MathF.Sqrt(fallbackLengthSquared)
            : Vector3.UnitY;
    }
}
