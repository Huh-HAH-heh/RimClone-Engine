using System.Numerics;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Navigation;

namespace RimClone.Engine.Characters;

/// <summary>
/// World-space planted/swing foot targets. Support contacts remain separate from
/// the swing destination so the stance foot is always an explicit state.
/// </summary>
internal readonly record struct SporeFootPose(
    Vector3 WorldPosition,
    Vector3 WorldNormal,
    float SwingProgress,
    float SwingArcHeight,
    Vector3 StepStartPosition,
    Vector3 StepTargetPosition,
    FootholdContact SupportContact,
    FootholdContact StepTargetContact)
{
    public bool IsPlanted => SwingProgress >= 1f && SupportContact.IsValid;
    public bool IsSwinging => SwingProgress < 1f && StepTargetContact.IsValid;
}

/// <summary>Alternating foothold-driven gait with single-support swing phases.</summary>
internal sealed class SporeGaitSolver
{
    private const float StepDuration = 0.28f;
    private const float BaseSwingClearance = 0.14f;
    private const float HipWidth = 0.14f;
    private const float StepThreshold = 0.48f;
    private const float TurnTriggerRadians = 30f * (MathF.PI / 180f);

    private struct FootState
    {
        public Vector3 PlantedPos;
        public Vector3 PlantedNormal;
        public Vector3 StepStartPos;
        public FootholdContact Contact;
        public FootholdContact StepContact;
        public float StepArcHeight;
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
    public bool LandedThisUpdate { get; private set; }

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
        LandedThisUpdate = false;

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
        Vector3 leftHipWorld,
        Vector3 rightHipWorld,
        float maxLegReach,
        Vector3 supportUp = default)
    {
        LandedThisUpdate = false;
        supportUp = NormalizeOrUp(supportUp);
        if (deltaTime <= 0f || !float.IsFinite(deltaTime))
            return;

        bool leftLanded = Advance(ref _left, deltaTime, yaw);
        bool rightLanded = Advance(ref _right, deltaTime, yaw);
        LandedThisUpdate = leftLanded || rightLanded;

        ReacquireFoot(ref _left, -1f, hipWorld, yaw, right, forward, supportUp, footholds);
        ReacquireFoot(ref _right, 1f, hipWorld, yaw, right, forward, supportUp, footholds);

        bool leftPlanted = IsPlanted(_left);
        bool rightPlanted = IsPlanted(_right);
        bool blockedByMiss = false;

        // A step may start only from a real planted contact while the opposite
        // foot is also planted. This makes two simultaneous swing phases impossible.
        float speed = velocity.Length();
        if (leftPlanted && rightPlanted)
        {
            float stepThreshold = Math.Clamp(
                StepThreshold - speed * 0.08f,
                0.30f,
                StepThreshold);
            bool leftNeedsStep = NeedsStep(
                _left, hipWorld, yaw, stepThreshold, right, forward);
            bool rightNeedsStep = NeedsStep(
                _right, hipWorld, yaw, stepThreshold, right, forward);

            if (leftNeedsStep && rightNeedsStep)
            {
                bool started = _leftNext
                    ? TryBeginStep(ref _left, -1f, hipWorld, velocity, right, forward,
                        supportUp, rightPlanted, footholds)
                    : TryBeginStep(ref _right, 1f, hipWorld, velocity, right, forward,
                        supportUp, leftPlanted, footholds);
                blockedByMiss = !started;
                if (started)
                    _leftNext = !_leftNext;
            }
            else if (leftNeedsStep)
            {
                bool started = TryBeginStep(
                    ref _left, -1f, hipWorld, velocity, right, forward,
                    supportUp, rightPlanted, footholds);
                blockedByMiss = !started;
                if (started)
                    _leftNext = false;
            }
            else if (rightNeedsStep)
            {
                bool started = TryBeginStep(
                    ref _right, 1f, hipWorld, velocity, right, forward,
                    supportUp, leftPlanted, footholds);
                blockedByMiss = !started;
                if (started)
                    _leftNext = true;
            }
        }

        bool hasPlantedSupport = IsPlanted(_left) || IsPlanted(_right);
        float reachLimit = MathF.Max(0.1f, maxLegReach);
        float reachLimitSquared = reachLimit * reachLimit;
        float leftReachSquared = Vector3.DistanceSquared(
            leftHipWorld, _left.Contact.Position);
        float rightReachSquared = Vector3.DistanceSquared(
            rightHipWorld, _right.Contact.Position);
        bool leftAtLimit = IsPlanted(_left) && leftReachSquared >= reachLimitSquared;
        bool rightAtLimit = IsPlanted(_right) && rightReachSquared >= reachLimitSquared;
        bool legAtLimit = leftAtLimit || rightAtLimit;

        bool blocked = blockedByMiss || !hasPlantedSupport || legAtLimit;
        if (blocked && !_missReported)
        {
            string reason = blockedByMiss
                ? "no-valid-next-contact"
                : !hasPlantedSupport ? "no-planted-support" : "max-leg-reach";
            TerrainDiagnostics.Sim(
                $"[NAV] FOOTHOLD_MISS reason={reason} hip={hipWorld} " +
                $"leftHip={leftHipWorld} leftFoot={_left.Contact.Position} leftDist={MathF.Sqrt(leftReachSquared):0.###} " +
                $"rightHip={rightHipWorld} rightFoot={_right.Contact.Position} rightDist={MathF.Sqrt(rightReachSquared):0.###} " +
                $"limit={reachLimit:0.###}");
        }
        _missReported = blocked;

        float targetMovementScale = blocked ? 0f : 1f;
        float response = blocked ? 10f : 4f;
        float blend = 1f - MathF.Exp(-deltaTime * response);
        _movementScale += (targetMovementScale - _movementScale) * blend;
        _movementScale = Math.Clamp(_movementScale, 0f, 1f);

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
        foot.StepArcHeight = 0f;
        foot.SwingProgress = 1f;
        foot.PlantedYaw = yaw;
        foot.Initialized = true;
    }

