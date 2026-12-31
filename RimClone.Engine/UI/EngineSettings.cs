using System.Text.Json;
using System.Text.Json.Serialization;
using Brutal.Numerics;
using RimClone.Camera.Core;
using RimClone.Engine.Terrain;
using RimClone.Engine.WorldEnvironment;

namespace RimClone.Engine.UI;

internal enum EnginePresentMode : byte
{
    AutoLowLatency,
    Mailbox,
    Fifo,
    Immediate
}

internal sealed class EngineSettings
{
    private const int CurrentSchemaVersion = 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public int SchemaVersion { get; set; }

    public int WindowWidth { get; set; } = 1600;
    public int WindowHeight { get; set; } = 900;
    public EnginePresentMode PresentMode { get; set; } = EnginePresentMode.AutoLowLatency;

    public float CameraRotation { get; set; } = 0.45f;
    public float CameraPitch { get; set; } = 0.92f;
    public float CameraDistance { get; set; } = 32f;
    public float CameraMoveSpeed { get; set; } = 60f;
    public float CameraFovDegrees { get; set; } = 47.924976f;
    public float CameraDampingSeconds { get; set; } = 0.20f;
    public float CameraFollowDistance { get; set; } = 12f;
    public bool ShowCameraTool { get; set; }
    public bool ShowJoltTerrainMesh { get; set; }
    public int CameraMode { get; set; }
    public int CameraFollowBodyIndex { get; set; }
    public CameraBookmarkSettings[] CameraBookmarks { get; set; } =
        CameraBookmarkSettings.CreateDefaults();
    public CameraBindings CameraBindings { get; set; } = new();
    public float CameraTargetX { get; set; }
    public float CameraTargetY { get; set; } = 55f;
    public float CameraTargetZ { get; set; }
    public bool AutoRotate { get; set; }
    public bool ShowHorizontalSlice { get; set; }
    public bool ShowTriangleWireframe { get; set; }
    public bool ShowHiddenTriangleEdges { get; set; }
    public int TerrainVisualDiagnosticMode { get; set; }
    public int TerrainLodMaximumLevel { get; set; } = 3;
    public float TerrainLodTargetErrorPixels { get; set; } = 2.5f;
    public int TerrainLodNodesPerFrame { get; set; } = 8;
    public float TerrainLodCaptureBudgetMs { get; set; } = 1.0f;
    public bool TerrainFrustumCulling { get; set; } = true;
    public int TerrainLodWorkerCount { get; set; } = Math.Clamp(Environment.ProcessorCount - 2, 2, 6);
    public bool ShowTerrainEditor { get; set; }
    public bool TerrainEditingEnabled { get; set; }
    public bool ShowTerrainEditMarkers { get; set; } = true;
    public int TerrainBrushIndex { get; set; }
    public float TerrainBrushRadiusMeters { get; set; } = 3f;
    public float TerrainBrushStrength { get; set; } = 4f;
    public ushort TerrainBrushMaterialId { get; set; } = 2;
    public bool ShowFps { get; set; } = true;
    public bool EnableAiVision { get; set; }
    public float AiVisionNoiseIntensity { get; set; } = 0.22f;
    public float AiVisionGridBrightness { get; set; } = 0.35f;
    public float AiVisionContourStrength { get; set; } = 0.55f;
    public float HorizontalSliceHeightMeters { get; set; } = 35f;

    public DateTimeOffset EnvironmentStartUtc { get; set; } = DateTimeOffset.UtcNow;
    public float EnvironmentTimeScale { get; set; } = 60f;
    public float EnvironmentLatitudeDegrees { get; set; } = 45f;
    public float EnvironmentLongitudeDegrees { get; set; }
    public float PlanetRadiusMeters { get; set; } = PlanetRegionFrame.DefaultRadiusMeters;
    public float EnvironmentWindEastMetersPerSecond { get; set; } = 2f;
    public float EnvironmentWindNorthMetersPerSecond { get; set; } = 1f;
    public float EnvironmentTemperatureCelsius { get; set; } = 16f;
    public float EnvironmentRelativeHumidity { get; set; } = 0.55f;
    public float EnvironmentPressureHpa { get; set; } = 1013.25f;
    public float EnvironmentCloudCoverage { get; set; } = 0.20f;
    public float EnvironmentCloudBaseMeters { get; set; } = 900f;
    public float EnvironmentCloudTopMeters { get; set; } = 2400f;
    public float EnvironmentPrecipitationMillimetersPerHour { get; set; }

