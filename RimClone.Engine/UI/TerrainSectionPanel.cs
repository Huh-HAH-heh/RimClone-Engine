using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal sealed class TerrainSectionPanel
{
    public void Draw(
        int2 viewportSize,
        ref bool visible,
        ref bool showHorizontalSlice,
        ref float heightMeters,
        ref bool rebuildRequested,
        bool building,
        bool ready,
        float appliedHeightMeters,
        int cutTriangleCount,
        int upperTriangleCount)
    {
        if (!visible)
            return;

        float panelX = Math.Max(18f, viewportSize.X - 358f);
        ImGui.SetNextWindowPos(new float2(panelX, 72f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(340f, 0f), ImGuiCond.FirstUseEver);

        bool open = visible;
        if (ImGui.Begin(
            "Сечение мира"u8,
            ref open,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        {
            ImGui.Checkbox("Показывать сечение"u8, ref showHorizontalSlice);
            ImGui.Separator();

            ImGui.Text("Высота горизонтального среза"u8);
            ImGui.SliderFloat(
                "Y"u8,
                ref heightMeters,
                0f,
                RimClone.Engine.Terrain.TerrainWorldData.WorldHeightMeters,
                "%.1f м"u8);

            if (building)
                ImGui.Text("Перестроение геометрии..."u8);
            else if (ImGui.Button("Применить высоту"u8))
                rebuildRequested = true;

            if (ready)
            {
                ImGui.Text($"Активная высота: {appliedHeightMeters:0.00} м");
                ImGui.Text($"Плоскость среза: {cutTriangleCount:N0} треугольников");
                ImGui.Text($"Геометрия выше среза: {upperTriangleCount:N0} треугольников");
            }
            else if (!building)
            {
                ImGui.Text("Сечение ещё не построено."u8);
            }

            ImGui.Separator();
            ImGui.Text("F2 — включить вид сечения; F3 — скрыть эту панель."u8);
        }

        ImGui.End();
        visible = open;
    }
}
