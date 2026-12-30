using SharpGLTF.Schema2;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Gameplay;

/// <summary>
/// Optional glTF asset catalog. The current Vulkan instanced pass exposes its
/// built-in proxy meshes; loaded models are validated and retained for the
/// custom-mesh upload path, while NPCs keep a procedural proxy fallback.
/// </summary>
internal sealed class ModelAssetCatalog
{
    private readonly Dictionary<string, ModelRoot> _models =
        new(StringComparer.OrdinalIgnoreCase);

    public bool HasNpcModel => _models.ContainsKey("npc");
    public int LoadedModelCount => _models.Count;

    public int LoadOptionalModels()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Models");
        Directory.CreateDirectory(directory);

        string[] names = ["npc", "welder", "armor", "thruster", "reactor", "storage"];
        int loaded = 0;
        foreach (string name in names)
        {
            string glb = Path.Combine(directory, name + ".glb");
            string gltf = Path.Combine(directory, name + ".gltf");
            string path = File.Exists(glb) ? glb : File.Exists(gltf) ? gltf : string.Empty;
            if (path.Length == 0)
                continue;

            try
            {
                ModelRoot model = ModelRoot.Load(path);
                _models[name] = model;
                loaded++;
                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_LOADED name={name} path={path} " +
                    $"meshes={model.LogicalMeshes.Count} animations={model.LogicalAnimations.Count}");
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_REJECTED name={name} path={path} " +
                    $"error={exception.GetBaseException().Message} fallback=instanced-primitives");
            }
        }

        if (loaded == 0)
            TerrainDiagnostics.Sim(
                $"GLTF_ASSETS_NONE path={directory} fallback=instanced-primitives");
        return loaded;
    }
}
