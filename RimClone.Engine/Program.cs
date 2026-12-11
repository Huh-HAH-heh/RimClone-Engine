using System.Numerics;

using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;

using RimClone.Camera.Core;
using RimClone.Engine.Graphics;
using RimClone.Engine.Input;
using RimClone.Engine.Terrain;
using RimClone.Engine.UI;

internal static class Program
{
    private static void Main()
    {
        if (!Glfw.Init())
        {
            var errorCode = Glfw.GetError(out var errorMessage);
            throw new InvalidOperationException($"GLFW initialization failed: {errorCode}, {errorMessage}");
        }

        ScreenResolution[] supportedResolutions =
            DisplayModeCatalog.GetPrimaryMonitorModes(out ScreenResolution desktopResolution);

        EngineSettings settings = EngineSettings.Load();
        DisplayModeCatalog.ValidateSettings(settings, supportedResolutions, desktopResolution);

        var imguiContext = ImGui.CreateContext();

        try
        {
            Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
            Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

            using var window = Glfw.CreateWindow(
                new GlfwWindow.CreateInfo
                {
                    Title = "RimClone Engine | BRUTAL",
                    Size = new int2(settings.WindowWidth, settings.WindowHeight)
                });

            var terrainScene = new TerrainDemoScene();
            TerrainSurfacePacket[] initialTerrain = terrainScene.BuildInitial();
            Task<TerrainSurfaceChangeSet> densityBuild = terrainScene.BuildDensityShowcaseAsync();

            using var renderer = new VulkanTerrainRenderer(window);
            foreach (TerrainSurfacePacket packet in initialTerrain)
                renderer.UploadTerrainChunk(packet);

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

            int initialTriangles = initialTerrain.Sum(packet => packet.TriangleCount);
            Console.WriteLine(
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | density=0.20m | " +
                $"overviewTriangles={initialTriangles} | building 3D tunnel section");

            try
            {
                Run(
                    window,
                    renderer,
                    platformBackend,
                    guiBackend,
                    terrainScene,
                    densityBuild,
                    settings,
                    supportedResolutions);
            }
            finally
            {
                settings.Save();
                renderer.WaitIdle();
            }
        }
        finally
        {
            ImGui.DestroyContext(imguiContext);
            Glfw.Terminate();
        }
    }

