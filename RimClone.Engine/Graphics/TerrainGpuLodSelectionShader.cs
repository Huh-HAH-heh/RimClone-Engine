namespace RimClone.Engine.Graphics;

internal static class TerrainGpuLodSelectionShader
{
    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        const uint NODE_VALID = 1u << 0u;
        const uint NODE_HAS_SURFACE = 1u << 1u;
        const uint NODE_FORCE_SPLIT = 1u << 2u;
        const uint NODE_EDITED = 1u << 3u;
        const uint NODE_TOPOLOGY_MISMATCH = 1u << 4u;
        const uint NODE_APPROXIMATE_SURFACE_FREE = 1u << 5u;

        const uint CONTROL_LEAF_COUNT = 0u;
        const uint CONTROL_LEAF_OVERFLOW = 1u;
        const uint CONTROL_BALANCE_SPLITS = 2u;
        const uint CONTROL_REQUEST_OVERFLOW = 3u;
        const uint CONTROL_PRIORITY_COUNTS = 4u;
        const uint CONTROL_MAX_PROJECTED_ERROR = 20u;
        const uint CONTROL_LOD_COUNTS = 21u;

        const uint PRIORITY_BIN_COUNT = 16u;
        const uint PRIORITY_BIN_CAPACITY = 256u;
        const uint PRIORITY_RECORD_WORDS = 7u;
        const uint SELECTED_RECORD_WORDS = 7u;
        const uint MISSING_NODE = 0xffffffffu;

        struct TerrainLodNode
        {
            uint parentIndex;
            uint childBaseIndex;
            uint rootIndex;
            uint lod;
            int x;
            int y;
            int z;
            uint flags;
            float worldErrorMeters;
            uint maximumAllowedLod;
            uint cellSize;
            uint reserved;
        };

        layout(set = 0, binding = 0, std430) readonly buffer NodeTable
        {
            TerrainLodNode nodes[];
        };

        layout(set = 0, binding = 1, std430) buffer BaseSplitState
        {
            uint baseSplit[];
        };

        layout(set = 0, binding = 2, std430) buffer BalanceStateA
        {
            uint balanceA[];
        };

        layout(set = 0, binding = 3, std430) buffer BalanceStateB
        {
            uint balanceB[];
        };

        layout(set = 0, binding = 4, std430) buffer PreviousSplitState
        {
            uint previousSplit[];
        };

        layout(set = 0, binding = 5, std430) writeonly buffer SelectedLeaves
        {
            uint selectedWords[];
        };

        layout(set = 0, binding = 6, std430) buffer SelectionControl
        {
            uint controlWords[];
        };

        layout(set = 0, binding = 7, std430) writeonly buffer PriorityRequests
        {
            uint requestWords[];
        };

        layout(push_constant) uniform LodPush
        {
            uint values[24];
        } p;

        uint currentBalance(uint index)
        {
            return p.values[23] == 0u
                ? balanceA[index]
                : balanceB[index];
        }

        bool isSplit(uint index)
        {
            return baseSplit[index] != 0u || currentBalance(index) != 0u;
        }

        bool isSelectedLeaf(uint index)
        {
            TerrainLodNode node = nodes[index];
            if ((node.flags & NODE_VALID) == 0u || isSplit(index))
                return false;

            uint parent = node.parentIndex;
            while (parent != MISSING_NODE)
            {
                if (!isSplit(parent))
                    return false;
                parent = nodes[parent].parentIndex;
            }
            return true;
        }

        uint levelOffset(uint depth)
        {
            return ((1u << (depth * 3u)) - 1u) / 7u;
        }

