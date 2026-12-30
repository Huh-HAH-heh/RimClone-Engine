using System.Numerics;
using Brutal.ImGuiApi;
using RimClone.Camera.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Input;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.UI;

internal sealed class SimulationSandboxPanel
{
    private static readonly EntityBlueprint Structure = StructureBlueprintGenerator.CreateDefault();
    private static readonly EntityBlueprint Scout = UnitBlueprintGenerator.CreateRobot(UnitBlueprintVariant.LightScout);
    private static readonly EntityBlueprint Assault = UnitBlueprintGenerator.CreateRobot(UnitBlueprintVariant.AssaultMech);

    public Vector3 SandboxTargetPos { get; private set; }
    public Vector3 SandboxTargetNormal { get; private set; } = Vector3.UnitY;
    public bool HasTarget { get; private set; }
    public bool PanelHoveredThisFrame { get; private set; }

    public void UpdateTarget(
        TerrainWorldScene scene,
        TerrainEditorInput input,
        in CameraState camera,
        Vector2 viewport,
        bool allowRaycast,
        bool showHorizontalSlice,
        float sectionHeightMeters)
    {
        if (!allowRaycast || !input.HasCursor)
            return;

        UpdateTargetFromCursor(
            scene, input, camera, viewport,
            showHorizontalSlice, sectionHeightMeters);
    }

    public bool UpdateTargetFromCursor(
        TerrainWorldScene scene,
        TerrainEditorInput input,
        in CameraState camera,
        Vector2 viewport,
        bool showHorizontalSlice,
        float sectionHeightMeters)
    {
        if (!input.HasCursor)
            return false;

        bool hit = TerrainRaycaster.TryGetSurfaceHit(
            scene.WorldForRaycast,
            camera,
            input.CursorPosition,
            viewport,
            showHorizontalSlice,
            sectionHeightMeters,
            out Vector3 position,
            out _,
            out _,
            out Vector3 normal,
            out _,
            out _,
            out _);

        if (!hit)
            return false;

        SandboxTargetPos = position;
        SandboxTargetNormal = normal;
        HasTarget = true;
        return true;
    }

    public void Draw(TerrainPhysicsWorld physics, EntitySimulation simulation)
    {
        PanelHoveredThisFrame = false;
        ImGui.SetNextWindowPos(new Brutal.Numerics.float2(16f, 340f), ImGuiCond.FirstUseEver);
        if (ImGui.Begin(
                "Entity Sandbox"u8,
                ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
        {
            PanelHoveredThisFrame =
                ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);

            ImGui.Text($"Graphs: {simulation.StructuralIntegrity.GraphCount} | " +
                       $"nodes: {simulation.StructuralIntegrity.ActiveNodeCount} | " +
                       $"dynamic bodies: {physics.TotalDynamicBodyCount}");
            ImGui.Text(HasTarget
                ? $"Sandbox Target: {SandboxTargetPos}"
                : "Move the cursor over the terrain to set Sandbox Target.");
            ImGui.Text(PanelHoveredThisFrame
                ? "Target locked while this panel is hovered."
                : "Target follows the terrain cursor outside UI.");
            ImGui.Text("T: Shot | Shift+T: Explosion | G: Mech squad | H: Structure");

            if (ImGui.Button("Spawn structure"u8))
                SpawnStructure(simulation);

            ImGui.SameLine();
            if (ImGui.Button("Spawn robot squad"u8))
                SpawnRobotSquad(physics, simulation);

            if (ImGui.Button("Explosion at target"u8))
                ApplyExplosion(simulation);

            ImGui.SameLine();
            if (ImGui.Button("Shot at target"u8))
                ApplyShot(simulation);
        }
        ImGui.End();
    }

    public void SpawnStructure(EntitySimulation simulation)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("BLUEPRINT_SPAWN_REJECTED reason=no-sandbox-target type=structure");
            return;
        }

        try
        {
            simulation.Spawner.Spawn(Structure, SandboxTargetPos, Quaternion.Identity);
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Sim(
                $"BLUEPRINT_SPAWN_REJECTED type=structure error={exception.GetBaseException().Message}");
        }
    }

    public void SpawnRobotSquad(TerrainPhysicsWorld physics, EntitySimulation simulation)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("BLUEPRINT_SPAWN_REJECTED reason=no-sandbox-target type=robot-squad");
            return;
        }

        int spawned = 0;
        try
        {
            for (int i = 0; i < 3; i++)
            {
                Vector3 offset = new((i - 1) * 2.4f, 0f, 2.2f);
                Vector3 spawnPoint = SandboxTargetPos + offset;
                // Each offset is a distinct terrain point; resolve its local
                // surface once here, then pass that exact point into the spawner.
                spawnPoint.Y = physics.FindSurfaceHeightNear(spawnPoint);
                simulation.Spawner.Spawn(i == 0 ? Scout : Assault, spawnPoint, Quaternion.Identity);
                spawned++;
            }

            TerrainDiagnostics.Sim(
                $"ROBOT_SQUAD_SPAWNED count={spawned} target={SandboxTargetPos}");
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Sim(
                $"BLUEPRINT_SPAWN_REJECTED type=robot-squad spawned={spawned} " +
                $"error={exception.GetBaseException().Message}");
        }
    }

    public void ApplyExplosion(EntitySimulation simulation)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("EXPLOSION_REJECTED reason=no-sandbox-target");
            return;
        }

        int affected = simulation.StructuralIntegrity.ApplyExplosion(
            SandboxTargetPos, radius: 5.5f, damage: 260f, impulseStrength: 220f);
        TerrainDiagnostics.Sim(
            $"SANDBOX_EXPLOSION affectedNodes={affected} position={SandboxTargetPos}");
    }

    public void ApplyShot(EntitySimulation simulation)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("SHOT_REJECTED reason=no-sandbox-target");
            return;
        }

        Vector3 impulse = SandboxTargetNormal * 110f + Vector3.UnitY * 24f;
        bool hit = simulation.StructuralIntegrity.ApplyHit(
            SandboxTargetPos, searchRadius: 3.0f, damage: 115f, impulse: impulse);
        TerrainDiagnostics.Sim(
            $"SANDBOX_SHOT hit={hit} position={SandboxTargetPos}");
    }
}
