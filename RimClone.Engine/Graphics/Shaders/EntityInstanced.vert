#version 450

// std430 ABI: position, normal, baseColor, UV, material and emissive are
// six vec4 values at 0..80 (96-byte vertex stride).
struct EntityInstance
{
    vec4 position;
    vec4 rotation;
    vec4 scale;
    vec4 baseColor;
    uvec4 metadata;
};

layout(set=0, binding=0, std430) readonly buffer EntityGeometryBuffer
{
    vec4 entityGeometry[];
};

layout(set=0, binding=1, std430) readonly buffer EntityInstanceBuffer
{
    EntityInstance entityInstances[];
};

// Seven vec4 lanes: the last lane carries the same live Sun as terrain PBR.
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

vec3 rotateByQuaternion(vec3 value, vec4 q)
{
    return value + 2.0 * cross(q.xyz, cross(q.xyz, value) + q.w * value);
}

void main()
{
    EntityInstance instance = entityInstances[gl_InstanceIndex];
    int vertexIndex = int(instance.metadata.x) + gl_VertexIndex;
    int geometryBase = vertexIndex * 6;
    vec3 localPosition = entityGeometry[geometryBase].xyz;
    vec3 localNormal = entityGeometry[geometryBase + 1].xyz;
    vec4 localColor = entityGeometry[geometryBase + 2];
    vec4 localUv = entityGeometry[geometryBase + 3];
    vec4 localMaterial = entityGeometry[geometryBase + 4];
    vec4 localEmissive = entityGeometry[geometryBase + 5];

    vec3 worldPosition = instance.position.xyz +
        rotateByQuaternion(localPosition * instance.scale.xyz, instance.rotation);
    vec3 worldNormal = normalize(
        rotateByQuaternion(localNormal / max(abs(instance.scale.xyz), vec3(1e-4)),
                           instance.rotation));

    vec3 cameraPosition = pc.cameraPosition.xyz;
    vec3 forward = normalize(pc.forward.xyz);
    vec3 right = normalize(pc.right.xyz);
    vec3 cameraUp = normalize(pc.up.xyz);
    float projectionScale = pc.projection.x;
    float aspectRatio = pc.projection.y;

    vec3 relative = worldPosition - cameraPosition;
    float viewDepth = dot(relative, forward);
    if (viewDepth <= pc.effects.y)
    {
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
        outNormal = worldNormal;
        outBaseColor = instance.baseColor * localColor;
        outViewDirection = vec3(0.0, 0.0, 1.0);
        outMetadata = instance.metadata;
        outTextureCoordinate = localUv.xy;
        outMaterial = localMaterial;
        outEmissive = localEmissive;
        outWorldPosition = worldPosition;
        return;
    }

    float ndcX = dot(relative, right) * projectionScale /
                 (viewDepth * max(aspectRatio, 1e-4));
    float ndcY = -dot(relative, cameraUp) * projectionScale / viewDepth;
    float nearPlane = pc.projection.z;
    float farPlane = pc.projection.w;
    float depth = farPlane / (farPlane - nearPlane) -
                  (farPlane * nearPlane) /
                  ((farPlane - nearPlane) * viewDepth);

    gl_Position = vec4(ndcX * viewDepth, ndcY * viewDepth, depth * viewDepth, viewDepth);
    outNormal = worldNormal;
    outBaseColor = instance.baseColor * localColor;
    outViewDirection = normalize(cameraPosition - worldPosition);
    outMetadata = instance.metadata;
    outTextureCoordinate = localUv.xy;
    outMaterial = localMaterial;
    outEmissive = localEmissive;
    outWorldPosition = worldPosition;
}
