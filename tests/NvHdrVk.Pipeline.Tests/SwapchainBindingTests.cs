using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline.Tests;

/// <summary>
/// The pipeline as an application other than the layer would use it (level two of the libraries): images of its own on a
/// device of its own, bound once and converted frame after frame, under the validation layer with synchronisation
/// checks. The layer's own use of it, through a real swapchain, is in NvHdrVk.Layer.Tests.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public unsafe class SwapchainBindingTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 256;
    private const int Height = 144;
    private const ulong Wait = 5_000_000_000;

    private static int _loaderDataCalls;

    /// <summary>A set of images bound for conversion, sources holding known pictures.</summary>
    private sealed class Bound : IDisposable
    {
        private readonly DeviceImage[] _sources;
        private readonly DeviceImage[] _targets;
        private readonly VulkanRig _rig;

        public Bound(VulkanRig rig, VkFormat format, Picture[] pictures, in HdrSettings settings, bool canCapture = true, HdrPipelineOptions options = default)
        {
            _rig = rig;
            Pictures = pictures;
            _sources = [.. pictures.Select(p => rig.CreateSource(format, p))];
            _targets = [.. pictures.Select(p => rig.CreateDestination(p.Width, p.Height))];
            var info = new SwapchainBindingInfo(
                pictures[0].Width, pictures[0].Height, format.ToPixelFormat(), VkImageLayout.ShaderReadOnlyOptimal,
                VkFormat.A2B10G10R10UnormPack32, VkImageLayout.TransferSrcOptimal, canCapture);
            Binding = new HdrPipeline(rig.Device, options).Bind(info, [.. _sources.Select(s => s.Image)], [.. _targets.Select(t => t.Image)], [rig.QueueFamily], settings);
        }

        public Picture[] Pictures { get; }

        public SwapchainBinding Binding { get; }

        public DeviceImage Target(int index) => _targets[index];

        public void Dispose()
        {
            // The conversions, and then what waited on their semaphores (here an empty submission; in the layer the
            // present, which it cannot wait for: there the semaphores are taken from the binding and destroyed later).
            Assert.True(Binding.WaitIdle(Wait));
            _rig.WaitIdle();
            Binding.Dispose();
            foreach (var image in _sources.Concat(_targets))
            {
                image.Dispose();
            }
        }
    }

    private static Picture[] ThreePictures() =>
        [Patterns.ColourBars(Width, Height), Patterns.Random(Width, Height, 7), Patterns.HorizontalRamp(Width, Height)];

    /// <summary>Stands for the present: waits on the semaphore a conversion signals, which a present would.</summary>
    private static void Consume(VulkanRig rig, VkSemaphore done)
    {
        var stage = VkPipelineStageFlags.AllCommands;
        var submit = new VkSubmitInfo { waitSemaphoreCount = 1, pWaitSemaphores = &done, pWaitDstStageMask = &stage };
        VulkanRig.Check(rig.D.QueueSubmit(rig.Queue, 1, &submit, default), "vkQueueSubmit");
    }

    private static void Convert(VulkanRig rig, SwapchainBinding binding, int image, bool capture = false)
    {
        Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, (uint)image, 0, null, capture, out var done));
        Assert.NotEqual(0UL, done.Handle);
        Consume(rig, done);
    }

    /// <summary>Reads the frame captured last and holds it against the picture and the reference. Returns the target's pixels.</summary>
    private static uint[] AssertCaptured(SwapchainBinding binding, Picture picture, bool blueFirst, in HdrSettings settings)
    {
        var source = new uint[picture.Pixels.Length];
        var target = new uint[source.Length];
        Assert.True(binding.ReadCapture(source, target, Wait));

        // The source as the image stores it: the picture's bytes, blue first where the format is.
        for (var i = 0; blueFirst && i < source.Length; i++)
        {
            var p = source[i];
            source[i] = (p & 0xFF00FF00) | ((p & 0xFF) << 16) | ((p >> 16) & 0xFF);
        }

        Assert.True(picture.Pixels.AsSpan().SequenceEqual(source), $"{picture.Name}: the captured source is not the picture");

        var difference = Expected.Compare(Expected.Convert(picture, ShaderTransferParameters.From(settings)), target);
        Assert.True(difference.OffByMore == 0 && difference.WrongAlpha == 0, $"{picture.Name}: {difference}");
        Assert.True(difference.OffByOne <= difference.Pixels / 50, $"{picture.Name}: {difference}");
        return target;
    }

    /// <summary>
    /// Ten bits of SDR, which DXVK and VKD3D-Proton hand a game that asked Direct3D for a 10-bit back buffer: every
    /// one of the 1,024 values of a channel is converted as the reference says of that value, not of the nearest of
    /// the 256.
    /// </summary>
    [Theory]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, false)]
    [InlineData(VkFormat.A2R10G10B10UnormPack32, true)]
    public void Ten_bits_of_sdr_are_converted_as_the_reference_says_of_each_value(VkFormat format, bool blueLow)
    {
        var rig = Rig;
        var settings = Targets.Shader();
        var parameters = ShaderTransferParameters.From(settings);

        // Words of any bits at all, and a ramp in which every value of each channel is certain to be.
        var ramp = new uint[Width * Height];
        for (var i = 0; i < ramp.Length; i++)
        {
            var value = (uint)(i % 1024);
            ramp[i] = (i / 1024 % 4) switch { 0 => value, 1 => value << 10, 2 => value << 20, _ => value | (value << 10) | (value << 20) };
        }

        Picture[] pictures = [Patterns.Random(Width, Height, 11), new Picture("ten-bit ramps", Width, Height, ramp)];
        using var bound = new Bound(rig, format, pictures, settings);
        Assert.Equal(format.ToPixelFormat(), bound.Binding.Info.SourceFormat);
        for (var image = 0; image < pictures.Length; image++)
        {
            Convert(rig, bound.Binding, image, capture: true);
            var source = new uint[Width * Height];
            var target = new uint[Width * Height];
            Assert.True(bound.Binding.ReadCapture(source, target, Wait));
            Assert.True(pictures[image].Pixels.AsSpan().SequenceEqual(source), $"{pictures[image].Name}: the captured source is not the picture");

            var offByOne = 0;
            for (var i = 0; i < source.Length; i++)
            {
                int low = (int)(source[i] & 0x3FF), middle = (int)((source[i] >> 10) & 0x3FF), high = (int)((source[i] >> 20) & 0x3FF);
                var want = blueLow ? ShaderReference.ConvertPixel10(high, middle, low, parameters) : ShaderReference.ConvertPixel10(low, middle, high, parameters);
                if (target[i] == want)
                {
                    continue;
                }

                Rgb10A2.Unpack(target[i], out var red, out var green, out var blue, out var alpha);
                Rgb10A2.Unpack(want, out var wantRed, out var wantGreen, out var wantBlue, out _);
                var worst = Math.Max(Math.Abs((int)red - (int)wantRed), Math.Max(Math.Abs((int)green - (int)wantGreen), Math.Abs((int)blue - (int)wantBlue)));
                Assert.True(
                    worst <= 1 && alpha == Rgb10A2.OpaqueAlpha,
                    $"{pictures[image].Name}, pixel {i}: stored 0x{source[i]:X8}, converted to {red},{green},{blue} alpha {alpha}, the reference says {wantRed},{wantGreen},{wantBlue}");
                offByOne++;
            }

            Assert.True(offByOne <= source.Length / 50, $"{pictures[image].Name}: {offByOne} of {source.Length} pixels are one code from the reference");
        }
    }

    [Theory]
    [InlineData(VkFormat.B8G8R8A8Srgb, true)]
    [InlineData(VkFormat.B8G8R8A8Unorm, true)]
    [InlineData(VkFormat.R8G8B8A8Srgb, false)]
    [InlineData(VkFormat.R8G8B8A8Unorm, false)]
    public void Each_image_of_a_bound_set_is_converted_as_the_reference_says(VkFormat format, bool blueFirst)
    {
        var rig = Rig;
        var settings = Targets.Shader();
        using var bound = new Bound(rig, format, ThreePictures(), settings);
        var binding = bound.Binding;
        Assert.Equal(3, binding.ImageCount);
        Assert.Null(binding.Table);
        Assert.Equal(format.ToPixelFormat(), binding.Info.SourceFormat);

        // Out of order and more than once, as a swapchain's images come.
        foreach (var image in (int[])[2, 0, 1, 1, 0, 2])
        {
            Convert(rig, binding, image, capture: true);
            var captured = AssertCaptured(binding, bound.Pictures[image], blueFirst, settings);

            // A capture is read once; and what it said the target holds, the target holds, in the layout asked for.
            Assert.False(binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], Wait));
            Assert.True(rig.Read(bound.Target(image)).AsSpan().SequenceEqual(captured));
        }

        Assert.Equal(6, binding.Conversions);
        Assert.True(binding.WaitIdle(Wait));
        Assert.True(binding.IsIdle());
    }

    [Fact]
    public void New_settings_are_in_the_next_frame()
    {
        var rig = Rig;
        var first = Targets.Shader();
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, [Patterns.Random(Width, Height, 3)], first);
        Convert(rig, bound.Binding, 0, capture: true);
        AssertCaptured(bound.Binding, bound.Pictures[0], true, first);

        foreach (var next in (HdrSettings[])[Targets.Shader(1600, 250f, SdrTransfer.Gamma22), Targets.Shader(paperWhite: 100f), Targets.Shader() with { Enabled = false }])
        {
            Assert.True(bound.Binding.WaitIdle(Wait));
            bound.Binding.Apply(next);
            Convert(rig, bound.Binding, 0, capture: true);
            AssertCaptured(bound.Binding, bound.Pictures[0], true, next);
        }
    }

    /// <summary>
    /// A frame asked for once in a while: its buffers are handed out as they are, given back when the caller is
    /// done, and made again for the next. One that has not been taken is not thrown away.
    /// </summary>
    [Fact]
    public void A_captured_frame_is_handed_out_without_a_copy_and_its_buffers_given_back_and_made_again()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, [Patterns.Random(Width, Height, 11), Patterns.ColourBars(Width, Height)], settings);
        var binding = bound.Binding;

        // Nothing captured yet: nothing to take, nothing to give back.
        Assert.False(binding.TryTakeCapture(Wait, out _, out _));
        binding.ReleaseCapture();

        for (var round = 0; round < 3; round++)
        {
            var image = round & 1;
            Convert(rig, binding, image, capture: true);

            // Not taken yet: giving back must leave it where it is.
            binding.ReleaseCapture();
            Assert.True(binding.TryTakeCapture(Wait, out var source, out var target));
            Assert.Equal(Width * Height, source.Length);
            Assert.Equal(Width * Height, target.Length);
            var difference = Expected.Compare(Expected.Convert(bound.Pictures[image], ShaderTransferParameters.From(settings)), target.ToArray());
            Assert.True(difference.OffByMore == 0 && difference.WrongAlpha == 0, $"round {round}: {difference}");

            // Taken once; then given back, twice over.
            Assert.False(binding.TryTakeCapture(Wait, out _, out _));
            binding.ReleaseCapture();
            binding.ReleaseCapture();

            // Frames between, not captured, need none of it.
            Assert.True(binding.WaitIdle(Wait));
            Convert(rig, binding, image);
            Assert.False(binding.TryTakeCapture(Wait, out _, out _));
            Assert.True(binding.WaitIdle(Wait));
        }
    }

    /// <summary>The hot-path rule for the pipeline's per-frame calls: a conversion submitted, settings taken, nothing allocated.</summary>
    [Fact]
    public void Converting_and_applying_settings_allocate_nothing()
    {
        var rig = Rig;
        var a = Targets.Shader();
        var b = Targets.Shader(2000, 80f, SdrTransfer.Gamma22, CompareMode.Split);
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Srgb, ThreePictures(), a);
        var binding = bound.Binding;
        var queue = rig.Queue;
        var family = rig.QueueFamily;
        var frame = 0;
        var failures = 0;

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 100; i++, frame++)
            {
                binding.Apply((frame & 1) == 0 ? a : b);
                if (binding.Convert(queue, family, (uint)(frame % 3), 0, null, false, out var done) != VkResult.Success)
                {
                    failures++;
                    continue;
                }

                Consume(rig, done);
            }
        });

        Assert.Equal(0, failures);
        Assert.Equal(0, allocated);
        Assert.Equal(400, binding.Conversions);

        // Nothing waited for the GPU between frames here, so some conversions found their image's last one still
        // running and waited for it: counted, and every frame was still converted.
        Log($"fence waits over {binding.Conversions} conversions with nothing waiting between them: {binding.FenceWaits}");
        binding.Apply(a);
        Assert.True(binding.WaitIdle(Wait));
        Convert(rig, binding, 1, capture: true);
        AssertCaptured(binding, bound.Pictures[1], true, a);
    }

    [Fact]
    public void What_cannot_be_bound_or_converted_is_refused_and_nothing_is_submitted()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        var pipeline = new HdrPipeline(rig.Device, default);
        var info = new SwapchainBindingInfo(Width, Height, PixelFormat.Bgra8Unorm, VkImageLayout.ShaderReadOnlyOptimal, VkFormat.A2B10G10R10UnormPack32, VkImageLayout.TransferSrcOptimal, false);
        VkImage[] one = [new VkImage(1)];
        VkImage[] two = [new VkImage(1), new VkImage(2)];
        uint[] families = [rig.QueueFamily];
        Assert.Throws<ArgumentException>(() => pipeline.Bind(info with { SourceFormat = PixelFormat.Unknown }, one, one, families, settings));
        Assert.Throws<ArgumentException>(() => pipeline.Bind(info, one, two, families, settings));
        Assert.Throws<ArgumentException>(() => pipeline.Bind(info, [], [], families, settings));
        Assert.Throws<ArgumentException>(() => pipeline.Bind(info, one, one, [], settings));
        Assert.Throws<ArgumentNullException>(() => new HdrPipeline(null!, default));

        var bound = new Bound(rig, VkFormat.R8G8B8A8Unorm, [Patterns.ColourBars(Width, Height)], settings, canCapture: false);
        var binding = bound.Binding;
        Assert.Equal(VkResult.ErrorUnknown, binding.Convert(rig.Queue, rig.QueueFamily, 1, 0, null, false, out var done));
        Assert.Equal(0UL, done.Handle);
        Assert.Equal(VkResult.ErrorUnknown, binding.Convert(rig.Queue, rig.QueueFamily + 1, 0, 0, null, false, out _));
        Assert.Equal(0, binding.Conversions);
        Assert.True(binding.IsIdle());
        Assert.False(binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], 0));

        // A capture asked of images that cannot be copied from: the frame is converted all the same, and there is
        // nothing to read back.
        Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, 0, 0, null, capture: true, out done));
        Assert.NotEqual(0UL, done.Handle);
        Consume(rig, done);
        Assert.Equal(1, binding.Conversions);
        Assert.True(binding.WaitIdle(Wait));
        Assert.False(binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], Wait));

        // Without capture too.
        Convert(rig, binding, 0);
        Assert.False(binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], Wait));
        Assert.True(binding.WaitIdle(Wait));
        var difference = Expected.Compare(Expected.Convert(bound.Pictures[0], ShaderTransferParameters.From(settings)), rig.Read(bound.Target(0)));
        Assert.True(difference.OffByMore == 0, difference.ToString());

        bound.Dispose();
        Assert.Equal(VkResult.ErrorUnknown, binding.Convert(rig.Queue, rig.QueueFamily, 0, 0, null, false, out _));
        Assert.True(binding.IsIdle());
        Assert.True(binding.WaitIdle(Wait));
        Assert.False(binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], 0));
        binding.Apply(settings);
        binding.Dispose();
    }

    [Fact]
    public void A_capture_needs_room_for_the_whole_frame()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        using var bound = new Bound(rig, VkFormat.R8G8B8A8Srgb, [Patterns.Greys(Width, Height)], settings);
        Assert.False(bound.Binding.ReadCapture(new uint[Width * Height], new uint[Width * Height], Wait)); // nothing captured yet
        Convert(rig, bound.Binding, 0, capture: true);
        Assert.False(bound.Binding.ReadCapture(new uint[(Width * Height) - 1], new uint[Width * Height], Wait));
        Assert.False(bound.Binding.ReadCapture(new uint[Width * Height], new uint[(Width * Height) - 1], Wait));
        AssertCaptured(bound.Binding, bound.Pictures[0], false, settings);
    }

    [UnmanagedCallersOnly]
    private static VkResult CountLoaderData(VkDevice device, void* handle)
    {
        if (handle != null)
        {
            _loaderDataCalls++;
        }

        return VkResult.Success;
    }

    /// <summary>Inside a layer every command buffer the pipeline allocates has to be shown to the loader before it is used.</summary>
    [Fact]
    public void Every_command_buffer_is_passed_through_the_loaders_callback_when_there_is_one()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        _loaderDataCalls = 0;
        var options = new HdrPipelineOptions { SetLoaderData = &CountLoaderData };
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Srgb, ThreePictures(), settings, options: options);

        // Three for each image (the set in use, the set a change of table is recorded into, and an overlay's), and
        // one for the capture's copies.
        Assert.Equal(10, _loaderDataCalls);
        Convert(rig, bound.Binding, 2, capture: true);
        AssertCaptured(bound.Binding, bound.Pictures[2], true, settings);
    }

    /// <summary>Stands for the menu: fills the whole converted picture with one colour, or says it has nothing to draw.</summary>
    private sealed class Flood(VulkanRig rig, SwapchainBinding binding, bool draws = true) : IFrameOverlay
    {
        public const uint Red = 100, Green = 200, Blue = 300;

        public List<int> Asked { get; } = [];

        public bool Record(VkCommandBuffer commands, int image)
        {
            Asked.Add(image);
            if (!draws)
            {
                return false;
            }

            var target = binding.Targets[image];
            rig.Transition(commands, target, VkImageLayout.TransferSrcOptimal, VkImageLayout.TransferDstOptimal);
            var value = new VkClearColorValue(Red / 1023f, Green / 1023f, Blue / 1023f, 1f);
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            rig.D.CmdClearColorImage(commands, target, VkImageLayout.TransferDstOptimal, &value, 1, &range);
            rig.Transition(commands, target, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
            return true;
        }
    }

    /// <summary>
    /// What an overlay records runs after the conversion and before a captured frame is copied out: the picture that
    /// is presented, and the one that is captured, have it over them.
    /// </summary>
    [Fact]
    public void An_overlay_is_drawn_over_the_converted_picture_and_is_in_the_captured_frame()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, ThreePictures(), settings);
        var binding = bound.Binding;
        var flood = new Flood(rig, binding);
        var flooded = Rgb10A2.Pack(Flood.Red, Flood.Green, Flood.Blue);

        Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, 1, 0, null, capture: true, flood, out var done));
        Consume(rig, done);
        var source = new uint[Width * Height];
        var target = new uint[Width * Height];
        Assert.True(binding.ReadCapture(source, target, Wait));
        Assert.All(target, pixel => Assert.Equal(flooded, pixel));
        Assert.All(rig.Read(bound.Target(1)), pixel => Assert.Equal(flooded, pixel));
        Assert.Equal([1], flood.Asked);
        Assert.Equal((1L, 1L), (binding.Conversions, binding.Overlays));

        // The same image again, and another: each asked for once, each buffer recorded over when its turn comes.
        Assert.True(binding.WaitIdle(Wait));
        for (var frame = 0; frame < 9; frame++)
        {
            Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, (uint)(frame % 3), 0, null, false, flood, out done));
            Consume(rig, done);
        }

        Assert.True(binding.WaitIdle(Wait));
        Assert.Equal(10, binding.Overlays);
        Assert.Equal([1, 0, 1, 2, 0, 1, 2, 0, 1, 2], flood.Asked);
        for (var image = 0; image < 3; image++)
        {
            Assert.All(rig.Read(bound.Target(image)), pixel => Assert.Equal(flooded, pixel));
        }

        // Without one the picture is the conversion's again.
        Convert(rig, binding, 2, capture: true);
        AssertCaptured(binding, bound.Pictures[2], true, settings);
    }

    [Fact]
    public void An_overlay_with_nothing_to_draw_leaves_the_frame_as_it_was_converted()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        using var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, ThreePictures(), settings);
        var binding = bound.Binding;
        var nothing = new Flood(rig, binding, draws: false);
        for (var frame = 0; frame < 6; frame++)
        {
            Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, (uint)(frame % 3), 0, null, capture: frame == 5, nothing, out var done));
            Consume(rig, done);
        }

        AssertCaptured(binding, bound.Pictures[2], true, settings);
        Assert.Equal(6, nothing.Asked.Count);
        Assert.Equal((6L, 0L), (binding.Conversions, binding.Overlays));
    }

    /// <summary>Swapchain after swapchain, as a window being resized makes them: nothing is left on the device.</summary>
    [Fact]
    public void Bindings_come_and_go_and_leave_nothing_on_the_device()
    {
        var rig = Rig;
        var settings = Targets.Shader();
        for (var round = 0; round < 40; round++)
        {
            var size = 32 + (round * 8);
            using var bound = new Bound(rig, (round & 1) == 0 ? VkFormat.B8G8R8A8Srgb : VkFormat.R8G8B8A8Unorm, [Patterns.ColourBars(size, size / 2), Patterns.Random(size, size / 2, round)], settings, canCapture: (round & 2) != 0);
            Convert(rig, bound.Binding, round & 1);
            Convert(rig, bound.Binding, 1 - (round & 1));
        }

        // On a real device only the validation layer can say what was left, where there is one: this class's Dispose
        // and the shared device's destruction fail on any message. Without it this shows that nothing crashes; what is
        // left is counted object by object on the made-up device, in the layer's ConvertedPresentTests.
    }

    /// <summary>
    /// The layer cannot ask whether the present that waited on a swapchain's last conversion has finished, so it takes
    /// the semaphores with it and destroys them later. The binding then gives up everything else and converts no more.
    /// </summary>
    [Fact]
    public void The_semaphores_can_be_taken_from_a_binding_and_outlive_it()
    {
        var rig = Rig;
        var bound = new Bound(rig, VkFormat.B8G8R8A8Unorm, ThreePictures(), Targets.Shader());
        var binding = bound.Binding;
        Assert.Equal(VkResult.Success, binding.Convert(rig.Queue, rig.QueueFamily, 1, 0, null, false, out var last));

        // Too short a span takes nothing; the right one takes every image's semaphore, once.
        Assert.Equal(0, binding.DetachSemaphores(new VkSemaphore[2]));
        var taken = new VkSemaphore[3];
        Assert.Equal(3, binding.DetachSemaphores(taken));
        Assert.Equal(3, taken.Select(s => s.Handle).Where(h => h != 0).Distinct().Count());
        Assert.Contains(last, taken);
        Assert.Equal(0, binding.DetachSemaphores(new VkSemaphore[3]));
        Assert.Equal(VkResult.ErrorUnknown, binding.Convert(rig.Queue, rig.QueueFamily, 0, 0, null, false, out _));

        // The binding goes while the last conversion's semaphore is still to be waited on (validation would object to
        // a semaphore destroyed in that state, or destroyed twice below).
        Assert.True(binding.WaitIdle(Wait));
        binding.Dispose();
        Consume(rig, last);
        rig.WaitIdle();
        foreach (var semaphore in taken)
        {
            rig.D.DestroySemaphore(rig.Device.Handle, semaphore, null);
        }

        bound.Dispose();
    }
}
