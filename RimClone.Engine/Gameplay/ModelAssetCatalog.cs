using System.Numerics;
using RimClone.Engine.Blueprints;
using SharpGLTF.Schema2;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;

namespace RimClone.Engine.Gameplay;

/// <summary>
/// Imports all static GLB/GLTF assets recursively. Node world transforms are baked
/// into vertices and glTF BaseColor factors survive as per-vertex geometry colors.
/// </summary>
internal sealed class ModelAssetCatalog
{
    private static readonly int BuiltInMeshCount =
        Enum.GetValues<BlueprintPrimitive>().Length;
    private const int MaximumVerticesPerAsset = 65_532;
    private static readonly string[] NpcParts = ["head", "body", "arm", "leg"];

    private readonly Dictionary<string, int> _meshTypes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EntityMeshAsset> _meshAssets = new(16);
    private readonly List<string> _loadedFiles = new(16);

    public bool HasNpcModel => _meshTypes.ContainsKey("npc");
    public int LoadedModelCount => _loadedFiles.Count;
    public IReadOnlyList<EntityMeshAsset> MeshAssets => _meshAssets;

    public int LoadOptionalModels()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Models");
        Directory.CreateDirectory(directory);

        _meshTypes.Clear();
        _meshAssets.Clear();
        _loadedFiles.Clear();

