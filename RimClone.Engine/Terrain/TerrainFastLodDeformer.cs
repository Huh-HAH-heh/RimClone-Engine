using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Applies temporary, render-only edits to immutable LOD packets. Packets newer
/// than an edit's commit version already contain that edit. Low-resolution meshes
/// receive a stride-scaled influence radius so a small brush can still move vertices.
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

    private static Vector3 GetPosition(Vector3[]? changed, Vector3[] source, uint index) =>
        changed is null ? source[(int)index] : changed[(int)index];

    private static bool Smooth(
        Vector3[] positions,
        uint[] indices,
        in TerrainBrushStroke stroke,
        float influenceRadius)
    {
        var neighbourSums = new Vector3[positions.Length];
        var neighbourCounts = new int[positions.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            AddPair((int)indices[i], (int)indices[i + 1]);
            AddPair((int)indices[i + 1], (int)indices[i + 2]);
            AddPair((int)indices[i + 2], (int)indices[i]);
        }

        float radiusSquared = influenceRadius * influenceRadius;
        bool changed = false;
        for (int i = 0; i < positions.Length; i++)
        {
            if (neighbourCounts[i] == 0 ||
                Vector3.DistanceSquared(positions[i], stroke.Center) > radiusSquared)
                continue;
            float distance = Vector3.Distance(positions[i], stroke.Center);
            float t = distance / influenceRadius;
            float inverse = 1f - t;
            float falloff = inverse * inverse * (1f + 2f * t);
            float blend = Math.Clamp(stroke.Strength * falloff, 0f, 1f);
            Vector3 average = neighbourSums[i] / neighbourCounts[i];
            Vector3 next = Vector3.Lerp(positions[i], average, blend);
            if (Vector3.DistanceSquared(next, positions[i]) <= 1e-10f)
                continue;
            positions[i] = next;
            changed = true;
        }
        return changed;

        void AddPair(int a, int b)
        {
            neighbourSums[a] += positions[b];
            neighbourSums[b] += positions[a];
            neighbourCounts[a]++;
            neighbourCounts[b]++;
        }
    }

    private static Vector3[] RebuildNormals(
        Vector3[] positions,
        uint[] indices,
        Vector3[] fallback)
    {
        var sums = new Vector3[positions.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = (int)indices[i], b = (int)indices[i + 1], c = (int)indices[i + 2];
            Vector3 normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            if (normal.LengthSquared() < 1e-12f)
                continue;
            sums[a] += normal;
            sums[b] += normal;
            sums[c] += normal;
        }

        var result = new Vector3[positions.Length];
        for (int i = 0; i < result.Length; i++)
        {
            Vector3 normal = sums[i];
            if (normal.LengthSquared() < 1e-12f)
            {
                result[i] = fallback[i];
                continue;
            }
            normal = Vector3.Normalize(normal);
            if (Vector3.Dot(normal, fallback[i]) < 0f)
                normal = -normal;
            result[i] = normal;
        }
        return result;
    }
}
