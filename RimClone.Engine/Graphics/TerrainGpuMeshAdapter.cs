using System.Buffers;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.MeshOptimizer;
using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal readonly record struct TerrainDrawRange(
    ushort MaterialId,
    ushort Flags,
    int FirstIndex,
    int IndexCount);

internal readonly record struct TerrainMeshletBounds(
    ushort MaterialId,
    ushort Flags,
    int VertexCount,
    int TriangleCount,
    float3 Center,
    float Radius,
    float3 ConeApex,
    float3 ConeAxis,
    float ConeCutoff);

internal sealed class TerrainGpuMeshData
{
    public TerrainGpuVertex[] Vertices { get; }
    public ushort[]? Indices16 { get; }
    public uint[]? Indices32 { get; }
    public TerrainDrawRange[] DrawRanges { get; }
    public TerrainMeshletBounds[] Meshlets { get; }
    public ulong GeometryHash { get; }
    public bool Uses16BitIndices => Indices16 is not null;
    public int IndexCount => Indices16?.Length ?? Indices32?.Length ?? 0;
    public int MeshletCount => Meshlets.Length;

    public TerrainGpuMeshData(
        TerrainGpuVertex[] vertices,
        ushort[]? indices16,
        uint[]? indices32,
        TerrainDrawRange[] drawRanges,
        TerrainMeshletBounds[] meshlets,
        ulong geometryHash)
    {
        Vertices = vertices;
        Indices16 = indices16;
        Indices32 = indices32;
        DrawRanges = drawRanges;
        Meshlets = meshlets;
        GeometryHash = geometryHash;
    }
}

