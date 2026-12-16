namespace RimClone.Engine.Terrain;

/// <summary>
/// Maps an experimental LOD node and its transition topology to the renderer's
/// existing positive terrain key range. The renderer stores the actual world-space
/// bounds from packet vertices; this key is only a stable residency identity.
/// </summary>
internal static class TerrainLodPacketAdapter
{
    private const int LodShift = 24;
    private const int MaskShift = 16;

    public static TerrainChunkCoord GetRendererKey(in TerrainLodMeshPacket packet)
    {
        int x = checked(
            (packet.Node.X & 0xFFFF) |
            ((packet.TransitionMask & 0x3F) << MaskShift) |
            ((packet.Node.Lod & 0x07) << LodShift));

        return new TerrainChunkCoord(x, packet.Node.Y, packet.Node.Z);
    }

    public static TerrainSurfacePacket ToSurfacePacket(in TerrainLodMeshPacket packet)
    {
        var indices = new uint[packet.Indices.Length];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = checked((uint)packet.Indices[i]);

        return new TerrainSurfacePacket(
            GetRendererKey(packet),
            packet.Positions,
            packet.Normals,
            indices,
            packet.MaterialIds,
            packet.Flags,
            packet.SourceVersion,
            packet.GeometryHash);
    }
}
