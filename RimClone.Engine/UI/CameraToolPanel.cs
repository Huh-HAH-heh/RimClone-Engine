using System.Numerics;

using Brutal.ImGuiApi;
using Brutal.Numerics;
using Brutal.Strings;

using RimClone.Camera.Core;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal sealed class CameraToolPanel
{
    private const float FirstPersonDistance = 0.05f;
    private float _surfaceQueryAccumulator;
    private bool _hasSurfaceHeight;
    private float _surfaceHeight;
    private float _heightAboveSurface;

    public void Update(
        CameraController camera,
        EngineSettings settings,
        ReadOnlySpan<TerrainPhysicsDebugBody> bodies)
    {
        camera.MoveSpeed = settings.CameraMoveSpeed;
        camera.YawSmoothTime = settings.CameraDampingSeconds * 0.80f;
        camera.PitchSmoothTime = settings.CameraDampingSeconds * 1.20f;
        camera.PanSmoothTime = settings.CameraDampingSeconds * 1.20f;
        camera.ZoomSmoothTime = settings.CameraDampingSeconds;

        settings.CameraMode = Math.Clamp(settings.CameraMode, 0, 2);
        if (settings.CameraMode == 0)
        {
            camera.MinDistance = 18f;
            return;
        }

        camera.MinDistance = settings.CameraMode == 1
            ? FirstPersonDistance
            : 2f;

        if (bodies.IsEmpty)
            return;

        int bodyIndex = Math.Clamp(settings.CameraFollowBodyIndex, 0, bodies.Length - 1);
        settings.CameraFollowBodyIndex = bodyIndex;
        TerrainPhysicsDebugBody body = bodies[bodyIndex];
        CameraState target = camera.Target;

        if (settings.CameraMode == 1)
        {
            Vector3 eyePosition = body.Position +
                Vector3.UnitY * Math.Max(0.18f, body.HalfExtent.Y * 0.45f);
            Vector3 cameraOffset = OrbitOffset(
                target.Yaw, target.Pitch, FirstPersonDistance);
            camera.Target = new CameraState(
                target.Yaw,
                target.Pitch,
                FirstPersonDistance,
                eyePosition - cameraOffset);
        }
        else
        {
            Vector3 focus = body.Position +
                Vector3.UnitY * Math.Max(0.10f, body.HalfExtent.Y * 0.18f);
            camera.Target = new CameraState(
                target.Yaw,
                target.Pitch,
                settings.CameraFollowDistance,
                focus);
        }
    }

    public void Draw(
        int2 viewportSize,
        CameraController camera,
        EngineSettings settings,
        ReadOnlySpan<TerrainPhysicsDebugBody> bodies,
        TerrainWorldData world,
        float deltaTime)
    {
        if (!settings.ShowCameraTool)
            return;

        if (settings.CameraBookmarks is not { Length: 5 })
            settings.CameraBookmarks = CameraBookmarkSettings.CreateDefaults();

        CameraState state = camera.State;
        Vector3 cameraPosition = state.Target + OrbitOffset(
            state.Yaw, state.Pitch, state.Distance);
        UpdateSurfaceHeight(world, cameraPosition, deltaTime);

        float panelX = Math.Max(12f, viewportSize.X - 398f);
        ImGui.SetNextWindowPos(new float2(panelX, 110f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new float2(380f, 0f), ImGuiCond.FirstUseEver);

        bool open = settings.ShowCameraTool;
        bool contentsVisible = ImGui.Begin(
            "Инструмент камеры"u8,
            ref open,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        settings.ShowCameraTool = open;

        if (contentsVisible)
        {
            DrawModeSelector(settings);
            ImGui.Separator();

            float fov = settings.CameraFovDegrees;
            if (ImGui.SliderFloat("Угол обзора (FOV)"u8, ref fov, 25f, 110f, "%.1f°"u8))
                settings.CameraFovDegrees = fov;

            float speed = settings.CameraMoveSpeed;
            if (ImGui.SliderFloat("Базовая скорость полёта"u8, ref speed, 1f, 2000f, "%.0f м/с"u8))
                settings.CameraMoveSpeed = speed;

            float damping = settings.CameraDampingSeconds;
            if (ImGui.SliderFloat("Плавность / damping"u8, ref damping, 0.02f, 1f, "%.2f с"u8))
                settings.CameraDampingSeconds = damping;

            if (settings.CameraMode == 2)
            {
                float followDistance = settings.CameraFollowDistance;
                if (ImGui.SliderFloat("Дистанция до цели"u8, ref followDistance, 3f, 100f, "%.1f м"u8))
                    settings.CameraFollowDistance = followDistance;
            }

            if (settings.CameraMode != 0)
                DrawFollowTarget(settings, bodies);

            ImGui.Separator();
            ImGui.Text("ТЕКУЩАЯ ПОЗИЦИЯ КАМЕРЫ"u8);
            ImGui.Text($"X: {cameraPosition.X:0.00} м");
            ImGui.Text($"Y: {cameraPosition.Y:0.00} м");
            ImGui.Text($"Z: {cameraPosition.Z:0.00} м");
            if (_hasSurfaceHeight)
            {
                ImGui.Text($"Поверхность SDF: Y={_surfaceHeight:0.00} м");
                ImGui.Text($"Высота над поверхностью: {_heightAboveSurface:+0.00;-0.00;0.00} м");
            }
            else
            {
                ImGui.Text("Поверхность ниже камеры не найдена в этой вертикальной колонке.");
            }

            ImGui.Separator();
            DrawBookmarks(camera, settings);
            ImGui.Separator();
            ImGui.Text("Свободный режим: WASD · Shift+ПКМ — вращение · СКМ — панорама.");
            ImGui.Text("Колесо — зум · ПКМ+колесо — скорость · F6 — скрыть окно.");
            if (settings.CameraMode != 0)
                ImGui.Text("Follow Target: Shift+ПКМ/Shift+СКМ меняют направление взгляда.");
        }

        ImGui.End();
    }

    private static void DrawModeSelector(EngineSettings settings)
    {
        string modeLabel = settings.CameraMode switch
        {
            1 => "От первого лица — Follow Target",
            2 => "От третьего лица — Follow Target",
            _ => "Свободный облёт — RTS / Orbit"
        };

        if (!ImGui.BeginCombo("Режим камеры"u8, modeLabel))
            return;

        SelectMode(settings, 0, "Свободный облёт — RTS / Orbit"u8);
        SelectMode(settings, 1, "От первого лица — Follow Target"u8);
        SelectMode(settings, 2, "От третьего лица — Follow Target"u8);
        ImGui.EndCombo();
    }

    private static void SelectMode(EngineSettings settings, int mode, ImString label)
    {
        bool selected = settings.CameraMode == mode;
        if (ImGui.Selectable(label, selected))
            settings.CameraMode = mode;
        if (selected)
            ImGui.SetItemDefaultFocus();
    }

    private static void DrawFollowTarget(
        EngineSettings settings,
        ReadOnlySpan<TerrainPhysicsDebugBody> bodies)
    {
        if (bodies.IsEmpty)
        {
            ImGui.Text("Нет динамических тел. Нажми F5, чтобы создать сферу и куб.");
            return;
        }

        settings.CameraFollowBodyIndex = Math.Clamp(
            settings.CameraFollowBodyIndex, 0, bodies.Length - 1);
        string selectedLabel = BodyLabel(
            settings.CameraFollowBodyIndex,
            bodies[settings.CameraFollowBodyIndex]);

        if (ImGui.BeginCombo("Цель наблюдения"u8, selectedLabel))
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                bool selected = settings.CameraFollowBodyIndex == i;
                if (ImGui.Selectable(BodyLabel(i, bodies[i]), selected))
                    settings.CameraFollowBodyIndex = i;
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
    }

    private static string BodyLabel(int index, TerrainPhysicsDebugBody body)
    {
        string shape = body.Shape == TerrainPhysicsTestShape.Sphere ? "Сфера" : "Куб";
        return $"{shape} #{index + 1}  ({body.Position.X:0.0}, {body.Position.Y:0.0}, {body.Position.Z:0.0})";
    }

    private static void DrawBookmarks(CameraController camera, EngineSettings settings)
    {
        ImGui.Text("ЗАКЛАДКИ КАМЕРЫ"u8);
        for (int i = 0; i < settings.CameraBookmarks.Length; i++)
        {
            CameraBookmarkSettings bookmark = settings.CameraBookmarks[i];
            ImGui.Text($"{i + 1}. {bookmark.Name}" + (bookmark.IsSaved ? string.Empty : " — пусто"));
            ImGui.SameLine();
            if (ImGui.Button($"Сохранить##camera-save-{i}"))
                SaveBookmark(bookmark, camera.State);

            if (bookmark.IsSaved)
            {
                ImGui.SameLine();
                if (ImGui.Button($"Перелететь##camera-go-{i}"))
                {
                    settings.CameraMode = 0;
                    camera.MinDistance = 18f;
                    camera.Target = new CameraState(
                        bookmark.Yaw,
                        bookmark.Pitch,
                        bookmark.Distance,
                        new Vector3(bookmark.TargetX, bookmark.TargetY, bookmark.TargetZ));
                }
            }
        }
    }

    private static void SaveBookmark(CameraBookmarkSettings bookmark, in CameraState state)
    {
        bookmark.IsSaved = true;
        bookmark.Yaw = state.Yaw;
        bookmark.Pitch = state.Pitch;
        bookmark.Distance = state.Distance;
        bookmark.TargetX = state.Target.X;
        bookmark.TargetY = state.Target.Y;
        bookmark.TargetZ = state.Target.Z;
    }

    private void UpdateSurfaceHeight(
        TerrainWorldData world,
        Vector3 cameraPosition,
        float deltaTime)
    {
        _surfaceQueryAccumulator += Math.Clamp(deltaTime, 0f, 0.1f);
        if (_surfaceQueryAccumulator < 0.25f)
            return;
        _surfaceQueryAccumulator = 0f;

        const float spacing = TerrainGrid.SampleSpacingMeters;
        Vector3 origin = world.OriginMeters;
        int x = (int)MathF.Round((cameraPosition.X - origin.X) / spacing);
        int z = (int)MathF.Round((cameraPosition.Z - origin.Z) / spacing);

        if ((uint)x >= (uint)world.WidthSamples ||
            (uint)z >= (uint)world.DepthSamples)
        {
            _hasSurfaceHeight = false;
            return;
        }

        int startY = Math.Clamp(
            (int)MathF.Floor((cameraPosition.Y - origin.Y) / spacing),
            0,
            world.HeightSamples - 2);

        for (int y = startY; y >= 0; y--)
        {
            float lower = world.GetDensity(x, y, z);
            float upper = world.GetDensity(x, y + 1, z);
            if (lower <= 0f || upper > 0f)
                continue;

            float t = lower / (lower - upper);
            _surfaceHeight = origin.Y + (y + t) * spacing;
            _heightAboveSurface = cameraPosition.Y - _surfaceHeight;
            _hasSurfaceHeight = true;
            return;
        }

        _hasSurfaceHeight = false;
    }

    private static Vector3 OrbitOffset(float yaw, float pitch, float distance) =>
        new(
            -distance * MathF.Cos(pitch) * MathF.Sin(yaw),
            distance * MathF.Sin(pitch),
            distance * MathF.Cos(pitch) * MathF.Cos(yaw));
}
