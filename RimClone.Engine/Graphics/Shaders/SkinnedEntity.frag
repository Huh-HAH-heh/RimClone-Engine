#version 450

layout(set=0, binding=3) uniform sampler2DArray baseColorTextures;
layout(set=0, binding=4) uniform sampler2DArray normalTextures;
layout(set=0, binding=5) uniform sampler2DArray metallicRoughnessTextures;
layout(set=0, binding=6) uniform sampler2DArray emissiveTextures;

layout(location=0) in vec3 inNormal;
layout(location=1) in vec4 inBaseColor;
layout(location=2) in vec3 inViewDirection;
layout(location=3) flat in uvec4 inMetadata;
layout(location=4) in vec2 inTextureCoordinate;
layout(location=5) flat in vec4 inMaterial;
layout(location=6) flat in vec4 inEmissive;
layout(location=7) in vec3 inWorldPosition;
layout(location=8) flat in uvec2 inBodyMasks;
layout(location=0) out vec4 outColor;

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

const float PI = 3.14159265359;

float distributionGgx(vec3 normal, vec3 halfVector, float roughness)
{
    float alpha = max(roughness * roughness, 0.0025);
    float alphaSquared = alpha * alpha;
    float nDotH = max(dot(normal, halfVector), 0.0);
    float denominator = nDotH * nDotH * (alphaSquared - 1.0) + 1.0;
    return alphaSquared / max(PI * denominator * denominator, 1e-5);
}

float geometrySchlickGgx(float nDotDirection, float roughness)
{
    float k = roughness + 1.0;
    k = (k * k) * 0.125;
    return nDotDirection / max(nDotDirection * (1.0 - k) + k, 1e-5);
}

vec3 fresnelSchlick(float cosine, vec3 f0)
{
    return f0 + (vec3(1.0) - f0) * pow(clamp(1.0 - cosine, 0.0, 1.0), 5.0);
}

