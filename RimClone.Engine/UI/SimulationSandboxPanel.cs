using System.Numerics;
using Brutal.ImGuiApi;
using RimClone.Camera.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Graphics;
using RimClone.Engine.Gameplay;
using RimClone.Engine.Characters;
using RimClone.Engine.Grids;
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
    public bool BuildMode { get; private set; }
    public int BuildRotationQuarterTurns { get; private set; }

    private int _shipSeed = 20261230;
    private ProceduralStructureClass _shipClass = ProceduralStructureClass.ShuttleFighter;
    private bool _baseMode;
    private bool _partiallyBuilt = true;

    private unsafe void DrawSeedInput()
    {
        fixed (int* value = &_shipSeed)
        fixed (byte* label = "Seed"u8)
            ImGui.PInvoke.InputInt(label, value, 1, 100, ImGuiInputTextFlags.None);
    }

    public void UpdateTarget(
        TerrainWorldScene scene,
        TerrainEditorInput input,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees,
        bool allowRaycast,
        bool showHorizontalSlice,
        float sectionHeightMeters)
    {
        if (!allowRaycast || !input.HasCursor)
            return;

        UpdateTargetFromCursor(
            scene, input, camera, viewport,
            cameraFovDegrees, showHorizontalSlice, sectionHeightMeters);
    }

    public bool UpdateTargetFromCursor(
        TerrainWorldScene scene,
        TerrainEditorInput input,
        in CameraState camera,
        Vector2 viewport,
        float cameraFovDegrees,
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
            cameraFovDegrees,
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

        TerrainCameraBasis projection = TerrainCameraBasis.Create(
            camera, cameraFovDegrees, viewport.X, viewport.Y);
        bool projected = projection.TryProjectWorldToPixel(
            SandboxTargetPos, out Vector2 projectedPixel, out _);
        float deltaPixels = projected
            ? Vector2.Distance(projectedPixel, input.CursorPosition)
            : float.PositiveInfinity;
        TerrainDiagnostics.Sim(
            $"PROJECTION_SYNC_CHECK deltaPixels={deltaPixels:0.###} threshold=1.5 " +
            $"passed={deltaPixels < 1.5f} cursor={input.CursorPosition} " +
            $"projected={projectedPixel} target={SandboxTargetPos}");
        return true;
    }

    public void Draw(
        TerrainPhysicsWorld physics,
        EntitySimulation simulation,
        CubeGridSystem grids,
        DroneSystem drones,
        ModelAssetCatalog models,
        EngineSettings settings,
        HumanoidUnitSystem humanoids)
    {
        PanelHoveredThisFrame = false;
        var sandboxWindowPosition = new Brutal.Numerics.float2(16f, 340f);
        sandboxWindowPosition.X = MathF.Max(sandboxWindowPosition.X, 16f);
        ImGui.SetNextWindowPos(sandboxWindowPosition, ImGuiCond.Always);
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
            ImGui.Text($"Cube Grids: {grids.GridCount} | blocks: {grids.BlockCount} | drones: {drones.Count}");
            ImGui.Text($"Humanoids: {humanoids.Status}");

            float stanceHeight = humanoids.StanceHeight;
            if (ImGui.SliderFloat("Stance Height"u8, ref stanceHeight, 0f, 1f, "%.2f"u8))
                humanoids.SetStanceHeight(stanceHeight);

            float lean = humanoids.Lean;
            if (ImGui.SliderFloat("Lean"u8, ref lean, -1f, 1f, "%+.2f"u8))
                humanoids.SetLean(lean);

            ImGui.Text("SS3D clothing layers");
            if (ImGui.Button("Civilian"u8))
                humanoids.SetGearPreset(WardrobePreset.Civilian);
            ImGui.SameLine();
            if (ImGui.Button("Worker"u8))
                humanoids.SetGearPreset(WardrobePreset.Worker);
            ImGui.SameLine();
            if (ImGui.Button("Security"u8))
                humanoids.SetGearPreset(WardrobePreset.Security);
            ImGui.SameLine();
            if (ImGui.Button("EVA Suit"u8))
                humanoids.SetGearPreset(WardrobePreset.EvaSuit);
            if (ImGui.Button("Remove clothing"u8))
                humanoids.SetGearPreset(WardrobePreset.None);
            ImGui.Text(
                $"Gear={humanoids.GearPreset} | layers=0x{(uint)humanoids.ActiveClothLayers:X2} " +
                $"| covered=0x{(uint)humanoids.ActiveHideBodyPartsMask:X2}");
            ImGui.Text(
                $"Armor={humanoids.ArmorRating:0.#} | airtight={humanoids.IsAirtight}");

            ImGui.Text("Hands / interaction");
            if (ImGui.Button("Active hand: Left/Right"u8))
                humanoids.ToggleActiveHand();
            ImGui.SameLine();
            if (ImGui.Button("Cycle item: None/Welder/Rifle"u8))
                humanoids.CycleHeldItem();
            ImGui.Text($"Active={humanoids.ActiveHand} | item={humanoids.ActiveItem} | reach=2.2m");

            bool zeroG = humanoids.ZeroG;
            if (ImGui.Checkbox("Zero-G / EVA (O)"u8, ref zeroG))
                humanoids.SetZeroG(zeroG);
            bool magBoots = humanoids.MagBoots;
            if (ImGui.Checkbox("Magnetic boots (P)"u8, ref magBoots))
                humanoids.SetMagBoots(magBoots);
            ImGui.Text(
                $"Ragdoll={humanoids.IsRagdoll} | unconscious={humanoids.IsUnconscious} | grabbed={humanoids.IsGrabbed}");
            if (ImGui.Button("Toggle Ragdoll (Y)"u8))
                humanoids.ToggleRagdoll();
            ImGui.SameLine();
            if (ImGui.Button("Sever nearest limb (T)"u8))
                humanoids.SeverNearestBodyPart();
            if (ImGui.Button("Grab / Drag nearest (F)"u8))
                humanoids.ToggleGrabNearest();

            ImGui.Text("EVA thrusters: translation");
            if (ImGui.Button("X-"u8))
                humanoids.ApplyEvaThrust(new Vector3(-2f, 0f, 0f), Vector3.Zero);
            ImGui.SameLine();
            if (ImGui.Button("X+"u8))
                humanoids.ApplyEvaThrust(new Vector3(2f, 0f, 0f), Vector3.Zero);
            ImGui.SameLine();
            if (ImGui.Button("Y-"u8))
                humanoids.ApplyEvaThrust(new Vector3(0f, -2f, 0f), Vector3.Zero);
            ImGui.SameLine();
            if (ImGui.Button("Y+"u8))
                humanoids.ApplyEvaThrust(new Vector3(0f, 2f, 0f), Vector3.Zero);
            ImGui.SameLine();
            if (ImGui.Button("Z-"u8))
                humanoids.ApplyEvaThrust(new Vector3(0f, 0f, -2f), Vector3.Zero);
            ImGui.SameLine();
            if (ImGui.Button("Z+"u8))
                humanoids.ApplyEvaThrust(new Vector3(0f, 0f, 2f), Vector3.Zero);

            ImGui.Text("EVA thrusters: rotation");
            if (ImGui.Button("Pitch-"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(-1.2f, 0f, 0f));
            ImGui.SameLine();
            if (ImGui.Button("Pitch+"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(1.2f, 0f, 0f));
            ImGui.SameLine();
            if (ImGui.Button("Yaw-"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(0f, -1.2f, 0f));
            ImGui.SameLine();
            if (ImGui.Button("Yaw+"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(0f, 1.2f, 0f));
            ImGui.SameLine();
            if (ImGui.Button("Roll-"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(0f, 0f, -1.2f));
            ImGui.SameLine();
            if (ImGui.Button("Roll+"u8))
                humanoids.ApplyEvaThrust(Vector3.Zero, new Vector3(0f, 0f, 1.2f));

            ImGui.Text("C: crouch | Z: prone | Q/E: lean | Ctrl+wheel: stance");
            ImGui.Text($"glTF GPU meshes: {models.LoadedModelCount} | NPC: {(models.HasNpcModel ? "npc.glb" : "procedural 14+ parts")}");
            ImGui.Text($"V: Build {(BuildMode ? "ON" : "OFF")} | R: rotate | LMB: place/weld | RMB: remove | N: VTOL drone | M: quadruped");
            ImGui.Text("B: Drop Test Cube | F6: Show Jolt Mesh | F7: Camera Tool");
            bool showJoltMesh = settings.ShowJoltTerrainMesh;
            if (ImGui.Checkbox("Show Jolt Mesh"u8, ref showJoltMesh))
            {
                settings.ShowJoltTerrainMesh = showJoltMesh;
                TerrainDiagnostics.Engine($"PHYSICS_JOLT_WIREFRAME enabled={showJoltMesh} radiusMeters=80");
                if (HasTarget)
                    physics.CheckSdfAlignment(SandboxTargetPos, "HUD");
            }
            ImGui.Text("T: hit / sever | Shift+T: explosion | Y: ragdoll | F: grab | O: Zero-G | P: MagBoots");
            if (ImGui.Button("Spawn Humanoid (U)"u8))
            {
                if (!HasTarget)
                {
                    TerrainDiagnostics.Sim("[UNIT] UNIT_SPAWN_REJECTED reason=no-sandbox-target source=ui");
                }
                else
                {
                    try { humanoids.Spawn(SandboxTargetPos); }
                    catch (Exception exception)
                    {
                        TerrainDiagnostics.Sim(
                            $"[UNIT] UNIT_SPAWN_FAILED source=ui error={exception.GetBaseException().Message}");
                    }
                }
            }

            if (ImGui.Button("Drop Test Cube"u8))
                DropTestCube(physics);

            if (BuildMode)
            {
                if (ImGui.Button("Disable Build Mode"u8))
                    ToggleBuildMode();
            }
            else if (ImGui.Button("Enable Build Mode"u8))
                ToggleBuildMode();

            ImGui.Text("Procedural grid generator");
            DrawSeedInput();
            ImGui.SameLine();
            if (ImGui.Button("Randomize Seed"u8))
                _shipSeed = Random.Shared.Next();

            ImGui.Text("Structure type");
            if (ImGui.Button("Ship"u8))
                _baseMode = false;
            ImGui.SameLine();
            if (ImGui.Button("Base"u8))
                _baseMode = true;

            ImGui.Text(_baseMode ? "Selected type: Base" : "Selected type: Ship");
            if (_baseMode)
            {
                ImGui.Text("Class: Planetary Outpost");
            }
            else
            {
                if (ImGui.Button("Shuttle / Fighter"u8))
                    _shipClass = ProceduralStructureClass.ShuttleFighter;
                ImGui.SameLine();
                if (ImGui.Button("Industrial Hauler"u8))
                    _shipClass = ProceduralStructureClass.IndustrialHauler;
            }

            if (ImGui.Button("Toggle incomplete hull"u8))
                _partiallyBuilt = !_partiallyBuilt;
            ImGui.SameLine();
            ImGui.Text(_partiallyBuilt ? "Incomplete: ON" : "Incomplete: OFF");
            ImGui.Text($"Selected: {(_baseMode ? ProceduralStructureClass.PlanetaryOutpost : _shipClass)} | seed={_shipSeed}");
            if (_baseMode)
            {
                if (ImGui.Button("Generate Random Base"u8))
                    SpawnProceduralGrid(grids, ProceduralStructureClass.PlanetaryOutpost);
            }
            else if (ImGui.Button("Generate Random Ship"u8))
            {
                SpawnProceduralGrid(grids, _shipClass);
            }

            ImGui.SameLine();
            if (ImGui.Button("Spawn VTOL Drone"u8))
                SpawnDrones(drones);

            if (ImGui.Button("Spawn structure"u8))
                SpawnStructure(simulation);

            ImGui.SameLine();
            if (ImGui.Button("Spawn robot squad"u8))
                SpawnRobotSquad(physics, simulation);

            if (ImGui.Button("Explosion at target"u8))
                ApplyExplosion(simulation);

            ImGui.SameLine();
            if (ImGui.Button("Shot at target"u8))
                ApplyShot(simulation, grids);
        }
        ImGui.End();
    }


    public void ToggleBuildMode()
    {
        BuildMode = !BuildMode;
        TerrainDiagnostics.Grid($"BUILD_MODE enabled={BuildMode}");
    }

    public void RotateBuildPreview()
    {
        BuildRotationQuarterTurns = (BuildRotationQuarterTurns + 1) & 3;
        TerrainDiagnostics.Grid($"BUILD_ROTATION quarterTurns={BuildRotationQuarterTurns}");
    }

    private void SpawnProceduralGrid(
        CubeGridSystem grids,
        ProceduralStructureClass structureClass)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Grid(
                $"PROCEDURAL_GRID_REJECTED reason=no-sandbox-target class={structureClass} seed={_shipSeed}");
            return;
        }

        try
        {
            grids.SpawnProcedural(
                SandboxTargetPos,
                SandboxTargetNormal,
                structureClass,
                _shipSeed,
                _partiallyBuilt);
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Grid(
                $"PROCEDURAL_GRID_FAILED class={structureClass} seed={_shipSeed} " +
                $"error={exception.GetBaseException().Message}");
        }
    }

    private void SpawnDrones(DroneSystem drones)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Npc("DRONE_SPAWN_REJECTED reason=no-sandbox-target");
            return;
        }

        try
        {
            drones.Spawn(SandboxTargetPos, 1);
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Npc($"DRONE_SPAWN_FAILED error={exception.GetBaseException().Message}");
        }
    }

    private void DropTestCube(TerrainPhysicsWorld physics)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("CUBE_DROP_SPAWN_REJECTED reason=no-sandbox-target");
            return;
        }

        try
        {
            physics.SpawnGroundCheckCube(SandboxTargetPos);
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Sim(
                $"CUBE_DROP_SPAWN_FAILED error={exception.GetBaseException().Message}");
        }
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

    public void ApplyShot(EntitySimulation simulation, CubeGridSystem grids)
    {
        if (!HasTarget)
        {
            TerrainDiagnostics.Sim("SHOT_REJECTED reason=no-sandbox-target");
            return;
        }

        if (grids.DamageNearestBlock(SandboxTargetPos, damage: 50f))
        {
            TerrainDiagnostics.Grid($"SANDBOX_SHOT_BLOCK position={SandboxTargetPos}");
            return;
        }

        Vector3 impulse = SandboxTargetNormal * 110f + Vector3.UnitY * 24f;
        bool hit = simulation.StructuralIntegrity.ApplyHit(
            SandboxTargetPos, searchRadius: 3.0f, damage: 115f, impulse: impulse);
        TerrainDiagnostics.Sim(
            $"SANDBOX_SHOT hit={hit} position={SandboxTargetPos}");
    }
}
