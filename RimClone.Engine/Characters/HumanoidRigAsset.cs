using System.Buffers.Binary;
using System.Net.Http;
using System.Numerics;
using System.Runtime.InteropServices;
using RimClone.Engine.Diagnostics;
using SharpGLTF.Schema2;

namespace RimClone.Engine.Characters;

internal enum HumanoidBone : byte
{
    Hips,
    Spine,
    Spine1,
    Spine2,
    Neck,
    Head,
    LeftShoulder,
    RightShoulder,
    LeftArm,
    RightArm,
    LeftForeArm,
    RightForeArm,
    LeftHand,
    RightHand,
    LeftUpLeg,
    RightUpLeg,
    LeftLeg,
    RightLeg,
    LeftFoot,
    RightFoot,
    LeftToeBase,
    RightToeBase,
    Count
}

internal enum HumanoidAnatomicalZone : byte
{
    Head,
    Torso,
    Arms,
    Hands,
    Legs,
    Feet
}

internal enum HumanoidClipId : byte
{
    Idle,
    Walk,
    Run,
    SneakPose
}

[StructLayout(LayoutKind.Explicit, Size = 112)]
internal struct HumanoidSkinVertex
{
    [FieldOffset(0)] public Vector3 Position;
    [FieldOffset(16)] public Vector3 Normal;
    [FieldOffset(32)] public Vector2 TexCoord;
    [FieldOffset(40)] public float BodyPartId;
    [FieldOffset(44)] public float GeometryLayer;
    [FieldOffset(48)] public Vector4 BaseColor;
    [FieldOffset(64)] public Vector4 JointIndices;
    [FieldOffset(80)] public Vector4 JointWeights;
    [FieldOffset(96)] public Vector4 Material;

    public HumanoidSkinVertex(
        Vector3 position,
        Vector3 normal,
        Vector2 texCoord,
        Vector4 baseColor,
        Vector4 jointIndices,
        Vector4 jointWeights,
        Vector4 material)
    {
        Position = position;
        Normal = normal;
        TexCoord = texCoord;
        BodyPartId = 0f;
        GeometryLayer = 0f;
        BaseColor = baseColor;
        JointIndices = jointIndices;
        JointWeights = jointWeights;
        Material = material;
    }
}

internal readonly record struct HumanoidAnimationClipInfo(
    int Index,
    string Name,
    float Duration,
    int ChannelCount);

internal readonly record struct HumanoidJointInfo(
    string Name,
    HumanoidBone Bone,
    int NodeIndex,
    int ParentJointIndex,
    Matrix4x4 InverseBindMatrix);

internal sealed class HumanoidRigNode
{
    public required string Name;
    public required int ParentIndex;
    public required Vector3 BaseScale;
    public required Quaternion BaseRotation;
    public required Vector3 BaseTranslation;
}

internal sealed class ScaledVector3CurveSampler : SharpGLTF.Animations.ICurveSampler<Vector3>
{
    private readonly SharpGLTF.Animations.ICurveSampler<Vector3> _source;
    private readonly float _scale;
    private readonly Vector3 _offset;

    public ScaledVector3CurveSampler(
        SharpGLTF.Animations.ICurveSampler<Vector3> source,
        float scale,
        Vector3 offset)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _scale = scale;
        _offset = offset;
    }

    public Vector3 GetPoint(float time) =>
        _source.GetPoint(time) * _scale + _offset;
}

internal sealed class HumanoidNodeAnimationTrack
{
    public SharpGLTF.Animations.ICurveSampler<Vector3>? Scale;
    public SharpGLTF.Animations.ICurveSampler<Quaternion>? Rotation;
    public SharpGLTF.Animations.ICurveSampler<Vector3>? Translation;
}

internal sealed class RetargetedQuaternionCurveSampler : SharpGLTF.Animations.ICurveSampler<Quaternion>
{
    private readonly SharpGLTF.Animations.ICurveSampler<Quaternion> _source;
    private readonly Quaternion _donorBindRotation;
    private readonly Quaternion _targetBindRotation;

    public RetargetedQuaternionCurveSampler(
        SharpGLTF.Animations.ICurveSampler<Quaternion> source,
        Quaternion donorBindRotation,
        Quaternion targetBindRotation)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _donorBindRotation = Quaternion.Normalize(donorBindRotation);
        _targetBindRotation = Quaternion.Normalize(targetBindRotation);
    }

    public Quaternion GetPoint(float time)
    {
        Quaternion donorAnimated = _source.GetPoint(time);
        if (donorAnimated.LengthSquared() < 1e-10f)
            return _targetBindRotation;

        Quaternion delta = Quaternion.Normalize(
            Quaternion.Inverse(_donorBindRotation) * Quaternion.Normalize(donorAnimated));
        return Quaternion.Normalize(_targetBindRotation * delta);
    }
}

internal readonly record struct HumanoidAnimationBlend(
    float IdleTime,
    float WalkTime,
    float RunTime,
    float IdleWeight,
    float WalkWeight,
    float RunWeight)
{
    public static HumanoidAnimationBlend Idle => new(0f, 0f, 0f, 1f, 0f, 0f);
}

internal sealed class HumanoidAnimationClip
{
    public required HumanoidAnimationClipInfo Info;
    public required HumanoidNodeAnimationTrack?[] NodeTracks;
}

internal sealed class HumanoidRigAsset
{
    public const int MaximumJointCount = 128;
    public const float StandardizedHeightMeters = 1.80f;

    // The 17 joints required by the gait, IK, posture and look solvers.
    // SS3D shoulder and toe joints are mapped too, but are auxiliary to this
    // core deformation contract.
    private static readonly HumanoidBone[] RequiredCoreBones =
    [
        HumanoidBone.Hips,
        HumanoidBone.Spine,
        HumanoidBone.Spine2,
        HumanoidBone.Neck,
        HumanoidBone.Head,
        HumanoidBone.LeftArm,
        HumanoidBone.RightArm,
        HumanoidBone.LeftForeArm,
        HumanoidBone.RightForeArm,
        HumanoidBone.LeftHand,
        HumanoidBone.RightHand,
        HumanoidBone.LeftUpLeg,
        HumanoidBone.RightUpLeg,
        HumanoidBone.LeftLeg,
        HumanoidBone.RightLeg,
        HumanoidBone.LeftFoot,
        HumanoidBone.RightFoot
    ];

    private readonly Dictionary<HumanoidBone, int> _boneIndices;
    private readonly Dictionary<string, int> _clipIndices;
    private readonly int[] _standardClipIndices;
    private readonly int[] _jointNodeIndices;
    private readonly HumanoidBone[] _jointBones;
    private readonly HumanoidJointInfo[] _jointInfo;
    private readonly HumanoidRigNode[] _nodes;
    private readonly int[] _nodeEvaluationOrder;
    private readonly Matrix4x4[] _bindPoseNodeWorldMatrices;
    private readonly Matrix4x4[] _inverseBindMatrices;
    private readonly Matrix4x4 _inverseBindRootWorld;
    private readonly HumanoidAnimationClip[] _clips;

