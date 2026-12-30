using Brutal.StbApi;
using RimClone.Engine.Simulation;

namespace RimClone.Engine.Graphics;

internal readonly record struct EntityPbrTextureSet(
    byte[] BaseColor,
    byte[] Normal,
    byte[] MetallicRoughness,
    byte[] Emissive,
    int LayerCount)
{
    public long TotalBytes =>
        (long)BaseColor.Length + Normal.Length + MetallicRoughness.Length + Emissive.Length;
}

/// <summary>
/// Converts glTF compressed texture images into four immutable 2D texture arrays.
/// Layer zero is the procedural-material fallback; imported mesh i uses layer i+1.
/// </summary>
internal static class EntityPbrTextureGenerator
{
    public const int TextureSize = 256;
    public const int BytesPerPixel = 4;
    public const int BytesPerLayer = TextureSize * TextureSize * BytesPerPixel;

    public static EntityPbrTextureSet Build(IReadOnlyList<EntityMeshAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        int layers = checked(assets.Count + 1);
        int bytes = checked(layers * BytesPerLayer);

        var baseColor = new byte[bytes];
        var normal = new byte[bytes];
        var metallicRoughness = new byte[bytes];
        var emissive = new byte[bytes];

        for (int layer = 0; layer < layers; layer++)
        {
            int offset = checked(layer * BytesPerLayer);
            Span<byte> baseSlice = baseColor.AsSpan(offset, BytesPerLayer);
            Span<byte> normalSlice = normal.AsSpan(offset, BytesPerLayer);
            Span<byte> surfaceSlice = metallicRoughness.AsSpan(offset, BytesPerLayer);
            Span<byte> emissiveSlice = emissive.AsSpan(offset, BytesPerLayer);

            Fill(baseSlice, 255, 255, 255, 255);
            Fill(normalSlice, 128, 128, 255, 255);
            // glTF metallic-roughness uses G=roughness and B=metallic.
            Fill(surfaceSlice, 255, 255, 255, 255);
            Fill(emissiveSlice, 255, 255, 255, 255);

            if (layer == 0)
                continue;

            EntityPbrMaterial material = assets[layer - 1].Material;
            DecodeInto(material.BaseColorTexture, baseSlice);
            DecodeInto(material.NormalTexture, normalSlice);
            DecodeInto(material.MetallicRoughnessTexture, surfaceSlice);
            DecodeInto(material.EmissiveTexture, emissiveSlice);
        }

        return new EntityPbrTextureSet(
            baseColor,
            normal,
            metallicRoughness,
            emissive,
            layers);
    }

    private static void Fill(Span<byte> destination, byte r, byte g, byte b, byte a)
    {
        for (int i = 0; i < destination.Length; i += BytesPerPixel)
        {
            destination[i] = r;
            destination[i + 1] = g;
            destination[i + 2] = b;
            destination[i + 3] = a;
        }
    }

    private static void DecodeInto(byte[]? encoded, Span<byte> destination)
    {
        if (encoded is null || encoded.Length == 0)
            return;

        try
        {
            using StbImage8 image = Stb.LoadFromMemory(encoded, 4);
            if (image.IsNull() || image.Width <= 0 || image.Height <= 0)
                return;

            Span<byte> source = image.AsSpan();
            int sourceWidth = image.Width;
            int sourceHeight = image.Height;
            int destinationIndex = 0;

            // Nearest sampling is deterministic, allocation-free and sufficient
            // for the first fixed-size material atlas. GPU filtering handles the
            // final pixel footprint; source maps are never re-uploaded per frame.
            for (int y = 0; y < TextureSize; y++)
            {
                int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / TextureSize);
                int sourceRow = sourceY * sourceWidth * BytesPerPixel;
                for (int x = 0; x < TextureSize; x++)
                {
                    int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / TextureSize);
                    int sourceIndex = sourceRow + sourceX * BytesPerPixel;
                    destination[destinationIndex++] = source[sourceIndex];
                    destination[destinationIndex++] = source[sourceIndex + 1];
                    destination[destinationIndex++] = source[sourceIndex + 2];
                    destination[destinationIndex++] = source[sourceIndex + 3];
                }
            }
        }
        catch
        {
            // A corrupt or unsupported optional texture falls back to a valid
            // neutral channel; it must not break the main render pipeline.
        }
    }
}
