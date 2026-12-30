#version 450

layout(location=0) in vec3 inNormal;
layout(location=1) in vec4 inBaseColor;
layout(location=2) in vec3 inViewDirection;
layout(location=3) flat in uvec4 inMetadata;
layout(location=0) out vec4 outColor;

// Must match the vertex-stage six-vec4 push-constant block byte-for-byte.
layout(push_constant) uniform EntityPush
{
    vec4 cameraPosition;
    vec4 forward;
    vec4 right;
    vec4 up;
    vec4 projection;
    vec4 effects;
} pc;

void main()
{
    vec3 normal = normalize(inNormal);
    vec3 viewDirection = normalize(inViewDirection);
    vec3 lightDirection = normalize(vec3(-0.35, 0.82, -0.44));
    float diffuse = max(dot(normal, lightDirection), 0.0);
    float lighting = 0.30 + diffuse * 0.70;
    vec3 color = inBaseColor.rgb * lighting;

    // Cyan optics/visors are emissive accents; keep them bright even on shadowed faces.
    if (inBaseColor.r < 0.25 && inBaseColor.g > 0.82 && inBaseColor.b > 0.82)
        color = max(color, inBaseColor.rgb * 1.15);

    // Bit 1 is the persistent Damaged marker. Destroyed modules are filtered on CPU.
    if ((inMetadata.y & 2u) != 0u)
        color = mix(color, vec3(1.0, 0.24, 0.035), 0.42);

    if (pc.effects.x > 0.5)
    {
        float rim = pow(1.0 - max(dot(normal, viewDirection), 0.0), 2.4);
        vec3 digitalTint = vec3(0.08, 0.88, 1.0);
        color = mix(color, digitalTint, clamp(0.30 + rim * 0.75, 0.0, 0.88));
    }

    outColor = vec4(color, inBaseColor.a);
}
