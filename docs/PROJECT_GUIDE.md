# RimClone Engine — справочник разработчика

> Сверено с кодом ветки `sandbox/main-clone` на 1 января 2027 года. Документ описывает фактическую реализацию, а не целевую архитектуру. Главный рабочий рендер-путь сейчас — Vulkan SparseBrick SDF raymarch.

## 1. Быстрая схема проекта

У проекта есть один авторитетный источник рельефа и два независимых потребителя этого источника: GPU-рендерер и физика Jolt.

```text
TerrainWorldScene
  └─ TerrainWorldData             1 м, единое редактируемое поле плотности
       ├─ TerrainDensitySnapshot  неизменяемый снимок для фоновых работ
       │    ├─ TerrainVolumeBenchSnapshot  4 м, SparseBrick 8³, Q8
       │    │    └─ VulkanTerrainRenderer  постоянные SSBO + PBR texture arrays
       │    │         └─ TerrainVolumeRaymarch.frag
       │    │              └─ TerrainVolumeSparseBrick.frag
       │    └─ TerrainPhysicsWorld  Jolt MeshShape коллайдеры 16 м
       ├─ Brush edits → commit в TerrainWorldData → точечные GPU page patches
       └─ EntitySimulation (Arch.Core)
            ├─ EntityBlueprint → procedural structure / robot
            ├─ StructuralIntegritySystem → HP, anchor BFS, detached fragments
            └─ shared TerrainPhysicsWorld → Jolt MutableCompoundShape bodies
                 └─ Vulkan EntityInstancedPass → one indexed instanced draw
```

Это не три независимых генератора ландшафта. `TerrainWorldData` остаётся источником истины. GPU snapshot и физические коллайдеры — производные представления, которые пересобираются по мере необходимости.

### 1.1. Авторитетное поле: `TerrainWorldData`

Файл: `RimClone.Engine/Terrain/TerrainWorldData.cs`.

- Размер стандартного мира: **4608 × 4608 × 100 м**.
- Шаг исходной сетки: **1 м** (`TerrainGrid.SampleSpacingMeters`).
- Знак исходной плотности: **положительное значение — внутри твёрдого тела, отрицательное — воздух**.
- Хранилище разреженное: явные изменённые блоки имеют размер **16³**; невыделенные отсчёты вычисляются детерминированным процедурным источником и обслуживаются базовым page cache.
- Каналы блока независимы: плотность (`short`), ID материала (`ushort`), флаги (`ushort`). Отсутствие канала не требует выделять плотный массив для всего мира.

Процедурная форма создаётся через `TerrainDensitySource`, `TerrainLandform`, `TerrainCaveField` и `TerrainNoise`. В поле есть центральный горный массив, северный хребет, mesa, бассейн/впадина, вулканическая кальдера и пещерный компонент. Это всё части одной функции плотности, а не отдельные карты высот.

### 1.2. Снимок для GPU: `TerrainVolumeBenchSnapshot`

Файл: `RimClone.Engine/Terrain/TerrainVolumeBenchSnapshot.cs`.

- Обзорная сетка берёт каждый четвёртый отсчёт источника: **4 м** (`SampleStride = 4`).
- GPU page/brick имеет размер **8 × 8 × 8** отсчётов. При шаге 4 м одна страница покрывает **32 м** по каждой оси.
- Полная таблица страниц индексируется по X/Y/Z. В таблице может находиться индекс загруженного brick либо один из специальных маркеров: `SolidPageIndex = 0xfffffffe` и `AirPageIndex = 0xffffffff`.
- Snapshot хранит только выбранные страницы, но таблица адресации покрывает всё пространство рендера.
- Снимок строится в фоне в `TerrainVolumeBenchRuntime`; GPU-буферы и pipeline создаются на render thread в `VulkanTerrainRenderer`.
- После первоначальной загрузки большие CPU payload-массивы снимка освобождаются. При редактировании строятся только затронутые 8³ page patches, а не весь GPU SSBO.

**Не путать разрешения:** 1 м — источник и редактирование; 4 м — текущий обзорный GPU SparseBrick snapshot; 32 м — размер одной GPU-страницы. 32 м — не шаг выборки и не размер вокселя.

### 1.3. Рендер: Vulkan + два GLSL-фрагмента

Основная точка сборки shader source — `VulkanTerrainRenderer.VolumeBench.BuildTerrainVolumeFragmentShader()`.

Метод склеивает:
1. `#version 450` и размеры сетки/страниц;
2. объявления SSBO page table, расстояний, атрибутов и edit markers;
3. PBR sampler2DArray и push constants;
4. `TerrainVolumeSparseBrick.frag`;
5. `TerrainVolumeRaymarch.frag`.

Затем `CreateTerrainVolumePipeline()` компилирует собранный фрагментный shader через ShaderC в SPIR-V и создаёт Vulkan pipeline.

- `TerrainVolumeSparseBrick.frag` отвечает за чтение SparseBrick, трилинейную интерполяцию плотности, page-table lookup и выборку материала.
- `TerrainVolumeRaymarch.frag` отвечает за камеру, пересечение луча с bounds, conservative sphere tracing, уточнение hit, нормаль, диагностические виды, единый PBR `evaluateTerrainPbr` для ближнего и дальнего террейна, атмосферный туман и AI-overlay.
- Консервативная поверхность сохраняет `stepScale = mix(0.75, 0.85, smoothstep(40, 400, t))` (максимум 0.85). Базовый `minStep` не меняется: `mix(0.15, min(2.5, max(0.5, t * 0.004)), smoothstep(20, 300, t))`. Только в зоне атмосферного горизонта после 1050 м он плавно растёт до 4 м к 1250 м; это не меняет шаг на ближней поверхности. Hit epsilon по-прежнему ограничен 0.12 м.
- Уточнение пересечения использует 4 шага бисекции до 250 м, 3 шага в диапазоне 250–900 м и 1 шаг после 900 м. DDA пустой 32 × 32 × 32 м страницы остаётся отдельным ускорением пролёта; для компонент направления с `abs(rayDirection) < 1e-6` деление не выполняется, переход ограничивается `maxRayDistance`. Лимит raymarch — 320 итераций.
- Нормаль ближе 300 м вычисляется шеститочечной центральной разностью; дальше используется четырёхточечный тетраэдральный градиент `sampleGradientFar`. Он требует на две выборки SDF/page-table меньше для каждого дальнего попадания. Это геометрическая нормаль поля, а не normal map материала.
- PBR-текстуры хранятся отдельно от SDF в трёх GPU texture arrays.
- `MaterialId` — атрибут узла, а не признак solid/air: каждый in-bounds узел 4-метровой сетки получает базовый ID от `TerrainDensitySource` или явный paint override, даже если Q8 signed distance насыщен на `±8 м`. Нулевой ID допустим только вне source bounds или как невалидный legacy sample; CPU snapshot ищет валидный материал в радиусе двух шагов (8 м), выбирая узел с минимым `|SDF|`.
- На GPU hit-материал семплируется внутри поверхности (`hitPosition - normal * 0.5`). Если угол трилинейной ячейки приходит с ID 0 из sentinel/legacy page, shader выбирает ближайший валидный угол по `|SDF|`; если таких углов нет, выполняет ограниченный поиск в радиусе двух шагов и использует безопасный слой 1 вместо нулевого fallback.
- `EngineSettings.PresentMode` поддерживает `Auto (Low Latency)` и ручные `Mailbox`, `FIFO`, `Immediate`. Auto выбирает `Mailbox → Immediate → FIFO`; для ручного режима, отсутствующего в capabilities, применяется FIFO. `PRESENT_MODE_UNSUPPORTED` показывает отклонённый запрос и fallback, а `PRESENT_MODE_SELECTED` — реально выбранный режим и полный список поддерживаемых режимов. Смена режима пересоздаёт swapchain-зависимые image views, framebuffers и семафоры; Vulkan Device и RenderPass остаются прежними.
- При сборке/обновлении SparseBrick snapshot временные маски выбора и dirty pages, а также массивы page diagnostics берутся из `ArrayPool<T>.Shared` и возвращаются после завершения параллельных читателей. Выходные `PageTable`, SDF и MaterialFlags остаются собственностью immutable snapshot до GPU-upload. Кэш базовой плотности также переиспользует pooled 16³ backing arrays; evicted page помечается retired и возвращает буфер только после release последнего reader lease.

FOV камеры передаётся через существующий компонент `camera.w` push constants как масштаб проекции. Размер push-constant блока остаётся 32 float (128 байт).

Page table и два page SSBO имеют разную ёмкость: page table фиксирована на полную координатную сетку, а distance/MaterialFlags SSBO держат логический `allocatedPageCount` и резервный `pageCapacity`. При аллокации sentinel-ячейки её новая запись page-table загружается отдельной 4-байтовой копией в тот же transfer pass, что и 8³ Q8/MaterialFlags данные. При редком расширении capacity старые страницы сохраняются GPU→GPU, descriptor set обновляется после `WaitIdle`, и старые буферы уничтожаются только после переназначения descriptor bindings.

### 1.4. Физика: `TerrainPhysicsWorld` и Brutal.Jolt

Файл: `RimClone.Engine/Terrain/TerrainPhysicsWorld.cs`.

- Физический backend — `Ahwoo.Brutal.Jolt` (`Brutal.JoltApi`).
- Статические коллайдеры террейна строятся блоками **16 м** (`ChunkSizeMeters = 16`).
- Горизонтальный радиус активной области — 2 блока от центрального блока камеры: это до **5 × 5 колонок** по X/Z. Вертикальные блоки выбираются по всей высоте мира.
- После инициализации SparseBrick Jolt строит `MeshShape` из того же Q8 signed-distance поля с шагом 4 м, sentinel page-table и трилинейной интерполяцией, что и Vulkan shader. Чанк 16 м использует 16 × 16 × 16 ячеек по 1 м и 17 × 17 × 17 узлов: локальные узлы имеют координаты `chunkMin + (x,y,z) × 1 м`, включая обе общие плоскости 0 и 16 м. Поэтому соседние чанки вычисляют стыковочную плоскость в одних и тех же мировых координатах, без сдвига/дублирующего полушага. Узлы читаются из текущего `TerrainDensitySnapshot`, который содержит закоммиченные `Carve`/`Raise`; затем значения приводятся к тому же Q8 SparseBrick полю, что читает GPU. Пересечения тетраэдров уточняются по исходному trilinear Q8 полю. Winding каждого треугольника проверяется по центральному градиенту того же поля в его центре; fallback solid/air применяется только при вырожденном градиенте. Физические контакты Jolt `MeshShape` односторонние; `BackFaceMode.CollideWithBackFaces` применяется только к ray/shape queries, не к solver-контактам.
- Начальная residency и dirty-cook используют один фоновый worker: `Task.Run` готовит пакет максимум из 4 `MeshShape` (массивы вершин/индексов и cook Shape), а игровой поток принимает готовый пакет и устанавливает максимум 4 collider за кадр. `OnTerrainEdited` после commit кисти записывает объединённые dirty bounds и source version для каждого затронутого resident/desired чанка с 4 м halo; только до 2 чанков непосредственно под активным юнитом разрешено пересобрать синхронно в кадре штриха. Остальные чанки остаются с прошлым collider как временной опорой и ставятся в приоритетную очередь. Результат worker устанавливается только если его `SourceVersion` не старее запрошенной версии и чанк всё ещё нужен; старый collider никогда не считается актуальной residency только по факту существования. До шага Jolt критические чанки под динамическими телами гарантируются синхронно, остальные клетки текущего и прогнозного 3×3×3 объёма ставятся в async queue.
- Гравитация: (0, -9.81, 0). Фиксированный шаг: 1/60 с; до четырёх подшагов за кадр.
- Сэмплинг Jolt включает 17 узлов на ось (`0..16` м) и положительный 4-метровый sample за концом для trilinear interpolation. Обе стороны границы читают один и тот же глобальный Q8 sample и используют одинаковую tetrahedral decomposition; общий граничный контур не сдвигается относительно `chunkMin`.

F5 вызывает `SpawnTestPair`: рядом с камерой создаются динамическая сфера и коробка. Список тестовых тел ограничен 48 элементами. После спавна Camera Tool автоматически выбирает последний добавленный объект (коробку) как текущую цель Follow Target. Камера использует существующий `CopyDebugBodies(Span<TerrainPhysicsDebugBody>)`, который возвращает позиции/вращения и тип/размер формы; физическая симуляция для камеры не менялась.

`Program.DrawTerrainPhysicsDiagnostics` показывает эти тестовые тела как ImGui foreground overlay: сфера — экранная окружность, коробка — спроецированные рёбра. Это диагностическая проекция, а не полноценная depth-tested геометрия Jolt. Проекция overlay использует тот же FOV, что и основной renderer.

## 2. Карта исходников

### Запуск, UI и камера

| Файл | Ответственность |
|---|---|
| `RimClone.Engine/Program.cs` | Composition root и игровой цикл: инициализация GLFW/Vulkan/ImGui, обработка горячих клавиш, обновление камеры, физики, редактора, SparseBrick edits и вызов рендера. |
| `RimClone.Engine/UI/EngineSettings.cs` | Сохранение настроек в LocalAppData, миграции SchemaVersion и нормализация диапазонов. Здесь находятся настройки камеры, материалов кисти, AI Vision и Auto/ручной `PresentMode` swapchain. |
| `RimClone.Engine/UI/SettingsPanel.cs` | Основное окно настроек: экран, камера и bindings, террейн, планета, цвета, интерфейс, производительность, диагностика и AI Vision. |
| `RimClone.Engine/UI/CameraToolPanel.cs` | Самостоятельное окно камеры: free/first/third person, выбор динамического Jolt body, FOV/speed/damping, bookmarks и высота над SDF. |
| `RimClone.Engine/UI/TerrainEditorPanel.cs` | Панель редактора: выбор кисти, радиус, сила, материал для Paint, состояние редактирования и информация о попадании. |
| `RimClone.Engine/UI/TerrainSectionPanel.cs` | Отдельная панель горизонтального среза и высоты сечения. |
| `RimClone.Engine/UI/MainMenuPanel.cs` | Главное меню и переходы Resume / Settings / Exit. |
| `RimClone.Engine/UI/UiTheme.cs` | Единая тема ImGui. |
| `Camera.Core/CameraController.cs` | Независимая от GLFW/Vulkan математика камеры: состояние, движение, орбита, панорама, zoom и SmoothDamp. |
| `Camera.Core/CameraState.cs` | Контракт CameraState и CameraInput. |
| `Camera.Core/CameraBindings.cs` | Настраиваемые WASD-клавиши, кнопки мыши и модификаторы. |
| `RimClone.Engine/Input/GlfwCameraInputAdapter.cs` | Перевод GLFW-событий в семантический CameraInput; хранит состояние клавиш/мыши и bindings. |
| `RimClone.Engine/Input/TerrainEditorInput.cs` | Ввод курсора и кнопок мыши для редактора террейна. |

