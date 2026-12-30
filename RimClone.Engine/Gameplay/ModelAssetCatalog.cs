using System.Numerics;
using RimClone.Engine.Blueprints;
using SharpGLTF.Schema2;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;

namespace RimClone.Engine.Gameplay;

/// <summary>
/// Loads static glTF meshes, flattens their node transforms and normalizes their
/// bounds into the engine's meter-based local coordinate space.
/// NPC assets are 1.8 m tall with a sole-level pivot; block assets fit a 2 m cube
/// and are centered. Geometry is uploaded by VulkanTerrainRenderer at first use.
/// </summary>
internal sealed class ModelAssetCatalog
{
    private static readonly int BuiltInMeshCount =
        Enum.GetValues<BlueprintPrimitive>().Length;
    private const int MaximumVerticesPerAsset = 65_532;
    private static readonly string[] AssetNames =
    [
        "npc",
        "block_armor",
        "block_thruster",
        "block_reactor",
        "block_storage"
    ];

    private readonly Dictionary<string, ModelRoot> _models =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _meshTypes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EntityMeshAsset> _meshAssets = new(AssetNames.Length);

    public bool HasNpcModel => _meshTypes.ContainsKey("npc");
    public int LoadedModelCount => _meshAssets.Count;
    public IReadOnlyList<EntityMeshAsset> MeshAssets => _meshAssets;

    public int LoadOptionalModels()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Models");
        Directory.CreateDirectory(directory);

        _models.Clear();
        _meshTypes.Clear();
        _meshAssets.Clear();

