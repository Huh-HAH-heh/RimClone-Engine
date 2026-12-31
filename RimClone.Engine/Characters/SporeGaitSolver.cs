using System.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Characters;

internal readonly record struct SporeFootPose(
    Vector3 WorldPosition,
    Vector3 WorldNormal,
    float SwingProgress)
{
    public bool IsPlanted => SwingProgress >= 1f;
}

internal sealed class SporeGaitSolver
{
    private const float StepDuration = 0.28f;
    private const float StepHeight = 0.16f;
    private const float HipWidth = 0.14f;
    private const float StepTriggerDistance = 0.48f;
    private const float TurnTriggerRadians = 35f * (MathF.PI / 180f);

    private struct FootState
    {
        public Vector3 PlantedPos;
        public Vector3 PlantedNormal;
        public Vector3 StepStartPos;
        public Vector3 StepTargetPos;
        public Vector3 StepTargetNormal;
        public float SwingProgress;
        public float PlantedYaw;
        public bool Initialized;
    }

    private FootState _left;
    private FootState _right;
    private bool _leftNext = true;
    private float _gaitPhase;

    public float GaitPhase => _gaitPhase;

    public SporeFootPose Left => GetPose(_left);
    public SporeFootPose Right => GetPose(_right);

    public void Reset(
        Vector3 hipWorld,
        float yaw,
        Vector3 right,
        Vector3 forward,
        TerrainPhysicsWorld physics)
    {
        _left = default;
        _right = default;
        _leftNext = true;
        _gaitPhase = 0f;

        InitializeFoot(ref _left, -1f, hipWorld, yaw, right, forward, physics);
        InitializeFoot(ref _right, 1f, hipWorld, yaw, right, forward, physics);
    }

    public void Update(
        Vector3 hipWorld,
        Vector3 velocity,
        float yaw,
        float stanceHeight,
        float deltaTime,
        Vector3 right,
        Vector3 forward,
        TerrainPhysicsWorld physics)
    {
        if (deltaTime <= 0f || !float.IsFinite(deltaTime))
            return;

        Advance(ref _left, deltaTime, yaw, physics);
        Advance(ref _right, deltaTime, yaw, physics);

        bool leftGrounded = _left.Initialized && _left.SwingProgress >= 1f;
        bool rightGrounded = _right.Initialized && _right.SwingProgress >= 1f;

        if (leftGrounded && rightGrounded)
        {
            float triggerDistance = StepTriggerDistance * Math.Clamp(stanceHeight, 0.15f, 1f);
            bool leftNeedsStep = NeedsStep(_left, hipWorld, yaw, triggerDistance);
            bool rightNeedsStep = NeedsStep(_right, hipWorld, yaw, triggerDistance);

            if (leftNeedsStep && rightNeedsStep)
            {
                if (_leftNext)
                    TryBeginStep(ref _left, -1f, hipWorld, velocity, yaw, right, forward, physics);
                else
                    TryBeginStep(ref _right, 1f, hipWorld, velocity, yaw, right, forward, physics);
                _leftNext = !_leftNext;
            }
            else if (leftNeedsStep)
            {
                TryBeginStep(ref _left, -1f, hipWorld, velocity, yaw, right, forward, physics);
                _leftNext = false;
            }
            else if (rightNeedsStep)
            {
                TryBeginStep(ref _right, 1f, hipWorld, velocity, yaw, right, forward, physics);
                _leftNext = true;
            }
        }

        float speed = new Vector2(velocity.X, velocity.Z).Length();
        _gaitPhase = (_gaitPhase + speed * deltaTime * (MathF.Tau / 1.35f)) % MathF.Tau;
    }

    private static void InitializeFoot(
        ref FootState foot,
        float side,
        Vector3 hipWorld,
        float yaw,
        Vector3 right,
        Vector3 forward,
        TerrainPhysicsWorld physics)
    {
        Vector3 candidate = hipWorld + right * (side * HipWidth) - forward * 0.05f;
        if (!physics.TryProjectHumanoidFoot(candidate, out Vector3 planted, out Vector3 normal))
        {
            planted = candidate - Vector3.UnitY * 0.85f;
            normal = Vector3.UnitY;
        }

        foot.PlantedPos = planted;
        foot.PlantedNormal = NormalizeOrUp(normal);
        foot.StepStartPos = planted;
        foot.StepTargetPos = planted;
        foot.StepTargetNormal = foot.PlantedNormal;
        foot.SwingProgress = 1f;
        foot.PlantedYaw = yaw;
        foot.Initialized = true;
    }

