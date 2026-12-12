using System.Numerics;

using RimClone.Camera.Core;
using RimClone.Engine.Input;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainEditorController
{
    private const float StrokeIntervalSeconds = 0.08f;
    private const float RaycastIntervalSeconds = 0.05f;
    private float _strokeAccumulator;
    private float _raycastAccumulator;
    private bool _hasRaycast;

    public Vector3 HitPosition { get; private set; }
    public bool HasHit { get; private set; }
    public bool IsPainting { get; private set; }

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
        bool enabled)
    {
        IsPainting = enabled && input.PrimaryDown;
        if (!enabled || !input.HasCursor ||
            !float.IsFinite(deltaTime) || deltaTime <= 0f)
        {
            HasHit = false;
            _hasRaycast = false;
            _strokeAccumulator = 0f;
            _raycastAccumulator = 0f;
            return;
        }

        _raycastAccumulator += Math.Min(deltaTime, 0.1f);
        if (!_hasRaycast || _raycastAccumulator >= RaycastIntervalSeconds)
        {
            Vector3 hit = default;
            HasHit = TerrainRaycaster.TryGetSurfaceHit(
                scene.WorldForRaycast,
                camera,
                input.CursorPosition,
                viewport,
                out hit);

            if (HasHit)
                HitPosition = hit;

            _hasRaycast = true;
            _raycastAccumulator = 0f;
        }

        if (!IsPainting)
        {
            _strokeAccumulator = 0f;
            return;
        }

        if (!HasHit || !scene.CanEdit ||
            !scene.UseDetailedSurface ||
            !scene.ContainsDetailPosition(HitPosition))
        {
            _strokeAccumulator = 0f;
            return;
        }

        _strokeAccumulator += Math.Min(deltaTime, 0.1f);
        if (_strokeAccumulator < StrokeIntervalSeconds)
            return;

        float elapsed = Math.Min(_strokeAccumulator, 0.25f);
        _strokeAccumulator = 0f;

        var stroke = new TerrainBrushStroke(
            HitPosition,
            radiusMeters,
            Math.Max(0f, strengthPerSecond) * elapsed,
            materialId);

        scene.ApplyBrush(brush, stroke, out _);
    }
}
