# RimClone-Engine — AI handoff

**Актуально на:** 2026-12-27  
**Репозиторий:** `Huh-HAH-heh/RimClone-Engine`  
**Рабочая ветка текущей диагностики рендеринга:** `sandbox/main-clone`  
**GPU-driven migration branch:** `feature/gpu-driven-terrain` (отдельная ветка, не переключать автоматически).  
**Правило Git:** продолжать в выбранной ветке; не создавать и не переключать ветки без прямой просьбы.

## Отключение mesh LOD в sandbox/main-clone — 2026-12-27

- Для стандартного SparseBrick mesh LOD и Transvoxel полностью выключены. `TerrainWorldScene` больше не создаёт `TerrainLodBuildCoordinator`, selector worker или Transvoxel mesh worker pool; диагностическая строка запуска: `MESH_LOD_DISABLED backend=SparseBrick workerThreads=0`.
- `UpdateCameraLod` оставлен только как запрещённый legacy entry point и немедленно прекращает выполнение. SparseBrick brush edits идут через `ProcessSparseEdits(updateMeshLod: false)`.
- Старые Transvoxel/mesh-LOD типы пока остаются в сборке как неиспользуемый legacy-код; в SparseBrick runtime они не создают worker pool и не могут опубликовать или отрисовать меши.
- Панель производительности больше не отображает устаревшие LOD-узлы/очереди; вместо них показывает, что mesh LOD / Transvoxel / mesh workers отключены.
- Сохранены фиксированный источник SDF с шагом 1 м и 8³ SparseBrick pages. Это sparse residency/page-table адресация исходных проб, а не смена уровня геометрической детализации; raymarch остаётся единственным источником поверхности.
- Ветка: `sandbox/main-clone`. Проверка Release build здесь не выполнялась: в рабочем окружении отсутствует .NET SDK.

## Текущий разбор рендеринга — 2026-12-27

- В `sandbox/main-clone` обычный startup вызывает `TerrainWorldScene.BuildInitial()`, который возвращает пустой массив, затем освобождает legacy mesh residency.
- Стандартный `volumeBenchMode` — `SparseBrick`. `VulkanTerrainRenderer.RenderFrame` разделяет `MainMesh` и volume backend взаимоисключающими ветками. Volume backend запрещает кадр, если остались legacy GPU chunks / retired chunks / active draw list.
- SparseBrick создаёт одно полноэкранное `Draw(3)`; поверхность не является triangle mesh и не использует активный LOD draw-list. В текущем `Program.cs` отсутствуют вызовы `UpdateCameraLod()` и `SetTerrainDrawList()`.
- В `TerrainVolumeRaymarch.frag` MaterialId 0 отображается серым цветом. Отсутствующая SparseBrick page возвращает положительную плотность (air). Поэтому серый цвет может быть связан с material attributes, а полосы/пустоты требуют проверки SDF page coverage и raymarch/gradient sampling; LOD overlap пока не подтверждён.
- Добавлена диагностика `VOLUME_SNAPSHOT_INTEGRITY`: неверные page-table mappings, mixed-sign pages без соседних страниц, число solid samples и доля solid samples с MaterialId 0.
- Добавлена диагностика `TERRAIN_FRAME_ROUTE`: фактический backend, число fullscreen volume draws, legacy indexed chunk/index draws, triangles, marker draws и wireframe passes.
- Коммиты диагностики: `a8efbdab` и `4e2bd114` в `sandbox/main-clone`.
- Build и запуск на реальном Vulkan-устройстве не выполнены; диагностические результаты ещё нужно получить из пользовательского запуска.

## Последний разбор пустых участков — 2026-12-20

