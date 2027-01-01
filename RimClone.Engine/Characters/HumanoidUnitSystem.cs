using System.Numerics;
using Arch.Core;
using Brutal.JoltApi;
using Brutal.Numerics;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Navigation;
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
    public uint VisibleBodyPartsMask;
    public uint CoveredBodyPartsMask;
    public uint ClothLayersMask;
}

internal sealed class HumanoidUnitSystem : IDisposable
{
    public const int MaximumUnits = 24;
    public const int MaximumRenderInstances =
        MaximumUnits * ((int)HumanoidBodyPart.Count + 1);
    private const float CapsuleCenterOffset = 0.90f;
    private const float WalkSpeed = 1.7f;
    private const float WalkClipReferenceSpeed = 1.7f;
    private const float RunClipReferenceSpeed = 3.4f;
    private const float IdleStopSpeed = 0.08f;
    private const float IdleBlendEndSpeed = 0.35f;
    private const float RunBlendStartSpeed = 1.10f;
    private const float RunBlendEndSpeed = 1.70f;
    private const float PatrolRadius = 4f;

    private sealed class Unit
    {
        public int Id;
        public Entity Entity;
        public CharacterVirtual Character;
        public bool CharacterActive = true;
        public bool IsRagdoll;
        public bool IsUnconscious;
        public bool HasRecoveryPose;
        public Ragdoll Ragdoll;
        public SkeletonPose RagdollPose;
        public SkeletonPose RecoveryPose;
        public float RagdollRecoveryRemaining;
        public HumanoidPoseEvaluator Pose = null!;
        public Matrix4x4[] SkinMatrices = [];
        public SporeGaitSolver Gait = new();
        public HumanoidHands Hands = new();
        public HumanoidBodyPartState[] BodyParts = new HumanoidBodyPartState[(int)HumanoidBodyPart.Count];
        public Matrix4x4 LeftHandSocketWorld;
        public Matrix4x4 RightHandSocketWorld;
        public WardrobeLoadout Loadout;
        public Vector3 SpawnPosition;
        public Vector3 Position;
        public Vector3 LastPinnedPosition;
        public Vector3 LastGroundedPosition;
        public bool HasGroundedPosition;
        public float UnsupportedTime;
        public float RagdollRestTime;
        public bool AutoRecoveryPending;
        public Vector3 PreviousVelocity;
        public float PatrolPhase;
        public float Speed;
        public float ActualSpeed;
        public float IdleClipTime;
        public float WalkClipTime;
        public float RunClipTime;
        public HumanoidAnimationBlend AnimationBlend = HumanoidAnimationBlend.Idle;
        public float Yaw;
        public Quaternion BodyRotation = Quaternion.Identity;
        public float ModelScale;
        public float MaxLegLength;
        public float PelvisLateralOffset;
        public float PelvisLateralVelocity;
        public float PelvisLandingOffset;
        public float PelvisLandingVelocity;
        public float CurrentStanceHeight = 1f;
        public float CurrentLean;
        public float CapsuleHeight = 1.8f;
        public float BodyPitch;
        public float BodyPitchVelocity;
        public float BodyRoll;
        public float BodyRollVelocity;
        public Vector3 CurrentUp = Vector3.UnitY;
        public bool MagBootsEngaged;
        public bool RagdollZeroGravity;
        public Vector3 EvaLinearVelocity;
        public Vector3 EvaAngularVelocity;
        public float EvaThrusterFlash;
        public Vector3 RagdollModelRootWorld;
        public bool HasRagdollModelRootWorld;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly World _entities;
    private readonly FootholdQuery _footholdQuery;
    private readonly Unit?[] _units = new Unit[MaximumUnits];
    private HumanoidRigAsset? _rig;
    private Vector3 _lookTarget;
    private bool _hasLookTarget;
    private Vector3 _interactionTarget;
    private bool _hasInteractionTarget;
    private WardrobePreset _gearPreset = WardrobePreset.None;
    private bool _zeroG;
    private bool _magBoots;
    private int _count;
    private int _nextId;
    private bool _disposed;

    public int Count => _count;
    public bool IsReady => _rig is not null;
    public int JointCount => _rig?.JointCount ?? 0;
    public float StanceHeight { get; private set; } = 1f;
    public float Lean { get; private set; }
    public bool ZeroG => _zeroG;
    public bool MagBoots => _magBoots;
    public bool IsRagdoll => _count > 0 && _units[0]!.IsRagdoll;
    public bool IsUnconscious => _count > 0 && _units[0]!.IsUnconscious;
    public bool IsGrabbed => _physics.HasHumanoidGrab;
    public bool WardrobeEnabled
    {
        get => _gearPreset != WardrobePreset.None;
        set => SetGearPreset(value ? WardrobePreset.Security : WardrobePreset.None);
    }
    public WardrobePreset GearPreset => _gearPreset;
    public ClothLayerMask ActiveClothLayers =>
        _count > 0 ? _units[0]!.Loadout.VisibleLayersMask : ClothLayerMask.None;
    public VisibleBodyPartsMask ActiveHideBodyPartsMask =>
        _count > 0 ? _units[0]!.Loadout.CoveredBodyPartsMask : VisibleBodyPartsMask.None;
    public float ArmorRating => _count > 0 ? _units[0]!.Loadout.ArmorRating : 0f;
    public bool IsAirtight => _count > 0 && _units[0]!.Loadout.IsAirtight;
    public HumanoidHandSide ActiveHand =>
        _count > 0 ? _units[0]!.Hands.ActiveHand : HumanoidHandSide.Right;
    public HumanoidHeldItem ActiveItem =>
        _count > 0 ? _units[0]!.Hands.ActiveItem : HumanoidHeldItem.None;
    public string Status => _rig is null ? "loading rig" : $"{_count}/{MaximumUnits}";

    public HumanoidUnitSystem(TerrainPhysicsWorld physics, World entities)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        _entities = entities ?? throw new ArgumentNullException(nameof(entities));
        _footholdQuery = new FootholdQuery(_physics);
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
                PatrolPhase = id * 1.71f,
                CurrentStanceHeight = StanceHeight,
                CurrentLean = Lean,
                Loadout = WardrobeSystem.GetLoadout(_gearPreset),
                CapsuleHeight = 1.80f,
                ModelScale = 1.0f
            };

