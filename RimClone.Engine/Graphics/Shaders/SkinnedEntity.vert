#version 450

// std430 ABI is explicitly checked in SkinnedEntityPass:
// 7 x 16-byte lanes: pos, normal, uv, baseColor, joints, weights, material.
struct SkinnedVertex
{
    vec4 position;
    vec4 normal;
    vec4 texCoord;
    vec4 baseColor;
    uvec4 jointIndices;
    vec4 jointWeights;
    vec4 material;
};

struct SkinnedInstance
{
    mat4 model;
    vec4 tint;
    uvec4 metadata; // x: boneOffset, y: ownerId, z: flags
    uvec4 bodyMasks; // x: attached/visible, y: covered by garments, z: active cloth layers
};

layout(set=0, binding=0, std430) readonly buffer SkinnedGeometryBuffer
{
    SkinnedVertex skinnedVertices[];
};

layout(set=0, binding=1, std430) readonly buffer SkinnedInstanceBuffer
{
    SkinnedInstance skinnedInstances[];
};

layout(set=0, binding=2, std430) readonly buffer BoneMatricesBuffer
{
    mat4 boneMatrices[];
};

layout(push_constant) uniform EntityPush
{
    vec4 cameraPosition;
    vec4 forward;
    vec4 right;
    vec4 up;
    vec4 projection;
    vec4 effects;
    vec4 sun;
} pc;

layout(location=0) out vec3 outNormal;
layout(location=1) out vec4 outBaseColor;
layout(location=2) out vec3 outViewDirection;
layout(location=3) flat out uvec4 outMetadata;
layout(location=4) out vec2 outTextureCoordinate;
layout(location=5) flat out vec4 outMaterial;
layout(location=6) flat out vec4 outEmissive;
layout(location=7) out vec3 outWorldPosition;
layout(location=8) flat out uvec2 outBodyMasks;

void main()
{
    SkinnedInstance instance = skinnedInstances[gl_InstanceIndex];
    SkinnedVertex vertex = skinnedVertices[gl_VertexIndex];

    vec4 weights = max(vertex.jointWeights, vec4(0.0));
    float weightSum = dot(weights, vec4(1.0));
    weights = weightSum > 1e-6 ? weights / weightSum : vec4(1.0, 0.0, 0.0, 0.0);

    uint boneOffset = instance.metadata.x;
    mat4 skinMatrix =
        boneMatrices[boneOffset + vertex.jointIndices.x] * weights.x +
        boneMatrices[boneOffset + vertex.jointIndices.y] * weights.y +
        boneMatrices[boneOffset + vertex.jointIndices.z] * weights.z +
        boneMatrices[boneOffset + vertex.jointIndices.w] * weights.w;

    vec4 skinnedPosition = skinMatrix * vec4(vertex.position.xyz, 1.0);
    vec3 skinnedNormal = normalize(mat3(skinMatrix) * vertex.normal.xyz);
    vec4 worldPosition4 = instance.model * skinnedPosition;
    vec3 worldPosition = worldPosition4.xyz;
    vec3 worldNormal = normalize(mat3(instance.model) * skinnedNormal);

    vec3 relative = worldPosition - pc.cameraPosition.xyz;
    vec3 forward = normalize(pc.forward.xyz);
    vec3 right = normalize(pc.right.xyz);
    vec3 cameraUp = normalize(pc.up.xyz);
    float viewDepth = dot(relative, forward);

    if (viewDepth <= pc.effects.y)
    {
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    }
    else
    {
        float ndcX = dot(relative, right) * pc.projection.x /
                     (viewDepth * max(pc.projection.y, 1e-4));
        float ndcY = -dot(relative, cameraUp) * pc.projection.x / viewDepth;
        float nearPlane = pc.projection.z;
        float farPlane = pc.projection.w;
        float depth = farPlane / (farPlane - nearPlane) -
                      (farPlane * nearPlane) /
                      ((farPlane - nearPlane) * viewDepth);
        gl_Position = vec4(
            ndcX * viewDepth,
            ndcY * viewDepth,
            depth * viewDepth,
            viewDepth);
    }

    outNormal = worldNormal;
    outBaseColor = instance.tint * vertex.baseColor;
    outViewDirection = normalize(pc.cameraPosition.xyz - worldPosition);
    outTextureCoordinate = vertex.texCoord.xy;
    // TexCoord.z/w carry the anatomical part id and geometry layer.
    // metadata.z bit 0 selects the wardrobe shell; bit 1 is the source layer.
    uint bodyPartId = uint(clamp(round(vertex.texCoord.z), 0.0, 7.0));
    uint geometryLayer = uint(clamp(round(vertex.texCoord.w), 0.0, 1.0));
    outMetadata = uvec4(
        bodyPartId,
        geometryLayer,
        instance.metadata.z,
        instance.bodyMasks.x);
    outBodyMasks = uvec2(instance.bodyMasks.y, instance.bodyMasks.z);
    // Per-vertex PBR channels survive the immutable geometry upload.
    outMaterial = vec4(vertex.material.x, vertex.material.y, vertex.material.z, 0.0);
    outEmissive = vec4(0.035, 0.68, 1.0, clamp(vertex.material.w, 0.0, 1.0));
    outWorldPosition = worldPosition;
}