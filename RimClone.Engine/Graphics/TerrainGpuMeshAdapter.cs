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

    public TerrainGpuMeshData(TerrainGpuVertex[] vertices, TerrainDrawRange[] drawRanges)
    {
        Vertices = vertices;
        DrawRanges = drawRanges;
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

/// <summary>
/// Converts renderer-neutral per-triangle attributes into material draw ranges.
/// Geometry is expanded only at upload time; CPU packets retain indexed shared
/// vertices and exact ushort material/flag values.
/// </summary>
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

            if (!groups.TryGetValue(key, out List<TerrainGpuVertex>? vertices))
            {
                vertices = new List<TerrainGpuVertex>();
                groups.Add(key, vertices);
            }

            float3 color = GetMaterialColor(materialId);
            int indexOffset = triangle * 3;

            for (int corner = 0; corner < 3; corner++)
            {
                int index = checked((int)packet.Indices[indexOffset + corner]);
                System.Numerics.Vector3 position = packet.Positions[index];
                System.Numerics.Vector3 normal = packet.Normals[index];

                vertices.Add(new TerrainGpuVertex(
                    new float3(position.X, position.Y, position.Z),
                    new float3(normal.X, normal.Y, normal.Z),
                    color));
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

        return new TerrainGpuMeshData(output, ranges);
    }

    private static float3 GetMaterialColor(ushort materialId) =>
        materialId switch
        {
            2 => new float3(0.44f, 0.30f, 0.19f), // soil / sediment
            3 => new float3(0.66f, 0.49f, 0.22f), // ore-bearing rock
            _ => new float3(0.34f, 0.37f, 0.40f)  // base rock
        };
}
