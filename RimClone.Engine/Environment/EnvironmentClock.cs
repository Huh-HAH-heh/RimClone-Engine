using System;

namespace RimClone.Engine.WorldEnvironment;

internal sealed class EnvironmentClock
{
    private readonly DateTimeOffset _startUtc;
    private double _elapsedSimulationSeconds;

    public double TimeScale { get; set; }
    public bool Paused { get; set; }
    public double ElapsedSimulationSeconds => _elapsedSimulationSeconds;
    public DateTimeOffset UtcNow => _startUtc.AddSeconds(_elapsedSimulationSeconds);

    public EnvironmentClock(DateTimeOffset startUtc, double timeScale)
    {
        _startUtc = startUtc.ToUniversalTime();
        TimeScale = double.IsFinite(timeScale)
            ? Math.Clamp(timeScale, 0d, 3600d)
            : 60d;
    }

    public void Advance(float realDeltaSeconds)
    {
        if (Paused || TimeScale <= 0d || !float.IsFinite(realDeltaSeconds))
            return;

        double delta = Math.Clamp(realDeltaSeconds, 0f, 0.1f);
        _elapsedSimulationSeconds += delta * TimeScale;
    }
}