            HumanoidBodyParts.Initialize(unit.BodyParts);
            unit.BodyRotation = Quaternion.Identity;
            Vector3 root = GetModelRootWorld(unit);
            Vector3 hip = GetBoneWorld(unit, HumanoidBone.Hips, root);
            Vector3 leftThigh = GetBoneWorld(unit, HumanoidBone.LeftUpLeg, root);
            Vector3 rightThigh = GetBoneWorld(unit, HumanoidBone.RightUpLeg, root);
            GetAxes(unit.BodyRotation, out Vector3 right, out Vector3 forward);
            unit.MaxLegLength = CalculateMaxLegLength(unit.Pose);
            unit.LastGroundedPosition = spawn;
            unit.HasGroundedPosition = true;
            unit.Gait.Reset(
                unit.Position, hip, leftThigh, rightThigh,
                right, forward, _footholdQuery, unit.MaxLegLength);
            EvaluatePose(unit);
            _units[_count++] = unit;
            TerrainDiagnostics.Sim(
                $"[UNIT] UNIT_SPAWNED id={id} entity={entity} position={spawn} " +
                $"controller=CharacterVirtual joints={_rig.JointCount} animation=spore-bind-pose");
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
                if (unit.RagdollZeroGravity != _zeroG)
                {
                    _physics.SetHumanoidRagdollGravity(unit.Ragdoll, zeroGravity: _zeroG);
                    unit.RagdollZeroGravity = _zeroG;
                }
                UpdateRagdollUnit(unit, dt);
                if (unit.IsRagdoll)
                    _physics.UpdateHumanoidGrab(GetActiveHandPosition(unit), dt);
                continue;
            }
            if (!unit.CharacterActive)
                continue;

            Vector3 position = ToVector3(unit.Character.GetPosition());
            unit.Position = position;
            float targetStance = _zeroG && !unit.MagBootsEngaged ? 0.25f : StanceHeight;
            unit.CurrentStanceHeight = MoveTowards(
                unit.CurrentStanceHeight, targetStance, dt * 2.8f);
            float leanBlend = 1f - MathF.Exp(-dt * 12f);
            unit.CurrentLean += (Lean - unit.CurrentLean) * leanBlend;
            unit.EvaThrusterFlash = MoveTowards(unit.EvaThrusterFlash, 0f, dt * 3.2f);

            float requestedCapsuleHeight = TerrainPhysicsWorld.GetHumanoidCapsuleHeight(
                unit.CurrentStanceHeight);
            if (MathF.Abs(requestedCapsuleHeight - unit.CapsuleHeight) >= 0.008f &&
                _physics.SetHumanoidCharacterHeight(
                    ref unit.Character,
                    unit.CapsuleHeight,
                    requestedCapsuleHeight,
                    out float appliedCapsuleHeight,
                    unit.CurrentUp))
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

            // Measure after capsule resizing so only physical movement remains.
            Vector3 animationStartPosition = ToVector3(unit.Character.GetPosition());

            unit.PatrolPhase += dt * 0.22f;
            Vector3 supportUp = Vector3.UnitY;
            bool magSupport = _zeroG && _magBoots &&
                              _physics.TryFindHumanoidGridSupport(position, out supportUp);
            bool wasMagBootsEngaged = unit.MagBootsEngaged;
            unit.MagBootsEngaged = magSupport;

            Vector3 desired;
            if (magSupport)
            {
                unit.CurrentUp = Vector3.Normalize(supportUp);
                unit.BodyRotation = BuildBodyRotation(unit);
                if (!wasMagBootsEngaged)
                {
                    unit.SpawnPosition = position;
                    unit.PatrolPhase = 0f;
                }

                GetAxes(unit.BodyRotation, out Vector3 patrolRight, out Vector3 patrolForward);
                Vector3 patrolOffset =
                    patrolRight * (MathF.Cos(unit.PatrolPhase) * PatrolRadius) +
                    patrolForward * (MathF.Sin(unit.PatrolPhase) * PatrolRadius);
                desired = unit.SpawnPosition + patrolOffset - position;
                Vector3 tangent = ProjectOnPlane(desired, supportUp);
                float distanceSquared = tangent.LengthSquared();
                if (distanceSquared > 0.36f)
                    tangent = tangent / MathF.Sqrt(distanceSquared) * WalkSpeed;
                else
                    tangent = Vector3.Zero;
                tangent *= unit.Gait.MovementScale;
                _physics.UpdateMagBootCharacter(ref unit.Character, tangent, supportUp, dt);
            }
            else if (_zeroG)
            {
                Vector3 target = unit.SpawnPosition + new Vector3(
                    MathF.Cos(unit.PatrolPhase) * PatrolRadius,
                    0f,
                    MathF.Sin(unit.PatrolPhase) * PatrolRadius);
                desired = target - position;
                unit.EvaAngularVelocity *= MathF.Exp(-0.65f * dt);
                Vector3 rotationStep = unit.EvaAngularVelocity * dt;
                Quaternion localRotationStep = Quaternion.CreateFromYawPitchRoll(
                    rotationStep.Y, rotationStep.X, rotationStep.Z);
                unit.BodyRotation = Quaternion.Normalize(unit.BodyRotation * localRotationStep);
                unit.CurrentUp = Vector3.Transform(Vector3.UnitY, unit.BodyRotation);
                Vector3 worldForward = Vector3.Transform(Vector3.UnitZ, unit.BodyRotation);
                unit.Yaw = MathF.Atan2(worldForward.X, worldForward.Z);
                unit.BodyPitch = Math.Clamp(
                    unit.BodyPitch + rotationStep.X, -1.35f, 1.35f);
                unit.BodyRoll = Math.Clamp(
                    unit.BodyRoll + rotationStep.Z, -1.35f, 1.35f);
                _physics.UpdateZeroGravityCharacter(
                    ref unit.Character, unit.EvaLinearVelocity, unit.CurrentUp, dt);
                unit.EvaLinearVelocity *= MathF.Exp(-0.04f * dt);
            }
            else
            {
                Vector3 target = unit.SpawnPosition + new Vector3(
                    MathF.Cos(unit.PatrolPhase) * PatrolRadius,
                    0f,
                    MathF.Sin(unit.PatrolPhase) * PatrolRadius);
                desired = target - position;
                unit.CurrentUp = Vector3.UnitY;
                unit.BodyRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
                desired.Y = 0f;
                float distanceSquared = desired.LengthSquared();
                if (distanceSquared > 0.36f)
                    desired = desired / MathF.Sqrt(distanceSquared) * WalkSpeed;
                else
                    desired = Vector3.Zero;
                desired *= unit.Gait.MovementScale;
                _physics.UpdateWorkerCharacter(ref unit.Character, desired, dt);
            }

            position = ToVector3(unit.Character.GetPosition());
            unit.Position = position;
            float3 rawVelocity = unit.Character.GetLinearVelocity();
            Vector3 velocity = ToVector3(rawVelocity);
            unit.Speed = velocity.Length();
            Vector3 planarDisplacement = ProjectOnPlane(
                position - animationStartPosition, unit.CurrentUp);
            float actualSpeed = (!_zeroG || magSupport) && dt > 1e-5f
                ? planarDisplacement.Length() / dt
                : 0f;
            unit.ActualSpeed = actualSpeed;
            UpdateLocomotionAnimation(unit, actualSpeed, dt);
            if ((!_zeroG || magSupport) && unit.Speed > 0.06f)
            {
                Vector3 planar = ProjectOnPlane(velocity, unit.CurrentUp);
                float planarLengthSquared = planar.LengthSquared();
                if (planarLengthSquared > 1e-5f)
                {
                    if (magSupport)
                    {
                        Quaternion alignUp = FromTo(Vector3.UnitY, unit.CurrentUp);
                        Vector3 localDirection = Vector3.Transform(
                            planar, Quaternion.Inverse(alignUp));
                        unit.Yaw = MathF.Atan2(localDirection.X, localDirection.Z);
                        unit.BodyRotation = BuildBodyRotation(unit);
                    }
                    else if (!_zeroG)
                    {
                        unit.Yaw = MathF.Atan2(planar.X, planar.Z);
                        unit.BodyRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
                    }
                }
            }

            if (!_zeroG || magSupport)
                UpdateBodySprings(unit, velocity, dt);

            GetAxes(unit.BodyRotation, out Vector3 right, out Vector3 forward);
            if (!_zeroG || magSupport)
            {
                float pelvisDrop = GetPelvisDrop(unit);
                Vector3 modelRoot = GetModelRootWorld(unit);
                Vector3 pelvisOffset =
                    unit.CurrentUp * (pelvisDrop + unit.PelvisLandingOffset) +
                    right * unit.PelvisLateralOffset;
                Vector3 hipWorld = GetBoneWorld(
                    unit, HumanoidBone.Hips, modelRoot) + pelvisOffset;
                Vector3 leftHipWorld = GetBoneWorld(
                    unit, HumanoidBone.LeftUpLeg, modelRoot) + pelvisOffset;
                Vector3 rightHipWorld = GetBoneWorld(
                    unit, HumanoidBone.RightUpLeg, modelRoot) + pelvisOffset;
                unit.Gait.Update(
                    position,
                    hipWorld,
                    dt,
                    right,
                    forward,
                    _footholdQuery,
                    leftHipWorld,
                    rightHipWorld,
                    unit.MaxLegLength,
                    unit.CurrentUp);

                UpdatePelvisWeightShift(unit, dt);
                float minimumPelvisDrop =
                    unit.CurrentStanceHeight >= 0.85f && IsGentleSupport(unit)
                        ? -0.08f
                        : -0.45f;
                pelvisDrop = Math.Clamp(
                    pelvisDrop + unit.PelvisLandingOffset,
                    minimumPelvisDrop,
                    0f);
                EvaluatePose(unit, pelvisDrop);

                bool hasFootSupport = unit.Gait.HasSupport;
                bool characterSupported = unit.Character.IsSupported();
                float nextUnsupportedTime = characterSupported
                    ? 0f
                    : unit.UnsupportedTime + dt;
                bool freeFall =
                    !_zeroG &&
                    !magSupport &&
                    !characterSupported &&
                    nextUnsupportedTime >= 0.40f &&
                    velocity.Y < -6.0f;

                if (freeFall)
                {
                    TerrainDiagnostics.Sim(
                        "[UNIT] RAGDOLL_TRIGGER unit=" + unit.Id +
                        " reason=unsupported-free-fall" +
                        " unsupported=" + nextUnsupportedTime.ToString("0.###") +
                        " velocityY=" + velocity.Y.ToString("0.###"));
                    EnableRagdoll(unit, "unsupported-free-fall", Vector3.Zero);
                    if (unit.IsRagdoll)
                        continue;
                }

                if (hasFootSupport)
                {
                    unit.LastGroundedPosition = position;
                    unit.HasGroundedPosition = true;
                }
                unit.UnsupportedTime = nextUnsupportedTime;
            }
            else
            {
                // In free flight, skip terrain-constrained foot solving.
                EvaluatePose(unit, 0f, solveFootIk: false);
            }

            _physics.UpdateHumanoidGrab(GetActiveHandPosition(unit), dt);
        }
    }

    private void UpdateRagdollUnit(Unit unit, float deltaTime)
    {
        if (unit.Ragdoll.IsNull() || _rig is null)
            return;

        if (unit.AutoRecoveryPending && !unit.HasRecoveryPose)
        {
            unit.AutoRecoveryPending = false;
            BeginRagdollRecovery(unit);
        }

        if (unit.RagdollRecoveryRemaining > 0f && unit.HasRecoveryPose)
        {
            unit.Ragdoll.DriveToPoseUsingKinematics(
                unit.RecoveryPose,
                Math.Clamp(deltaTime, 1f / 240f, 1f / 20f));
            unit.RagdollRecoveryRemaining = Math.Max(
                0f, unit.RagdollRecoveryRemaining - deltaTime);
        }

        unit.Ragdoll.GetPose(unit.RagdollPose);
        unit.Ragdoll.GetRootTransform(
            out float3 rawRootPosition,
            out floatQuat rawRootRotation);
        Quaternion rootRotation = new(
            rawRootRotation.X,
            rawRootRotation.Y,
            rawRootRotation.Z,
            rawRootRotation.W);
        unit.BodyRotation = rootRotation;
        unit.CurrentUp = Vector3.Transform(Vector3.UnitY, rootRotation);
        Vector3 rootForward = Vector3.Transform(Vector3.UnitZ, rootRotation);
        unit.Yaw = MathF.Atan2(rootForward.X, rootForward.Z);

        Vector3 hipWorld = new(rawRootPosition.X, rawRootPosition.Y, rawRootPosition.Z);
        Vector3 modelRoot = hipWorld - Vector3.Transform(
            unit.Pose.GetBindPoseBonePosition(HumanoidBone.Hips) * unit.ModelScale,
            rootRotation);
        unit.RagdollModelRootWorld = modelRoot;
        unit.HasRagdollModelRootWorld = true;
        unit.Position = modelRoot + Vector3.Transform(
            new Vector3(0f, _rig.BindPoseMinY * unit.ModelScale +
                unit.CapsuleHeight * 0.5f, 0f),
            rootRotation);
        unit.BodyRotation = rootRotation;
        unit.CurrentUp = Vector3.Transform(Vector3.UnitY, rootRotation);
        unit.Pose.ApplyRagdollPose(
            unit.RagdollPose,
            unit.ModelScale,
            unit.BodyRotation,
            unit.SkinMatrices);
        unit.LeftHandSocketWorld = unit.Pose.GetBoneWorldMatrix(
            HumanoidBone.LeftHand, GetModelRootWorld(unit), unit.ModelScale, unit.BodyRotation);
        unit.RightHandSocketWorld = unit.Pose.GetBoneWorldMatrix(
            HumanoidBone.RightHand, GetModelRootWorld(unit), unit.ModelScale, unit.BodyRotation);

        if (!unit.HasRecoveryPose && !unit.RagdollZeroGravity)
        {
            bool stopped = _physics.IsHumanoidRagdollAtRest(
                unit.Ragdoll, maximumLinearSpeed: 0.18f, maximumAngularSpeed: 0.30f);
            bool supported = _footholdQuery.FindBestFoothold(
                unit.Position - Vector3.UnitY * 0.25f,
                Vector3.UnitY,
                out _);

            if (stopped && supported)
            {
                unit.RagdollRestTime += deltaTime;
                if (unit.RagdollRestTime >= 2.5f && !unit.AutoRecoveryPending)
                {
                    unit.AutoRecoveryPending = true;
                    TerrainDiagnostics.Sim(
                        "[UNIT] RAGDOLL_AUTO_RECOVERY unit=" + unit.Id +
                        " rest=" + unit.RagdollRestTime.ToString("0.00") +
                        " delay=2.5s");
                }
            }
            else
            {
                unit.RagdollRestTime = 0f;
            }
        }

        if (unit.RagdollRecoveryRemaining <= 0f && unit.HasRecoveryPose)
            FinishRagdollRecovery(unit);
    }

    private void FinishRagdollRecovery(Unit unit)
    {
        unit.Ragdoll.GetRootTransform(
            out float3 rawRootPosition,
            out floatQuat rawRootRotation);
        Quaternion ragdollRotation = new(
            rawRootRotation.X,
            rawRootRotation.Y,
            rawRootRotation.Z,
            rawRootRotation.W);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, ragdollRotation);
        unit.Yaw = MathF.Atan2(forward.X, forward.Z);

        Vector3 modelRoot = unit.HasRagdollModelRootWorld
            ? unit.RagdollModelRootWorld
            : ToVector3(rawRootPosition);
        unit.CapsuleHeight = 1.80f;
        unit.BodyRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
        unit.CurrentUp = Vector3.UnitY;
        unit.CurrentStanceHeight = 1f;
        unit.CurrentLean = 0f;

        Vector3 capsulePosition = modelRoot + Vector3.UnitY *
            (_rig!.BindPoseMinY * unit.ModelScale + unit.CapsuleHeight * 0.5f);
        if (_footholdQuery.FindBestFoothold(
                capsulePosition - Vector3.UnitY * 0.25f,
                Vector3.UnitY,
                out FootholdContact support))
        {
            capsulePosition.X = support.Position.X;
            capsulePosition.Y = support.Position.Y + unit.CapsuleHeight * 0.5f;
            capsulePosition.Z = support.Position.Z;
        }

        _physics.EnsureTerrainCollidersAt(capsulePosition, 8f, pinActorResident: true);
        _physics.ReleaseHumanoidGrab();
        _physics.RemoveHumanoidRagdoll(unit.Ragdoll);
        unit.Ragdoll = default;
        unit.RagdollPose.Dispose();
        unit.RagdollPose = default;
        if (unit.HasRecoveryPose)
        {
            unit.RecoveryPose.Dispose();
            unit.RecoveryPose = default;
            unit.HasRecoveryPose = false;
        }

        unit.Character = _physics.CreateHumanoidCharacter(capsulePosition);
        unit.CharacterActive = true;
        unit.IsRagdoll = false;
        unit.IsUnconscious = false;
        unit.HasRagdollModelRootWorld = false;
        unit.RagdollRecoveryRemaining = 0f;
        unit.Position = capsulePosition;
        unit.SpawnPosition = capsulePosition;
        unit.LastPinnedPosition = capsulePosition;
        unit.EvaLinearVelocity = Vector3.Zero;
        unit.EvaAngularVelocity = Vector3.Zero;
        unit.MagBootsEngaged = false;
        unit.RagdollZeroGravity = false;
        unit.AutoRecoveryPending = false;
        unit.RagdollRestTime = 0f;
        unit.UnsupportedTime = 0f;
        unit.ActualSpeed = 0f;
        unit.AnimationBlend = HumanoidAnimationBlend.Idle;
        unit.LastGroundedPosition = capsulePosition;
        unit.HasGroundedPosition = true;
        GetAxes(unit.BodyRotation, out Vector3 right, out Vector3 gaitForward);
        Vector3 recoveredModelRoot = GetModelRootWorld(unit);
        unit.Gait.Reset(
            capsulePosition,
            GetBoneWorld(unit, HumanoidBone.Hips, recoveredModelRoot),
            GetBoneWorld(unit, HumanoidBone.LeftUpLeg, recoveredModelRoot),
            GetBoneWorld(unit, HumanoidBone.RightUpLeg, recoveredModelRoot),
            right,
            gaitForward,
            _footholdQuery,
            unit.MaxLegLength);
        EvaluatePose(unit);
        TerrainDiagnostics.Sim($"[UNIT] RAGDOLL_STATE changed=false unit={unit.Id} reason=recovered");
    }

    public void SetZeroG(bool enabled)
    {
        if (_zeroG == enabled) return;
        _zeroG = enabled;
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            unit.EvaLinearVelocity = Vector3.Zero;
            unit.EvaAngularVelocity = Vector3.Zero;
            if (unit.IsRagdoll)
            {
                _physics.SetHumanoidRagdollGravity(unit.Ragdoll, _zeroG);
                unit.RagdollZeroGravity = _zeroG;
            }
            else if (unit.CharacterActive)
                unit.Character.SetUp(new float3(0f, 1f, 0f));
        }
        TerrainDiagnostics.Sim($"[UNIT] ZERO_G enabled={_zeroG} magBoots={_magBoots}");
    }

    public void SetMagBoots(bool enabled)
    {
        if (_magBoots == enabled) return;
        _magBoots = enabled;
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            if (unit.CharacterActive)
                unit.Character.SetUp(new float3(0f, 1f, 0f));
        }
        TerrainDiagnostics.Sim($"[UNIT] MAG_BOOTS enabled={_magBoots} zeroG={_zeroG}");
    }

    public void ApplyEvaThrust(Vector3 linearImpulse, Vector3 angularImpulse)
    {
        if (!_zeroG || _count == 0) return;
        Unit unit = _units[0]!;
        unit.EvaLinearVelocity += linearImpulse;
        unit.EvaAngularVelocity += angularImpulse;
        unit.EvaThrusterFlash = 1f;
        TerrainDiagnostics.Sim(
            $"[UNIT] EVA_THRUST unit={unit.Id} linear={linearImpulse} angular={angularImpulse}");
    }

    public void ToggleRagdoll()
    {
        if (_count == 0 || _rig is null) return;
        Unit unit = _units[0]!;
        if (unit.IsRagdoll)
            BeginRagdollRecovery(unit);
        else
            EnableRagdoll(unit, "sandbox-toggle", new Vector3(0f, 1.5f, 0f));
    }

    public bool ApplyImpact(Vector3 worldPosition, bool explosive)
    {
        if (_count == 0 || _rig is null || !IsFinite(worldPosition)) return false;

        Unit? nearest = null;
        float nearestDistance = float.PositiveInfinity;
        for (int i = 0; i < _count; i++)
        {
            Unit candidate = _units[i]!;
            float distance = Vector3.DistanceSquared(candidate.Position, worldPosition);
            if (distance < nearestDistance) { nearestDistance = distance; nearest = candidate; }
        }
        if (nearest is null || nearestDistance > (explosive ? 25f : 9f)) return false;
        if (!nearest.IsRagdoll)
            EnableRagdoll(
                nearest,
                explosive ? "sandbox-explosion" : "sandbox-weapon-hit",
                ImpactImpulse(nearest, worldPosition, explosive));

        HumanoidBodyPart part = FindClosestBodyPart(nearest, worldPosition, out Vector3 partPosition);
        HumanoidBodyPartState state = nearest.BodyParts[(int)part];
        if (state.Status == HumanoidBodyPartStatus.Severed) return false;

        float damage = explosive ? 125f : 110f;
        state.Hp = Math.Max(0f, state.Hp - damage);
        state.DamageType = explosive ? HumanoidDamageType.Bruise : HumanoidDamageType.Cut;
        nearest.BodyParts[(int)part] = state;

        if (state.Hp <= 0f || damage >= state.MaxHp * 0.75f)
        {
            SeverBodyPart(nearest, part, partPosition, explosive);
            return true;
        }

        bool critical = (part is HumanoidBodyPart.Head or HumanoidBodyPart.Torso) &&
                        state.Hp <= state.MaxHp * 0.25f;
        if (critical)
        {
            nearest.IsUnconscious = true;
            EnableRagdoll(nearest, "critical-trauma", ImpactImpulse(nearest, partPosition, explosive));
        }
        return true;
    }

    public bool SeverNearestBodyPart()
    {
        if (_count == 0 || _rig is null || !_hasInteractionTarget) return false;
        Unit unit = _units[0]!;
        HumanoidBodyPart part = FindClosestBodyPart(unit, _interactionTarget, out Vector3 position);
        return SeverBodyPart(unit, part, position, explosive: false);
    }

    public void ToggleGrabNearest()
    {
        if (_count == 0) return;
        Unit unit = _units[0]!;
        if (_physics.HasHumanoidGrab)
        {
            _physics.ReleaseHumanoidGrab();
            TerrainDiagnostics.Sim($"[UNIT] HAND_INTERACT unit={unit.Id} action=release");
            return;
        }

        if (!_hasInteractionTarget)
        {
            TerrainDiagnostics.Sim($"[UNIT] HAND_INTERACT unit={unit.Id} action=grab rejected=no-target");
            return;
        }

        Vector3 handPosition = GetActiveHandPosition(unit);
        if (_physics.TryGrabHumanoidNearest(handPosition, _interactionTarget, 2.2f, out uint bodyId))
            TerrainDiagnostics.Sim(
                $"[UNIT] HAND_INTERACT unit={unit.Id} action=grab body={bodyId} hand={unit.Hands.ActiveHand}");
        else
            TerrainDiagnostics.Sim(
                $"[UNIT] HAND_INTERACT unit={unit.Id} action=grab rejected=no-dynamic-body");
    }

    private bool EnableRagdoll(Unit unit, string reason, Vector3 impulse)
    {
        if (unit.IsRagdoll || _rig is null || !unit.CharacterActive)
            return unit.IsRagdoll;

        float3 rawVelocity = unit.Character.GetLinearVelocity();
        Vector3 initialVelocity = ToVector3(rawVelocity);
        float initialSpeedSquared = initialVelocity.LengthSquared();
        if (initialSpeedSquared > 12f * 12f)
            initialVelocity *= 12f / MathF.Sqrt(initialSpeedSquared);
        EvaluatePose(unit);
        SkeletonPose pose = _physics.CreateHumanoidSkeletonPose(_rig, unit.ModelScale);
        Ragdoll ragdoll = default;
        try
        {
            unit.Pose.WriteRagdollPose(pose, unit.ModelScale, unit.BodyRotation, GetModelRootWorld(unit));
            ragdoll = _physics.CreateHumanoidRagdoll(
                pose, checked((uint)(unit.Id + 1)), checked((ulong)unit.Id));
            ragdoll.SetLinearVelocity(ToFloat3(initialVelocity));
            if (impulse.LengthSquared() > 1e-6f)
                ragdoll.AddImpulse(ToFloat3(impulse));
            _physics.SetHumanoidRagdollGravity(ragdoll, _zeroG);

            unit.Character.Dispose();
            unit.Character = default;
            unit.CharacterActive = false;
            unit.RagdollPose = pose;
            unit.Ragdoll = ragdoll;
            unit.IsRagdoll = true;
            unit.RagdollZeroGravity = _zeroG;
            unit.HasRecoveryPose = false;
            unit.RagdollRecoveryRemaining = 0f;
            unit.RagdollRestTime = 0f;
            unit.UnsupportedTime = 0f;
            unit.AutoRecoveryPending = false;
            TerrainDiagnostics.Sim(
                $"[UNIT] RAGDOLL_STATE changed=true unit={unit.Id} reason={reason} bodies={ragdoll.GetBodyCount()}");
            return true;
        }
        catch
        {
            if (!ragdoll.IsNull()) _physics.RemoveHumanoidRagdoll(ragdoll);
            pose.Dispose();
            throw;
        }
    }

    private void BeginRagdollRecovery(Unit unit)
    {
        if (!unit.IsRagdoll || _rig is null || unit.HasRecoveryPose) return;

        unit.RagdollRestTime = 0f;
        unit.AutoRecoveryPending = false;
        unit.CurrentStanceHeight = 1f;
        unit.CurrentLean = 0f;
        unit.BodyPitch = 0f;
        unit.BodyRoll = 0f;
        unit.CurrentUp = Vector3.UnitY;
        unit.BodyRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
        EvaluatePose(unit);
        SkeletonPose targetPose = _physics.CreateHumanoidSkeletonPose(_rig, unit.ModelScale);
        try
        {
            unit.Pose.WriteRagdollPose(targetPose, unit.ModelScale, unit.BodyRotation, GetModelRootWorld(unit));
            unit.RecoveryPose = targetPose;
            unit.HasRecoveryPose = true;
            unit.RagdollRecoveryRemaining = 0.55f;
            TerrainDiagnostics.Sim(
                $"[UNIT] RAGDOLL_STATE changed=recovering unit={unit.Id} transition=0.55s");
        }
        catch
        {
            targetPose.Dispose();
            throw;
        }
    }

    private bool SeverBodyPart(Unit unit, HumanoidBodyPart part, Vector3 partPosition, bool explosive)
    {
        HumanoidBodyPartState state = unit.BodyParts[(int)part];
        if (state.Status == HumanoidBodyPartStatus.Severed) return false;

        state.Hp = 0f;
        state.Status = HumanoidBodyPartStatus.Severed;
        state.DamageType = explosive ? HumanoidDamageType.Bruise : HumanoidDamageType.Cut;
        unit.BodyParts[(int)part] = state;

        if (part is HumanoidBodyPart.Head or HumanoidBodyPart.Torso)
            unit.IsUnconscious = true;

        bool needsRagdoll = HumanoidRagdollDefinition.GetJointForPart(part) >= 0;
        if (needsRagdoll && !unit.IsRagdoll)
            EnableRagdoll(unit, $"body-part-severed:{part}", ImpactImpulse(unit, partPosition, explosive));

        bool detached = unit.IsRagdoll && _physics.SeverHumanoidRagdollPart(unit.Ragdoll, part);
        if (!detached)
        {
            (float radius, float halfHeight) = GetFragmentDimensions(part);
            _physics.SpawnHumanoidLimbFragment(
                partPosition, ImpactImpulse(unit, partPosition, explosive), radius, halfHeight);
        }

        if (part is HumanoidBodyPart.LeftLeg or HumanoidBodyPart.RightLeg)
        {
            SetStanceHeight(0f);
            unit.CurrentStanceHeight = 0f;
            if (!unit.IsRagdoll)
                EnableRagdoll(unit, $"lost-leg:{part}", ImpactImpulse(unit, partPosition, explosive));
        }
        else if (part is HumanoidBodyPart.Head or HumanoidBodyPart.Torso)
        {
            if (!unit.IsRagdoll)
                EnableRagdoll(unit, $"critical-part:{part}", ImpactImpulse(unit, partPosition, explosive));
        }

        TerrainDiagnostics.Sim(
            $"[UNIT] BODY_PART_SEVERED unit={unit.Id} part={part} hp=0 damage={state.DamageType} ragdoll={unit.IsRagdoll} unconscious={unit.IsUnconscious}");
        return true;
    }

    private HumanoidBodyPart FindClosestBodyPart(Unit unit, Vector3 target, out Vector3 partPosition)
    {
        ReadOnlySpan<HumanoidBone> bones =
        [
            HumanoidBone.Head, HumanoidBone.Hips,
            HumanoidBone.LeftArm, HumanoidBone.RightArm,
            HumanoidBone.LeftHand, HumanoidBone.RightHand,
            HumanoidBone.LeftUpLeg, HumanoidBone.RightUpLeg
        ];
        ReadOnlySpan<HumanoidBodyPart> parts =
        [
            HumanoidBodyPart.Head, HumanoidBodyPart.Torso,
            HumanoidBodyPart.LeftArm, HumanoidBodyPart.RightArm,
            HumanoidBodyPart.LeftHand, HumanoidBodyPart.RightHand,
            HumanoidBodyPart.LeftLeg, HumanoidBodyPart.RightLeg
        ];

        Vector3 modelRoot = GetModelRootWorld(unit);
        HumanoidBodyPart bestPart = HumanoidBodyPart.Torso;
        partPosition = unit.Position;
        float bestDistance = float.PositiveInfinity;
        for (int i = 0; i < bones.Length; i++)
        {
            Vector3 bonePosition = unit.Pose.GetBoneWorldPosition(
                bones[i], modelRoot, unit.ModelScale, unit.BodyRotation);
            float distance = Vector3.DistanceSquared(bonePosition, target);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestPart = parts[i];
                partPosition = bonePosition;
            }
        }
        return bestPart;
    }

    private static Vector3 ImpactImpulse(Unit unit, Vector3 partPosition, bool explosive)
    {
        Vector3 away = partPosition - unit.Position;
        away = away.LengthSquared() < 1e-5f ? Vector3.UnitY : Vector3.Normalize(away);
        return away * (explosive ? 16f : 7f) + Vector3.UnitY * (explosive ? 8f : 2f);
    }

    private static (float Radius, float HalfHeight) GetFragmentDimensions(HumanoidBodyPart part) =>
        part switch
        {
            HumanoidBodyPart.Head => (0.12f, 0.10f),
            HumanoidBodyPart.Torso => (0.16f, 0.18f),
            HumanoidBodyPart.LeftArm or HumanoidBodyPart.RightArm => (0.07f, 0.14f),
            HumanoidBodyPart.LeftHand or HumanoidBodyPart.RightHand => (0.055f, 0.06f),
            _ => (0.085f, 0.18f)
        };

    private static Vector3 GetActiveHandPosition(Unit unit)
    {
        Matrix4x4 socket = unit.Hands.ActiveHand == HumanoidHandSide.Left
            ? unit.LeftHandSocketWorld
            : unit.RightHandSocketWorld;
        return new Vector3(socket.M41, socket.M42, socket.M43);
    }

    private static float3 ToFloat3(Vector3 value) => new(value.X, value.Y, value.Z);

    public void SetLookTarget(Vector3 worldPosition, bool enabled)
    {
        _hasLookTarget = enabled && IsFinite(worldPosition);
        if (_hasLookTarget)
            _lookTarget = worldPosition;
    }

    public void SetInteractionTarget(Vector3 worldPosition, bool enabled)
    {
        bool valid = enabled && IsFinite(worldPosition);
        if (!valid)
        {
            _hasInteractionTarget = false;
            return;
        }

        bool started = !_hasInteractionTarget;
        _interactionTarget = worldPosition;
        _hasInteractionTarget = true;
        if (started && _count > 0)
        {
            Unit unit = _units[0]!;
            TerrainDiagnostics.Sim(
                $"[UNIT] HAND_INTERACT unit={unit.Id} action=reach-start " +
                $"hand={unit.Hands.ActiveHand} item={unit.Hands.ActiveItem}");
        }
    }

    public void SetGearPreset(WardrobePreset preset)
    {
        if (!Enum.IsDefined(preset))
            preset = WardrobePreset.None;
        _gearPreset = preset;
        WardrobeLoadout loadout = WardrobeSystem.GetLoadout(preset);
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            unit.Loadout = loadout;
            TerrainDiagnostics.Sim(
                $"[UNIT] GEAR_EQUIPPED unit={unit.Id} preset={preset} " +
                $"layers=0x{(uint)loadout.VisibleLayersMask:X2} armor={loadout.ArmorRating:0.##} airtight={loadout.IsAirtight}");
        }
    }

    public void ToggleActiveHand()
    {
        if (_count == 0)
            return;
        Unit unit = _units[0]!;
        unit.Hands.ToggleActiveHand();
        TerrainDiagnostics.Sim(
            $"[UNIT] HAND_INTERACT unit={unit.Id} action=select-active hand={unit.Hands.ActiveHand}");
    }

    public void SetActiveHand(HumanoidHandSide side)
    {
        if (_count == 0)
            return;
        Unit unit = _units[0]!;
        if (unit.Hands.SetActiveHand(side))
            TerrainDiagnostics.Sim(
                $"[UNIT] HAND_INTERACT unit={unit.Id} action=select-active hand={side}");
    }

    public void CycleHeldItem()
    {
        if (_count == 0)
            return;
        Unit unit = _units[0]!;
        HumanoidHeldItem next = unit.Hands.ActiveItem switch
        {
            HumanoidHeldItem.None => HumanoidHeldItem.Welder,
            HumanoidHeldItem.Welder => HumanoidHeldItem.Rifle,
            _ => HumanoidHeldItem.None
        };
        unit.Hands.SetActiveItem(next);
        TerrainDiagnostics.Sim(
            $"[UNIT] GEAR_EQUIPPED unit={unit.Id} item={next} hand={unit.Hands.ActiveHand}");
    }

    public bool TryGetFootPoses(
        int unitIndex,
        out SporeFootPose left,
        out SporeFootPose right)
    {
        if ((uint)unitIndex < (uint)_count)
        {
            Unit unit = _units[unitIndex]!;
            left = unit.Gait.Left;
            right = unit.Gait.Right;
            return true;
        }

        left = default;
        right = default;
        return false;
    }

    public bool TryGetFootholds(
        int unitIndex,
        out FootholdContact left,
        out FootholdContact right)
    {
        if ((uint)unitIndex < (uint)_count)
        {
            Unit unit = _units[unitIndex]!;
            left = unit.Gait.Left.SupportContact;
            right = unit.Gait.Right.SupportContact;
            return true;
        }

        left = FootholdContact.Invalid;
        right = FootholdContact.Invalid;
        return false;
    }

    public bool TryGetHandSockets(
        int unitIndex,
        out Matrix4x4 leftSocketWorld,
        out Matrix4x4 rightSocketWorld)
    {
        if ((uint)unitIndex < (uint)_count)
        {
            Unit unit = _units[unitIndex]!;
            leftSocketWorld = unit.LeftHandSocketWorld;
            rightSocketWorld = unit.RightHandSocketWorld;
            return true;
        }

        leftSocketWorld = Matrix4x4.Identity;
        rightSocketWorld = Matrix4x4.Identity;
        return false;
    }

    public void SetStanceHeight(float value) =>
        StanceHeight = Math.Clamp(float.IsFinite(value) ? value : 1f, 0f, 1f);

    public void AdjustStanceHeight(float delta) =>
        SetStanceHeight(StanceHeight + delta);

    public void SetLean(float value) =>
        Lean = Math.Clamp(float.IsFinite(value) ? value : 0f, -1f, 1f);

    public void AdjustLean(float delta) =>
        SetLean(Lean + delta);

    private float GetPelvisDrop(Unit unit)
    {
        if (_rig is null)
            return 0f;

        const float maxPelvisDropMeters = 0.45f;
        float scale = MathF.Max(unit.ModelScale, 1e-4f);
        Quaternion inverseYaw = Quaternion.Inverse(unit.BodyRotation);
        Vector3 capsuleBaseWorld = GetCapsuleBaseWorld(unit);
        float bindPoseMinY = _rig.BindPoseMinY;

        Vector3 ToCapsuleLocal(Vector3 worldPosition) =>
            Vector3.Transform(worldPosition - capsuleBaseWorld, inverseYaw);

        Vector3 BindBoneLocal(HumanoidBone bone) =>
            (unit.Pose.GetBindPoseBonePosition(bone) - Vector3.UnitY * bindPoseMinY) * scale;

        SporeFootPose left = unit.Gait.Left;
        SporeFootPose right = unit.Gait.Right;
        bool hasLeft = left.SupportContact.IsValid;
        bool hasRight = right.SupportContact.IsValid;
        if (!hasLeft && !hasRight)
            return 0f;

        float leftFootOffset = unit.Pose.GetFootSoleOffset(HumanoidBone.LeftFoot) * scale;
        float rightFootOffset = unit.Pose.GetFootSoleOffset(HumanoidBone.RightFoot) * scale;
        Vector3 leftContact = hasLeft
            ? ToCapsuleLocal(left.SupportContact.Position)
            : Vector3.Zero;
        Vector3 rightContact = hasRight
            ? ToCapsuleLocal(right.SupportContact.Position)
            : Vector3.Zero;
        Vector3 leftAnkle = hasLeft
            ? ToCapsuleLocal(left.SupportContact.Position + left.SupportContact.Normal * leftFootOffset)
            : Vector3.Zero;
        Vector3 rightAnkle = hasRight
            ? ToCapsuleLocal(right.SupportContact.Position + right.SupportContact.Normal * rightFootOffset)
            : Vector3.Zero;
        Vector3 leftHip = BindBoneLocal(HumanoidBone.LeftUpLeg);
        Vector3 rightHip = BindBoneLocal(HumanoidBone.RightUpLeg);
        Vector3 bindHips = BindBoneLocal(HumanoidBone.Hips);

        float leftStandingY = float.PositiveInfinity;
        float rightStandingY = float.PositiveInfinity;
        if (hasLeft)
        {
            float leftLength = unit.Pose.GetLegLength(
                HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot) * scale;
            float horizontalSquared =
                Square(leftAnkle.X - leftHip.X) +
                Square(leftAnkle.Z - leftHip.Z);
            leftStandingY = leftAnkle.Y +
                MathF.Sqrt(MathF.Max(0f, leftLength * leftLength - horizontalSquared));
        }
        if (hasRight)
        {
            float rightLength = unit.Pose.GetLegLength(
                HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, HumanoidBone.RightFoot) * scale;
            float horizontalSquared =
                Square(rightAnkle.X - rightHip.X) +
                Square(rightAnkle.Z - rightHip.Z);
            rightStandingY = rightAnkle.Y +
                MathF.Sqrt(MathF.Max(0f, rightLength * rightLength - horizontalSquared));
        }

        Vector3 leftNormalLocal = hasLeft
            ? Vector3.Transform(left.SupportContact.Normal, inverseYaw)
            : Vector3.UnitY;
        Vector3 rightNormalLocal = hasRight
            ? Vector3.Transform(right.SupportContact.Normal, inverseYaw)
            : Vector3.UnitY;
        bool levelStandingSupport =
            unit.CurrentStanceHeight >= 0.999f &&
            (!hasLeft || leftNormalLocal.Y >= 0.98f) &&
            (!hasRight || rightNormalLocal.Y >= 0.98f) &&
            (!hasLeft || !hasRight || MathF.Abs(leftContact.Y - rightContact.Y) <= 0.025f);
        if (levelStandingSupport)
            return 0f;

        float lowestFootY = hasLeft && hasRight
            ? MathF.Min(leftContact.Y, rightContact.Y)
            : hasLeft ? leftContact.Y : rightContact.Y;
        float fullyExtendedHipY = MathF.Min(leftStandingY, rightStandingY);
        if (!float.IsFinite(fullyExtendedHipY))
            return 0f;

        float crouchHeight = Math.Clamp(
            (fullyExtendedHipY - lowestFootY) * 0.66f,
            0.38f,
            0.68f);
        float targetHipY = unit.CurrentStanceHeight <= 0.35f
            ? Lerp(
                lowestFootY + 0.22f,
                lowestFootY + crouchHeight,
                SmoothStep(0f, 0.35f, unit.CurrentStanceHeight))
            : Lerp(
                lowestFootY + crouchHeight,
                fullyExtendedHipY,
                SmoothStep(0.35f, 1f, unit.CurrentStanceHeight));

        float dropMeters = targetHipY - bindHips.Y;
        if (!float.IsFinite(dropMeters))
            return 0f;
        float minimumDrop =
            unit.CurrentStanceHeight >= 0.85f && IsGentleSupport(unit)
                ? -0.08f
                : -maxPelvisDropMeters;
        return Math.Clamp(dropMeters, minimumDrop, 0f);
    }

    private static bool IsGentleSupport(Unit unit)
    {
        SporeFootPose left = unit.Gait.Left;
        SporeFootPose right = unit.Gait.Right;
        bool hasLeft = left.SupportContact.IsValid;
        bool hasRight = right.SupportContact.IsValid;
        if (!hasLeft && !hasRight)
            return false;

        const float minimumUpDot = 0.9659258f; // cos(15 degrees)
        Vector3 up = unit.CurrentUp;
        if (hasLeft)
        {
            Vector3 normal = left.SupportContact.Normal;
            float length = normal.Length();
            if (length < 1e-5f ||
                Vector3.Dot(normal / length, up) < minimumUpDot)
                return false;
        }
        if (hasRight)
        {
            Vector3 normal = right.SupportContact.Normal;
            float length = normal.Length();
            if (length < 1e-5f ||
                Vector3.Dot(normal / length, up) < minimumUpDot)
                return false;
        }

        if (hasLeft && hasRight)
        {
            Vector3 separation =
                right.SupportContact.Position - left.SupportContact.Position;
            float vertical = Vector3.Dot(separation, up);
            Vector3 planar = separation - up * vertical;
            if (MathF.Abs(vertical) > planar.Length() * 0.2679492f + 0.015f)
                return false;
        }

        return true;
    }

    private static void UpdatePelvisWeightShift(Unit unit, float deltaTime)
    {
        SporeFootPose left = unit.Gait.Left;
        SporeFootPose right = unit.Gait.Right;
        float lateralTarget =
            left.IsSwinging && right.IsPlanted ? 0.045f :
            right.IsSwinging && left.IsPlanted ? -0.045f :
            0f;

        Spring(
            ref unit.PelvisLateralOffset,
            ref unit.PelvisLateralVelocity,
            lateralTarget,
            deltaTime,
            12f);

        Spring(
            ref unit.PelvisLandingOffset,
            ref unit.PelvisLandingVelocity,
            0f,
            deltaTime,
            15f);
        if (unit.Gait.LandedThisUpdate)
            unit.PelvisLandingVelocity -= 0.55f;

        unit.PelvisLateralOffset = Math.Clamp(unit.PelvisLateralOffset, -0.045f, 0.045f);
        unit.PelvisLandingOffset = Math.Clamp(unit.PelvisLandingOffset, -0.06f, 0f);
    }

    private void UpdateBodySprings(Unit unit, Vector3 velocity, float deltaTime)
    {
        if (deltaTime <= 1e-5f)
            return;

        Vector3 acceleration = (velocity - unit.PreviousVelocity) / deltaTime;
        unit.PreviousVelocity = velocity;
        GetAxes(unit.BodyRotation, out Vector3 right, out Vector3 forward);

        float forwardAcceleration = Vector3.Dot(acceleration, forward);
        float lateralAcceleration = Vector3.Dot(acceleration, right);
        float targetPitch = Math.Clamp(-forwardAcceleration * 0.022f, -0.24f, 0.24f);
        float targetRoll = Math.Clamp(-lateralAcceleration * 0.022f, -0.20f, 0.20f);
        Spring(ref unit.BodyPitch, ref unit.BodyPitchVelocity, targetPitch, deltaTime, 14f);
        Spring(ref unit.BodyRoll, ref unit.BodyRollVelocity, targetRoll, deltaTime, 13f);
    }

    private void UpdateLocomotionAnimation(Unit unit, float actualSpeed, float deltaTime)
    {
        if (_rig is null)
            return;

        HumanoidAnimationClip? idle = _rig.GetClip(HumanoidClipId.Idle);
        HumanoidAnimationClip? walk = _rig.GetClip(HumanoidClipId.Walk);
        HumanoidAnimationClip? run = _rig.GetClip(HumanoidClipId.Run);

        if (idle is not null && idle.Info.Duration > 1e-5f)
            unit.IdleClipTime = WrapAnimationTime(
                unit.IdleClipTime + deltaTime, idle.Info.Duration);
        if (walk is not null && walk.Info.Duration > 1e-5f)
            unit.WalkClipTime = WrapAnimationTime(
                unit.WalkClipTime +
                (actualSpeed / WalkClipReferenceSpeed) * deltaTime,
                walk.Info.Duration);
        if (run is not null && run.Info.Duration > 1e-5f)
            unit.RunClipTime = WrapAnimationTime(
                unit.RunClipTime +
                (actualSpeed / RunClipReferenceSpeed) * deltaTime,
                run.Info.Duration);

        if (actualSpeed < IdleStopSpeed)
        {
            unit.AnimationBlend = new HumanoidAnimationBlend(
                unit.IdleClipTime, unit.WalkClipTime, unit.RunClipTime,
                1f, 0f, 0f);
            return;
        }

        float idleToWalk = SmoothBlend(
            IdleStopSpeed, IdleBlendEndSpeed, actualSpeed);
        float walkToRun = SmoothBlend(
            RunBlendStartSpeed, RunBlendEndSpeed, actualSpeed);
        float walkWeight = idleToWalk * (1f - walkToRun);
        float runWeight = idleToWalk * walkToRun;
        float idleWeight = 1f - idleToWalk;

        unit.AnimationBlend = new HumanoidAnimationBlend(
            unit.IdleClipTime, unit.WalkClipTime, unit.RunClipTime,
            idleWeight, walkWeight, runWeight);
    }

    private static float SmoothBlend(float minimum, float maximum, float value)
    {
        float t = Math.Clamp(
            (value - minimum) / MathF.Max(maximum - minimum, 1e-5f),
            0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float WrapAnimationTime(float time, float duration)
    {
        if (!float.IsFinite(time) || !float.IsFinite(duration) || duration <= 1e-5f)
            return 0f;
        time %= duration;
        return time < 0f ? time + duration : time;
    }

    private void EvaluatePose(Unit unit, float? pelvisDrop = null, bool solveFootIk = false)
    {
        if (_rig is null)
            return;

        unit.Pose.Evaluate(
            unit.CurrentStanceHeight,
            unit.CurrentLean,
            unit.ModelScale,
            unit.Yaw,
            unit.BodyRotation,
            GetModelRootWorld(unit),
            pelvisDrop ?? GetPelvisDrop(unit),
            unit.PelvisLateralOffset,
            unit.Gait.Left,
            unit.Gait.Right,
            unit.BodyPitch,
            unit.BodyRoll,
            unit.Gait.GaitPhase,
            _lookTarget,
            _hasLookTarget,
            unit.Hands,
            _interactionTarget,
            _hasInteractionTarget,
            unit.AnimationBlend,
            solveFootIk,
            unit.SkinMatrices,
            out unit.LeftHandSocketWorld,
            out unit.RightHandSocketWorld);
    }

    private static float CalculateMaxLegLength(HumanoidPoseEvaluator pose)
    {
        float left = pose.GetLegLength(
            HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot);
        float right = pose.GetLegLength(
            HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, HumanoidBone.RightFoot);
        return MathF.Max(left, right);
    }

    private static Vector3 GetCapsuleBaseWorld(Unit unit) =>
        unit.Position - unit.CurrentUp * (unit.CapsuleHeight * 0.5f);

    private Vector3 GetModelRootWorld(Unit unit)
    {
        Vector3 capsuleBase = GetCapsuleBaseWorld(unit);
        if (unit.IsRagdoll && unit.HasRagdollModelRootWorld)
            return unit.RagdollModelRootWorld;
        capsuleBase -= unit.CurrentUp * (_rig!.BindPoseMinY * unit.ModelScale);
        return capsuleBase;
    }

    private Vector3 GetBoneWorld(Unit unit, HumanoidBone bone, Vector3 modelRoot)
    {
        Vector3 local = unit.Pose.GetBindPoseBonePosition(bone) * unit.ModelScale;
        return modelRoot + Vector3.Transform(local, unit.BodyRotation);
    }

    private static Quaternion BuildBodyRotation(Unit unit)
    {
        Quaternion alignUp = FromTo(Vector3.UnitY, unit.CurrentUp);
        Quaternion localYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
        return Quaternion.Normalize(alignUp * localYaw);
    }

    private static void GetAxes(Quaternion rotation, out Vector3 right, out Vector3 forward)
    {
        right = Vector3.Transform(Vector3.UnitX, rotation);
        forward = Vector3.Transform(Vector3.UnitZ, rotation);
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.999999f) return Quaternion.Identity;
        if (dot < -0.999999f) return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        return Quaternion.Normalize(new Quaternion(Vector3.Cross(from, to), 1f + dot));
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
        float t = Math.Clamp(
            (value - min) / MathF.Max(max - min, 1e-5f),
            0f,
            1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float Square(float value) => value * value;

    public int CollectRenderData(
        Span<HumanoidRenderInstance> instances,
        Span<Matrix4x4> bonePalette,
        out int boneCount)
    {
        boneCount = 0;
        if (_disposed || _rig is null || _count == 0)
            return 0;

        int requiredInstances = _count;
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            if (!unit.IsRagdoll)
                continue;
            for (int partIndex = 0; partIndex < (int)HumanoidBodyPart.Count; partIndex++)
            {
                HumanoidBodyPart part = (HumanoidBodyPart)partIndex;
                if (unit.BodyParts[partIndex].Status == HumanoidBodyPartStatus.Severed &&
                    HumanoidRagdollDefinition.GetJointForPart(part) >= 0)
                    requiredInstances++;
            }
        }

        int requiredBones = checked(_count * _rig.JointCount);
        if (instances.Length < requiredInstances)
            throw new ArgumentException(
                $"Humanoid instance span needs {requiredInstances} entries.", nameof(instances));
        if (bonePalette.Length < requiredBones)
            throw new ArgumentException("Humanoid bone palette span is too small.", nameof(bonePalette));

        boneCount = requiredBones;
        int instanceIndex = 0;
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            int boneOffset = checked(i * _rig.JointCount);
            unit.SkinMatrices.CopyTo(bonePalette.Slice(boneOffset, _rig.JointCount));

            Vector4 tint = unit.Loadout.Tint;
            if (unit.EvaThrusterFlash > 0.001f)
            {
                Vector4 thrusterPulse = new(0.38f, 0.78f, 1f, 1f);
                tint = Vector4.Lerp(tint, thrusterPulse, unit.EvaThrusterFlash * 0.22f);
            }

            Vector3 modelRoot = GetModelRootWorld(unit);
            Vector3 scale = new(unit.ModelScale);
            bool wardrobe = unit.Loadout.VisibleLayersMask != ClothLayerMask.None;
            uint coveredMask = (uint)unit.Loadout.CoveredBodyPartsMask;
            uint clothMask = (uint)unit.Loadout.VisibleLayersMask;
            instances[instanceIndex++] = new HumanoidRenderInstance
            {
                Position = modelRoot,
                Rotation = unit.BodyRotation,
                Scale = scale,
                Tint = tint,
                BoneOffset = boneOffset,
                OwnerId = checked((uint)unit.Id),
                WardrobeEnabled = wardrobe,
                VisibleBodyPartsMask = (uint)HumanoidBodyParts.BuildVisibleMask(unit.BodyParts),
                CoveredBodyPartsMask = coveredMask,
                ClothLayersMask = clothMask
            };

            if (!unit.IsRagdoll)
                continue;

            // Detached parts reuse the same immutable geometry and bone palette.
            // Only the per-instance visible-part mask changes; no mesh rebuild or
            // GPU re-upload occurs when a limb is severed.
            for (int partIndex = 0; partIndex < (int)HumanoidBodyPart.Count; partIndex++)
            {
                HumanoidBodyPart part = (HumanoidBodyPart)partIndex;
                if (unit.BodyParts[partIndex].Status != HumanoidBodyPartStatus.Severed ||
                    HumanoidRagdollDefinition.GetJointForPart(part) < 0)
                    continue;

                instances[instanceIndex++] = new HumanoidRenderInstance
                {
                    Position = modelRoot,
                    Rotation = unit.BodyRotation,
                    Scale = scale,
                    Tint = tint,
                    BoneOffset = boneOffset,
                    OwnerId = checked((uint)unit.Id),
                    WardrobeEnabled = wardrobe,
                    VisibleBodyPartsMask = 1u << partIndex,
                    CoveredBodyPartsMask = coveredMask,
                    ClothLayersMask = clothMask
                };
            }
        }

        return instanceIndex;
    }

    private static Vector3 ToVector3(float3 value) =>
        new(value.X, value.Y, value.Z);

    private static Vector3 ProjectOnPlane(Vector3 value, Vector3 normal)
    {
        float normalLengthSquared = normal.LengthSquared();
        if (!float.IsFinite(normalLengthSquared) || normalLengthSquared <= 1e-8f)
            return value;

        return value - normal * (Vector3.Dot(value, normal) / normalLengthSquared);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);

    public bool TryGetBodyPartState(HumanoidBodyPart part, out HumanoidBodyPartState state)
    {
        if (_count > 0 && (uint)part < (uint)HumanoidBodyPart.Count)
        {
            state = _units[0]!.BodyParts[(int)part];
            return true;
        }
        state = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _physics.ReleaseHumanoidGrab();
        for (int i = _count - 1; i >= 0; i--)
        {
            Unit unit = _units[i]!;
            if (unit.IsRagdoll)
                _physics.RemoveHumanoidRagdoll(unit.Ragdoll);
            if (unit.CharacterActive)
                unit.Character.Dispose();
            if (!unit.RagdollPose.IsNull())
                unit.RagdollPose.Dispose();
            if (unit.HasRecoveryPose && !unit.RecoveryPose.IsNull())
                unit.RecoveryPose.Dispose();
            _entities.Destroy(unit.Entity);
            _units[i] = null;
        }

        _footholdQuery.Dispose();
        _count = 0;
    }
}
