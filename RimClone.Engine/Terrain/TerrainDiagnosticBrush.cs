using System.Numerics;

namespace RimClone.Engine.Terrain;

internal enum TerrainDiagnosticBrushKind : byte
{
    Density,
    Gradient,
    PageTable
}

internal sealed class TerrainDiagnosticBrush(TerrainDiagnosticBrushKind kind) : ITerrainDiagnosticBrush
{
    public string Name => kind switch
    {
        TerrainDiagnosticBrushKind.Density => "Пробник плотности",
        TerrainDiagnosticBrushKind.Gradient => "Пробник нормали",
        TerrainDiagnosticBrushKind.PageTable => "Пробник GPU-страниц",
        _ => "Пробник"
    };

    public string Description => kind switch
    {
        TerrainDiagnosticBrushKind.Density =>
            "Неразрушающая проба: сравнивает исходную плотность 1 м и обзорную 4 м, знаки и диапазон вокруг точки.",
        TerrainDiagnosticBrushKind.Gradient =>
            "Неразрушающая проба: сравнивает градиент и нормаль исходного поля 1 м и рендерного поля 4 м.",
        TerrainDiagnosticBrushKind.PageTable =>
            "Неразрушающая проба: показывает состояние GPU-страницы под курсором и соседних 26 страниц.",
        _ => "Неразрушающая диагностика террейна."
    };

    public TerrainLodFastEditMode FastLodMode => TerrainLodFastEditMode.Paint;

    // Diagnostic tools are intercepted by TerrainEditorController and never queued as world edits.
    public TerrainSampleBounds Apply(TerrainWorldData world, in TerrainBrushStroke stroke) =>
        TerrainSampleBounds.Empty;

    public string Inspect(
        TerrainDensitySnapshot source,
        TerrainVolumeBenchSnapshot? volume,
        in TerrainBrushStroke stroke)
    {
        ArgumentNullException.ThrowIfNull(source);
        return kind switch
        {
            TerrainDiagnosticBrushKind.Density => InspectDensity(source, volume, stroke),
            TerrainDiagnosticBrushKind.Gradient => InspectGradient(source, volume, stroke),
            TerrainDiagnosticBrushKind.PageTable => InspectPages(source, volume, stroke),
            _ => "probe=unknown"
        };
    }

    private static string InspectDensity(
        TerrainDensitySnapshot source, TerrainVolumeBenchSnapshot? volume,
        in TerrainBrushStroke stroke)
    {
        Vector3 grid = (stroke.Center - source.OriginMeters) / TerrainGrid.SampleSpacingMeters;
        int cx = (int)MathF.Round(grid.X);
        int cy = (int)MathF.Round(grid.Y);
        int cz = (int)MathF.Round(grid.Z);
        int radius = Math.Clamp((int)MathF.Ceiling(stroke.RadiusMeters), 1, 6);

        float minimum = float.PositiveInfinity;
        float maximum = float.NegativeInfinity;
        double sum = 0d;
        int count = 0, solid = 0, air = 0, nearSurface = 0;
        int radiusSquared = radius * radius;

        for (int z = -radius; z <= radius; z++)
        for (int y = -radius; y <= radius; y++)
        for (int x = -radius; x <= radius; x++)
        {
            if (x * x + y * y + z * z > radiusSquared)
                continue;
            float value = source.GetDensity(cx + x, cy + y, cz + z);
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
            sum += value;
            count++;
            if (value > 0f) solid++; else air++;
            if (MathF.Abs(value) <= 0.25f) nearSurface++;
        }

        float density1m = SampleDensity(source, stroke.Center, 1);
        float density4m = SampleDensity(source, stroke.Center, TerrainVolumeBenchSnapshot.SampleStride);
        short quantized = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(density4m);
        float decoded = TerrainVolumeBenchSnapshot.DecodeSignedDistance(quantized);
        float unclampedSignedDistance = -density4m;
        float q8Input = Math.Clamp(
            unclampedSignedDistance,
            -TerrainVolumeBenchSnapshot.DistanceBandMeters,
            TerrainVolumeBenchSnapshot.DistanceBandMeters);
        float q8Error = decoded - q8Input;
        ushort material = source.GetMaterialId(cx, cy, cz, density1m > 0f);
        ushort flags = source.GetFlags(cx, cy, cz);

        return
            $"probe=density sourceV={source.Version} renderV={volume?.SourceVersion ?? -1} " +
            $"pos={Format(stroke.Center)} grid=({cx},{cy},{cz}) r={radius}m n={count} " +
            $"range=[{minimum:0.###}..{maximum:0.###}] avg={sum / Math.Max(1, count):0.###} " +
            $"solid={solid} air={air} nearZero={nearSurface} " +
            $"density1m={density1m:0.###} density4m={density4m:0.###} delta={density1m - density4m:0.###} " +
            $"gpuSdfQ8={quantized} gpuSdf={decoded:0.###} q8Input={q8Input:0.###} " +
            $"q8Error={q8Error:0.000000} q8Step={1f / TerrainGrid.DensityQuantization:0.000000} " +
            $"material={material} flags={flags} " +
            DescribePage(volume, stroke.Center);
    }

