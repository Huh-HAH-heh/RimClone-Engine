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
        bool visible = true;

        ImGui.SetNextWindowPos(new float2(16.0f, 48.0f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(350.0f, 260.0f), ImGuiCond.FirstUseEver);

        ImGui.Begin("Terrain"u8, ref visible, ImGuiWindowFlags.NoCollapse);

        ImGui.SliderFloat("Rotation"u8, ref rotation, 0.0f, MathF.Tau);
        ImGui.SliderFloat("Distance"u8, ref cameraDistance, 10.0f, 30.0f);

        if (ImGui.Button("Reset view"u8))
        {
            rotation = 0.45f;
            cameraDistance = 18.0f;
        }

        ImGui.SameLine();

        if (ImGui.Button(autoRotate ? "Stop rotation"u8 : "Auto rotation"u8))
            autoRotate = !autoRotate;

        ImGui.Separator();

        if (terrainBuilding)
            ImGui.Text("Building..."u8);
        else
        {
            if (ImGui.Button("Carve"u8))
                carveRequested = true;

            ImGui.SameLine();

            if (ImGui.Button("Paint"u8))
                paintRequested = true;
        }

        ImGui.Separator();
        ImGui.Text($"FPS: {framesPerSecond:0}");

        ImGui.End();
        return visible;
    }
}
