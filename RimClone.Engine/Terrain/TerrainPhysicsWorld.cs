using System.Numerics;

using Brutal.JoltApi;
using Brutal.Numerics;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Simulation;

using RimClone.Camera.Core;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Owns Jolt and the camera-local static terrain collision window.
/// Density extraction and MeshShape cooking run one chunk at a time on a worker;
/// body-interface changes and simulation remain on the frame thread.
/// </summary>
internal sealed class TerrainPhysicsWorld : IDisposable
{
    public const int ChunkSizeMeters = 16;
    public const int HorizontalChunkRadius = 2;
    private const int TilesPerChunkAxis = ChunkSizeMeters / TerrainGrid.RenderTileCells;
    private const ushort StaticTerrainLayer = 0;
    private const ushort DynamicObjectLayer = 1;
    private const float FixedStep = 1f / 60f;
    private const int MaximumSubStepsPerFrame = 4;
    private const int MaximumTestBodies = 48;

    private readonly TerrainWorldData _world;
    private readonly TempAllocatorImpl _tempAllocator;
    private readonly JobSystemThreadPool _jobSystem;
    private readonly BroadPhaseLayerInterfaceTable _broadPhaseLayers;
    private readonly ObjectLayerPairFilterTable _objectLayerPairFilter;
    private readonly ObjectVsBroadPhaseLayerFilterTable _broadPhaseFilter;
    private readonly PhysicsSystem _physicsSystem;
    private readonly BodyInterface _bodyInterface;

    private readonly Dictionary<TerrainPhysicsChunkCoord, TerrainCollider> _terrainBodies = new(256);
    private HashSet<TerrainPhysicsChunkCoord> _desiredChunks = new();
    private HashSet<TerrainPhysicsChunkCoord> _nextDesiredChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _queuedChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _dirtyChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _queuedDirtyChunks = new();
    private readonly PriorityQueue<TerrainPhysicsChunkCoord, int> _dirtyPriorityQueue = new();
    private readonly Dictionary<TerrainPhysicsChunkCoord, TerrainSampleBounds> _dirtyEditBounds = new();
    private readonly Dictionary<TerrainPhysicsChunkCoord, long> _dirtySourceVersions = new();
    private readonly Queue<TerrainSampleBounds> _completedColliderEdits = new();
    private readonly Queue<TerrainPhysicsChunkCoord> _buildQueue = new();
    private readonly List<TestBody> _testBodies = new(16);
    private readonly HashSet<TerrainPhysicsChunkCoord> _groundCheckResidentChunks = new(32);
    private readonly HashSet<TerrainPhysicsChunkCoord> _actorResidentChunks = new(128);
    private readonly HashSet<uint> _blueprintBodies = new();
    private readonly HashSet<uint> _staticBlueprintBodies = new();
    private readonly HashSet<uint> _gridBodies = new();
    private readonly HashSet<uint> _staticGridBodies = new();

    private Task<ChunkBuildResult>? _buildTask;
    private TerrainPhysicsChunkCoord _buildingChunk;
    private bool _hasBuildingChunk;
    private bool _hasFocus;
    private int _focusChunkX;
    private int _focusChunkZ;
    private int _lastWindowDynamicBodyCount = -1;
    private float _stepAccumulator;
    private bool _disposed;
    private bool _factoryCreated;
    private bool _typesRegistered;
    private bool _tempAllocatorCreated;
    private bool _jobSystemCreated;
    private bool _broadPhaseLayersCreated;
    private bool _objectLayerPairFilterCreated;
    private bool _broadPhaseFilterCreated;
    private bool _physicsSystemCreated;

    public int ActiveTerrainChunkCount => _terrainBodies.Count;
    public int ActiveRegionChunkCount => _desiredChunks.Count;
    public int PendingTerrainChunkCount =>
        _buildQueue.Count + (_buildTask is null ? 0 : 1);
    public int DynamicBodyCount => _testBodies.Count;
    public int TotalDynamicBodyCount => _testBodies.Count + _blueprintBodies.Count - _staticBlueprintBodies.Count;
    internal long TerrainSourceVersion => _world.Version;
    internal long TerrainColliderRevision => Interlocked.Read(ref _terrainColliderRevision);
    private long _terrainColliderRevision;

    internal bool TryDequeueColliderEdit(out TerrainSampleBounds editBounds)
    {
        if (_completedColliderEdits.TryDequeue(out editBounds))
            return true;
        editBounds = default;
        return false;
    }

    internal void GetWorldBounds(
        in TerrainSampleBounds sampleBounds,
        float paddingMeters,
        out Vector3 minimum,
        out Vector3 maximum)
    {
        float spacing = TerrainGrid.SampleSpacingMeters;
        Vector3 origin = _world.OriginMeters;
        Vector3 padding = new(Math.Max(0f, paddingMeters));
        minimum = origin + new Vector3(sampleBounds.MinX, sampleBounds.MinY, sampleBounds.MinZ) * spacing - padding;
        maximum = origin + new Vector3(sampleBounds.MaxX, sampleBounds.MaxY, sampleBounds.MaxZ) * spacing + padding;
    }
    public Vector3 Gravity => new(0f, -9.81f, 0f);

    public TerrainPhysicsWorld(TerrainWorldData world)
    {
        ArgumentNullException.ThrowIfNull(world);
        _world = world;

        BootTrace.Step("Jolt.RegisterDefaultAllocator BEGIN");
        Jolt.RegisterDefaultAllocator();
        BootTrace.Step("Jolt.RegisterDefaultAllocator DONE");

        BootTrace.Step("Jolt.Factory.Create BEGIN");
        Factory.Instance = Factory.Create();
        _factoryCreated = true;
        BootTrace.Step("Jolt.Factory.Create DONE");

        BootTrace.Step("Jolt.RegisterTypes BEGIN");
        Jolt.RegisterTypes();
        _typesRegistered = true;
        BootTrace.Step("Jolt.RegisterTypes DONE");

        try
        {
            BootTrace.Step("Jolt.TempAllocatorImpl.Create BEGIN");
            _tempAllocator = TempAllocatorImpl.Create(16 * 1024 * 1024);
            _tempAllocatorCreated = true;
            BootTrace.Step("Jolt.TempAllocatorImpl.Create DONE");

            BootTrace.Step("Jolt.JobSystemThreadPool.Create BEGIN");
            _jobSystem = JobSystemThreadPool.Create(
                2048, 8, Math.Clamp(Environment.ProcessorCount - 2, 1, 4));
            _jobSystemCreated = true;
            BootTrace.Step("Jolt.JobSystemThreadPool.Create DONE");

            BootTrace.Step("Jolt.BroadPhaseLayerInterfaceTable.Create BEGIN");
            _broadPhaseLayers = BroadPhaseLayerInterfaceTable.Create(2, 2);
            _broadPhaseLayersCreated = true;
            BootTrace.Step("Jolt.BroadPhaseLayerInterfaceTable.Create DONE");
            BootTrace.Step("Jolt.BroadPhaseLayerInterfaceTable.MapLayers BEGIN");
            _broadPhaseLayers.MapObjectToBroadPhaseLayer(StaticTerrainLayer, 0);
            _broadPhaseLayers.MapObjectToBroadPhaseLayer(DynamicObjectLayer, 1);
            BootTrace.Step("Jolt.BroadPhaseLayerInterfaceTable.MapLayers DONE");

            BootTrace.Step("Jolt.ObjectLayerPairFilterTable.Create BEGIN");
            _objectLayerPairFilter = ObjectLayerPairFilterTable.Create(2);
            _objectLayerPairFilterCreated = true;
            BootTrace.Step("Jolt.ObjectLayerPairFilterTable.Create DONE");
            BootTrace.Step("Jolt.ObjectLayerPairFilterTable.EnableCollision BEGIN");
            _objectLayerPairFilter.EnableCollision(StaticTerrainLayer, DynamicObjectLayer);
            _objectLayerPairFilter.EnableCollision(DynamicObjectLayer, DynamicObjectLayer);
            BootTrace.Step("Jolt.ObjectLayerPairFilterTable.EnableCollision DONE");

            BootTrace.Step("Jolt.ObjectVsBroadPhaseLayerFilterTable.Create BEGIN");
            _broadPhaseFilter = ObjectVsBroadPhaseLayerFilterTable.Create(
                _broadPhaseLayers, 2, _objectLayerPairFilter, 2);
            _broadPhaseFilterCreated = true;
            BootTrace.Step("Jolt.ObjectVsBroadPhaseLayerFilterTable.Create DONE");

            BootTrace.Step("Jolt.PhysicsSystem.Create BEGIN");
            _physicsSystem = PhysicsSystem.Create();
            _physicsSystemCreated = true;
            BootTrace.Step("Jolt.PhysicsSystem.Create DONE");

            BootTrace.Step("Jolt.PhysicsSystem.Init BEGIN");
            _physicsSystem.Init(
                4096, 0, 8192, 4096,
                _broadPhaseLayers, _broadPhaseFilter, _objectLayerPairFilter);
            BootTrace.Step("Jolt.PhysicsSystem.Init DONE");

            BootTrace.Step("Jolt.PhysicsSystem.SetGravity BEGIN");
            _physicsSystem.SetGravity(new float3(0f, -9.81f, 0f));
            BootTrace.Step("Jolt.PhysicsSystem.SetGravity DONE");
            _bodyInterface = _physicsSystem.GetBodyInterface();

            TerrainDiagnostics.Engine(
                $"PHYSICS_LAYER_FILTER_READY static={StaticTerrainLayer} dynamic={DynamicObjectLayer} " +
                "staticDynamic=true dynamicDynamic=true");
            TerrainDiagnostics.Engine(
                $"PHYSICS_COORDINATE_SPACE origin={_world.OriginMeters} " +
                $"size={_world.WidthMeters:0}x{_world.DepthMeters:0} chunk={ChunkSizeMeters}m");
            BootTrace.Step("Jolt.TerrainPhysicsWorld READY - PhysicsSystem.Init completed");
            TerrainDiagnostics.Engine(
                $"PHYSICS_JOLT_READY gravity={_physicsSystem.GetGravity()} " +
                $"chunk={ChunkSizeMeters}m radius={HorizontalChunkRadius} layers=StaticTerrain,DynamicObject");
        }
        catch
        {
            // Constructor failures are rare (native startup); release every successfully-created owner.
            CleanupNativeState();
            throw;
        }
    }

