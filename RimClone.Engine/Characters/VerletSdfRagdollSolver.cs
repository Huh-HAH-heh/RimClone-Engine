using System.Numerics;
using RimClone.Engine.Gameplay;
using RimClone.Engine.Navigation;

namespace RimClone.Engine.Characters;

internal struct VerletNode
{
    public Vector3 Position;
    public Vector3 PrevPosition;
    public float Radius;
    public float PinWeight;
}

internal sealed class VerletSdfRagdollSolver
{
    public const int NodeCount = 15;
    public const int SolverIterations = 6;

    private const float Damping = 0.985f;
    private const float SleepMotionThreshold = 0.0015f;
    private const float SleepDuration = 0.5f;
    private const float VelocityDeadzone = 0.0025f;
    private const float HipSleepWindow = 0.5f;
    private const float HipSleepDistanceThreshold = 0.05f;
    private const float ForcedSleepAge = 3f;
    private const float AnatomicalLimitStiffness = 0.35f;
    private const float PoleStiffness = 0.18f;
    private const float GrabStiffness = 0.82f;
    private const float MinimumHipFlexDistance = 0.68f;

    private static readonly (int A, int B, float Stiffness)[] ConstraintDefinitions =
    [
        (0, 1, 1f), (1, 2, 1f),
        (1, 3, 0.65f), (3, 4, 1f), (4, 5, 1f),
        (1, 6, 0.65f), (6, 7, 1f), (7, 8, 1f),
        // Softened chest-to-shoulder links remain lateral braces without locking the torso.
        (0, 9, 1f), (9, 10, 1f), (10, 11, 1f),
        (0, 12, 1f), (12, 13, 1f), (13, 14, 1f),
        (3, 6, 0.42f), (9, 12, 0.42f),
        (3, 12, 0.24f), (6, 9, 0.24f),
        (1, 9, 0.85f), (1, 12, 0.85f),
        (0, 3, 0.85f), (0, 6, 0.85f),
        (0, 2, 0.65f) // Soft Hips-to-Head spine brace prevents torso folding without overconstraining it.
    ];

    private static readonly (int A, int Joint, int C, float BendSign)[] PoleDefinitions =
    [
        (9, 10, 11, -1f), (12, 13, 14, -1f),
        (3, 4, 5, -1f), (6, 7, 8, -1f)
    ];

    private static readonly int[] GrabbableNodes = [1, 5, 8];

    private readonly VerletNode[] _nodes = new VerletNode[NodeCount];
    private readonly DistanceConstraint[] _distanceConstraints =
        new DistanceConstraint[ConstraintDefinitions.Length];
    private readonly PoleConstraint[] _poleConstraints =
        new PoleConstraint[PoleDefinitions.Length];

    private bool _initialized;
    private bool _sleeping;
    private float _sleepTimer;
    private float _ragdollAge;
    private float _hipSleepSampleTimer;
    private Vector3 _hipSleepSamplePosition;
    private int _grabNodeIndex = -1;
    private Vector3 _grabTarget;
    private Vector3 _initialForward = Vector3.UnitZ;

    public bool IsInitialized => _initialized;
    public bool IsSleeping => _sleeping;
    public float SleepTimer => _sleepTimer;
    public ReadOnlySpan<VerletNode> Nodes => _nodes;

    public Vector3 GetNodePosition(int index) =>
        (uint)index < NodeCount ? _nodes[index].Position : Vector3.Zero;

