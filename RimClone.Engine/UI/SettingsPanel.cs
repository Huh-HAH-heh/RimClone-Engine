using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal sealed class SettingsPanel
{
    public bool Draw(
        ref float rotation,
        ref float cameraDistance,
        ref bool autoRotate,
        ref bool carveRequested,
        ref bool paintRequested,
        bool terrainBuilding,
        double framesPerSecond)
    {
        ImGui.SetNextWindowPos(new float2(16.0f, 48.0f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(390.0f, 360.0f), ImGuiCond.FirstUseEver);

        ImGui.Begin("RimClone Engine | Terrain"u8);

        ImGui.Text("BRUTAL Framework / Vulkan 1.3"u8);
        ImGui.Separator();

        ImGui.Text("3D terrain viewport"u8);
        ImGui.SliderFloat("Y rotation"u8, ref rotation, 0.0f, MathF.Tau);
        ImGui.SliderFloat("Camera distance"u8, ref cameraDistance, 10.0f, 30.0f);

        if (ImGui.Button("Reset view"u8))
        {
            rotation = 0.45f;
            cameraDistance = 18.0f;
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
        ImGui.Text("Authoritative source: 0.20 m isotropic"u8);
        ImGui.Text("Surface Nets | 32 x 32 x 32 render tiles"u8);
        ImGui.Text("Sparse 16 x 16 x 16 edit bricks"u8);

        if (terrainBuilding)
            ImGui.Text("Rebuilding changed terrain tiles..."u8);
        else
        {
            if (ImGui.Button("Carve test sphere"u8))
                carveRequested = true;
            if (ImGui.Button("Paint ore patch"u8))
                paintRequested = true;
        }

        ImGui.Separator();
        ImGui.Text($"FPS: {framesPerSecond:0.0}");
        ImGui.Text("RMB + drag: rotate terrain"u8);
        ImGui.Text("Mouse wheel: zoom"u8);
        ImGui.Text("E: carve terrain"u8);
        ImGui.Text("Menu button / ESC: open main menu"u8);

        bool closeRequested = ImGui.Button("Close panel"u8);

        ImGui.End();
        return closeRequested;
    }
}
