void initVolumeSampler();
float sampleDistance(vec3 worldPosition);
uint sampleMaterial(vec3 worldPosition);

bool intersectVolumeBounds(
    vec3 rayOrigin,
    vec3 rayDirection,
    out float tNear,
    out float tFar)
{
    vec3 safeDirection = rayDirection;
    safeDirection.x = abs(safeDirection.x) < 1e-7 ? 1e-7 : safeDirection.x;
    safeDirection.y = abs(safeDirection.y) < 1e-7 ? 1e-7 : safeDirection.y;
    safeDirection.z = abs(safeDirection.z) < 1e-7 ? 1e-7 : safeDirection.z;

    vec3 inverseDirection = 1.0 / safeDirection;
    vec3 a = (pc.boundsMin.xyz - rayOrigin) * inverseDirection;
    vec3 b = (pc.boundsMax.xyz - rayOrigin) * inverseDirection;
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

    float tNear;
    float tFar;
    if (!intersectVolumeBounds(rayOrigin, rayDirection, tNear, tFar))
    {
        float sky = smoothstep(-0.25, 0.8, rayDirection.y);
        outColor = vec4(
            mix(vec3(0.006, 0.010, 0.018), vec3(0.025, 0.042, 0.068), sky),
            1.0);
        return;
    }

    float t = tNear;
    float previousT = t;
    float initialDistance = sampleDistance(rayOrigin + rayDirection * t);
    if (isnan(initialDistance) || isinf(initialDistance))
    {
        outColor = vec4(vec3(0.012, 0.018, 0.029), 1.0);
        return;
    }

    // NanoVDB sign convention: negative inside solid, positive in air.
    bool startsInside = initialDistance < 0.0;
    bool hit = false;
    float hitT = t;

    for (int stepIndex = 0; stepIndex < 768; ++stepIndex)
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
        float sky = smoothstep(-0.25, 0.8, rayDirection.y);
        outColor = vec4(
            mix(vec3(0.006, 0.010, 0.018), vec3(0.025, 0.042, 0.068), sky),
            1.0);
        return;
    }

    vec3 hitPosition = rayOrigin + rayDirection * hitT;
    vec3 gradient = vec3(
        sampleDistance(hitPosition + vec3(1.0, 0.0, 0.0)) -
            sampleDistance(hitPosition - vec3(1.0, 0.0, 0.0)),
        sampleDistance(hitPosition + vec3(0.0, 1.0, 0.0)) -
            sampleDistance(hitPosition - vec3(0.0, 1.0, 0.0)),
        sampleDistance(hitPosition + vec3(0.0, 0.0, 1.0)) -
            sampleDistance(hitPosition - vec3(0.0, 0.0, 1.0)));
    float gradientLengthSquared = dot(gradient, gradient);
    vec3 normal = gradientLengthSquared > 1e-8
        ? normalize(gradient)
        : normalize(-rayDirection);

    uint materialId = sampleMaterial(hitPosition) & 0xffffu;
    uint flags = sampleMaterial(hitPosition) >> 16;
    vec3 baseColor = materialId == 3u
        ? vec3(0.73, 0.78, 0.83)
        : materialId == 2u
            ? vec3(0.42, 0.31, 0.20)
            : vec3(0.34, 0.38, 0.41);
    if ((flags & 1u) != 0u)
        baseColor *= vec3(0.78, 0.86, 0.92);

    vec3 lightDirection = normalize(vec3(-0.45, 0.82, 0.36));
    float diffuse = max(dot(normal, lightDirection), 0.0);
    float fresnel = pow(1.0 - max(dot(normal, -rayDirection), 0.0), 3.0);
    float lighting = 0.18 + diffuse * 0.82;
    vec3 color = baseColor * lighting + vec3(0.10, 0.15, 0.20) * fresnel;
    outColor = vec4(color, 1.0);
}