### Террейн и данные

| Файл | Ответственность |
|---|---|
| `RimClone.Engine/Terrain/TerrainWorldData.cs` | Единственный авторитетный редактируемый источник SDF, размеры мира, разреженные 16³ storage blocks и чтение процедурных отсчётов. |
| `RimClone.Engine/Terrain/TerrainWorldData.Editing.cs` | Применение кистей, изменение density/material/flags и формирование изменённых sample bounds. |
| `RimClone.Engine/Terrain/TerrainStorageBlock.cs` | Физическое хранение каналов блока 16³ и copy-on-write builder. |
| `RimClone.Engine/Terrain/TerrainBaseDensityPageCache.cs` | Кэширование вычисляемых базовых density pages для ещё не изменённых областей. |
| `RimClone.Engine/Terrain/TerrainDensitySource.cs` | Сведение базовой плотности, surface detail, cliff и cave-поля в общий скалярный источник; процедурный MaterialId. |
| `RimClone.Engine/Terrain/TerrainLandform.cs` | Основная форма поверхности: высоты, горы, хребты, mesa, basin и вулканический рельеф. |
| `RimClone.Engine/Terrain/TerrainCaveField.cs` | Cave-компонент исходного поля. |
| `RimClone.Engine/Terrain/TerrainNoise.cs` | Процедурные noise-функции, используемые источником формы. |
| `RimClone.Engine/Terrain/TerrainTypes.cs` | Основные типы координат/границ и константы сетки (`TerrainGrid`). |
| `RimClone.Engine/Terrain/TerrainDensitySnapshot.cs` | Неизменяемое versioned-представление источника для фонового построения GPU pages и физики. |
| `RimClone.Engine/Terrain/TerrainVolumeBenchRuntime.cs` | Фоновый выбор страниц, capture density snapshot и построение SparseBrick snapshot. |
| `RimClone.Engine/Terrain/TerrainVolumeBenchSnapshot.cs` | 4-метровая выборка источника, Q8 encoding, page table, MaterialFlags и incremental page patches. |
| `RimClone.Engine/Terrain/TerrainWorldScene.cs` | Владение TerrainWorldData, очередь brush edits, copy-on-write обработка и commit по версии источника. |
| `RimClone.Engine/Terrain/TerrainEditorController.cs` | Raycast под курсором, запуск диагностических проб и выполнение мазков кисти. |
| `RimClone.Engine/Terrain/TerrainRaycaster.cs` | Пересечение луча камеры с поверхностью/снимком террейна для редактора. |
| `RimClone.Engine/Terrain/TerrainBrush.cs` | Интерфейс кисти, stroke-данные и каталог `TerrainBrushCatalog`. |
| `RimClone.Engine/Terrain/TerrainDensityOperations.cs` | Математика операций Raise/Lower/Carve/Fill/Smooth/Flatten над density. |
| `RimClone.Engine/Terrain/TerrainDiagnosticBrush.cs` | Неразрушающие пробы density, gradient и GPU page table. |
| `RimClone.Engine/Terrain/RaiseTerrainBrush.cs`, `LowerTerrainBrush.cs`, `CarveTerrainBrush.cs`, `FillTerrainBrush.cs`, `SmoothTerrainBrush.cs`, `FlattenTerrainBrush.cs`, `PaintTerrainBrush.cs` | Отдельные небольшие реализации пользовательских кистей, каждая делегирует соответствующей операции мира. |
| `RimClone.Engine/Terrain/TerrainPhysicsWorld.cs`, `TerrainPhysicsWorld.HumanoidInteraction.cs` | Общий Jolt world для colliders/сущностей и helpers поддержки CubeGrid/захвата обычных динамических тел; humanoid Verlet ragdoll не создаёт Jolt bodies. |
| `RimClone.Engine/Simulation/EntityComponents.cs`, `EntitySimulation.cs` | Arch.Core ECS: unmanaged transforms, Jolt body links, structural graph refs и дочерние render-module entities. |
| `RimClone.Engine/Characters/VerletSdfRagdollSolver.cs` | 15 Verlet-частиц, BindPose DistanceConstraints, мягкие knee/elbow half-space limits, шесть циклов релаксации, SparseBrick SDF/CubeGrid collision, sleep/wake и particle drag. |
| `RimClone.Engine/Characters/HumanoidUnitSystem.cs`, `HumanoidPoseEvaluator.cs` | Переключение direct-SDF/Verlet state, инициализация от мирового SS3D pose, reconstruction bone directions и GPU skinning palette. |
| `RimClone.Engine/Navigation/FootholdQuery.cs`, `RimClone.Engine/Gameplay/CubeGridSystem.cs` | Q8 rendered-SDF sampling/normal и прямое разрешение пересечения частицы с ориентированными блоками CubeGrid. |
| `RimClone.Engine/Blueprints/EntityBlueprint.cs`, `StructureBlueprintGenerator.cs`, `UnitBlueprintGenerator.cs`, `BlueprintSpawner.cs` | Декларативные blueprint nodes/links, socket-based сборка мехов/аванпоста, compound-body spawning с точным выравниванием по SDF. |
| `RimClone.Engine/UI/SimulationSandboxPanel.cs` | Независимая `SandboxTargetPos`, фиксация при UI hover, кнопки спавна/попадания и отдельный raycast для горячих клавиш. |
| `RimClone.Engine/Destruction/StructuralIntegritySystem.cs` | HP узлов, damage flags, удаление mutable sub-shapes, anchor BFS и detached dynamic fragments. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.EntityInstancedPass.cs` | Общая procedural geometry, frame-local instance SSBO/descriptor sets и indexed instanced draw. |
| `RimClone.Engine/Graphics/Shaders/EntityInstanced.vert`, `EntityInstanced.frag` | Transform/projection, depth-aware entity shading, повреждения и AI Vision silhouette rim. |

### Рендер, шейдеры и PBR

| Файл | Ответственность |
|---|---|
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.cs` | Создание Vulkan instance/device/swapchain, frame resources и владение основным renderer. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.Frame.cs` | Запись/submit frame, вызов SparseBrick draw и GUI render. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.VolumeBench.cs` | SparseBrick SSBO, descriptor set, push constants, сборка фрагментного GLSL и создание ShaderC pipeline. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.PbrTextures.cs` | Загрузка трёх PBR texture arrays в Vulkan и sampler. |
| `RimClone.Engine/Graphics/TerrainPbrTextureGenerator.cs` | Генерация/загрузка семи PBR layers и mipmaps. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.GpuTimestamps.cs` | GPU timestamp query и измерения стадий frame. |
| `RimClone.Engine/Graphics/VulkanTerrainRenderer.Resources.cs`, `VulkanTerrainRenderer.Lifetime.cs` | Создание и освобождение renderer resources. |
| `RimClone.Engine/Terrain/Shaders/TerrainVolumeSparseBrick.frag` | GPU-адресация страниц, unpack Q8, trilinear SDF, material lookup и SDF gradient. |
| `RimClone.Engine/Terrain/Shaders/TerrainVolumeRaymarch.frag` | Camera rays, raymarch, hit refinement, lighting/PBR/fog, diagnostics и optional AI Vision overlay. |

### Диагностика и окружение

| Файл | Ответственность |
|---|---|
| `RimClone.Engine/Diagnostics/TerrainDiagnostics.cs` | Структурированные логи и профилирование террейна/камеры/GPU. |
| `RimClone.Engine/Environment/EnvironmentSimulation.cs` | Обновление погодного и солнечного состояния на кадр. |
| `RimClone.Engine/Environment/SolarModel.cs` | Положение Солнца и параметры солнечного света. |
| `RimClone.Engine/Environment/PlanetRegionFrame.cs` | Геодезические координаты региона, радиус и преобразование координат. |
| `RimClone.Engine/Environment/EnvironmentClock.cs`, `RegionalWeatherField.cs` | Модель времени и региональной погоды. |

В `RimClone.Engine/Terrain/Transvoxel/` остался набор классов адаптивной mesh/Transvoxel и LOD-селекции. Это отдельная подсистема; текущий основной fullscreen SparseBrick raymarch не строит и не рисует обычный mesh для каждого GPU brick.

## 3. Инструменты и управление

### 3.1. Горячие клавиши

| Клавиша | Действие |
|---|---|
| **F1** | Вернуться к виду всей поверхности мира. |
| **F2** | Переключиться на горизонтальное GPU-сечение. |
| **F3** | Показать/скрыть панель сечения. |
| **F4** | Показать/скрыть редактор террейна. Включается, когда SparseBrick backend и его storage готовы. |
| **F5** | Создать пару динамических Jolt-тел: сферу и коробку перед камерой. |
| **B** | Создать падающий Jolt box для проверки зазора до SDF; лог `[SIM] BODY_GROUND_CHECK`. |
| **T** | Выстрелить в узел сущности под курсором. |
| **Shift+T** | Взрыв в точке Sandbox Target. |
| **G** | Создать отряд мехов. |
| **H** | Создать bunker grid с SDF-привязкой. |
| **F6** | Показать/скрыть `Show Jolt Terrain Mesh`: wireframe-треугольники resident Jolt terrain chunks в радиусе 80 м от Sandbox Target (или цели камеры), плюс рёбра B-test cube. В HUD есть флажок `Show Jolt Mesh`; при переключении выполняется `PHYSICS_SDF_ALIGNMENT_CHECK`. |
| **F7** | Показать/скрыть отладочные опорные площадки стоп (`Show Footholds`): контакты, нормали и линия между стопами. |
| **Esc** | Во время переназначения клавиши отменяет захват; иначе закрывает окно настроек либо переключает главное меню. |

### 3.2. Свободная камера

Начальное состояние и скорость сохраняются в `EngineSettings`. По умолчанию:
- WASD — перемещение камеры в горизонтальной плоскости, ориентированной по yaw.
- Shift + ПКМ — основная орбита.
- Shift + СКМ — альтернативная орбита.
- СКМ без модификатора — панорамирование.
- Колесо — приближение/отдаление.
- ПКМ + колесо — изменение скорости перемещения.

Клавиши движения, мышиные кнопки и модификаторы переназначаются в «Настройки → Камера и управление». `GlfwCameraInputAdapter` переводит физические события в `CameraInput`; `CameraController` обрабатывает движение и демпфирование. UI Camera Tool также позволяет изменять FOV (25–110°), скорость полёта и damping. Закладки содержат четыре стартовых вида (центральная гора, вулканическая кальдера, mesa и общий высокий ракурс) плюс пользовательский слот.

### 3.3. Окно «Инструмент камеры»

Окно открывается кнопкой HUD «Камера». Режимы:
- **Свободный облёт (RTS / Orbit)** — текущая орбитальная камера.
- **От первого лица (Follow Target)** — точка камеры ставится чуть выше верхней поверхности выбранного динамического тестового тела; направление взгляда регулируется мышью.
- **От третьего лица (Follow Target)** — камера сохраняет орбитальное положение вокруг выбранного тела; дистанция задаётся ползунком.

Список целей берётся из `TerrainPhysicsWorld.CopyDebugBodies`. На текущий момент это динамические тестовые тела, созданные F5 (сфера и коробка), а не произвольные тела игрового мира. После F5 последняя созданная коробка автоматически становится выбранной целью; в выпадающем списке можно выбрать и сферу. В первом лице направление взгляда регулируется мышью; позиция следует за телом.

В окне показываются XYZ-координаты камеры и высота над поверхностью. Высота вычисляется редким запросом к исходному 1-метровому `TerrainWorldData.GetDensity` по вертикальной колонке под камерой, а не по 4-метровому GPU snapshot.

### 3.4. Bookmarks / Presets

Пять слотов хранятся в настройках:
1. Центральная гора.
2. Вулканический кратер.
3. Mesa / полигон.
4. Вид с высоты.
5. Пользовательская точка.

Для каждого слота есть «Сохранить» и, если он заполнен, «Перелететь». Перелёт переключает камеру в свободный режим и задаёт целевое состояние; существующий CameraController сглаживает движение к нему.

### 3.5. Сечения и кисти

- F2 выбирает surface slice view; F3 управляет окном сечения и его высотой.
- F4 управляет окном редактора.
- В редакторе ЛКМ запускает одиночное применение кисти, удержание ЛКМ продолжает мазок. Радиус сейчас ограничен 0.5–6 м, сила — 0.1–20.
- Порядок каталога `TerrainBrushCatalog.All`:
  1. **Поднять** — увеличить плотность.
  2. **Опустить** — уменьшить плотность.
  3. **Выкопать** — вычесть сферический объём.
  4. **Заполнить** — добавить сферический объём.
  5. **Сгладить** — смешать плотность с шестью соседними отсчётами.
  6. **Выровнять** — приблизить плотность к плоскости через точку контакта.
  7. **Материал** — назначить MaterialId твёрдым отсчётам.
  8. **Пробник плотности** — сравнить исходные 1 м и GPU 4 м значения.
  9. **Пробник нормали** — сравнить градиенты/нормали.
  10. **Пробник GPU-страниц** — посмотреть page table вокруг позиции.

Последние три — диагностические кисти; они не меняют мир. После commit реального изменения обновляются затронутые SparseBrick pages и dirty Jolt colliders.