    private static bool IsPlanted(in FootState foot) =>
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
        if (foot.Contact.IsValid || foot.SwingProgress < 1f)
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
        float stepThreshold,
        Vector3 right,
        Vector3 forward)
    {
        if (!foot.Contact.IsValid)
            return true;

        Vector2 hip = new(Vector3.Dot(hipWorld, right), Vector3.Dot(hipWorld, forward));
        Vector2 planted = new(Vector3.Dot(foot.PlantedPos, right), Vector3.Dot(foot.PlantedPos, forward));
        float distanceSquared = Vector2.DistanceSquared(hip, planted);
        float turn = MathF.Abs(WrapAngle(yaw - foot.PlantedYaw));
        return distanceSquared >= stepThreshold * stepThreshold ||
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
        bool oppositeFootPlanted,
        FootholdQuery footholds)
    {
        if (!IsPlanted(foot) || !oppositeFootPlanted)
            return false;

        Vector3 targetCandidate =
            hipWorld +
            velocity * 0.25f +
            right * (side * HipWidth) +
            forward * 0.04f;

        if (!footholds.FindBestFoothold(targetCandidate, supportUp, out FootholdContact target))
            return false;

        foot.StepStartPos = foot.PlantedPos;
        foot.StepContact = target;
        foot.StepArcHeight = BaseSwingClearance +
            MathF.Max(0f, target.Position.Y - foot.PlantedPos.Y) * 0.65f;
        foot.SwingProgress = 0f;
        return true;
    }

    private static bool Advance(ref FootState foot, float deltaTime, float yaw)
    {
        if (!foot.Initialized || foot.SwingProgress >= 1f)
            return false;

        foot.SwingProgress = Math.Min(1f, foot.SwingProgress + deltaTime / StepDuration);
        if (foot.SwingProgress < 1f)
            return false;

        foot.Contact = foot.StepContact;
        foot.PlantedPos = foot.Contact.Position;
        foot.PlantedNormal = foot.Contact.Normal;
        foot.StepStartPos = foot.PlantedPos;
        foot.StepArcHeight = 0f;
        foot.PlantedYaw = yaw;
        return true;
    }

    private static SporeFootPose GetPose(in FootState foot)
    {
        if (!foot.Initialized)
            return new SporeFootPose(
                Vector3.Zero, Vector3.UnitY, 1f, 0f,
                Vector3.Zero, Vector3.Zero,
                FootholdContact.Invalid, FootholdContact.Invalid);

        if (foot.SwingProgress >= 1f)
            return new SporeFootPose(
                foot.PlantedPos, foot.PlantedNormal, 1f, 0f,
                foot.PlantedPos, foot.PlantedPos,
                foot.Contact, foot.Contact);

        float t = Math.Clamp(foot.SwingProgress, 0f, 1f);
        float eased = t * t * (3f - 2f * t);
        Vector3 position = Vector3.Lerp(foot.StepStartPos, foot.StepContact.Position, eased);
        position.Y += MathF.Sin(MathF.PI * t) * foot.StepArcHeight;
        Vector3 normal = NormalizeOrUp(Vector3.Lerp(
            foot.PlantedNormal, foot.StepContact.Normal, eased));
        return new SporeFootPose(
            position, normal, t, foot.StepArcHeight,
            foot.StepStartPos, foot.StepContact.Position,
            foot.Contact, foot.StepContact);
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
