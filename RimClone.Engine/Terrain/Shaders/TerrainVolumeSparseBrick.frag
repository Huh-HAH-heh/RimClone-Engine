layout(set=0, binding=1, std430) readonly buffer BenchDistanceBuffer
{
    uint benchDistance[];
};

float sparseValueAt(ivec3 samplePosition)
{
    // main's source convention marks the half-space below y=0 as solid.
    if (samplePosition.y < 0)
        return -8.0;
    if (samplePosition.x < 0 || samplePosition.x >= BENCH_SAMPLE_COUNT_X ||
        samplePosition.y >= BENCH_SAMPLE_COUNT_Y ||
        samplePosition.z < 0 || samplePosition.z >= BENCH_SAMPLE_COUNT_Z)
        return 8.0;

    ivec3 page = samplePosition / 8;
    ivec3 local = samplePosition - page * 8;
    uint pageIndex = uint((page.z * BENCH_PAGE_COUNT_Y + page.y) * BENCH_PAGE_COUNT_X + page.x);
    uint brickIndex = benchPageTable[pageIndex];
    if (brickIndex == 0xfffffffeu)
        return -8.0;
    if (brickIndex == 0xffffffffu)
        return 8.0;

    uint localIndex = uint(local.x + local.y * 8 + local.z * 64);
    uint packed = benchDistance[(brickIndex * 512u + localIndex) >> 1u];
    uint shift = (localIndex & 1u) * 16u;
    int quantized = int((packed >> shift) & 0xffffu);
    if (quantized >= 32768)
        quantized -= 65536;
    return float(quantized) * (1.0 / 256.0);
}

float sampleDistance(vec3 worldPosition)
{
    vec3 localPosition = (worldPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE);
    ivec3 base = ivec3(floor(localPosition));
    vec3 fraction = fract(localPosition);

    float v000 = sparseValueAt(base + ivec3(0, 0, 0));
    float v100 = sparseValueAt(base + ivec3(1, 0, 0));
    float v010 = sparseValueAt(base + ivec3(0, 1, 0));
    float v110 = sparseValueAt(base + ivec3(1, 1, 0));
    float v001 = sparseValueAt(base + ivec3(0, 0, 1));
    float v101 = sparseValueAt(base + ivec3(1, 0, 1));
    float v011 = sparseValueAt(base + ivec3(0, 1, 1));
    float v111 = sparseValueAt(base + ivec3(1, 1, 1));

    float z0 = mix(
        mix(v000, v100, fraction.x),
        mix(v010, v110, fraction.x),
        fraction.y);
    float z1 = mix(
        mix(v001, v101, fraction.x),
        mix(v011, v111, fraction.x),
        fraction.y);
    return mix(z0, z1, fraction.z);
}

const float SPARSE_PAGE_WORLD_SIZE = float(8 * BENCH_SAMPLE_STRIDE);
const uint SPARSE_AIR_PAGE_INDEX = 0xffffffffu;

uint sparsePageIndexAt(
    vec3 worldPosition,
    vec3 rayDirection,
    out ivec3 page)
{
    vec3 pageCoordinate =
        (worldPosition - pc.boundsMin.xyz) / SPARSE_PAGE_WORLD_SIZE;
    ivec3 pagePosition = ivec3(floor(pageCoordinate));

    // A position exactly on a page plane belongs to the page the ray enters.
    // This prevents a zero-distance DDA exit when travelling in a negative axis.
    if (rayDirection.x < 0.0 && pageCoordinate.x == round(pageCoordinate.x))
        pagePosition.x--;
    if (rayDirection.y < 0.0 && pageCoordinate.y == round(pageCoordinate.y))
        pagePosition.y--;
    if (rayDirection.z < 0.0 && pageCoordinate.z == round(pageCoordinate.z))
        pagePosition.z--;

    page = clamp(
        pagePosition,
        ivec3(0),
        ivec3(
            BENCH_PAGE_COUNT_X - 1,
            BENCH_PAGE_COUNT_Y - 1,
            BENCH_PAGE_COUNT_Z - 1));
    return uint(
        (page.z * BENCH_PAGE_COUNT_Y + page.y) *
        BENCH_PAGE_COUNT_X + page.x);
}

