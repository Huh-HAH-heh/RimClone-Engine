void initVolumeSampler();
float sampleDistance(vec3 worldPosition);
vec3 sampleGradient(vec3 worldPosition);
uint sampleMaterial(vec3 worldPosition);
uint sampleMaterialAt(ivec3 samplePosition);

const int TERRAIN_MAX_RAY_STEPS = 320;
const bool TERRAIN_AIR_PAGE_DDA_ENABLED = true;
const float TERRAIN_BASE_FAR_MIN_STEP_MAX_METERS = 2.5;
const float TERRAIN_FAR_MIN_STEP_MAX_METERS = 4.0;
const float TERRAIN_HORIZON_MIN_STEP_START_METERS = 1050.0;
const float TERRAIN_HORIZON_MIN_STEP_FULL_METERS = 1250.0;
const float TERRAIN_HORIZON_BISECTION_DISTANCE_METERS = 900.0;
const float TERRAIN_FAR_SHADING_BLEND_START_METERS = 220.0;
const float TERRAIN_FAR_SHADING_DISTANCE_METERS = 300.0;

// Exact 3D DDA distance to the next 32 m page-table boundary.
// Components near zero are ignored so no axis can divide by zero.
float sparsePageDdaExitDistance(vec3 worldPosition, vec3 rayDirection)
{
    vec3 pageCoordinate =
        (worldPosition - pc.boundsMin.xyz) / SPARSE_PAGE_WORLD_SIZE;
    vec3 pageCell = floor(pageCoordinate);
    vec3 boundaryCell = pageCell;

    if (rayDirection.x > 1e-6)
        boundaryCell.x += 1.0;
    else if (rayDirection.x < -1e-6 &&
             abs(pageCoordinate.x - round(pageCoordinate.x)) <= 1e-5)
        boundaryCell.x -= 1.0;

    if (rayDirection.y > 1e-6)
        boundaryCell.y += 1.0;
    else if (rayDirection.y < -1e-6 &&
             abs(pageCoordinate.y - round(pageCoordinate.y)) <= 1e-5)
        boundaryCell.y -= 1.0;

    if (rayDirection.z > 1e-6)
        boundaryCell.z += 1.0;
    else if (rayDirection.z < -1e-6 &&
             abs(pageCoordinate.z - round(pageCoordinate.z)) <= 1e-5)
        boundaryCell.z -= 1.0;

    vec3 boundaryWorld =
        pc.boundsMin.xyz + boundaryCell * SPARSE_PAGE_WORLD_SIZE;
    float tx = abs(rayDirection.x) < 1e-6
        ? 1e30
        : max((boundaryWorld.x - worldPosition.x) / rayDirection.x, 0.0);
    float ty = abs(rayDirection.y) < 1e-6
        ? 1e30
        : max((boundaryWorld.y - worldPosition.y) / rayDirection.y, 0.0);
    float tz = abs(rayDirection.z) < 1e-6
        ? 1e30
        : max((boundaryWorld.z - worldPosition.z) / rayDirection.z, 0.0);

    return min(tx, min(ty, tz));
}

bool intersectVolumeBounds(
    vec3 rayOrigin,
    vec3 rayDirection,
    vec3 boundsMin,
    vec3 boundsMax,
    out float tNear,
    out float tFar)
{
    vec3 safeDirection = rayDirection;
    safeDirection.x = abs(safeDirection.x) < 1e-7 ? 1e-7 : safeDirection.x;
    safeDirection.y = abs(safeDirection.y) < 1e-7 ? 1e-7 : safeDirection.y;
    safeDirection.z = abs(safeDirection.z) < 1e-7 ? 1e-7 : safeDirection.z;

    vec3 inverseDirection = 1.0 / safeDirection;
    vec3 a = (boundsMin - rayOrigin) * inverseDirection;
    vec3 b = (boundsMax - rayOrigin) * inverseDirection;
    vec3 minimumT = min(a, b);
    vec3 maximumT = max(a, b);

    tNear = max(max(max(minimumT.x, minimumT.y), minimumT.z), 0.0);
    tFar = min(min(maximumT.x, maximumT.y), maximumT.z);
    return tFar >= tNear;
}

// Four-tap tetrahedral gradient is used only after the 4 m source grid's
// far-detail threshold. It cuts two full trilinear SDF reads per visible hit.
vec3 sampleGradientFar(vec3 worldPosition)
{
    const float radius = float(BENCH_SAMPLE_STRIDE) * 0.75;
    float d1 = sampleDistance(worldPosition + vec3( 1.0, -1.0, -1.0) * radius);
    float d2 = sampleDistance(worldPosition + vec3(-1.0, -1.0,  1.0) * radius);
    float d3 = sampleDistance(worldPosition + vec3(-1.0,  1.0, -1.0) * radius);
    float d4 = sampleDistance(worldPosition + vec3( 1.0,  1.0,  1.0) * radius);

    return vec3(
        d1 - d2 - d3 + d4,
       -d1 - d2 + d3 + d4,
       -d1 + d2 - d3 + d4) * (0.25 / radius);
}

vec3 makeCameraRay(vec2 ndc)
{
    float yaw = pc.camera.x;
    float pitch = pc.camera.y;
    float cameraDistance = pc.camera.z;
    float projectionScale = max(pc.camera.w, 1e-3);
    float aspectRatio = pc.viewport.x / max(pc.viewport.y, 1.0);

    vec3 cameraOffset = vec3(
        -cameraDistance * cos(pitch) * sin(yaw),
        cameraDistance * sin(pitch),
        cameraDistance * cos(pitch) * cos(yaw));
    vec3 rayOrigin = pc.target.xyz + cameraOffset;
    vec3 forward = normalize(pc.target.xyz - rayOrigin);
    vec3 rightCandidate = cross(forward, vec3(0.0, 1.0, 0.0));
    vec3 right = dot(rightCandidate, rightCandidate) > 1e-6
        ? normalize(rightCandidate)
        : vec3(1.0, 0.0, 0.0);
    vec3 cameraUp = normalize(cross(right, forward));

    // Positive-height Vulkan viewport: NDC Y=-1 is the top row.
    // The camera basis points up, so the ray's up coefficient is -ndc.y.
    return normalize(
        forward +
        right * (ndc.x * aspectRatio / projectionScale) -
        cameraUp * (ndc.y / projectionScale));
}

vec3 skyColor(vec3 rayDirection)
{
    float daylight = clamp(pc.sun.w, 0.0, 1.0);
    float sky = smoothstep(-0.25, 0.8, rayDirection.y);
    vec3 configuredBackground = clamp(
        vec3(pc.boundsMin.w, pc.boundsMax.w, pc.section.w),
        vec3(0.0), vec3(1.0));
    vec3 nightZenith = configuredBackground * 0.48;
    vec3 nightHorizon = configuredBackground * 0.82;
    vec3 dayZenith = mix(configuredBackground, vec3(0.10, 0.20, 0.31), 0.45);
    vec3 dayHorizon = mix(configuredBackground, vec3(0.42, 0.49, 0.55), 0.55);
    return mix(
        mix(nightHorizon, nightZenith, sky),
        mix(dayHorizon, dayZenith, sky),
        daylight);
}