        string[] files = Directory.GetFiles(directory, "*.glb", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(directory, "*.gltf", SearchOption.AllDirectories))
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (string path in files)
        {
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            string relativePath = Path.GetRelativePath(directory, path).Replace('\\', '/');
            bool character = IsCharacterPath(relativePath);
            try
            {
                ModelRoot model = ModelRoot.Load(path);
                EntityMeshAsset? mesh = BuildNormalizedMesh(
                    name, model, partFilter: null, normalizeCharacter: character);
                if (mesh is null || mesh.Positions.Length < 3)
                {
                    TerrainDiagnostics.Sim(
                        $"GLTF_MODEL_REJECTED name={name} path={relativePath} reason=no-triangle-geometry");
                    continue;
                }

                int meshType = AddMesh(relativePath, mesh);
                _loadedFiles.Add(relativePath);
                _meshTypes.TryAdd(name, meshType);
                RegisterBlockAlias(name, relativePath, meshType);

                if (character && !_meshTypes.ContainsKey("npc"))
                {
                    _meshTypes["npc"] = meshType;
                    for (int partIndex = 0; partIndex < NpcParts.Length; partIndex++)
                    {
                        string part = NpcParts[partIndex];
                        EntityMeshAsset? partMesh = BuildNormalizedMesh(
                            "npc_" + part, model, part, normalizeCharacter: false);
                        if (partMesh is null || partMesh.Positions.Length < 3)
                            continue;

                        int partType = AddMesh(relativePath + "#" + part, partMesh);
                        _meshTypes["npc_" + part] = partType;
                    }
                }

                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_LOADED name={name} path={relativePath} " +
                    $"nodes={model.LogicalNodes.Count} meshes={model.LogicalMeshes.Count} " +
                    $"vertices={mesh.Positions.Length} baseColor=per-vertex renderer=entity-geometry-ssbo");
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Sim(
                    $"GLTF_MODEL_REJECTED name={name} path={relativePath} " +
                    $"error={exception.GetBaseException().Message} fallback=procedural");
            }
        }

        if (_loadedFiles.Count == 0)
        {
            TerrainDiagnostics.Sim(
                $"GLTF_ASSETS_NONE path={directory} fallback=procedural-meshes");
        }
        else
        {
            TerrainDiagnostics.Sim(
                $"GLTF_ASSETS_LOADED count={_loadedFiles.Count} files=[{string.Join(",", _loadedFiles)}]");
        }

        return _loadedFiles.Count;
    }

    public bool TryGetMeshType(string name, out int meshType) =>
        _meshTypes.TryGetValue(name, out meshType);

    public bool TryGetMeshSize(string name, out Vector3 size)
    {
        if (_meshTypes.TryGetValue(name, out int meshType))
        {
            int assetIndex = meshType - BuiltInMeshCount;
            if ((uint)assetIndex < (uint)_meshAssets.Count)
            {
                size = _meshAssets[assetIndex].Size;
                return true;
            }
        }

        size = Vector3.Zero;
        return false;
    }

    public bool TryGetNpcPartMesh(
        string part,
        out int meshType,
        out Vector3 sourceSize)
    {
        if (_meshTypes.TryGetValue("npc_" + part, out meshType))
        {
            int assetIndex = meshType - BuiltInMeshCount;
            if ((uint)assetIndex < (uint)_meshAssets.Count)
            {
                sourceSize = _meshAssets[assetIndex].Size;
                return true;
            }
        }

        meshType = 0;
        sourceSize = Vector3.Zero;
        return false;
    }

    public int GetMeshTypeForBlock(GridBlockType type)
    {
        if (type is GridBlockType.Wedge or GridBlockType.ArmorWedge)
            return (int)BlueprintPrimitive.Wedge;

        string assetName = type switch
        {
            GridBlockType.ArmorBlock => "block_armor",
            GridBlockType.Cockpit or GridBlockType.CockpitGlass => "cockpit",
            GridBlockType.Thruster => "block_thruster",
            GridBlockType.Reactor or GridBlockType.ReactorCore => "block_reactor",
            GridBlockType.Storage or GridBlockType.CargoRack => "block_storage",
            GridBlockType.InteriorConsole => "turret_single",
            _ => string.Empty
        };
        return assetName.Length > 0 && _meshTypes.TryGetValue(assetName, out int meshType)
            ? meshType
            : (int)BlueprintPrimitive.Box;
    }

    private int AddMesh(string name, EntityMeshAsset mesh)
    {
        int type = BuiltInMeshCount + _meshAssets.Count;
        _meshAssets.Add(mesh);
        _meshTypes.TryAdd(name, type);
        return type;
    }

    private void RegisterBlockAlias(string name, string relativePath, int meshType)
    {
        if (relativePath.StartsWith("blocky-characters/", StringComparison.OrdinalIgnoreCase) &&
            name == "character-a")
            _meshTypes.TryAdd("npc", meshType);

        if (relativePath.StartsWith("space/", StringComparison.OrdinalIgnoreCase))
        {
            switch (name)
            {
                case "structure":
                    _meshTypes.TryAdd("block_armor", meshType);
                    break;
                case "rocket_basea":
                    _meshTypes.TryAdd("block_thruster", meshType);
                    break;
                case "machine_generator":
                    _meshTypes.TryAdd("block_reactor", meshType);
                    break;
                case "turret_single":
                    _meshTypes.TryAdd("cockpit", meshType);
                    break;
            }
        }

        if (relativePath.StartsWith("space-station/", StringComparison.OrdinalIgnoreCase) &&
            name == "container")
            _meshTypes.TryAdd("block_storage", meshType);

        if (relativePath.StartsWith("cesium/", StringComparison.OrdinalIgnoreCase) &&
            name == "cesiumdrone")
            _meshTypes.TryAdd("worker_drone", meshType);
    }

    private static EntityPbrMaterial ImportPbrMaterial(Material? material)
    {
        if (material is null)
            return EntityPbrMaterial.Default;

        static byte[]? CopyTexture(MaterialChannel? channel)
        {
            if (!channel.HasValue)
                return null;

            try
            {
                var image = channel.Value.Texture?.PrimaryImage;
                if (image is null)
                    return null;
                var content = image.Content.Content;
                return content.IsEmpty ? null : content.ToArray();
            }
            catch
            {
                return null;
            }
        }

        static float ReadFactor(MaterialChannel? channel, string name, float fallback)
        {
            if (!channel.HasValue)
                return fallback;
            try { return channel.Value.GetFactor(name); }
            catch { return fallback; }
        }

        MaterialChannel? metallicRoughness = material.FindChannel("MetallicRoughness");
        MaterialChannel? normal = material.FindChannel("Normal");
        MaterialChannel? emissive = material.FindChannel("Emissive");
        Vector3 emissiveFactor = Vector3.Zero;
        if (emissive.HasValue)
        {
            try
            {
                Vector4 value = emissive.Value.Color;
                emissiveFactor = new Vector3(value.X, value.Y, value.Z);
            }
            catch
            {
                emissiveFactor = Vector3.Zero;
            }
        }

        return new EntityPbrMaterial(
            ReadFactor(metallicRoughness, "MetallicFactor", 1f),
            ReadFactor(metallicRoughness, "RoughnessFactor", 1f),
            ReadFactor(normal, "Scale", 1f),
            emissiveFactor,
            CopyTexture(material.FindChannel("BaseColor")),
            CopyTexture(normal),
            CopyTexture(metallicRoughness),
            CopyTexture(emissive));
    }

    private static bool IsCharacterPath(string relativePath) =>
        relativePath.StartsWith("blocky-characters/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith("mini-characters/", StringComparison.OrdinalIgnoreCase);

    private static string? ClassifyNpcPart(string nodeName)
    {
        string value = nodeName.ToLowerInvariant();
        if (value.Contains("armature"))
            return null;
        if (value.Contains("head") || value.Contains("helmet") || value.Contains("skull"))
            return "head";
        if (value.Contains("arm") || value.Contains("hand") || value.Contains("shoulder"))
            return "arm";
        if (value.Contains("leg") || value.Contains("foot") || value.Contains("knee"))
            return "leg";
        if (value.Contains("body") || value.Contains("torso") ||
            value.Contains("chest") || value.Contains("pelvis") || value.Contains("hip"))
            return "body";
        return null;
    }

    private static EntityMeshAsset? BuildNormalizedMesh(
        string name,
        ModelRoot model,
        string? partFilter,
        bool normalizeCharacter)
    {
        var positions = new List<Vector3>(4096);
        var normals = new List<Vector3>(4096);
        var colors = new List<Vector4>(4096);
        var textureCoordinates = new List<Vector2>(4096);
        EntityPbrMaterial? importedMaterial = null;
        bool reachedLimit = false;
        bool foundNodeMesh = false;
        bool matchedPartNode = false;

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
                var uvAccessor = primitive.GetVertexAccessor("TEXCOORD_0");
                var sourceTextureCoordinates = uvAccessor?.AsVector2Array();
                Vector4 baseColor = Vector4.One;
                MaterialChannel? baseColorChannel = primitive.Material?.FindChannel("BaseColor");
                importedMaterial ??= ImportPbrMaterial(primitive.Material);
                if (baseColorChannel.HasValue)
                {
                    try { baseColor = baseColorChannel.Value.Color; }
                    catch { baseColor = Vector4.One; }
                }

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
                        if (sourceNormals is not null &&
                            (uint)sourceIndex < (uint)sourceNormals.Count)
                        {
                            Vector3 transformed = Vector3.TransformNormal(
                                sourceNormals[sourceIndex], normalMatrix);
                            if (transformed.LengthSquared() > 1e-10f)
                                normal = Vector3.Normalize(transformed);
                        }

                        Vector2 uv = sourceTextureCoordinates is not null &&
                                     (uint)sourceIndex < (uint)sourceTextureCoordinates.Count
                            ? sourceTextureCoordinates[sourceIndex]
                            : new Vector2(point.X, point.Z);
                        positions.Add(point);
                        normals.Add(normal);
                        colors.Add(baseColor);
                        textureCoordinates.Add(uv);
                    }
                }

                if (reachedLimit)
                    return;
            }
        }

        foreach (Node node in model.LogicalNodes)
        {
            if (node.Mesh is not Mesh mesh)
                continue;
            foundNodeMesh = true;

            if (partFilter is not null)
            {
                // Arm/leg nodes often exist as left and right siblings. Import one
                // canonical limb mesh and place instances at both gait endpoints.
                if (matchedPartNode ||
                    !string.Equals(
                        ClassifyNpcPart(node.Name ?? string.Empty),
                        partFilter,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                matchedPartNode = true;
            }

            AppendMesh(mesh, node.WorldMatrix);
            if (reachedLimit)
                break;
        }

        if (partFilter is not null && !matchedPartNode)
            return null;

        if (partFilter is null && !foundNodeMesh)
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
        float sourceExtent = normalizeCharacter
            ? size.Y
            : MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        if (!float.IsFinite(sourceExtent) || sourceExtent < 1e-5f)
            return null;

        float targetExtent = normalizeCharacter ? 1.8f : name switch
        {
            "npc_head" => 0.30f,
            "npc_body" => 0.72f,
            "npc_arm" => 0.58f,
            "npc_leg" => 0.68f,
            _ => 2f
        };
        float scale = targetExtent / sourceExtent;
        Vector3 pivot = normalizeCharacter
            ? new Vector3((min.X + max.X) * 0.5f, min.Y, (min.Z + max.Z) * 0.5f)
            : (min + max) * 0.5f;

        var normalizedPositions = new Vector3[positions.Count];
        var normalizedNormals = new Vector3[normals.Count];
        var normalizedColors = colors.ToArray();
        var normalizedTextureCoordinates = textureCoordinates.ToArray();
        for (int i = 0; i < positions.Count; i++)
        {
            normalizedPositions[i] = (positions[i] - pivot) * scale;
            Vector3 normal = normals[i];
            normalizedNormals[i] = normal.LengthSquared() > 1e-10f
                ? Vector3.Normalize(normal)
                : Vector3.UnitY;
        }

        return new EntityMeshAsset(
            name,
            normalizedPositions,
            normalizedNormals,
            normalizedColors,
            normalizedTextureCoordinates,
            importedMaterial ?? EntityPbrMaterial.Default,
            size * scale);
    }
}
