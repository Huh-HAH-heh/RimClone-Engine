namespace RimClone.Engine.Graphics;

internal static class TerrainGpuBatchPrefixSumShader
{
    internal static ReadOnlySpan<byte> Source =>
        """
        #version 450

        layout(local_size_x = 32, local_size_y = 1, local_size_z = 1) in;

        struct BatchJob
        {
            uint activeCellCount; uint triangleCount; uint outputVertexOffset;
            uint status; uint emittedVertexCount;
        };
        layout(set = 0, binding = 4, std430) buffer BatchJobs { BatchJob jobs[]; };

        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex; uint overflow;
            uint drawVertexCount0; uint drawInstanceCount0;
            uint drawFirstVertex0; uint drawFirstInstance0;
            uint drawVertexCount1; uint drawInstanceCount1;
            uint drawFirstVertex1; uint drawFirstInstance1;
        } allocator;

        layout(push_constant) uniform PrefixPush
        {
            uint jobCount;
            uint outputCapacity;
        } params;

        shared uint prefixValues[32];

        void main()
        {
            uint lane = gl_LocalInvocationID.x;
            uint required = lane < params.jobCount
                ? jobs[lane].triangleCount * 3u
                : 0u;
            prefixValues[lane] = required;
            barrier();

            for (uint offset = 1u; offset < 32u; offset <<= 1u)
            {
                uint addend = lane >= offset ? prefixValues[lane - offset] : 0u;
                barrier();
                prefixValues[lane] += addend;
                barrier();
            }

            uint totalRequired = params.jobCount == 0u
                ? 0u
                : prefixValues[params.jobCount - 1u];
            if (lane < params.jobCount)
            {
                jobs[lane].outputVertexOffset = prefixValues[lane] - required;
                jobs[lane].status = totalRequired > params.outputCapacity ? 1u : 0u;
                jobs[lane].emittedVertexCount = 0u;
            }
            if (lane == 0u)
            {
                allocator.nextVertex = totalRequired;
                allocator.overflow = totalRequired > params.outputCapacity ? 1u : 0u;
            }
        }
        """u8;
}
