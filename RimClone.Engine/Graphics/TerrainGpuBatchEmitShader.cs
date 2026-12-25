namespace RimClone.Engine.Graphics;

internal static class TerrainGpuBatchEmitShader
{
    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450
        
        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;
        
        layout(set = 0, binding = 0, std430) readonly buffer SourceSamples { uint sourceWords[]; };
        layout(set = 0, binding = 1, std430) readonly buffer RegularLookup { uint lookupWords[]; };
        layout(set = 0, binding = 2, std430) writeonly buffer OutputVertices { uint outputWords[]; };
        
        struct TerrainNode
        {
            uint cells; uint points; uint minX; uint minY; uint minZ; uint step;
            uint originXBits; uint originYBits; uint originZBits; uint spacingBits;
            uint transitionMask; uint hasEditOverrides; uint widthMetersBits; uint depthMetersBits;
            uint widthSamples; uint heightSamples; uint depthSamples; uint evaluateSdf;
            uint blocksX; uint blocksY; uint blocksZ; uint sourceTableGeneration;
            uint sourceVersionLow; uint sourceVersionHigh; uint nodeGeneration; uint pageCount;
            uint sourceSampleOffset; uint pageMeshIndex; uint outputCapacity;
        };
        layout(set = 0, binding = 9, std430) readonly buffer BatchNodes { TerrainNode nodes[]; };
        #define params (nodes[gl_WorkGroupID.y])
        
