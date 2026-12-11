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
    public ulong SectionPlaneHash { get; }

    public TerrainGpuMeshData(
        TerrainGpuVertex[] vertices,
        TerrainDrawRange[] drawRanges,
        ulong geometryHash = 0,
        ulong sectionPlaneHash = 0)
    {
        Vertices = vertices;
        DrawRanges = drawRanges;
        GeometryHash = geometryHash;
        SectionPlaneHash = sectionPlaneHash;
    }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal struct TerrainGpuVertex
{
    public float3 Position;
    public float3 Normal;
    public float3 Color;
    public float SurfaceKind;

    public TerrainGpuVertex(
        float3 position,
        float3 normal,
        float3 color,
        float surfaceKind)
    {
        Position = position;
        Normal = normal;
        Color = color;
        SurfaceKind = surfaceKind;
    }
}

internal static class TerrainGpuMeshAdapter
{
    private static readonly float3 RockColor = new(1f, 1f, 1f);
    public static TerrainGpuMeshData Build(TerrainSurfacePacket packet)
    {
        SortedDictionary<int, List<TerrainGpuVertex>> groups = new();

        for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
        {
            ushort materialId = packet.MaterialIds[triangle];
            ushort flags = packet.Flags[triangle];
            int key = (materialId << 16) | flags;

            if (!groups.TryGetValue(key, out List<TerrainGpuVertex>? vertices))
            {
                vertices = new List<TerrainGpuVertex>();
                groups.Add(key, vertices);
            }

            float surfaceKind = (flags & TerrainSurfaceFlags.SectionCap) != 0
                ? 1f
                : 0f;
            int indexOffset = triangle * 3;

            for (int corner = 0; corner < 3; corner++)
            {
                int index = checked((int)packet.Indices[indexOffset + corner]);
                System.Numerics.Vector3 position = packet.Positions[index];
                System.Numerics.Vector3 normal = packet.Normals[index];

                vertices.Add(new TerrainGpuVertex(
                    new float3(position.X, position.Y, position.Z),
                    new float3(normal.X, normal.Y, normal.Z),
                    RockColor,
                    surfaceKind));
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
}
