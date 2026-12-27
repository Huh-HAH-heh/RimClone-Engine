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
            TerrainSurfacePacket[] initialTerrain = worldScene.BuildInitial();

            using var window = Glfw.CreateWindow(
                new GlfwWindow.CreateInfo
                {
                    Title = "RimClone Engine | BRUTAL",
                    Size = new int2(settings.WindowWidth, settings.WindowHeight)
                });

            using var renderer = new VulkanTerrainRenderer(window);
            foreach (TerrainSurfacePacket packet in initialTerrain)
                renderer.UploadTerrainChunk(packet);
            renderer.ReleaseLegacyTerrainMeshResidency("SparseBrick primary startup");
            TerrainDiagnostics.Engine(
                $"STARTUP_RENDER_BACKEND backend=SparseBrick initialMeshPackets={initialTerrain.Length} " +
                $"legacyGpuChunks={renderer.TerrainChunkCount}");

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
                $"surface=uniform-source-step-{worldScene.ActiveMeshStepMeters:0.00}m " +
                $"initialTriangles={initialTerrain.Sum(packet => packet.TriangleCount)}");

            Console.WriteLine(
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | " +
                $"world={TerrainWorldData.WorldSizeMeters}m | source={TerrainGrid.SampleSpacingMeters:0.00}m | " +
                $"surfaceTriangles={initialTerrain.Sum(packet => packet.TriangleCount):N0}");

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

        TerrainVolumeBenchRuntime? volumeBench = null;
        TerrainVolumeBenchSnapshot? volumeSnapshot = null;
        TerrainVolumeBenchMode volumeBenchMode = TerrainVolumeBenchMode.SparseBrick;
        bool volumeBenchRequested = true;
        var sparseCommittedEdits = new System.Collections.Concurrent.ConcurrentQueue<TerrainCommittedEdit>();
        Task<TerrainVolumePagePatchBatch>? sparsePagePatchTask = null;
        var sparsePatchBounds = new List<TerrainSampleBounds>(8);
        bool volumeBenchStorageInitialized = false;
        bool volumeBenchStorageAttempted = false;
        bool volumeBenchAutoSelectWhenReady = true;
        bool volumeBenchNanoAutoSelectWhenReady = false;
        bool nanoGridUploadAttempted = false;
        bool volumeBenchDiscardRequested = false;
        string volumeBenchError = string.Empty;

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
                settings.ShowTerrainEditor =
                    volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                    volumeBenchStorageInitialized &&
                    !settings.ShowTerrainEditor;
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
            if (volumeBenchRequested &&
                volumeBench is null &&
                !terrainEditor.IsPainting &&
                !worldScene.IsSynchronizingEdits)
            {
                volumeBenchRequested = false;
                terrainEditorInput.Reset();
                settings.ShowTerrainEditor = false;
                TerrainDiagnostics.Bench(
                    $"REQUEST_ACCEPTED editPainting={terrainEditor.IsPainting} " +
                    $"synchronizing={worldScene.IsSynchronizingEdits} previousBackend={volumeBenchMode}");
                volumeBenchDiscardRequested = false;
                volumeBench = new TerrainVolumeBenchRuntime(worldScene.WorldForRaycast);
                TerrainDiagnostics.Bench("SNAPSHOT_BUILD_STARTED");
            }

            if (volumeBench is not null)
            {
                if (volumeBench.BuildTask.IsFaulted)
                {
                    volumeBenchError = volumeBench.BuildTask.Exception?.GetBaseException().Message
                        ?? "Volume snapshot build failed.";
                    TerrainDiagnostics.Bench($"SNAPSHOT_TASK_FAULTED error={volumeBench.BuildTask.Exception}");
                    volumeBench = null;
                    volumeSnapshot = null;
                    volumeBenchStorageInitialized = false;
                    volumeBenchStorageAttempted = false;
                    nanoGridUploadAttempted = false;
                    volumeBenchNanoAutoSelectWhenReady = false;
                    volumeBenchDiscardRequested = false;
                }
                else if (volumeBench.BuildTask.IsCompletedSuccessfully &&
                         !volumeBenchStorageInitialized &&
                         !volumeBenchStorageAttempted)
                {
                    volumeBenchStorageAttempted = true;
                    try
                    {
                        volumeSnapshot = volumeBench.BuildTask.GetAwaiter().GetResult();
                        if (volumeBenchMode == TerrainVolumeBenchMode.MainMesh &&
                            !volumeBenchAutoSelectWhenReady &&
                            !volumeBenchNanoAutoSelectWhenReady)
                        {
                            TerrainDiagnostics.Bench(
                                $"SNAPSHOT_READY_DEFERRED backend=MainMesh sourceVersion={volumeSnapshot.SourceVersion} " +
                                $"pages={volumeSnapshot.Tiles.Length:N0} cpuBytes={volumeSnapshot.CpuPayloadBytes:N0}");
                        }
                        else
                        {
                            renderer.ReleaseLegacyTerrainMeshResidency(
                                $"activate volume backend {volumeBenchMode}");
                            renderer.InitializeTerrainVolumeBenchStorage(volumeSnapshot);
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
                                    Distance = 820f
                                };
                            }
                            TerrainDiagnostics.Bench(
                                $"SPARSE_BACKEND_READY pages={volumeSnapshot.Tiles.Length:N0} " +
                                $"sourceVersion={volumeSnapshot.SourceVersion} " +
                                $"cpuBytes={volumeSnapshot.CpuPayloadBytes:N0} " +
                                $"gpuBytes={renderer.TerrainBenchGpuBytes:N0}");
                        }
                    }
                    catch (Exception exception)
                    {
                        volumeBenchError = exception.Message;
                        TerrainDiagnostics.Bench($"SPARSE_BACKEND_INIT_FAILED error={exception}");
                    }
                }

                if (volumeBenchStorageInitialized &&
                    !nanoGridUploadAttempted &&
                    (volumeBenchMode == TerrainVolumeBenchMode.NanoVdb ||
                     volumeBenchNanoAutoSelectWhenReady))
                {
                    volumeBench.StartNanoConverter();
                    if (volumeBench.TryGetNanoGrid(out string nanoGridPath))
                    {
                        try
                        {
                            renderer.InitializeTerrainVolumeBenchNanoVdb(nanoGridPath);
                            nanoGridUploadAttempted = true;
                            volumeBench.MarkNanoVdbLoaded();
                            if (volumeBenchNanoAutoSelectWhenReady)
                            {
                                volumeBenchMode = TerrainVolumeBenchMode.NanoVdb;
                                volumeBenchNanoAutoSelectWhenReady = false;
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
                                    Distance = 820f
                                };
                                TerrainDiagnostics.Bench("MODE_AUTO_SELECTED backend=NanoVDB reason=converter-upload-and-pipeline-ready");
                            }
                            TerrainDiagnostics.Bench(
                                $"NANOVDB_BACKEND_READY gpuBytes={renderer.TerrainBenchGpuBytes:N0} " +
                                $"sourceVersion={renderer.TerrainBenchSourceVersion} status={renderer.TerrainBenchNanoStatus}");
                        }
                        catch (Exception exception)
                        {
                            nanoGridUploadAttempted = true;
                            volumeBenchError = exception.Message;
                            TerrainDiagnostics.Bench($"NANOVDB_BACKEND_UPLOAD_FAILED error={exception}");
                        }
                    }
                    else if (volumeBench.NanoConverterTask is { IsFaulted: true } failedConverter)
                    {
                        nanoGridUploadAttempted = true;
                        volumeBenchError = failedConverter.Exception?.GetBaseException().Message
                            ?? "NanoVDB converter failed.";
                        TerrainDiagnostics.Bench(
                            $"NANOVDB_CONVERTER_TASK_FAULTED error={failedConverter.Exception}");
                    }
                }
            }

            if (volumeBenchDiscardRequested &&
                volumeBenchMode == TerrainVolumeBenchMode.MainMesh &&
                volumeBench is not null &&
                !volumeBenchRequested &&
                !volumeBenchAutoSelectWhenReady &&
                !volumeBenchNanoAutoSelectWhenReady &&
                !volumeBenchStorageInitialized &&
                volumeBench.BuildTask.IsCompleted &&
                (volumeBench.NanoConverterTask is null ||
                 volumeBench.NanoConverterTask.IsCompleted))
            {
                long discardedVersion = volumeSnapshot?.SourceVersion ?? -1;
                volumeBench = null;
                volumeSnapshot = null;
                volumeBenchStorageAttempted = false;
                nanoGridUploadAttempted = false;
                volumeBenchDiscardRequested = false;
                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_DISCARDED backend=MainMesh sourceVersion={discardedVersion} reason=return-to-editing");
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
                    deltaTime > 0f ? 1.0 / deltaTime : 0.0,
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
                    settings,
                    volumeBenchMode,
                    volumeBenchRequested,
                    renderer.TerrainBenchSparseReady,
                    renderer.TerrainBenchNanoReady,
                    renderer.TerrainBenchNanoStatus,
                    renderer.TerrainBenchShaderFloat64Supported,
                    volumeBench?.Status ?? "Снимок стенда не создан",
                    volumeBenchError,
                    out TerrainVolumeBenchAction volumeBenchAction);

                switch (volumeBenchAction)
                {
                    case TerrainVolumeBenchAction.MainMesh:
                        if (volumeBenchStorageInitialized)
                        {
                            renderer.ReleaseTerrainVolumeBenchStorage();
                            volumeBenchStorageInitialized = false;
                            nanoGridUploadAttempted = false;
                        }
                        volumeBenchMode = TerrainVolumeBenchMode.MainMesh;
                        volumeBenchRequested = false;
                        volumeBenchAutoSelectWhenReady = false;
                        volumeBenchNanoAutoSelectWhenReady = false;
                        volumeBenchStorageAttempted = volumeSnapshot is not null;
                        volumeBenchDiscardRequested = volumeBench is not null;
                        TerrainDiagnostics.Bench("BACKEND_SELECTED backend=MainMesh ready=true");
                        break;

                    case TerrainVolumeBenchAction.SparseBrick:
                        volumeBenchDiscardRequested = false;
                        volumeBenchError = string.Empty;
                        volumeBenchNanoAutoSelectWhenReady = false;
                        if (renderer.TerrainBenchSparseReady)
                        {
                            renderer.ReleaseLegacyTerrainMeshResidency("SparseBrick selected in settings");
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

                    case TerrainVolumeBenchAction.NanoVdb:
                        volumeBenchDiscardRequested = false;
                        volumeBenchError = string.Empty;
                        volumeBenchAutoSelectWhenReady = false;
                        if (!renderer.TerrainBenchShaderFloat64Supported)
                        {
                            volumeBenchNanoAutoSelectWhenReady = false;
                            volumeBenchError =
                                "Выбранный Vulkan GPU не поддерживает shaderFloat64, необходимый текущему PNanoVDB GLSL.";
                            TerrainDiagnostics.Bench(
                                $"BACKEND_REJECTED backend=NanoVDB reason=shaderFloat64-unsupported " +
                                $"deviceSupportsFloat64={renderer.TerrainBenchShaderFloat64Supported}");
                        }
                        else if (renderer.TerrainBenchNanoReady)
                        {
                            volumeBenchMode = TerrainVolumeBenchMode.NanoVdb;
                            volumeBenchNanoAutoSelectWhenReady = false;
                            TerrainDiagnostics.Bench("BACKEND_SELECTED backend=NanoVDB ready=true");
                        }
                        else
                        {
                            volumeBenchNanoAutoSelectWhenReady = true;
                            if (volumeBench is null)
                            {
                                volumeBenchRequested = true;
                                TerrainDiagnostics.Bench("BACKEND_REQUESTED backend=NanoVDB prerequisite=shared-snapshot-and-converter");
                            }
                            else
                            {
                                if (volumeSnapshot is not null && !volumeBenchStorageInitialized)
                                    volumeBenchStorageAttempted = false;
                                TerrainDiagnostics.Bench(
                                    $"BACKEND_PENDING backend=NanoVDB sparseReady={renderer.TerrainBenchSparseReady} " +
                                    $"nanoReady={renderer.TerrainBenchNanoReady} status={volumeBench.Status}");
                            }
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

            if (settings.ShowFps)
                ImGui.Text($"FPS: {(deltaTime > 0f ? 1.0 / deltaTime : 0.0):0}");

            ImGui.Text($"Скорость камеры: {camera.MoveSpeed:0} м/с | управление — настройки");
            ImGui.Text("Главный ориентир: центральная горная вершина (~99 м).");
            ImGui.Text("F1 — поверхность    F2 — сечение    F3 — панель сечения    F4 — редактор");
            ImGui.Text("Рендерер: Sparse Brick / Vulkan raymarch — камера, сечения и кисти работают по общему SDF.");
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
                ImGui.Text($"Pending SDF page edits: {sparseCommittedEdits.Count + (sparsePagePatchTask is null ? 0 : 1)}");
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
                $"edit queue: {sparseCommittedEdits.Count + (worldScene.IsSynchronizingEdits ? 1 : 0)} | " +
                $"uploaded GPU revision: {renderer.TerrainBenchSourceVersion}");
            if (showHorizontalSlice)
                ImGui.Text($"GPU SDF slice | Y={settings.HorizontalSliceHeightMeters:0.0} м");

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

            terrainEditorPanel.Draw(
                window.Size,
                settings,
                terrainEditor.HasHit,
                terrainEditor.HitPosition,
                terrainEditor.HitNormal,
                terrainEditor.HitSide,
                terrainEditor.HasHit &&
                worldScene.ContainsDetailPosition(terrainEditor.HitPosition) &&
                volumeSnapshot is not null &&
                volumeSnapshot.ContainsWorldPosition(terrainEditor.HitPosition),
                terrainEditor.IsPainting,
                terrainEditor.HasPendingClick,
                terrainEditor.Status,
                worldScene.RecentEditMarkerCount,
                worldScene.CanEdit &&
                volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                volumeBenchStorageInitialized &&
                volumeSnapshot is not null &&
                !volumeBenchRequested,
                false,
                false,
                sparseCommittedEdits.Count +
                    (sparsePagePatchTask is null ? 0 : 1) +
                    (worldScene.IsSynchronizingEdits ? 1 : 0),
                worldScene.IsSynchronizingEdits ||
                    sparseCommittedEdits.Count > 0 ||
                    sparsePagePatchTask is not null);

            if (volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                volumeBenchStorageInitialized &&
                volumeSnapshot is not null)
            {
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
                    !volumeBenchRequested &&
                    !mainMenu.IsOpen &&
                    !settingsVisible &&
                    !ImGui.GetIO().WantCaptureMouse,
                    showHorizontalSlice,
                    settings.HorizontalSliceHeightMeters,
                    volumeSnapshot);
            }

            if (volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                volumeBenchStorageInitialized &&
                volumeSnapshot is not null)
            {
                worldScene.ProcessSparseEdits();
                while (worldScene.TryDequeueCommittedEdit(out TerrainCommittedEdit committedEdit))
                {
                    sparseCommittedEdits.Enqueue(committedEdit);
                    TerrainDiagnostics.Bench(
                        $"SPARSE_EDIT_COMMIT_OBSERVED id={committedEdit.Id} version={committedEdit.SourceVersion} " +
                        $"bounds={committedEdit.ChangedBounds}");
                }

                if (sparsePagePatchTask is { IsCompleted: true } completedPatchTask)
                {
                    try
                    {
                        TerrainVolumePagePatchBatch patch = completedPatchTask.GetAwaiter().GetResult();
                        if (patch.PageCount > 0)
                            renderer.QueueTerrainVolumePageUpdates(patch);
                        sparsePatchBounds.Clear();
                        TerrainDiagnostics.Bench(
                            $"SPARSE_EDIT_PATCH_READY version={patch.SourceVersion} pages={patch.PageCount}");
                    }
                    catch (Exception exception)
                    {
                        volumeBenchError = $"Sparse page update failed: {exception.GetBaseException().Message}";
                        TerrainDiagnostics.Bench(
                            $"SPARSE_EDIT_PATCH_FAILED retryBounds={sparsePatchBounds.Count} error={exception}");
                    }
                    sparsePagePatchTask = null;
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

                if (sparsePagePatchTask is null &&
                    (sparseCommittedEdits.Count > 0 || sparsePatchBounds.Count > 0))
                {
                    while (sparseCommittedEdits.TryDequeue(out TerrainCommittedEdit edit))
                        sparsePatchBounds.Add(edit.ChangedBounds);

                    TerrainLodSelectionSnapshot source =
                        worldScene.WorldForRaycast.CaptureLodSelectionSnapshot();
                    TerrainVolumeBenchSnapshot activeSnapshot = volumeSnapshot;
                    TerrainSampleBounds[] patchBounds = sparsePatchBounds.ToArray();
                    sparsePagePatchTask = Task.Run(
                        () => TerrainVolumeBenchSnapshot.BuildPagePatches(
                            source, activeSnapshot, patchBounds));
                }
            }

            float aspectRatio =
                Math.Max(1, window.Size.X) / (float)Math.Max(1, window.Size.Y);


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
                terrainEditor.HasHit &&
                volumeSnapshot is not null &&
                volumeSnapshot.ContainsWorldPosition(terrainEditor.HitPosition)
                    ? new Vector4(terrainEditor.HitPosition, settings.TerrainBrushRadiusMeters)
                    : Vector4.Zero;

            long renderStarted = System.Diagnostics.Stopwatch.GetTimestamp();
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
                settings.ShowHiddenTriangleEdges,
                worldScene.DetailBounds,
                worldScene.DetailYBounds,
                brushPreview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                environmentFrame,
                guiBackend,
                ImGui.GetDrawData(),
                volumeBenchMode);

            if (volumeBench is not null)
            {
                double renderCpuMs =
                    System.Diagnostics.Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds;
                TerrainDiagnostics.RecordBenchFrame(
                    volumeBenchMode,
                    frameIntervalMs,
                    renderCpuMs);
            }

            if (volumeBenchMode == TerrainVolumeBenchMode.SparseBrick &&
                !volumeBenchRequested &&
                volumeBenchStorageInitialized &&
                TerrainDiagnostics.RecordFrameTiming(
                    frameIntervalMs,
                    0d,
                    0d,
                    0,
                    0d,
                    0,
                    0,
                    0,
                    0))
            {
                TerrainDiagnostics.RecordSnapshot(
                    default,
                    sparseCommittedEdits.Count,
                    0,
                    0,
                    0,
                    sparseCommittedEdits.Count,
                    sparsePagePatchTask is null ? 0 : 1,
                    volumeSnapshot?.Tiles.Length ?? 0,
                    0,
                    worldScene.StorageStatistics,
                    worldScene.BaseDensityCacheStatistics,
                    default,
                    default);
            }
        }

        // The snapshot worker reads the world cache. Finish it before Main disposes
        // TerrainWorldScene; likewise, don't orphan the optional converter process.
        if (sparsePagePatchTask is not null)
        {
            try { sparsePagePatchTask.GetAwaiter().GetResult(); }
            catch { /* The update failure was already reported during the run. */ }
        }

        if (volumeBench is not null)
        {
            try { volumeBench.BuildTask.GetAwaiter().GetResult(); }
            catch { /* The build error is already surfaced while the window is open. */ }
        }
    }
}
