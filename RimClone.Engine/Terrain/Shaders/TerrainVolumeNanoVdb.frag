uint sampleMaterial(vec3 worldPosition)
{
    ivec3 samplePosition = ivec3(round(worldPosition - pc.boundsMin.xyz));
    if (samplePosition.x < 0 || samplePosition.x >= BENCH_SAMPLE_COUNT_X ||
        samplePosition.y < 0 || samplePosition.y >= BENCH_SAMPLE_COUNT_Y ||
        samplePosition.z < 0 || samplePosition.z >= BENCH_SAMPLE_COUNT_Z)
        return 0u;

    ivec3 page = samplePosition / 8;
    ivec3 local = samplePosition - page * 8;
    uint pageIndex = uint((page.z * BENCH_PAGE_COUNT_Y + page.y) * BENCH_PAGE_COUNT_X + page.x);
    uint brickIndex = benchPageTable[pageIndex];
    if (brickIndex == 0xffffffffu)
        return 0u;

    uint localIndex = uint(local.x + local.y * 8 + local.z * 64);
    return benchAttributes[brickIndex * 512u + localIndex];
}

pnanovdb_buf_t nanoBuffer;
pnanovdb_grid_handle_t nanoGrid;
pnanovdb_readaccessor_t nanoAccessor;
uint nanoGridType;

void initVolumeSampler()
{
    nanoBuffer.unused = 0u;
    nanoGrid.address.byte_offset = 0u;
    nanoGridType = pnanovdb_grid_get_grid_type(nanoBuffer, nanoGrid);
    uint gridClass = pnanovdb_grid_get_grid_class(nanoBuffer, nanoGrid);
    if (nanoGridType != PNANOVDB_GRID_TYPE_FLOAT || gridClass != 1u)
        return;

    pnanovdb_tree_handle_t tree = pnanovdb_grid_get_tree(nanoBuffer, nanoGrid);
    pnanovdb_root_handle_t root = pnanovdb_tree_get_root(nanoBuffer, tree);
    pnanovdb_readaccessor_init(nanoAccessor, root);
}

float nanoValueAt(ivec3 coordinate)
{
    // Match TerrainLodSelectionSnapshot.GetDensity below y=0.
    if (coordinate.y < 0)
        return -8.0;

    pnanovdb_address_t address =
        pnanovdb_readaccessor_get_value_address(
            nanoGridType, nanoBuffer, nanoAccessor, coordinate);
    return pnanovdb_read_float(nanoBuffer, address);
}

float sampleDistance(vec3 worldPosition)
{
    pnanovdb_vec3_t indexPosition =
        pnanovdb_grid_world_to_indexf(nanoBuffer, nanoGrid, worldPosition);
    ivec3 base = ivec3(floor(indexPosition));
    vec3 fraction = fract(indexPosition);

    float v000 = nanoValueAt(base + ivec3(0, 0, 0));
    float v100 = nanoValueAt(base + ivec3(1, 0, 0));
    float v010 = nanoValueAt(base + ivec3(0, 1, 0));
    float v110 = nanoValueAt(base + ivec3(1, 1, 0));
    float v001 = nanoValueAt(base + ivec3(0, 0, 1));
    float v101 = nanoValueAt(base + ivec3(1, 0, 1));
    float v011 = nanoValueAt(base + ivec3(0, 1, 1));
    float v111 = nanoValueAt(base + ivec3(1, 1, 1));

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

void sampleDistanceAndGradient(
    vec3 worldPosition,
    out float distance,
    out vec3 gradient)
{
    const float normalStep = 1.0;
    distance = sampleDistance(worldPosition);
    gradient = vec3(
        sampleDistance(worldPosition + vec3(normalStep, 0.0, 0.0)) -
            sampleDistance(worldPosition - vec3(normalStep, 0.0, 0.0)),
        sampleDistance(worldPosition + vec3(0.0, normalStep, 0.0)) -
            sampleDistance(worldPosition - vec3(0.0, normalStep, 0.0)),
        sampleDistance(worldPosition + vec3(0.0, 0.0, normalStep)) -
            sampleDistance(worldPosition - vec3(0.0, 0.0, normalStep))) /
        (2.0 * normalStep);
}
