namespace RimClone.Engine.Graphics;

internal static class TerrainGpuProceduralCountShader
{
    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0, std430) readonly buffer SourceSamples { uint sourceWords[]; };
        layout(set = 0, binding = 1, std430) readonly buffer RegularLookup { uint lookupWords[]; };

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
            uint activeCellCount; uint triangleCount; uint outputVertexOffset;
            uint status; uint emittedVertexCount;
        };
        layout(set = 0, binding = 4, std430) buffer BatchJobs { BatchJob jobs[]; };
        #define job (jobs[gl_WorkGroupID.y])

        layout(set = 0, binding = 7, std430) readonly buffer TransitionLookup { uint transitionWords[]; };

        const uint TRANSITION_CASE_WEIGHT[9] = uint[9](
            0x01u, 0x02u, 0x04u,
            0x80u, 0x100u, 0x08u,
            0x40u, 0x20u, 0x10u);
        const uint TRANSITION_LOC_U[9] = uint[9](0u, 1u, 2u, 0u, 1u, 2u, 0u, 1u, 2u);
        const uint TRANSITION_LOC_V[9] = uint[9](0u, 0u, 0u, 1u, 1u, 1u, 2u, 2u, 2u);

        uint sampleIndex(uint x, uint y, uint z)
        {
            return params.sourceSampleOffset +
                x + params.points * (y + params.points * z);
        }

        float sampleAt(uint x, uint y, uint z)
        {
            return uintBitsToFloat(sourceWords[sampleIndex(x, y, z) * 2u]);
        }

        float faceSampleAt(uint face, uint u, uint v)
        {
            uint facePoints = params.cells * 2u + 3u;
            uint mainSamples = params.points * params.points * params.points;
            uint faceSlot = uint(bitCount(params.transitionMask & ((1u << face) - 1u)));
            uint faceSample = params.sourceSampleOffset + mainSamples +
                faceSlot * 3u * facePoints * facePoints +
                (u + 1u) + (v + 1u) * facePoints;
            return uintBitsToFloat(sourceWords[faceSample * 2u]);
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            uint cellCount = params.cells * params.cells * params.cells;
            uint transitionCellCount =
                uint(bitCount(params.transitionMask)) * params.cells * params.cells;
            if (index >= cellCount + transitionCellCount)
                return;

            if (index < cellCount)
            {
                uint x = index % params.cells;
                uint y = (index / params.cells) % params.cells;
                uint z = index / (params.cells * params.cells);
                uint baseX = x + 1u;
                uint baseY = y + 1u;
                uint baseZ = z + 1u;
                uint caseCode = 0u;
                for (uint corner = 0u; corner < 8u; corner++)
                {
                    float density = sampleAt(
                        baseX + (corner & 1u),
                        baseY + ((corner >> 1u) & 1u),
                        baseZ + ((corner >> 2u) & 1u));
                    if (density < 0.0) caseCode |= 1u << corner;
                }
                if (caseCode == 0u || caseCode == 255u) return;
                uint cellClass = lookupWords[caseCode];
                uint geometryCounts = lookupWords[256u + cellClass * 16u];
                atomicAdd(job.activeCellCount, 1u);
                atomicAdd(job.triangleCount, geometryCounts & 15u);
                return;
            }

            uint transitionIndex = index - cellCount;
            uint cellsPerFace = params.cells * params.cells;
            uint faceSlot = transitionIndex / cellsPerFace;
            uint faceCell = transitionIndex - faceSlot * cellsPerFace;
            uint face = 0u;
            uint seenFaces = 0u;
            for (uint candidateFace = 0u; candidateFace < 6u; candidateFace++)
            {
                if ((params.transitionMask & (1u << candidateFace)) == 0u) continue;
                if (seenFaces == faceSlot) { face = candidateFace; break; }
                seenFaces++;
            }
            uint cx = faceCell % params.cells;
            uint cy = faceCell / params.cells;
            uint caseCode = 0u;
            for (uint location = 0u; location < 9u; location++)
            {
                uint u = 2u * cx + TRANSITION_LOC_U[location];
                uint v = 2u * cy + TRANSITION_LOC_V[location];
                if (faceSampleAt(face, u, v) < 0.0)
                    caseCode |= TRANSITION_CASE_WEIGHT[location];
            }
            if (caseCode == 0u || caseCode == 511u) return;

            uint faceCaseCount = transitionWords[0];
            uint classOffset = transitionWords[3];
            uint cellDataOffset = classOffset + faceCaseCount;
            uint classCode = transitionWords[classOffset + caseCode];
            uint classIndex = classCode & 0x7fu;
            uint geometryCounts = transitionWords[cellDataOffset + classIndex * 37u];
            uint triangles = geometryCounts & 15u;
            if (triangles == 0u) return;
            atomicAdd(job.activeCellCount, 1u);
            atomicAdd(job.triangleCount, triangles);
        }
        """u8;
}
