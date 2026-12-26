float sampleNanoVdb(
    pnanovdb_buf_t buf,
    uint gridType,
    inout pnanovdb_readaccessor_t accessor,
    vec3 worldPosition,
    vec3 voxelSize)
{
    ivec3 coordinate = ivec3(floor(worldPosition / voxelSize + vec3(0.5)));
    pnanovdb_address_t address =
        pnanovdb_readaccessor_get_value_address(
            gridType, buf, accessor, coordinate);
    return pnanovdb_read_float(buf, address);
}

vec3 estimateNormal(
    pnanovdb_buf_t buf,
    uint gridType,
    inout pnanovdb_readaccessor_t accessor,
    vec3 p,
    vec3 voxelSize)
{
    vec3 dx = vec3(voxelSize.x, 0.0, 0.0);
    vec3 dy = vec3(0.0, voxelSize.y, 0.0);
    vec3 dz = vec3(0.0, 0.0, voxelSize.z);
    return normalize(vec3(
        sampleNanoVdb(buf, gridType, accessor, p + dx, voxelSize) -
            sampleNanoVdb(buf, gridType, accessor, p - dx, voxelSize),
        sampleNanoVdb(buf, gridType, accessor, p + dy, voxelSize) -
            sampleNanoVdb(buf, gridType, accessor, p - dy, voxelSize),
        sampleNanoVdb(buf, gridType, accessor, p + dz, voxelSize) -
            sampleNanoVdb(buf, gridType, accessor, p - dz, voxelSize)));
}

bool intersectBoundsSphere(vec3 ro, vec3 rd, float radius, out float tNear, out float tFar)
{
    float b = dot(ro, rd);
    float c = dot(ro, ro) - radius * radius;
    float discriminant = b * b - c;
    if (discriminant < 0.0)
    {
        tNear = 0.0;
        tFar = 0.0;
        return false;
    }

    float root = sqrt(discriminant);
    tNear = -b - root;
    tFar = -b + root;
    return tFar >= 0.0;
}

void main()
{
    pnanovdb_buf_t buf;
    buf.unused = 0u;

    pnanovdb_grid_handle_t grid;
    grid.address.byte_offset = 0u;

    uint gridType = pnanovdb_grid_get_grid_type(buf, grid);
    uint gridClass = pnanovdb_grid_get_grid_class(buf, grid);
    if (gridType != PNANOVDB_GRID_TYPE_FLOAT || gridClass != 1u)
    {
        outColor = vec4(0.35, 0.015, 0.02, 1.0);
        return;
    }

    pnanovdb_tree_handle_t tree = pnanovdb_grid_get_tree(buf, grid);
    pnanovdb_root_handle_t root = pnanovdb_tree_get_root(buf, tree);
    pnanovdb_readaccessor_t accessor;
    pnanovdb_readaccessor_init(accessor, root);

    vec2 uv = gl_FragCoord.xy / pc.viewport.xy;
    vec2 ndc = vec2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);

    float cy = cos(pc.camera.x);
    float sy = sin(pc.camera.x);
    float cp = cos(pc.camera.y);
    float sp = sin(pc.camera.y);

    vec3 cameraOffset = vec3(
        -pc.camera.z * cp * sy,
        pc.camera.z * sp,
        pc.camera.z * cp * cy);
    vec3 forward = normalize(-cameraOffset);
    vec3 right = normalize(cross(forward, vec3(0.0, 1.0, 0.0)));
    vec3 up = normalize(cross(right, forward));
    vec3 rayDirection = normalize(
        forward +
        right * (ndc.x * pc.camera.w * 0.44444445) +
        up * (ndc.y * 0.44444445));

    vec3 voxelSize = pc.volume.xyz;
    float boundRadius = pc.volume.w;
    float tNear;
    float tFar;
    if (!intersectBoundsSphere(cameraOffset, rayDirection, boundRadius, tNear, tFar))
    {
        outColor = vec4(vec3(0.012, 0.018, 0.029), 1.0);
        return;
    }

    float t = max(tNear, 0.0);
    float previousT = t;
    bool hit = false;
    float hitT = t;

    for (int stepIndex = 0; stepIndex < 192; ++stepIndex)
    {
        if (t > tFar)
            break;

        vec3 position = cameraOffset + rayDirection * t;
        float distance = sampleNanoVdb(buf, gridType, accessor, position, voxelSize);
        if (!isnan(distance) && !isinf(distance) && distance <= 0.22)
        {
            float lo = previousT;
            float hi = t;
            for (int refine = 0; refine < 5; ++refine)
            {
                float mid = (lo + hi) * 0.5;
                float midDistance = sampleNanoVdb(
                    buf, gridType, accessor,
                    cameraOffset + rayDirection * mid, voxelSize);
                if (midDistance > 0.0)
                    lo = mid;
                else
                    hi = mid;
            }
            hitT = (lo + hi) * 0.5;
            hit = true;
            break;
        }

        previousT = t;
        t += clamp(max(distance * 0.78, 0.25), 0.25, 3.0);
    }

    if (!hit)
    {
        float horizon = smoothstep(-0.2, 0.7, rayDirection.y);
        vec3 background = mix(
            vec3(0.009, 0.014, 0.024),
            vec3(0.035, 0.055, 0.082),
            horizon);
        outColor = vec4(background, 1.0);
        return;
    }

    vec3 hitPosition = cameraOffset + rayDirection * hitT;
    vec3 normal = estimateNormal(buf, gridType, accessor, hitPosition, voxelSize);
    vec3 lightDirection = normalize(vec3(-0.45, 0.82, 0.36));
    float diffuse = max(dot(normal, lightDirection), 0.0);
    float rim = pow(1.0 - max(dot(normal, -rayDirection), 0.0), 3.0);
    float lighting = 0.18 + diffuse * 0.82;
    vec3 baseColor = vec3(0.36, 0.43, 0.49);
    vec3 color = baseColor * lighting + vec3(0.12, 0.18, 0.23) * rim;
    outColor = vec4(color, 1.0);
}
