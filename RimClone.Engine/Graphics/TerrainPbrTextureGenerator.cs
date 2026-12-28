using Brutal.StbApi;

namespace RimClone.Engine.Graphics;

internal readonly record struct TerrainPbrTextureSet(
    byte[] Albedo,
    byte[] Normal,
    byte[] Surface,
    int LoadedPngLayers)
{
    public long TotalBytes => (long)Albedo.Length + Normal.Length + Surface.Length;
}

internal static class TerrainPbrTextureGenerator
{
    public const int TextureSize = 512;
    public const int LayerCount = 7;
    public const int MipLevels = 10;
    public const int BytesPerPixel = 4;
    public const int TextureArrayCount = 3;

    public static long TotalGpuBytes => (long)BytesPerArray * TextureArrayCount;

    private const int LayerBytes = TextureSize * TextureSize * BytesPerPixel;
    private const float InverseByte = 1f / 255f;

    private readonly record struct MaterialPreset(
        float Red,
        float Green,
        float Blue,
        float Roughness,
        float AmbientOcclusion,
        float Metallic,
        float HeightAmplitude,
        float NormalStrength);

    public static int BytesPerArray
    {
        get
        {
            int bytes = 0;
            for (int mip = 0; mip < MipLevels; mip++)
            {
                int size = Math.Max(1, TextureSize >> mip);
                bytes = checked(bytes + size * size * LayerCount * BytesPerPixel);
            }

            return bytes;
        }
    }

    public static TerrainPbrTextureSet Build(string? assetDirectory = null)
    {
        assetDirectory ??= Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Terrain",
            "Pbr");

        int arrayBytes = BytesPerArray;
        var albedoArray = new byte[arrayBytes];
        var normalArray = new byte[arrayBytes];
        var surfaceArray = new byte[arrayBytes];

        byte[] currentAlbedo = new byte[LayerBytes];
        byte[] scratchAlbedo = new byte[LayerBytes];
        byte[] currentNormal = new byte[LayerBytes];
        byte[] scratchNormal = new byte[LayerBytes];
        byte[] currentSurface = new byte[LayerBytes];
        byte[] scratchSurface = new byte[LayerBytes];
        var heightMap = new float[TextureSize * TextureSize];
        int loadedPngLayers = 0;

        for (int layer = 0; layer < LayerCount; layer++)
        {
            bool hasAlbedo = TryLoadPng(
                Path.Combine(assetDirectory, $"albedo_{layer}.png"),
                currentAlbedo);
            bool hasNormal = TryLoadPng(
                Path.Combine(assetDirectory, $"normal_{layer}.png"),
                currentNormal);
            bool hasSurface = TryLoadPng(
                Path.Combine(assetDirectory, $"surface_{layer}.png"),
                currentSurface);

            if (hasAlbedo || hasNormal || hasSurface)
                loadedPngLayers++;

            if (!hasAlbedo || !hasNormal || !hasSurface)
            {
                GenerateProceduralLayer(
                    layer,
                    currentAlbedo,
                    currentNormal,
                    currentSurface,
                    heightMap,
                    generateAlbedo: !hasAlbedo,
                    generateNormal: !hasNormal,
                    generateSurface: !hasSurface);
            }

            int mipSize = TextureSize;
            CopyMipLayer(
                currentAlbedo, currentNormal, currentSurface,
                albedoArray, normalArray, surfaceArray,
                mip: 0, layer, mipSize);

            for (int mip = 1; mip < MipLevels; mip++)
            {
                DownsampleAlbedo(currentAlbedo, scratchAlbedo, mipSize);
                DownsampleNormal(currentNormal, scratchNormal, mipSize);
                DownsampleSurface(currentSurface, scratchSurface, mipSize);

                (currentAlbedo, scratchAlbedo) = (scratchAlbedo, currentAlbedo);
                (currentNormal, scratchNormal) = (scratchNormal, currentNormal);
                (currentSurface, scratchSurface) = (scratchSurface, currentSurface);

                mipSize = Math.Max(1, mipSize >> 1);
                CopyMipLayer(
                    currentAlbedo, currentNormal, currentSurface,
                    albedoArray, normalArray, surfaceArray,
                    mip, layer, mipSize);
            }
        }

