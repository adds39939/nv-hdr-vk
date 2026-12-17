using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline.Tests;

/// <summary>
/// A conversion looked up in a table: every pixel must come out as exactly the table's word for its colour, whatever
/// the words are. The tables here are made up (a hash of the index), so nothing of TrueHDR is needed and the tests run
/// wherever a Vulkan device is; that the real table gives the real picture is tested with the SDK, through the layer.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public unsafe class TableTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 256;
    private const int Height = 96;
    private const ulong Wait = 5_000_000_000;

    /// <summary>The word the made-up table <paramref name="seed"/> holds for entry <paramref name="index"/>: any 30 bits, and whatever alpha.</summary>
    private static uint Entry(uint index, uint seed)
    {
        var x = (index + 0x9E3779B9u) * (seed | 1u) * 0x85EBCA6Bu;
        x ^= x >> 15;
        x *= 0xC2B2AE35u;
        return x ^ (x >> 13);
    }

    /// <summary>What a pixel of the picture must become: its entry's red, green and blue, opaque.</summary>
    private static uint Expect(uint rgba, uint seed) => (Entry(rgba & 0x00FF_FFFF, seed) & 0x3FFF_FFFF) | 0xC000_0000;

    /// <summary>A made-up table on the GPU, through every step a caller takes: create, fill, record, submit, wait, finish.</summary>
    private static LookupTable NewTable(VulkanRig rig, uint seed)
    {
        var pipeline = new HdrPipeline(rig.Device, default);
        using var upload = TableUpload.Create(pipeline, rig.QueueFamily);
        Assert.Equal(rig.QueueFamily, upload.QueueFamily);
        var words = MemoryMarshal.Cast<byte, uint>(upload.Staging);
        Assert.Equal(LookupTable.Entries, words.Length);
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = Entry((uint)i, seed);
        }

        upload.Record();
        Assert.False(upload.IsDone());
        Assert.Equal(VkResult.Success, upload.Submit(rig.Queue));
        Assert.True(upload.IsSubmitted);
        Assert.Equal(VkResult.ErrorUnknown, upload.Submit(rig.Queue));
        rig.WaitIdle();
        Assert.True(upload.IsDone());
        var table = upload.Finish();
        Assert.True(table.Staging.IsEmpty);
        Assert.Equal(0, table.Users);
        return table;
    }

    private sealed class Bound : IDisposable
    {
        private readonly DeviceImage[] _sources;
        private readonly DeviceImage[] _targets;
        private readonly VulkanRig _rig;

        public Bound(VulkanRig rig, VkFormat format, Picture[] pictures, in HdrSettings settings)
        {
            _rig = rig;
            Pictures = pictures;
            _sources = [.. pictures.Select(p => rig.CreateSource(format, p))];
            _targets = [.. pictures.Select(p => rig.CreateDestination(p.Width, p.Height))];
            var info = new SwapchainBindingInfo(
                pictures[0].Width, pictures[0].Height, format.ToPixelFormat(), VkImageLayout.ShaderReadOnlyOptimal,
                VkFormat.A2B10G10R10UnormPack32, VkImageLayout.TransferSrcOptimal, CanCapture: true);
            Binding = new HdrPipeline(rig.Device, default).Bind(info, [.. _sources.Select(s => s.Image)], [.. _targets.Select(t => t.Image)], [rig.QueueFamily], settings);
        }

        public Picture[] Pictures { get; }

        public SwapchainBinding Binding { get; }

        public void Dispose()
        {
            Assert.True(Binding.WaitIdle(Wait));
            _rig.WaitIdle();
            Binding.Dispose();
            foreach (var image in _sources.Concat(_targets))
            {
                image.Dispose();
            }
        }
    }

    /// <summary>Converts one image and returns what its target then holds.</summary>
    private static uint[] Convert(VulkanRig rig, Bound bound, int image)
    {
        Assert.Equal(VkResult.Success, bound.Binding.Convert(rig.Queue, rig.QueueFamily, (uint)image, 0, null, true, out var done));
        var stage = VkPipelineStageFlags.AllCommands;
        var submit = new VkSubmitInfo { waitSemaphoreCount = 1, pWaitSemaphores = &done, pWaitDstStageMask = &stage };
        VulkanRig.Check(rig.D.QueueSubmit(rig.Queue, 1, &submit, default), "vkQueueSubmit");
        var source = new uint[Width * Height];
        var target = new uint[Width * Height];
        Assert.True(bound.Binding.ReadCapture(source, target, Wait));
        return target;
    }

    private static void AssertLookedUp(Picture picture, uint[] target, uint seed, int fromColumn = 0)
    {
        var wrong = 0;
        var first = -1;
        for (var i = 0; i < target.Length; i++)
        {
            if (i % picture.Width >= fromColumn && target[i] != Expect(picture.Pixels[i], seed))
            {
                wrong++;
                first = first < 0 ? i : first;
            }
        }

        Assert.True(wrong == 0, $"{picture.Name}: {wrong} pixels are not their table entry; the first is {first} (colour {(first < 0 ? 0 : picture.Pixels[first]):x8}: {(first < 0 ? 0 : target[first]):x8}, not {(first < 0 ? 0 : Expect(picture.Pixels[first], seed)):x8})");
    }

    private static Picture[] Pictures() =>
        [Patterns.Random(Width, Height, 11), Patterns.HorizontalRamp(Width, Height), Patterns.Primaries(Width, Height)];

    /// <summary>
    /// TrueHDR's table has an entry for every 8-bit colour. A game that draws ten bits has each pixel looked up at
    /// the nearest: what an 8-bit game would have got for that pixel.
    /// </summary>
    [Theory]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, false)]
    [InlineData(VkFormat.A2R10G10B10UnormPack32, true)]
    public void With_a_table_a_pixel_of_ten_bits_is_the_entry_of_the_nearest_eight_bit_colour(VkFormat format, bool blueLow)
    {
        var rig = Rig;
        var table = NewTable(rig, 5);
        var ramp = new uint[Width * Height];
        for (var i = 0; i < ramp.Length; i++)
        {
            var value = (uint)(i % 1024);
            ramp[i] = (i / 1024 % 4) switch { 0 => value, 1 => value << 10, 2 => value << 20, _ => value | (value << 10) | (value << 20) };
        }

        Picture[] pictures = [Patterns.Random(Width, Height, 3), new Picture("ten-bit ramps", Width, Height, ramp)];
        using (var bound = new Bound(rig, format, pictures, Targets.Shader()))
        {
            Assert.True(bound.Binding.TrySetTable(table));
            for (var image = 0; image < pictures.Length; image++)
            {
                var target = Convert(rig, bound, image);
                for (var i = 0; i < target.Length; i++)
                {
                    var stored = pictures[image].Pixels[i];
                    uint low = ShaderReference.TableIndexOf10((int)(stored & 0x3FF)), middle = ShaderReference.TableIndexOf10((int)((stored >> 10) & 0x3FF)), high = ShaderReference.TableIndexOf10((int)((stored >> 20) & 0x3FF));
                    var nearest = blueLow ? high | (middle << 8) | (low << 16) : low | (middle << 8) | (high << 16);
                    Assert.True(target[i] == Expect(nearest, 5), $"{pictures[image].Name}, pixel {i}: stored 0x{stored:X8}, became 0x{target[i]:X8}, and the entry of 0x{nearest:X6} is 0x{Expect(nearest, 5):X8}");
                }
            }
        }

        Assert.Equal(0, table.Users);
        table.Dispose();
    }

    [Theory]
    [InlineData(VkFormat.B8G8R8A8Srgb)]
    [InlineData(VkFormat.B8G8R8A8Unorm)]
    [InlineData(VkFormat.R8G8B8A8Srgb)]
    [InlineData(VkFormat.R8G8B8A8Unorm)]
    public void With_a_table_every_pixel_is_exactly_its_entry(VkFormat format)
    {
        var rig = Rig;
        var table = NewTable(rig, 7);
        using (var bound = new Bound(rig, format, Pictures(), Targets.Shader()))
        {
            Assert.Null(bound.Binding.Table);
            Assert.True(bound.Binding.TrySetTable(table));
            Assert.Same(table, bound.Binding.Table);
            Assert.Equal(1, table.Users);
            foreach (var image in (int[])[1, 0, 2, 2, 0])
            {
                AssertLookedUp(bound.Pictures[image], Convert(rig, bound, image), 7);
            }

            // The settings do not reach a looked-up pixel: the table is the conversion.
            bound.Binding.Apply(Targets.Shader(peak: 400, paperWhite: 100f, transfer: SdrTransfer.Gamma22));
            AssertLookedUp(bound.Pictures[0], Convert(rig, bound, 0), 7);
        }

        Assert.Equal(0, table.Users);
        table.Dispose();
    }

    [Fact]
    public void Tables_are_switched_between_frames_and_let_go_of_when_nothing_runs_with_them()
    {
        var rig = Rig;
        var first = NewTable(rig, 1);
        var second = NewTable(rig, 2);
        var settings = Targets.Shader();
        using (var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, Pictures(), settings))
        {
            var binding = bound.Binding;
            var picture = bound.Pictures[0];
            var computed = Expected.Convert(picture, ShaderTransferParameters.From(settings));

            // Computed, then the first table, then the second, then computed again: each frame is what was asked for last.
            Assert.Equal(0, Expected.Compare(computed, Convert(rig, bound, 0)).OffByMore);
            Assert.True(binding.TrySetTable(first));
            Assert.True(binding.TrySetTable(first));
            AssertLookedUp(picture, Convert(rig, bound, 0), 1);
            Assert.False(binding.HoldsRetiredTable);

            Assert.True(binding.TrySetTable(second));
            Assert.True(binding.HoldsRetiredTable);
            Assert.Equal((1, 1), (first.Users, second.Users));
            AssertLookedUp(picture, Convert(rig, bound, 0), 2);
            AssertLookedUp(bound.Pictures[1], Convert(rig, bound, 1), 2);

            // The first table is named by command buffers that have all run: it is let go of.
            rig.WaitIdle();
            Assert.True(binding.DropRetiredTable());
            Assert.True(binding.DropRetiredTable());
            Assert.Equal((0, 1), (first.Users, second.Users));
            Assert.False(binding.HoldsRetiredTable);

            rig.WaitIdle();
            Assert.True(binding.TrySetTable(null));
            Assert.Null(binding.Table);
            Assert.Equal(0, Expected.Compare(computed, Convert(rig, bound, 0)).OffByMore);
            Assert.Equal(3, binding.TableSwitches);

            // Back and forth, a switch before every conversion. Each conversion here is read back, and so has finished,
            // before the next switch: none is refused. (A switch while the other set is still executing is refused;
            // that needs a GPU that is behind, which this test cannot arrange.)
            var made = 0;
            for (var round = 0; round < 200; round++)
            {
                var wanted = (round % 3) switch { 0 => first, 1 => second, _ => null };
                var seed = (uint)(round % 3) + 1;
                if (binding.TrySetTable(wanted))
                {
                    made++;
                    Assert.Same(wanted, binding.Table);
                }

                var image = round % 3;
                var target = Convert(rig, bound, image);
                if (ReferenceEquals(binding.Table, wanted) && wanted is not null)
                {
                    AssertLookedUp(bound.Pictures[image], target, seed);
                }

                binding.DropRetiredTable();
            }

            Assert.Equal(200, made);
        }

        Assert.Equal((0, 0), (first.Users, second.Users));
        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public void In_a_split_view_the_left_is_computed_and_the_right_is_the_table()
    {
        var rig = Rig;
        var table = NewTable(rig, 5);
        var settings = Targets.Shader(compare: CompareMode.Split);
        using (var bound = new Bound(rig, VkFormat.R8G8B8A8Unorm, Pictures(), settings))
        {
            Assert.True(bound.Binding.TrySetTable(table));
            var picture = bound.Pictures[0];
            var target = Convert(rig, bound, 0);

            // Right of the divider: the table. Left of it: SDR inside HDR, as without a table.
            var split = Width / 2;
            AssertLookedUp(picture, target, 5, fromColumn: split + 1);
            var reference = Expected.Convert(picture, ShaderTransferParameters.From(settings));
            var wrong = 0;
            for (var i = 0; i < target.Length; i++)
            {
                if (i % Width < split - 1 && Expected.Compare([reference[i]], [target[i]]).OffByMore != 0)
                {
                    wrong++;
                }
            }

            Assert.Equal(0, wrong);
        }

        table.Dispose();
    }

    [Fact]
    public void Switching_tables_and_converting_with_one_allocate_nothing()
    {
        var rig = Rig;
        var first = NewTable(rig, 3);
        var second = NewTable(rig, 4);
        using (var bound = new Bound(rig, VkFormat.B8G8R8A8Srgb, Pictures(), Targets.Shader()))
        {
            var binding = bound.Binding;
            var queue = rig.Queue;
            var family = rig.QueueFamily;
            var vk = rig.D;
            var round = 0;
            var failures = 0;
            var allocated = Allocations.Measure(() =>
            {
                for (var i = 0; i < 60; i++, round++)
                {
                    binding.TrySetTable((round & 1) == 0 ? first : second);
                    binding.DropRetiredTable();
                    if (binding.Convert(queue, family, (uint)(round % 3), 0, null, false, out var done) != VkResult.Success)
                    {
                        failures++;
                        continue;
                    }

                    var stage = VkPipelineStageFlags.AllCommands;
                    var submit = new VkSubmitInfo { waitSemaphoreCount = 1, pWaitSemaphores = &done, pWaitDstStageMask = &stage };
                    if (vk.QueueSubmit(queue, 1, &submit, default) != VkResult.Success)
                    {
                        failures++;
                    }
                }
            });
            Assert.Equal(0, failures);
            Assert.Equal(0, allocated);
            Assert.True(binding.TableSwitches > 20, $"{binding.TableSwitches} switches");
        }

        first.Dispose();
        second.Dispose();
    }
}
