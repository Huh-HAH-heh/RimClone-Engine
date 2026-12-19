using System;
using System.Numerics;

namespace RimClone.Engine.WorldEnvironment;

internal readonly record struct EnvironmentConfiguration(
    DateTimeOffset StartUtc,
    double TimeScale,
    float LatitudeDegrees,
    float LongitudeDegrees,
    EnvironmentWeatherSample InitialWeather);

internal readonly record struct EnvironmentFrameState(
    DateTimeOffset UtcTime,
    SolarLighting Sun,
    EnvironmentWeatherSample Weather);

/// <summary>
/// Main-thread environment facade. The clock and solar ephemeris are updated
/// cheaply every frame; the regional weather field is sampled in world space.
/// Expensive weather evolution will publish immutable field generations later.
/// </summary>
internal sealed class EnvironmentSimulation
{
    private readonly EnvironmentClock _clock;
    private readonly RegionalWeatherField _weather;
    private readonly float _latitudeDegrees;
    private readonly float _longitudeDegrees;

    public EnvironmentFrameState State { get; private set; }

    public EnvironmentSimulation(
        in EnvironmentConfiguration configuration,
        float worldSizeMeters)
    {
        _clock = new EnvironmentClock(configuration.StartUtc, configuration.TimeScale);
        _latitudeDegrees = Math.Clamp(configuration.LatitudeDegrees, -89.9f, 89.9f);
        _longitudeDegrees = Math.Clamp(configuration.LongitudeDegrees, -180f, 180f);
        _weather = new RegionalWeatherField(
            worldSizeMeters,
            RegionalWeatherField.DefaultCellSizeMeters,
            configuration.InitialWeather);

        State = Advance(0f, Vector2.Zero);
    }

    public EnvironmentFrameState Advance(float realDeltaSeconds, Vector2 worldPosition)
    {
        _clock.Advance(realDeltaSeconds);
        DateTimeOffset utc = _clock.UtcNow;
        SolarLighting sun = SolarModel.Evaluate(utc, _latitudeDegrees, _longitudeDegrees);
        EnvironmentWeatherSample weather = _weather.Sample(worldPosition.X, worldPosition.Y);

        // Keep the solar source global and camera-independent. Cloud attenuation
        // must be evaluated locally in world space by the future cloud/shadow pass;
        // sampling the camera cell here would make the entire terrain brighten/darken
        // as the camera crossed weather cells.
        State = new EnvironmentFrameState(utc, sun, weather);
        return State;
    }
}
