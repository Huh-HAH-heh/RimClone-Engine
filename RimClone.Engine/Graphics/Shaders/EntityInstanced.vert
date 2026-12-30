#version 450

// std430 ABI: position=0, rotation=16, scale=32, baseColor=48,
// metadata (uvec4)=64; array stride is exactly 80 bytes.
struct EntityInstance
{
    vec4 position;
    vec4 rotation;
    vec4 scale;
    vec4 baseColor;
    uvec4 metadata;
};

// CPU EntityGpuVertex is three contiguous vec4 values (48-byte stride).
layout(set=0, binding=0, std430) readonly buffer EntityGeometryBuffer
{
    vec4 entityGeometry[];
};

layout(set=0, binding=1, std430) readonly buffer EntityInstanceBuffer
{
    EntityInstance entityInstances[];
};

// Six vec4 fields at byte offsets 0,16,32,48,64,80 (96 bytes total).
layout(push_constant) uniform EntityPush
{
    vec4 cameraPosition;
    vec4 forward;
    vec4 right;
    vec4 up;
    vec4 projection;
    vec4 effects;
} pc;

layout(location=0) out vec3 outNormal;
layout(location=1) out vec4 outBaseColor;
layout(location=2) out vec3 outViewDirection;
layout(location=3) flat out uvec4 outMetadata;

vec3 rotateByQuaternion(vec3 value, vec4 q)
{
    return value + 2.0 * cross(q.xyz, cross(q.xyz, value) + q.w * value);
}

void main()
{
    EntityInstance instance = entityInstances[gl_InstanceIndex];
    // metadata.x is the absolute vertex offset assigned by the CPU mesh catalog.
    int vertexIndex = int(instance.metadata.x) + gl_VertexIndex;
    vec3 localPosition = entityGeometry[vertexIndex * 3].xyz;
    vec3 localNormal = entityGeometry[vertexIndex * 3 + 1].xyz;
    vec4 localColor = entityGeometry[vertexIndex * 3 + 2];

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
}