    public int BaseRockR { get; set; } = 92;
    public int BaseRockG { get; set; } = 96;
    public int BaseRockB { get; set; } = 103;

    public int BackgroundR { get; set; } = 31;
    public int BackgroundG { get; set; } = 35;
    public int BackgroundB { get; set; } = 43;

    [System.Text.Json.Serialization.JsonIgnore]
    public float3 BaseRockColor => new(
        BaseRockR / 255f,
        BaseRockG / 255f,
        BaseRockB / 255f);

    [System.Text.Json.Serialization.JsonIgnore]
    public float4 BackgroundColor => new(
        BackgroundR / 255f,
        BackgroundG / 255f,
        BackgroundB / 255f,
        1f);

    public static EngineSettings Load()
    {
        try
        {
            string path = GetSettingsPath();
            if (!File.Exists(path))
            {
                var defaults = new EngineSettings();
                defaults.Normalize();
                return defaults;
            }

            EngineSettings? settings =
                JsonSerializer.Deserialize<EngineSettings>(File.ReadAllText(path), JsonOptions);

            settings ??= new EngineSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Settings load failed: {error.Message}");
            var defaults = new EngineSettings();
            defaults.Normalize();
            return defaults;
        }
    }

    public void Save()
    {
        try
        {
            Normalize();
            string path = GetSettingsPath();
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            string temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Settings save failed: {error.Message}");
        }
    }

