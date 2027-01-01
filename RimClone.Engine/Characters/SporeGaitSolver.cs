using System.Numerics;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Navigation;

namespace RimClone.Engine.Characters;

/// <summary>
/// Per-frame foot targets derived from the capsule-local stride cycle.
/// Contacts are refreshed every update and are never retained as world locks.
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

/// <summary>
/// Distance-driven alternating stride. Each foot follows a local sinusoidal
/// path while a short support query adapts its height to the terrain.
/// </summary>
internal sealed class SporeGaitSolver
{
    private const float StrideLength = 0.64f;
    private const float StrideAmplitude = 0.32f;
    private const float SwingHeight = 0.14f;
    private const float HipWidth = 0.14f;
    private const float MaximumLegFraction = 0.96f;
    private const float SteepSlopeUpDot = 0.5735764f;

    private Vector3 _previousCapsulePosition;
    private Vector3 _supportUp = Vector3.UnitY;
    private SporeFootPose _left;
    private SporeFootPose _right;
    private bool _hasPreviousCapsulePosition;
    private bool _missReported;
    private float _distanceTravelled;
    private float _gaitPhase;
    private float _movementScale = 1f;

    public float GaitPhase => _gaitPhase;
    public float MovementScale => _movementScale;
    public bool IsBlocked => _movementScale < 0.98f;
    public bool LandedThisUpdate { get; private set; }
    public SporeFootPose Left => _left;
    public SporeFootPose Right => _right;
    public bool HasSupport => _left.SupportContact.IsValid || _right.SupportContact.IsValid;
    public bool HasSteepSupport => IsSteep(_left) || IsSteep(_right);

    public void Reset(
        Vector3 capsulePosition,
        Vector3 hipWorld,
        Vector3 leftThighWorld,
        Vector3 rightThighWorld,
        Vector3 right,
        Vector3 forward,
        FootholdQuery footholds,
        float maxLegLength,
        Vector3 supportUp = default)
    {
        _supportUp = NormalizeOr(supportUp, Vector3.UnitY);
        right = NormalizeOnPlane(right, _supportUp, Vector3.UnitX);
        forward = NormalizeOnPlane(forward, _supportUp, Vector3.UnitZ);
        _previousCapsulePosition = capsulePosition;
        _hasPreviousCapsulePosition = true;
        _distanceTravelled = 0f;
        _gaitPhase = 0f;
        _missReported = false;
        LandedThisUpdate = false;

        _left = BuildFoot(
            -1f, 0f, hipWorld, leftThighWorld, right, forward,
            footholds, maxLegLength);
        _right = BuildFoot(
            1f, 0.5f, hipWorld, rightThighWorld, right, forward,
            footholds, maxLegLength);
        _movementScale = HasSupport ? 1f : 0f;
    }

    public void Update(
        Vector3 capsulePosition,
        Vector3 hipWorld,
        float deltaTime,
        Vector3 right,
        Vector3 forward,
        FootholdQuery footholds,
        Vector3 leftThighWorld,
        Vector3 rightThighWorld,
        float maxLegLength,
        Vector3 supportUp = default)
    {
        LandedThisUpdate = false;
        if (deltaTime <= 0f || !float.IsFinite(deltaTime))
            return;

        _supportUp = NormalizeOr(supportUp, Vector3.UnitY);
        right = NormalizeOnPlane(right, _supportUp, Vector3.UnitX);
        forward = NormalizeOnPlane(forward, _supportUp, Vector3.UnitZ);

        if (_hasPreviousCapsulePosition)
        {
            Vector3 displacement = capsulePosition - _previousCapsulePosition;
            displacement -= _supportUp * Vector3.Dot(displacement, _supportUp);
            float distanceSquared = displacement.LengthSquared();
            if (float.IsFinite(distanceSquared) && distanceSquared < 0.75f * 0.75f)
                _distanceTravelled += MathF.Sqrt(distanceSquared);
        }
        _previousCapsulePosition = capsulePosition;
        _hasPreviousCapsulePosition = true;

        float cycle = _distanceTravelled / StrideLength;
        float leftPhase = Fraction(cycle);
        float rightPhase = Fraction(cycle + 0.5f);
        bool leftWasSwinging = _left.IsSwinging;
        bool rightWasSwinging = _right.IsSwinging;

        _left = BuildFoot(
            -1f, leftPhase, hipWorld, leftThighWorld, right, forward,
            footholds, maxLegLength);
        _right = BuildFoot(
            1f, rightPhase, hipWorld, rightThighWorld, right, forward,
            footholds, maxLegLength);

        LandedThisUpdate =
            (leftWasSwinging && _left.IsPlanted) ||
            (rightWasSwinging && _right.IsPlanted);

        bool blocked = !HasSupport;
        if (blocked && !_missReported)
            TerrainDiagnostics.Sim(
                "[NAV] FOOTHOLD_MISS reason=no-local-stride-support hip=" + hipWorld);
        _missReported = blocked;

        float targetScale = blocked ? 0f : 1f;
        float response = blocked ? 10f : 4f;
        float blend = 1f - MathF.Exp(-deltaTime * response);
        _movementScale = Math.Clamp(
            _movementScale + (targetScale - _movementScale) * blend,
            0f,
            1f);
        _gaitPhase = Fraction(cycle) * MathF.Tau;
    }