    public void Initialize(
        ReadOnlySpan<Vector3> currentWorldPositions,
        ReadOnlySpan<Vector3> bindPoseWorldPositions,
        Vector3 initialVelocity,
        float initialDeltaTime,
        Quaternion bodyRotation)
    {
        if (currentWorldPositions.Length != NodeCount ||
            bindPoseWorldPositions.Length != NodeCount)
            throw new ArgumentException(
                $"Verlet ragdoll requires {NodeCount} current and bind-pose joint positions.");

        if (!IsFinite(initialVelocity))
            initialVelocity = Vector3.Zero;
        float step = Math.Clamp(
            float.IsFinite(initialDeltaTime) ? initialDeltaTime : 1f / 60f,
            1f / 240f,
            0.05f);

        bodyRotation = bodyRotation.LengthSquared() > 1e-8f
            ? Quaternion.Normalize(bodyRotation)
            : Quaternion.Identity;
        _initialForward = NormalizeOr(
            Vector3.Transform(Vector3.UnitZ, bodyRotation),
            Vector3.UnitZ);

        ReadOnlySpan<float> radii =
        [
            0.16f, 0.15f, 0.13f,
            0.09f, 0.075f, 0.06f,
            0.09f, 0.075f, 0.06f,
            0.115f, 0.095f, 0.09f,
            0.115f, 0.095f, 0.09f
        ];

        for (int i = 0; i < NodeCount; i++)
        {
            Vector3 position = currentWorldPositions[i];
            if (!IsFinite(position))
                throw new ArgumentException($"Verlet joint position {i} is not finite.");

            _nodes[i] = new VerletNode
            {
                Position = position,
                PrevPosition = position - initialVelocity * step,
                Radius = radii[i],
                PinWeight = 0f
            };
        }

        for (int i = 0; i < ConstraintDefinitions.Length; i++)
        {
            (int a, int b, float stiffness) = ConstraintDefinitions[i];
            float restLength = Vector3.Distance(
                bindPoseWorldPositions[a], bindPoseWorldPositions[b]);
            if (!float.IsFinite(restLength) || restLength < 0.005f)
                restLength = Vector3.Distance(
                    currentWorldPositions[a], currentWorldPositions[b]);
            _distanceConstraints[i] = new DistanceConstraint(
                a, b, MathF.Max(0.005f, restLength), stiffness);
        }

        for (int i = 0; i < PoleDefinitions.Length; i++)
        {
            (int a, int joint, int c, float bendSign) = PoleDefinitions[i];
            Vector3 axis = NormalizeOr(
                bindPoseWorldPositions[c] - bindPoseWorldPositions[a],
                Vector3.UnitY);
            Vector3 projected = bindPoseWorldPositions[a] +
                axis * Vector3.Dot(bindPoseWorldPositions[joint] - bindPoseWorldPositions[a], axis);
            Vector3 bend = bindPoseWorldPositions[joint] - projected;

            Vector3 preferred = _initialForward * bendSign;
            preferred -= axis * Vector3.Dot(preferred, axis);
            preferred = NormalizeOr(preferred, _initialForward * bendSign);
            if (bend.LengthSquared() > 0.0025f)
            {
                Vector3 bindBend = Vector3.Normalize(bend);
                if (Vector3.Dot(bindBend, preferred) < 0f)
                    bindBend = -bindBend;
                preferred = NormalizeOr(
                    bindBend + preferred * 0.35f,
                    preferred);
            }

            float bendLength = Math.Clamp(
                bend.Length(), 0.08f, 0.20f);
            _poleConstraints[i] = new PoleConstraint(
                a, joint, c, preferred, bendLength, bendSign);
        }

        _grabNodeIndex = -1;
        _grabTarget = Vector3.Zero;
        _sleepTimer = 0f;
        _ragdollAge = 0f;
        _hipSleepSampleTimer = 0f;
        _hipSleepSamplePosition = _nodes[0].Position;
        _sleeping = false;
        _initialized = true;
    }

    public void Clear()
    {
        ReleaseGrab();
        Array.Clear(_nodes);
        Array.Clear(_distanceConstraints);
        Array.Clear(_poleConstraints);
        _initialized = false;
        _sleeping = false;
        _sleepTimer = 0f;
        _ragdollAge = 0f;
        _hipSleepSampleTimer = 0f;
        _hipSleepSamplePosition = Vector3.Zero;
    }

    public void Wake()
    {
        if (!_initialized)
            return;
        _sleeping = false;
        _sleepTimer = 0f;
        _hipSleepSamplePosition = _nodes[0].Position;
        _hipSleepSampleTimer = 0f;
    }

