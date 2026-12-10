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

        // Input changes target state; the rendered camera follows it with
        // frame-rate-independent damping.
        float rotation = settings.CameraRotation;
        float smoothedRotation = rotation;
        float pitch = settings.CameraPitch;
        float smoothedPitch = pitch;
        float cameraDistance = settings.CameraDistance;
        float smoothedCameraDistance = cameraDistance;
        Vector3 cameraTarget = new(
            settings.CameraTargetX,
            settings.CameraTargetY,
            settings.CameraTargetZ);
        Vector3 smoothedCameraTarget = cameraTarget;
        Vector3 panVelocity = Vector3.Zero;

        bool autoRotate = settings.AutoRotate;
        bool showDensityVolume = settings.ShowDensityVolume;
        bool densityReady = false;
        bool densityBuildHandled = false;
        bool densityBuildFailed = false;
        bool settingsVisible = false;

        bool rightMouseDown = false;
        bool middleMouseDown = false;
        bool cameraDragAllowed = false;
        bool hasCursorPosition = false;
        bool leftShiftDown = false;
        bool rightShiftDown = false;
        bool shiftDown = false;
        bool keyWDown = false;
        bool keySDown = false;
        bool keyADown = false;
        bool keyDDown = false;
        bool arrowUpDown = false;
        bool arrowDownDown = false;
        bool arrowLeftDown = false;
        bool arrowRightDown = false;
        double2 previousCursorPosition = default;
        double2 cursorPosition = default;

        bool carveRequested = false;
        bool paintRequested = false;
        Task<TerrainSurfaceBuildResult>? terrainBuild = null;

        window.OnKey += (_, key, _, action, _) =>
        {
            bool down = action != GlfwKeyAction.Release;

            if (key == GlfwKey.LeftShift)
            {
                leftShiftDown = down;
                shiftDown = leftShiftDown || rightShiftDown;
            }
            else if (key == GlfwKey.RightShift)
            {
                rightShiftDown = down;
                shiftDown = leftShiftDown || rightShiftDown;
            }
            else if (key == GlfwKey.W)
                keyWDown = down;
            else if (key == GlfwKey.S)
                keySDown = down;
            else if (key == GlfwKey.A)
                keyADown = down;
            else if (key == GlfwKey.D)
                keyDDown = down;
            else if (key == GlfwKey.Up)
                arrowUpDown = down;
            else if (key == GlfwKey.Down)
                arrowDownDown = down;
            else if (key == GlfwKey.Left)
                arrowLeftDown = down;
            else if (key == GlfwKey.Right)
                arrowRightDown = down;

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
                cameraTarget = Vector3.Zero;
                cameraDistance = 3600f;
                return;
            }

            if (key == GlfwKey.F2)
            {
                showDensityVolume = true;
                cameraTarget = new Vector3(0f, 22f, 0f);
                cameraDistance = 280f;
                return;
            }

            if (key == GlfwKey.E)
                carveRequested = true;
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            if (button != GlfwMouseButton.Right && button != GlfwMouseButton.Middle)
                return;

            bool down = action == GlfwButtonAction.Press;
            if (button == GlfwMouseButton.Right)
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
            else if (!rightMouseDown && !middleMouseDown)
            {
                cameraDragAllowed = false;
            }

            hasCursorPosition = false;
        };

        window.OnCursorPos += (_, position) =>
        {
            cursorPosition = position;
            if (cameraDragAllowed &&
                hasCursorPosition &&
                !mainMenu.IsOpen &&
                !settingsVisible &&
                !ImGui.GetIO().WantCaptureMouse)
            {
                double deltaX = position.X - previousCursorPosition.X;
                double deltaY = position.Y - previousCursorPosition.Y;

                if (middleMouseDown || (rightMouseDown && shiftDown))
                {
                    PanCamera(deltaX, deltaY);
                }
                else if (rightMouseDown)
                {
                    rotation = MathF.IEEERemainder(rotation + (float)deltaX * 0.0065f, MathF.Tau);
                    pitch = Math.Clamp(pitch + (float)deltaY * 0.0055f, 0.52f, 1.48f);
                }
            }

            previousCursorPosition = position;
            hasCursorPosition = true;
        };

        window.OnScroll += (_, offset) =>
        {
            if (!mainMenu.IsOpen && !settingsVisible && !ImGui.GetIO().WantCaptureMouse)
            {
                float previousDistance = cameraDistance;
                cameraDistance = Math.Clamp(
                    cameraDistance * MathF.Pow(0.86f, (float)offset.Y),
                    24f,
                    9000f);

                // Keep the point under the cursor approximately anchored while zooming.
                float viewportHeight = Math.Max(1, window.Size.Y);
                float previousWorldPerPixel = 2f * previousDistance / (2.25f * viewportHeight);
                float nextWorldPerPixel = 2f * cameraDistance / (2.25f * viewportHeight);
                float zoomDelta = previousWorldPerPixel - nextWorldPerPixel;
                float offsetX = (float)(cursorPosition.X - window.Size.X * 0.5);
                float offsetY = (float)(cursorPosition.Y - window.Size.Y * 0.5);

                Vector3 right = new(MathF.Cos(smoothedRotation), 0f, MathF.Sin(smoothedRotation));
                Vector3 screenUp = new(-MathF.Sin(smoothedRotation), 0f, MathF.Cos(smoothedRotation));
                float pitchFactor = Math.Max(0.45f, MathF.Sin(smoothedPitch));

                cameraTarget += right * (offsetX * zoomDelta);
                cameraTarget -= screenUp * (offsetY * zoomDelta / pitchFactor);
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
            bool moveForward = keyWDown || arrowUpDown;
            bool moveBackward = keySDown || arrowDownDown;
            bool moveLeft = keyADown || arrowLeftDown;
            bool moveRight = keyDDown || arrowRightDown;
            bool keyboardPanning = moveForward || moveBackward || moveLeft || moveRight;
            float horizontal = cameraBlocked ? 0f : (moveRight ? 1f : 0f) - (moveLeft ? 1f : 0f);
            float vertical = cameraBlocked ? 0f : (moveForward ? 1f : 0f) - (moveBackward ? 1f : 0f);

            // Edge scrolling only starts after a real cursor event and never
            // adds a second direction on top of active keyboard movement.
            if (!keyboardPanning &&
                hasCursorPosition &&
                !cameraBlocked &&
                !ImGui.GetIO().WantCaptureMouse &&
                !rightMouseDown &&
                !middleMouseDown)
            {
                const double edgeMargin = 28.0;
                if (cursorPosition.X < edgeMargin) horizontal -= 1f;
                else if (cursorPosition.X > window.Size.X - edgeMargin) horizontal += 1f;
                if (cursorPosition.Y < edgeMargin) vertical += 1f;
                else if (cursorPosition.Y > window.Size.Y - edgeMargin) vertical -= 1f;
            }

            Vector3 desiredPanVelocity = Vector3.Zero;

            if (horizontal != 0f || vertical != 0f)
            {
                // This is the inverse of the renderer's yaw transform:
                // screen-right = (cos(yaw), 0, sin(yaw))
                // screen-up    = (-sin(yaw), 0, cos(yaw)).
                float sinYaw = MathF.Sin(smoothedRotation);
                float cosYaw = MathF.Cos(smoothedRotation);
                Vector3 screenRight = new(cosYaw, 0f, sinYaw);
                Vector3 screenUp = new(-sinYaw, 0f, cosYaw);
                Vector3 movement = screenRight * horizontal + screenUp * vertical;
                movement = Vector3.Normalize(movement);

                float panSpeed = Math.Max(10f, smoothedCameraDistance * 0.12f);
                if (shiftDown)
                    panSpeed *= 2.25f;
                desiredPanVelocity = movement * panSpeed;
            }

            // Smooth speed, but follow the latest input direction exactly.
            // This prevents residual velocity on the previous axis from
            // turning a new W/A/S/D command into an unintended diagonal.
            if (cameraBlocked)
                panVelocity = Vector3.Zero;
            else if (desiredPanVelocity.LengthSquared() > 0f)
            {
                float desiredSpeed = desiredPanVelocity.Length();
                Vector3 desiredDirection = desiredPanVelocity / desiredSpeed;
                float currentSpeed = panVelocity.Length();

                if (Vector3.Dot(panVelocity, desiredDirection) < 0f)
                    currentSpeed = 0f;

                float velocityDamping = 1f - MathF.Exp(-10f * (float)deltaTime);
                float speed = currentSpeed + (desiredSpeed - currentSpeed) * velocityDamping;
                panVelocity = desiredDirection * speed;
            }
            else
            {
                float velocityDamping = 1f - MathF.Exp(-6f * (float)deltaTime);
                panVelocity = Vector3.Lerp(panVelocity, Vector3.Zero, velocityDamping);
            }

            if (!cameraBlocked)
                cameraTarget += panVelocity * (float)deltaTime;

            if (!cameraBlocked && autoRotate && !rightMouseDown && !middleMouseDown)
                rotation = MathF.IEEERemainder(rotation + (float)deltaTime * 0.08f, MathF.Tau);

            cameraTarget.X = Math.Clamp(cameraTarget.X, -1152f, 1152f);
            cameraTarget.Y = Math.Clamp(cameraTarget.Y, -50f, 100f);
            cameraTarget.Z = Math.Clamp(cameraTarget.Z, -1152f, 1152f);

            float cameraDamping = 1f - MathF.Exp(-9f * (float)deltaTime);
            float zoomDamping = 1f - MathF.Exp(-11f * (float)deltaTime);
            smoothedCameraTarget = Vector3.Lerp(smoothedCameraTarget, cameraTarget, cameraDamping);
            smoothedRotation = SmoothAngle(smoothedRotation, rotation, cameraDamping);
            smoothedPitch += (pitch - smoothedPitch) * cameraDamping;
            smoothedCameraDistance += (cameraDistance - smoothedCameraDistance) * zoomDamping;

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
                    ref pitch,
                    ref cameraDistance,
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
                smoothedRotation,
                smoothedPitch,
                smoothedCameraDistance,
                aspectRatio,
                new float3(smoothedCameraTarget.X, smoothedCameraTarget.Y, smoothedCameraTarget.Z),
                showOverview,
                settings.BaseRockColor,
                settings.BackgroundColor,
                guiBackend,
                ImGui.GetDrawData());
        }

        static float SmoothAngle(float current, float target, float amount)
        {
            float delta = MathF.IEEERemainder(target - current, MathF.Tau);
            return current + delta * amount;
        }

        void PanCamera(double deltaX, double deltaY)
        {
            float viewportHeight = Math.Max(1, window.Size.Y);
            float worldPerPixel = 2f * smoothedCameraDistance / (2.25f * viewportHeight);

            Vector3 right = new(MathF.Cos(smoothedRotation), 0f, MathF.Sin(smoothedRotation));
            Vector3 screenUp = new(-MathF.Sin(smoothedRotation), 0f, MathF.Cos(smoothedRotation));
            float pitchFactor = Math.Max(0.45f, MathF.Sin(smoothedPitch));

            cameraTarget -= right * ((float)deltaX * worldPerPixel);
            cameraTarget += screenUp * ((float)deltaY * worldPerPixel / pitchFactor);
        }
    }
}
