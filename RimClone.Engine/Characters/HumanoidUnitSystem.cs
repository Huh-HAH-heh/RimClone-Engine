using System.Numerics;
using Arch.Core;
using Arch.Core.Extensions;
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
        public Vector3 SpawnPosition;
        public Vector3 Position;
        public Vector3 LastPinnedPosition;
        public float PatrolPhase;
        public float AnimationTime;
        public float Speed;
        public float Yaw;
        public float ModelScale;
        public float CurrentStanceHeight = 1f;
        public float CurrentLean;
        public float CapsuleHeight = 1.8f;
        public float GroundY;
        public float LeftFootHeightDelta;
        public float RightFootHeightDelta;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly World _entities;
    private readonly Unit?[] _units = new Unit[MaximumUnits];
    private HumanoidRigAsset? _rig;
    private int _count;
    private int _nextId;
    private bool _disposed;

    public int Count => _count;
    public bool IsReady => _rig is not null;
    public int JointCount => _rig?.JointCount ?? 0;
    public float StanceHeight { get; private set; } = 1f;
    public float Lean { get; private set; }
    public bool WardrobeEnabled { get; set; }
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
                GroundY = surfaceY,
                PatrolPhase = id * 1.71f,
                AnimationTime = 0f,
                CurrentStanceHeight = StanceHeight,
                CurrentLean = Lean,
                CapsuleHeight = 1.80f,
                ModelScale = 1.80f / _rig.SourceHeight
            };

            unit.Pose.Evaluate(HumanoidClipId.Idle, 0f, unit.SkinMatrices);
            _units[_count++] = unit;
            TerrainDiagnostics.Sim(
                $"[UNIT] UNIT_SPAWNED id={id} entity={entity} position={spawn} " +
                $"controller=CharacterVirtual joints={_rig.JointCount} animation=glTF");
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

        float dt = Math.Clamp(deltaTime, 0f, 0.05f);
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

            // A slow orbiting waypoint gives the capsule a continuous patrol
            // target; CharacterVirtual remains the sole locomotion authority.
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
            Vector2 horizontalVelocity = new(rawVelocity.X, rawVelocity.Z);
            unit.Speed = horizontalVelocity.Length();
            if (unit.Speed > 0.06f)
                unit.Yaw = MathF.Atan2(horizontalVelocity.X, horizontalVelocity.Y);

            UpdateFootSupport(unit);
            unit.AnimationTime += dt;
            EvaluatePose(unit);
        }
    }

    public void SetStanceHeight(float value) =>
        StanceHeight = Math.Clamp(float.IsFinite(value) ? value : 1f, 0f, 1f);

    public void AdjustStanceHeight(float delta) =>
        SetStanceHeight(StanceHeight + delta);

    public void SetLean(float value) =>
        Lean = Math.Clamp(float.IsFinite(value) ? value : 0f, -1f, 1f);

    public void AdjustLean(float delta) =>
        SetLean(Lean + delta);

    private void UpdateFootSupport(Unit unit)
    {
        Vector3 localRight = new(
            MathF.Cos(unit.Yaw), 0f, -MathF.Sin(unit.Yaw));
        Vector3 center = unit.Position;
        Vector3 leftOrigin = center - localRight * 0.14f + Vector3.UnitY * 1.5f;
        Vector3 rightOrigin = center + localRight * 0.14f + Vector3.UnitY * 1.5f;

        float leftY = unit.GroundY;
        float rightY = unit.GroundY;
        if (_physics.TryRaycastDown(leftOrigin, 4f, out Vector3 leftHit))
            leftY = leftHit.Y;
        else
        {
            float sdfHeight = _physics.FindSurfaceHeightNear(leftOrigin);
            if (float.IsFinite(sdfHeight)) leftY = sdfHeight;
        }

        if (_physics.TryRaycastDown(rightOrigin, 4f, out Vector3 rightHit))
            rightY = rightHit.Y;
        else
        {
            float sdfHeight = _physics.FindSurfaceHeightNear(rightOrigin);
            if (float.IsFinite(sdfHeight)) rightY = sdfHeight;
        }

        unit.GroundY = (leftY + rightY) * 0.5f;
        unit.LeftFootHeightDelta = Math.Clamp(leftY - unit.GroundY, -0.30f, 0.30f);
        unit.RightFootHeightDelta = Math.Clamp(rightY - unit.GroundY, -0.30f, 0.30f);
    }

    private static float MoveTowards(float current, float target, float maxDelta)
    {
        float delta = target - current;
        return MathF.Abs(delta) <= maxDelta
            ? target
            : current + MathF.CopySign(maxDelta, delta);
    }

    private void EvaluatePose(Unit unit)
    {
        if (_rig is null)
            return;

        bool hasIdle = _rig.TryGetClipIndex(HumanoidClipId.Idle, out _);
        bool hasWalk = _rig.TryGetClipIndex(HumanoidClipId.Walk, out _);
        bool hasRun = _rig.TryGetClipIndex(HumanoidClipId.Run, out _);

        HumanoidClipId idle = hasIdle
            ? HumanoidClipId.Idle
            : hasWalk ? HumanoidClipId.Walk : HumanoidClipId.Run;
        HumanoidClipId walk = hasWalk
            ? HumanoidClipId.Walk
            : hasIdle ? HumanoidClipId.Idle : HumanoidClipId.Run;
        HumanoidClipId run = hasRun
            ? HumanoidClipId.Run
            : walk;

        HumanoidClipId from;
        HumanoidClipId to;
        float blend;
        if (unit.Speed < 0.10f)
        {
            from = idle;
            to = walk;
            blend = Math.Clamp((unit.Speed - 0.02f) / 0.16f, 0f, 1f);
        }
        else if (unit.Speed < 1.25f)
        {
            from = idle;
            to = walk;
            blend = Math.Clamp((unit.Speed - 0.10f) / 0.45f, 0f, 1f);
        }
        else
        {
            from = walk;
            to = run;
            blend = Math.Clamp((unit.Speed - 1.25f) / 0.65f, 0f, 1f);
        }

        unit.Pose.EvaluateBlend(
            from,
            unit.AnimationTime,
            to,
            unit.AnimationTime,
            blend,
            unit.SkinMatrices,
            fromLoop: true,
            toLoop: true,
            stanceHeight: unit.CurrentStanceHeight,
            lean: unit.CurrentLean,
            modelScale: unit.ModelScale,
            leftFootHeightDelta: unit.LeftFootHeightDelta,
            rightFootHeightDelta: unit.RightFootHeightDelta);
    }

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
                Position = new Vector3(
                    unit.Position.X,
                    unit.GroundY - _rig.BindPoseMinY * unit.ModelScale,
                    unit.Position.Z),
                Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, unit.Yaw),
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
            unit.Character.Dispose();
            _entities.Destroy(unit.Entity);
            _units[i] = null;
        }
        _count = 0;
    }
}