    public void ApplyImpulse(
        Vector3 impulse,
        Vector3 hitPosition,
        float radiusMeters,
        float deltaTime = 1f / 60f)
    {
        if (!_initialized || !IsFinite(impulse))
            return;
        Wake();

        float radius = MathF.Max(0.05f, float.IsFinite(radiusMeters) ? radiusMeters : 1f);
        float radiusSquared = radius * radius;
        float step = Math.Clamp(float.IsFinite(deltaTime) ? deltaTime : 1f / 60f, 1f / 240f, 0.05f);
        for (int i = 0; i < NodeCount; i++)
        {
            float distanceSquared = Vector3.DistanceSquared(_nodes[i].Position, hitPosition);
            float weight = float.IsFinite(distanceSquared)
                ? 1f - Math.Clamp(distanceSquared / radiusSquared, 0f, 1f)
                : 0f;
            if (weight <= 0f)
                continue;
            VerletNode node = _nodes[i];
            node.PrevPosition -= impulse * (step * weight);
            _nodes[i] = node;
        }
    }

    public bool TryFindClosestGrabbable(
        Vector3 handPosition,
        float maximumDistance,
        out int nodeIndex,
        out float distanceSquared)
    {
        nodeIndex = -1;
        distanceSquared = maximumDistance * maximumDistance;
        if (!_initialized || !IsFinite(handPosition) ||
            !float.IsFinite(maximumDistance) || maximumDistance <= 0f)
            return false;

        for (int i = 0; i < GrabbableNodes.Length; i++)
        {
            int candidate = GrabbableNodes[i];
            float distance = Vector3.DistanceSquared(
                _nodes[candidate].Position, handPosition);
            if (distance >= distanceSquared)
                continue;
            distanceSquared = distance;
            nodeIndex = candidate;
        }

        return nodeIndex >= 0;
    }

    public bool BeginGrab(int nodeIndex, Vector3 target)
    {
        if (!_initialized || (uint)nodeIndex >= NodeCount || !IsFinite(target))
            return false;

        ReleaseGrab();
        _grabNodeIndex = nodeIndex;
        _grabTarget = target;
        VerletNode node = _nodes[nodeIndex];
        node.PinWeight = 0.92f;
        _nodes[nodeIndex] = node;
        Wake();
        return true;
    }

    public void UpdateGrabTarget(Vector3 target)
    {
        if (_grabNodeIndex < 0 || !IsFinite(target))
            return;
        _grabTarget = target;
        if (_sleeping)
            Wake();
    }

    public void ReleaseGrab()
    {
        if (_grabNodeIndex >= 0)
        {
            VerletNode node = _nodes[_grabNodeIndex];
            node.PinWeight = 0f;
            _nodes[_grabNodeIndex] = node;
        }
        _grabNodeIndex = -1;
        _grabTarget = Vector3.Zero;
        Wake();
    }

