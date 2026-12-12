namespace RimClone.Engine.Terrain;

/// <summary>Stateless deterministic scalar noise and interpolation helpers.</summary>
internal static class TerrainNoise
{
    internal static float FractalNoise(float x, float y, float baseFrequency, int seed)
    {
        float total = 0f, amplitude = 1f, amplitudeSum = 0f, frequency = baseFrequency;
        for (int octave = 0; octave < 3; octave++)
        {
            total += PerlinNoise(x * frequency, y * frequency, seed + octave * 1013) * amplitude;
            amplitudeSum += amplitude;
            amplitude *= 0.5f;
            frequency *= 2f;
        }
        return total / amplitudeSum;
    }

    internal static float PerlinNoise(float x, float y, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float tx = x - x0, ty = y - y0;
        float u = Fade(tx), v = Fade(ty);
        float n00 = GradientDot(x0, y0, tx, ty, seed);
        float n10 = GradientDot(x0 + 1, y0, tx - 1f, ty, seed);
        float n01 = GradientDot(x0, y0 + 1, tx, ty - 1f, seed);
        float n11 = GradientDot(x0 + 1, y0 + 1, tx - 1f, ty - 1f, seed);
        return Math.Clamp(Lerp(Lerp(n00, n10, u), Lerp(n01, n11, u), v) * 1.41421356f, -1f, 1f);
    }

    private static float GradientDot(int x, int y, float dx, float dy, int seed)
    {
        int gradient = HashGradient(x, y, seed) & 7;
        const float diagonal = 0.70710678f;
        return gradient switch
        {
            0 => dx,
            1 => -dx,
            2 => dy,
            3 => -dy,
            4 => (dx + dy) * diagonal,
            5 => (-dx + dy) * diagonal,
            6 => (dx - dy) * diagonal,
            _ => (-dx - dy) * diagonal
        };
    }

    private static int HashGradient(int x, int y, int seed)
    {
        int hash = unchecked(x * 374761393 ^ y * 668265263 ^ seed * 1442695041);
        hash = unchecked((hash ^ (hash >> 13)) * 1274126177);
        return hash ^ (hash >> 16);
    }

    internal static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    internal static float Fade(float t) =>
        t * t * t * (t * (t * 6f - 15f) + 10f);

    internal static float Lerp(float a, float b, float amount) =>
        a + (b - a) * amount;
}
