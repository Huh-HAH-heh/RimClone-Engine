using System;
using System.Numerics;

namespace RimClone.Engine.WorldEnvironment;

internal readonly record struct EnvironmentConfiguration(
    DateTimeOffset StartUtc,
    double TimeScale,
    float LatitudeDegrees,
    float LongitudeDegrees,
    EnvironmentWeatherSample InitialWeather,
    float PlanetRadiusMeters);

internal readonly record struct EnvironmentFrameState(
    DateTimeOffset UtcTime,
    SolarLighting Sun,
    EnvironmentWeatherSample Weather,
    PlanetRegionFrame RegionFrame);

/// <summary>
/// Main-thread environment facade. The clock and solar ephemeris are updated
/// cheaply every frame; the regional weather field is sampled in world space.
/// Expensive weather evolution will publish immutable field generations later.
/// </summary>
internal sealed class EnvironmentSimulation
{
    private readonly EnvironmentClock _clock;
    private readonly RegionalWeatherField _weather;
    private PlanetRegionFrame _regionFrame;

    public EnvironmentFrameState State { get; private set; }

    public void SetRegionFrame(in PlanetRegionFrame regionFrame)
    {
        if (_regionFrame == regionFrame)
            return;

        _regionFrame = regionFrame;
    }

    public EnvironmentSimulation(
        in EnvironmentConfiguration configuration,
        float worldSizeMeters)
    {
        _clock = new EnvironmentClock(configuration.StartUtc, configuration.TimeScale);
        _regionFrame = PlanetRegionFrame.Create(
            configuration.PlanetRadiusMeters,
            configuration.LatitudeDegrees,
            configuration.LongitudeDegrees);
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
        SolarLighting sun = SolarModel.Evaluate(
            utc,
            _regionFrame.LatitudeDegrees,
            _regionFrame.LongitudeDegrees);
        EnvironmentWeatherSample weather = _weather.Sample(worldPosition.X, worldPosition.Y);

        // Keep the solar source global and camera-independent. Cloud attenuation
        // must be evaluated locally in world space by the future cloud/shadow pass;
        // sampling the camera cell here would make the entire terrain brighten/darken
        // as the camera crossed weather cells.
        State = new EnvironmentFrameState(utc, sun, weather, _regionFrame);
        return State;
    }
}
