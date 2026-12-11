using System.Numerics;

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

        float rotation = settings.CameraRotation;
        float pitch = settings.CameraPitch;
        float cameraDistance = settings.CameraDistance;
        Vector3 cameraTarget = new(
            settings.CameraTargetX,
            settings.CameraTargetY,
            settings.CameraTargetZ);

        float rotationTarget = rotation;
        float pitchTarget = pitch;
        float cameraDistanceTarget = cameraDistance;
        float rotationVelocity = 0f;
        float pitchVelocity = 0f;
        float cameraDistanceVelocity = 0f;
        Vector3 cameraTargetTarget = cameraTarget;
        Vector3 cameraTargetVelocity = Vector3.Zero;

        bool autoRotate = settings.AutoRotate;
        bool showDensityVolume = settings.ShowDensityVolume;
        bool densityReady = false;
        bool densityBuildHandled = false;
        bool densityBuildFailed = false;
        bool settingsVisible = false;

        bool leftMouseDown = false;
        bool rightMouseDown = false;
        bool middleMouseDown = false;
        bool cameraDragAllowed = false;
        bool hasCursorPosition = false;
        bool shiftDown = false;
        bool moveForward = false;
        bool moveBackward = false;
        bool moveLeft = false;
        bool moveRight = false;
        double2 previousCursorPosition = default;

        bool carveRequested = false;
        bool paintRequested = false;
        Task<TerrainSurfaceBuildResult>? terrainBuild = null;

        window.OnKey += (_, key, _, action, _) =>
        {
            bool down = action != GlfwKeyAction.Release;

            if (key == GlfwKey.LeftShift || key == GlfwKey.RightShift)
                shiftDown = down;
            else if (key == GlfwKey.W)
                moveForward = down;
            else if (key == GlfwKey.S)
                moveBackward = down;
            else if (key == GlfwKey.A)
                moveLeft = down;
            else if (key == GlfwKey.D)
                moveRight = down;

            if (action != GlfwKeyAction.Press)
                return;

            if (key == GlfwKey.Escape)
            {
                if (settingsVisible)
                    settingsVisible = false;
                else
                    mainMenu.Toggle();
                return;
            }

            if (mainMenu.IsOpen || settingsVisible || ImGui.GetIO().WantCaptureKeyboard)
                return;

            if (key == GlfwKey.F1)
            {
                showDensityVolume = false;
                cameraTargetTarget = Vector3.Zero;
                cameraDistanceTarget = TerrainWorldData.WorldSizeMeters * 1.55f;
                return;
            }

            if (key == GlfwKey.F2)
            {
                showDensityVolume = true;
                cameraTargetTarget = new Vector3(0f, 22f, 0f);
                cameraDistanceTarget = 280f;
                return;
            }

            if (key == GlfwKey.E)
                carveRequested = true;
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            if (button != GlfwMouseButton.Left &&
                button != GlfwMouseButton.Right &&
                button != GlfwMouseButton.Middle)
                return;

            bool down = action == GlfwButtonAction.Press;
            if (button == GlfwMouseButton.Left)
                leftMouseDown = down;
            else if (button == GlfwMouseButton.Right)
                rightMouseDown = down;
            else
                middleMouseDown = down;

            if (down)
            {
                cameraDragAllowed =
                    !mainMenu.IsOpen &&
                    !settingsVisible &&
                    !ImGui.GetIO().WantCaptureMouse;
            }
            else if (!leftMouseDown && !rightMouseDown && !middleMouseDown)
            {
                cameraDragAllowed = false;
            }

            hasCursorPosition = false;
        };

        window.OnCursorPos += (_, position) =>
        {
            if (cameraDragAllowed &&
                hasCursorPosition &&
                !mainMenu.IsOpen &&
                !settingsVisible &&
                !ImGui.GetIO().WantCaptureMouse)
            {
                double deltaX = position.X - previousCursorPosition.X;
                double deltaY = position.Y - previousCursorPosition.Y;

                if (middleMouseDown || (leftMouseDown && shiftDown))
                {
                    PanCamera(deltaX, deltaY);
                }
                else if (rightMouseDown && shiftDown)
                {
                    rotationTarget = MathF.IEEERemainder(rotationTarget + (float)deltaX * 0.003f, MathF.Tau);
                    pitchTarget = Math.Clamp(pitchTarget + (float)deltaY * 0.0025f, 0.35f, 1.48f);
                }
            }

            previousCursorPosition = position;
            hasCursorPosition = true;
        };

        window.OnScroll += (_, offset) =>
        {
            if (!mainMenu.IsOpen && !settingsVisible && !ImGui.GetIO().WantCaptureMouse)
            {
                if (shiftDown)
                {
                    settings.CameraMoveSpeed = Math.Clamp(
                        settings.CameraMoveSpeed * MathF.Pow(1.20f, (float)offset.Y),
                        1f,
                        2000f);
                    return;
                }

                cameraDistanceTarget = Math.Clamp(
                    cameraDistanceTarget * MathF.Pow(0.88f, (float)offset.Y),
                    18f,
                    9000f);
            }
        };

        double previousTime = Glfw.Time;

        while (!window.ShouldClose)
        {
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

                if (densityReady && terrainBuild is null && !terrainScene.IsBuilding)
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

            bool cameraBlocked = mainMenu.IsOpen || settingsVisible || ImGui.GetIO().WantCaptureKeyboard;
            if (!cameraBlocked)
            {
                float horizontal = (moveRight ? 1f : 0f) - (moveLeft ? 1f : 0f);
                // W moves the visible world upward; S moves it downward.
                float vertical = (moveBackward ? 1f : 0f) - (moveForward ? 1f : 0f);

                if (horizontal != 0f || vertical != 0f)
                {
                    Vector3 right = new(MathF.Cos(rotationTarget), 0f, MathF.Sin(rotationTarget));
                    Vector3 screenUp = new(-MathF.Sin(rotationTarget), 0f, MathF.Cos(rotationTarget));
                    Vector3 movement = right * horizontal + screenUp * vertical;
                    movement = Vector3.Normalize(movement);

                    float panSpeed = settings.CameraMoveSpeed;
                    cameraTargetTarget += movement * (panSpeed * (float)deltaTime);
                }

                if (autoRotate &&
                    !(rightMouseDown && shiftDown) &&
                    !middleMouseDown &&
                    !(leftMouseDown && shiftDown))
                    rotationTarget = MathF.IEEERemainder(
                        rotationTarget + (float)deltaTime * 0.10f,
                        MathF.Tau);
            }

            cameraTargetTarget.X = Math.Clamp(
                cameraTargetTarget.X,
                -TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHalfSizeMeters);
            cameraTargetTarget.Y = Math.Clamp(cameraTargetTarget.Y, -50f, 100f);
            cameraTargetTarget.Z = Math.Clamp(
                cameraTargetTarget.Z,
                -TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHalfSizeMeters);

            float frameDelta = (float)deltaTime;
            rotation = SmoothDampAngle(rotation, rotationTarget, ref rotationVelocity, 0.16f, frameDelta);
            pitch = SmoothDamp(pitch, pitchTarget, ref pitchVelocity, 0.24f, frameDelta);
            cameraDistance = SmoothDamp(
                cameraDistance,
                cameraDistanceTarget,
                ref cameraDistanceVelocity,
                0.20f,
                frameDelta);
            cameraTarget = SmoothDamp(
                cameraTarget,
                cameraTargetTarget,
                ref cameraTargetVelocity,
                0.24f,
                frameDelta);

            cameraTarget.X = Math.Clamp(
                cameraTarget.X,
                -TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHalfSizeMeters);
            cameraTarget.Y = Math.Clamp(cameraTarget.Y, -50f, 100f);
            cameraTarget.Z = Math.Clamp(
                cameraTarget.Z,
                -TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHalfSizeMeters);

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
                    ref rotationTarget,
                    ref pitchTarget,
                    ref cameraDistanceTarget,
                    ref autoRotate,
                    ref carveRequested,
                    ref paintRequested,
                    terrainScene.IsBuilding,
                    deltaTime > 0.0 ? 1.0 / deltaTime : 0.0,
                    terrainScene.StorageStatistics,
                    terrainScene.MeshStatistics,
                    renderer.GpuStatistics,
                    supportedResolutions,
                    settings);
            }

            settings.CameraRotation = rotation;
            settings.CameraPitch = pitch;
            settings.CameraDistance = cameraDistance;
            settings.CameraTargetX = cameraTarget.X;
            settings.CameraTargetY = cameraTarget.Y;
            settings.CameraTargetZ = cameraTarget.Z;
            settings.AutoRotate = autoRotate;
            settings.ShowDensityVolume = showDensityVolume;

            if (settings.ShowFps)
                ImGui.Text($"FPS: {(deltaTime > 0.0 ? 1.0 / deltaTime : 0.0):0}");

            ImGui.Text($"Скорость камеры: {settings.CameraMoveSpeed:0} м/с | Shift + колесо — изменить");
            ImGui.Text("F1 — карта высот    F2 — 3D-плотность    WASD — панорама"u8);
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
                rotation,
                pitch,
                cameraDistance,
                aspectRatio,
                new float3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
                showOverview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                guiBackend,
                ImGui.GetDrawData());
        }

        void PanCamera(double deltaX, double deltaY)
        {
            float viewportHeight = Math.Max(1, window.Size.Y);
            float worldPerPixel = 2f * cameraDistanceTarget / (2.25f * viewportHeight);

            Vector3 right = new(MathF.Cos(rotationTarget), 0f, MathF.Sin(rotationTarget));
            Vector3 screenUp = new(-MathF.Sin(rotationTarget), 0f, MathF.Cos(rotationTarget));
            float pitchFactor = Math.Max(0.35f, MathF.Sin(pitchTarget));

            cameraTargetTarget -= right * ((float)deltaX * worldPerPixel);
            cameraTargetTarget += screenUp * ((float)deltaY * worldPerPixel / pitchFactor);
        }
    }

    private static float SmoothDampAngle(
        float current,
        float target,
        ref float velocity,
        float smoothTime,
        float deltaTime)
    {
        float shortestDelta = MathF.IEEERemainder(target - current, MathF.Tau);
        float result = SmoothDamp(
            current,
            current + shortestDelta,
            ref velocity,
            smoothTime,
            deltaTime);
        return MathF.IEEERemainder(result, MathF.Tau);
    }

    private static float SmoothDamp(
        float current,
        float target,
        ref float velocity,
        float smoothTime,
        float deltaTime)
    {
        if (deltaTime <= 0f)
            return current;

        float omega = 2f / Math.Max(0.0001f, smoothTime);
        float x = omega * deltaTime;
        float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        float change = current - target;
        float temp = (velocity + omega * change) * deltaTime;

        velocity = (velocity - omega * temp) * decay;
        float result = target + (change + temp) * decay;

        if ((target > current && result > target) ||
            (target < current && result < target))
        {
            result = target;
            velocity = 0f;
        }

        return result;
    }

    private static Vector3 SmoothDamp(
        Vector3 current,
        Vector3 target,
        ref Vector3 velocity,
        float smoothTime,
        float deltaTime)
    {
        if (deltaTime <= 0f)
            return current;

        float omega = 2f / Math.Max(0.0001f, smoothTime);
        float x = omega * deltaTime;
        float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        Vector3 change = current - target;
        Vector3 temp = (velocity + omega * change) * deltaTime;

        velocity = (velocity - omega * temp) * decay;
        Vector3 result = target + (change + temp) * decay;

        if (Vector3.Dot(target - current, result - target) > 0f)
        {
            result = target;
            velocity = Vector3.Zero;
        }

        return result;
    }
}
