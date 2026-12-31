using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.Memory;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Simulation;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int EntityInstanceCapacity = 65536;
    private const int EntityVerticesPerMesh = 36;

    // BlueprintPrimitive is the source of truth for built-in mesh type IDs.
    // BlueprintSpawner stores this enum as EntityRenderData.MeshType.
    private static readonly BlueprintPrimitive[] BuiltInEntityPrimitiveTypes =
        Enum.GetValues<BlueprintPrimitive>();
    private EntityMeshAsset[] _entityMeshAssets = [];
    private bool _entityMeshCatalogAssigned;
    private int[] _entityMeshOffsets = new int[BuiltInEntityPrimitiveTypes.Length];
    private int[] _entityMeshVertexCounts = new int[BuiltInEntityPrimitiveTypes.Length];
    private int[] _entityBatchStarts = new int[BuiltInEntityPrimitiveTypes.Length];
    private int[] _entityBatchCounts = new int[BuiltInEntityPrimitiveTypes.Length];
    private int _entityGeometryVertexBytes;
    private int _entityGeometryIndexOffset;
    private int _entityGeometryBufferBytes;
    private int EntityMeshCount => BuiltInEntityPrimitiveTypes.Length + _entityMeshAssets.Length;
    private const float EntityNearPlane = 0.1f;
    private const float EntityFarPlane = 20_000f;
    private const int EntityGpuVertexStride = 96;
    private const int EntityGpuInstanceStride = 80;
    private const int EntityPushConstantSize = 112;

    // GLSL geometry SSBO is vec4[]: position, normal, baseColor, UV, material, emissive.
    [StructLayout(LayoutKind.Explicit, Size = EntityGpuVertexStride)]
    private struct EntityGpuVertex
    {
        [FieldOffset(0)] public Vector4 Position;
        [FieldOffset(16)] public Vector4 Normal;
        [FieldOffset(32)] public Vector4 Color;
        [FieldOffset(48)] public Vector4 TextureCoordinates;
        [FieldOffset(64)] public Vector4 Material;
        [FieldOffset(80)] public Vector4 Emissive;

        public EntityGpuVertex(
            Vector3 position,
            Vector3 normal,
            Vector4 color,
            Vector2 textureCoordinates,
            Vector4 material,
            Vector4 emissive)
        {
            Position = new Vector4(position, 1f);
            Normal = new Vector4(normal, 0f);
            Color = color;
            TextureCoordinates = new Vector4(textureCoordinates, 0f, 0f);
            Material = material;
            Emissive = emissive;
        }
    }

    // std430 EntityInstance: four vec4 values followed by uvec4 metadata.
    [StructLayout(LayoutKind.Explicit, Size = EntityGpuInstanceStride)]
    private struct EntityGpuInstance
    {
        [FieldOffset(0)] public Vector4 Position;
        [FieldOffset(16)] public Vector4 Rotation;
        [FieldOffset(32)] public Vector4 Scale;
        [FieldOffset(48)] public Vector4 BaseColor;
        [FieldOffset(64)] public uint MeshType;
        [FieldOffset(68)] public uint Flags;
        [FieldOffset(72)] public uint OwnerId;
        [FieldOffset(76)] public uint NodeIndex;
    }

    // Seven vec4 values: six camera/effect lanes plus the live world sun.
    [StructLayout(LayoutKind.Explicit, Size = EntityPushConstantSize)]
    private struct EntityPushConstants
    {
        [FieldOffset(0)] public Vector4 CameraPosition;
        [FieldOffset(16)] public Vector4 Forward;
        [FieldOffset(32)] public Vector4 Right;
        [FieldOffset(48)] public Vector4 Up;
        [FieldOffset(64)] public Vector4 Projection;
        [FieldOffset(80)] public Vector4 Effects;
        [FieldOffset(96)] public Vector4 Sun;
    }

    public bool EntityInstancedPassReady => _entityResourcesReady;

    public void SetEntityMeshAssets(IReadOnlyList<EntityMeshAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (_instancedPassInitAttempted || _entityResourcesReady)
            throw new InvalidOperationException(
                "Entity mesh assets must be assigned before the first entity pass initialization.");

        _entityMeshAssets = assets.Count == 0 ? [] : assets.ToArray();
        EnsureEntityMeshTables();
        _entityMeshCatalogAssigned = true;
        TerrainDiagnostics.Gpu(
            $"ENTITY_MESH_CATALOG_READY builtIn={BuiltInEntityPrimitiveTypes.Length} " +
            $"imported={_entityMeshAssets.Length} total={EntityMeshCount} " +
            $"fallback={( _entityMeshAssets.Length == 0 ? "procedural" : "procedural+gltf")}");
        
        // This is the first legal initialization point: the GLB catalog is ready,
        // or the empty catalog explicitly selects the built-in procedural meshes.
        EnsureEntityInstancedResources();
    }

    private void EnsureEntityMeshTables()
    {
        int expectedCount = BuiltInEntityPrimitiveTypes.Length + _entityMeshAssets.Length;
        if (_entityMeshOffsets.Length != expectedCount)
            _entityMeshOffsets = new int[expectedCount];
        if (_entityMeshVertexCounts.Length != expectedCount)
            _entityMeshVertexCounts = new int[expectedCount];
        if (_entityBatchStarts.Length != expectedCount)
            _entityBatchStarts = new int[expectedCount];
        if (_entityBatchCounts.Length != expectedCount)
            _entityBatchCounts = new int[expectedCount];

        if (_entityMeshOffsets.Length != EntityMeshCount ||
            _entityMeshVertexCounts.Length != EntityMeshCount ||
            _entityBatchStarts.Length != EntityMeshCount ||
            _entityBatchCounts.Length != EntityMeshCount)
            throw new InvalidOperationException(
                $"Entity mesh table mismatch: expected={EntityMeshCount}, " +
                $"offsets={_entityMeshOffsets.Length}, vertices={_entityMeshVertexCounts.Length}, " +
                $"batchStarts={_entityBatchStarts.Length}, batchCounts={_entityBatchCounts.Length}.");
    }

    private static void ValidateEntityGpuLayouts()
    {
        static int Offset<T>(string field) where T : struct =>
            Marshal.OffsetOf<T>(field).ToInt32();

        bool valid =
            sizeof(EntityGpuVertex) == EntityGpuVertexStride &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.Position)) == 0 &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.Normal)) == 16 &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.Color)) == 32 &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.TextureCoordinates)) == 48 &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.Material)) == 64 &&
            Offset<EntityGpuVertex>(nameof(EntityGpuVertex.Emissive)) == 80 &&
            sizeof(EntityGpuInstance) == EntityGpuInstanceStride &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.Position)) == 0 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.Rotation)) == 16 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.Scale)) == 32 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.BaseColor)) == 48 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.MeshType)) == 64 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.Flags)) == 68 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.OwnerId)) == 72 &&
            Offset<EntityGpuInstance>(nameof(EntityGpuInstance.NodeIndex)) == 76 &&
            sizeof(EntityPushConstants) == EntityPushConstantSize &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.CameraPosition)) == 0 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Forward)) == 16 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Right)) == 32 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Up)) == 48 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Projection)) == 64 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Effects)) == 80 &&
            Offset<EntityPushConstants>(nameof(EntityPushConstants.Sun)) == 96;

        if (!valid)
            throw new InvalidOperationException(
                $"Entity GPU layout mismatch: vertex={sizeof(EntityGpuVertex)}/{EntityGpuVertexStride}, " +
                $"instance={sizeof(EntityGpuInstance)}/{EntityGpuInstanceStride}, " +
                $"push={sizeof(EntityPushConstants)}/{EntityPushConstantSize}.");
    }

    private struct EntityFrameBuffer
    {
        public VkBuffer Buffer;
        public VmaAllocation Allocation;
        public void* Mapped;
    }

    private VkBuffer _entityGeometryBuffer;
    private VmaAllocation _entityGeometryAllocation;
    private bool _entityGeometryCreated;
    private EntityFrameBuffer[] _entityInstanceBuffers = [];
    private VkDescriptorSetLayout _entityDescriptorSetLayout;
    private VkDescriptorPool _entityDescriptorPool;
    private VkDescriptorSet[] _entityDescriptorSets = [];
    private VkPipelineLayout _entityPipelineLayout;
    private VkPipeline _entityPipeline;
    private bool _entityDescriptorSetLayoutCreated;
    private bool _entityDescriptorPoolCreated;
    private bool _entityPipelineLayoutCreated;
    private bool _entityPipelineCreated;
    private bool _entityResourcesReady;
    private bool _instancedPassInitAttempted;
    private int _entityPipelineWidth;
    private int _entityPipelineHeight;
    private int _entityWindowFrames;
    private long _entityWindowInstances;
    private int _entityWindowDrawCalls;
    private long _entityWindowStartTimestamp;

    private static EntityGpuVertex[] BuildEntityGeometry()
    {
        if (BuiltInEntityPrimitiveTypes.Length != 4 ||
            BuiltInEntityPrimitiveTypes[0] != BlueprintPrimitive.Box ||
            BuiltInEntityPrimitiveTypes[1] != BlueprintPrimitive.Capsule ||
            BuiltInEntityPrimitiveTypes[2] != BlueprintPrimitive.Cylinder ||
            BuiltInEntityPrimitiveTypes[3] != BlueprintPrimitive.Wedge ||
            (int)BlueprintPrimitive.Box != 0 ||
            (int)BlueprintPrimitive.Capsule != 1 ||
            (int)BlueprintPrimitive.Cylinder != 2 ||
            (int)BlueprintPrimitive.Wedge != 3)
            throw new InvalidOperationException(
                $"BlueprintPrimitive registry is not fully implemented by EntityInstancedPass. " +
                $"registered=[{string.Join(",", BuiltInEntityPrimitiveTypes)}].");

        var vertices = new EntityGpuVertex[
            EntityVerticesPerMesh * BuiltInEntityPrimitiveTypes.Length];
        int cursor = 0;

        static Vector2 DefaultUv(Vector3 p) => new(p.X * 0.5f + 0.5f, p.Z * 0.5f + 0.5f);
        static void AddTriangle(Span<EntityGpuVertex> output, ref int index, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 cross = Vector3.Cross(b - a, c - a);
            float areaSquared = cross.LengthSquared();
            if (!float.IsFinite(areaSquared) || areaSquared <= 1e-10f)
                throw new InvalidOperationException("Procedural entity mesh contains a degenerate triangle.");
            Vector3 normal = Vector3.Normalize(cross);
            Vector4 defaultMaterial = new(0f, 0.82f, 0.42f, 1f);
            output[index++] = new EntityGpuVertex(a, normal, Vector4.One, DefaultUv(a), defaultMaterial, Vector4.Zero);
            output[index++] = new EntityGpuVertex(b, normal, Vector4.One, DefaultUv(b), defaultMaterial, Vector4.Zero);
            output[index++] = new EntityGpuVertex(c, normal, Vector4.One, DefaultUv(c), defaultMaterial, Vector4.Zero);
        }

        static void AddQuad(Span<EntityGpuVertex> output, ref int index, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            AddTriangle(output, ref index, a, b, c);
            AddTriangle(output, ref index, a, c, d);
        }

        static void AddQuadFan(Span<EntityGpuVertex> output, ref int index, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            Vector3 center = (a + b + c + d) * 0.25f;
            AddTriangle(output, ref index, a, b, center);
            AddTriangle(output, ref index, b, c, center);
            AddTriangle(output, ref index, c, d, center);
            AddTriangle(output, ref index, d, a, center);
        }

        Span<EntityGpuVertex> box = vertices.AsSpan(
            (int)BlueprintPrimitive.Box * EntityVerticesPerMesh, EntityVerticesPerMesh);
        Vector3 nnn = new(-1f, -1f, -1f), pnn = new(1f, -1f, -1f);
        Vector3 ppn = new(1f, 1f, -1f), npn = new(-1f, 1f, -1f);
        Vector3 nnp = new(-1f, -1f, 1f), pnp = new(1f, -1f, 1f);
        Vector3 ppp = new(1f, 1f, 1f), npp = new(-1f, 1f, 1f);
        AddQuad(box, ref cursor, nnn, npn, ppn, pnn);
        AddQuad(box, ref cursor, nnp, pnp, ppp, npp);
        AddQuad(box, ref cursor, nnn, nnp, npp, npn);
        AddQuad(box, ref cursor, pnn, ppn, ppp, pnp);
        AddQuad(box, ref cursor, npn, npp, ppp, ppn);
        AddQuad(box, ref cursor, nnn, pnn, pnp, nnp);

        cursor = (int)BlueprintPrimitive.Capsule * EntityVerticesPerMesh;
        Span<EntityGpuVertex> capsule = vertices.AsSpan(cursor, EntityVerticesPerMesh);
        const int ringSegments = 6;
        Span<Vector3> ring = stackalloc Vector3[ringSegments];
        for (int i = 0; i < ringSegments; i++)
        {
            float angle = i * (MathF.Tau / ringSegments);
            ring[i] = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
        }
        Vector3 top = new(0f, 1f, 0f), bottom = new(0f, -1f, 0f);
        int capsuleCursor = 0;
        for (int i = 0; i < ringSegments; i++)
        {
            int next = (i + 1) % ringSegments;
            AddTriangle(capsule, ref capsuleCursor, ring[next], ring[i], top);
            AddTriangle(capsule, ref capsuleCursor, ring[i], ring[next], bottom);
        }

        cursor = (int)BlueprintPrimitive.Cylinder * EntityVerticesPerMesh;
        Span<EntityGpuVertex> cylinder = vertices.AsSpan(cursor, EntityVerticesPerMesh);
        Span<Vector3> lower = stackalloc Vector3[3];
        Span<Vector3> upper = stackalloc Vector3[3];
        for (int i = 0; i < 3; i++)
        {
            float angle = (i + 0.5f) * (MathF.Tau / 3f);
            float x = MathF.Cos(angle), z = MathF.Sin(angle);
            lower[i] = new Vector3(x, -1f, z);
            upper[i] = new Vector3(x, 1f, z);
        }
        int cylinderCursor = 0;
        for (int i = 0; i < 3; i++)
        {
            int next = (i + 1) % 3;
            AddQuad(cylinder, ref cylinderCursor, lower[i], upper[i], upper[next], lower[next]);
            AddTriangle(cylinder, ref cylinderCursor, Vector3.UnitY, upper[next], upper[i]);
            AddTriangle(cylinder, ref cylinderCursor, -Vector3.UnitY, lower[i], lower[next]);
        }

        cursor = (int)BlueprintPrimitive.Wedge * EntityVerticesPerMesh;
        Span<EntityGpuVertex> wedge = vertices.AsSpan(cursor, EntityVerticesPerMesh);
        Vector3 a = new(-1f, -1f, -1f), b = new(1f, -1f, -1f);
        Vector3 c = new(-1f, -1f, 1f), d = new(1f, -1f, 1f);
        Vector3 e = new(-1f, 1f, 1f), f = new(1f, 1f, 1f);
        int wedgeCursor = 0;
        AddQuad(wedge, ref wedgeCursor, a, b, d, c);
        AddQuadFan(wedge, ref wedgeCursor, c, d, f, e);
        AddTriangle(wedge, ref wedgeCursor, a, c, e);
        AddTriangle(wedge, ref wedgeCursor, b, f, d);
        AddQuadFan(wedge, ref wedgeCursor, a, e, f, b);
        if (capsuleCursor != EntityVerticesPerMesh ||
            cylinderCursor != EntityVerticesPerMesh ||
            wedgeCursor != EntityVerticesPerMesh)
            throw new InvalidOperationException(
                $"Procedural entity mesh vertex count mismatch: capsule={capsuleCursor}, " +
                $"cylinder={cylinderCursor}, wedge={wedgeCursor}, expected={EntityVerticesPerMesh}.");
        return vertices;
    }

    private bool EnsureEntityInstancedResources()
    {
        if (!_entityMeshCatalogAssigned)
            return false;

        if (_entityResourcesReady)
        {
            if (_entityPipelineWidth != _extent.Width ||
                _entityPipelineHeight != _extent.Height)
            {
                if (_entityPipelineCreated)
                    _device.DestroyPipeline(_entityPipeline, null);
                _entityPipelineCreated = false;
                if (_entityPipelineLayoutCreated)
                    _device.DestroyPipelineLayout(_entityPipelineLayout, null);
                _entityPipelineLayoutCreated = false;
                CreateEntityPipeline();
                TerrainDiagnostics.Gpu(
                    $"INSTANCED_PASS_PIPELINE_RESIZED width={_extent.Width} height={_extent.Height}");
            }
            return true;
        }

        if (_instancedPassInitAttempted)
            return false;

        _instancedPassInitAttempted = true;
        long started = Stopwatch.GetTimestamp();
        try
        {
            BootTrace.Step("EntityInstancedPass.ValidateMeshTables BEGIN");
            EnsureEntityMeshTables();
            BootTrace.Step(
                $"EntityInstancedPass.ValidateMeshTables DONE meshCount={EntityMeshCount} " +
                $"builtIn={BuiltInEntityPrimitiveTypes.Length} imported={_entityMeshAssets.Length}");
            BootTrace.Step("EntityInstancedPass.ValidateGpuLayout BEGIN");
            ValidateEntityGpuLayouts();
            BootTrace.Step(
                $"EntityInstancedPass.ValidateGpuLayout DONE vertexStride={EntityGpuVertexStride} " +
                $"instanceStride={EntityGpuInstanceStride} pushBytes={EntityPushConstantSize}");

            BootTrace.Step("EntityInstancedPass.GeometryBuffer BEGIN");
            CreateEntityGeometryBuffer();
            BootTrace.Step("EntityInstancedPass.GeometryBuffer DONE");

            BootTrace.Step("EntityInstancedPass.InstanceBuffers BEGIN");
            CreateEntityInstanceBuffers();
            BootTrace.Step("EntityInstancedPass.InstanceBuffers DONE");

            BootTrace.Step("EntityInstancedPass.DescriptorResources BEGIN");
            CreateEntityDescriptorResources();
            BootTrace.Step("EntityInstancedPass.DescriptorResources DONE");

            BootTrace.Step("EntityInstancedPass.Pipeline BEGIN");
            CreateEntityPipeline();
            BootTrace.Step("EntityInstancedPass.Pipeline DONE");
            _entityResourcesReady = true;
            TerrainDiagnostics.Gpu(
                $"INSTANCED_PASS_READY instanceStride={EntityGpuInstanceStride} " +
                $"uboSize={EntityPushConstantSize} vertexStride={EntityGpuVertexStride} " +
                $"meshes={EntityMeshCount} importedMeshes={_entityMeshAssets.Length} " +
            $"vertices={_entityMeshOffsets[^1] + _entityMeshVertexCounts[^1]} " +
                $"instanceCapacity={EntityInstanceCapacity} framesInFlight={FramesInFlight} depth=shared-terrain");
            return true;
        }
        catch (Exception exception)
        {
            string error = exception.ToString();
            BootTrace.Step(
                $"EntityInstancedPass.INIT_FAILED type={exception.GetType().FullName} " +
                $"error={error}");
            TerrainDiagnostics.Gpu(
                $"INSTANCED_PASS_INIT_FAILED elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} " +
                $"error={error}");
            DestroyEntityInstancedPass();
            return false;
        }
    }

    private void CreateEntityGeometryBuffer()
    {
        EntityGpuVertex[] builtIn = BuildEntityGeometry();
        int totalVertexCount = builtIn.Length;
        int maximumMeshVertices = EntityVerticesPerMesh;

        for (int i = 0; i < _entityMeshAssets.Length; i++)
        {
            EntityMeshAsset asset = _entityMeshAssets[i];
            if (asset.Positions.Length < 3 ||
                asset.Positions.Length != asset.Normals.Length ||
                asset.Positions.Length != asset.Colors.Length ||
                asset.Positions.Length != asset.TextureCoordinates.Length ||
                (asset.Positions.Length % 3) != 0)
                throw new InvalidOperationException(
                    $"Invalid imported mesh '{asset.Name}': positions={asset.Positions.Length}, " +
                    $"normals={asset.Normals.Length}, colors={asset.Colors.Length}, " +
                    $"uvs={asset.TextureCoordinates.Length}.");

            totalVertexCount = checked(totalVertexCount + asset.Positions.Length);
            maximumMeshVertices = Math.Max(maximumMeshVertices, asset.Positions.Length);
        }

        var vertices = new EntityGpuVertex[totalVertexCount];
        builtIn.CopyTo(vertices, 0);

        int builtInCursor = 0;
        for (int mesh = 0; mesh < BuiltInEntityPrimitiveTypes.Length; mesh++)
        {
            _entityMeshOffsets[mesh] = builtInCursor;
            _entityMeshVertexCounts[mesh] = EntityVerticesPerMesh;
            builtInCursor += EntityVerticesPerMesh;
        }

        int vertexCursor = builtIn.Length;
        for (int assetIndex = 0; assetIndex < _entityMeshAssets.Length; assetIndex++)
        {
            EntityMeshAsset asset = _entityMeshAssets[assetIndex];
            int meshIndex = BuiltInEntityPrimitiveTypes.Length + assetIndex;
            _entityMeshOffsets[meshIndex] = vertexCursor;
            _entityMeshVertexCounts[meshIndex] = asset.Positions.Length;
            EntityPbrMaterial material = asset.Material;
            Vector4 materialData = new(
                assetIndex + 1,
                material.MetallicFactor,
                material.RoughnessFactor,
                material.NormalScale);
            Vector4 emissiveData = new(material.EmissiveFactor, 0f);
            for (int vertex = 0; vertex < asset.Positions.Length; vertex++)
                vertices[vertexCursor + vertex] =
                    new EntityGpuVertex(
                        asset.Positions[vertex],
                        asset.Normals[vertex],
                        asset.Colors[vertex],
                        asset.TextureCoordinates[vertex],
                        materialData,
                        emissiveData);
            vertexCursor += asset.Positions.Length;
        }

        uint[] indices = new uint[maximumMeshVertices];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = (uint)i;

        ValidateEntityGpuLayouts();

        int vertexBytes = checked(MemoryMarshal.AsBytes(vertices.AsSpan()).Length);
        int indexBytes = checked(MemoryMarshal.AsBytes(indices.AsSpan()).Length);
        if (vertexBytes <= 0 || indexBytes <= 0 || (vertexBytes % sizeof(uint)) != 0)
            throw new InvalidOperationException(
                $"Invalid entity geometry buffer layout: vertexBytes={vertexBytes}, indexBytes={indexBytes}.");

        _entityGeometryVertexBytes = vertexBytes;
        _entityGeometryIndexOffset = vertexBytes;
        _entityGeometryBufferBytes = checked(vertexBytes + indexBytes);
        int totalBytes = Math.Max(256, _entityGeometryBufferBytes);
        BootTrace.Step($"Vulkan.VMA.CreateEntityGeometryBuffer BEGIN bytes={totalBytes} vertexBytes={vertexBytes} indexBytes={indexBytes}");
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(totalBytes),
                Usage = VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndexBufferBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out _entityGeometryBuffer,
            out _entityGeometryAllocation,
            out VmaAllocationInfo info);
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Entity geometry VMA allocation failed: {result}.");
        BootTrace.Step("Vulkan.VMA.CreateEntityGeometryBuffer DONE");

        _entityGeometryCreated = true;
        if (info.PMappedData == null)
            throw new InvalidOperationException("Entity geometry VMA allocation was not mapped.");
        Span<byte> mapped = new(info.PMappedData, totalBytes);
        MemoryMarshal.AsBytes(vertices.AsSpan()).CopyTo(mapped);
        MemoryMarshal.AsBytes(indices.AsSpan()).CopyTo(mapped[vertexBytes..]);
        BootTrace.Step("Vulkan.VMA.FlushEntityGeometry BEGIN");
        _allocator.FlushAllocation(_entityGeometryAllocation, ByteSize.Zero, ByteSize.Of(vertexBytes + indexBytes));
        BootTrace.Step("Vulkan.VMA.FlushEntityGeometry DONE");
    }

    private void CreateEntityInstanceBuffers()
    {
        _entityInstanceBuffers = new EntityFrameBuffer[FramesInFlight];
        int bytes = Math.Max(256, checked(EntityInstanceCapacity * sizeof(EntityGpuInstance)));
        for (int i = 0; i < FramesInFlight; i++)
        {
            BootTrace.Step($"Vulkan.VMA.CreateEntityInstanceBuffer BEGIN frame={i} bytes={bytes}");
            VkResult result = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = ByteSize.Of(bytes),
                    Usage = VkBufferUsageFlags.StorageBufferBit,
                    SharingMode = VkSharingMode.Exclusive
                },
                new VmaAllocationCreateInfo
                {
                    Usage = VmaMemoryUsage.Auto,
                    Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                            VmaAllocationCreateFlags.MappedBit
                },
                out VkBuffer buffer,
                out VmaAllocation allocation,
                out VmaAllocationInfo info);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"Entity instance VMA allocation failed at frame {i}: {result}.");
            BootTrace.Step($"Vulkan.VMA.CreateEntityInstanceBuffer DONE frame={i}");

            _entityInstanceBuffers[i] = new EntityFrameBuffer
            {
                Buffer = buffer,
                Allocation = allocation,
                Mapped = info.PMappedData
            };
            if (info.PMappedData == null)
                throw new InvalidOperationException($"Entity instance VMA allocation at frame {i} was not mapped.");
        }
    }

    private void CreateEntityDescriptorResources()
    {
        CreateEntityPbrTextureResources();
        if (!_entityGeometryCreated || _entityGeometryBuffer.IsNull())
            throw new InvalidOperationException("Entity geometry buffer must exist before descriptor creation.");
        if (_entityInstanceBuffers.Length != FramesInFlight)
            throw new InvalidOperationException(
                $"Expected {FramesInFlight} frame-local instance buffers, got {_entityInstanceBuffers.Length}.");

        int geometryRange = _entityGeometryVertexBytes;
        int instanceRange = Math.Max(256, checked(EntityInstanceCapacity * sizeof(EntityGpuInstance)));
        for (int i = 0; i < FramesInFlight; i++)
        {
            if (_entityInstanceBuffers[i].Buffer.IsNull() || _entityInstanceBuffers[i].Mapped == null)
                throw new InvalidOperationException($"Entity instance buffer {i} is null or unmapped.");
        }

        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[6];
        for (int i = 0; i < 2; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.VertexBit
            };
        }
        for (int i = 2; i < 6; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
        }

        BootTrace.Step("Vulkan.CreateDescriptorSetLayout BEGIN bindings=6");
        _entityDescriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = 6,
                Bindings = bindings
            }, null);
        _entityDescriptorSetLayoutCreated = true;
        BootTrace.Step("Vulkan.CreateDescriptorSetLayout DONE");

        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[2];
        sizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = FramesInFlight * 2
        };
        sizes[1] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = FramesInFlight * 4
        };
        BootTrace.Step(
            $"Vulkan.CreateDescriptorPool BEGIN maxSets={FramesInFlight} " +
            $"storageDescriptors={FramesInFlight * 2} sampledImages={FramesInFlight * 4}");
        _entityDescriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = FramesInFlight,
                PoolSizeCount = 2,
                PoolSizes = sizes
            }, null);
        _entityDescriptorPoolCreated = true;
        BootTrace.Step("Vulkan.CreateDescriptorPool DONE");

        VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[FramesInFlight];
        for (int i = 0; i < FramesInFlight; i++)
            setLayouts[i] = _entityDescriptorSetLayout;

        _entityDescriptorSets = new VkDescriptorSet[FramesInFlight];
        BootTrace.Step($"Vulkan.AllocateDescriptorSets BEGIN setCount={FramesInFlight} layoutArrayLength={FramesInFlight}");
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _entityDescriptorPool,
                DescriptorSetCount = FramesInFlight,
                SetLayouts = setLayouts
            },
            _entityDescriptorSets);
        BootTrace.Step("Vulkan.AllocateDescriptorSets DONE");

        VkDescriptorBufferInfo* bufferInfos = stackalloc VkDescriptorBufferInfo[FramesInFlight * 2];
        VkDescriptorImageInfo* imageInfos = stackalloc VkDescriptorImageInfo[FramesInFlight * 4];
        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[FramesInFlight * 6];
        if (geometryRange <= 0 || instanceRange <= 0 || _entityPbrSampler.IsNull())
            throw new InvalidOperationException(
                $"Invalid entity descriptors: geometry={geometryRange}, instances={instanceRange}, " +
                $"pbrLayers={_entityPbrLayerCount}.");
        VkImageView[] textureViews = EntityPbrTextureViews;
        BootTrace.Step(
            $"Vulkan.EntityDescriptorArrays READY layouts={FramesInFlight} " +
            $"buffers={FramesInFlight * 2} images={FramesInFlight * 4} " +
            $"writes={FramesInFlight * 6} geometryRange={geometryRange} instanceRange={instanceRange}");
        for (int frame = 0; frame < FramesInFlight; frame++)
        {
            bufferInfos[frame * 2] = new VkDescriptorBufferInfo
            {
                Buffer = _entityGeometryBuffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of(geometryRange)
            };
            bufferInfos[frame * 2 + 1] = new VkDescriptorBufferInfo
            {
                Buffer = _entityInstanceBuffers[frame].Buffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of(instanceRange)
            };

            for (int binding = 0; binding < 2; binding++)
            {
                int index = frame * 6 + binding;
                writes[index] = new VkWriteDescriptorSet
                {
                    DstSet = _entityDescriptorSets[frame],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = &bufferInfos[frame * 2 + binding]
                };
            }

            for (int texture = 0; texture < 4; texture++)
            {
                int infoIndex = frame * 4 + texture;
                int writeIndex = frame * 6 + texture + 2;
                imageInfos[infoIndex] = new VkDescriptorImageInfo
                {
                    Sampler = _entityPbrSampler,
                    ImageView = textureViews[texture],
                    ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
                };
                writes[writeIndex] = new VkWriteDescriptorSet
                {
                    DstSet = _entityDescriptorSets[frame],
                    DstBinding = texture + 2,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.CombinedImageSampler,
                    ImageInfo = &imageInfos[infoIndex]
                };
            }
        }

        BootTrace.Step(
            $"Vulkan.UpdateDescriptorSets BEGIN writes={FramesInFlight * 6} " +
            $"buffers={FramesInFlight * 2} images={FramesInFlight * 4}");
        _device.UpdateDescriptorSets(
            new ReadOnlySpan<VkWriteDescriptorSet>(writes, FramesInFlight * 6), []);
        BootTrace.Step("Vulkan.UpdateDescriptorSets DONE");
    }

    private void CreateEntityPipeline()
    {
        BootTrace.Step("ShaderC.CreateCompiler BEGIN");
        using var compiler = ShaderC.CreateCompiler();
        BootTrace.Step("ShaderC.CreateCompiler DONE");
        using var options = ShaderC.CreateCompilerOptions();

        BootTrace.Step("EntityInstancedPass.ReadVertexShader BEGIN");
        byte[] vertexSource = ReadEmbeddedResource(
            "RimClone.Engine.Graphics.Shaders.EntityInstanced.vert");
        BootTrace.Step($"EntityInstancedPass.ReadVertexShader DONE bytes={vertexSource.Length}");
        BootTrace.Step("EntityInstancedPass.ReadFragmentShader BEGIN");
        byte[] fragmentSource = ReadEmbeddedResource(
            "RimClone.Engine.Graphics.Shaders.EntityInstanced.frag");
        BootTrace.Step($"EntityInstancedPass.ReadFragmentShader DONE bytes={fragmentSource.Length}");

        BootTrace.Step("ShaderC.CompileVertexShader BEGIN");
        using var vertexSpirv = compiler.Compile(
            vertexSource, ShaderKind.VertexShader,
            "entity-instanced-vertex"u8, "main"u8, options);
        BootTrace.Step($"ShaderC.CompileVertexShader DONE bytes={vertexSpirv.GetLength()}");
        BootTrace.Step("ShaderC.CompileFragmentShader BEGIN");
        using var fragmentSpirv = compiler.Compile(
            fragmentSource, ShaderKind.FragmentShader,
            "entity-instanced-fragment"u8, "main"u8, options);
        BootTrace.Step($"ShaderC.CompileFragmentShader DONE bytes={fragmentSpirv.GetLength()}");

        VkShaderModule vertexModule = default;
        VkShaderModule fragmentModule = default;
        bool shaderStagesOwnModules = false;
        try
        {
            BootTrace.Step("Vulkan.CreateVertexShaderModule BEGIN");
            vertexModule = ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(vertexSpirv.GetBytes(), checked((int)vertexSpirv.GetLength())),
                null);
            BootTrace.Step("Vulkan.CreateVertexShaderModule DONE");

            BootTrace.Step("Vulkan.CreateFragmentShaderModule BEGIN");
            fragmentModule = ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(fragmentSpirv.GetBytes(), checked((int)fragmentSpirv.GetLength())),
                null);
            BootTrace.Step("Vulkan.CreateFragmentShaderModule DONE");

            BootTrace.Step("Vulkan.ShaderStages.Create BEGIN");
            using var stages = new ShaderStages(
                _device,
                [
                    Presets.ShaderStage.Vertex(vertexModule),
                    Presets.ShaderStage.Fragment(fragmentModule)
                ], null);

            // ShaderStages takes ownership of the supplied shader modules and
            // destroys them from Dispose. Clear our local handles immediately
            // so the fallback cleanup below cannot release them a second time.
            shaderStagesOwnModules = true;
            vertexModule = default;
            fragmentModule = default;
            BootTrace.Step($"Vulkan.ShaderStages.Create DONE stageCount={stages.Count}");

            VkPushConstantRange pushRange = new()
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)EntityPushConstantSize
            };
            VkDescriptorSetLayout setLayout = _entityDescriptorSetLayout;
            BootTrace.Step("Vulkan.CreatePipelineLayout BEGIN setLayoutCount=1 pushConstantRangeCount=1");
            _entityPipelineLayout = _device.CreatePipelineLayout(
                new VkPipelineLayoutCreateInfo
                {
                    SetLayoutCount = 1,
                    SetLayouts = &setLayout,
                    PushConstantRangeCount = 1,
                    PushConstantRanges = &pushRange
                }, null);
            _entityPipelineLayoutCreated = true;
            BootTrace.Step("Vulkan.CreatePipelineLayout DONE");

            // Geometry is fetched from SSBO binding 0 in the vertex shader.
            // No VkVertexInputBindingDescription / AttributeDescription arrays are required:
            // both counts and both pointers stay zero/null.
            VkPipelineVertexInputStateCreateInfo vertexInput = new();
            VkViewport viewport = new()
            {
                Width = _extent.Width,
                Height = _extent.Height,
                MinDepth = 0f,
                MaxDepth = 1f
            };
            VkRect2D scissor = new(_extent);
            VkPipelineViewportStateCreateInfo viewportState = new()
            {
                ViewportCount = 1,
                Viewports = &viewport,
                ScissorCount = 1,
                Scissors = &scissor
            };
            VkPipelineDepthStencilStateCreateInfo depthState = new()
            {
                DepthTestEnable = true,
                DepthWriteEnable = true,
                DepthCompareOp = VkCompareOp.LessOrEqual,
                DepthBoundsTestEnable = false,
                StencilTestEnable = false
            };
            VkPipelineColorBlendAttachmentState blendAttachment = new()
            {
                BlendEnable = true,
                SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
                DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = VkBlendOp.Add,
                SrcAlphaBlendFactor = VkBlendFactor.One,
                DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = VkBlendOp.Add,
                ColorWriteMask = VkColorComponentFlags.RBit |
                                 VkColorComponentFlags.GBit |
                                 VkColorComponentFlags.BBit |
                                 VkColorComponentFlags.ABit
            };
            VkPipelineColorBlendStateCreateInfo blendState = new()
            {
                AttachmentCount = 1,
                Attachments = &blendAttachment
            };
            using var rasterization = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
                new VkPipelineRasterizationStateCreateInfo
                {
                    CullMode = VkCullModeFlags.None,
                    LineWidth = 1f,
                    FrontFace = VkFrontFace.Clockwise
                });

            if (stages.Count != 2 ||
                viewportState.ViewportCount != 1 ||
                viewportState.ScissorCount != 1 ||
                blendState.AttachmentCount != 1 ||
                sizeof(EntityPushConstants) != EntityPushConstantSize)
                throw new InvalidOperationException(
                    $"Invalid entity pipeline counts: stages={stages.Count}, viewport={viewportState.ViewportCount}, " +
                    $"scissor={viewportState.ScissorCount}, colorAttachments={blendState.AttachmentCount}, " +
                    $"pushBytes={sizeof(EntityPushConstants)}.");

            BootTrace.Step($"Vulkan.vkCreateGraphicsPipelines BEGIN stageCount={stages.Count} viewportCount={viewportState.ViewportCount} scissorCount={viewportState.ScissorCount} colorAttachments={blendState.AttachmentCount}");
            VkPipeline pipeline = _device.CreateGraphicsPipeline(
                VkPipelineCache.NullHandle,
                new VkGraphicsPipelineCreateInfo
                {
                    StageCount = stages.Count,
                    Stages = stages,
                    VertexInputState = &vertexInput,
                    InputAssemblyState = Presets.InputAssembly.TriangleList,
                    ViewportState = &viewportState,
                    RasterizationState = rasterization,
                    MultisampleState = Presets.Multisample.None,
                    DepthStencilState = &depthState,
                    ColorBlendState = &blendState,
                    Layout = _entityPipelineLayout,
                    RenderPass = _renderPass,
                    Subpass = 0
                }, null);
            BootTrace.Step("Vulkan.vkCreateGraphicsPipelines DONE");
            _entityPipeline = pipeline;
            _entityPipelineCreated = true;
            _entityPipelineWidth = _extent.Width;
            _entityPipelineHeight = _extent.Height;
            if (shaderStagesOwnModules)
                BootTrace.Step("Vulkan.ShaderStages.Dispose BEGIN");
        }
        finally
        {
            // A using declaration disposes ShaderStages before entering this
            // outer finally block. That disposal releases both shader modules.
            if (shaderStagesOwnModules)
                BootTrace.Step("Vulkan.ShaderStages.Dispose DONE");

            if (!vertexModule.IsNull())
            {
                BootTrace.Step("Vulkan.DestroyVertexShaderModule BEGIN");
                _device.DestroyShaderModule(vertexModule, null);
                BootTrace.Step("Vulkan.DestroyVertexShaderModule DONE");
            }
            if (!fragmentModule.IsNull())
            {
                BootTrace.Step("Vulkan.DestroyFragmentShaderModule BEGIN");
                _device.DestroyShaderModule(fragmentModule, null);
                BootTrace.Step("Vulkan.DestroyFragmentShaderModule DONE");
            }
        }
    }

    private int PrepareEntityInstancedPass(
        CommandBuffer commandBuffer,
        int frameIndex,
        ReadOnlySpan<EntityRenderData> entities)
    {
        if (entities.IsEmpty || !_entityMeshCatalogAssigned ||
            !EnsureEntityInstancedResources())
            return 0;

        int instanceCount = Math.Min(entities.Length, EntityInstanceCapacity);
        EntityFrameBuffer frame = _entityInstanceBuffers[frameIndex];
        Span<EntityGpuInstance> gpuInstances = new((EntityGpuInstance*)frame.Mapped, instanceCount);
        Span<int> counts = stackalloc int[EntityMeshCount];
        Span<int> cursors = stackalloc int[EntityMeshCount];
        for (int i = 0; i < instanceCount; i++)
        {
            int mesh = Math.Clamp(entities[i].MeshType, 0, EntityMeshCount - 1);
            counts[mesh]++;
        }

        int batchOffset = 0;
        for (int mesh = 0; mesh < EntityMeshCount; mesh++)
        {
            _entityBatchStarts[mesh] = batchOffset;
            _entityBatchCounts[mesh] = counts[mesh];
            cursors[mesh] = batchOffset;
            batchOffset += counts[mesh];
        }

        for (int i = 0; i < instanceCount; i++)
        {
            EntityRenderData source = entities[i];
            int mesh = Math.Clamp(source.MeshType, 0, EntityMeshCount - 1);
            int slot = cursors[mesh]++;
            gpuInstances[slot] = new EntityGpuInstance
            {
                Position = new Vector4(source.Position, 1f),
                Rotation = new Vector4(
                    source.Rotation.X, source.Rotation.Y, source.Rotation.Z, source.Rotation.W),
                Scale = new Vector4(source.Scale, 0f),
                BaseColor = source.BaseColor,
                MeshType = checked((uint)_entityMeshOffsets[mesh]),
                Flags = source.Flags,
                OwnerId = source.OwnerId,
                NodeIndex = source.NodeIndex
            };
        }

        int bytes = checked(instanceCount * sizeof(EntityGpuInstance));
        _allocator.FlushAllocation(frame.Allocation, ByteSize.Zero, ByteSize.Of(bytes));

        // Record the host-to-device dependency before BeginRenderPass. A barrier
        // inside the active subpass would require a Vulkan self-dependency.
        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[2];
        barriers[0] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = frame.Buffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(bytes)
        };
        barriers[1] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.IndexReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _entityGeometryBuffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(_entityGeometryBufferBytes)
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.HostBit,
            VkPipelineStageFlags.VertexShaderBit | VkPipelineStageFlags.VertexInputBit,
            VkDependencyFlags.None, [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(barriers, 2), []);

        return instanceCount;
    }

    private void DrawEntityInstancedPass(
        CommandBuffer commandBuffer,
        int frameIndex,
        int instanceCount,
        float yaw,
        float pitch,
        float cameraDistance,
        float cameraFovDegrees,
        Vector3 cameraTarget,
        bool aiVision,
        Vector3 sunDirection,
        float directIntensity)
    {
        int drawCallsThisFrame = 0;
        if (instanceCount > 0)
        {
            TerrainCameraBasis basis = TerrainCameraBasis.Create(
                yaw, pitch, cameraDistance, cameraTarget, cameraFovDegrees,
                _extent.Width, _extent.Height);
            EntityPushConstants push = new()
            {
                CameraPosition = new Vector4(basis.Position, 0f),
                Forward = new Vector4(basis.Forward, 0f),
                Right = new Vector4(basis.Right, 0f),
                Up = new Vector4(basis.Up, 0f),
                Projection = new Vector4(
                    basis.FocalLength, basis.Aspect, EntityNearPlane, EntityFarPlane),
                Effects = new Vector4(aiVision ? 1f : 0f, 0f, 0f, 0f),
                Sun = new Vector4(
                    sunDirection.LengthSquared() > 1e-6f
                        ? Vector3.Normalize(sunDirection)
                        : Vector3.Normalize(new Vector3(-0.35f, 0.82f, -0.44f)),
                    Math.Clamp(directIntensity, 0f, 1f))
            };

            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _entityPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Graphics,
                _entityPipelineLayout,
                0,
                [_entityDescriptorSets[frameIndex]],
                []);
            commandBuffer.PushConstants(
                _entityPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                ByteSize.Zero,
                push);

            commandBuffer.PInvoke.vkCmdBindIndexBuffer.Invoke(
                commandBuffer.Handle,
                _entityGeometryBuffer,
                ByteSize.Of(_entityGeometryIndexOffset),
                VkIndexType.UInt32);
            for (int mesh = 0; mesh < EntityMeshCount; mesh++)
            {
                int meshInstances = _entityBatchCounts[mesh];
                if (meshInstances == 0)
                    continue;

                commandBuffer.PInvoke.vkCmdDrawIndexed.Invoke(
                    commandBuffer.Handle,
                    _entityMeshVertexCounts[mesh],
                    meshInstances,
                    0,
                    0,
                    _entityBatchStarts[mesh]);
                drawCallsThisFrame++;
            }
        }

        _entityWindowFrames++;
        _entityWindowInstances += instanceCount;
        _entityWindowDrawCalls += drawCallsThisFrame;
        if (_entityWindowFrames >= 120)
        {
            double elapsedMs = _entityWindowStartTimestamp == 0
                ? 0d
                : Stopwatch.GetElapsedTime(_entityWindowStartTimestamp).TotalMilliseconds;
            TerrainDiagnostics.Gpu(
                $"INSTANCED_PASS_WINDOW frames={_entityWindowFrames} instances={_entityWindowInstances} " +
                $"avgInstances={_entityWindowInstances / (double)_entityWindowFrames:0.##} " +
                $"drawCalls={_entityWindowDrawCalls} depth=terrain-loaded aiVision={aiVision} " +
                $"elapsedMs={elapsedMs:0.###}");
            _entityWindowFrames = 0;
            _entityWindowInstances = 0;
            _entityWindowDrawCalls = 0;
            _entityWindowStartTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private void DestroyEntityInstancedPass()
    {
        if (_entityPipelineCreated)
            _device.DestroyPipeline(_entityPipeline, null);
        _entityPipelineCreated = false;

        if (_entityPipelineLayoutCreated)
            _device.DestroyPipelineLayout(_entityPipelineLayout, null);
        _entityPipelineLayoutCreated = false;

        if (_entityDescriptorPoolCreated)
            _device.DestroyDescriptorPool(_entityDescriptorPool, null);
        _entityDescriptorPoolCreated = false;
        _entityDescriptorSets = [];

        if (_entityDescriptorSetLayoutCreated)
            _device.DestroyDescriptorSetLayout(_entityDescriptorSetLayout, null);
        _entityDescriptorSetLayoutCreated = false;

        DestroyEntityPbrTextureResources();

        if (_entityInstanceBuffers.Length > 0)
        {
            for (int i = 0; i < _entityInstanceBuffers.Length; i++)
            {
                EntityFrameBuffer frame = _entityInstanceBuffers[i];
                if (!frame.Buffer.IsNull())
                    _allocator.DestroyBuffer(frame.Buffer, frame.Allocation);
            }
        }
        _entityInstanceBuffers = [];

        _entityMeshAssets = [];
        _entityMeshOffsets = [];
        _entityMeshVertexCounts = [];
        _entityBatchStarts = [];
        _entityBatchCounts = [];
        _entityGeometryVertexBytes = 0;
        _entityGeometryIndexOffset = 0;
        _entityGeometryBufferBytes = 0;

        if (_entityGeometryCreated)
            _allocator.DestroyBuffer(_entityGeometryBuffer, _entityGeometryAllocation);
        _entityGeometryCreated = false;
        _entityResourcesReady = false;
    }
}
