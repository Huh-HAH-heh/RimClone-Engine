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
        ref bool sliceUpdateRequested,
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
            if (ImGui.SliderFloat(
                "Y"u8,
                ref heightMeters,
                0f,
                RimClone.Engine.Terrain.TerrainWorldData.WorldHeightMeters,
                "%.1f м"u8) && showHorizontalSlice)
            {
                // Slider changes request the newest height automatically.
                // No separate Apply/Rebuild button is needed.
                sliceUpdateRequested = true;
            }

            if (building)
                ImGui.Text("Обновляется только плоскость сечения..."u8);
            else if (ready && MathF.Abs(heightMeters - appliedHeightMeters) < 0.11f)
                ImGui.Text("Срез актуален. Основная геометрия не перестраивается."u8);
            else if (ready)
                ImGui.Text("Новое положение среза будет применено автоматически."u8);
            else
                ImGui.Text("Передвиньте ползунок — срез обновится автоматически."u8);

            ImGui.Separator();
            if (ready)
            {
                ImGui.Text($"Активная высота: {appliedHeightMeters:0.00} м");
                ImGui.Text($"Плоскость среза: {cutTriangleCount:N0} треугольников");
                ImGui.Text($"Верхняя поверхность: {upperTriangleCount:N0} треугольников");
            }

            ImGui.Separator();
            ImGui.Text("Верхняя 3D-геометрия создаётся один раз и остаётся в GPU-кэше."u8);
            ImGui.Text("F1 — поверхность мира; F2 — сечение; F3 — скрыть панель."u8);
        }

        ImGui.End();
        visible = open;
    }
}
