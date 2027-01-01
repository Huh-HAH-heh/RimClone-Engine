using System.Diagnostics;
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
    private const float WalkSpeed = 2.25f;
    private const float StrideLength = 0.78f;
    private const int NavigationGridSize = 48;
    private const int NavigationNodeCapacity = NavigationGridSize * NavigationGridSize;
    private const int MaximumMoveWaypoints = 256;
    private const int NavigationPadding = 7;
    private const float NavigationBaseCellSize = 1.0f;
    private const float NavigationMaximumSlopeUp = 0.65f;
    private const float NavigationMaximumStep = 0.42f;
    private const float IdleStopSpeed = 0.08f;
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
        public float GaitPhase;
        public float IdleBreathTime;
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
        public Vector3 MoveTarget;
        public Vector3 MoveRouteEnd;
        public bool HasMoveTarget;
        public readonly Vector3[] MovePath = new Vector3[MaximumMoveWaypoints];
        public int MovePathCount;
        public int MovePathIndex;
        public float RouteValidationTimer;
        public long LastSurfaceRecoveryLogTimestamp;
        public long LastTerrainEditVersion;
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
    private readonly byte[] _navWalkability = new byte[NavigationNodeCapacity];
    private readonly byte[] _navSearchState = new byte[NavigationNodeCapacity];
    private readonly int[] _navParents = new int[NavigationNodeCapacity];
    private readonly int[] _navHeap = new int[NavigationNodeCapacity];
    private readonly int[] _navHeapPositions = new int[NavigationNodeCapacity];
    private readonly int[] _navReversePath = new int[NavigationNodeCapacity];
    private readonly float[] _navCosts = new float[NavigationNodeCapacity];
    private readonly float[] _navEstimatedCosts = new float[NavigationNodeCapacity];
    private readonly float[] _navWorldY = new float[NavigationNodeCapacity];
    private int _navHeapCount;
    private int _navColumns;
    private int _navRows;
    private float _navCellSize;
    private float _navOriginX;
    private float _navOriginZ;
    private Vector3 _navStart;
    private Vector3 _navTarget;
    private float _navDeltaX;
    private float _navDeltaZ;
    private float _navDistanceSquared;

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
                ModelScale = 1.0f,
                LastTerrainEditVersion = _physics.TerrainSourceVersion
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
        _physics.BeginActorCriticalUpdate();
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
                _physics.PinActorCriticalPosition(unit.Position);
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

            bool terrainEditNear = !_zeroG &&
                _physics.TryConsumeTerrainEditNear(
                    position, ref unit.LastTerrainEditVersion, radiusMeters: 8f);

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
                unit.CurrentUp = Vector3.UnitY;
                unit.BodyRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw);
                UpdateMoveRoute(unit, position, dt);
                desired = GetMoveVelocity(unit, position);
                _physics.UpdateWorkerCharacter(ref unit.Character, desired, dt);
            }

            position = ToVector3(unit.Character.GetPosition());
            Vector3 correctedCenter = default;
            if (terrainEditNear)
            {
                bool pushedOut = _physics.ReconcileHumanoidCharacterToTerrain(
                    ref unit.Character,
                    unit.CapsuleHeight,
                    unit.CurrentUp,
                    out float previousFootGap,
                    out correctedCenter,
                    out bool terrainCollapse);

                if (terrainCollapse)
                {
                    // Preserve the live CharacterVirtual pose as the ragdoll start;
                    // the new hole is not a target position for a teleport.
                    unit.Position = position;
                    TerrainDiagnostics.Sim(
                        $"[UNIT] TERRAIN_COLLAPSE_RAGDOLL_TRIGGER unit={unit.Id} " +
                        $"sourceVersion={unit.LastTerrainEditVersion} " +
                        $"previousFootGap={previousFootGap:0.###} reason=terrain-collapse");
                    EnableRagdoll(unit, "terrain-collapse", Vector3.Zero);
                    if (unit.IsRagdoll)
                    {
                        _physics.PinActorCriticalPosition(unit.Position);
                        continue;
                    }
                }
                else if (pushedOut)
                {
                    position = correctedCenter;
                    if (ShouldLogSurfaceRecovery(ref unit.LastSurfaceRecoveryLogTimestamp))
                    {
                        TerrainDiagnostics.Sim(
                            $"[UNIT] TERRAIN_EDIT_PENETRATION_EJECT unit={unit.Id} " +
                            $"sourceVersion={unit.LastTerrainEditVersion} " +
                            $"previousFootGap={previousFootGap:0.###} center={correctedCenter}");
                    }
                }
            }

            if (!_zeroG && _physics.TryRecoverHumanoidCharacter(
                    ref unit.Character,
                    unit.CapsuleHeight,
                    unit.CurrentUp,
                    out correctedCenter,
                    out float penetration))
            {
                position = correctedCenter;
                if (ShouldLogSurfaceRecovery(ref unit.LastSurfaceRecoveryLogTimestamp))
                {
                    TerrainDiagnostics.Sim(
                        $"[UNIT] HUMANOID_SURFACE_RECOVERY unit={unit.Id} " +
                        $"penetration={penetration:0.###} center={correctedCenter}");
                }
            }
            unit.Position = position;
            _physics.PinActorCriticalPosition(position);
            float3 rawVelocity = unit.Character.GetLinearVelocity();
            Vector3 velocity = ToVector3(rawVelocity);
            unit.Speed = velocity.Length();
            Vector3 planarDisplacement = ProjectOnPlane(
                position - animationStartPosition, unit.CurrentUp);
            float actualSpeed = (!_zeroG || magSupport) && dt > 1e-5f
                ? planarDisplacement.Length() / dt
                : 0f;
            unit.ActualSpeed = actualSpeed;
            AdvanceGaitPhase(unit, planarDisplacement.Length(), actualSpeed, dt);
            unit.IdleBreathTime += dt;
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
                    unit.CurrentUp,
                    unit.GaitPhase);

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
                    {
                        _physics.PinActorCriticalPosition(unit.Position);
                        continue;
                    }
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

        if (!unit.RagdollZeroGravity)
        {
            int recoveredBodies = _physics.RecoverHumanoidRagdollPenetrations(unit.Ragdoll);
            if (recoveredBodies > 0 &&
                ShouldLogSurfaceRecovery(ref unit.LastSurfaceRecoveryLogTimestamp))
            {
                TerrainDiagnostics.Sim(
                    $"[UNIT] RAGDOLL_SURFACE_RECOVERY unit={unit.Id} capsules={recoveredBodies}");
            }
        }

        if (unit.AutoRecoveryPending && !unit.HasRecoveryPose)
        {
            unit.AutoRecoveryPending = false;
            BeginRagdollRecovery(unit);
        }

        if (unit.RagdollRecoveryRemaining > 0f && unit.HasRecoveryPose)
        {
            float motorDelta = Math.Clamp(deltaTime, 1f / 240f, 1f / 20f);
            unit.Ragdoll.GetPose(unit.RagdollPose);
            unit.RagdollPose.CalculateJointStates();
            unit.Ragdoll.DriveToPoseUsingMotors(
                unit.RagdollPose,
                unit.RecoveryPose,
                motorDelta);
            unit.RagdollRecoveryRemaining = Math.Max(
                0f, unit.RagdollRecoveryRemaining - deltaTime);
        }

        unit.Ragdoll.GetPose(unit.RagdollPose);
        unit.RagdollPose.CalculateJointStates();
        float3 rawRootPosition = unit.RagdollPose.GetRootOffset();
        unit.Ragdoll.GetRootTransform(
            out _,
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
        unit.GaitPhase = 0f;
        unit.IdleBreathTime = 0f;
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

    public bool SetMoveTarget(Vector3 target)
    {
        if (_disposed || !IsFinite(target))
            return false;

        Unit? nearest = null;
        float nearestDistance = float.PositiveInfinity;
        for (int i = 0; i < _count; i++)
        {
            Unit unit = _units[i]!;
            if (!unit.CharacterActive || unit.IsRagdoll)
                continue;

            Vector3 delta = unit.Position - target;
            delta.Y = 0f;
            float distance = delta.LengthSquared();
            if (distance < nearestDistance)
            {
                nearest = unit;
                nearestDistance = distance;
            }
        }

        if (nearest is null)
        {
            TerrainDiagnostics.Sim("[NAV] UNIT_MOVE_REJECTED reason=no-active-unit");
            return false;
        }

        nearest.MoveTarget = target;
        nearest.MoveRouteEnd = target;
        nearest.HasMoveTarget = true;
        nearest.MovePathCount = 0;
        nearest.MovePathIndex = 0;
        nearest.RouteValidationTimer = 0f;
        bool routeFound = TryBuildMoveRoute(nearest, nearest.Position, target);
        nearest.RouteValidationTimer = routeFound ? 0.35f : 0.50f;
        TerrainDiagnostics.Sim(
            $"[NAV] UNIT_MOVE_ORDER unit={nearest.Id} target={target} " +
            $"routeFound={routeFound} waypoints={nearest.MovePathCount}");
        return true;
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
        _physics.ReleaseHumanoidGrab();
        EvaluatePose(unit);
        Vector3 supportUp = unit.CurrentUp;
        float upLengthSquared = supportUp.LengthSquared();
        supportUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-6f
            ? supportUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;
        Vector3 supportProbe = unit.Position -
            supportUp * MathF.Max(0f, unit.CapsuleHeight * 0.5f - 0.12f);
        bool hasSupport = _footholdQuery.FindBestFoothold(
            supportProbe, supportUp, out FootholdContact support);
        if (hasSupport)
            supportUp = support.Normal;
        Vector3 spawnOffset = supportUp * 0.08f;
        Vector3 ragdollModelRoot = GetModelRootWorld(unit) + spawnOffset;

        SkeletonPose pose = _physics.CreateHumanoidSkeletonPose(_rig, unit.ModelScale);
        Ragdoll ragdoll = default;
        try
        {
            unit.Pose.WriteRagdollPose(
                pose, unit.ModelScale, unit.BodyRotation, ragdollModelRoot);
            ragdoll = _physics.CreateHumanoidRagdoll(
                pose, checked((uint)(unit.Id + 1)), checked((ulong)unit.Id));
            ragdoll.SetLinearVelocity(ToFloat3(initialVelocity));
            if (impulse.LengthSquared() > 1e-6f)
                ragdoll.AddImpulse(ToFloat3(impulse));
            _physics.SetHumanoidRagdollGravity(ragdoll, _zeroG);

            CharacterVirtual character = unit.Character;
            unit.Character = default;
            unit.CharacterActive = false;
            character.Dispose();
            unit.RagdollModelRootWorld = ragdollModelRoot;
            unit.HasRagdollModelRootWorld = true;
            unit.Position += spawnOffset;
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
                $"[UNIT] RAGDOLL_SPAWN_OFFSET unit={unit.Id} distance=0.08 support={hasSupport} normal={supportUp}");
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

    private static bool ShouldLogSurfaceRecovery(ref long lastTimestamp)
    {
        long now = Stopwatch.GetTimestamp();
        if (lastTimestamp != 0 && now - lastTimestamp < Stopwatch.Frequency * 2)
            return false;
        lastTimestamp = now;
        return true;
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
            _physics.SetHumanoidRagdollMotors(unit.Ragdoll, enabled: true);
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

    private void UpdateMoveRoute(Unit unit, Vector3 position, float deltaTime)
    {
        if (!unit.HasMoveTarget)
            return;

        if (unit.MovePathCount == 0)
        {
            Vector3 remaining = unit.MoveTarget - position;
            remaining.Y = 0f;
            if (remaining.LengthSquared() <= 0.48f * 0.48f)
            {
                unit.HasMoveTarget = false;
                unit.RouteValidationTimer = 0f;
                return;
            }
        }

        unit.RouteValidationTimer -= deltaTime;
        if (unit.RouteValidationTimer > 0f)
            return;

        bool routeValid = unit.MovePathCount > 0;
        int first = unit.MovePathIndex;
        int last = Math.Min(unit.MovePathCount, first + 3);
        for (int i = first; routeValid && i < last; i++)
        {
            Vector3 waypoint = unit.MovePath[i];
            if (!_footholdQuery.FindBestFoothold(
                    waypoint + Vector3.UnitY * 0.08f,
                    Vector3.UnitY,
                    out FootholdContact support) ||
                support.Normal.Y < NavigationMaximumSlopeUp ||
                MathF.Abs(support.Position.Y - waypoint.Y) > 0.38f)
                routeValid = false;
        }

        if (!routeValid)
        {
            bool rebuilt = TryBuildMoveRoute(unit, position, unit.MoveTarget);
            unit.RouteValidationTimer = rebuilt ? 0.35f : 0.55f;
            if (!rebuilt)
                unit.MovePathCount = 0;
            TerrainDiagnostics.Sim(
                $"[NAV] UNIT_ROUTE_REBUILD unit={unit.Id} success={rebuilt} " +
                $"waypoints={unit.MovePathCount}");
            return;
        }

        unit.RouteValidationTimer = 0.35f;
    }

    private Vector3 GetMoveVelocity(Unit unit, Vector3 position)
    {
        if (!unit.HasMoveTarget || unit.MovePathCount == 0)
            return Vector3.Zero;

        while (unit.MovePathIndex < unit.MovePathCount)
        {
            Vector3 waypoint = unit.MovePath[unit.MovePathIndex];
            Vector3 delta = waypoint - position;
            delta.Y = 0f;
            if (delta.LengthSquared() > 0.48f * 0.48f)
                break;
            unit.MovePathIndex++;
        }

        Vector3 target = unit.MovePathIndex < unit.MovePathCount
            ? unit.MovePath[unit.MovePathIndex]
            : unit.MoveRouteEnd;
        Vector3 direction = target - position;
        direction.Y = 0f;
        float distanceSquared = direction.LengthSquared();

        if (distanceSquared <= 0.34f * 0.34f &&
            unit.MovePathIndex >= unit.MovePathCount)
        {
            unit.HasMoveTarget = false;
            unit.MovePathCount = 0;
            unit.MovePathIndex = 0;
            unit.RouteValidationTimer = 0f;
            TerrainDiagnostics.Sim($"[NAV] UNIT_MOVE_ARRIVED unit={unit.Id}");
            return Vector3.Zero;
        }

        if (distanceSquared < 1e-5f || unit.Gait.MovementScale <= 0.001f)
            return Vector3.Zero;

        return direction * (WalkSpeed * unit.Gait.MovementScale /
                            MathF.Sqrt(distanceSquared));
    }

    private bool TryBuildMoveRoute(Unit unit, Vector3 currentPosition, Vector3 target)
    {
        Vector3 start = new(
            currentPosition.X,
            currentPosition.Y - unit.CapsuleHeight * 0.5f,
            currentPosition.Z);
        _navStart = start;
        _navTarget = target;
        _navDeltaX = target.X - start.X;
        _navDeltaZ = target.Z - start.Z;
        _navDistanceSquared = _navDeltaX * _navDeltaX + _navDeltaZ * _navDeltaZ;

        float span = MathF.Max(MathF.Abs(_navDeltaX), MathF.Abs(_navDeltaZ));
        _navCellSize = MathF.Max(
            NavigationBaseCellSize,
            span / (NavigationGridSize - NavigationPadding * 2 - 2));
        _navOriginX = MathF.Min(start.X, target.X) - NavigationPadding * _navCellSize;
        _navOriginZ = MathF.Min(start.Z, target.Z) - NavigationPadding * _navCellSize;
        _navColumns = Math.Clamp(
            (int)MathF.Ceiling(MathF.Abs(_navDeltaX) / _navCellSize) +
            NavigationPadding * 2 + 1,
            NavigationPadding * 2 + 1,
            NavigationGridSize);
        _navRows = Math.Clamp(
            (int)MathF.Ceiling(MathF.Abs(_navDeltaZ) / _navCellSize) +
            NavigationPadding * 2 + 1,
            NavigationPadding * 2 + 1,
            NavigationGridSize);

        int startX = Math.Clamp(
            (int)MathF.Round((start.X - _navOriginX) / _navCellSize), 0, _navColumns - 1);
        int startZ = Math.Clamp(
            (int)MathF.Round((start.Z - _navOriginZ) / _navCellSize), 0, _navRows - 1);
        int startNode = startZ * _navColumns + startX;
        int goalX = Math.Clamp(
            (int)MathF.Round((target.X - _navOriginX) / _navCellSize), 0, _navColumns - 1);
        int goalZ = Math.Clamp(
            (int)MathF.Round((target.Z - _navOriginZ) / _navCellSize), 0, _navRows - 1);
        int goalNode = goalZ * _navColumns + goalX;

        Array.Clear(_navWalkability);
        Array.Clear(_navSearchState);
        Array.Fill(_navParents, -1);
        Array.Fill(_navHeapPositions, -1);
        Array.Fill(_navCosts, float.PositiveInfinity);
        _navHeapCount = 0;

        if (!ProbeNavigationNode(startNode))
            return false;

        int resolvedGoal = goalNode;
        if (!ProbeNavigationNode(resolvedGoal))
        {
            float bestDistance = float.PositiveInfinity;
            int bestNode = -1;
            for (int radius = 1; radius <= 4 && bestNode < 0; radius++)
            {
                for (int z = Math.Max(0, goalZ - radius);
                     z <= Math.Min(_navRows - 1, goalZ + radius); z++)
                {
                    for (int x = Math.Max(0, goalX - radius);
                         x <= Math.Min(_navColumns - 1, goalX + radius); x++)
                    {
                        if (Math.Max(Math.Abs(x - goalX), Math.Abs(z - goalZ)) != radius)
                            continue;
                        int node = z * _navColumns + x;
                        if (!ProbeNavigationNode(node))
                            continue;
                        float distance = Square(x - goalX) + Square(z - goalZ);
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            bestNode = node;
                        }
                    }
                }
            }

            if (bestNode < 0)
                return false;
            resolvedGoal = bestNode;
        }

        if (startNode == resolvedGoal)
        {
            bool exactGoal = resolvedGoal == goalNode;
            int resolvedX = resolvedGoal % _navColumns;
            int resolvedZ = resolvedGoal / _navColumns;
            unit.MovePath[0] = new Vector3(
                exactGoal ? target.X : _navOriginX + resolvedX * _navCellSize,
                _navWorldY[startNode],
                exactGoal ? target.Z : _navOriginZ + resolvedZ * _navCellSize);
            unit.MovePathCount = 1;
            unit.MovePathIndex = 0;
            unit.MoveRouteEnd = unit.MovePath[0];
            return true;
        }

        _navCosts[startNode] = 0f;
        _navEstimatedCosts[startNode] = NavigationHeuristic(startNode, resolvedGoal);
        _navSearchState[startNode] = 1;
        PushNavigationHeap(startNode);

        bool found = false;
        while (_navHeapCount > 0)
        {
            int current = PopNavigationHeap();
            if (_navSearchState[current] == 2)
                continue;
            _navSearchState[current] = 2;
            if (current == resolvedGoal)
            {
                found = true;
                break;
            }

            int currentX = current % _navColumns;
            int currentZ = current / _navColumns;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0)
                        continue;

                    int x = currentX + dx;
                    int z = currentZ + dz;
                    if ((uint)x >= (uint)_navColumns || (uint)z >= (uint)_navRows)
                        continue;

                    int next = z * _navColumns + x;
                    if (!ProbeNavigationNode(next) ||
                        MathF.Abs(_navWorldY[next] - _navWorldY[current]) >
                        NavigationMaximumStep)
                        continue;

                    bool diagonal = dx != 0 && dz != 0;
                    if (diagonal)
                    {
                        int sideX = currentZ * _navColumns + x;
                        int sideZ = z * _navColumns + currentX;
                        if (!ProbeNavigationNode(sideX) ||
                            !ProbeNavigationNode(sideZ) ||
                            MathF.Abs(_navWorldY[sideX] - _navWorldY[current]) > NavigationMaximumStep ||
                            MathF.Abs(_navWorldY[sideZ] - _navWorldY[current]) > NavigationMaximumStep)
                            continue;
                    }

                    if (_navSearchState[next] == 2)
                        continue;
                    float moveCost = _navCellSize * (diagonal ? 1.41421356f : 1f) +
                                     MathF.Abs(_navWorldY[next] - _navWorldY[current]) * 1.5f;
                    float candidateCost = _navCosts[current] + moveCost;
                    if (candidateCost >= _navCosts[next])
                        continue;

                    _navParents[next] = current;
                    _navCosts[next] = candidateCost;
                    _navEstimatedCosts[next] = candidateCost +
                        NavigationHeuristic(next, resolvedGoal);
                    _navSearchState[next] = 1;
                    PushNavigationHeap(next);
                }
            }
        }

        if (!found)
            return false;

        int reverseCount = 0;
        int pathNode = resolvedGoal;
        while (pathNode >= 0 && reverseCount < NavigationNodeCapacity)
        {
            _navReversePath[reverseCount++] = pathNode;
            if (pathNode == startNode)
                break;
            pathNode = _navParents[pathNode];
        }
        if (reverseCount < 2 || _navReversePath[reverseCount - 1] != startNode)
            return false;

        int waypointCount = reverseCount - 1;
        if (waypointCount <= 0 || waypointCount > MaximumMoveWaypoints)
            return false;

        int output = 0;
        for (int i = reverseCount - 2; i >= 0; i--)
        {
            int node = _navReversePath[i];
            int x = node % _navColumns;
            int z = node / _navColumns;
            unit.MovePath[output++] = new Vector3(
                _navOriginX + x * _navCellSize,
                _navWorldY[node],
                _navOriginZ + z * _navCellSize);
        }

        Vector3 final = unit.MovePath[waypointCount - 1];
        if (resolvedGoal == goalNode)
        {
            unit.MovePath[waypointCount - 1] = new Vector3(
                target.X, final.Y, target.Z);
        }

        unit.MoveRouteEnd = unit.MovePath[waypointCount - 1];
        unit.MovePathCount = waypointCount;
        unit.MovePathIndex = 0;
        return true;
    }

    private bool ProbeNavigationNode(int node)
    {
        if (_navWalkability[node] != 0)
            return _navWalkability[node] == 2;

        int x = node % _navColumns;
        int z = node / _navColumns;
        float worldX = _navOriginX + x * _navCellSize;
        float worldZ = _navOriginZ + z * _navCellSize;
        float along = _navDistanceSquared > 1e-5f
            ? Math.Clamp(
                ((worldX - _navStart.X) * _navDeltaX +
                 (worldZ - _navStart.Z) * _navDeltaZ) / _navDistanceSquared,
                0f,
                1f)
            : 0f;
        float expectedY = Lerp(_navStart.Y, _navTarget.Y, along);
        Vector3 candidate = new(worldX, expectedY + 0.08f, worldZ);

        if (_footholdQuery.FindBestFoothold(
                candidate, Vector3.UnitY, out FootholdContact support) &&
            support.Normal.Y >= NavigationMaximumSlopeUp &&
            MathF.Abs(support.Position.Y - expectedY) <= 0.65f)
        {
            _navWorldY[node] = support.Position.Y;
            _navWalkability[node] = 2;
            return true;
        }

        _navWalkability[node] = 1;
        return false;
    }

    private float NavigationHeuristic(int node, int goal)
    {
        int x = Math.Abs(node % _navColumns - goal % _navColumns);
        int z = Math.Abs(node / _navColumns - goal / _navColumns);
        int diagonal = Math.Min(x, z);
        return _navCellSize * (Math.Max(x, z) - diagonal + diagonal * 1.41421356f);
    }

    private bool IsNavigationHeapLess(int left, int right)
    {
        float leftCost = _navEstimatedCosts[left];
        float rightCost = _navEstimatedCosts[right];
        return leftCost < rightCost ||
               (leftCost == rightCost && _navCosts[left] < _navCosts[right]);
    }

    private void PushNavigationHeap(int node)
    {
        int index = _navHeapPositions[node];
        if (index < 0)
        {
            index = _navHeapCount++;
            _navHeap[index] = node;
            _navHeapPositions[node] = index;
        }

        while (index > 0)
        {
            int parent = (index - 1) >> 1;
            if (!IsNavigationHeapLess(_navHeap[index], _navHeap[parent]))
                break;
            SwapNavigationHeap(index, parent);
            index = parent;
        }
    }

    private int PopNavigationHeap()
    {
        int result = _navHeap[0];
        _navHeapPositions[result] = -1;
        _navHeapCount--;
        if (_navHeapCount == 0)
            return result;

        _navHeap[0] = _navHeap[_navHeapCount];
        _navHeapPositions[_navHeap[0]] = 0;
        int index = 0;
        while (true)
        {
            int left = index * 2 + 1;
            if (left >= _navHeapCount)
                break;
            int right = left + 1;
            int smallest = right < _navHeapCount &&
                           IsNavigationHeapLess(_navHeap[right], _navHeap[left])
                ? right
                : left;
            if (!IsNavigationHeapLess(_navHeap[smallest], _navHeap[index]))
                break;
            SwapNavigationHeap(index, smallest);
            index = smallest;
        }
        return result;
    }

    private void SwapNavigationHeap(int left, int right)
    {
        int value = _navHeap[left];
        _navHeap[left] = _navHeap[right];
        _navHeap[right] = value;
        _navHeapPositions[_navHeap[left]] = left;
        _navHeapPositions[_navHeap[right]] = right;
    }

    private static void AdvanceGaitPhase(
        Unit unit,
        float planarMoved,
        float actualSpeed,
        float deltaTime)
    {
        if (actualSpeed >= IdleStopSpeed && planarMoved > 0f)
        {
            unit.GaitPhase += planarMoved / StrideLength * MathF.Tau;
            unit.GaitPhase = MathF.IEEERemainder(unit.GaitPhase, MathF.Tau);
            return;
        }

        unit.GaitPhase = MathF.IEEERemainder(unit.GaitPhase, MathF.Tau);
        unit.GaitPhase *= MathF.Exp(-5.5f * MathF.Max(deltaTime, 0f));
    }

    private void EvaluatePose(Unit unit, float? pelvisDrop = null, bool solveFootIk = true)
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
            unit.ActualSpeed,
            unit.IdleBreathTime,
            unit.MaxLegLength,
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
