namespace RimClone.Engine.Graphics;

internal static class TerrainGpuProceduralCountShader
{
    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0, std430) readonly buffer SourceSamples
        {
            uint sourceWords[];
        };

        layout(set = 0, binding = 1, std430) readonly buffer RegularLookup
        {
            uint lookupWords[];
        };

        layout(set = 0, binding = 4, std430) buffer JobMetadata
        {
            uint activeCellCount;
            uint triangleCount;
            uint outputVertexOffset;
            uint status;
        } job;

        layout(push_constant) uniform CountPush
        {
            uint cells;
            uint points;
        } params;

        uint sampleIndex(uint x, uint y, uint z)
        {
            return x + params.points * (y + params.points * z);
        }

        float sampleAt(uint x, uint y, uint z)
        {
            return uintBitsToFloat(sourceWords[sampleIndex(x, y, z) * 2u]);
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            uint cellCount = params.cells * params.cells * params.cells;
            if (index >= cellCount)
                return;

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
                if (density < 0.0)
                    caseCode |= 1u << corner;
            }

            if (caseCode == 0u || caseCode == 255u)
                return;

            uint cellClass = lookupWords[caseCode];
            uint geometryCounts = lookupWords[256u + cellClass * 16u];
            uint triangles = geometryCounts & 15u;
            atomicAdd(job.activeCellCount, 1u);
            atomicAdd(job.triangleCount, triangles);
        }
        """u8;
}