- Видимость панели редактора и включение инструмента независимы. Закрытие панели (F4) не выключает кисть и не сбрасывает положение курсора; при включённом инструменте SDF-raycast обновляется каждый кадр, даже когда панель скрыта.
- Штрих принимается, если кисть включена, курсор не захвачен ImGui, не открыты главное меню/настройки и SparseBrick storage готов. Захват GUI блокирует изменение мира, но не сам raycast. 3D-маркер кисти отображается независимо от видимости панели.
- `STROKE_REJECTED reason=...` объясняет отказ; `STROKE_QUEUED` означает постановку операции в worker queue; `STROKE_APPLY brush=... hit=... affectedBlocks=...` появляется только после успешного commit и содержит фактическое число изменённых `TerrainStorageBlock`.
- GPU SparseBrick page — это 8³ отсчётов с шагом 4 м, то есть физический объём 32×32×32 м. После commit `BuildPagePatches` расширяет changed bounds на два шага 4-метровой сетки (8 м), обновляет резидентные страницы и материализует затронутые sentinel `AirPageIndex` / `SolidPageIndex` страницы. Для каждой страницы пересчитываются все 512 Q8 signed-distance значений и 512 слов `MaterialFlags` (MaterialId в младших 16 битах, Flags в старших 16 битах). Immutable `TerrainDensitySnapshot` читает committed `TerrainStorageBlock` и базовую плотность через leased `TerrainBaseDensityPageCache`.
- Последовательность успешного изменения: `STROKE_APPLY` → `SPARSE_EDIT_PAGE_PATCH_BUILT` → `SPARSE_EDIT_UPLOAD_QUEUED` (если затронуты resident pages) → `SPARSE_EDIT_PHYSICS_APPLIED` → `SPARSE_EDIT_COMMIT_OBSERVED`. GPU upload применяется renderer-ом в submit-кадре; `markers` — отдельная передача маркеров и не заменяет обновление страниц.
- Для любой операции committed bounds входят в SparseBrick page patch. Для геометрических операций `Program` синхронно строит patch, применяет page table до вызова `OnTerrainEdited`, затем в том же кадре перестраивает затронутые resident Jolt chunks по edit AABB + 4 м halo. При выделении новых SparseBrick pages в edit bounds включается полный 32 м page. События `PHYSICS_ON_TERRAIN_EDIT` и `PHYSICS_CHUNK_INSTALLED` фиксируют число заменённых тел, sourceVersion и triangles. Paint обновляет страницы атрибутов и SourceVersion snapshot, но не меняет геометрию Jolt.

### 3.3. Песочница сущностей

HUD-окно `Sparse Brick / Vulkan raymarch` зафиксировано по X на 16 пикселях от левого края (`ImGuiCond.Always`). Размер ограничен доступной шириной/высотой viewport, а текст переносится по wrap boundary; `AlwaysAutoResize` сохраняет автоматическую подгонку окна под содержимое в этих границах.

Окно **Entity Sandbox** использует отдельную мировую точку `SandboxTargetPos`, не связанную с `TerrainEditorController.HitPosition`. Пока курсор находится над UI (включая само окно Entity Sandbox), цель не обновляется: кнопки не могут случайно перенести спавн или взрыв под панель. Вне UI точка обновляется SDF-raycast террейна. В мире она обозначена ярким перспективно спроецированным кольцом с крестом; координаты отображаются в окне.
- `Spawn structure` создаёт многосекционный бункер/аванпост с фундаментом, опорами, стенами с бойницами, крышей и башенкой;
- `Spawn robot squad` создаёт разведчика и два штурмовых меха, каждый ставится на свою локальную высоту SDF;
- `Explosion at target` наносит радиальный урон узлам и передаёт импульс отделившимся фрагментам;
- `Shot at target` выбирает ближайший модуль в заданном радиусе, снижает HP и может оторвать часть конструкции.

Горячие клавиши работают без перемещения мыши в меню: `T` — выстрел под живым курсором, `Shift+T` — взрыв, `G` — отряд мехов, `H` — постройка. Они выполняют отдельный raycast в текущей позиции указателя и отклоняются, если указатель перекрыт UI или под ним нет SDF-поверхности.

Панель показывает число структурных графов, активных узлов и dynamic Jolt bodies. Успешный spawn пишет `[SIM] BLUEPRINT_SPAWNED`, а потеря связности — `[SIM] STRUCTURAL_COLLAPSE`. Отсутствие SDF hit отклоняет действие, а не использует случайную позицию.
## 4. Диагностические режимы рендера

HUD-комбо «GPU диагностика» в `Program.cs` содержит Beauty и все семь режимов 1–7. В окне настроек Sparse Brick список сейчас включает Beauty и режимы 1–6; Raymarch steps (7) выбирается через HUD-комбо. Режимы в `Program.cs` / shader `diagnosticMode`:

| Значение | Название в UI | Что показывает |
|---:|---|---|
| 0 | Beauty / Обычный рендер | Единый PBR `evaluateTerrainPbr` для ближней и дальней поверхности; дальний путь использует геометрическую нормаль и упрощённые параметры материала, затем атмосферный туман к цвету неба. |
| 1 | Material ID / ID материала | Дискретный MaterialId как диагностический цвет. |
| 2 | Unlit albedo / Материал без освещения | Цвет альбедо без PBR-освещения. |
| 3 | SDF normal / Нормали SDF | Отфильтрованную геометрическую нормаль поля. |
| 4 | Lighting only / Только освещение | Геометрическое скалярное освещение без текстурных PBR выборок. |
| 5 | Sample grid 4m / Ячейки выборки 4 м | Ближайшие 4-метровые ячейки и их границы. |
| 6 | Raw SDF Q8 / Значение SDF Q8 | Ближайший сохранённый Q8-образец до трилинейной интерполяции. |
| 7 | Raymarch steps / Шаги raymarch | Heatmap количества итераций луча. |

Режим 0 — нормальный рендер; семь диагностических режимов — 1–7.

## 5. PBR и «Цифровое зрение ИИ»

### 5.1. PBR-текстуры и непрямое освещение в углублениях

`TerrainPbrTextureGenerator` создаёт три массива размером 512×512, по 7 слоёв и 10 mip levels каждый:
- Albedo: `R8G8B8A8SRGB`.
- Normal: `R8G8B8A8UNorm`.
- Surface (roughness/AO/metallic): `R8G8B8A8UNorm`.

Опциональные PNG overrides находятся в `RimClone.Engine/Assets/Terrain/Pbr/`:
- `albedo_0.png` … `albedo_6.png`
- `normal_0.png` … `normal_6.png`
- `surface_0.png` … `surface_6.png`

Изображения приводятся к 512×512; недостающие текстуры генерируются процедурно. Mipmaps также строятся в генераторе. В текущем UI нет самостоятельных ползунков roughness/AO/metallic/normal strength: физические базовые значения находятся в `TerrainPbrTextureGenerator.GetPreset(layer)`; UI редактирует общий цвет грунта и фон в разделе «Цвета окружения».

**MaterialId и граница Q8 ±8 м.** Материал хранится как самостоятельный атрибут, поэтому не обнуляется на воздушной стороне поверхности или при насыщении SDF. `TerrainDensitySource` задаёт базовый ID для всех in-bounds узлов (в текущем поле это ID 1–3); `TerrainStorageBlock.Materials` хранит override кисти поверх базового ID. При создании material-канала builder заполняет им весь 16³ блок, а не только твёрдые отсчёты. Если старый блок всё же содержит ID 0, immutable snapshot ищет ближайший ненулевой ID среди 4-метровых source-узлов в радиусе 8 м, ранжируя по минимальному `abs(density)` и расстоянию.

Кисть `PaintMaterial` задаёт выбранный ID твёрдым узлам внутри исходного радиуса и распространяет его на `abs(density) <= 8 м` в дополнительной 8-метровой оболочке вокруг кисти. Поэтому материал получают solid- и air-side углы 4-метровой ячейки, если они лежат в Q8-полосе окрашенной поверхности. `BuildPagePatches` добавляет 8-метровый halo: затронутые `SolidPageIndex` и `AirPageIndex` sentinel-страницы становятся резидентными 8³ pages с актуальными Q8/MaterialFlags, а новые page-table entries загружаются вместе с payload. На shader стороне `materialPosition = hitPosition - normal * 0.5`; нулевые углы заполняются ближайшим валидным материалом по `abs(SDF)` в пределах ячейки, затем fallback search ограничен двумя шагами (8 м).

Освещение `evaluateTerrainPbr` складывается из прямого GGX-света, полусферического ambient и мягкого wrap/back-scatter fill:
- `hemisphereRadiance` смешивает небесную засветку (для нормалей, направленных вверх) с тёплым отражением земли (для нижних/обращённых вниз поверхностей).
- Непрямой AO смягчён через `indirectAo = mix(0.58, 1.0, material.ao)`: даже сильная AO-тень не обнуляет sky/ground fill внутри каверн.
- `wrappedNdotL` даёт небольшую мягкую засветку на скользящих участках, а `backScatter` зависит от обратной ориентации нормали и направления взгляда. Эти составляющие не умножаются на прямой `N·L`, поэтому остаются при `N·L = 0`; hemisphere ambient также не зависит от прямого света.

В этой версии `TerrainVolumeRaymarch.frag` нет отдельного параметра `shadow` или самостоятельного shadow-ray visibility: глубокая темнота формируется прежде всего нулевым прямым `N·L` и низким AO. Непрямые составляющие намеренно остаются активными в таком состоянии, чтобы сохранять читаемость нормалей и складок рельефа.

### 5.2. Опциональное «Цифровое зрение ИИ»

Раздел настроек «Цифровое зрение ИИ» содержит:
- чекбокс включения (по умолчанию **выключено**);
- интенсивность сенсорного шума;
- яркость координатной сетки;
- силу изолиний высот.

При включении поверх базового цвета шейдер рисует сенсорный шум (15 Гц), 4-метровую координатную сетку, изолинии высот и подсветку силуэтов. Координатная сетка затухает на 60–180 м и подавляется при производной экранного footprint выше 0.35. Для изолиний экранная ширина сглаживания ограничена с двух сторон: `contourAa = clamp(contourFootprint, 0.018, 0.065)`. После slope-фильтра `smoothstep(0.08, 0.28, 1 - abs(normal.y))` контуры умножаются на фильтр фронтального угла обзора `smoothstep(0.10, 0.32, max(dot(normal, -rayDirection), 0.0))`: на почти касательных стенках ямы изолинии подавляются, а при фронтальном взгляде сохраняют нормальную интенсивность. Это не позволяет экранному footprint раздувать линии в широкие оранжевые полосы. Контуры затухают на 220–350 м; сенсорный depth-fog начинается с 300 м, смешивая рельеф с небом и сохраняя мягкую подсветку хребтов по углу взгляда. Сетка, контуры и noise hash вычисляются только когда соответствующий коэффициент превышает 0.001. Когда `EnableAiVision` выключен (значение по умолчанию — `false`), overlay не выполняет эти расчёты. Это отдельный слой, не часть SDF или PBR.

## 6. Формат данных и ограничения

### 6.1. Density и Q8

В исходном поле `TerrainWorldData` density хранится как `short` с коэффициентом `TerrainGrid.DensityQuantization = 256`: один шаг соответствует 1/256 единицы плотности. Для 4-метровой SparseBrick выборки знак меняется на GPU-конвенцию:
- источник: **плюс внутри**, минус снаружи;
- GPU: **минус внутри**, плюс в воздухе.

`EncodeSignedDistanceFromMainDensity` вычисляет `-mainDensity`, ограничивает диапазон ±8 м (`DistanceBandMeters = 8`) и квантует тем же коэффициентом 256. Это ограниченное Q8 signed scalar поле, используемое raymarch; не следует трактовать его как неограниченное точное евклидово расстояние для любых координат.

В shader два 16-битных signed значения упакованы в один `uint` в distance SSBO. Декодирование умножает signed int16 на 1/256. Между узлами `sampleDistance` выполняется трилинейная интерполяция.

Динамическая аллокация страниц не меняет размер полной page table: запись таблицы занимает 4 байта на каждую потенциальную ячейку. При переходе ячейки из sentinel `AirPageIndex` / `SolidPageIndex` в реальное состояние renderer выдаёт следующий последовательный индекс, пересчитывает 512 Q8 значений и 512 слов `MaterialFlags`, затем копирует данные в соответствующие offsets двух SSBO и индекс в page-table SSBO. Начальная ёмкость page SSBO резервирует минимум 1024 свободных страниц или 10% от исходного числа (что больше), с ограничением по `maxStorageBufferRange`. При исчерпании резерва distance/attribute buffers расширяются минимум до ×1.5 или +256 страниц; старые страницы сохраняются GPU→GPU, descriptor set перепривязывается после `WaitIdle`, и только потом старые buffers освобождаются. CPU worker лишь формирует предложения новых allocations; фактическое обновление CPU page-table/tile map выполняется на render thread после успешного enqueue GPU upload.

### 6.2. MaterialFlags

В CPU snapshot атрибуты представлены массивом `uint MaterialFlags`, по одному слову на GPU sample:
- биты 0–15: `MaterialId`;
- биты 16–31: `Flags` (`ushort`).

Упаковка в коде: `material | ((uint)flags << 16)`. Источники материалов и flags — отдельные `ushort` каналы в `TerrainStorageBlock` / `TerrainDensitySnapshot`.

**На текущий момент отдельного именованного enum или таблицы семантики битов Flags в проекте нет.** Не назначайте этим битам значения по догадке. Перед введением флагов определите централизованную маску/enum и обновите producer, storage, snapshot и shader consumers.

### 6.3. Материалы: текущие ID и PBR layers

GPU shader извлекает нижние 16 бит и допускает ID 0–6; неизвестный ID сводится к слою 0. PBR preset layers в `TerrainPbrTextureGenerator.GetPreset`:

| ID / layer | Подпись preset в генераторе |
|---:|---|
| 0 | fallback preset (серо-каменный базовый слой) |
| 1 | snow / ice |
| 2 | sand / soil |
| 3 | rock |
| 4 | oxidized ore |
| 5 | gold ore |
| 6 | crystal |

Процедурное назначение материала сейчас находится в `TerrainDensitySource.GetMaterialId`: ID 2 назначается части центрального массива в диапазоне высот 29–48 м; ID 3 — части центрального массива в диапазоне 54–92 м; в остальных случаях возвращается ID 1.

**Есть реальное несоответствие подписей:** `TerrainEditorPanel` называет paint ID 1 «Камень», ID 2 «Почва», ID 3 «Скала», тогда как PBR preset для слоя 1 подписан «snow / ice». Для корректной семантики материалов эти названия и назначение ID нужно согласовать отдельным изменением; данный справочник не скрывает расхождение.