    private static string InspectGradient(
        TerrainDensitySnapshot source, TerrainVolumeBenchSnapshot? volume,
        in TerrainBrushStroke stroke)
    {
        Vector3 gradient1m = SampleGradient(source, stroke.Center, 1);
        Vector3 gradient4m = SampleGradient(source, stroke.Center, TerrainVolumeBenchSnapshot.SampleStride);
        Vector3 normal1m = NormalizeOrZero(gradient1m);
        Vector3 normal4m = NormalizeOrZero(gradient4m);
        float dot = Math.Clamp(Vector3.Dot(normal1m, normal4m), -1f, 1f);
        float angle = normal1m.LengthSquared() < 1e-8f || normal4m.LengthSquared() < 1e-8f
            ? -1f
            : MathF.Acos(dot) * (180f / MathF.PI);
        float density1m = SampleDensity(source, stroke.Center, 1);
        float density4m = SampleDensity(source, stroke.Center, TerrainVolumeBenchSnapshot.SampleStride);

        return
            $"probe=gradient sourceV={source.Version} renderV={volume?.SourceVersion ?? -1} " +
            $"pos={Format(stroke.Center)} density1m={density1m:0.###} density4m={density4m:0.###} " +
            $"grad1m={Format(gradient1m)} len1m={gradient1m.Length():0.###} normal1m={Format(normal1m)} " +
            $"grad4m={Format(gradient4m)} len4m={gradient4m.Length():0.###} normal4m={Format(normal4m)} " +
            $"normalAngleDeg={angle:0.###} {DescribePage(volume, stroke.Center)}";
    }

