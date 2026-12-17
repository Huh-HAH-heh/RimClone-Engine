using System.Diagnostics;
using System.Numerics;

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
        if (mesh.Vertices.Length == 0 || mesh.IndexCount == 0)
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

        ByteSize indexSize = mesh.Indices16 is not null
            ? ByteSize.Of(mesh.Indices16)
            : ByteSize.Of(mesh.Indices32!);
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
        if (mesh.Indices16 is ushort[] indices16)
            indices16.AsSpan().CopyTo(
                new Span<ushort>((void*)indexInfo.PMappedData, indices16.Length));
        else
            mesh.Indices32!.AsSpan().CopyTo(
                new Span<uint>((void*)indexInfo.PMappedData, mesh.Indices32.Length));

        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);
        _allocator.FlushAllocation(newIndexAllocation, ByteSize.Zero, indexSize);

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
            if (previous.HasWireBuffer)
            {
                _allocator.DestroyBuffer(previous.WireIndexBuffer, previous.WireIndexAllocation);
                _gpuIndexBytes -= previous.WireIndexBytes;
            }
            _gpuVertexCount -= previous.VertexCount;
            _gpuTriangleCount -= previous.TriangleCount;
            _gpuVertexBytes -= previous.VertexBytes;
            _gpuIndexBytes -= previous.IndexBytes;
            _gpuCpuIndexBytes -= previous.CpuIndexBytes;
        }

        long newVertexBytes = (long)vertexSize.Bytes;
        long newIndexBytes = (long)indexSize.Bytes;
        _terrainChunks[packet.Chunk] = new GpuChunk(
            newBuffer,
            newAllocation,
            newIndexBuffer,
            newIndexAllocation,
            mesh.DrawRanges,
            packet.GeometryHash,
            mesh.Vertices.Length,
            newVertexBytes,
            newIndexBytes,
            packet.TriangleCount,
            mesh.Uses16BitIndices,
            mesh.IndexCount,
            mesh.Indices16,
            mesh.Indices32,
            packet);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;
        _gpuIndexBytes += newIndexBytes;
        _gpuCpuIndexBytes += mesh.Indices16 is not null
            ? (long)mesh.Indices16.Length * sizeof(ushort)
            : (long)mesh.Indices32!.Length * sizeof(uint);

        TerrainDiagnostics.Gpu(
            $"UPLOAD_INDEXED tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
            $"vertices={mesh.Vertices.Length} indices={mesh.IndexCount} indexType={(mesh.Uses16BitIndices ? "u16" : "u32")} " +
            $"triangles={packet.TriangleCount} vertexBytes={newVertexBytes} indexBytes={newIndexBytes} " +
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
            if (chunk.HasWireBuffer)
            {
                _allocator.DestroyBuffer(chunk.WireIndexBuffer, chunk.WireIndexAllocation);
                _gpuIndexBytes -= chunk.WireIndexBytes;
            }
            _gpuVertexCount -= chunk.VertexCount;
            _gpuTriangleCount -= chunk.TriangleCount;
            _gpuVertexBytes -= chunk.VertexBytes;
            _gpuIndexBytes -= chunk.IndexBytes;
            _gpuCpuIndexBytes -= chunk.CpuIndexBytes;
            TerrainDiagnostics.Gpu(
                $"REMOVE tile={coordinate} vertices={chunk.VertexCount} triangles={chunk.TriangleCount}");
        }
    }
    

    private void EnsureTerrainWireBuffers(
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling)
    {
        if (!useDetailedSurface)
            return;

        if (_activeTerrainChunks is TerrainChunkCoord[] active)
        {
            foreach (TerrainChunkCoord coordinate in active)
            {
                if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) ||
                    (useFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax)))
                    continue;

                EnsureWireBuffer(chunk);
            }
            return;
        }

        foreach (GpuChunk chunk in _terrainChunks.Values)
        {
            if (useFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax))
                continue;
            EnsureWireBuffer(chunk);
        }
    }

    private void EnsureWireBuffer(GpuChunk chunk)
    {
        if (chunk.HasWireBuffer)
            return;

        TerrainGpuIndexData wire = TerrainGpuMeshAdapter.BuildWireIndices(
            chunk.CpuIndices16, chunk.CpuIndices32);
        chunk.HasWireBuffer = true;
        chunk.WireIndexCount = wire.Count;
        chunk.WireUses16BitIndices = wire.Uses16BitIndices;
        if (wire.Count == 0)
            return;

        ByteSize indexSize = wire.Indices16 is not null
            ? ByteSize.Of(wire.Indices16)
            : ByteSize.Of(wire.Indices32!);
        VkResult result = _allocator.CreateBuffer(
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
            out VkBuffer buffer,
            out VmaAllocation allocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
        {
            chunk.HasWireBuffer = false;
            chunk.WireIndexCount = 0;
            throw new InvalidOperationException($"VMA terrain wire-index allocation failed: {result}.");
        }

        if (wire.Indices16 is ushort[] indices16)
            indices16.AsSpan().CopyTo(
                new Span<ushort>((void*)allocationInfo.PMappedData, indices16.Length));
        else
            wire.Indices32!.AsSpan().CopyTo(
                new Span<uint>((void*)allocationInfo.PMappedData, wire.Indices32.Length));

        _allocator.FlushAllocation(allocation, ByteSize.Zero, indexSize);
        chunk.WireIndexBuffer = buffer;
        chunk.WireIndexAllocation = allocation;
        chunk.WireIndexBytes = (long)indexSize.Bytes;
        _gpuIndexBytes += chunk.WireIndexBytes;
    }

    private void DrawTerrainWireframeDetails(
        VkPipeline pipeline,
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling)
    {
        if (!useDetailedSurface)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);

        if (_activeTerrainChunks is TerrainChunkCoord[] active)
        {
            foreach (TerrainChunkCoord coordinate in active)
            {
                if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) ||
                    (useFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax)))
                    continue;
                DrawWireChunk(chunk);
            }
            return;
        }

        foreach (GpuChunk chunk in _terrainChunks.Values)
        {
            if (useFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax))
                continue;
            DrawWireChunk(chunk);
        }
    }

    private void DrawWireChunk(GpuChunk chunk)
    {
        if (!chunk.HasWireBuffer || chunk.WireIndexCount == 0)
            return;

        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(
            chunk.WireIndexBuffer,
            ByteSize.Zero,
            chunk.WireUses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);
        _commandBuffer.DrawIndexed(
            chunk.WireIndexCount,
            instanceCount: 1,
            firstIndex: 0,
            vertexOffset: 0,
            firstInstance: 0);
    }

    private int DrawTerrainChunk(
        TerrainChunkCoord coordinate,
        Span<float> scenePushConstants,
        System.Numerics.Vector3 baseColor)
    {
        if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk))
            return 0;

        _commandBuffer.BindPipeline(
            VkPipelineBindPoint.Graphics,
            _terrainPipeline);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(
            chunk.IndexBuffer,
            ByteSize.Zero,
            chunk.Uses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);

        int drawCalls = 0;
        foreach (TerrainDrawRange range in chunk.DrawRanges)
        {
            Brutal.Numerics.float3 material =
                TerrainGpuMeshAdapter.GetMaterialColor(range.MaterialId);
            scenePushConstants[8] = baseColor.X * material.X;
            scenePushConstants[9] = baseColor.Y * material.Y;
            scenePushConstants[10] = baseColor.Z * material.Z;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));

            _commandBuffer.DrawIndexed(
                range.IndexCount,
                instanceCount: 1,
                firstIndex: range.FirstIndex,
                vertexOffset: 0,
                firstInstance: 0);
            drawCalls++;
        }

        return drawCalls;
    }

    private sealed class GpuChunk
    {
        public VkBuffer Buffer { get; }
        public VmaAllocation Allocation { get; }
        public VkBuffer IndexBuffer { get; }
        public VmaAllocation IndexAllocation { get; }
        public TerrainDrawRange[] DrawRanges { get; }
        public ulong GeometryHash { get; }
        public int VertexCount { get; }
        public long VertexBytes { get; }
        public long IndexBytes { get; }
        public int TriangleCount { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }

        public VkBuffer WireIndexBuffer { get; set; }
        public VmaAllocation WireIndexAllocation { get; set; }
        public bool HasWireBuffer { get; set; }
        public bool WireUses16BitIndices { get; set; }
        public int WireIndexCount { get; set; }
        public long WireIndexBytes { get; set; }
        public bool Uses16BitIndices { get; }
        public int IndexCount { get; }
        public ushort[]? CpuIndices16 { get; }
        public uint[]? CpuIndices32 { get; }
        public long CpuIndexBytes { get; }

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            VkBuffer indexBuffer,
            VmaAllocation indexAllocation,
            TerrainDrawRange[] drawRanges,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            long indexBytes,
            int triangleCount,
            bool uses16BitIndices,
            int indexCount,
            ushort[]? cpuIndices16,
            uint[]? cpuIndices32,
            TerrainSurfacePacket packet)
        {
            Buffer = buffer;
            Allocation = allocation;
            IndexBuffer = indexBuffer;
            IndexAllocation = indexAllocation;
            DrawRanges = drawRanges;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            IndexBytes = indexBytes;
            TriangleCount = triangleCount;
            Uses16BitIndices = uses16BitIndices;
            IndexCount = indexCount;
            CpuIndices16 = cpuIndices16;
            CpuIndices32 = cpuIndices32;
            CpuIndexBytes = cpuIndices16 is not null
                ? (long)cpuIndices16.Length * sizeof(ushort)
                : (long)(cpuIndices32?.Length ?? 0) * sizeof(uint);

            if (packet.Positions.Length == 0)
            {
                BoundsMin = Vector3.Zero;
                BoundsMax = Vector3.Zero;
            }
            else
            {
                Vector3 minimum = packet.Positions[0];
                Vector3 maximum = minimum;
                for (int i = 1; i < packet.Positions.Length; i++)
                {
                    minimum = Vector3.Min(minimum, packet.Positions[i]);
                    maximum = Vector3.Max(maximum, packet.Positions[i]);
                }

                BoundsMin = minimum;
                BoundsMax = maximum;
            }
        }
    }
}
