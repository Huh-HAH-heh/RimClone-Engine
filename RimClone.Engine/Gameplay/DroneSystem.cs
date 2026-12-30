using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;
using RimClone.Engine.Blueprints;
using Roy_T.AStar.Graphs;
using Roy_T.AStar.Paths;
using Roy_T.AStar.Primitives;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Gameplay;

internal sealed class DroneSystem : IDisposable
{
    private const int MaximumDrones = 3;
    private const float NavigationCellSize = 4f;
    private const float WalkSpeed = 2.4f;

    private readonly record struct NpcVisualProfile(
        float Height,
        float ShoulderWidth,
        float HipWidth,
        float TorsoWidth,
        float TorsoHeight,
        float TorsoDepth,
        float HeadScale,
        float UpperLegLength,
        float LowerLegLength,
        float UpperArmLength,
        float LowerArmLength,
        float FootLength);

    private sealed class Drone
    {
        public int Id;
        public CharacterVirtual Character;
        public Vector3[] Path = [];
        public int PathIndex;
        public int TargetGridId;
        public Vector3I TargetCell;
        public Vector3 TargetPosition;
        public Vector3 LastPinnedPosition;
        public Vector3 WeldPosition;
        public float RepathTimer;
        public float Phase;
        public float BodyBob;
        public float BodyBobVelocity;
        public float Speed;
        public float Yaw;
        public Vector3 LeftKnee;
        public Vector3 RightKnee;
        public Vector3 LeftFoot;
        public Vector3 RightFoot;
        public bool Welding;
        public bool IsQuadruped;
        public uint DetachedModules;
        public float DamageRoll;
        public NpcVisualProfile Visual;
        public Vector3 DisplayPosition;
        public Vector3 SmoothedVelocity;
        public float HoverHeight;
        public float HoverVelocity;
        public float NozzleTilt;
        public float SensorYaw;
        public Vector3 FrontLeftKnee;
        public Vector3 FrontRightKnee;
        public Vector3 RearLeftKnee;
        public Vector3 RearRightKnee;
        public Vector3 FrontLeftFoot;
        public Vector3 FrontRightFoot;
        public Vector3 RearLeftFoot;
        public Vector3 RearRightFoot;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly CubeGridSystem _grids;
    private readonly List<Drone> _drones = new(MaximumDrones);
    private readonly PathFinder _pathFinder = new();
    private int _nextWorkerId;
    private bool _disposed;

    public DroneSystem(TerrainPhysicsWorld physics, CubeGridSystem grids)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        _grids = grids ?? throw new ArgumentNullException(nameof(grids));
    }

    public int Count => _drones.Count;

    public int Spawn(Vector3 surfacePosition, int count = 1, bool quadruped = false)
    {
        EnsureAlive();
        int spawned = 0;
        int available = MaximumDrones - _drones.Count;
        if (available <= 0)
            return 0;
        count = Math.Clamp(count, 1, available);

        for (int i = 0; i < count; i++)
        {
            Vector3 spawn = surfacePosition + new Vector3((i - (count - 1) * 0.5f) * 1.4f, 0f, -8f);
            _physics.EnsureTerrainCollidersAt(spawn, 16f, pinActorResident: true);
            spawn.Y = _physics.FindSurfaceHeightNear(spawn) + 0.72f;

            CharacterVirtual character = _physics.CreateWorkerCharacter(spawn);
            int workerId = ++_nextWorkerId;
            var visualRandom = new Random(unchecked(0x51ED270B + workerId * 7919));
            float height = 1.68f + (float)visualRandom.NextDouble() * 0.28f;
            var profile = new NpcVisualProfile(
                height,
                0.47f + (float)visualRandom.NextDouble() * 0.15f,
                0.30f + (float)visualRandom.NextDouble() * 0.10f,
                0.36f + (float)visualRandom.NextDouble() * 0.12f,
                height * (0.27f + (float)visualRandom.NextDouble() * 0.06f),
                0.26f + (float)visualRandom.NextDouble() * 0.08f,
                0.82f + (float)visualRandom.NextDouble() * 0.34f,
                height * (0.28f + (float)visualRandom.NextDouble() * 0.04f),
                height * (0.27f + (float)visualRandom.NextDouble() * 0.04f),
                height * (0.19f + (float)visualRandom.NextDouble() * 0.03f),
                height * (0.17f + (float)visualRandom.NextDouble() * 0.03f),
                0.22f + (float)visualRandom.NextDouble() * 0.08f);

            var worker = new Drone
            {
                Id = workerId,
                Character = character,
                LastPinnedPosition = spawn,
                Yaw = 0f,
                Visual = profile,
                IsQuadruped = quadruped,
                HoverHeight = quadruped ? 0.72f : 1.12f,
                DisplayPosition = spawn + Vector3.UnitY * (quadruped ? 0.72f : 1.12f),
                LeftFoot = spawn - Vector3.UnitY * 0.72f + Vector3.UnitX * (profile.HipWidth * 0.5f),
                RightFoot = spawn - Vector3.UnitY * 0.72f - Vector3.UnitX * (profile.HipWidth * 0.5f)
            };
            _drones.Add(worker);
            spawned++;
            TerrainDiagnostics.Npc(
                $"DRONE_SPAWNED id={worker.Id} type={(quadruped ? "QuadrupedDrone" : "WorkerDrone")} " +
                $"position={spawn} controller=CharacterVirtual locomotion=terrain-relative");
        }

        return spawned;
    }