const float TERRAIN_PI = 3.14159265359;
float terrainPixelHash(vec2 pixel, float seed)
{
    vec3 p = fract(vec3(pixel.xyx) * vec3(0.1031, 0.1030, 0.0973) + seed * 0.11369);
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}


vec3 raymarchStepColor(int steps)
{
    float normalizedSteps = clamp(
        log2(float(steps) + 1.0) /
            log2(float(TERRAIN_MAX_RAY_STEPS) + 1.0),
        0.0,
        1.0);
    vec3 lowColor = vec3(0.04, 0.16, 0.92);
    vec3 middleColor = vec3(0.98, 0.86, 0.12);
    vec3 highColor = vec3(0.96, 0.08, 0.025);
    return normalizedSteps < 0.5
        ? mix(lowColor, middleColor, normalizedSteps * 2.0)
        : mix(middleColor, highColor, (normalizedSteps - 0.5) * 2.0);
}

struct TerrainPbrSample
{
    vec3 albedo;
    vec3 normal;
    float roughness;
    float ao;
    float metallic;
};

int terrainMaterialLayer(uint packedId)
{
    uint id = packedId & 0xffffu;
    return id <= 6u ? int(id) : 0;
}

float terrainMaterialTextureScale(int layer)
{
    return layer == 1 ? 0.22 :
           layer == 2 ? 0.17 :
           layer == 3 ? 0.14 :
           layer == 4 ? 0.20 :
           layer == 5 ? 0.18 :
           layer == 6 ? 0.24 : 0.12;
}

vec3 terrainTriplanarWeights(vec3 geometricNormal)
{
    vec3 weights = pow(abs(geometricNormal), vec3(4.0));
    return weights / max(weights.x + weights.y + weights.z, 1e-5);
}

vec4 sampleTerrainTriplanar(
    sampler2DArray textureArray,
    int layer,
    vec3 worldPosition,
    vec3 geometricNormal,
    vec3 worldDx,
    vec3 worldDy,
    float scale,
    bool farSampling)
{
    float signX = geometricNormal.x < 0.0 ? -1.0 : 1.0;
    float signY = geometricNormal.y < 0.0 ? -1.0 : 1.0;
    float signZ = geometricNormal.z < 0.0 ? -1.0 : 1.0;

    vec2 offsetX = farSampling ? vec2(17.13, 31.71) : vec2(0.0);
    vec2 offsetY = farSampling ? vec2(41.37, 13.29) : vec2(0.0);
    vec2 offsetZ = farSampling ? vec2(23.53, 47.19) : vec2(0.0);

    vec2 uvX = vec2(-signX * worldPosition.z, worldPosition.y) * scale;
    vec2 uvY = vec2(worldPosition.x, -signY * worldPosition.z) * scale;
    vec2 uvZ = vec2(signZ * worldPosition.x, worldPosition.y) * scale;

    vec2 dxX = vec2(-signX * worldDx.z, worldDx.y) * scale;
    vec2 dyX = vec2(-signX * worldDy.z, worldDy.y) * scale;
    vec2 dxY = vec2(worldDx.x, -signY * worldDx.z) * scale;
    vec2 dyY = vec2(worldDy.x, -signY * worldDy.z) * scale;
    vec2 dxZ = vec2(signZ * worldDx.x, worldDx.y) * scale;
    vec2 dyZ = vec2(signZ * worldDy.x, worldDy.y) * scale;

    float textureLayer = float(layer);
    vec4 sampleX = textureGrad(
        textureArray, vec3(uvX + offsetX, textureLayer), dxX, dyX);
    vec4 sampleY = textureGrad(
        textureArray, vec3(uvY + offsetY, textureLayer), dxY, dyY);
    vec4 sampleZ = textureGrad(
        textureArray, vec3(uvZ + offsetZ, textureLayer), dxZ, dyZ);

    vec3 weights = terrainTriplanarWeights(geometricNormal);
    return sampleX * weights.x + sampleY * weights.y + sampleZ * weights.z;
}

vec3 sampleTerrainTriplanarNormal(
    int layer,
    vec3 worldPosition,
    vec3 geometricNormal,
    vec3 worldDx,
    vec3 worldDy,
    float scale,
    bool farSampling)
{
    float signX = geometricNormal.x < 0.0 ? -1.0 : 1.0;
    float signY = geometricNormal.y < 0.0 ? -1.0 : 1.0;
    float signZ = geometricNormal.z < 0.0 ? -1.0 : 1.0;

    vec2 offsetX = farSampling ? vec2(17.13, 31.71) : vec2(0.0);
    vec2 offsetY = farSampling ? vec2(41.37, 13.29) : vec2(0.0);
    vec2 offsetZ = farSampling ? vec2(23.53, 47.19) : vec2(0.0);

    vec2 uvX = vec2(-signX * worldPosition.z, worldPosition.y) * scale;
    vec2 uvY = vec2(worldPosition.x, -signY * worldPosition.z) * scale;
    vec2 uvZ = vec2(signZ * worldPosition.x, worldPosition.y) * scale;

    vec2 dxX = vec2(-signX * worldDx.z, worldDx.y) * scale;
    vec2 dyX = vec2(-signX * worldDy.z, worldDy.y) * scale;
    vec2 dxY = vec2(worldDx.x, -signY * worldDx.z) * scale;
    vec2 dyY = vec2(worldDy.x, -signY * worldDy.z) * scale;
    vec2 dxZ = vec2(signZ * worldDx.x, worldDx.y) * scale;
    vec2 dyZ = vec2(signZ * worldDy.x, worldDy.y) * scale;

    float textureLayer = float(layer);
    vec3 tangentX = textureGrad(
        terrainNormalArray, vec3(uvX + offsetX, textureLayer), dxX, dyX).xyz * 2.0 - 1.0;
    vec3 tangentY = textureGrad(
        terrainNormalArray, vec3(uvY + offsetY, textureLayer), dxY, dyY).xyz * 2.0 - 1.0;
    vec3 tangentZ = textureGrad(
        terrainNormalArray, vec3(uvZ + offsetZ, textureLayer), dxZ, dyZ).xyz * 2.0 - 1.0;

    // Convert each projection's tangent-space normal into world space.
    vec3 normalX = normalize(vec3(signX * tangentX.z, tangentX.y, -signX * tangentX.x));
    vec3 normalY = normalize(vec3(tangentY.x, signY * tangentY.z, -signY * tangentY.y));
    vec3 normalZ = normalize(vec3(signZ * tangentZ.x, tangentZ.y, signZ * tangentZ.z));

    vec3 weights = terrainTriplanarWeights(geometricNormal);
    return normalize(
        normalX * weights.x +
        normalY * weights.y +
        normalZ * weights.z);
}

