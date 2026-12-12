using System.Numerics;

using RimClone.Camera.Core;
using RimClone.Engine.Input;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainEditorController
{
    private const float StrokeIntervalSeconds = 0.08f;
    private float _strokeAccumulator;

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
        if (!enabled || !input.HasCursor || !input.PrimaryDown)
        {
            HasHit = false;
            _strokeAccumulator = 0f;
            return;
        }

        Vector3 hit = default;
        HasHit = TerrainRaycaster.TryGetSurfaceHit(
            scene.WorldForRaycast,
            camera,
            input.CursorPosition,
            viewport,
            out hit);

        if (HasHit)
            HitPosition = hit;

        if (!IsPainting || !HasHit || !scene.CanEdit ||
            !scene.UseDetailedSurface ||
            !scene.ContainsDetailPosition(HitPosition) ||
            !float.IsFinite(deltaTime) || deltaTime <= 0f)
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