    public void Update(in CameraState camera, float deltaTime)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        RefreshDesiredChunks(camera.Target);
        CompleteChunkBuild();

        _stepAccumulator += Math.Clamp(deltaTime, 0f, 0.1f);
        int steps = 0;
        while (_stepAccumulator >= FixedStep && steps < MaximumSubStepsPerFrame)
        {
            _physicsSystem.Update(FixedStep, 1, _tempAllocator, _jobSystem);
            _stepAccumulator -= FixedStep;
            steps++;
        }

        // Drop excessive catch-up time rather than producing an unbounded hitch.
        if (steps == MaximumSubStepsPerFrame && _stepAccumulator >= FixedStep)
            _stepAccumulator = FixedStep;

        RecordGroundCheckBodies();
        StartNextChunkBuild();
    }

    public int MarkDirty(in TerrainSampleBounds changedBounds, long sourceVersion = 0)
    {
        if (_disposed || changedBounds.IsEmpty)
            return 0;

        // Collider rebuild margin must cross a 16 m chunk boundary even when
        // the brush touches it by only a few samples. Mesh halo remains owned by
        // TerrainChunkMesher; this 4 m margin selects every affected physics chunk.
        int haloSamples = Math.Max(TerrainGrid.MesherHalo,
            (int)MathF.Ceiling(4f / TerrainGrid.SampleSpacingMeters));
        TerrainSampleBounds meshBounds = changedBounds.Expand(haloSamples);
        int maxChunkX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxChunkY = (_world.HeightSamples - 2) / ChunkSizeMeters;
        int maxChunkZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        int minX = Math.Clamp(meshBounds.MinX / ChunkSizeMeters, 0, maxChunkX);
        int minY = Math.Clamp(meshBounds.MinY / ChunkSizeMeters, 0, maxChunkY);
        int minZ = Math.Clamp(meshBounds.MinZ / ChunkSizeMeters, 0, maxChunkZ);
        int maxX = Math.Clamp(meshBounds.MaxX / ChunkSizeMeters, 0, maxChunkX);
        int maxY = Math.Clamp(meshBounds.MaxY / ChunkSizeMeters, 0, maxChunkY);
        int maxZ = Math.Clamp(meshBounds.MaxZ / ChunkSizeMeters, 0, maxChunkZ);
        int dirtyChunkCount = 0;

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            var chunk = new TerrainPhysicsChunkCoord(x, y, z);
            if (!_desiredChunks.Contains(chunk))
                continue;
            dirtyChunkCount++;
            _dirtyEditBounds[chunk] = _dirtyEditBounds.TryGetValue(chunk, out TerrainSampleBounds previous)
                ? UnionBounds(previous, changedBounds)
                : changedBounds;
            if (sourceVersion > 0)
                _dirtySourceVersions[chunk] = _dirtySourceVersions.TryGetValue(chunk, out long oldVersion)
                    ? Math.Max(oldVersion, sourceVersion) : sourceVersion;

            if (_hasBuildingChunk && _buildingChunk == chunk)
                _dirtyChunks.Add(chunk);
            else
                QueueDirtyBuild(chunk);
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_DIRTY_EDIT version={sourceVersion} bounds={changedBounds} " +
            $"meshBounds={meshBounds} haloMeters={haloSamples * TerrainGrid.SampleSpacingMeters:0.###} " +
            $"priorityChunks={dirtyChunkCount}");
        return dirtyChunkCount;
    }

    private static TerrainSampleBounds UnionBounds(
        in TerrainSampleBounds a,
        in TerrainSampleBounds b) =>
        new(
            Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Min(a.MinZ, b.MinZ),
            Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY), Math.Max(a.MaxZ, b.MaxZ));

    public void SpawnTestPair(in CameraState camera)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Vector3 cameraOffset = new(
            -camera.Distance * MathF.Cos(camera.Pitch) * MathF.Sin(camera.Yaw),
            camera.Distance * MathF.Sin(camera.Pitch),
            camera.Distance * MathF.Cos(camera.Pitch) * MathF.Cos(camera.Yaw));
        Vector3 forward = Vector3.Normalize(-cameraOffset);
        Vector3 spawn = camera.Target + forward * 8f;
        float surfaceY = FindSurfaceHeight(spawn.X, spawn.Z);
        EnsureTerrainCollidersAt(new Vector3(spawn.X, surfaceY, spawn.Z), 3f);
        spawn.Y = Math.Max(spawn.Y, surfaceY + 10f);

        AddTestBody(
            TerrainPhysicsTestShape.Sphere,
            spawn + new Vector3(-1.25f, 1.0f, 0f),
            new Vector3(0.65f));
        AddTestBody(
            TerrainPhysicsTestShape.Box,
            spawn + new Vector3(1.25f, 2.25f, 0f),
            new Vector3(0.65f));

        TerrainDiagnostics.Engine(
            $"PHYSICS_TEST_BODIES_SPAWNED count={_testBodies.Count} position={spawn}");
    }

    public void SpawnGroundCheckCube(Vector3 surfacePosition)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(surfacePosition.X) ||
            !float.IsFinite(surfacePosition.Y) ||
            !float.IsFinite(surfacePosition.Z))
            throw new ArgumentOutOfRangeException(nameof(surfacePosition));

        // There is only one baseline drop body: replace the previous B-test cube.
        for (int i = _testBodies.Count - 1; i >= 0; i--)
            if (_testBodies[i].GroundCheck)
                RemoveTestBodyAt(i);
        _groundCheckResidentChunks.Clear();

        EnsureTerrainCollidersAt(surfacePosition, 32f, pinResident: true);

        Vector3 spawn = new(
            surfacePosition.X,
            surfacePosition.Y + 12f,
            surfacePosition.Z);
        AddTestBody(
            TerrainPhysicsTestShape.Box,
            spawn,
            Vector3.One,
            groundCheck: true);

        TerrainDiagnostics.Sim(
            $"CUBE_DROP_SPAWN bodyId={_testBodies[^1].BodyId} " +
            $"pos=<{spawn.X:0.###},{spawn.Y:0.###},{spawn.Z:0.###}> " +
            $"hitPosY={surfacePosition.Y:0.###} size=2x2x2 spawnOffsetY=12 " +
            $"colliderRadius=32m pinnedChunks={_groundCheckResidentChunks.Count} allowSleeping=true");
    }

    private void RecordGroundCheckBodies()
    {
        for (int i = 0; i < _testBodies.Count; i++)
        {
            TestBody body = _testBodies[i];
            if (!body.GroundCheck || body.TraceFinished)
                continue;

            bool sleeping = !_bodyInterface.IsActive(body.BodyId);
            int frameCount = body.TraceFrameCounter + 1;
            if (frameCount < 15 && !sleeping)
            {
                _testBodies[i] = body with { TraceFrameCounter = frameCount };
                continue;
            }

            _bodyInterface.GetPositionAndRotation(
                body.BodyId, out float3 rawPosition, out _);
            float3 velocity = _bodyInterface.GetLinearVelocity(body.BodyId);
            Vector3 position = new(rawPosition.X, rawPosition.Y, rawPosition.Z);
            float terrainSdfY = FindSurfaceHeightNear(position);
            float clearanceY = position.Y - body.HalfExtent.Y - terrainSdfY;

            TerrainDiagnostics.Sim(
                $"CUBE_DROP_TRACE bodyId={body.BodyId} " +
                $"pos=<{position.X:0.###},{position.Y:0.###},{position.Z:0.###}> " +
                $"terrainSdfY={terrainSdfY:0.###} clearanceY={clearanceY:0.###} " +
                $"isSleeping={sleeping} linearVelY={velocity.Y:0.###}");

            _testBodies[i] = body with
            {
                TraceFrameCounter = 0,
                TraceFinished = sleeping
            };
        }
    }

    public int CopyDebugBodies(Span<TerrainPhysicsDebugBody> destination)
    {
        int count = Math.Min(destination.Length, _testBodies.Count);
        for (int i = 0; i < count; i++)
        {
            TestBody body = _testBodies[i];
            _bodyInterface.GetPositionAndRotation(body.BodyId, out float3 position, out floatQuat rotation);
            destination[i] = new TerrainPhysicsDebugBody(
                new Vector3(position.X, position.Y, position.Z),
                new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W),
                body.Shape,
                body.HalfExtent);
        }
        return count;
    }

    internal int AppendRenderInstances(Span<EntityRenderData> destination, int startIndex)
    {
        if ((uint)startIndex > (uint)destination.Length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));

        int count = 0;
        for (int i = 0; i < _testBodies.Count && startIndex + count < destination.Length; i++)
        {
            TestBody body = _testBodies[i];
            _bodyInterface.GetPositionAndRotation(
                body.BodyId, out float3 rawPosition, out floatQuat rawRotation);

            Vector4 color = body.GroundCheck
                ? new Vector4(1f, 0.36f, 0.08f, 1f)
                : body.Shape == TerrainPhysicsTestShape.Box
                    ? new Vector4(0.92f, 0.76f, 0.24f, 1f)
                    : new Vector4(0.18f, 0.62f, 0.96f, 1f);

            destination[startIndex + count++] = new EntityRenderData(
                new Vector3(rawPosition.X, rawPosition.Y, rawPosition.Z),
                new Quaternion(rawRotation.X, rawRotation.Y, rawRotation.Z, rawRotation.W),
                body.HalfExtent,
                color,
                body.Shape == TerrainPhysicsTestShape.Sphere ? 1 : 0,
                0,
                body.BodyId,
                0);
        }

        return count;
    }

    private void RefreshDesiredChunks(Vector3 cameraFocus)
    {
        _nextDesiredChunks.Clear();
        AddDesiredWindow(cameraFocus, HorizontalChunkRadius, allVerticalChunks: true);

        // Static terrain must remain resident under every live dynamic body,
        // not just under the camera. Otherwise camera movement unloads the
        // colliders while Jolt bodies are still falling through that region.
        for (int i = 0; i < _testBodies.Count; i++)
            AddDynamicBodyWindow(_testBodies[i].BodyId);

        foreach (uint bodyId in _blueprintBodies)
        {
            if (_staticBlueprintBodies.Contains(bodyId))
                continue;
            AddDynamicBodyWindow(bodyId);
        }

        // CubeGrids are independent Jolt bodies. They used to be counted in
        // diagnostics but were not included in the terrain residency window.
        foreach (uint bodyId in _gridBodies)
        {
            if (_staticGridBodies.Contains(bodyId))
                continue;
            AddDynamicBodyWindow(bodyId);
        }

        foreach (TerrainPhysicsChunkCoord pinned in _groundCheckResidentChunks)
            _nextDesiredChunks.Add(pinned);
        foreach (TerrainPhysicsChunkCoord pinned in _actorResidentChunks)
            _nextDesiredChunks.Add(pinned);

        Vector3 origin = _world.OriginMeters;
        int centerX = WorldToChunkX(cameraFocus.X, origin);
        int centerZ = WorldToChunkZ(cameraFocus.Z, origin);
        int dynamicBodyCount = _testBodies.Count + _blueprintBodies.Count + _gridBodies.Count;
        bool changed = !_hasFocus || centerX != _focusChunkX || centerZ != _focusChunkZ ||
                       dynamicBodyCount != _lastWindowDynamicBodyCount ||
                       _desiredChunks.Count != _nextDesiredChunks.Count;

        if (!changed)
        {
            foreach (TerrainPhysicsChunkCoord chunk in _desiredChunks)
            {
                if (_nextDesiredChunks.Contains(chunk))
                    continue;
                changed = true;
                break;
            }
        }

        HashSet<TerrainPhysicsChunkCoord> previous = _desiredChunks;
        _desiredChunks = _nextDesiredChunks;
        _nextDesiredChunks = previous;
        _nextDesiredChunks.Clear();

        _hasFocus = true;
        _focusChunkX = centerX;
        _focusChunkZ = centerZ;
        _lastWindowDynamicBodyCount = dynamicBodyCount;

        foreach (TerrainPhysicsChunkCoord chunk in _desiredChunks)
        {
            if (!_terrainBodies.ContainsKey(chunk))
                QueueBuild(chunk);
        }

        List<TerrainPhysicsChunkCoord>? removed = null;
        foreach (TerrainPhysicsChunkCoord chunk in _terrainBodies.Keys)
        {
            if (_desiredChunks.Contains(chunk))
                continue;
            (removed ??= new List<TerrainPhysicsChunkCoord>()).Add(chunk);
        }

        if (removed is not null)
        {
            foreach (TerrainPhysicsChunkCoord chunk in removed)
                RemoveTerrainBody(chunk);
        }

        if (changed)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_WINDOW center=({_focusChunkX},{_focusChunkZ}) " +
                $"cameraRadius={HorizontalChunkRadius} dynamicBodies={dynamicBodyCount} " +
                $"desired={_desiredChunks.Count} resident={_terrainBodies.Count}");
        }
    }

    private void AddDynamicBodyWindow(uint bodyId)
    {
        // Jolt marks sleeping bodies inactive. Pin only live dynamic bodies;
        // they carry the simulation frontier and need terrain in a 16 m radius.
        if (!_bodyInterface.IsActive(bodyId))
            return;

        _bodyInterface.GetPositionAndRotation(bodyId, out float3 rawPosition, out _);
        AddDesiredWindow(
            new Vector3(rawPosition.X, rawPosition.Y, rawPosition.Z),
            horizontalRadiusChunks: 1,
            allVerticalChunks: false);
    }

    private void AddDesiredWindow(
        Vector3 focus,
        int horizontalRadiusChunks,
        bool allVerticalChunks)
    {
        Vector3 origin = _world.OriginMeters;
        int maxChunkX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxChunkY = (_world.HeightSamples - 2) / ChunkSizeMeters;
        int maxChunkZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        int centerX = WorldToChunkX(focus.X, origin);
        int centerY = Math.Clamp(
            (int)MathF.Floor((focus.Y - origin.Y) / ChunkSizeMeters), 0, maxChunkY);
        int centerZ = WorldToChunkZ(focus.Z, origin);

        int minY = allVerticalChunks ? 0 : Math.Max(0, centerY - 1);
        int maxY = allVerticalChunks ? maxChunkY : Math.Min(maxChunkY, centerY + 1);
        for (int z = Math.Max(0, centerZ - horizontalRadiusChunks);
             z <= Math.Min(maxChunkZ, centerZ + horizontalRadiusChunks); z++)
        for (int x = Math.Max(0, centerX - horizontalRadiusChunks);
             x <= Math.Min(maxChunkX, centerX + horizontalRadiusChunks); x++)
        for (int y = minY; y <= maxY; y++)
            _nextDesiredChunks.Add(new TerrainPhysicsChunkCoord(x, y, z));
    }

    private void QueueBuild(TerrainPhysicsChunkCoord chunk)
    {
        if (!_desiredChunks.Contains(chunk))
            return;
        if (_dirtyEditBounds.ContainsKey(chunk))
        {
            QueueDirtyBuild(chunk);
            return;
        }
        if (_terrainBodies.ContainsKey(chunk) ||
            (_hasBuildingChunk && _buildingChunk == chunk) ||
            _queuedDirtyChunks.Contains(chunk) ||
            !_queuedChunks.Add(chunk))
            return;
        _buildQueue.Enqueue(chunk);
    }

    private void QueueDirtyBuild(TerrainPhysicsChunkCoord chunk)
    {
        if (!_desiredChunks.Contains(chunk))
            return;
        if (_hasBuildingChunk && _buildingChunk == chunk)
        {
            _dirtyChunks.Add(chunk);
            return;
        }
        if (!_queuedDirtyChunks.Add(chunk))
            return;
        int priority = Math.Abs(chunk.X - _focusChunkX) + Math.Abs(chunk.Z - _focusChunkZ);
        _queuedChunks.Remove(chunk);
        _dirtyPriorityQueue.Enqueue(chunk, priority);
    }

    private void StartNextChunkBuild()
    {
        if (_buildTask is not null)
            return;
        while (true)
        {
            TerrainPhysicsChunkCoord chunk;
            if (_dirtyPriorityQueue.TryDequeue(out TerrainPhysicsChunkCoord dirtyChunk, out _))
            {
                if (!_queuedDirtyChunks.Remove(dirtyChunk))
                    continue;
                if (!_desiredChunks.Contains(dirtyChunk))
                {
                    _dirtyEditBounds.Remove(dirtyChunk);
                    _dirtySourceVersions.Remove(dirtyChunk);
                    continue;
                }
                chunk = dirtyChunk;
            }
            else if (_buildQueue.TryDequeue(out TerrainPhysicsChunkCoord normalChunk))
            {
                _queuedChunks.Remove(normalChunk);
                if (!_desiredChunks.Contains(normalChunk) ||
                    _terrainBodies.ContainsKey(normalChunk) ||
                    _queuedDirtyChunks.Contains(normalChunk))
                    continue;
                chunk = normalChunk;
            }
            else return;

            TerrainDensitySnapshot snapshot = _world.CaptureDensitySnapshot();
            _buildingChunk = chunk;
            _hasBuildingChunk = true;
            _buildTask = Task.Run(() => BuildChunk(snapshot, chunk));
            return;
        }
    }

    private void CompleteChunkBuild()
    {
        if (_buildTask is not { IsCompleted: true } completed)
            return;
        _buildTask = null;
        _hasBuildingChunk = false;

        ChunkBuildResult result;
        try { result = completed.GetAwaiter().GetResult(); }
        catch (Exception exception)
        {
            TerrainDiagnostics.Engine($"PHYSICS_CHUNK_BUILD_FAILED chunk={_buildingChunk} error={exception}");
            if (_dirtyEditBounds.ContainsKey(_buildingChunk)) QueueDirtyBuild(_buildingChunk);
            else QueueBuild(_buildingChunk);
            return;
        }

        bool dirtiedDuringBuild = _dirtyChunks.Remove(result.Coordinate);
        bool hasEdit = _dirtyEditBounds.TryGetValue(result.Coordinate, out TerrainSampleBounds editBounds);
        bool staleVersion = hasEdit &&
            _dirtySourceVersions.TryGetValue(result.Coordinate, out long requestedVersion) &&
            result.SourceVersion < requestedVersion;
        if (dirtiedDuringBuild || staleVersion || !_desiredChunks.Contains(result.Coordinate))
        {
            result.Dispose();
            if (_desiredChunks.Contains(result.Coordinate))
            {
                if (_dirtyEditBounds.ContainsKey(result.Coordinate)) QueueDirtyBuild(result.Coordinate);
                else QueueBuild(result.Coordinate);
            }
            return;
        }

        bool installed = InstallChunkBuildResult(
            result, hasEdit ? editBounds : default);
        if (!installed)
        {
            if (_desiredChunks.Contains(result.Coordinate))
            {
                if (_dirtyEditBounds.ContainsKey(result.Coordinate))
                    QueueDirtyBuild(result.Coordinate);
                else
                    QueueBuild(result.Coordinate);
            }
            return;
        }

        if (hasEdit)
        {
            _dirtyEditBounds.Remove(result.Coordinate);
            _dirtySourceVersions.Remove(result.Coordinate);
            _completedColliderEdits.Enqueue(editBounds);
        }
    }

    private bool InstallChunkBuildResult(ChunkBuildResult result, in TerrainSampleBounds editBounds)
    {
        bool hadExisting = _terrainBodies.ContainsKey(result.Coordinate);
        uint newlyCreatedBodyId = uint.MaxValue;
        bool newlyCreatedBodyRegistered = false;

        try
        {
            if (hadExisting)
                RemoveTerrainBody(result.Coordinate);

            if (!result.HasShape || result.TriangleCount <= 0)
            {
                result.Dispose();
                ActivateBodiesForChunk(result.Coordinate, 4f);
            }
            else
            {
                Vector3 origin = ChunkWorldOrigin(result.Coordinate);
                using var settings = BodyCreationSettings.Create(
                    result.Shape,
                    new float3(origin.X, origin.Y, origin.Z),
                    floatQuat.Identity,
                    MotionType.Static,
                    StaticTerrainLayer);

                // Recreate the static body instead of mutating a live Body's shape.
                // This makes Jolt remove the old BroadPhase bounds and contact pairs.
                newlyCreatedBodyId = _bodyInterface.CreateAndAddBody(
                    settings, Activation.DontActivate);
                if (newlyCreatedBodyId == uint.MaxValue)
                    throw new InvalidOperationException("Jolt could not allocate a static terrain body.");

                // Wake dynamic bodies intersecting the updated chunk immediately
                // after the new static body has entered the BroadPhase.
                ActivateBodiesForChunk(result.Coordinate, 4f);

                _terrainBodies.Add(
                    result.Coordinate,
                    new TerrainCollider(newlyCreatedBodyId, result.Shape, result.TriangleCount));
                newlyCreatedBodyRegistered = true;
                result.MarkShapeTransferred();
            }

            if (!editBounds.IsEmpty)
                Interlocked.Increment(ref _terrainColliderRevision);

            TerrainDiagnostics.Engine(
                $"PHYSICS_CHUNK_INSTALLED chunk={result.Coordinate} triangles={result.TriangleCount} " +
                $"bodyUpdated={(hadExisting ? "RemoveAndCreate" : result.HasShape ? "Create" : "Remove")} " +
                $"ccd=LinearCast sourceVersion={result.SourceVersion} resident={_terrainBodies.Count}");
            return true;
        }
        catch (Exception exception)
        {
            if (newlyCreatedBodyId != uint.MaxValue)
            {
                if (newlyCreatedBodyRegistered)
                {
                    _terrainBodies.Remove(result.Coordinate);
                    result.Shape.Dispose();
                }
                _bodyInterface.RemoveBody(newlyCreatedBodyId);
                _bodyInterface.DestroyBody(newlyCreatedBodyId);
            }

            result.Dispose();
            TerrainDiagnostics.Engine(
                $"PHYSICS_CHUNK_INSTALL_FAILED chunk={result.Coordinate} error={exception}");
            return false;
        }
    }

    private void ActivateBodiesForChunk(
        TerrainPhysicsChunkCoord chunk,
        float paddingMeters)
    {
        Vector3 origin = ChunkWorldOrigin(chunk);
        Vector3 padding = new(Math.Max(0f, paddingMeters));
        Vector3 minimum = origin - padding;
        Vector3 maximum = origin + new Vector3(ChunkSizeMeters) + padding;
        AABox box = AABox.Create(
            new float3(minimum.X, minimum.Y, minimum.Z),
            new float3(maximum.X, maximum.Y, maximum.Z));
        _bodyInterface.ActivateBodiesInAABox(in box, default, default);
        TerrainDiagnostics.Engine(
            $"PHYSICS_CHUNK_ACTIVATION chunk={chunk} boundsMin={minimum} boundsMax={maximum} " +
            $"paddingMeters={Math.Max(0f, paddingMeters):0.###}");
    }

    private ChunkBuildResult BuildChunk(
        TerrainDensitySnapshot source,
        TerrainPhysicsChunkCoord chunk)
    {
        Vector3 chunkOrigin = ChunkWorldOrigin(chunk);
        var vertices = new List<float3>(1024);
        var triangles = new List<IndexedTriangle>(2048);

        for (int z = 0; z < TilesPerChunkAxis; z++)
        for (int y = 0; y < TilesPerChunkAxis; y++)
        for (int x = 0; x < TilesPerChunkAxis; x++)
        {
            var tile = new TerrainChunkCoord(
                chunk.X * TilesPerChunkAxis + x,
                chunk.Y * TilesPerChunkAxis + y,
                chunk.Z * TilesPerChunkAxis + z);
            TerrainSurfacePacket? packet = TerrainChunkMesher.Build(source, tile);
            if (packet is null || packet.Indices.Length == 0)
                continue;

            uint firstVertex = (uint)vertices.Count;
            // TerrainChunkMesher winds every triangle toward air (outward from
            // positive density). Preserve this order for Jolt's triangle mesh.
            foreach (Vector3 point in packet.Positions)
            {
                vertices.Add(new float3(
                    point.X - chunkOrigin.X,
                    point.Y - chunkOrigin.Y,
                    point.Z - chunkOrigin.Z));
            }

            for (int i = 0; i < packet.Indices.Length; i += 3)
            {
                uint_3 triangleIndices = default;
                triangleIndices[0] = firstVertex + packet.Indices[i];
                triangleIndices[1] = firstVertex + packet.Indices[i + 1];
                triangleIndices[2] = firstVertex + packet.Indices[i + 2];
                triangles.Add(new IndexedTriangle
                {
                    Idx = triangleIndices,
                    MaterialIndex = 0,
                    UserData = 0
                });
            }
        }

        if (triangles.Count == 0)
            return new ChunkBuildResult(chunk, source.Version, default, 0, false);

        using MeshShapeSettings shapeSettings = MeshShapeSettings.Create(
            vertices.ToArray(),
            triangles.ToArray(),
            ReadOnlySpan<PhysicsMaterial>.Empty);
        Shape shape = shapeSettings.CreateShape();
        return new ChunkBuildResult(chunk, source.Version, shape, triangles.Count, true);
    }

    private void AddTestBody(
        TerrainPhysicsTestShape shapeKind,
        Vector3 position,
        Vector3 halfExtent,
        bool groundCheck = false)
    {
        while (_testBodies.Count >= MaximumTestBodies)
            RemoveTestBodyAt(0);

        Shape shape;
        if (shapeKind == TerrainPhysicsTestShape.Sphere)
        {
            using var shapeSettings = SphereShapeSettings.Create(halfExtent.X);
            shape = shapeSettings.CreateShape();
        }
        else
        {
            using var shapeSettings = BoxShapeSettings.Create(
                new float3(halfExtent.X, halfExtent.Y, halfExtent.Z), 0.05f, default);
            shape = shapeSettings.CreateShape();
        }

        try
        {
            using var settings = BodyCreationSettings.Create(
                shape,
                new float3(position.X, position.Y, position.Z),
                floatQuat.Identity,
                MotionType.Dynamic,
                DynamicObjectLayer);
            settings.SetAllowSleeping(true);
            settings.SetMotionQuality(MotionQuality.LinearCast);
            uint bodyId = _bodyInterface.CreateAndAddBody(settings, Activation.Activate);
            if (bodyId == uint.MaxValue)
                throw new InvalidOperationException("Jolt could not allocate a test body.");

            _testBodies.Add(new TestBody(bodyId, shape, shapeKind, halfExtent, groundCheck));
        }
        catch
        {
            shape.Dispose();
            throw;
        }
    }


    // Gameplay grids share one mutable Jolt compound per rigid CubeGrid. Mutations
    // are performed under a body write lock and followed by NotifyShapeChanged.
    internal MutableCompoundShape CreateGridShape(
        ReadOnlySpan<Vector3> localCenters,
        ReadOnlySpan<bool> wedgeBlocks,
        ReadOnlySpan<Quaternion> localRotations,
        ReadOnlySpan<Vector3> perBlockHalfExtents,
        Vector3 halfExtents)
    {
        if (localCenters.IsEmpty)
            throw new ArgumentException("A CubeGrid needs at least one block.", nameof(localCenters));
        if (wedgeBlocks.Length != localCenters.Length ||
            localRotations.Length != localCenters.Length ||
            perBlockHalfExtents.Length != localCenters.Length)
            throw new ArgumentException("CubeGrid collider metadata must match its block count.");

        MutableCompoundShape compound = MutableCompoundShape.Create();
        try
        {
            for (int i = 0; i < localCenters.Length; i++)
            {
                Vector3 blockHalf = perBlockHalfExtents[i];
                if (blockHalf.X <= 0f || blockHalf.Y <= 0f || blockHalf.Z <= 0f ||
                    !float.IsFinite(blockHalf.X) || !float.IsFinite(blockHalf.Y) || !float.IsFinite(blockHalf.Z))
                    blockHalf = halfExtents;

                Shape child;
                if (wedgeBlocks[i])
                {
                    Span<float3> points = stackalloc float3[6]
                    {
                        new(-blockHalf.X, -blockHalf.Y, -blockHalf.Z),
                        new(-blockHalf.X, -blockHalf.Y, blockHalf.Z),
                        new(-blockHalf.X, blockHalf.Y, blockHalf.Z),
                        new(blockHalf.X, -blockHalf.Y, -blockHalf.Z),
                        new(blockHalf.X, -blockHalf.Y, blockHalf.Z),
                        new(blockHalf.X, blockHalf.Y, blockHalf.Z)
                    };
                    using var settings = ConvexHullShapeSettings.Create(points, 0.035f, default);
                    child = settings.CreateShape();
                }
                else
                {
                    using var settings = BoxShapeSettings.Create(
                        new float3(blockHalf.X, blockHalf.Y, blockHalf.Z), 0.035f, default);
                    child = settings.CreateShape();
                }

                try
                {
                    if (child.IsNull())
                        throw new InvalidOperationException($"Jolt returned a null CubeGrid child shape at index {i}.");
                    Vector3 center = localCenters[i];
                    Quaternion rotation = Quaternion.Normalize(localRotations[i]);
                    compound.AddShape(
                        new float3(center.X, center.Y, center.Z),
                        new floatQuat(rotation.X, rotation.Y, rotation.Z, rotation.W),
                        child,
                        checked((uint)i));
                }
                finally { child.Dispose(); }
            }
            return compound;
        }
        catch
        {
            compound.Dispose();
            throw;
        }
    }

    internal uint CreateGridBody(
        MutableCompoundShape compound,
        int blockCount,
        Vector3 position,
        Quaternion rotation,
        MotionType motionType)
    {
        if (compound.IsNull())
            throw new ArgumentException("CubeGrid compound shape is null.", nameof(compound));

        bool isStatic = motionType == MotionType.Static;
        ushort layer = isStatic ? StaticTerrainLayer : DynamicObjectLayer;
        Quaternion q = Quaternion.Normalize(rotation);
        using var settings = BodyCreationSettings.Create(
            (Shape)compound,
            new float3(position.X, position.Y, position.Z),
            new floatQuat(q.X, q.Y, q.Z, q.W),
            motionType,
            layer);
        settings.SetAllowSleeping(true);
        settings.SetAllowedDOFs(AllowedDOFs.All);
        if (!isStatic)
            settings.SetMotionQuality(MotionQuality.LinearCast);
        // Grids may switch Static <-> Dynamic as SDF support changes.
        settings.SetAllowDynamicOrKinematic(true);

        using (MassProperties mass = settings.GetMassProperties())
        {
            mass.ScaleToMass(MathF.Max(1f, blockCount * 12f));
            settings.SetOverrideMassProperties(OverrideMassProperties.CalculateInertia);
            settings.SetMassPropertiesOverride(mass);
        }

        uint bodyId = _bodyInterface.CreateAndAddBody(
            settings,
            isStatic ? Activation.DontActivate : Activation.Activate);
        if (bodyId == uint.MaxValue)
            return uint.MaxValue;

        _gridBodies.Add(bodyId);
        if (isStatic)
            _staticGridBodies.Add(bodyId);

        TerrainDiagnostics.Grid($"GRID_BODY_CREATED body={bodyId} blocks={blockCount} motion={motionType} " +
            "allowSleeping=true");
        return bodyId;
    }

    internal uint AddGridSubShape(
        uint bodyId,
        MutableCompoundShape compound,
        Vector3 localCenter,
        Vector3 halfExtents,
        uint userData)
    {
        float3 previousCenterOfMass;
        uint index;
        using (BodyLockWrite bodyLock = BodyLockWrite.Create(
                   _physicsSystem.GetBodyLockInterface(), bodyId))
        {
            if (!bodyLock.Succeeded())
                throw new InvalidOperationException($"Could not lock CubeGrid body {bodyId}.");

            Body body = bodyLock.GetBody();
            using Shape previousShape = body.GetShape();
            previousCenterOfMass = previousShape.GetCenterOfMass();

            using var settings = BoxShapeSettings.Create(
                new float3(halfExtents.X, halfExtents.Y, halfExtents.Z), 0.035f, default);
            using Shape child = settings.CreateShape();
            index = compound.AddShape(
                new float3(localCenter.X, localCenter.Y, localCenter.Z),
                floatQuat.Identity,
                child,
                userData);
        }

        _bodyInterface.NotifyShapeChanged(
            bodyId, previousCenterOfMass, true, Activation.Activate);
        return index;
    }

    internal bool RemoveGridSubShape(
        uint bodyId,
        MutableCompoundShape compound,
        uint subShapeIndex)
    {
        float3 previousCenterOfMass;
        Activation activation = _staticGridBodies.Contains(bodyId)
            ? Activation.DontActivate
            : Activation.Activate;
        using (BodyLockWrite bodyLock = BodyLockWrite.Create(
                   _physicsSystem.GetBodyLockInterface(), bodyId))
        {
            if (!bodyLock.Succeeded())
                return false;

            Body body = bodyLock.GetBody();
            using Shape previousShape = body.GetShape();
            previousCenterOfMass = previousShape.GetCenterOfMass();
            compound.RemoveShape(subShapeIndex);
        }

        _bodyInterface.NotifyShapeChanged(
            bodyId, previousCenterOfMass, true, activation);
        return true;
    }

    internal bool SetGridBodyDynamic(uint bodyId)
    {
        if (!_staticGridBodies.Remove(bodyId))
            return false;
        _bodyInterface.SetMotionType(bodyId, MotionType.Dynamic, Activation.Activate);
        _bodyInterface.SetObjectLayer(bodyId, DynamicObjectLayer);
        TerrainDiagnostics.Grid($"GRID_DETACHED body={bodyId} motion=Dynamic");
        return true;
    }

    internal bool TrySetGridBodyStatic(uint bodyId)
    {
        if (_staticGridBodies.Contains(bodyId))
            return false;

        using (BodyLockWrite bodyLock = BodyLockWrite.Create(
                   _physicsSystem.GetBodyLockInterface(), bodyId))
        {
            if (!bodyLock.Succeeded())
                return false;
            Body body = bodyLock.GetBody();
            float3 velocity = body.GetLinearVelocity();
            float3 angular = body.GetAngularVelocity();
            if (velocity.X * velocity.X + velocity.Y * velocity.Y +
                velocity.Z * velocity.Z > 0.04f ||
                angular.X * angular.X + angular.Y * angular.Y +
                angular.Z * angular.Z > 0.04f)
                return false;
        }

        _bodyInterface.SetMotionType(bodyId, MotionType.Static, Activation.DontActivate);
        _bodyInterface.SetObjectLayer(bodyId, StaticTerrainLayer);
        _staticGridBodies.Add(bodyId);
        TerrainDiagnostics.Grid($"GRID_LANDED body={bodyId} motion=Static");
        return true;
    }

    internal void ClearActorTerrainPins() => _actorResidentChunks.Clear();

    internal bool IsGridBodyStatic(uint bodyId) => _staticGridBodies.Contains(bodyId);

    internal void DestroyGridBody(uint bodyId, MutableCompoundShape compound)
    {
        if (_gridBodies.Remove(bodyId))
        {
            _staticGridBodies.Remove(bodyId);
            _bodyInterface.RemoveBody(bodyId);
            _bodyInterface.DestroyBody(bodyId);
        }
        compound.Dispose();
    }

    internal bool HasGridTerrainContact(
        ReadOnlySpan<Vector3> localCenters,
        Vector3 rootPosition,
        Quaternion rootRotation)
    {
        TerrainDensitySnapshot snapshot = _world.CaptureDensitySnapshot();
        Quaternion rotation = Quaternion.Normalize(rootRotation);
        Span<Vector2> samples = stackalloc Vector2[5];
        samples[0] = new Vector2(-0.85f, -0.85f);
        samples[1] = new Vector2(-0.85f, 0.85f);
        samples[2] = new Vector2(0.85f, -0.85f);
        samples[3] = new Vector2(0.85f, 0.85f);
        samples[4] = Vector2.Zero;

        for (int i = 0; i < localCenters.Length; i++)
        {
            Vector3 center = localCenters[i];
            for (int s = 0; s < samples.Length; s++)
            {
                Vector3 local = new(
                    center.X + samples[s].X,
                    center.Y - 1.04f,
                    center.Z + samples[s].Y);
                Vector3 world = rootPosition + Vector3.Transform(local, rotation);
                // Density is positive in solid and negative in air. Treat the
                // contact band and any overlap as support, but reject gaps > 0.2 m.
                if (SampleDensity(snapshot, world) >= -0.2f)
                    return true;
            }
        }

        return false;
    }

    internal CharacterVirtual CreateWorkerCharacter(Vector3 position)
    {
        using var capsuleSettings = CapsuleShapeSettings.Create(0.43f, 0.32f, default);
        using Shape capsule = capsuleSettings.CreateShape();
        using var settings = CharacterVirtualSettings.Create();
        settings.SetShape(capsule);
        settings.SetUp(new float3(0f, 1f, 0f));
        settings.SetMaxSlopeAngle(MathF.PI * 0.25f);
        settings.SetPredictiveContactDistance(0.08f);
        settings.SetCharacterPadding(0.02f);
        settings.SetPenetrationRecoverySpeed(1f);
        settings.SetMaxStrength(100f);

        CharacterVirtual character = CharacterVirtual.Create(
            settings,
            new float3(position.X, position.Y, position.Z),
            floatQuat.Identity,
            _physicsSystem);
        if (character.IsNull())
            throw new InvalidOperationException("Jolt could not create CharacterVirtual.");
        return character;
    }

    internal void UpdateWorkerCharacter(
        ref CharacterVirtual character,
        Vector3 horizontalVelocity,
        float deltaTime)
    {
        float3 velocity = character.GetLinearVelocity();
        if (character.IsSupported() && velocity.Y < 0f)
            velocity.Y = 0f;
        else
            velocity.Y += Gravity.Y * deltaTime;

        velocity.X = horizontalVelocity.X;
        velocity.Z = horizontalVelocity.Z;
        character.SetLinearVelocity(velocity);

        CharacterVirtual.ExtendedUpdateSettings settings = new()
        {
            StickToFloorStepDown = new float3(0f, -0.5f, 0f),
            WalkStairsStepUp = new float3(0f, 0.6f, 0f),
            WalkStairsMinStepForward = 0.02f,
            WalkStairsStepForwardTest = 0.15f,
            WalkStairsCosAngleForwardContact = MathF.Cos(75f * MathF.PI / 180f),
            WalkStairsStepDownExtra = new float3(0f, -0.1f, 0f)
        };
        character.ExtendedUpdate(
            deltaTime,
            new float3(Gravity.X, Gravity.Y, Gravity.Z),
            in settings,
            default,
            default,
            default,
            default,
            _tempAllocator);
    }

    internal bool TryRaycastDown(Vector3 origin, float distance, out Vector3 hitPosition)
    {
        RRayCast ray = new()
        {
            Origin = new float3(origin.X, origin.Y, origin.Z),
            Direction = new float3(0f, -distance, 0f)
        };
        RayCastResult hit = default;
        if (_physicsSystem.GetNarrowPhaseQuery().CastRay(in ray, ref hit))
        {
            hitPosition = origin + new Vector3(0f, -distance * hit.Fraction, 0f);
            return true;
        }

        hitPosition = default;
        return false;
    }

    internal MutableCompoundShape CreateMutableCompoundShape(
        EntityBlueprint blueprint,
        ReadOnlySpan<int> nodeIndices,
        out int[] shapeIndices)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        if (nodeIndices.IsEmpty)
            throw new ArgumentException("A compound shape must contain at least one child.", nameof(nodeIndices));

        if (!_physicsSystemCreated || _disposed)
            throw new InvalidOperationException("Jolt PhysicsSystem must be initialized before creating compound shapes.");

        var temporaryChildShapes = new Shape[nodeIndices.Length];
        int temporaryChildShapeCount = 0;
        MutableCompoundShape compound = default;
        shapeIndices = new int[blueprint.Nodes.Length];
        Array.Fill(shapeIndices, -1);

        try
        {
            BootTrace.Step($"Jolt.MutableCompoundShape.Create BEGIN nodes={nodeIndices.Length}");
            compound = MutableCompoundShape.Create();
            if (compound.IsNull())
                throw new InvalidOperationException("Jolt returned a null MutableCompoundShape.");
            BootTrace.Step("Jolt.MutableCompoundShape.Create DONE");

            for (int i = 0; i < nodeIndices.Length; i++)
            {
                int nodeIndex = nodeIndices[i];
                if ((uint)nodeIndex >= (uint)blueprint.Nodes.Length)
                    throw new ArgumentOutOfRangeException(nameof(nodeIndices));

                BlueprintNode node = blueprint.Nodes[nodeIndex];
                Vector3 scale = node.LocalTransform.Scale;
                float sx = MathF.Abs(node.Size.X * scale.X);
                float sy = MathF.Abs(node.Size.Y * scale.Y);
                float sz = MathF.Abs(node.Size.Z * scale.Z);
                Shape child;

                switch (node.Primitive)
                {
                    case BlueprintPrimitive.Box:
                    {
                        BootTrace.Step($"Jolt.BoxShapeSettings.Create BEGIN node={nodeIndex}");
                        using var settings = BoxShapeSettings.Create(
                            new float3(sx, sy, sz), 0.035f, default);
                        BootTrace.Step($"Jolt.BoxShapeSettings.Create DONE node={nodeIndex}");
                        BootTrace.Step($"Jolt.BoxShapeSettings.CreateShape BEGIN node={nodeIndex}");
                        child = settings.CreateShape();
                        if (child.IsNull())
                            throw new InvalidOperationException($"Jolt returned a null BoxShape at node {nodeIndex}.");
                        BootTrace.Step($"Jolt.BoxShapeSettings.CreateShape DONE node={nodeIndex}");
                        break;
                    }
                    case BlueprintPrimitive.Capsule:
                    {
                        float radius = MathF.Max(sx, sz);
                        BootTrace.Step($"Jolt.CapsuleShapeSettings.Create BEGIN node={nodeIndex}");
                        using var settings = CapsuleShapeSettings.Create(
                            MathF.Max(0f, sy - radius), radius, default);
                        BootTrace.Step($"Jolt.CapsuleShapeSettings.Create DONE node={nodeIndex}");
                        BootTrace.Step($"Jolt.CapsuleShapeSettings.CreateShape BEGIN node={nodeIndex}");
                        child = settings.CreateShape();
                        if (child.IsNull())
                            throw new InvalidOperationException($"Jolt returned a null CapsuleShape at node {nodeIndex}.");
                        BootTrace.Step($"Jolt.CapsuleShapeSettings.CreateShape DONE node={nodeIndex}");
                        break;
                    }
                    case BlueprintPrimitive.Cylinder:
                    {
                        BootTrace.Step($"Jolt.CylinderShapeSettings.Create BEGIN node={nodeIndex}");
                        using var settings = CylinderShapeSettings.Create(
                            sy, MathF.Max(sx, sz), 0.035f, default);
                        BootTrace.Step($"Jolt.CylinderShapeSettings.Create DONE node={nodeIndex}");
                        BootTrace.Step($"Jolt.CylinderShapeSettings.CreateShape BEGIN node={nodeIndex}");
                        child = settings.CreateShape();
                        if (child.IsNull())
                            throw new InvalidOperationException($"Jolt returned a null CylinderShape at node {nodeIndex}.");
                        BootTrace.Step($"Jolt.CylinderShapeSettings.CreateShape DONE node={nodeIndex}");
                        break;
                    }
                    case BlueprintPrimitive.Wedge:
                    {
                        Span<float3> points = stackalloc float3[6]
                        {
                            new(-sx, -sy, -sz), new(-sx, -sy, sz), new(-sx, sy, sz),
                            new(sx, -sy, -sz), new(sx, -sy, sz), new(sx, sy, sz)
                        };
                        using var settings = ConvexHullShapeSettings.Create(points, 0.035f, default);
                        child = settings.CreateShape();
                        if (child.IsNull())
                            throw new InvalidOperationException($"Jolt returned a null WedgeShape at node {nodeIndex}.");
                        break;
                    }
                    default:
                        throw new ArgumentOutOfRangeException(nameof(node.Primitive));
                }

                // AddShape stores a RefConst<Shape> in Jolt. Keep each temporary
                // handle alive until every child has been attached, then release
                // the temporary references once the compound owns its references.
                temporaryChildShapes[temporaryChildShapeCount++] = child;
                BootTrace.Step($"Jolt.ShapeHandle.Retained node={nodeIndex} retained={temporaryChildShapeCount}");

                Quaternion localRotation = Quaternion.Normalize(node.LocalTransform.Rotation);
                BootTrace.Step($"Jolt.MutableCompoundShape.AddShape BEGIN node={nodeIndex}");
                uint shapeIndex = compound.AddShape(
                    new float3(node.LocalTransform.Position.X,
                        node.LocalTransform.Position.Y,
                        node.LocalTransform.Position.Z),
                    new floatQuat(localRotation.X, localRotation.Y,
                        localRotation.Z, localRotation.W),
                    child,
                    checked((uint)nodeIndex));
                shapeIndices[nodeIndex] = checked((int)shapeIndex);
                BootTrace.Step($"Jolt.MutableCompoundShape.AddShape DONE node={nodeIndex} shapeIndex={shapeIndex}");
            }

            BootTrace.Step($"Jolt.MutableCompoundShape.Assembly DONE children={temporaryChildShapeCount}");
            return compound;
        }
        catch
        {
            if (!compound.IsNull())
            {
                BootTrace.Step("Jolt.MutableCompoundShape.Dispose PARTIAL BEGIN");
                compound.Dispose();
                BootTrace.Step("Jolt.MutableCompoundShape.Dispose PARTIAL DONE");
            }
            throw;
        }
        finally
        {
            for (int i = 0; i < temporaryChildShapeCount; i++)
            {
                Shape child = temporaryChildShapes[i];
                BootTrace.Step($"Jolt.ChildShape.ReleaseTemporaryReference BEGIN index={i}");
                child.Dispose();
                BootTrace.Step($"Jolt.ChildShape.ReleaseTemporaryReference DONE index={i}");
            }
        }
    }

    internal uint CreateDynamicCompoundBody(
        MutableCompoundShape compound,
        EntityBlueprint blueprint,
        ReadOnlySpan<int> nodeIndices,
        Vector3 position,
        Quaternion rotation,
        MotionType motionType = MotionType.Dynamic,
        bool restrictUpright = false)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        float totalMass = 0f;
        for (int i = 0; i < nodeIndices.Length; i++)
            totalMass += blueprint.Nodes[nodeIndices[i]].Mass;

        bool isStatic = motionType == MotionType.Static;
        ushort objectLayer = isStatic ? StaticTerrainLayer : DynamicObjectLayer;
        AllowedDOFs allowedDofs = restrictUpright
            ? AllowedDOFs.TranslationX | AllowedDOFs.TranslationY |
              AllowedDOFs.TranslationZ | AllowedDOFs.RotationY
            : AllowedDOFs.All;
        Quaternion normalized = Quaternion.Normalize(rotation);
        BootTrace.Step(
            $"Jolt.BodyCreationSettings.Create BEGIN nodes={nodeIndices.Length} " +
            $"mass={totalMass:0.###} motion={motionType} dofs={allowedDofs}");
        using var settings = BodyCreationSettings.Create(
            (Shape)compound,
            new float3(position.X, position.Y, position.Z),
            new floatQuat(normalized.X, normalized.Y, normalized.Z, normalized.W),
            motionType,
            objectLayer);
        settings.SetAllowSleeping(true);
        settings.SetAllowedDOFs(allowedDofs);
        if (!isStatic)
            settings.SetMotionQuality(MotionQuality.LinearCast);
        if (isStatic)
        {
            // Jolt omits MotionProperties for static bodies by default. This
            // flag reserves them now so the same body can later become Dynamic.
            settings.SetAllowDynamicOrKinematic(true);
        }
        BootTrace.Step("Jolt.BodyCreationSettings.Create DONE");

        using (MassProperties massProperties = settings.GetMassProperties())
        {
            massProperties.ScaleToMass(MathF.Max(0.05f, totalMass));
            settings.SetOverrideMassProperties(OverrideMassProperties.CalculateInertia);
            settings.SetMassPropertiesOverride(massProperties);
        }

        BootTrace.Step("Jolt.BodyInterface.CreateAndAddBody BEGIN");
        uint bodyId = _bodyInterface.CreateAndAddBody(
            settings, isStatic ? Activation.DontActivate : Activation.Activate);
        BootTrace.Step($"Jolt.BodyInterface.CreateAndAddBody DONE bodyId={bodyId}");
        if (bodyId == uint.MaxValue)
            return uint.MaxValue;

        _blueprintBodies.Add(bodyId);
        if (isStatic)
            _staticBlueprintBodies.Add(bodyId);
        TerrainDiagnostics.Sim(
            $"GRID_BODY_CREATED body={bodyId} motion={motionType} " +
            $"anchorsDynamicCapable={isStatic} allowSleeping=true dofs={allowedDofs}");
        return bodyId;
    }

    internal bool IsStaticCompoundBody(uint bodyId) =>
        _staticBlueprintBodies.Contains(bodyId);

    internal bool SetCompoundBodyDynamic(uint bodyId)
    {
        if (!_staticBlueprintBodies.Contains(bodyId))
            return false;
        _bodyInterface.SetMotionType(bodyId, MotionType.Dynamic, Activation.Activate);
        _bodyInterface.SetObjectLayer(bodyId, DynamicObjectLayer);
        _staticBlueprintBodies.Remove(bodyId);
        return true;
    }

    internal void UnlockBodyRotation(uint bodyId)
    {
        using (BodyLockWrite bodyLock = BodyLockWrite.Create(
                   _physicsSystem.GetBodyLockInterface(), bodyId))
        {
            if (!bodyLock.Succeeded())
                return;
            Body body = bodyLock.GetBody();
            if (body.GetMotionType() != MotionType.Dynamic)
                return;

            using Shape shape = body.GetShape();
            using MassProperties massProperties = shape.GetMassProperties();
            MotionProperties motionProperties = body.GetMotionProperties();
            float inverseMass = motionProperties.GetInverseMass();
            if (inverseMass > 0f)
                massProperties.ScaleToMass(1f / inverseMass);
            motionProperties.SetMassProperties(AllowedDOFs.All, massProperties);
        }
        _bodyInterface.ActivateBody(bodyId);
        TerrainDiagnostics.Sim($"UNIT_DOF_UNLOCKED body={bodyId} dofs=All");
    }

    internal bool HasTerrainAnchorContact(
        EntityBlueprint blueprint,
        ReadOnlySpan<bool> activeNodes,
        Vector3 rootPosition,
        Quaternion rootRotation)
    {
        if (activeNodes.Length != blueprint.Nodes.Length)
            throw new ArgumentException("Active node map must match the blueprint.", nameof(activeNodes));

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        for (int nodeIndex = 0; nodeIndex < blueprint.Nodes.Length; nodeIndex++)
        {
            BlueprintNode node = blueprint.Nodes[nodeIndex];
            if (!activeNodes[nodeIndex] || !node.IsAnchor)
                continue;

            Vector3 nodeCenter = rootPosition +
                Vector3.Transform(node.LocalTransform.Position, rootRotation);
            Quaternion nodeRotation = Quaternion.Normalize(
                rootRotation * node.LocalTransform.Rotation);
            Vector3 half = new(
                MathF.Abs(node.Size.X * node.LocalTransform.Scale.X),
                MathF.Abs(node.Size.Y * node.LocalTransform.Scale.Y),
                MathF.Abs(node.Size.Z * node.LocalTransform.Scale.Z));

            // A 5x5 set samples the underside across the anchor face. Terrain
            // density is positive in solid and negative in air; -0.25 m is the
            // maximum permitted air-side gap for a voxel-welded anchor.
            for (int z = 0; z <= 4; z++)
            for (int x = 0; x <= 4; x++)
            {
                float u = x * 0.5f - 1f;
                float v = z * 0.5f - 1f;
                Vector3 local = new(
                    u * half.X,
                    -half.Y - 0.10f,
                    v * half.Z);
                Vector3 samplePosition = nodeCenter +
                    Vector3.Transform(local, nodeRotation);
                if (SampleDensity(source, samplePosition) >= -0.25f)
                    return true;
            }
        }
        return false;
    }

    private static float SampleDensity(TerrainDensitySnapshot source, Vector3 worldPosition)
    {
        Vector3 grid = (worldPosition - source.OriginMeters) /
                       TerrainGrid.SampleSpacingMeters;
        int x = (int)MathF.Floor(grid.X);
        int y = (int)MathF.Floor(grid.Y);
        int z = (int)MathF.Floor(grid.Z);
        float tx = grid.X - x;
        float ty = grid.Y - y;
        float tz = grid.Z - z;

        float d000 = source.GetDensity(x, y, z);
        float d100 = source.GetDensity(x + 1, y, z);
        float d010 = source.GetDensity(x, y + 1, z);
        float d110 = source.GetDensity(x + 1, y + 1, z);
        float d001 = source.GetDensity(x, y, z + 1);
        float d101 = source.GetDensity(x + 1, y, z + 1);
        float d011 = source.GetDensity(x, y + 1, z + 1);
        float d111 = source.GetDensity(x + 1, y + 1, z + 1);
        float z0 = Lerp(Lerp(d000, d100, tx), Lerp(d010, d110, tx), ty);
        float z1 = Lerp(Lerp(d001, d101, tx), Lerp(d011, d111, tx), ty);
        return Lerp(z0, z1, tz);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    internal bool RemoveCompoundSubShape(
        uint bodyId,
        MutableCompoundShape compound,
        uint subShapeIndex)
    {
        float3 previousCenterOfMass;
        Activation activation = Activation.DontActivate;
        using (BodyLockWrite bodyLock = BodyLockWrite.Create(
                   _physicsSystem.GetBodyLockInterface(), bodyId))
        {
            if (!bodyLock.Succeeded())
                return false;

            Body body = bodyLock.GetBody();
            // Static grids have no active island to wake. Dynamic grids and
            // fragments are activated after their compound topology changes.
            if (body.GetMotionType() == MotionType.Dynamic)
                activation = Activation.Activate;

            // Jolt needs the old local COM to preserve the body's world transform
            // when removing a child shifts the compound shape's center of mass.
            using Shape previousShape = body.GetShape();
            previousCenterOfMass = previousShape.GetCenterOfMass();
            compound.RemoveShape(subShapeIndex);
        }

        _bodyInterface.NotifyShapeChanged(
            bodyId, previousCenterOfMass, true, activation);
        return true;
    }

    internal void GetBodyTransform(
        uint bodyId,
        out Vector3 position,
        out Quaternion rotation)
    {
        // Jolt stores simulation state around COM internally, but this API returns
        // the original shape origin (Body::GetPosition), matching BodyCreationSettings.Position.
        // Do not apply Shape.GetCenterOfMass() again: that would double-offset the root.
        _bodyInterface.GetPositionAndRotation(bodyId, out float3 p, out floatQuat q);
        position = new Vector3(p.X, p.Y, p.Z);
        rotation = new Quaternion(q.X, q.Y, q.Z, q.W);
    }

    internal void ApplyBodyImpulse(uint bodyId, Vector3 impulse)
    {
        using BodyLockWrite bodyLock = BodyLockWrite.Create(
            _physicsSystem.GetBodyLockInterface(), bodyId);
        if (!bodyLock.Succeeded())
            return;
        Body body = bodyLock.GetBody();
        if (body.GetMotionType() != MotionType.Dynamic)
            return;
        body.AddImpulse(new float3(impulse.X, impulse.Y, impulse.Z));
    }

    internal void DestroyDynamicCompoundBody(uint bodyId, MutableCompoundShape compound)
    {
        _staticBlueprintBodies.Remove(bodyId);
        if (_blueprintBodies.Remove(bodyId))
        {
            BootTrace.Step($"Jolt.BodyInterface.RemoveBody BEGIN bodyId={bodyId}");
            _bodyInterface.RemoveBody(bodyId);
            BootTrace.Step($"Jolt.BodyInterface.RemoveBody DONE bodyId={bodyId}");
            BootTrace.Step($"Jolt.BodyInterface.DestroyBody BEGIN bodyId={bodyId}");
            _bodyInterface.DestroyBody(bodyId);
            BootTrace.Step($"Jolt.BodyInterface.DestroyBody DONE bodyId={bodyId}");
        }

        BootTrace.Step($"Jolt.MutableCompoundShape.Dispose BEGIN bodyId={bodyId}");
        compound.Dispose();
        BootTrace.Step($"Jolt.MutableCompoundShape.Dispose DONE bodyId={bodyId}");
    }

    internal void EnsureTerrainCollidersAt(
        Vector3 surfacePosition,
        float horizontalRadiusMeters,
        bool pinResident = false,
        bool pinActorResident = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(surfacePosition.X) ||
            !float.IsFinite(surfacePosition.Y) ||
            !float.IsFinite(surfacePosition.Z) ||
            !float.IsFinite(horizontalRadiusMeters) ||
            horizontalRadiusMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(surfacePosition));

        Vector3 origin = _world.OriginMeters;
        int maxChunkX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxChunkZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        int minX = Math.Clamp(
            (int)MathF.Floor((surfacePosition.X - horizontalRadiusMeters - origin.X) / ChunkSizeMeters),
            0, maxChunkX);
        int maxX = Math.Clamp(
            (int)MathF.Floor((surfacePosition.X + horizontalRadiusMeters - origin.X) / ChunkSizeMeters),
            0, maxChunkX);
        int minZ = Math.Clamp(
            (int)MathF.Floor((surfacePosition.Z - horizontalRadiusMeters - origin.Z) / ChunkSizeMeters),
            0, maxChunkZ);
        int maxZ = Math.Clamp(
            (int)MathF.Floor((surfacePosition.Z + horizontalRadiusMeters - origin.Z) / ChunkSizeMeters),
            0, maxChunkZ);

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        float radiusSquared = horizontalRadiusMeters * horizontalRadiusMeters;
        int columns = 0;
        int missingColumns = 0;
        bool centerColumnReady = false;
        int centerChunkX = WorldToChunkX(surfacePosition.X, origin);
        int centerChunkY = WorldToChunkY(surfacePosition.Y, origin);
        int centerChunkZ = WorldToChunkZ(surfacePosition.Z, origin);

        for (int z = minZ; z <= maxZ; z++)
        for (int x = minX; x <= maxX; x++)
        {
            float chunkMinX = origin.X + x * ChunkSizeMeters;
            float chunkMinZ = origin.Z + z * ChunkSizeMeters;
            float nearestX = Math.Clamp(surfacePosition.X, chunkMinX, chunkMinX + ChunkSizeMeters);
            float nearestZ = Math.Clamp(surfacePosition.Z, chunkMinZ, chunkMinZ + ChunkSizeMeters);
            float dx = nearestX - surfacePosition.X;
            float dz = nearestZ - surfacePosition.Z;
            if (dx * dx + dz * dz > radiusSquared)
                continue;

            columns++;
            float probeX = chunkMinX + ChunkSizeMeters * 0.5f;
            float probeZ = chunkMinZ + ChunkSizeMeters * 0.5f;
            float columnSurfaceY = FindSurfaceHeight(source, probeX, probeZ);
            int surfaceChunkY = WorldToChunkY(columnSurfaceY, origin);
            bool columnReady = false;
            int maxChunkY = (_world.HeightSamples - 2) / ChunkSizeMeters;

            // Install every non-empty layer in the surface band. The lower
            // layer owns some quads exactly on a 16 m boundary; retaining both
            // adjacent shapes prevents a false "resident" result at that seam.
            for (int candidate = 0; candidate < 3; candidate++)
            {
                int y = candidate switch
                {
                    0 => surfaceChunkY,
                    1 => surfaceChunkY - 1,
                    _ => surfaceChunkY + 1
                };
                if ((uint)y > (uint)maxChunkY)
                    continue;

                var chunk = new TerrainPhysicsChunkCoord(x, y, z);
                _desiredChunks.Add(chunk);
                if (!TryEnsureTerrainChunkResident(chunk))
                    continue;

                columnReady = true;
                if (pinResident)
                    _groundCheckResidentChunks.Add(chunk);
                if (pinActorResident)
                    _actorResidentChunks.Add(chunk);
            }

            if (!columnReady)
                missingColumns++;

            if (x == centerChunkX && z == centerChunkZ)
                centerColumnReady = columnReady;
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_SPAWN_SUPPORT position={surfacePosition} radius={horizontalRadiusMeters:0.##}m " +
            $"surfaceChunk=({centerChunkX},{centerChunkY},{centerChunkZ}) columns={columns} " +
            $"residentColumns={columns - missingColumns} missingColumns={missingColumns} " +
            $"pinnedChunks={_groundCheckResidentChunks.Count + _actorResidentChunks.Count} resident={_terrainBodies.Count}");

        if (!centerColumnReady)
            throw new InvalidOperationException(
                $"No Jolt terrain collider could be installed beneath spawn point {surfacePosition}.");
    }

    private bool TryEnsureTerrainChunkResident(TerrainPhysicsChunkCoord chunk)
    {
        if (_terrainBodies.ContainsKey(chunk))
            return true;

        _queuedChunks.Remove(chunk);
        ChunkBuildResult result;
        if (_hasBuildingChunk && _buildingChunk == chunk && _buildTask is { } buildingTask)
        {
            try
            {
                result = buildingTask.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                _buildTask = null;
                _hasBuildingChunk = false;
                TerrainDiagnostics.Engine(
                    $"PHYSICS_SPAWN_SUPPORT_BUILD_FAILED chunk={chunk} " +
                    $"error={exception.GetBaseException().Message}");
                return false;
            }

            _buildTask = null;
            _hasBuildingChunk = false;
        }
        else
        {
            try
            {
                TerrainDensitySnapshot snapshot = _world.CaptureDensitySnapshot();
                result = BuildChunk(snapshot, chunk);
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Engine(
                    $"PHYSICS_SPAWN_SUPPORT_BUILD_FAILED chunk={chunk} " +
                    $"error={exception.GetBaseException().Message}");
                return false;
            }
        }

        if (_dirtyChunks.Remove(chunk) || result.SourceVersion != _world.Version)
        {
            result.Dispose();
            try
            {
                result = BuildChunk(_world.CaptureDensitySnapshot(), chunk);
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Engine(
                    $"PHYSICS_SPAWN_SUPPORT_REBUILD_FAILED chunk={chunk} " +
                    $"error={exception.GetBaseException().Message}");
                return false;
            }
        }

        return InstallChunkBuildResult(result, TerrainSampleBounds.Empty);
    }

    internal float FindSurfaceHeightNear(Vector3 referencePosition)
    {
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        return FindSurfaceHeight(source, referencePosition.X, referencePosition.Z);
    }

    internal void FillSurfaceHeightField(
        float minX,
        float minZ,
        float spacing,
        int columns,
        int rows,
        Span<float> destination)
    {
        int required = checked(columns * rows);
        if (columns <= 0 || rows <= 0 || spacing <= 0f || destination.Length < required)
            throw new ArgumentOutOfRangeException(nameof(destination));

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        for (int x = 0; x < columns; x++)
        for (int z = 0; z < rows; z++)
            destination[x * rows + z] = FindSurfaceHeight(
                source,
                minX + x * spacing,
                minZ + z * spacing);
    }

    private float FindSurfaceHeight(float worldX, float worldZ)
    {
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        return FindSurfaceHeight(source, worldX, worldZ);
    }

    private static float FindSurfaceHeight(
        TerrainDensitySnapshot source,
        float worldX,
        float worldZ)
    {
        Vector3 origin = source.OriginMeters;
        float spacing = TerrainGrid.SampleSpacingMeters;
        float upperY = origin.Y + (source.HeightSamples - 1) * spacing;
        float upperDensity = SampleDensity(source, new Vector3(worldX, upperY, worldZ));

        // Use trilinear SDF samples at the requested XZ coordinate, then bisect
        // the air-to-solid crossing rather than snapping the query to a grid column.
        for (int y = source.HeightSamples - 2; y >= 0; y--)
        {
            float lowerY = origin.Y + y * spacing;
            float lowerDensity = SampleDensity(source, new Vector3(worldX, lowerY, worldZ));
            if (lowerDensity > 0f && upperDensity <= 0f)
            {
                float solidY = lowerY;
                float airY = upperY;
                for (int iteration = 0; iteration < 18; iteration++)
                {
                    float middleY = (solidY + airY) * 0.5f;
                    float middleDensity = SampleDensity(
                        source, new Vector3(worldX, middleY, worldZ));
                    if (middleDensity > 0f)
                        solidY = middleY;
                    else
                        airY = middleY;
                }

                return (solidY + airY) * 0.5f;
            }

            upperY = lowerY;
            upperDensity = lowerDensity;
        }

        return origin.Y;
    }

    private int WorldToChunkX(float worldX, Vector3 origin) =>
        Math.Clamp(
            (int)MathF.Floor((worldX - origin.X) / ChunkSizeMeters),
            0, (_world.WidthSamples - 2) / ChunkSizeMeters);

    private int WorldToChunkY(float worldY, Vector3 origin) =>
        Math.Clamp(
            (int)MathF.Floor((worldY - origin.Y) / ChunkSizeMeters),
            0, (_world.HeightSamples - 2) / ChunkSizeMeters);

    private int WorldToChunkZ(float worldZ, Vector3 origin) =>
        Math.Clamp(
            (int)MathF.Floor((worldZ - origin.Z) / ChunkSizeMeters),
            0, (_world.DepthSamples - 2) / ChunkSizeMeters);

    private Vector3 ChunkWorldOrigin(TerrainPhysicsChunkCoord chunk) =>
        _world.OriginMeters +
        new Vector3(chunk.X, chunk.Y, chunk.Z) * ChunkSizeMeters;

    private void RemoveTerrainBody(TerrainPhysicsChunkCoord chunk)
    {
        if (!_terrainBodies.Remove(chunk, out TerrainCollider collider))
            return;

        _bodyInterface.RemoveBody(collider.BodyId);
        _bodyInterface.DestroyBody(collider.BodyId);
        collider.Shape.Dispose();
    }

    private void RemoveTestBodyAt(int index)
    {
        TestBody body = _testBodies[index];
        if (body.GroundCheck)
            _groundCheckResidentChunks.Clear();
        _bodyInterface.RemoveBody(body.BodyId);
        _bodyInterface.DestroyBody(body.BodyId);
        body.ShapeHandle.Dispose();
        _testBodies.RemoveAt(index);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_buildTask is not null)
        {
            try
            {
                ChunkBuildResult result = _buildTask.GetAwaiter().GetResult();
                result.Dispose();
            }
            catch
            {
                // The worker's exception was already reported by the frame loop.
            }
            _buildTask = null;
        }

        foreach (TerrainPhysicsChunkCoord chunk in _terrainBodies.Keys.ToArray())
            RemoveTerrainBody(chunk);
        while (_testBodies.Count > 0)
            RemoveTestBodyAt(_testBodies.Count - 1);

        CleanupNativeState();
    }

    private void CleanupNativeState()
    {
        if (_physicsSystemCreated)
        {
            _physicsSystem.Dispose();
            _physicsSystemCreated = false;
        }
        if (_broadPhaseFilterCreated)
        {
            _broadPhaseFilter.Dispose();
            _broadPhaseFilterCreated = false;
        }
        if (_objectLayerPairFilterCreated)
        {
            _objectLayerPairFilter.Dispose();
            _objectLayerPairFilterCreated = false;
        }
        if (_broadPhaseLayersCreated)
        {
            _broadPhaseLayers.Dispose();
            _broadPhaseLayersCreated = false;
        }
        if (_jobSystemCreated)
        {
            _jobSystem.Dispose();
            _jobSystemCreated = false;
        }
        if (_tempAllocatorCreated)
        {
            _tempAllocator.Dispose();
            _tempAllocatorCreated = false;
        }
        if (_typesRegistered)
        {
            Jolt.UnregisterTypes();
            _typesRegistered = false;
        }
        if (_factoryCreated)
        {
            Factory.DestroyInstance();
            _factoryCreated = false;
        }
    }

    private readonly record struct TerrainPhysicsChunkCoord(int X, int Y, int Z);

    private readonly record struct TerrainCollider(
        uint BodyId,
        Shape Shape,
        int TriangleCount);

    private readonly record struct TestBody(
        uint BodyId,
        Shape ShapeHandle,
        TerrainPhysicsTestShape Shape,
        Vector3 HalfExtent,
        bool GroundCheck,
        int TraceFrameCounter = 0,
        bool TraceFinished = false);

    private sealed class ChunkBuildResult : IDisposable
    {
        private bool _shapeTransferred;

        public TerrainPhysicsChunkCoord Coordinate { get; }
        public long SourceVersion { get; }
        public Shape Shape { get; }
        public int TriangleCount { get; }
        public bool HasShape { get; }

        public ChunkBuildResult(
            TerrainPhysicsChunkCoord coordinate,
            long sourceVersion,
            Shape shape,
            int triangleCount,
            bool hasShape)
        {
            Coordinate = coordinate;
            SourceVersion = sourceVersion;
            Shape = shape;
            TriangleCount = triangleCount;
            HasShape = hasShape;
        }

        public void MarkShapeTransferred() => _shapeTransferred = true;

        public void Dispose()
        {
            if (HasShape && !_shapeTransferred)
                Shape.Dispose();
        }
    }
}

internal enum TerrainPhysicsTestShape : byte
{
    Sphere,
    Box
}

internal readonly record struct TerrainPhysicsDebugBody(
    Vector3 Position,
    Quaternion Rotation,
    TerrainPhysicsTestShape Shape,
    Vector3 HalfExtent);
