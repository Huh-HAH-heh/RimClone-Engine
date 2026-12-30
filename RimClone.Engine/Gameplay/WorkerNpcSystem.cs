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

internal sealed class WorkerNpcSystem : IDisposable
{
    private const int MaximumWorkers = 3;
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

    private sealed class Worker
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
        public NpcVisualProfile Visual;
    }

    private readonly TerrainPhysicsWorld _physics;
    private readonly CubeGridSystem _grids;
    private readonly List<Worker> _workers = new(MaximumWorkers);
    private readonly PathFinder _pathFinder = new();
    private int _nextWorkerId;
    private bool _disposed;

    public WorkerNpcSystem(TerrainPhysicsWorld physics, CubeGridSystem grids)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        _grids = grids ?? throw new ArgumentNullException(nameof(grids));
    }

    public int Count => _workers.Count;

    public int Spawn(Vector3 surfacePosition, int count = 1)
    {
        EnsureAlive();
        int spawned = 0;
        int available = MaximumWorkers - _workers.Count;
        if (available <= 0)
            return 0;
        count = Math.Clamp(count, 1, available);

        for (int i = 0; i < count; i++)
        {
            Vector3 spawn = surfacePosition + new Vector3((i - (count - 1) * 0.5f) * 1.4f, 0f, -8f);
            _physics.EnsureTerrainCollidersAt(spawn, 14f, pinActorResident: true);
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

            var worker = new Worker
            {
                Id = workerId,
                Character = character,
                LastPinnedPosition = spawn,
                Yaw = 0f,
                Visual = profile,
                LeftFoot = spawn - Vector3.UnitY * 0.72f + Vector3.UnitX * (profile.HipWidth * 0.5f),
                RightFoot = spawn - Vector3.UnitY * 0.72f - Vector3.UnitX * (profile.HipWidth * 0.5f)
            };
            _workers.Add(worker);
            spawned++;
            TerrainDiagnostics.Npc($"NPC_SPAWNED id={worker.Id} position={spawn} " +
                $"controller=CharacterVirtual maxSlopeDeg=45 maxStep=0.6m");
        }

        return spawned;
    }

    public void Update(float deltaTime)
    {
        if (_disposed || _workers.Count == 0)
            return;

        float dt = Math.Clamp(deltaTime, 0f, 0.05f);
        _grids.RefreshTerrainSupport();

        for (int i = 0; i < _workers.Count; i++)
        {
            Worker worker = _workers[i];
            Vector3 position = ToVector3(worker.Character.GetPosition());
            if (Vector3.DistanceSquared(position, worker.LastPinnedPosition) >= 64f)
            {
                _physics.EnsureTerrainCollidersAt(position, 14f, pinActorResident: true);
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
                _physics.EnsureTerrainCollidersAt(task.WorldPosition, 14f, pinActorResident: true);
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
                        TerrainDiagnostics.Npc($"TASK_COMPLETED worker={worker.Id} grid={task.GridId} " +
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

    private void UpdatePose(Worker worker, float dt, Vector3 position, Vector3 velocity)
    {
        Vector3 horizontal = velocity;
        horizontal.Y = 0f;
        if (horizontal.LengthSquared() > 1e-4f)
        {
            horizontal = Vector3.Normalize(horizontal);
            worker.Yaw = MathF.Atan2(horizontal.X, horizontal.Z);
        }

        worker.Phase += dt * (worker.Speed > 0.15f ? 8.5f : 1.5f);
        float targetBob = worker.Speed > 0.15f ? MathF.Abs(MathF.Sin(worker.Phase * 2f)) * 0.045f : 0f;
        worker.BodyBobVelocity += (targetBob - worker.BodyBob) * 38f * dt;
        worker.BodyBobVelocity *= MathF.Exp(-10f * dt);
        worker.BodyBob += worker.BodyBobVelocity * dt;

        Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.Yaw);
        Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);
        NpcVisualProfile profile = worker.Visual;
        float hipY = 0.02f;
        float footDrop = Math.Clamp(
            profile.UpperLegLength + profile.LowerLegLength - 0.08f, 0.78f, 1.10f);
        Vector3 hipLeft = position + right * (profile.HipWidth * 0.5f) + Vector3.UnitY * hipY;
        Vector3 hipRight = position - right * (profile.HipWidth * 0.5f) + Vector3.UnitY * hipY;

        float stride = worker.Speed > 0.15f ? 0.16f + profile.FootLength * 0.30f : 0f;
        Vector3 leftTarget = position + right * (profile.HipWidth * 0.5f) +
            forward * (MathF.Sin(worker.Phase) * stride) - Vector3.UnitY * footDrop;
        Vector3 rightTarget = position - right * (profile.HipWidth * 0.5f) +
            forward * (MathF.Sin(worker.Phase + MathF.PI) * stride) - Vector3.UnitY * footDrop;
        worker.LeftFoot = ResolveFoot(leftTarget);
        worker.RightFoot = ResolveFoot(rightTarget);

        worker.LeftKnee = SolveTwoBone(
            hipLeft, worker.LeftFoot, profile.UpperLegLength, profile.LowerLegLength, -right);
        worker.RightKnee = SolveTwoBone(
            hipRight, worker.RightFoot, profile.UpperLegLength, profile.LowerLegLength, right);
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

    public int CollectRenderInstances(
        Span<EntityRenderData> destination,
        ModelAssetCatalog models)
    {
        int count = 0;
        for (int i = 0; i < _workers.Count; i++)
        {
            Worker worker = _workers[i];
            if (destination.Length - count < 30)
                break;

            Vector3 position = ToVector3(worker.Character.GetPosition());
            Quaternion yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, worker.Yaw);
            Vector3 right = Vector3.Transform(Vector3.UnitX, yaw);
            Vector3 forward = Vector3.Transform(Vector3.UnitZ, yaw);
            NpcVisualProfile profile = worker.Visual;

            if (models.TryGetNpcPartMesh("head", out int headMesh, out Vector3 headSize) &&
                models.TryGetNpcPartMesh("body", out int bodyMesh, out Vector3 bodySize) &&
                models.TryGetNpcPartMesh("arm", out int armMesh, out Vector3 armSize) &&
                models.TryGetNpcPartMesh("leg", out int legMesh, out Vector3 legSize))
            {
                float importedTorsoY = profile.Height * 0.56f - 0.72f + worker.BodyBob;
                float importedShoulderY = importedTorsoY + profile.TorsoHeight * 0.38f;
                float importedHeadY = profile.Height - 0.72f - profile.HeadScale * 0.15f;

                AddInstance(destination, ref count,
                    position + Vector3.UnitY * importedTorsoY,
                    yaw,
                    FitMeshScale(bodySize, new Vector3(
                        profile.TorsoWidth, profile.TorsoHeight, profile.TorsoDepth)),
                    Vector4.One, worker.Id, 2, bodyMesh);
                AddInstance(destination, ref count,
                    position + Vector3.UnitY * importedHeadY,
                    yaw,
                    FitMeshScale(headSize, new Vector3(
                        profile.HeadScale * 0.30f,
                        profile.HeadScale * 0.30f,
                        profile.HeadScale * 0.30f)),
                    Vector4.One, worker.Id, 7, headMesh);

                Vector3 importedShoulderLeft = position + right * (profile.ShoulderWidth * 0.5f) +
                    Vector3.UnitY * importedShoulderY;
                Vector3 importedShoulderRight = position - right * (profile.ShoulderWidth * 0.5f) +
                    Vector3.UnitY * importedShoulderY;
                Vector3 importedElbowLeft = importedShoulderLeft - right * (profile.UpperArmLength * 0.35f) -
                    Vector3.UnitY * (profile.UpperArmLength * 0.78f) + forward * 0.08f;
                Vector3 importedElbowRight = importedShoulderRight + right * (profile.UpperArmLength * 0.35f) -
                    Vector3.UnitY * (profile.UpperArmLength * 0.78f) + forward * 0.08f;
                Vector3 importedHandLeft = importedElbowLeft - right * (profile.LowerArmLength * 0.35f) -
                    Vector3.UnitY * (profile.LowerArmLength * 0.75f) + forward * 0.10f;
                Vector3 importedHandRight = importedElbowRight + right * (profile.LowerArmLength * 0.35f) -
                    Vector3.UnitY * (profile.LowerArmLength * 0.75f) + forward * 0.10f;

                AppendImportedSegment(destination, ref count, importedShoulderLeft, importedElbowLeft,
                    new Vector3(0.17f, profile.UpperArmLength, 0.17f),
                    armMesh, armSize, Vector4.One, worker.Id, 11);
                AppendImportedSegment(destination, ref count, importedElbowLeft, importedHandLeft,
                    new Vector3(0.14f, profile.LowerArmLength, 0.14f),
                    armMesh, armSize, Vector4.One, worker.Id, 12);
                AppendImportedSegment(destination, ref count, importedShoulderRight, importedElbowRight,
                    new Vector3(0.17f, profile.UpperArmLength, 0.17f),
                    armMesh, armSize, Vector4.One, worker.Id, 13);
                AppendImportedSegment(destination, ref count, importedElbowRight, importedHandRight,
                    new Vector3(0.14f, profile.LowerArmLength, 0.14f),
                    armMesh, armSize, Vector4.One, worker.Id, 14);

                Vector3 importedHipLeft = position + right * (profile.HipWidth * 0.5f) + Vector3.UnitY * 0.02f;
                Vector3 importedHipRight = position - right * (profile.HipWidth * 0.5f) + Vector3.UnitY * 0.02f;
                AppendImportedSegment(destination, ref count, importedHipLeft, worker.LeftKnee,
                    new Vector3(0.19f, profile.UpperLegLength, 0.19f),
                    legMesh, legSize, Vector4.One, worker.Id, 18);
                AppendImportedSegment(destination, ref count, worker.LeftKnee, worker.LeftFoot,
                    new Vector3(0.16f, profile.LowerLegLength, 0.16f),
                    legMesh, legSize, Vector4.One, worker.Id, 19);
                AppendImportedSegment(destination, ref count, importedHipRight, worker.RightKnee,
                    new Vector3(0.19f, profile.UpperLegLength, 0.19f),
                    legMesh, legSize, Vector4.One, worker.Id, 20);
                AppendImportedSegment(destination, ref count, worker.RightKnee, worker.RightFoot,
                    new Vector3(0.16f, profile.LowerLegLength, 0.16f),
                    legMesh, legSize, Vector4.One, worker.Id, 21);

                if (worker.Welding)
                    AppendSegment(destination, ref count, importedHandRight, worker.WeldPosition,
                        0.025f, new Vector4(0.92f, 0.54f, 0.18f, 1f), worker.Id, 26);
                continue;
            }

            if (models.TryGetMeshType("npc", out int npcMeshType))
            {
                // Imported NPC mesh has a 1.8 m normalized height and sole-level pivot.
                AddInstance(destination, ref count,
                    position - Vector3.UnitY * 0.72f,
                    yaw, Vector3.One, new Vector4(1f, 1f, 1f, 1f),
                    worker.Id, 0, npcMeshType);
                continue;
            }

            Vector4 armor = new(0.30f, 0.52f, 0.62f, 1f);
            Vector4 darkArmor = new(0.075f, 0.12f, 0.16f, 1f);
            Vector4 accent = new(0.92f, 0.54f, 0.18f, 1f);
            Vector4 optics = new(0.10f, 0.92f, 0.88f, 1f);
            float bob = worker.BodyBob;
            float torsoY = profile.Height * 0.56f - 0.72f + bob;
            float shoulderY = torsoY + profile.TorsoHeight * 0.38f;
            float headY = profile.Height - 0.72f - profile.HeadScale * 0.15f;

            // Pelvis, abdomen, armored torso, chest plate, backpack and reactor.
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (profile.Height * 0.28f - 0.72f + bob),
                yaw, new Vector3(profile.HipWidth * 0.54f, 0.12f, 0.13f),
                darkArmor, worker.Id, 0);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (torsoY - 0.16f),
                yaw, new Vector3(profile.TorsoWidth * 0.39f, profile.TorsoHeight * 0.22f, profile.TorsoDepth * 0.45f),
                armor, worker.Id, 1);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * torsoY,
                yaw, new Vector3(profile.TorsoWidth * 0.5f, profile.TorsoHeight * 0.36f, profile.TorsoDepth * 0.5f),
                armor, worker.Id, 2);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * torsoY + forward * (profile.TorsoDepth * 0.52f),
                yaw, new Vector3(profile.TorsoWidth * 0.38f, profile.TorsoHeight * 0.20f, 0.035f),
                darkArmor, worker.Id, 3);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (torsoY + 0.03f) - forward * (profile.TorsoDepth * 0.57f),
                yaw, new Vector3(profile.TorsoWidth * 0.34f, profile.TorsoHeight * 0.44f, 0.11f),
                darkArmor, worker.Id, 4);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (torsoY + 0.04f) - forward * 0.17f,
                yaw, new Vector3(0.075f, 0.10f, 0.075f),
                optics, worker.Id, 5);

            // Neck, helmet shell and emissive visor.
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (headY - profile.HeadScale * 0.14f),
                yaw, new Vector3(0.075f, 0.09f, 0.075f),
                darkArmor, worker.Id, 6);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * headY,
                yaw, new Vector3(0.14f * profile.HeadScale, 0.15f * profile.HeadScale, 0.13f * profile.HeadScale),
                armor, worker.Id, 7);
            AddInstance(destination, ref count,
                position + Vector3.UnitY * (headY - 0.015f) + forward * 0.115f,
                yaw, new Vector3(0.105f * profile.HeadScale, 0.045f * profile.HeadScale, 0.025f),
                optics, worker.Id, 8);

            Vector3 shoulderLeft = position + right * (profile.ShoulderWidth * 0.5f) +
                Vector3.UnitY * shoulderY;
            Vector3 shoulderRight = position - right * (profile.ShoulderWidth * 0.5f) +
                Vector3.UnitY * shoulderY;
            Vector3 elbowLeft = shoulderLeft - right * (profile.UpperArmLength * 0.35f) -
                Vector3.UnitY * (profile.UpperArmLength * 0.78f) + forward * 0.08f;
            Vector3 elbowRight = shoulderRight + right * (profile.UpperArmLength * 0.35f) -
                Vector3.UnitY * (profile.UpperArmLength * 0.78f) + forward * 0.08f;
            Vector3 handLeft = elbowLeft - right * (profile.LowerArmLength * 0.35f) -
                Vector3.UnitY * (profile.LowerArmLength * 0.75f) + forward * 0.10f;
            Vector3 handRight = elbowRight + right * (profile.LowerArmLength * 0.35f) -
                Vector3.UnitY * (profile.LowerArmLength * 0.75f) + forward * 0.10f;

            // Shoulder pads, articulated upper/lower arms, gloves and welder tool.
            AddInstance(destination, ref count, shoulderLeft, yaw,
                new Vector3(0.13f, 0.14f, 0.14f), darkArmor, worker.Id, 9);
            AddInstance(destination, ref count, shoulderRight, yaw,
                new Vector3(0.13f, 0.14f, 0.14f), darkArmor, worker.Id, 10);
            AppendSegment(destination, ref count, shoulderLeft, elbowLeft,
                0.095f, armor, worker.Id, 11);
            AppendSegment(destination, ref count, elbowLeft, handLeft,
                0.075f, darkArmor, worker.Id, 12);
            AppendSegment(destination, ref count, shoulderRight, elbowRight,
                0.095f, armor, worker.Id, 13);
            AppendSegment(destination, ref count, elbowRight, handRight,
                0.075f, darkArmor, worker.Id, 14);
            AddInstance(destination, ref count, handLeft, yaw,
                new Vector3(0.075f, 0.065f, 0.09f), darkArmor, worker.Id, 15);
            AddInstance(destination, ref count, handRight, yaw,
                new Vector3(0.075f, 0.065f, 0.09f), darkArmor, worker.Id, 16);
            AppendSegment(destination, ref count, handRight,
                handRight + forward * 0.18f - Vector3.UnitY * 0.035f,
                0.035f, accent, worker.Id, 17);

            // Upper/lower legs follow the same 2-Bone IK targets used by the gait.
            Vector3 hipLeft = position + right * (profile.HipWidth * 0.5f) + Vector3.UnitY * 0.02f;
            Vector3 hipRight = position - right * (profile.HipWidth * 0.5f) + Vector3.UnitY * 0.02f;
            AppendSegment(destination, ref count, hipLeft, worker.LeftKnee,
                0.105f, armor, worker.Id, 18);
            AppendSegment(destination, ref count, worker.LeftKnee, worker.LeftFoot,
                0.085f, darkArmor, worker.Id, 19);
            AppendSegment(destination, ref count, hipRight, worker.RightKnee,
                0.105f, armor, worker.Id, 20);
            AppendSegment(destination, ref count, worker.RightKnee, worker.RightFoot,
                0.085f, darkArmor, worker.Id, 21);
            AddInstance(destination, ref count, worker.LeftKnee, yaw,
                new Vector3(0.095f, 0.09f, 0.095f), accent, worker.Id, 22);
            AddInstance(destination, ref count, worker.RightKnee, yaw,
                new Vector3(0.095f, 0.09f, 0.095f), accent, worker.Id, 23);
            AppendSegment(destination, ref count,
                worker.LeftFoot - forward * profile.FootLength * 0.25f,
                worker.LeftFoot + forward * profile.FootLength * 0.75f,
                0.075f, armor, worker.Id, 24);
            AppendSegment(destination, ref count,
                worker.RightFoot - forward * profile.FootLength * 0.25f,
                worker.RightFoot + forward * profile.FootLength * 0.75f,
                0.075f, armor, worker.Id, 25);

            if (worker.Welding)
                AppendSegment(destination, ref count, handRight, worker.WeldPosition,
                    0.025f, accent, worker.Id, 26);
        }

        return count;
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
        for (int i = _workers.Count - 1; i >= 0; i--)
        {
            Worker worker = _workers[i];
            worker.Character.Dispose();
        }
        _workers.Clear();
    }
}
