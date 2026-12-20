using System.Buffers;

using Brutal;
using Brutal.MeshOptimizer;
using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal readonly record struct TerrainDrawRange(
    int MaterialKey,
    int FirstIndex,
    int IndexCount);

internal readonly record struct TerrainMeshletBounds(
    int FirstIndex,
    int IndexCount,
    float3 Center,
    float Radius);

internal sealed class TerrainGpuMeshData
{
    public TerrainGpuVertex[] Vertices { get; }
    public int[] Indices { get; }
    public TerrainDrawRange[] DrawRanges { get; }
    public TerrainMeshletBounds[] Meshlets { get; }
    public int[] MeshletIndices { get; }
    public ulong GeometryHash { get; }

    public TerrainGpuMeshData(
        TerrainGpuVertex[] vertices,
        int[] indices,
        TerrainDrawRange[] drawRanges,
        TerrainMeshletBounds[] meshlets,
        int[] meshletIndices,
        ulong geometryHash = 0)
    {
        Vertices = vertices;
        Indices = indices;
        DrawRanges = drawRanges;
        Meshlets = meshlets;
        MeshletIndices = meshletIndices;
        GeometryHash = geometryHash;
    }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal struct TerrainGpuVertex
{
    public float3 Position;
    public float3 Normal;
    public float3 Color;

    public TerrainGpuVertex(float3 position, float3 normal, float3 color)
    {
        Position = position;
        Normal = normal;
        Color = color;
    }
}

internal static class TerrainGpuMeshAdapter
{
    public static unsafe TerrainGpuMeshData Build(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        // Keep a separate indexed vertex only when material/flags differ.
        // Adjacent triangles of the same material now share the source vertex.
        var remap = new Dictionary<ulong, int>(packet.Positions.Length);
        var vertices = new List<TerrainGpuVertex>(packet.Positions.Length);
        var groups = new SortedDictionary<int, List<int>>();

        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            ushort materialId = packet.MaterialIds[triangle];
            ushort flags = packet.Flags[triangle];
            int materialKey = unchecked((int)(((uint)materialId << 16) | flags));

            if (!groups.TryGetValue(materialKey, out List<int>? indices))
            {
                indices = new List<int>();
                groups.Add(materialKey, indices);
            }

            float3 materialColor = GetMaterialColor(materialId);
            int indexOffset = triangle * 3;

            for (int corner = 0; corner < 3; corner++)
            {
                uint sourceIndex = packet.Indices[indexOffset + corner];
                ulong remapKey = ((ulong)(uint)materialKey << 32) | sourceIndex;

                if (!remap.TryGetValue(remapKey, out int outputIndex))
                {
                    int source = checked((int)sourceIndex);
                    System.Numerics.Vector3 position = packet.Positions[source];
                    System.Numerics.Vector3 normal = packet.Normals[source];

                    outputIndex = vertices.Count;
                    vertices.Add(new TerrainGpuVertex(
                        new float3(position.X, position.Y, position.Z),
                        new float3(normal.X, normal.Y, normal.Z),
                        materialColor));
                    remap.Add(remapKey, outputIndex);
                }

                indices.Add(outputIndex);
            }
        }

        int totalIndices = 0;
        foreach (List<int> group in groups.Values)
            totalIndices += group.Count;

        int[] outputIndices = new int[totalIndices];
        TerrainDrawRange[] ranges = new TerrainDrawRange[groups.Count];
        int firstIndex = 0;
        int rangeIndex = 0;

        foreach ((int key, List<int> group) in groups)
        {
            group.CopyTo(outputIndices, firstIndex);
            ranges[rangeIndex++] = new TerrainDrawRange(key, firstIndex, group.Count);
            firstIndex += group.Count;
        }

        // BRUTAL's meshoptimizer binding reorders each material draw range for
        // the GPU post-transform vertex cache. It never changes the geometry.
        if (outputIndices.Length > 0 && vertices.Count > 0)
        {
            fixed (int* indexBase = outputIndices)
            {
                foreach (TerrainDrawRange range in ranges)
                {
                    int* rangeIndices = indexBase + range.FirstIndex;
                    MeshOptimizer.OptimizeVertexCache(
                        rangeIndices,
                        rangeIndices,
                        range.IndexCount,
                        vertices.Count);
                }
            }
        }

        TerrainGpuVertex[] outputVertices = vertices.ToArray();
        TerrainMeshletBounds[] meshlets = BuildMeshlets(
            outputVertices,
            outputIndices,
            ranges,
            out int[] meshletIndices);

        return new TerrainGpuMeshData(
            outputVertices,
            outputIndices,
            ranges,
            meshlets,
            meshletIndices,
            packet.GeometryHash);
    }

