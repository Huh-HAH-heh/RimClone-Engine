using System;
using System.Numerics;

namespace RimClone.Engine.WorldEnvironment;

internal readonly record struct SolarLighting(
    Vector3 DirectionToSun,
    Vector3 Color,
    float ElevationRadians,
    float DirectIntensity,
    float Daylight)
{
    public float AzimuthDegrees
    {
        get
        {
            float azimuth = MathF.Atan2(DirectionToSun.X, DirectionToSun.Z) * (180f / MathF.PI);
            return azimuth < 0f ? azimuth + 360f : azimuth;
        }
    }
}

/// <summary>
/// Approximate solar ephemeris. World convention: +X east, +Y up, +Z north.
/// DirectionToSun points from the region toward the sun.
/// </summary>
internal static class SolarModel
{
    private const double DegreesToRadians = Math.PI / 180d;
    private const double TwoPi = Math.PI * 2d;

    public static SolarLighting Evaluate(
        DateTimeOffset utc,
        float latitudeDegrees,
        float longitudeDegrees)
    {
        double latitude = Math.Clamp(latitudeDegrees, -89.9f, 89.9f) * DegreesToRadians;
        double longitude = Math.Clamp(longitudeDegrees, -180f, 180f);
        double utcHour =
            utc.Hour +
            utc.Minute / 60d +
            utc.Second / 3600d +
            utc.Millisecond / 3_600_000d;

        double gamma = TwoPi / 365d *
            (utc.DayOfYear - 1d + (utcHour - 12d) / 24d);

        double equationOfTime = 229.18d *
            (0.000075d +
             0.001868d * Math.Cos(gamma) -
             0.032077d * Math.Sin(gamma) -
             0.014615d * Math.Cos(2d * gamma) -
             0.040849d * Math.Sin(2d * gamma));

        double declination =
            0.006918d -
            0.399912d * Math.Cos(gamma) +
            0.070257d * Math.Sin(gamma) -
            0.006758d * Math.Cos(2d * gamma) +
            0.000907d * Math.Sin(2d * gamma) -
            0.002697d * Math.Cos(3d * gamma) +
            0.001480d * Math.Sin(3d * gamma);

        double solarMinutes = (utcHour * 60d + equationOfTime + 4d * longitude) % 1440d;
        if (solarMinutes < 0d)
            solarMinutes += 1440d;

        double hourAngle = (solarMinutes / 4d - 180d) * DegreesToRadians;
        double sinLatitude = Math.Sin(latitude);
        double cosLatitude = Math.Cos(latitude);
        double sinDeclination = Math.Sin(declination);
        double cosDeclination = Math.Cos(declination);
        double sinHourAngle = Math.Sin(hourAngle);
        double cosHourAngle = Math.Cos(hourAngle);

        double east = -cosDeclination * sinHourAngle;
        double north =
            sinDeclination * cosLatitude -
            cosDeclination * cosHourAngle * sinLatitude;
        double up =
            sinDeclination * sinLatitude +
            cosDeclination * cosHourAngle * cosLatitude;

        Vector3 direction = Vector3.Normalize(new Vector3(
            (float)east,
            (float)up,
            (float)north));

        float elevation = MathF.Asin(Math.Clamp((float)up, -1f, 1f));
        float daylight = SmoothStep(-0.12f, 0.22f, (float)up);

        float directIntensity = 0f;
        if (up > 0d)
        {
            double zenithDegrees = 90d - elevation / DegreesToRadians;
            double denominator =
                Math.Cos(zenithDegrees * DegreesToRadians) +
                0.50572d * Math.Pow(96.07995d - zenithDegrees, -1.6364d);
            double airMass = 1d / Math.Max(0.05d, denominator);
            directIntensity = (float)(
                up * Math.Exp(-0.12d * Math.Min(airMass, 20d)));
        }

        float highSun = SmoothStep(0.02f, 0.62f, (float)up);
        Vector3 color = Vector3.Lerp(
            new Vector3(1.00f, 0.52f, 0.30f),
            new Vector3(1.00f, 0.94f, 0.82f),
            highSun);

        return new SolarLighting(
            direction,
            color,
            elevation,
            Math.Clamp(directIntensity, 0f, 1f),
            daylight);
    }

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
