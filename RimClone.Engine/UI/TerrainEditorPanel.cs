using Brutal.ImGuiApi;
using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal sealed class TerrainEditorPanel
{
    public void Draw(
        int2 viewportSize,
        EngineSettings settings,
        bool hasSurfaceHit,
        System.Numerics.Vector3 hitPosition,
        System.Numerics.Vector3 hitNormal,
        TerrainTriangleSide hitSide,
        bool hitInsideDetail,
        bool painting,
        bool pendingClick,
        string editorStatus,
        int recentMarkerCount,
        bool canEdit,
        bool buildingDetail,
        bool buildingOverview,
        int pendingGpuEditCount,
        bool synchronizingEdits)
    {
        if (!settings.ShowTerrainEditor)
            return;

        float panelX = Math.Max(18f, viewportSize.X - 360f);
        ImGui.SetNextWindowPos(new float2(panelX, 410f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(344f, 0f), ImGuiCond.FirstUseEver);

        bool open = settings.ShowTerrainEditor;
        bool contentsVisible = ImGui.Begin(
            "Редактор рельефа"u8,
            ref open,
            ImGuiWindowFlags.NoSavedSettings);

        settings.ShowTerrainEditor = open;
        if (contentsVisible)
        {
            bool enabled = settings.TerrainEditingEnabled;
            if (ImGui.Checkbox("Активировать инструмент"u8, ref enabled))
                settings.TerrainEditingEnabled = enabled;

            bool showMarkers = settings.ShowTerrainEditMarkers;
            if (ImGui.Checkbox("Маркеры последних изменений"u8, ref showMarkers))
                settings.ShowTerrainEditMarkers = showMarkers;

            ImGui.Text($"Последних областей: {recentMarkerCount}");
            ImGui.Text($"Ожидающих обновления SDF/GPU: {pendingGpuEditCount}");
            ImGui.Text(synchronizingEdits
                ? "Согласование с исходным SDF: выполняется"
                : "Согласование с исходным SDF: завершено");
            ImGui.Separator();
            ReadOnlySpan<ITerrainBrush> brushes = TerrainBrushCatalog.All;
            settings.TerrainBrushIndex = Math.Clamp(
                settings.TerrainBrushIndex, 0, brushes.Length - 1);

            ITerrainBrush selectedBrush = brushes[settings.TerrainBrushIndex];
            if (ImGui.BeginCombo("Инструмент"u8, selectedBrush.Name))
            {
                for (int i = 0; i < brushes.Length; i++)
                {
                    bool selected = i == settings.TerrainBrushIndex;
                    if (ImGui.Selectable(brushes[i].Name, selected))
                    {
                        settings.TerrainBrushIndex = i;
                        selectedBrush = brushes[i];
                    }

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.TextWrapped(selectedBrush.Description);
            if (selectedBrush is ITerrainDiagnosticBrush)
                ImGui.TextWrapped("ЛКМ — снять пробу под курсором. Инструмент ничего не меняет в мире; результат попадёт в лог PROBE.");
            else
                ImGui.TextWrapped("ЛКМ — применить кисть; удержание продолжает мазок.");
            ImGui.Separator();

            float radius = settings.TerrainBrushRadiusMeters;
            if (ImGui.SliderFloat(
                "Радиус"u8,
                ref radius,
                TerrainGrid.SampleSpacingMeters * 0.5f,
                6f,
                "%.1f м"u8))
                settings.TerrainBrushRadiusMeters = radius;

            float strength = settings.TerrainBrushStrength;
            if (ImGui.SliderFloat(
                "Сила"u8,
                ref strength,
                0.1f,
                20f,
                "%.1f"u8))
                settings.TerrainBrushStrength = strength;

            if (settings.TerrainBrushIndex == 6)
            {
                if (ImGui.BeginCombo(
                    "Материал"u8,
                    MaterialLabel(settings.TerrainBrushMaterialId)))
                {
                    SelectMaterial(settings, 1, "Камень");
                    SelectMaterial(settings, 2, "Почва");
                    SelectMaterial(settings, 3, "Скала");
                    ImGui.EndCombo();
                }
            }

            ImGui.Separator();
            if (pendingClick)
                ImGui.Text("Клик сохранён — ожидаю готовности области...");
            else if (buildingOverview)
                ImGui.Text("Обновление обзорного меша..."u8);
            else if (!canEdit)
                ImGui.Text("Редактирование временно недоступно."u8);
            else if (buildingDetail)
                ImGui.Text("Обновление локальных тайлов..."u8);
            else if (painting && hasSurfaceHit && !hitInsideDetail)
                ImGui.Text("Кисть вышла за границу текущего Sparse Brick окна. Переместите камеру внутрь резидентной области."u8);
            else
                ImGui.TextWrapped(editorStatus);

            if (hasSurfaceHit)
            {
                ImGui.Text(
                    $"Контакт: X {hitPosition.X:0.0} | Y {hitPosition.Y:0.0} | Z {hitPosition.Z:0.0} м");
                ImGui.Text($"Сторона поверхности: {(hitSide == TerrainTriangleSide.Front ? "Лицевая" : "Тыльная")}");
                ImGui.Text($"Нормаль: X {hitNormal.X:0.00} | Y {hitNormal.Y:0.00} | Z {hitNormal.Z:0.00}");
            }
            else
                ImGui.Text("Под курсором нет доступной поверхности."u8);

            ImGui.Text("Кольцо курсора показывает радиус инструмента прямо на GPU-поверхности."u8);
            if (selectedBrush is not ITerrainDiagnosticBrush)
            {
                ImGui.Text("История: кольца показывают центры последних мазков, голубой контур — изменённые объёмы."u8);
                ImGui.Text("Raise / Lower / Carve / Fill / Smooth / Flatten / Paint используют тот же исходный SDF."u8);
                ImGui.Text("CPU-воркер фиксирует операцию; в GPU обновляются только затронутые 8³ страницы (32 м, шаг 4 м)."u8);
                ImGui.Text("Панель можно скрыть: инструмент останется активным, пока включён флажок кисти."u8);
            }
            ImGui.Text("F4 — показать или скрыть редактор."u8);
        }

        ImGui.End();
    }

    private static void SelectMaterial(EngineSettings settings, ushort id, string label)
    {
        bool selected = settings.TerrainBrushMaterialId == id;
        if (ImGui.Selectable(label, selected))
            settings.TerrainBrushMaterialId = id;

        if (selected)
            ImGui.SetItemDefaultFocus();
    }

    private static string MaterialLabel(ushort materialId) => materialId switch
    {
        1 => "Камень",
        2 => "Почва",
        3 => "Скала",
        _ => "Неизвестный"
    };
}