        uint findLeafAtCell(int cellX, int cellY, int cellZ)
        {
            if (cellX < 0 || cellY < 0 || cellZ < 0 ||
                uint(cellX) >= p.values[9] ||
                uint(cellY) >= p.values[10] ||
                uint(cellZ) >= p.values[11])
                return MISSING_NODE;

            uint rootSize = p.values[8];
            uint rootX = uint(cellX) / rootSize;
            uint rootY = uint(cellY) / rootSize;
            uint rootZ = uint(cellZ) / rootSize;
            if (rootX >= p.values[3] ||
                rootY >= p.values[4] ||
                rootZ >= p.values[5])
                return MISSING_NODE;

            uint rootIndex = rootX + p.values[3] *
                (rootY + p.values[4] * rootZ);
            uint rootBase = rootIndex * p.values[6];
            uint nodeIndex = rootBase;
            if (!isSplit(nodeIndex))
                return nodeIndex;

            uint localX = uint(cellX) - rootX * rootSize;
            uint localY = uint(cellY) - rootY * rootSize;
            uint localZ = uint(cellZ) - rootZ * rootSize;
            uint path = 0u;

            for (uint depth = 1u; depth <= p.values[12]; depth++)
            {
                uint bit = p.values[7] << (p.values[12] - depth);
                uint child =
                    ((localX & bit) != 0u ? 1u : 0u) |
                    ((localY & bit) != 0u ? 2u : 0u) |
                    ((localZ & bit) != 0u ? 4u : 0u);
                path = path * 8u + child;
                nodeIndex = rootBase + levelOffset(depth) + path;
                if ((nodes[nodeIndex].flags & NODE_VALID) == 0u)
                    return MISSING_NODE;
                if (!isSplit(nodeIndex))
                    return nodeIndex;
            }

            return nodeIndex;
        }

        float distanceToNodeAabb(TerrainLodNode node)
        {
            float spacing = uintBitsToFloat(p.values[19]);
            vec3 origin = vec3(
                uintBitsToFloat(p.values[13]),
                uintBitsToFloat(p.values[14]),
                uintBitsToFloat(p.values[15]));
            vec3 minimum = origin + vec3(
                float(node.x), float(node.y), float(node.z)) *
                float(node.cellSize) * spacing;
            vec3 maximum = minimum + vec3(float(node.cellSize) * spacing);
            vec3 camera = vec3(
                uintBitsToFloat(p.values[16]),
                uintBitsToFloat(p.values[17]),
                uintBitsToFloat(p.values[18]));
            vec3 closest = clamp(camera, minimum, maximum);
            return max(length(camera - closest), 0.1);
        }

        float projectedError(TerrainLodNode node)
        {
            if ((node.flags & NODE_HAS_SURFACE) == 0u)
                return 0.0;
            float depth = distanceToNodeAabb(node);
            float inverseProjection = uintBitsToFloat(p.values[20]);
            return node.worldErrorMeters * inverseProjection / depth;
        }

        void balanceNeighbourAt(
            TerrainLodNode node,
            uint face,
            int uQuarter,
            int vQuarter,
            inout uint splitCount)
        {
            int size = int(node.cellSize);
            int originX = node.x * size;
            int originY = node.y * size;
            int originZ = node.z * size;
            int u = size * uQuarter / 4;
            int v = size * vQuarter / 4;
            int sampleX = originX + size / 2;
            int sampleY = originY + size / 2;
            int sampleZ = originZ + size / 2;

            if (face < 2u)
            {
                sampleY = originY + u;
                sampleZ = originZ + v;
                sampleX = face == 0u ? originX - 1 : originX + size;
            }
            else if (face < 4u)
            {
                sampleX = originX + u;
                sampleZ = originZ + v;
                sampleY = face == 2u ? originY - 1 : originY + size;
            }
            else
            {
                sampleX = originX + u;
                sampleY = originY + v;
                sampleZ = face == 4u ? originZ - 1 : originZ + size;
            }

            uint neighbour = findLeafAtCell(sampleX, sampleY, sampleZ);
            if (neighbour == MISSING_NODE ||
                nodes[neighbour].lod <= node.lod + 1u)
                return;

            uint oldValue = p.values[23] == 0u
                ? atomicOr(balanceB[neighbour], 1u)
                : atomicOr(balanceA[neighbour], 1u);
            if (oldValue == 0u)
                splitCount++;
        }

        void balanceOneFace(
            TerrainLodNode node,
            uint nodeIndex,
            uint face,
            inout uint splitCount)
        {
            balanceNeighbourAt(node, face, 1, 1, splitCount);
            balanceNeighbourAt(node, face, 1, 3, splitCount);
            balanceNeighbourAt(node, face, 3, 1, splitCount);
            balanceNeighbourAt(node, face, 3, 3, splitCount);
        }

