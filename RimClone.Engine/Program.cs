using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.Strings;
using Brutal.VulkanApi;

using RimClone.Engine.Graphics;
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

        var imguiContext = ImGui.CreateContext();

        try
        {
            unsafe
            {
                ImGui.GetIO().IniFilename = null;
            }

            Glfw.WindowHint(GlfwWindowHint.ClientApi, Glfw.Constants.GLFW_NO_API);
            Glfw.WindowHint(GlfwWindowHint.Resizable, Glfw.Constants.GLFW_FALSE);

            using var window = Glfw.CreateWindow(
                new GlfwWindow.CreateInfo
                {
                    Title = "RimClone Engine | BRUTAL",
                    Size = new int2(1280, 720)
                });

            using var renderer = new VulkanTriangleRenderer(window);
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

            Console.WriteLine("RimClone Engine started: BRUTAL + Vulkan 1.3 + Dear ImGui.");

            try
            {
                Run(window, renderer, platformBackend, guiBackend);
            }
            finally
            {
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
        VulkanTriangleRenderer renderer,
        GlfwBackend platformBackend,
        VulkanBackend guiBackend)
    {
        var settingsPanel = new SettingsPanel();

        var rotation = 0.45f;
        var cameraDistance = 3.2f;
        var autoRotate = true;
        var settingsVisible = true;
        var rightMouseDown = false;
        var cameraDragAllowed = false;
        var hasCursorPosition = false;
        var previousCursorPosition = default(double2);

        window.OnKey += (_, key, _, action, _) =>
        {
            if (key == GlfwKey.Escape && action == GlfwKeyAction.Press)
                settingsVisible = !settingsVisible;
        };

        window.OnMouseButton += (_, button, action, _) =>
        {
            if (button != GlfwMouseButton.Right)
                return;

            rightMouseDown = action == GlfwButtonAction.Press;
            cameraDragAllowed = rightMouseDown && !ImGui.GetIO().WantCaptureMouse;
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
            if (!ImGui.GetIO().WantCaptureMouse)
                cameraDistance = Math.Clamp(cameraDistance - (float)offset.Y * 0.18f, 2.2f, 6.0f);
        };

        var previousTime = Glfw.Time;

        while (!window.ShouldClose)
        {
            Glfw.PollEvents();

            var currentTime = Glfw.Time;
            var deltaTime = Math.Clamp(currentTime - previousTime, 0.0, 0.1);
            previousTime = currentTime;

            if (autoRotate)
                rotation += (float)deltaTime * 0.65f;

            platformBackend.NewFrame();
            guiBackend.NewFrame();
            ImGui.NewFrame();
            ImString.SharedStorage.Reset();

            if (settingsVisible)
            {
                settingsPanel.Draw(
                    ref rotation,
                    ref cameraDistance,
                    ref autoRotate,
                    deltaTime > 0.0 ? 1.0 / deltaTime : 0.0);
            }

            ImGui.Render();
            renderer.RenderFrame(rotation, cameraDistance, guiBackend, ImGui.GetDrawData());
        }
    }
}