internal readonly record struct TerrainGpuIndexData(
    ushort[]? Indices16,
    uint[]? Indices32)
{
    public bool Uses16BitIndices => Indices16 is not null;
    public int Count => Indices16?.Length ?? Indices32?.Length ?? 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TerrainGpuVertex
{
    public float3 Position;
    public float3 Normal;
    public uint MaterialFlags;

    public TerrainGpuVertex(float3 position, float3 normal, uint materialFlags = 0)
    {
        Position = position;
        Normal = normal;
        MaterialFlags = materialFlags;
    }
}

internal static class TerrainGpuMeshAdapter
{
    private const int MeshletMaxVertices = 64;
    private const int MeshletMinTriangles = 32;
    private const int MeshletMaxTriangles = 124;

    public static unsafe TerrainGpuMeshData Build(
        TerrainSurfacePacket packet,
        bool optimizeOverdraw = true,
        bool buildMeshlets = true)
    {
        ArgumentNullException.ThrowIfNull(packet);

        // Exactly one GPU vertex per surface vertex. Materials are draw ranges,
        // not part of the vertex identity, so no vertices are duplicated for IDs.
        var vertices = new TerrainGpuVertex[packet.Positions.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            System.Numerics.Vector3 position = packet.Positions[i];
            System.Numerics.Vector3 normal = packet.Normals[i];
            vertices[i] = new TerrainGpuVertex(
                new float3(position.X, position.Y, position.Z),
                new float3(normal.X, normal.Y, normal.Z));
        }

        var materialCounts = new SortedDictionary<uint, int>();
        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            uint key = ((uint)packet.MaterialIds[triangle] << 16) | packet.Flags[triangle];
            materialCounts.TryGetValue(key, out int count);
            materialCounts[key] = count + 3;
        }

        var ranges = new TerrainDrawRange[materialCounts.Count];
        var cursors = new Dictionary<uint, int>(materialCounts.Count);
        int firstIndex = 0;
        int rangeIndex = 0;
        foreach ((uint key, int count) in materialCounts)
        {
            ushort material = (ushort)(key >> 16);
            ushort flags = (ushort)key;
            ranges[rangeIndex++] = new TerrainDrawRange(
                material, flags, firstIndex, count);
            cursors.Add(key, firstIndex);
            firstIndex += count;
        }

        // Cache optimization uses int32 scratch; the persistent GPU copy is packed
        // to uint16 whenever the vertex count fits the Vulkan index range.
        var optimizedIndices = new int[packet.Indices.Length];
        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            int source = triangle * 3;
            uint materialKey =
                ((uint)packet.MaterialIds[triangle] << 16) | packet.Flags[triangle];
            int destination = cursors[materialKey];
            optimizedIndices[destination] = checked((int)packet.Indices[source]);
            optimizedIndices[destination + 1] = checked((int)packet.Indices[source + 1]);
            optimizedIndices[destination + 2] = checked((int)packet.Indices[source + 2]);
            cursors[materialKey] = destination + 3;
        }

        if (optimizedIndices.Length > 0 && vertices.Length > 0)
        {
            // BRUTAL's meshoptimizer pipeline: cache locality, overdraw, then vertex fetch.
            fixed (int* indexBase = optimizedIndices)
            {
                foreach (TerrainDrawRange range in ranges)
                {
                    int* rangeIndices = indexBase + range.FirstIndex;
                    MeshOptimizer.OptimizeVertexCache(
                        rangeIndices,
                        rangeIndices,
                        range.IndexCount,
                        vertices.Length);
                }
            }

            // Overdraw must stay inside each material draw range, otherwise
            // triangle reordering would invalidate the range table.
            if (optimizeOverdraw)
            {
                int[] overdrawIndices = ArrayPool<int>.Shared.Rent(optimizedIndices.Length);
                try
                {
                    fixed (TerrainGpuVertex* vertexBase = vertices)
                    fixed (int* sourceBase = optimizedIndices)
                    fixed (int* destinationBase = overdrawIndices)
                    {
                        float* positionBase = (float*)vertexBase;
                        ByteSize64 vertexStride = new((ulong)sizeof(TerrainGpuVertex));

                        foreach (TerrainDrawRange range in ranges)
                        {
                            MeshOptimizer.OptimizeOverdraw(
                                destinationBase + range.FirstIndex,
                                sourceBase + range.FirstIndex,
                                range.IndexCount,
                                positionBase,
                                vertices.Length,
                                vertexStride,
                                1.05f);
                        }
                    }

                    overdrawIndices.AsSpan(0, optimizedIndices.Length).CopyTo(optimizedIndices);
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(overdrawIndices);
                }
            }

            // Remap the interleaved position/normal stream and all material indices
            // together. This also drops vertices no longer referenced by any triangle.
            var fetchOptimizedVertices = new TerrainGpuVertex[vertices.Length];
            int fetchOptimizedVertexCount;
            fixed (TerrainGpuVertex* destinationBase = fetchOptimizedVertices)
            fixed (TerrainGpuVertex* sourceBase = vertices)
            fixed (int* indexBase = optimizedIndices)
            {
                ByteSize64 vertexStride = new((ulong)sizeof(TerrainGpuVertex));
                fetchOptimizedVertexCount = checked((int)MeshOptimizer.OptimizeVertexFetch(
                    (void*)destinationBase,
                    indexBase,
                    optimizedIndices.Length,
                    (void*)sourceBase,
                    vertices.Length,
                    vertexStride).Value);
            }

            if (fetchOptimizedVertexCount != fetchOptimizedVertices.Length)
                Array.Resize(ref fetchOptimizedVertices, fetchOptimizedVertexCount);

            vertices = fetchOptimizedVertices;
        }

        // A vertex shared by triangles of different materials cannot carry one
        // unambiguous material ID. Duplicate only at material boundaries, then the
        // fragment shader shades the whole chunk in one indexed draw.
        vertices = ExpandMaterialVertices(vertices, optimizedIndices, ranges);

        // Build meshlets from the final cache/fetch-optimized topology.
        // Transient brush previews skip this CPU work and keep indexed fallback.
        TerrainMeshletBounds[] meshlets =
            buildMeshlets && optimizedIndices.Length > 0
                ? BuildMeshlets(vertices, optimizedIndices, ranges)
                : [];

        if (vertices.Length <= ushort.MaxValue + 1)
        {
            var indices16 = new ushort[optimizedIndices.Length];
            for (int i = 0; i < indices16.Length; i++)
                indices16[i] = checked((ushort)optimizedIndices[i]);

            return new TerrainGpuMeshData(
                vertices, indices16, null, ranges, meshlets, packet.GeometryHash);
        }

        var indices32 = new uint[optimizedIndices.Length];
        for (int i = 0; i < indices32.Length; i++)
            indices32[i] = checked((uint)optimizedIndices[i]);

        return new TerrainGpuMeshData(
            vertices, null, indices32, ranges, meshlets, packet.GeometryHash);
    }

    private static TerrainGpuVertex[] ExpandMaterialVertices(
        TerrainGpuVertex[] sourceVertices,
        int[] indices,
        TerrainDrawRange[] ranges)
    {
        if (indices.Length == 0 || ranges.Length == 0)
            return sourceVertices;

        var remap = new int[sourceVertices.Length];
        var expanded = new List<TerrainGpuVertex>(sourceVertices.Length);

        foreach (TerrainDrawRange range in ranges)
        {
            Array.Fill(remap, -1);
            uint materialFlags = (uint)range.MaterialId | ((uint)range.Flags << 16);

            int end = range.FirstIndex + range.IndexCount;
            for (int i = range.FirstIndex; i < end; i++)
            {
                int sourceIndex = indices[i];
                int expandedIndex = remap[sourceIndex];
                if (expandedIndex < 0)
                {
                    TerrainGpuVertex vertex = sourceVertices[sourceIndex];
                    vertex.MaterialFlags = materialFlags;
                    expandedIndex = expanded.Count;
                    expanded.Add(vertex);
                    remap[sourceIndex] = expandedIndex;
                }

                indices[i] = expandedIndex;
            }
        }

        return expanded.ToArray();
    }

    private static unsafe TerrainMeshletBounds[] BuildMeshlets(
        TerrainGpuVertex[] vertices,
        int[] indices,
        TerrainDrawRange[] ranges)
    {
        if (vertices.Length == 0 || indices.Length == 0 || ranges.Length == 0)
            return [];

        var result = new List<TerrainMeshletBounds>(
            Math.Max(4, indices.Length / (MeshletMaxTriangles * 3)));

        MeshOptMeshlet[]? meshletScratch = null;
        int[]? vertexScratch = null;
        byte[]? triangleScratch = null;

        try
        {
            fixed (TerrainGpuVertex* vertexBase = vertices)
            fixed (int* indexBase = indices)
            {
                // Position is the first float3 in TerrainGpuVertex, as required by meshoptimizer.
                float* positions = (float*)vertexBase;
                ByteSize64 vertexStride = new((ulong)sizeof(TerrainGpuVertex));
                ByteSize64 maxVertices = new(MeshletMaxVertices);
                ByteSize64 minTriangles = new(MeshletMinTriangles);
                ByteSize64 maxTriangles = new(MeshletMaxTriangles);

                foreach (TerrainDrawRange range in ranges)
                {
                    if (range.IndexCount < 3)
                        continue;

                    // BuildMeshletsFlex uses minTriangles for its worst-case descriptor bound.
                    int descriptorCapacity = checked((int)MeshOptimizer.BuildMeshletsBound(
                        range.IndexCount, maxVertices, minTriangles).Value);
                    if (descriptorCapacity <= 0)
                        continue;

                    if (meshletScratch is null || meshletScratch.Length < descriptorCapacity)
                    {
                        if (meshletScratch is not null)
                            ArrayPool<MeshOptMeshlet>.Shared.Return(meshletScratch);
                        meshletScratch = ArrayPool<MeshOptMeshlet>.Shared.Rent(descriptorCapacity);
                    }
                    if (vertexScratch is null || vertexScratch.Length < range.IndexCount)
                    {
                        if (vertexScratch is not null)
                            ArrayPool<int>.Shared.Return(vertexScratch);
                        vertexScratch = ArrayPool<int>.Shared.Rent(range.IndexCount);
                    }
                    if (triangleScratch is null || triangleScratch.Length < range.IndexCount)
                    {
                        if (triangleScratch is not null)
                            ArrayPool<byte>.Shared.Return(triangleScratch);
                        triangleScratch = ArrayPool<byte>.Shared.Rent(range.IndexCount);
                    }

                    fixed (MeshOptMeshlet* meshletBase = meshletScratch)
                    fixed (int* meshletVertexBase = vertexScratch)
                    fixed (byte* meshletTriangleBase = triangleScratch)
                    {
                        int meshletCount = checked((int)MeshOptimizer.BuildMeshletsFlex(
                            meshletBase,
                            meshletVertexBase,
                            meshletTriangleBase,
                            indexBase + range.FirstIndex,
                            range.IndexCount,
                            positions,
                            vertices.Length,
                            vertexStride,
                            maxVertices,
                            minTriangles,
                            maxTriangles,
                            0.5f,
                            0.5f).Value);

                        if (meshletCount > descriptorCapacity)
                            throw new InvalidOperationException(
                                "BRUTAL meshoptimizer exceeded its meshlet descriptor bound.");

                        for (int i = 0; i < meshletCount; i++)
                        {
                            ref MeshOptMeshlet meshlet = ref meshletScratch[i];
                            int vertexOffset = meshlet.VertexOffset;
                            int triangleOffset = meshlet.TriangleOffset;

                            if (meshlet.VertexCount is <= 0 or > MeshletMaxVertices ||
                                meshlet.TriangleCount is <= 0 or > MeshletMaxTriangles ||
                                vertexOffset < 0 ||
                                vertexOffset + meshlet.VertexCount > range.IndexCount ||
                                triangleOffset < 0 ||
                                triangleOffset + meshlet.TriangleCount * 3 > range.IndexCount)
                            {
                                throw new InvalidOperationException(
                                    "BRUTAL meshoptimizer emitted an invalid meshlet range.");
                            }

                            int* localVertices = meshletVertexBase + vertexOffset;
                            byte* localTriangles = meshletTriangleBase + triangleOffset;

                            MeshOptimizer.OptimizeMeshlet(
                                localVertices,
                                localTriangles,
                                meshlet.TriangleCount,
                                meshlet.VertexCount);

                            MeshOptBounds bounds = MeshOptimizer.ComputeMeshletBounds(
                                localVertices,
                                localTriangles,
                                meshlet.TriangleCount,
                                positions,
                                vertices.Length,
                                vertexStride);

                            result.Add(new TerrainMeshletBounds(
                                range.MaterialId,
                                range.Flags,
                                meshlet.VertexCount,
                                meshlet.TriangleCount,
                                bounds.Center,
                                bounds.Radius,
                                bounds.ConeApex,
                                bounds.ConeAxis,
                                bounds.ConeCutoff));
                        }
                    }
                }
            }
        }
        finally
        {
            if (meshletScratch is not null)
                ArrayPool<MeshOptMeshlet>.Shared.Return(meshletScratch);
            if (vertexScratch is not null)
                ArrayPool<int>.Shared.Return(vertexScratch);
            if (triangleScratch is not null)
                ArrayPool<byte>.Shared.Return(triangleScratch);
        }

        return result.ToArray();
    }

    public static TerrainGpuIndexData BuildWireIndices(
        ushort[]? sourceIndices16,
        uint[]? sourceIndices32)
    {
        if (sourceIndices16 is ushort[] indices16)
        {
            var wireIndices = new ushort[checked(indices16.Length * 2)];
            int write = 0;
            for (int i = 0; i < indices16.Length; i += 3)
            {
                ushort a = indices16[i];
                ushort b = indices16[i + 1];
                ushort c = indices16[i + 2];
                wireIndices[write++] = a;
                wireIndices[write++] = b;
                wireIndices[write++] = b;
                wireIndices[write++] = c;
                wireIndices[write++] = c;
                wireIndices[write++] = a;
            }

            return new TerrainGpuIndexData(wireIndices, null);
        }

        uint[] source = sourceIndices32
            ?? throw new ArgumentException("A CPU copy of the packed triangle indices is required.");
        var wireIndices32 = new uint[checked(source.Length * 2)];
        int write32 = 0;
        for (int i = 0; i < source.Length; i += 3)
        {
            uint a = source[i];
            uint b = source[i + 1];
            uint c = source[i + 2];
            wireIndices32[write32++] = a;
            wireIndices32[write32++] = b;
            wireIndices32[write32++] = b;
            wireIndices32[write32++] = c;
            wireIndices32[write32++] = c;
            wireIndices32[write32++] = a;
        }

        return new TerrainGpuIndexData(null, wireIndices32);
    }

    public static TerrainGpuIndexData BuildWireIndicesForTriangleList(int triangleCount)
    {
        if (triangleCount <= 0)
            return default;

        int vertexCount = checked(triangleCount * 3);
        int indexCount = checked(triangleCount * 6);
        if (vertexCount <= ushort.MaxValue + 1)
        {
            var indices = new ushort[indexCount];
            int write = 0;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                ushort a = checked((ushort)(triangle * 3));
                ushort b = checked((ushort)(triangle * 3 + 1));
                ushort c = checked((ushort)(triangle * 3 + 2));
                indices[write++] = a;
                indices[write++] = b;
                indices[write++] = b;
                indices[write++] = c;
                indices[write++] = c;
                indices[write++] = a;
            }

            return new TerrainGpuIndexData(indices, null);
        }

        var indices32 = new uint[indexCount];
        int write32 = 0;
        for (int triangle = 0; triangle < triangleCount; triangle++)
        {
            uint a = checked((uint)(triangle * 3));
            uint b = a + 1u;
            uint c = a + 2u;
            indices32[write32++] = a;
            indices32[write32++] = b;
            indices32[write32++] = b;
            indices32[write32++] = c;
            indices32[write32++] = c;
            indices32[write32++] = a;
        }

        return new TerrainGpuIndexData(null, indices32);
    }

    public static float3 GetMaterialColor(ushort materialId) => materialId switch
    {
        1 => new float3(1f, 1f, 1f),
        2 => new float3(0.78f, 0.62f, 0.40f),
        3 => new float3(0.62f, 0.72f, 0.82f),
        4 => new float3(2.6f, 0.62f, 0.08f),
        5 => new float3(2.6f, 2.1f, 0.15f),
        6 => new float3(0.2f, 2.5f, 3.2f),
        _ => new float3(0.88f, 0.88f, 0.88f)
    };
}