    public void Normalize()
    {
        CameraBindings ??= new CameraBindings();
        CameraBindings.Normalize();
        TerrainVisualDiagnosticMode = Math.Clamp(TerrainVisualDiagnosticMode, 0, 7);

        WindowWidth = Math.Clamp(WindowWidth, 640, 16384);
        WindowHeight = Math.Clamp(WindowHeight, 480, 16384);
        if (PresentMode is not (
            EnginePresentMode.AutoLowLatency or
            EnginePresentMode.Mailbox or
            EnginePresentMode.Fifo or
            EnginePresentMode.Immediate))
            PresentMode = EnginePresentMode.AutoLowLatency;

        if (SchemaVersion < 2)
        {
            CameraRotation = 0.45f;
            CameraPitch = 0.92f;
            CameraDistance = 280f;
            CameraTargetX = 0f;
            CameraTargetY = 55f;
            CameraTargetZ = 0f;
            AutoRotate = false;
            ShowHorizontalSlice = false;
            SchemaVersion = 2;
        }

        if (SchemaVersion < 7)
        {
            CameraRotation = 0.45f;
            CameraPitch = 0.92f;
            CameraDistance = 32f;
            CameraTargetX = 0f;
            CameraTargetY = 22f;
            CameraTargetZ = 0f;
            ShowHorizontalSlice = false;
            HorizontalSliceHeightMeters = 35f;
            SchemaVersion = 7;
        }

        if (SchemaVersion < 8)
        {
            // Start focused on the new central mountain instead of showing
            // the entire 4.6 km world as a nearly flat thumbnail.
            CameraRotation = 0.45f;
            CameraPitch = 0.82f;
            CameraDistance = TerrainWorldData.WorldSizeMeters * 0.78f;
            CameraTargetX = 0f;
            CameraTargetY = 70f;
            CameraTargetZ = 0f;
            SchemaVersion = 8;
        }

        if (SchemaVersion < 9)
        {
            ShowTriangleWireframe = false;
            SchemaVersion = 9;
        }

        if (SchemaVersion < 10)
        {
            ShowTerrainEditor = false;
            TerrainEditingEnabled = false;
            TerrainBrushIndex = 0;
            TerrainBrushRadiusMeters = 3f;
            TerrainBrushStrength = 4f;
            TerrainBrushMaterialId = 2;
            SchemaVersion = 10;
        }

        if (SchemaVersion < 11)
        {
            ShowTerrainEditMarkers = true;
            SchemaVersion = 11;
        }

        if (SchemaVersion < 12)
        {
            // The renderer now shows only the canonical 0.20 m source tiles.
            // Start inside the local source window instead of the old 4.6 km overview zoom.
            CameraRotation = 0.45f;
            CameraPitch = 0.92f;
            CameraDistance = 32f;
            CameraTargetX = 0f;
            CameraTargetY = 55f;
            CameraTargetZ = 0f;
            SchemaVersion = 12;
        }

        if (SchemaVersion < 13)
        {
            // Positive pitch now places the orbit camera above the target.
            // Reset the old below-ground camera distance after the convention change.
            CameraRotation = 0.45f;
            CameraPitch = 0.92f;
            CameraDistance = ShowHorizontalSlice ? 128f : 64f;
            CameraTargetX = 0f;
            CameraTargetY = 55f;
            CameraTargetZ = 0f;
            SchemaVersion = 13;
        }

        if (SchemaVersion < 14)
        {
            TerrainLodMaximumLevel = 3;
            TerrainLodTargetErrorPixels = 1.0f;
            TerrainLodNodesPerFrame = 32;
            TerrainLodCaptureBudgetMs = 2.5f;
            TerrainFrustumCulling = true;
            SchemaVersion = 14;
        }

        if (SchemaVersion < 15)
        {
            TerrainLodWorkerCount = Math.Clamp(Environment.ProcessorCount - 1, 1, 6);
            SchemaVersion = 15;
        }

        if (SchemaVersion < 16)
        {
            // Leave CPU headroom for the render loop, asynchronous selector and OS.
            TerrainLodWorkerCount = Math.Clamp(Environment.ProcessorCount - 2, 2, 6);
            SchemaVersion = 16;
        }

        if (SchemaVersion < 17)
        {
            if (BaseRockR == 92 && BaseRockG == 96 && BaseRockB == 103)
            {
                BaseRockR = 112;
                BaseRockG = 116;
                BaseRockB = 115;
            }

            if (BackgroundR == 31 && BackgroundG == 35 && BackgroundB == 43)
            {
                BackgroundR = 13;
                BackgroundG = 21;
                BackgroundB = 33;
            }

            SchemaVersion = 17;
        }

        if (SchemaVersion < 18)
        {
            EnvironmentStartUtc = DateTimeOffset.UtcNow;
            EnvironmentTimeScale = 60f;
            EnvironmentLatitudeDegrees = 45f;
            EnvironmentLongitudeDegrees = 0f;
            SchemaVersion = 18;
        }

        if (SchemaVersion < 19)
        {
            PlanetRadiusMeters = PlanetRegionFrame.DefaultRadiusMeters;
            SchemaVersion = 19;
        }

        if (SchemaVersion < 21)
        {
            // Diagnostic-safe startup profile: reduce concurrent mesh pressure
            // while keeping the full 3-level camera LOD range available.
            TerrainLodMaximumLevel = 3;
            TerrainLodTargetErrorPixels = 2.5f;
            TerrainLodNodesPerFrame = 8;
            TerrainLodCaptureBudgetMs = 1.0f;
            TerrainFrustumCulling = true;
            TerrainLodWorkerCount = 1;
            SchemaVersion = 20;
        }

        if (SchemaVersion < 22)
        {
            // Restore the production streaming profile. Schema 21 was a
            // diagnostic throttle and must not silently persist as the user's
            // normal runtime configuration.
            TerrainLodMaximumLevel = 3;
            TerrainLodTargetErrorPixels = 1.0f;
            TerrainLodNodesPerFrame = 32;
            TerrainLodCaptureBudgetMs = 2.5f;
            TerrainFrustumCulling = true;
            TerrainLodWorkerCount = Math.Clamp(Environment.ProcessorCount - 2, 2, 6);
            SchemaVersion = 22;
        }

        if (SchemaVersion < 23)
        {
            // Stable MainMesh profile: keep the full LOD range, draw only the
            // camera-visible cover, and keep expensive hidden-edge analysis opt-in.
            TerrainLodMaximumLevel = 3;
            TerrainLodTargetErrorPixels = 2.5f;
            TerrainLodNodesPerFrame = 8;
            TerrainLodCaptureBudgetMs = 1.0f;
            TerrainFrustumCulling = true;
            TerrainLodWorkerCount = Math.Clamp(Environment.ProcessorCount - 2, 2, 6);
            ShowTriangleWireframe = false;
            ShowHiddenTriangleEdges = false;
            SchemaVersion = 23;
        }

        if (SchemaVersion < 24)
        {
            // Sparse Brick exposes SDF diagnostics instead of triangle wireframe.
            // Start with them disabled after upgrading from the old persisted setting.
            ShowTriangleWireframe = false;
            ShowHiddenTriangleEdges = false;
            SchemaVersion = 24;
        }

        if (SchemaVersion < 25)
        {
            TerrainVisualDiagnosticMode = 0;
            SchemaVersion = 25;
        }
        if (SchemaVersion < 26)
        {
            EnableAiVision = false;
            AiVisionNoiseIntensity = 0.22f;
            AiVisionGridBrightness = 0.35f;
            AiVisionContourStrength = 0.55f;
            SchemaVersion = 26;
        }
        if (SchemaVersion < 27)
        {
            CameraFovDegrees = 47.924976f;
            CameraDampingSeconds = 0.20f;
            CameraFollowDistance = 12f;
            ShowCameraTool = false;
            CameraMode = 0;
            CameraFollowBodyIndex = 0;
            CameraBookmarks = CameraBookmarkSettings.CreateDefaults();
            SchemaVersion = 27;
        }

        if (SchemaVersion < 29)
        {
            // Schema 28 used Mailbox as its default even when a surface did not
            // support it. Upgrade that legacy default to the portable auto chain.
            if (PresentMode == EnginePresentMode.Mailbox)
                PresentMode = EnginePresentMode.AutoLowLatency;
            SchemaVersion = 29;
        }

        if (SchemaVersion < 30)
        {
            ShowJoltTerrainMesh = false;
            SchemaVersion = 30;
        }

        if (SchemaVersion < CurrentSchemaVersion)
            SchemaVersion = CurrentSchemaVersion;

        if (!float.IsFinite(CameraRotation))
            CameraRotation = 0.45f;
        if (!float.IsFinite(CameraPitch))
            CameraPitch = 0.92f;
        if (!float.IsFinite(CameraDistance))
            CameraDistance = 32f;
        if (!float.IsFinite(CameraMoveSpeed))
            CameraMoveSpeed = 60f;
        if (!float.IsFinite(CameraFovDegrees))
            CameraFovDegrees = 47.924976f;
        if (!float.IsFinite(CameraDampingSeconds))
            CameraDampingSeconds = 0.20f;
        if (!float.IsFinite(CameraFollowDistance))
            CameraFollowDistance = 12f;
        if (!float.IsFinite(TerrainLodTargetErrorPixels))
            TerrainLodTargetErrorPixels = 1.0f;
        if (!float.IsFinite(TerrainLodCaptureBudgetMs))
            TerrainLodCaptureBudgetMs = 2.5f;
        if (!float.IsFinite(AiVisionNoiseIntensity))
            AiVisionNoiseIntensity = 0.22f;
        if (!float.IsFinite(AiVisionGridBrightness))
            AiVisionGridBrightness = 0.35f;
        if (!float.IsFinite(AiVisionContourStrength))
            AiVisionContourStrength = 0.55f;

        TerrainLodMaximumLevel = Math.Clamp(TerrainLodMaximumLevel, 0, 3);
        TerrainLodTargetErrorPixels = Math.Clamp(TerrainLodTargetErrorPixels, 0.5f, 3f);
        TerrainLodNodesPerFrame = Math.Clamp(TerrainLodNodesPerFrame, 1, 64);
        TerrainLodCaptureBudgetMs = Math.Clamp(TerrainLodCaptureBudgetMs, 0.1f, 8f);
        TerrainLodWorkerCount = Math.Clamp(TerrainLodWorkerCount, 1, 16);
        AiVisionNoiseIntensity = Math.Clamp(AiVisionNoiseIntensity, 0f, 1f);
        AiVisionGridBrightness = Math.Clamp(AiVisionGridBrightness, 0f, 1f);
        AiVisionContourStrength = Math.Clamp(AiVisionContourStrength, 0f, 1f);

        CameraPitch = Math.Clamp(CameraPitch, 0.35f, 1.48f);
        CameraDistance = Math.Clamp(CameraDistance, 18f, 9000f);
        CameraMoveSpeed = Math.Clamp(CameraMoveSpeed, 1f, 2000f);
        CameraFovDegrees = Math.Clamp(CameraFovDegrees, 25f, 110f);
        CameraDampingSeconds = Math.Clamp(CameraDampingSeconds, 0.02f, 1f);
        CameraFollowDistance = Math.Clamp(CameraFollowDistance, 3f, 100f);
        CameraMode = Math.Clamp(CameraMode, 0, 2);
        CameraFollowBodyIndex = Math.Clamp(CameraFollowBodyIndex, 0, 47);

        CameraBookmarks ??= CameraBookmarkSettings.CreateDefaults();
        if (CameraBookmarks.Length != 5 ||
            CameraBookmarks.Any(static bookmark => bookmark is null))
        {
            CameraBookmarks = CameraBookmarkSettings.CreateDefaults();
        }
        foreach (CameraBookmarkSettings bookmark in CameraBookmarks)
        {
            if (!float.IsFinite(bookmark.Yaw)) bookmark.Yaw = 0.45f;
            if (!float.IsFinite(bookmark.Pitch)) bookmark.Pitch = 0.92f;
            if (!float.IsFinite(bookmark.Distance)) bookmark.Distance = 240f;
            if (!float.IsFinite(bookmark.TargetX)) bookmark.TargetX = 0f;
            if (!float.IsFinite(bookmark.TargetY)) bookmark.TargetY = 55f;
            if (!float.IsFinite(bookmark.TargetZ)) bookmark.TargetZ = 0f;
            bookmark.Pitch = Math.Clamp(bookmark.Pitch, 0.35f, 1.48f);
            bookmark.Distance = Math.Clamp(bookmark.Distance, 2f, 9000f);
            bookmark.TargetX = Math.Clamp(bookmark.TargetX, -TerrainWorldData.WorldHalfSizeMeters, TerrainWorldData.WorldHalfSizeMeters);
            bookmark.TargetY = Math.Clamp(bookmark.TargetY, -50f, TerrainWorldData.WorldHeightMeters);
            bookmark.TargetZ = Math.Clamp(bookmark.TargetZ, -TerrainWorldData.WorldHalfSizeMeters, TerrainWorldData.WorldHalfSizeMeters);
            if (string.IsNullOrWhiteSpace(bookmark.Name))
                bookmark.Name = "Пользовательская точка";
        }

        if (!float.IsFinite(CameraTargetX))
            CameraTargetX = 0f;
        if (!float.IsFinite(CameraTargetY))
            CameraTargetY = 22f;
        if (!float.IsFinite(CameraTargetZ))
            CameraTargetZ = 0f;
        if (!float.IsFinite(HorizontalSliceHeightMeters))
            HorizontalSliceHeightMeters = 35f;

        EnvironmentStartUtc = EnvironmentStartUtc.ToUniversalTime();
        if (!float.IsFinite(EnvironmentTimeScale))
            EnvironmentTimeScale = 60f;
        if (!float.IsFinite(EnvironmentLatitudeDegrees))
            EnvironmentLatitudeDegrees = 45f;
        if (!float.IsFinite(EnvironmentLongitudeDegrees))
            EnvironmentLongitudeDegrees = 0f;
        if (!float.IsFinite(PlanetRadiusMeters))
            PlanetRadiusMeters = PlanetRegionFrame.DefaultRadiusMeters;
        if (!float.IsFinite(EnvironmentWindEastMetersPerSecond))
            EnvironmentWindEastMetersPerSecond = 2f;
        if (!float.IsFinite(EnvironmentWindNorthMetersPerSecond))
            EnvironmentWindNorthMetersPerSecond = 1f;
        if (!float.IsFinite(EnvironmentTemperatureCelsius))
            EnvironmentTemperatureCelsius = 16f;
        if (!float.IsFinite(EnvironmentRelativeHumidity))
            EnvironmentRelativeHumidity = 0.55f;
        if (!float.IsFinite(EnvironmentPressureHpa))
            EnvironmentPressureHpa = 1013.25f;
        if (!float.IsFinite(EnvironmentCloudCoverage))
            EnvironmentCloudCoverage = 0.20f;
        if (!float.IsFinite(EnvironmentCloudBaseMeters))
            EnvironmentCloudBaseMeters = 900f;
        if (!float.IsFinite(EnvironmentCloudTopMeters))
            EnvironmentCloudTopMeters = 2400f;
        if (!float.IsFinite(EnvironmentPrecipitationMillimetersPerHour))
            EnvironmentPrecipitationMillimetersPerHour = 0f;

        EnvironmentTimeScale = Math.Clamp(EnvironmentTimeScale, 0f, 3600f);
        EnvironmentLatitudeDegrees = Math.Clamp(EnvironmentLatitudeDegrees, -89.9f, 89.9f);
        EnvironmentLongitudeDegrees = Math.Clamp(EnvironmentLongitudeDegrees, -180f, 180f);
        PlanetRadiusMeters = Math.Clamp(PlanetRadiusMeters, 100_000f, 100_000_000f);
        EnvironmentWindEastMetersPerSecond =
            Math.Clamp(EnvironmentWindEastMetersPerSecond, -80f, 80f);
        EnvironmentWindNorthMetersPerSecond =
            Math.Clamp(EnvironmentWindNorthMetersPerSecond, -80f, 80f);
        EnvironmentTemperatureCelsius =
            Math.Clamp(EnvironmentTemperatureCelsius, -80f, 60f);
        EnvironmentRelativeHumidity = Math.Clamp(EnvironmentRelativeHumidity, 0f, 1f);
        EnvironmentPressureHpa = Math.Clamp(EnvironmentPressureHpa, 800f, 1100f);
        EnvironmentCloudCoverage = Math.Clamp(EnvironmentCloudCoverage, 0f, 1f);
        EnvironmentCloudBaseMeters = Math.Clamp(EnvironmentCloudBaseMeters, 100f, 12000f);
        EnvironmentCloudTopMeters = Math.Clamp(
            EnvironmentCloudTopMeters,
            EnvironmentCloudBaseMeters + 50f,
            16000f);
        EnvironmentPrecipitationMillimetersPerHour =
            Math.Clamp(EnvironmentPrecipitationMillimetersPerHour, 0f, 250f);

        HorizontalSliceHeightMeters = Math.Clamp(
            HorizontalSliceHeightMeters,
            0f,
            TerrainWorldData.WorldHeightMeters);

        CameraTargetX = Math.Clamp(
            CameraTargetX,
            -TerrainWorldData.WorldHalfSizeMeters,
            TerrainWorldData.WorldHalfSizeMeters);
        CameraTargetY = Math.Clamp(CameraTargetY, -50f, 100f);
        CameraTargetZ = Math.Clamp(
            CameraTargetZ,
            -TerrainWorldData.WorldHalfSizeMeters,
            TerrainWorldData.WorldHalfSizeMeters);

        BaseRockR = Math.Clamp(BaseRockR, 0, 255);
        BaseRockG = Math.Clamp(BaseRockG, 0, 255);
        BaseRockB = Math.Clamp(BaseRockB, 0, 255);

        BackgroundR = Math.Clamp(BackgroundR, 0, 255);
        BackgroundG = Math.Clamp(BackgroundG, 0, 255);
        BackgroundB = Math.Clamp(BackgroundB, 0, 255);

        TerrainBrushIndex = Math.Clamp(TerrainBrushIndex, 0, TerrainBrushCatalog.All.Length - 1);
        if (!float.IsFinite(TerrainBrushRadiusMeters))
            TerrainBrushRadiusMeters = 3f;
        if (!float.IsFinite(TerrainBrushStrength))
            TerrainBrushStrength = 4f;
        TerrainBrushRadiusMeters = Math.Clamp(
            TerrainBrushRadiusMeters,
            TerrainGrid.SampleSpacingMeters * 0.5f,
            6f);
        TerrainBrushStrength = Math.Clamp(TerrainBrushStrength, 0.1f, 20f);
        if (TerrainBrushMaterialId is < 1 or > 3)
            TerrainBrushMaterialId = 2;
    }