- Новый архив: [20261220-163949-462-6260.zip](https://github.com/Huh-HAH-heh/logs/blob/main/20261220-163949-462-6260.zip). Длительность 233,6 с, 20 893 кадра, 89,8 FPS.
- В этом прогоне LOD worker count был 1; очередь запросов держалась на 96, in-flight — 97, а missing packets имели медиану 47 439. Это не проблема скорости VMA upload: медиана indexed-upload была около 0,05–0,08 мс.
- Schema 21 миграция включала диагностический профиль (1 worker, 8 nodes/frame, 1 ms capture budget). Schema 22 возвращает рабочий профиль: 2–6 workers по числу процессоров, 32 nodes/frame, 2,5 ms capture budget. Существующие установки schema 21 автоматически переходят на этот профиль.
- Вероятный источник пустых квадратов: выбор LOD разрешал heuristic empty-collapse по ограниченной решётке 3×3×3. Узкая поверхность могла проходить между пробами и попадать в закэшированный surface-free узел. Кисть инвалидировала эти сведения, после чего узел перестраивался и поверхность появлялась.
- `TerrainSourceHierarchy` теперь добавляет промежуточные X/Z-пробы на уровнях 32–128 м и явно возвращает, была ли пустота доказана аналитической границей или только выборкой. `TerrainLodSelector` трактует sample-based empty как дальний shortcut: перед тем как такой узел станет крупным на экране, он заново раскрывается и проверяется более мелкими детьми.
- В terrain tests добавлен синтетический узкий овраг, который прежняя 3×3×3 решётка пропускала; вызовы тестов синхронизированы с новым API классификатора.
- Vulkan теперь выбирает лучший совместимый физический адаптер по типу GPU и наличию `VK_EXT_mesh_shader` (с проверкой `meshShader` feature) / `VK_KHR_draw_indirect_count`. Это только выбор и телеметрия возможностей: эти расширения пока не включают реальный mesh/indirect pipeline.
- CPU по-прежнему выполняет SDF sampling, Transvoxel extraction и подготовку мешей. Реальное GPU meshing, GPU culling/indirect и Mesh Shader pipeline остаются следующими отдельными этапами. Нельзя говорить, что эти задачи уже перенесены на GPU.
- Build, terrain tests и проверка на реальном Vulkan-устройстве в этом окружении не запускались.

## Цель проекта

Высокопроизводительный 3D terrain/world renderer на C#/.NET 10 и Brutal Vulkan. Источник террейна должен оставаться точным; оптимизировать нужно хранение и производные меши, а не скрывать детали упрощением рендера.

## Текущая архитектура

- **Источник:** `TerrainWorldData`, sparse SDF с базовым шагом 1 м; редактируемые блоки 16³. Изменения блоков copy-on-write.
- **LOD:** полный octree мира, узел 32 source cells, уровни 1/2/4/8 м. Выбор по screen-space error, hysteresis, балансировка 2:1 и Transvoxel-переходы.
- **Выбор LOD:** отдельный постоянный background worker; bounded Channel на один запрос с политикой latest-request-wins. Воркер читает immutable snapshot источника.
- **Построение мешей:** отдельный bounded worker pool. Снимки узлов захватываются на потоке-владельце мира; meshing выполняется в фоне.
- **Vulkan:** отдельные VMA vertex/index buffers на LOD-узел; неизменившаяся геометрия не загружается повторно. До двух готовых LOD-пакетов передаются Vulkan за кадр. Старые буферы освобождаются после frame fence, ограниченными порциями.
- **Meshlets:** `TerrainGpuMeshAdapter.Build` после Vertex Fetch вызывает BRUTAL `BuildMeshletsFlex` отдельно для каждой пары `MaterialId + Flags`, с лимитами 64 вершины / 124 треугольника (минимум 32). Каждый кластер проходит `OptimizeMeshlet`, затем `ComputeMeshletBounds` сохраняет sphere и normal cone. Worker передаёт bounds через upload в `GpuChunk.Meshlets`. Temporary brush preview пропускает meshlet build.
- **Камера:** движение не должно запускать полный обход octree в render loop.

## Последнее улучшение: динамическая деформация и CPU/GPU граница

- Камерный LOD worker после meshing также выполняет `TerrainGpuMeshAdapter.Build`: Vertex Cache → Overdraw → Vertex Fetch. Подготовленные CPU vertex/index arrays передаются вместе с `TerrainLodMeshPacket` и прикрепляются к `TerrainSurfacePacket`.
- `VulkanTerrainRenderer.UploadTerrainVisual` использует готовый `PreparedGpuMesh`; нормальная LOD-публикация больше не запускает meshoptimizer в основном потоке.
- Background single-flight preview строится от immutable BasePacket и snapshot списка кистей. На текущем этапе он оставлен только для topology-neutral Paint; геометрические кисти не смещают отдельные packet vertices до согласованного SDF remesh.
- Preview-результат принимается только если renderer key по-прежнему ссылается на тот же BasePacket, ожидаемый VisualPacket hash не изменился, а ревизии кисти, draw-list и resident-мешей совпадают. Устаревшие пачки отбрасываются целиком, а не публикуются поверх новой геометрии. При замене SDF-пакета с тем же draw-list ключом поколение resident-мешей тоже меняется, а новая preview-подготовка планируется после пакетной загрузки.
- После frame fence renderer публикует не более 8 paint-preview replacements за кадр. Paint-preview пропускает meshlet/overdraw preparation; подтверждённая SDF-геометрия проходит полный pipeline.
- При изменении списка FastLodEdits preview пересчитывается только для активного draw-list. Неактивные кэшированные узлы должны обновиться через SDF-инвалидацию до следующей публикации.

**Ограничение:** geometry preview для Raise/Lower/Carve/Fill/Flatten/Smooth отключён: packet-local adjacency и нормали различаются по сторонам границы. Изменение поверхности становится видимым после согласованного SDF remesh. Paint-preview остаётся включён.
 
## Последнее исправление: редактирование террейна

**Симптом из логов:** Brush менял источник (версии 124→127, около 0,4 мс на stroke), но после изменения не было новых `UPLOAD_INDEXED` и `LOD_COVERAGE_SWAP`.

**Причина в координаторе:** после локальной инвалидации курсор сбрасывался к началу большого списка команд (в логах около 80 тыс. узлов). Неизменившиеся команды обрабатывались как «пропуски» порциями по 16 за кадр. В результате локальная правка могла ждать прохода по всему миру.

**Что изменено:**
- Selector формирует на background worker `NodeLookup`: `TerrainLodNodeKey → TerrainLodDrawCommand`.
- `InvalidateBounds` запрашивает узлы, пересекающие AABB кисти с mesher halo, вместо обхода всего кэша.
- Затронутые узлы ставятся в приоритетную очередь. Их снимки используют текущую версию источника; устаревшие in-flight результаты отбрасываются.
- Незатронутые packet metadata и GPU buffers сохраняются.
- `_missingSet` учитывает действительно отсутствующие меши; локальное обновление не сбрасывает весь счётчик на число всех узлов.
- Ревизия топологии отделена от `PacketGeneration`: даже если после изменения SDF набор LOD-узлов не поменялся, сцена всё равно делает coverage swap и заменяет изменившиеся меши.
- Несколько последовательных stroke объединяются в один pending dirty AABB.
- Если редактирование началось до завершения первичного построения покрытия, сохраняется полный build path, а не частичный.

**Ожидаемые диагностические события:** `LOD_EDIT_INVALIDATE` → `UPLOAD_INDEXED` для локальных узлов → `LOD_COVERAGE_SWAP` с `packetGeneration`. `LOD_MAIN_UPDATE` теперь также сообщает `pending` и `inflight`. При ошибке meshing искать `LOD_BUILD_ERROR`.

## Важные ограничения

- Сам выбор LOD остаётся полным обходом мира, но выполняется на отдельном worker. После правки он обновляет локальные feature constraints и может заменить topology.
- CPU snapshot capture и Vulkan allocation/upload всё ещё имеют работу на render thread; они ограничены бюджетами/порциями, но требуют измерения на целевом ПК.
- Meshlet generation и bounds выполняются на CPU workers, но активный Vulkan draw path пока рендерит исходные indexed draw ranges. Meshlet-local vertex/triangle payload пока не сохраняется в GPU; per-meshlet culling, indirect cluster submission и Mesh Shader pipeline ещё не подключены.
- Глобального GPU arena и indirect/multi-draw пока нет.
- Оценка interpolation error через 27 probes — практическая оценка, не доказанная верхняя граница.
- Проверены не все ориентации Transvoxel seam и не все комбинации переходов.

## Проверка после получения изменений

Из каталога решения:

```bash
dotnet build RimClone.Engine/RimClone.Engine.csproj -c Release
dotnet run --project RimClone.Engine.Terrain.Tests/RimClone.Engine.Terrain.Tests.csproj -c Release
```

Затем в игре включить редактор, изменить поверхность кистью и проверить:
1. Версия источника растёт.
2. Появляется `LOD_EDIT_INVALIDATE` с небольшим `queued` для локальной правки.
3. Появляются `UPLOAD_INDEXED` для затронутых узлов.
4. Появляется `LOD_COVERAGE_SWAP` с новым `packetGeneration`.
5. Геометрия вне области правки не перезагружается.

При регрессии нужны строки от `LOD_EDIT_INVALIDATE` до `LOD_COVERAGE_SWAP`, включая `LOD_BUILD_ERROR`, а также FPS и `LOD_UPLOAD_BATCH`.


## Последнее исправление публикации LOD — 2026-12-20

- Скриншот с красно-голубой сеткой соответствует двум проходам triangle-wireframe: красный pipeline рисует скрытые рёбра без depth test, голубой — видимые с depth test. Это не само по себе доказательство двух одновременно активных LOD.
- Найдена отдельная проблема stale coverage: при построении root-групп учитывались только roots из новой выборки. Если root исчезал из новой выборки как surface-free, старый активный меш этого root не попадал в удаление. Теперь root-группы строятся по объединению новых target roots и roots старого active draw list; для retired-only roots создаются пустые target buckets, которые удаляют старую геометрию атомарно с соседями. Добавлено событие `LOD_RETIRED_ONLY_ROOTS`.
- Повышен лимит публикации готовых LOD-пакетов с 8 до 24 за кадр. Это снимает дополнительный искусственный потолок, не меняя SDF, геометрию и LOD-качество. В следующем прогоне нужно сравнить main update p95, число uploads/frame, missing packets, heap и frame stalls.
- Triangle-wireframe дорог сам по себе: каждый треугольник преобразуется в три линии, а затем рендерер проводит полный hidden pass и visible pass. При измерении генерации террейна следует отдельно сравнить обычный режим и wireframe, потому что debug overlay увеличивает работу CPU/GPU.

## Статус проверки

Из этого окружения нет .NET SDK, поэтому Release build и terrain tests не запускались. Для последней серии правок нет подтверждённого CI результата. Код опубликован в рабочей ветке, но компиляцию и поведение необходимо подтвердить локально.

## Рабочие соглашения

- Не менять ветку и не создавать новую ветку без просьбы.
- Не использовать `Thread.Sleep`, `Task.Delay` или тяжёлые блокировки для кадровой синхронизации.
- Не делать повторный GPU upload, если геометрия физически не изменилась.
- Сначала искать причину по исходникам и диагностике; не маскировать баг глобальным пересозданием мира.
- После крупного изменения обновлять этот файл, сохраняя его кратким. Подробная архитектура остаётся в профильных документах, например `docs/terrain-camera-lod.md`.


## BRUTAL meshlet preparation — current milestone

- Existing BRUTAL MeshOptimizer package 2026.10.2 is used; no new runtime dependency.
- Meshlet generation runs after Vertex Cache / optional Overdraw / Vertex Fetch in the existing bounded worker path.
- Each material/flag range is built independently with 64 max vertices, 32 min triangles and 124 max triangles.
- Resident GpuChunk retains compact sphere and normal-cone bounds only. Scratch vertex-reference and local-triangle buffers are pooled and returned.
- Transient paint preview skips meshlet generation; committed SDF geometry receives fresh meshlets.
- Current renderer still uses indexed draw ranges. GPU storage buffers, VK_EXT_mesh_shader capability/pipeline, indexed-indirect cluster fallback, per-meshlet culling and hierarchical cluster LOD are not yet implemented. Do not describe this stage as Nanite or claim it reduces triangle count.

## GPU-driven terrain migration — planning branch

- Active implementation branch: `feature/gpu-driven-terrain`, created from `main` at merge commit `97710ea`.
- Implementation plan: `docs/gpu-driven-terrain-plan.md`.
- The plan starts with profiling/frame synchronization, then GPU indirect submission and culling, meshlet payload, GPU SDF meshing, GPU LOD, and optional Mesh Shaders.
- Keep `TerrainWorldData` authoritative on CPU; GPU keeps a persistent render-side copy and receives only deltas.
- CPU indexed rendering remains the fallback until each GPU path is validated.
- No GPU stage is considered complete without CPU parity/regression tests, device validation and measured transfer/synchronization results.

## Terrain log analysis and seam correction — 2026-12-20

- Correct log archive: `Huh-HAH-heh/logs/20261220-145638-637-14024.zip`; analysis: `docs/performance-analysis-2026-12-20.md`.
- The run had 21,239 frames / 260.5 s / 81.8 average FPS; queue saturation and 1 camera LOD worker were more prominent than VMA upload cost. Direct terrain command recording averaged about 2.43 ms at roughly 1,050 draws.
- Old `lod_pending_capture` actually reported missing mesh packets, not snapshots waiting to be captured. New CSV fields distinguish missing packets from regular, urgent and retry capture backlogs.
- Added low-overhead fixed atomic stage counters and once-per-second process CPU, managed allocation rate, private bytes, GC heap/fragmentation and GC deltas. Stages cover capture, SDF sampling, meshing, worker/queue, brush, preview, VMA upload, draw command recording, pure fence wait and post-fence drains.
- Important profiler semantics: stage totals are summed CPU wall time across workers; worker build includes nested mesh-optimization time; VMA upload is CPU-side allocation/map/copy/flush, not GPU execution. Vulkan GPU timestamp queries are not yet implemented.
- Fixed the frame-fence timer so it stops immediately after `WaitForFence`; retired-buffer and preview drains now have separate counters.
- Geometry preview is now intentionally topology-safe: packet-local vertex displacement/smoothing is disabled because independently built packets have incomplete boundary adjacency and can move shared edges differently. Paint preview remains. Geometry-changing edits use the committed SDF remesh.
- Edit publication now joins same-LOD root patches touched by changed SDF bounds (plus an LOD-scaled halo), in addition to existing Transvoxel transition dependencies. The union is retained until the selector accepts the changed source revision and all affected root tokens are published atomically.
- Updated terrain tests to assert that geometry preview does not independently displace packets and that paint preview remains available.
- No local Release build or terrain test run was possible here; run the test project and a brush stroke crossing a root boundary locally before considering the seam fix runtime-verified.
