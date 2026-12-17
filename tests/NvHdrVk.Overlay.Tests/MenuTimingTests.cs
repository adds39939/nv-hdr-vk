using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Overlay;
using Vortice.Vulkan;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// The menu's cost: the menu, open, adds under 0.2 ms of GPU time to a frame. Measured as the conversion's
/// is (NvHdrVk.Vulkan's TimingTests): timestamp queries either side of what the renderer records, at 3840 by 2160, on
/// a real GPU only.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public sealed unsafe class MenuTimingTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 3840;
    private const int Height = 2160;
    private const int WarmUp = 50;
    private const int Runs = 300;
    private const int Rounds = 3;
    private const double LimitMs = 0.2;

    /// <summary>
    /// Each of the menu's pages at the size the setting can make it biggest, over a 4K picture of both kinds.
    /// Something else may be using the GPU while this runs, which only ever adds time, so the gate is judged on the
    /// best of three rounds of 300 frames and every round is written out.
    /// </summary>
    [Theory]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, MenuEncoding.Hdr10, 1f)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, MenuEncoding.Hdr10, 3f)]
    [InlineData(VkFormat.B8G8R8A8Unorm, MenuEncoding.SrgbEncoded, 1f)]
    [InlineData(VkFormat.B8G8R8A8Unorm, MenuEncoding.SrgbEncoded, 3f)]
    public void The_open_menu_takes_under_0_2_ms_of_GPU_time_at_4K(VkFormat format, MenuEncoding encoding, float scale)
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

        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();
        model.MenuSettings.Scale.Set(scale);
        var input = new MenuInput { Width = Width, Height = Height, Seconds = 1f / 60 };
        using var picture = rig.CreateDestination(Width, Height, format);
        rig.Fill(picture, 400, 450, 500, 3);
        using var renderer = MenuRenderer.Create(rig.Device, new MenuTarget(Width, Height, format, [picture.Image], VkImageLayout.TransferSrcOptimal, encoding));
        var d = rig.D;
        var device = rig.Device.Handle;
        var poolInfo = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = 2 };
        VkQueryPool created;
        VulkanRig.Check(d.CreateQueryPool(device, &poolInfo, null, &created), "vkCreateQueryPool");
        var pool = created;
        var cmd = rig.NewCommandBuffer();
        try
        {
            // The letters go to the GPU in the first frames; what is timed is a frame after them, recorded once and
            // submitted for every run. A timestamp is written when everything before it has finished, so the two
            // bracket the menu's render pass and nothing else.
            for (var i = 0; i < 8; i++)
            {
                menu.Frame(model, input);
                rig.Begin(cmd);
                renderer.Record(cmd, 0, menu.DrawData, model.WhiteNits);
                rig.End(cmd);
                rig.Run(cmd);
            }

            var textures = renderer.TexturesCreated;
            menu.Frame(model, input);
            rig.Begin(cmd);
            d.CmdResetQueryPool(cmd, pool, 0, 2);
            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 0);
            Assert.True(renderer.Record(cmd, 0, menu.DrawData, model.WhiteNits), renderer.LastFailure);
            d.CmdWriteTimestamp(cmd, VkPipelineStageFlags.BottomOfPipe, pool, 1);
            rig.End(cmd);
            Assert.Equal(textures, renderer.TexturesCreated);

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
                Log($"{rig.DeviceName}, {Width}x{Height}, {encoding}, size {scale:0.#}, {menu.DrawData->TotalVtxCount} vertices, round {round + 1}: p50 {p50:0.0000} ms, p99 {p99:0.0000} ms, min {samples[0]:0.0000} ms, max {samples[^1]:0.0000} ms over {Runs} frames");
            }

            Assert.True(best < LimitMs, $"p99 of the best round was {best:0.0000} ms; the gate is {LimitMs} ms");
        }
        finally
        {
            rig.Free(cmd);
            d.DestroyQueryPool(device, pool, null);
        }
    }
}