    private const int MeshletMaxVertices = 64;
    private const int MeshletMinTriangles = 32;
    private const int MeshletMaxTriangles = 124;

    private static unsafe TerrainMeshletBounds[] BuildMeshlets(
        TerrainGpuVertex[] vertices,
        int[] indices,
        TerrainDrawRange[] ranges,
        out int[] outputIndices)
    {
        outputIndices = new int[indices.Length];
        if (vertices.Length == 0 || indices.Length == 0 || ranges.Length == 0)
        {
            outputIndices = [];
            return [];
        }

        var result = new List<TerrainMeshletBounds>(
            Math.Max(4, indices.Length / (MeshletMaxTriangles * 3)));
        MeshOptMeshlet[]? meshletScratch = null;
        int[]? vertexScratch = null;
        byte[]? triangleScratch = null;
        int outputCount = 0;

        try
        {
            fixed (TerrainGpuVertex* vertexBase = vertices)
            fixed (int* indexBase = indices)
            fixed (int* outputBase = outputIndices)
            {
                float* positions = (float*)vertexBase;
                ByteSize64 vertexStride = new((ulong)sizeof(TerrainGpuVertex));
                ByteSize64 maxVertices = new(MeshletMaxVertices);
                ByteSize64 minTriangles = new(MeshletMinTriangles);
                ByteSize64 maxTriangles = new(MeshletMaxTriangles);

                foreach (TerrainDrawRange range in ranges)
                {
                    if (range.IndexCount < 3)
                        continue;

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

                            int firstMeshletIndex = outputCount;
                            for (int triangle = 0; triangle < meshlet.TriangleCount * 3; triangle++)
                            {
                                int localVertex = localTriangles[triangle];
                                if ((uint)localVertex >= (uint)meshlet.VertexCount)
                                    throw new InvalidOperationException(
                                        "BRUTAL meshoptimizer emitted an invalid local meshlet index.");

                                int globalVertex = localVertices[localVertex];
                                if ((uint)globalVertex >= (uint)vertices.Length ||
                                    outputCount >= outputIndices.Length)
                                    throw new InvalidOperationException(
                                        "BRUTAL meshoptimizer emitted an out-of-range meshlet vertex.");

                                outputBase[outputCount++] = globalVertex;
                            }

                            MeshOptBounds bounds = MeshOptimizer.ComputeMeshletBounds(
                                localVertices,
                                localTriangles,
                                meshlet.TriangleCount,
                                positions,
                                vertices.Length,
                                vertexStride);
                            result.Add(new TerrainMeshletBounds(
                                firstMeshletIndex,
                                meshlet.TriangleCount * 3,
                                bounds.Center,
                                bounds.Radius));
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

        if (outputCount != outputIndices.Length)
            throw new InvalidOperationException(
                $"Meshlet partition lost source indices: {outputCount}/{outputIndices.Length}.");

        return result.ToArray();
    }

    private static float3 GetMaterialColor(ushort materialId) => materialId switch
    {
        1 => new float3(1f, 1f, 1f),
        2 => new float3(0.78f, 0.62f, 0.40f),
        3 => new float3(0.62f, 0.72f, 0.82f),
        4 => new float3(2.6f, 0.62f, 0.08f),
        5 => new float3(2.6f, 2.1f, 0.15f),
        6 => new float3(0.2f, 2.5f, 3.2f),
        _ => new float3(0.88f, 0.88f, 0.88f)
    };

    public static TerrainGpuVertex[] BuildWireVertices(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        // Three independent line segments per triangle. This preserves every
        // triangle boundary and diagonal so the actual triangulation is visible.
        var output = new TerrainGpuVertex[checked(packet.TriangleCount * 6)];
        int write = 0;

        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            int offset = triangle * 3;
            System.Numerics.Vector3 a = packet.Positions[checked((int)packet.Indices[offset])];
            System.Numerics.Vector3 b = packet.Positions[checked((int)packet.Indices[offset + 1])];
            System.Numerics.Vector3 d = packet.Positions[checked((int)packet.Indices[offset + 2])];

            AddEdge(a, b);
            AddEdge(b, d);
            AddEdge(d, a);
        }

        return output;

        void AddEdge(System.Numerics.Vector3 a, System.Numerics.Vector3 b)
        {
            output[write++] = CreateWireVertex(a);
            output[write++] = CreateWireVertex(b);
        }

        static TerrainGpuVertex CreateWireVertex(System.Numerics.Vector3 position) =>
            new(
                new float3(position.X, position.Y, position.Z),
                new float3(0f, 0f, 0f),
                new float3(1f, 1f, 1f));
    }
}
