uint sampleMaterial(vec3 worldPosition)
{
    ivec3 samplePosition = ivec3(round(worldPosition - pc.boundsMin.xyz));
    if (samplePosition.x < 0 || samplePosition.x >= 1536 ||
        samplePosition.y < 0 || samplePosition.y >= 104 ||
        samplePosition.z < 0 || samplePosition.z >= 1024)
        return 0u;

    ivec3 page = samplePosition / 8;
    ivec3 local = samplePosition - page * 8;
    uint pageIndex = uint((page.z * 13 + page.y) * 192 + page.x);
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

float sampleDistance(vec3 worldPosition)
{
    pnanovdb_vec3_t indexPosition =
        pnanovdb_grid_world_to_indexf(nanoBuffer, nanoGrid, worldPosition);
    ivec3 coordinate = ivec3(round(indexPosition));
    pnanovdb_address_t address =
        pnanovdb_readaccessor_get_value_address(
            nanoGridType, nanoBuffer, nanoAccessor, coordinate);
    return pnanovdb_read_float(nanoBuffer, address);
}