    private static void Run(
        GlfwWindow window,
        VulkanTerrainRenderer renderer,
        GlfwBackend platformBackend,
        VulkanBackend guiBackend,
        TerrainDemoScene terrainScene,
        Task<TerrainSurfaceChangeSet> densityBuild,
        EngineSettings settings,
        ScreenResolution[] supportedResolutions)
    {
        var mainMenu = new MainMenuPanel();
        var settingsPanel = new SettingsPanel();
        var cameraInputAdapter = new GlfwCameraInputAdapter();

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
                100f,
                TerrainWorldData.WorldHalfSizeMeters)
        };

        bool autoRotate = settings.AutoRotate;
        bool showDensityVolume = settings.ShowDensityVolume;
        bool densityReady = false;
        bool densityBuildHandled = false;
        bool densityBuildFailed = false;
        bool settingsVisible = false;

        bool carveRequested = false;
        bool paintRequested = false;
        bool sectionCapRequested = false;
        bool sectionCapClearRequested = false;
        Task<TerrainSurfaceBuildResult>? terrainBuild = null;
        Task<TerrainGpuMeshData>? sectionCapBuild = null;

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
            {
                showDensityVolume = false;
                CameraState target = camera.Target;
                camera.Target = target with
                {
                    Target = Vector3.Zero,
                    Distance = TerrainWorldData.WorldSizeMeters * 1.55f
                };
                return;
            }

            if (key == GlfwKey.F2)
            {
                showDensityVolume = true;
                CameraState target = camera.Target;
                camera.Target = target with
                {
                    Target = new Vector3(0f, 50f, 0f),
                    Distance = 340f
                };
                return;
            }

            if (key == GlfwKey.E)
                carveRequested = true;
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            cameraInputAdapter.OnMouseButton(
                button,
                action == GlfwButtonAction.Press);
        };

        window.OnCursorPos += (_, position) =>
        {
            cameraInputAdapter.OnCursor(
                position.X,
                position.Y,
                settings.CameraBindings);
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
            bool cameraBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard ||
                ImGui.GetIO().WantCaptureMouse;
            cameraInputAdapter.SetEnabled(!cameraBlocked);

            Glfw.PollEvents();

            if (!densityBuildHandled && densityBuild.IsCompleted)
            {
                densityBuildHandled = true;
                try
                {
                    TerrainSurfaceChangeSet densityPackets = densityBuild.GetAwaiter().GetResult();
                    foreach (TerrainSurfacePacket packet in densityPackets.Updated)
                        renderer.UploadTerrainChunk(packet);

                    densityReady = true;
                    Console.WriteLine(
                        $"3D density section ready: tiles={densityPackets.Updated.Length} " +
                        $"triangles={densityPackets.Updated.Sum(packet => packet.TriangleCount)}");
                }
                catch (Exception error)
                {
                    showDensityVolume = false;
                    densityBuildFailed = true;
                    Console.Error.WriteLine($"3D density section build failed: {error}");
                }
            }

            if (carveRequested || paintRequested)
            {
                bool paint = paintRequested;
                carveRequested = false;
                paintRequested = false;

                if (densityReady &&
                    terrainBuild is null &&
                    sectionCapBuild is null &&
                    !terrainScene.IsBuilding)
                {
                    terrainBuild = paint
                        ? terrainScene.PaintTestPatchAsync()
                        : terrainScene.CarveTestSphereAsync();
                }
            }

            if (terrainBuild is { IsCompleted: true })
            {
                try
                {
                    TerrainSurfaceBuildResult buildResult = terrainBuild.GetAwaiter().GetResult();
                    TerrainSurfaceChangeSet changes = terrainScene.Commit(buildResult);
                    if (changes.Updated.Length > 0 || changes.Removed.Length > 0)
                        renderer.ClearSectionCap();

                    foreach (TerrainChunkCoord coordinate in changes.Removed)
                        renderer.RemoveTerrainChunk(coordinate);

                    foreach (TerrainSurfacePacket packet in changes.Updated)
                        renderer.UploadTerrainChunk(packet);

                    Console.WriteLine(
                        $"Terrain edit committed: updated={changes.Updated.Length} " +
                        $"removed={changes.Removed.Length}");
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Terrain build failed: {error}");
                }
                finally
                {
                    terrainBuild = null;
                }
            }

            double currentTime = Glfw.Time;
            float deltaTime = (float)Math.Clamp(currentTime - previousTime, 0.0, 0.1);
            previousTime = currentTime;

            cameraBlocked =
                mainMenu.IsOpen ||
                settingsVisible ||
                ImGui.GetIO().WantCaptureKeyboard ||
                ImGui.GetIO().WantCaptureMouse;
            cameraInputAdapter.SetEnabled(!cameraBlocked);

            CameraInput cameraInput = cameraInputAdapter.Consume(
                settings.CameraBindings,
                Math.Max(1, window.Size.Y),
                autoRotate);
            camera.Update(cameraInput, deltaTime);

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
                settingsVisible = settingsPanel.Draw(
                    window.Size,
                    camera,
                    ref autoRotate,
                    ref carveRequested,
                    ref paintRequested,
                    ref sectionCapRequested,
                    ref sectionCapClearRequested,
                    terrainScene.IsBuilding || sectionCapBuild is not null,
                    sectionCapBuild is not null,
                    deltaTime > 0f ? 1.0 / deltaTime : 0.0,
                    terrainScene.StorageStatistics,
                    terrainScene.MeshStatistics,
                    renderer.GpuStatistics,
                    supportedResolutions,
                    settings);

                if (!settingsVisible)
                    settingsPanel.CancelCameraKeyCapture();
            }

            TerrainSectionPlane sectionPlane = TerrainSectionPlane.Create(
                settings.SectionPlaneHeightMeters,
                settings.SectionPlaneTiltDegrees,
                settings.SectionPlaneAzimuthDegrees);

            if (sectionCapBuild is { IsCompleted: true })
            {
                try
                {
                    TerrainGpuMeshData capMesh = sectionCapBuild.GetAwaiter().GetResult();
                    if (capMesh.SectionPlaneHash == sectionPlane.Hash)
                    {
                        renderer.SetSectionCap(capMesh);
                        Console.WriteLine(
                            $"Section cap ready: vertices={capMesh.Vertices.Length:N0} " +
                            $"triangles={capMesh.Vertices.Length / 3:N0}");
                    }
                    else
                    {
                        Console.WriteLine("Section cap discarded: the section plane moved during the build.");
                    }
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"Section cap build failed: {error}");
                }
                finally
                {
                    sectionCapBuild = null;
                }
            }

            if (sectionCapClearRequested)
            {
                renderer.ClearSectionCap();
                sectionCapClearRequested = false;
            }

            if (sectionCapRequested &&
                densityReady &&
                sectionCapBuild is null &&
                terrainBuild is null &&
                !terrainScene.IsBuilding)
            {
                sectionCapRequested = false;
                TerrainSurfacePacket[] sectionPackets = terrainScene.GetDensityPackets();
                sectionCapBuild = Task.Run(() =>
                    TerrainSectionCapBuilder.Build(sectionPackets, sectionPlane));
            }

            CameraState cameraState = camera.State;
            settings.CameraRotation = cameraState.Yaw;
            settings.CameraPitch = cameraState.Pitch;
            settings.CameraDistance = cameraState.Distance;
            settings.CameraTargetX = cameraState.Target.X;
            settings.CameraTargetY = cameraState.Target.Y;
            settings.CameraTargetZ = cameraState.Target.Z;
            settings.CameraMoveSpeed = camera.MoveSpeed;
            settings.AutoRotate = autoRotate;
            settings.ShowDensityVolume = showDensityVolume;

            if (settings.ShowFps)
                ImGui.Text($"FPS: {(deltaTime > 0f ? 1.0 / deltaTime : 0.0):0}");

            ImGui.Text($"Скорость камеры: {camera.MoveSpeed:0} м/с | изменение привязки — в настройках");
            ImGui.Text("F1 — карта высот    F2 — 3D-плотность    Управление — настройки"u8);
            if (densityBuildFailed)
                ImGui.Text("Не удалось построить 3D-сечение. Подробности — в консоли."u8);
            else if (!densityReady)
                ImGui.Text("Построение 3D-среза тоннелей..."u8);
            else if (showDensityVolume)
                ImGui.Text($"3D-сечение: 0.20 м | Render Tiles: {terrainScene.LoadedTileCount}");
            UiTheme.Pop();
            ImGui.Render();

            float aspectRatio =
                Math.Max(1, window.Size.X) / (float)Math.Max(1, window.Size.Y);

            bool showOverview = !showDensityVolume || !densityReady;
            renderer.RenderFrame(
                cameraState.Yaw,
                cameraState.Pitch,
                cameraState.Distance,
                aspectRatio,
                new float3(
                    cameraState.Target.X,
                    cameraState.Target.Y,
                    cameraState.Target.Z),
                showOverview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                sectionPlane,
                settings.SectionPlaneEnabled && !showOverview,
                settings.CutHatchingColor,
                guiBackend,
                ImGui.GetDrawData());
        }
    }
}
