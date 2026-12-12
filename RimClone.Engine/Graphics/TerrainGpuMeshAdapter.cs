using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal readonly record struct TerrainDrawRange(
    int MaterialKey,
    int FirstVertex,
    int VertexCount);

internal sealed class TerrainGpuMeshData
{
    public TerrainGpuVertex[] Vertices { get; }
    public TerrainDrawRange[] DrawRanges { get; }
    public ulong GeometryHash { get; }

    public TerrainGpuMeshData(
        TerrainGpuVertex[] vertices,
        TerrainDrawRange[] drawRanges,
        ulong geometryHash = 0)
    {
        Vertices = vertices;
        DrawRanges = drawRanges;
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
    public static TerrainGpuMeshData Build(TerrainSurfacePacket packet)
    {
        SortedDictionary<int, List<TerrainGpuVertex>> groups = new();

        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            ushort materialId = packet.MaterialIds[triangle];
            ushort flags = packet.Flags[triangle];
            int key = (materialId << 16) | flags;
            float3 materialColor = GetMaterialColor(materialId);

            if (!groups.TryGetValue(key, out List<TerrainGpuVertex>? vertices))
            {
                vertices = new List<TerrainGpuVertex>();
                groups.Add(key, vertices);
            }

            int indexOffset = triangle * 3;

            for (int corner = 0; corner < 3; corner++)
            {
                int index = checked((int)packet.Indices[indexOffset + corner]);
                System.Numerics.Vector3 position = packet.Positions[index];
                System.Numerics.Vector3 normal = packet.Normals[index];

                vertices.Add(new TerrainGpuVertex(
                    new float3(position.X, position.Y, position.Z),
                    new float3(normal.X, normal.Y, normal.Z),
                    materialColor));
            }
        }

        int totalVertices = groups.Values.Sum(group => group.Count);
        TerrainGpuVertex[] output = new TerrainGpuVertex[totalVertices];
        TerrainDrawRange[] ranges = new TerrainDrawRange[groups.Count];

        int firstVertex = 0;
        int rangeIndex = 0;
        foreach ((int key, List<TerrainGpuVertex> group) in groups)
        {
            group.CopyTo(output, firstVertex);
            ranges[rangeIndex++] = new TerrainDrawRange(key, firstVertex, group.Count);
            firstVertex += group.Count;
        }

        return new TerrainGpuMeshData(output, ranges, packet.GeometryHash);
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
