using System.Numerics;
using Arch.Core;
using Brutal.JoltApi;
using Brutal.Numerics;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Characters;

internal struct HumanoidEntityTag
{
    public int Id;
    public HumanoidEntityTag(int id) => Id = id;
}

internal struct HumanoidRenderInstance
{
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Scale;
    public Vector4 Tint;
    public int BoneOffset;
    public uint OwnerId;
    public bool WardrobeEnabled;
}

internal sealed class HumanoidUnitSystem : IDisposable
{
    public const int MaximumUnits = 24;
    private const float CapsuleCenterOffset = 0.90f;
    private const float WalkSpeed = 1.7f;
    private const float PatrolRadius = 4f;

    private sealed class Unit
    {
        public int Id;
        public Entity Entity;
        public CharacterVirtual Character;
        public HumanoidPoseEvaluator Pose = null!;
        public Matrix4x4[] SkinMatrices = [];
        public SporeGaitSolver Gait = new();
        public SkeletonPose RagdollPose;
        public Ragdoll Ragdoll;
        public bool IsRagdoll;
        public Vector3 SpawnPosition;
        public Vector3 Position;
        public Vector3 LastPinnedPosition;
        public Vector3 PreviousVelocity;
        public float PatrolPhase;
        public float Speed;
        public float Yaw;
        public float ModelScale;
        public float CurrentStanceHeight = 1f;
        public float CurrentLean;
        public float CapsuleHeight = 1.8f;
        public float GroundY;
        public float BodyPitch;
        public float BodyPitchVelocity;
        public float BodyRoll;
        public float BodyRollVelocity;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly World _entities;
    private readonly Unit?[] _units = new Unit[MaximumUnits];
    private HumanoidRigAsset? _rig;
    private RagdollSettings _ragdollSettings;
    private Skeleton _ragdollSkeleton;
    private Vector3 _lookTarget;
    private bool _hasLookTarget;
    private int _count;
    private int _nextId;
    private bool _disposed;

    public int Count => _count;
    public bool IsReady => _rig is not null;
    public int JointCount => _rig?.JointCount ?? 0;
    public int RagdollCount { get; private set; }
    public float StanceHeight { get; private set; } = 1f;
    public float Lean { get; private set; }
    public bool WardrobeEnabled { get; set; }
    public string Status => _rig is null
        ? "loading rig"
        : $"{_count}/{MaximumUnits}" + (RagdollCount > 0 ? $" | ragdoll {RagdollCount}" : string.Empty);

    public HumanoidUnitSystem(TerrainPhysicsWorld physics, World entities)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        _entities = entities ?? throw new ArgumentNullException(nameof(entities));
    }

    public void SetRig(HumanoidRigAsset rig)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(rig);
        if (_rig is not null)
        {
            if (!ReferenceEquals(_rig, rig))
                throw new InvalidOperationException("Humanoid rig can only be assigned once.");
            return;
        }
        if (_count != 0)
            throw new InvalidOperationException("Assign the humanoid rig before spawning units.");

