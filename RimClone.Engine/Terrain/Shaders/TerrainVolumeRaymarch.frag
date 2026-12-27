void initVolumeSampler();
float sampleDistance(vec3 worldPosition);
uint sampleMaterial(vec3 worldPosition);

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
    vec3 nightZenith = vec3(0.006, 0.010, 0.018);
    vec3 nightHorizon = vec3(0.025, 0.042, 0.068);
    vec3 dayZenith = vec3(0.10, 0.20, 0.31);
    vec3 dayHorizon = vec3(0.42, 0.49, 0.55);
    return mix(
        mix(nightHorizon, nightZenith, sky),
        mix(dayHorizon, dayZenith, sky),
        daylight);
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
    float initialDistance = sampleDistance(initialPosition);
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

    for (int stepIndex = 0; stepIndex < 768 && !hit; ++stepIndex)
    {
        if (t > tFar)
            break;

        float distance = stepIndex == 0
            ? initialDistance
            : sampleDistance(rayOrigin + rayDirection * t);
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
        float safeStep = clamp(abs(distance) * 0.78, 0.3, 4.0);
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
        vec3 gradient = vec3(
            sampleDistance(hitPosition + vec3(1.0, 0.0, 0.0)) -
                sampleDistance(hitPosition - vec3(1.0, 0.0, 0.0)),
            sampleDistance(hitPosition + vec3(0.0, 1.0, 0.0)) -
                sampleDistance(hitPosition - vec3(0.0, 1.0, 0.0)),
            sampleDistance(hitPosition + vec3(0.0, 0.0, 1.0)) -
                sampleDistance(hitPosition - vec3(0.0, 0.0, 1.0)));
        float gradientLengthSquared = dot(gradient, gradient);
        normal = gradientLengthSquared > 1e-8
            ? normalize(gradient)
            : normalize(-rayDirection);
    }

    vec3 materialPosition = sectionCut
        ? hitPosition - normal * 0.5
        : hitPosition;
    uint materialFlags = sampleMaterial(materialPosition);
    uint materialId = materialFlags & 0xffffu;
    vec3 materialColor = materialId == 3u
        ? vec3(0.73, 0.78, 0.83)
        : materialId == 2u
            ? vec3(0.42, 0.31, 0.20)
            : materialId == 4u
                ? vec3(0.72, 0.28, 0.10)
                : vec3(0.34, 0.38, 0.41);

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

    // A screen-independent world-space ring previews the active brush footprint.
    if (pc.section.z > 0.5 && pc.brush.w > 0.0)
    {
        vec3 brushDelta = hitPosition - pc.brush.xyz;
        float planeDistance = dot(brushDelta, normal);
        float radialDistance = length(brushDelta - normal * planeDistance);
        float ring = 1.0 - smoothstep(0.10, 0.32, abs(radialDistance - pc.brush.w));
        float inner = 1.0 - smoothstep(pc.brush.w * 0.65, pc.brush.w, radialDistance);
        color = mix(color, vec3(0.92, 0.48, 0.16), ring * 0.95);
        color = mix(color, vec3(0.78, 0.32, 0.10), inner * 0.10);
    }

    outColor = vec4(color, 1.0);
}
