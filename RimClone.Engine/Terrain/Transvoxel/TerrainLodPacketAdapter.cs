namespace RimClone.Engine.Terrain;

/// <summary>
/// Maps an experimental LOD node and its transition topology to the renderer's
/// existing positive terrain key range. The renderer stores the actual world-space
/// bounds from packet vertices; this key is only a stable residency identity.
/// </summary>
internal static class TerrainLodPacketAdapter
{
    public static TerrainChunkCoord GetRendererKey(in TerrainLodMeshPacket packet) =>
        GetRendererKey(packet.Node, packet.TransitionMask, 0);

    public static TerrainChunkCoord GetRendererKey(
        in TerrainLodMeshPacket packet,
        int stagingGeneration) =>
        GetRendererKey(packet.Node, packet.TransitionMask, stagingGeneration);

    public static TerrainChunkCoord GetRendererKey(
        TerrainLodNodeKey node,
        byte transitionMask,
        int stagingGeneration = 0)
    {
        if ((uint)node.X > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(node), "LOD X coordinate exceeds packed renderer-key range.");

        int x = checked(
            (node.X & 0xFF) |
            ((transitionMask & 0x3F) << 8) |
            ((node.Lod & 0x07) << 14) |
            ((stagingGeneration & 0x3FFF) << 17));

        return new TerrainChunkCoord(x, node.Y, node.Z);
    }

    public static TerrainSurfacePacket ToSurfacePacket(
        in TerrainLodMeshPacket packet,
        int stagingGeneration = 0)
    {
        return new TerrainSurfacePacket(
            GetRendererKey(packet, stagingGeneration),
            packet.Positions,
            packet.Normals,
            packet.Indices,
            packet.MaterialIds,
            packet.Flags,
            packet.SourceVersion,
            packet.GeometryHash);
    }
}