        struct BatchJob
        {
            uint activeCellCount;
            uint triangleCount;
            uint outputVertexOffset;
            uint status;
            uint emittedVertexCount;
        };
        layout(set = 0, binding = 4, std430) buffer BatchJobs { BatchJob jobs[]; };
        #define job (jobs[gl_WorkGroupID.y])
        
        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex; uint overflow;
            uint drawVertexCount0; uint drawInstanceCount0;
            uint drawFirstVertex0; uint drawFirstInstance0;
            uint drawVertexCount1; uint drawInstanceCount1;
            uint drawFirstVertex1; uint drawFirstInstance1;
        } allocator;
        
        layout(set = 0, binding = 7, std430) readonly buffer TransitionLookup { uint transitionWords[]; };
        
        const uint TRANSITION_LOC_U[13] = uint[13](
                    0u, 1u, 2u, 0u, 1u, 2u, 0u, 1u, 2u, 0u, 2u, 0u, 2u);
                const uint TRANSITION_LOC_V[13] = uint[13](
                    0u, 0u, 0u, 1u, 1u, 1u, 2u, 2u, 2u, 0u, 0u, 2u, 2u);
                const uint TRANSITION_LOC_SOURCE[13] = uint[13](
                    0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 0u, 2u, 6u, 8u);
        
                uint sampleIndex(uint x, uint y, uint z)
                {
                    return params.sourceSampleOffset + x + params.points * (y + params.points * z);
                }
        
                float sampleAt(uint x, uint y, uint z)
                {
                    return uintBitsToFloat(sourceWords[sampleIndex(x, y, z) * 2u]);
                }
        
                uint resolveMaterialFlags(uint packed, int voxelX, int voxelY, int voxelZ)
                {
                    uint material = packed & 65535u;
                    uint flags = packed & 0xffff0000u;
                    if (material != 0u)
                        return packed;
        
                    float spacing = uintBitsToFloat(params.spacingBits);
                    float localX = float(voxelX) * spacing;
                    float localY = float(voxelY) * spacing;
                    float localZ = float(voxelZ) * spacing;
                    float centerX = uintBitsToFloat(params.widthMetersBits) * 0.5;
                    float centerZ = uintBitsToFloat(params.depthMetersBits) * 0.5;
                    bool insideMassif =
                        abs(localX - centerX) <= 175.0 &&
                        abs(localZ - centerZ) <= 60.0;
                    if (insideMassif && localY >= 29.0 && localY < 48.0)
                        return 2u | flags;
                    if (insideMassif && localY >= 54.0 && localY < 92.0)
                        return 3u | flags;
                    return 1u | flags;
                }
        
                uint materialAt(uint x, uint y, uint z)
                {
                    uint packed = sourceWords[sampleIndex(x, y, z) * 2u + 1u];
                    int voxelX = int(params.minX) + (int(x) - 1) * int(params.step);
                    int voxelY = int(params.minY) + (int(y) - 1) * int(params.step);
                    int voxelZ = int(params.minZ) + (int(z) - 1) * int(params.step);
                    return resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
                }
        
                vec3 gradientAt(uint x, uint y, uint z)
                {
                    return vec3(
                        sampleAt(x + 1u, y, z) - sampleAt(x - 1u, y, z),
                        sampleAt(x, y + 1u, z) - sampleAt(x, y - 1u, z),
                        sampleAt(x, y, z + 1u) - sampleAt(x, y, z - 1u));
                }
        
                vec3 applySecondaryShift(vec3 position, vec3 normal)
                {
                    if (params.transitionMask == 0u)
                        return position;
        
                    float cell = float(params.step);
                    float maximum = float(params.cells) * cell;
                    vec3 delta = vec3(0.0);
                    bool anyNear = false;
        
                    for (int axis = 0; axis < 3; axis++)
                    {
                        float component = position[axis];
                        if (component < cell)
                        {
                            anyNear = true;
                            if ((params.transitionMask & (1u << uint(axis * 2))) == 0u)
                                return position;
                            delta[axis] = 0.25 * (cell - component);
                        }
                        else if (component > maximum - cell)
                        {
                            anyNear = true;
                            if ((params.transitionMask & (1u << uint(axis * 2 + 1))) == 0u)
                                return position;
                            delta[axis] = 0.25 * (maximum - cell - component);
                        }
                    }
        
                    if (!anyNear)
                        return position;
                    return position + (delta - normal * dot(normal, delta));
                }
        
                void createRegularVertex(
                    uint cellX,
                    uint cellY,
                    uint cellZ,
                    uint edgeCode,
                    float cornerDensity[8],
                    out vec3 worldPosition,
                    out vec3 normal)
                {
                    uint v0 = (edgeCode >> 4u) & 15u;
                    uint v1 = edgeCode & 15u;
        
                    uint sample0 = sampleIndex(
                        cellX + 1u + (v0 & 1u),
                        cellY + 1u + ((v0 >> 1u) & 1u),
                        cellZ + 1u + ((v0 >> 2u) & 1u));
                    uint sample1 = sampleIndex(
                        cellX + 1u + (v1 & 1u),
                        cellY + 1u + ((v1 >> 1u) & 1u),
                        cellZ + 1u + ((v1 >> 2u) & 1u));
                    if (sample0 > sample1)
                    {
                        uint swap = v0;
                        v0 = v1;
                        v1 = swap;
                    }
        
                    float d0 = cornerDensity[v0];
                    float d1 = cornerDensity[v1];
                    float t = d1 == 0.0 ? 1.0 : (d0 == 0.0 ? 0.0 : d0 / (d0 - d1));
        
                    vec3 p0 = vec3(
                        float(cellX + (v0 & 1u)),
                        float(cellY + ((v0 >> 1u) & 1u)),
                        float(cellZ + ((v0 >> 2u) & 1u))) * float(params.step);
                    vec3 p1 = vec3(
                        float(cellX + (v1 & 1u)),
                        float(cellY + ((v1 >> 1u) & 1u)),
                        float(cellZ + ((v1 >> 2u) & 1u))) * float(params.step);
        
                    uint x0 = cellX + 1u + (v0 & 1u);
                    uint y0 = cellY + 1u + ((v0 >> 1u) & 1u);
                    uint z0 = cellZ + 1u + ((v0 >> 2u) & 1u);
                    uint x1 = cellX + 1u + (v1 & 1u);
                    uint y1 = cellY + 1u + ((v1 >> 1u) & 1u);
                    uint z1 = cellZ + 1u + ((v1 >> 2u) & 1u);
        
                    vec3 g0 = gradientAt(x0, y0, z0);
                    vec3 g1 = gradientAt(x1, y1, z1);
                    vec3 gradient = g0 + t * (g1 - g0);
                    float gradientLengthSquared = dot(gradient, gradient);
                    normal = gradientLengthSquared > 1e-12
                        ? gradient * inversesqrt(gradientLengthSquared)
                        : vec3(0.0, 1.0, 0.0);
        
                    vec3 localPosition = p0 + t * (p1 - p0);
                    localPosition = applySecondaryShift(localPosition, normal);
                    vec3 origin = vec3(
                        uintBitsToFloat(params.originXBits),
                        uintBitsToFloat(params.originYBits),
                        uintBitsToFloat(params.originZBits));
                    float spacing = uintBitsToFloat(params.spacingBits);
                    worldPosition = origin +
                        (vec3(
                            float(int(params.minX)),
                            float(int(params.minY)),
                            float(int(params.minZ))) + localPosition) * spacing;
                }
        
                uint facePoints()
                {
                    return params.cells * 2u + 3u;
                }
        
                uint faceSampleIndex(uint face, uint layer, int u, int v)
                {
                    uint points = facePoints();
                    uint mainSampleCount = params.points * params.points * params.points;
                    int maximum = int(points) - 1;
                    uint cu = uint(clamp(u + 1, 0, maximum));
                    uint cv = uint(clamp(v + 1, 0, maximum));
                    uint faceSlot = uint(bitCount(
                        params.transitionMask & ((1u << face) - 1u)));
                    return params.sourceSampleOffset + mainSampleCount +
                        (faceSlot * 3u + layer) * points * points + cu + cv * points;
                }
        
                float faceSampleAtLayer(uint face, uint layer, int u, int v)
                {
                    return uintBitsToFloat(
                        sourceWords[faceSampleIndex(face, layer, u, v) * 2u]);
                }
        
                float faceSampleAt(uint face, int u, int v)
                {
                    return faceSampleAtLayer(face, 0u, u, v);
                }
        
                uint faceMaterialAt(uint face, int u, int v, int voxelX, int voxelY, int voxelZ)
                {
                    uint faceSample = faceSampleIndex(face, 0u, u, v);
                    uint packed = sourceWords[faceSample * 2u + 1u];
                    return resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
                }
        
                vec3 transitionLocationPosition(uint face, uint cx, uint cy, uint location)
                {
                    uint axisN = face >> 1u;
                    uint axisU = axisN == 0u ? 1u : 0u;
                    uint axisV = axisN == 2u ? 1u : 2u;
                    uint fineStep = max(params.step >> 1u, 1u);
                    uint u = (2u * cx + TRANSITION_LOC_U[location]) * fineStep;
                    uint v = (2u * cy + TRANSITION_LOC_V[location]) * fineStep;
                    uint plane = (face & 1u) != 0u ? params.cells * params.step : 0u;
        
                    vec3 position = vec3(0.0);
                    position[axisN] = float(plane);
                    position[axisU] = float(u);
                    position[axisV] = float(v);
                    return position;
                }
        
                float transitionLocationDensity(
                    uint face,
                    uint cx,
                    uint cy,
                    uint location)
                {
                    uint sourceLocation = TRANSITION_LOC_SOURCE[location];
                    uint u = 2u * cx + TRANSITION_LOC_U[sourceLocation];
                    uint v = 2u * cy + TRANSITION_LOC_V[sourceLocation];
                    return faceSampleAt(face, int(u), int(v));
                }
        
                vec3 transitionLocationGradient(
                    uint face,
                    uint cx,
                    uint cy,
                    uint location)
                {
                    uint axisN = face >> 1u;
                    uint axisU = axisN == 0u ? 1u : 0u;
                    uint axisV = axisN == 2u ? 1u : 2u;
                    uint fu = 2u * cx + TRANSITION_LOC_U[location];
                    uint fv = 2u * cy + TRANSITION_LOC_V[location];
        
                    uint coarseX = 1u;
                    uint coarseY = 1u;
                    uint coarseZ = 1u;
                    uint coarseU = 1u + fu / 2u;
                    uint coarseV = 1u + fv / 2u;
                    uint coarseN = 1u + (((face & 1u) != 0u) ? params.cells : 0u);
                    if (axisU == 0u) coarseX = coarseU;
                    else if (axisU == 1u) coarseY = coarseU;
                    else coarseZ = coarseU;
                    if (axisV == 0u) coarseX = coarseV;
                    else if (axisV == 1u) coarseY = coarseV;
                    else coarseZ = coarseV;
                    if (axisN == 0u) coarseX = coarseN;
                    else if (axisN == 1u) coarseY = coarseN;
                    else coarseZ = coarseN;
        
                    vec3 gradient = gradientAt(coarseX, coarseY, coarseZ);
                    if (location >= 9u)
                        return gradient;
        
                    int u = int(fu);
                    int v = int(fv);
                    float uGradient =
                        faceSampleAt(face, u + 1, v) -
                        faceSampleAt(face, u - 1, v);
                    float vGradient =
                        faceSampleAt(face, u, v + 1) -
                        faceSampleAt(face, u, v - 1);
                    float normalGradient =
                        faceSampleAtLayer(face, 2u, u, v) -
                        faceSampleAtLayer(face, 1u, u, v);
                    gradient[axisU] = uGradient;
                    gradient[axisV] = vGradient;
                    gradient[axisN] = normalGradient;
                    return gradient;
                }
        
                void createTransitionVertex(
                    uint face,
                    uint cx,
                    uint cy,
                    uint edgeCode,
                    float locationDensity[13],
                    out vec3 worldPosition,
                    out vec3 normal)
                {
                    uint l0 = (edgeCode >> 4u) & 15u;
                    uint l1 = edgeCode & 15u;
                    float d0 = locationDensity[l0];
                    float d1 = locationDensity[l1];
                    float t = d1 == 0.0 ? 1.0 : (d0 == 0.0 ? 0.0 : d0 / (d0 - d1));
                    vec3 p0 = transitionLocationPosition(face, cx, cy, l0);
                    vec3 p1 = transitionLocationPosition(face, cx, cy, l1);
                    vec3 g0 = transitionLocationGradient(face, cx, cy, l0);
                    vec3 g1 = transitionLocationGradient(face, cx, cy, l1);
                    vec3 gradient = g0 + t * (g1 - g0);
                    float gradientLengthSquared = dot(gradient, gradient);
                    normal = gradientLengthSquared > 1e-12
                        ? gradient * inversesqrt(gradientLengthSquared)
                        : vec3(0.0, 1.0, 0.0);
        
                    vec3 localPosition = p0 + t * (p1 - p0);
                    if (l0 >= 9u)
                        localPosition = applySecondaryShift(localPosition, normal);
        
                    vec3 origin = vec3(
                        uintBitsToFloat(params.originXBits),
                        uintBitsToFloat(params.originYBits),
                        uintBitsToFloat(params.originZBits));
                    float spacing = uintBitsToFloat(params.spacingBits);
                    worldPosition = origin +
                        (vec3(
                            float(int(params.minX)),
                            float(int(params.minY)),
                            float(int(params.minZ))) + localPosition) * spacing;
                }
        
                void writeVertex(uint vertex, vec3 position, vec3 normal, uint material)
                {
                    uint dst = vertex * 8u;
                    outputWords[dst + 0u] = floatBitsToUint(position.x);
                    outputWords[dst + 1u] = floatBitsToUint(position.y);
                    outputWords[dst + 2u] = floatBitsToUint(position.z);
                    outputWords[dst + 3u] = floatBitsToUint(normal.x);
                    outputWords[dst + 4u] = floatBitsToUint(normal.y);
                    outputWords[dst + 5u] = floatBitsToUint(normal.z);
                    outputWords[dst + 6u] = material;
                    outputWords[dst + 7u] = params.pageMeshIndex;
                }
        
                void emitTransitionCell(uint face, uint cx, uint cy)
                {
                    uint classOffset = transitionWords[3];
                    uint faceCaseCount = transitionWords[0];
                    uint cellDataOffset = classOffset + faceCaseCount;
                    uint vertexStride = transitionWords[2];
                    uint facePointsValue = facePoints();
        
                    uint caseCode = 0u;
                    float locationDensity[13];
                    for (uint location = 0u; location < 13u; location++)
                        locationDensity[location] = 0.0;
        
                    for (uint location = 0u; location < 9u; location++)
                    {
                        uint u = 2u * cx + TRANSITION_LOC_U[location];
                        uint v = 2u * cy + TRANSITION_LOC_V[location];
                        float density = faceSampleAt(face, int(u), int(v));
                        locationDensity[location] = density;
                        const uint caseWeights[9] = uint[9](
                            0x01u, 0x02u, 0x04u,
                            0x80u, 0x100u, 0x08u,
                            0x40u, 0x20u, 0x10u);
                        if (density < 0.0)
                            caseCode |= caseWeights[location];
                    }
                    locationDensity[9] = locationDensity[0];
                    locationDensity[10] = locationDensity[2];
                    locationDensity[11] = locationDensity[6];
                    locationDensity[12] = locationDensity[8];
        
                    if (caseCode == 0u || caseCode == 511u)
                        return;
        
                    uint classCode = transitionWords[classOffset + caseCode];
                    uint cellClass = classCode & 0x7fu;
                    bool inverted = (classCode & 0x80u) != 0u;
                    uint cellOffset = cellDataOffset + cellClass * 37u;
                    uint geometryCounts = transitionWords[cellOffset];
                    uint vertexCountValue = geometryCounts >> 4u;
                    uint triangleCountValue = geometryCounts & 15u;
                    if (triangleCountValue == 0u)
                        return;
        
                    uint firstSolid = 0u;
                    bool hasMaterial = false;
                    int axisN = int(face >> 1u);
                    int axisU = axisN == 0 ? 1 : 0;
                    int axisV = axisN == 2 ? 1 : 2;
                    int fineStep = int(max(params.step >> 1u, 1u));
                    int plane = ((face & 1u) != 0u)
                        ? int(params.cells * params.step)
                        : 0;
                    uint material = 1u;
                    for (uint location = 0u; location < 9u; location++)
                    {
                        if (locationDensity[location] >= 0.0)
                            continue;
                        uint u = 2u * cx + TRANSITION_LOC_U[location];
                        uint v = 2u * cy + TRANSITION_LOC_V[location];
                        int voxelX = int(params.minX);
                        int voxelY = int(params.minY);
                        int voxelZ = int(params.minZ);
                        if (axisN == 0) voxelX += plane;
                        else if (axisN == 1) voxelY += plane;
                        else voxelZ += plane;
                        int uOffset = int(u) * fineStep;
                        int vOffset = int(v) * fineStep;
                        if (axisU == 0) voxelX += uOffset;
                        else if (axisU == 1) voxelY += uOffset;
                        else voxelZ += uOffset;
                        if (axisV == 0) voxelX += vOffset;
                        else if (axisV == 1) voxelY += vOffset;
                        else voxelZ += vOffset;
        
                        uint packed = sourceWords[
                            faceSampleIndex(face, 0u, int(u), int(v)) * 2u + 1u];
                        material = resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
                        hasMaterial = true;
                        break;
                    }
                    if (!hasMaterial)
                        material = 1u;
        
                    bool basisFlipsWinding =
                        face == 1u || face == 2u || face == 5u;
                    bool flip = inverted != basisFlipsWinding;
                    uint vertexDataOffset = classOffset + faceCaseCount +
                        transitionWords[1] * 37u + caseCode * vertexStride;
        
                    for (uint triangle = 0u; triangle < triangleCountValue; triangle++)
                    {
                        uint a = transitionWords[cellOffset + 1u + triangle * 3u];
                        uint b = transitionWords[cellOffset + 2u + triangle * 3u];
                        uint c = transitionWords[cellOffset + 3u + triangle * 3u];
                        uint edgeA = transitionWords[vertexDataOffset + a];
                        uint edgeB = transitionWords[vertexDataOffset + b];
                        uint edgeC = transitionWords[vertexDataOffset + c];
        
                        vec3 p0, p1, p2;
                        vec3 n0, n1, n2;
                        createTransitionVertex(face, cx, cy, edgeA, locationDensity, p0, n0);
                        createTransitionVertex(face, cx, cy, edgeB, locationDensity, p1, n1);
                        createTransitionVertex(face, cx, cy, edgeC, locationDensity, p2, n2);
                        if (flip)
                        {
                            vec3 pSwap = p1;
                            vec3 nSwap = n1;
                            p1 = p2;
                            n1 = n2;
                            p2 = pSwap;
                            n2 = nSwap;
                        }
        
                        uint firstVertex = atomicAdd(job.emittedVertexCount, 3u);
                            uint requiredVertices = job.triangleCount * 3u;
                            if (firstVertex > requiredVertices ||
                                3u > requiredVertices - firstVertex)
                            {
                                atomicOr(allocator.overflow, 2u);
                                continue;
                            }
                            uint outputVertex = job.outputVertexOffset + firstVertex;
                            if (outputVertex > params.outputCapacity ||
                                3u > params.outputCapacity - outputVertex)
                            {
                                atomicOr(allocator.overflow, 2u);
                                continue;
                            }
                        writeVertex(outputVertex + 0u, p0, n0, material);
                        writeVertex(outputVertex + 1u, p1, n1, material);
                        writeVertex(outputVertex + 2u, p2, n2, material);
                    }
                }
        
                void main()
                {
                    if (job.status != 0u)
                        return;
        
                    uint index = gl_GlobalInvocationID.x;
                    uint cellCount = params.cells * params.cells * params.cells;
                    if (index < cellCount)
                    {
                        uint x = index % params.cells;
                        uint y = (index / params.cells) % params.cells;
                        uint z = index / (params.cells * params.cells);
        
                        uint baseX = x + 1u;
                        uint baseY = y + 1u;
                        uint baseZ = z + 1u;
                        float cornerDensity[8];
                        uint caseCode = 0u;
        
                        for (uint corner = 0u; corner < 8u; corner++)
                        {
                            uint sx = baseX + (corner & 1u);
                            uint sy = baseY + ((corner >> 1u) & 1u);
                            uint sz = baseZ + ((corner >> 2u) & 1u);
                            float d = sampleAt(sx, sy, sz);
                            cornerDensity[corner] = d;
                            if (d < 0.0)
                                caseCode |= 1u << corner;
                        }
        
                        if (caseCode == 0u || caseCode == 255u)
                            return;
        
                        uint classIndex = lookupWords[caseCode];
                        uint cellOffset = 256u + classIndex * 16u;
                        uint geometryCounts = lookupWords[cellOffset];
                        uint triangleCountValue = geometryCounts & 15u;
                        if (triangleCountValue == 0u)
                            return;
        
                        uint material = 1u;
                        for (uint corner = 0u; corner < 8u; corner++)
                        {
                            if (cornerDensity[corner] >= 0.0)
                                continue;
                            uint sx = baseX + (corner & 1u);
                            uint sy = baseY + ((corner >> 1u) & 1u);
                            uint sz = baseZ + ((corner >> 2u) & 1u);
                            material = materialAt(sx, sy, sz);
                            break;
                        }
        
                        for (uint triangle = 0u; triangle < triangleCountValue; triangle++)
                        {
                            uint vIndex0 = lookupWords[cellOffset + 1u + triangle * 3u];
                            uint vIndex1 = lookupWords[cellOffset + 2u + triangle * 3u];
                            uint vIndex2 = lookupWords[cellOffset + 3u + triangle * 3u];
        
                            vec3 p0, p1, p2;
                            vec3 n0, n1, n2;
                            uint vertexOffset = 512u + caseCode * 12u;
                            createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex0], cornerDensity, p0, n0);
                            createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex1], cornerDensity, p1, n1);
                            createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex2], cornerDensity, p2, n2);
        
                            uint firstVertex = atomicAdd(job.emittedVertexCount, 3u);
                            uint requiredVertices = job.triangleCount * 3u;
                            if (firstVertex > requiredVertices ||
                                3u > requiredVertices - firstVertex)
                            {
                                atomicOr(allocator.overflow, 2u);
                                continue;
                            }
                            uint outputVertex = job.outputVertexOffset + firstVertex;
                            if (outputVertex > params.outputCapacity ||
                                3u > params.outputCapacity - outputVertex)
                            {
                                atomicOr(allocator.overflow, 2u);
                                continue;
                            }
                            writeVertex(outputVertex + 0u, p0, n0, material);
                            writeVertex(outputVertex + 1u, p1, n1, material);
                            writeVertex(outputVertex + 2u, p2, n2, material);
                        }
                        return;
                    }
        
                    uint transitionCellCount =
                        uint(bitCount(params.transitionMask)) *
                        params.cells * params.cells;
                    uint transitionIndex = index - cellCount;
                    if (transitionIndex >= transitionCellCount)
                        return;
                    uint cellsPerFace = params.cells * params.cells;
                    uint faceSlot = transitionIndex / cellsPerFace;
                    uint faceCell = transitionIndex - faceSlot * cellsPerFace;
                    uint face = 0u;
                    uint seenFaces = 0u;
                    for (uint candidateFace = 0u; candidateFace < 6u; candidateFace++)
                    {
                        if ((params.transitionMask & (1u << candidateFace)) == 0u)
                            continue;
                        if (seenFaces == faceSlot)
                        {
                            face = candidateFace;
                            break;
                        }
                        seenFaces++;
                    }
                    uint cx = faceCell % params.cells;
                    uint cy = faceCell / params.cells;
                    emitTransitionCell(face, cx, cy);
                }
                
        """u8;
}
