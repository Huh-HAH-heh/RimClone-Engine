using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal sealed class SettingsPanel
{
    public void Draw(
        ref float rotation,
        ref float cameraDistance,
        ref bool autoRotate,
        double framesPerSecond)
    {
        ImGui.SetNextWindowPos(new float2(16.0f, 16.0f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(360.0f, 260.0f), ImGuiCond.FirstUseEver);

        ImGui.Begin("RimClone Engine | Settings"u8);

        ImGui.Text("BRUTAL Framework / Vulkan 1.3"u8);
        ImGui.Separator();

        ImGui.Text("3D viewport"u8);
        ImGui.SliderFloat("Y rotation"u8, ref rotation, 0.0f, MathF.Tau);
        ImGui.SliderFloat("Camera distance"u8, ref cameraDistance, 2.2f, 6.0f);

        if (ImGui.Button("Reset view"u8))
        {
            rotation = 0.45f;
            cameraDistance = 3.2f;
        }

        ImGui.SameLine();

        if (autoRotate)
        {
            if (ImGui.Button("Pause rotation"u8))
                autoRotate = false;
        }
        else
        {
            if (ImGui.Button("Auto rotation"u8))
                autoRotate = true;
        }

        ImGui.Separator();
        ImGui.Text($"FPS: {framesPerSecond:0.0}");
        ImGui.Text("RMB + drag: rotate the triangle"u8);
        ImGui.Text("Mouse wheel: zoom"u8);
        ImGui.Text("ESC: show/hide settings"u8);

        ImGui.End();
    }
}