### 6.4. Как добавить новый материал

Если нужен новый материал, изменение не ограничивается добавлением одного PNG:

1. Расширить поддерживаемый диапазон `terrainMaterialLayer()` в `TerrainVolumeRaymarch.frag`, если layer выходит за текущие 0–6.
2. Увеличить `TerrainPbrTextureGenerator.LayerCount`, добавить preset в `GetPreset(layer)` и сохранить порядок mip/array layers.
3. Добавить `albedo_N.png`, `normal_N.png`, `surface_N.png` в `RimClone.Engine/Assets/Terrain/Pbr/` либо оставить процедурную генерацию для отсутствующих файлов.
4. Назначить ID в `TerrainDensitySource.GetMaterialId` или в соответствующей brush операции.
5. Добавить новое значение в paint combo `TerrainEditorPanel.SelectMaterial` и расширить проверку `TerrainBrushMaterialId` в `EngineSettings.Normalize` (сейчас UI и настройки разрешают только ID 1–3).
6. Добавить цвет/название в диагностический режим Material ID и обновить документацию.

Не меняйте packed layout `MaterialFlags` ради добавления нового ID: текущий формат уже резервирует 16 бит под MaterialId.

### 6.5. Сущности, чертежи и структурное разрушение

В проект подключён `Arch 3.2.0`. `Arch.Core.World` владеет корневыми сущностями и дочерними render-module entities. Компоненты `WorldTransform`, `PhysicsBodyLink`, `StructuralGraphRef` и `RenderModuleInstance` — компактные `struct`; визуальные модули ссылаются на владельца и NodeIndex, а биты `Destroyed` / `Damaged` находятся в `RenderModuleInstance.Flags`.

`EntityBlueprint` содержит `BlueprintNode` (локальный трансформ, primitive `Box` / `Capsule` / `Cylinder`, размеры как half-extents / half-height, HP, anchor, масса, MaterialId и BaseColor) и `BlueprintLink` (два индекса узлов). `UnitBlueprintGenerator` собирает меха через сокеты: таз-anchor → бедро → колено → голень → широкая ступня; от таза также крепится торс, плечевые накладки, шарниры, руки, манипуляторы, спинной энергоблок и голова с визором. Сокет родителя и ответный сокет дочернего узла совмещаются в локальном пространстве, а небольшое заглубление сокетов даёт 5–10% перекрытия в стыках. Варианты: разведчик высотой около 2,8 м, штурмовой мех около 3,4 м, солдатский экзокостюм около 1,9 м и отдельная турель. Ступни имеют нижнюю грань ровно на `localY=0`.

`StructureBlueprintGenerator` строит фундамент-anchor, четыре угловые опоры, отдельные нижние/верхние секции стен (между ними остаётся горизонтальная амбразура), перекрытие крыши, парапет и верхнюю башенку. Все секции связаны `BlueprintLink`; граф связности позволяет `StructuralIntegritySystem` отделять разрушенные компоненты и передавать их Jolt как физические фрагменты. HP основания/опор/секций откалиброваны под штатный sandbox-взрыв 5,5 м / 260 damage: ломаются anchor и несущие колонны, а выжившие стеновые панели и крыша с башенкой уходят в отдельные динамические компоненты, а не остаются одним целым rigid body. Все формы генерируются из процедурных примитивов.

Физика использует **уже существующий `Brutal.JoltApi` и тот же `TerrainPhysicsWorld`**, который владеет terrain colliders. Второй независимый `JoltPhysicsSharp` world намеренно не создаётся: его bodies не столкнулись бы с terrain colliders без отдельной синхронизации. `MutableCompoundShape` хранит под-шейпы с `UserData = NodeIndex`; при потере HP удаляется соответствующий shape и вызывается `NotifyShapeChanged`. Масса тела масштабируется через Jolt `MassProperties` суммой масс активных узлов.

`StructuralIntegritySystem` запускает BFS от всех уцелевших `IsAnchor`-узлов. Компоненты, до которых anchor BFS не дошёл, становятся отдельными dynamic root entities с новым `MutableCompoundShape` и импульсом. Render-module entity передаётся новому fragment graph без повторного создания, так что каждый визуальный узел имеет ровно одного владельца. Фрагменты продолжают сталкиваться с terrain в общей Jolt simulation.

**Единая система координат terrain / Jolt.** `TerrainWorldData.CreateDefault` задаёт `OriginMeters=(-2304, 0, -2304)` для мира 4608×4608 м. Индексы `TerrainPhysicsChunkCoord` — локальные индексы сетки, а не мировые метры. Начало коллайдера вычисляется строго как `OriginMeters + (chunk.X, chunk.Y, chunk.Z) * 16m`. Например, чанк `(143, y, 148)` начинается в мировых координатах `X=-16m, Z=64m`, а не около `(+2288m, +2368m)`.

`TerrainSparseBrickMesher` вычисляет вершины в локальном диапазоне `0..16` м по Q8-отсчётам SparseBrick; статическое тело размещается в Jolt в `ChunkWorldOrigin`. И физическая, и визуальная стороны используют один `TerrainDensitySnapshot.OriginMeters` и один page-table индекс. Динамические blueprint bodies, root transforms и F5 test bodies передают абсолютные world positions непосредственно в тот же Jolt world — к ним нельзя дополнительно прибавлять или вычитать `OriginMeters`.

Слои Jolt заданы так: `StaticTerrainLayer=0`, `DynamicObjectLayer=1`; broadphase layer 0 соответствует статическому террейну, 1 — динамическим объектам. `ObjectLayerPairFilterTable` явно разрешает пары StaticTerrain ↔ DynamicObject и DynamicObject ↔ DynamicObject. Событие `PHYSICS_LAYER_FILTER_READY` фиксирует эту конфигурацию. `TerrainSparseBrickMesher` ориентирует каждый треугольник от отрицательного SparseBrick SDF (solid) к положительному SDF (air); порядок индексов сохраняется при передаче в `MeshShapeSettings`. Диагностический RayCast запрашивает back-face hits, чтобы сравнение не зависело от направления луча.

**GridSystem: воксельная стыковка Static ↔ Dynamic.** `BlueprintSpawner` вычисляет контакт до создания Jolt body: `GridSystem` проверяет нижние грани всех активных `IsAnchor`-узлов по сетке 5×5. Источник — актуальный immutable `TerrainDensitySnapshot`; плотность положительна внутри solid и отрицательна в воздухе, поэтому anchor считается приваренным, если хотя бы один underside sample имеет `density >= -0.25 m` (воздушный зазор не больше 25 см). При контакте грид создаётся как `MotionType.Static` в `StaticTerrainLayer`; `BodyCreationSettings.SetAllowDynamicOrKinematic(true)` резервирует `MotionProperties`, а mass properties вычисляются заранее. Пока опора сохранена, тело не участвует в dynamic solver. Постройка в воздухе создаётся `Dynamic` и свободно падает.

`GridSystem.BeginFrame` отслеживает revision `TerrainWorldData`. Только при изменении SDF он перепроверяет оставшиеся anchor-узлы статических гридов. После урона anchor support также проверяется немедленно. Если ни один уцелевший anchor больше не касается воксельного поля, тот же Jolt body переводится через `BodyInterface.SetMotionType(Dynamic, Activate)` и `SetObjectLayer(DynamicObjectLayer)`; `MutableCompoundShape` и root не пересоздаются. Разрушенные связности при сохранении хотя бы одного активного anchor отделяются BFS в отдельные dynamic compound fragments. Если уничтожен последний anchor, `DetachDisconnected` не режет оставшийся грид на отдельные тела: тот же `MutableCompoundShape` полностью переключается в `Dynamic`, и постройка падает целиком.

**Динамические юниты и сон Jolt.** Мехи/разведчики/экзокостюмы/турели помечаются `EntityBlueprint.IsUnit`, всегда создаются как `Dynamic` и получают `AllowedDOFs = TranslationX | TranslationY | TranslationZ | RotationY`, `AllowSleeping=true`. Они сохраняют upright-поведение во время покоя и продолжают сталкиваться с terrain/static grids/dynamic fragments. При взрыве или попадании по юниту `MotionProperties.SetMassProperties(All, ...)` открывает вращение по всем осям; отделённые части создаются как полноценные динамические фрагменты с `AllowSleeping=true`. Все dynamic blueprint bodies и обломки могут автоматически засыпать штатным механизмом Jolt и просыпаются через активацию при импульсе/столкновении.

**Resident terrain под динамическими телами.** `PHYSICS_WINDOW` теперь является объединением полного вертикального окна вокруг камеры и локальных окон вокруг каждого активного test body и каждого зарегистрированного blueprint/fragment body. Динамические окна обновляются по текущим Jolt positions; их горизонтальный радиус — один 16-метровый чанк, вертикально удерживается слой тела и по одному слою выше/ниже. Чанк, находящийся в таком объединённом наборе, не выгружается при перемещении камеры.

Перед созданием compound body `BlueprintSpawner.Spawn` сохраняет переданный SDF hit без повторного поиска поверхности и синхронно вызывает `EnsureTerrainCollidersAt`: строятся и устанавливаются отсутствующие chunk colliders в пределах горизонтального габарита blueprint под точкой попадания; для покрытия quad ownership на вертикальной границе проверяются surface Y chunk и соседние Y chunks. Корневая позиция вычисляется как `rootY = hitPos.Y - minimumBottomLocalY` по полному повёрнутому AABB blueprint. Поэтому нижняя точка ступней/фундамента совпадает с `hitPos.Y`, без искусственного зазора 0,5 м. Для трёх разнесённых роботов отряд отдельно находит высоту SDF в каждой offset-точке и передаёт её спавнеру без дальнейшего изменения. Позиция `BodyCreationSettings`, корневого `WorldTransform` и начального Jolt body origin одна и та же; `StructuralIntegritySystem.SyncTransforms` обновляет root из `GetPositionAndRotation`, а положение каждого визуального модуля вычисляет тем же `bodyPosition + Transform(node.LocalTransform.Position, bodyRotation)`, что используется в compound shape. Масштаб модуля совпадает с `node.Size * node.LocalTransform.Scale`. Jolt хранит внутреннее положение через COM, но `BodyInterface.GetPositionAndRotation` возвращает исходный shape origin (`Body::GetPosition`), соответствующий `BodyCreationSettings.Position`; COM offset повторно не прибавляется. F5 test bodies используют динамические тела с `AllowSleeping=true`. Эталонный тест `B / Drop Test Cube` (клавиша B или кнопка в Entity Sandbox) берёт точный `SandboxTargetPos`, синхронно строит и устанавливает resident Jolt mesh-collider чанки в радиусе 32 м и удерживает их resident, пока тестовый куб существует. Создаётся ровно один `BoxShape` размером 2×2×2 м (`MotionType.Dynamic`, `AllowSleeping=true`) с центром в `(hitPos.X, hitPos.Y + 12.0, hitPos.Z)`. Transform куба передаётся в Vulkan `EntityInstancedPass`; target marker также имеет мировую static plate instance, ориентированную по SDF normal. Каждые 15 кадров до сна Jolt (и один финальный раз в момент сна) `[SIM] CUBE_DROP_TRACE` пишет world position, высоту SDF под фактическим XZ центра, зазор нижней грани и скорость Y. При контакте ожидается `clearanceY = 0.0 ± 0.15 м`.

### 6.6. Vulkan instancing сущностей

**Точный бинарный ABI shader ↔ C# (проверяется до создания Vulkan-ресурсов):**

| Блок | GLSL | C# размер / stride | Смещения полей |
|---|---|---:|---|
| Geometry vertex | SSBO `vec4 entityGeometry[]`, два vec4 на вершину | `EntityGpuVertex`: 32 B | `Position=0`, `Normal=16` |
| Instance | `EntityInstance` в `std430`: `vec4 position, rotation, scale, baseColor; uvec4 metadata` | `EntityGpuInstance`: 80 B | `Position=0`, `Rotation=16`, `Scale=32`, `BaseColor=48`, metadata uints: `MeshType=64`, `Flags=68`, `OwnerId=72`, `NodeIndex=76` |
| Push constants | общий `EntityPush` в vertex и fragment shader: шесть `vec4` | `EntityPushConstants`: 96 B | `CameraPosition=0`, `Forward=16`, `Right=32`, `Up=48`, `Projection=64`, `Effects=80` |

У `EntityInstance` array stride равен 80 B: GLSL `uvec4 metadata` на offset 64 побайтно соответствует четырём C# `uint` на offsets 64/68/72/76. Geometry SSBO читается как `vec4[]`; C# пишет position и normal в соседние 16-байтовые слоты. Push-constant layout одинаков в обоих shader stages. В логе поле `uboSize=96` обозначает размер этого push-constant блока (не отдельного descriptor UBO). C# структуры используют `LayoutKind.Explicit` и проверяются через `sizeof` + `Marshal.OffsetOf`; при несовпадении инициализация останавливается. Флаг `_instancedPassInitAttempted` не допускает повторных тяжёлых попыток в каждом кадре. Успех фиксируется одной записью `[GPU] INSTANCED_PASS_READY instanceStride=80 uboSize=96 ...`.

`VulkanTerrainRenderer.EntityInstancedPass.cs` один раз строит три procedural mesh (bevel-friendly box, низкополигональную капсулу и трёхгранный цилиндр) и записывает их в общий combined VMA buffer: geometry SSBO + index section. Для каждого frame-in-flight есть свой mapped instance SSBO и descriptor set; CPU пишет только в buffer кадра после ожидания его fence. Специальный VRAM allocator или отдельный draw call на каждый модуль не создаются.

**Единая camera projection для terrain и entities.** `TerrainCameraBasis` — CPU источник forward/right/up, camera position, focal length и aspect. Его используют `TerrainRaycaster`, Sandbox target marker и `EntityInstancedPass`; entity push constants передают уже вычисленные basis-векторы в vertex shader, а не повторно вычисляют yaw/pitch. `TerrainVolumeRaymarch.frag` строит ту же basis из тех же yaw/pitch/distance/target/FOV и использует одинаковый `forward + right*(ndcX*aspect/focal) - up*(ndcY/focal)` ray. Для Vulkan positive-height viewport верх строки — `NDC Y=-1`: entity clip Y инвертирован относительно camera-up, terrain fragment переводит `gl_FragCoord` в тот же NDC. `TerrainRaycaster` больше не имеет фиксированного focal length 2.25 и получает тот же camera FOV, что renderer.

