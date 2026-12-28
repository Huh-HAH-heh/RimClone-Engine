void initVolumeSampler();
float sampleDistance(vec3 worldPosition);
void sampleDistanceAndGradient(
    vec3 worldPosition,
    out float distance,
    out vec3 gradient);
uint sampleMaterial(vec3 worldPosition);
uint sampleMaterialAt(ivec3 samplePosition);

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

vec3 makeCameraRay(vec2 ndc)
{
    float yaw = pc.camera.x;
    float pitch = pc.camera.y;
    float cameraDistance = pc.camera.z;
    float aspectRatio = pc.camera.w;

    vec3 cameraOffset = vec3(
        -cameraDistance * cos(pitch) * sin(yaw),
        cameraDistance * sin(pitch),
        cameraDistance * cos(pitch) * cos(yaw));
    vec3 rayOrigin = pc.target.xyz + cameraOffset;
    vec3 forward = normalize(pc.target.xyz - rayOrigin);
    vec3 right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 cameraUp = normalize(cross(right, forward));

    return normalize(
        forward +
        right * (ndc.x * aspectRatio / 2.25) +
        cameraUp * (ndc.y / 2.25));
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

// Convert each categorical ID to its albedo before interpolation. This is
// equivalent to trilinearly accumulating one-hot material weights and blending
// their albedos; numeric material IDs themselves are never interpolated.
vec3 materialColorForId(uint materialFlags)
{
    uint materialId = materialFlags & 0xffffu;
    return materialId == 6u
        ? vec3(0.20, 2.50, 3.20)
        : materialId == 5u
            ? vec3(2.60, 2.10, 0.15)
            : materialId == 4u
                ? vec3(2.60, 0.62, 0.08)
                : materialId == 3u
                    ? vec3(0.62, 0.72, 0.82)
                    : materialId == 2u
                        ? vec3(0.78, 0.62, 0.40)
                        : materialId == 1u
                            ? vec3(1.00, 1.00, 1.00)
                            : vec3(0.88, 0.88, 0.88);
}

vec3 sampleMaterialColor(vec3 worldPosition)
{
    vec3 localPosition =
        (worldPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE);
    ivec3 base = ivec3(floor(localPosition));
    vec3 fraction = fract(localPosition);

    vec3 c000 = materialColorForId(sampleMaterialAt(base + ivec3(0, 0, 0)));
    vec3 c100 = materialColorForId(sampleMaterialAt(base + ivec3(1, 0, 0)));
    vec3 c010 = materialColorForId(sampleMaterialAt(base + ivec3(0, 1, 0)));
    vec3 c110 = materialColorForId(sampleMaterialAt(base + ivec3(1, 1, 0)));
    vec3 c001 = materialColorForId(sampleMaterialAt(base + ivec3(0, 0, 1)));
    vec3 c101 = materialColorForId(sampleMaterialAt(base + ivec3(1, 0, 1)));
    vec3 c011 = materialColorForId(sampleMaterialAt(base + ivec3(0, 1, 1)));
    vec3 c111 = materialColorForId(sampleMaterialAt(base + ivec3(1, 1, 1)));

    vec3 z0 = mix(
        mix(c000, c100, fraction.x),
        mix(c010, c110, fraction.x),
        fraction.y);
    vec3 z1 = mix(
        mix(c001, c101, fraction.x),
        mix(c011, c111, fraction.x),
        fraction.y);
    return mix(z0, z1, fraction.z);
}

void main()
{
    initVolumeSampler();

    vec2 uv = gl_FragCoord.xy / pc.viewport.xy;
    vec2 ndc = vec2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);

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
        outColor = vec4(skyColor(rayDirection), 1.0);
        return;
    }

    float t = tNear;
    float previousT = t;
    vec3 initialPosition = rayOrigin + rayDirection * t;
    float initialDistance;
    vec3 initialGradient;
    sampleDistanceAndGradient(initialPosition, initialDistance, initialGradient);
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

    for (int stepIndex = 0; stepIndex < 2048 && !hit; ++stepIndex)
    {
        if (t > tFar)
            break;

        float distance;
        vec3 distanceGradient;
        if (stepIndex == 0)
        {
            distance = initialDistance;
            distanceGradient = initialGradient;
        }
        else
        {
            sampleDistanceAndGradient(
                rayOrigin + rayDirection * t,
                distance,
                distanceGradient);
        }
        if (isnan(distance) || isinf(distance))
            break;

        bool reachedSurface = startsInside
            ? distance >= -0.075
            : distance <= 0.075;
        if (reachedSurface)
        {
            float low = previousT;
            float high = t;
            for (int refine = 0; refine < 7; ++refine)
            {
                float middle = (low + high) * 0.5;
                float middleDistance = sampleDistance(
                    rayOrigin + rayDirection * middle);
                bool midpointHasInitialSign = (middleDistance < 0.0) == startsInside;
                if (midpointHasInitialSign)
                    low = middle;
                else
                    high = middle;
            }

            hitT = (low + high) * 0.5;
            hit = true;
            break;
        }

        previousT = t;

        // TerrainDensitySource is an implicit height/cave field, not a
        // Euclidean SDF. Divide by its local Lipschitz estimate so steep
        // slopes do not let sphere tracing jump over the zero crossing.
        float localGradientMagnitude = max(length(distanceGradient), 1.0);
        float safeStep = clamp(
            abs(distance) * 0.72 / localGradientMagnitude,
            0.05,
            4.0);
        t += safeStep;
    }

    if (!hit)
    {
        outColor = vec4(skyColor(rayDirection), 1.0);
        return;
    }

    vec3 hitPosition = rayOrigin + rayDirection * hitT;
    vec3 normal;
    if (sectionCut)
    {
        normal = vec3(0.0, 1.0, 0.0);
    }
    else
    {
        // The exact trilinear derivative is piecewise smooth but changes at
        // every 1 m source-cell boundary. Filter it over a sub-cell footprint
        // so voxel-plane discontinuities do not appear as contour bands.
        const float gradientFilterRadius = float(BENCH_SAMPLE_STRIDE) * 0.75;
        vec3 gradient = vec3(
            sampleDistance(hitPosition + vec3(gradientFilterRadius, 0.0, 0.0)) -
                sampleDistance(hitPosition - vec3(gradientFilterRadius, 0.0, 0.0)),
            sampleDistance(hitPosition + vec3(0.0, gradientFilterRadius, 0.0)) -
                sampleDistance(hitPosition - vec3(0.0, gradientFilterRadius, 0.0)),
            sampleDistance(hitPosition + vec3(0.0, 0.0, gradientFilterRadius)) -
                sampleDistance(hitPosition - vec3(0.0, 0.0, gradientFilterRadius))) /
            (2.0 * gradientFilterRadius);
        float gradientLengthSquared = dot(gradient, gradient);
        normal = gradientLengthSquared > 1e-8
            ? normalize(gradient)
            : normalize(-rayDirection);
    }

    vec3 materialPosition = sectionCut
        ? hitPosition - normal * 0.5
        : hitPosition;
    // Keep the nearest categorical ID for raw-ID diagnostics. Rendered albedo
    // uses the trilinear blend of the eight surrounding material samples.
    uint materialFlags = sampleMaterial(materialPosition);
    uint materialId = materialFlags & 0xffffu;
    vec3 materialColor = sampleMaterialColor(materialPosition);

    vec3 unlitMaterialColor = materialColor;
    vec3 terrainTint = max(
        vec3(pc.viewport.z, pc.viewport.w, pc.target.w),
        vec3(0.0));
    materialColor *= mix(vec3(1.0), terrainTint * 2.0, 0.35);

    vec3 lightDirection = normalize(pc.sun.xyz);
    float direct = clamp(pc.sun.w, 0.0, 1.0);
    float diffuse = max(dot(normal, lightDirection), 0.0);
    float ambient = 0.20 + 0.18 * (1.0 - direct);
    float lighting = ambient + diffuse * direct * 0.85;
    vec3 viewDirection = normalize(-rayDirection);
    float fresnel = pow(1.0 - max(dot(normal, viewDirection), 0.0), 3.0);
    vec3 color = materialColor * lighting + vec3(0.10, 0.15, 0.20) * fresnel;

    // SparseBrick diagnostic views isolate attribute sampling, normals and lighting.
    int diagnosticMode = int(pc.section.z + 0.5);
    if (diagnosticMode == 1)
    {
        // Discrete material IDs, deliberately independent of all lighting.
        color = materialId == 0u ? vec3(0.04, 0.04, 0.04) :
            materialId == 1u ? vec3(0.72, 0.72, 0.72) :
            materialId == 2u ? vec3(0.92, 0.42, 0.12) :
            materialId == 3u ? vec3(0.20, 0.56, 0.92) :
            materialId == 4u ? vec3(0.92, 0.20, 0.12) :
            materialId == 5u ? vec3(0.95, 0.82, 0.12) :
            materialId == 6u ? vec3(0.12, 0.82, 0.88) :
                               vec3(1.0, 0.0, 1.0);
    }
    else if (diagnosticMode == 2)
    {
        // Actual material albedo with terrain lighting and altitude tint removed.
        color = unlitMaterialColor;
    }
    else if (diagnosticMode == 3)
    {
        // RGB encodes the filtered SDF normal. Back-facing normals are red.
        bool frontFacing = dot(normal, viewDirection) > 0.0;
        color = frontFacing
            ? normal * 0.5 + 0.5
            : vec3(1.0, 0.20, 0.12);
    }
    else if (diagnosticMode == 4)
    {
        // Isolate the lighting scalar from material and albedo.
        color = vec3(clamp(lighting, 0.0, 1.0));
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

    outColor = vec4(color, 1.0);
}