    public void Update(
        float deltaTime,
        Vector3 gravity,
        FootholdQuery footholds,
        CubeGridSystem? cubeGrids)
    {
        if (!_initialized || _sleeping)
            return;

        float dt = Math.Clamp(
            float.IsFinite(deltaTime) ? deltaTime : 0f, 0f, 0.05f);
        if (dt <= 0f)
            return;

        if (!IsFinite(gravity))
            gravity = new Vector3(0f, -9.81f, 0f);

        // Verlet integration: velocity is encoded by the position delta.
        float gravityScale = dt * dt;
        for (int i = 0; i < NodeCount; i++)
        {
            VerletNode node = _nodes[i];
            float inverseMass = 1f - Math.Clamp(node.PinWeight, 0f, 1f);
            if (inverseMass <= 0.001f)
            {
                node.Position = _grabTarget;
                node.PrevPosition = _grabTarget;
            }
            else
            {
                Vector3 velocity = (node.Position - node.PrevPosition) * Damping;
                node.PrevPosition = node.Position;
                node.Position += velocity + gravity * gravityScale;
            }
            _nodes[i] = node;
        }

        for (int iteration = 0; iteration < SolverIterations; iteration++)
        {
            SatisfyDistanceConstraints();
            SatisfyPoleConstraints();

            if (_grabNodeIndex >= 0)
                ApplyGrabTarget();

            SatisfyAnatomicalLimits();

            // Contacts are deliberately the final positional operation in each
            // pass: terrain and CubeGrid surfaces outrank all internal braces.
            for (int i = 0; i < NodeCount; i++)
            {
                ref VerletNode node = ref _nodes[i];
                if (footholds.TrySampleRenderedSdf(node.Position, out float sdf) &&
                    sdf < node.Radius)
                {
                    Vector3 normal = NormalizeOr(
                        footholds.SampleRenderedSdfNormal(node.Position),
                        Vector3.UnitY);
                    node.Position += normal * (node.Radius - sdf);
                    ApplyContactDamping(ref node);
                }

                if (cubeGrids is not null &&
                    cubeGrids.ResolveVerletParticle(
                        ref node.Position, node.Radius, out _))
                {
                    ApplyContactDamping(ref node);
                }
            }
        }

        float deadzoneSquared = VelocityDeadzone * VelocityDeadzone;
        for (int i = 0; i < NodeCount; i++)
        {
            ref VerletNode node = ref _nodes[i];
            if (Vector3.DistanceSquared(node.Position, node.PrevPosition) < deadzoneSquared)
                node.PrevPosition = node.Position;
        }

        _ragdollAge += dt;
        _hipSleepSampleTimer += dt;
        if (_hipSleepSampleTimer >= HipSleepWindow)
        {
            _hipSleepSampleTimer -= HipSleepWindow;
            Vector3 hipsPosition = _nodes[0].Position;
            float hipsMotionSquared = Vector3.DistanceSquared(
                hipsPosition, _hipSleepSamplePosition);
            bool hipsStable = float.IsFinite(hipsMotionSquared) &&
                hipsMotionSquared < HipSleepDistanceThreshold * HipSleepDistanceThreshold;
            _hipSleepSamplePosition = hipsPosition;

            if (_ragdollAge >= ForcedSleepAge && hipsStable)
            {
                EnterSleepingState();
                return;
            }
        }

        float maximumMotion = 0f;
        for (int i = 0; i < NodeCount; i++)
        {
            float motion = Vector3.Distance(_nodes[i].Position, _nodes[i].PrevPosition);
            if (motion > maximumMotion)
                maximumMotion = motion;
        }

        if (_grabNodeIndex >= 0 || maximumMotion >= SleepMotionThreshold)
        {
            _sleepTimer = 0f;
            return;
        }

        _sleepTimer += dt;
        if (_sleepTimer < SleepDuration)
            return;

        EnterSleepingState();
    }

    private void EnterSleepingState()
    {
        _sleeping = true;
        _sleepTimer = SleepDuration;
        for (int i = 0; i < NodeCount; i++)
        {
            VerletNode node = _nodes[i];
            node.PrevPosition = node.Position;
            _nodes[i] = node;
        }
    }