    public string SourcePath { get; }
    public HumanoidSkinVertex[] Vertices { get; }
    public uint[] Indices { get; }
    public HumanoidAnatomicalZone[] TriangleZones { get; }
    public HumanoidBodyPartRange[] BodyPartRanges { get; }
    public string[] JointNames { get; }
    public IReadOnlyList<HumanoidJointInfo> Joints { get; }
    public int JointCount => JointNames.Length;
    public int VertexCount => Vertices.Length;
    public int TriangleCount => BodyIndexCount / 3;
    public float SourceHeight { get; }
    public float BindPoseMinY { get; }
    public int BodyIndexCount { get; }
    public int WardrobeFirstIndex { get; }
    public int WardrobeIndexCount { get; }
    public int SkinnedMeshNodeCount { get; }
    public IReadOnlyList<HumanoidAnimationClipInfo> Animations { get; }

    private HumanoidRigAsset(
        string sourcePath,
        HumanoidSkinVertex[] vertices,
        uint[] indices,
        HumanoidAnatomicalZone[] triangleZones,
        HumanoidBodyPartRange[] bodyPartRanges,
        string[] jointNames,
        HumanoidRigNode[] nodes,
        int[] nodeEvaluationOrder,
        int[] jointNodeIndices,
        Matrix4x4[] inverseBindMatrices,
        Matrix4x4 inverseBindRootWorld,
        HumanoidAnimationClip[] clips,
        float sourceHeight,
        float bindPoseMinY,
        int bodyIndexCount,
        int wardrobeFirstIndex,
        int wardrobeIndexCount,
        int skinnedMeshNodeCount)
    {
        SourcePath = sourcePath;
        Vertices = vertices;
        Indices = indices;
        TriangleZones = triangleZones;
        BodyPartRanges = bodyPartRanges;
        JointNames = jointNames;
        _nodes = nodes;
        _nodeEvaluationOrder = nodeEvaluationOrder;
        _bindPoseNodeWorldMatrices = BuildBindPoseNodeWorldMatrices(nodes, nodeEvaluationOrder);
        _jointNodeIndices = jointNodeIndices;
        _inverseBindMatrices = inverseBindMatrices;
        _inverseBindRootWorld = inverseBindRootWorld;
        _clips = clips;
        SourceHeight = sourceHeight;
        BindPoseMinY = bindPoseMinY;
        BodyIndexCount = bodyIndexCount;
        WardrobeFirstIndex = wardrobeFirstIndex;
        WardrobeIndexCount = wardrobeIndexCount;
        SkinnedMeshNodeCount = skinnedMeshNodeCount;

        _jointBones = new HumanoidBone[jointNames.Length];
        _jointInfo = new HumanoidJointInfo[jointNames.Length];
        _boneIndices = new Dictionary<HumanoidBone, int>();
        var nodeToJoint = new int[nodes.Length];
        Array.Fill(nodeToJoint, -1);
        for (int i = 0; i < jointNodeIndices.Length; i++)
            nodeToJoint[jointNodeIndices[i]] = i;

        for (int i = 0; i < jointNames.Length; i++)
        {
            HumanoidBone bone = ResolveBone(jointNames[i]);
            _jointBones[i] = bone;
            if (bone != HumanoidBone.Count)
                _boneIndices.TryAdd(bone, i);

            int parentNode = nodes[jointNodeIndices[i]].ParentIndex;
            int parentJoint = -1;
            while (parentNode >= 0)
            {
                if (nodeToJoint[parentNode] >= 0)
                {
                    parentJoint = nodeToJoint[parentNode];
                    break;
                }
                parentNode = nodes[parentNode].ParentIndex;
            }

            _jointInfo[i] = new HumanoidJointInfo(
                jointNames[i], bone, jointNodeIndices[i], parentJoint, inverseBindMatrices[i]);
        }
        Joints = Array.AsReadOnly(_jointInfo);

        _clipIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _standardClipIndices = new int[4];
        Array.Fill(_standardClipIndices, -1);
        var clipInfo = new HumanoidAnimationClipInfo[clips.Length];
        for (int i = 0; i < clips.Length; i++)
        {
            clipInfo[i] = clips[i].Info;
            string normalizedName = NormalizeClipName(clips[i].Info.Name);
            _clipIndices.TryAdd(normalizedName, i);
            int standardIndex = normalizedName switch
            {
                "idle" => (int)HumanoidClipId.Idle,
                "walk" => (int)HumanoidClipId.Walk,
                "run" => (int)HumanoidClipId.Run,
                "sneakpose" => (int)HumanoidClipId.SneakPose,
                _ => -1
            };
            if (standardIndex >= 0 && _standardClipIndices[standardIndex] < 0)
                _standardClipIndices[standardIndex] = i;
        }
        Animations = Array.AsReadOnly(clipInfo);
    }

    public static HumanoidRigAsset? TryLoad(string path, string? clipsPath = null)
    {
        if (!File.Exists(path))
        {
            TerrainDiagnostics.Sim($"[UNIT] RIG_NOT_FOUND path={path}");
            return null;
        }

        try
        {
            HumanoidRigAsset rig = Load(path, clipsPath);
            rig.LogBoneMapping();
            TerrainDiagnostics.Sim(
                $"[UNIT] RIG_STANDARDIZED height={rig.SourceHeight:0.00}m " +
                $"minY={rig.BindPoseMinY:0.00}m maxY={rig.BindPoseMinY + rig.SourceHeight:0.00}m " +
                $"wardrobeMaxOffset={WardrobeSystem.MaximumShellOffsetMeters:0.000}m");
            string zones = string.Join(
                ",",
                Enum.GetValues<HumanoidAnatomicalZone>().Select(zone =>
                    $"{zone}:{rig.TriangleZones.Count(value => value == zone)}"));
            string clips = string.Join(
                ",",
                rig.Animations.Select(clip => $"{clip.Name}:{clip.Duration:0.###}s"));
            TerrainDiagnostics.Sim(
                $"[UNIT] RIG_LOADED file={Path.GetFileName(path)} " +
                $"meshNodes={rig.SkinnedMeshNodeCount} vertices={rig.VertexCount} " +
                $"triangles={rig.TriangleCount} joints={rig.JointCount} " +
                $"clips=[{clips}] zones=[{zones}]");
            return rig;
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Sim(
                $"[UNIT] RIG_LOAD_FAILED path={path} error={exception.GetBaseException().Message}");
            return null;
        }
    }


    private void LogBoneMapping()
    {
        var missing = new List<string>(RequiredCoreBones.Length);
        int mapped = 0;
        foreach (HumanoidBone bone in RequiredCoreBones)
        {
            if (_boneIndices.ContainsKey(bone))
                mapped++;
            else
                missing.Add(bone.ToString());
        }

        string recognized = string.Join(
            ",",
            _jointInfo
                .Where(joint => joint.Bone != HumanoidBone.Count)
                .Select(joint => $"{joint.Name}:{joint.Bone}"));
        TerrainDiagnostics.Sim(
            $"[UNIT] RIG_BONES_MAPPED mapped={mapped}/{RequiredCoreBones.Length} " +
            $"missing=[{string.Join(",", missing)}] bones=[{recognized}]");
    }

    private const string SoldierAnimationUri =
        "https://raw.githubusercontent.com/mrdoob/three.js/dev/examples/models/gltf/Soldier.glb";
    private const string XbotAnimationUri =
        "https://raw.githubusercontent.com/mrdoob/three.js/dev/examples/models/gltf/Xbot.glb";

