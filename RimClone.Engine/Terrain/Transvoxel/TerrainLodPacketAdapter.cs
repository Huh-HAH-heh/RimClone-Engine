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

    public static bool TryDecodeRendererKey(
        TerrainChunkCoord rendererKey,
        out TerrainLodDrawCommand command)
    {
        command = default;
        if (rendererKey.X < 0)
            return false;

        int lod = (rendererKey.X >> 14) & 0x07;
        if (lod > 3)
            return false;

        command = new TerrainLodDrawCommand(
            new TerrainLodNodeKey(lod, rendererKey.X & 0xFF, rendererKey.Y, rendererKey.Z),
            (byte)((rendererKey.X >> 8) & 0x3F));
        return true;
    }

    public static bool IsNodeWithinMaximumLod(
        in TerrainLodNodeKey node,
        int maximumLod) =>
        node.Lod >= 0 && node.Lod <= maximumLod;

    public static bool TryGetTransitionNeighbourRoot(
        in TerrainLodDrawCommand command,
        int maximumLod,
        TerrainCubeFace face,
        out TerrainLodRootKey neighbour)
    {
        neighbour = default;
        TerrainLodNodeKey node = command.Node;
        if ((command.TransitionMask & (1 << (int)face)) == 0 ||
            !IsNodeWithinMaximumLod(node, maximumLod))
            return false;

        int shift = maximumLod - node.Lod;
        int scale = 1 << shift;
        int mask = scale - 1;
        int rootX = node.X >> shift;
        int rootY = node.Y >> shift;
        int rootZ = node.Z >> shift;

        switch (face)
        {
            case TerrainCubeFace.NegativeX:
                if ((node.X & mask) != 0) return false;
                rootX--;
                break;
            case TerrainCubeFace.PositiveX:
                if ((node.X & mask) != mask) return false;
                rootX++;
                break;
            case TerrainCubeFace.NegativeY:
                if ((node.Y & mask) != 0) return false;
                rootY--;
                break;
            case TerrainCubeFace.PositiveY:
                if ((node.Y & mask) != mask) return false;
                rootY++;
                break;
            case TerrainCubeFace.NegativeZ:
                if ((node.Z & mask) != 0) return false;
                rootZ--;
                break;
            case TerrainCubeFace.PositiveZ:
                if ((node.Z & mask) != mask) return false;
                rootZ++;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(face));
        }

        neighbour = new TerrainLodRootKey(rootX, rootY, rootZ);
        return true;
    }

    public static TerrainLodRootKey GetRootKey(
        in TerrainLodNodeKey node,
        int maximumLod)
    {
        if (node.Lod < 0 || node.Lod > maximumLod)
            throw new ArgumentOutOfRangeException(nameof(node));

        int shift = maximumLod - node.Lod;
        return new TerrainLodRootKey(node.X >> shift, node.Y >> shift, node.Z >> shift);
    }

    public static TerrainSurfacePacket ToSurfacePacket(
        in TerrainLodMeshPacket packet,
        int stagingGeneration = 0) =>
        ToSurfacePacket(packet, GetRendererKey(packet, stagingGeneration));

    public static TerrainSurfacePacket ToSurfacePacket(
        in TerrainLodMeshPacket packet,
        TerrainChunkCoord rendererKey)
    {
        return new TerrainSurfacePacket(
            rendererKey,
            packet.Positions,
            packet.Normals,
            packet.Indices,
            packet.MaterialIds,
            packet.Flags,
            packet.SourceVersion,
            packet.GeometryHash,
            packet.GpuSourceSamples);
    }
}