bool sparseRayNearNonExitPageFace(
    vec3 worldPosition,
    vec3 rayDirection,
    ivec3 page)
{
    vec3 pageMin = pc.boundsMin.xyz +
        vec3(page) * SPARSE_PAGE_WORLD_SIZE;
    vec3 pageMax = min(
        pageMin + vec3(SPARSE_PAGE_WORLD_SIZE),
        pc.boundsMax.xyz);
    float overlap = float(BENCH_SAMPLE_STRIDE);

    // The interpolation footprint can read a neighbouring page within 4 m.
    // Do not skip when such a face is behind the ray or parallel to it;
    // the ray must first leave that neighbour's sampling halo.
    if (rayDirection.x >= -1e-7 && worldPosition.x - pageMin.x <= overlap)
        return true;
    if (rayDirection.x <= 1e-7 && pageMax.x - worldPosition.x <= overlap)
        return true;

    if (rayDirection.y >= -1e-7 && worldPosition.y - pageMin.y <= overlap)
        return true;
    if (rayDirection.y <= 1e-7 && pageMax.y - worldPosition.y <= overlap)
        return true;

    if (rayDirection.z >= -1e-7 && worldPosition.z - pageMin.z <= overlap)
        return true;
    if (rayDirection.z <= 1e-7 && pageMax.z - worldPosition.z <= overlap)
        return true;

    return false;
}

float sparsePageExitDistance(
    vec3 worldPosition,
    vec3 rayDirection,
    ivec3 page)
{
    vec3 pageMin = pc.boundsMin.xyz +
        vec3(page) * SPARSE_PAGE_WORLD_SIZE;
    vec3 pageMax = min(
        pageMin + vec3(SPARSE_PAGE_WORLD_SIZE),
        pc.boundsMax.xyz);

    vec3 axisExit = vec3(1e30);
    if (rayDirection.x > 1e-7)
        axisExit.x = max((pageMax.x - worldPosition.x) / rayDirection.x, 0.0);
    else if (rayDirection.x < -1e-7)
        axisExit.x = max((pageMin.x - worldPosition.x) / rayDirection.x, 0.0);

    if (rayDirection.y > 1e-7)
        axisExit.y = max((pageMax.y - worldPosition.y) / rayDirection.y, 0.0);
    else if (rayDirection.y < -1e-7)
        axisExit.y = max((pageMin.y - worldPosition.y) / rayDirection.y, 0.0);

    if (rayDirection.z > 1e-7)
        axisExit.z = max((pageMax.z - worldPosition.z) / rayDirection.z, 0.0);
    else if (rayDirection.z < -1e-7)
        axisExit.z = max((pageMin.z - worldPosition.z) / rayDirection.z, 0.0);

    return min(axisExit.x, min(axisExit.y, axisExit.z));
}

// Same filtered central-difference normal as before; evaluated once per hit.
vec3 sampleGradient(vec3 worldPosition)
{
    const float radius = float(BENCH_SAMPLE_STRIDE) * 0.75;
    return vec3(
        sampleDistance(worldPosition + vec3(radius, 0.0, 0.0)) -
            sampleDistance(worldPosition - vec3(radius, 0.0, 0.0)),
        sampleDistance(worldPosition + vec3(0.0, radius, 0.0)) -
            sampleDistance(worldPosition - vec3(0.0, radius, 0.0)),
        sampleDistance(worldPosition + vec3(0.0, 0.0, radius)) -
            sampleDistance(worldPosition - vec3(0.0, 0.0, radius))) /
        (2.0 * radius);
}

uint sampleMaterialAt(ivec3 samplePosition)
{
    if (samplePosition.x < 0 || samplePosition.x >= BENCH_SAMPLE_COUNT_X ||
        samplePosition.y < 0 || samplePosition.y >= BENCH_SAMPLE_COUNT_Y ||
        samplePosition.z < 0 || samplePosition.z >= BENCH_SAMPLE_COUNT_Z)
        return 0u;

    ivec3 page = samplePosition / 8;
    ivec3 local = samplePosition - page * 8;
    uint pageIndex = uint((page.z * BENCH_PAGE_COUNT_Y + page.y) * BENCH_PAGE_COUNT_X + page.x);
    uint brickIndex = benchPageTable[pageIndex];
    if (brickIndex >= 0xfffffffeu)
        return 0u;

    uint localIndex = uint(local.x + local.y * 8 + local.z * 64);
    return benchAttributes[brickIndex * 512u + localIndex];
}

uint sampleMaterial(vec3 worldPosition)
{
    ivec3 samplePosition = ivec3(round(
        (worldPosition - pc.boundsMin.xyz) / float(BENCH_SAMPLE_STRIDE)));
    return sampleMaterialAt(samplePosition);
}

void initVolumeSampler()
{
}