    private static readonly HttpClient OptionalRigHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    /// <summary>
    /// The SS3D model is always loaded from its own path and is never replaced.
    /// Only the separate animation donor file may be downloaded.
    /// </summary>
    public static async Task<HumanoidRigAsset?> LoadOptionalAsync(
        string rigPath,
        string clipsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rigPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(clipsPath);
        rigPath = Path.GetFullPath(rigPath);
        clipsPath = Path.GetFullPath(clipsPath);

        if (!File.Exists(rigPath))
        {
            TerrainDiagnostics.Sim(
                $"[UNIT] RIG_NOT_FOUND path={rigPath}; target model is read-only and will not be downloaded over.");
            return null;
        }

        bool clipsAvailable = await EnsureAnimationDonorAsync(clipsPath).ConfigureAwait(false);
        return await Task.Run(() => TryLoad(rigPath, clipsAvailable ? clipsPath : null))
            .ConfigureAwait(false);
    }

    private static async Task<bool> EnsureAnimationDonorAsync(string clipsPath)
    {
        if (File.Exists(clipsPath))
            return true;

        string? directory = Path.GetDirectoryName(clipsPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath = clipsPath + ".download";
        string[] sources = [SoldierAnimationUri, XbotAnimationUri];

        foreach (string source in sources)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                byte[] bytes = await OptionalRigHttpClient.GetByteArrayAsync(
                    source, timeout.Token).ConfigureAwait(false);

                if (bytes.Length < 12 ||
                    bytes[0] != 0x67 || bytes[1] != 0x6C ||
                    bytes[2] != 0x54 || bytes[3] != 0x46 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)) != 2 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4)) != (uint)bytes.Length)
                    throw new InvalidDataException("Animation donor is not a valid GLB 2.0 file.");

                await File.WriteAllBytesAsync(temporaryPath, bytes).ConfigureAwait(false);
                try
                {
                    File.Move(temporaryPath, clipsPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(clipsPath))
                {
                    File.Delete(temporaryPath);
                }

                TerrainDiagnostics.Sim(
                    $"[UNIT] ANIMATION_DONOR_READY file={Path.GetFileName(clipsPath)} " +
                    $"bytes={bytes.Length} source={new Uri(source).Segments[^1]}");
                return File.Exists(clipsPath);
            }
            catch (Exception exception)
            {
                try
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
                catch { }

                TerrainDiagnostics.Sim(
                    $"[UNIT] ANIMATION_DONOR_DOWNLOAD_FAILED source={new Uri(source).Segments[^1]} " +
                    $"error={exception.GetBaseException().Message}");
            }
        }

        TerrainDiagnostics.Sim("[UNIT] ANIMATION_DONOR_UNAVAILABLE; bind pose remains available.");
        return false;
    }

    private static HumanoidRigAsset Load(string path, string? clipsPath)
    {
        ModelRoot model = ModelRoot.Load(path);
        Node[] allSkinnedMeshNodes = model.LogicalNodes
            .Where(node => node.Mesh is not null && node.Skin is not null)
            .ToArray();
        Node[] skinnedMeshNodes = allSkinnedMeshNodes
            .Where(node => string.Equals(
                node.Mesh!.Name,
                "Body - Human Complete",
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (skinnedMeshNodes.Length != 1)
            throw new InvalidDataException(
                "SS3D requires exactly one 'Body - Human Complete' skinned mesh; " +
                "found body=" + skinnedMeshNodes.Length +
                ", allSkinned=" + allSkinnedMeshNodes.Length + ".");

        TerrainDiagnostics.Sim(
            "[UNIT] RIG_MESH_FILTER selected=1 ignored=" +
            (allSkinnedMeshNodes.Length - 1) +
            " meshes=[Body - Human Complete]");

        Skin skin = skinnedMeshNodes[0].Skin!;
        for (int i = 1; i < skinnedMeshNodes.Length; i++)
        {
            if (!ReferenceEquals(skinnedMeshNodes[i].Skin, skin))
                throw new InvalidDataException(
                    $"Skinned mesh node '{skinnedMeshNodes[i].Name}' references a different Skin. " +
                    "A single shared joint palette is required for this rig asset.");
        }

        IReadOnlyList<Node> joints = skin.Joints;
        int jointCount = joints.Count;
        if (jointCount is < 1 or > MaximumJointCount)
            throw new InvalidDataException(
                $"Skin has {jointCount} joints; supported range is 1..{MaximumJointCount}.");

        var inverseBindMatrices = new Matrix4x4[jointCount];
        IReadOnlyList<Matrix4x4> sourceInverseBinds = skin.InverseBindMatrices;
        for (int i = 0; i < jointCount; i++)
        {
            Matrix4x4 inverseBind = i < sourceInverseBinds.Count
                ? sourceInverseBinds[i]
                : Matrix4x4.Identity;
            if (!IsFinite(inverseBind))
                throw new InvalidDataException($"Inverse bind matrix {i} contains a non-finite value.");
            inverseBindMatrices[i] = inverseBind;
        }

        Node rigRoot = skin.Skeleton ?? FindCommonAncestor(joints);
        if (!Matrix4x4.Invert(rigRoot.WorldMatrix, out Matrix4x4 inverseRootWorld))
            throw new InvalidDataException("The common skeleton root transform is singular.");

        for (int i = 0; i < joints.Count; i++)
        {
            Node? ancestor = joints[i];
            while (ancestor is not null && !ReferenceEquals(ancestor, rigRoot))
                ancestor = ancestor.VisualParent;
            if (ancestor is null)
                throw new InvalidDataException(
                    $"Skin.Skeleton '{rigRoot.Name}' is not an ancestor of joint '{joints[i].Name}'.");
        }

        BuildRigNodeHierarchy(
            rigRoot,
            joints,
            out HumanoidRigNode[] rigNodes,
            out int[] evaluationOrder,
            out int[] jointNodeIndices,
            out Dictionary<Node, int> nodeIndices);

        Matrix4x4[] bindPoseSkinMatrices = BuildBindPoseSkinMatrices(
            rigNodes,
            evaluationOrder,
            jointNodeIndices,
            inverseBindMatrices,
            inverseRootWorld);

        HumanoidBone[] jointBones = joints
            .Select(node => ResolveBone(node.Name ?? string.Empty))
            .ToArray();

        BuildGeometry(
            skinnedMeshNodes,
            jointCount,
            jointBones,
            bindPoseSkinMatrices,
            out HumanoidSkinVertex[] bodyVertices,
            out uint[] bodyIndices,
            out HumanoidAnatomicalZone[] zones,
            out HumanoidBodyPartRange[] bodyPartRanges,
            out float sourceHeight,
            out float bindPoseMinY);

        NormalizeRigToMeters(
            rigNodes,
            rigRoot,
            ref inverseRootWorld,
            inverseBindMatrices,
            bodyVertices,
            sourceHeight,
            bindPoseMinY,
            out float normalizeScale,
            out int sceneRootNodeIndex,
            out Vector3 rootTranslationOffset);
        Matrix4x4[] standardizedBindMatrices = BuildBindPoseSkinMatrices(
            rigNodes,
            evaluationOrder,
            jointNodeIndices,
            inverseBindMatrices,
            inverseRootWorld);
        MeasureBindPoseBounds(
            bodyVertices,
            standardizedBindMatrices,
            out Vector3 standardizedMinimum,
            out Vector3 standardizedMaximum);

        sourceHeight = standardizedMaximum.Y - standardizedMinimum.Y;
        bindPoseMinY = standardizedMinimum.Y;
        if (MathF.Abs(sourceHeight - StandardizedHeightMeters) > 0.005f ||
            MathF.Abs(bindPoseMinY) > 0.005f ||
            MathF.Abs(standardizedMaximum.Y - StandardizedHeightMeters) > 0.005f)
            throw new InvalidDataException(
                $"Metric rig validation failed: minY={bindPoseMinY:0.000}m " +
                $"maxY={standardizedMaximum.Y:0.000}m height={sourceHeight:0.000}m.");

        WardrobeGeometry wardrobe = WardrobeSystem.AppendShell(
            bodyVertices, bodyIndices, zones, sourceHeight);
        HumanoidSkinVertex[] vertices = wardrobe.Vertices;
        uint[] indices = wardrobe.Indices;

        if (vertices.Length == 0 || indices.Length == 0 || indices.Length % 3 != 0)
            throw new InvalidDataException("Skinned GLB produced no triangle geometry.");

        HumanoidAnimationClip[] clips = [];
        if (!string.IsNullOrWhiteSpace(clipsPath) && File.Exists(clipsPath))
        {
            try
            {
                ModelRoot donor = ModelRoot.Load(clipsPath);
                clips = BuildRetargetedAnimationClips(donor, rigNodes);
                TerrainDiagnostics.Sim(
                    $"[UNIT] ANIMATION_RETARGETED donor={Path.GetFileName(clipsPath)} " +
                    $"clips=[{string.Join(",", clips.Select(clip => clip.Info.Name))}]");
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Sim(
                    $"[UNIT] ANIMATION_RETARGET_FAILED file={Path.GetFileName(clipsPath)} " +
                    $"error={exception.GetBaseException().Message}; using bind pose.");
            }
        }
        return new HumanoidRigAsset(
            path,
            vertices,
            indices,
            zones,
            bodyPartRanges,
            joints.Select((node, index) => node.Name ?? $"joint_{index}").ToArray(),
            rigNodes,
            evaluationOrder,
            jointNodeIndices,
            inverseBindMatrices,
            inverseRootWorld,
            clips,
            sourceHeight,
            bindPoseMinY,
            wardrobe.BodyIndexCount,
            wardrobe.FirstIndex,
            wardrobe.IndexCount,
            skinnedMeshNodes.Length);
    }

    private static void NormalizeRigToMeters(
        HumanoidRigNode[] nodes,
        Node rigRoot,
        ref Matrix4x4 inverseRootWorld,
        Matrix4x4[] inverseBindMatrices,
        HumanoidSkinVertex[] vertices,
        float rawHeight,
        float rawMinY,
        out float normalizeScale,
        out int sceneRootNodeIndex,
        out Vector3 rootTranslationOffset)
    {
        if (!float.IsFinite(rawHeight) || rawHeight <= 1e-4f ||
            !float.IsFinite(rawMinY))
            throw new InvalidDataException("Source rig has invalid bind-pose bounds.");

        normalizeScale = StandardizedHeightMeters / rawHeight;
        if (!float.IsFinite(normalizeScale) || normalizeScale <= 0f)
            throw new InvalidDataException("Source rig produced an invalid metric normalization scale.");

        float normalizedMinY = rawMinY * normalizeScale;
        for (int i = 0; i < nodes.Length; i++)
            nodes[i].BaseTranslation *= normalizeScale;

        for (int i = 0; i < inverseBindMatrices.Length; i++)
        {
            Matrix4x4 matrix = inverseBindMatrices[i];
            matrix.M41 *= normalizeScale;
            matrix.M42 *= normalizeScale;
            matrix.M43 *= normalizeScale;
            inverseBindMatrices[i] = matrix;
        }

        inverseRootWorld.M41 *= normalizeScale;
        inverseRootWorld.M42 *= normalizeScale;
        inverseRootWorld.M43 *= normalizeScale;

        for (int i = 0; i < vertices.Length; i++)
        {
            HumanoidSkinVertex vertex = vertices[i];
            vertex.Position *= normalizeScale;
            vertices[i] = vertex;
        }

        // Move the highest scene ancestor by the corresponding world-space
        // vector. Keeping inverseRootWorld based on the unshifted source root
        // makes the final skin matrices land in a 0..1.80m local Y range.
        sceneRootNodeIndex = Array.FindIndex(nodes, static node => node.ParentIndex < 0);
        if (sceneRootNodeIndex < 0)
            throw new InvalidDataException("Rig hierarchy has no scene root.");

        rootTranslationOffset = Vector3.TransformNormal(
            new Vector3(0f, -normalizedMinY, 0f),
            rigRoot.WorldMatrix);
        if (!IsFinite(rootTranslationOffset))
            throw new InvalidDataException("Rig normalization produced a non-finite root offset.");

        nodes[sceneRootNodeIndex].BaseTranslation += rootTranslationOffset;
    }

    private static Matrix4x4[] BuildBindPoseNodeWorldMatrices(
        HumanoidRigNode[] nodes,
        ReadOnlySpan<int> evaluationOrder)
    {
        var nodeWorld = new Matrix4x4[nodes.Length];
        for (int i = 0; i < evaluationOrder.Length; i++)
        {
            int nodeIndex = evaluationOrder[i];
            HumanoidRigNode node = nodes[nodeIndex];
            Matrix4x4 local =
                Matrix4x4.CreateScale(node.BaseScale) *
                Matrix4x4.CreateFromQuaternion(node.BaseRotation) *
                Matrix4x4.CreateTranslation(node.BaseTranslation);
            nodeWorld[nodeIndex] = node.ParentIndex >= 0
                ? local * nodeWorld[node.ParentIndex]
                : local;
        }

        return nodeWorld;
    }

    private static Matrix4x4[] BuildBindPoseSkinMatrices(
        HumanoidRigNode[] nodes,
        ReadOnlySpan<int> evaluationOrder,
        ReadOnlySpan<int> jointNodeIndices,
        ReadOnlySpan<Matrix4x4> inverseBinds,
        Matrix4x4 inverseRootWorld)
    {
        var nodeWorld = new Matrix4x4[nodes.Length];
        for (int i = 0; i < evaluationOrder.Length; i++)
        {
            int nodeIndex = evaluationOrder[i];
            HumanoidRigNode node = nodes[nodeIndex];
            Matrix4x4 local =
                Matrix4x4.CreateScale(node.BaseScale) *
                Matrix4x4.CreateFromQuaternion(node.BaseRotation) *
                Matrix4x4.CreateTranslation(node.BaseTranslation);
            nodeWorld[nodeIndex] = node.ParentIndex >= 0
                ? local * nodeWorld[node.ParentIndex]
                : local;
        }

        var matrices = new Matrix4x4[jointNodeIndices.Length];
        for (int i = 0; i < matrices.Length; i++)
            matrices[i] = inverseBinds[i] *
                          nodeWorld[jointNodeIndices[i]] *
                          inverseRootWorld;
        return matrices;
    }

    private static Node FindCommonAncestor(IReadOnlyList<Node> joints)
    {
        if (joints.Count == 0)
            throw new InvalidDataException("Skin has no joints.");

        for (Node? candidate = joints[0]; candidate is not null; candidate = candidate.VisualParent)
        {
            bool containsAll = true;
            for (int i = 1; i < joints.Count; i++)
            {
                Node? ancestor = joints[i];
                while (ancestor is not null && !ReferenceEquals(ancestor, candidate))
                    ancestor = ancestor.VisualParent;
                if (ancestor is null)
                {
                    containsAll = false;
                    break;
                }
            }

            if (containsAll)
                return candidate;
        }

        throw new InvalidDataException("Skin joints do not have a common hierarchy root.");
    }

    private static void BuildRigNodeHierarchy(
        Node rigRoot,
        IReadOnlyList<Node> joints,
        out HumanoidRigNode[] rigNodes,
        out int[] evaluationOrder,
        out int[] jointNodeIndices,
        out Dictionary<Node, int> nodeIndices)
    {
        var relevant = new HashSet<Node>();
        for (int i = 0; i < joints.Count; i++)
        {
            Node? node = joints[i];
            while (node is not null)
            {
                relevant.Add(node);
                node = node.VisualParent;
            }
        }
        relevant.Add(rigRoot);

        Node[] orderedNodes = relevant
            .OrderBy(GetHierarchyDepth)
            .ThenBy(node => node.LogicalIndex)
            .ToArray();

        nodeIndices = new Dictionary<Node, int>(orderedNodes.Length);
        for (int i = 0; i < orderedNodes.Length; i++)
            nodeIndices.Add(orderedNodes[i], i);

        rigNodes = new HumanoidRigNode[orderedNodes.Length];
        evaluationOrder = new int[orderedNodes.Length];
        for (int i = 0; i < orderedNodes.Length; i++)
        {
            Node node = orderedNodes[i];
            int parentIndex = node.VisualParent is not null &&
                              nodeIndices.TryGetValue(node.VisualParent, out int parent)
                ? parent
                : -1;
            if (!Matrix4x4.Decompose(
                    node.LocalMatrix,
                    out Vector3 scale,
                    out Quaternion rotation,
                    out Vector3 translation))
                throw new InvalidDataException($"Could not decompose local transform for node '{node.Name}'.");

            rigNodes[i] = new HumanoidRigNode
            {
                Name = node.Name ?? $"node_{node.LogicalIndex}",
                ParentIndex = parentIndex,
                BaseScale = scale,
                BaseRotation = Quaternion.Normalize(rotation),
                BaseTranslation = translation
            };
            evaluationOrder[i] = i;
        }

        jointNodeIndices = new int[joints.Count];
        for (int i = 0; i < joints.Count; i++)
        {
            if (!nodeIndices.TryGetValue(joints[i], out jointNodeIndices[i]))
                throw new InvalidDataException($"Joint '{joints[i].Name}' is not in the skeleton hierarchy.");
        }
    }

    private static int GetHierarchyDepth(Node node)
    {
        int depth = 0;
        Node? parent = node.VisualParent;
        while (parent is not null && depth < 1024)
        {
            depth++;
            parent = parent.VisualParent;
        }
        return depth;
    }

    private static HumanoidAnimationClip[] BuildRetargetedAnimationClips(
        ModelRoot donor,
        HumanoidRigNode[] targetNodes)
    {
        var targetNodeByBone = new int[(int)HumanoidBone.Count];
        Array.Fill(targetNodeByBone, -1);
        for (int i = 0; i < targetNodes.Length; i++)
        {
            HumanoidBone bone = ResolveBone(targetNodes[i].Name);
            if (bone != HumanoidBone.Count &&
                targetNodeByBone[(int)bone] < 0 &&
                Array.IndexOf(RequiredCoreBones, bone) >= 0)
                targetNodeByBone[(int)bone] = i;
        }

        var result = new List<HumanoidAnimationClip>(3);
        foreach (Animation animation in donor.LogicalAnimations)
        {
            string normalizedName = NormalizeClipName(animation.Name ?? string.Empty);
            if (normalizedName is not ("idle" or "walk" or "run") ||
                animation.Channels.Count == 0)
                continue;

            var tracks = new HumanoidNodeAnimationTrack?[targetNodes.Length];
            int boundChannels = 0;
            foreach (AnimationChannel channel in animation.Channels)
            {
                Node? donorNode = channel.TargetNode;
                if (donorNode is null)
                    continue;

                HumanoidBone bone = ResolveBone(donorNode.Name ?? string.Empty);
                if (bone == HumanoidBone.Count)
                    continue;

                int targetNodeIndex = targetNodeByBone[(int)bone];
                if (targetNodeIndex < 0)
                    continue;

                var rotationSampler = channel.GetRotationSampler();
                if (rotationSampler is null)
                    continue;

                if (!Matrix4x4.Decompose(
                        donorNode.LocalMatrix,
                        out _,
                        out Quaternion donorBindRotation,
                        out _))
                    continue;

                SharpGLTF.Animations.ICurveSampler<Quaternion> source =
                    rotationSampler.CreateCurveSampler(isolateMemory: true);
                HumanoidNodeAnimationTrack? track = tracks[targetNodeIndex];
                if (track is null)
                {
                    track = new HumanoidNodeAnimationTrack();
                    tracks[targetNodeIndex] = track;
                }

                track.Rotation = new RetargetedQuaternionCurveSampler(
                    source,
                    donorBindRotation,
                    targetNodes[targetNodeIndex].BaseRotation);
                boundChannels++;
            }

            float duration = animation.Duration;
            if (boundChannels == 0 || !float.IsFinite(duration) || duration <= 0f)
                continue;

            string clipName = normalizedName switch
            {
                "idle" => "Idle",
                "walk" => "Walk",
                "run" => "Run",
                _ => normalizedName
            };
            result.Add(new HumanoidAnimationClip
            {
                Info = new HumanoidAnimationClipInfo(
                    result.Count, clipName, duration, boundChannels),
                NodeTracks = tracks
            });
        }

        return result.ToArray();
    }

    private static void BuildGeometry(
        IReadOnlyList<Node> skinnedMeshNodes,
        int jointCount,
        ReadOnlySpan<HumanoidBone> jointBones,
        ReadOnlySpan<Matrix4x4> bindPoseSkinMatrices,
        out HumanoidSkinVertex[] vertices,
        out uint[] indices,
        out HumanoidAnatomicalZone[] triangleZones,
        out HumanoidBodyPartRange[] bodyPartRanges,
        out float sourceHeight,
        out float bindPoseMinY)
    {
        var vertexList = new List<HumanoidSkinVertex>(8192);
        var indexList = new List<uint>(12288);
        var zoneList = new List<HumanoidAnatomicalZone>(4096);
        Vector3 minimum = new(float.PositiveInfinity);
        Vector3 maximum = new(float.NegativeInfinity);

        foreach (Node meshNode in skinnedMeshNodes)
        {
            Mesh mesh = meshNode.Mesh!;
            foreach (MeshPrimitive primitive in mesh.Primitives)
            {
                var positionAccessor = primitive.GetVertexAccessor("POSITION");
                var jointAccessor = primitive.GetVertexAccessor("JOINTS_0");
                var weightAccessor = primitive.GetVertexAccessor("WEIGHTS_0");
                if (positionAccessor is null || jointAccessor is null || weightAccessor is null)
                    continue;

                var sourcePositions = positionAccessor.AsVector3Array();
                var sourceJoints = jointAccessor.AsVector4Array();
                var sourceWeights = weightAccessor.AsVector4Array();
                var sourceNormals = primitive.GetVertexAccessor("NORMAL")?.AsVector3Array();
                var sourceUvs = primitive.GetVertexAccessor("TEXCOORD_0")?.AsVector2Array();

                if (sourcePositions.Count == 0 ||
                    sourceJoints.Count != sourcePositions.Count ||
                    sourceWeights.Count != sourcePositions.Count)
                    throw new InvalidDataException(
                        $"Mesh '{mesh.Name}' has an invalid POSITION/JOINTS_0/WEIGHTS_0 layout.");

                string materialName = primitive.Material?.Name ?? string.Empty;
                Vector4 baseColor = Vector4.One;
                Vector4 material = new(0f, 0.02f, 0.76f, 0f);
                if (materialName.Contains("Beta_Surface", StringComparison.OrdinalIgnoreCase))
                {
                    baseColor = new Vector4(0.20f, 0.25f, 0.16f, 1f);
                    material = new Vector4(0f, 0.14f, 0.80f, 0f);
                }
                else if (materialName.Contains("Beta_Joints", StringComparison.OrdinalIgnoreCase))
                {
                    baseColor = new Vector4(0.10f, 0.12f, 0.14f, 1f);
                    material = new Vector4(0f, 0.82f, 0.27f, 0f);
                }

                MaterialChannel? baseColorChannel = primitive.Material?.FindChannel("BaseColor");
                if (baseColorChannel.HasValue)
                {
                    try { baseColor = baseColorChannel.Value.Color; }
                    catch { baseColor = Vector4.One; }
                }
                if (materialName.Contains("Beta_Surface", StringComparison.OrdinalIgnoreCase))
                    baseColor = new Vector4(0.20f, 0.25f, 0.16f, 1f);
                else if (materialName.Contains("Beta_Joints", StringComparison.OrdinalIgnoreCase))
                    baseColor = new Vector4(0.10f, 0.12f, 0.14f, 1f);

                int vertexBase = vertexList.Count;
                var normalSums = sourceNormals is null ? new Vector3[sourcePositions.Count] : null;
                for (int vertexIndex = 0; vertexIndex < sourcePositions.Count; vertexIndex++)
                {
                    Vector3 position = sourcePositions[vertexIndex];
                    if (!IsFinite(position))
                        throw new InvalidDataException($"Mesh '{mesh.Name}' vertex {vertexIndex} is non-finite.");

                    Vector4 jointIndices = sourceJoints[vertexIndex];
                    Vector4 jointWeights = sourceWeights[vertexIndex];
                    NormalizeInfluences(ref jointIndices, ref jointWeights, jointCount);

                    Vector3 normal = sourceNormals is not null &&
                                     vertexIndex < sourceNormals.Count &&
                                     IsFinite(sourceNormals[vertexIndex]) &&
                                     sourceNormals[vertexIndex].LengthSquared() > 1e-12f
                        ? Vector3.Normalize(sourceNormals[vertexIndex])
                        : Vector3.Zero;
                    Vector2 uv = sourceUvs is not null && vertexIndex < sourceUvs.Count
                        ? sourceUvs[vertexIndex]
                        : Vector2.Zero;

                    Vector3 bindPosition = TransformBindPose(
                        position, jointIndices, jointWeights, bindPoseSkinMatrices);
                    minimum = Vector3.Min(minimum, bindPosition);
                    maximum = Vector3.Max(maximum, bindPosition);

                    vertexList.Add(new HumanoidSkinVertex(
                        position, normal, uv, baseColor, jointIndices, jointWeights, material));
                }

                foreach ((int A, int B, int C) triangle in primitive.GetTriangleIndices())
                {
                    if ((uint)triangle.A >= (uint)sourcePositions.Count ||
                        (uint)triangle.B >= (uint)sourcePositions.Count ||
                        (uint)triangle.C >= (uint)sourcePositions.Count)
                        continue;

                    Vector3 face = Vector3.Cross(
                        sourcePositions[triangle.B] - sourcePositions[triangle.A],
                        sourcePositions[triangle.C] - sourcePositions[triangle.A]);
                    if (!IsFinite(face) || face.LengthSquared() < 1e-12f)
                        continue;

                    if (normalSums is not null)
                    {
                        normalSums[triangle.A] += face;
                        normalSums[triangle.B] += face;
                        normalSums[triangle.C] += face;
                    }

                    indexList.Add(checked((uint)(vertexBase + triangle.A)));
                    indexList.Add(checked((uint)(vertexBase + triangle.B)));
                    indexList.Add(checked((uint)(vertexBase + triangle.C)));
                    zoneList.Add(ClassifyTriangle(
                        vertexList[vertexBase + triangle.A],
                        vertexList[vertexBase + triangle.B],
                        vertexList[vertexBase + triangle.C],
                        jointBones));
                }

                if (normalSums is not null)
                {
                    for (int i = 0; i < normalSums.Length; i++)
                    {
                        if (normalSums[i].LengthSquared() < 1e-12f)
                            continue;
                        HumanoidSkinVertex vertex = vertexList[vertexBase + i];
                        vertex.Normal = Vector3.Normalize(normalSums[i]);
                        vertexList[vertexBase + i] = vertex;
                    }
                }
            }
        }

        bindPoseMinY = vertexList.Count == 0 ? 0f : minimum.Y;
        sourceHeight = vertexList.Count == 0 ? 0f : maximum.Y - minimum.Y;
        if (!float.IsFinite(sourceHeight) || sourceHeight <= 1e-4f)
            throw new InvalidDataException("Bind-pose skinned mesh has an invalid height.");

        // Pack triangles into eight contiguous intervals. A vertex is copied
        // per triangle so all three corners carry one unambiguous anatomical id.
        var partTriangles = new List<int>[(int)HumanoidBodyPart.Count];
        for (int part = 0; part < partTriangles.Length; part++)
            partTriangles[part] = new List<int>();
        for (int triangle = 0; triangle < zoneList.Count; triangle++)
        {
            int source = triangle * 3;
            HumanoidSkinVertex a = vertexList[checked((int)indexList[source])];
            HumanoidSkinVertex b = vertexList[checked((int)indexList[source + 1])];
            HumanoidSkinVertex c = vertexList[checked((int)indexList[source + 2])];
            HumanoidBodyPart part = ClassifyBodyPart(a, b, c, jointBones);
            partTriangles[(int)part].Add(triangle);
        }

        vertices = new HumanoidSkinVertex[indexList.Count];
        indices = new uint[indexList.Count];
        triangleZones = new HumanoidAnatomicalZone[zoneList.Count];
        bodyPartRanges = new HumanoidBodyPartRange[(int)HumanoidBodyPart.Count];
        int cursor = 0;
        for (int part = 0; part < partTriangles.Length; part++)
        {
            int firstIndex = cursor;
            List<int> triangles = partTriangles[part];
            for (int i = 0; i < triangles.Count; i++)
            {
                int triangle = triangles[i];
                int source = triangle * 3;
                for (int corner = 0; corner < 3; corner++)
                {
                    HumanoidSkinVertex vertex =
                        vertexList[checked((int)indexList[source + corner])];
                    vertex.BodyPartId = part;
                    vertex.GeometryLayer = 0f;
                    vertices[cursor] = vertex;
                    indices[cursor] = checked((uint)cursor);
                    cursor++;
                }
                triangleZones[(cursor / 3) - 1] = zoneList[triangle];
            }

            bodyPartRanges[part] = new HumanoidBodyPartRange(
                firstIndex, cursor - firstIndex);
        }

    }

    private static void MeasureBindPoseBounds(
        ReadOnlySpan<HumanoidSkinVertex> vertices,
        ReadOnlySpan<Matrix4x4> bindPoseSkinMatrices,
        out Vector3 minimum,
        out Vector3 maximum)
    {
        minimum = new Vector3(float.PositiveInfinity);
        maximum = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < vertices.Length; i++)
        {
            HumanoidSkinVertex vertex = vertices[i];
            Vector3 position = TransformBindPose(
                vertex.Position,
                vertex.JointIndices,
                vertex.JointWeights,
                bindPoseSkinMatrices);
            if (!IsFinite(position))
                throw new InvalidDataException(
                    $"Normalized bind-pose vertex {i} is non-finite.");
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
        }

        if (vertices.Length == 0)
            throw new InvalidDataException("Normalized humanoid rig contains no vertices.");
    }

    private static Vector3 TransformBindPose(
        Vector3 position,
        Vector4 jointIndices,
        Vector4 jointWeights,
        ReadOnlySpan<Matrix4x4> skinMatrices)
    {
        Vector3 a = Vector3.Transform(position, skinMatrices[(int)jointIndices.X]);
        Vector3 b = Vector3.Transform(position, skinMatrices[(int)jointIndices.Y]);
        Vector3 c = Vector3.Transform(position, skinMatrices[(int)jointIndices.Z]);
        Vector3 d = Vector3.Transform(position, skinMatrices[(int)jointIndices.W]);
        return a * jointWeights.X + b * jointWeights.Y +
               c * jointWeights.Z + d * jointWeights.W;
    }

    private static HumanoidAnatomicalZone ClassifyTriangle(
        in HumanoidSkinVertex a,
        in HumanoidSkinVertex b,
        in HumanoidSkinVertex c,
        ReadOnlySpan<HumanoidBone> jointBones)
    {
        Span<float> zoneWeights = stackalloc float[6];
        zoneWeights.Clear();
        AccumulateZones(a.JointIndices, a.JointWeights, zoneWeights, jointBones);
        AccumulateZones(b.JointIndices, b.JointWeights, zoneWeights, jointBones);
        AccumulateZones(c.JointIndices, c.JointWeights, zoneWeights, jointBones);

        int dominant = 0;
        for (int zone = 1; zone < zoneWeights.Length; zone++)
            if (zoneWeights[zone] > zoneWeights[dominant])
                dominant = zone;
        return (HumanoidAnatomicalZone)dominant;
    }

    private static HumanoidBodyPart ClassifyBodyPart(
        in HumanoidSkinVertex a,
        in HumanoidSkinVertex b,
        in HumanoidSkinVertex c,
        ReadOnlySpan<HumanoidBone> jointBones)
    {
        Span<float> weights = stackalloc float[(int)HumanoidBodyPart.Count];
        weights.Clear();
        AccumulateBodyParts(a.JointIndices, a.JointWeights, weights, jointBones);
        AccumulateBodyParts(b.JointIndices, b.JointWeights, weights, jointBones);
        AccumulateBodyParts(c.JointIndices, c.JointWeights, weights, jointBones);

        int dominant = (int)HumanoidBodyPart.Torso;
        for (int i = 0; i < weights.Length; i++)
            if (weights[i] > weights[dominant])
                dominant = i;
        return (HumanoidBodyPart)dominant;
    }

    private static void AccumulateBodyParts(
        Vector4 joints,
        Vector4 weights,
        Span<float> output,
        ReadOnlySpan<HumanoidBone> jointBones)
    {
        AccumulateBodyPart((int)joints.X, weights.X, output, jointBones);
        AccumulateBodyPart((int)joints.Y, weights.Y, output, jointBones);
        AccumulateBodyPart((int)joints.Z, weights.Z, output, jointBones);
        AccumulateBodyPart((int)joints.W, weights.W, output, jointBones);
    }

    private static void AccumulateBodyPart(
        int jointIndex,
        float weight,
        Span<float> output,
        ReadOnlySpan<HumanoidBone> jointBones)
    {
        if (weight <= 0f || (uint)jointIndex >= (uint)jointBones.Length)
            return;
        output[(int)ResolveBodyPart(jointBones[jointIndex])] += weight;
    }

    private static HumanoidBodyPart ResolveBodyPart(HumanoidBone bone) => bone switch
    {
        HumanoidBone.Head => HumanoidBodyPart.Head,
        HumanoidBone.LeftShoulder or HumanoidBone.LeftArm or HumanoidBone.LeftForeArm =>
            HumanoidBodyPart.LeftArm,
        HumanoidBone.RightShoulder or HumanoidBone.RightArm or HumanoidBone.RightForeArm =>
            HumanoidBodyPart.RightArm,
        HumanoidBone.LeftHand => HumanoidBodyPart.LeftHand,
        HumanoidBone.RightHand => HumanoidBodyPart.RightHand,
        HumanoidBone.LeftUpLeg or HumanoidBone.LeftLeg or
        HumanoidBone.LeftFoot or HumanoidBone.LeftToeBase => HumanoidBodyPart.LeftLeg,
        HumanoidBone.RightUpLeg or HumanoidBone.RightLeg or
        HumanoidBone.RightFoot or HumanoidBone.RightToeBase => HumanoidBodyPart.RightLeg,
        _ => HumanoidBodyPart.Torso
    };

    private static void AccumulateZones(
        Vector4 joints,
        Vector4 weights,
        Span<float> output,
        ReadOnlySpan<HumanoidBone> jointBones)
    {
        AccumulateZone((int)joints.X, weights.X, jointBones, output);
        AccumulateZone((int)joints.Y, weights.Y, jointBones, output);
        AccumulateZone((int)joints.Z, weights.Z, jointBones, output);
        AccumulateZone((int)joints.W, weights.W, jointBones, output);
    }

    private static void AccumulateZone(
        int jointIndex,
        float weight,
        ReadOnlySpan<HumanoidBone> jointBones,
        Span<float> output)
    {
        if (weight <= 0f || (uint)jointIndex >= (uint)jointBones.Length)
            return;
        output[(int)ResolveZone(jointBones[jointIndex])] += weight;
    }

    private static HumanoidAnatomicalZone ResolveZone(HumanoidBone bone) => bone switch
    {
        HumanoidBone.Head => HumanoidAnatomicalZone.Head,
        HumanoidBone.LeftShoulder or HumanoidBone.RightShoulder or
        HumanoidBone.LeftArm or HumanoidBone.RightArm or
        HumanoidBone.LeftForeArm or HumanoidBone.RightForeArm => HumanoidAnatomicalZone.Arms,
        HumanoidBone.LeftHand or HumanoidBone.RightHand => HumanoidAnatomicalZone.Hands,
        HumanoidBone.LeftUpLeg or HumanoidBone.RightUpLeg or
        HumanoidBone.LeftLeg or HumanoidBone.RightLeg => HumanoidAnatomicalZone.Legs,
        HumanoidBone.LeftFoot or HumanoidBone.RightFoot or
        HumanoidBone.LeftToeBase or HumanoidBone.RightToeBase => HumanoidAnatomicalZone.Feet,
        _ => HumanoidAnatomicalZone.Torso
    };

    private static HumanoidBone ResolveBone(string name)
    {
        string value = name.Trim();
        int separator = Math.Max(
            Math.Max(value.LastIndexOf(':'), value.LastIndexOf('|')),
            Math.Max(value.LastIndexOf('/'), value.LastIndexOf('\\')));
        if (separator >= 0 && separator + 1 < value.Length)
            value = value[(separator + 1)..];

        value = new string(
            value.Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());

        // Common exporter prefixes can be attached without a namespace separator.
        if (value.StartsWith("mixamorig", StringComparison.Ordinal))
            value = value["mixamorig".Length..];
        else if (value.StartsWith("armature", StringComparison.Ordinal))
            value = value["armature".Length..];
        else if (value.StartsWith("bip01", StringComparison.Ordinal))
            value = value["bip01".Length..];

        return value switch
        {
            "hips" or "pelvis" => HumanoidBone.Hips,
            "spine" => HumanoidBone.Spine,
            "spine1" => HumanoidBone.Spine1,
            "spine2" or "chest" => HumanoidBone.Spine2,
            "neck" => HumanoidBone.Neck,
            "head" => HumanoidBone.Head,

            "leftshoulder" or "shoulderl" => HumanoidBone.LeftShoulder,
            "rightshoulder" or "shoulderr" => HumanoidBone.RightShoulder,
            "leftarm" or "upperarml" => HumanoidBone.LeftArm,
            "rightarm" or "upperarmr" => HumanoidBone.RightArm,
            "leftforearm" or "forearml" => HumanoidBone.LeftForeArm,
            "rightforearm" or "forearmr" => HumanoidBone.RightForeArm,
            "lefthand" or "handl" => HumanoidBone.LeftHand,
            "righthand" or "handr" => HumanoidBone.RightHand,

            "leftupleg" or "thighl" => HumanoidBone.LeftUpLeg,
            "rightupleg" or "thighr" => HumanoidBone.RightUpLeg,
            "leftleg" or "lowerlegl" => HumanoidBone.LeftLeg,
            "rightleg" or "lowerlegr" => HumanoidBone.RightLeg,
            "leftfoot" or "footl" => HumanoidBone.LeftFoot,
            "rightfoot" or "footr" => HumanoidBone.RightFoot,
            "lefttoebase" or "toesl" => HumanoidBone.LeftToeBase,
            "righttoebase" or "toesr" => HumanoidBone.RightToeBase,
            _ => HumanoidBone.Count
        };
    }

    private static string NormalizeClipName(string name) =>
        new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static void NormalizeInfluences(
        ref Vector4 jointIndices,
        ref Vector4 jointWeights,
        int jointCount)
    {
        jointWeights = Vector4.Max(jointWeights, Vector4.Zero);
        jointWeights = new Vector4(
            float.IsFinite(jointWeights.X) ? jointWeights.X : 0f,
            float.IsFinite(jointWeights.Y) ? jointWeights.Y : 0f,
            float.IsFinite(jointWeights.Z) ? jointWeights.Z : 0f,
            float.IsFinite(jointWeights.W) ? jointWeights.W : 0f);

        static float ValidateJoint(float value, int count)
        {
            if (!float.IsFinite(value))
                throw new InvalidDataException("JOINTS_0 contains a non-finite joint index.");
            int index = (int)MathF.Round(value);
            if ((uint)index >= (uint)count)
                throw new InvalidDataException($"JOINTS_0 index {index} is outside Skin.Joints[0..{count - 1}].");
            return index;
        }

        jointIndices = new Vector4(
            ValidateJoint(jointIndices.X, jointCount),
            ValidateJoint(jointIndices.Y, jointCount),
            ValidateJoint(jointIndices.Z, jointCount),
            ValidateJoint(jointIndices.W, jointCount));

        float total = jointWeights.X + jointWeights.Y + jointWeights.Z + jointWeights.W;
        jointWeights = total > 1e-8f
            ? jointWeights / total
            : new Vector4(1f, 0f, 0f, 0f);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Matrix4x4 value) =>
        float.IsFinite(value.M11) && float.IsFinite(value.M12) &&
        float.IsFinite(value.M13) && float.IsFinite(value.M14) &&
        float.IsFinite(value.M21) && float.IsFinite(value.M22) &&
        float.IsFinite(value.M23) && float.IsFinite(value.M24) &&
        float.IsFinite(value.M31) && float.IsFinite(value.M32) &&
        float.IsFinite(value.M33) && float.IsFinite(value.M34) &&
        float.IsFinite(value.M41) && float.IsFinite(value.M42) &&
        float.IsFinite(value.M43) && float.IsFinite(value.M44);

    public bool TryGetBoneIndex(HumanoidBone bone, out int jointIndex) =>
        _boneIndices.TryGetValue(bone, out jointIndex);

    public bool TryGetClipIndex(string clipName, out int clipIndex)
    {
        if (string.IsNullOrWhiteSpace(clipName))
        {
            clipIndex = -1;
            return false;
        }
        return _clipIndices.TryGetValue(NormalizeClipName(clipName), out clipIndex);
    }

    public bool TryGetClipIndex(HumanoidClipId clip, out int clipIndex)
    {
        int index = (int)clip;
        if ((uint)index < (uint)_standardClipIndices.Length)
        {
            clipIndex = _standardClipIndices[index];
            return clipIndex >= 0;
        }
        clipIndex = -1;
        return false;
    }

    internal HumanoidAnimationClip? GetClip(HumanoidClipId clip) =>
        TryGetClipIndex(clip, out int index) ? _clips[index] : null;

    internal bool TryGetBoneNodeIndex(HumanoidBone bone, out int nodeIndex)
    {
        if (_boneIndices.TryGetValue(bone, out int jointIndex))
        {
            nodeIndex = _jointNodeIndices[jointIndex];
            return true;
        }

        nodeIndex = -1;
        return false;
    }

    internal Matrix4x4 GetBindPoseNodeWorldMatrix(int nodeIndex) =>
        _bindPoseNodeWorldMatrices[nodeIndex];

    internal int GetNodeParentIndex(int nodeIndex) =>
        _nodes[nodeIndex].ParentIndex;

    internal ReadOnlySpan<HumanoidBone> JointBones => _jointBones;
    internal ReadOnlySpan<HumanoidRigNode> RigNodes => _nodes;
    internal ReadOnlySpan<int> NodeEvaluationOrder => _nodeEvaluationOrder;
    internal ReadOnlySpan<int> JointNodeIndices => _jointNodeIndices;
    internal ReadOnlySpan<Matrix4x4> InverseBindMatrices => _inverseBindMatrices;
    internal Matrix4x4 InverseBindRootWorld => _inverseBindRootWorld;
    internal ReadOnlySpan<HumanoidAnimationClip> Clips => _clips;
}
