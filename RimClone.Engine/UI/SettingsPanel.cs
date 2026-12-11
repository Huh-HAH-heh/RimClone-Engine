using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using RimClone.Camera.Core;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal sealed class SettingsPanel
{
    private enum CameraKeySlot : byte
    {
        None,
        Forward,
        Backward,
        Left,
        Right
    }

    private enum Section : byte
    {
        Display,
        Camera,
        Terrain,
        Colors,
        Interface,
        Performance
    }

    private static readonly CameraMouseButton[] MouseButtons =
    [
        CameraMouseButton.Left, CameraMouseButton.Right, CameraMouseButton.Middle
    ];

    private static readonly CameraModifier[] Modifiers =
    [
        CameraModifier.None, CameraModifier.Shift,
        CameraModifier.Control, CameraModifier.Alt
    ];

    private Section _section;
    private CameraKeySlot _capturingKey;

    public bool IsCapturingCameraKey => _capturingKey != CameraKeySlot.None;

    public void CancelCameraKeyCapture() => _capturingKey = CameraKeySlot.None;

    public void AssignCapturedCameraKey(CameraKey key, CameraBindings bindings)
    {
        switch (_capturingKey)
        {
            case CameraKeySlot.Forward:
            {
                CameraKey previous = bindings.MoveForward;
                if (bindings.MoveBackward == key) bindings.MoveBackward = previous;
                else if (bindings.MoveLeft == key) bindings.MoveLeft = previous;
                else if (bindings.MoveRight == key) bindings.MoveRight = previous;
                bindings.MoveForward = key;
                break;
            }
            case CameraKeySlot.Backward:
            {
                CameraKey previous = bindings.MoveBackward;
                if (bindings.MoveForward == key) bindings.MoveForward = previous;
                else if (bindings.MoveLeft == key) bindings.MoveLeft = previous;
                else if (bindings.MoveRight == key) bindings.MoveRight = previous;
                bindings.MoveBackward = key;
                break;
            }
            case CameraKeySlot.Left:
            {
                CameraKey previous = bindings.MoveLeft;
                if (bindings.MoveForward == key) bindings.MoveForward = previous;
                else if (bindings.MoveBackward == key) bindings.MoveBackward = previous;
                else if (bindings.MoveRight == key) bindings.MoveRight = previous;
                bindings.MoveLeft = key;
                break;
            }
            case CameraKeySlot.Right:
            {
                CameraKey previous = bindings.MoveRight;
                if (bindings.MoveForward == key) bindings.MoveForward = previous;
                else if (bindings.MoveBackward == key) bindings.MoveBackward = previous;
                else if (bindings.MoveLeft == key) bindings.MoveLeft = previous;
                bindings.MoveRight = key;
                break;
            }
        }

        bindings.Normalize();
        _capturingKey = CameraKeySlot.None;
    }

    public bool Draw(
        int2 viewportSize,
        CameraController camera,
        ref bool autoRotate,
        ref bool carveRequested,
        ref bool paintRequested,
        ref bool sectionCapRequested,
        ref bool sectionCapClearRequested,
        bool terrainBuilding,
        bool sectionCapBuilding,
        double framesPerSecond,
        TerrainStorageStatistics storageStats,
        TerrainMeshStatistics meshStats,
        TerrainGpuStatistics gpuStats,
        ScreenResolution[] supportedResolutions,
        EngineSettings settings)
    {
        bool visible = true;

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
                        DrawDisplay(settings, supportedResolutions);
                        break;
                    case Section.Camera:
                        DrawCamera(camera, ref autoRotate, settings);
                        break;
                    case Section.Terrain:
                        DrawTerrain(
                            ref carveRequested,
                            ref paintRequested,
                            ref sectionCapRequested,
                            ref sectionCapClearRequested,
                            terrainBuilding,
                            sectionCapBuilding,
                            settings);
                        break;
                    case Section.Colors:
                        DrawColors(settings);
                        break;
                    case Section.Interface:
                        DrawInterface(settings);
                        break;
                    case Section.Performance:
                        DrawPerformance(framesPerSecond, storageStats, meshStats, gpuStats);
                        break;
                }
            }
            ImGui.EndChild();
        }

        ImGui.End();
        return visible;
    }

    private void DrawSectionButton(ImString label, Section section)
    {
        if (ImGui.Selectable(label, _section == section, default, new float2(218f, 34f)))
            _section = section;
    }

    private static void DrawDisplay(
        EngineSettings settings,
        ScreenResolution[] supportedResolutions)
    {
        ImGui.Text("Разрешение окна"u8);

        if (supportedResolutions.Length == 0)
        {
            ImGui.Text("Не удалось получить режимы основного монитора."u8);
        }
        else
        {
            string current = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0} × {1}",
                settings.WindowWidth,
                settings.WindowHeight);

            if (ImGui.BeginCombo("Разрешение"u8, current))
            {
                foreach (ScreenResolution resolution in supportedResolutions)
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

            ImGui.Text(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "Найдено режимов монитора: {0}",
                supportedResolutions.Length));
        }

        ImGui.Text("Изменения применяются после перезапуска."u8);
        ImGui.Separator();
        ImGui.Text("Режим окна: оконный"u8);
        ImGui.Text("VSync: FIFO"u8);
        ImGui.Text("MSAA: 1x"u8);
    }

    private void DrawCamera(
        CameraController camera,
        ref bool autoRotate,
        EngineSettings settings)
    {
        CameraState target = camera.Target;
        float yaw = target.Yaw;
        float pitch = target.Pitch;
        float distance = target.Distance;

        CameraBindings bindings = settings.CameraBindings;
        ImGui.Text(
            $"Вращение: {ModifierLabel(bindings.OrbitModifier)} + {MouseLabel(bindings.OrbitButton)} / " +
            $"{ModifierLabel(bindings.OrbitSecondaryModifier)} + {MouseLabel(bindings.OrbitSecondaryButton)}");
        ImGui.Text($"Панорама: {ModifierLabel(bindings.PanModifier)} + {MouseLabel(bindings.PanButton)}");
        ImGui.Text($"Скорость: {MouseLabel(bindings.SpeedPrimaryButton)} + колесо");
        ImGui.Text($"Движение: {KeyLabel(bindings.MoveForward)} / {KeyLabel(bindings.MoveBackward)} / {KeyLabel(bindings.MoveLeft)} / {KeyLabel(bindings.MoveRight)}");
        ImGui.Text("Камера использует плавное ускорение и демпфирование."u8);

        float cameraMoveSpeed = camera.MoveSpeed;
        if (ImGui.SliderFloat("Скорость перемещения"u8, ref cameraMoveSpeed, 1f, 2000f, "%.0f м/с"u8))
        {
            camera.MoveSpeed = cameraMoveSpeed;
            settings.CameraMoveSpeed = cameraMoveSpeed;
        }

        ImGui.SliderFloat("Азимут"u8, ref yaw, -MathF.PI, MathF.PI, "%.2f"u8);
        ImGui.SliderFloat("Наклон"u8, ref pitch, camera.MinPitch, camera.MaxPitch, "%.2f"u8);
        ImGui.SliderFloat("Дистанция"u8, ref distance, camera.MinDistance, camera.MaxDistance, "%.0f м"u8);
        camera.Target = target with { Yaw = yaw, Pitch = pitch, Distance = distance };

        ImGui.Checkbox("Автоповорот"u8, ref autoRotate);

        if (ImGui.Button("Сбросить камеру"u8))
        {
            CameraState current = camera.Target;
            camera.Target = new CameraState(0.45f, 0.92f, 240f, current.Target);
            autoRotate = false;
        }

        ImGui.Separator();
        ImGui.Text("ПРИВЯЗКИ УПРАВЛЕНИЯ"u8);

        DrawKeyBinding("Вперёд"u8, "forward", bindings.MoveForward, CameraKeySlot.Forward);
        DrawKeyBinding("Назад"u8, "backward", bindings.MoveBackward, CameraKeySlot.Backward);
        DrawKeyBinding("Влево"u8, "left", bindings.MoveLeft, CameraKeySlot.Left);
        DrawKeyBinding("Вправо"u8, "right", bindings.MoveRight, CameraKeySlot.Right);

        ImGui.Separator();
        ImGui.Text("Вращение камеры"u8);
        bindings.OrbitButton = DrawMouseBinding("Кнопка основного вращения"u8, bindings.OrbitButton);
        bindings.OrbitModifier = DrawModifierBinding("Модификатор основного вращения"u8, bindings.OrbitModifier);
        bindings.OrbitSecondaryButton = DrawMouseBinding("Кнопка альтернативного вращения"u8, bindings.OrbitSecondaryButton);
        bindings.OrbitSecondaryModifier = DrawModifierBinding("Модификатор альтернативного вращения"u8, bindings.OrbitSecondaryModifier);

        ImGui.Text("Панорамирование"u8);
        bindings.PanButton = DrawMouseBinding("Кнопка панорамы"u8, bindings.PanButton);
        bindings.PanModifier = DrawModifierBinding("Модификатор панорамы"u8, bindings.PanModifier);

        ImGui.Text("Изменение скорости колесом"u8);
        bindings.SpeedPrimaryButton = DrawMouseBinding("Кнопка изменения скорости"u8, bindings.SpeedPrimaryButton);

        ImGui.Text("Esc отменяет переназначение; E, F1 и F2 зарезервированы."u8);
        if (ImGui.Button("Сбросить привязки"u8))
            settings.CameraBindings = CameraBindings.CreateDefault();
        else
            bindings.Normalize();
    }

    private void DrawKeyBinding(
        ImString label,
        string id,
        CameraKey current,
        CameraKeySlot slot)
    {
        ImGui.Text(label);
        ImGui.SameLine();

        string buttonText = _capturingKey == slot
            ? "Нажмите клавишу...##camera-" + id
            : KeyLabel(current) + "##camera-" + id;

        if (ImGui.Button(buttonText))
            _capturingKey = slot;

        if (_capturingKey == slot)
        {
            ImGui.SameLine();
            ImGui.Text("Esc — отмена"u8);
        }
    }

    private static string KeyLabel(CameraKey key) => key switch
    {
        CameraKey.Number0 => "0",
        CameraKey.Number1 => "1",
        CameraKey.Number2 => "2",
        CameraKey.Number3 => "3",
        CameraKey.Number4 => "4",
        CameraKey.Number5 => "5",
        CameraKey.Number6 => "6",
        CameraKey.Number7 => "7",
        CameraKey.Number8 => "8",
        CameraKey.Number9 => "9",
        CameraKey.Up => "Стрелка вверх",
        CameraKey.Down => "Стрелка вниз",
        CameraKey.Left => "Стрелка влево",
        CameraKey.Right => "Стрелка вправо",
        CameraKey.Space => "Пробел",
        CameraKey.Enter => "Enter",
        CameraKey.Tab => "Tab",
        CameraKey.Backspace => "Backspace",
        CameraKey.Insert => "Insert",
        CameraKey.Delete => "Delete",
        CameraKey.Home => "Home",
        CameraKey.End => "End",
        CameraKey.PageUp => "Page Up",
        CameraKey.PageDown => "Page Down",
        _ => key.ToString()
    };

    private static CameraMouseButton DrawMouseBinding(ImString label, CameraMouseButton current)
    {
        string preview = MouseLabel(current);
        CameraMouseButton selected = current;
        if (ImGui.BeginCombo(label, preview))
        {
            foreach (CameraMouseButton button in MouseButtons)
            {
                bool isSelected = button == selected;
                if (ImGui.Selectable(MouseLabel(button), isSelected))
                    selected = button;
            }
            ImGui.EndCombo();
        }
        return selected;
    }

    private static CameraModifier DrawModifierBinding(ImString label, CameraModifier current)
    {
        string preview = ModifierLabel(current);
        CameraModifier selected = current;
        if (ImGui.BeginCombo(label, preview))
        {
            foreach (CameraModifier modifier in Modifiers)
            {
                bool isSelected = modifier == selected;
                if (ImGui.Selectable(ModifierLabel(modifier), isSelected))
                    selected = modifier;
            }
            ImGui.EndCombo();
        }
        return selected;
    }

    private static string MouseLabel(CameraMouseButton button) => button switch
    {
        CameraMouseButton.Left => "ЛКМ",
        CameraMouseButton.Right => "ПКМ",
        CameraMouseButton.Middle => "СКМ",
        _ => button.ToString()
    };

    private static string ModifierLabel(CameraModifier modifier) => modifier switch
    {
        CameraModifier.None => "Без модификатора",
        CameraModifier.Shift => "Shift",
        CameraModifier.Control => "Ctrl",
        CameraModifier.Alt => "Alt",
        _ => modifier.ToString()
    };

    private static void DrawTerrain(
        ref bool carveRequested,
        ref bool paintRequested,
        ref bool sectionCapRequested,
        ref bool sectionCapClearRequested,
        bool terrainBuilding,
        bool sectionCapBuilding,
        EngineSettings settings)
    {
        ImGui.Text("Демонстрация реального 3D-поля плотности"u8);
        ImGui.Text("F1 — обзор карты, F2 — 3D-срез тоннелей"u8);
        ImGui.Text("E — вырезать в игровом режиме"u8);
        ImGui.Text("SDF: шаг 0.20 м по X/Y/Z | высотные данные: 1 м"u8);
        ImGui.Text($"Вертикальный диапазон: {TerrainWorldData.WorldHeightMeters:0} м | обзорная геометрия: шаг 6 м");
        ImGui.Text("F2: горный массив, три уровня галерей, камеры и выходная шахта"u8);

        ImGui.Separator();
        ImGui.Text("GPU-СРЕЗ ПЛОСКОСТЬЮ"u8);
        ImGui.Text("Отсекается полупространство ниже плоскости; источник SDF не меняется."u8);
        ImGui.Text("Перемещение плоскости меняет только push constants — без пересборки мешей."u8);

        bool sectionEnabled = settings.SectionPlaneEnabled;
        if (ImGui.Checkbox("Включить GPU-отсечение в F2"u8, ref sectionEnabled))
            settings.SectionPlaneEnabled = sectionEnabled;

        float sectionHeight = settings.SectionPlaneHeightMeters;
        if (ImGui.SliderFloat("Высота плоскости"u8, ref sectionHeight, -50f, 100f, "%.1f м"u8))
            settings.SectionPlaneHeightMeters = sectionHeight;

        float sectionTilt = settings.SectionPlaneTiltDegrees;
        if (ImGui.SliderFloat("Наклон"u8, ref sectionTilt, 0f, 89f, "%.1f°"u8))
            settings.SectionPlaneTiltDegrees = sectionTilt;

        float sectionAzimuth = settings.SectionPlaneAzimuthDegrees;
        if (ImGui.SliderFloat("Азимут наклона"u8, ref sectionAzimuth, -180f, 180f, "%.1f°"u8))
            settings.SectionPlaneAzimuthDegrees = sectionAzimuth;

        ImGui.Text("Заглушка строится по пересечениям уже существующих треугольников."u8);
        ImGui.Text("Она не сканирует SDF и не заменяет основные GPU-буферы."u8);

        if (sectionCapBuilding)
            ImGui.Text("Построение заглушки по CPU-мешам..."u8);
        else
        {
            if (ImGui.Button("Построить / обновить заглушку"u8))
                sectionCapRequested = true;

            ImGui.SameLine();

            if (ImGui.Button("Удалить заглушку"u8))
                sectionCapClearRequested = true;
        }

        ImGui.Separator();
        ImGui.Text("Тестовые операции с объёмом"u8);

        if (terrainBuilding && !sectionCapBuilding)
            ImGui.Text("Пересчёт затронутых тайлов..."u8);
        else if (!terrainBuilding)
        {
            if (ImGui.Button("Вырезать"u8))
                carveRequested = true;

            ImGui.SameLine();

            if (ImGui.Button("Изменить материал"u8))
                paintRequested = true;
        }
    }

    private static void DrawColors(EngineSettings settings)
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

    private static void DrawPerformance(
        double fps,
        TerrainStorageStatistics storage,
        TerrainMeshStatistics cpuMesh,
        TerrainGpuStatistics gpuMesh)
    {
        ImGui.Text($"FPS: {fps:0}");
        ImGui.Separator();
        ImGui.Text("МИР И ИСХОДНЫЕ ДАННЫЕ"u8);
        ImGui.Text(
            $"Размер мира: {storage.WidthMeters:0} × {storage.HeightMeters:0} × {storage.DepthMeters:0} м | " +
            $"высотные страницы: {storage.HeightPageSampleSpacingMeters} м");
        ImGui.Text($"Регионы: {storage.RegionCount} | Height samples: {storage.MacroHeightSamples:N0}");
        ImGui.Text($"Payload страниц высот: {FormatBytes(storage.MacroHeightBytes)} (ushort)");
        ImGui.Text(
            $"Сетка SDF: {storage.WidthSamples:N0} × {storage.HeightSamples:N0} × {storage.DepthSamples:N0} samples");
        ImGui.Text($"3D SDF: {storage.VolumeSamples:N0} виртуальных узлов | шаг {TerrainGrid.SampleSpacingMeters:0.00} м");
        ImGui.Text($"Обзорная сетка: шаг {TerrainOverviewBuilder.SurfaceStepMeters} м | Render tile: {TerrainGrid.RenderTileCells}³ ячеек");
        ImGui.Text($"Плотный эквивалент Density: {FormatBytes(storage.DenseDensityBytes)}");
        ImGui.Text($"Плотный эквивалент Density + Material + Flags: {FormatBytes(storage.DenseChannelBytes)}");
        ImGui.Text("Плотный SDF-массив НЕ выделяется: базовая плотность вычисляется по запросу."u8);

        ImGui.Separator();
        ImGui.Text("ИЗМЕНЁННЫЕ БЛОКИ ХРАНЕНИЯ"u8);
        ImGui.Text($"Блоки 16³: {storage.StoredBlocks:N0} / {storage.StorageBlockCapacity:N0} возможных адресов");
        ImGui.Text("Один канал блока: 4096 × 2 B = 8 KiB payload."u8);
        ImGui.Text($"Density: {storage.DensityBlocks} блоков | {FormatBytes(storage.DensityBytes)}");
        ImGui.Text($"Material: {storage.MaterialBlocks} блоков | {FormatBytes(storage.MaterialBytes)}");
        ImGui.Text($"Flags: {storage.FlagBlocks} блоков | {FormatBytes(storage.FlagBytes)}");
        ImGui.Text($"Всего payload изменённых каналов: {FormatBytes(storage.EditedPayloadBytes)}");
        ImGui.Text("Оценка без накладных расходов NativeList, словарей и объектов GC."u8);

        ImGui.Separator();
        ImGui.Text("CPU: ГЕОМЕТРИЯ И КЭШ"u8);
        ImGui.Text($"Render Tiles: {cpuMesh.LoadedTiles} | mesh packets с overview: {cpuMesh.PacketCount}");
        ImGui.Text($"Вершины: {cpuMesh.Vertices:N0} | треугольники: {cpuMesh.Triangles:N0}");
        ImGui.Text($"Геометрия в CPU-кэше: {FormatBytes(cpuMesh.CpuBytes)}");

        ImGui.Separator();
        ImGui.Text("GPU: VRAM / VMA"u8);
        ImGui.Text($"Буферов: {gpuMesh.ChunkCount} | вершин: {gpuMesh.Vertices:N0}");
        ImGui.Text($"Треугольников: {gpuMesh.Triangles:N0}");
        ImGui.Text($"Vertex buffers: {FormatBytes(gpuMesh.VertexBytes)}");
        ImGui.Text($"Заглушка среза: {gpuMesh.SectionCapVertices:N0} вершин | {FormatBytes(gpuMesh.SectionCapBytes)}");
        ImGui.Text("VRAM показывает resident vertex payload; служебные расходы Vulkan не включены."u8);
    }

    private static string FormatBytes(long bytes)
    {
        const double kib = 1024.0;
        const double mib = kib * 1024.0;
        const double gib = mib * 1024.0;

        if (bytes >= gib) return $"{bytes / gib:0.00} GiB";
        if (bytes >= mib) return $"{bytes / mib:0.00} MiB";
        if (bytes >= kib) return $"{bytes / kib:0.00} KiB";
        return $"{bytes:N0} B";
    }

    private static int ToByte(float value) =>
        Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
}
