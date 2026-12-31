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
    public uint VisibleBodyPartsMask;
    public uint HideBodyPartsMask;
    public uint ClothLayersMask;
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
        public HumanoidHands Hands = new();
        public HumanoidBodyPartState[] BodyParts = new HumanoidBodyPartState[(int)HumanoidBodyPart.Count];
        public Matrix4x4 LeftHandSocketWorld;
        public Matrix4x4 RightHandSocketWorld;
        public WardrobeLoadout Loadout;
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
        public float BodyPitch;
        public float BodyPitchVelocity;
        public float BodyRoll;
        public float BodyRollVelocity;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly World _entities;
    private readonly Unit?[] _units = new Unit[MaximumUnits];
    private HumanoidRigAsset? _rig;
    private Vector3 _lookTarget;
    private bool _hasLookTarget;
    private Vector3 _interactionTarget;
    private bool _hasInteractionTarget;
    private WardrobePreset _gearPreset = WardrobePreset.None;
    private int _count;
    private int _nextId;
    private bool _disposed;

    public int Count => _count;
    public bool IsReady => _rig is not null;
    public int JointCount => _rig?.JointCount ?? 0;
    public float StanceHeight { get; private set; } = 1f;
    public float Lean { get; private set; }
    public bool WardrobeEnabled
    {
        get => _gearPreset != WardrobePreset.None;
        set => SetGearPreset(value ? WardrobePreset.Security : WardrobePreset.None);
    }
    public WardrobePreset GearPreset => _gearPreset;
    public ClothLayerMask ActiveClothLayers =>
        _count > 0 ? _units[0]!.Loadout.VisibleLayersMask : ClothLayerMask.None;
    public VisibleBodyPartsMask ActiveHideBodyPartsMask =>
        _count > 0 ? _units[0]!.Loadout.HideBodyPartsMask : VisibleBodyPartsMask.None;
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
                ModelScale = 1.80f / _rig.SourceHeight
            };

            HumanoidBodyParts.Initialize(unit.BodyParts);
            Vector3 root = GetModelRootWorld(unit);
            Vector3 hip = GetBoneWorld(unit, HumanoidBone.Hips, root);
            GetAxes(unit.Yaw, out Vector3 right, out Vector3 forward);
            unit.Gait.Reset(hip, unit.Yaw, right, forward, _physics);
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

            float3 rawVelocity = unit.Character.GetLinearVelocity();
            Vector3 velocity = ToVector3(rawVelocity);
            Vector2 horizontalVelocity = new(velocity.X, velocity.Z);
            unit.Speed = horizontalVelocity.Length();
            if (unit.Speed > 0.06f)
                unit.Yaw = MathF.Atan2(horizontalVelocity.X, horizontalVelocity.Y);

            UpdateBodySprings(unit, velocity, dt);
            GetAxes(unit.Yaw, out Vector3 right, out Vector3 forward);

            float pelvisDrop = GetPelvisDrop(unit);
            Vector3 hipWorld = GetBoneWorld(
                unit,
                HumanoidBone.Hips,
                GetModelRootWorld(unit)) + Vector3.UnitY * pelvisDrop;

            // Step prediction uses planar CharacterVirtual velocity only. The
            // foot solver owns the planted world coordinates independently.
            Vector3 planarVelocity = new(velocity.X, 0f, velocity.Z);
            unit.Gait.Update(
                hipWorld,
                planarVelocity,
                unit.Yaw,
                unit.CurrentStanceHeight,
                dt,
                right,
                forward,
                _physics);

            EvaluatePose(unit, pelvisDrop);
        }
    }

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
        Quaternion inverseYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -unit.Yaw);
        Vector3 capsuleBaseWorld = GetCapsuleBaseWorld(unit);
        float bindPoseMinY = _rig.BindPoseMinY;

        // Work in metres relative to the capsule lower plane. Absolute terrain
        // elevation is removed before calculating any pelvis or leg height.
        Vector3 ToCapsuleLocal(Vector3 worldPosition) =>
            Vector3.Transform(worldPosition - capsuleBaseWorld, inverseYaw);

        Vector3 BindBoneLocal(HumanoidBone bone) =>
            (unit.Pose.GetBindPoseBonePosition(bone) - Vector3.UnitY * bindPoseMinY) * scale;

        SporeFootPose left = unit.Gait.Left;
        SporeFootPose right = unit.Gait.Right;
        float leftFootOffset = unit.Pose.GetFootSoleOffset(HumanoidBone.LeftFoot) * scale;
        float rightFootOffset = unit.Pose.GetFootSoleOffset(HumanoidBone.RightFoot) * scale;

        Vector3 leftContact = ToCapsuleLocal(left.WorldPosition);
        Vector3 rightContact = ToCapsuleLocal(right.WorldPosition);
        Vector3 leftAnkle = ToCapsuleLocal(left.WorldPosition + left.WorldNormal * leftFootOffset);
        Vector3 rightAnkle = ToCapsuleLocal(right.WorldPosition + right.WorldNormal * rightFootOffset);
        Vector3 leftHip = BindBoneLocal(HumanoidBone.LeftUpLeg);
        Vector3 rightHip = BindBoneLocal(HumanoidBone.RightUpLeg);
        Vector3 bindHips = BindBoneLocal(HumanoidBone.Hips);

        float leftLength = unit.Pose.GetLegLength(
            HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot) * scale;
        float rightLength = unit.Pose.GetLegLength(
            HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, HumanoidBone.RightFoot) * scale;

        float leftHorizontalSquared =
            Square(leftAnkle.X - leftHip.X) +
            Square(leftAnkle.Z - leftHip.Z);
        float rightHorizontalSquared =
            Square(rightAnkle.X - rightHip.X) +
            Square(rightAnkle.Z - rightHip.Z);
        float leftStandingY = leftAnkle.Y +
            MathF.Sqrt(MathF.Max(0f, leftLength * leftLength - leftHorizontalSquared));
        float rightStandingY = rightAnkle.Y +
            MathF.Sqrt(MathF.Max(0f, rightLength * rightLength - rightHorizontalSquared));

        // Preserve the imported BindPose exactly for level, upright support.
        bool levelStandingSupport =
            unit.CurrentStanceHeight >= 0.999f &&
            MathF.Abs(leftContact.Y - rightContact.Y) <= 0.025f &&
            left.WorldNormal.Y >= 0.98f &&
            right.WorldNormal.Y >= 0.98f;
        if (levelStandingSupport)
            return 0f;

        float lowestFootY = MathF.Min(leftContact.Y, rightContact.Y);
        float fullyExtendedHipY = MathF.Min(leftStandingY, rightStandingY);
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

        // Pelvis is allowed to descend only; it cannot rise above BindPose.
        return Math.Clamp(dropMeters, -maxPelvisDropMeters, 0f);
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

    private void EvaluatePose(Unit unit, float? pelvisDrop = null)
    {
        if (_rig is null)
            return;

        unit.Pose.Evaluate(
            unit.CurrentStanceHeight,
            unit.CurrentLean,
            unit.ModelScale,
            unit.Yaw,
            GetModelRootWorld(unit),
            pelvisDrop ?? GetPelvisDrop(unit),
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
            unit.SkinMatrices,
            out unit.LeftHandSocketWorld,
            out unit.RightHandSocketWorld);
    }

    private static Vector3 GetCapsuleBaseWorld(Unit unit) =>
        new(
            unit.Position.X,
            unit.Position.Y - unit.CapsuleHeight * 0.5f,
            unit.Position.Z);

    private Vector3 GetModelRootWorld(Unit unit)
    {
        Vector3 capsuleBase = GetCapsuleBaseWorld(unit);
        capsuleBase.Y -= _rig!.BindPoseMinY * unit.ModelScale;
        return capsuleBase;
    }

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
                Position = GetModelRootWorld(unit),
                Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw),
                Scale = new Vector3(unit.ModelScale),
                Tint = unit.Loadout.Tint,
                BoneOffset = boneOffset,
                OwnerId = checked((uint)unit.Id),
                WardrobeEnabled = unit.Loadout.VisibleLayersMask != ClothLayerMask.None,
                VisibleBodyPartsMask = (uint)HumanoidBodyParts.BuildVisibleMask(unit.BodyParts),
                HideBodyPartsMask = (uint)unit.Loadout.HideBodyPartsMask,
                ClothLayersMask = (uint)unit.Loadout.VisibleLayersMask
            };
        }

        return _count;
    }

    private static Vector3 ToVector3(float3 value) =>
        new(value.X, value.Y, value.Z);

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

        for (int i = _count - 1; i >= 0; i--)
        {
            Unit unit = _units[i]!;
            unit.Character.Dispose();
            _entities.Destroy(unit.Entity);
            _units[i] = null;
        }

        _count = 0;
    }
}
