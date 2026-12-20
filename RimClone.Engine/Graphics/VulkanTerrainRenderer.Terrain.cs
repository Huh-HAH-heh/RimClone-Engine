using System.Diagnostics;

using Brutal;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void UploadTerrainChunk(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        long started = Stopwatch.GetTimestamp();

        if (_terrainChunks.TryGetValue(packet.Chunk, out GpuChunk? previous) &&
            previous.GeometryHash == packet.GeometryHash)
        {
            TerrainDiagnostics.Gpu(
                $"UPLOAD_SKIP tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
                $"triangles={packet.TriangleCount} reason=unchanged");
            return;
        }

        TerrainGpuMeshData mesh = TerrainGpuMeshAdapter.Build(packet);
        double convertMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (mesh.Vertices.Length == 0 || mesh.Indices.Length == 0)
        {
            RemoveTerrainChunk(packet.Chunk);
            return;
        }

        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        VkResult vertexResult = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newBuffer,
            out VmaAllocation newAllocation,
            out VmaAllocationInfo vertexInfo);

        if (vertexResult != VkResult.Success)
            throw new InvalidOperationException($"VMA terrain vertex allocation failed: {vertexResult}.");

        ByteSize indexSize = ByteSize.Of(mesh.Indices);
        VkResult indexResult = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = indexSize,
                Usage = VkBufferUsageFlags.IndexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newIndexBuffer,
            out VmaAllocation newIndexAllocation,
            out VmaAllocationInfo indexInfo);

        if (indexResult != VkResult.Success)
        {
            _allocator.DestroyBuffer(newBuffer, newAllocation);
            throw new InvalidOperationException($"VMA terrain index allocation failed: {indexResult}.");
        }

        mesh.Vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)vertexInfo.PMappedData, mesh.Vertices.Length));
        mesh.Indices.AsSpan().CopyTo(
            new Span<int>((void*)indexInfo.PMappedData, mesh.Indices.Length));

        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);
        _allocator.FlushAllocation(newIndexAllocation, ByteSize.Zero, indexSize);

        // Meshlet topology and bounds are immutable with this geometry hash.
        // Upload them once; only the indirect instanceCount fields change per frame.
        GpuMeshletResources? meshletResources =
            packet.Chunk.X >= 0 && packet.Chunk.Y >= 0 && packet.Chunk.Z >= 0
                ? CreateMeshletGpuResources(mesh)
                : null;

        // Upload new buffers first. Retire old buffers only after the frame
        // fence confirms that the previous mesh is no longer in use.
        double waitMs = 0d;
        if (previous is not null)
        {
            long waitStarted = Stopwatch.GetTimestamp();
            _device.WaitForFence(_frameFence, -1);
            waitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;

            _allocator.DestroyBuffer(previous.Buffer, previous.Allocation);
            _allocator.DestroyBuffer(previous.IndexBuffer, previous.IndexAllocation);
            DestroyMeshletGpuResources(previous.MeshletResources);
            if (previous.HasWireBuffer)
            {
                _allocator.DestroyBuffer(previous.WireBuffer, previous.WireAllocation);
                _gpuVertexCount -= previous.WireVertexCount;
                _gpuVertexBytes -= previous.WireVertexBytes;
            }
            _gpuVertexCount -= previous.VertexCount;
            _gpuTriangleCount -= previous.TriangleCount;
            _gpuVertexBytes -= previous.VertexBytes;
            _gpuIndexBytes -= previous.IndexBytes;
        }

        long newVertexBytes = (long)vertexSize.Bytes;
        long newIndexBytes = (long)indexSize.Bytes;
        _terrainChunks[packet.Chunk] = new GpuChunk(
            newBuffer,
            newAllocation,
            newIndexBuffer,
            newIndexAllocation,
            mesh.DrawRanges,
            meshletResources,
            packet.GeometryHash,
            mesh.Vertices.Length,
            newVertexBytes,
            newIndexBytes,
            packet.TriangleCount,
            packet);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;
        _gpuIndexBytes += newIndexBytes;

        TerrainDiagnostics.Gpu(
            $"UPLOAD_INDEXED tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
            $"vertices={mesh.Vertices.Length} indices={mesh.Indices.Length} triangles={packet.TriangleCount} " +
            $"meshlets={meshletResources?.MeshletCount ?? 0} meshletIndices={mesh.MeshletIndices.Length} " +
            $"vertexBytes={newVertexBytes} indexBytes={newIndexBytes} " +
            $"replaced={previous is not null} meshConversion={convertMs:0.###}ms " +
            $"fenceWait={waitMs:0.###}ms total={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
    }

    public void RemoveTerrainChunk(TerrainChunkCoord coordinate)
    {
        Span<TerrainChunkCoord> single = stackalloc TerrainChunkCoord[1];
        single[0] = coordinate;
        RemoveTerrainChunks(single);
    }

    public void RemoveTerrainChunks(ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        bool hasBuffers = false;
        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (_terrainChunks.ContainsKey(coordinate))
            {
                hasBuffers = true;
                break;
            }
        }

        if (!hasBuffers)
            return;

        long waitStarted = Stopwatch.GetTimestamp();
        _device.WaitForFence(_frameFence, -1);
        double waitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
        if (waitMs >= 1d)
            TerrainDiagnostics.Gpu($"REMOVE_FENCE_WAIT tiles={coordinates.Length} elapsed={waitMs:0.###}ms");

        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
                continue;

            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            _allocator.DestroyBuffer(chunk.IndexBuffer, chunk.IndexAllocation);
            DestroyMeshletGpuResources(chunk.MeshletResources);
            if (chunk.HasWireBuffer)
            {
                _allocator.DestroyBuffer(chunk.WireBuffer, chunk.WireAllocation);
                _gpuVertexCount -= chunk.WireVertexCount;
                _gpuVertexBytes -= chunk.WireVertexBytes;
            }
            _gpuVertexCount -= chunk.VertexCount;
            _gpuTriangleCount -= chunk.TriangleCount;
            _gpuVertexBytes -= chunk.VertexBytes;
            _gpuIndexBytes -= chunk.IndexBytes;
            TerrainDiagnostics.Gpu(
                $"REMOVE tile={coordinate} vertices={chunk.VertexCount} triangles={chunk.TriangleCount}");
        }
    }
    

    private void EnsureTerrainWireBuffers(bool useDetailedSurface)
    {
        if (!useDetailedSurface)
            return;

        foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
        {
            if (coordinate.X < 0 || coordinate.Y < 0 || coordinate.Z < 0)
                continue;

            EnsureWireBuffer(_terrainChunks[coordinate]);
        }
    }

    private void EnsureWireBuffer(GpuChunk chunk)
    {
        if (chunk.HasWireBuffer)
            return;

        TerrainGpuVertex[] vertices = TerrainGpuMeshAdapter.BuildWireVertices(chunk.Packet);
        chunk.HasWireBuffer = true;
        chunk.WireVertexCount = vertices.Length;
        if (vertices.Length == 0)
            return;

        ByteSize vertexSize = ByteSize.Of(vertices);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer buffer,
            out VmaAllocation allocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
        {
            chunk.HasWireBuffer = false;
            chunk.WireVertexCount = 0;
            throw new InvalidOperationException($"VMA terrain wire allocation failed: {result}.");
        }

        vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)allocationInfo.PMappedData, vertices.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, vertexSize);

        chunk.WireBuffer = buffer;
        chunk.WireAllocation = allocation;
        chunk.WireVertexBytes = (long)vertexSize.Bytes;
        _gpuVertexCount += chunk.WireVertexCount;
        _gpuVertexBytes += chunk.WireVertexBytes;
    }

    private void DrawTerrainWireframeDetails(VkPipeline pipeline, bool useDetailedSurface)
    {
        if (!useDetailedSurface)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
        {
            if (coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0)
                DrawWireChunk(coordinate);
        }
    }

    private void DrawWireChunk(TerrainChunkCoord coordinate)
    {
        if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) ||
            !chunk.HasWireBuffer ||
            chunk.WireVertexCount == 0)
            return;

        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.WireBuffer],
            [new ByteSize64(0)]);
        _commandBuffer.Draw(chunk.WireVertexCount, 1, 0, 0);
    }

    private void DrawTerrainChunk(
        TerrainChunkCoord coordinate,
        bool useMeshletIndirect = true)
    {
        if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk))
            return;

        _commandBuffer.BindPipeline(
            VkPipelineBindPoint.Graphics,
            _terrainPipeline);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);
        if (useMeshletIndirect &&
            coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0 &&
            chunk.MeshletResources is GpuMeshletResources meshlets)
        {
            _commandBuffer.BindIndexBuffer(
                meshlets.IndexBuffer,
                ByteSize.Zero,
                VkIndexType.UInt32);
            int firstMeshlet = 0;
            while (firstMeshlet < meshlets.MeshletCount)
            {
                int drawCount = Math.Min(
                    _maxDrawIndirectCount,
                    meshlets.MeshletCount - firstMeshlet);
                ByteSize64 indirectOffset = new(
                    (ulong)firstMeshlet * (ulong)sizeof(MeshletIndirectCommand));
                _commandBuffer.DrawIndexedIndirect(
                    meshlets.IndirectBuffer,
                    indirectOffset,
                    drawCount,
                    (ByteSize32)sizeof(MeshletIndirectCommand));
                firstMeshlet += drawCount;
            }
            return;
        }

        _commandBuffer.BindIndexBuffer(
            chunk.IndexBuffer,
            ByteSize.Zero,
            VkIndexType.UInt32);

        foreach (TerrainDrawRange range in chunk.DrawRanges)
        {
            _commandBuffer.DrawIndexed(
                range.IndexCount,
                instanceCount: 1,
                firstIndex: range.FirstIndex,
                vertexOffset: 0,
                firstInstance: 0);
        }
    }


    private sealed class GpuChunk
    {
        public VkBuffer Buffer { get; }
        public VmaAllocation Allocation { get; }
        public VkBuffer IndexBuffer { get; }
        public VmaAllocation IndexAllocation { get; }
        public TerrainDrawRange[] DrawRanges { get; }
        public GpuMeshletResources? MeshletResources { get; }
        public ulong GeometryHash { get; }
        public int VertexCount { get; }
        public long VertexBytes { get; }
        public long IndexBytes { get; }
        public int TriangleCount { get; }
        public TerrainSurfacePacket Packet { get; }

        public VkBuffer WireBuffer { get; set; }
        public VmaAllocation WireAllocation { get; set; }
        public bool HasWireBuffer { get; set; }
        public int WireVertexCount { get; set; }
        public long WireVertexBytes { get; set; }

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            VkBuffer indexBuffer,
            VmaAllocation indexAllocation,
            TerrainDrawRange[] drawRanges,
            GpuMeshletResources? meshletResources,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            long indexBytes,
            int triangleCount,
            TerrainSurfacePacket packet)
        {
            Buffer = buffer;
            Allocation = allocation;
            IndexBuffer = indexBuffer;
            IndexAllocation = indexAllocation;
            DrawRanges = drawRanges;
            MeshletResources = meshletResources;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            IndexBytes = indexBytes;
            TriangleCount = triangleCount;
            Packet = packet;
        }
    }
}