    private void SatisfyDistanceConstraints()
    {
        for (int i = 0; i < _distanceConstraints.Length; i++)
        {
            DistanceConstraint constraint = _distanceConstraints[i];
            ref VerletNode a = ref _nodes[constraint.A];
            ref VerletNode b = ref _nodes[constraint.B];

            Vector3 delta = b.Position - a.Position;
            float lengthSquared = delta.LengthSquared();
            if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-10f)
                continue;

            float length = MathF.Sqrt(lengthSquared);
            float correctionScale =
                (length - constraint.RestLength) / length * constraint.Stiffness;
            Vector3 correction = delta * correctionScale;

            float weightA = 1f - Math.Clamp(a.PinWeight, 0f, 1f);
            float weightB = 1f - Math.Clamp(b.PinWeight, 0f, 1f);
            float totalWeight = weightA + weightB;
            if (totalWeight <= 1e-5f)
                continue;

            a.Position += correction * (weightA / totalWeight);
            b.Position -= correction * (weightB / totalWeight);
        }
    }

    private void SatisfyPoleConstraints()
    {
        Vector3 up = NormalizeOr(_nodes[1].Position - _nodes[0].Position, Vector3.UnitY);
        Vector3 right = (_nodes[6].Position - _nodes[3].Position) +
                        (_nodes[12].Position - _nodes[9].Position) * 0.65f;
        right -= up * Vector3.Dot(right, up);
        right = NormalizeOr(right, Vector3.UnitX);
        Vector3 forward = ResolveForward(up, ref right, _initialForward);

        for (int i = 0; i < _poleConstraints.Length; i++)
        {
            PoleConstraint pole = _poleConstraints[i];
            ref VerletNode a = ref _nodes[pole.A];
            ref VerletNode joint = ref _nodes[pole.Joint];
            ref VerletNode c = ref _nodes[pole.C];

            Vector3 axis = NormalizeOr(c.Position - a.Position, up);
            Vector3 projected = a.Position +
                axis * Vector3.Dot(joint.Position - a.Position, axis);
            Vector3 preferred = forward * pole.BendSign;
            preferred -= axis * Vector3.Dot(preferred, axis);
            preferred = NormalizeOr(preferred, pole.BindBendDirection);

            float inverseMass = 1f - Math.Clamp(joint.PinWeight, 0f, 1f);
            if (inverseMass <= 0.001f)
                continue;

            Vector3 target = projected + preferred * pole.BendLength;
            joint.Position += (target - joint.Position) * (PoleStiffness * inverseMass);
        }
    }

    private void SatisfyAnatomicalLimits()
    {
        Vector3 torsoUp = NormalizeOr(
            _nodes[1].Position - _nodes[0].Position,
            Vector3.UnitY);

        Vector3 pelvisRight = _nodes[12].Position - _nodes[9].Position;
        pelvisRight -= torsoUp * Vector3.Dot(pelvisRight, torsoUp);
        pelvisRight = NormalizeOr(pelvisRight, Vector3.UnitX);
        Vector3 pelvisForward = ResolveForward(
            torsoUp, ref pelvisRight, _initialForward);
        Vector3 pelvisBack = -pelvisForward;

        Vector3 chestRight = _nodes[6].Position - _nodes[3].Position;
        chestRight -= torsoUp * Vector3.Dot(chestRight, torsoUp);
        chestRight = NormalizeOr(chestRight, pelvisRight);
        Vector3 chestForward = ResolveForward(
            torsoUp, ref chestRight, pelvisForward);
        Vector3 chestBack = -chestForward;

        // A knee may flex behind the hip-foot axis, never through its forward
        // half-space. The closest point on the complete limb axis avoids a
        // midpoint-only clamp when the leg is stretched or folded.
        ClampJointBehindSegment(
            ref _nodes[10], _nodes[9].Position, _nodes[11].Position,
            pelvisForward, pelvisBack);
        ClampJointBehindSegment(
            ref _nodes[13], _nodes[12].Position, _nodes[14].Position,
            pelvisForward, pelvisBack);

        // Elbows use the chest frame and the shoulder-to-hand axis.
        ClampJointBehindSegment(
            ref _nodes[4], _nodes[3].Position, _nodes[5].Position,
            chestForward, chestBack);
        ClampJointBehindSegment(
            ref _nodes[7], _nodes[6].Position, _nodes[8].Position,
            chestForward, chestBack);

        // Keep both knees and feet outside the torso/head envelope. Apply the
        // projection after limb bending so a strong impulse cannot fold the legs
        // back through the chest like a pocket knife.
        Vector3 chest = _nodes[1].Position;
        Vector3 head = _nodes[2].Position;
        Vector3 escapeDirection = NormalizeOr(
            pelvisBack - torsoUp * 0.35f,
            -torsoUp);
        EnforceMinimumDistance(ref _nodes[10], chest, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[10], head, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[13], chest, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[13], head, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[11], chest, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[11], head, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[14], chest, MinimumHipFlexDistance, escapeDirection);
        EnforceMinimumDistance(ref _nodes[14], head, MinimumHipFlexDistance, escapeDirection);
    }

    private Vector3 ResolveForward(
        Vector3 up,
        ref Vector3 right,
        Vector3 expectedForward)
    {
        // Cross(Up, Right) has the opposite sign of Right x Up. Align it to
        // the unit's spawn-time forward so the chosen "back" never flips.
        Vector3 forward = NormalizeOr(Vector3.Cross(up, right), expectedForward);
        if (Vector3.Dot(forward, expectedForward) < 0f)
            forward = -forward;

        // Rebuild Right from the aligned Up/Forward pair to keep the frame
        // orthogonal and preserve the expected handedness.
        right = NormalizeOr(Vector3.Cross(up, forward), right);
        return forward;
    }

    private static void EnforceMinimumDistance(
        ref VerletNode node,
        Vector3 anchor,
        float minimumDistance,
        Vector3 fallbackDirection)
    {
        float inverseMass = 1f - Math.Clamp(node.PinWeight, 0f, 1f);
        if (inverseMass <= 0.001f)
            return;

        Vector3 delta = node.Position - anchor;
        float distanceSquared = delta.LengthSquared();
        float minimumSquared = minimumDistance * minimumDistance;
        if (!float.IsFinite(distanceSquared) || distanceSquared >= minimumSquared)
            return;

        float distance = distanceSquared > 1e-10f
            ? MathF.Sqrt(distanceSquared)
            : 0f;
        Vector3 direction = distance > 1e-5f
            ? delta / distance
            : NormalizeOr(fallbackDirection, -Vector3.UnitY);
        Vector3 correction = direction * ((minimumDistance - distance) * inverseMass);
        node.Position += correction;
        node.PrevPosition += correction;
    }

    private static void ClampJointBehindSegment(
        ref VerletNode joint,
        Vector3 segmentStart,
        Vector3 segmentEnd,
        Vector3 forward,
        Vector3 back)
    {
        float inverseMass = 1f - Math.Clamp(joint.PinWeight, 0f, 1f);
        if (inverseMass <= 0.001f)
            return;

        Vector3 axis = segmentEnd - segmentStart;
        float axisLengthSquared = axis.LengthSquared();
        if (!float.IsFinite(axisLengthSquared) || axisLengthSquared <= 1e-8f)
            return;

        float along = Math.Clamp(
            Vector3.Dot(joint.Position - segmentStart, axis) / axisLengthSquared,
            0f,
            1f);
        Vector3 axisPoint = segmentStart + axis * along;
        float forwardOffset = Vector3.Dot(joint.Position - axisPoint, forward);
        if (!float.IsFinite(forwardOffset) || forwardOffset <= 0.02f)
            return;

        Vector3 correction = back *
            ((forwardOffset - 0.02f) * inverseMass * AnatomicalLimitStiffness);
        joint.Position += correction;
        joint.PrevPosition += correction;
    }

    private void ApplyGrabTarget()
    {
        if ((uint)_grabNodeIndex >= NodeCount)
            return;

        ref VerletNode node = ref _nodes[_grabNodeIndex];
        node.Position = Vector3.Lerp(node.Position, _grabTarget, GrabStiffness);
        node.PrevPosition = Vector3.Lerp(node.PrevPosition, _grabTarget, GrabStiffness);
    }

    private static void ApplyContactDamping(ref VerletNode node)
    {
        node.PrevPosition = Vector3.Lerp(
            node.PrevPosition, node.Position, 0.45f);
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

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);

    private readonly record struct DistanceConstraint(
        int A,
        int B,
        float RestLength,
        float Stiffness);

    private readonly record struct PoleConstraint(
        int A,
        int Joint,
        int C,
        Vector3 BindBendDirection,
        float BendLength,
        float BendSign);

    public static int GetNodeIndexForPart(HumanoidBodyPart part) => part switch
    {
        HumanoidBodyPart.Torso => 1,
        HumanoidBodyPart.Head => 2,
        HumanoidBodyPart.LeftArm => 3,
        HumanoidBodyPart.RightArm => 6,
        HumanoidBodyPart.LeftHand => 5,
        HumanoidBodyPart.RightHand => 8,
        HumanoidBodyPart.LeftLeg => 9,
        HumanoidBodyPart.RightLeg => 12,
        _ => -1
    };
}
