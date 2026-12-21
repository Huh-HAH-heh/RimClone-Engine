using Brutal;
using Brutal.VulkanApi;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int GpuTimestampQueryCount = 12;
    private const int GpuTimestampFrameStart = 0;
    private const int GpuTimestampComputeStart = 1;
    private const int GpuTimestampComputeEnd = 2;
    private const int GpuTimestampSkyStart = 3;
    private const int GpuTimestampSkyEnd = 4;
    private const int GpuTimestampTerrainStart = 5;
    private const int GpuTimestampTerrainEnd = 6;
    private const int GpuTimestampOverlayStart = 7;
    private const int GpuTimestampOverlayEnd = 8;
    private const int GpuTimestampGuiStart = 9;
    private const int GpuTimestampGuiEnd = 10;
    private const int GpuTimestampFrameEnd = 11;

    private long _gpuTimestampSamples;
    private double _gpuFrameMilliseconds;
    private double _gpuComputeMilliseconds;
    private double _gpuSkyMilliseconds;
    private double _gpuTerrainMilliseconds;
    private double _gpuOverlayMilliseconds;
    private double _gpuGuiMilliseconds;

    private void InitializeGpuTimestampQueries()
    {
        if (!_gpuTimestampSupported)
        {
            TerrainDiagnostics.Gpu(
                $"GPU_TIMESTAMPS_DISABLED validBits={_timestampValidBits} " +
                $"reason=graphics-compute-timestamps-unsupported");
            return;
        }

        for (int i = 0; i < _frames.Length; i++)
        {
            VkQueryPoolCreateInfo createInfo = new()
            {
                QueryType = VkQueryType.Timestamp,
                QueryCount = GpuTimestampQueryCount
            };

            VkQueryPool pool = default;
            VkResult result = _device.PInvoke.vkCreateQueryPool.Invoke(
                _device.Handle,
                &createInfo,
                null,
                &pool);

            if (result != VkResult.Success)
            {
                for (int created = 0; created < i; created++)
                {
                    VkQueryPool existing = _frames[created].TimestampPool;
                    if (!existing.IsNull())
                    {
                        _device.PInvoke.vkDestroyQueryPool.Invoke(
                            _device.Handle, existing, null);
                        _frames[created].TimestampPool = default;
                    }
                }

                TerrainDiagnostics.Gpu(
                    $"GPU_TIMESTAMPS_DISABLED reason=create-query-pool result={result}");
                return;
            }

            _frames[i].TimestampPool = pool;
        }

        TerrainDiagnostics.Gpu(
            $"GPU_TIMESTAMPS_READY frames={FramesInFlight} " +
            $"queriesPerFrame={GpuTimestampQueryCount} " +
            $"validBits={_timestampValidBits} periodNs={_timestampPeriodNanoseconds:0.###}");
    }

    private void ResetGpuTimestampQueries(FrameContext frame)
    {
        if (frame.TimestampPool.IsNull())
            return;

        _commandBuffer.PInvoke.vkCmdResetQueryPool.Invoke(
            _commandBuffer.Handle,
            frame.TimestampPool,
            0,
            GpuTimestampQueryCount);
    }

    private static void WriteGpuTimestamp(
        FrameContext frame,
        int query,
        VkPipelineStageFlags stage)
    {
        if (frame.TimestampPool.IsNull())
            return;

        frame.CommandBuffer.PInvoke.vkCmdWriteTimestamp.Invoke(
            frame.CommandBuffer.Handle,
            stage,
            frame.TimestampPool,
            query);
    }

    private void ReadGpuTimestampResults(FrameContext frame)
    {
        if (frame.SubmittedSerial == 0 || frame.TimestampPool.IsNull())
            return;

        Span<ulong> values = stackalloc ulong[GpuTimestampQueryCount];
        VkResult result;
        fixed (ulong* data = values)
        {
            result = _device.PInvoke.vkGetQueryPoolResults.Invoke(
                _device.Handle,
                frame.TimestampPool,
                0,
                GpuTimestampQueryCount,
                (nuint)(sizeof(ulong) * GpuTimestampQueryCount),
                data,
                (ByteSize64)sizeof(ulong),
                VkQueryResultFlags._64Bit);
        }

        // The frame-slot fence has already signaled. Never ask Vulkan to wait
        // for query availability here; a missing result is simply skipped.
        if (result != VkResult.Success)
            return;

        double frameMs = GetTimestampMilliseconds(values[GpuTimestampFrameStart], values[GpuTimestampFrameEnd]);
        double computeMs = GetTimestampMilliseconds(values[GpuTimestampComputeStart], values[GpuTimestampComputeEnd]);
        double skyMs = GetTimestampMilliseconds(values[GpuTimestampSkyStart], values[GpuTimestampSkyEnd]);
        double terrainMs = GetTimestampMilliseconds(values[GpuTimestampTerrainStart], values[GpuTimestampTerrainEnd]);
        double overlayMs = GetTimestampMilliseconds(values[GpuTimestampOverlayStart], values[GpuTimestampOverlayEnd]);
        double guiMs = GetTimestampMilliseconds(values[GpuTimestampGuiStart], values[GpuTimestampGuiEnd]);

        if (!double.IsFinite(frameMs) ||
            !double.IsFinite(skyMs) ||
            !double.IsFinite(terrainMs) ||
            !double.IsFinite(overlayMs) ||
            !double.IsFinite(guiMs))
            return;

        _gpuTimestampSamples++;
        _gpuFrameMilliseconds += frameMs;
        _gpuComputeMilliseconds += computeMs;
        _gpuSkyMilliseconds += skyMs;
        _gpuTerrainMilliseconds += terrainMs;
        _gpuOverlayMilliseconds += overlayMs;
        _gpuGuiMilliseconds += guiMs;

        if (_gpuTimestampSamples < 120)
            return;

        double samples = _gpuTimestampSamples;
        TerrainDiagnostics.Gpu(
            $"GPU_TIMESTAMP_WINDOW frames={_gpuTimestampSamples} " +
            $"avgFrame={_gpuFrameMilliseconds / samples:0.###}ms " +
            $"compute={_gpuComputeMilliseconds / samples:0.###}ms " +
            $"sky={_gpuSkyMilliseconds / samples:0.###}ms " +
            $"terrain={_gpuTerrainMilliseconds / samples:0.###}ms " +
            $"overlay={_gpuOverlayMilliseconds / samples:0.###}ms " +
            $"gui={_gpuGuiMilliseconds / samples:0.###}ms");

        _gpuTimestampSamples = 0;
        _gpuFrameMilliseconds = 0d;
        _gpuComputeMilliseconds = 0d;
        _gpuSkyMilliseconds = 0d;
        _gpuTerrainMilliseconds = 0d;
        _gpuOverlayMilliseconds = 0d;
        _gpuGuiMilliseconds = 0d;
    }

    private double GetTimestampMilliseconds(ulong start, ulong end)
    {
        ulong mask = _timestampValidBits >= 64
            ? ulong.MaxValue
            : (1UL << _timestampValidBits) - 1UL;
        ulong ticks = unchecked(end - start) & mask;
        return ticks * (double)_timestampPeriodNanoseconds / 1_000_000d;
    }

    private void DestroyGpuTimestampQueries()
    {
        foreach (FrameContext frame in _frames)
        {
            if (frame.TimestampPool.IsNull())
                continue;

            _device.PInvoke.vkDestroyQueryPool.Invoke(
                _device.Handle,
                frame.TimestampPool,
                null);
            frame.TimestampPool = default;
        }
    }
}
