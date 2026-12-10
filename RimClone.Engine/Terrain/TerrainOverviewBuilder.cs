using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainOverviewBuilder
{
    public const int SurfaceStepMeters = 6;

    public static TerrainSurfacePacket Build(TerrainWorldData world, int stepMeters = SurfaceStepMeters)
    {
        int cellsX = (int)MathF.Ceiling(world.WidthMeters / stepMeters);
        int cellsZ = (int)MathF.Ceiling(world.DepthMeters / stepMeters);
        int verticesX = cellsX + 1;
        int verticesZ = cellsZ + 1;
        var positions = new Vector3[verticesX * verticesZ];
        var normals = new Vector3[positions.Length];
        var indices = new uint[cellsX * cellsZ * 6];
        var materials = new ushort[cellsX * cellsZ * 2];
        var flags = new ushort[materials.Length];

        for (int z = 0; z <= cellsZ; z++)
        for (int x = 0; x <= cellsX; x++)
        {
            float localX = Math.Min(x * stepMeters, world.WidthMeters);
            float localZ = Math.Min(z * stepMeters, world.DepthMeters);
            float worldX = world.OriginMeters.X + localX;
            float worldZ = world.OriginMeters.Z + localZ;
            float height = world.GetSurfaceHeightMeters(worldX, worldZ);
            int index = x + z * verticesX;
            positions[index] = new Vector3(worldX, height, worldZ);

            float left = world.GetSurfaceHeightMeters(worldX - stepMeters, worldZ);
            float right = world.GetSurfaceHeightMeters(worldX + stepMeters, worldZ);
            float back = world.GetSurfaceHeightMeters(worldX, worldZ - stepMeters);
            float front = world.GetSurfaceHeightMeters(worldX, worldZ + stepMeters);
            normals[index] = Vector3.Normalize(new Vector3(
                left - right, stepMeters * 2f, back - front));
        }

        int indexOffset = 0;
        int triangle = 0;
        for (int z = 0; z < cellsZ; z++)
        for (int x = 0; x < cellsX; x++)
        {
            uint p00 = (uint)(x + z * verticesX);
            uint p10 = p00 + 1;
            uint p01 = p00 + (uint)verticesX;
            uint p11 = p01 + 1;

            indices[indexOffset++] = p00;
            indices[indexOffset++] = p01;
            indices[indexOffset++] = p10;
            materials[triangle++] = 1;

            indices[indexOffset++] = p10;
            indices[indexOffset++] = p01;
            indices[indexOffset++] = p11;
            materials[triangle++] = 1;
        }

        return new TerrainSurfacePacket(
            new TerrainChunkCoord(-1, -1, -1),
            positions, normals, indices, materials, flags, world.Version);
    }
}
