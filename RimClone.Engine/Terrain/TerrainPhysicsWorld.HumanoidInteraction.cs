using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainPhysicsWorld
{
    private TwoBodyConstraint _humanoidGrabConstraint;
    private uint _humanoidGrabAnchorBody;
    private uint _humanoidGrabTargetBody;
    private bool _hasHumanoidGrab;

    private static readonly Vector3[] GridSupportDirections =
    [
        Vector3.UnitY, -Vector3.UnitY,
        Vector3.UnitX, -Vector3.UnitX,
        Vector3.UnitZ, -Vector3.UnitZ
    ];

    internal bool TryFindHumanoidGridSupport(Vector3 position, out Vector3 up)
    {
        up = Vector3.UnitY;
        if (!IsFinite(position))
            return false;

        ReadOnlySpan<Vector3> directions = GridSupportDirections;
        float nearest = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < directions.Length; i++)
        {
            Vector3 direction = directions[i];
            RRayCast ray = new()
            {
                Origin = ToFloat3(position),
                Direction = ToFloat3(direction * 1.35f)
            };
            RayCastResult hit = default;
            if (!_physicsSystem.GetNarrowPhaseQuery().CastRay(
                    in ray, ref hit, bodyFilter: HumanoidCollisionBodyFilter))
                continue;
            if (!_gridBodies.Contains(hit.BodyID) && !_staticGridBodies.Contains(hit.BodyID))
                continue;

            float distance = hit.Fraction * 1.35f;
            if (distance >= nearest)
                continue;

            _bodyInterface.GetPositionAndRotation(
                hit.BodyID, out _, out floatQuat rawRotation);
            Quaternion bodyRotation = Quaternion.Normalize(new Quaternion(
                rawRotation.X, rawRotation.Y, rawRotation.Z, rawRotation.W));
            Span<Vector3> faceAxes = stackalloc Vector3[6]
            {
                Vector3.Transform(Vector3.UnitX, bodyRotation),
                -Vector3.Transform(Vector3.UnitX, bodyRotation),
                Vector3.Transform(Vector3.UnitY, bodyRotation),
                -Vector3.Transform(Vector3.UnitY, bodyRotation),
                Vector3.Transform(Vector3.UnitZ, bodyRotation),
                -Vector3.Transform(Vector3.UnitZ, bodyRotation)
            };
            Vector3 facing = -direction;
            float bestAlignment = float.NegativeInfinity;
            Vector3 faceNormal = Vector3.UnitY;
            for (int axis = 0; axis < faceAxes.Length; axis++)
            {
                float alignment = Vector3.Dot(faceAxes[axis], facing);
                if (alignment <= bestAlignment)
                    continue;
                bestAlignment = alignment;
                faceNormal = faceAxes[axis];
            }

            nearest = distance;
            up = faceNormal;
            found = true;
        }

        return found;
    }

    internal bool TryGrabHumanoidNearest(
        Vector3 handPosition,
        Vector3 targetPosition,
        float reach,
        out uint grabbedBody)
    {
        grabbedBody = uint.MaxValue;
        ReleaseHumanoidGrab();
        if (!IsFinite(handPosition) || !IsFinite(targetPosition))
            return false;

        Vector3 direction = targetPosition - handPosition;
        float distance = direction.Length();
        if (distance < 0.05f)
            return false;
        direction /= distance;
        distance = MathF.Min(distance, Math.Max(0.1f, reach));

        RRayCast ray = new()
        {
            Origin = ToFloat3(handPosition),
            Direction = ToFloat3(direction * distance)
        };
        RayCastResult hit = default;
        if (!_physicsSystem.GetNarrowPhaseQuery().CastRay(in ray, ref hit))
            return false;

        uint targetId = hit.BodyID;
        if (targetId == uint.MaxValue ||
            _bodyInterface.GetMotionType(targetId) != MotionType.Dynamic)
            return false;

        using var anchorShapeSettings = SphereShapeSettings.Create(0.055f);
        using Shape anchorShape = anchorShapeSettings.CreateShape();
        if (anchorShape.IsNull())
            return false;

        using var anchorSettings = BodyCreationSettings.Create(
            anchorShape,
            ToFloat3(handPosition),
            floatQuat.Identity,
            MotionType.Kinematic,
            DynamicObjectLayer);
        uint anchorId = _bodyInterface.CreateAndAddBody(anchorSettings, Activation.Activate);
        if (anchorId == uint.MaxValue)
            return false;

        TwoBodyConstraint constraint = default;
        bool added = false;
        try
        {
            BodyLockInterface lockInterface = _physicsSystem.GetBodyLockInterface();
            BodyLockWrite anchorLock;
            BodyLockWrite targetLock;
            if (anchorId < targetId)
            {
                anchorLock = BodyLockWrite.Create(lockInterface, anchorId);
                targetLock = BodyLockWrite.Create(lockInterface, targetId);
            }
            else
            {
                targetLock = BodyLockWrite.Create(lockInterface, targetId);
                anchorLock = BodyLockWrite.Create(lockInterface, anchorId);
            }

            using (anchorLock)
            using (targetLock)
            {
                if (!anchorLock.Succeeded() || !targetLock.Succeeded())
                    return false;

                Body anchorBody = anchorLock.GetBody();
                Body targetBody = targetLock.GetBody();
                using var settings = DistanceConstraintSettings.Create();
                settings.SetSpace(ConstraintSpace.WorldSpace);
                Vector3 hitPoint = handPosition + direction * (distance * hit.Fraction);
                settings.SetPoint1(ToFloat3(handPosition));
                settings.SetPoint2(ToFloat3(hitPoint));
                settings.SetMinDistance(-1f);
                settings.SetMaxDistance(-1f);
                constraint = settings.Create(anchorBody, targetBody);
                if (constraint.IsNull())
                    return false;
                _physicsSystem.AddConstraint(constraint);
                added = true;
            }

            _humanoidGrabConstraint = constraint;
            _humanoidGrabAnchorBody = anchorId;
            _humanoidGrabTargetBody = targetId;
            _hasHumanoidGrab = true;
            grabbedBody = targetId;
            return true;
        }
        finally
        {
            if (!_hasHumanoidGrab)
            {
                if (!constraint.IsNull())
                {
                    if (added)
                        _physicsSystem.RemoveConstraint(constraint);
                    constraint.Dispose();
                }
                if (_bodyInterface.IsAdded(anchorId))
                    _bodyInterface.RemoveBody(anchorId);
                _bodyInterface.DestroyBody(anchorId);
            }
        }
    }

    internal void UpdateHumanoidGrab(Vector3 handPosition, float deltaTime)
    {
        if (!_hasHumanoidGrab)
            return;
        if (!_bodyInterface.IsAdded(_humanoidGrabAnchorBody) ||
            !_bodyInterface.IsAdded(_humanoidGrabTargetBody))
        {
            ReleaseHumanoidGrab();
            return;
        }

        _bodyInterface.MoveKinematic(
            _humanoidGrabAnchorBody,
            ToFloat3(handPosition),
            floatQuat.Identity,
            Math.Clamp(deltaTime, 1f / 240f, 1f / 20f));
    }

    internal void ReleaseHumanoidGrab()
    {
        if (!_hasHumanoidGrab)
            return;

        _physicsSystem.RemoveConstraint(_humanoidGrabConstraint);
        _humanoidGrabConstraint.Dispose();
        if (_bodyInterface.IsAdded(_humanoidGrabAnchorBody))
            _bodyInterface.RemoveBody(_humanoidGrabAnchorBody);
        _bodyInterface.DestroyBody(_humanoidGrabAnchorBody);
        _hasHumanoidGrab = false;
        _humanoidGrabAnchorBody = 0;
        _humanoidGrabTargetBody = 0;
        _humanoidGrabConstraint = default;
    }

    internal bool HasHumanoidGrab => _hasHumanoidGrab;

    private static float3 ToFloat3(Vector3 value) =>
        new(value.X, value.Y, value.Z);
}
