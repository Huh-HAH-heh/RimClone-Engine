using System.Diagnostics;
using System.Numerics;

using RimClone.Camera.Core;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Input;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainEditorController
{
    private const float StrokeIntervalSeconds = 1f / 30f;
    private const float PendingClickTimeoutSeconds = 15f;

    private float _strokeAccumulator;
    private float _diagnosticsAccumulator;
    private float _pendingClickAge;
    private float _statusHoldTimer;
    private bool _hasRaycast;
    private Vector2 _lastRayCursor;
    private CameraState _lastRayCamera;
    private long _lastRayWorldVersion = long.MinValue;
    private bool _lastRaySlice;
    private float _lastRaySliceHeight = float.NaN;
    private bool _pendingClick;
    private bool? _lastEnabled;
    private bool? _lastPainting;
    private string? _lastBrushName;
    private float _lastRadius = float.NaN;
    private float _lastStrength = float.NaN;
    private ushort _lastMaterial;
    private bool? _lastLoggedHit;
    private string? _lastBlockReason;
    private TerrainVolumeBenchSnapshot? _activeVolume;

    public Vector3 HitPosition { get; private set; }
    public Vector3 HitNormal { get; private set; }
    public TerrainTriangleSide HitSide { get; private set; }
    public bool HasHit { get; private set; }
    public bool IsPainting { get; private set; }
    public bool HasPendingClick => _pendingClick;
    public string Status { get; private set; } = "Редактор ожидает ввода.";

    public void Update(
        TerrainWorldScene scene,
        TerrainEditorInput input,
        in CameraState camera,
        Vector2 viewport,
        ITerrainBrush brush,
        float radiusMeters,
        float strengthPerSecond,
        ushort materialId,
        float deltaTime,
        bool enabled,
        bool showHorizontalSlice,
        float sectionHeightMeters,
        TerrainVolumeBenchSnapshot? activeVolume)
    {
        _activeVolume = activeVolume;
        bool primaryPressed = input.ConsumePrimaryPress();
        IsPainting = enabled && input.PrimaryDown;

        if (_lastEnabled != enabled ||
            _lastBrushName != brush.Name ||
            _lastRadius != radiusMeters ||
            _lastStrength != strengthPerSecond ||
            _lastMaterial != materialId)
        {
            TerrainDiagnostics.Editor(
                $"CONFIG enabled={enabled} brush={brush.Name} radius={radiusMeters:0.###}m " +
                $"strength={strengthPerSecond:0.###}/s material={materialId}");
            _lastEnabled = enabled;
            _lastBrushName = brush.Name;
            _lastRadius = radiusMeters;
            _lastStrength = strengthPerSecond;
            _lastMaterial = materialId;
        }

        if (_lastPainting != IsPainting)
        {
            TerrainDiagnostics.Editor(
                IsPainting ? "STROKE_BEGIN button=Left" : "STROKE_END button=Left");
            _lastPainting = IsPainting;
        }

        if (!enabled)
        {
            _pendingClick = false;
            _pendingClickAge = 0f;
            HasHit = false;
            _hasRaycast = false;
            _strokeAccumulator = 0f;
            Status = "Кисть выключена.";
            return;
        }

        if (primaryPressed)
        {
            _pendingClick = true;
            _pendingClickAge = 0f;
            _hasRaycast = false;
            TerrainDiagnostics.Editor(
                $"CLICK_RECEIVED cursor=({input.CursorPosition.X:0.0},{input.CursorPosition.Y:0.0}) " +
                $"buttonStillDown={input.PrimaryDown}");
        }

        if (!input.HasCursor || !float.IsFinite(deltaTime) || deltaTime <= 0f)
        {
            HasHit = false;
            _hasRaycast = false;
            _strokeAccumulator = 0f;
            Status = "Ожидание позиции курсора.";
            return;
        }

        float dt = Math.Min(deltaTime, 0.1f);
        _statusHoldTimer = Math.Max(0f, _statusHoldTimer - dt);
        _diagnosticsAccumulator += dt;
        if (_pendingClick)
            _pendingClickAge += dt;

        long worldVersion = scene.WorldForRaycast.Version;
        bool raycastRequired =
            !_hasRaycast ||
            primaryPressed ||
            input.CursorPosition != _lastRayCursor ||
            camera != _lastRayCamera ||
            worldVersion != _lastRayWorldVersion ||
            showHorizontalSlice != _lastRaySlice ||
            sectionHeightMeters != _lastRaySliceHeight;

        if (raycastRequired)
        {
            long start = Stopwatch.GetTimestamp();
            bool hit = TerrainRaycaster.TryGetSurfaceHit(
                scene.WorldForRaycast,
                camera,
                input.CursorPosition,
                viewport,
                showHorizontalSlice,
                sectionHeightMeters,
                out Vector3 position,
                out Vector3 rayOrigin,
                out Vector3 rayDirection,
                out Vector3 hitNormal,
                out TerrainTriangleSide hitSide,
                out float hitDistance,
                out int sampleCount);

            HasHit = hit;
            if (hit)
            {
                HitPosition = position;
                HitNormal = hitNormal;
                HitSide = hitSide;
            }
            else
            {
                HitNormal = default;
                HitSide = TerrainTriangleSide.Front;
            }

            _hasRaycast = true;
            _lastRayCursor = input.CursorPosition;
            _lastRayCamera = camera;
            _lastRayWorldVersion = worldVersion;
            _lastRaySlice = showHorizontalSlice;
            _lastRaySliceHeight = sectionHeightMeters;

            bool hitChanged = _lastLoggedHit != HasHit;
            if (_diagnosticsAccumulator >= 0.25f || hitChanged || primaryPressed)
            {
                double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                TerrainDiagnostics.Raycast(
                    $"hit={HasHit} click={primaryPressed} sourceVersion={worldVersion} " +
                    $"renderVersion={_activeVolume?.SourceVersion ?? -1} renderStride={TerrainVolumeBenchSnapshot.SampleStride} " +
                    $"cursor=({input.CursorPosition.X:0.0},{input.CursorPosition.Y:0.0}) " +
                    $"viewport=({viewport.X:0},{viewport.Y:0}) origin={Format(rayOrigin)} " +
                    $"direction={Format(rayDirection)} distance={hitDistance:0.###}m " +
                    $"position={(hit ? Format(position) : "none")} " +
                    $"face={(hit ? hitSide.ToString().ToUpperInvariant() : "none")} " +
                    $"normal={(hit ? Format(hitNormal) : "none")} samples={sampleCount} " +
                    $"elapsed={elapsedMs:0.###}ms cameraYaw={camera.Yaw:0.###} " +
                    $"pitch={camera.Pitch:0.###} zoom={camera.Distance:0.###} " +
                    $"slice={showHorizontalSlice} sliceY={sectionHeightMeters:0.###}");
                _lastLoggedHit = HasHit;
                _diagnosticsAccumulator = 0f;
            }
        }

        float clickTimeout = HasHit ? PendingClickTimeoutSeconds : 0.75f;
        if (_pendingClick && _pendingClickAge > clickTimeout)
        {
            TerrainDiagnostics.Editor(
                $"CLICK_EXPIRED reason={CurrentBlockReason(scene, brush is ITerrainDiagnosticBrush)} age={_pendingClickAge:0.###}s " +
                $"hit={HasHit} position={Format(HitPosition)}");
            _pendingClick = false;
            Status = "Клик истёк: террейн не был готов к редактированию.";
            _statusHoldTimer = 1.5f;
        }

        string? blockReason = CurrentBlockReason(scene, brush is ITerrainDiagnosticBrush);
        if (_pendingClick || IsPainting)
        {
            if (_lastBlockReason != blockReason)
            {
                TerrainDiagnostics.Editor(
                    blockReason is null
                        ? "STROKE_READY"
                        : $"STROKE_BLOCKED reason={blockReason} hit={Format(HitPosition)}");
                _lastBlockReason = blockReason;
            }

            if (blockReason is not null)
            {
                Status = blockReason switch
                {
                    "no-surface-hit" => "Под курсором не найдена поверхность.",
                    "overview-build" => "Ожидание перестройки обзорной поверхности...",
                    "detail-build" => "Ожидание построения детальных тайлов...",
                    "outside-detail-volume" => "Перемещение локальной области под курсор...",
                    "outside-sparse-volume" => "Под курсором область вне загруженного Sparse Brick окна.",
                    _ => blockReason
                };
                _strokeAccumulator = 0f;
                return;
            }

            if (_pendingClick)
            {
                // A click is one complete stroke, even when press/release
                // both arrive between two rendered frames.
                ApplyStroke(
                    scene, brush, radiusMeters, strengthPerSecond,
                    materialId, 1f / 30f, "CLICK");
                _pendingClick = false;
                _pendingClickAge = 0f;
                _strokeAccumulator = 0f;
                _lastBlockReason = null;
                return;
            }
        }

        if (!IsPainting)
        {
            _strokeAccumulator = 0f;
            if (_lastBlockReason is not null)
                TerrainDiagnostics.Editor($"STROKE_UNBLOCKED previousReason={_lastBlockReason}");
            _lastBlockReason = null;
            if (!_pendingClick && _statusHoldTimer <= 0f)
                Status = HasHit ? "Поверхность найдена. ЛКМ — изменить рельеф." : "Под курсором нет поверхности.";
            return;
        }

        if (blockReason is not null)
        {
            _strokeAccumulator = 0f;
            return;
        }

        _strokeAccumulator += dt;
        if (_strokeAccumulator < StrokeIntervalSeconds)
            return;

        float elapsed = Math.Min(_strokeAccumulator, 0.25f);
        _strokeAccumulator = 0f;
        ApplyStroke(
            scene, brush, radiusMeters, strengthPerSecond,
            materialId, elapsed, "DRAG");
    }

    private string? CurrentBlockReason(TerrainWorldScene scene, bool diagnostic)
    {
        if (!HasHit)
            return "no-surface-hit";
        if (diagnostic)
            return null;
        if (!scene.CanEdit)
            return "overview-build";
        if (!scene.UseDetailedSurface)
            return "detail-build";
        if (_activeVolume is TerrainVolumeBenchSnapshot volume &&
            !volume.ContainsWorldPosition(HitPosition))
            return "outside-sparse-volume";
        if (!scene.ContainsDetailPosition(HitPosition))
            return "outside-detail-volume";
        return null;
    }

    private void ApplyStroke(
        TerrainWorldScene scene,
        ITerrainBrush brush,
        float radiusMeters,
        float strengthPerSecond,
        ushort materialId,
        float elapsed,
        string source)
    {
        var stroke = new TerrainBrushStroke(
            HitPosition,
            radiusMeters,
            Math.Max(0f, strengthPerSecond) * elapsed,
            materialId);

        if (brush is ITerrainDiagnosticBrush diagnosticBrush)
        {
            if (source != "CLICK")
                return;

            long probeStarted = Stopwatch.GetTimestamp();
            TerrainDensitySnapshot snapshot = scene.WorldForRaycast.CaptureDensitySnapshot();
            string report = diagnosticBrush.Inspect(snapshot, _activeVolume, stroke);
            double probeMs = Stopwatch.GetElapsedTime(probeStarted).TotalMilliseconds;
            TerrainDiagnostics.Probe(
                $"tool={brush.Name} side={HitSide} rayNormal={Format(HitNormal)} " +
                $"{report} probeMs={probeMs:0.###}");
            Status = $"{brush.Name}: результат записан в лог PROBE.";
            _statusHoldTimer = 4f;
            return;
        }

        long applyStart = Stopwatch.GetTimestamp();
        bool accepted = scene.ApplyBrush(brush, stroke, out TerrainSampleBounds changedBounds);
        double applyMs = Stopwatch.GetElapsedTime(applyStart).TotalMilliseconds;

        Status = !accepted
            ? "Изменение отклонено: система строит обзорную поверхность."
            : changedBounds.IsEmpty
                ? "Кисть применена, но плотность в этой области не изменилась."
                : $"Изменено: {brush.Name}, маркеры: {scene.RecentEditMarkerCount}.";
        _statusHoldTimer = 1.5f;

        TerrainDiagnostics.Editor(
            $"{source} brush={brush.Name} center={Format(HitPosition)} radius={radiusMeters:0.###}m " +
            $"strength={stroke.Strength:0.###} elapsed={elapsed:0.###}s accepted={accepted} " +
            $"bounds={Format(changedBounds)} apply={applyMs:0.###}ms");
    }

    private static string Format(Vector3 value) =>
        $"({value.X:0.###},{value.Y:0.###},{value.Z:0.###})";

    private static string Format(TerrainSampleBounds bounds) =>
        bounds.IsEmpty
            ? "empty"
            : $"[{bounds.MinX},{bounds.MinY},{bounds.MinZ}..{bounds.MaxX},{bounds.MaxY},{bounds.MaxZ}]";
}
