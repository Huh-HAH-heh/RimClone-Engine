using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;

using RimClone.Engine.Graphics;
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
                $"RimClone Engine started: BRUTAL + Vulkan 1.3 | terrain=0.20m | " +
                $"tiles={initialTerrain.Length} triangles={initialTriangles}");

            try
            {
                Run(
                    window,
                    renderer,
                    platformBackend,
                    guiBackend,
                    terrainScene,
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
        EngineSettings settings,
        ScreenResolution[] supportedResolutions)
    {
        var mainMenu = new MainMenuPanel();
        var settingsPanel = new SettingsPanel();

        float rotation = settings.CameraRotation;
        float cameraDistance = settings.CameraDistance;
        bool autoRotate = settings.AutoRotate;
        bool settingsVisible = false;
        bool rightMouseDown = false;
        bool cameraDragAllowed = false;
        bool hasCursorPosition = false;
        double2 previousCursorPosition = default;

        bool carveRequested = false;
        bool paintRequested = false;
        Task<TerrainSurfaceBuildResult>? terrainBuild = null;

        window.OnKey += (_, key, _, action, _) =>
        {
            if (action != GlfwKeyAction.Press)
                return;

            if (key == GlfwKey.Escape)
                mainMenu.Toggle();
            else if (key == GlfwKey.E && !mainMenu.IsOpen)
                carveRequested = true;
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            if (button != GlfwMouseButton.Right)
                return;

            rightMouseDown = action == GlfwButtonAction.Press;
            cameraDragAllowed =
                rightMouseDown &&
                !mainMenu.IsOpen &&
                !ImGui.GetIO().WantCaptureMouse;
            hasCursorPosition = false;
        };

        window.OnCursorPos += (_, position) =>
        {
            if (rightMouseDown && cameraDragAllowed && hasCursorPosition)
                rotation += (float)(position.X - previousCursorPosition.X) * 0.0125f;

            previousCursorPosition = position;
            hasCursorPosition = true;
        };

        window.OnScroll += (_, offset) =>
        {
            if (!mainMenu.IsOpen && !ImGui.GetIO().WantCaptureMouse)
                cameraDistance = Math.Clamp(cameraDistance - (float)offset.Y * 150f, 500f, 9000f);
        };

        double previousTime = Glfw.Time;

        while (!window.ShouldClose)
        {
            Glfw.PollEvents();

            if (carveRequested || paintRequested)
            {
                bool paint = paintRequested;
                carveRequested = false;
                paintRequested = false;

                if (terrainBuild is null && !terrainScene.IsBuilding)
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
            double deltaTime = Math.Clamp(currentTime - previousTime, 0.0, 0.1);
            previousTime = currentTime;

            if (autoRotate && !mainMenu.IsOpen)
                rotation += (float)deltaTime * 0.30f;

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
                    ref rotation,
                    ref cameraDistance,
                    ref autoRotate,
                    ref carveRequested,
                    ref paintRequested,
                    terrainScene.IsBuilding,
                    deltaTime > 0.0 ? 1.0 / deltaTime : 0.0,
                    terrainScene.LoadedTileCount,
                    terrainScene.StoredBlockCount,
                    supportedResolutions,
                    settings);
            }

            settings.CameraRotation = rotation;
            settings.CameraDistance = cameraDistance;
            settings.AutoRotate = autoRotate;

            if (settings.ShowFps)
                ImGui.Text($"FPS: {(deltaTime > 0.0 ? 1.0 / deltaTime : 0.0):0}");

            UiTheme.Pop();
            ImGui.Render();

            float aspectRatio =
                Math.Max(1, window.Size.X) / (float)Math.Max(1, window.Size.Y);

            renderer.RenderFrame(
                rotation,
                cameraDistance,
                aspectRatio,
                settings.BaseRockColor,
                settings.BackgroundColor,
                guiBackend,
                ImGui.GetDrawData());
        }
    }
}