    private static string InspectPages(
        TerrainDensitySnapshot source, TerrainVolumeBenchSnapshot? volume,
        in TerrainBrushStroke stroke)
    {
        float density1m = SampleDensity(source, stroke.Center, 1);
        float density4m = SampleDensity(source, stroke.Center, TerrainVolumeBenchSnapshot.SampleStride);
        Vector3 grid = (stroke.Center - source.OriginMeters) /
                       (TerrainGrid.SampleSpacingMeters * TerrainVolumeBenchSnapshot.SampleStride);
        int baseX = (int)MathF.Floor(grid.X);
        int baseY = (int)MathF.Floor(grid.Y);
        int baseZ = (int)MathF.Floor(grid.Z);
        Span<ushort> cornerMaterials = stackalloc ushort[8];
        int zeroMaterialCorners = 0;
        int projectedMaterialCorners = 0;
        int saturatedQ8Corners = 0;
        int inBoundsCorners = 0;

        for (int corner = 0; corner < 8; corner++)
        {
            int x = (baseX + (corner & 1)) * TerrainVolumeBenchSnapshot.SampleStride;
            int y = (baseY + ((corner >> 1) & 1)) * TerrainVolumeBenchSnapshot.SampleStride;
            int z = (baseZ + ((corner >> 2) & 1)) * TerrainVolumeBenchSnapshot.SampleStride;
            bool inBounds =
                (uint)x < (uint)source.WidthSamples &&
                (uint)y < (uint)source.HeightSamples &&
                (uint)z < (uint)source.DepthSamples;
            float density = source.GetDensity(x, y, z);
            cornerMaterials[corner] = source.GetMaterialId(
                x, y, z, density > 0f, out bool projected);

            if (!inBounds)
                continue;

            inBoundsCorners++;
            if (cornerMaterials[corner] == 0)
                zeroMaterialCorners++;
            if (projected)
                projectedMaterialCorners++;
            short q8 = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(density);
            if (Math.Abs((int)q8) == TerrainVolumeBenchSnapshot.DistanceBandQ8)
                saturatedQ8Corners++;
        }

        int centerX = Math.Clamp((int)MathF.Round(grid.X), 0,
            (source.WidthSamples - 1) / TerrainVolumeBenchSnapshot.SampleStride) *
            TerrainVolumeBenchSnapshot.SampleStride;
        int centerY = Math.Clamp((int)MathF.Round(grid.Y), 0,
            (source.HeightSamples - 1) / TerrainVolumeBenchSnapshot.SampleStride) *
            TerrainVolumeBenchSnapshot.SampleStride;
        int centerZ = Math.Clamp((int)MathF.Round(grid.Z), 0,
            (source.DepthSamples - 1) / TerrainVolumeBenchSnapshot.SampleStride) *
            TerrainVolumeBenchSnapshot.SampleStride;
        float centerDensity = source.GetDensity(centerX, centerY, centerZ);
        ushort surfaceMaterial = source.GetMaterialId(
            centerX, centerY, centerZ, centerDensity > 0f, out bool centerProjected);

        return
            $"probe=pages sourceV={source.Version} renderV={volume?.SourceVersion ?? -1} " +
            $"pos={Format(stroke.Center)} density1m={density1m:0.###} density4m={density4m:0.###} " +
            $"cornerOrigin=({baseX},{baseY},{baseZ}) materialCorners=[{string.Join(",", cornerMaterials.ToArray())}] " +
            $"inBoundsCorners={inBoundsCorners} materialZeroCorners={zeroMaterialCorners} " +
            $"materialProjectedCorners={projectedMaterialCorners} q8SaturatedCorners={saturatedQ8Corners} " +
            $"surfaceMaterial={surfaceMaterial} surfaceProjected={centerProjected} " +
            DescribePage(volume, stroke.Center);
    }

    private static string DescribePage(TerrainVolumeBenchSnapshot? volume, Vector3 position)
    {
        if (volume is null)
            return "gpuPage=unavailable";

        Vector3 samplePosition = (position - volume.BoundsMin) / TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        int sx = (int)MathF.Floor(samplePosition.X);
        int sy = (int)MathF.Floor(samplePosition.Y);
        int sz = (int)MathF.Floor(samplePosition.Z);
        if ((uint)sx >= TerrainVolumeBenchSnapshot.SampleCountX ||
            (uint)sy >= TerrainVolumeBenchSnapshot.SampleCountY ||
            (uint)sz >= TerrainVolumeBenchSnapshot.SampleCountZ)
            return $"gpuPage=outside sample=({sx},{sy},{sz})";

        int px = sx / TerrainVolumeBenchSnapshot.BrickSize;
        int py = sy / TerrainVolumeBenchSnapshot.BrickSize;
        int pz = sz / TerrainVolumeBenchSnapshot.BrickSize;
        uint entry = volume.PageTable[TerrainVolumeBenchSnapshot.PageTableIndex(px, py, pz)];
        int resident = 0, solid = 0, air = 0, outside = 0, invalid = 0;

        for (int z = -1; z <= 1; z++)
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            int nx = px + x, ny = py + y, nz = pz + z;
            if ((uint)nx >= TerrainVolumeBenchSnapshot.PageCountX ||
                (uint)ny >= TerrainVolumeBenchSnapshot.PageCountY ||
                (uint)nz >= TerrainVolumeBenchSnapshot.PageCountZ)
            {
                outside++;
                continue;
            }

            uint neighbour = volume.PageTable[TerrainVolumeBenchSnapshot.PageTableIndex(nx, ny, nz)];
            if (neighbour < volume.Tiles.Length) resident++;
            else if (neighbour == TerrainVolumeBenchSnapshot.SolidPageIndex) solid++;
            else if (neighbour == TerrainVolumeBenchSnapshot.AirPageIndex) air++;
            else invalid++;
        }