        return new TerrainPbrTextureSet(
            albedoArray,
            normalArray,
            surfaceArray,
            loadedPngLayers);
    }

    private static void CopyMipLayer(
        byte[] sourceAlbedo,
        byte[] sourceNormal,
        byte[] sourceSurface,
        byte[] destinationAlbedo,
        byte[] destinationNormal,
        byte[] destinationSurface,
        int mip,
        int layer,
        int size)
    {
        int mipOffset = 0;
        for (int i = 0; i < mip; i++)
        {
            int mipSize = Math.Max(1, TextureSize >> i);
            mipOffset = checked(mipOffset + mipSize * mipSize * LayerCount * BytesPerPixel);
        }

        int layerOffset = checked(mipOffset + layer * size * size * BytesPerPixel);
        int bytes = checked(size * size * BytesPerPixel);

        sourceAlbedo.AsSpan(0, bytes).CopyTo(destinationAlbedo.AsSpan(layerOffset, bytes));
        sourceNormal.AsSpan(0, bytes).CopyTo(destinationNormal.AsSpan(layerOffset, bytes));
        sourceSurface.AsSpan(0, bytes).CopyTo(destinationSurface.AsSpan(layerOffset, bytes));
    }

    private static bool TryLoadPng(string path, Span<byte> destination)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            using StbImage8 image = Stb.Load(path, 4);
            if (image.IsNull() || image.Width <= 0 || image.Height <= 0)
                return false;

            Span<byte> source = image.AsSpan();
            if (image.Width == TextureSize && image.Height == TextureSize)
            {
                source.CopyTo(destination);
            }
            else
            {
                ResampleRgba(source, image.Width, image.Height, destination);
            }

            return true;
        }
        catch
        {
            // A missing/invalid optional override must never prevent startup.
            return false;
        }
    }

    private static void ResampleRgba(
        ReadOnlySpan<byte> source,
        int sourceWidth,
        int sourceHeight,
        Span<byte> destination)
    {
        for (int y = 0; y < TextureSize; y++)
        {
            float sourceY = (y + 0.5f) * sourceHeight / TextureSize - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sourceY), 0, sourceHeight - 1);
            int y1 = Math.Min(y0 + 1, sourceHeight - 1);
            float fy = Math.Clamp(sourceY - MathF.Floor(sourceY), 0f, 1f);

            for (int x = 0; x < TextureSize; x++)
            {
                float sourceX = (x + 0.5f) * sourceWidth / TextureSize - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sourceX), 0, sourceWidth - 1);
                int x1 = Math.Min(x0 + 1, sourceWidth - 1);
                float fx = Math.Clamp(sourceX - MathF.Floor(sourceX), 0f, 1f);

                int destinationIndex = (x + y * TextureSize) * BytesPerPixel;
                int i00 = (x0 + y0 * sourceWidth) * BytesPerPixel;
                int i10 = (x1 + y0 * sourceWidth) * BytesPerPixel;
                int i01 = (x0 + y1 * sourceWidth) * BytesPerPixel;
                int i11 = (x1 + y1 * sourceWidth) * BytesPerPixel;

                for (int channel = 0; channel < BytesPerPixel; channel++)
                {
                    float top = Lerp(source[i00 + channel], source[i10 + channel], fx);
                    float bottom = Lerp(source[i01 + channel], source[i11 + channel], fx);
                    destination[destinationIndex + channel] =
                        ToByte(Lerp(top, bottom, fy) * InverseByte);
                }
            }
        }
    }

    private static void GenerateProceduralLayer(
        int layer,
        Span<byte> albedo,
        Span<byte> normal,
        Span<byte> surface,
        Span<float> heightMap,
        bool generateAlbedo,
        bool generateNormal,
        bool generateSurface)
    {
        MaterialPreset preset = GetPreset(layer);
        int seed = 173 + layer * 7919;

        for (int y = 0; y < TextureSize; y++)
        for (int x = 0; x < TextureSize; x++)
        {
            int pixel = x + y * TextureSize;
            float broad = PeriodicNoise(x, y, 5, seed);
            float medium = PeriodicNoise(x, y, 19, seed + 31);
            float fine = PeriodicNoise(x, y, 67, seed + 67);
            float grain = PeriodicNoise(x, y, TextureSize / 2, seed + 109);

            float height =
                (broad - 0.5f) * preset.HeightAmplitude +
                (medium - 0.5f) * preset.HeightAmplitude * 0.34f +
                (fine - 0.5f) * preset.HeightAmplitude * 0.10f;
            heightMap[pixel] = height;

            if (generateAlbedo)
            {
                float colourVariation =
                    height * 0.28f +
                    (medium - 0.5f) * 0.09f +
                    (grain - 0.5f) * 0.035f;
                float red = preset.Red * (1f + colourVariation);
                float green = preset.Green * (1f + colourVariation * 0.82f);
                float blue = preset.Blue * (1f + colourVariation * 0.68f);

                int index = pixel * BytesPerPixel;
                albedo[index] = ToSrgbByte(red);
                albedo[index + 1] = ToSrgbByte(green);
                albedo[index + 2] = ToSrgbByte(blue);
                albedo[index + 3] = byte.MaxValue;
            }

            if (generateSurface)
            {
                float roughness =
                    preset.Roughness +
                    (fine - 0.5f) * 0.12f +
                    MathF.Abs(height) * 0.08f;
                float occlusion = 1f - MathF.Abs(broad - medium) * 0.16f;
                float metallic =
                    preset.Metallic +
                    (grain - 0.5f) * (preset.Metallic > 0f ? 0.08f : 0.01f);

                int index = pixel * BytesPerPixel;
                surface[index] = ToByte(roughness);
                surface[index + 1] = ToByte(occlusion);
                surface[index + 2] = ToByte(metallic);
                surface[index + 3] = byte.MaxValue;
            }
        }

        if (!generateNormal)
            return;

        for (int y = 0; y < TextureSize; y++)
        for (int x = 0; x < TextureSize; x++)
        {
            int left = ((x + TextureSize - 1) & (TextureSize - 1)) + y * TextureSize;
            int right = ((x + 1) & (TextureSize - 1)) + y * TextureSize;
            int up = x + ((y + TextureSize - 1) & (TextureSize - 1)) * TextureSize;
            int down = x + ((y + 1) & (TextureSize - 1)) * TextureSize;

            float dx = (heightMap[right] - heightMap[left]) * preset.NormalStrength;
            float dy = (heightMap[down] - heightMap[up]) * preset.NormalStrength;
            float inverseLength = 1f / MathF.Sqrt(dx * dx + dy * dy + 1f);

            int index = (x + y * TextureSize) * BytesPerPixel;
            normal[index] = ToByte(-dx * inverseLength * 0.5f + 0.5f);
            normal[index + 1] = ToByte(-dy * inverseLength * 0.5f + 0.5f);
            normal[index + 2] = ToByte(inverseLength * 0.5f + 0.5f);
            normal[index + 3] = byte.MaxValue;
        }
    }

    private static MaterialPreset GetPreset(int layer) => layer switch
    {
        1 => new MaterialPreset(0.78f, 0.87f, 0.97f, 0.48f, 0.96f, 0.00f, 0.18f, 5.0f), // snow / ice
        2 => new MaterialPreset(0.52f, 0.36f, 0.20f, 0.88f, 0.91f, 0.00f, 0.34f, 8.0f), // sand / soil
        3 => new MaterialPreset(0.38f, 0.41f, 0.45f, 0.82f, 0.94f, 0.00f, 0.42f, 9.0f), // rock
        4 => new MaterialPreset(0.55f, 0.22f, 0.10f, 0.58f, 0.90f, 0.42f, 0.30f, 7.0f), // oxidized ore
        5 => new MaterialPreset(0.83f, 0.59f, 0.12f, 0.27f, 0.98f, 0.92f, 0.15f, 4.0f), // gold ore
        6 => new MaterialPreset(0.10f, 0.55f, 0.69f, 0.19f, 0.98f, 0.16f, 0.27f, 10.0f), // crystal
        _ => new MaterialPreset(0.44f, 0.46f, 0.49f, 0.90f, 0.96f, 0.00f, 0.10f, 3.0f)
    };

    private static float PeriodicNoise(int x, int y, int cells, int seed)
    {
        float px = x * (cells / (float)TextureSize);
        float py = y * (cells / (float)TextureSize);
        int x0 = (int)MathF.Floor(px);
        int y0 = (int)MathF.Floor(py);
        int x1 = (x0 + 1) % cells;
        int y1 = (y0 + 1) % cells;
        x0 %= cells;
        y0 %= cells;

        float tx = px - MathF.Floor(px);
        float ty = py - MathF.Floor(py);
        tx = tx * tx * (3f - 2f * tx);
        ty = ty * ty * (3f - 2f * ty);

        float a = Lerp(Hash01(x0, y0, seed), Hash01(x1, y0, seed), tx);
        float b = Lerp(Hash01(x0, y1, seed), Hash01(x1, y1, seed), tx);
        return Lerp(a, b, ty);
    }

    private static float Hash01(int x, int y, int seed)
    {
        unchecked
        {
            uint hash = (uint)x * 374761393u +
                        (uint)y * 668265263u +
                        (uint)seed * 2246822519u;
            hash = (hash ^ (hash >> 13)) * 1274126177u;
            hash ^= hash >> 16;
            return (hash & 0x00ffffffu) * (1f / 16777215f);
        }
    }

    private static void DownsampleAlbedo(byte[] source, byte[] destination, int sourceSize)
    {
        int destinationSize = Math.Max(1, sourceSize >> 1);
        for (int y = 0; y < destinationSize; y++)
        for (int x = 0; x < destinationSize; x++)
        {
            int i0 = (x * 2 + y * 2 * sourceSize) * BytesPerPixel;
            int i1 = i0 + BytesPerPixel;
            int i2 = i0 + sourceSize * BytesPerPixel;
            int i3 = i2 + BytesPerPixel;
            int output = (x + y * destinationSize) * BytesPerPixel;

            for (int channel = 0; channel < 3; channel++)
            {
                float linear =
                    SrgbToLinear(source[i0 + channel] * InverseByte) +
                    SrgbToLinear(source[i1 + channel] * InverseByte) +
                    SrgbToLinear(source[i2 + channel] * InverseByte) +
                    SrgbToLinear(source[i3 + channel] * InverseByte);
                destination[output + channel] = ToSrgbByte(linear * 0.25f);
            }

            destination[output + 3] = (byte)(
                (source[i0 + 3] + source[i1 + 3] + source[i2 + 3] + source[i3 + 3] + 2) / 4);
        }
    }

    private static void DownsampleNormal(byte[] source, byte[] destination, int sourceSize)
    {
        int destinationSize = Math.Max(1, sourceSize >> 1);
        for (int y = 0; y < destinationSize; y++)
        for (int x = 0; x < destinationSize; x++)
        {
            int i0 = (x * 2 + y * 2 * sourceSize) * BytesPerPixel;
            int i1 = i0 + BytesPerPixel;
            int i2 = i0 + sourceSize * BytesPerPixel;
            int i3 = i2 + BytesPerPixel;
            int output = (x + y * destinationSize) * BytesPerPixel;

            float nx = DecodeNormal(source[i0]) + DecodeNormal(source[i1]) +
                       DecodeNormal(source[i2]) + DecodeNormal(source[i3]);
            float ny = DecodeNormal(source[i0 + 1]) + DecodeNormal(source[i1 + 1]) +
                       DecodeNormal(source[i2 + 1]) + DecodeNormal(source[i3 + 1]);
            float nz = DecodeNormal(source[i0 + 2]) + DecodeNormal(source[i1 + 2]) +
                       DecodeNormal(source[i2 + 2]) + DecodeNormal(source[i3 + 2]);
            float inverseLength = 1f / MathF.Sqrt(nx * nx + ny * ny + nz * nz);

            destination[output] = ToByte(nx * inverseLength * 0.5f + 0.5f);
            destination[output + 1] = ToByte(ny * inverseLength * 0.5f + 0.5f);
            destination[output + 2] = ToByte(nz * inverseLength * 0.5f + 0.5f);
            destination[output + 3] = byte.MaxValue;
        }
    }

    private static void DownsampleSurface(byte[] source, byte[] destination, int sourceSize)
    {
        int destinationSize = Math.Max(1, sourceSize >> 1);
        for (int y = 0; y < destinationSize; y++)
        for (int x = 0; x < destinationSize; x++)
        {
            int i0 = (x * 2 + y * 2 * sourceSize) * BytesPerPixel;
            int i1 = i0 + BytesPerPixel;
            int i2 = i0 + sourceSize * BytesPerPixel;
            int i3 = i2 + BytesPerPixel;
            int output = (x + y * destinationSize) * BytesPerPixel;

            for (int channel = 0; channel < 4; channel++)
            {
                destination[output + channel] = (byte)(
                    (source[i0 + channel] + source[i1 + channel] +
                     source[i2 + channel] + source[i3 + channel] + 2) / 4);
            }
        }
    }

    private static float DecodeNormal(byte value) => value * (2f / 255f) - 1f;

    private static float SrgbToLinear(float value) =>
        value <= 0.04045f
            ? value / 12.92f
            : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);

    private static float LinearToSrgb(float value)
    {
        value = Math.Clamp(value, 0f, 1f);
        return value <= 0.0031308f
            ? value * 12.92f
            : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
    }

    private static byte ToSrgbByte(float value) => ToByte(LinearToSrgb(value));

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}