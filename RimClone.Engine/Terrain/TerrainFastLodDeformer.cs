using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Applies topology-neutral material previews to immutable LOD packets.
/// Geometry previews are deferred to the coherent SDF remesh so packet-local
/// normals and adjacency cannot displace shared boundaries inconsistently.
/// </summary>
internal static class TerrainFastLodDeformer
{
    public static TerrainSurfacePacket ApplyAll(
        TerrainSurfacePacket source,
        TerrainFastLodEdit[] edits)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Length == 0 || source.Positions.Length == 0 || source.Chunk.X < 0)
            return source;

        ushort[]? materials = null;
        bool materialChanged = false;

        foreach (TerrainFastLodEdit edit in edits)
        {
            if (edit.CommittedSourceVersion > 0 &&
                source.SourceVersion >= edit.CommittedSourceVersion)
                continue;

            // Temporary vertex displacement is packet-local: adjacent packets can
            // have different normal/neighbor data at a shared boundary. Geometry
            // edits therefore keep the committed surface until the coherent SDF
            // remesh is ready. Material paint is topology-neutral and stays previewable.
            if (edit.Mode != TerrainLodFastEditMode.Paint ||
                !Intersects(source, edit))
                continue;

            TerrainBrushStroke stroke = edit.Stroke;
            float influenceRadius = GetInfluenceRadius(source, stroke.RadiusMeters);
            float radiusSquared = influenceRadius * influenceRadius;
            materials ??= (ushort[])source.MaterialIds.Clone();

            for (int triangle = 0; triangle < source.Indices.Length / 3; triangle++)
            {
                int index = triangle * 3;
                Vector3 center = (
                    source.Positions[(int)source.Indices[index]] +
                    source.Positions[(int)source.Indices[index + 1]] +
                    source.Positions[(int)source.Indices[index + 2]]) / 3f;
                if (Vector3.DistanceSquared(center, stroke.Center) > radiusSquared ||
                    materials[triangle] == stroke.MaterialId)
                    continue;

                materials[triangle] = stroke.MaterialId;
                materialChanged = true;
            }
        }

        if (!materialChanged)
            return source;

        return new TerrainSurfacePacket(
            source.Chunk,
            source.Positions,
            source.Normals,
            source.Indices,
            materials!,
            source.Flags,
            source.SourceVersion);
    }

    public static bool Intersects(
        TerrainSurfacePacket packet,
        in TerrainFastLodEdit edit)
    {
        float radius = GetInfluenceRadius(packet, edit.Stroke.RadiusMeters);
        Vector3 expansion = new(radius);
        Vector3 minimum = edit.Stroke.Center - expansion;
        Vector3 maximum = edit.Stroke.Center + expansion;
        return packet.BoundsMin.X <= maximum.X && packet.BoundsMax.X >= minimum.X &&
               packet.BoundsMin.Y <= maximum.Y && packet.BoundsMax.Y >= minimum.Y &&
               packet.BoundsMin.Z <= maximum.Z && packet.BoundsMax.Z >= minimum.Z;
    }

    private static float GetInfluenceRadius(TerrainSurfacePacket packet, float radius)
    {
        if (!TerrainLodPacketAdapter.TryDecodeRendererKey(packet.Chunk, out TerrainLodDrawCommand command))
            return radius;

        return radius + command.Node.Step * TerrainGrid.SampleSpacingMeters * 0.75f;
    }


}
