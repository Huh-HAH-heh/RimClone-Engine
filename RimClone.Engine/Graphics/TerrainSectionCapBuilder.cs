using System.Numerics;
using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal static class TerrainSectionCapBuilder
{
    private const float PlaneEpsilon = 0.0001f;
    private const float MergeEpsilon = 0.002f;
    private const float AreaEpsilon = 0.000001f;

    private readonly record struct PointKey(long X, long Y);
    private readonly record struct SegmentKey(int A, int B)
    {
        public static SegmentKey Create(int a, int b) =>
            a < b ? new SegmentKey(a, b) : new SegmentKey(b, a);
    }

    private readonly record struct Segment(int A, int B);
    private readonly record struct ContourSegment(Vector2 A, Vector2 B);
    private readonly record struct ScanHit(float MiddleX, float LowerX, float UpperX);

    public static TerrainGpuMeshData Build(
        TerrainSurfacePacket[] packets,
        TerrainSectionPlane plane)
    {
        ArgumentNullException.ThrowIfNull(packets);

        Vector3 normal = Vector3.Normalize(plane.Normal);
        if (!float.IsFinite(normal.X) ||
            !float.IsFinite(normal.Y) ||
            !float.IsFinite(normal.Z) ||
            normal.LengthSquared() < 0.99f)
            throw new ArgumentException("Section plane normal is invalid.", nameof(plane));

        Vector3 reference = MathF.Abs(normal.Y) > 0.9f
            ? Vector3.UnitX
            : Vector3.UnitY;
        Vector3 axisU = Vector3.Normalize(Vector3.Cross(reference, normal));
        Vector3 axisV = Vector3.Cross(normal, axisU);

        List<Vector2> points = [];
        Dictionary<PointKey, int> pointLookup = [];
        List<Segment> segments = [];
        HashSet<SegmentKey> segmentLookup = [];

        ulong geometryHash = 14695981039346656037UL;
        Mix(ref geometryHash, plane.Hash);

        foreach (TerrainSurfacePacket packet in packets)
        {
            float minimumDistance = float.PositiveInfinity;
            float maximumDistance = float.NegativeInfinity;

            foreach (Vector3 position in packet.Positions)
            {
                float distance = Vector3.Dot(normal, position) - plane.Distance;
                minimumDistance = MathF.Min(minimumDistance, distance);
                maximumDistance = MathF.Max(maximumDistance, distance);
            }

            // Most render tiles are fully on one side of a section plane.
            // Skip their triangle lists before doing any edge intersections.
            if (minimumDistance > PlaneEpsilon || maximumDistance < -PlaneEpsilon)
                continue;

            Mix(ref geometryHash, packet.GeometryHash);

            for (int triangle = 0; triangle < packet.TriangleCount; triangle++)
            {
                int offset = triangle * 3;
                Vector3 p0 = packet.Positions[checked((int)packet.Indices[offset])];
                Vector3 p1 = packet.Positions[checked((int)packet.Indices[offset + 1])];
                Vector3 p2 = packet.Positions[checked((int)packet.Indices[offset + 2])];

                float d0 = Vector3.Dot(normal, p0) - plane.Distance;
                float d1 = Vector3.Dot(normal, p1) - plane.Distance;
                float d2 = Vector3.Dot(normal, p2) - plane.Distance;

                bool on0 = MathF.Abs(d0) <= PlaneEpsilon;
                bool on1 = MathF.Abs(d1) <= PlaneEpsilon;
                bool on2 = MathF.Abs(d2) <= PlaneEpsilon;
                int onCount = (on0 ? 1 : 0) + (on1 ? 1 : 0) + (on2 ? 1 : 0);

                if (onCount == 2)
                {
                    Vector3 a;
                    Vector3 b;
                    float thirdDistance;

                    if (on0 && on1)
                    {
                        a = p0;
                        b = p1;
                        thirdDistance = d2;
                    }
                    else if (on0 && on2)
                    {
                        a = p0;
                        b = p2;
                        thirdDistance = d1;
                    }
                    else
                    {
                        a = p1;
                        b = p2;
                        thirdDistance = d0;
                    }

                    // An on-plane edge belongs to the retained surface only
                    // when the triangle's third vertex is in the kept half-space.
                    if (thirdDistance > PlaneEpsilon)
                        AddSegment(a, b, axisU, axisV, points, pointLookup, segments, segmentLookup);

                    continue;
                }

                if (onCount == 3)
                    continue;

                Vector3 first = default;
                Vector3 second = default;
                int intersectionCount = 0;

                IntersectEdge(p0, d0, p1, d1, ref first, ref second, ref intersectionCount);
                IntersectEdge(p1, d1, p2, d2, ref first, ref second, ref intersectionCount);
                IntersectEdge(p2, d2, p0, d0, ref first, ref second, ref intersectionCount);

                if (intersectionCount == 2)
                    AddSegment(first, second, axisU, axisV,
                        points, pointLookup, segments, segmentLookup);
            }
        }

        if (segments.Count < 3)
            return Empty(geometryHash, plane.Hash);

        List<int>[] adjacency = new List<int>[points.Count];
        for (int i = 0; i < adjacency.Length; i++)
            adjacency[i] = [];

        for (int i = 0; i < segments.Count; i++)
        {
            Segment segment = segments[i];
            adjacency[segment.A].Add(i);
            adjacency[segment.B].Add(i);
        }

        bool[] visited = new bool[segments.Count];
        List<ContourSegment> contours = [];

        for (int edge = 0; edge < segments.Count; edge++)
        {
            if (visited[edge])
                continue;

            Segment firstEdge = segments[edge];
            int startNode = firstEdge.A;
            int currentNode = firstEdge.B;
            int previousEdge = edge;
            List<int> loopEdges = [edge];
            visited[edge] = true;

            bool closed = false;
            for (int guard = 0; guard < segments.Count; guard++)
            {
                if (currentNode == startNode)
                {
                    closed = true;
                    break;
                }

                if (adjacency[currentNode].Count != 2)
                    break;

                int nextEdge = adjacency[currentNode][0] == previousEdge
                    ? adjacency[currentNode][1]
                    : adjacency[currentNode][0];

                if (visited[nextEdge])
                    break;

                visited[nextEdge] = true;
                loopEdges.Add(nextEdge);

                Segment nextSegment = segments[nextEdge];
                int nextNode = nextSegment.A == currentNode
                    ? nextSegment.B
                    : nextSegment.A;

                previousEdge = nextEdge;
                currentNode = nextNode;
            }

            if (!closed || loopEdges.Count < 3 || adjacency[startNode].Count != 2)
                continue;

            foreach (int loopEdge in loopEdges)
            {
                Segment segment = segments[loopEdge];
                contours.Add(new ContourSegment(
                    points[segment.A],
                    points[segment.B]));
            }
        }

        if (contours.Count < 3)
            return Empty(geometryHash, plane.Hash);

        List<float> levels = new(contours.Count * 2);
        foreach (ContourSegment segment in contours)
        {
            levels.Add(segment.A.Y);
            levels.Add(segment.B.Y);
        }
        levels.Sort();

        List<ScanHit> hits = [];
        List<TerrainGpuVertex> vertices = [];
        float capDistance = plane.Distance + 0.001f;
        Vector3 capOrigin = normal * capDistance;
        Vector3 capNormal = -normal;
        float previousLevel = levels[0];

        for (int levelIndex = 1; levelIndex < levels.Count; levelIndex++)
        {
            float lowerY = previousLevel;
            float upperY = levels[levelIndex];
            previousLevel = upperY;

            if (upperY - lowerY <= MergeEpsilon)
                continue;

            float middleY = (lowerY + upperY) * 0.5f;
            hits.Clear();

            foreach (ContourSegment segment in contours)
            {
                Vector2 a = segment.A;
                Vector2 b = segment.B;
                bool crosses = (a.Y < middleY && b.Y > middleY) ||
                               (b.Y < middleY && a.Y > middleY);
                if (!crosses)
                    continue;

                float inverseHeight = 1f / (b.Y - a.Y);
                float lowerT = (lowerY - a.Y) * inverseHeight;
                float middleT = (middleY - a.Y) * inverseHeight;
                float upperT = (upperY - a.Y) * inverseHeight;

                float deltaX = b.X - a.X;
                hits.Add(new ScanHit(
                    a.X + deltaX * middleT,
                    a.X + deltaX * lowerT,
                    a.X + deltaX * upperT));
            }

            hits.Sort(static (left, right) => left.MiddleX.CompareTo(right.MiddleX));
            if (hits.Count < 2 || (hits.Count & 1) != 0)
                continue;

            for (int hitIndex = 0; hitIndex + 1 < hits.Count; hitIndex += 2)
            {
                ScanHit left = hits[hitIndex];
                ScanHit right = hits[hitIndex + 1];

                Vector2 lowerLeft = new(left.LowerX, lowerY);
                Vector2 lowerRight = new(right.LowerX, lowerY);
                Vector2 upperRight = new(right.UpperX, upperY);
                Vector2 upperLeft = new(left.UpperX, upperY);

                AddTriangle(vertices, lowerLeft, upperRight, lowerRight,
                    capOrigin, axisU, axisV, capNormal);
                AddTriangle(vertices, lowerLeft, upperLeft, upperRight,
                    capOrigin, axisU, axisV, capNormal);
            }
        }

        if (vertices.Count == 0)
            return Empty(geometryHash, plane.Hash);

        TerrainGpuVertex[] output = vertices.ToArray();
        TerrainDrawRange[] ranges = [new TerrainDrawRange(0, 0, output.Length)];
        return new TerrainGpuMeshData(output, ranges, geometryHash, plane.Hash);
    }

    private static TerrainGpuMeshData Empty(ulong geometryHash, ulong planeHash) =>
        new([], [], geometryHash, planeHash);

    private static void IntersectEdge(
        Vector3 a,
        float distanceA,
        Vector3 b,
        float distanceB,
        ref Vector3 first,
        ref Vector3 second,
        ref int count)
    {
        bool aOn = MathF.Abs(distanceA) <= PlaneEpsilon;
        bool bOn = MathF.Abs(distanceB) <= PlaneEpsilon;

        if (aOn)
            AddUnique(a, ref first, ref second, ref count);
        if (bOn)
            AddUnique(b, ref first, ref second, ref count);

        if (!aOn && !bOn && ((distanceA < 0f) != (distanceB < 0f)))
        {
            float t = distanceA / (distanceA - distanceB);
            AddUnique(Vector3.Lerp(a, b, t), ref first, ref second, ref count);
        }
    }

    private static void AddUnique(
        Vector3 point,
        ref Vector3 first,
        ref Vector3 second,
        ref int count)
    {
        if (count > 0 && Vector3.DistanceSquared(point, first) <= PlaneEpsilon * PlaneEpsilon)
            return;
        if (count > 1 && Vector3.DistanceSquared(point, second) <= PlaneEpsilon * PlaneEpsilon)
            return;

        if (count == 0)
            first = point;
        else if (count == 1)
            second = point;

        if (count < 2)
            count++;
    }

    private static void AddSegment(
        Vector3 a,
        Vector3 b,
        Vector3 axisU,
        Vector3 axisV,
        List<Vector2> points,
        Dictionary<PointKey, int> pointLookup,
        List<Segment> segments,
        HashSet<SegmentKey> segmentLookup)
    {
        Vector2 projectedA = new(Vector3.Dot(a, axisU), Vector3.Dot(a, axisV));
        Vector2 projectedB = new(Vector3.Dot(b, axisU), Vector3.Dot(b, axisV));

        int pointA = GetPoint(projectedA, points, pointLookup);
        int pointB = GetPoint(projectedB, points, pointLookup);
        if (pointA == pointB)
            return;

        SegmentKey key = SegmentKey.Create(pointA, pointB);
        if (segmentLookup.Add(key))
            segments.Add(new Segment(pointA, pointB));
    }

    private static int GetPoint(
        Vector2 point,
        List<Vector2> points,
        Dictionary<PointKey, int> pointLookup)
    {
        PointKey key = new(
            (long)MathF.Round(point.X / MergeEpsilon),
            (long)MathF.Round(point.Y / MergeEpsilon));

        if (pointLookup.TryGetValue(key, out int index))
            return index;

        index = points.Count;
        points.Add(point);
        pointLookup.Add(key, index);
        return index;
    }

    private static void AddTriangle(
        List<TerrainGpuVertex> vertices,
        Vector2 a,
        Vector2 b,
        Vector2 c,
        Vector3 origin,
        Vector3 axisU,
        Vector3 axisV,
        Vector3 normal)
    {
        float area = (b.X - a.X) * (c.Y - a.Y) -
                     (b.Y - a.Y) * (c.X - a.X);
        if (MathF.Abs(area) <= AreaEpsilon)
            return;

        vertices.Add(CreateVertex(a, origin, axisU, axisV, normal));
        vertices.Add(CreateVertex(b, origin, axisU, axisV, normal));
        vertices.Add(CreateVertex(c, origin, axisU, axisV, normal));
    }

    private static TerrainGpuVertex CreateVertex(
        Vector2 point,
        Vector3 origin,
        Vector3 axisU,
        Vector3 axisV,
        Vector3 normal)
    {
        Vector3 position = origin + axisU * point.X + axisV * point.Y;
        return new TerrainGpuVertex(
            new float3(position.X, position.Y, position.Z),
            new float3(normal.X, normal.Y, normal.Z),
            new float3(1f, 1f, 1f),
            1f);
    }

    private static void Mix(ref ulong hash, ulong value)
    {
        for (int i = 0; i < sizeof(ulong); i++)
        {
            hash ^= (byte)value;
            hash *= 1099511628211UL;
            value >>= 8;
        }
    }
}