        void propagateExistingBalance(uint nodeIndex)
        {
            uint current = currentBalance(nodeIndex);
            if (baseSplit[nodeIndex] == 0u && current == 0u)
                return;

            if (p.values[23] == 0u)
                atomicOr(balanceB[nodeIndex], 1u);
            else
                atomicOr(balanceA[nodeIndex], 1u);
        }

        bool hasFinerNeighbour(
            TerrainLodNode node,
            uint face,
            int uQuarter,
            int vQuarter)
        {
            int size = int(node.cellSize);
            int originX = node.x * size;
            int originY = node.y * size;
            int originZ = node.z * size;
            int u = (size * uQuarter) / 4;
            int v = (size * vQuarter) / 4;
            int x = originX + size / 2;
            int y = originY + size / 2;
            int z = originZ + size / 2;

            if (face < 2u)
            {
                y = originY + u;
                z = originZ + v;
                x = face == 0u ? originX - 1 : originX + size;
            }
            else if (face < 4u)
            {
                x = originX + u;
                z = originZ + v;
                y = face == 2u ? originY - 1 : originY + size;
            }
            else
            {
                x = originX + u;
                y = originY + v;
                z = face == 4u ? originZ - 1 : originZ + size;
            }

            uint neighbour = findLeafAtCell(x, y, z);
            return neighbour != MISSING_NODE &&
                nodes[neighbour].lod < node.lod;
        }

        uint calculateTransitionMask(TerrainLodNode node)
        {
            if (node.lod == 0u)
                return 0u;

            uint mask = 0u;
            for (uint face = 0u; face < 6u; face++)
            {
                bool finer =
                    hasFinerNeighbour(node, face, 1, 1) ||
                    hasFinerNeighbour(node, face, 1, 3) ||
                    hasFinerNeighbour(node, face, 3, 1) ||
                    hasFinerNeighbour(node, face, 3, 3);
                if (finer)
                    mask |= 1u << face;
            }
            return mask;
        }

        void writeSelectedRecord(
            uint outputIndex,
            uint nodeIndex,
            TerrainLodNode node,
            uint transitionMask,
            float priority)
        {
            uint destination = outputIndex * SELECTED_RECORD_WORDS;
            selectedWords[destination + 0u] = nodeIndex;
            selectedWords[destination + 1u] = node.lod;
            selectedWords[destination + 2u] = uint(node.x);
            selectedWords[destination + 3u] = uint(node.y);
            selectedWords[destination + 4u] = uint(node.z);
            selectedWords[destination + 5u] = transitionMask;
            selectedWords[destination + 6u] = floatBitsToUint(priority);
        }

