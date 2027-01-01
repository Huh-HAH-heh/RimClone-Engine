using System.Numerics;

using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;

using RimClone.Camera.Core;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Gameplay;
using RimClone.Engine.Characters;
using RimClone.Engine.WorldEnvironment;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Simulation;
using RimClone.Engine.Graphics;
using RimClone.Engine.Input;
using RimClone.Engine.Navigation;
using RimClone.Engine.Terrain;
using RimClone.Engine.UI;

internal static class Program
{
    private static bool _showPlanetCompass = true;

    private static Quaternion RotationFromUp(Vector3 normal)
    {
        float dot = Math.Clamp(Vector3.Dot(Vector3.UnitY, normal), -1f, 1f);
        if (dot > 0.99999f)
            return Quaternion.Identity;
        if (dot < -0.99999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);

        Vector3 axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, normal));
        return Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
    }

    private static float GetCameraHeightAboveSdf(
        TerrainWorldData world,
        Vector3 cameraPosition)
    {
        const float spacing = TerrainGrid.SampleSpacingMeters;
        Vector3 origin = world.OriginMeters;
        int x = (int)MathF.Round((cameraPosition.X - origin.X) / spacing);
        int z = (int)MathF.Round((cameraPosition.Z - origin.Z) / spacing);
        if ((uint)x >= (uint)world.WidthSamples ||
            (uint)z >= (uint)world.DepthSamples)
            return float.NaN;

        int startY = Math.Clamp(
            (int)MathF.Floor((cameraPosition.Y - origin.Y) / spacing),
            0,
            world.HeightSamples - 2);
        for (int y = startY; y >= 0; y--)
        {
            float lower = world.GetDensity(x, y, z);
            float upper = world.GetDensity(x, y + 1, z);
            if (lower <= 0f || upper > 0f)
                continue;

            float t = lower / (lower - upper);
            float surfaceHeight = origin.Y + (y + t) * spacing;
            return cameraPosition.Y - surfaceHeight;
        }

        return float.NaN;
    }

    private static void SelectTerrainDiagnosticMode(
        EngineSettings settings,
        int mode,
        string label)
    {
        bool selected = settings.TerrainVisualDiagnosticMode == mode;
        if (ImGui.Selectable(label, selected))
            settings.TerrainVisualDiagnosticMode = mode;
        if (selected)
            ImGui.SetItemDefaultFocus();
    }

    private static void DrawPlanetCompass(
        int2 viewportSize,
        float cameraYaw,
        Vector3 cameraTarget,
        in EnvironmentFrameState environment)
    {
        PlanetGeographicCoordinates cameraCoordinates =
            environment.RegionFrame.CoordinatesAt(cameraTarget);

        float maxWidth = Math.Max(1f, viewportSize.X - 32f);
        float maxHeight = Math.Max(1f, viewportSize.Y - 32f);
        float desiredWidth = Math.Min(310f, maxWidth);
        ImGui.SetNextWindowPos(
            new float2(Math.Max(16f, viewportSize.X - desiredWidth - 16f), 16f),
            ImGuiCond.Always);
        ImGui.SetNextWindowSize(
            new float2(desiredWidth, Math.Min(190f, maxHeight)),
            ImGuiCond.Always);
        ImGui.SetNextWindowSizeConstraints(
            new float2(Math.Min(190f, maxWidth), Math.Min(120f, maxHeight)),
            new float2(maxWidth, maxHeight));

        if (ImGui.Begin(
                "Компас и Солнце"u8,
                ref _showPlanetCompass,
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        {
            ImGui.PushTextWrapPos(0f);
            float cameraHeading = PlanetCompass.CameraHeadingDegrees(cameraYaw);
            ImGui.Text("СЕВЕР ↑ (+Z)        ВОСТОК → (+X)"u8);
            ImGui.Separator();
            ImGui.Text(
                $"Камера: {PlanetCompass.CardinalName(cameraHeading)}  {cameraHeading:000.0}°");
            ImGui.Text(
                $"Солнце: {PlanetCompass.CardinalName(environment.Sun.AzimuthDegrees)}  " +
                $"{environment.Sun.AzimuthDegrees:000.0}°");
            ImGui.Text(
                $"Высота Солнца: {environment.Sun.ElevationRadians * (180f / MathF.PI):0.0}°");
            ImGui.Text(
                $"Позиция: {cameraCoordinates.LatitudeDegrees:0.000}°, " +
                $"{cameraCoordinates.LongitudeDegrees:0.000}°");
            ImGui.Text(
                $"Центр региона: {environment.RegionFrame.LatitudeDegrees:0.000}°, " +
                $"{environment.RegionFrame.LongitudeDegrees:0.000}°");
            ImGui.Text(
                $"Радиус: {environment.RegionFrame.RadiusMeters / 1000f:0.0} км | " +
                $"{environment.UtcTime:HH:mm:ss} UTC");
            ImGui.PopTextWrapPos();
        }
        ImGui.End();
    }


    private static readonly int[] PhysicsBoxEdges =
    [
        0, 1, 1, 2, 2, 3, 3, 0,
        4, 5, 5, 6, 6, 7, 7, 4,
        0, 4, 1, 5, 2, 6, 3, 7
    ];

    private static void DrawTerrainPhysicsDiagnostics(
        TerrainPhysicsWorld physics,
        in CameraState camera,
        int2 viewportSize,
        float cameraFovDegrees)
    {
        ImGui.SetNextWindowPos(new float2(16f, 190f), ImGuiCond.Always);
        if (ImGui.Begin(
                "Физика террейна"u8,
                ImGuiWindowFlags.NoDecoration |
                ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.AlwaysAutoResize |
                ImGuiWindowFlags.NoNav))
        {
            ImGui.Text($"Jolt | гравитация {physics.Gravity.Y:0.00} м/с²");
            ImGui.Text($"Физические чанки: {physics.ActiveTerrainChunkCount} активных / {physics.ActiveRegionChunkCount} в окне");
            ImGui.Text($"Очередь коллайдеров: {physics.PendingTerrainChunkCount}");
            ImGui.Text($"Тестовые тела: {physics.DynamicBodyCount}");
            ImGui.Text("B / Drop Test Cube — куб 2×2×2 м, сброс +12 м над Sandbox Target");
        }
        ImGui.End();

        Span<TerrainPhysicsDebugBody> bodies = stackalloc TerrainPhysicsDebugBody[64];
        int count = physics.CopyDebugBodies(bodies);
        // Keep the world marker below ImGui windows so it never draws over buttons.
        ImDrawListPtr drawList = ImGui.GetBackgroundDrawList();
        Vector2 viewport = new(Math.Max(1, viewportSize.X), Math.Max(1, viewportSize.Y));

        for (int i = 0; i < count; i++)
        {
            TerrainPhysicsDebugBody body = bodies[i];
            if (!TryProjectPhysicsPoint(body.Position, camera, viewport, cameraFovDegrees, out Vector2 center))
                continue;

            if (body.Shape == TerrainPhysicsTestShape.Sphere)
            {
                Vector3 right = new(MathF.Cos(camera.Yaw), 0f, MathF.Sin(camera.Yaw));
                Vector3 up = Vector3.UnitY;
                Vector2 edgeX = default;
                Vector2 edgeY = default;
                bool projected = TryProjectPhysicsPoint(
                                     body.Position + right * body.HalfExtent.X,
                                     camera, viewport, cameraFovDegrees, out edgeX) &&
                                 TryProjectPhysicsPoint(
                                     body.Position + up * body.HalfExtent.Y,
                                     camera, viewport, cameraFovDegrees, out edgeY);
                if (!projected)
                    continue;

                float radius = Math.Max(Vector2.Distance(center, edgeX), Vector2.Distance(center, edgeY));
                radius = Math.Clamp(radius, 3f, 120f);
                float2 c = new(center.X, center.Y);
                drawList.AddCircle(c, radius, new ImColor8(80, 220, 140, 255), 0, 2f);
                drawList.AddLine(new float2(center.X - radius * 0.55f, center.Y),
                    new float2(center.X + radius * 0.55f, center.Y),
                    new ImColor8(80, 220, 140, 220), 1.25f);
                drawList.AddLine(new float2(center.X, center.Y - radius * 0.55f),
                    new float2(center.X, center.Y + radius * 0.55f),
                    new ImColor8(80, 220, 140, 220), 1.25f);
                continue;
            }

            Span<Vector2> corners = stackalloc Vector2[8];
            bool visible = true;
            for (int corner = 0; corner < 8; corner++)
            {
                Vector3 local = new(
                    (corner & 1) == 0 ? -body.HalfExtent.X : body.HalfExtent.X,
                    (corner & 2) == 0 ? -body.HalfExtent.Y : body.HalfExtent.Y,
                    (corner & 4) == 0 ? -body.HalfExtent.Z : body.HalfExtent.Z);
                Vector3 world = body.Position + Vector3.Transform(local, body.Rotation);
                if (!TryProjectPhysicsPoint(world, camera, viewport, cameraFovDegrees, out corners[corner]))
                {
                    visible = false;
                    break;
                }
            }

            if (!visible)
                continue;

            ImColor8 color = new(245, 190, 70, 255);
            for (int edge = 0; edge < PhysicsBoxEdges.Length; edge += 2)
            {
                Vector2 a = corners[PhysicsBoxEdges[edge]];
                Vector2 b = corners[PhysicsBoxEdges[edge + 1]];
                drawList.AddLine(new float2(a.X, a.Y), new float2(b.X, b.Y), color, 2f);
            }
        }
    }

    private static void DrawSandboxTargetMarker(
        SimulationSandboxPanel sandbox,
        in CameraState camera,
        int2 viewportSize,
        float cameraFovDegrees)
    {
        if (!sandbox.HasTarget || viewportSize.X <= 0 || viewportSize.Y <= 0)
            return;

        Vector3 normal = sandbox.SandboxTargetNormal;
        if (normal.LengthSquared() < 1e-8f)
            normal = Vector3.UnitY;
        else
            normal = Vector3.Normalize(normal);

        Vector3 tangent = Vector3.Cross(normal, Vector3.UnitZ);
        if (tangent.LengthSquared() < 1e-6f)
            tangent = Vector3.Cross(normal, Vector3.UnitX);
        tangent = Vector3.Normalize(tangent);
        Vector3 bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));

        const int segments = 40;
        const float radius = 0.72f;
        Span<Vector2> projectedRing = stackalloc Vector2[segments + 1];
        Span<bool> visible = stackalloc bool[segments + 1];
        Vector2 viewport = new(viewportSize.X, viewportSize.Y);
        Vector3 center = sandbox.SandboxTargetPos + normal * 0.035f;

        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            Vector3 point = center +
                tangent * (MathF.Cos(angle) * radius) +
                bitangent * (MathF.Sin(angle) * radius);
            visible[i] = TryProjectPhysicsPoint(
                point, camera, viewport, cameraFovDegrees, out projectedRing[i]);
        }

        ImDrawListPtr drawList = ImGui.GetForegroundDrawList();
        ImColor8 markerColor = new(35, 250, 220, 245);
        for (int i = 0; i < segments; i++)
        {
            if (!visible[i] || !visible[i + 1])
                continue;
            Vector2 a = projectedRing[i];
            Vector2 b = projectedRing[i + 1];
            drawList.AddLine(new float2(a.X, a.Y), new float2(b.X, b.Y), markerColor, 2.5f);
        }

        if (!TryProjectPhysicsPoint(center, camera, viewport, cameraFovDegrees, out Vector2 screenCenter))
            return;

        Vector3 crossA = center - tangent * 0.34f;
        Vector3 crossB = center + tangent * 0.34f;
        Vector3 crossC = center - bitangent * 0.34f;
        Vector3 crossD = center + bitangent * 0.34f;
        if (TryProjectPhysicsPoint(crossA, camera, viewport, cameraFovDegrees, out Vector2 a2) &&
            TryProjectPhysicsPoint(crossB, camera, viewport, cameraFovDegrees, out Vector2 b2))
            drawList.AddLine(new float2(a2.X, a2.Y), new float2(b2.X, b2.Y), markerColor, 2.5f);
        if (TryProjectPhysicsPoint(crossC, camera, viewport, cameraFovDegrees, out Vector2 c2) &&
            TryProjectPhysicsPoint(crossD, camera, viewport, cameraFovDegrees, out Vector2 d2))
            drawList.AddLine(new float2(c2.X, c2.Y), new float2(d2.X, d2.Y), markerColor, 2.5f);

        drawList.AddCircle(new float2(screenCenter.X, screenCenter.Y), 4.5f, markerColor, 0, 2f);
    }

    private static void DrawFootholdDiagnostics(
        HumanoidUnitSystem humanoids,
        in CameraState camera,
        int2 viewportSize,
        float cameraFovDegrees)
    {
        if (viewportSize.X <= 0 || viewportSize.Y <= 0)
            return;

        ImDrawListPtr drawList = ImGui.GetForegroundDrawList();
        Vector2 viewport = new(viewportSize.X, viewportSize.Y);
        for (int unitIndex = 0; unitIndex < humanoids.Count; unitIndex++)
        {
            if (!humanoids.TryGetFootPoses(unitIndex, out SporeFootPose left, out SporeFootPose right))
                continue;

            DrawFootholdContact(drawList, left, new ImColor8(76, 245, 132, 245),
                camera, viewport, cameraFovDegrees);
            DrawFootholdContact(drawList, right, new ImColor8(72, 176, 255, 245),
                camera, viewport, cameraFovDegrees);

            if (left.IsPlanted && right.IsPlanted &&
                TryProjectPhysicsPoint(left.SupportContact.Position, camera, viewport, cameraFovDegrees, out Vector2 leftPixel) &&
                TryProjectPhysicsPoint(right.SupportContact.Position, camera, viewport, cameraFovDegrees, out Vector2 rightPixel))
            {
                drawList.AddLine(
                    new float2(leftPixel.X, leftPixel.Y),
                    new float2(rightPixel.X, rightPixel.Y),
                    new ImColor8(255, 214, 82, 240),
                    2.25f);
            }
        }
    }

    private static void DrawFootholdContact(
        ImDrawListPtr drawList,
        SporeFootPose foot,
        ImColor8 color,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees)
    {
        if (!foot.IsPlanted && !foot.IsSwinging)
            return;

        Vector3 markerPosition = foot.IsPlanted
            ? foot.SupportContact.Position
            : foot.WorldPosition;
        Vector3 normal = foot.WorldNormal.LengthSquared() > 1e-8f
            ? Vector3.Normalize(foot.WorldNormal)
            : Vector3.UnitY;
        Vector3 tangent = Vector3.Cross(normal, Vector3.UnitZ);
        if (tangent.LengthSquared() < 1e-6f)
            tangent = Vector3.Cross(normal, Vector3.UnitX);
        tangent = Vector3.Normalize(tangent);
        Vector3 bitangent = Vector3.Normalize(Vector3.Cross(normal, tangent));
        Vector3 center = markerPosition + normal * 0.015f;

        const int segments = 16;
        const float radius = 0.12f;
        Span<Vector2> ring = stackalloc Vector2[segments + 1];
        Span<bool> visible = stackalloc bool[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            float angle = MathF.Tau * i / segments;
            Vector3 point = center +
                tangent * (MathF.Cos(angle) * radius) +
                bitangent * (MathF.Sin(angle) * radius);
            visible[i] = TryProjectPhysicsPoint(
                point, camera, viewport, cameraFovDegrees, out ring[i]);
        }

        for (int i = 0; i < segments; i++)
        {
            if (!visible[i] || !visible[i + 1] || (foot.IsSwinging && (i & 1) != 0))
                continue;

            Vector2 a = ring[i];
            Vector2 b = ring[i + 1];
            drawList.AddLine(
                new float2(a.X, a.Y),
                new float2(b.X, b.Y),
                color,
                foot.IsPlanted ? 2.5f : 1.75f);
        }

        if (!TryProjectPhysicsPoint(center, camera, viewport, cameraFovDegrees, out Vector2 centerPixel))
            return;

        if (foot.IsPlanted)
        {
            drawList.AddCircleFilled(
                new float2(centerPixel.X, centerPixel.Y), 3.5f, color, 0);
        }
        else if (foot.IsSwinging)
        {
            DrawFootholdTarget(
                drawList, foot.StepTargetPosition, color,
                camera, viewport, cameraFovDegrees);
            DrawSwingArc(
                drawList, foot, color, camera, viewport, cameraFovDegrees);
        }

        if (TryProjectPhysicsPoint(
                center + normal * 0.40f, camera, viewport, cameraFovDegrees, out Vector2 normalPixel))
        {
            drawList.AddLine(
                new float2(centerPixel.X, centerPixel.Y),
                new float2(normalPixel.X, normalPixel.Y),
                color,
                2.25f);
        }
    }

    private static void DrawFootholdTarget(
        ImDrawListPtr drawList,
        Vector3 target,
        ImColor8 color,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees)
    {
        if (!TryProjectPhysicsPoint(target, camera, viewport, cameraFovDegrees, out Vector2 pixel))
            return;

        drawList.AddCircle(
            new float2(pixel.X, pixel.Y), 5f, color, 12, 1.5f);
    }

    private static void DrawSwingArc(
        ImDrawListPtr drawList,
        SporeFootPose foot,
        ImColor8 color,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees)
    {
        const int segments = 20;
        Vector2 previous = default;
        bool previousVisible = false;
        for (int i = 0; i <= segments; i++)
        {
            float t = i / (float)segments;
            float eased = t * t * (3f - 2f * t);
            Vector3 point = Vector3.Lerp(
                foot.StepStartPosition, foot.StepTargetPosition, eased);
            point.Y += MathF.Sin(MathF.PI * t) * foot.SwingArcHeight;
            bool visible = TryProjectPhysicsPoint(
                point, camera, viewport, cameraFovDegrees, out Vector2 current);

            if (i > 0 && (i & 1) == 0 && previousVisible && visible)
            {
                drawList.AddLine(
                    new float2(previous.X, previous.Y),
                    new float2(current.X, current.Y),
                    color,
                    2f);
            }

            previous = current;
            previousVisible = visible;
        }
    }

    private static bool TryProjectPhysicsPoint(
        Vector3 worldPosition,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees,
        out Vector2 screen)
    {
        TerrainCameraBasis basis = TerrainCameraBasis.Create(
            camera, cameraFovDegrees, viewport.X, viewport.Y);
        if (!basis.TryProjectWorldToPixel(worldPosition, out screen, out _))
            return false;
        return screen.X >= -viewport.X * 0.5f &&
               screen.X <= viewport.X * 1.5f &&
               screen.Y >= -viewport.Y * 0.5f &&
               screen.Y <= viewport.Y * 1.5f;
    }

    private static void Main()
    {
        BootTrace.Start();
        BootTrace.Step("Program.Main BEGIN");
        try
        {
            MainCore();
        }
        catch (Exception exception)
        {
            BootTrace.Step($"MAIN_FAILED type={exception.GetType().FullName} error={exception.GetBaseException().Message}");
            throw;
        }
        finally
        {
            BootTrace.Stop();
        }
    }

    private static void MainCore()
    {
        BootTrace.Step("GLFW.Init BEGIN");
        if (!Glfw.Init())
        {
            var errorCode = Glfw.GetError(out var errorMessage);
            throw new InvalidOperationException($"GLFW initialization failed: {errorCode}, {errorMessage}");
        }
        BootTrace.Step("GLFW.Init DONE");

        BootTrace.Step("TerrainDiagnostics.Start BEGIN");
        string logDirectory = TerrainDiagnostics.Start();
        BootTrace.Step($"TerrainDiagnostics.Start DONE directory={logDirectory}");
        Console.WriteLine($"Diagnostics: {logDirectory}");
        TerrainDiagnostics.Engine("GLFW initialized.");

        ScreenResolution[] supportedResolutions =
            DisplayModeCatalog.GetPrimaryMonitorModes(out ScreenResolution desktopResolution);

        EngineSettings settings = EngineSettings.Load();
        DisplayModeCatalog.ValidateSettings(settings, supportedResolutions, desktopResolution);
        var environment = new EnvironmentSimulation(
            new EnvironmentConfiguration(
                settings.EnvironmentStartUtc,
                settings.EnvironmentTimeScale,
                settings.EnvironmentLatitudeDegrees,
                settings.EnvironmentLongitudeDegrees,
                new EnvironmentWeatherSample(
                    new Vector2(
                        settings.EnvironmentWindEastMetersPerSecond,
                        settings.EnvironmentWindNorthMetersPerSecond),
                    settings.EnvironmentTemperatureCelsius,
                    settings.EnvironmentRelativeHumidity,
                    settings.EnvironmentPressureHpa,
                    settings.EnvironmentCloudCoverage,
                    settings.EnvironmentCloudBaseMeters,
                    settings.EnvironmentCloudTopMeters,
                    settings.EnvironmentPrecipitationMillimetersPerHour),
                settings.PlanetRadiusMeters),
            TerrainWorldData.WorldSizeMeters);

        BootTrace.Step("ImGui.CreateContext BEGIN");
        var imguiContext = ImGui.CreateContext();
        BootTrace.Step("ImGui.CreateContext DONE");

        try
        {
            BootTrace.Step("GLFW.WindowHint BEGIN");
            Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
            Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);
            BootTrace.Step("GLFW.WindowHint DONE");

            BootTrace.Step("TerrainWorldScene.ctor BEGIN");
            using var worldScene = new TerrainWorldScene();
            BootTrace.Step("TerrainWorldScene.ctor DONE");

            BootTrace.Step("GLFW.CreateWindow BEGIN");
            using var window = Glfw.CreateWindow(
                new GlfwWindow.CreateInfo
                {
                    Title = "RimClone Engine | BRUTAL",
                    Size = new int2(settings.WindowWidth, settings.WindowHeight)
                });
            BootTrace.Step("GLFW.CreateWindow DONE");

            BootTrace.Step("ModelAssetCatalog.Load BEGIN");
            var modelAssets = new ModelAssetCatalog();
            int loadedModelAssets = modelAssets.LoadOptionalModels();
            BootTrace.Step(
                $"ModelAssetCatalog.Load DONE loaded={loadedModelAssets} " +
                $"proceduralFallback={(loadedModelAssets == 0)}");

            BootTrace.Step("VulkanTerrainRenderer.ctor BEGIN");
            using var renderer = new VulkanTerrainRenderer(window, settings.PresentMode);
            BootTrace.Step("VulkanTerrainRenderer.ctor DONE");

            BootTrace.Step("Vulkan.EntityMeshCatalog.Configure BEGIN");
            renderer.SetEntityMeshAssets(modelAssets.MeshAssets);
            BootTrace.Step(
                $"Vulkan.EntityMeshCatalog.Configure DONE ready={renderer.EntityInstancedPassReady} " +
                $"models={modelAssets.LoadedModelCount}");
            TerrainDiagnostics.Engine(
                "STARTUP_RENDER_BACKEND backend=SparseBrick initialMeshUploads=0");

            BootTrace.Step("GlfwBackend.ctor BEGIN");
            using var platformBackend = new GlfwBackend(window, GlfwBackend.ClientApi.Vulkan);
            BootTrace.Step("GlfwBackend.ctor DONE");

            BootTrace.Step("VulkanBackend.ctor BEGIN");
            using var guiBackend = new VulkanBackend(
                new VulkanBackend.CreateInfo
                {
                    Device = renderer.Device,
                    GraphicsQueue = renderer.GraphicsQueue,
                    RenderPass = renderer.RenderPass,
                    SubPass = 0,
                    MinImageCount = renderer.MinImageCount,
                    ImageCount = renderer.ImageCount,
                    SampleCount = VkSampleCountFlags._1Bit,
                    DescriptorPoolSize = 64
                });
            BootTrace.Step("VulkanBackend.ctor DONE");

            BootTrace.Step("UiTheme.Initialize BEGIN");
            UiTheme.Initialize();
            BootTrace.Step("UiTheme.Initialize DONE");

            TerrainDiagnostics.Engine(
                $"renderer=BRUTAL+Vulkan1.3 world={TerrainWorldData.WorldSizeMeters}m " +
                $"sourceStep={worldScene.ActiveMeshStepMeters:0.00}m renderPath=SparseBrick");

            Console.WriteLine(
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | " +
                $"world={TerrainWorldData.WorldSizeMeters}m | source={TerrainGrid.SampleSpacingMeters:0.00}m | " +
                $"renderPath=SparseBrick SDF raymarch");

            try
            {
                BootTrace.Step("Program.Run BEGIN");
                Run(
                    window,
                    renderer,
                    platformBackend,
                    guiBackend,
                    worldScene,
                    settings,
                    environment,
                    supportedResolutions,
                    modelAssets);
                BootTrace.Step("Program.Run DONE");
            }
            finally
            {
                BootTrace.Step("Renderer.WaitIdle BEGIN");
                settings.EnvironmentStartUtc = environment.State.UtcTime;
                settings.Save();
                renderer.WaitIdle();
                BootTrace.Step("Renderer.WaitIdle DONE");
            }
        }
        finally
        {
            BootTrace.Step("ImGui.DestroyContext BEGIN");
            ImGui.DestroyContext(imguiContext);
            BootTrace.Step("ImGui.DestroyContext DONE");
            BootTrace.Step("GLFW.Terminate BEGIN");
            Glfw.Terminate();
            BootTrace.Step("GLFW.Terminate DONE");
            TerrainDiagnostics.Engine("Application shutdown.");
            TerrainDiagnostics.Shutdown();
        }
    }

    private static void Run(
        GlfwWindow window,
        VulkanTerrainRenderer renderer,
        GlfwBackend platformBackend,
        VulkanBackend guiBackend,
        TerrainWorldScene worldScene,
        EngineSettings settings,
        EnvironmentSimulation environment,
        ScreenResolution[] supportedResolutions,
        ModelAssetCatalog modelAssets)
    {
        var mainMenu = new MainMenuPanel();
        var settingsPanel = new SettingsPanel();
        var cameraToolPanel = new CameraToolPanel();
        var sectionPanel = new TerrainSectionPanel();
        var terrainEditorPanel = new TerrainEditorPanel();
        var terrainEditorInput = new TerrainEditorInput();
        var terrainEditor = new TerrainEditorController();
        var simulationSandboxPanel = new SimulationSandboxPanel();
        bool humanoidSpawnKeyHeld = false;
        bool sandboxShotRequested = false;
        bool sandboxExplosionRequested = false;
        bool sandboxSquadRequested = false;
        bool sandboxStructureRequested = false;
        var cameraInputAdapter = new GlfwCameraInputAdapter();
        bool rightClickMovePending = false;
        bool rightClickMoveDragged = false;
        Vector2 rightClickMoveStart = default;
        long uploadedEditMarkerRevision = -1;
        bool editMarkersVisible = false;

        TerrainVolumeBenchRuntime? volumeBench = null;
        TerrainVolumeBenchSnapshot? volumeSnapshot = null;
        TerrainVolumeBenchMode volumeBenchMode = TerrainVolumeBenchMode.SparseBrick;
        bool volumeBenchRequested = true;
        var frameCommittedEdits = new List<TerrainCommittedEdit>(8);
        bool volumeBenchStorageInitialized = false;
        bool volumeBenchStorageAttempted = false;
        bool volumeBenchAutoSelectWhenReady = true;
        string volumeBenchError = string.Empty;

        TerrainDiagnostics.Camera(
            $"BINDINGS pan={settings.CameraBindings.PanButton}+{settings.CameraBindings.PanModifier} " +
            $"orbit={settings.CameraBindings.OrbitButton}+{settings.CameraBindings.OrbitModifier} " +
            $"orbitSecondary={settings.CameraBindings.OrbitSecondaryButton}+{settings.CameraBindings.OrbitSecondaryModifier} " +
            $"speedWheel={settings.CameraBindings.SpeedPrimaryButton}");

        BootTrace.Step("TerrainPhysicsWorld.Initialize BEGIN");
        using var terrainPhysics = new TerrainPhysicsWorld(worldScene.WorldForRaycast);
        BootTrace.Step("TerrainPhysicsWorld.Initialize DONE");

        BootTrace.Step("SimulationWorld.EntitySimulation.Initialize BEGIN");
        using var simulation = new EntitySimulation(terrainPhysics);
        BootTrace.Step("SimulationWorld.EntitySimulation.Initialize DONE");
        // Reused staging arrays avoid allocating a per-frame entity collection.
        using var cubeGrids = new CubeGridSystem(terrainPhysics, simulation.Entities);
        using var drones = new DroneSystem(terrainPhysics, cubeGrids);
        using var humanoids = new HumanoidUnitSystem(terrainPhysics, cubeGrids, simulation.Entities);

        Task<HumanoidRigAsset?> humanoidRigLoad = HumanoidRigAsset.LoadAsync(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "human_base.glb"));
        bool humanoidRigLoadConsumed = false;

        var entityRenderInstances = new EntityRenderData[65536];
        var humanoidRenderInstances = new HumanoidRenderInstance[HumanoidUnitSystem.MaximumRenderInstances];
        var humanoidBoneMatrices = new Matrix4x4[
            HumanoidUnitSystem.MaximumUnits * HumanoidRigAsset.MaximumJointCount];
        var physicsDebugBodies = new TerrainPhysicsDebugBody[48];

        var camera = new CameraController(
            new CameraState(
                settings.CameraRotation,
                settings.CameraPitch,
                settings.CameraDistance,
                new Vector3(
                    settings.CameraTargetX,
                    settings.CameraTargetY,
                    settings.CameraTargetZ)))
        {
            MoveSpeed = settings.CameraMoveSpeed,
            MinTarget = new Vector3(
                -TerrainWorldData.WorldHalfSizeMeters,
                -50f,
                -TerrainWorldData.WorldHalfSizeMeters),
            MaxTarget = new Vector3(
                TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHeightMeters,
                TerrainWorldData.WorldHalfSizeMeters)
        };

        bool autoRotate = settings.AutoRotate;
        bool showHorizontalSlice = settings.ShowHorizontalSlice;
        bool settingsVisible = false;
        bool showFootholds = false;
        bool sectionPanelVisible = settings.ShowHorizontalSlice;

        void SetWorldSurfaceView(bool hideSectionPanel = true)
        {
            showHorizontalSlice = false;
            settings.ShowHorizontalSlice = false;
            if (hideSectionPanel)
                sectionPanelVisible = false;

            CameraState target = camera.Target;
            camera.Target = target with
            {
                Pitch = 0.92f,
                Target = new Vector3(0f, 55f, 0f),
                Distance = 64f
            };
        }

        void SetHorizontalSliceView()
        {
            showHorizontalSlice = true;
            settings.ShowHorizontalSlice = true;
            sectionPanelVisible = true;

            CameraState target = camera.Target;
            camera.Target = target with
            {
                Pitch = 1.18f,
                Target = new Vector3(0f, settings.HorizontalSliceHeightMeters, 0f),
                Distance = 128f
            };


        }

        window.OnKey += (_, key, _, action, modifiers) =>
        {
            bool down = action != GlfwKeyAction.Release;
            cameraInputAdapter.OnKey(key, down);

            if (key == GlfwKey.U)
            {
                bool risingEdge = action == GlfwKeyAction.Press && !humanoidSpawnKeyHeld;
                humanoidSpawnKeyHeld = action != GlfwKeyAction.Release;
                if (!risingEdge)
                    return;
            }

            if (action != GlfwKeyAction.Press)
                return;

            if (key == GlfwKey.Escape)
            {
                if (settingsVisible && settingsPanel.IsCapturingCameraKey)
                {
                    settingsPanel.CancelCameraKeyCapture();
                    return;
                }

                if (settingsVisible)
                    settingsVisible = false;
                else
                    mainMenu.Toggle();
                return;
            }

            if (settingsVisible && settingsPanel.IsCapturingCameraKey)
            {
                if (GlfwCameraInputAdapter.TryMapKey(key, out CameraKey capturedKey))
                    settingsPanel.AssignCapturedCameraKey(capturedKey, settings.CameraBindings);
                return;
            }
            if (key == GlfwKey.F6 && !mainMenu.IsOpen && !settingsVisible)
            {
                settings.ShowJoltTerrainMesh = !settings.ShowJoltTerrainMesh;
                Vector3 diagnosticTarget = simulationSandboxPanel.HasTarget
                    ? simulationSandboxPanel.SandboxTargetPos
                    : camera.State.Target;
                terrainPhysics.CheckSdfAlignment(diagnosticTarget, "F6");
                TerrainDiagnostics.Engine(
                    $"PHYSICS_JOLT_WIREFRAME enabled={settings.ShowJoltTerrainMesh} radiusMeters=80");
                return;
            }
            if (key == GlfwKey.F7 && !mainMenu.IsOpen && !settingsVisible)
            {
                showFootholds = !showFootholds;
                TerrainDiagnostics.Sim($"[NAV] FOOTHOLD_DEBUG enabled={showFootholds}");
                return;
            }

            if (mainMenu.IsOpen || settingsVisible || ImGui.GetIO().WantCaptureKeyboard)
                return;

            if (key == GlfwKey.U)
            {
                try
                {
                    if (simulationSandboxPanel.HasTarget)
                        humanoids.Spawn(simulationSandboxPanel.SandboxTargetPos);
                    else
                        TerrainDiagnostics.Sim("[UNIT] UNIT_SPAWN_REJECTED reason=no-sandbox-target source=hotkey");
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Sim(
                        $"[UNIT] UNIT_SPAWN_FAILED source=hotkey error={exception.GetBaseException().Message}");
                }
                return;
            }
            if (key == GlfwKey.C)
            {
                humanoids.SetStanceHeight(0.35f);
                return;
            }
            if (key == GlfwKey.Z)
            {
                humanoids.SetStanceHeight(0f);
                return;
            }
            if (key == GlfwKey.Q)
            {
                humanoids.AdjustLean(-0.25f);
                return;
            }
            if (key == GlfwKey.E)
            {
                humanoids.AdjustLean(0.25f);
                return;
            }
            if (key == GlfwKey.O)
            {
                humanoids.SetZeroG(!humanoids.ZeroG);
                return;
            }
            if (key == GlfwKey.P)
            {
                humanoids.SetMagBoots(!humanoids.MagBoots);
                return;
            }
            if (key == GlfwKey.Y)
            {
                humanoids.ToggleRagdoll();
                return;
            }
            if (key == GlfwKey.F)
            {
                humanoids.ToggleGrabNearest();
                return;
            }
            if (key == GlfwKey.V)
            {
                simulationSandboxPanel.ToggleBuildMode();
                return;
            }
            if (key == GlfwKey.R)
            {
                simulationSandboxPanel.RotateBuildPreview();
                return;
            }
            if (key == GlfwKey.M)
            {
                try
                {
                    if (simulationSandboxPanel.HasTarget)
                        drones.Spawn(simulationSandboxPanel.SandboxTargetPos, 1, quadruped: true);
                    else
                        TerrainDiagnostics.Npc("DRONE_SPAWN_REJECTED type=QuadrupedDrone reason=no-sandbox-target");
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Npc(
                        $"DRONE_SPAWN_FAILED type=QuadrupedDrone error={exception.GetBaseException().Message}");
                }
                return;
            }
            if (key == GlfwKey.N)
            {
                try
                {
                    if (simulationSandboxPanel.HasTarget)
                        drones.Spawn(simulationSandboxPanel.SandboxTargetPos, 1);
                    else
                        TerrainDiagnostics.Npc("DRONE_SPAWN_REJECTED reason=no-sandbox-target");
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Npc(
                        $"DRONE_SPAWN_FAILED error={exception.GetBaseException().Message}");
                }
                return;
            }
            if (key == GlfwKey.T)
            {
                if ((modifiers & GlfwModifier.Shift) != 0)
                    sandboxExplosionRequested = true;
                else
                    sandboxShotRequested = true;
                return;
            }
            if (key == GlfwKey.G)
            {
                sandboxSquadRequested = true;
                return;
            }
            if (key == GlfwKey.H)
            {
                sandboxStructureRequested = true;
                return;
            }
            if (key == GlfwKey.B)
            {
                try
                {
                    if (!simulationSandboxPanel.HasTarget)
                    {
                        TerrainDiagnostics.Sim("CUBE_DROP_SPAWN_REJECTED reason=no-sandbox-target");
                        return;
                    }

                    terrainPhysics.SpawnGroundCheckCube(simulationSandboxPanel.SandboxTargetPos);
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Sim(
                        $"CUBE_DROP_SPAWN_FAILED error={exception.GetBaseException().Message}");
                }
                return;
            }

            if (key == GlfwKey.F5)
            {
                try
                {
                    terrainPhysics.SpawnTestPair(camera.State);
                    // Test bodies are appended sphere-first, box-second.
                    // Select the newest body for Follow Target after each F5 spawn.
                    settings.CameraFollowBodyIndex = Math.Max(
                        0,
                        terrainPhysics.DynamicBodyCount - 1);
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Engine($"PHYSICS_TEST_SPAWN_FAILED error={exception.GetBaseException().Message}");
                }
            }
            else if (key == GlfwKey.F1)
                SetWorldSurfaceView();
            else if (key == GlfwKey.F2)
                SetHorizontalSliceView();
            else if (key == GlfwKey.F3)
                sectionPanelVisible = !sectionPanelVisible;
            else if (key == GlfwKey.F4)
            {
                settings.ShowTerrainEditor =
                    volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                    volumeBenchStorageInitialized &&
                    !settings.ShowTerrainEditor;
                if (!settings.ShowTerrainEditor)
                    terrainEditorInput.CancelPrimary();
            }
        };

        bool CanIssueRightClickMove() =>
            !simulationSandboxPanel.BuildMode &&
            (!settings.ShowTerrainEditor || !settings.TerrainEditingEnabled) &&
            !mainMenu.IsOpen &&
            !settingsVisible &&
            !ImGui.GetIO().WantCaptureMouse &&
            !terrainEditor.IsPainting &&
            !terrainEditor.HasPendingClick;

        window.OnMouseButton += (_, button, action, _) =>
        {
            bool down = action == GlfwButtonAction.Press;
            if (button == GlfwMouseButton.Right && down)
            {
                rightClickMovePending = false;
                rightClickMoveDragged = false;
            }

            if (down && simulationSandboxPanel.BuildMode &&
                !mainMenu.IsOpen && !settingsVisible &&
                !ImGui.GetIO().WantCaptureMouse &&
                (button == GlfwMouseButton.Left || button == GlfwMouseButton.Right))
            {
                terrainEditorInput.CancelPrimary();
                if (!simulationSandboxPanel.HasTarget)
                {
                    TerrainDiagnostics.Sim("[GRID] BUILD_INPUT_REJECTED reason=no-sandbox-target");
                    return;
                }

                try
                {
                    if (button == GlfwMouseButton.Left)
                        cubeGrids.PlaceOrWeld(
                            simulationSandboxPanel.SandboxTargetPos,
                            simulationSandboxPanel.SandboxTargetNormal,
                            simulationSandboxPanel.BuildRotationQuarterTurns);
                    else
                        cubeGrids.RemoveNearestBlock(simulationSandboxPanel.SandboxTargetPos);
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Grid(
                        $"BUILD_INPUT_FAILED error={exception.GetBaseException().Message}");
                }
                return;
            }

            if (button == GlfwMouseButton.Right && down && CanIssueRightClickMove())
            {
                rightClickMovePending = true;
                rightClickMoveStart = terrainEditorInput.CursorPosition;
            }
            else if (button == GlfwMouseButton.Right && !down && rightClickMovePending)
            {
                bool issueMove = !rightClickMoveDragged && CanIssueRightClickMove();
                rightClickMovePending = false;
                if (issueMove)
                {
                    bool hit = simulationSandboxPanel.UpdateTargetFromCursor(
                        worldScene,
                        terrainEditorInput,
                        camera.State,
                        new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                        settings.CameraFovDegrees,
                        showHorizontalSlice,
                        settings.HorizontalSliceHeightMeters);
                    if (hit)
                        humanoids.SetMoveTarget(simulationSandboxPanel.SandboxTargetPos);
                    else
                        TerrainDiagnostics.Sim("[NAV] UNIT_MOVE_REJECTED reason=no-sdf-hit");
                }
            }

            cameraInputAdapter.OnMouseButton(button, down);
            terrainEditorInput.OnMouseButton(button, down);

            if (button == GlfwMouseButton.Left && down)
            {
                bool guiCapture = ImGui.GetIO().WantCaptureMouse;
                string? rejectReason = !settings.TerrainEditingEnabled ? "brush-disabled" :
                    mainMenu.IsOpen ? "main-menu-open" :
                    settingsVisible ? "settings-open" :
                    guiCapture ? "gui-capture" :
                    volumeBenchRequested || !volumeBenchStorageInitialized
                        ? "sparse-storage-not-ready"
                        : null;

                TerrainDiagnostics.Editor(
                    $"RAW_LMB_DOWN editorVisible={settings.ShowTerrainEditor} " +
                    $"brushEnabled={settings.TerrainEditingEnabled} " +
                    $"guiCapture={guiCapture} inputBlockReason={rejectReason ?? "none"} " +
                    $"storageReady={volumeBenchStorageInitialized} " +
                    $"cursor={terrainEditorInput.CursorPosition}");
            }
        };

        window.OnCursorPos += (_, position) =>
        {
            if (rightClickMovePending)
            {
                float dx = (float)position.X - rightClickMoveStart.X;
                float dy = (float)position.Y - rightClickMoveStart.Y;
                if (dx * dx + dy * dy > 36f)
                    rightClickMoveDragged = true;
            }

            cameraInputAdapter.OnCursor(
                position.X,
                position.Y,
                settings.CameraBindings);
            terrainEditorInput.OnCursor(position.X, position.Y);
        };

        window.OnScroll += (_, offset) =>
        {
            if (ImGui.GetIO().KeyCtrl)
            {
                humanoids.AdjustStanceHeight((float)offset.Y * 0.04f);
                return;
            }

            cameraInputAdapter.OnScroll(
                (float)offset.Y,
                settings.CameraBindings);
        };

        double previousTime = Glfw.Time;
        long renderedFrameSequence = 0;
        double nextCameraHeightQueryTime = previousTime;
        float cameraHeightAboveSdf = float.NaN;

        while (!window.ShouldClose)
        {
            if (!humanoidRigLoadConsumed && humanoidRigLoad.IsCompleted)
            {
                humanoidRigLoadConsumed = true;
                try
                {
                    // IsCompleted is checked before GetResult, so the frame
                    // thread never waits for the optional network or GLB parser.
                    HumanoidRigAsset? rig = humanoidRigLoad.GetAwaiter().GetResult();
                    if (rig is not null)
                    {
                        bool passReady = renderer.SetHumanoidRig(rig);
                        if (passReady)
                            humanoids.SetRig(rig);
                        TerrainDiagnostics.Sim(
                            $"[UNIT] RIG_READY units={humanoids.Count} joints={rig.JointCount} " +
                            $"gpuSkinnedPassReady={passReady}");
                    }
                }
                catch (Exception exception)
                {
                    TerrainDiagnostics.Sim(
                        $"[UNIT] RIG_READY_FAILED error={exception.GetBaseException().Message}");
                }
            }

            if (volumeBenchRequested &&
                volumeBench is null &&
                !terrainEditor.IsPainting &&
                !worldScene.IsSynchronizingEdits)
            {
                volumeBenchRequested = false;
                terrainEditorInput.CancelPrimary();
                settings.ShowTerrainEditor = false;
                TerrainDiagnostics.Bench(
                    $"REQUEST_ACCEPTED editPainting={terrainEditor.IsPainting} " +
                    $"synchronizing={worldScene.IsSynchronizingEdits} previousBackend={volumeBenchMode}");
                volumeBench = new TerrainVolumeBenchRuntime(worldScene.WorldForRaycast);
                TerrainDiagnostics.Bench("SNAPSHOT_BUILD_STARTED");
            }

            if (volumeBench is not null)
            {
                if (volumeBench.BuildTask.IsFaulted)
                {
                    volumeBenchError = volumeBench.BuildTask.Exception?.GetBaseException().Message
                        ?? "SparseBrick snapshot build failed.";
                    TerrainDiagnostics.Bench($"SPARSE_SNAPSHOT_TASK_FAULTED error={volumeBench.BuildTask.Exception}");
                    volumeBench = null;
                    volumeSnapshot = null;
                    volumeBenchStorageInitialized = false;
                    volumeBenchStorageAttempted = false;
                }
                else if (volumeBench.BuildTask.IsCompletedSuccessfully &&
                         !volumeBenchStorageInitialized &&
                         !volumeBenchStorageAttempted)
                {
                    volumeBenchStorageAttempted = true;
                    try
                    {
                        volumeSnapshot = volumeBench.BuildTask.GetAwaiter().GetResult();
                        renderer.InitializeTerrainVolumeBenchStorage(volumeSnapshot);
                        terrainPhysics.SetSparseBrickSnapshot(volumeSnapshot);

                        long releasedCpuPayloadBytes = volumeSnapshot.ReleaseCpuBuildPayload();
                        TerrainDiagnostics.Bench(
                            $"SPARSE_CPU_PAYLOAD_RELEASED bytes={releasedCpuPayloadBytes:N0} " +
                            $"retainedMetadataBytes={volumeSnapshot.CpuPayloadBytes:N0}");
                        volumeBenchStorageInitialized = true;

                        if (volumeBenchAutoSelectWhenReady)
                        {
                            volumeBenchMode = TerrainVolumeBenchMode.SparseBrick;
                            volumeBenchAutoSelectWhenReady = false;
                            TerrainDiagnostics.Bench("MODE_AUTO_SELECTED backend=SparseBrick reason=snapshot-and-pipeline-ready");
                            camera.MinTarget = new Vector3(
                                volumeSnapshot.BoundsMin.X,
                                -50f,
                                volumeSnapshot.BoundsMin.Z);
                            camera.MaxTarget = new Vector3(
                                volumeSnapshot.BoundsMax.X,
                                TerrainWorldData.WorldHeightMeters,
                                volumeSnapshot.BoundsMax.Z);
                            camera.Target = camera.Target with
                            {
                                Yaw = -0.65f,
                                Pitch = 0.58f,
                                Target = new Vector3(0f, 49f, 0f),
                                Distance = 5_200f
                            };
                        }

                        TerrainDiagnostics.Bench(
                            $"SPARSE_BACKEND_READY pages={volumeSnapshot.Tiles.Length:N0} " +
                            $"sourceVersion={volumeSnapshot.SourceVersion} " +
                            $"cpuBytes={volumeSnapshot.CpuPayloadBytes:N0} " +
                            $"gpuBytes={renderer.TerrainBenchGpuBytes:N0}");
                    }
                    catch (Exception exception)
                    {
                        volumeBenchError = exception.Message;
                        TerrainDiagnostics.Bench($"SPARSE_BACKEND_INIT_FAILED error={exception}");
                    }
                }
            }

            bool keyboardBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard;
            bool mouseBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureMouse ||
                (settings.ShowTerrainEditor &&
                 settings.TerrainEditingEnabled &&
                 terrainEditorInput.PrimaryDown);
            cameraInputAdapter.SetKeyboardEnabled(!keyboardBlocked);
            cameraInputAdapter.SetMouseEnabled(!mouseBlocked);

            Glfw.PollEvents();

            // Keep a valid cursor position even when the user clicks without
            // moving the pointer after the editor/window was opened.
            Glfw.PInvoke.GetCursorPos(window, out double cursorX, out double cursorY);
            terrainEditorInput.OnCursor(cursorX, cursorY);

            double currentTime = Glfw.Time;
            double frameIntervalMs = Math.Max(0d, currentTime - previousTime) * 1000d;
            float deltaTime = (float)Math.Clamp(currentTime - previousTime, 0.0, 0.1);
            previousTime = currentTime;

            keyboardBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard;
            mouseBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureMouse ||
                (settings.ShowTerrainEditor &&
                 settings.TerrainEditingEnabled &&
                 terrainEditorInput.PrimaryDown);
            cameraInputAdapter.SetKeyboardEnabled(!keyboardBlocked);
            cameraInputAdapter.SetMouseEnabled(!mouseBlocked);

            CameraInput cameraInput = cameraInputAdapter.Consume(
                settings.CameraBindings,
                Math.Max(1, window.Size.Y),
                autoRotate && !keyboardBlocked && !mouseBlocked);
            camera.MoveSpeed = settings.CameraMoveSpeed;
            camera.YawSmoothTime = settings.CameraDampingSeconds * 0.80f;
            camera.PitchSmoothTime = settings.CameraDampingSeconds * 1.20f;
            camera.PanSmoothTime = settings.CameraDampingSeconds * 1.20f;
            camera.ZoomSmoothTime = settings.CameraDampingSeconds;

            // Follow mode keeps mouse look/orbit, but disables free movement and zoom.
            if (settings.CameraMode != 0)
            {
                cameraInput = new CameraInput(
                    Vector2.Zero,
                    cameraInput.OrbitDeltaPixels,
                    Vector2.Zero,
                    0f,
                    0f,
                    cameraInput.ViewportHeight,
                    false);
            }

            CameraState panBasis = camera.Target;
            Vector3 stateTargetBefore = camera.State.Target;
            float panWorldPerPixel =
                2f * panBasis.Distance / (2.25f * Math.Max(1, window.Size.Y));
            Vector3 panRight = new(
                MathF.Cos(panBasis.Yaw), 0f, MathF.Sin(panBasis.Yaw));
            Vector3 panScreenUp = new(
                MathF.Sin(panBasis.Yaw), 0f, -MathF.Cos(panBasis.Yaw));
            Vector3 expectedPan = -panRight * (cameraInput.PanDeltaPixels.X * panWorldPerPixel) +
                panScreenUp * (
                    cameraInput.PanDeltaPixels.Y * panWorldPerPixel /
                    Math.Max(0.35f, MathF.Sin(panBasis.Pitch)));

            camera.Update(cameraInput, deltaTime);
            if (cameraInput.PanDeltaPixels != Vector2.Zero ||
                cameraInput.OrbitDeltaPixels != Vector2.Zero ||
                cameraInput.Movement != Vector2.Zero ||
                cameraInput.ZoomSteps != 0f ||
                cameraInput.SpeedSteps != 0f)
            {
                Vector3 stateTargetAfter = camera.State.Target;
                TerrainDiagnostics.Camera(
                    $"INPUT panPixels={cameraInput.PanDeltaPixels} panWorldRequest={expectedPan} " +
                    $"panRight={panRight} panScreenUp={panScreenUp} orbitPixels={cameraInput.OrbitDeltaPixels} " +
                    $"move={cameraInput.Movement} zoom={cameraInput.ZoomSteps:0.###} " +
                    $"speed={cameraInput.SpeedSteps:0.###} pitch={panBasis.Pitch:0.###} yaw={panBasis.Yaw:0.###} " +
                    $"distance={panBasis.Distance:0.###} targetBefore={panBasis.Target} " +
                    $"stateDelta={stateTargetAfter - stateTargetBefore} targetAfter={camera.Target.Target}");
            }

            platformBackend.NewFrame();
            guiBackend.NewFrame();
            ImGui.NewFrame();
            ImString.SharedStorage.Reset();

            UiTheme.Push();

            MainMenuAction menuAction = mainMenu.Draw(window.Size);
            switch (menuAction)
            {
                case MainMenuAction.Resume:
                    settingsVisible = false;
                    break;
                case MainMenuAction.OpenSettings:
                    settingsVisible = true;
                    break;
                case MainMenuAction.Exit:
                    window.ShouldClose = true;
                    break;
            }

            if (settingsVisible)
            {
                bool previousView = settings.ShowHorizontalSlice;
                EnginePresentMode previousPresentMode = settings.PresentMode;
                settingsVisible = settingsPanel.Draw(
                    window.Size,
                    camera,
                    ref autoRotate,
                    deltaTime > 0f ? 1.0 / deltaTime : 0.0,
                    worldScene.BaseDensityCacheStatistics,
                    worldScene.StorageStatistics,
                    supportedResolutions,
                    settings,
                    renderer.PresentModeName,
                    volumeBenchMode,
                    volumeBenchRequested,
                    renderer.TerrainBenchSparseReady,
                    volumeBench?.Status ?? "Снимок стенда не создан",
                    volumeBenchError,
                    out TerrainVolumeBenchAction volumeBenchAction);

                if (settings.PresentMode != previousPresentMode)
                {
                    bool recreated = renderer.ApplyPresentMode(settings.PresentMode);
                    TerrainDiagnostics.Gpu(
                        $"PRESENT_MODE_CHANGED requested={settings.PresentMode} " +
                        $"active={renderer.PresentModeName} swapchainRecreated={recreated}");
                }

                switch (volumeBenchAction)
                {
                    case TerrainVolumeBenchAction.SparseBrick:
                        volumeBenchError = string.Empty;
                        if (renderer.TerrainBenchSparseReady)
                        {
                            volumeBenchMode = TerrainVolumeBenchMode.SparseBrick;
                            volumeBenchAutoSelectWhenReady = false;
                            TerrainDiagnostics.Bench("BACKEND_SELECTED backend=SparseBrick ready=true");
                        }
                        else if (volumeBench is not null)
                        {
                            volumeBenchStorageAttempted = false;
                            volumeBenchAutoSelectWhenReady = true;
                            TerrainDiagnostics.Bench("BACKEND_PENDING backend=SparseBrick reason=snapshot-exists-storage-init-retry");
                        }
                        else
                        {
                            volumeBenchRequested = true;
                            volumeBenchAutoSelectWhenReady = true;
                            TerrainDiagnostics.Bench("BACKEND_REQUESTED backend=SparseBrick");
                        }
                        break;
                }

                if (previousView != settings.ShowHorizontalSlice)
                {
                    if (settings.ShowHorizontalSlice)
                        SetHorizontalSliceView();
                    else
                        SetWorldSurfaceView();
                }

                if (!settingsVisible)
                    settingsPanel.CancelCameraKeyCapture();
            }

            CameraState cameraState = camera.State;
            if (showHorizontalSlice)
            {
                CameraState target = camera.Target;
                camera.Target = target with
                {
                    Target = new Vector3(
                        target.Target.X,
                        settings.HorizontalSliceHeightMeters,
                        target.Target.Z)
                };
                cameraState = camera.State;
            }

            settings.CameraRotation = cameraState.Yaw;
            settings.CameraPitch = cameraState.Pitch;
            settings.CameraDistance = cameraState.Distance;
            settings.CameraTargetX = cameraState.Target.X;
            settings.CameraTargetY = cameraState.Target.Y;
            settings.CameraTargetZ = cameraState.Target.Z;
            settings.CameraMoveSpeed = camera.MoveSpeed;
            settings.AutoRotate = autoRotate;
            settings.ShowHorizontalSlice = showHorizontalSlice;

            float hudMaxWidth = Math.Max(1f, window.Size.X - 32f);
            float hudMaxHeight = Math.Max(1f, window.Size.Y - 32f);
            ImGui.SetNextWindowSizeConstraints(
                new float2(Math.Min(280f, hudMaxWidth), 0f),
                new float2(hudMaxWidth, hudMaxHeight));
            var hudWindowPosition = new float2(16f, 16f);
            hudWindowPosition.X = MathF.Max(hudWindowPosition.X, 16f);
            ImGui.SetNextWindowPos(hudWindowPosition, ImGuiCond.Always);
            if (ImGui.Begin(
                    "Sparse Brick / Vulkan raymarch"u8,
                    ImGuiWindowFlags.NoCollapse |
                    ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.AlwaysAutoResize))
            {
                ImGui.PushTextWrapPos(Math.Max(1f, hudMaxWidth - 40f));
                if (settings.ShowFps)
                    ImGui.Text($"FPS: {(deltaTime > 0f ? 1.0 / deltaTime : 0.0):0}");

            string diagnosticLabel = settings.TerrainVisualDiagnosticMode switch
            {
                1 => "Material ID",
                2 => "Unlit albedo",
                3 => "SDF normal",
                4 => "Lighting only",
                5 => "Sample grid 4m",
                6 => "Raw SDF Q8",
                7 => "Raymarch steps",
                _ => "Beauty"
            };
            if (ImGui.BeginCombo("GPU диагностика"u8, diagnosticLabel))
            {
                SelectTerrainDiagnosticMode(settings, 0, "Beauty");
                SelectTerrainDiagnosticMode(settings, 1, "Material ID");
                SelectTerrainDiagnosticMode(settings, 2, "Unlit albedo");
                SelectTerrainDiagnosticMode(settings, 3, "SDF normal");
                SelectTerrainDiagnosticMode(settings, 4, "Lighting only");
                SelectTerrainDiagnosticMode(settings, 5, "Sample grid 4m");
                SelectTerrainDiagnosticMode(settings, 6, "Raw SDF Q8");
                SelectTerrainDiagnosticMode(settings, 7, "Raymarch steps");
                ImGui.EndCombo();
            }

            ImGui.Text($"Скорость камеры: {camera.MoveSpeed:0} м/с | управление — настройки");
            ImGui.Text("Главный ориентир: центральная горная вершина (~99 м).");
                ImGui.Text("F1 — поверхность    F2 — сечение    F3 — панель сечения    F4 — редактор    F7 — опоры");
                ImGui.Text(settings.ShowTerrainEditor
                    ? "Панель кистей (F4): ОТКРЫТА"
                    : "Панель кистей (F4): ЗАКРЫТА (нажмите F4 для настройки кисти)");
                ImGui.Text("Рендерер: Sparse Brick / Vulkan raymarch — камера, сечения и кисти работают по общему SDF.");
            ImGui.SameLine();
            if (ImGui.Button("Камера"u8))
                settings.ShowCameraTool = !settings.ShowCameraTool;
            if (volumeBench is not null)
                ImGui.Text($"Volume benchmark: {volumeBench.Status}");
            else if (volumeBenchRequested)
                ImGui.Text("Volume benchmark: ожидаю завершения текущего редактирования...");
            if (!string.IsNullOrWhiteSpace(volumeBenchError))
                ImGui.Text($"Volume benchmark error: {volumeBenchError}");
            if (volumeSnapshot is not null && volumeBenchStorageInitialized)
            {
                ImGui.Text(
                    $"Sparse Brick | source v{renderer.TerrainBenchSourceVersion} | pages={volumeSnapshot.Tiles.Length:N0} | " +
                    $"CPU={volumeSnapshot.CpuPayloadBytes / (1024d * 1024d):0.0} MiB | " +
                    $"GPU={renderer.TerrainBenchGpuBytes / (1024d * 1024d):0.0} MiB");
                ImGui.Text($"Resident bounds: {volumeSnapshot.BoundsMin} .. {volumeSnapshot.BoundsMax}");
                ImGui.Text($"Pending SDF page edits: {(worldScene.IsSynchronizingEdits ? 1 : 0)}");
            }
            ImGui.Text($"Active backend: {volumeBenchMode}");
            ImGui.SameLine();
            if (ImGui.Button("Сечение"u8))
                sectionPanelVisible = !sectionPanelVisible;
            ImGui.SameLine();
            if (ImGui.Button("Редактор"u8))
                settings.ShowTerrainEditor = !settings.ShowTerrainEditor;

            ImGui.Text(
                $"SDF source revision: {worldScene.WorldForRaycast.Version} | " +
                $"edit queue: {(worldScene.IsSynchronizingEdits ? 1 : 0)} | " +
                $"uploaded GPU revision: {renderer.TerrainBenchSourceVersion}");
                if (showHorizontalSlice)
                    ImGui.Text($"GPU SDF slice | Y={settings.HorizontalSliceHeightMeters:0.0} м");
                ImGui.PopTextWrapPos();
            }
            ImGui.End();

            bool previousSectionView = showHorizontalSlice;
            float sectionHeight = settings.HorizontalSliceHeightMeters;
            sectionPanel.Draw(
                window.Size,
                ref sectionPanelVisible,
                ref showHorizontalSlice,
                ref sectionHeight,
                volumeSnapshot is null ? 0L : volumeSnapshot.Tiles.Length);
            settings.HorizontalSliceHeightMeters = sectionHeight;

            if (previousSectionView != showHorizontalSlice)
            {
                if (showHorizontalSlice)
                    SetHorizontalSliceView();
                else
                    SetWorldSurfaceView(hideSectionPanel: false);
            }

            ITerrainBrush activeTerrainBrush = TerrainBrushCatalog.Get(settings.TerrainBrushIndex);
            bool activeToolIsDiagnostic = activeTerrainBrush is ITerrainDiagnosticBrush;

            terrainEditorPanel.Draw(
                window.Size,
                settings,
                terrainEditor.HasHit,
                terrainEditor.HitPosition,
                terrainEditor.HitNormal,
                terrainEditor.HitSide,
                terrainEditor.HasHit &&
                (activeToolIsDiagnostic ||
                 (worldScene.ContainsDetailPosition(terrainEditor.HitPosition) &&
                  volumeSnapshot is not null &&
                  volumeSnapshot.ContainsWorldPosition(terrainEditor.HitPosition))),
                terrainEditor.IsPainting,
                terrainEditor.HasPendingClick,
                terrainEditor.Status,
                worldScene.RecentEditMarkerCount,
                activeToolIsDiagnostic ||
                (worldScene.CanEdit &&
                 volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                 volumeBenchStorageInitialized &&
                 volumeSnapshot is not null &&
                 !volumeBenchRequested),
                false,
                false,
                (worldScene.IsSynchronizingEdits ? 1 : 0),
                worldScene.IsSynchronizingEdits);

            simulationSandboxPanel.Draw(
                terrainPhysics, simulation, cubeGrids, drones, settings, humanoids);
            bool sandboxTargetCanTrack =
                !mainMenu.IsOpen &&
                !settingsVisible &&
                !ImGui.GetIO().WantCaptureMouse &&
                !simulationSandboxPanel.PanelHoveredThisFrame;

            // The sandbox target is separate from the terrain editor hit. UI hover
            // freezes it so clicking a button can never move the spawn/impact point.
            simulationSandboxPanel.UpdateTarget(
                worldScene,
                terrainEditorInput,
                camera.State,
                new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                settings.CameraFovDegrees,
                sandboxTargetCanTrack,
                showHorizontalSlice,
                settings.HorizontalSliceHeightMeters);
            humanoids.SetLookTarget(
                simulationSandboxPanel.SandboxTargetPos,
                simulationSandboxPanel.HasTarget);
            humanoids.SetInteractionTarget(
                simulationSandboxPanel.SandboxTargetPos,
                simulationSandboxPanel.HasTarget);

            bool sandboxCommandRequested =
                sandboxShotRequested || sandboxExplosionRequested ||
                sandboxSquadRequested || sandboxStructureRequested;
            if (sandboxCommandRequested)
            {
                bool liveTargetAllowed =
                    !mainMenu.IsOpen &&
                    !settingsVisible &&
                    !ImGui.GetIO().WantCaptureMouse;
                bool liveTargetHit = liveTargetAllowed &&
                    simulationSandboxPanel.UpdateTargetFromCursor(
                        worldScene,
                        terrainEditorInput,
                        camera.State,
                        new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                        settings.CameraFovDegrees,
                        showHorizontalSlice,
                        settings.HorizontalSliceHeightMeters);

                if (!liveTargetAllowed)
                    TerrainDiagnostics.Sim("SANDBOX_HOTKEY_REJECTED reason=gui-capture");
                else if (!liveTargetHit)
                    TerrainDiagnostics.Sim("SANDBOX_HOTKEY_REJECTED reason=no-live-sdf-hit");
                else if (sandboxExplosionRequested)
                {
                    simulationSandboxPanel.ApplyExplosion(simulation);
                    humanoids.ApplyImpact(simulationSandboxPanel.SandboxTargetPos, explosive: true);
                    drones.ApplyDamageAt(simulationSandboxPanel.SandboxTargetPos, explosive: true);
                }
                else if (sandboxShotRequested)
                {
                    simulationSandboxPanel.ApplyShot(simulation, cubeGrids);
                    humanoids.ApplyImpact(simulationSandboxPanel.SandboxTargetPos, explosive: false);
                    drones.ApplyDamageAt(simulationSandboxPanel.SandboxTargetPos, explosive: false);
                }
                else if (sandboxSquadRequested)
                    simulationSandboxPanel.SpawnRobotSquad(terrainPhysics, simulation);
                else if (sandboxStructureRequested)
                    simulationSandboxPanel.SpawnStructure(simulation);
            }

            sandboxShotRequested = false;
            sandboxExplosionRequested = false;
            sandboxSquadRequested = false;
            sandboxStructureRequested = false;

            bool guiCapture = ImGui.GetIO().WantCaptureMouse;
            string? brushInputBlockReason = !settings.TerrainEditingEnabled ? "brush-disabled" :
                mainMenu.IsOpen ? "main-menu-open" :
                settingsVisible ? "settings-open" :
                guiCapture ? "gui-capture" :
                volumeBenchRequested || !volumeBenchStorageInitialized || volumeSnapshot is null
                    ? "sparse-storage-not-ready"
                    : null;

            if (volumeBenchMode == TerrainVolumeBenchMode.SparseBrick)
            {
                terrainEditor.Update(
                    worldScene,
                    terrainEditorInput,
                    camera.State,
                    new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                    settings.CameraFovDegrees,
                    activeTerrainBrush,
                    settings.TerrainBrushRadiusMeters,
                    settings.TerrainBrushStrength,
                    settings.TerrainBrushMaterialId,
                    deltaTime,
                    settings.TerrainEditingEnabled,
                    brushInputBlockReason,
                    showHorizontalSlice,
                    settings.HorizontalSliceHeightMeters,
                    volumeBenchStorageInitialized ? volumeSnapshot : null);
            }

            if (volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                volumeBenchStorageInitialized &&
                volumeSnapshot is not null)
            {
                worldScene.ProcessSparseEdits();
                frameCommittedEdits.Clear();
                while (worldScene.TryDequeueCommittedEdit(out TerrainCommittedEdit committedEdit))
                    frameCommittedEdits.Add(committedEdit);

                if (frameCommittedEdits.Count > 0)
                {
                    try
                    {
                        // Capture one immutable source version after all commits
                        // accepted this frame. SparseBrick pages are applied first;
                        // Jolt then consumes that exact same version and page table.
                        TerrainDensitySnapshot source =
                            worldScene.WorldForRaycast.CaptureDensitySnapshot();
                        var changedBounds = new TerrainSampleBounds[frameCommittedEdits.Count];
                        bool geometryChanged = false;
                        bool hasEditWorldBounds = false;
                        Vector3 editWorldMin = new(float.MaxValue);
                        Vector3 editWorldMax = new(float.MinValue);
                        Vector3 brushCenterSum = Vector3.Zero;
                        int brushCenterCount = 0;
                        Vector3 actorEditWorldMin = new(float.MaxValue);
                        Vector3 actorEditWorldMax = new(float.MinValue);
                        Vector3 sourceOrigin = source.OriginMeters;
                        float sourceSpacing = TerrainGrid.SampleSpacingMeters;

                        for (int i = 0; i < frameCommittedEdits.Count; i++)
                        {
                            TerrainCommittedEdit edit = frameCommittedEdits[i];
                            changedBounds[i] = edit.ChangedBounds;
                            if (!edit.AffectsGeometry || edit.ChangedBounds.IsEmpty)
                                continue;

                            geometryChanged = true;
                            hasEditWorldBounds = true;
                            brushCenterSum += edit.BrushCenter;
                            brushCenterCount++;
                            Vector3 editMin = sourceOrigin + new Vector3(
                                edit.ChangedBounds.MinX,
                                edit.ChangedBounds.MinY,
                                edit.ChangedBounds.MinZ) * sourceSpacing;
                            Vector3 editMax = sourceOrigin + new Vector3(
                                edit.ChangedBounds.MaxX,
                                edit.ChangedBounds.MaxY,
                                edit.ChangedBounds.MaxZ) * sourceSpacing;
                            actorEditWorldMin = Vector3.Min(actorEditWorldMin, editMin);
                            actorEditWorldMax = Vector3.Max(actorEditWorldMax, editMax);
                            editWorldMin = Vector3.Min(editWorldMin, editMin);
                            editWorldMax = Vector3.Max(editWorldMax, editMax);
                        }

                        TerrainVolumePagePatchBatch patch =
                            TerrainVolumeBenchSnapshot.BuildPagePatches(
                                source, volumeSnapshot, changedBounds);
                        TerrainDiagnostics.Bench(
                            $"SPARSE_EDIT_PAGE_PATCH_BUILT version={patch.SourceVersion} " +
                            $"pages={patch.PageCount} newPages={patch.NewPageCount} " +
                            $"totalAllocated={patch.TotalAllocatedPageCount}");
                        if (patch.PageCount > 0)
                        {
                            renderer.QueueTerrainVolumePageUpdates(patch);
                            TerrainDiagnostics.Bench(
                                $"SPARSE_EDIT_UPLOAD_QUEUED version={patch.SourceVersion} " +
                                $"pages={patch.PageCount} newPages={patch.NewPageCount}");
                        }

                        // Apply even an empty batch: it advances the snapshot's
                        // source revision when the edit changed no resident pages.
                        volumeSnapshot.ApplyPageAllocations(patch);
                        terrainPhysics.SetSparseBrickSnapshot(volumeSnapshot);

                        // A newly allocated page changes its previous Air/Solid
                        // sentinel into actual Q8 samples over the full 32 m page,
                        // even when the brush itself only changed material flags.
                        if (patch.NewPageCount > 0)
                            geometryChanged = true;
                        for (int i = 0; i < patch.NewPages.Length; i++)
                        {
                            TerrainVolumeBenchTile tile = patch.NewPages[i].Tile;
                            Vector3 pageMin = volumeSnapshot.BoundsMin + new Vector3(
                                tile.X * TerrainVolumeBenchSnapshot.PageSizeMeters,
                                tile.Y * TerrainVolumeBenchSnapshot.PageSizeMeters,
                                tile.Z * TerrainVolumeBenchSnapshot.PageSizeMeters);
                            Vector3 pageMax = pageMin +
                                new Vector3(TerrainVolumeBenchSnapshot.PageSizeMeters);
                            if (!hasEditWorldBounds)
                            {
                                editWorldMin = pageMin;
                                editWorldMax = pageMax;
                                hasEditWorldBounds = true;
                            }
                            else
                            {
                                editWorldMin = Vector3.Min(editWorldMin, pageMin);
                                editWorldMax = Vector3.Max(editWorldMax, pageMax);
                            }
                        }

                        if (geometryChanged && hasEditWorldBounds)
                        {
                            Vector3 brushCenter = brushCenterCount > 0
                                ? brushCenterSum / brushCenterCount
                                : (editWorldMin + editWorldMax) * 0.5f;
                            int scheduledChunks = terrainPhysics.OnTerrainEdited(
                                editWorldMin, editWorldMax, source.Version, brushCenter,
                                actorEditWorldMin, actorEditWorldMax);
                            TerrainDiagnostics.Bench(
                                $"SPARSE_EDIT_PHYSICS_APPLIED version={source.Version} " +
                                $"scheduledJoltChunks={scheduledChunks} pageCount={patch.PageCount} " +
                                $"newPages={patch.NewPageCount} boundsMin={editWorldMin} boundsMax={editWorldMax}");
                            // Validate the exact edited column after every geometry stroke,
                            // even when the optional Jolt wireframe overlay is hidden.
                            terrainPhysics.CheckSdfAlignment(brushCenter, "BRUSH");
                        }

                        TerrainDiagnostics.Bench(
                            $"SPARSE_EDIT_COMMIT_OBSERVED edits={frameCommittedEdits.Count} " +
                            $"sourceVersion={source.Version} geometryChanged={geometryChanged} " +
                            $"boundsCount={changedBounds.Length} pages={patch.PageCount} " +
                            $"newPages={patch.NewPageCount} sparseVersion={volumeSnapshot.SourceVersion}");
                    }
                    catch (Exception exception)
                    {
                        volumeBenchError =
                            $"Synchronous SparseBrick/Jolt edit failed: {exception.GetBaseException().Message}";
                        TerrainDiagnostics.Bench(
                            $"SPARSE_EDIT_SYNCHRONOUS_UPDATE_FAILED edits={frameCommittedEdits.Count} " +
                            $"sourceVersion={worldScene.WorldForRaycast.Version} error={exception}");
                    }
                }

                if (settings.ShowTerrainEditMarkers &&
                    (!editMarkersVisible ||
                     uploadedEditMarkerRevision != worldScene.EditMarkerRevision))
                {
                    TerrainEditMarker[] markers = worldScene.CaptureRecentEditMarkers();
                    renderer.QueueTerrainVolumeMarkerUpdates(
                        markers,
                        worldScene.WorldForRaycast.OriginMeters,
                        TerrainGrid.SampleSpacingMeters);
                    uploadedEditMarkerRevision = worldScene.EditMarkerRevision;
                    editMarkersVisible = true;
                }
                else if (!settings.ShowTerrainEditMarkers && editMarkersVisible)
                {
                    renderer.QueueTerrainVolumeMarkerUpdates(
                        ReadOnlySpan<TerrainEditMarker>.Empty,
                        worldScene.WorldForRaycast.OriginMeters,
                        TerrainGrid.SampleSpacingMeters);
                    editMarkersVisible = false;
                }
            }

            terrainPhysics.Update(camera.State, deltaTime);
            simulation.Update();
            while (terrainPhysics.TryDequeueColliderEdit(out TerrainSampleBounds colliderEditBounds))
                cubeGrids.RefreshTerrainSupport(colliderEditBounds);
            cubeGrids.RefreshTerrainSupport();
            drones.Update(deltaTime);
            humanoids.Update(deltaTime);
            int physicsDebugBodyCount = 0;
            if (settings.ShowCameraTool || settings.CameraMode != 0)
                physicsDebugBodyCount = terrainPhysics.CopyDebugBodies(physicsDebugBodies);

            ReadOnlySpan<TerrainPhysicsDebugBody> cameraTargets =
                physicsDebugBodies.AsSpan(0, physicsDebugBodyCount);
            cameraToolPanel.Update(camera, settings, cameraTargets);

            environment.SetRegionFrame(PlanetRegionFrame.Create(
                settings.PlanetRadiusMeters,
                settings.EnvironmentLatitudeDegrees,
                settings.EnvironmentLongitudeDegrees));
            EnvironmentFrameState environmentFrame = environment.Advance(
                deltaTime,
                new Vector2(cameraState.Target.X, cameraState.Target.Z));
            DrawPlanetCompass(window.Size, cameraState.Yaw, cameraState.Target, environmentFrame);
            if (settings.ShowCameraTool)
            {
                cameraToolPanel.Draw(
                    window.Size,
                    camera,
                    settings,
                    cameraTargets,
                    worldScene.WorldForRaycast,
                    deltaTime);
            }
            DrawTerrainPhysicsDiagnostics(
                terrainPhysics, cameraState, window.Size, settings.CameraFovDegrees);
            DrawSandboxTargetMarker(
                simulationSandboxPanel, cameraState, window.Size, settings.CameraFovDegrees);
            if (showFootholds)
                DrawFootholdDiagnostics(
                    humanoids, cameraState, window.Size, settings.CameraFovDegrees);

            UiTheme.Pop();
            ImGui.Render();

            Vector4 brushPreview =
                settings.TerrainEditingEnabled &&
                brushInputBlockReason is null &&
                terrainEditor.HasHit &&
                volumeBenchStorageInitialized &&
                volumeSnapshot is not null &&
                volumeSnapshot.ContainsWorldPosition(terrainEditor.HitPosition)
                    ? new Vector4(terrainEditor.HitPosition,
                        activeToolIsDiagnostic ? -settings.TerrainBrushRadiusMeters : settings.TerrainBrushRadiusMeters)
                    : Vector4.Zero;
            renderer.QueueTerrainAiVisionSettings(
                settings.EnableAiVision,
                settings.AiVisionNoiseIntensity,
                settings.AiVisionGridBrightness,
                settings.AiVisionContourStrength,
                (float)Glfw.Time);


            long renderStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            int visibleEntityCount = simulation.CollectRenderInstances(
                cameraState,
                new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                settings.CameraFovDegrees,
                entityRenderInstances.AsSpan(0, 4096));

            // Physics test bodies use the same Vulkan instance pass as ECS modules.
            visibleEntityCount += terrainPhysics.AppendRenderInstances(
                entityRenderInstances, visibleEntityCount);
            visibleEntityCount += cubeGrids.CollectRenderInstances(
                entityRenderInstances.AsSpan(visibleEntityCount), modelAssets);
            visibleEntityCount += drones.CollectRenderInstances(
                entityRenderInstances.AsSpan(visibleEntityCount), modelAssets);
            if (settings.ShowJoltTerrainMesh)
            {
                Vector3 wireframeFocus = simulationSandboxPanel.HasTarget
                    ? simulationSandboxPanel.SandboxTargetPos
                    : cameraState.Target;
                visibleEntityCount += terrainPhysics.AppendJoltWireframeInstances(
                    entityRenderInstances,
                    visibleEntityCount,
                    wireframeFocus,
                    80f);
            }

            // Render a static target plate aligned with the SDF surface normal.
            if (simulationSandboxPanel.HasTarget &&
                visibleEntityCount < entityRenderInstances.Length)
            {
                Vector3 normal = simulationSandboxPanel.SandboxTargetNormal;
                normal = normal.LengthSquared() > 1e-8f
                    ? Vector3.Normalize(normal)
                    : Vector3.UnitY;
                Quaternion targetRotation = RotationFromUp(normal);

                entityRenderInstances[visibleEntityCount++] = new EntityRenderData(
                    simulationSandboxPanel.SandboxTargetPos + normal * 0.10f,
                    targetRotation,
                    new Vector3(1.25f, 0.06f, 1.25f),
                    new Vector4(0.04f, 0.90f, 0.88f, 1f),
                    0,
                    0,
                    uint.MaxValue,
                    0);

                if (simulationSandboxPanel.BuildMode &&
                    visibleEntityCount < entityRenderInstances.Length)
                {
                    Quaternion ghostRotation = Quaternion.Normalize(
                        Quaternion.CreateFromAxisAngle(
                            normal,
                            simulationSandboxPanel.BuildRotationQuarterTurns * MathF.PI * 0.5f) *
                        targetRotation);
                    entityRenderInstances[visibleEntityCount++] = new EntityRenderData(
                        simulationSandboxPanel.SandboxTargetPos + normal * CubeGridSystem.CellSize * 0.5f,
                        ghostRotation,
                        new Vector3(CubeGridSystem.CellSize * 0.5f),
                        new Vector4(0.20f, 0.76f, 0.92f, 0.35f),
                        0,
                        0,
                        uint.MaxValue - 1,
                        0);
                }
            }

            ReadOnlySpan<EntityRenderData> visibleEntities =
                entityRenderInstances.AsSpan(0, visibleEntityCount);
            int humanoidCount = humanoids.CollectRenderData(
                humanoidRenderInstances, humanoidBoneMatrices, out int humanoidBoneCount);
            ReadOnlySpan<HumanoidRenderInstance> visibleHumanoids =
                humanoidRenderInstances.AsSpan(0, humanoidCount);
            ReadOnlySpan<Matrix4x4> visibleHumanoidBones =
                humanoidBoneMatrices.AsSpan(0, humanoidBoneCount);

            renderer.RenderFrame(
                cameraState.Yaw,
                cameraState.Pitch,
                cameraState.Distance,
                settings.CameraFovDegrees,
                new float3(
                    cameraState.Target.X,
                    cameraState.Target.Y,
                    cameraState.Target.Z),
                settings.HorizontalSliceHeightMeters,
                showHorizontalSlice,
                settings.TerrainVisualDiagnosticMode,
                brushPreview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                environmentFrame,
                guiBackend,
                ImGui.GetDrawData(),
                volumeBenchMode,
                visibleEntities,
                visibleHumanoids,
                visibleHumanoidBones,
                settings.EnableAiVision);

            // Exactly one diagnostics record for this completed RenderFrame.
            TerrainDiagnostics.RecordFrame(++renderedFrameSequence, frameIntervalMs);

            if (volumeBench is not null)
            {
                double renderCpuMs =
                    System.Diagnostics.Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                TerrainDiagnostics.RecordBenchFrame(
                    volumeBenchMode,
                    frameIntervalMs,
                    renderCpuMs);
            }

            Vector3 cameraOffset = new(
                -cameraState.Distance * MathF.Cos(cameraState.Pitch) * MathF.Sin(cameraState.Yaw),
                cameraState.Distance * MathF.Sin(cameraState.Pitch),
                cameraState.Distance * MathF.Cos(cameraState.Pitch) * MathF.Cos(cameraState.Yaw));
            Vector3 cameraPosition = cameraState.Target + cameraOffset;
            if (currentTime >= nextCameraHeightQueryTime)
            {
                cameraHeightAboveSdf = GetCameraHeightAboveSdf(
                    worldScene.WorldForRaycast,
                    cameraPosition);
                nextCameraHeightQueryTime = currentTime + 0.25;
            }

            TerrainDiagnostics.RecordVolumeRenderProfile(
                renderer.RenderWidth,
                renderer.RenderHeight,
                renderer.PresentModeName,
                renderer.VSyncEnabled,
                settings.EnableAiVision,
                settings.AiVisionNoiseIntensity,
                settings.AiVisionGridBrightness,
                settings.AiVisionContourStrength,
                cameraPosition,
                cameraHeightAboveSdf,
                cameraState.Pitch,
                cameraState.Yaw,
                settings.CameraFovDegrees,
                settings.TerrainVisualDiagnosticMode,
                showHorizontalSlice,
                settings.HorizontalSliceHeightMeters,
                settings.BaseRockR,
                settings.BaseRockG,
                settings.BaseRockB,
                settings.BackgroundR,
                settings.BackgroundG,
                settings.BackgroundB,
                renderer.LastTerrainGpuMilliseconds,
                VulkanTerrainRenderer.TerrainMaxRaySteps,
                VulkanTerrainRenderer.TerrainAirPageDdaEnabled,
                VulkanTerrainRenderer.TerrainFarMinStepMaxMeters,
                VulkanTerrainRenderer.TerrainFarShadingDistanceMeters);

        }

        // The snapshot worker reads the world cache. Finish it before Main disposes
        // TerrainWorldScene.
        if (volumeBench is not null)
        {
            try { volumeBench.BuildTask.GetAwaiter().GetResult(); }
            catch { /* The build error is already surfaced while the window is open. */ }
        }
    }
}