    public bool ApplyDamageAt(Vector3 impactPosition, bool explosive)
    {
        if (_disposed || _drones.Count == 0)
            return false;

        Drone? target = null;
        float nearestBodyDistance = float.PositiveInfinity;
        for (int i = 0; i < _drones.Count; i++)
        {
            Drone candidate = _drones[i];
            float distance = Vector3.DistanceSquared(candidate.DisplayPosition, impactPosition);
            if (distance >= nearestBodyDistance)
                continue;
            nearestBodyDistance = distance;
            target = candidate;
        }

        float bodyLimit = explosive ? 36f : 16f;
        if (target is null || nearestBodyDistance > bodyLimit)
            return false;

        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, target.Yaw);
        Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);
        Vector3 body = target.DisplayPosition;

        Span<Vector3> modulePositions = stackalloc Vector3[6];
        if (target.IsQuadruped)
        {
            modulePositions[0] = target.FrontLeftFoot;
            modulePositions[1] = target.FrontRightFoot;
            modulePositions[2] = target.RearLeftFoot;
            modulePositions[3] = target.RearRightFoot;
            modulePositions[4] = body + Vector3.UnitY * 0.50f - forward * 0.32f;
            modulePositions[5] = body + Vector3.UnitY * 0.36f - forward * 0.18f;
        }
        else
        {
            modulePositions[0] = body - right * 0.58f - forward * 0.46f;
            modulePositions[1] = body - right * 0.58f + forward * 0.46f;
            modulePositions[2] = body + right * 0.58f - forward * 0.46f;
            modulePositions[3] = body + right * 0.58f + forward * 0.46f;
            modulePositions[4] = body + Vector3.UnitY * 0.32f - forward * 0.04f;
            modulePositions[5] = body + right * 0.22f - forward * 0.12f - Vector3.UnitY * 0.12f;
        }

        uint before = target.DetachedModules;
        int detached = 0;
        int nearestIndex = -1;
        float nearestModuleDistance = float.PositiveInfinity;
        float detachRadiusSquared = explosive ? 30.25f : 9f;
        for (int i = 0; i < modulePositions.Length; i++)
        {
            float distance = Vector3.DistanceSquared(modulePositions[i], impactPosition);
            if (distance < nearestModuleDistance)
            {
                nearestModuleDistance = distance;
                nearestIndex = i;
            }

            if (explosive && distance <= detachRadiusSquared)
            {
                uint bit = 1u << i;
                if ((target.DetachedModules & bit) == 0)
                {
                    target.DetachedModules |= bit;
                    detached++;
                }
            }
        }

        if (!explosive && nearestIndex >= 0 &&
            nearestModuleDistance <= detachRadiusSquared)
        {
            uint bit = 1u << nearestIndex;
            if ((target.DetachedModules & bit) == 0)
            {
                target.DetachedModules |= bit;
                detached++;
            }
        }

        if (detached == 0)
            return false;

        // A missing rotor/leg biases the visual attitude. Jolt CharacterVirtual
        // remains the locomotion controller; damage changes the articulated shell.
        int missingDriveModules = System.Numerics.BitOperations.PopCount(target.DetachedModules & 0x0Fu);
        target.DamageRoll = Math.Clamp(
            target.DamageRoll + ((nearestIndex & 1) == 0 ? 0.12f : -0.12f),
            -0.42f, 0.42f);

        TerrainDiagnostics.Npc(
            $"DRONE_MODULE_DETACHED id={target.Id} type={(target.IsQuadruped ? "QuadrupedDrone" : "WorkerDrone")} " +
            $"modules=0x{target.DetachedModules:X2} new={detached} driveMissing={missingDriveModules} " +
            $"explosive={explosive} impact={impactPosition}");
        return true;
    }

    public void Update(float deltaTime)
    {
        if (_disposed || _drones.Count == 0)
            return;

        float dt = Math.Clamp(deltaTime, 0f, 0.05f);
        _grids.RefreshTerrainSupport();

        for (int i = 0; i < _drones.Count; i++)
        {
            Drone worker = _drones[i];
            Vector3 position = ToVector3(worker.Character.GetPosition());
            if (Vector3.DistanceSquared(position, worker.LastPinnedPosition) >= 64f)
            {
                _physics.EnsureTerrainCollidersAt(position, 16f, pinActorResident: true);
                worker.LastPinnedPosition = position;
            }
            bool hasTask = _grids.TryGetNearestScaffold(position, out GridBuildTarget task);

            if (!hasTask)
            {
                worker.TargetGridId = 0;
                worker.Welding = false;
                worker.Speed = 0f;
                _physics.UpdateWorkerCharacter(ref worker.Character, Vector3.Zero, dt);
                UpdatePose(worker, dt, position, Vector3.Zero);
                continue;
            }

            bool newTask = worker.TargetGridId != task.GridId || worker.TargetCell != task.Cell;
            if (newTask)
            {
                worker.TargetGridId = task.GridId;
                worker.TargetCell = task.Cell;
                worker.TargetPosition = task.WorldPosition;
                _physics.EnsureTerrainCollidersAt(task.WorldPosition, 16f, pinActorResident: true);
                worker.Path = [];
                worker.PathIndex = 0;
                worker.RepathTimer = 0f;
            }

            Vector3 toTask = task.WorldPosition - position;
            toTask.Y = 0f;
            float distance = toTask.Length();
            if (distance <= 2.15f)
            {
                worker.Welding = true;
                worker.WeldPosition = task.WorldPosition;
                worker.Speed = 0f;
                _physics.UpdateWorkerCharacter(ref worker.Character, Vector3.Zero, dt);

                if (_grids.AdvanceBuild(
                        task.GridId, task.Cell, dt,
                        out float progress, out Vector3 blockPosition))
                {
                    worker.WeldPosition = blockPosition;
                    if (progress >= 1f)
                    {
                        TerrainDiagnostics.Npc($"DRONE_TASK_COMPLETED drone={worker.Id} grid={task.GridId} " +
                            $"cell={task.Cell} progress={progress:0.##}");
                        worker.TargetGridId = 0;
                        worker.Path = [];
                        worker.Welding = false;
                    }
                }
                else
                {
                    worker.TargetGridId = 0;
                    worker.Welding = false;
                }

                UpdatePose(worker, dt, position, Vector3.Zero);
                continue;
            }

            worker.Welding = false;
            worker.RepathTimer -= dt;
            if (worker.RepathTimer <= 0f ||
                Vector3.DistanceSquared(worker.TargetPosition, task.WorldPosition) > 4f)
            {
                worker.TargetPosition = task.WorldPosition;
                worker.Path = BuildPath(position, task.WorldPosition);
                worker.PathIndex = 0;
                worker.RepathTimer = 2.5f;
            }

            Vector3 desired = Vector3.Zero;
            while (worker.PathIndex < worker.Path.Length)
            {
                Vector3 waypoint = worker.Path[worker.PathIndex];
                Vector3 delta = waypoint - position;
                delta.Y = 0f;
                if (delta.LengthSquared() > 0.65f * 0.65f)
                {
                    desired = Vector3.Normalize(delta) * WalkSpeed;
                    break;
                }
                worker.PathIndex++;
            }

            worker.Speed = desired.Length();
            _physics.UpdateWorkerCharacter(ref worker.Character, desired, dt);
            Vector3 newPosition = ToVector3(worker.Character.GetPosition());
            UpdatePose(worker, dt, newPosition, desired);
        }
    }

    private Vector3[] BuildPath(Vector3 start, Vector3 goal)
    {
        float minX = MathF.Floor(MathF.Min(start.X, goal.X) / NavigationCellSize) *
                     NavigationCellSize - NavigationCellSize * 2f;
        float minZ = MathF.Floor(MathF.Min(start.Z, goal.Z) / NavigationCellSize) *
                     NavigationCellSize - NavigationCellSize * 2f;
        float maxX = MathF.Max(start.X, goal.X) + NavigationCellSize * 2f;
        float maxZ = MathF.Max(start.Z, goal.Z) + NavigationCellSize * 2f;

        int columns = Math.Clamp(
            (int)MathF.Ceiling((maxX - minX) / NavigationCellSize) + 1, 3, 32);
        int rows = Math.Clamp(
            (int)MathF.Ceiling((maxZ - minZ) / NavigationCellSize) + 1, 3, 32);

        int startX = Math.Clamp((int)MathF.Round((start.X - minX) / NavigationCellSize), 0, columns - 1);
        int startZ = Math.Clamp((int)MathF.Round((start.Z - minZ) / NavigationCellSize), 0, rows - 1);
        int goalX = Math.Clamp((int)MathF.Round((goal.X - minX) / NavigationCellSize), 0, columns - 1);
        int goalZ = Math.Clamp((int)MathF.Round((goal.Z - minZ) / NavigationCellSize), 0, rows - 1);

        var nodes = new Node[columns, rows];
        var heights = new float[checked(columns * rows)];
        _physics.FillSurfaceHeightField(
            minX, minZ, NavigationCellSize, columns, rows, heights);

        for (int x = 0; x < columns; x++)
        for (int z = 0; z < rows; z++)
        {
            float height = heights[x * rows + z];
            if (!float.IsFinite(height))
                heights[x * rows + z] = start.Y;

            float wx = minX + x * NavigationCellSize;
            float wz = minZ + z * NavigationCellSize;
            nodes[x, z] = new Node(new Position(wx, wz));
        }

        Velocity walkingVelocity = Velocity.FromMetersPerSecond(WalkSpeed);
        if (startX == goalX && startZ == goalZ)
        {
            float goalHeight = heights[goalX * rows + goalZ];
            return [new Vector3(goal.X, goalHeight + 0.04f, goal.Z)];
        }

        const float maximumRisePerCell = NavigationCellSize * 0.85f;
        for (int x = 0; x < columns; x++)
        for (int z = 0; z < rows; z++)
        {
            if (x + 1 < columns &&
                MathF.Abs(heights[x * rows + z] - heights[(x + 1) * rows + z]) <= maximumRisePerCell)
            {
                nodes[x, z].Connect(nodes[x + 1, z], walkingVelocity);
                nodes[x + 1, z].Connect(nodes[x, z], walkingVelocity);
            }
            if (z + 1 < rows &&
                MathF.Abs(heights[x * rows + z] - heights[x * rows + z + 1]) <= maximumRisePerCell)
            {
                nodes[x, z].Connect(nodes[x, z + 1], walkingVelocity);
                nodes[x, z + 1].Connect(nodes[x, z], walkingVelocity);
            }
        }

        Roy_T.AStar.Paths.Path path = _pathFinder.FindPath(
            nodes[startX, startZ], nodes[goalX, goalZ], walkingVelocity);
        if (path.Edges.Count == 0)
            return [];

        var result = new Vector3[path.Edges.Count];
        for (int i = 0; i < path.Edges.Count; i++)
        {
            Position point = path.Edges[i].End.Position;
            int x = Math.Clamp(
                (int)MathF.Round((point.X - minX) / NavigationCellSize), 0, columns - 1);
            int z = Math.Clamp(
                (int)MathF.Round((point.Y - minZ) / NavigationCellSize), 0, rows - 1);
            result[i] = new Vector3(point.X, heights[x * rows + z] + 0.04f, point.Y);
        }

        return result;
    }

    private void UpdatePose(Drone worker, float dt, Vector3 position, Vector3 velocity)
    {
        Vector3 horizontal = velocity;
        horizontal.Y = 0f;
        if (horizontal.LengthSquared() > 1e-4f)
        {
            horizontal = Vector3.Normalize(horizontal);
            worker.Yaw = MathF.Atan2(horizontal.X, horizontal.Z);
        }

        float smoothing = 1f - MathF.Exp(-9f * dt);
        Vector3 previousVelocity = worker.SmoothedVelocity;
        worker.SmoothedVelocity = Vector3.Lerp(worker.SmoothedVelocity, velocity, smoothing);
        Vector3 acceleration = dt > 1e-5f
            ? (worker.SmoothedVelocity - previousVelocity) / dt
            : Vector3.Zero;

        worker.Phase += dt * (worker.SmoothedVelocity.Length() > 0.15f ? 8.5f : 1.5f);
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.Yaw);
        Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);

        // PD hover spring for WorkerDrone visual body; CharacterVirtual keeps
        // owning ground collision and streamed terrain contact.
        int missingDriveModules = System.Numerics.BitOperations.PopCount(worker.DetachedModules & 0x0Fu);
        float targetHover = worker.IsQuadruped
            ? 0.72f
            : 1.12f - missingDriveModules * 0.075f;
        worker.DamageRoll += (Math.Clamp(worker.DamageRoll, -0.42f, 0.42f) - worker.DamageRoll) *
                             MathF.Min(1f, dt * 5f);
        float springError = targetHover - worker.HoverHeight;
        worker.HoverVelocity += (springError * 32f - worker.HoverVelocity * 11.5f) * dt;
        worker.HoverHeight = Math.Clamp(
            worker.HoverHeight + worker.HoverVelocity * dt,
            worker.IsQuadruped ? 0.48f : 0.82f,
            worker.IsQuadruped ? 1.05f : 1.48f);
        worker.DisplayPosition = position + Vector3.UnitY * worker.HoverHeight;

        float forwardAcceleration = Vector3.Dot(acceleration, forward);
        worker.NozzleTilt = Math.Clamp(-forwardAcceleration * 0.035f, -0.32f, 0.42f);
        worker.SensorYaw = MathF.Sin(worker.Phase * 0.17f) * 0.28f;
        if (!worker.IsQuadruped)
            return;

        float stride = worker.SmoothedVelocity.Length() > 0.15f ? 0.12f : 0.025f;
        const float upperLength = 0.47f;
        const float lowerLength = 0.47f;
        Vector3 hipBase = position + Vector3.UnitY * 0.18f;

        Vector3 frontLeftHip = hipBase + right * 0.34f + forward * 0.34f;
        Vector3 frontRightHip = hipBase - right * 0.34f + forward * 0.34f;
        Vector3 rearLeftHip = hipBase + right * 0.34f - forward * 0.34f;
        Vector3 rearRightHip = hipBase - right * 0.34f - forward * 0.34f;

        Vector3 frontLeftTarget = position + right * 0.42f + forward * (0.40f + MathF.Sin(worker.Phase) * stride) - Vector3.UnitY * 0.52f;
        Vector3 frontRightTarget = position - right * 0.42f + forward * (0.40f + MathF.Sin(worker.Phase + MathF.PI) * stride) - Vector3.UnitY * 0.52f;
        Vector3 rearLeftTarget = position + right * 0.42f - forward * (0.40f - MathF.Sin(worker.Phase + MathF.PI) * stride) - Vector3.UnitY * 0.52f;
        Vector3 rearRightTarget = position - right * 0.42f - forward * (0.40f - MathF.Sin(worker.Phase) * stride) - Vector3.UnitY * 0.52f;

        worker.FrontLeftFoot = ResolveFoot(frontLeftTarget);
        worker.FrontRightFoot = ResolveFoot(frontRightTarget);
        worker.RearLeftFoot = ResolveFoot(rearLeftTarget);
        worker.RearRightFoot = ResolveFoot(rearRightTarget);
        worker.FrontLeftKnee = SolveTwoBone(frontLeftHip, worker.FrontLeftFoot, upperLength, lowerLength, -right + forward * 0.25f);
        worker.FrontRightKnee = SolveTwoBone(frontRightHip, worker.FrontRightFoot, upperLength, lowerLength, right + forward * 0.25f);
        worker.RearLeftKnee = SolveTwoBone(rearLeftHip, worker.RearLeftFoot, upperLength, lowerLength, -right - forward * 0.25f);
        worker.RearRightKnee = SolveTwoBone(rearRightHip, worker.RearRightFoot, upperLength, lowerLength, right - forward * 0.25f);
    }

    private Vector3 ResolveFoot(Vector3 desired)
    {
        Vector3 rayOrigin = desired + Vector3.UnitY * 0.65f;
        return _physics.TryRaycastDown(rayOrigin, 1.35f, out Vector3 hit)
            ? hit + Vector3.UnitY * 0.04f
            : desired;
    }

    // Analytical two-bone IK: project the target onto the reachable annulus,
    // then use the law of cosines to determine the knee offset.
    private static Vector3 SolveTwoBone(
        Vector3 hip,
        Vector3 foot,
        float upperLength,
        float lowerLength,
        Vector3 bendDirection)
    {
        Vector3 delta = foot - hip;
        float rawDistance = delta.Length();
        if (rawDistance < 1e-4f)
            return (hip + foot) * 0.5f;

        float distance = Math.Clamp(
            rawDistance,
            MathF.Abs(upperLength - lowerLength) + 1e-3f,
            upperLength + lowerLength - 1e-3f);
        Vector3 direction = delta / rawDistance;
        float along = (upperLength * upperLength - lowerLength * lowerLength +
                       distance * distance) / (2f * distance);
        float height = MathF.Sqrt(MathF.Max(0f, upperLength * upperLength - along * along));
        Vector3 bend = bendDirection - direction * Vector3.Dot(bendDirection, direction);
        if (bend.LengthSquared() < 1e-5f)
            bend = Vector3.UnitZ - direction * Vector3.Dot(Vector3.UnitZ, direction);
        bend = Vector3.Normalize(bend);
        return hip + direction * along + bend * height;
    }

    public int CollectRenderInstances(Span<EntityRenderData> destination, ModelAssetCatalog models)
    {
        int count = 0;
        for (int i = 0; i < _drones.Count; i++)
        {
            Drone worker = _drones[i];
            if (destination.Length - count < 30)
                break;
            if (worker.IsQuadruped)
                AppendQuadruped(worker, models, destination, ref count);
            else
                AppendWorkerDrone(worker, models, destination, ref count);
        }
        return count;
    }

    private static void AppendWorkerDrone(Drone worker, ModelAssetCatalog models, Span<EntityRenderData> output, ref int count)
    {
        Vector3 position = worker.DisplayPosition;
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.Yaw) *
                         Quaternion.CreateFromAxisAngle(Vector3.UnitZ, worker.DamageRoll);
        Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);
        Vector4 armor = new(0.32f, 0.37f, 0.39f, 1f);
        Vector4 darkArmor = new(0.055f, 0.075f, 0.085f, 1f);
        Vector4 safety = new(0.96f, 0.42f, 0.08f, 1f);
        Vector4 optics = new(0.12f, 0.82f, 0.92f, 1f);

        bool anyRotorDetached = (worker.DetachedModules & 0x0Fu) != 0;
        if (!anyRotorDetached && models.TryGetMeshType("cesiumdrone", out int importedDrone))
            AddInstance(output, ref count, position, yaw, new Vector3(0.72f, 0.56f, 0.72f),
                Vector4.One, worker.Id, 0, importedDrone);
        else
        {
            AddInstance(output, ref count, position, yaw, new Vector3(0.56f, 0.16f, 0.48f), armor, worker.Id, 0);
            AddInstance(output, ref count, position + Vector3.UnitY * 0.16f, yaw,
                new Vector3(0.34f, 0.16f, 0.30f), darkArmor, worker.Id, 1);
        }

        for (int side = 0; side < 2; side++)
        for (int fore = 0; fore < 2; fore++)
        {
            float sx = side == 0 ? -1f : 1f;
            float sz = fore == 0 ? -1f : 1f;
            Vector3 pod = position + right * (sx * 0.58f) + forward * (sz * 0.46f);
            uint node = (uint)(3 + side * 2 + fore);
            int module = side * 2 + fore;
            uint bit = 1u << module;
            if ((worker.DetachedModules & bit) != 0)
            {
                AddSparks(output, ref count, pod, worker.Id, node + 30);
                continue;
            }

            AddInstance(output, ref count, pod, yaw, new Vector3(0.19f, 0.13f, 0.22f), darkArmor, worker.Id, node);
            AddInstance(output, ref count, pod + Vector3.UnitY * 0.09f, yaw,
                new Vector3(0.15f, 0.055f, 0.16f), safety, worker.Id, node + 4);
            Vector3 nozzleDirection = Vector3.Normalize(-Vector3.UnitY + forward * worker.NozzleTilt);
            Quaternion nozzleRotation = RotationFromUp(nozzleDirection);
            Vector3 nozzleCenter = pod + nozzleDirection * 0.17f - Vector3.UnitY * 0.01f;
            AddInstance(output, ref count, nozzleCenter, nozzleRotation,
                new Vector3(0.105f, 0.18f, 0.105f), armor, worker.Id, node + 8,
                (int)BlueprintPrimitive.Cylinder);
            AddInstance(output, ref count, nozzleCenter + nozzleDirection * 0.13f, nozzleRotation,
                new Vector3(0.066f, 0.075f, 0.066f), optics, worker.Id, node + 12,
                (int)BlueprintPrimitive.Cylinder);
        }

        Vector3 sensor = position + Vector3.UnitY * 0.32f - forward * 0.04f;
        Quaternion sensorRotation = yaw * Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.SensorYaw);
        if ((worker.DetachedModules & (1u << 4)) == 0)
        {
            if (models.TryGetMeshType("scifihelmet", out int sensorMesh))
                AddInstance(output, ref count, sensor, sensorRotation,
                    new Vector3(0.16f, 0.13f, 0.17f), Vector4.One, worker.Id, 19, sensorMesh);
            else
                AddInstance(output, ref count, sensor, sensorRotation,
                    new Vector3(0.16f, 0.13f, 0.17f), darkArmor, worker.Id, 19,
                    (int)BlueprintPrimitive.Cylinder);
            AddInstance(output, ref count, sensor + Vector3.UnitY * 0.015f +
                        Vector3.Transform(Vector3.UnitZ, sensorRotation) * 0.12f,
                sensorRotation, new Vector3(0.085f, 0.055f, 0.035f), optics, worker.Id, 20);
        }
        else
            AddSparks(output, ref count, sensor, worker.Id, 49);

        Vector3 shoulder = position + right * 0.22f - forward * 0.12f - Vector3.UnitY * 0.12f;
        Vector3 elbow = shoulder + right * 0.15f + forward * 0.22f - Vector3.UnitY * 0.16f;
        Vector3 hand = elbow + forward * 0.16f - Vector3.UnitY * 0.10f;
        if ((worker.DetachedModules & (1u << 5)) == 0)
        {
            AppendSegment(output, ref count, shoulder, elbow, 0.075f, armor, worker.Id, 21);
            AddInstance(output, ref count, elbow, yaw, new Vector3(0.095f, 0.10f, 0.095f), safety, worker.Id, 22);
            AppendSegment(output, ref count, elbow, hand, 0.055f, darkArmor, worker.Id, 23);
            AddInstance(output, ref count, hand, yaw, new Vector3(0.065f, 0.055f, 0.075f), safety, worker.Id, 24);
        }
        else
            AddSparks(output, ref count, shoulder, worker.Id, 50);

        if (worker.Welding && (worker.DetachedModules & (1u << 5)) == 0)
        {
            AppendSegment(output, ref count, hand, worker.WeldPosition, 0.022f,
                new Vector4(0.12f, 0.72f, 1f, 1f), worker.Id, 25);
            AddInstance(output, ref count, worker.WeldPosition, yaw, new Vector3(0.07f),
                new Vector4(0.42f, 0.88f, 1f, 1f), worker.Id, 26);
            AddInstance(output, ref count, worker.WeldPosition + Vector3.UnitY * 0.06f, yaw,
                new Vector3(0.025f, 0.12f, 0.025f), new Vector4(1f, 0.54f, 0.12f, 1f), worker.Id, 27);
        }
    }

    private static void AppendQuadruped(Drone worker, ModelAssetCatalog models, Span<EntityRenderData> output, ref int count)
    {
        Vector3 position = worker.DisplayPosition;
        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.Yaw) *
                         Quaternion.CreateFromAxisAngle(Vector3.UnitZ, worker.DamageRoll);
        Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);
        Vector4 armor = new(0.28f, 0.33f, 0.36f, 1f);
        Vector4 darkArmor = new(0.045f, 0.06f, 0.07f, 1f);
        Vector4 cargo = new(0.48f, 0.40f, 0.29f, 1f);
        Vector4 optic = new(0.08f, 0.88f, 0.96f, 1f);

        AddInstance(output, ref count, position, yaw, new Vector3(0.48f, 0.20f, 0.62f), armor, worker.Id, 0);
        AddInstance(output, ref count, position + Vector3.UnitY * 0.21f - forward * 0.02f, yaw,
            new Vector3(0.36f, 0.17f, 0.44f), darkArmor, worker.Id, 1);
        if ((worker.DetachedModules & (1u << 5)) == 0)
            AddInstance(output, ref count, position + Vector3.UnitY * 0.36f - forward * 0.18f, yaw,
                new Vector3(0.30f, 0.17f, 0.32f), cargo, worker.Id, 2);
        else
            AddSparks(output, ref count, position + Vector3.UnitY * 0.36f - forward * 0.18f, worker.Id, 58);

        if ((worker.DetachedModules & (1u << 4)) == 0)
        {
            Vector3 sensorPosition = position + Vector3.UnitY * 0.50f - forward * 0.32f;
            if (models.TryGetMeshType("scifihelmet", out int sensorMesh))
                AddInstance(output, ref count, sensorPosition, yaw,
                    new Vector3(0.16f, 0.13f, 0.16f), Vector4.One, worker.Id, 3, sensorMesh);
            else
                AddInstance(output, ref count, sensorPosition, yaw,
                    new Vector3(0.16f, 0.13f, 0.16f), darkArmor, worker.Id, 3,
                    (int)BlueprintPrimitive.Cylinder);
            AddInstance(output, ref count, sensorPosition + Vector3.UnitY * 0.02f, yaw,
                new Vector3(0.085f, 0.045f, 0.05f), optic, worker.Id, 4);
        }
        else
            AddSparks(output, ref count, position + Vector3.UnitY * 0.50f - forward * 0.32f, worker.Id, 59);

        AppendQuadLegOrSparks(output, ref count, worker, 0,
            position - Vector3.UnitY * 0.54f + right * 0.34f + forward * 0.34f,
            worker.FrontLeftKnee, worker.FrontLeftFoot, armor, darkArmor, 8);
        AppendQuadLegOrSparks(output, ref count, worker, 1,
            position - Vector3.UnitY * 0.54f - right * 0.34f + forward * 0.34f,
            worker.FrontRightKnee, worker.FrontRightFoot, armor, darkArmor, 12);
        AppendQuadLegOrSparks(output, ref count, worker, 2,
            position - Vector3.UnitY * 0.54f + right * 0.34f - forward * 0.34f,
            worker.RearLeftKnee, worker.RearLeftFoot, armor, darkArmor, 16);
        AppendQuadLegOrSparks(output, ref count, worker, 3,
            position - Vector3.UnitY * 0.54f - right * 0.34f - forward * 0.34f,
            worker.RearRightKnee, worker.RearRightFoot, armor, darkArmor, 20);

        if (worker.Welding)
        {
            Vector3 tool = position + right * 0.48f - forward * 0.18f;
            AppendSegment(output, ref count, tool, worker.WeldPosition,
                0.022f, optic, worker.Id, 24);
        }
    }

    private static void AppendQuadLegOrSparks(
        Span<EntityRenderData> output,
        ref int count,
        Drone worker,
        int module,
        Vector3 hip,
        Vector3 knee,
        Vector3 foot,
        Vector4 armor,
        Vector4 darkArmor,
        uint node)
    {
        if ((worker.DetachedModules & (1u << module)) != 0)
        {
            AddSparks(output, ref count, foot, worker.Id, node + 30);
            return;
        }

        AppendHydraulicLeg(output, ref count, hip, knee, foot,
            armor, darkArmor, worker.Id, node);
    }

    private static void AppendSparks(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 position,
        int owner,
        uint node)
    {
        AddInstance(output, ref count, position, Quaternion.Identity,
            new Vector3(0.045f, 0.075f, 0.045f),
            new Vector4(1f, 0.34f, 0.055f, 1f), owner, node);
        AddInstance(output, ref count, position + Vector3.UnitY * 0.055f,
            Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f),
            new Vector3(0.025f, 0.085f, 0.025f),
            new Vector4(1f, 0.76f, 0.28f, 1f), owner, node + 1);
    }

    private static void AppendHydraulicLeg(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 hip,
        Vector3 knee,
        Vector3 foot,
        Vector4 armor,
        Vector4 darkArmor,
        int owner,
        uint node)
    {
        AppendSegment(output, ref count, hip, knee, 0.095f, armor, owner, node);
        AddInstance(output, ref count, knee, RotationFromUp(knee - hip),
            new Vector3(0.115f, 0.105f, 0.115f), darkArmor, owner, node + 1);
        AppendSegment(output, ref count, knee, foot, 0.075f, darkArmor, owner, node + 2);
        AddInstance(output, ref count, foot, Quaternion.Identity,
            new Vector3(0.14f, 0.055f, 0.18f), armor, owner, node + 3);
    }

    private static Vector3 FitMeshScale(Vector3 sourceSize, Vector3 targetSize) =>
        new(
            targetSize.X / MathF.Max(sourceSize.X, 1e-4f),
            targetSize.Y / MathF.Max(sourceSize.Y, 1e-4f),
            targetSize.Z / MathF.Max(sourceSize.Z, 1e-4f));

    private static void AppendImportedSegment(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 from,
        Vector3 to,
        Vector3 targetSize,
        int meshType,
        Vector3 sourceSize,
        Vector4 color,
        int owner,
        uint node)
    {
        Vector3 delta = to - from;
        float length = delta.Length();
        if (length < 0.015f || count >= output.Length)
            return;

        output[count++] = new EntityRenderData(
            (from + to) * 0.5f,
            RotationFromUp(delta / length),
            FitMeshScale(sourceSize, targetSize),
            color,
            meshType,
            0,
            unchecked((uint)owner),
            node);
    }

    private static void AppendSegment(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 from,
        Vector3 to,
        float radius,
        Vector4 color,
        int owner,
        uint node)
    {
        Vector3 delta = to - from;
        float length = delta.Length();
        if (length < 0.015f || count >= output.Length)
            return;
        Vector3 direction = delta / length;
        output[count++] = new EntityRenderData(
            (from + to) * 0.5f,
            RotationFromUp(direction),
            new Vector3(radius, length * 0.5f, radius),
            color,
            (int)BlueprintPrimitive.Capsule,
            0,
            unchecked((uint)owner),
            node);
    }

    private static void AddInstance(
        Span<EntityRenderData> output,
        ref int count,
        Vector3 position,
        Quaternion rotation,
        Vector3 scale,
        Vector4 color,
        int owner,
        uint node,
        int meshType = (int)BlueprintPrimitive.Box)
    {
        if (count >= output.Length)
            return;
        output[count++] = new EntityRenderData(
            position, rotation, scale, color, meshType, 0,
            unchecked((uint)owner), node);
    }

    private static Quaternion RotationFromUp(Vector3 direction)
    {
        Vector3 up = Vector3.UnitY;
        Vector3 target = direction.LengthSquared() > 1e-8f
            ? Vector3.Normalize(direction)
            : up;
        float dot = Vector3.Dot(up, target);
        if (dot > 0.9999f)
            return Quaternion.Identity;
        if (dot < -0.9999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        return Quaternion.CreateFromAxisAngle(
            Vector3.Normalize(Vector3.Cross(up, target)),
            MathF.Acos(Math.Clamp(dot, -1f, 1f)));
    }

    private static Vector3 ToVector3(float3 value) =>
        new(value.X, value.Y, value.Z);

    private void EnsureAlive() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int i = _drones.Count - 1; i >= 0; i--)
        {
            Drone worker = _drones[i];
            worker.Character.Dispose();
        }
        _drones.Clear();
    }
}