TerrainPbrSample sampleTerrainPbrForLayer(
    int layer,
    vec3 worldPosition,
    vec3 geometricNormal,
    vec3 worldDx,
    vec3 worldDy,
    float farBlend)
{
    float nearScale = terrainMaterialTextureScale(layer);
    float farScale = nearScale * 0.21;

    TerrainPbrSample result;
    vec4 surface;

    if (farBlend <= 0.001)
    {
        vec4 albedoNear = sampleTerrainTriplanar(
            terrainAlbedoArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, nearScale, false);
        vec4 surfaceNear = sampleTerrainTriplanar(
            terrainSurfaceArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, nearScale, false);
        vec3 normalNear = sampleTerrainTriplanarNormal(
            layer, worldPosition, geometricNormal, worldDx, worldDy,
            nearScale, false);

        result.albedo = albedoNear.rgb;
        result.normal = normalNear;
        surface = surfaceNear;
    }
    else if (farBlend >= 0.999)
    {
        vec4 albedoFar = sampleTerrainTriplanar(
            terrainAlbedoArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, farScale, true);
        vec4 surfaceFar = sampleTerrainTriplanar(
            terrainSurfaceArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, farScale, true);
        vec3 normalFar = sampleTerrainTriplanarNormal(
            layer, worldPosition, geometricNormal, worldDx, worldDy,
            farScale, true);
        normalFar = normalize(mix(geometricNormal, normalFar, 0.45));

        result.albedo = albedoFar.rgb;
        result.normal = normalFar;
        surface = surfaceFar;
    }
    else
    {
        vec4 albedoNear = sampleTerrainTriplanar(
            terrainAlbedoArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, nearScale, false);
        vec4 albedoFar = sampleTerrainTriplanar(
            terrainAlbedoArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, farScale, true);
        vec4 surfaceNear = sampleTerrainTriplanar(
            terrainSurfaceArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, nearScale, false);
        vec4 surfaceFar = sampleTerrainTriplanar(
            terrainSurfaceArray, layer, worldPosition, geometricNormal,
            worldDx, worldDy, farScale, true);
        vec3 normalNear = sampleTerrainTriplanarNormal(
            layer, worldPosition, geometricNormal, worldDx, worldDy,
            nearScale, false);
        vec3 normalFar = sampleTerrainTriplanarNormal(
            layer, worldPosition, geometricNormal, worldDx, worldDy,
            farScale, true);
        normalFar = normalize(mix(geometricNormal, normalFar, 0.45));

        result.albedo = mix(albedoNear.rgb, albedoFar.rgb, farBlend);
        result.normal = normalize(mix(normalNear, normalFar, farBlend));
        surface = mix(surfaceNear, surfaceFar, farBlend);
    }

    result.roughness = clamp(surface.r, 0.06, 0.98);
    result.ao = clamp(surface.g, 0.12, 1.0);
    result.metallic = clamp(surface.b, 0.0, 1.0);
    return result;
}

uint sampleNearestResidentMaterialAt(ivec3 centerSample)
{
    const int searchRadius = 2;
    uint bestMaterial = 0u;
    float bestSurfaceDistance = 1e30;
    float bestSpatialDistance = 1e30;

    for (int z = -searchRadius; z <= searchRadius; ++z)
    for (int y = -searchRadius; y <= searchRadius; ++y)
    for (int x = -searchRadius; x <= searchRadius; ++x)
    {
        ivec3 candidate = centerSample + ivec3(x, y, z);
        uint packedMaterial = sampleMaterialAt(candidate);
        if ((packedMaterial & 0xffffu) == 0u)
            continue;

        float surfaceDistance = abs(sparseValueAt(candidate));
        float spatialDistance = float(x * x + y * y + z * z);
        if (surfaceDistance < bestSurfaceDistance ||
            (abs(surfaceDistance - bestSurfaceDistance) <= 1e-5 &&
             spatialDistance < bestSpatialDistance))
        {
            bestMaterial = packedMaterial;
            bestSurfaceDistance = surfaceDistance;
            bestSpatialDistance = spatialDistance;
        }
    }

    return bestMaterial != 0u ? bestMaterial : 1u;
}

uint sampleSurfaceMaterial(vec3 worldPosition)
{
    ivec3 samplePosition = ivec3(round(
        (worldPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE)));
    uint packedMaterial = sampleMaterialAt(samplePosition);
    if ((packedMaterial & 0xffffu) != 0u)
        return packedMaterial;

    return sampleNearestResidentMaterialAt(samplePosition);
}

