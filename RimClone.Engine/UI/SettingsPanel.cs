using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using RimClone.Camera.Core;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal enum TerrainVolumeBenchAction : byte
{
    None,
    SparseBrick
}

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
        Planet,
        Colors,
        Interface,
        Performance,
        VolumeBench,
        AiVision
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
        double framesPerSecond,
        TerrainBaseDensityCacheStatistics densityCacheStats,
        TerrainStorageStatistics storageStats,
        ScreenResolution[] supportedResolutions,
        EngineSettings settings,
        string activePresentMode,
        TerrainVolumeBenchMode volumeBenchMode,
        bool volumeBenchRequested,
        bool sparseReady,
        string volumeBenchStatus,
        string volumeBenchError,
        out TerrainVolumeBenchAction volumeBenchAction)
    {
        volumeBenchAction = TerrainVolumeBenchAction.None;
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
                DrawSectionButton("Планета и свет"u8, Section.Planet);
                DrawSectionButton("Цвета окружения"u8, Section.Colors);
                DrawSectionButton("Интерфейс"u8, Section.Interface);
                DrawSectionButton("Производительность"u8, Section.Performance);
                DrawSectionButton("Sparse Brick renderer"u8, Section.VolumeBench);
                DrawSectionButton("Цифровое зрение ИИ"u8, Section.AiVision);
            }
            ImGui.EndChild();

            ImGui.SameLine();

            if (ImGui.BeginChild("settings-content"u8, new float2(0f, 0f), ImGuiChildFlags.Borders))
            {
                switch (_section)
                {
                    case Section.Display:
                        DrawDisplay(settings, supportedResolutions, activePresentMode);
                        break;
                    case Section.Camera:
                        DrawCamera(camera, ref autoRotate, settings);
                        break;
                    case Section.Terrain:
                        DrawTerrain(settings);
                        break;
                    case Section.Planet:
                        DrawPlanet(settings);
                        break;
                    case Section.Colors:
                        DrawColors(settings);
                        break;
                    case Section.Interface:
                        DrawInterface(settings);
                        break;
                    case Section.Performance:
                        DrawPerformance(
                            framesPerSecond, densityCacheStats, storageStats);
                        break;
                    case Section.VolumeBench:
                        volumeBenchAction = DrawVolumeBench(
                            volumeBenchMode,
                            volumeBenchRequested,
                            sparseReady,
                            volumeBenchStatus,
                            volumeBenchError,
                            settings);
                        break;
                    case Section.AiVision:
                        DrawAiVision(settings);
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

    private static TerrainVolumeBenchAction DrawVolumeBench(
        TerrainVolumeBenchMode currentMode,
        bool buildRequested,
        bool sparseReady,
        string status,
        string error,
        EngineSettings settings)
    {
        ImGui.Text("SPARSE BRICK — ОСНОВНОЙ РЕНДЕРЕР"u8);
        ImGui.Separator();
        ImGui.Text("Весь мир 4608 × 4608 м покрывается SparseBrick; обзорная выборка 4 м из исходного поля 1 м."u8);
        ImGui.Text("Один 8³ GPU-brick покрывает 32 м; сплошная порода и воздух вне выбранных страниц кодируются в page table."u8);
        ImGui.Text("Камера, горизонтальное сечение, все типы кистей, материалы и флаги используют тот же источник SDF."u8);
        ImGui.Text("После commit кисти перезаписываются только затронутые страницы; полный SSBO не загружается заново.");
        ImGui.Separator();

        ImGui.Text($"Режим: {currentMode}");
        ImGui.Text($"Sparse Brick: {(sparseReady ? "готов" : buildRequested ? "подготовка" : "не готов")}");
        ImGui.Text($"Подготовка: {status}");
        if (!string.IsNullOrWhiteSpace(error))
            ImGui.TextColored(new float4(1f, 0.28f, 0.18f, 1f), $"Ошибка: {error}");
        if (!sparseReady && !buildRequested &&
            !string.IsNullOrWhiteSpace(error) &&
            ImGui.Button("Повторить подготовку Sparse Brick"u8))
            return TerrainVolumeBenchAction.SparseBrick;

        ImGui.Separator();
        DrawTerrainVisualDiagnostics(settings);
        ImGui.Separator();
        ImGui.Text("Редактор включается после загрузки полного page table. Обзорный шаг рендера — 4 м.");
        return currentMode == TerrainVolumeBenchMode.SparseBrick
            ? TerrainVolumeBenchAction.None
            : TerrainVolumeBenchAction.SparseBrick;
    }

    private static void DrawTerrainVisualDiagnostics(EngineSettings settings)
    {
        ImGui.Text("ЭКСПЕРИМЕНТАЛЬНАЯ ДИАГНОСТИКА ПОВЕРХНОСТИ"u8);
        string diagnosticLabel = settings.TerrainVisualDiagnosticMode switch
        {
            1 => "ID материала",
            2 => "Материал без освещения",
            3 => "Нормали SDF",
            4 => "Только освещение",
            5 => "Ячейки выборки 4 м",
            6 => "Значение SDF Q8",
            _ => "Обычный рендер"
        };
        if (ImGui.BeginCombo("Диагностический вид"u8, diagnosticLabel))
        {
            SelectTerrainDiagnosticMode(settings, 0, "Обычный рендер"u8);
            SelectTerrainDiagnosticMode(settings, 1, "ID материала"u8);
            SelectTerrainDiagnosticMode(settings, 2, "Материал без освещения"u8);
            SelectTerrainDiagnosticMode(settings, 3, "Нормали SDF"u8);
            SelectTerrainDiagnosticMode(settings, 4, "Только освещение"u8);
            SelectTerrainDiagnosticMode(settings, 5, "Ячейки выборки 4 м"u8);
            SelectTerrainDiagnosticMode(settings, 6, "Значение SDF Q8"u8);
            ImGui.EndCombo();
        }

        string diagnosticHelp = settings.TerrainVisualDiagnosticMode switch
        {
            1 => "Цвет показывает ID материала. Ступени здесь указывают на дискретный выбор/передачу материала, а не на освещение.",
            2 => "Фактический цвет материала без освещения и высотного тонирования. Сохранившиеся полосы относятся к материалу/его выборке.",
            3 => "RGB кодирует нормаль SDF. Полосы здесь указывают на градиент, нормаль или разрешение исходной выборки.",
            4 => "Показывает только скаляр освещения. Полосы здесь, отсутствующие в режиме материала без света, указывают на освещение/нормали.",
            5 => "Показывает индексы ближайших 4-метровых образцов и границы их ячеек. Совпадение полос с сеткой подтверждает артефакт шага выборки.",
            6 => "Цвет кодирует ближайший сохранённый Q8-образец SDF до трилинейной интерполяции.",
            _ => "Начальный режим для сравнения с диагностическими представлениями."
        };
        ImGui.TextWrapped(diagnosticHelp);
        ImGui.Text("Порядок теста: ID материала → материал без света → только освещение → нормали → сетка 4 м → SDF Q8."u8);
    }

    private static void SelectTerrainDiagnosticMode(
        EngineSettings settings,
        int mode,
        ImString label)
    {
        bool selected = settings.TerrainVisualDiagnosticMode == mode;
        if (ImGui.Selectable(label, selected))
            settings.TerrainVisualDiagnosticMode = mode;
        if (selected)
            ImGui.SetItemDefaultFocus();
    }

    private static void DrawDisplay(
        EngineSettings settings,
        ScreenResolution[] supportedResolutions,
        string activePresentMode)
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

        ImGui.Text("Изменения разрешения применяются после перезапуска."u8);
        ImGui.Separator();
        ImGui.Text("Режим окна: оконный"u8);
        ImGui.Text("РЕЖИМ ПРЕЗЕНТАЦИИ VULKAN"u8);

        string presentModePreview = settings.PresentMode switch
        {
            EnginePresentMode.AutoLowLatency => "Auto (Low Latency)",
            EnginePresentMode.Mailbox => "Mailbox",
            EnginePresentMode.Fifo => "FIFO",
            EnginePresentMode.Immediate => "Immediate",
            _ => "Auto (Low Latency)"
        };
        if (ImGui.BeginCombo("Present Mode"u8, presentModePreview))
        {
            foreach (EnginePresentMode mode in Enum.GetValues<EnginePresentMode>())
            {
                string label = mode switch
                {
                    EnginePresentMode.AutoLowLatency => "Auto (Low Latency)",
                    EnginePresentMode.Mailbox => "Mailbox",
                    EnginePresentMode.Fifo => "FIFO",
                    EnginePresentMode.Immediate => "Immediate",
                    _ => mode.ToString()
                };
                bool selected = settings.PresentMode == mode;
                if (ImGui.Selectable(label, selected))
                    settings.PresentMode = mode;
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }

        ImGui.Text($"Активный режим swapchain: {activePresentMode}");
        ImGui.Text("Auto: Mailbox → Immediate → FIFO. Ручной режим при отсутствии поддержки откатывается в FIFO."u8);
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
        ImGui.Text("F1 — поверхность, F2 — сечение, F3 — панель сечения."u8);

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

        ImGui.Text("Esc отменяет переназначение; F1 и F2 переключают виды карты."u8);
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

    private static void DrawTerrain(EngineSettings settings)
    {
        ImGui.Text("ЕДИНАЯ КАРТА МИРА"u8);
        ImGui.Text("Поверхность и сечение используют один источник данных."u8);
        ImGui.Text("Режим сечения отсекает ту же самую поверхность мира по высоте."u8);

        ImGui.Separator();
        ImGui.Text("РЕЖИМ ОТОБРАЖЕНИЯ"u8);

        if (ImGui.Button("Поверхность мира"u8))
            settings.ShowHorizontalSlice = false;

        ImGui.SameLine();

        if (ImGui.Button("Горизонтальное сечение"u8))
            settings.ShowHorizontalSlice = true;

        if (settings.ShowHorizontalSlice)
            ImGui.Text("Активен режим горизонтального сечения."u8);
        else
            ImGui.Text("Активна поверхность всей карты."u8);

        ImGui.Separator();
        ImGui.Text("Высота сечения настраивается в отдельной панели."u8);
        ImGui.Text("F3 — открыть или скрыть панель сечения."u8);
        ImGui.Text("Исходное поле плотности не упрощается; меняется только производная поверхность."u8);
        ImGui.Separator();
        ImGui.Text("SPARSE SDF STORAGE"u8);
        ImGui.Text($"Исходный шаг плотности: {TerrainGrid.SampleSpacingMeters:0.00} м");
        ImGui.Text($"Размер GPU-brick: {TerrainVolumeBenchSnapshot.BrickSize}³");
        ImGui.Text($"Размер resident-окна: {TerrainVolumeBenchSnapshot.RegionWidthMeters} × {TerrainVolumeBenchSnapshot.RegionDepthMeters} × {TerrainWorldData.WorldHeightMeters:0} м");
        ImGui.Text("Поверхность вычисляется raymarch непосредственно из SDF; mesh-LOD и mesh-culling не участвуют.");
        ImGui.Text("Длина шага луча адаптируется по знаковому расстоянию и ограничивается узкой полосой SDF.");
        ImGui.Text("Переход к другим областям мира требует перемещения resident-окна и обновления page table.");
        ImGui.Separator();
        DrawTerrainVisualDiagnostics(settings);
        ImGui.Text("В Sparse Brick нет треугольной сетки: поверхность восстанавливается raymarch из SDF."u8);
        ImGui.Text("Режимы выше изолируют материал, освещение, нормали и пространственную выборку."u8);
        ImGui.Text("Срез — GPU clipping того же SDF, без перестройки поверхности."u8);
    }

    private static void DrawPlanet(EngineSettings settings)
    {
        ImGui.Text("ТЕКУЩИЙ РЕГИОН ПЛАНЕТЫ"u8);
        ImGui.Text("Карта хранит расстояния в метрах и размещается на сфере геодезической проекцией."u8);
        ImGui.Separator();

        float latitude = settings.EnvironmentLatitudeDegrees;
        if (ImGui.SliderFloat("Широта региона"u8, ref latitude, -89.9f, 89.9f, "%.3f°"u8))
            settings.EnvironmentLatitudeDegrees = latitude;

        float longitude = settings.EnvironmentLongitudeDegrees;
        if (ImGui.SliderFloat("Долгота региона"u8, ref longitude, -180f, 180f, "%.3f°"u8))
            settings.EnvironmentLongitudeDegrees = longitude;

        float radius = settings.PlanetRadiusMeters;
        if (ImGui.SliderFloat("Радиус планеты"u8, ref radius, 100_000f, 20_000_000f, "%.0f м"u8))
            settings.PlanetRadiusMeters = radius;

        ImGui.Text($"Окружность экватора: {2d * Math.PI * settings.PlanetRadiusMeters / 1000d:0} км");
        ImGui.Text("Оси региона: +X восток, +Y высота от поверхности, +Z север."u8);
        ImGui.Text("Направление Солнца вычисляется по UTC, дате и координатам региона."u8);
        ImGui.Text("Соседние регионы связываются через двойные ECEF-координаты."u8);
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

    private static void DrawAiVision(EngineSettings settings)
    {
        ImGui.Text("ЦИФРОВОЕ ЗРЕНИЕ ИИ"u8);
        ImGui.TextWrapped(
            "Опциональная визуализация сенсора поверх готового изображения террейна. " +
            "При выключенном режиме шейдер не вычисляет шум, сетку, изолинии и границы нормалей.");
        ImGui.Separator();

        bool enabled = settings.EnableAiVision;
        if (ImGui.Checkbox("Цифровое зрение ИИ"u8, ref enabled))
            settings.EnableAiVision = enabled;

        float noise = settings.AiVisionNoiseIntensity;
        if (ImGui.SliderFloat("Интенсивность шума"u8, ref noise, 0f, 1f, "%.2f"u8))
            settings.AiVisionNoiseIntensity = noise;

        float grid = settings.AiVisionGridBrightness;
        if (ImGui.SliderFloat("Яркость координатной сетки"u8, ref grid, 0f, 1f, "%.2f"u8))
            settings.AiVisionGridBrightness = grid;

        float contours = settings.AiVisionContourStrength;
        if (ImGui.SliderFloat("Контуры рельефа"u8, ref contours, 0f, 1f, "%.2f"u8))
            settings.AiVisionContourStrength = contours;

        ImGui.Separator();
        ImGui.Text("Сетка: шаг 4 м | изолинии высот: шаг 4 м | шум сенсора: 15 Гц."u8);
        ImGui.Text("Эффект независим от базового PBR/SDF-рендера и по умолчанию выключен."u8);
    }

    private static void DrawPerformance(
        double fps,
        TerrainBaseDensityCacheStatistics densityCache,
        TerrainStorageStatistics storage)
    {
        ImGui.Text($"FPS: {fps:0}");
        ImGui.Separator();
        ImGui.Text("МИР И ИСХОДНЫЕ ДАННЫЕ"u8);
        ImGui.Text(
            $"Размер единого мира: {storage.WidthMeters:0} × {storage.HeightMeters:0} × {storage.DepthMeters:0} м");
        ImGui.Text("Источник истины: один глобальный 3D SDF; пространственные блоки — только sparse-хранилище."u8);
        ImGui.Text("Отдельной карты высот, региональных копий высоты и второго генератора поверхности нет."u8);
        ImGui.Text(
            $"Сетка SDF: {storage.WidthSamples:N0} × {storage.HeightSamples:N0} × {storage.DepthSamples:N0} samples");
        ImGui.Text($"3D SDF: {storage.VolumeSamples:N0} виртуальных узлов | шаг {TerrainGrid.SampleSpacingMeters:0.00} м");
        ImGui.Text($"Шаг источника: {TerrainGrid.SampleSpacingMeters:0.00} м | Render tile: {TerrainGrid.RenderTileCells}³ ячеек");
        ImGui.Text($"Плотный эквивалент Density: {FormatBytes(storage.DenseDensityBytes)}");
        ImGui.Text($"Плотный эквивалент Density + Material + Flags: {FormatBytes(storage.DenseChannelBytes)}");
        ImGui.Text("Плотный массив не выделяется: отсутствующие sparse-блоки читаются из одной функции SDF."u8);
        ImGui.Text(
            $"Кэш базовой плотности: {densityCache.Pages}/{densityCache.Capacity} страниц | {FormatBytes(densityCache.Bytes)}");
        ImGui.Text(
            $"Cache hits: {densityCache.Hits:N0} | misses: {densityCache.Misses:N0} | evictions: {densityCache.Evictions:N0}");
        ImGui.Text(
            $"Sample hits: {densityCache.SampleHits:N0} | generated: {densityCache.SamplesComputed:N0}");

        ImGui.Separator();
        ImGui.Text("GPU RENDER PATH"u8);
        ImGui.Text("Активный backend: SparseBrick SDF raymarch.");
        ImGui.Text($"GPU brick: {TerrainVolumeBenchSnapshot.BrickSize}³ samples | источник: {TerrainGrid.SampleSpacingMeters:0.00} м");
        ImGui.Text("Разрешение SDF не меняется по расстоянию до камеры.");

        ImGui.Separator();
        ImGui.Text("ИЗМЕНЁННЫЕ БЛОКИ ХРАНЕНИЯ"u8);
        ImGui.Text($"Блоки 16³: {storage.StoredBlocks:N0} / {storage.StorageBlockCapacity:N0} возможных адресов");
        ImGui.Text("Один канал блока: 4096 × 2 B = 8 KiB payload."u8);
        ImGui.Text($"Density: {storage.DensityBlocks} блоков | {FormatBytes(storage.DensityBytes)}");
        ImGui.Text($"Material: {storage.MaterialBlocks} блоков | {FormatBytes(storage.MaterialBytes)}");
        ImGui.Text($"Flags: {storage.FlagBlocks} блоков | {FormatBytes(storage.FlagBytes)}");
        ImGui.Text($"Всего payload изменённых каналов: {FormatBytes(storage.EditedPayloadBytes)}");
        ImGui.Text("Оценка без накладных расходов NativeList, словарей и объектов GC."u8);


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
