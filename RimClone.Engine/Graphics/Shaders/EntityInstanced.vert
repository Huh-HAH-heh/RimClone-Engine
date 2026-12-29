#version 450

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

layout(push_constant) uniform EntityPush
{
    vec4 camera;
    vec4 target;
    vec4 viewport;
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
    int vertexIndex = int(instance.metadata.x) * 36 + gl_VertexIndex;
    vec3 localPosition = entityGeometry[vertexIndex * 2].xyz;
    vec3 localNormal = entityGeometry[vertexIndex * 2 + 1].xyz;

    vec3 worldPosition = instance.position.xyz +
        rotateByQuaternion(localPosition * instance.scale.xyz, instance.rotation);
    vec3 worldNormal = normalize(
        rotateByQuaternion(localNormal / max(abs(instance.scale.xyz), vec3(1e-4)),
                           instance.rotation));

    float yaw = pc.camera.x;
    float pitch = pc.camera.y;
    float cameraDistance = pc.camera.z;
    float projectionScale = max(pc.camera.w, 1e-3);
    float aspectRatio = pc.viewport.z;

    vec3 cameraOffset = vec3(
        -cameraDistance * cos(pitch) * sin(yaw),
        cameraDistance * sin(pitch),
        cameraDistance * cos(pitch) * cos(yaw));
    vec3 cameraPosition = pc.target.xyz + cameraOffset;
    vec3 forward = normalize(pc.target.xyz - cameraPosition);
    vec3 rightCandidate = cross(forward, vec3(0.0, 1.0, 0.0));
    vec3 right = dot(rightCandidate, rightCandidate) > 1e-6
        ? normalize(rightCandidate)
        : vec3(1.0, 0.0, 0.0);
    vec3 cameraUp = normalize(cross(right, forward));

    vec3 relative = worldPosition - cameraPosition;
    float viewDepth = dot(relative, forward);
    if (viewDepth <= pc.effects.y)
    {
        gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
        outNormal = worldNormal;
        outBaseColor = instance.baseColor;
        outViewDirection = vec3(0.0, 0.0, 1.0);
        outMetadata = instance.metadata;
        return;
    }

    float ndcX = dot(relative, right) * projectionScale /
                 (viewDepth * max(aspectRatio, 1e-4));
    float ndcY = dot(relative, cameraUp) * projectionScale / viewDepth;
    float nearPlane = pc.effects.y;
    float farPlane = pc.effects.z;
    float depth = farPlane / (farPlane - nearPlane) -
                  (farPlane * nearPlane) /
                  ((farPlane - nearPlane) * viewDepth);

    gl_Position = vec4(ndcX * viewDepth, ndcY * viewDepth, depth * viewDepth, viewDepth);
    outNormal = worldNormal;
    outBaseColor = instance.baseColor;
    outViewDirection = normalize(cameraPosition - worldPosition);
    outMetadata = instance.metadata;
}