        void writePriorityRecord(
            uint bucket,
            uint bucketIndex,
            uint nodeIndex,
            TerrainLodNode node,
            uint transitionMask,
            float priority)
        {
            uint destination =
                (bucket * PRIORITY_BIN_CAPACITY + bucketIndex) *
                PRIORITY_RECORD_WORDS;
            requestWords[destination + 0u] = nodeIndex;
            requestWords[destination + 1u] = node.lod;
            requestWords[destination + 2u] = uint(node.x);
            requestWords[destination + 3u] = uint(node.y);
            requestWords[destination + 4u] = uint(node.z);
            requestWords[destination + 5u] = transitionMask;
            requestWords[destination + 6u] = floatBitsToUint(priority);
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            if (index >= p.values[1])
                return;

            TerrainLodNode node = nodes[index];
            uint phase = p.values[0];

            if (phase == 0u)
            {
                uint depth = p.values[23];
                if (node.lod != p.values[12] - depth)
                    return;

                // The CPU clears the complete split table before the root pass.
                // Each subsequent depth is evaluated only when its parent was
                // split by an earlier top-down dispatch.
                bool hasSurface =
                    (node.flags & NODE_HAS_SURFACE) != 0u;
                bool approximateFree =
                    (node.flags & NODE_APPROXIMATE_SURFACE_FREE) != 0u;
                if ((node.flags & NODE_VALID) == 0u ||
                    (node.parentIndex != MISSING_NODE &&
                     !isSplit(node.parentIndex)) ||
                    (!hasSurface && !approximateFree &&
                     (node.flags & NODE_FORCE_SPLIT) == 0u) ||
                    node.lod == 0u)
                {
                    baseSplit[index] = 0u;
                    return;
                }

                float targetError = uintBitsToFloat(p.values[21]);
                float projectedDiameter =
                    float(node.cellSize) * uintBitsToFloat(p.values[19]) *
                    uintBitsToFloat(p.values[20]) / distanceToNodeAabb(node);
                float validationThreshold = max(8.0, targetError * 3.0);
                bool validateApproximate =
                    approximateFree && projectedDiameter >= validationThreshold;

                // Coarse bootstrap keeps ordinary surface nodes coarse, but still
                // opens approximate-empty branches near the camera so no possible
                // narrow surface is hidden behind an empty parent.
                bool forced = (node.flags & NODE_FORCE_SPLIT) != 0u;
                if (p.values[22] != 0u)
                {
                    baseSplit[index] =
                        forced || validateApproximate ? 1u : 0u;
                    return;
                }

                float errorPixels = projectedError(node);
                float threshold = targetError *
                    (previousSplit[index] != 0u ? 0.70 : 1.20);
                baseSplit[index] =
                    forced || errorPixels > threshold || validateApproximate ? 1u : 0u;
                return;
            }

            if (phase == 1u)
            {
                if ((node.flags & NODE_VALID) == 0u)
                    return;

                // Ping-pong balancing must carry forward every split from the
                // previous iteration. Without propagation, earlier coarse-node
                // splits disappear when their children become the active leaves.
                propagateExistingBalance(index);
                if (!isSelectedLeaf(index))
                    return;

                uint splitCount = 0u;
                for (uint face = 0u; face < 6u; face++)
                    balanceOneFace(node, index, face, splitCount);
                if (splitCount > 0u)
                    atomicAdd(controlWords[CONTROL_BALANCE_SPLITS], splitCount);
                return;
            }

            if (phase != 2u)
                return;

            uint split = isSplit(index) ? 1u : 0u;
            previousSplit[index] = split;
            if (!isSelectedLeaf(index) ||
                (node.flags & NODE_HAS_SURFACE) == 0u)
                return;

            uint transitionMask = calculateTransitionMask(node);
            float errorPixels = projectedError(node);
            float targetError = max(uintBitsToFloat(p.values[21]), 0.001);
            float depth = distanceToNodeAabb(node);
            float priority = errorPixels / targetError +
                2.0 / (1.0 + depth / float(p.values[8]));
            if ((node.flags & NODE_EDITED) != 0u)
                priority += 16.0;
            if ((node.flags & NODE_FORCE_SPLIT) != 0u)
                priority += 4.0;

            uint outputIndex = atomicAdd(
                controlWords[CONTROL_LEAF_COUNT], 1u);
            if (outputIndex < p.values[1])
            {
                writeSelectedRecord(
                    outputIndex, index, node, transitionMask, priority);
                atomicAdd(
                    controlWords[CONTROL_LOD_COUNTS + node.lod], 1u);
            }
            else
            {
                atomicOr(controlWords[CONTROL_LEAF_OVERFLOW], 1u);
            }

            atomicMax(
                controlWords[CONTROL_MAX_PROJECTED_ERROR],
                floatBitsToUint(errorPixels));

            uint bucket = uint(clamp(
                floor(log2(1.0 + priority) * 4.0),
                0.0,
                float(PRIORITY_BIN_COUNT - 1u)));
            uint bucketIndex = atomicAdd(
                controlWords[CONTROL_PRIORITY_COUNTS + bucket], 1u);
            if (bucketIndex < PRIORITY_BIN_CAPACITY)
            {
                writePriorityRecord(
                    bucket, bucketIndex, index, node,
                    transitionMask, priority);
            }
            else
            {
                atomicOr(controlWords[CONTROL_REQUEST_OVERFLOW], 1u);
            }
        }
        """u8;
}