float hash31(vec3 p)
{
    p = fract(p * 0.1031);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float valueNoise(vec3 p)
{
    vec3 cell = floor(p);
    vec3 local = fract(p);
    local = local * local * (3.0 - 2.0 * local);
    float a = hash31(cell + vec3(0.0, 0.0, 0.0));
    float b = hash31(cell + vec3(1.0, 0.0, 0.0));
    float c = hash31(cell + vec3(0.0, 1.0, 0.0));
    float d = hash31(cell + vec3(1.0, 1.0, 0.0));
    float e = hash31(cell + vec3(0.0, 0.0, 1.0));
    float f = hash31(cell + vec3(1.0, 0.0, 1.0));
    float g = hash31(cell + vec3(0.0, 1.0, 1.0));
    float h = hash31(cell + vec3(1.0, 1.0, 1.0));
    float x00 = mix(a, b, local.x);
    float x10 = mix(c, d, local.x);
    float x01 = mix(e, f, local.x);
    float x11 = mix(g, h, local.x);
    return mix(mix(x00, x10, local.y), mix(x01, x11, local.y), local.z);
}

vec3 triplanarMicro(vec3 worldPosition, vec3 normal)
{
    vec3 weights = pow(abs(normal), vec3(4.0));
    weights /= max(weights.x + weights.y + weights.z, 1e-5);
    float xGrain = valueNoise(worldPosition.zyx * vec3(34.0, 180.0, 34.0));
    float yGrain = valueNoise(worldPosition.xzy * vec3(180.0, 34.0, 34.0));
    float zGrain = valueNoise(worldPosition.xyz * vec3(34.0, 180.0, 34.0));
    float grain = dot(vec3(xGrain, yGrain, zGrain), weights);
    float fine = sin(dot(worldPosition, vec3(0.0, 510.0, 0.0)) +
                     dot(normal, vec3(13.0, 17.0, 19.0))) * 0.5 + 0.5;
    return vec3(0.88 + grain * 0.16 + fine * 0.025);
}

vec3 perturbNormalFromMap(vec3 geometricNormal, vec3 worldPosition, vec2 uv, vec3 tangentNormal)
{
    vec3 positionDx = dFdx(worldPosition);
    vec3 positionDy = dFdy(worldPosition);
    vec2 uvDx = dFdx(uv);
    vec2 uvDy = dFdy(uv);
    vec3 tangent = positionDx * uvDy.y - positionDy * uvDx.y;
    vec3 bitangent = -positionDx * uvDy.x + positionDy * uvDx.x;
    float tangentLength = dot(tangent, tangent);
    float bitangentLength = dot(bitangent, bitangent);
    if (tangentLength < 1e-10 || bitangentLength < 1e-10)
        return geometricNormal;
    tangent = normalize(tangent - geometricNormal * dot(geometricNormal, tangent));
    bitangent = normalize(cross(geometricNormal, tangent)) *
        (dot(cross(geometricNormal, tangent), bitangent) < 0.0 ? -1.0 : 1.0);
    return normalize(mat3(tangent, bitangent, geometricNormal) * tangentNormal);
}

void main()
{
    uint geometryLayer = inMetadata.y & 1u;
    uint bodyPartBit = 1u << min(inMetadata.x, 7u);
    bool partVisible = (inMetadata.w & bodyPartBit) != 0u;
    bool wardrobeEnabled = (inMetadata.z & 1u) != 0u;
    bool coveredByClothing =
        wardrobeEnabled && (inBodyMasks.x & bodyPartBit) != 0u;
    // Wardrobe-off instances never shade the prebuilt garment-shell range.
    // Covered source skin is discarded while the matching shell is visible.
    if (!partVisible ||
        (geometryLayer == 1u && !wardrobeEnabled) ||
        ((geometryLayer == 1u) != coveredByClothing))
        discard;

    float materialLayer = max(inMaterial.x, 0.0);
    vec4 baseMap = texture(baseColorTextures, vec3(inTextureCoordinate, materialLayer));
    vec4 surfaceMap = texture(metallicRoughnessTextures, vec3(inTextureCoordinate, materialLayer));
    bool cleanMannequin = !wardrobeEnabled && geometryLayer == 0u;
    vec3 albedo = cleanMannequin
        ? vec3(0.72, 0.70, 0.68)
        : max(inBaseColor.rgb * baseMap.rgb, vec3(0.0));

    vec3 normal = normalize(inNormal);
    if (!cleanMannequin && materialLayer > 0.5 && inMaterial.w > 0.0)
    {
        vec3 tangentNormal =
            texture(normalTextures, vec3(inTextureCoordinate, materialLayer)).xyz * 2.0 - 1.0;
        tangentNormal.xy *= inMaterial.w;
        tangentNormal = normalize(tangentNormal);
        normal = perturbNormalFromMap(normal, inWorldPosition, inTextureCoordinate, tangentNormal);
    }

    float roughness = cleanMannequin ? 0.65 : clamp(inMaterial.z, 0.045, 1.0);
    float metallic = cleanMannequin ? 0.05 : clamp(inMaterial.y, 0.0, 1.0);
    bool equipmentShell = geometryLayer == 1u;
    bool reflectiveEquipment = equipmentShell && metallic > 0.10;

    // Procedural cloth weave, panel seams, edge wear and world noise apply to
    // equipment only. They must not stripe the neutral skinned mannequin.
    if (!cleanMannequin)
    {
        float clothMask = (1.0 - metallic) * smoothstep(0.48, 0.82, roughness);
        float warpFiber = sin(inWorldPosition.y * 620.0 +
                              sin(inWorldPosition.x * 74.0) * 0.55);
        float weftFiber = sin(inWorldPosition.x * 610.0 +
                              sin(inWorldPosition.z * 68.0) * 0.48);
        float fiberNoise = valueNoise(inWorldPosition * vec3(155.0, 285.0, 155.0));
        float weave = 0.965 + (max(warpFiber, weftFiber) * 0.5 + 0.5) * 0.025 +
                      (fiberNoise - 0.5) * 0.08;
        albedo *= mix(1.0, weave, clothMask * 0.78);
        roughness = mix(roughness, 0.88, clothMask);

        float normalCurvature = clamp(
            (length(dFdx(normal)) + length(dFdy(normal))) * 3.2, 0.0, 1.0);
        float jointFolds = smoothstep(0.10, 0.42, normalCurvature) * clothMask;
        albedo *= 1.0 - jointFolds * 0.24;

        vec3 micro = triplanarMicro(inWorldPosition, normal);
        albedo *= mix(vec3(1.0), micro, materialLayer < 0.5 ? 0.46 : 0.14);

        vec3 panelCoordinate = inWorldPosition * 0.5;
        vec3 panelFraction = abs(fract(panelCoordinate) - vec3(0.5));
        float panelDistance = min(panelFraction.x, min(panelFraction.y, panelFraction.z));
        float panelWidth = max(fwidth(panelDistance), 0.002);
        float panelSeam = 1.0 - smoothstep(panelWidth * 0.7, panelWidth * 2.2, panelDistance);
        albedo *= 1.0 - panelSeam * 0.22;
        roughness = clamp(roughness + panelSeam * 0.16, 0.045, 1.0);

        float normalEdge = clamp(length(fwidth(normal)) * 4.0, 0.0, 1.0);
        float surfaceNoise = valueNoise(inWorldPosition * 45.0);
        float edgeWear = smoothstep(0.10, 0.72, normalEdge + (surfaceNoise - 0.52) * 0.20);
        vec3 exposedMetal = mix(albedo, vec3(0.44, 0.47, 0.49), 0.72);
        albedo = mix(albedo, exposedMetal, edgeWear * 0.78);
        metallic = mix(metallic, 0.92, edgeWear * 0.55);
        roughness = mix(roughness, 0.30, edgeWear * 0.42);
    }

    vec3 viewDirection = normalize(inViewDirection);
    vec3 lightDirection = dot(pc.sun.xyz, pc.sun.xyz) > 1e-6
        ? normalize(pc.sun.xyz)
        : normalize(vec3(-0.35, 0.82, -0.44));
    float directIntensity = clamp(pc.sun.w, 0.0, 1.0);
    float nDotV = max(dot(normal, viewDirection), 1e-4);
    float nDotL = max(dot(normal, lightDirection), 0.0);
    vec3 halfSum = viewDirection + lightDirection;
    vec3 halfVector = dot(halfSum, halfSum) > 1e-6 ? normalize(halfSum) : normal;

    float distribution = distributionGgx(normal, halfVector, roughness);
    float geometry = geometrySchlickGgx(nDotV, roughness) *
                     geometrySchlickGgx(nDotL, roughness);
    vec3 f0 = mix(vec3(0.04), albedo, metallic);
    vec3 fresnel = fresnelSchlick(max(dot(halfVector, viewDirection), 0.0), f0);
    vec3 specular = distribution * geometry * fresnel /
                    max(4.0 * nDotV * max(nDotL, 1e-4), 1e-4);
    vec3 diffuseWeight = (vec3(1.0) - fresnel) * (1.0 - metallic);

    // Match TerrainVolumeRaymarch.frag's sun chromaticity and sky/ground hemisphere.
    vec3 sunRadiance = vec3(4.6, 4.35, 4.05) * directIntensity;
    vec3 direct = (diffuseWeight * albedo / PI + specular) * sunRadiance * nDotL;
    float skyFactor = clamp(normal.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 hemisphere = cleanMannequin
        ? mix(vec3(0.42, 0.40, 0.37), vec3(0.76, 0.82, 0.90), skyFactor)
        : mix(vec3(0.30, 0.28, 0.24), vec3(0.70, 0.79, 0.91), skyFactor);
    vec3 ambientDiffuse = diffuseWeight * albedo * hemisphere * 0.96;
    vec3 ambientSpecular = fresnelSchlick(nDotV, f0) * hemisphere *
        (0.10 + (1.0 - roughness) * 0.22) *
        (reflectiveEquipment ? 1.75 : 1.0);

    // Procedural hemisphere reflection for metal: reflect the view vector
    // into a sky/ground environment so steel never falls to charcoal black
    // when no reflection probe or environment cubemap is bound.
    vec3 metallicReflection = vec3(0.0);
    if (metallic > 0.10)
    {
        vec3 reflectedDirection = normalize(reflect(-viewDirection, normal));
        float reflectionSky = smoothstep(-0.24, 0.22, reflectedDirection.y);
        vec3 groundReflection = vec3(0.34, 0.32, 0.29);
        vec3 horizonReflection = vec3(0.58, 0.64, 0.72);
        vec3 zenithReflection = vec3(0.88, 0.95, 1.0);
        float zenith = smoothstep(0.08, 0.94, reflectedDirection.y);
        vec3 skyReflection = mix(horizonReflection, zenithReflection, zenith);
        vec3 environmentReflection = mix(groundReflection, skyReflection, reflectionSky);

        float sunLobe = pow(
            max(dot(reflectedDirection, lightDirection), 0.0),
            mix(160.0, 10.0, roughness));
        environmentReflection += sunRadiance * sunLobe * 0.62;
        float metalBlend = smoothstep(0.08, 0.62, metallic);
        float coatedComposite = reflectiveEquipment ? 0.42 : 0.0;
        vec3 metalFresnel = mix(
            fresnelSchlick(nDotV, f0),
            vec3(0.60, 0.67, 0.75),
            reflectiveEquipment ? 0.68 : 0.28);
        metallicReflection = environmentReflection *
            metalFresnel *
            max(metalBlend, coatedComposite) *
            (0.32 + (1.0 - roughness) * 0.46);
    }

    float signedNdotL = dot(normal, lightDirection);
    float wrapNdotL = clamp((signedNdotL + 0.45) / 1.45, 0.0, 1.0);
    float backScatter = max(-signedNdotL, 0.0) *
        pow(max(dot(viewDirection, -lightDirection), 0.0), 2.0);
    vec3 wrapLight = diffuseWeight * albedo * (sunRadiance / PI) *
        (wrapNdotL * 0.045 + backScatter * 0.11);

    vec3 emissiveMap = texture(emissiveTextures, vec3(inTextureCoordinate, materialLayer)).rgb;
    float visorMask = clamp(inEmissive.a, 0.0, 1.0);
    // Material emissive texture and the cyan boost are both visor-only.
    vec3 emissive = (emissiveMap * inEmissive.rgb +
                     vec3(0.035, 0.68, 1.0) * 2.8) * visorMask;
    vec3 linearColor = direct + ambientDiffuse + ambientSpecular + metallicReflection + wrapLight + emissive;
    vec3 color = linearColor / (linearColor + vec3(1.0));

    // Bit 1 is the persistent Damaged marker. Destroyed modules are filtered on CPU.
    if ((inMetadata.y & 2u) != 0u)
        color = mix(color, vec3(1.0, 0.24, 0.035), 0.42);

    // Keep cyan optics/visors and welding emitters luminous under the sun.
    if (visorMask > 0.001)
        color = max(color, emissive);

    if (pc.effects.x > 0.5)
    {
        float rim = pow(1.0 - max(dot(normal, viewDirection), 0.0), 2.4);
        vec3 digitalTint = vec3(0.08, 0.88, 1.0);
        color = mix(color, digitalTint, clamp(0.30 + rim * 0.75, 0.0, 0.88));
    }

    outColor = vec4(color, inBaseColor.a * baseMap.a);
}