        string state = entry < volume.Tiles.Length ? "resident" :
            entry == TerrainVolumeBenchSnapshot.SolidPageIndex ? "solid" :
            entry == TerrainVolumeBenchSnapshot.AirPageIndex ? "air" : "invalid";
        string brick = entry < volume.Tiles.Length ? $"brick={entry}" : "brick=none";
        return
            $"gpuPage=({px},{py},{pz}) state={state} entry={entry} {brick} sample=({sx},{sy},{sz}) " +
            $"neighbours27=(resident:{resident},solid:{solid},air:{air},outside:{outside},invalid:{invalid})";
    }

    private static float SampleDensity(TerrainDensitySnapshot source, Vector3 position, int stride)
    {
        float spacing = TerrainGrid.SampleSpacingMeters * stride;
        Vector3 grid = (position - source.OriginMeters) / spacing;
        int x0 = (int)MathF.Floor(grid.X), y0 = (int)MathF.Floor(grid.Y), z0 = (int)MathF.Floor(grid.Z);
        float tx = grid.X - x0, ty = grid.Y - y0, tz = grid.Z - z0;

        float v000 = source.GetDensity(x0 * stride, y0 * stride, z0 * stride);
        float v100 = source.GetDensity((x0 + 1) * stride, y0 * stride, z0 * stride);
        float v010 = source.GetDensity(x0 * stride, (y0 + 1) * stride, z0 * stride);
        float v110 = source.GetDensity((x0 + 1) * stride, (y0 + 1) * stride, z0 * stride);
        float v001 = source.GetDensity(x0 * stride, y0 * stride, (z0 + 1) * stride);
        float v101 = source.GetDensity((x0 + 1) * stride, y0 * stride, (z0 + 1) * stride);
        float v011 = source.GetDensity(x0 * stride, (y0 + 1) * stride, (z0 + 1) * stride);
        float v111 = source.GetDensity((x0 + 1) * stride, (y0 + 1) * stride, (z0 + 1) * stride);

        float z0Value = Lerp(Lerp(v000, v100, tx), Lerp(v010, v110, tx), ty);
        float z1Value = Lerp(Lerp(v001, v101, tx), Lerp(v011, v111, tx), ty);
        return Lerp(z0Value, z1Value, tz);
    }

    private static Vector3 SampleGradient(TerrainDensitySnapshot source, Vector3 position, int stride)
    {
        float step = TerrainGrid.SampleSpacingMeters * stride;
        return new Vector3(
            SampleDensity(source, position - Vector3.UnitX * step, stride) - SampleDensity(source, position + Vector3.UnitX * step, stride),
            SampleDensity(source, position - Vector3.UnitY * step, stride) - SampleDensity(source, position + Vector3.UnitY * step, stride),
            SampleDensity(source, position - Vector3.UnitZ * step, stride) - SampleDensity(source, position + Vector3.UnitZ * step, stride)) / (2f * step);
    }

    private static Vector3 NormalizeOrZero(Vector3 value) =>
        value.LengthSquared() > 1e-12f ? Vector3.Normalize(value) : Vector3.Zero;

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static string Format(Vector3 value) =>
        $"({value.X:0.###},{value.Y:0.###},{value.Z:0.###})";
}
