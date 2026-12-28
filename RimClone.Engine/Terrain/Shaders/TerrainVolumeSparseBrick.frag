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

// Exact derivative of the same trilinear interpolation used by sampleDistance.
// The sample spacing is one metre in all axes, so derivatives are in world units.
void sampleDistanceAndGradient(
    vec3 worldPosition,
    out float distance,
    out vec3 gradient)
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

    distance = mix(z0, z1, fraction.z);

    float dx0 = mix(v100 - v000, v110 - v010, fraction.y);
    float dx1 = mix(v101 - v001, v111 - v011, fraction.y);
    float dy0 = mix(v010 - v000, v110 - v100, fraction.x);
    float dy1 = mix(v011 - v001, v111 - v101, fraction.x);

    gradient = vec3(
        mix(dx0, dx1, fraction.z),
        mix(dy0, dy1, fraction.z),
        z1 - z0) / float(BENCH_SAMPLE_STRIDE);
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
