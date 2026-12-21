using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainWorldData
{
    // Increment whenever the procedural density/material field semantics change.
    // The Transvoxel and baked GPU payload layouts have their own cache schema.
    private const int LodBakeBaseFieldRevision = 1;

    internal ulong GetLodBakeWorldFingerprint()
    {
        ulong hash = 14695981039346656037UL;
        hash = MixLodBakeHash(hash, (uint)LodBakeBaseFieldRevision);
        hash = MixLodBakeHash(hash, (uint)WidthSamples);
        hash = MixLodBakeHash(hash, (uint)HeightSamples);
        hash = MixLodBakeHash(hash, (uint)DepthSamples);
        hash = MixLodBakeHash(hash, (uint)BitConverter.SingleToInt32Bits(OriginMeters.X));
        hash = MixLodBakeHash(hash, (uint)BitConverter.SingleToInt32Bits(OriginMeters.Y));
        hash = MixLodBakeHash(hash, (uint)BitConverter.SingleToInt32Bits(OriginMeters.Z));
        hash = MixLodBakeHash(
            hash, (uint)BitConverter.SingleToInt32Bits(TerrainGrid.SampleSpacingMeters));
        hash = MixLodBakeHash(hash, (uint)TerrainGrid.StorageBlockSize);
        hash = MixLodBakeHash(hash, (uint)TerrainGrid.DensityQuantization);
        return hash;
    }

    /// <summary>
    /// Stable per-node source fingerprint. Unedited procedural nodes are O(1);
    /// only nodes intersecting stored 16³ pages scan those pages for content hashes.
    /// The two-step halo matches the Transvoxel source read dependency.
    /// </summary>
    internal ulong GetLodBakeSourceFingerprint(
        in TerrainLodNodeKey node,
        int chunkCells)
    {
        ulong hash = GetLodBakeWorldFingerprint();
        if ((_blocks.Count == 0 && _editForkBase is null) ||
            !IntersectsStoredBlocks(node, chunkCells))
            return hash;

        TerrainSampleBounds bounds = node.Bounds(chunkCells);
        int halo = checked(2 * node.Step);
        int minX = Math.Max(0, bounds.MinX - halo);
        int minY = Math.Max(0, bounds.MinY - halo);
        int minZ = Math.Max(0, bounds.MinZ - halo);
        int maxX = Math.Min(WidthSamples - 1, bounds.MaxX + halo);
        int maxY = Math.Min(HeightSamples - 1, bounds.MaxY + halo);
        int maxZ = Math.Min(DepthSamples - 1, bounds.MaxZ + halo);

        int minBlockX = minX / TerrainGrid.StorageBlockSize;
        int minBlockY = minY / TerrainGrid.StorageBlockSize;
        int minBlockZ = minZ / TerrainGrid.StorageBlockSize;
        int maxBlockX = maxX / TerrainGrid.StorageBlockSize;
        int maxBlockY = maxY / TerrainGrid.StorageBlockSize;
        int maxBlockZ = maxZ / TerrainGrid.StorageBlockSize;

        for (int z = minBlockZ; z <= maxBlockZ; z++)
        for (int y = minBlockY; y <= maxBlockY; y++)
        for (int x = minBlockX; x <= maxBlockX; x++)
        {
            if (!TryGetBlock(new TerrainStorageCoord(x, y, z), out TerrainStorageBlock? block) ||
                block is null)
                continue;

            hash = MixLodBakeHash(hash, (uint)x);
            hash = MixLodBakeHash(hash, (uint)y);
            hash = MixLodBakeHash(hash, (uint)z);
            hash = MixLodBakeHash(hash, block.ContentHash);
        }

        return hash;
    }

    private static ulong MixLodBakeHash(ulong hash, ulong value)
    {
        const ulong prime = 1099511628211UL;
        for (int i = 0; i < sizeof(ulong); i++)
        {
            hash ^= (byte)value;
            hash *= prime;
            value >>= 8;
        }

        return hash;
    }
}