TerrainPbrSample sampleBlendedTerrainPbr(
    vec3 worldPosition,
    vec3 geometricNormal,
    vec3 worldDx,
    vec3 worldDy,
    float farBlend)
{
    vec3 localPosition =
        (worldPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE);
    ivec3 base = ivec3(floor(localPosition));
    vec3 fraction = fract(localPosition);

    uint cornerIds[8];
    cornerIds[0] = sampleMaterialAt(base + ivec3(0, 0, 0));
    cornerIds[1] = sampleMaterialAt(base + ivec3(1, 0, 0));
    cornerIds[2] = sampleMaterialAt(base + ivec3(0, 1, 0));
    cornerIds[3] = sampleMaterialAt(base + ivec3(1, 1, 0));
    cornerIds[4] = sampleMaterialAt(base + ivec3(0, 0, 1));
    cornerIds[5] = sampleMaterialAt(base + ivec3(1, 0, 1));
    cornerIds[6] = sampleMaterialAt(base + ivec3(0, 1, 1));
    cornerIds[7] = sampleMaterialAt(base + ivec3(1, 1, 1));

    bool hasMissingMaterial = false;
    for (int corner = 0; corner < 8; ++corner)
        hasMissingMaterial = hasMissingMaterial || ((cornerIds[corner] & 0xffffu) == 0u);

    if (hasMissingMaterial)
    {
        const ivec3 cornerOffsets[8] = ivec3[8](
            ivec3(0, 0, 0), ivec3(1, 0, 0),
            ivec3(0, 1, 0), ivec3(1, 1, 0),
            ivec3(0, 0, 1), ivec3(1, 0, 1),
            ivec3(0, 1, 1), ivec3(1, 1, 1));
        uint nearestMaterial = 0u;
        float nearestSurfaceDistance = 1e30;
        float nearestSpatialDistance = 1e30;

        for (int corner = 0; corner < 8; ++corner)
        {
            uint candidateMaterial = cornerIds[corner];
            if ((candidateMaterial & 0xffffu) == 0u)
                continue;

            ivec3 candidate = base + cornerOffsets[corner];
            float surfaceDistance = abs(sparseValueAt(candidate));
            vec3 delta = vec3(cornerOffsets[corner]) - fraction;
            float spatialDistance = dot(delta, delta);
            if (surfaceDistance < nearestSurfaceDistance ||
                (abs(surfaceDistance - nearestSurfaceDistance) <= 1e-5 &&
                 spatialDistance < nearestSpatialDistance))
            {
                nearestMaterial = candidateMaterial;
                nearestSurfaceDistance = surfaceDistance;
                nearestSpatialDistance = spatialDistance;
            }
        }

        if ((nearestMaterial & 0xffffu) == 0u)
            nearestMaterial = sampleNearestResidentMaterialAt(ivec3(round(localPosition)));
        if ((nearestMaterial & 0xffffu) == 0u)
            nearestMaterial = 1u;

        for (int corner = 0; corner < 8; ++corner)
            if ((cornerIds[corner] & 0xffffu) == 0u)
                cornerIds[corner] = nearestMaterial;
    }

    uint firstId = cornerIds[0] & 0xffffu;
    bool sameMaterial = true;
    for (int corner = 1; corner < 8; ++corner)
        sameMaterial = sameMaterial && ((cornerIds[corner] & 0xffffu) == firstId);

    // This is the common case on uniform terrain: read the source ID at the
    // eight corners, but perform the expensive texture samples only once.
    if (sameMaterial)
    {
        return sampleTerrainPbrForLayer(
            terrainMaterialLayer(firstId),
            worldPosition,
            geometricNormal,
            worldDx,
            worldDy,
            farBlend);
    }

    // Trilinear interpolation is performed on one-hot categorical weights.
    // The integer material IDs themselves are never averaged or interpolated.
    float materialWeights[7];
    for (int layer = 0; layer < 7; ++layer)
        materialWeights[layer] = 0.0;

    float x0 = 1.0 - fraction.x;
    float y0 = 1.0 - fraction.y;
    float z0 = 1.0 - fraction.z;

    materialWeights[terrainMaterialLayer(cornerIds[0])] += x0 * y0 * z0;
    materialWeights[terrainMaterialLayer(cornerIds[1])] += fraction.x * y0 * z0;
    materialWeights[terrainMaterialLayer(cornerIds[2])] += x0 * fraction.y * z0;
    materialWeights[terrainMaterialLayer(cornerIds[3])] += fraction.x * fraction.y * z0;
    materialWeights[terrainMaterialLayer(cornerIds[4])] += x0 * y0 * fraction.z;
    materialWeights[terrainMaterialLayer(cornerIds[5])] += fraction.x * y0 * fraction.z;
    materialWeights[terrainMaterialLayer(cornerIds[6])] += x0 * fraction.y * fraction.z;
    materialWeights[terrainMaterialLayer(cornerIds[7])] += fraction.x * fraction.y * fraction.z;

    TerrainPbrSample result;
    result.albedo = vec3(0.0);
    result.normal = vec3(0.0);
    result.roughness = 0.0;
    result.ao = 0.0;
    result.metallic = 0.0;

    float totalWeight = 0.0;
    for (int layer = 0; layer < 7; ++layer)
    {
        float weight = materialWeights[layer];
        if (weight <= 1e-5)
            continue;

        TerrainPbrSample material = sampleTerrainPbrForLayer(
            layer, worldPosition, geometricNormal, worldDx, worldDy, farBlend);
        result.albedo += material.albedo * weight;
        result.normal += material.normal * weight;
        result.roughness += material.roughness * weight;
        result.ao += material.ao * weight;
        result.metallic += material.metallic * weight;
        totalWeight += weight;
    }

    float inverseWeight = 1.0 / max(totalWeight, 1e-5);
    result.albedo *= inverseWeight;
    result.roughness *= inverseWeight;
    result.ao *= inverseWeight;
    result.metallic *= inverseWeight;
    float normalLengthSquared = dot(result.normal, result.normal);
    result.normal = normalLengthSquared > 1e-8
        ? normalize(result.normal)
        : normalize(geometricNormal);

    if (dot(result.normal, geometricNormal) < 0.0)
        result.normal = -result.normal;
    return result;
}

vec3 fresnelSchlick(float cosine, vec3 f0)
{
    float factor = pow(clamp(1.0 - cosine, 0.0, 1.0), 5.0);
    return f0 + (vec3(1.0) - f0) * factor;
}

float distributionGgx(vec3 normal, vec3 halfVector, float roughness)
{
    float alpha = roughness * roughness;
    float alphaSquared = alpha * alpha;
    float nDotH = max(dot(normal, halfVector), 0.0);
    float denominator = nDotH * nDotH * (alphaSquared - 1.0) + 1.0;
    return alphaSquared / max(TERRAIN_PI * denominator * denominator, 1e-5);
}

float geometrySchlickGgx(float nDotDirection, float roughness)
{
    float k = (roughness + 1.0);
    k = (k * k) * 0.125;
    return nDotDirection / max(nDotDirection * (1.0 - k) + k, 1e-5);
}

