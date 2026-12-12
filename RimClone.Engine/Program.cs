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

            var worldScene = new TerrainWorldScene();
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

            Console.WriteLine(
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | " +
                $"world={TerrainWorldData.WorldSizeMeters}m | density=0.20m | " +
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
        TerrainWorldScene worldScene,
        EngineSettings settings,
        ScreenResolution[] supportedResolutions)
    {
        var mainMenu = new MainMenuPanel();
        var settingsPanel = new SettingsPanel();
        var sectionPanel = new TerrainSectionPanel();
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
                TerrainWorldData.WorldHeightMeters,
                TerrainWorldData.WorldHalfSizeMeters)
        };

        bool autoRotate = settings.AutoRotate;
        bool showHorizontalSlice = settings.ShowHorizontalSlice;
        bool horizontalSliceReady = false;
        float appliedSliceHeight = settings.HorizontalSliceHeightMeters;
        bool horizontalSliceFailed = false;
        bool horizontalSliceRequested = false;
        bool settingsVisible = false;
        bool sectionPanelVisible = settings.ShowHorizontalSlice;

        Task<TerrainHorizontalSliceResult>? horizontalSliceBuild = null;
        float pendingSliceHeight = settings.HorizontalSliceHeightMeters;

        if (showHorizontalSlice)
            StartHorizontalSliceBuild();

        void StartHorizontalSliceBuild()
        {
            if (horizontalSliceBuild is not null)
                return;

            pendingSliceHeight = settings.HorizontalSliceHeightMeters;
            horizontalSliceBuild = worldScene.BuildHorizontalSliceAsync(pendingSliceHeight);
            horizontalSliceFailed = false;
        }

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
                Target = Vector3.Zero,
                Distance = TerrainWorldData.WorldSizeMeters * 1.65f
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
                Distance = TerrainWorldData.WorldSizeMeters * 1.65f
            };

            float requestedHeight = MathF.Round(
                Math.Clamp(settings.HorizontalSliceHeightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
                TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;
            if (horizontalSliceBuild is null &&
                (!horizontalSliceReady ||
                 MathF.Abs(requestedHeight - appliedSliceHeight) > 0.001f))
                horizontalSliceRequested = true;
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

            if (horizontalSliceBuild is { IsCompleted: true })
            {
                try
                {
                    TerrainHorizontalSliceResult result =
                        horizontalSliceBuild.GetAwaiter().GetResult();

                    if (worldScene.IsHorizontalSliceCurrent(result, settings.HorizontalSliceHeightMeters))
                    {
                        worldScene.SetHorizontalSlice(result);
                        renderer.UploadTerrainChunk(result.Packet);
                        renderer.UploadTerrainChunk(result.AbovePacket);
                        horizontalSliceReady = true;
                        appliedSliceHeight = result.HeightMeters;
                        horizontalSliceRequested = false;

                        float requestedHeight = MathF.Round(
                            Math.Clamp(settings.HorizontalSliceHeightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
                            TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;
                        if (showHorizontalSlice &&
                            MathF.Abs(requestedHeight - result.HeightMeters) > 0.001f)
                            horizontalSliceRequested = true;

                        Console.WriteLine(
                            $"World horizontal slice ready: Y={result.HeightMeters:0.00}m | " +
                            $"triangles={result.Packet.TriangleCount:N0}");
                    }
                    else
                    {
                        Console.WriteLine("Horizontal slice discarded: newer height requested; keeping the active GPU mesh.");
                        horizontalSliceRequested = showHorizontalSlice;
                    }
                }
                catch (Exception error)
                {
                    horizontalSliceFailed = true;
                    Console.Error.WriteLine($"World horizontal slice build failed: {error}");
                }
                finally
                {
                    horizontalSliceBuild = null;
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
                bool previousView = settings.ShowHorizontalSlice;
                settingsVisible = settingsPanel.Draw(
                    window.Size,
                    camera,
                    ref autoRotate,
                    deltaTime > 0f ? 1.0 / deltaTime : 0.0,
                    worldScene.StorageStatistics,
                    worldScene.MeshStatistics,
                    renderer.GpuStatistics,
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

            if (horizontalSliceRequested && horizontalSliceBuild is null)
            {
                horizontalSliceRequested = false;
                StartHorizontalSliceBuild();
            }

            CameraState cameraState = camera.State;
            if (showHorizontalSlice)
            {
                CameraState target = camera.Target;
                float activeHeight = horizontalSliceReady
                    ? appliedSliceHeight
                    : settings.HorizontalSliceHeightMeters;
                camera.Target = target with
                {
                    Target = new Vector3(
                        target.Target.X,
                        activeHeight,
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
            ImGui.Text("F1 — поверхность мира    F2 — сечение    F3 — панель сечения    Управление — настройки");
            ImGui.SameLine();
            if (ImGui.Button("Сечение"u8))
                sectionPanelVisible = !sectionPanelVisible;

            if (showHorizontalSlice)
            {
                if (horizontalSliceFailed)
                    ImGui.Text("Не удалось построить срез мира. Подробности — в консоли.");
                else if (horizontalSliceBuild is not null)
                    ImGui.Text($"Построение горизонтального среза всего мира | Y={pendingSliceHeight:0.0} м...");
                else if (horizontalSliceReady)
                    ImGui.Text(
                        $"Горизонтальный срез всего мира | Y={appliedSliceHeight:0.00} м | " +
                        $"треугольников: {worldScene.HorizontalSliceTriangleCount:N0}");
                else
                    ImGui.Text("Горизонтальный срез ещё не построен.");
            }

            bool previousSectionView = showHorizontalSlice;
            float sectionHeight = settings.HorizontalSliceHeightMeters;
            sectionPanel.Draw(
                window.Size,
                ref sectionPanelVisible,
                ref showHorizontalSlice,
                ref sectionHeight,
                ref horizontalSliceRequested,
                horizontalSliceBuild is not null,
                horizontalSliceReady,
                appliedSliceHeight,
                worldScene.HorizontalSliceTriangleCount,
                worldScene.AboveSectionTriangleCount);
            settings.HorizontalSliceHeightMeters = sectionHeight;

            if (previousSectionView != showHorizontalSlice)
            {
                if (showHorizontalSlice)
                    SetHorizontalSliceView();
                else
                    SetWorldSurfaceView(hideSectionPanel: false);
            }

            UiTheme.Pop();
            ImGui.Render();

            float aspectRatio =
                Math.Max(1, window.Size.X) / (float)Math.Max(1, window.Size.Y);

            bool renderHorizontalSlice = showHorizontalSlice && horizontalSliceReady;
            renderer.RenderFrame(
                cameraState.Yaw,
                cameraState.Pitch,
                cameraState.Distance,
                aspectRatio,
                new float3(
                    cameraState.Target.X,
                    cameraState.Target.Y,
                    cameraState.Target.Z),
                appliedSliceHeight,
                renderHorizontalSlice,
                settings.BaseRockColor,
                settings.BackgroundColor,
                settings.CutHatchingColor,
                guiBackend,
                ImGui.GetDrawData());
        }
    }
}
