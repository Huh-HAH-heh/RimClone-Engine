using System.Diagnostics;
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
/// Mesh cooking runs in background batches; only bounded actor-critical support
/// chunks can be rebuilt synchronously before a physics step or during brush edits.
/// </summary>
internal sealed partial class TerrainPhysicsWorld : IDisposable
{
    public const int ChunkSizeMeters = 16;
    public const int HorizontalChunkRadius = 2;
    private const int TilesPerChunkAxis = ChunkSizeMeters / TerrainGrid.RenderTileCells;
    private const ushort StaticTerrainLayer = 0;
    private const ushort DynamicObjectLayer = 1;
    private const float FixedStep = 1f / 60f;
    private const int MaximumSubStepsPerFrame = 4;
    private const int MaximumTestBodies = 48;
    private const int MaximumPhysicsBodies = 4096;

    private readonly TerrainWorldData _world;
    private readonly TempAllocatorImpl _tempAllocator;
    private readonly JobSystemThreadPool _jobSystem;
    private readonly BroadPhaseLayerInterfaceTable _broadPhaseLayers;
    private readonly ObjectLayerPairFilterTable _objectLayerPairFilter;
    private readonly ObjectVsBroadPhaseLayerFilterTable _broadPhaseFilter;
    private readonly PhysicsSystem _physicsSystem;
    private readonly BodyInterface _bodyInterface;
    private readonly uint[] _activeBodyIds = new uint[MaximumPhysicsBodies];
    private readonly Vector3[] _activeBodyPositions = new Vector3[MaximumPhysicsBodies];
    private readonly Vector3[] _activeBodyVelocities = new Vector3[MaximumPhysicsBodies];
    private int _activeDynamicBodyCount;

    private readonly Dictionary<TerrainPhysicsChunkCoord, TerrainCollider> _terrainBodies = new(256);
    private readonly HashSet<uint> _terrainBodyIds = new(256);
    private readonly Dictionary<uint, HashSet<TerrainPhysicsChunkCoord>> _ragdollTerrainPins = new(8);
    private HumanoidTerrainBodyFilter? _humanoidTerrainBodyFilter;
    private readonly Dictionary<TerrainPhysicsChunkCoord, EmptyTerrainChunkEvaluation> _emptyTerrainChunks = new(256);
    private readonly HashSet<TerrainPhysicsChunkCoord> _bodyCoverageChunkSet = new(96);
    private readonly List<TerrainPhysicsChunkCoord> _bodyCoverageChunks = new(64);
    private readonly HashSet<uint> _reportedFellThroughBodies = new(64);
    private SparseBrickPhysicsState? _sparseBrickState;
    private const int MaximumWireframeSegments = 48_000;
    private const int MaximumChunkBuildBatchSize = 4;
    private const int MaximumSynchronousCoverageBuildsPerFrame = 2;
    private const int MaximumSynchronousEditChunkBuilds = 16;
    private HashSet<TerrainPhysicsChunkCoord> _desiredChunks = new();
    private HashSet<TerrainPhysicsChunkCoord> _nextDesiredChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _queuedChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _dirtyChunks = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _forceRebuildAfterBuild = new();
    private readonly HashSet<TerrainPhysicsChunkCoord> _queuedDirtyChunks = new();
    private readonly PriorityQueue<TerrainPhysicsChunkCoord, (float UnitDistanceSquared, float BrushDistanceSquared)> _dirtyPriorityQueue = new();
    private readonly PriorityQueue<TerrainPhysicsChunkCoord, (float UnitDistanceSquared, float BrushDistanceSquared)> _editChunkPriorityQueue = new();
    private readonly Dictionary<TerrainPhysicsChunkCoord, TerrainSampleBounds> _dirtyEditBounds = new();
    private readonly Dictionary<TerrainPhysicsChunkCoord, long> _dirtySourceVersions = new();
    private readonly Queue<TerrainSampleBounds> _completedColliderEdits = new();
    private readonly Queue<TerrainPhysicsChunkCoord> _buildQueue = new();
    private readonly List<TestBody> _testBodies = new(16);
    private readonly HashSet<TerrainPhysicsChunkCoord> _groundCheckResidentChunks = new(32);
    private readonly HashSet<TerrainPhysicsChunkCoord> _actorResidentChunks = new(128);
    private readonly HashSet<TerrainPhysicsChunkCoord> _actorCriticalChunks = new(16);
    private readonly List<Vector3> _actorCriticalPositions = new(16);
    private readonly HashSet<uint> _blueprintBodies = new();
    private readonly HashSet<uint> _staticBlueprintBodies = new();
    private readonly HashSet<uint> _gridBodies = new();
    private readonly HashSet<uint> _staticGridBodies = new();

    private Task<ChunkBuildResult[]>? _buildTask;
    private readonly TerrainPhysicsChunkCoord[] _buildingChunks = new TerrainPhysicsChunkCoord[MaximumChunkBuildBatchSize];
    private int _buildingChunkCount;
    private int _synchronousCoverageBuildsRemaining;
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
    private RayCastSettings _supportRaySettings;
    private bool _supportRaySettingsCreated;
    private Vector3 _dirtyBrushCenter;
    private bool _hasDirtyBrushCenter;
    private Vector3 _latestGeometryEditMin;
    private Vector3 _latestGeometryEditMax;
    private long _latestGeometryEditVersion;

    public int ActiveTerrainChunkCount => _terrainBodies.Count;
    public int ActiveRegionChunkCount => _desiredChunks.Count;
    public int PendingTerrainChunkCount =>
        _buildQueue.Count + _queuedDirtyChunks.Count + _buildingChunkCount;
    public int DynamicBodyCount => _testBodies.Count;
    public int TotalDynamicBodyCount => _testBodies.Count + _blueprintBodies.Count - _staticBlueprintBodies.Count;
    internal long TerrainSourceVersion => _world.Version;
    internal BodyFilter HumanoidCollisionBodyFilter => _humanoidTerrainBodyFilter?.Handle ?? default;
    internal bool HasHumanoidPhysicsSupportBodies =>
        _gridBodies.Count != 0 || _blueprintBodies.Count != 0 || _testBodies.Count != 0;

    internal bool IsHumanoidPhysicsSupportBody(uint bodyId) =>
        bodyId != uint.MaxValue && !_terrainBodyIds.Contains(bodyId);