    private SporeFootPose BuildFoot(
        float side,
        float phase,
        Vector3 hipWorld,
        Vector3 thighWorld,
        Vector3 right,
        Vector3 forward,
        FootholdQuery footholds,
        float maxLegLength)
    {
        float wave = MathF.Sin(phase * MathF.Tau);
        bool swinging = wave > 1e-4f;
        float swingProgress = swinging ? Math.Clamp(phase * 2f, 0f, 1f) : 1f;
        float lift = swinging ? wave * SwingHeight : 0f;
        float forwardOffset = wave * StrideAmplitude;

        Vector3 candidate =
            hipWorld -
            _supportUp * (MathF.Max(0.1f, maxLegLength) * 0.88f) +
            right * (side * HipWidth) +
            forward * forwardOffset +
            _supportUp * lift;

        bool found = footholds.FindBestFoothold(candidate, _supportUp, out FootholdContact hit);
        FootholdContact contact = found
            ? ClampToThighSphere(hit, thighWorld, maxLegLength * MaximumLegFraction)
            : FootholdContact.Invalid;

        Vector3 normal = found ? NormalizeOr(contact.Normal, _supportUp) : _supportUp;
        Vector3 groundPosition = found ? contact.Position : candidate - _supportUp * lift;
        Vector3 targetPosition = groundPosition + _supportUp * lift;
        FootholdContact support = swinging ? FootholdContact.Invalid : contact;
        FootholdContact target = swinging ? contact : FootholdContact.Invalid;

        return new SporeFootPose(
            targetPosition,
            normal,
            swingProgress,
            swinging ? SwingHeight : 0f,
            targetPosition - forward * StrideAmplitude,
            targetPosition + forward * StrideAmplitude,
            support,
            target);
    }

    private static FootholdContact ClampToThighSphere(
        in FootholdContact contact,
        Vector3 thighWorld,
        float maximumDistance)
    {
        float radius = MathF.Max(0.05f, maximumDistance);
        Vector3 offset = contact.Position - thighWorld;
        float distanceSquared = offset.LengthSquared();
        float radiusSquared = radius * radius;
        if (distanceSquared <= radiusSquared || distanceSquared < 1e-10f)
            return contact;

        Vector3 clamped = thighWorld + offset * (radius / MathF.Sqrt(distanceSquared));
        return new FootholdContact(
            clamped,
            contact.Normal,
            contact.IsValid,
            contact.SupportVelocity);
    }

    private bool IsSteep(in SporeFootPose foot)
    {
        FootholdContact contact = foot.SupportContact.IsValid
            ? foot.SupportContact
            : foot.StepTargetContact;
        if (!contact.IsValid)
            return false;
        Vector3 normal = NormalizeOr(contact.Normal, _supportUp);
        return Vector3.Dot(normal, _supportUp) < SteepSlopeUpDot;
    }

    private static float Fraction(float value) =>
        value - MathF.Floor(value);

    private static Vector3 NormalizeOnPlane(
        Vector3 value,
        Vector3 normal,
        Vector3 fallback)
    {
        Vector3 projected = value - normal * Vector3.Dot(value, normal);
        if (projected.LengthSquared() < 1e-8f)
            projected = fallback - normal * Vector3.Dot(fallback, normal);
        return NormalizeOr(projected, Vector3.UnitZ);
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
