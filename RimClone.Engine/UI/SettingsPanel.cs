using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;
using RimClone.Camera.Core;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal enum TerrainVolumeBenchAction : byte
{
    None,
    MainMesh,
    SparseBrick,
    NanoVdb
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
        VolumeBench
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
        TerrainMeshStatistics meshStats,
        TerrainGpuStatistics gpuStats,
        TerrainLodSelectionStatistics lodStats,
        int lodPendingCaptures,
        int lodQueuedRequests,
        int lodInFlight,
        int lodDesiredNodes,
        int lodWorkerCount,
        string? lodBuildError,
        ScreenResolution[] supportedResolutions,
        EngineSettings settings,
        TerrainVolumeBenchMode volumeBenchMode,
        bool volumeBenchRequested,
        bool sparseReady,
        bool nanoReady,
        string nanoBackendStatus,
        bool shaderFloat64Supported,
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
                DrawSectionButton("Стенды рендеринга"u8, Section.VolumeBench);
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
                            framesPerSecond, densityCacheStats, storageStats, meshStats, gpuStats,
                            lodStats, lodPendingCaptures, lodQueuedRequests, lodInFlight, lodDesiredNodes,
                            lodWorkerCount, lodBuildError);
                        break;
                    case Section.VolumeBench:
                        volumeBenchAction = DrawVolumeBench(
                            volumeBenchMode,
                            volumeBenchRequested,
                            sparseReady,
                            nanoReady,
                            nanoBackendStatus,
                            shaderFloat64Supported,
                            volumeBenchStatus,
                            volumeBenchError);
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
        bool nanoReady,
        string nanoStatus,
        bool shaderFloat64Supported,
        string status,
        string error)
    {
        ImGui.Text("СРАВНЕНИЕ ПОДХОДОВ РЕНДЕРИНГА"u8);
        ImGui.Text($"Активный подход: {currentMode}");
        ImGui.Separator();

        if (ImGui.Selectable(
                "Main Mesh — существующий мешевый рендерер"u8,
                currentMode == TerrainVolumeBenchMode.MainMesh,
                default,
                new float2(560f, 34f)))
            return TerrainVolumeBenchAction.MainMesh;

        if (ImGui.Selectable(
                "Sparse Brick — разреженное SDF-хранилище"u8,
                currentMode == TerrainVolumeBenchMode.SparseBrick,
                default,
                new float2(560f, 34f)))
            return TerrainVolumeBenchAction.SparseBrick;

        if (ImGui.Selectable(
                "NanoVDB — Float LevelSet"u8,
                currentMode == TerrainVolumeBenchMode.NanoVdb,
                default,
                new float2(560f, 34f)))
            return TerrainVolumeBenchAction.NanoVdb;

        ImGui.Separator();
        ImGui.Text($"Sparse Brick: {(sparseReady ? "готов" : buildRequested ? "подготовка" : "не подготовлен")}");
        ImGui.Text($"NanoVDB: {(nanoReady ? "готов" : nanoStatus)}");
        ImGui.Text($"GPU shaderFloat64: {(shaderFloat64Supported ? "поддерживается" : "не поддерживается")}");
        ImGui.Text($"Подготовка: {status}");
        if (!string.IsNullOrWhiteSpace(error))
            ImGui.Text($"Ошибка: {error}");

        ImGui.Separator();
        ImGui.Text("Оба volume-подхода используют один снимок исходного SDF.");
        ImGui.Text("Выбор NanoVDB запускает снимок и конвертер; режим включится автоматически после готовности.");
        ImGui.Text("Если конвертер не найден, соберите tools/nanovdb-terrain-builder и перезапустите приложение.");
        ImGui.Text("Редактирование мира при активном снимке приостановлено."u8);
        return TerrainVolumeBenchAction.None;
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
        ImGui.Text("КАМЕРНЫЙ LOD"u8);
        ImGui.Text("Детализация выбирается по экранной ошибке. Дальность мира не ограничивается."u8);

        int maximumLod = settings.TerrainLodMaximumLevel;
        if (ImGui.SliderInt("Максимальный уровень LOD"u8, ref maximumLod, 0, 3))
            settings.TerrainLodMaximumLevel = maximumLod;
        ImGui.Text($"Максимальный шаг поверхности: {1 << maximumLod} м");
        if (maximumLod == 0)
            ImGui.TextColored(
                new float4(1f, 0.64f, 0.24f, 1f),
                "ТЕСТ: крупные уровни отключены, вся карта строится с шагом 1 м.");

        float targetError = settings.TerrainLodTargetErrorPixels;
        if (ImGui.SliderFloat("Целевая ошибка"u8, ref targetError, 0.5f, 3f, "%.1f px"u8))
            settings.TerrainLodTargetErrorPixels = targetError;
        ImGui.Text("Меньше пикселей — точнее геометрия и выше нагрузка."u8);

        bool culling = settings.TerrainFrustumCulling;
        if (ImGui.Checkbox("Отсекать тайлы вне камеры"u8, ref culling))
            settings.TerrainFrustumCulling = culling;
        ImGui.Text("Culling убирает невидимые draw calls, но не выгружает и не скрывает мир."u8);

        int nodesPerFrame = settings.TerrainLodNodesPerFrame;
        if (ImGui.SliderInt("Узлов на обработку за кадр"u8, ref nodesPerFrame, 1, 64))
            settings.TerrainLodNodesPerFrame = nodesPerFrame;

        float captureBudget = settings.TerrainLodCaptureBudgetMs;
        if (ImGui.SliderFloat("Бюджет захвата"u8, ref captureBudget, 0.1f, 8f, "%.1f мс"u8))
            settings.TerrainLodCaptureBudgetMs = captureBudget;
        ImGui.Text("Ограничивает захват и публикацию готовых узлов за кадр."u8);

        int workerCount = settings.TerrainLodWorkerCount;
        if (ImGui.SliderInt("Фоновые воркеры"u8, ref workerCount, 1, 16))
            settings.TerrainLodWorkerCount = workerCount;
        ImGui.Text("Число потоков применяется после перезапуска игры."u8);

        string lodSteps = maximumLod switch
        {
            0 => "только 1",
            1 => "1 / 2",
            2 => "1 / 2 / 4",
            _ => "1 / 2 / 4 / 8"
        };
        ImGui.Text($"Доступные шаги поверхности: {lodSteps} м");

        ImGui.Separator();
        bool showTriangles = settings.ShowTriangleWireframe;
        if (ImGui.Checkbox("Показывать треугольную сетку"u8, ref showTriangles))
            settings.ShowTriangleWireframe = showTriangles;
        if (showTriangles)
        {
            ImGui.TextColored(new float4(1f, 0.28f, 0.16f, 1f), "Красный — скрытые рёбра");
            ImGui.TextColored(new float4(0.18f, 0.95f, 1f, 1f), "Голубой — видимые рёбра");
        }
        ImGui.Text("Режим сетки использует готовые треугольники и не перестраивает меш."u8);
        ImGui.Text("Срез — fragment clipping готовой поверхности; меш не перестраивается."u8);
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

    private static void DrawPerformance(
        double fps,
        TerrainBaseDensityCacheStatistics densityCache,
        TerrainStorageStatistics storage,
        TerrainMeshStatistics cpuMesh,
        TerrainGpuStatistics gpuMesh,
        TerrainLodSelectionStatistics lodStats,
        int lodPendingCaptures,
        int lodQueuedRequests,
        int lodInFlight,
        int lodDesiredNodes,
        int lodWorkerCount,
        string? lodBuildError)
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
        ImGui.Text("КАМЕРНАЯ ГЕОМЕТРИЯ"u8);
        ImGui.Text($"LOD-узлы: {lodStats.LeafCount:N0} / корни: {lodStats.RootCount:N0}");
        ImGui.Text($"LOD 1м: {lodStats.Lod0:N0} | 2м: {lodStats.Lod1:N0} | 4м: {lodStats.Lod2:N0} | 8м: {lodStats.Lod3:N0}");
        ImGui.Text($"Максимальная оценка экранной ошибки: {lodStats.MaximumProjectedErrorPixels:0.###} px");
        ImGui.Text($"Захват ожидает: {lodPendingCaptures:N0} | очередь: {lodQueuedRequests:N0} | в работе: {lodInFlight:N0} | выбрано: {lodDesiredNodes:N0}");
        ImGui.Text($"Фоновые воркеры: {lodWorkerCount}");
        if (!string.IsNullOrWhiteSpace(lodBuildError))
            ImGui.TextColored(new float4(1f, 0.25f, 0.18f, 1f), $"Ошибка LOD: {lodBuildError}");
        ImGui.Text("Соседние уровни согласуются 2:1; переходы строятся Transvoxel."u8);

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
        ImGui.Text($"Пакеты геометрии мира: {cpuMesh.PacketCount}");
        ImGui.Text($"Вершины: {cpuMesh.Vertices:N0} | треугольники: {cpuMesh.Triangles:N0}");
        ImGui.Text($"Геометрия в CPU-кэше: {FormatBytes(cpuMesh.CpuBytes)}");

        ImGui.Separator();
        ImGui.Text("GPU: VRAM / VMA"u8);
        ImGui.Text($"Буферов: {gpuMesh.ChunkCount} | вершин: {gpuMesh.Vertices:N0}");
        ImGui.Text($"Треугольников: {gpuMesh.Triangles:N0}");
        ImGui.Text($"Vertex payload: {FormatBytes(gpuMesh.VertexBytes)} | index payload: {FormatBytes(gpuMesh.IndexBytes)}");
        ImGui.Text($"Общий payload GPU-геометрии: {FormatBytes(gpuMesh.VertexBytes + gpuMesh.IndexBytes)}");
        ImGui.Text($"Компактные CPU-индексы для wireframe: {FormatBytes(gpuMesh.CpuIndexBytes)}");
        ImGui.Text("GPU-вершина хранит позицию и нормаль; материал выбирается по диапазону индексов."u8);
        ImGui.Text("Используется u16 для узлов до 65 536 вершин, иначе u32."u8);
        ImGui.Text("Wireframe использует тот же vertex buffer и отдельный индексный список рёбер."u8);
        ImGui.Text("Учитываются resident vertex и index buffers; служебные расходы Vulkan не включены."u8);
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
