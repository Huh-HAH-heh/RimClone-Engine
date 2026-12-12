using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainEditMarker(
    Vector3 Center,
    float RadiusMeters,
    TerrainSampleBounds ChangedBounds,
    string BrushName,
    long WorldVersion);

/// <summary>
/// Builds one bounded render packet for the user's recent edit locations.
/// Markers are derived render data and never enter the authoritative SDF.
/// </summary>
internal static class TerrainEditMarkerBuilder
{
    public static readonly TerrainChunkCoord ChunkCoordinate = new(-2, -2, -2);

    private const int RingSegments = 32;
    private const ushort RingMaterial = 4;
    private const ushort PinMaterial = 5;
    private const ushort BoundsMaterial = 6;

    public static TerrainSurfacePacket Build(
        Vector3 worldOrigin,
        TerrainEditMarker[] markers,
        long revision)
    {
        var positions = new List<Vector3>(markers.Length * 800);
        var normals = new List<Vector3>(markers.Length * 800);
        var indices = new List<uint>(markers.Length * 1_200);
        var materials = new List<ushort>(markers.Length * 400);
        var flags = new List<ushort>(markers.Length * 400);

        foreach (TerrainEditMarker marker in markers)
        {
            AddBrushRing(marker);
            AddPin(marker);
            AddChangedBounds(marker.ChangedBounds);
        }

        return new TerrainSurfacePacket(
            ChunkCoordinate,
            positions.ToArray(),
            normals.ToArray(),
            indices.ToArray(),
            materials.ToArray(),
            flags.ToArray(),
            revision);

        void AddBrushRing(in TerrainEditMarker marker)
        {
            float outerRadius = Math.Max(0.15f, marker.RadiusMeters);
            float innerRadius = Math.Max(0.05f, outerRadius - 0.075f);
            AddRingAtY(marker.Center.Y + 0.10f);
            AddRingAtY(marker.Center.Y - 0.10f);

            void AddRingAtY(float y)
            {
                for (int i = 0; i < RingSegments; i++)
                {
                    float angle0 = i * MathF.Tau / RingSegments;
                    float angle1 = (i + 1) * MathF.Tau / RingSegments;

                    Vector3 outer0 = RingPoint(marker.Center, y, outerRadius, angle0);
                    Vector3 outer1 = RingPoint(marker.Center, y, outerRadius, angle1);
                    Vector3 inner1 = RingPoint(marker.Center, y, innerRadius, angle1);
                    Vector3 inner0 = RingPoint(marker.Center, y, innerRadius, angle0);

                    AddQuad(outer0, inner0, inner1, outer1, RingMaterial);
                }
            }
        }

        void AddPin(in TerrainEditMarker marker)
        {
            const int segments = 8;
            const float baseRadius = 0.16f;
            float baseY = marker.Center.Y;
            float height = Math.Max(1.6f, marker.RadiusMeters * 0.45f);
            Vector3 upperApex = new(
                marker.Center.X,
                marker.Center.Y + height,
                marker.Center.Z);
            Vector3 lowerApex = new(
                marker.Center.X,
                marker.Center.Y - height,
                marker.Center.Z);

            for (int i = 0; i < segments; i++)
            {
                float a0 = i * MathF.Tau / segments;
                float a1 = (i + 1) * MathF.Tau / segments;
                Vector3 p0 = RingPoint(marker.Center, baseY, baseRadius, a0);
                Vector3 p1 = RingPoint(marker.Center, baseY, baseRadius, a1);
                AddTriangle(upperApex, p1, p0, PinMaterial);
                AddTriangle(lowerApex, p0, p1, PinMaterial);
            }
        }

        void AddChangedBounds(TerrainSampleBounds bounds)
        {
            if (bounds.IsEmpty)
                return;

            float spacing = TerrainGrid.SampleSpacingMeters;
            Vector3 min = worldOrigin + new Vector3(
                bounds.MinX, bounds.MinY, bounds.MinZ) * spacing;
            Vector3 max = worldOrigin + new Vector3(
                bounds.MaxX + 1, bounds.MaxY + 1, bounds.MaxZ + 1) * spacing;

            Vector3 p000 = new(min.X, min.Y, min.Z);
            Vector3 p100 = new(max.X, min.Y, min.Z);
            Vector3 p010 = new(min.X, max.Y, min.Z);
            Vector3 p110 = new(max.X, max.Y, min.Z);
            Vector3 p001 = new(min.X, min.Y, max.Z);
            Vector3 p101 = new(max.X, min.Y, max.Z);
            Vector3 p011 = new(min.X, max.Y, max.Z);
            Vector3 p111 = new(max.X, max.Y, max.Z);

            const float width = 0.035f;
            AddBeam(p000, p100, width, BoundsMaterial);
            AddBeam(p010, p110, width, BoundsMaterial);
            AddBeam(p001, p101, width, BoundsMaterial);
            AddBeam(p011, p111, width, BoundsMaterial);
            AddBeam(p000, p010, width, BoundsMaterial);
            AddBeam(p100, p110, width, BoundsMaterial);
            AddBeam(p001, p011, width, BoundsMaterial);
            AddBeam(p101, p111, width, BoundsMaterial);
            AddBeam(p000, p001, width, BoundsMaterial);
            AddBeam(p100, p101, width, BoundsMaterial);
            AddBeam(p010, p011, width, BoundsMaterial);
            AddBeam(p110, p111, width, BoundsMaterial);
        }

        void AddBeam(Vector3 start, Vector3 end, float width, ushort material)
        {
            Vector3 axis = end - start;
            float lengthSquared = axis.LengthSquared();
            if (lengthSquared < 1e-8f)
                return;

            axis /= MathF.Sqrt(lengthSquared);
            Vector3 helper = MathF.Abs(Vector3.Dot(axis, Vector3.UnitY)) < 0.9f
                ? Vector3.UnitY
                : Vector3.UnitX;
            Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper)) * (width * 0.5f);
            Vector3 v = Vector3.Normalize(Vector3.Cross(axis, u)) * (width * 0.5f);

            Vector3 a = start - u - v;
            Vector3 b = start + u - v;
            Vector3 c = start + u + v;
            Vector3 d = start - u + v;
            Vector3 e = end - u - v;
            Vector3 f = end + u - v;
            Vector3 g = end + u + v;
            Vector3 h = end - u + v;

            AddQuad(a, b, f, e, material);
            AddQuad(b, c, g, f, material);
            AddQuad(c, d, h, g, material);
            AddQuad(d, a, e, h, material);
            AddQuad(d, c, b, a, material);
            AddQuad(e, f, g, h, material);
        }

        void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, ushort material)
        {
            AddTriangle(a, b, c, material);
            AddTriangle(a, c, d, material);
        }

        void AddTriangle(Vector3 a, Vector3 b, Vector3 c, ushort material)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            normal = normal.LengthSquared() > 1e-12f
                ? Vector3.Normalize(normal)
                : Vector3.UnitY;

            uint first = (uint)positions.Count;
            positions.Add(a);
            positions.Add(b);
            positions.Add(c);
            normals.Add(normal);
            normals.Add(normal);
            normals.Add(normal);
            indices.Add(first);
            indices.Add(first + 1);
            indices.Add(first + 2);
            materials.Add(material);
            flags.Add(0);
        }
    }

    private static Vector3 RingPoint(Vector3 center, float y, float radius, float angle) =>
        new(
            center.X + MathF.Cos(angle) * radius,
            y,
            center.Z + MathF.Sin(angle) * radius);
}
