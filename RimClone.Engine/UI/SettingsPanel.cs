using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;

namespace RimClone.Engine.UI;

internal sealed class SettingsPanel
{
    private enum Section : byte
    {
        Display,
        Camera,
        Terrain,
        Colors,
        Interface,
        Performance
    }

    private readonly record struct Resolution(int Width, int Height)
    {
        public override string ToString() => $"{Width} × {Height}";
    }

    private static readonly Resolution[] Resolutions =
    [
        new(1024, 768),
        new(1280, 720),
        new(1280, 800),
        new(1366, 768),
        new(1440, 900),
        new(1600, 900),
        new(1680, 1050),
        new(1920, 1080),
        new(2560, 1440)
    ];

    private Section _section;

    public bool Draw(
        int2 viewportSize,
        ref float rotation,
        ref float cameraDistance,
        ref bool autoRotate,
        ref bool carveRequested,
        ref bool paintRequested,
        bool terrainBuilding,
        double framesPerSecond,
        int loadedTiles,
        int storedBlocks,
        EngineSettings settings)
    {
        bool visible = true;

        PushStyle();

        float windowWidth = Math.Min(1060f, viewportSize.X - 32f);
        float windowHeight = Math.Min(690f, viewportSize.Y - 48f);
        ImGui.SetNextWindowPos(
            new float2((viewportSize.X - windowWidth) * 0.5f, (viewportSize.Y - windowHeight) * 0.5f),
            ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(windowWidth, windowHeight), ImGuiCond.FirstUseEver);
        bool windowContentsVisible = ImGui.Begin(
            "Настройки"u8,
            ref visible,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);

        if (windowContentsVisible)
        {
            if (ImGui.BeginChild("settings-sections"u8, new float2(238f, 0f), ImGuiChildFlags.Borders))
            {
                DrawSectionButton("Экран и графика"u8, Section.Display);
                DrawSectionButton("Камера и управление"u8, Section.Camera);
                DrawSectionButton("Рельеф и срезы"u8, Section.Terrain);
                DrawSectionButton("Цвета окружения"u8, Section.Colors);
                DrawSectionButton("Интерфейс"u8, Section.Interface);
                DrawSectionButton("Производительность"u8, Section.Performance);
            }
            ImGui.EndChild();

            ImGui.SameLine();

            if (ImGui.BeginChild("settings-content"u8, new float2(0f, 0f), ImGuiChildFlags.Borders))
            {
                switch (_section)
                {
                    case Section.Display:
                        DrawDisplay(settings);
                        break;
                    case Section.Camera:
                        DrawCamera(ref rotation, ref cameraDistance, ref autoRotate);
                        break;
                    case Section.Terrain:
                        DrawTerrain(ref carveRequested, ref paintRequested, terrainBuilding);
                        break;
                    case Section.Colors:
                        DrawColors(settings);
                        break;
                    case Section.Interface:
                        DrawInterface(settings);
                        break;
                    case Section.Performance:
                        DrawPerformance(framesPerSecond, loadedTiles, storedBlocks);
                        break;
                }
            }
            ImGui.EndChild();
        }

        ImGui.End();
        PopStyle();
        return visible;
    }

    private void DrawSectionButton(ImString label, Section section)
    {
        if (ImGui.Selectable(label, _section == section, default, new float2(218f, 34f)))
            _section = section;
    }

    private static void DrawDisplay(EngineSettings settings)
    {
        ImGui.Text("Разрешение окна"u8);

        string current = $"{settings.WindowWidth} × {settings.WindowHeight}";
        if (ImGui.BeginCombo("Разрешение"u8, current))
        {
            foreach (Resolution resolution in Resolutions)
            {
                bool selected =
                    settings.WindowWidth == resolution.Width &&
                    settings.WindowHeight == resolution.Height;

                if (ImGui.Selectable(resolution.ToString(), selected))
                {
                    settings.WindowWidth = resolution.Width;
                    settings.WindowHeight = resolution.Height;
                }
            }

            ImGui.EndCombo();
        }

        ImGui.Text("Применится после перезапуска."u8);
        ImGui.Separator();
        ImGui.Text("Режим окна: оконный"u8);
        ImGui.Text("VSync: FIFO"u8);
        ImGui.Text("MSAA: 1x"u8);
    }

