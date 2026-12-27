using Brutal.ImGuiApi;
using Brutal.Numerics;

namespace RimClone.Engine.UI;

internal sealed class TerrainSectionPanel
{
    public void Draw(
        int2 viewportSize,
        ref bool visible,
        ref bool showSection,
        ref float heightMeters,
        long residentBrickCount)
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
            ImGui.Checkbox("Включить срез"u8, ref showSection);
            ImGui.Separator();

            ImGui.Text("Высота среза");
            ImGui.SliderFloat(
                "Y"u8,
                ref heightMeters,
                0f,
                RimClone.Engine.Terrain.TerrainWorldData.WorldHeightMeters,
                "%.1f м"u8);

            ImGui.Separator();
            ImGui.Text($"Загружено 8³ страниц SDF: {residentBrickCount:N0}");
            ImGui.Text("Оставляет видимым объём ниже выбранной высоты."u8);
            ImGui.Text("Всё выше плоскости среза скрывается прямо в raymarch shader."u8);
            ImGui.Text("Меш не строится; GPU читает постоянные Sparse Brick SSBO."u8);
            ImGui.Text("Плоская крышка сечения не создаётся."u8);
            ImGui.Separator();
            ImGui.Text("F1 — обычный вид; F2 — срез; F3 — скрыть панель."u8);
        }

        ImGui.End();
        visible = open;
    }
}