        _rig = rig;
        try
        {
            _ragdollSettings = _physics.CreateHumanoidRagdollSettings(rig, out _ragdollSkeleton);
            TerrainDiagnostics.Sim(
                $"[UNIT] RAGDOLL_SETTINGS_READY bones={SporeRagdollLayout.Bones.Length} " +
                $"constraints={SporeRagdollLayout.Bones.Length - 1}");
        }
        catch (Exception exception)
        {
            _ragdollSettings = default;
            _ragdollSkeleton = default;
            TerrainDiagnostics.Sim(
                $"[UNIT] RAGDOLL_SETTINGS_FAILED error={exception.GetBaseException().Message}");
        }
    }

    public bool Spawn(Vector3 surfacePosition)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rig is null)
        {
            TerrainDiagnostics.Sim("[UNIT] UNIT_SPAWN_REJECTED reason=rig-not-ready");
            return false;
        }
        if (_count >= MaximumUnits)
        {
            TerrainDiagnostics.Sim(
                $"[UNIT] UNIT_SPAWN_REJECTED reason=capacity count={_count} max={MaximumUnits}");
            return false;
        }
        if (!IsFinite(surfacePosition))
        {
            TerrainDiagnostics.Sim("[UNIT] UNIT_SPAWN_REJECTED reason=invalid-target");
            return false;
        }

        _physics.EnsureTerrainCollidersAt(surfacePosition, 16f, pinActorResident: true);
        float surfaceY = _physics.FindSurfaceHeightNear(surfacePosition);
        if (!float.IsFinite(surfaceY))
            surfaceY = surfacePosition.Y;

        Vector3 spawn = new(surfacePosition.X, surfaceY + CapsuleCenterOffset, surfacePosition.Z);
        CharacterVirtual character = _physics.CreateHumanoidCharacter(spawn);
        Entity entity = default;
        bool entityCreated = false;
        try
        {
            int id = ++_nextId;
            entity = _entities.Create(new HumanoidEntityTag(id));
            entityCreated = true;

            var unit = new Unit
            {
                Id = id,
                Entity = entity,
                Character = character,
                Pose = new HumanoidPoseEvaluator(_rig),
                SkinMatrices = new Matrix4x4[_rig.JointCount],
                SpawnPosition = spawn,
                Position = spawn,
                LastPinnedPosition = spawn,
                GroundY = surfaceY,
                PatrolPhase = id * 1.71f,
                CurrentStanceHeight = StanceHeight,
                CurrentLean = Lean,
                CapsuleHeight = 1.80f,
                ModelScale = 1.80f / _rig.SourceHeight
            };

            Vector3 root = GetModelRootWorld(unit);
            Vector3 hip = GetBoneWorld(unit, HumanoidBone.Hips, root);
            GetAxes(unit.Yaw, out Vector3 right, out Vector3 forward);
            unit.Gait.Reset(hip, unit.Yaw, right, forward, _physics);
            EvaluatePose(unit);
            _units[_count++] = unit;
            TerrainDiagnostics.Sim(
                $"[UNIT] UNIT_SPAWNED id={id} entity={entity} position={spawn} " +
                $"controller=CharacterVirtual joints={_rig.JointCount} animation=spore-bind-pose " +
                $"ragdoll={(!_ragdollSettings.IsNull())}");
            return true;
        }
        catch
        {
            character.Dispose();
            if (entityCreated)
                _entities.Destroy(entity);
            throw;
        }
    }

    public void Update(float deltaTime)
    {
        if (_disposed || _count == 0 || _rig is null)
            return;

        float dt = Math.Clamp(float.IsFinite(deltaTime) ? deltaTime : 0f, 0f, 0.05f);
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            if (unit.IsRagdoll)
            {
                unit.Ragdoll.GetPose(unit.RagdollPose);
                unit.Position = ToVector3(unit.RagdollPose.GetRootOffset());
                unit.Pose.EvaluateRagdoll(
                    unit.RagdollPose,
                    unit.ModelScale,
                    unit.SkinMatrices);
                continue;
            }

            Vector3 position = ToVector3(unit.Character.GetPosition());
            unit.Position = position;
            unit.CurrentStanceHeight = MoveTowards(
                unit.CurrentStanceHeight, StanceHeight, dt * 2.8f);
            float leanBlend = 1f - MathF.Exp(-dt * 12f);
            unit.CurrentLean += (Lean - unit.CurrentLean) * leanBlend;

            float requestedCapsuleHeight = TerrainPhysicsWorld.GetHumanoidCapsuleHeight(
                unit.CurrentStanceHeight);
            if (MathF.Abs(requestedCapsuleHeight - unit.CapsuleHeight) >= 0.008f &&
                _physics.SetHumanoidCharacterHeight(
                    ref unit.Character,
                    unit.CapsuleHeight,
                    requestedCapsuleHeight,
                    out float appliedCapsuleHeight))
            {
                unit.CapsuleHeight = appliedCapsuleHeight;
                position = ToVector3(unit.Character.GetPosition());
                unit.Position = position;
            }

            if (Vector3.DistanceSquared(position, unit.LastPinnedPosition) >= 64f)
            {
                _physics.EnsureTerrainCollidersAt(position, 16f, pinActorResident: true);
                unit.LastPinnedPosition = position;
            }

            unit.PatrolPhase += dt * 0.22f;
            Vector3 target = unit.SpawnPosition + new Vector3(
                MathF.Cos(unit.PatrolPhase) * PatrolRadius,
                0f,
                MathF.Sin(unit.PatrolPhase) * PatrolRadius);
            Vector3 desired = target - position;
            desired.Y = 0f;
            float distanceSquared = desired.LengthSquared();
            if (distanceSquared > 0.36f)
                desired = desired / MathF.Sqrt(distanceSquared) * WalkSpeed;
            else
                desired = Vector3.Zero;

            _physics.UpdateWorkerCharacter(ref unit.Character, desired, dt);
            position = ToVector3(unit.Character.GetPosition());
            unit.Position = position;
            unit.GroundY = position.Y - unit.CapsuleHeight * 0.5f;

            float3 rawVelocity = unit.Character.GetLinearVelocity();
            Vector3 velocity = ToVector3(rawVelocity);
            Vector2 horizontalVelocity = new(velocity.X, velocity.Z);
            unit.Speed = horizontalVelocity.Length();
            if (unit.Speed > 0.06f)
                unit.Yaw = MathF.Atan2(horizontalVelocity.X, horizontalVelocity.Y);

            UpdateBodySprings(unit, velocity, dt);
            GetAxes(unit.Yaw, out Vector3 right, out Vector3 forward);
            float pelvisOffset = GetPelvisOffset(unit);
            Vector3 hipWorld = GetBoneWorld(unit, HumanoidBone.Hips, GetModelRootWorld(unit)) +
                               Vector3.UnitY * pelvisOffset;
            unit.Gait.Update(
                hipWorld,
                velocity,
                unit.Yaw,
                unit.CurrentStanceHeight,
                dt,
                right,
                forward,
                _physics);

            EvaluatePose(unit, pelvisOffset);
        }
    }

    public void SetLookTarget(Vector3 worldPosition, bool enabled)
    {
        _hasLookTarget = enabled && IsFinite(worldPosition);
        if (_hasLookTarget)
            _lookTarget = worldPosition;
    }

    public void ApplyImpact(Vector3 impactPosition, Vector3 impactNormal, bool explosive)
    {
        if (_disposed || _rig is null || _ragdollSettings.IsNull())
        {
            if (_count > 0 && _ragdollSettings.IsNull())
                TerrainDiagnostics.Sim("[UNIT] RAGDOLL_IMPACT_IGNORED reason=settings-unavailable");
            return;
        }

        float radius = explosive ? 5.5f : 2.2f;
        float impulseStrength = explosive ? 170f : 72f;
        int converted = 0;

        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            if (unit.IsRagdoll)
                continue;

            Vector3 delta = unit.Position - impactPosition;
            float distanceSquared = delta.LengthSquared();
            if (distanceSquared > radius * radius)
                continue;

            float distance = MathF.Sqrt(MathF.Max(distanceSquared, 0f));
            Vector3 direction = distance > 1e-4f
                ? delta / distance
                : NormalizeOrUp(impactNormal);
            direction = NormalizeOrUp(direction + Vector3.UnitY * (explosive ? 0.36f : 0.18f));
            float falloff = 1f - Math.Clamp(distance / radius, 0f, 1f);
            Vector3 impulse = direction * (impulseStrength * MathF.Max(0.18f, falloff));

            SkeletonPose pose = SkeletonPose.Create();
            Ragdoll ragdoll = default;
            bool addedToPhysics = false;
            try
            {
                pose.SetSkeleton(_ragdollSkeleton);
                Vector3 modelRoot = GetModelRootWorld(unit);
                unit.Pose.WriteRagdollPose(pose, modelRoot, unit.ModelScale);
                ragdoll = _physics.CreateHumanoidRagdoll(_ragdollSettings, (ulong)unit.Id);
                ragdoll.SetPose(pose);
                ragdoll.AddToPhysicsSystem(Activation.Activate);
                addedToPhysics = true;
                ragdoll.AddImpulse(new float3(impulse.X, impulse.Y, impulse.Z));

                unit.Character.Dispose();
                unit.Character = default;
                unit.Ragdoll = ragdoll;
                unit.RagdollPose = pose;
                unit.IsRagdoll = true;
                unit.Ragdoll.GetPose(unit.RagdollPose);
                unit.Position = ToVector3(unit.RagdollPose.GetRootOffset());
                unit.Pose.EvaluateRagdoll(unit.RagdollPose, unit.ModelScale, unit.SkinMatrices);
                converted++;
                RagdollCount++;
                TerrainDiagnostics.Sim(
                    $"[UNIT] RAGDOLL_ENTER id={unit.Id} type={(explosive ? "explosion" : "impact")} " +
                    $"distance={distance:0.###} impulse={impulse}");
            }
            catch (Exception exception)
            {
                if (addedToPhysics && !ragdoll.IsNull())
                    ragdoll.RemoveFromPhysicsSystem();
                if (!ragdoll.IsNull())
                    ragdoll.Dispose();
                pose.Dispose();
                TerrainDiagnostics.Sim(
                    $"[UNIT] RAGDOLL_ENTER_FAILED id={unit.Id} error={exception.GetBaseException().Message}");
            }
        }

        TerrainDiagnostics.Sim(
            $"[UNIT] RAGDOLL_IMPACT type={(explosive ? "explosion" : "impact")} converted={converted}");
    }

    public void SetStanceHeight(float value) =>
        StanceHeight = Math.Clamp(float.IsFinite(value) ? value : 1f, 0f, 1f);

    public void AdjustStanceHeight(float delta) =>
        SetStanceHeight(StanceHeight + delta);

    public void SetLean(float value) =>
        Lean = Math.Clamp(float.IsFinite(value) ? value : 0f, -1f, 1f);

    public void AdjustLean(float delta) =>
        SetLean(Lean + delta);

    private float GetPelvisOffset(Unit unit)
    {
        Vector3 root = GetModelRootWorld(unit);
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
        Vector3 leftHip = root + Vector3.Transform(
            unit.Pose.GetBindPoseBonePosition(HumanoidBone.LeftUpLeg) * unit.ModelScale, yaw);
        Vector3 rightHip = root + Vector3.Transform(
            unit.Pose.GetBindPoseBonePosition(HumanoidBone.RightUpLeg) * unit.ModelScale, yaw);

        SporeFootPose left = unit.Gait.Left;
        SporeFootPose right = unit.Gait.Right;
        float leftLength = unit.Pose.GetLegLength(
            HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot) * unit.ModelScale;
        float rightLength = unit.Pose.GetLegLength(
            HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, HumanoidBone.RightFoot) * unit.ModelScale;

        float leftHorizontalSquared =
            Square(left.WorldPosition.X - leftHip.X) +
            Square(left.WorldPosition.Z - leftHip.Z);
        float rightHorizontalSquared =
            Square(right.WorldPosition.X - rightHip.X) +
            Square(right.WorldPosition.Z - rightHip.Z);
        float leftStandingY = left.WorldPosition.Y +
            MathF.Sqrt(MathF.Max(0f, leftLength * leftLength - leftHorizontalSquared));
        float rightStandingY = right.WorldPosition.Y +
            MathF.Sqrt(MathF.Max(0f, rightLength * rightLength - rightHorizontalSquared));

        float lowestFootY = MathF.Min(left.WorldPosition.Y, right.WorldPosition.Y);
        float standingHipY = MathF.Min(leftStandingY, rightStandingY);
        float crouchHeight = Math.Clamp((standingHipY - lowestFootY) * 0.66f, 0.38f, 0.68f);
        float targetHipY = unit.CurrentStanceHeight <= 0.35f
            ? Lerp(lowestFootY + 0.22f, lowestFootY + crouchHeight,
                SmoothStep(0f, 0.35f, unit.CurrentStanceHeight))
            : Lerp(lowestFootY + crouchHeight, standingHipY,
                SmoothStep(0.35f, 1f, unit.CurrentStanceHeight));

        Vector3 hips = GetBoneWorld(unit, HumanoidBone.Hips, root);
        return targetHipY - hips.Y;
    }

    private void UpdateBodySprings(Unit unit, Vector3 velocity, float deltaTime)
    {
        if (deltaTime <= 1e-5f)
            return;

        Vector3 acceleration = (velocity - unit.PreviousVelocity) / deltaTime;
        unit.PreviousVelocity = velocity;
        GetAxes(unit.Yaw, out Vector3 right, out Vector3 forward);

        float forwardAcceleration = Vector3.Dot(acceleration, forward);
        float lateralAcceleration = Vector3.Dot(acceleration, right);
        float targetPitch = Math.Clamp(-forwardAcceleration * 0.022f, -0.24f, 0.24f);
        float targetRoll = Math.Clamp(-lateralAcceleration * 0.022f, -0.20f, 0.20f);
        Spring(ref unit.BodyPitch, ref unit.BodyPitchVelocity, targetPitch, deltaTime, 14f);
        Spring(ref unit.BodyRoll, ref unit.BodyRollVelocity, targetRoll, deltaTime, 13f);
    }

    private void EvaluatePose(Unit unit, float? pelvisOffset = null)
    {
        if (_rig is null)
            return;

        unit.Pose.Evaluate(
            unit.CurrentStanceHeight,
            unit.CurrentLean,
            unit.ModelScale,
            unit.Yaw,
            GetModelRootWorld(unit),
            pelvisOffset ?? GetPelvisOffset(unit),
            unit.Gait.Left,
            unit.Gait.Right,
            unit.BodyPitch,
            unit.BodyRoll,
            unit.Gait.GaitPhase,
            _lookTarget,
            _hasLookTarget,
            unit.SkinMatrices);
    }

    private Vector3 GetModelRootWorld(Unit unit) =>
        new(
            unit.Position.X,
            unit.GroundY - _rig!.BindPoseMinY * unit.ModelScale,
            unit.Position.Z);

    private Vector3 GetBoneWorld(Unit unit, HumanoidBone bone, Vector3 modelRoot)
    {
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
        Vector3 local = unit.Pose.GetBindPoseBonePosition(bone) * unit.ModelScale;
        return modelRoot + Vector3.Transform(local, yaw);
    }

    private static void GetAxes(float yaw, out Vector3 right, out Vector3 forward)
    {
        float sin = MathF.Sin(yaw);
        float cos = MathF.Cos(yaw);
        right = new Vector3(cos, 0f, -sin);
        forward = new Vector3(sin, 0f, cos);
    }

    private static void Spring(
        ref float value,
        ref float velocity,
        float target,
        float deltaTime,
        float frequency)
    {
        const float dampingRatio = 0.88f;
        float acceleration = (target - value) * frequency * frequency -
                             2f * dampingRatio * frequency * velocity;
        velocity += acceleration * deltaTime;
        value += velocity * deltaTime;
    }

    private static float MoveTowards(float current, float target, float maxDelta)
    {
        float delta = target - current;
        return MathF.Abs(delta) <= maxDelta
            ? target
            : current + MathF.CopySign(maxDelta, delta);
    }

    private static float SmoothStep(float min, float max, float value)
    {
        float t = Math.Clamp((value - min) / MathF.Max(max - min, 1e-5f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float Square(float value) => value * value;

    public int CollectRenderData(
        Span<HumanoidRenderInstance> instances,
        Span<Matrix4x4> bonePalette)
    {
        if (_disposed || _rig is null || _count == 0)
            return 0;
        if (instances.Length < _count)
            throw new ArgumentException("Humanoid instance span is too small.", nameof(instances));

        int requiredBones = checked(_count * _rig.JointCount);
        if (bonePalette.Length < requiredBones)
            throw new ArgumentException("Humanoid bone palette span is too small.", nameof(bonePalette));

        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            int boneOffset = checked(i * _rig.JointCount);
            unit.SkinMatrices.CopyTo(bonePalette.Slice(boneOffset, _rig.JointCount));

            instances[i] = new HumanoidRenderInstance
            {
                Position = unit.IsRagdoll
                    ? ToVector3(unit.RagdollPose.GetRootOffset())
                    : GetModelRootWorld(unit),
                Rotation = unit.IsRagdoll
                    ? Quaternion.Identity
                    : Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw),
                Scale = new Vector3(unit.ModelScale),
                Tint = Vector4.One,
                BoneOffset = boneOffset,
                OwnerId = checked((uint)unit.Id),
                WardrobeEnabled = WardrobeEnabled
            };
        }

        return _count;
    }

    private static Vector3 ToVector3(float3 value) =>
        new(value.X, value.Y, value.Z);

    private static Vector3 NormalizeOrUp(Vector3 value) =>
        value.LengthSquared() > 1e-8f && IsFinite(value)
            ? Vector3.Normalize(value)
            : Vector3.UnitY;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        for (int i = _count - 1; i >= 0; i--)
        {
            Unit unit = _units[i]!;
            if (unit.IsRagdoll)
            {
                unit.Ragdoll.RemoveFromPhysicsSystem();
                unit.Ragdoll.Dispose();
                unit.RagdollPose.Dispose();
            }
            else if (!unit.Character.IsNull())
            {
                unit.Character.Dispose();
            }
            _entities.Destroy(unit.Entity);
            _units[i] = null;
        }

        _count = 0;
        RagdollCount = 0;
        if (!_ragdollSettings.IsNull())
            _ragdollSettings.Dispose();
        if (!_ragdollSkeleton.IsNull())
            _ragdollSkeleton.Dispose();
    }
}
