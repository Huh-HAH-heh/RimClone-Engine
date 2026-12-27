using Brutal;
using Brutal.VulkanApi;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int GpuTimestampQueryCount = 10;
    private const int GpuTimestampFrameStart = 0;
    private const int GpuTimestampSkyStart = 1;
    private const int GpuTimestampSkyEnd = 2;
    private const int GpuTimestampTerrainStart = 3;
    private const int GpuTimestampTerrainEnd = 4;
    private const int GpuTimestampOverlayStart = 5;
    private const int GpuTimestampOverlayEnd = 6;
    private const int GpuTimestampGuiStart = 7;
    private const int GpuTimestampGuiEnd = 8;
    private const int GpuTimestampFrameEnd = 9;

    private readonly long[] _gpuTimestampSamples = new long[3];
    private readonly double[] _gpuFrameMilliseconds = new double[3];
    private readonly double[] _gpuSkyMilliseconds = new double[3];
    private readonly double[] _gpuTerrainMilliseconds = new double[3];
    private readonly double[] _gpuOverlayMilliseconds = new double[3];
    private readonly double[] _gpuGuiMilliseconds = new double[3];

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

        int modeIndex = frame.SubmittedVolumeBenchMode switch
        {
            TerrainVolumeBenchMode.MainMesh => 0,
            TerrainVolumeBenchMode.SparseBrick => 1,
            TerrainVolumeBenchMode.NanoVdb => 2,
            _ => 0
        };
        long sampleCount = ++_gpuTimestampSamples[modeIndex];
        _gpuFrameMilliseconds[modeIndex] += frameMs;
        _gpuSkyMilliseconds[modeIndex] += skyMs;
        _gpuTerrainMilliseconds[modeIndex] += terrainMs;
        _gpuOverlayMilliseconds[modeIndex] += overlayMs;
        _gpuGuiMilliseconds[modeIndex] += guiMs;

        if (sampleCount < 120)
            return;

        double samples = sampleCount;
        string backendName = frame.SubmittedVolumeBenchMode == TerrainVolumeBenchMode.NanoVdb
            ? "NanoVDB"
            : frame.SubmittedVolumeBenchMode.ToString();
        TerrainDiagnostics.Bench(
            $"GPU_TIMESTAMP_WINDOW backend={backendName} frames={sampleCount} " +
            $"avgFrame={_gpuFrameMilliseconds[modeIndex] / samples:0.###}ms " +
            $"sky={_gpuSkyMilliseconds[modeIndex] / samples:0.###}ms " +
            $"terrain={_gpuTerrainMilliseconds[modeIndex] / samples:0.###}ms " +
            $"overlay={_gpuOverlayMilliseconds[modeIndex] / samples:0.###}ms " +
            $"gui={_gpuGuiMilliseconds[modeIndex] / samples:0.###}ms");

        _gpuTimestampSamples[modeIndex] = 0;
        _gpuFrameMilliseconds[modeIndex] = 0d;
        _gpuSkyMilliseconds[modeIndex] = 0d;
        _gpuTerrainMilliseconds[modeIndex] = 0d;
        _gpuOverlayMilliseconds[modeIndex] = 0d;
        _gpuGuiMilliseconds[modeIndex] = 0d;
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