`SimulationSandboxPanel` после каждого обновления `SandboxTargetPos` проецирует точку через этот же `TerrainCameraBasis`; `[SIM] PROJECTION_SYNC_CHECK` пишет `deltaPixels` и `passed`, критерий — менее 1,5 px. Левый HUD закреплён в `(16,16)`; compass widget закреплён сверху справа внутри viewport, ограничен размерами окна и переносит длинный текст.

Один `vkCmdDrawIndexed` отправляет все видимые модули за кадр. Vertex shader применяет transforms из instance SSBO и использует ту же yaw/pitch/FOV camera basis. Terrain raymarch пишет `gl_FragDepth` по расстоянию до SDF hit; depth attachment сохраняется, entity pipeline использует `LESS_OR_EQUAL` с отключённой записью depth. Поэтому terrain скрывает модули за холмами, а объекты не перезаписывают depth террейна. ImGui рисуется после entity pass.

`EnableAiVision` включает cyan Fresnel silhouette rim для сущностей; бит `Damaged` задаёт отдельный тёплый tint. Каждые 120 кадров `[GPU] INSTANCED_PASS_WINDOW` показывает число instance records, draw calls, состояние depth и AI Vision.

**Путь Arch → SSBO за кадр:**

1. `BlueprintSpawner` создаёт один Arch root с `PhysicsBodyLink` / `StructuralGraphRef` и по одной Arch module entity с `WorldTransform` / `RenderModuleInstance` для каждого узла blueprint.
2. Главный цикл вызывает `terrainPhysics.Update`, затем `simulation.Update`. `StructuralIntegritySystem.SyncTransforms` читает позиции и ориентации Jolt root bodies и обновляет module `WorldTransform` с учётом локальных transform каждого узла.
3. Перед `RenderFrame` `CollectRenderInstances` копирует каждый активный, не уничтоженный module в заранее выделенный staging array. Здесь намеренно нет CPU frustum-culling: окончательное отсечение выполняет GPU vertex shader. Это не даёт расхождению CPU camera basis ложно обнулить список инстансов.
4. `PrepareEntityInstancedPass` после fence соответствующего frame-in-flight копирует staging records в его mapped instance SSBO, делает flush и host→shader barrier. `DrawEntityInstancedPass` передаёт полученный instance count в один `vkCmdDrawIndexed`.

`[SIM] BLUEPRINT_SPAWNED` подтверждает создание Arch graph и модулей; `[SIM] SHOT_APPLIED` — попадание по модулю. `[SIM] ENTITY_RENDER_COLLECT_WINDOW` раз в 120 кадров показывает graphs, активные nodes, кандидатов и итоговый instance count до Vulkan. Сравнивайте его с `[GPU] INSTANCED_PASS_WINDOW`: первый диагностирует Arch → staging, второй — фактическую передачу и draw call.

`summary.txt` считает успешно завершённые вызовы `RenderFrame`, но для FPS использует тот же `frameIntervalMs` от монотонного GLFW loop clock, который передаётся в `RecordBenchFrame` и попадает в `FRAME_WINDOW`. Возврат `RenderFrame` может быть раньше реального v-sync pacing, поэтому timestamp сразу после submit/present завышал FPS относительно наблюдаемой частоты. Средний FPS теперь равен числу валидных интервалов, делённому на их суммарное время; p95 и max используют те же образцы. Benchmark и итоговая сводка тем самым измеряют одинаковую частоту кадров.
### 6.7. Нативная инициализация, boot_trace.log и владение ресурсами

При запуске приложение первым делом создаёт `boot_trace.log` в `Environment.CurrentDirectory` — рабочей директории процесса. Файл открывается синхронно с `AutoFlush = true`: каждая строка сразу сбрасывается в файл. Записи содержат локальное ISO-время, timestamp Stopwatch, sequence number и имя операции. Для нативных этапов используются пары `BEGIN` / `DONE`; при аварийном завершении процесса последняя строка `BEGIN` указывает на вызов, внутри которого процесс оборвался. `boot_trace.log` дополняет `events.log` и не зависит от успешной инициализации `TerrainDiagnostics`.

Трассируются GLFW/Vulkan startup, выбор GPU, создание VkDevice/VMA/swapchain/render pass, frame resources, ShaderC, загрузка и компиляция entity shaders, Vulkan shader modules, descriptor resources, pipeline layout и `vkCreateGraphicsPipelines`. Отдельно трассируются `TerrainPhysicsWorld`, `PhysicsSystem.Init`, Arch ECS world, `EntitySimulation`, спавн blueprint/fragment, создание Jolt child shapes, каждый `MutableCompoundShape.AddShape` и создание physics body. Важное ограничение: при native heap abort будет гарантированно сохранена последняя записанная строка, но стек native вызовов и виновность конкретной библиотеки одним trace-файлом не доказываются.

**Jolt ownership / lifetime:**

- Проект использует `Brutal.JoltApi` и общий `TerrainPhysicsWorld`; отдельного `JoltPhysicsSharp` world здесь нет. Нативный порядок: `RegisterDefaultAllocator` → `Factory.Create` → `RegisterTypes` → allocator/job system/filters → `PhysicsSystem.Create` → `PhysicsSystem.Init`. `MutableCompoundShape.Create` запрещён до успешного `PhysicsSystem.Init`.
- Текущая сборка использует `MutableCompoundShape.Create()` + `AddShape(..., Shape, ...)`, а не `MutableCompoundShapeSettings.AddShape(ShapeSettings)` + `Create(settings)`. Поэтому `BoxShapeSettings` / `CapsuleShapeSettings` / `CylinderShapeSettings` остаются живы на протяжении синхронного `CreateShape()`; полученные concrete `Shape` handles сохраняются в массиве до окончания всех `AddShape`. Jolt compound удерживает ссылки на добавленные child shapes; временные child handles освобождаются после завершения сборки. Если в будущем перейти на settings-based `MutableCompoundShape.Create(settings)`, сами `ShapeSettings` обязаны оставаться живыми до возврата этого `Create(settings)`.
- `StructuralGraph` владеет своим `MutableCompoundShape`. При удалении сначала выполняются `BodyInterface.RemoveBody` и `DestroyBody`, затем освобождается compound handle. Временные `BodyCreationSettings`, `MassProperties` и дочерние Shape handles освобождаются отдельно; один handle нельзя передавать двум владельцам и нельзя освобождать повторно.

**Vulkan ownership / pointer rules:**

- Entity pass использует один immutable geometry VMA buffer и отдельный mapped instance SSBO для каждого frame-in-flight. CPU перезаписывает instance SSBO только после ожидания fence соответствующего кадра. Минимальный размер каждого буфера — 256 байт; descriptor range должен оставаться не больше выделенного VkBuffer size. Mapped pointer используется до уничтожения VMA allocation и не переживает ресурс.
- Для `vkAllocateDescriptorSets` длина массива `SetLayouts` обязана совпадать с `DescriptorSetCount`: теперь оба равны `FramesInFlight`. Для descriptor updates массивы `VkDescriptorBufferInfo` и `VkWriteDescriptorSet` имеют по `FramesInFlight * 2` элементов; `BufferInfo` указывает на соответствующий элемент первого массива до синхронного возврата `vkUpdateDescriptorSets`.
- Pipeline layout получает один pointer на один descriptor layout и один push-constant range — обе длины равны 1. Graphics pipeline использует два shader stages, один viewport, один scissor и один color attachment. `VkPipelineVertexInputStateCreateInfo` намеренно имеет нулевые binding/attribute counts и null pointers: вершинные данные читаются из storage buffer в vertex shader. Entity ABI: geometry vertex 32 B (offsets 0/16), std430 instance 80 B (offsets 0/16/32/48/64/68/72/76), push constants 96 B (offsets 0/16/32/48/64/80). В обоих shader stages push layout должен совпадать; C# проверяет каждый offset до создания буферов. Для каждого `stackalloc` длина массива должна совпадать с соответствующим Vulkan Count, а указатели на локальные структуры/массивы допустимы только пока синхронный Vulkan вызов ещё не вернулся.
- `ShaderStages` принимает ownership созданных `VkShaderModule` и уничтожает их при `Dispose`. После успешного конструктора локальные handles обнуляются; fallback `DestroyShaderModule` применяется только если конструктор `ShaderStages` не завершился. Нельзя вручную уничтожать shader modules после Dispose владельца.
- `DestroyEntityInstancedPass` вызывается при уничтожении renderer после `WaitIdle`; флаги созданных ресурсов защищают от повторного уничтожения. Сначала освобождаются pipeline/layout/descriptors, затем frame-local VMA buffers и общий geometry buffer. Не освобождайте VMA allocation отдельно от принадлежащего ему VkBuffer и не вызывайте повторный destroy.

## 7. Сборка, запуск и проверка

Проект `RimClone.Engine/RimClone.Engine.csproj` таргетирует **.NET 10**, использует C# preview и unsafe code. Основная команда сборки из корня репозитория:

```powershell
dotnet build .\RimClone.Engine\RimClone.Engine.csproj -c Release
```

Shader resources включены в сборку как EmbeddedResource. Полный фрагментный shader собирается при создании SparseBrick pipeline и компилируется ShaderC в SPIR-V во время запуска. Поэтому успешный C# build сам по себе ещё не подтверждает успешную компиляцию runtime shader: для полной проверки нужно запустить приложение, дождаться создания SparseBrick pipeline и убедиться, что в логе есть `PIPELINE_CREATE_READY name=terrain-sparse-brick` / `SPARSE_DESCRIPTOR_CREATE_DONE`, а ошибок ShaderC нет.

Полезные источники диагностики:
- `boot_trace.log` — синхронная трассировка запуска с AutoFlush. Читайте последнюю строку: незакрытый `BEGIN` показывает native этап, во время которого оборвался процесс;
- `events.log` — общий поток диагностических событий;
- записи `VOLUME_PIPELINE_ACTIVE`, `VOLUME_DEBUG_STATE` — активные параметры raymarch; ожидаемые значения: `airPageDda=true`, `maxSteps=320`, `stepScaleMax=0.85`, `horizonMinStepMax=4m`, одна итерация бисекции после 900 м и тетраэдральная нормаль после 300 м;
- `TERRAIN_FRAME_ROUTE`, `GPU_TIMESTAMP_WINDOW` — маршрут кадра и средние GPU-времена sky/terrain/overlay/gui;
- `FRAME_FENCE_WINDOW` и `FRAME_FENCE_STALL` — ожидание fence и возможные задержки синхронизации при FIFO;
- `VOLUME_RENDER_PROFILE` — раз в 120 кадров и при изменении настроек: разрешение swapchain, фактически выбранный present mode/vsync, AI Vision, XYZ/высота камеры над SDF, pitch/yaw/FOV, диагностический режим, сечение, цвета, terrainGpuMs, `airPageDda`, `maxRaySteps=320` и максимальный `farMinStepMax=4` у горизонта;
- `TERRAIN_GPU_BUDGET_EXCEEDED` — предупреждение, если GPU-время terrain превышает 14 мс; событие повторяется не чаще одного раза за 5 секунд и включает разрешение, AI Vision, diagnostic mode и высоту камеры;
- `PHYSICS_JOLT_READY`, `PHYSICS_LAYER_FILTER_READY`, `PHYSICS_WINDOW`, `PHYSICS_SPAWN_SUPPORT`, `PHYSICS_TEST_BODIES_SPAWNED` — инициализация слоёв, окно resident-коллайдеров вокруг камеры и динамических тел, а также синхронная гарантия опоры перед спавном;
- `CUBE_DROP_SPAWN`, `CUBE_DROP_TRACE` — базовый B-test: ID и координаты куба, SDF Y под его XZ, clearance нижней грани, Jolt sleeping и вертикальная скорость; `coverage=3x3x3` / `pinnedChunks` подтверждают стартовое покрытие вокруг куба;
- `PHYSICS_BODY_TERRAIN_COVERAGE`, `PHYSICS_BODY_TERRAIN_RESIDENCY_FAILED` — синхронная подготовка критических центрального и нижнего чанков перед шагом Jolt; оставшаяся 3×3×3 область текущей и прогнозной позиции `pos + velocity × 0.2 с` ставится в фоновую очередь;
- `PHYSICS_SDF_ALIGNMENT_CHECK` — сравнение SparseBrick zero crossing и вертикального Jolt CastRay по terrain-only hits. Поля: `worldXZ`, `visualSdfY`, `joltPhysicsY`, `deltaY`, `triangles`, `trigger`; `abs(deltaY) < 0.15 м` — измеряемый критерий проверки, не предположение из размера микросетки. Проверка запускается при `B` и при каждом переключении `F6`;
- `[SIM] BODY_FELL_THROUGH_TERRAIN` — аварийное событие, когда динамическое тело находится ниже найденной SDF-поверхности более чем на 5 м; включает `residentChunksAroundBody`, координаты, скорость и версию источника.
- `INSTANCED_PASS_READY instanceStride=80 uboSize=96` — успешный запуск GPU instance pass с известным ABI; повторная инициализация после первой неудачи блокируется на время жизни renderer;
- `[SIM] BLUEPRINT_SPAWNED`, `[SIM] SHOT_APPLIED`, `[SIM] ENTITY_RENDER_COLLECT_WINDOW` — создание модулей, применение попадания и число records, прошедших из Arch в staging SSBO;
- `CAMERA` и `RAYCAST` — ввод камеры и попадания редактора; при включённой кисти raycast выполняется каждый кадр.
- `RAW_LMB_DOWN` фиксирует видимость панели, включение кисти, GUI capture и причину блокировки; затем проверяйте `STROKE_REJECTED`, `STROKE_BEGIN` / `STROKE_END`, `STROKE_QUEUED` и `STROKE_APPLY`.
- `SPARSE_EDIT_COMMIT_OBSERVED`, `SPARSE_EDIT_PAGE_PATCH_BUILT`, `SPARSE_EDIT_PHYSICS_APPLIED` и `PHYSICS_ON_TERRAIN_EDIT` показывают последовательность commit → SparseBrick page table → dirty queue. В `PHYSICS_ON_TERRAIN_EDIT` сравнивайте `immediateAttempts` (не более 2), `immediateRebuiltChunks`, `queuedChunks` и `elapsedMs`; `PHYSICS_CHUNK_BATCH_STARTED/COMPLETE` показывают фоновые cook/install пакеты (не более 4 за пакет/кадр). `PHYSICS_CHUNK_INSTALLED` фиксирует замену collider.
- `SPARSE_EDIT_PAGE_PATCH_BUILT` содержит число 32-метровых страниц и объём пересчитанных SDF/MaterialFlags; `SPARSE_EDIT_PAGE_PATCH_REJECTED reason=unallocated-pages` означает, что кисть затронула область, которой нет в SparseBrick page table (для неё нужен рост page table/SSBO), а не проблему raycast или worker commit.

