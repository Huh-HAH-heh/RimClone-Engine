using System.Numerics;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Navigation;

namespace RimClone.Engine.Characters;

/// <summary>
/// World-space planted/swing foot targets. The skeleton evaluator only consumes
/// these contacts; it never chooses or invents a support surface.
/// </summary>
internal readonly record struct SporeFootPose(
    Vector3 WorldPosition,
    Vector3 WorldNormal,
    float SwingProgress,
    FootholdContact SupportContact)
{
    public bool IsPlanted => SwingProgress >= 1f && SupportContact.IsValid;
}

/// <summary>Alternating foot placement driven by actual Jolt foothold contacts.</summary>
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
        public FootholdContact Contact;
        public FootholdContact StepContact;
        public float SwingProgress;
        public float PlantedYaw;
        public bool Initialized;
    }

    private FootState _left;
    private FootState _right;
    private bool _leftNext = true;
    private bool _missReported;
    private float _gaitPhase;
    private float _movementScale = 1f;

    public float GaitPhase => _gaitPhase;
    public float MovementScale => _movementScale;
    public bool IsBlocked => _movementScale < 0.98f;

    public SporeFootPose Left => GetPose(_left);
    public SporeFootPose Right => GetPose(_right);

    public void Reset(
        Vector3 hipWorld,
        float yaw,
        Vector3 right,
        Vector3 forward,
        FootholdQuery footholds,
        float maxLegReach,
        Vector3 supportUp = default)
    {
        supportUp = NormalizeOrUp(supportUp);
        _left = default;
        _right = default;
        _leftNext = true;
        _gaitPhase = 0f;
        _missReported = false;

        InitializeFoot(ref _left, -1f, hipWorld, yaw, right, forward, supportUp, footholds);
        InitializeFoot(ref _right, 1f, hipWorld, yaw, right, forward, supportUp, footholds);
        _movementScale = _left.Contact.IsValid && _right.Contact.IsValid ? 1f : 0f;
    }

    public void Update(
        Vector3 hipWorld,
        Vector3 velocity,
        float yaw,
        float stanceHeight,
        float deltaTime,
        Vector3 right,
        Vector3 forward,
        FootholdQuery footholds,
        float maxLegReach,
        Vector3 supportUp = default)
    {
        supportUp = NormalizeOrUp(supportUp);
        if (deltaTime <= 0f || !float.IsFinite(deltaTime))
            return;

        Advance(ref _left, deltaTime, yaw);
        Advance(ref _right, deltaTime, yaw);
        ReacquireFoot(ref _left, -1f, hipWorld, yaw, right, forward, supportUp, footholds);
        ReacquireFoot(ref _right, 1f, hipWorld, yaw, right, forward, supportUp, footholds);

        bool leftGrounded = IsGrounded(_left);
        bool rightGrounded = IsGrounded(_right);
        bool blockedByMiss = false;
        if (leftGrounded && rightGrounded)
        {
            float triggerDistance = StepTriggerDistance * Math.Clamp(stanceHeight, 0.15f, 1f);
            bool leftNeedsStep = NeedsStep(_left, hipWorld, yaw, triggerDistance, right, forward);
            bool rightNeedsStep = NeedsStep(_right, hipWorld, yaw, triggerDistance, right, forward);

            if (leftNeedsStep && rightNeedsStep)
            {
                bool started = _leftNext
                    ? TryBeginStep(ref _left, -1f, hipWorld, velocity, right, forward, supportUp, footholds)
                    : TryBeginStep(ref _right, 1f, hipWorld, velocity, right, forward, supportUp, footholds);
                blockedByMiss = !started;
                _leftNext = !_leftNext;
            }
            else if (leftNeedsStep)
            {
                blockedByMiss = !TryBeginStep(
                    ref _left, -1f, hipWorld, velocity, right, forward, supportUp, footholds);
                _leftNext = false;
            }
            else if (rightNeedsStep)
            {
                blockedByMiss = !TryBeginStep(
                    ref _right, 1f, hipWorld, velocity, right, forward, supportUp, footholds);
                _leftNext = true;
            }
        }

        bool hasPlantedSupport = IsGrounded(_left) || IsGrounded(_right);
        float reachLimit = MathF.Max(0.1f, maxLegReach) * 0.95f;
        float reachLimitSquared = reachLimit * reachLimit;
        bool legAtLimit =
            (IsGrounded(_left) &&
             Vector3.DistanceSquared(hipWorld, _left.PlantedPos) >= reachLimitSquared) ||
            (IsGrounded(_right) &&
             Vector3.DistanceSquared(hipWorld, _right.PlantedPos) >= reachLimitSquared);

        bool blocked = blockedByMiss || !hasPlantedSupport || legAtLimit;
        if (blocked && !_missReported)
        {
            string reason = blockedByMiss
                ? "no-valid-next-contact"
                : !hasPlantedSupport ? "no-planted-support" : "max-leg-reach";
            TerrainDiagnostics.Sim(
                $"[NAV] FOOTHOLD_MISS reason={reason} hip={hipWorld} " +
                $"left={_left.PlantedPos} right={_right.PlantedPos} reach={maxLegReach:0.###}");
        }
        _missReported = blocked;

        float targetMovementScale = blocked ? 0f : 1f;
        float response = blocked ? 10f : 4f;
        float blend = 1f - MathF.Exp(-deltaTime * response);
        _movementScale += (targetMovementScale - _movementScale) * blend;
        _movementScale = Math.Clamp(_movementScale, 0f, 1f);

        float speed = velocity.Length();
        _gaitPhase = (_gaitPhase + speed * deltaTime * (MathF.Tau / 1.35f)) % MathF.Tau;
    }

    private static void InitializeFoot(
        ref FootState foot,
        float side,
        Vector3 hipWorld,
        float yaw,
        Vector3 right,
        Vector3 forward,
        Vector3 supportUp,
        FootholdQuery footholds)
    {
        Vector3 candidate = hipWorld + right * (side * HipWidth) - forward * 0.05f;
        bool found = footholds.FindBestFoothold(candidate, supportUp, out FootholdContact contact);
        foot.Contact = found ? contact : FootholdContact.Invalid;
        foot.StepContact = foot.Contact;
        foot.PlantedPos = found ? contact.Position : candidate - supportUp * 0.85f;
        foot.PlantedNormal = found ? contact.Normal : supportUp;
        foot.StepStartPos = foot.PlantedPos;
        foot.SwingProgress = 1f;
        foot.PlantedYaw = yaw;
        foot.Initialized = true;
    }

    private static bool IsGrounded(in FootState foot) =>
        foot.Initialized && foot.SwingProgress >= 1f && foot.Contact.IsValid;

    private static void ReacquireFoot(
        ref FootState foot,
        float side,
        Vector3 hipWorld,
        float yaw,
        Vector3 right,
        Vector3 forward,
        Vector3 supportUp,
        FootholdQuery footholds)
    {
        if (foot.Contact.IsValid)
            return;

        Vector3 candidate = hipWorld + right * (side * HipWidth) - forward * 0.05f;
        if (!footholds.FindBestFoothold(candidate, supportUp, out FootholdContact contact))
            return;

        foot.Contact = contact;
        foot.StepContact = contact;
        foot.PlantedPos = contact.Position;
        foot.PlantedNormal = contact.Normal;
        foot.StepStartPos = contact.Position;
        foot.SwingProgress = 1f;
        foot.PlantedYaw = yaw;
        foot.Initialized = true;
    }

    private static bool NeedsStep(
        in FootState foot,
        Vector3 hipWorld,
        float yaw,
        float triggerDistance,
        Vector3 right,
        Vector3 forward)
    {
        if (!foot.Contact.IsValid)
            return true;

        Vector2 hip = new(Vector3.Dot(hipWorld, right), Vector3.Dot(hipWorld, forward));
        Vector2 planted = new(Vector3.Dot(foot.PlantedPos, right), Vector3.Dot(foot.PlantedPos, forward));
        float distanceSquared = Vector2.DistanceSquared(hip, planted);
        float turn = MathF.Abs(WrapAngle(yaw - foot.PlantedYaw));
        return distanceSquared >= triggerDistance * triggerDistance ||
               turn >= TurnTriggerRadians;
    }

    private static bool TryBeginStep(
        ref FootState foot,
        float side,
        Vector3 hipWorld,
        Vector3 velocity,
        Vector3 right,
        Vector3 forward,
        Vector3 supportUp,
        FootholdQuery footholds)
    {
        if (!foot.Initialized || foot.SwingProgress < 1f)
            return true;

        Vector3 targetCandidate =
            hipWorld +
            velocity * 0.25f +
            right * (side * HipWidth) +
            forward * 0.04f;

        if (!footholds.FindBestFoothold(targetCandidate, supportUp, out FootholdContact target))
            return false;

        foot.StepStartPos = foot.PlantedPos;
        foot.StepContact = target;
        foot.SwingProgress = 0f;
        return true;
    }

    private static void Advance(ref FootState foot, float deltaTime, float yaw)
    {
        if (!foot.Initialized || foot.SwingProgress >= 1f)
            return;

        foot.SwingProgress = Math.Min(1f, foot.SwingProgress + deltaTime / StepDuration);
        if (foot.SwingProgress < 1f)
            return;

        foot.Contact = foot.StepContact;
        foot.PlantedPos = foot.Contact.Position;
        foot.PlantedNormal = foot.Contact.Normal;
        foot.StepStartPos = foot.PlantedPos;
        foot.PlantedYaw = yaw;
    }

    private static SporeFootPose GetPose(in FootState foot)
    {
        if (!foot.Initialized)
            return new SporeFootPose(Vector3.Zero, Vector3.UnitY, 1f, FootholdContact.Invalid);

        if (foot.SwingProgress >= 1f)
            return new SporeFootPose(foot.PlantedPos, foot.PlantedNormal, 1f, foot.Contact);

        float t = Math.Clamp(foot.SwingProgress, 0f, 1f);
        Vector3 position = Vector3.Lerp(foot.StepStartPos, foot.StepContact.Position, t);
        Vector3 normal = NormalizeOrUp(Vector3.Lerp(foot.PlantedNormal, foot.StepContact.Normal, t));
        position += normal * (MathF.Sin(MathF.PI * t) * StepHeight);
        return new SporeFootPose(position, normal, t, foot.Contact);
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
