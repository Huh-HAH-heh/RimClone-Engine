using System;
using System.Numerics;

namespace RimClone.Engine.WorldEnvironment;

internal readonly record struct EnvironmentWeatherSample(
    Vector2 WindEastNorthMetersPerSecond,
    float TemperatureCelsius,
    float RelativeHumidity,
    float PressureHpa,
    float CloudCoverage,
    float CloudBaseMeters,
    float CloudTopMeters,
    float PrecipitationMillimetersPerHour)
{
    public static EnvironmentWeatherSample Lerp(
        in EnvironmentWeatherSample a,
        in EnvironmentWeatherSample b,
        float t) =>
        new(
            Vector2.Lerp(a.WindEastNorthMetersPerSecond, b.WindEastNorthMetersPerSecond, t),
            Lerp(a.TemperatureCelsius, b.TemperatureCelsius, t),
            Lerp(a.RelativeHumidity, b.RelativeHumidity, t),
            Lerp(a.PressureHpa, b.PressureHpa, t),
            Lerp(a.CloudCoverage, b.CloudCoverage, t),
            Lerp(a.CloudBaseMeters, b.CloudBaseMeters, t),
            Lerp(a.CloudTopMeters, b.CloudTopMeters, t),
            Lerp(a.PrecipitationMillimetersPerHour, b.PrecipitationMillimetersPerHour, t));

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

/// <summary>
/// Spatial weather-state storage for the finite simulation area.
/// This first version stores regional forcing; advection and terrain coupling
/// are separate follow-up work.
/// </summary>
internal sealed class RegionalWeatherField
{
    public const float DefaultCellSizeMeters = 64f;

    private readonly EnvironmentWeatherSample[] _cells;
    private readonly int _width;
    private readonly int _depth;
    private readonly float _cellSize;
    private readonly float _originX;
    private readonly float _originZ;

    public int Width => _width;
    public int Depth => _depth;
    public float CellSizeMeters => _cellSize;
    public ReadOnlySpan<EnvironmentWeatherSample> Cells => _cells;

    public RegionalWeatherField(
        float worldSizeMeters,
        float cellSizeMeters,
        in EnvironmentWeatherSample initialState)
    {
        if (!float.IsFinite(worldSizeMeters) || worldSizeMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(worldSizeMeters));
        if (!float.IsFinite(cellSizeMeters) || cellSizeMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cellSizeMeters));

        _cellSize = cellSizeMeters;
        _width = Math.Max(1, (int)MathF.Ceiling(worldSizeMeters / cellSizeMeters));
        _depth = _width;
        _originX = -worldSizeMeters * 0.5f;
        _originZ = -worldSizeMeters * 0.5f;
        _cells = new EnvironmentWeatherSample[checked(_width * _depth)];
        Array.Fill(_cells, initialState);
    }

    public EnvironmentWeatherSample Sample(float worldX, float worldZ)
    {
        float x = Math.Clamp((worldX - _originX) / _cellSize - 0.5f, 0f, _width - 1f);
        float z = Math.Clamp((worldZ - _originZ) / _cellSize - 0.5f, 0f, _depth - 1f);

        int x0 = (int)x;
        int z0 = (int)z;
        int x1 = Math.Min(x0 + 1, _width - 1);
        int z1 = Math.Min(z0 + 1, _depth - 1);
        float tx = x - x0;
        float tz = z - z0;

        EnvironmentWeatherSample a = EnvironmentWeatherSample.Lerp(
            _cells[z0 * _width + x0],
            _cells[z0 * _width + x1],
            tx);
        EnvironmentWeatherSample b = EnvironmentWeatherSample.Lerp(
            _cells[z1 * _width + x0],
            _cells[z1 * _width + x1],
            tx);
        return EnvironmentWeatherSample.Lerp(a, b, tz);
    }

    public void SetCell(int x, int z, in EnvironmentWeatherSample value)
    {
        if ((uint)x >= (uint)_width || (uint)z >= (uint)_depth)
            throw new ArgumentOutOfRangeException();

        _cells[z * _width + x] = value;
    }
}
