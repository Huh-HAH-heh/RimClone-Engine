using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Samples cached glTF animation curves and produces one skin matrix per
/// Skin.Joints entry. Curve samplers are built once by HumanoidRigAsset;
/// evaluating a frame does not enumerate keyframes or allocate samplers.
/// </summary>
internal sealed class HumanoidPoseEvaluator
{
    private readonly HumanoidRigAsset _rig;
    private readonly Matrix4x4[] _nodeWorldMatrices;
    private readonly ProceduralHumanoidAnimator _procedural;

    public HumanoidPoseEvaluator(HumanoidRigAsset rig)
    {
        _rig = rig ?? throw new ArgumentNullException(nameof(rig));
        _nodeWorldMatrices = new Matrix4x4[rig.RigNodes.Length];
        _procedural = new ProceduralHumanoidAnimator(rig);
    }

    public void Evaluate(
        HumanoidClipId clip,
        float timeSeconds,
        Span<Matrix4x4> skinningMatrices,
        bool loop = true)
    {
        EvaluateBlend(
            clip, timeSeconds,
            clip, timeSeconds,
            0f,
            skinningMatrices,
            loop,
            loop);
    }

    public void EvaluateBlend(
        HumanoidClipId fromClip,
        float fromTimeSeconds,
        HumanoidClipId toClip,
        float toTimeSeconds,
        float blend,
        Span<Matrix4x4> skinningMatrices,
        bool fromLoop = true,
        bool toLoop = true,
        float stanceHeight = 1f,
        float lean = 0f,
        float modelScale = 1f,
        float leftFootHeightDelta = 0f,
        float rightFootHeightDelta = 0f)
    {
        int jointCount = _rig.JointCount;
        if (skinningMatrices.Length < jointCount)
        {
            throw new ArgumentException(
                $"Skin matrix span has {skinningMatrices.Length} entries; rig requires {jointCount}.",
                nameof(skinningMatrices));
        }

        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;
        ReadOnlySpan<int> evaluationOrder = _rig.NodeEvaluationOrder;
        ReadOnlySpan<int> jointNodeIndices = _rig.JointNodeIndices;
        HumanoidAnimationClip? from = _rig.GetClip(fromClip);
        HumanoidAnimationClip? to = _rig.GetClip(toClip);
        float amount = Math.Clamp(float.IsFinite(blend) ? blend : 0f, 0f, 1f);
        amount = amount * amount * (3f - 2f * amount);
        bool sameSample = ReferenceEquals(from, to) &&
                          MathF.Abs(fromTimeSeconds - toTimeSeconds) < 1e-6f &&
                          fromLoop == toLoop;

        for (int orderIndex = 0; orderIndex < evaluationOrder.Length; orderIndex++)
        {
            int nodeIndex = evaluationOrder[orderIndex];
            HumanoidRigNode node = nodes[nodeIndex];

            SampleNode(
                node,
                from,
                nodeIndex,
                fromTimeSeconds,
                fromLoop,
                out Vector3 fromScale,
                out Quaternion fromRotation,
                out Vector3 fromTranslation);

            Vector3 scale;
            Quaternion rotation;
            Vector3 translation;
            if (amount <= 0f || sameSample)
            {
                scale = fromScale;
                rotation = fromRotation;
                translation = fromTranslation;
            }
            else
            {
                SampleNode(
                    node,
                    to,
                    nodeIndex,
                    toTimeSeconds,
                    toLoop,
                    out Vector3 toScale,
                    out Quaternion toRotation,
                    out Vector3 toTranslation);

                scale = Vector3.Lerp(fromScale, toScale, amount);
                rotation = Quaternion.Slerp(fromRotation, toRotation, amount);
                translation = Vector3.Lerp(fromTranslation, toTranslation, amount);
            }

            if (rotation.LengthSquared() < 1e-12f || !IsFinite(rotation))
                rotation = node.BaseRotation;
            else
                rotation = Quaternion.Normalize(rotation);

            _procedural.Apply(
                nodeIndex,
                ref rotation,
                ref translation,
                stanceHeight,
                lean,
                modelScale,
                leftFootHeightDelta,
                rightFootHeightDelta);

            Matrix4x4 local =
                Matrix4x4.CreateScale(scale) *
                Matrix4x4.CreateFromQuaternion(rotation) *
                Matrix4x4.CreateTranslation(translation);

            _nodeWorldMatrices[nodeIndex] = node.ParentIndex >= 0
                ? local * _nodeWorldMatrices[node.ParentIndex]
                : local;
        }

        Matrix4x4 inverseRootWorld = _rig.InverseBindRootWorld;
        ReadOnlySpan<Matrix4x4> inverseBinds = _rig.InverseBindMatrices;
        for (int jointIndex = 0; jointIndex < jointCount; jointIndex++)
        {
            Matrix4x4 jointWorld = _nodeWorldMatrices[jointNodeIndices[jointIndex]];
            // System.Numerics uses row vectors: p * inverseBind *
            // jointWorld * inverseRootWorld.
            skinningMatrices[jointIndex] =
                inverseBinds[jointIndex] *
                jointWorld *
                inverseRootWorld;
        }
    }

    public void EvaluateBlend(
        HumanoidClipId fromClip,
        float fromTimeSeconds,
        HumanoidClipId toClip,
        float toTimeSeconds,
        float blend,
        Span<Matrix4x4> skinningMatrices)
    {
        EvaluateBlend(
            fromClip, fromTimeSeconds,
            toClip, toTimeSeconds,
            blend,
            skinningMatrices,
            fromLoop: true,
            toLoop: true);
    }

    private static void SampleNode(
        HumanoidRigNode node,
        HumanoidAnimationClip? clip,
        int nodeIndex,
        float timeSeconds,
        bool loop,
        out Vector3 scale,
        out Quaternion rotation,
        out Vector3 translation)
    {
        scale = node.BaseScale;
        rotation = node.BaseRotation;
        translation = node.BaseTranslation;

        if (clip is null || (uint)nodeIndex >= (uint)clip.NodeTracks.Length)
            return;

        HumanoidNodeAnimationTrack? track = clip.NodeTracks[nodeIndex];
        if (track is null)
            return;

        float time = NormalizeTime(timeSeconds, clip.Info.Duration, loop);
        if (track.Scale is not null)
            scale = track.Scale.GetPoint(time);
        if (track.Rotation is not null)
            rotation = track.Rotation.GetPoint(time);
        if (track.Translation is not null)
            translation = track.Translation.GetPoint(time);
    }

    private static float NormalizeTime(float time, float duration, bool loop)
    {
        if (!float.IsFinite(time))
            return 0f;
        if (!float.IsFinite(duration) || duration <= 1e-6f)
            return 0f;

        if (!loop)
            return Math.Clamp(time, 0f, duration);

        float normalized = time % duration;
        return normalized < 0f ? normalized + duration : normalized;
    }

    private static bool IsFinite(Quaternion value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z) &&
        float.IsFinite(value.W);
}