vec3 evaluateTerrainPbr(
    TerrainPbrSample material,
    vec3 viewDirection,
    vec3 lightDirection,
    float directIntensity)
{
    vec3 normal = normalize(material.normal);
    float nDotV = max(dot(normal, viewDirection), 1e-4);
    float nDotL = max(dot(normal, lightDirection), 0.0);
    vec3 halfSum = viewDirection + lightDirection;
    vec3 halfVector = dot(halfSum, halfSum) > 1e-6
        ? normalize(halfSum)
        : normal;

    float distribution = distributionGgx(normal, halfVector, material.roughness);
    float geometry = geometrySchlickGgx(nDotV, material.roughness) *
                     geometrySchlickGgx(nDotL, material.roughness);
    vec3 f0 = mix(vec3(0.04), material.albedo, material.metallic);
    vec3 fresnel = fresnelSchlick(max(dot(halfVector, viewDirection), 0.0), f0);
    vec3 specular = distribution * geometry * fresnel /
                    max(4.0 * nDotV * max(nDotL, 1e-4), 1e-4);

    vec3 diffuseWeight = (vec3(1.0) - fresnel) * (1.0 - material.metallic);
    vec3 sunRadiance = vec3(4.0, 3.82, 3.55) * directIntensity;
    vec3 direct = (diffuseWeight * material.albedo / TERRAIN_PI + specular) *
                  sunRadiance * nDotL;

    float skyFactor = clamp(normal.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 skyIrradiance = vec3(0.62, 0.73, 0.88);
    vec3 groundIrradiance = vec3(0.34, 0.27, 0.22);
    vec3 hemisphereRadiance = mix(groundIrradiance, skyIrradiance, skyFactor);

    // Do not let the material AO map extinguish all indirect light in cavities.
    // The ambient floor keeps inverted/underside faces readable when N.L is zero.
    float indirectAo = mix(0.58, 1.0, material.ao);
    vec3 ambientDiffuse = diffuseWeight * material.albedo *
                          hemisphereRadiance * indirectAo * 0.82;
    vec3 ambientSpecular = fresnelSchlick(nDotV, f0) * hemisphereRadiance *
                           indirectAo * (0.055 + (1.0 - material.roughness) * 0.12);

    // Soft wrap extends illumination slightly around grazing surfaces. The
    // back-scatter term is view-weighted and remains separate from direct N.L.
    float signedNdotL = dot(normal, lightDirection);
    float wrappedNdotL = clamp((signedNdotL + 0.45) / 1.45, 0.0, 1.0);
    float backFacingLight = max(-signedNdotL, 0.0);
    float viewToBackLight = max(dot(viewDirection, -lightDirection), 0.0);
    float backScatter = backFacingLight *
                        viewToBackLight * viewToBackLight;
    vec3 wrapBackScatter = diffuseWeight * material.albedo *
        (sunRadiance / TERRAIN_PI) * indirectAo *
        (wrappedNdotL * 0.045 + backScatter * 0.11);

    vec3 linearColor = direct + ambientDiffuse + ambientSpecular + wrapBackScatter;
    // Compact filmic compression keeps bright snow, gold and crystal albedo in range.
    return linearColor / (linearColor + vec3(1.0));
}

// One dominant-axis textureGrad fetch replaces three triplanar PBR-array
// fetches in the far field. At that distance the fog and 4 m SDF dominate.
vec3 sampleTerrainFarAlbedo(
    int layer,
    vec3 worldPosition,
    vec3 geometricNormal,
    vec3 worldDx,
    vec3 worldDy,
    float scale)
{
    vec3 n = abs(geometricNormal);
    vec2 uv;
    vec2 dx;
    vec2 dy;
    vec2 offset;

    if (n.y >= n.x && n.y >= n.z)
    {
        float signY = geometricNormal.y < 0.0 ? -1.0 : 1.0;
        uv = vec2(worldPosition.x, -signY * worldPosition.z) * scale;
        dx = vec2(worldDx.x, -signY * worldDx.z) * scale;
        dy = vec2(worldDy.x, -signY * worldDy.z) * scale;
        offset = vec2(41.37, 13.29);
    }
    else if (n.x >= n.z)
    {
        float signX = geometricNormal.x < 0.0 ? -1.0 : 1.0;
        uv = vec2(-signX * worldPosition.z, worldPosition.y) * scale;
        dx = vec2(-signX * worldDx.z, worldDx.y) * scale;
        dy = vec2(-signX * worldDy.z, worldDy.y) * scale;
        offset = vec2(17.13, 31.71);
    }
    else
    {
        float signZ = geometricNormal.z < 0.0 ? -1.0 : 1.0;
        uv = vec2(signZ * worldPosition.x, worldPosition.y) * scale;
        dx = vec2(signZ * worldDx.x, worldDx.y) * scale;
        dy = vec2(signZ * worldDy.x, worldDy.y) * scale;
        offset = vec2(23.53, 47.19);
    }

    return textureGrad(
        terrainAlbedoArray,
        vec3(uv + offset, float(layer)),
        dx,
        dy).rgb;
}

void main()
{
    // Misses and early-out diagnostics remain behind all scene geometry.
    gl_FragDepth = 1.0;
    initVolumeSampler();
    int diagnosticMode = int(pc.section.z + 0.5);
    int raymarchSteps = 0;

    vec2 uv = gl_FragCoord.xy / pc.viewport.xy;
    vec2 ndc = vec2(uv.x * 2.0 - 1.0, uv.y * 2.0 - 1.0);

    vec3 rayOrigin = pc.target.xyz + vec3(
        -pc.camera.z * cos(pc.camera.y) * sin(pc.camera.x),
        pc.camera.z * sin(pc.camera.y),
        pc.camera.z * cos(pc.camera.y) * cos(pc.camera.x));
    vec3 rayDirection = makeCameraRay(ndc);

    vec3 boundsMin = pc.boundsMin.xyz;
    vec3 boundsMax = pc.boundsMax.xyz;
    bool sliceEnabled = pc.section.y > 0.5;
    if (sliceEnabled)
        boundsMax.y = min(boundsMax.y, pc.section.x);

    float tNear;
    float tFar;
    if (!intersectVolumeBounds(
            rayOrigin, rayDirection, boundsMin, boundsMax, tNear, tFar))
    {
        vec3 missColor = diagnosticMode == 7
            ? raymarchStepColor(0)
            : skyColor(rayDirection);
        outColor = vec4(missColor, 1.0);
        return;
    }

    float maxRayDistance = tFar;
    float t = tNear;
    float previousT = t;
    vec3 initialPosition = rayOrigin + rayDirection * t;
    bool initialPageIsAir = sparseIsAirPage(initialPosition, rayDirection);
    float initialDistance = initialPageIsAir
        ? 8.0
        : sampleDistance(initialPosition);

    if (isnan(initialDistance) || isinf(initialDistance))
    {
        outColor = vec4(vec3(0.012, 0.018, 0.029), 1.0);
        return;
    }

    // NanoVDB sign convention: negative inside solid, positive in air.
    bool startsInside = initialDistance < 0.0;
    bool sectionCut = sliceEnabled &&
        startsInside &&
        abs(initialPosition.y - pc.section.x) <= 0.75;
    bool hit = sectionCut;
    float hitT = t;
    float previousDistance = initialDistance;
    bool previousPageWasAir = initialPageIsAir;

    for (int stepIndex = 0; stepIndex < TERRAIN_MAX_RAY_STEPS && !hit; ++stepIndex)
    {
        raymarchSteps = stepIndex + 1;
        if (t > tFar)
            break;

        vec3 currentPosition = rayOrigin + rayDirection * t;
        bool currentPageIsAir = stepIndex == 0
            ? initialPageIsAir
            : sparseIsAirPage(currentPosition, rayDirection);

        // A sentinel AirPageIndex represents a homogeneous empty 32 m page.
        // Jump to its exact exit face in one iteration; only the next page is
        // sampled, and page-entry bracketing below recovers a boundary hit.
        // A ray that started in solid must sample the first air page to detect
        // its exit crossing; full-page skipping is only valid for air-origin rays.
        if (TERRAIN_AIR_PAGE_DDA_ENABLED && currentPageIsAir && !startsInside)
        {
            float pageExitDistance = sparsePageDdaExitDistance(
                currentPosition, rayDirection);
            float ddaAdvance = min(
                pageExitDistance + 0.05,
                maxRayDistance - t);
            if (ddaAdvance <= 0.0)
                break;

            previousT = t;
            previousDistance = 8.0;
            previousPageWasAir = true;
            t += ddaAdvance;
            if (t >= maxRayDistance)
                break;
            continue;
        }

        float sdfDistance = stepIndex == 0
            ? initialDistance
            : sampleDistance(currentPosition);
        if (isnan(sdfDistance) || isinf(sdfDistance))
            break;

        bool enteredNonEmptyPage = previousPageWasAir && !currentPageIsAir;

        float farStepBlend = smoothstep(20.0, 300.0, t);
        float minStep = mix(
            0.15,
            min(TERRAIN_BASE_FAR_MIN_STEP_MAX_METERS, max(0.5, t * 0.004)),
            farStepBlend);
        // Only the fog-dominated horizon relaxes the minimum step. Near and
        // mid-range surface marching keeps its existing conservative limits.
        float horizonBlend = smoothstep(
            TERRAIN_HORIZON_MIN_STEP_START_METERS,
            TERRAIN_HORIZON_MIN_STEP_FULL_METERS,
            t);
        minStep = mix(minStep, TERRAIN_FAR_MIN_STEP_MAX_METERS, horizonBlend);
        float localStepScale = mix(
            0.75,
            0.85,
            smoothstep(40.0, 400.0, t));
        float hitEpsilon = mix(
            0.015,
            min(0.12, max(0.03, t * 0.0005)),
            farStepBlend);

        // A ray that starts in solid must march all the way to non-negative
        // SDF before accepting the exit surface. A ray from air can stop on
        // the non-negative side within the normal hit tolerance.
        bool reachedSurface = startsInside
            ? sdfDistance >= 0.0
            : sdfDistance <= hitEpsilon;
        if (reachedSurface)
        {
            float refineLowT = previousT;
            float refineHighT = t;
            float refineLowDistance = previousDistance;

            // If a full-page DDA skip landed inside a solid page, probe one
            // 4 m source interval back to recover the near-side bracket.
            if (enteredNonEmptyPage && sdfDistance < 0.0)
            {
                float pageEntryBackT = max(tNear, t - 4.0);
                float pageEntryBackDistance = sampleDistance(
                    rayOrigin + rayDirection * pageEntryBackT);
                if ((pageEntryBackDistance < 0.0) == startsInside)
                {
                    refineLowT = pageEntryBackT;
                    refineLowDistance = pageEntryBackDistance;
                }
            }

            bool lowHasInitialSign = (refineLowDistance < 0.0) == startsInside;
            bool highHasInitialSign = (sdfDistance < 0.0) == startsInside;
            if (refineHighT > refineLowT &&
                lowHasInitialSign != highHasInitialSign)
            {
                // Preserve the geometric bracket with a distance-scaled budget:
                // four refinements near, three at mid-range, and one after 900 m.
                int refinementCount = t > TERRAIN_HORIZON_BISECTION_DISTANCE_METERS
                    ? 1
                    : (t < 250.0 ? 4 : 3);
                for (int refine = 0; refine < refinementCount; ++refine)
                {
                    float middle = (refineLowT + refineHighT) * 0.5;
                    float middleDistance = sampleDistance(
                        rayOrigin + rayDirection * middle);
                    bool midpointHasInitialSign =
                        (middleDistance < 0.0) == startsInside;
                    if (midpointHasInitialSign)
                    {
                        refineLowT = middle;
                        refineLowDistance = middleDistance;
                    }
                    else
                    {
                        refineHighT = middle;
                    }
                }

                // Keep the endpoint on the air side of the zero crossing:
                // refineLowT is outside for rays entering from air, while
                // refineHighT is outside for rays exiting from solid.
                hitT = startsInside ? refineHighT : refineLowT;

                // Re-sample the selected endpoint rather than assuming the
                // bracket survived interpolation/quantization unchanged.
                // If it is still negative, move half a bracket-width outward.
                float exteriorDistance = sampleDistance(
                    rayOrigin + rayDirection * hitT);
                if (exteriorDistance < 0.0)
                {
                    float outwardDirection = startsInside ? 1.0 : -1.0;
                    float outwardStep = max(
                        (refineHighT - refineLowT) * 0.5,
                        0.025);
                    for (int correction = 0;
                         correction < 6 && exteriorDistance < 0.0;
                         ++correction)
                    {
                        float correctedT = clamp(
                            hitT + outwardDirection * outwardStep,
                            tNear,
                            tFar);
                        if (abs(correctedT - hitT) <= 1e-5)
                            break;

                        hitT = correctedT;
                        exteriorDistance = sampleDistance(
                            rayOrigin + rayDirection * hitT);
                        outwardStep *= 2.0;
                    }

                    // For a ray that began in air, tNear is a known-safe
                    // fallback because initialDistance was non-negative.
                    if (!startsInside && exteriorDistance < 0.0)
                        hitT = tNear;
                }
            }
            else
            {
                hitT = t;
            }

            hit = true;
            break;
        }

        previousT = t;
        previousDistance = sdfDistance;
        previousPageWasAir = currentPageIsAir;

        float stepDist = max(abs(sdfDistance) * localStepScale, minStep);
        t += stepDist;
    }

    if (!hit)
    {
        vec3 missColor = diagnosticMode == 7
            ? raymarchStepColor(raymarchSteps)
            : skyColor(rayDirection);
        outColor = vec4(missColor, 1.0);
        return;
    }

    if (diagnosticMode == 7)
    {
        outColor = vec4(raymarchStepColor(raymarchSteps), 1.0);
        return;
    }

    vec3 hitPosition = rayOrigin + rayDirection * hitT;
    vec3 cameraForwardDepth = normalize(pc.target.xyz - rayOrigin);
    float viewDepth = max(dot(hitPosition - rayOrigin, cameraForwardDepth), 0.1);
    const float depthNearPlane = 0.1;
    const float depthFarPlane = 20000.0;
    gl_FragDepth = depthFarPlane / (depthFarPlane - depthNearPlane) -
        (depthFarPlane * depthNearPlane) /
        ((depthFarPlane - depthNearPlane) * viewDepth);
    vec3 normal;
    if (sectionCut)
    {
        normal = vec3(0.0, 1.0, 0.0);
    }
    else
    {
        // Retain the same filtered central-difference surface normal.
        vec3 gradient = hitT > TERRAIN_FAR_SHADING_DISTANCE_METERS
            ? sampleGradientFar(hitPosition)
            : sampleGradient(hitPosition);
        float gradientLengthSquared = dot(gradient, gradient);
        normal = gradientLengthSquared > 1e-8
            ? normalize(gradient)
            : normalize(-rayDirection);
    }

    vec3 materialPosition = hitPosition - normal * 0.5;
    uint materialId = 0u;
    if (diagnosticMode == 1)
        materialId = sampleSurfaceMaterial(materialPosition) & 0xffffu;

    vec3 color = vec3(0.012, 0.018, 0.029);

    // Near and far terrain share the same PBR lighting function. The far
    // path drops the normal/surface maps and material-corner blending only;
    // atmospheric fog then dissolves the distant silhouette into the sky.
    if (diagnosticMode == 0 || diagnosticMode == 2)
    {
        vec3 materialDx = dFdx(materialPosition);
        vec3 materialDy = dFdy(materialPosition);
        vec3 terrainTint = max(
            vec3(pc.viewport.z, pc.viewport.w, pc.target.w),
            vec3(0.0));
        vec3 lightDirection = dot(pc.sun.xyz, pc.sun.xyz) > 1e-6
            ? normalize(pc.sun.xyz)
            : vec3(0.0, 1.0, 0.0);

        float farBlend = smoothstep(
            TERRAIN_FAR_SHADING_BLEND_START_METERS,
            TERRAIN_FAR_SHADING_DISTANCE_METERS,
            hitT);
        vec3 nearColor = vec3(0.0);
        vec3 farColor = vec3(0.0);

        // Detailed PBR is kept through the transition band. It is no longer
        // evaluated after 1000 m, where only the inexpensive far sample runs.
        if (farBlend < 1.0)
        {
            float pbrTextureBlend = smoothstep(90.0, 300.0, hitT);
            TerrainPbrSample nearMaterial = sampleBlendedTerrainPbr(
                materialPosition,
                normal,
                materialDx,
                materialDy,
                pbrTextureBlend);

            if (diagnosticMode == 0)
            {
                nearMaterial.albedo *= mix(vec3(1.0), terrainTint * 2.0, 0.35);
                nearColor = evaluateTerrainPbr(
                    nearMaterial,
                    normalize(-rayDirection),
                    lightDirection,
                    clamp(pc.sun.w, 0.0, 1.0));
            }
            else
            {
                nearColor = nearMaterial.albedo;
            }
        }

        // One material/albedo lookup: no eight-corner categorical blend,
        // no normal-map fetch and no surface-map fetch in the far path.
        if (farBlend > 0.0)
        {
            uint farMaterialId = sampleSurfaceMaterial(materialPosition) & 0xffffu;
            int farLayer = terrainMaterialLayer(farMaterialId);
            float farScale = terrainMaterialTextureScale(farLayer) * 0.21;

            TerrainPbrSample farMaterial;
            farMaterial.albedo = sampleTerrainFarAlbedo(
                farLayer,
                materialPosition,
                normal,
                materialDx,
                materialDy,
                farScale);
            farMaterial.normal = normal;
            farMaterial.roughness = 0.82;
            farMaterial.ao = 0.94;
            farMaterial.metallic = 0.0;

            if (diagnosticMode == 0)
            {
                farMaterial.albedo *= mix(vec3(1.0), terrainTint * 2.0, 0.35);
                farColor = evaluateTerrainPbr(
                    farMaterial,
                    normalize(-rayDirection),
                    lightDirection,
                    clamp(pc.sun.w, 0.0, 1.0));
            }
            else
            {
                // Keep the unlit-albedo diagnostic unlit.
                farColor = farMaterial.albedo;
            }
        }

        color = mix(nearColor, farColor, farBlend);

        if (diagnosticMode == 0)
        {
            float fogAmount = smoothstep(650.0, 1400.0, hitT);
            color = mix(color, skyColor(rayDirection), fogAmount);
        }
    }
    else if (diagnosticMode == 4)
    {
        // Geometry-only lighting diagnostic: avoids PBR and all texture fetches.
        vec3 lightDirection = dot(pc.sun.xyz, pc.sun.xyz) > 1e-6
            ? normalize(pc.sun.xyz)
            : vec3(0.0, 1.0, 0.0);
        float directIntensity = clamp(pc.sun.w, 0.0, 1.0);
        float nDotL = max(dot(normal, lightDirection), 0.0);
        float skyFactor = clamp(normal.y * 0.5 + 0.5, 0.0, 1.0);
        float lighting = clamp(
            0.11 + nDotL * directIntensity * 0.70 + skyFactor * 0.16,
            0.0,
            1.0);
        color = vec3(lighting);
    }
    // SparseBrick diagnostic views intentionally retain their previous meanings.
    if (diagnosticMode == 1)
    {
        // Discrete material IDs, deliberately independent of textures and lighting.
        color = materialId == 0u ? vec3(0.04, 0.04, 0.04) :
            materialId == 1u ? vec3(0.72, 0.72, 0.72) :
            materialId == 2u ? vec3(0.92, 0.42, 0.12) :
            materialId == 3u ? vec3(0.20, 0.56, 0.92) :
            materialId == 4u ? vec3(0.92, 0.20, 0.12) :
            materialId == 5u ? vec3(0.95, 0.82, 0.12) :
            materialId == 6u ? vec3(0.12, 0.82, 0.88) :
                               vec3(1.0, 0.0, 1.0);
    }
    else if (diagnosticMode == 3)
    {
        // This remains the filtered geometric SDF normal, before texture perturbation.
        bool frontFacing = dot(normal, -rayDirection) > 0.0;
        color = frontFacing
            ? normal * 0.5 + 0.5
            : vec3(1.0, 0.20, 0.12);
    }
    else if (diagnosticMode == 5)
    {
        // Expose the exact 4 m nearest-sample Voronoi cells used by material lookup.
        vec3 sampleCoordinate =
            (materialPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE);
        ivec3 nearestSample = ivec3(round(sampleCoordinate));
        vec3 cellColor = vec3(mod(abs(vec3(nearestSample)), 3.0)) * 0.30 + 0.10;
        vec3 toCellBoundary = abs(fract(sampleCoordinate) - vec3(0.5));
        float boundaryDistance = min(
            toCellBoundary.x,
            min(toCellBoundary.y, toCellBoundary.z));
        float boundary = 1.0 - smoothstep(0.015, 0.055, boundaryDistance);
        color = mix(cellColor, vec3(0.015, 0.02, 0.025), boundary * 0.82);
    }
    else if (diagnosticMode == 6)
    {
        // Show the nearest stored Q8 value before trilinear interpolation.
        vec3 sampleCoordinate =
            (materialPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE);
        ivec3 nearestSample = ivec3(round(sampleCoordinate));
        float rawSdf = clamp(sparseValueAt(nearestSample) / 2.0, -1.0, 1.0);
        color = rawSdf < 0.0
            ? mix(vec3(1.0), vec3(0.88, 0.12, 0.08), -rawSdf)
            : mix(vec3(1.0), vec3(0.08, 0.28, 0.92), rawSdf);
    }

#ifndef TERRAIN_USE_NANOVDB
    // Recent edits use a small persistent SSBO: center/radius, bounds min, bounds max.
    int markerCount = clamp(int(terrainEditMarkers[0].x + 0.5), 0, 12);
    for (int markerIndex = 0; markerIndex < markerCount; ++markerIndex)
    {
        int markerBase = 1 + markerIndex * 3;
        vec4 marker = terrainEditMarkers[markerBase];
        vec3 markerDelta = hitPosition - marker.xyz;
        float markerPlaneDistance = abs(dot(markerDelta, normal));
        float markerRadial = length(markerDelta - normal * dot(markerDelta, normal));
        float markerRing = 1.0 -
            smoothstep(0.10, 0.34, abs(markerRadial - marker.w));
        markerRing *= 1.0 - smoothstep(0.35, 0.85, markerPlaneDistance);
        color = mix(color, vec3(0.95, 0.42, 0.12), markerRing * 0.9);

        vec3 boxMin = terrainEditMarkers[markerBase + 1].xyz;
        vec3 boxMax = terrainEditMarkers[markerBase + 2].xyz;
        vec3 boxCenter = (boxMin + boxMax) * 0.5;
        vec3 boxHalfExtent = max((boxMax - boxMin) * 0.5, vec3(0.05));
        vec3 q = abs(hitPosition - boxCenter) - boxHalfExtent;
        float boxDistance = length(max(q, vec3(0.0))) +
            min(max(q.x, max(q.y, q.z)), 0.0);
        float boundsLine = 1.0 - smoothstep(0.08, 0.30, abs(boxDistance));
        color = mix(color, vec3(0.18, 0.90, 1.0), boundsLine * 0.85);
    }

#endif

    // The current brush footprint remains independent from committed edit history.
    float brushRadius = abs(pc.brush.w);
    if (brushRadius > 0.0)
    {
        vec3 brushDelta = hitPosition - pc.brush.xyz;
        float planeDistance = dot(brushDelta, normal);
        float radialDistance = length(brushDelta - normal * planeDistance);
        float ring = 1.0 - smoothstep(0.10, 0.32, abs(radialDistance - brushRadius));
        float inner = 1.0 - smoothstep(brushRadius * 0.65, brushRadius, radialDistance);
        vec3 brushColor = pc.brush.w < 0.0
            ? vec3(0.08, 0.88, 1.0)
            : vec3(0.92, 0.48, 0.16);
        color = mix(color, brushColor, ring * 0.95);
        color = mix(color, brushColor * 0.55, inner * 0.10);
    }

    // Optional AI digital-vision overlay. Each costly pattern is only
    // evaluated when its corresponding uniform intensity is actually enabled.
    if (terrainEditMarkers[0].y > 0.5)
    {
        vec4 aiVisionSettings = terrainEditMarkers[TERRAIN_AI_VISION_SETTINGS_INDEX];
        float noiseIntensity = clamp(aiVisionSettings.y, 0.0, 1.0);
        float gridBrightness = clamp(aiVisionSettings.z, 0.0, 1.0);
        float contourStrength = clamp(aiVisionSettings.w, 0.0, 1.0);

        if (gridBrightness > 0.001)
        {
            vec2 gridCoord = hitPosition.xz * 0.25;
            vec2 gridFootprint = fwidth(gridCoord);
            float gridPixelFootprint = max(gridFootprint.x, gridFootprint.y);
            vec2 gridFraction = fract(gridCoord);
            vec2 gridDistance = min(gridFraction, 1.0 - gridFraction);
            vec2 gridAa = max(gridFootprint, vec2(1e-4));
            float gridX = 1.0 - smoothstep(
                gridAa.x * 0.40, gridAa.x * 1.45, gridDistance.x);
            float gridZ = 1.0 - smoothstep(
                gridAa.y * 0.40, gridAa.y * 1.45, gridDistance.y);

            // Fade the 4 m lattice with distance and suppress it completely
            // once its screen-space derivative footprint exceeds 0.35.
            float gridDistanceFade = 1.0 - smoothstep(60.0, 180.0, hitT);
            float gridAliasFade = 1.0 - smoothstep(0.20, 0.35, gridPixelFootprint);
            float coordinateGrid =
                max(gridX, gridZ) * gridDistanceFade * gridAliasFade;
            color = mix(
                color,
                vec3(0.035, 0.76, 1.0),
                coordinateGrid * gridBrightness * 0.42);
        }

        if (contourStrength > 0.001)
        {
            float contourCoordinate = hitPosition.y * 0.25;
            float contourFraction = fract(contourCoordinate);
            float contourDistance = min(contourFraction, 1.0 - contourFraction);
            float contourFootprint = fwidth(contourCoordinate);
            float contourAa = clamp(contourFootprint, 0.018, 0.065);
            float heightContours = 1.0 - smoothstep(
                contourAa * 0.40, contourAa * 1.50, contourDistance);

            float slopeFactor = smoothstep(
                0.08,
                0.28,
                1.0 - abs(normal.y));
            float contourViewFactor = smoothstep(
                0.10,
                0.32,
                max(dot(normal, -rayDirection), 0.0));
            float contourDistanceFade = 1.0 - smoothstep(220.0, 350.0, hitT);
            heightContours *= slopeFactor * contourDistanceFade * contourViewFactor;
            color = mix(
                color,
                vec3(0.16, 1.0, 0.72),
                heightContours * contourStrength * 0.48);
        }

        vec3 viewDirection = normalize(-rayDirection);
        float grazingAngle = clamp(
            1.0 - abs(dot(normal, viewDirection)),
            0.0,
            1.0);
        float silhouetteHighlight = smoothstep(0.76, 0.98, grazingAngle);
        color = mix(
            color,
            vec3(0.46, 0.94, 1.0),
            silhouetteHighlight * 0.30);

        // Past 300 m, the sensor switches from geometric patterns to a
        // continuous depth ramp. Distant ridgelines retain a restrained rim.
        float depthFog = smoothstep(300.0, 1200.0, hitT);
        vec3 sensorHorizonColor = mix(
            vec3(0.025, 0.105, 0.16),
            skyColor(rayDirection),
            0.72);
        color = mix(color, sensorHorizonColor, depthFog * 0.58);
        color = mix(
            color,
            vec3(0.18, 0.78, 1.0),
            silhouetteHighlight * depthFog * 0.20);

        if (noiseIntensity > 0.001)
        {
            float aiTimeSeconds = terrainEditMarkers[TERRAIN_AI_VISION_TIME_INDEX].x;
            float aiFrameSeed = floor(aiTimeSeconds * 15.0);
            float noiseValue =
                terrainPixelHash(floor(gl_FragCoord.xy), aiFrameSeed) * 2.0 - 1.0;
            float nearNoiseFade = 1.0 - smoothstep(180.0, 350.0, hitT);
            color = clamp(
                color + vec3(noiseValue * noiseIntensity * 0.075 * nearNoiseFade),
                0.0,
                1.0);
        }
    }

    outColor = vec4(color, 1.0);
}
