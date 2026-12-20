using System.Numerics;

namespace RimClone.Engine.WorldEnvironment;

/// <summary>Double-precision planet-centred position. Never use float ECEF for region stitching.</summary>
internal readonly record struct PlanetPosition(double X, double Y, double Z)
{
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

    public static PlanetPosition operator +(PlanetPosition a, PlanetPosition b) =>
        new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static PlanetPosition operator -(PlanetPosition a, PlanetPosition b) =>
        new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static PlanetPosition operator *(PlanetPosition value, double scale) =>
        new(value.X * scale, value.Y * scale, value.Z * scale);
}

internal readonly record struct PlanetGeographicCoordinates(
    float LatitudeDegrees,
    float LongitudeDegrees);

/// <summary>
/// One RimWorld-like map is a geodesic patch on a spherical planet.
/// Local X/Y/Z are metres: +X east, +Y radial height, +Z north.
/// The exponential-map projection preserves the requested surface distance;
/// ECEF is kept in double precision so neighbouring regions share stable seams.
/// </summary>
internal readonly record struct PlanetRegionFrame(
    float RadiusMeters,
    float LatitudeDegrees,
    float LongitudeDegrees)
{
    public const float DefaultRadiusMeters = 6_371_000f;
    private const double DegreesToRadians = Math.PI / 180d;
    private const double RadiansToDegrees = 180d / Math.PI;

    public static PlanetRegionFrame Create(
        float radiusMeters,
        float latitudeDegrees,
        float longitudeDegrees) =>
        new(
            Math.Clamp(float.IsFinite(radiusMeters) ? radiusMeters : DefaultRadiusMeters, 100_000f, 100_000_000f),
            Math.Clamp(float.IsFinite(latitudeDegrees) ? latitudeDegrees : 0f, -89.999f, 89.999f),
            (float)NormalizeLongitude(float.IsFinite(longitudeDegrees) ? longitudeDegrees : 0f));

    public PlanetPosition ToPlanetPosition(Vector3 localPosition)
    {
        GetBasis(out PlanetPosition east, out PlanetPosition north, out PlanetPosition up);
        double x = localPosition.X;
        double z = localPosition.Z;
        double distance = Math.Sqrt(x * x + z * z);
        double angle = distance / RadiusMeters;

        PlanetPosition radial = up;
        if (distance > 1e-9d)
        {
            PlanetPosition tangent = (east * x + north * z) * (1d / distance);
            radial = up * Math.Cos(angle) + tangent * Math.Sin(angle);
        }

        return radial * (RadiusMeters + localPosition.Y);
    }

    /// <summary>Projects to the region-centre ENU render frame; Y includes spherical sag.</summary>
    public Vector3 ToRegionLocal(PlanetPosition planetPosition)
    {
        GetBasis(out PlanetPosition east, out PlanetPosition north, out PlanetPosition up);
        PlanetPosition delta = planetPosition - up * RadiusMeters;

        return new Vector3(
            (float)Dot(delta, east),
            (float)Dot(delta, up),
            (float)Dot(delta, north));
    }

    /// <summary>Recovers geodesic region coordinates and altitude from a planet-centred ECEF position.</summary>
    public Vector3 ToRegionCoordinates(PlanetPosition planetPosition)
    {
        GetBasis(out PlanetPosition east, out PlanetPosition north, out PlanetPosition up);
        double radius = planetPosition.Length;
        if (radius <= 1e-9d)
            return Vector3.Zero;

        PlanetPosition radial = planetPosition * (1d / radius);
        double upDot = Math.Clamp(Dot(radial, up), -1d, 1d);
        PlanetPosition tangent = radial - up * upDot;
        double tangentLength = tangent.Length;
        if (tangentLength <= 1e-12d)
            return new Vector3(0f, (float)(radius - RadiusMeters), 0f);

        double surfaceDistance = Math.Atan2(tangentLength, upDot) * RadiusMeters;
        double scale = surfaceDistance / tangentLength;
        return new Vector3(
            (float)(Dot(tangent, east) * scale),
            (float)(radius - RadiusMeters),
            (float)(Dot(tangent, north) * scale));
    }

    public Vector3 ToCurvedLocalPosition(Vector3 localPosition) =>
        ToRegionLocal(ToPlanetPosition(localPosition));

    /// <summary>Local radial-up vector expressed in the region's ENU basis.</summary>
    public Vector3 SurfaceUp(Vector3 localPosition)
    {
        double x = localPosition.X;
        double z = localPosition.Z;
        double distance = Math.Sqrt(x * x + z * z);
        if (distance <= 1e-9d)
            return Vector3.UnitY;

        double angle = distance / RadiusMeters;
        double tangentScale = Math.Sin(angle) / distance;
        return Vector3.Normalize(new Vector3(
            (float)(x * tangentScale),
            (float)Math.Cos(angle),
            (float)(z * tangentScale)));
    }

    /// <summary>Parallel-transports a region-centre ENU direction to a point on the sphere.</summary>
    public Vector3 DirectionAt(Vector3 centreDirection, Vector3 localPosition)
    {
        Vector3 surfaceUp = SurfaceUp(localPosition);
        Vector3 axis = Vector3.Cross(Vector3.UnitY, surfaceUp);
        float axisLengthSquared = axis.LengthSquared();
        if (axisLengthSquared <= 1e-12f)
            return centreDirection;

        axis /= MathF.Sqrt(axisLengthSquared);
        float distance = new Vector2(localPosition.X, localPosition.Z).Length();
        float angle = distance / RadiusMeters;
        float sin = MathF.Sin(angle);
        float cos = MathF.Cos(angle);

        return centreDirection * cos +
               Vector3.Cross(axis, centreDirection) * sin +
               axis * (Vector3.Dot(axis, centreDirection) * (1f - cos));
    }

    public PlanetGeographicCoordinates CoordinatesAt(Vector3 localPosition)
    {
        Vector3 surfaceUp = SurfaceUp(localPosition);
        GetBasis(out PlanetPosition east, out PlanetPosition north, out PlanetPosition up);
        PlanetPosition globalUp =
            east * surfaceUp.X +
            up * surfaceUp.Y +
            north * surfaceUp.Z;

        double latitude = Math.Asin(Math.Clamp(globalUp.Y, -1d, 1d)) * RadiansToDegrees;
        double longitude = Math.Atan2(globalUp.Z, globalUp.X) * RadiansToDegrees;
        return new PlanetGeographicCoordinates((float)latitude, (float)NormalizeLongitude(longitude));
    }

    public static float SurfaceDistanceMeters(Vector3 localPosition) =>
        MathF.Sqrt(localPosition.X * localPosition.X + localPosition.Z * localPosition.Z);

    private void GetBasis(
        out PlanetPosition east,
        out PlanetPosition north,
        out PlanetPosition up)
    {
        double latitude = LatitudeDegrees * DegreesToRadians;
        double longitude = LongitudeDegrees * DegreesToRadians;
        double sinLatitude = Math.Sin(latitude);
        double cosLatitude = Math.Cos(latitude);
        double sinLongitude = Math.Sin(longitude);
        double cosLongitude = Math.Cos(longitude);

        // ECEF: X is the zero-longitude equator, Y is the north pole, Z is 90° east.
        east = new PlanetPosition(-sinLongitude, 0d, cosLongitude);
        north = new PlanetPosition(
            -sinLatitude * cosLongitude,
            cosLatitude,
            -sinLatitude * sinLongitude);
        up = new PlanetPosition(
            cosLatitude * cosLongitude,
            sinLatitude,
            cosLatitude * sinLongitude);
    }

    private static double Dot(PlanetPosition a, PlanetPosition b) =>
        a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static double NormalizeLongitude(double longitude)
    {
        double value = longitude % 360d;
        if (value < -180d) value += 360d;
        if (value >= 180d) value -= 360d;
        return value;
    }
}

internal static class PlanetCompass
{
    private static readonly string[] CardinalNames =
        ["С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ"];

    public static float NormalizeBearing(float bearingDegrees)
    {
        float value = bearingDegrees % 360f;
        return value < 0f ? value + 360f : value;
    }

    /// <summary>Camera yaw zero looks toward -Z, therefore it points south.</summary>
    public static float CameraHeadingDegrees(float orbitYawRadians) =>
        NormalizeBearing(180f - orbitYawRadians * (180f / MathF.PI));

    public static string CardinalName(float bearingDegrees)
    {
        int index = (int)MathF.Floor((NormalizeBearing(bearingDegrees) + 22.5f) / 45f) & 7;
        return CardinalNames[index];
    }
}