        foreach (string name in AssetNames)
        {
            string glb = Path.Combine(directory, name + ".glb");
            string gltf = Path.Combine(directory, name + ".gltf");
            string path = File.Exists(glb) ? glb : File.Exists(gltf) ? gltf : string.Empty;
            if (path.Length == 0)
                continue;

            try
            {
                ModelRoot model = ModelRoot.Load(path);
                EntityMeshAsset? mesh = BuildNormalizedMesh(name, model);
                if (mesh is null || mesh.Positions.Length < 3)
                {
                    TerrainDiagnostics.Sim(
                        $"GLTF_MODEL_REJECTED name={name} path={path} reason=no-triangle-geometry");
                    continue;
                }

                _models[name] = model;
                _meshTypes[name] = BuiltInMeshCount + _meshAssets.Count;
                _meshAssets.Add(mesh);
                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_LOADED name={name} path={path} " +
                    $"meshes={model.LogicalMeshes.Count} nodes={model.LogicalNodes.Count} " +
                    $"vertices={mesh.Positions.Length} targetMeters={(name == "npc" ? 1.8f : 2f):0.###} " +
                    $"pivot={(name == "npc" ? "sole" : "center")} renderer=entity-geometry-ssbo");
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_REJECTED name={name} path={path} " +
                    $"error={exception.GetBaseException().Message} fallback=procedural");
            }
        }

        if (_meshAssets.Count == 0)
            TerrainDiagnostics.Sim(
                $"GLTF_ASSETS_NONE path={directory} fallback=procedural-meshes");
        return _meshAssets.Count;
    }

    public bool TryGetMeshType(string name, out int meshType) =>
        _meshTypes.TryGetValue(name, out meshType);

    public int GetMeshTypeForBlock(GridBlockType type)
    {
        string assetName = type switch
        {
            GridBlockType.ArmorBlock => "block_armor",
            GridBlockType.Thruster => "block_thruster",
            GridBlockType.Reactor => "block_reactor",
            GridBlockType.Storage => "block_storage",
            _ => string.Empty
        };
        return assetName.Length > 0 && _meshTypes.TryGetValue(assetName, out int meshType)
            ? meshType
            : 0;
    }

    private static EntityMeshAsset? BuildNormalizedMesh(string name, ModelRoot model)
    {
        var positions = new List<Vector3>(4096);
        var normals = new List<Vector3>(4096);
        bool reachedLimit = false;

        void AppendMesh(Mesh sourceMesh, Matrix4x4 worldMatrix)
        {
            if (reachedLimit)
                return;

            bool hasNormalMatrix = Matrix4x4.Invert(worldMatrix, out Matrix4x4 inverse);
            Matrix4x4 normalMatrix = hasNormalMatrix
                ? Matrix4x4.Transpose(inverse)
                : Matrix4x4.Identity;

            foreach (MeshPrimitive primitive in sourceMesh.Primitives)
            {
                var positionAccessor = primitive.GetVertexAccessor("POSITION");
                if (positionAccessor is null)
                    continue;

                var sourcePositions = positionAccessor.AsVector3Array();
                var normalAccessor = primitive.GetVertexAccessor("NORMAL");
                var sourceNormals = normalAccessor?.AsVector3Array();

                foreach ((int A, int B, int C) triangle in primitive.GetTriangleIndices())
                {
                    if (positions.Count > MaximumVerticesPerAsset - 3)
                    {
                        reachedLimit = true;
                        return;
                    }

                    int a = triangle.A;
                    int b = triangle.B;
                    int c = triangle.C;
                    if ((uint)a >= (uint)sourcePositions.Count ||
                        (uint)b >= (uint)sourcePositions.Count ||
                        (uint)c >= (uint)sourcePositions.Count)
                        continue;

                    Vector3 p0 = Vector3.Transform(sourcePositions[a], worldMatrix);
                    Vector3 p1 = Vector3.Transform(sourcePositions[b], worldMatrix);
                    Vector3 p2 = Vector3.Transform(sourcePositions[c], worldMatrix);
                    Vector3 face = Vector3.Cross(p1 - p0, p2 - p0);
                    if (face.LengthSquared() < 1e-12f)
                        continue;
                    face = Vector3.Normalize(face);

                    AddVertex(a, p0, face);
                    AddVertex(b, p1, face);
                    AddVertex(c, p2, face);

                    void AddVertex(int sourceIndex, Vector3 point, Vector3 faceNormal)
                    {
                        Vector3 normal = faceNormal;
                        if (sourceNormals is not null && sourceIndex < sourceNormals.Count)
                        {
                            Vector3 transformed = Vector3.TransformNormal(
                                sourceNormals[sourceIndex], normalMatrix);
                            if (transformed.LengthSquared() > 1e-10f)
                                normal = Vector3.Normalize(transformed);
                        }

                        positions.Add(point);
                        normals.Add(normal);
                    }
                }

                if (reachedLimit)
                    return;
            }
        }

        bool foundNodeMesh = false;
        foreach (Node node in model.LogicalNodes)
        {
            if (node.Mesh is not Mesh mesh)
                continue;

            foundNodeMesh = true;
            AppendMesh(mesh, node.WorldMatrix);
            if (reachedLimit)
                break;
        }

        // A valid glTF may contain mesh data without a scene node. Keep that case
        // usable by importing the logical meshes in their local coordinates.
        if (!foundNodeMesh)
        {
            foreach (Mesh mesh in model.LogicalMeshes)
            {
                AppendMesh(mesh, Matrix4x4.Identity);
                if (reachedLimit)
                    break;
            }
        }

        if (positions.Count < 3)
            return null;

        Vector3 min = new(float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity);
        for (int i = 0; i < positions.Count; i++)
        {
            min = Vector3.Min(min, positions[i]);
            max = Vector3.Max(max, positions[i]);
        }

        Vector3 size = max - min;
        bool npc = string.Equals(name, "npc", StringComparison.OrdinalIgnoreCase);
        float sourceExtent = npc ? size.Y : MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        if (!float.IsFinite(sourceExtent) || sourceExtent < 1e-5f)
            return null;

        float targetExtent = npc ? 1.8f : 2.0f;
        float scale = targetExtent / sourceExtent;
        Vector3 pivot = npc
            ? new Vector3((min.X + max.X) * 0.5f, min.Y, (min.Z + max.Z) * 0.5f)
            : (min + max) * 0.5f;

        var normalizedPositions = new Vector3[positions.Count];
        var normalizedNormals = new Vector3[normals.Count];
        for (int i = 0; i < positions.Count; i++)
        {
            normalizedPositions[i] = (positions[i] - pivot) * scale;
            Vector3 normal = normals[i];
            normalizedNormals[i] = normal.LengthSquared() > 1e-10f
                ? Vector3.Normalize(normal)
                : Vector3.UnitY;
        }

        return new EntityMeshAsset(name, normalizedPositions, normalizedNormals);
    }
}