    private static bool NeedsStep(
        in FootState foot,
        Vector3 hipWorld,
        float yaw,
        float triggerDistance)
    {
        Vector2 hip = new(hipWorld.X, hipWorld.Z);
        Vector2 planted = new(foot.PlantedPos.X, foot.PlantedPos.Z);
        float distanceSquared = Vector2.DistanceSquared(hip, planted);
        float turn = MathF.Abs(WrapAngle(yaw - foot.PlantedYaw));
        return distanceSquared >= triggerDistance * triggerDistance ||
               turn >= TurnTriggerRadians;
    }

    private static void TryBeginStep(
        ref FootState foot,
        float side,
        Vector3 hipWorld,
        Vector3 velocity,
        float yaw,
        Vector3 right,
        Vector3 forward,
        TerrainPhysicsWorld physics)
    {
        if (!foot.Initialized || foot.SwingProgress < 1f)
            return;

        Vector3 targetCandidate =
            hipWorld +
            velocity * 0.25f +
            right * (side * HipWidth) +
            forward * 0.04f;

        if (!physics.TryProjectHumanoidFoot(
                targetCandidate,
                out Vector3 target,
                out Vector3 targetNormal))
            return;

        foot.StepStartPos = foot.PlantedPos;
        foot.StepTargetPos = target;
        foot.StepTargetNormal = NormalizeOrUp(targetNormal);
        foot.SwingProgress = 0f;
    }

    private static void Advance(
        ref FootState foot,
        float deltaTime,
        float yaw,
        TerrainPhysicsWorld physics)
    {
        if (!foot.Initialized || foot.SwingProgress >= 1f)
            return;

        foot.SwingProgress = Math.Min(1f, foot.SwingProgress + deltaTime / StepDuration);
        if (foot.SwingProgress < 1f)
            return;

        if (physics.TryProjectHumanoidFoot(
                foot.StepTargetPos,
                out Vector3 planted,
                out Vector3 normal))
        {
            foot.PlantedPos = planted;
            foot.PlantedNormal = NormalizeOrUp(normal);
        }
        else
        {
            foot.PlantedPos = foot.StepTargetPos;
            foot.PlantedNormal = foot.StepTargetNormal;
        }

        foot.StepStartPos = foot.PlantedPos;
        foot.StepTargetPos = foot.PlantedPos;
        foot.StepTargetNormal = foot.PlantedNormal;
        foot.PlantedYaw = yaw;
    }

    private static SporeFootPose GetPose(in FootState foot)
    {
        if (!foot.Initialized)
            return new SporeFootPose(Vector3.Zero, Vector3.UnitY, 1f);

        if (foot.SwingProgress >= 1f)
            return new SporeFootPose(foot.PlantedPos, foot.PlantedNormal, 1f);

        float t = Math.Clamp(foot.SwingProgress, 0f, 1f);
        Vector3 position = Vector3.Lerp(foot.StepStartPos, foot.StepTargetPos, t);
        position.Y += MathF.Sin(MathF.PI * t) * StepHeight;
        Vector3 normal = Vector3.Lerp(foot.PlantedNormal, foot.StepTargetNormal, t);
        return new SporeFootPose(position, NormalizeOrUp(normal), t);
    }

    private static float WrapAngle(float angle)
    {
        while (angle > MathF.PI) angle -= MathF.Tau;
        while (angle < -MathF.PI) angle += MathF.Tau;
        return angle;
    }

    private static Vector3 NormalizeOrUp(Vector3 value) =>
        value.LengthSquared() > 1e-8f && IsFinite(value)
            ? Vector3.Normalize(value)
            : Vector3.UnitY;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}

internal static class SporeRagdollLayout
{
    internal static readonly HumanoidBone[] Bones =
    [
        HumanoidBone.Hips,
        HumanoidBone.Spine2,
        HumanoidBone.Head,
        HumanoidBone.LeftArm,
        HumanoidBone.LeftForeArm,
        HumanoidBone.RightArm,
        HumanoidBone.RightForeArm,
        HumanoidBone.LeftUpLeg,
        HumanoidBone.LeftLeg,
        HumanoidBone.RightUpLeg,
        HumanoidBone.RightLeg
    ];

    internal static readonly int[] Parents =
    [
        -1,
        0,
        1,
        1,
        3,
        1,
        5,
        0,
        7,
        0,
        9
    ];
}
