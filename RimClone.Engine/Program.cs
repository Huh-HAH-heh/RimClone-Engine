using System.Numerics;

using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;

using RimClone.Camera.Core;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.WorldEnvironment;
using RimClone.Engine.Graphics;
using RimClone.Engine.Input;
using RimClone.Engine.Terrain;
using RimClone.Engine.UI;

internal static class Program
{
    private static bool _showPlanetCompass = true;

    private static void DrawPlanetCompass(
        int2 viewportSize,
        float cameraYaw,
        Vector3 cameraTarget,
        in EnvironmentFrameState environment)
    {
        PlanetGeographicCoordinates cameraCoordinates =
            environment.RegionFrame.CoordinatesAt(cameraTarget);

        ImGui.SetNextWindowPos(
            new float2(Math.Max(12f, viewportSize.X - 310f), 18f),
            ImGuiCond.Always);

        if (ImGui.Begin(
                "Компас и Солнце"u8,
                ref _showPlanetCompass,
                ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        {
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
        }
        ImGui.End();
    }

    private static void Main()
    {
        if (!Glfw.Init())
        {
            var errorCode = Glfw.GetError(out var errorMessage);
            throw new InvalidOperationException($"GLFW initialization failed: {errorCode}, {errorMessage}");
        }

        string logDirectory = TerrainDiagnostics.Start();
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

        var imguiContext = ImGui.CreateContext();

        try
        {
            Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
            Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

            using var worldScene = new TerrainWorldScene(settings.TerrainLodWorkerCount);
            _ = worldScene.BuildInitial();

            using var window = Glfw.CreateWindow(
                new GlfwWindow.CreateInfo
                {
                    Title = "RimClone Engine | BRUTAL",
                    Size = new int2(settings.WindowWidth, settings.WindowHeight)
                });

            using var renderer = new VulkanTerrainRenderer(window);

            using var platformBackend = new GlfwBackend(window, GlfwBackend.ClientApi.Vulkan);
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

            UiTheme.Initialize();

            TerrainDiagnostics.Engine(
                $"renderer=BRUTAL+Vulkan1.3 world={TerrainWorldData.WorldSizeMeters}m " +
                "surface=GPU 3D clipmap | visibility=GPU compute | submission=multi-draw-indirect " +
                "CPU-terrain-draw-path=disabled");

            Console.WriteLine(
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | " +
                $"world={TerrainWorldData.WorldSizeMeters}m | GPU clipmap=1m/2m | " +
                "GPU culling + multi-draw indirect | CPU terrain draw path disabled");

            try
            {
                Run(
                    window,
                    renderer,
                    platformBackend,
                    guiBackend,
                    worldScene,
                    settings,
                    environment,
                    supportedResolutions);
            }
            finally
            {
                settings.EnvironmentStartUtc = environment.State.UtcTime;
                settings.Save();
                renderer.WaitIdle();
            }
        }
        finally
        {
            ImGui.DestroyContext(imguiContext);
            Glfw.Terminate();
            TerrainDiagnostics.Engine("Application shutdown.");
            TerrainDiagnostics.Shutdown();
        }
    }

    private static void LimitFrameRate(
        GlfwWindow window,
        double frameStartTime,
        int targetFramesPerSecond)
    {
        if (targetFramesPerSecond <= 0)
            return;

        double frameDurationSeconds = 1d / targetFramesPerSecond;
        while (!window.ShouldClose)
        {
            double remaining = frameDurationSeconds - (Glfw.Time - frameStartTime);
            if (remaining <= 0d)
                return;

            // WaitEventsTimeout yields to the OS event loop. Input/window events
            // wake it early; the deadline is rechecked before allowing another frame.
            Glfw.WaitEventsTimeout(remaining);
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
        ScreenResolution[] supportedResolutions)
    {
        var mainMenu = new MainMenuPanel();
        var settingsPanel = new SettingsPanel();
        var sectionPanel = new TerrainSectionPanel();
        var terrainEditorPanel = new TerrainEditorPanel();
        var terrainEditorInput = new TerrainEditorInput();
        var terrainEditor = new TerrainEditorController();
        var cameraInputAdapter = new GlfwCameraInputAdapter();
        long uploadedEditMarkerRevision = -1;
        bool editMarkersVisible = false;
        float markerUploadAccumulator = 0f;

        TerrainDiagnostics.Camera(
            $"BINDINGS pan={settings.CameraBindings.PanButton}+{settings.CameraBindings.PanModifier} " +
            $"orbit={settings.CameraBindings.OrbitButton}+{settings.CameraBindings.OrbitModifier} " +
            $"orbitSecondary={settings.CameraBindings.OrbitSecondaryButton}+{settings.CameraBindings.OrbitSecondaryModifier} " +
            $"speedWheel={settings.CameraBindings.SpeedPrimaryButton}");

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

        window.OnKey += (_, key, _, action, _) =>
        {
            bool down = action != GlfwKeyAction.Release;
            cameraInputAdapter.OnKey(key, down);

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

            if (mainMenu.IsOpen || settingsVisible || ImGui.GetIO().WantCaptureKeyboard)
                return;

            if (key == GlfwKey.F1)
                SetWorldSurfaceView();
            else if (key == GlfwKey.F2)
                SetHorizontalSliceView();
            else if (key == GlfwKey.F3)
                sectionPanelVisible = !sectionPanelVisible;
            else if (key == GlfwKey.F4)
            {
                settings.ShowTerrainEditor = !settings.ShowTerrainEditor;
                if (!settings.ShowTerrainEditor)
                    terrainEditorInput.Reset();
            }
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            bool down = action == GlfwButtonAction.Press;
            cameraInputAdapter.OnMouseButton(button, down);
            terrainEditorInput.OnMouseButton(button, down);

            if (button == GlfwMouseButton.Left && down)
            {
                TerrainDiagnostics.Editor(
                    $"RAW_LMB_DOWN editorVisible={settings.ShowTerrainEditor} " +
                    $"brushEnabled={settings.TerrainEditingEnabled} " +
                    $"guiCapture={ImGui.GetIO().WantCaptureMouse} " +
                    $"cursor={terrainEditorInput.CursorPosition}");
            }
        };

        window.OnCursorPos += (_, position) =>
        {
            cameraInputAdapter.OnCursor(
                position.X,
                position.Y,
                settings.CameraBindings);
            terrainEditorInput.OnCursor(position.X, position.Y);
        };

        window.OnScroll += (_, offset) =>
        {
            cameraInputAdapter.OnScroll(
                (float)offset.Y,
                settings.CameraBindings);
        };

        double previousTime = Glfw.Time;

        while (!window.ShouldClose)
        {
            double frameStartTime = Glfw.Time;
            bool cameraBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard ||
                ImGui.GetIO().WantCaptureMouse ||
                (settings.ShowTerrainEditor &&
                 settings.TerrainEditingEnabled &&
                 terrainEditorInput.PrimaryDown);
            cameraInputAdapter.SetEnabled(!cameraBlocked);

            Glfw.PollEvents();

            // Keep a valid cursor position even when the user clicks without
            // moving the pointer after the editor/window was opened.
            Glfw.PInvoke.GetCursorPos(window, out double cursorX, out double cursorY);
            terrainEditorInput.OnCursor(cursorX, cursorY);

            double currentTime = Glfw.Time;
            double frameIntervalMs = Math.Max(0d, currentTime - previousTime) * 1000d;
            float deltaTime = (float)Math.Clamp(currentTime - previousTime, 0.0, 0.1);
            previousTime = currentTime;

            cameraBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard ||
                ImGui.GetIO().WantCaptureMouse ||
                (settings.ShowTerrainEditor &&
                 settings.TerrainEditingEnabled &&
                 terrainEditorInput.PrimaryDown);
            cameraInputAdapter.SetEnabled(!cameraBlocked);

            CameraInput cameraInput = cameraInputAdapter.Consume(
                settings.CameraBindings,
                Math.Max(1, window.Size.Y),
                autoRotate);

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
                settingsVisible = settingsPanel.Draw(
                    window.Size,
                    camera,
                    ref autoRotate,
                    frameIntervalMs > 0d ? 1000d / frameIntervalMs : 0d,
                    worldScene.BaseDensityCacheStatistics,
                    worldScene.StorageStatistics,
                    worldScene.MeshStatistics,
                    renderer.GpuStatistics,
                    worldScene.LodStatistics,
                    worldScene.LodMissingPacketCount,
                    worldScene.LodQueuedRequestCount,
                    worldScene.LodInFlightCount,
                    worldScene.LodDesiredChunkCount,
                    worldScene.LodWorkerCount,
                    worldScene.LodBuildError,
                    supportedResolutions,
                    settings);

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

            if (settings.ShowFps)
                ImGui.Text($"FPS: {(frameIntervalMs > 0d ? 1000d / frameIntervalMs : 0d):0}");

            ImGui.Text($"Скорость камеры: {camera.MoveSpeed:0} м/с | управление — настройки");
            ImGui.Text("Главный ориентир: центральная горная вершина (~99 м).");
            ImGui.Text("F1 — поверхность    F2 — сечение    F3 — панель сечения    F4 — редактор");
            ImGui.SameLine();
            if (ImGui.Button("Сечение"u8))
                sectionPanelVisible = !sectionPanelVisible;
            ImGui.SameLine();
            if (ImGui.Button("Редактор"u8))
                settings.ShowTerrainEditor = !settings.ShowTerrainEditor;

            ImGui.Text(
                "GPU visibility: compute frustum culling | 16 GPU page commands | " +
                "one multi-draw indirect submission | CPU chunk traversal OFF");
            ImGui.Text(
                "GPU geometry readback: OFF | current terrain material groups: 1");

            if (showHorizontalSlice)
                ImGui.Text(
                    $"SDF clipping | Y={settings.HorizontalSliceHeightMeters:0.0} м | " +
                    $"поверхность: {worldScene.SurfaceTriangleCount:N0} треугольников");

            bool previousSectionView = showHorizontalSlice;
            float sectionHeight = settings.HorizontalSliceHeightMeters;
            sectionPanel.Draw(
                window.Size,
                ref sectionPanelVisible,
                ref showHorizontalSlice,
                ref sectionHeight,
                worldScene.SurfaceTriangleCount);
            settings.HorizontalSliceHeightMeters = sectionHeight;

            if (previousSectionView != showHorizontalSlice)
            {
                if (showHorizontalSlice)
                    SetHorizontalSliceView();
                else
                    SetWorldSurfaceView(hideSectionPanel: false);
            }

            terrainEditorPanel.Draw(
                window.Size,
                settings,
                terrainEditor.HasHit,
                terrainEditor.HitPosition,
                terrainEditor.HitNormal,
                terrainEditor.HitSide,
                terrainEditor.HasHit && worldScene.ContainsDetailPosition(terrainEditor.HitPosition),
                terrainEditor.IsPainting,
                terrainEditor.HasPendingClick,
                terrainEditor.Status,
                worldScene.RecentEditMarkerCount,
                worldScene.CanEdit,
                worldScene.IsBuildingDetail,
                worldScene.IsBuildingOverview,
                worldScene.FastLodEditCount,
                worldScene.IsSynchronizingEdits);

            terrainEditor.Update(
                worldScene,
                terrainEditorInput,
                camera.State,
                new Vector2(Math.Max(1, window.Size.X), Math.Max(1, window.Size.Y)),
                TerrainBrushCatalog.Get(settings.TerrainBrushIndex),
                settings.TerrainBrushRadiusMeters,
                settings.TerrainBrushStrength,
                settings.TerrainBrushMaterialId,
                deltaTime,
                settings.ShowTerrainEditor &&
                settings.TerrainEditingEnabled &&
                !mainMenu.IsOpen &&
                !settingsVisible &&
                !ImGui.GetIO().WantCaptureMouse,
                showHorizontalSlice,
                settings.HorizontalSliceHeightMeters);

            float aspectRatio =
                Math.Max(1, window.Size.X) / (float)Math.Max(1, window.Size.Y);

            worldScene.UpdateGpuEdits();
            TerrainFastLodEdit[] committedDensityEdits =
                worldScene.DrainCommittedGpuDensityEdits();
            if (committedDensityEdits.Length > 0)
                renderer.QueueGpuDensityEdits(committedDensityEdits);

            // CPU LOD selection, chunk enumeration and indexed mesh uploads are
            // intentionally not scheduled in the GPU-driven terrain path.
            const double lodUpdateMs = 0d;
            const double lodUploadMs = 0d;

            environment.SetRegionFrame(PlanetRegionFrame.Create(
                settings.PlanetRadiusMeters,
                settings.EnvironmentLatitudeDegrees,
                settings.EnvironmentLongitudeDegrees));
            EnvironmentFrameState environmentFrame = environment.Advance(
                deltaTime,
                new Vector2(cameraState.Target.X, cameraState.Target.Z));
            DrawPlanetCompass(window.Size, cameraState.Yaw, cameraState.Target, environmentFrame);

            UiTheme.Pop();
            ImGui.Render();

            Vector4 brushPreview =
                settings.ShowTerrainEditor &&
                settings.TerrainEditingEnabled &&
                terrainEditor.HasHit
                    ? new Vector4(terrainEditor.HitPosition, settings.TerrainBrushRadiusMeters)
                    : Vector4.Zero;

            renderer.RenderFrame(
                cameraState.Yaw,
                cameraState.Pitch,
                cameraState.Distance,
                aspectRatio,
                new float3(
                    cameraState.Target.X,
                    cameraState.Target.Y,
                    cameraState.Target.Z),
                settings.HorizontalSliceHeightMeters,
                showHorizontalSlice,
                worldScene.UseDetailedSurface,
                settings.ShowTriangleWireframe,
                worldScene.DetailBounds,
                worldScene.DetailYBounds,
                brushPreview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                environmentFrame,
                guiBackend,
                ImGui.GetDrawData());

            LimitFrameRate(window, frameStartTime, settings.FrameRateLimit);

            if (TerrainDiagnostics.RecordFrameTiming(
                    frameIntervalMs,
                    lodUpdateMs,
                    worldScene.LodSelectionMilliseconds,
                    worldScene.LodSelectionWorkerRuns,
                    lodUploadMs,
                    worldScene.LodQueuedRequestCount,
                    worldScene.LodInFlightCount,
                    worldScene.LodWorkerCount,
                    worldScene.LodStatistics.LeafCount))
            {
                TerrainDiagnostics.RecordSnapshot(
                    worldScene.LodStatistics,
                    worldScene.LodMissingPacketCount,
                    worldScene.LodRegularCaptureBacklogCount,
                    worldScene.LodUrgentCaptureBacklogCount,
                    worldScene.LodRetryCaptureBacklogCount,
                    worldScene.LodQueuedRequestCount,
                    worldScene.LodInFlightCount,
                    worldScene.LodDesiredChunkCount,
                    worldScene.LodWorkerCount,
                    worldScene.StorageStatistics,
                    worldScene.BaseDensityCacheStatistics,
                    worldScene.MeshStatistics,
                    renderer.GpuStatistics);
            }
        }
    }
}