`summary.txt` считает успешно завершённые вызовы `renderer.RenderFrame`; главный цикл передаёт монотонный `renderedFrameSequence` и измеренный `frameIntervalMs` в `TerrainDiagnostics.RecordFrame(frameId, frameIntervalMs)`. Повторный или устаревший ID отклоняется и учитывается в `Duplicate frame records suppressed`. Интервалы для среднего FPS, p95 и max берутся из того же GLFW loop clock, что и `FRAME_WINDOW`, поэтому не зависят от того, насколько рано Vulkan present возвращается на CPU.

При изменении render path сначала проверьте обычный Beauty mode, затем сравните Material ID, Unlit albedo, Lighting only, SDF normal и Sample grid. При изменении источника данных отдельно проверяйте edit commit, GPU page patch и пересоздание dirty Jolt chunks.


## Skinned humanoids: Xbot rig, Vulkan skinning, procedural stance and wardrobe

The optional humanoid source asset is
`RimClone.Engine/Assets/Models/human_base.glb`. If it is missing,
`HumanoidRigAsset.LoadOptionalAsync` requests the three.js Xbot GLB with a
10-second timeout, verifies its GLB 2.0 header and writes it atomically.
Download and SharpGLTF parsing run asynchronously away from the GLFW/render
loop. Failure remains optional; terrain and the static entity pass continue.

`HumanoidRigAsset` reads POSITION, NORMAL, TEXCOORD_0, BaseColor, JOINTS_0,
WEIGHTS_0, the shared Skin.Joints hierarchy and InverseBindMatrices. It builds
the rest-pose hierarchy, evaluates each joint matrix using the inverse-bind
matrices, and measures the weighted skinned vertex bounds. The model scale is
`1.80 / BindPoseHeight`; the render pivot uses the measured bind-pose minimum
Y, so the nominal sole plane is at the sampled ground contact rather than a
fixed capsule-center offset. The render pivot is the live unit's lower support plane (center position
minus half the current stance capsule height), shifted by BindPoseMinY. Terrain elevation affects only
HumanoidRenderInstance.Position; it is removed before pelvis/IK math and never
enters local Hips translation or the skinning palette. The 67-joint rig fits
the 128-joint palette limit.

`VulkanTerrainRenderer.SkinnedEntityPass` uploads immutable geometry/index
data once. Frame-in-flight instance and bone SSBOs are updated independently;
stance changes do not rebuild or re-upload the source mesh. The pass shares
the entity PBR texture arrays, terrain depth attachment, camera projection,
Sun push constants and AI Digital Vision flag. Xbot `Beta_Surface` is mapped
to matte olive tactical material; `Beta_Joints` is mapped to dark metallic
steel. Metallic/roughness and visor-emission data travel in a dedicated
material vec4 in the 112-byte skinned vertex ABI; C# Vulkan descriptor bindings
and descriptor-set layout remain unchanged. HumanoidSkinVertex and
SkinnedGpuVertex are both asserted as 112 bytes with seven 16-byte lanes at
offsets 0, 16, 32, 48, 64, 80 and 96. The source-to-GPU copy is field-by-field,
with the four joint indices written as the uvec4 lane. Skinned geometry is
read through the std430 SSBO (set=0,binding=0), so Vulkan vertex-input
binding/attribute counts intentionally remain zero. GLSL layout(location=0..7)
in the vertex shader declares stage outputs, not vertex inputs.

`WardrobeSystem` creates an outer skinned shell from the source triangles.
It offsets the vertices by 18 mm in normalized world scale and copies each
vertex's four joint indices and weights unchanged. The shell has its own index
range and zone-specific colors/materials for helmet/head, torso armor, arms,
gloves, trousers and boots. Wardrobe mode draws the shell range instead of
the original body range; this is the body mask that prevents the base surface
from z-fighting or showing through the clothing. Geometry is extracted once
during import, not per frame.

The target `human_base.glb` is loaded locally and read-only. It supplies
the only visible mesh (`Body - Human Complete`) and the original 49-bone
SS3D palette. All motion is procedurally evaluated from its bind pose;
there is no external donor file, baked clip or animation download.


GetPelvisDrop converts support points to metres relative to the capsule lower
plane, clamps the result to [-0.45, 0.0] m, and cannot raise the pelvis above
BindPose. On level terrain at StanceHeight=1.0 it returns exactly zero. The
pose evaluator converts this bounded metre offset into source-rig units; the
bone palette stays model-local and world placement comes only from the
HumanoidRenderInstance transform.

Stance Height is continuous from 0..1: 0..0.35 blends prone/crawl with the
pelvis close to the ground, while 0.35..1 blends deep crouch through
intermediate half-squats to full standing. Lean is -1..1: hips shift laterally,
the spine rolls and the head/arms counter-rotate. In upright stance the Xbot
shoulders are rotated from BindPose to approximately 68 degrees below
horizontal, with approximately 15 degrees of elbow bend; the arms counter-swing
in opposite phases to the legs. Acceleration and turning drive spring-damper
body pitch/roll; the head and upper chest track the sandbox
cursor with `LookAt`, and nearby targets activate arm reach IK. The prone
pose lays the spine forward and adds a crawl arm cycle.

Living mannequins own no Jolt `CharacterVirtual`. HumanoidUnitSystem advances
their position and velocity directly, using the continuous SDF zero crossing
and gradient for vertical support. Stance changes update only the kinematic
capsule height and preserve its lower support plane; short Jolt sphere sweeps
clip movement against CubeGrid and non-terrain dynamic bodies.

In Entity Sandbox, `Spawn Humanoid (U)` or hotkey `U` spawns at the current
`SandboxTargetPos`. The mannequin then patrols around its spawn point.
The panel exposes Stance Height, Lean and the tactical wardrobe toggle.
`C` selects crouch, `Z` selects prone, `Q`/`E` adjust lean,
`Ctrl+wheel` adjusts stance continuously, and `V` toggles grid construction.

Verlet-SDF Ragdoll is connected to humanoid hit/explosion events. Y activates it
manually, while T and Shift+T apply the impact to its particles after a valid hit.
Automatic ragdoll is limited to confirmed free fall: the direct-SDF unit must
be unsupported for at least 0.40 s and have vertical velocity below -6.0 m/s.
Running down a slope or missing a foothold probe alone never activates it.
The humanoid limit is 24 units.


## Игровой слой: процедурные CubeGrid и рабочие NPC

Игровой слой использует общий Arch/Jolt/Vulkan pipeline: один Arch root entity и один Jolt
body на грид, один `MutableCompoundShape` на набор блоков, без отдельного entity на каждую
ячейку. Размер ячейки `CubeGridSystem.CellSize = 2 м`.

### Генератор кораблей и баз

`RimClone.Engine/Grids/ProceduralShipGenerator.cs` строит детерминированный объёмный грид
из `seed` и класса `ProceduralStructureClass`:

- `ShuttleFighter` — компактный корабль с клиновидным ступенчатым носом, килем, рубкой и
  боковыми спонсонами;
- `IndustrialHauler` — удлинённый корпус с многоуровневыми симметричными грузовыми отсеками;
- `PlanetaryOutpost` — квадратная опорная платформа с периметром, угловыми башнями,
  центральным реакторным и складским ядром.

Генерация корпуса выполняется симметрично по X: все зеркальные пары имеют одинаковый тип
и одинаковый прогресс сборки. Центральный киль и реактор/склады формируются отдельно от
внешней брони. Нос сужается ступенями, кокпит находится выше основного корпуса, крылья и
спонсоны вынесены в стороны. Расстановка `Thruster` учитывает все шесть направлений:
маршевые двигатели смотрят к -Z, тормозные — к +Z, боковые — к ±X, подъёмные — к +Y,
посадочные — к -Y. Поле Facing определяет ориентацию визуального блока; Jolt использует
совпадающие по сетке кубические child shapes.

Флаг `partiallyBuilt` оставляет детерминированную часть внешних ArmorBlock с
`BuildProgress = 0.25`. Для зеркальных координат решение вычисляется по `abs(X)`, поэтому
прогресс симметричен и повторяется для одного seed. Рабочие NPC выбирают такие блоки и
доводят прогресс до 1. UI песочницы предоставляет поле `Seed`, рандомизацию seed, выбор
класса, `Generate Random Ship`, `Generate Planetary Outpost` и переключатель незавершённой
постройки.

### Блоки, каркас и геометрия

`CubeGridSystem` хранит `GridBlock` в `Dictionary<Vector3I, GridBlock>`. Удаление блока
обновляет `MutableCompoundShape` под Jolt BodyLockWrite, затем выполняется BFS по шести
соседям; разорванные компоненты становятся самостоятельными динамическими гридами.
Блоки имеют HP, тип, направление тяги и прогресс сборки.

Для устранения диагональных полос / Z-fighting в entity pipeline исправлены winding-порядки
всех шести граней куба, capsule и triangular-prism cylinder. Треугольники теперь формируют
наружно направленные нормали; коллинеарные треугольники не должны получать фиктивную
нормаль. Entity depth test сохраняет запись в общий depth buffer, поэтому передние
инстансы закрывают задние. Размер завершённого куба задаётся половиной `CellSize * 0.998`:
зазор между соседними ячейками ограничен 0,2% шага, без пересечения геометрии. До 50%
сборки показывается отдельный тонкий каркас из рёбер; рёбра заканчиваются до углов и не
дублируют объём брони. После 50% рисуется ровно один объёмный инстанс блока. Между 50 и
100% визуально меняется цвет сварки, а не накладывается второй меш. Типы Reactor, Storage
и Thruster не превращаются в ArmorBlock в середине сварки.

### glTF-модели и GPU загрузка

В папке `RimClone.Engine/Assets/Models/` используются точные имена:

- `npc.glb` — рабочий NPC;
- `block_armor.glb` — броня/корпус;
- `block_thruster.glb` — двигатель;
- `block_reactor.glb` — реактор;
- `block_storage.glb` — складской модуль (необязательный).

Каталог принимает также одноимённые `.gltf`. Через SharpGLTF он проходит по mesh-bearing
scene nodes, применяет мировые transforms узлов, получает треугольники и нормали (если
нормали отсутствуют — рассчитывает плоские по поверхности), вычисляет bounding box и
нормализует геометрию. `npc.glb` приводится к высоте 1,8 м с центром X/Z и pivot на подошве
(Y=min). Для блоков максимальный размер bounds становится 2 м, а pivot совмещается с
центром bounds. Это позволяет использовать модели с произвольным исходным масштабом и
смещённым origin без ручных правок сцены.

При первой инициализации entity pass встроенные примитивы и импортированные треугольники
упаковываются в общий постоянный geometry SSBO. Импорты загружаются один раз, а instanced
records группируются по mesh и отрисовываются отдельными indexed batch вызовами. Повторных
GPU uploads на кадр нет. Общий ModelAssetCatalog остаётся статическим: узловые transforms поддержаны, но
он не вычисляет glTF skinning и animation tracks. Skinned humanoid использует
отдельные HumanoidRigAsset, HumanoidPoseEvaluator и SkinnedEntityPass (см. раздел
Skinned humanoids выше). Если обычная статическая модель отсутствует, для неё
может использоваться предусмотренный процедурный fallback; для humanoid fallback
из примитивов не создаётся. Jolt collision shape
блоков остаётся регулярным кубом 2×2×2 м независимо от визуального glTF. Источник
геометрии не обязан содержать PBR-материалы или текстуры: текущий importer передаёт
позиции/нормали, а цвет задаётся tint инстанса; material/texture channels пока не
переносятся в Vulkan.

### Worker NPC и навигация

`WorkerNpcSystem` ограничен тремя персонажами и использует Jolt `CharacterVirtual`:
`MaxSlopeAngle = 45°`, `WalkStairsStepUp = 0.6 м`, capsule collision, гравитация и
`ExtendedUpdate`. RoyT.AStar строит путь в XZ; высоты берутся из SDF, недопустимые
перепады высоты не соединяются, а фактические столкновения и вертикальное движение
выполняет Jolt.

Каждый рабочий получает детерминированный визуальный профиль с собственными параметрами
роста, ширины плеч/таза, длины сегментов рук/ног, размера головы и стоп. При отсутствии
`npc.glb` рисуется составной процедурный скелет из 20+ инстансов: таз, сегментированный
торс, грудная пластина, рюкзак-генератор, шлем и visor, плечи, верхние/нижние части рук,
перчатки и сварочный инструмент, бёдра, голени, колени и ступни. Положение колен и стоп
связано с аналитическим 2-Bone IK, а стопы корректируются raycast-ом по террейну.
Если `npc.glb` найден, отображается нормализованный импортированный меш с pivot на подошве.

Рабочий выбирает ближайший незавершённый блок, строит и обновляет маршрут, перемещается к
нему и повышает BuildProgress. Диагностика: `[GRID] GRID_CREATED`, `PROCEDURAL_GRID_SPAWNED`,
`BLOCK_PLACED`, `BLOCK_WELDED`, `GRID_SPLIT`; `[NPC] NPC_SPAWNED`,
`TASK_COMPLETED`; glTF события `GLTF_MODEL_LOADED`, `GLTF_MODEL_REJECTED` и
`GLTF_ASSETS_NONE`.

### Управление