    private static string GetSettingsPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = AppContext.BaseDirectory;

        return Path.Combine(root, "RimClone", "engine-settings.json");
    }
}


internal sealed class CameraBookmarkSettings
{
    public string Name { get; set; } = "Пользовательская точка";
    public bool IsSaved { get; set; }
    public float Yaw { get; set; } = 0.45f;
    public float Pitch { get; set; } = 0.92f;
    public float Distance { get; set; } = 240f;
    public float TargetX { get; set; }
    public float TargetY { get; set; } = 55f;
    public float TargetZ { get; set; }

    public static CameraBookmarkSettings[] CreateDefaults() =>
    [
        new()
        {
            Name = "Центральная гора",
            IsSaved = true,
            Yaw = -0.65f,
            Pitch = 0.82f,
            Distance = 300f,
            TargetX = 0f,
            TargetY = 55f,
            TargetZ = 0f
        },
        new()
        {
            Name = "Вулканический кратер",
            IsSaved = true,
            Yaw = -0.75f,
            Pitch = 0.78f,
            Distance = 260f,
            TargetX = -1567f,
            TargetY = 38f,
            TargetZ = 1106f
        },
        new()
        {
            Name = "Mesa / полигон",
            IsSaved = true,
            Yaw = -0.45f,
            Pitch = 0.88f,
            Distance = 220f,
            TargetX = -1290f,
            TargetY = 46f,
            TargetZ = -1014f
        },
        new()
        {
            Name = "Вид с высоты",
            IsSaved = true,
            Yaw = -0.65f,
            Pitch = 1.34f,
            Distance = 1800f,
            TargetX = 0f,
            TargetY = 40f,
            TargetZ = 0f
        },
        new()
        {
            Name = "Пользовательская точка",
            IsSaved = false
        }
    ];
}