    private static void DrawCamera(ref float rotation, ref float distance, ref bool autoRotate)
    {
        ImGui.SliderFloat("Поворот"u8, ref rotation, -MathF.PI, MathF.PI, "%.2f"u8);
        ImGui.SliderFloat("Дистанция"u8, ref distance, 500f, 9000f, "%.0f м"u8);
        ImGui.Checkbox("Автоповорот"u8, ref autoRotate);

        if (ImGui.Button("Сбросить камеру"u8))
        {
            rotation = 0.45f;
            distance = 3600f;
            autoRotate = true;
        }
    }

    private static void DrawTerrain(
        ref bool carveRequested,
        ref bool paintRequested,
        bool terrainBuilding)
    {
        ImGui.Text("Тестовые операции с объёмом"u8);

        if (terrainBuilding)
            ImGui.Text("Пересчёт затронутых тайлов..."u8);
        else
        {
            if (ImGui.Button("Вырезать"u8))
                carveRequested = true;

            ImGui.SameLine();

            if (ImGui.Button("Изменить материал"u8))
                paintRequested = true;
        }

        ImGui.Separator();
        ImGui.Text("Плотность: signed distance field"u8);
        ImGui.Text("Шаг исходных данных: 0.20 м"u8);
        ImGui.Text("Surface Nets: 32³ ячеек"u8);
    }

    private void DrawColors(EngineSettings settings)
    {
        float3 rock = settings.BaseRockColor;
        if (ImGui.ColorEdit3("Основной грунт"u8, ref rock))
        {
            settings.BaseRockR = ToByte(rock.X);
            settings.BaseRockG = ToByte(rock.Y);
            settings.BaseRockB = ToByte(rock.Z);
        }

        float3 hatching = new(
            settings.CutHatchingR / 255f,
            settings.CutHatchingG / 255f,
            settings.CutHatchingB / 255f);

        if (ImGui.ColorEdit3("Штриховка среза"u8, ref hatching))
        {
            settings.CutHatchingR = ToByte(hatching.X);
            settings.CutHatchingG = ToByte(hatching.Y);
            settings.CutHatchingB = ToByte(hatching.Z);
        }

        float3 background = new(
            settings.BackgroundR / 255f,
            settings.BackgroundG / 255f,
            settings.BackgroundB / 255f);

        if (ImGui.ColorEdit3("Фон"u8, ref background))
        {
            settings.BackgroundR = ToByte(background.X);
            settings.BackgroundG = ToByte(background.Y);
            settings.BackgroundB = ToByte(background.Z);
        }

    }

    private static void DrawInterface(EngineSettings settings)
    {
        bool showFps = settings.ShowFps;
        if (ImGui.Checkbox("Показывать FPS"u8, ref showFps))
            settings.ShowFps = showFps;
    }

    private static void DrawPerformance(double fps, int loadedTiles, int storedBlocks)
    {
        ImGui.Text($"FPS: {fps:0}");
        ImGui.Text($"Загружено Render Tiles: {loadedTiles}");
        ImGui.Text($"Изменённых блоков хранения: {storedBlocks}");
    }

    private static int ToByte(float value) =>
        Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    private static void PushStyle()
    {
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new float4(16f / 255f, 21f / 255f, 29f / 255f, 0.99f));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new float4(16f / 255f, 21f / 255f, 29f / 255f, 0.35f));
        ImGui.PushStyleColor(ImGuiCol.Border, new float4(83f / 255f, 96f / 255f, 113f / 255f, 0.75f));
        ImGui.PushStyleColor(ImGuiCol.Button, new float4(28f / 255f, 36f / 255f, 47f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new float4(48f / 255f, 60f / 255f, 76f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new float4(57f / 255f, 70f / 255f, 87f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Header, new float4(28f / 255f, 36f / 255f, 47f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new float4(48f / 255f, 60f / 255f, 76f / 255f, 1f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, new float4(57f / 255f, 70f / 255f, 87f / 255f, 1f));
    }

    private static void PopStyle() => ImGui.PopStyleColor(9);
}
