using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// The conversion's cost: the conversion adds under 0.3 ms of GPU time at 3840 by 2160. Measured with timestamp
/// queries either side of the render pass, on a real GPU only: on a software device the number says nothing.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class TimingTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 3840;
    private const int Height = 2160;
    private const int WarmUp = 50;
    private const int Runs = 300;
    private const int Rounds = 3;
    private const double LimitMs = 0.3;
    private const int Batch = 100;

    /// <summary>
    /// SDR inside HDR, split compare off, a random picture (every pixel takes the full path whatever it holds, but
    /// noise also defeats any luck with caches). Something else may be using the GPU while this runs, which only ever
    /// adds time, so the gate is judged on the best of three rounds of 300 conversions and every round is written out.
    /// </summary>
    [Theory]
    [InlineData(SdrTransfer.Srgb)]
    [InlineData(SdrTransfer.Gamma22)]
    public unsafe void A_4K_conversion_takes_under_0_3_ms_of_GPU_time(SdrTransfer transfer)
    {
        var rig = Rig;
        if (rig.IsCpu)
        {
            Assert.Skip($"{rig.DeviceName} is a software device: its time is not GPU time.");
        }

        if (rig.TimestampValidBits == 0)
        {
            Assert.Skip($"{rig.DeviceName}'s queue cannot write timestamps.");
        }

        using var conversion = new Conversion(rig, Patterns.Random(Width, Height, 4), Targets.Shader(transfer: transfer));
        var d = rig.D;
        var device = rig.Device.Handle;

        var poolInfo = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = 2 };
        VkQueryPool created;
        VulkanRig.Check(d.CreateQueryPool(device, &poolInfo, null, &created), "vkCreateQueryPool");
        var pool = created;
        var cmd = rig.NewCommandBuffer();
        try
        {
            // Recorded once, submitted for every run, as the layer does. A timestamp is written when everything
            // before it has finished, so the two bracket the render pass and nothing else.
            rig.Begin(cmd);
            d.CmdResetQueryPool(cmd, pool, 0, 2);
            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 0);
            conversion.Converter.Record(cmd, 0);
            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 1);
            rig.End(cmd);

            var mask = rig.TimestampValidBits >= 64 ? ulong.MaxValue : (1UL << (int)rig.TimestampValidBits) - 1;
            double Once()
            {
                var ticks = stackalloc ulong[2];
                rig.Run(cmd);
                VulkanRig.Check(d.GetQueryPoolResults(device, pool, 0, 2, 2 * sizeof(ulong), ticks, sizeof(ulong), VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait), "vkGetQueryPoolResults");
                return ((ticks[1] - ticks[0]) & mask) * (double)rig.TimestampPeriod / 1e6;
            }

            for (var i = 0; i < WarmUp; i++)
            {
                Once();
            }

            var best = double.MaxValue;
            var samples = new double[Runs];
            for (var round = 0; round < Rounds; round++)
            {
                for (var i = 0; i < Runs; i++)
                {
                    samples[i] = Once();
                }

                Array.Sort(samples);
                var p50 = samples[Runs / 2];
                var p99 = samples[(Runs * 99 / 100) - 1];
                best = Math.Min(best, p99);
                Log($"{rig.DeviceName}, {Width}x{Height}, {transfer}, round {round + 1}: p50 {p50:0.0000} ms, p99 {p99:0.0000} ms, min {samples[0]:0.0000} ms, max {samples[^1]:0.0000} ms over {Runs} conversions");
            }

            Assert.True(best < LimitMs, $"p99 of the best round was {best:0.0000} ms; the gate is {LimitMs} ms");

            // Are the timestamps to be believed? A hundred conversions in one buffer, timed the same way and also by
            // the clock on the wall from submission to idle, which cannot be shorter than the work.
            rig.Begin(cmd);
            d.CmdResetQueryPool(cmd, pool, 0, 2);
            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 0);
            for (var i = 0; i < Batch; i++)
            {
                conversion.Converter.Record(cmd, 0);
            }

            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 1);
            rig.End(cmd);
            double batchGpu = double.MaxValue, batchWall = double.MaxValue;
            for (var i = 0; i < 20; i++)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var gpu = Once();
                batchWall = Math.Min(batchWall, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                batchGpu = Math.Min(batchGpu, gpu);
            }

            Log($"{Batch} conversions in one buffer, best of 20: {batchGpu / Batch:0.0000} ms each by timestamps, {batchWall / Batch:0.0000} ms each by the wall clock (submission and wait included)");
            Assert.True(batchGpu / Batch < LimitMs, $"{batchGpu / Batch:0.0000} ms a conversion in a batch");
            Assert.True(batchGpu <= batchWall, $"the timestamps say {batchGpu:0.000} ms for a batch that took {batchWall:0.000} ms from submission to idle");
            Assert.True(batchGpu > batchWall / 4, $"the timestamps say {batchGpu:0.000} ms for a batch that took {batchWall:0.000} ms from submission to idle: they are not measuring the work");
        }
        finally
        {
            rig.Free(cmd);
            d.DestroyQueryPool(device, pool, null);
        }
    }

    /// <summary>
    /// The table's cost: with TrueHDR as a table the pass fetches each pixel's entry from a 64 MiB texture in place of
    /// computing it. What that costs depends on the picture and not on the table: neighbouring pixels of like colour
    /// fetch neighbouring entries, and noise fetches from all over the texture, which no game's frame does and which
    /// is therefore the worst there is. Both are measured, beside the computed conversion of the same picture; the
    /// gate (under 1.5 ms p99 at 3840 by 2160, taken as the whole of the pass and not only what it adds) is held
    /// against the noise.
    /// </summary>
    [Theory]
    [InlineData("noise")]
    [InlineData("ramp")]
    [InlineData("bars")]
    public unsafe void A_4K_lookup_in_a_table_takes_under_1_5_ms_of_GPU_time(string kind)
    {
        const double TableLimitMs = 1.5;
        var rig = Rig;
        if (rig.IsCpu)
        {
            Assert.Skip($"{rig.DeviceName} is a software device: its time is not GPU time.");
        }

        if (rig.TimestampValidBits == 0)
        {
            Assert.Skip($"{rig.DeviceName}'s queue cannot write timestamps.");
        }

        var picture = kind switch
        {
            "noise" => Patterns.Random(Width, Height, 4),
            "ramp" => Patterns.HorizontalRamp(Width, Height),
            _ => Patterns.ColourBars(Width, Height),
        };
        using var conversion = new Conversion(rig, picture, Targets.Shader());
        using var table = LookupTable.Create(rig.Device);
        new Random(7).NextBytes(table.Staging);
        var d = rig.D;
        var device = rig.Device.Handle;

        var poolInfo = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = 2 };
        VkQueryPool created;
        VulkanRig.Check(d.CreateQueryPool(device, &poolInfo, null, &created), "vkCreateQueryPool");
        var pool = created;
        var cmd = rig.NewCommandBuffer();
        try
        {
            rig.Begin(cmd);
            table.RecordUpload(cmd);
            rig.End(cmd);
            var uploading = System.Diagnostics.Stopwatch.GetTimestamp();
            rig.Run(cmd);
            Log($"{rig.DeviceName}: the table's {LookupTable.Bytes >> 20} MiB copied into its texture in {System.Diagnostics.Stopwatch.GetElapsedTime(uploading).TotalMilliseconds:0.00} ms (submission and wait included)");
            table.ReleaseStaging();

            var mask = rig.TimestampValidBits >= 64 ? ulong.MaxValue : (1UL << (int)rig.TimestampValidBits) - 1;
            double Once()
            {
                var ticks = stackalloc ulong[2];
                rig.Run(cmd);
                VulkanRig.Check(d.GetQueryPoolResults(device, pool, 0, 2, 2 * sizeof(ulong), ticks, sizeof(ulong), VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait), "vkGetQueryPoolResults");
                return ((ticks[1] - ticks[0]) & mask) * (double)rig.TimestampPeriod / 1e6;
            }

            (double P50, double P99) Best(LookupTable? with, string name)
            {
                rig.Begin(cmd);
                d.CmdResetQueryPool(cmd, pool, 0, 2);
                d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 0);
                conversion.Converter.Record(cmd, 0, with);
                d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 1);
                rig.End(cmd);
                for (var i = 0; i < WarmUp; i++)
                {
                    Once();
                }

                var best = (P50: double.MaxValue, P99: double.MaxValue);
                var samples = new double[Runs];
                for (var round = 0; round < Rounds; round++)
                {
                    for (var i = 0; i < Runs; i++)
                    {
                        samples[i] = Once();
                    }

                    Array.Sort(samples);
                    var (p50, p99) = (samples[Runs / 2], samples[(Runs * 99 / 100) - 1]);
                    if (p99 < best.P99)
                    {
                        best = (p50, p99);
                    }

                    Log($"{rig.DeviceName}, {Width}x{Height}, {kind}, {name}, round {round + 1}: p50 {p50:0.0000} ms, p99 {p99:0.0000} ms, min {samples[0]:0.0000} ms, max {samples[^1]:0.0000} ms over {Runs} conversions");
                }

                return best;
            }

            var computed = Best(null, "computed");
            var lookedUp = Best(table, "looked up");
            Log($"{kind}: looked up p50 {lookedUp.P50:0.0000} ms, p99 {lookedUp.P99:0.0000} ms; computed p50 {computed.P50:0.0000} ms, p99 {computed.P99:0.0000} ms");
            Assert.True(lookedUp.P99 < TableLimitMs, $"p99 of the best round was {lookedUp.P99:0.0000} ms; the gate is {TableLimitMs} ms");
        }
        finally
        {
            rig.Free(cmd);
            d.DestroyQueryPool(device, pool, null);
        }
    }
}