`V` включает/выключает строительство, `R` поворачивает призрак на 90°, ЛКМ размещает блок
или сваривает каркас, ПКМ удаляет ближайший блок, `N` создаёт WorkerDrone, `M` создаёт
QuadrupedDrone. Для humanoid `C` задаёт присед, `Z` — prone, `Q`/`E` меняют Lean,
а `Ctrl+wheel` плавно меняет Stance Height. `T` и `Shift+T` запускают sandbox hit/explosion, урон и импульс в Verlet-SDF Ragdoll. HUD и Entity Sandbox
принудительно ограничивают позицию окна значением X >= 16 px.

## Reactive terrain collision, hard-surface PBR, drones and modular ships

### Jolt terrain collision and residency

A geometry edit is committed to `TerrainStorageBlock`; the SparseBrick page patch/page table is committed before Jolt sees that source version. The Jolt cook bounds may expand to newly allocated 32 m pages, but the per-unit 8 m reseat notification uses only the exact changed density-sample bounds, not the page-allocation envelope. A 16 m chunk is meshed for Jolt as 8 × 8 × 8 cells with 9 nodes per axis at `chunkMin + (x,y,z) × 2 m`, including both boundary node planes. Adjacent chunks use identical global samples and therefore share the seam plane. This 2 m physical-collision micro-grid affects only the Jolt triangle mesh; the visible terrain and humanoid contacts continue to use the full rendered SparseBrick SDF. The fallback camera window uses `cameraRadius=1`: a 3 × 3 horizontal chunk window across all vertical terrain layers. Active Jolt dynamic bodies retain their own current and predicted local support windows (3 × 3 × 3 chunks). Living SS3D units and Verlet ragdolls do not request Jolt triangle terrain chunks; they collide directly against the rendered SDF. The 2 m micro-grid reduces the Jolt mesher's cell count by 8× versus its former 1 m lattice without changing the rendered terrain or SDF queries. The mesher reads the committed density snapshot (so Carve and Raise deltas are included) and the same Q8 trilinear field as the visible shader. `AirPageIndex`/`SolidPageIndex` remain constant-time fast paths only when no stored source block intersects the Q8 sample; a committed density override bypasses the old sentinel and is re-encoded from `TerrainDensitySnapshot` before meshing. Triangle winding is checked against the central-difference field gradient at the centroid, with solid/air fallback only for a degenerate gradient. Jolt's physical `MeshShape` contacts are one-sided; ray-query backface flags do not change rigid-body contacts. Support recovery rays and `FootholdQuery` filter hits to resident terrain/CubeGrid bodies and request backface hits for query accuracy. `F6` and the HUD checkbox draw cached resident Jolt triangle edges and the B-test cube outline. `B`, toggling `F6`, and every geometry brush stroke run a terrain-only Jolt `CastRay` (brush checks use the actual brush center, even with the wireframe overlay hidden); inspect measured `deltaY` in `PHYSICS_SDF_ALIGNMENT_CHECK`; only colliders with the exact active `sourceVersion` are considered, and `aligned05cm=true` means `abs(deltaY) < 0.05 m`.

When a rebuilt static terrain mesh has triangles, the old static Jolt body is removed and destroyed and a new static body is created from the new `MeshShape`. The updated chunk AABB is expanded by 4 m and passed to `ActivateBodiesInAABox` after the new body enters BroadPhase. An empty result removes the previous collider. Dynamic rigid bodies use `MotionQuality.LinearCast`. Before each Jolt step, active Dynamic bodies share a global synchronous coverage budget of two critical chunk builds per physics update (center and lower-Y support); the remaining chunks in current and predicted `position + velocity × 0.2 s` 3×3×3 coverage are queued for background cooking. A chunk is current-version resident when it has either a live Jolt `MeshShape` or an explicit empty evaluation (`TriangleCount == 0`, `EvaluatedSourceVersion == source.Version`); empty air/solid chunks therefore count toward coverage without inventing a BodyID. `evaluatedEmptyChunks` is reported with residency failures. Brush edits process all affected required chunks in ascending priority by distance to the nearest active humanoid, then distance to the actual brush center. Up to two nearest affected chunks (prioritized by active actor/ragdoll distance and brush center) are rebuilt synchronously in the edit frame; all remaining chunks are queued for background cooking. The worker cooks batches of up to two off-thread, and no more than two completed colliders are installed on the main thread per frame. Every cook receives an immutable `TerrainDensitySnapshot` and the exact immutable `SparseBrickPhysicsState` captured together on the main thread; a worker never re-reads the latest page table after its source snapshot has been captured. `TerrainDensitySnapshot.GetDensity` reads committed Carve/Raise overrides before falling back to the cached procedural `TerrainDensitySource`. If the pair is already out of sync, the cook is deferred, `VERSION_SYNC_DEFERRED` is emitted, and affected chunks are requeued for the next frame; a version race never throws from the mesh worker. Worker results are rejected when their source version is stale or the chunk is no longer desired. Existing colliders may remain as temporary support while a fresh version cooks, but are not reported as current-version coverage. Dynamic body spawn paths for test bodies, blueprint bodies and CubeGrids prepare their critical support before adding the body; static-to-dynamic transitions do the same. Sleeping bodies do not keep distant terrain pinned.
Useful events include `PHYSICS_BODY_TERRAIN_COVERAGE`, `PHYSICS_BODY_TERRAIN_RESIDENCY_FAILED` (including `evaluatedEmptyChunks`), `BODY_FELL_THROUGH_TERRAIN`, `PHYSICS_DIRTY_EDIT`, `PHYSICS_ON_TERRAIN_EDIT` (`scheduledChunks`, `immediateAttempts`, `maxSyncChunks=2`, and brush center), `PHYSICS_CHUNK_BATCH_STARTED`, `PHYSICS_CHUNK_BATCH_COMPLETE`, `PHYSICS_CHUNK_ACTIVATION`, `PHYSICS_CHUNK_INSTALLED`, `TERRAIN_EDIT_PENETRATION_EJECT`, `TERRAIN_COLLAPSE_RAGDOLL_TRIGGER`, and `GRID_SUPPORT_LOST`.


### Cook-Torrance entity rendering

Each imported mesh retains glTF UV0, base color factors, metallic/roughness
factors, normal scale, emissive factor and compressed BaseColor, Normal,
MetallicRoughness and Emissive images. Four fixed 2D texture arrays are decoded
to 256x256 RGBA layers and uploaded once during entity-renderer initialization;
they are not rebuilt or re-uploaded per frame. The entity GPU vertex stride is
96 bytes (six vec4 lanes), and the descriptor set contains two geometry/
instance storage buffers plus four combined image samplers. The entity shader
uses GGX Cook-Torrance, Schlick Fresnel, the active environment Sun direction
and direct intensity, matching terrain sun chromaticity and sky/ground
hemisphere ambient. Procedural modules also get restrained triplanar micrograin,
panel seams and edge wear driven by `fwidth`.

The model catalog scans both `.glb` and `.gltf` recursively. The optional
asset downloader keeps the pinned Kenney CC0 models and also attempts the
CesiumDrone sample and Khronos SciFiHelmet glTF package. SciFiHelmet is a glTF
scene with adjacent BIN and texture files, not a standalone GLB. Its folder is
kept intact so SharpGLTF resolves the referenced images. External sample
downloads are optional and use MSBuild `ContinueOnError="WarnAndContinue"`;
they cannot block the main build. Khronos GearboxAssy is not downloaded because
it was removed from the sample set due licensing status. Kenney
`machine_generator.glb` remains the fallback reactor/engine module.

### WorkerDrone and QuadrupedDrone

`DroneSystem` replaces the humanoid worker renderer while retaining the
working Jolt `CharacterVirtual` controller and RoyT.AStar task navigation. Each awake virtual drone pins a 16 m collider neighborhood around its current or requested task position.
Press `N` to spawn a WorkerDrone; press `M` for a QuadrupedDrone. The VTOL
drone uses CesiumDrone.glb when available, with a procedural fallback body,
four separately-instanced vectoring nozzle pods, a rotating sensor head and a
multi-joint welding arm. The four nozzles tilt from measured acceleration and
the visible chassis uses a critically damped hover spring (visual PD only; the current CharacterVirtual actor is not a thrust-driven rigid body). The quadruped has a
cargo/turret chassis and four analytic two-bone leg chains whose feet query the
terrain surface.

Press `T` while targeting a nearby drone to detach the nearest rotor/leg,
sensor or manipulator/cargo module. `Shift+T` applies an area detach. Detached
modules disappear from the instance graph and leave an emissive spark stub;
the body leans and the VTOL hover height drops when drive modules are lost.
The Jolt CharacterVirtual body remains the authoritative locomotion/collision
controller, so this damage graph currently models visual module detachment and
attitude loss rather than removing separate rigid-body parts.

### Hollow room-and-bulkhead ships

Procedural ship grids use a 2 m logical cell size but allow per-block physical
half-extents. The interior is not a solid-filled volume: deck, ceiling and
pressure walls use 0.25 m plates (`0.125 m` half-thickness) as individual
MutableCompoundShape children. The room graph is a linear chain of bridge,
cargo hold, engineering and aft hangar compartments, separated by bulkheads
with centered 2 m x 2 m passages. The bridge has glazing and consoles, cargo
has racks, engineering has a reactor-core module and the aft hangar remains
open through a 2 m x 2 m throat. Exterior wedge armor and aft thrusters sit
outside the walkable room volume. Rendering scales each module from its
per-block extents; Jolt builds each child collider from the same extents.


## SS3D-inspired humanoid units: body parts, clothing and hands

The character runtime now separates body state, equipment and pose in the same
way SS3D separates its body-state bridge, hands/inventory and animation
orchestrator. The implementation is adapted to the engine's shared glTF rig,
Arch-owned unit records, Jolt CharacterVirtual locomotion and Vulkan SSBO
skinning; it does not import Unity components or FishNet.

### BodyParts and visibility

HumanoidRigAsset.BuildGeometry classifies every triangle from its weighted
joint influences and packs the immutable index buffer into eight contiguous
ranges: Head, Torso, LeftArm, RightArm, LeftHand, RightHand, LeftLeg and
RightLeg (feet and toes belong to their respective legs). Triangles are
duplicated into per-triangle vertices during asset loading, not during
simulation, so the three corners share one unambiguous part id.
BodyPartRanges records the first index and index count for each part.

Each spawned unit owns eight HumanoidBodyPartState records (Hp, MaxHp,
DamageType, Attached/Severed/Prosthetic) and derives a VisibleBodyPartsMask.
The part id and geometry-layer id use the eight bytes that were padding inside
the UV vec4; HumanoidSkinVertex remains 112 bytes, and the seven std430 lanes
remain at offsets 0, 16, 32, 48, 64, 80 and 96. The GPU instance SSBO is 112 bytes (mat4 model, vec4 tint, uvec4 metadata
and uvec4 body masks); its descriptor bindings are unchanged. It carries the
visible mask, garment coverage mask and cloth-layer flags. The vertex/fragment
stages discard detached parts per unit, without rebuilding or re-uploading the
rig mesh.

### ClothLayers

WardrobeSystem describes six equipment layers: Underwear, Jumpsuit,
ArmorVest, HeadgearMask, GlovesBoots and BackpackBelt. The presets Civilian,
Worker, Security and EvaSuit compose those slots, lower-layer suppression
flags, and the body-part coverage mask. The renderer draws the source-body
range and garment-shell range for all units in the same batch: uncovered
parts show the source surface, covered parts show the outer PBR shell. The
same vertex data and cached GPU geometry serve all presets.

ArmorRating is the sum of active layer ratings. IsAirtight becomes true only
for the EVA preset when both the pressure suit and sealed headgear layers are
present. Current presets are presentation/data profiles; individual
equipment item meshes and per-item inventory persistence remain separate work.

### Hands, sockets and reach

HumanoidHands keeps LeftItem, RightItem and ActiveHand independently from the
skeleton. The evaluator exposes final world matrices LeftHandSocketWorld and
RightHandSocketWorld after pose and IK. A held Rifle solves the opposite arm
to a foregrip target (two-bone shoulder/elbow/wrist IK); a Welder uses the
active hand. Interaction reach is a separate 2.2 m intent from LookAt, so
looking at a distant target does not pull both arms out of the idle pose. The
target is transformed into rig/model space before solving, and world hand
sockets are transformed back only after the local pose is complete.

### Coordinate-space invariant

The SS3D skeleton is driven by procedural bind-pose transforms and a distance-driven sagittal gait. Foot support probes remain available for terrain
support, speed braking and F7 diagnostics, but their synthetic step targets
do not write the rendered leg pose. The final instance transform alone places
the skinned rig in world space. The visor emissive contribution is multiplied
by a per-triangle visor mask at every stage, so unmasked body/clothing
fragments cannot glow cyan.

## Verlet + SparseBrick SDF humanoid ragdoll, severing, Zero-G and drag

Living SS3D units still use the direct-SDF kinematic controller and do not create
Jolt CharacterVirtual bodies. On Y, T, Shift+T, a critical injury or a
confirmed terrain collapse, HumanoidUnitSystem snapshots the current rendered
SS3D bone positions and initializes a VerletSdfRagdollSolver. The solver
follows the classic Verlet Particle + Distance Constraints approach associated
with Thomas Jakobsen's Hitman: Codename 47, with the continuous SparseBrick
signed-distance field as its terrain collision authority. No Jolt ragdoll
bodies, capsule shapes, hinge constraints or native ragdoll resources are
created.

The particle graph has 15 world-space points, with no rotational inertia:
0 Hips, 1 Chest, 2 Head; 3/4/5 LeftArm/LeftForeArm/LeftHand;
6/7/8 RightArm/RightForeArm/RightHand; 9/10/11 LeftUpLeg/LeftLeg/LeftFoot;
12/13/14 RightUpLeg/RightLeg/RightFoot. Each VerletNode stores Position,
PrevPosition, Radius and PinWeight. Particle radii follow the visible body
envelope: Hips/Chest 0.16 m, Head/UpperArms/Thighs 0.10 m, Forearms/Knees
0.075 m and Hands/Feet 0.05 m. The solver captures initial positions from the
current SS3D pose; every DistanceConstraint.RestLength is measured from the
corresponding pair of BindPose world points, so the relaxed body starts from
imported proportions rather than arbitrary target lengths.
Twenty-three structural and cross-body distance constraints preserve the torso,
arms and legs. Chest-to-shoulder links and the direct Hips-to-Head spine brace
use 0.65 stiffness, avoiding a rigid frame that fights terrain contact. Four
torso-bracing diagonals connect Chest to both upper legs and Hips to both upper
arms at 0.85 stiffness. No pole constraints inject additional joint impulses.
A one-sided bend limit softly projects knees behind their hip-foot axes and
elbows behind their shoulder-hand axes with 0.25 correction per pass; each
projection moves Position and PrevPosition together so it does not inject
artificial Verlet velocity. Natural knee and foot flexion is not restricted by
an artificial minimum distance to Chest or Head.