    internal TerrainDensitySnapshot CaptureHumanoidTerrainSnapshot(out uint[]? pageTable)
    {
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? state = Volatile.Read(ref _sparseBrickState);
        pageTable = state is not null && state.SourceVersion == source.Version
            ? state.PageTable
            : null;
        return source;
    }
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
                MaximumPhysicsBodies, 0, 8192, MaximumPhysicsBodies,
                _broadPhaseLayers, _broadPhaseFilter, _objectLayerPairFilter);
            BootTrace.Step("Jolt.PhysicsSystem.Init DONE");

            BootTrace.Step("Jolt.PhysicsSystem.SetGravity BEGIN");
            _physicsSystem.SetGravity(new float3(0f, -9.81f, 0f));
            BootTrace.Step("Jolt.PhysicsSystem.SetGravity DONE");
            _bodyInterface = _physicsSystem.GetBodyInterface();
            _humanoidTerrainBodyFilter = new HumanoidTerrainBodyFilter(_terrainBodyIds);
            _supportRaySettings = RayCastSettings.Create();
            _supportRaySettings.SetBackFaceModeTriangles(BackFaceMode.CollideWithBackFaces);
            _supportRaySettingsCreated = true;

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

        _synchronousCoverageBuildsRemaining = MaximumSynchronousCoverageBuildsPerFrame;
        RefreshDesiredChunks(camera.Target);
        CompleteChunkBuild();

        _stepAccumulator = Math.Min(
            _stepAccumulator + Math.Clamp(deltaTime, 0f, 0.1f),
            FixedStep * MaximumSubStepsPerFrame);
        if (!EnsureActiveBodyTerrainCoverage())
        {
            TerrainDiagnostics.Engine(
                "PHYSICS_BODY_TERRAIN_COVERAGE_BLOCKED simulationStep=skipped reason=missing-collider");
            StartNextChunkBuild();
            return;
        }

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

    internal void SetSparseBrickSnapshot(TerrainVolumeBenchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        if (snapshot.SourceVersion != source.Version)
            throw new InvalidOperationException(
                $"SparseBrick/Jolt source version mismatch: sparse={snapshot.SourceVersion}, source={source.Version}.");

        SparseBrickPhysicsState? previous = Volatile.Read(ref _sparseBrickState);
        var state = new SparseBrickPhysicsState(
            snapshot.SourceVersion,
            (uint[])snapshot.PageTable.Clone());
        Volatile.Write(ref _sparseBrickState, state);

        if (previous is not null)
            return;

        // Empty results from the legacy 1 m mesher must not suppress SparseBrick cooks.
        _emptyTerrainChunks.Clear();

        // In-flight work can only contain the legacy field. Invalidate it and
        // queue all currently resident chunks for an asynchronous SparseBrick cook.
        for (int i = 0; i < _buildingChunkCount; i++)
        {
            _dirtyChunks.Add(_buildingChunks[i]);
            _forceRebuildAfterBuild.Add(_buildingChunks[i]);
        }

        int queued = 0;
        foreach (TerrainPhysicsChunkCoord chunk in _terrainBodies.Keys)
        {
            _desiredChunks.Add(chunk);
            _dirtySourceVersions[chunk] = state.SourceVersion;
            QueueDirtyBuild(chunk);
            queued++;
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_SPARSE_SNAPSHOT_BOUND sourceVersion={state.SourceVersion} " +
            $"residentQueued={queued} asynchronous=true");
    }

    internal int OnTerrainEdited(
        Vector3 editWorldMin,
        Vector3 editWorldMax,
        long newSourceVersion,
        Vector3 brushCenter,
        Vector3 actorEditWorldMin,
        Vector3 actorEditWorldMax)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsFinite(editWorldMin) || !IsFinite(editWorldMax))
            throw new ArgumentOutOfRangeException(nameof(editWorldMin));

        SparseBrickPhysicsState? state = Volatile.Read(ref _sparseBrickState);
        if (state is null)
            return 0;

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        if (newSourceVersion != source.Version)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_ON_TERRAIN_EDIT_VERSION_COALESCED requestedVersion={newSourceVersion} " +
                $"sourceVersion={source.Version} sparseVersion={state?.SourceVersion ?? -1}");
            newSourceVersion = source.Version;
        }

        bool sparseVersionReady = state.SourceVersion == source.Version;
        if (!sparseVersionReady)
        {
            TerrainDiagnostics.Engine(
                $"VERSION_SYNC_DEFERRED stage=terrain-edit-build " +
                $"sparseVersion={state.SourceVersion} sourceVersion={source.Version} retry=next-frame");
        }

        const float haloMeters = 4f;
        Vector3 halo = new(haloMeters);
        Vector3 minimum = Vector3.Min(editWorldMin, editWorldMax) - halo;
        Vector3 maximum = Vector3.Max(editWorldMin, editWorldMax) + halo;
        Vector3 origin = source.OriginMeters;
        float spacing = TerrainGrid.SampleSpacingMeters;

        int minSampleX = Math.Clamp((int)MathF.Floor((minimum.X - origin.X) / spacing), 0, source.WidthSamples - 1);
        int minSampleY = Math.Clamp((int)MathF.Floor((minimum.Y - origin.Y) / spacing), 0, source.HeightSamples - 1);
        int minSampleZ = Math.Clamp((int)MathF.Floor((minimum.Z - origin.Z) / spacing), 0, source.DepthSamples - 1);
        int maxSampleX = Math.Clamp((int)MathF.Ceiling((maximum.X - origin.X) / spacing), 0, source.WidthSamples - 1);
        int maxSampleY = Math.Clamp((int)MathF.Ceiling((maximum.Y - origin.Y) / spacing), 0, source.HeightSamples - 1);
        int maxSampleZ = Math.Clamp((int)MathF.Ceiling((maximum.Z - origin.Z) / spacing), 0, source.DepthSamples - 1);
        var changedBounds = new TerrainSampleBounds(
            minSampleX, minSampleY, minSampleZ,
            maxSampleX, maxSampleY, maxSampleZ);

        int maxChunkX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxChunkY = (_world.HeightSamples - 2) / ChunkSizeMeters;
        int maxChunkZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        int minX = Math.Clamp(minSampleX / ChunkSizeMeters, 0, maxChunkX);
        int minY = Math.Clamp(minSampleY / ChunkSizeMeters, 0, maxChunkY);
        int minZ = Math.Clamp(minSampleZ / ChunkSizeMeters, 0, maxChunkZ);
        int maxX = Math.Clamp(maxSampleX / ChunkSizeMeters, 0, maxChunkX);
        int maxY = Math.Clamp(maxSampleY / ChunkSizeMeters, 0, maxChunkY);
        int maxZ = Math.Clamp(maxSampleZ / ChunkSizeMeters, 0, maxChunkZ);

        int scheduled = 0;
        int queued = 0;
        int immediateAttempted = 0;
        int immediateRebuilt = 0;
        int failed = 0;
        long started = Stopwatch.GetTimestamp();

        bool hasActorEditBounds =
            IsFinite(actorEditWorldMin) && IsFinite(actorEditWorldMax) &&
            actorEditWorldMin.X <= actorEditWorldMax.X &&
            actorEditWorldMin.Y <= actorEditWorldMax.Y &&
            actorEditWorldMin.Z <= actorEditWorldMax.Z;
        _latestGeometryEditMin = hasActorEditBounds
            ? Vector3.Min(actorEditWorldMin, actorEditWorldMax)
            : new Vector3(float.NaN);
        _latestGeometryEditMax = hasActorEditBounds
            ? Vector3.Max(actorEditWorldMin, actorEditWorldMax)
            : new Vector3(float.NaN);
        Interlocked.Exchange(ref _latestGeometryEditVersion, newSourceVersion);
        _dirtyBrushCenter = IsFinite(brushCenter)
            ? brushCenter
            : (_latestGeometryEditMin + _latestGeometryEditMax) * 0.5f;
        _hasDirtyBrushCenter = true;
        _editChunkPriorityQueue.Clear();

        // First mark every affected resident/desired chunk dirty. Then cook the
        // nearest actor/brush chunks synchronously, independent of XYZ loop order.
        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            var chunk = new TerrainPhysicsChunkCoord(x, y, z);
            bool required =
                _desiredChunks.Contains(chunk) ||
                _terrainBodies.ContainsKey(chunk) ||
                _groundCheckResidentChunks.Contains(chunk) ||
                _actorResidentChunks.Contains(chunk);
            if (!required)
                continue;

            scheduled++;
            _desiredChunks.Add(chunk);
            _emptyTerrainChunks.Remove(chunk);
            _dirtyEditBounds[chunk] = _dirtyEditBounds.TryGetValue(
                chunk, out TerrainSampleBounds previous)
                ? UnionBounds(previous, changedBounds)
                : changedBounds;
            _dirtySourceVersions[chunk] = _dirtySourceVersions.TryGetValue(
                chunk, out long oldVersion)
                ? Math.Max(oldVersion, newSourceVersion)
                : newSourceVersion;

            _editChunkPriorityQueue.Enqueue(chunk, GetChunkBuildPriority(chunk));
        }

        ReprioritizeDirtyBuildQueue();

        while (_editChunkPriorityQueue.TryDequeue(
                   out TerrainPhysicsChunkCoord chunk, out _))
        {
            if (!sparseVersionReady || immediateAttempted >= MaximumSynchronousEditChunkBuilds)
            {
                QueueDirtyBuild(chunk);
                queued++;
                continue;
            }

            immediateAttempted++;
            bool hasBackgroundBuild = IsChunkBuildInProgress(chunk);
            if (hasBackgroundBuild)
                _dirtyChunks.Add(chunk);

            try
            {
                ChunkBuildResult result = BuildChunk(source, state, chunk);
                if (result.VersionSyncDeferred)
                {
                    result.Dispose();
                    QueueDirtyBuild(chunk);
                    queued++;
                    continue;
                }
                if (!InstallChunkBuildResult(result, changedBounds))
                {
                    failed++;
                    QueueDirtyBuild(chunk);
                    continue;
                }

                immediateRebuilt++;
                if (!hasBackgroundBuild)
                    _dirtyChunks.Remove(chunk);
                _queuedChunks.Remove(chunk);
                _queuedDirtyChunks.Remove(chunk);
                if (_dirtySourceVersions.TryGetValue(chunk, out long requestedVersion) &&
                    requestedVersion <= newSourceVersion)
                {
                    _dirtyEditBounds.Remove(chunk);
                    _dirtySourceVersions.Remove(chunk);
                }
                _completedColliderEdits.Enqueue(changedBounds);
            }
            catch (Exception exception)
            {
                failed++;
                TerrainDiagnostics.Engine(
                    $"PHYSICS_ON_TERRAIN_EDIT_CHUNK_FAILED chunk={chunk} " +
                    $"sourceVersion={newSourceVersion} error={exception.GetBaseException().Message}");
                QueueDirtyBuild(chunk);
            }
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_ON_TERRAIN_EDIT sourceVersion={newSourceVersion} " +
            $"boundsMin={minimum} boundsMax={maximum} brushCenter={_dirtyBrushCenter} " +
            $"haloMeters={haloMeters:0.###} scheduledChunks={scheduled} queuedChunks={queued} " +
            $"immediateAttempts={immediateAttempted} immediateRebuiltChunks={immediateRebuilt} " +
            $"failedChunks={failed} maxSyncChunks={MaximumSynchronousEditChunkBuilds} " +
            $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        return scheduled;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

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
            _emptyTerrainChunks.Remove(chunk);
            _dirtyEditBounds[chunk] = _dirtyEditBounds.TryGetValue(chunk, out TerrainSampleBounds previous)
                ? UnionBounds(previous, changedBounds)
                : changedBounds;
            if (sourceVersion > 0)
                _dirtySourceVersions[chunk] = _dirtySourceVersions.TryGetValue(chunk, out long oldVersion)
                    ? Math.Max(oldVersion, sourceVersion) : sourceVersion;

            if (IsChunkBuildInProgress(chunk))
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
            $"coverage=3x3x3 pinnedChunks={_groundCheckResidentChunks.Count} allowSleeping=true");
        CheckSdfAlignment(surfacePosition, "B");
    }

    internal void CheckSdfAlignment(Vector3 worldPosition, string trigger)
    {
        if (!IsFinite(worldPosition))
            return;

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        float visualY = float.NaN;
        bool sparseReady = sparseState is not null &&
                           sparseState.SourceVersion == source.Version;
        if (sparseReady)
        {
            TerrainSparseBrickMesher.TryFindSurfaceY(
                source, sparseState!.PageTable,
                worldPosition.X, worldPosition.Z, worldPosition.Y,
                out visualY);
        }
        else
        {
            // Before SparseBrick is bound, expose the legacy source estimate.
            // Once bound, never substitute raw density for a missing SparseBrick
            // crossing: that would report a surface the renderer does not draw.
            visualY = FindSurfaceHeight(source, worldPosition.X, worldPosition.Z);
        }

        float joltY = float.NaN;
        int triangleCount = 0;
        uint writtenHits = 0;
        uint totalHits = 0;
        if (float.IsFinite(visualY))
        {
            float rayStartY = _world.OriginMeters.Y +
                              (source.HeightSamples - 1) * TerrainGrid.SampleSpacingMeters + 16f;
            float rayEndY = _world.OriginMeters.Y - 16f;
            RRayCast ray = new()
            {
                Origin = new float3(worldPosition.X, rayStartY, worldPosition.Z),
                Direction = new float3(0f, rayEndY - rayStartY, 0f)
            };

            float bestDistance = float.PositiveInfinity;
            using (RayCastSettings raySettings = RayCastSettings.Create())
            {
                raySettings.SetBackFaceModeTriangles(BackFaceMode.CollideWithBackFaces);
                Span<RayCastResult> hits = stackalloc RayCastResult[512];
                NarrowPhaseQuery query = _physicsSystem.GetNarrowPhaseQuery();
                writtenHits = query.CastRay(
                    in ray, raySettings, hits, out totalHits);

                for (int i = 0; i < writtenHits; i++)
                {
                    uint bodyId = hits[i].BodyID;
                    if (bodyId == uint.MaxValue)
                        continue;

                    foreach (TerrainCollider collider in _terrainBodies.Values)
                    {
                        if (collider.BodyId != bodyId ||
                            collider.SourceVersion != source.Version)
                            continue;

                        float hitY = rayStartY + (rayEndY - rayStartY) * hits[i].Fraction;
                        float distance = MathF.Abs(hitY - visualY);
                        if (distance >= bestDistance)
                            break;

                        bestDistance = distance;
                        joltY = hitY;
                        triangleCount = collider.TriangleCount;
                        break;
                    }
                }
            }
        }

        float deltaY = float.IsFinite(joltY) && float.IsFinite(visualY)
            ? joltY - visualY
            : float.NaN;
        bool aligned = float.IsFinite(deltaY) && MathF.Abs(deltaY) < 0.05f;
        TerrainDiagnostics.Engine(
            $"PHYSICS_SDF_ALIGNMENT_CHECK worldXZ=<{worldPosition.X:0.###},{worldPosition.Z:0.###}> " +
            $"visualSdfY={visualY:0.###} joltPhysicsY={joltY:0.###} deltaY={deltaY:0.###} " +
            $"aligned05cm={aligned} toleranceMeters=0.05 triangles={triangleCount} trigger={trigger} " +
            $"sourceVersion={source.Version} castHits={writtenHits}/{totalHits}");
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

    internal int AppendJoltWireframeInstances(
        Span<EntityRenderData> destination,
        int startIndex,
        Vector3 focus,
        float radiusMeters)
    {
        if ((uint)startIndex > (uint)destination.Length)
            throw new ArgumentOutOfRangeException(nameof(startIndex));
        if (!IsFinite(focus) || !float.IsFinite(radiusMeters) || radiusMeters <= 0f)
            return 0;

        float radiusSquared = radiusMeters * radiusMeters;
        long eligibleEdges = 0;
        foreach ((TerrainPhysicsChunkCoord chunk, TerrainCollider collider) in _terrainBodies)
        {
            Vector3 origin = ChunkWorldOrigin(chunk);
            Vector3 closest = Vector3.Clamp(focus, origin, origin + new Vector3(ChunkSizeMeters));
            if (Vector3.DistanceSquared(closest, focus) > radiusSquared)
                continue;
            eligibleEdges += collider.WireframeEdges.Length / 2;
        }

        int available = Math.Min(
            destination.Length - startIndex,
            MaximumWireframeSegments + 12);
        int terrainAvailable = Math.Max(0, available - 12);
        if (available <= 0)
            return 0;
        int stride = eligibleEdges <= terrainAvailable || terrainAvailable == 0
            ? 1
            : checked((int)Math.Min(int.MaxValue, (eligibleEdges + terrainAvailable - 1) / terrainAvailable));

        int written = 0;
        long edgeOrdinal = 0;
        foreach ((TerrainPhysicsChunkCoord chunk, TerrainCollider collider) in _terrainBodies)
        {
            if (written >= terrainAvailable)
                break;
            Vector3 origin = ChunkWorldOrigin(chunk);
            Vector3 closest = Vector3.Clamp(focus, origin, origin + new Vector3(ChunkSizeMeters));
            if (Vector3.DistanceSquared(closest, focus) > radiusSquared)
                continue;

            Vector3[] vertices = collider.WireframeVertices;
            uint[] edges = collider.WireframeEdges;
            for (int edge = 0; edge + 1 < edges.Length && written < terrainAvailable; edge += 2)
            {
                bool take = edgeOrdinal++ % stride == 0;
                if (!take)
                    continue;

                uint ia = edges[edge];
                uint ib = edges[edge + 1];
                if (ia >= vertices.Length || ib >= vertices.Length)
                    continue;

                Vector3 a = origin + vertices[ia];
                Vector3 b = origin + vertices[ib];
                AppendWireSegment(
                    destination, startIndex, ref written,
                    a, b, 0.012f,
                    new Vector4(1f, 0.16f, 0.78f, 1f),
                    unchecked((uint)HashCode.Combine(chunk.X, chunk.Y, chunk.Z)));
            }
        }

        // The B-test body is outlined separately in green so its bounds can be
        // compared directly with the static terrain triangle overlay.
        ReadOnlySpan<int> cubeEdges =
        [
            0, 1, 1, 3, 3, 2, 2, 0,
            4, 5, 5, 7, 7, 6, 6, 4,
            0, 4, 1, 5, 2, 6, 3, 7
        ];
        for (int bodyIndex = 0; bodyIndex < _testBodies.Count && written < available; bodyIndex++)
        {
            TestBody body = _testBodies[bodyIndex];
            if (!body.GroundCheck)
                continue;

            _bodyInterface.GetPositionAndRotation(
                body.BodyId, out float3 rawPosition, out floatQuat rawRotation);
            Vector3 position = new(rawPosition.X, rawPosition.Y, rawPosition.Z);
            Quaternion rotation = new(rawRotation.X, rawRotation.Y, rawRotation.Z, rawRotation.W);
            Span<Vector3> corners = stackalloc Vector3[8];
            for (int corner = 0; corner < corners.Length; corner++)
            {
                Vector3 local = new(
                    (corner & 1) == 0 ? -body.HalfExtent.X : body.HalfExtent.X,
                    (corner & 2) == 0 ? -body.HalfExtent.Y : body.HalfExtent.Y,
                    (corner & 4) == 0 ? -body.HalfExtent.Z : body.HalfExtent.Z);
                corners[corner] = position + Vector3.Transform(local, rotation);
            }

            for (int edge = 0; edge < cubeEdges.Length && written < available; edge += 2)
            {
                AppendWireSegment(
                    destination, startIndex, ref written,
                    corners[cubeEdges[edge]],
                    corners[cubeEdges[edge + 1]],
                    0.028f,
                    new Vector4(0.12f, 1f, 0.32f, 1f),
                    body.BodyId);
            }
        }

        return written;
    }

    private static void AppendWireSegment(
        Span<EntityRenderData> destination,
        int startIndex,
        ref int written,
        Vector3 from,
        Vector3 to,
        float radius,
        Vector4 color,
        uint ownerId)
    {
        if (startIndex + written >= destination.Length)
            return;

        Vector3 delta = to - from;
        float length = delta.Length();
        if (!float.IsFinite(length) || length < 0.002f)
            return;

        Vector3 direction = delta / length;
        Vector3 up = Vector3.UnitY;
        float dot = Math.Clamp(Vector3.Dot(up, direction), -1f, 1f);
        Quaternion rotation;
        if (dot > 0.9999f)
            rotation = Quaternion.Identity;
        else if (dot < -0.9999f)
            rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        else
            rotation = Quaternion.CreateFromAxisAngle(
                Vector3.Normalize(Vector3.Cross(up, direction)),
                MathF.Acos(dot));

        destination[startIndex + written++] = new EntityRenderData(
            (from + to) * 0.5f,
            rotation,
            new Vector3(radius, length * 0.5f, radius),
            color,
            (int)BlueprintPrimitive.Cylinder,
            0,
            ownerId,
            0);
    }

    private void RefreshDesiredChunks(Vector3 cameraFocus)
    {
        _nextDesiredChunks.Clear();
        AddDesiredWindow(cameraFocus, HorizontalChunkRadius, allVerticalChunks: true);

        // Query Jolt so every active dynamic rigid body is covered, regardless
        // of which subsystem created it. Current and 0.2 s predicted windows
        // enter the desired set before stale terrain bodies are removed.
        uint written = _physicsSystem.GetActiveBodies(
            BodyType.RigidBody, _activeBodyIds, out uint totalActiveBodies);
        int activeCount = checked((int)written);
        if (totalActiveBodies > (uint)_activeBodyIds.Length)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_ACTIVE_BODY_BUFFER_OVERFLOW total={totalActiveBodies} capacity={_activeBodyIds.Length}");
            activeCount = _activeBodyIds.Length;
        }

        _activeDynamicBodyCount = 0;
        for (int i = 0; i < activeCount; i++)
        {
            uint bodyId = _activeBodyIds[i];
            if (!_bodyInterface.IsActive(bodyId) ||
                _bodyInterface.GetMotionType(bodyId) != MotionType.Dynamic)
                continue;

            _bodyInterface.GetPositionAndRotation(bodyId, out float3 rawPosition, out _);
            float3 rawVelocity = _bodyInterface.GetLinearVelocity(bodyId);
            Vector3 position = new(rawPosition.X, rawPosition.Y, rawPosition.Z);
            Vector3 velocity = new(rawVelocity.X, rawVelocity.Y, rawVelocity.Z);
            int dynamicIndex = _activeDynamicBodyCount++;
            _activeBodyIds[dynamicIndex] = bodyId;
            _activeBodyPositions[dynamicIndex] = position;
            _activeBodyVelocities[dynamicIndex] = velocity;

            AddDesiredWindow(position, horizontalRadiusChunks: 1, allVerticalChunks: false);
            Vector3 predicted = position + velocity * 0.2f;
            if (IsFinite(predicted))
                AddDesiredWindow(predicted, horizontalRadiusChunks: 1, allVerticalChunks: false);
        }

        foreach (TerrainPhysicsChunkCoord pinned in _groundCheckResidentChunks)
            _nextDesiredChunks.Add(pinned);
        foreach (TerrainPhysicsChunkCoord pinned in _actorResidentChunks)
            _nextDesiredChunks.Add(pinned);
        foreach (HashSet<TerrainPhysicsChunkCoord> ragdollPins in _ragdollTerrainPins.Values)
            foreach (TerrainPhysicsChunkCoord pinned in ragdollPins)
                _nextDesiredChunks.Add(pinned);

        Vector3 origin = _world.OriginMeters;
        int centerX = WorldToChunkX(cameraFocus.X, origin);
        int centerZ = WorldToChunkZ(cameraFocus.Z, origin);
        int dynamicBodyCount = _activeDynamicBodyCount;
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

        List<TerrainPhysicsChunkCoord>? staleEmpty = null;
        foreach ((TerrainPhysicsChunkCoord chunk, EmptyTerrainChunkEvaluation evaluation) in _emptyTerrainChunks)
        {
            if (_desiredChunks.Contains(chunk) &&
                evaluation.EvaluatedSourceVersion == _world.Version &&
                evaluation.TriangleCount == 0)
                continue;
            (staleEmpty ??= new List<TerrainPhysicsChunkCoord>()).Add(chunk);
        }
        if (staleEmpty is not null)
        {
            foreach (TerrainPhysicsChunkCoord chunk in staleEmpty)
                _emptyTerrainChunks.Remove(chunk);
        }

        if (changed)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_WINDOW center=({_focusChunkX},{_focusChunkZ}) " +
                $"cameraRadius={HorizontalChunkRadius} dynamicBodies={dynamicBodyCount} " +
                $"desired={_desiredChunks.Count} resident={_terrainBodies.Count}");
        }
    }

    private bool EnsureActiveBodyTerrainCoverage()
    {
        if (_activeDynamicBodyCount == 0)
            return true;

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        int newlyBuiltChunks = 0;
        int failedChunks = 0;
        int requiredChunks = 0;
        long started = Stopwatch.GetTimestamp();

        for (int i = 0; i < _activeDynamicBodyCount; i++)
        {
            uint bodyId = _activeBodyIds[i];
            Vector3 position = _activeBodyPositions[i];
            Vector3 velocity = _activeBodyVelocities[i];
            if (!IsFinite(position) || !IsFinite(velocity))
                continue;

            bool ready = EnsureBodyTerrainCoverage(
                position, velocity, source, false, true,
                out int residentAroundBody, out int requiredAroundBody,
                out int evaluatedEmptyChunks, out int built, out int failed);
            newlyBuiltChunks += built;
            failedChunks += failed;
            requiredChunks += requiredAroundBody;

            float terrainSdfY = float.NaN;
            if (sparseState is not null && sparseState.SourceVersion == source.Version)
            {
                TerrainSparseBrickMesher.TryFindSurfaceY(
                    source, sparseState.PageTable,
                    position.X, position.Z, position.Y,
                    out terrainSdfY);
            }
            else
            {
                terrainSdfY = FindSurfaceHeight(source, position.X, position.Z);
            }

            bool fellThrough = float.IsFinite(terrainSdfY) &&
                               position.Y < terrainSdfY - 5f;
            if (fellThrough)
            {
                if (_reportedFellThroughBodies.Add(bodyId))
                {
                    TerrainDiagnostics.Sim(
                        $"BODY_FELL_THROUGH_TERRAIN bodyId={bodyId} " +
                        $"pos=<{position.X:0.###},{position.Y:0.###},{position.Z:0.###}> " +
                        $"terrainSdfY={terrainSdfY:0.###} deltaY={position.Y - terrainSdfY:0.###} " +
                        $"residentChunksAroundBody={residentAroundBody}/{requiredAroundBody} " +
                        $"velocityY={velocity.Y:0.###} sourceVersion={source.Version}");
                }
            }
            else
            {
                _reportedFellThroughBodies.Remove(bodyId);
            }

            if (!ready)
            {
                TerrainDiagnostics.Engine(
                    $"PHYSICS_BODY_TERRAIN_RESIDENCY_FAILED bodyId={bodyId} " +
                    $"pos={position} predicted={position + velocity * 0.2f} " +
                    $"residentChunksAroundBody={residentAroundBody}/{requiredAroundBody} " +
                    $"evaluatedEmptyChunks={evaluatedEmptyChunks} failedChunks={failed}");
            }
        }

        if (newlyBuiltChunks > 0 || failedChunks > 0)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_BODY_TERRAIN_COVERAGE activeDynamicBodies={_activeDynamicBodyCount} " +
                $"requiredChunks={requiredChunks} builtChunks={newlyBuiltChunks} failedChunks={failedChunks} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} " +
                "priority=immediate beforeSimulation=true");
        }

        return failedChunks == 0;
    }

    private bool EnsureBodyTerrainCoverage(
        Vector3 position,
        Vector3 velocity,
        TerrainDensitySnapshot source,
        bool pinResident,
        bool enforceFrameBudget,
        out int residentAroundBody,
        out int requiredAroundBody,
        out int evaluatedEmptyChunks,
        out int builtChunks,
        out int failedChunks)
    {
        _bodyCoverageChunkSet.Clear();
        _bodyCoverageChunks.Clear();
        AddBodyCriticalChunks(position);
        AddBodyChunkCube(position);

        Vector3 predicted = position + velocity * 0.2f;
        if (IsFinite(predicted))
            AddBodyChunkCube(predicted);

        builtChunks = 0;
        failedChunks = 0;
        int criticalCount = Math.Min(2, _bodyCoverageChunks.Count);
        for (int i = 0; i < _bodyCoverageChunks.Count; i++)
        {
            TerrainPhysicsChunkCoord chunk = _bodyCoverageChunks[i];
            _desiredChunks.Add(chunk);
            if (pinResident)
                _groundCheckResidentChunks.Add(chunk);

            if (IsTerrainChunkReady(chunk, source.Version))
                continue;

            if (i < criticalCount &&
                (!enforceFrameBudget || _synchronousCoverageBuildsRemaining > 0))
            {
                if (enforceFrameBudget)
                    _synchronousCoverageBuildsRemaining--;
                if (TryEnsureTerrainChunkResident(chunk, source))
                    builtChunks++;
                else
                    failedChunks++;
            }
            else
            {
                QueueBuild(chunk);
                if (i < criticalCount && !IsTerrainChunkReady(chunk, source.Version))
                    failedChunks++;
            }
        }

        CountResidentBodyChunks(position, source.Version,
            out residentAroundBody, out requiredAroundBody, out evaluatedEmptyChunks);
        return failedChunks == 0;
    }

    private void AddBodyCriticalChunks(Vector3 position)
    {
        Vector3 origin = _world.OriginMeters;
        int x = WorldToChunkX(position.X, origin);
        int y = WorldToChunkY(position.Y, origin);
        int z = WorldToChunkZ(position.Z, origin);
        int maxY = (_world.HeightSamples - 2) / ChunkSizeMeters;

        if ((uint)y > (uint)maxY)
            return;

        var center = new TerrainPhysicsChunkCoord(x, y, z);
        if (_bodyCoverageChunkSet.Add(center))
            _bodyCoverageChunks.Add(center);

        if (y > 0)
        {
            var below = new TerrainPhysicsChunkCoord(x, y - 1, z);
            if (_bodyCoverageChunkSet.Add(below))
                _bodyCoverageChunks.Add(below);
        }
    }

    private void AddBodyChunkCube(Vector3 position)
    {
        Vector3 origin = _world.OriginMeters;
        int centerX = WorldToChunkX(position.X, origin);
        int centerY = WorldToChunkY(position.Y, origin);
        int centerZ = WorldToChunkZ(position.Z, origin);
        int maxX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxY = (_world.HeightSamples - 2) / ChunkSizeMeters;
        int maxZ = (_world.DepthSamples - 2) / ChunkSizeMeters;

        // Center first, then lower and upper neighbors; keep the full 3 x 3 x 3 volume.
        for (int zi = 0; zi < 3; zi++)
        for (int yi = 0; yi < 3; yi++)
        for (int xi = 0; xi < 3; xi++)
        {
            int dx = xi == 0 ? 0 : xi == 1 ? -1 : 1;
            int dy = yi == 0 ? 0 : yi == 1 ? -1 : 1;
            int dz = zi == 0 ? 0 : zi == 1 ? -1 : 1;
            int x = centerX + dx;
            int y = centerY + dy;
            int z = centerZ + dz;
            if ((uint)x > (uint)maxX || (uint)y > (uint)maxY || (uint)z > (uint)maxZ)
                continue;

            var chunk = new TerrainPhysicsChunkCoord(x, y, z);
            if (_bodyCoverageChunkSet.Add(chunk))
                _bodyCoverageChunks.Add(chunk);
        }
    }

    private void CountResidentBodyChunks(
        Vector3 position,
        long sourceVersion,
        out int resident,
        out int required,
        out int evaluatedEmptyChunks)
    {
        Vector3 origin = _world.OriginMeters;
        int centerX = WorldToChunkX(position.X, origin);
        int centerY = WorldToChunkY(position.Y, origin);
        int centerZ = WorldToChunkZ(position.Z, origin);
        int maxX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxY = (_world.HeightSamples - 2) / ChunkSizeMeters;
        int maxZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        int minX = Math.Max(0, centerX - 1);
        int minY = Math.Max(0, centerY - 1);
        int minZ = Math.Max(0, centerZ - 1);
        int endX = Math.Min(maxX, centerX + 1);
        int endY = Math.Min(maxY, centerY + 1);
        int endZ = Math.Min(maxZ, centerZ + 1);

        resident = 0;
        required = 0;
        evaluatedEmptyChunks = 0;
        for (int z = minZ; z <= endZ; z++)
        for (int y = minY; y <= endY; y++)
        for (int x = minX; x <= endX; x++)
        {
            required++;
            var chunk = new TerrainPhysicsChunkCoord(x, y, z);
            if (IsTerrainChunkReady(chunk, sourceVersion))
            {
                resident++;
                if (_emptyTerrainChunks.TryGetValue(chunk, out EmptyTerrainChunkEvaluation empty) &&
                    empty.EvaluatedSourceVersion == sourceVersion &&
                    empty.TriangleCount == 0)
                    evaluatedEmptyChunks++;
            }
        }
    }

    private bool IsTerrainChunkReady(TerrainPhysicsChunkCoord chunk, long sourceVersion)
    {
        if (_terrainBodies.TryGetValue(chunk, out TerrainCollider collider) &&
            collider.SourceVersion >= sourceVersion)
            return true;

        if (!_emptyTerrainChunks.TryGetValue(chunk, out EmptyTerrainChunkEvaluation empty))
            return false;
        if (empty.EvaluatedSourceVersion == sourceVersion && empty.TriangleCount == 0)
            return true;

        _emptyTerrainChunks.Remove(chunk);
        return false;
    }

    private void EnsureSpawnTerrainCoverage(
        Vector3 position,
        Vector3 velocity,
        string bodyKind,
        bool pinResident = false)
    {
        if (!IsFinite(position) || !IsFinite(velocity))
            throw new ArgumentOutOfRangeException(nameof(position));

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        if (!EnsureBodyTerrainCoverage(
                position, velocity, source, pinResident, false,
                out int resident, out int required, out int evaluatedEmptyChunks,
                out int built, out int failed))
        {
            throw new InvalidOperationException(
                $"Could not guarantee Jolt terrain coverage for {bodyKind}: " +
                $"resident={resident}/{required}, evaluatedEmptyChunks={evaluatedEmptyChunks}, " +
                $"failedChunks={failed}.");
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_BODY_TERRAIN_READY bodyKind={bodyKind} residentChunks={resident}/{required} " +
            $"builtCriticalChunks={built} evaluatedEmptyChunks={evaluatedEmptyChunks} " +
            $"pendingAsync={Math.Max(0, required - resident)} " +
            $"predictionSeconds=0.2 sourceVersion={source.Version}");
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

    private bool IsChunkBuildInProgress(TerrainPhysicsChunkCoord chunk)
    {
        for (int i = 0; i < _buildingChunkCount; i++)
            if (_buildingChunks[i] == chunk)
                return true;
        return false;
    }

    private void QueueBuild(TerrainPhysicsChunkCoord chunk)
    {
        if (!_desiredChunks.Contains(chunk) || IsChunkBuildInProgress(chunk))
            return;
        if (_dirtyEditBounds.ContainsKey(chunk))
        {
            QueueDirtyBuild(chunk);
            return;
        }
        if (IsTerrainChunkReady(chunk, _world.Version) ||
            _queuedDirtyChunks.Contains(chunk) ||
            !_queuedChunks.Add(chunk))
            return;
        _buildQueue.Enqueue(chunk);
    }

    private (float UnitDistanceSquared, float BrushDistanceSquared) GetChunkBuildPriority(
        TerrainPhysicsChunkCoord chunk)
    {
        Vector3 center = ChunkWorldOrigin(chunk) + new Vector3(ChunkSizeMeters * 0.5f);
        float nearestUnit = float.PositiveInfinity;
        for (int i = 0; i < _actorCriticalPositions.Count; i++)
        {
            float distance = Vector3.DistanceSquared(center, _actorCriticalPositions[i]);
            if (distance < nearestUnit)
                nearestUnit = distance;
        }

        float brushDistance = _hasDirtyBrushCenter
            ? Vector3.DistanceSquared(center, _dirtyBrushCenter)
            : 0f;
        return (nearestUnit, brushDistance);
    }

    private void ReprioritizeDirtyBuildQueue()
    {
        _dirtyPriorityQueue.Clear();
        foreach (TerrainPhysicsChunkCoord chunk in _queuedDirtyChunks)
            _dirtyPriorityQueue.Enqueue(chunk, GetChunkBuildPriority(chunk));
    }

    private void QueueDirtyBuild(TerrainPhysicsChunkCoord chunk)
    {
        if (!_desiredChunks.Contains(chunk))
            return;
        if (IsChunkBuildInProgress(chunk))
        {
            _dirtyChunks.Add(chunk);
            return;
        }
        _queuedChunks.Remove(chunk);
        if (!_queuedDirtyChunks.Add(chunk))
            return;
        _dirtyPriorityQueue.Enqueue(chunk, GetChunkBuildPriority(chunk));
    }

    private bool TryDequeueChunkBuild(out TerrainPhysicsChunkCoord chunk)
    {
        while (true)
        {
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
                return true;
            }

            if (!_buildQueue.TryDequeue(out TerrainPhysicsChunkCoord normalChunk))
            {
                chunk = default;
                return false;
            }

            _queuedChunks.Remove(normalChunk);
            if (!_desiredChunks.Contains(normalChunk) ||
                IsTerrainChunkReady(normalChunk, _world.Version) ||
                _queuedDirtyChunks.Contains(normalChunk) ||
                IsChunkBuildInProgress(normalChunk))
                continue;
            chunk = normalChunk;
            return true;
        }
    }

    private void StartNextChunkBuild()
    {
        if (_buildTask is not null)
            return;

        int count = 0;
        while (count < MaximumChunkBuildBatchSize &&
               TryDequeueChunkBuild(out TerrainPhysicsChunkCoord chunk))
        {
            _buildingChunks[count++] = chunk;
        }

        if (count == 0)
            return;

        _buildingChunkCount = count;
        var batch = new TerrainPhysicsChunkCoord[count];
        Array.Copy(_buildingChunks, batch, count);
        TerrainDensitySnapshot snapshot = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        if (sparseState is not null && sparseState.SourceVersion != snapshot.Version)
        {
            _buildingChunkCount = 0;
            for (int i = 0; i < count; i++)
            {
                TerrainPhysicsChunkCoord chunk = _buildingChunks[i];
                _buildingChunks[i] = default;
                if (_dirtyEditBounds.ContainsKey(chunk))
                    QueueDirtyBuild(chunk);
                else
                    QueueBuild(chunk);
            }

            TerrainDiagnostics.Engine(
                $"VERSION_SYNC_DEFERRED stage=worker-start sparseVersion={sparseState.SourceVersion} " +
                $"sourceVersion={snapshot.Version} deferredChunks={count} retry=next-frame");
            return;
        }

        _buildTask = Task.Run(() => BuildChunkBatch(snapshot, sparseState, batch));
        TerrainDiagnostics.Engine(
            $"PHYSICS_CHUNK_BATCH_STARTED count={count} sourceVersion={snapshot.Version}");
    }

    private ChunkBuildResult[] BuildChunkBatch(
        TerrainDensitySnapshot snapshot,
        SparseBrickPhysicsState? sparseState,
        TerrainPhysicsChunkCoord[] chunks)
    {
        var results = new ChunkBuildResult[chunks.Length];
        int built = 0;
        try
        {
            for (; built < chunks.Length; built++)
                results[built] = BuildChunk(snapshot, sparseState, chunks[built]);
            return results;
        }
        catch
        {
            for (int i = 0; i < built; i++)
                results[i].Dispose();
            throw;
        }
    }

    private void CompleteChunkBuild()
    {
        if (_buildTask is not { IsCompleted: true } completed)
            return;

        _buildTask = null;
        int buildingCount = _buildingChunkCount;
        _buildingChunkCount = 0;

        ChunkBuildResult[] results;
        try
        {
            results = completed.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            for (int i = 0; i < buildingCount; i++)
            {
                TerrainPhysicsChunkCoord chunk = _buildingChunks[i];
                _forceRebuildAfterBuild.Remove(chunk);
                if (_dirtyEditBounds.ContainsKey(chunk))
                    QueueDirtyBuild(chunk);
                else
                    QueueBuild(chunk);
                _buildingChunks[i] = default;
            }
            TerrainDiagnostics.Engine(
                $"PHYSICS_CHUNK_BATCH_FAILED count={buildingCount} error={exception.GetBaseException().Message}");
            return;
        }

        int installed = 0;
        for (int i = 0; i < results.Length; i++)
        {
            TerrainPhysicsChunkCoord coordinate = _buildingChunks[i];
            _buildingChunks[i] = default;
            if (results[i].Coordinate != coordinate)
            {
                results[i].Dispose();
                TerrainDiagnostics.Engine(
                    $"PHYSICS_CHUNK_BATCH_ORDER_MISMATCH expected={coordinate} actual={results[i].Coordinate}");
                continue;
            }
            if (CompleteChunkBuildResult(results[i]))
                installed++;
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_CHUNK_BATCH_COMPLETE count={results.Length} installed={installed} " +
            $"installBudget={MaximumChunkBuildBatchSize}");
    }

    private bool CompleteChunkBuildResult(ChunkBuildResult result)
    {
        bool forceRebuild = _forceRebuildAfterBuild.Remove(result.Coordinate);
        if (result.VersionSyncDeferred)
        {
            _dirtyChunks.Remove(result.Coordinate);
            result.Dispose();
            if (_desiredChunks.Contains(result.Coordinate))
                QueueDirtyBuild(result.Coordinate);
            return false;
        }
        bool dirtiedDuringBuild = _dirtyChunks.Remove(result.Coordinate);
        bool hasEdit = _dirtyEditBounds.TryGetValue(result.Coordinate, out TerrainSampleBounds editBounds);
        long requiredVersion = Volatile.Read(ref _sparseBrickState)?.SourceVersion ?? _world.Version;
        bool staleVersion =
            result.SourceVersion < requiredVersion ||
            (_dirtySourceVersions.TryGetValue(result.Coordinate, out long requestedVersion) &&
             result.SourceVersion < requestedVersion);

        if (dirtiedDuringBuild || staleVersion || !_desiredChunks.Contains(result.Coordinate))
        {
            result.Dispose();

            if (!forceRebuild &&
                _desiredChunks.Contains(result.Coordinate) &&
                IsTerrainChunkReady(result.Coordinate, requiredVersion))
            {
                ClearDirtyChunkMetadata(result.Coordinate, requiredVersion);
                return false;
            }

            if (_desiredChunks.Contains(result.Coordinate))
            {
                if (_dirtyEditBounds.ContainsKey(result.Coordinate))
                    QueueDirtyBuild(result.Coordinate);
                else
                    QueueBuild(result.Coordinate);
            }
            return false;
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
            return false;
        }

        ClearDirtyChunkMetadata(result.Coordinate, result.SourceVersion);
        if (hasEdit && !editBounds.IsEmpty)
            _completedColliderEdits.Enqueue(editBounds);
        return true;
    }

    private void ClearDirtyChunkMetadata(TerrainPhysicsChunkCoord chunk, long installedVersion)
    {
        if (_dirtySourceVersions.TryGetValue(chunk, out long requestedVersion) &&
            requestedVersion > installedVersion)
            return;

        _dirtyEditBounds.Remove(chunk);
        _dirtySourceVersions.Remove(chunk);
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

            if (result.TriangleCount <= 0)
            {
                _emptyTerrainChunks[result.Coordinate] = new EmptyTerrainChunkEvaluation(
                    result.SourceVersion, 0);
                result.Dispose();
                ActivateBodiesForChunk(result.Coordinate, 4f);
            }
            else
            {
                if (!result.HasShape)
                    throw new InvalidOperationException(
                        $"Chunk {result.Coordinate} has {result.TriangleCount} triangles but no MeshShape.");

                _emptyTerrainChunks.Remove(result.Coordinate);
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
                    new TerrainCollider(
                        newlyCreatedBodyId,
                        result.Shape,
                        result.TriangleCount,
                        result.SourceVersion,
                        result.WireframeVertices,
                        result.WireframeEdges));
                _terrainBodyIds.Add(newlyCreatedBodyId);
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
                    _terrainBodyIds.Remove(newlyCreatedBodyId);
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
        SparseBrickPhysicsState? sparseState,
        TerrainPhysicsChunkCoord chunk)
    {
        if (sparseState is not null && sparseState.SourceVersion != source.Version)
        {
            TerrainDiagnostics.Engine(
                $"VERSION_SYNC_DEFERRED stage=chunk-build chunk={chunk} " +
                $"sparseVersion={sparseState.SourceVersion} sourceVersion={source.Version} retry=next-frame");
            return new ChunkBuildResult(
                chunk, source.Version, default, 0, false,
                versionSyncDeferred: true);
        }

        if (sparseState is not null)
        {

            TerrainSparseBrickMeshData sparseMesh = TerrainSparseBrickMesher.Build(
                source, sparseState.PageTable, chunk.X, chunk.Y, chunk.Z);
            if (sparseMesh.Indices.Length == 0)
                return new ChunkBuildResult(
                    chunk, source.Version, default, 0, false,
                    sparseMesh.Positions, sparseMesh.WireframeEdges);

            var sparseVertices = new float3[sparseMesh.Positions.Length];
            for (int i = 0; i < sparseMesh.Positions.Length; i++)
            {
                Vector3 point = sparseMesh.Positions[i];
                sparseVertices[i] = new float3(point.X, point.Y, point.Z);
            }

            var sparseTriangles = new IndexedTriangle[sparseMesh.Indices.Length / 3];
            for (int i = 0; i < sparseTriangles.Length; i++)
            {
                uint_3 triangle = default;
                triangle[0] = sparseMesh.Indices[i * 3];
                triangle[1] = sparseMesh.Indices[i * 3 + 1];
                triangle[2] = sparseMesh.Indices[i * 3 + 2];
                sparseTriangles[i] = new IndexedTriangle
                {
                    Idx = triangle,
                    MaterialIndex = 0,
                    UserData = 0
                };
            }

            using MeshShapeSettings sparseShapeSettings = MeshShapeSettings.Create(
                sparseVertices,
                sparseTriangles,
                ReadOnlySpan<PhysicsMaterial>.Empty);
            Shape sparseShape = sparseShapeSettings.CreateShape();
            return new ChunkBuildResult(
                chunk,
                source.Version,
                sparseShape,
                sparseTriangles.Length,
                true,
                sparseMesh.Positions,
                sparseMesh.WireframeEdges);
        }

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
        EnsureSpawnTerrainCoverage(
            position, Vector3.Zero,
            groundCheck ? "ground-check-cube" : "test-body",
            pinResident: groundCheck);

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
        if (motionType == MotionType.Dynamic)
            EnsureSpawnTerrainCoverage(position, Vector3.Zero, "cube-grid");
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
        if (!_staticGridBodies.Contains(bodyId))
            return false;

        _bodyInterface.GetPositionAndRotation(bodyId, out float3 rawPosition, out _);
        float3 rawVelocity = _bodyInterface.GetLinearVelocity(bodyId);
        EnsureSpawnTerrainCoverage(
            new Vector3(rawPosition.X, rawPosition.Y, rawPosition.Z),
            new Vector3(rawVelocity.X, rawVelocity.Y, rawVelocity.Z),
            "detached-cube-grid");

        _staticGridBodies.Remove(bodyId);
        _reportedFellThroughBodies.Remove(bodyId);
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

    internal void ClearActorTerrainPins()
    {
        _actorResidentChunks.Clear();
        _actorCriticalChunks.Clear();
        _actorCriticalPositions.Clear();
    }

    internal void BeginActorCriticalUpdate()
    {
        _actorCriticalChunks.Clear();
        _actorCriticalPositions.Clear();
    }

    internal void PinActorCriticalPosition(Vector3 position)
    {
        if (!IsFinite(position))
            return;

        Vector3 origin = _world.OriginMeters;
        int x = WorldToChunkX(position.X, origin);
        int y = WorldToChunkY(position.Y, origin);
        int z = WorldToChunkZ(position.Z, origin);
        _actorCriticalPositions.Add(position);
        var center = new TerrainPhysicsChunkCoord(x, y, z);
        _actorCriticalChunks.Add(center);
        _actorResidentChunks.Add(center);
        _desiredChunks.Add(center);
        QueueBuild(center);

        if (y > 0)
        {
            var below = new TerrainPhysicsChunkCoord(x, y - 1, z);
            _actorCriticalChunks.Add(below);
            _actorResidentChunks.Add(below);
            _desiredChunks.Add(below);
            QueueBuild(below);
        }
    }

    internal bool IsGridBodyStatic(uint bodyId) => _staticGridBodies.Contains(bodyId);

    internal void DestroyGridBody(uint bodyId, MutableCompoundShape compound)
    {
        if (_gridBodies.Remove(bodyId))
        {
            _staticGridBodies.Remove(bodyId);
            _bodyInterface.RemoveBody(bodyId);
            _bodyInterface.DestroyBody(bodyId);
            _reportedFellThroughBodies.Remove(bodyId);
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
            HumanoidCollisionBodyFilter,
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
        if (motionType == MotionType.Dynamic)
            EnsureSpawnTerrainCoverage(position, Vector3.Zero, "blueprint-body");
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

        _bodyInterface.GetPositionAndRotation(bodyId, out float3 rawPosition, out _);
        float3 rawVelocity = _bodyInterface.GetLinearVelocity(bodyId);
        EnsureSpawnTerrainCoverage(
            new Vector3(rawPosition.X, rawPosition.Y, rawPosition.Z),
            new Vector3(rawVelocity.X, rawVelocity.Y, rawVelocity.Z),
            "detached-blueprint-body");

        _reportedFellThroughBodies.Remove(bodyId);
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
            _reportedFellThroughBodies.Remove(bodyId);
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
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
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
            float columnSurfaceY = FindCollisionSurfaceHeight(
                source, sparseState, probeX, probeZ,
                surfacePosition.Y, TerrainWorldData.WorldHeightMeters);
            int surfaceChunkY = WorldToChunkY(columnSurfaceY, origin);
            bool columnReady = false;
            bool isCenterColumn = x == centerChunkX && z == centerChunkZ;
            bool centerSurfaceReady = false;
            int maxChunkY = (_world.HeightSamples - 2) / ChunkSizeMeters;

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
                if (pinResident)
                    _groundCheckResidentChunks.Add(chunk);
                if (pinActorResident)
                    _actorResidentChunks.Add(chunk);

                bool critical = isCenterColumn && candidate < 2;
                bool chunkReady;
                if (critical)
                {
                    if (pinActorResident)
                        _actorCriticalChunks.Add(chunk);
                    chunkReady = TryEnsureTerrainChunkResident(chunk, source);
                    if (!chunkReady)
                        QueueBuild(chunk);
                }
                else
                {
                    QueueBuild(chunk);
                    chunkReady = IsTerrainChunkReady(chunk, source.Version);
                }

                if (candidate == 0 && isCenterColumn)
                    centerSurfaceReady = chunkReady;
                columnReady |= chunkReady;
            }

            if (!columnReady)
                missingColumns++;

            if (isCenterColumn)
                centerColumnReady = centerSurfaceReady;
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

    private bool TryEnsureTerrainChunkResident(
        TerrainPhysicsChunkCoord chunk,
        TerrainDensitySnapshot? sharedSource = null)
    {
        long targetVersion = sharedSource?.Version ?? _world.Version;
        if (IsTerrainChunkReady(chunk, targetVersion))
            return true;

        bool hasBackgroundBuild = IsChunkBuildInProgress(chunk);
        if (hasBackgroundBuild)
            _dirtyChunks.Add(chunk);

        _queuedChunks.Remove(chunk);
        _queuedDirtyChunks.Remove(chunk);
        ChunkBuildResult result;
        try
        {
            TerrainDensitySnapshot snapshot = sharedSource ?? _world.CaptureDensitySnapshot();
            SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
            if (sparseState is not null && sparseState.SourceVersion != snapshot.Version)
            {
                TerrainDiagnostics.Engine(
                    $"VERSION_SYNC_DEFERRED stage=critical-build chunk={chunk} " +
                    $"sparseVersion={sparseState.SourceVersion} sourceVersion={snapshot.Version} retry=next-frame");
                QueueDirtyBuild(chunk);
                return false;
            }

            result = BuildChunk(snapshot, sparseState, chunk);
            if (result.VersionSyncDeferred)
            {
                result.Dispose();
                QueueDirtyBuild(chunk);
                return false;
            }
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Engine(
                $"PHYSICS_SPAWN_SUPPORT_BUILD_FAILED chunk={chunk} " +
                $"error={exception.GetBaseException().Message}");
            return false;
        }

        bool installed = InstallChunkBuildResult(result, TerrainSampleBounds.Empty);
        if (installed && !hasBackgroundBuild)
        {
            _dirtyChunks.Remove(chunk);
            ClearDirtyChunkMetadata(chunk, result.SourceVersion);
        }
        return installed;
    }

    internal float FindSurfaceHeightNear(Vector3 referencePosition)
    {
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? state = Volatile.Read(ref _sparseBrickState);
        if (state is not null &&
            state.SourceVersion == source.Version &&
            TerrainSparseBrickMesher.TryFindSurfaceYNear(
                source,
                state.PageTable,
                referencePosition.X,
                referencePosition.Z,
                referencePosition.Y,
                TerrainWorldData.WorldHeightMeters,
                out float sparseSurfaceY))
            return sparseSurfaceY;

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

    private static float FindCollisionSurfaceHeight(
        TerrainDensitySnapshot source,
        SparseBrickPhysicsState? sparseState,
        float worldX,
        float worldZ,
        float referenceY,
        float maximumDistance)
    {
        if (sparseState is not null &&
            sparseState.SourceVersion == source.Version &&
            TerrainSparseBrickMesher.TryFindSurfaceYNear(
                source, sparseState.PageTable,
                worldX, worldZ, referenceY, maximumDistance,
                out float sparseSurfaceY))
            return sparseSurfaceY;

        if (TryFindTerrainDensitySurfaceY(
                source, worldX, worldZ,
                referenceY + maximumDistance,
                referenceY - maximumDistance,
                out float sourceSurfaceY))
            return sourceSurfaceY;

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

        _terrainBodyIds.Remove(collider.BodyId);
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
        _reportedFellThroughBodies.Remove(body.BodyId);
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
                ChunkBuildResult[] results = _buildTask.GetAwaiter().GetResult();
                foreach (ChunkBuildResult result in results)
                    result.Dispose();
            }
            catch
            {
                // Worker failures are reported by the frame loop; partial batches dispose their own shapes.
            }
            _buildTask = null;
            _buildingChunkCount = 0;
        }

        foreach (TerrainPhysicsChunkCoord chunk in _terrainBodies.Keys.ToArray())
            RemoveTerrainBody(chunk);
        _ragdollTerrainPins.Clear();
        while (_testBodies.Count > 0)
            RemoveTestBodyAt(_testBodies.Count - 1);

        CleanupNativeState();
    }

    private void CleanupNativeState()
    {
        DisposeHumanoidRagdollResources();
        DisposeHumanoidCapsules();
        _humanoidTerrainBodyFilter?.Dispose();
        _humanoidTerrainBodyFilter = null;
        if (_supportRaySettingsCreated)
        {
            _supportRaySettings.Dispose();
            _supportRaySettingsCreated = false;
        }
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

    private sealed class HumanoidTerrainBodyFilter : ManagedBodyFilter
    {
        private readonly HashSet<uint> _terrainBodyIds;

        public HumanoidTerrainBodyFilter(HashSet<uint> terrainBodyIds) =>
            _terrainBodyIds = terrainBodyIds;

        protected override bool ShouldCollide(uint bodyID) =>
            !_terrainBodyIds.Contains(bodyID);
    }

    private readonly record struct EmptyTerrainChunkEvaluation(long EvaluatedSourceVersion, int TriangleCount);
    private readonly record struct TerrainPhysicsChunkCoord(int X, int Y, int Z);

    private readonly record struct TerrainCollider(
        uint BodyId,
        Shape Shape,
        int TriangleCount,
        long SourceVersion,
        Vector3[] WireframeVertices,
        uint[] WireframeEdges);

    private sealed record SparseBrickPhysicsState(long SourceVersion, uint[] PageTable);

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
        public bool VersionSyncDeferred { get; }
        public Vector3[] WireframeVertices { get; }
        public uint[] WireframeEdges { get; }

        public ChunkBuildResult(
            TerrainPhysicsChunkCoord coordinate,
            long sourceVersion,
            Shape shape,
            int triangleCount,
            bool hasShape,
            Vector3[]? wireframeVertices = null,
            uint[]? wireframeEdges = null,
            bool versionSyncDeferred = false)
        {
            Coordinate = coordinate;
            SourceVersion = sourceVersion;
            Shape = shape;
            TriangleCount = triangleCount;
            HasShape = hasShape;
            VersionSyncDeferred = versionSyncDeferred;
            WireframeVertices = wireframeVertices ?? [];
            WireframeEdges = wireframeEdges ?? [];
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