Each frame integrates (Position - PrevPosition) * 0.985 plus gravity times
dt squared with a bounded integration step of 0.001-0.02 s, then runs six
relaxation iterations. Every pass solves distance constraints, applies the
current particle-grab target, then resolves anatomical limits. SDF plus
CubeGrid collision is the final positional operation, so world surfaces always
outrank internal braces. A penetrating SDF
particle is pushed out along the sampled gradient by Radius - sdf; CubeGrid
blocks are tested as oriented occupied cells in grid-local space and expel an
enclosed particle through its nearest face. Ground and block contact both
apply Position-Based Damping: PrevPosition is lerped 45% toward Position,
reducing both normal and tangential velocity instead of allowing contact
corrections to accumulate as bounce. After the six passes, a 0.0025 m velocity
deadzone snaps PrevPosition to Position for nearly stationary particles. No
humanoid ragdoll collision body is added to Jolt.

The ordinary sleep rule remains 0.0015 m maximum particle displacement for
0.5 s. In addition, after 3.0 s in ragdoll state, a Hips displacement below
0.05 m across a 0.5 s sampling window forces the whole graph to sleep:
every PrevPosition is snapped to Position, clearing residual limb oscillation.
A geometry edit near the ragdoll consumes the new terrain source version and
wakes it immediately; the next solve therefore uses the newly committed SDF,
not a stale terrain contact. Zero-G sets solver gravity to zero and wakes the
particle graph.

HumanoidPoseEvaluator.ApplyVerletRagdollPose maps each parent-child particle
direction to the corresponding SS3D bone from its BindPose direction. It first
aligns the segment axis, then removes twist ambiguity by matching a projected
BindPose forward/up/right reference to the live torso forward/up/right frame.
The torso frame comes directly from current particle hips/chest, shoulder and
hip spans; its Forward is Cross(Up, Right), without a sign flip against the
spawn pose. Only the Hips node translation follows particle 0 (converted into
its parent-local space). Every child bone retains its imported BindPose
LocalTranslation, so spine, chest, head and limb bone lengths cannot stretch
during pose reconstruction. Shoulder, hand, foot, toe and finger rotations
remain at BindPose. The existing skinning palette, immutable mesh buffers and
wardrobe geometry remain unchanged.

The eight BodyPart records retain Hp/MaxHp, DamageType and
Attached/Severed/Prosthetic state. A severe impact still updates the visible
body-part mask and unconscious/prone state; it does not create detached Jolt
capsules or rigid-body limb fragments. T and Shift+T apply their impulse to
the Verlet graph when the target is already ragdolled. Diagnostics retain
BODY_PART_SEVERED and RAGDOLL_STATE and identify the VerletSDF solver.

Y toggles between the Verlet graph and the live direct-SDF controller.
Recovery samples the current particle hips position, resolves the upright
capsule against FootholdQuery and reinitializes procedural gait; there is no
motorized recovery phase.

### Zero-G, magnetic boots and EVA

Zero-G disables gravity in the direct-SDF kinematic update and supplies zero
gravity to the Verlet ragdoll integrator. The EVA impulse controls modify a
damped six-axis velocity state (translation and angular pitch/yaw/roll).
Magnetic boots scan the six cardinal support directions for resident CubeGrid
physics bodies. When a grid surface is found, the live unit up vector is
aligned to its support normal, movement and foot-step targets are projected
into that surface plane, and the skinned rig root is rotated to match it.
Grid contact uses short non-terrain Jolt sphere casts; ordinary ground support
and ragdoll collision remain on the direct SparseBrick SDF. When no grid is
attached, the unit is in free EVA flight and thruster impulses remain
available even when the MagBoots toggle is on.

A short cool-blue tint pulse is sent through the skinned unit while thrust is
active. Dedicated per-nozzle particle meshes and persistent EVA fuel/oxygen
simulation remain separate visual/gameplay extensions.

### Grab / Drag

F keeps the existing Jolt grab/drag path for ordinary dynamic world bodies.
When the target is a ragdolled humanoid, it instead finds the nearest
grabbable Verlet node (Chest, LeftHand or RightHand) within 2.2 m and gives
that particle a temporary PinWeight. Each ragdoll update moves the pinned
particle toward the pulling unit's active hand socket; pressing F again clears
the pin and allows the node to move freely. No Jolt anchor body or
DistanceConstraint is created for a Verlet-particle drag. If no ragdoll
particle is in reach, F still falls back to the ordinary dynamic-body grab.

### Controls and state transitions

| Control | Action |
| --- | --- |
| Y | Enter/leave Verlet-SDF ragdoll. |
| F | Drag a nearby ragdoll Chest/Hand particle to the pulling unit's hand; otherwise grab/release a dynamic Jolt object. |
| T | Point hit; applies unit damage and an impulse to an active Verlet ragdoll. |
| Shift+T | Explosion; applies damage and a larger impulse to an active Verlet ragdoll. |
| Entity Sandbox buttons | Ragdoll toggle, sever nearest body part, grab/release and six-axis EVA thrust. |

## Humanoid metric rig and Entity Sandbox

The humanoid import path normalizes the skinned bind-pose bounds to **1.80 m** before the wardrobe shell is generated. Vertex positions, skeleton-node translations, inverse-bind translations, the inverse root translation, and translation animation samples use the same normalization factor. The source rig is vertically rebased so the bind-pose sole plane is Y=0; runtime humanoid instances therefore use `ModelScale = 1.0`.

At startup, the event log emits `[UNIT] RIG_STANDARDIZED` with the resulting height, minimum/maximum Y, and maximum wardrobe shell offset. The wardrobe shell remains a triangle-only copy of the source skinned surface: jumpsuit uses 0.012 m, armor vest 0.025 m, helmet 0.022 m, and gloves/boots/backpack 0.020 m. Because vest and backpack share one immutable torso shell today, the torso uses the larger 0.025 m clearance. No sphere or other primitive geometry is generated for clothing.

Metallic skinned surfaces use a procedural reflection direction (`reflect(-V, N)`) against a ground/sky hemisphere, with a roughness-controlled sun lobe. This gives metal a readable environment response without a reflection cubemap.

The `Entity Sandbox` UI is grouped into `Humanoid (SS3D)`, `Humanoid Physics & Ragdoll`, and `Terrain & CubeGrid`. The U spawn hotkey is rising-edge gated: a held key or GLFW repeat events cannot enqueue additional humanoid spawns; releasing and pressing U again allows one new spawn.


## Humanoid foothold query and F7 debug view

`FootholdQuery.BeginFrame` captures one immutable `TerrainDensitySnapshot`
and the matching SparseBrick page table for all live units in that frame. For
world-up support it searches only the local vertical interval around the foot,
finds the exact zero crossing of the 4 m trilinear field, and computes the
normal with the same 0.75-voxel central-difference gradient as
`TerrainVolumeSparseBrick.frag`. The field values are the same Q8 samples used
by the GPU raymarch, so a living foot does not switch between an SDF surface
and a separate Jolt triangle approximation.

Jolt `SphereShape` casts remain only for physical support and horizontal
movement clipping against CubeGrid and other non-terrain bodies. The persistent
`ManagedBodyFilter` excludes every resident terrain `MeshShape` before narrow
phase. If no physical bodies are present, a foot query does no Jolt cast at all. Living units do not call `EnsureTerrainCollidersAt` and do
not pin the 16 m terrain chunk window as they walk.

`SporeGaitSolver` consumes the unit's single distance-driven gait phase.
Each foot follows a forward/up sinusoid with fixed lateral separation. The
world-space step is 0.78 m long with a 0.18 m lift; the swing target receives
additional knee flex. A valid SDF contact is preserved at its exact position;
if it lies outside the thigh's reachable radius it is rejected rather than
clamped off the zero surface. The live capsule is corrected against the same
continuous SDF and inward normal velocity is removed at the support plane.
Terrain edit notifications are source-versioned per unit, so a given edit is
consumed once. A missed local foot probe never scales down unit movement;
the continuous SDF remains the terrain support authority on slopes. F7 shows support rings,
surface normals, and the trajectory arc from the planted foot to its next
target.


## SS3D human_base.glb procedural pose

`Assets/Models/human_base.glb` is read-only and remains the only visual mesh
and skeleton. Runtime imports only `Body - Human Complete`, keeping the
original 49-joint `Skin.Joints` ordering.

Every pose starts from the imported BindPose. Both upper arms are rotated
from their upper-arm-to-forearm bind vectors to a 72-degree-down orientation
with a small forward bias. The forearms receive a 16-degree forward bend.
Arms swing in opposition to the legs, with amplitude scaled by actual
horizontal direct-SDF movement.

The gait phase advances only by `planarCapsuleDisplacement / 0.78 m`.
Below 0.08 m/s it exponentially settles to the neutral stance, so a unit
cannot run in place when blocked. Chest and head retain subtle idle breathing.

Legs use an analytic two-bone solution constrained to each leg's sagittal
Forward-Up plane. The knee bends only forward inside that plane; no lateral
pole or FABRIK iteration is used. The ankle receives the surface normal tilt
while preserving its imported bind-pose twist.

## Wardrobe PBR and EVA composite reflection

All WardrobeSystem presets and shell layers remain active: Civilian, Worker,
Security and EVA Suit keep their original body coverage, offsets and visor
emission mask. Metallic helmet, torso composite plates, gloves and boot
details use stronger metallic channels; cloth sleeves and trousers remain
rough. `SkinnedEntity.frag` blends a brighter sky/ground hemisphere along
`reflect(-V, N)`, adding readable reflection and specular highlights to dark
equipment without discarding clothing geometry or visor glow.

## Verlet SDF Ragdoll implementation invariants

VerletSdfRagdollSolver is the only humanoid ragdoll simulation. Its particle
array contains exactly the 15 named joints from the chapter above. Current
SS3D world bone positions seed Position; PrevPosition encodes incoming unit
velocity and impact impulse over the last frame interval. Distance constraint
rest lengths are measured only from the imported BindPose points. There is
no angular velocity state, Jolt Ragdoll, SkeletonPose, capsule projection,
joint motor, or ragdoll terrain chunk pin.

The rendered-SDF query shares TerrainSparseBrickMesher.SampleSparseDistance
and SampleSparseNormal Q8 routines when a page table is resident. Before
SparseBrick page residency, it samples the authoritative density snapshot
after the same Q8 distance encoding. Particle contact uses the outward
signed-distance gradient and particle radius. Both SDF and CubeGrid contacts
apply a 0.45 Position-Based damping blend to PrevPosition after depenetration.
CubeGrid collision is a direct oriented-block test against each grid's local
block centers and half-extents; the particle is expelled through its nearest
box face. In every pass, after the 15 node contacts, five additional SDF probes
cover the Hips-Chest torso segment (0.155 m), both upper legs (0.095 m) and
both upper arms (0.085 m). A penetrating midpoint moves both endpoints by the
same gradient correction, preserving segment length exactly; both endpoint
velocities receive contact damping. Each frame has six deterministic passes
ordered as distance constraints, grab target, anatomical limits, and finally
world contacts.

The solver uses 23 distance constraints (including the 0.65-stiffness
Hips-to-Head spine brace, two 0.65-stiffness Chest-to-Arm braces and four
0.85-stiffness torso braces), per-iteration knee/elbow half-space limits with
0.25 positional stiffness, and no pole or hip-flex minimum-distance impulses.
Contact is always the final operation in each of the six passes; the 0.0025 m
velocity deadzone removes micro-motion. Verlet integration clamps dt to
0.001-0.02 s to bound gravity's quadratic contribution. Particle collision
radii use the same 0.16/0.10/0.075/0.05 m anatomical envelope documented above. Besides ordinary low-motion sleep, the solver forcibly sleeps
after 3.0 s once Hips has moved less than 0.05 m in a 0.5 s window, snapping all
PrevPosition values to Position. TryConsumeTerrainEditNear checks the terrain
source version and wakes the solver if a brush edit overlaps the ragdoll
neighborhood.
The solver is fully managed and owns no Jolt body/constraint handles; disposal
clears its particle and constraint arrays.

HumanoidPoseEvaluator builds the SS3D pose from 10 parent-child directions
in the 15-node graph. It aligns each BindPose bone direction to its current
Verlet direction, applies a twist correction against the live torso forward/up
reference frame, and switches the roll reference to the limb bend-plane normal
when the normalized upper/lower direction cross product squared exceeds 0.06
(about a 15-degree bend). Both thigh/lower-leg and upper-arm/forearm bones
therefore share their joint's bend plane instead of depending on a near-singular
torso-forward projection. It then converts the result to parent-local rotation
and writes the existing GPU skinning palette. The torso basis is derived only from the live
particle positions: hips-to-chest Up and the combined left/right shoulder and
hip spans for Right, then Cross(Up, Right) for Forward. It is not sign-aligned
to BindPose or spawn forward, so a ragdoll may lie facing either direction.
The solver uses the same live torso frame for knee/elbow half-space limits and
does not run pole constraints or impose a minimum knee/foot distance from the
torso. Hand/foot/toe rotations remain at BindPose and inherit parent limb
rotation.

### Right-click humanoid movement### Right-click humanoid movement

With Build Mode off and no active terrain paint, right-clicking a valid SDF
surface sends the nearest upright humanoid to that point. A preallocated A* support grid uses FootholdQuery contacts, slope limits, and maximum step height
to avoid unsupported cells and crater holes. The route retains its original
requested target separately from its current reachable endpoint and keeps the
full waypoint chain so it does not cut across untested crater corners. The route validates its next
waypoints against live Jolt/SDF support; when a terrain edit removes a
foothold, the path is rebuilt from the unit's current position. F7 displays
contact rings, surface normals, and the 0.78 m step trajectory with 0.18 m lift.
