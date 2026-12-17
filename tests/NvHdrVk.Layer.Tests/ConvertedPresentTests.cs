using NvHdrVk.Core.Conversion;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// A converted swapchain from creation to destruction with no GPU: below the made-up chain sits the made-up device of
/// the converter's tests, which makes every object the layer asks for and keeps the books a real device keeps
/// silently: which semaphores are signalled, what is alive. That shows what no real device will on demand: what the
/// layer does when a submission or a present fails half-way, and that its semaphores are each signalled once and
/// waited on once whatever happens.
/// <para>
/// The pictures themselves are not here (nothing is drawn): ConvertedSwapchainTests has them, on a display.
/// </para>
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public sealed unsafe class ConvertedPresentTests : IDisposable
{
    private const string Surface = "VK_KHR_surface";
    private const string WaylandSurface = "VK_KHR_wayland_surface";
    private const string Swapchain = "VK_KHR_swapchain";

    private readonly LoaderSession _loader = new();
    private readonly ulong _surface;

    public ConvertedPresentTests()
    {
        FakeChain.Reset();
        FakeVulkan.Reset();
        FakeChain.DeviceBelow = true;
        FakeChain.SecondFamilyFlags = VkQueueFlags.Compute | VkQueueFlags.Transfer;
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.B8G8R8A8Srgb, colorSpace = VkColorSpaceKHR.SrgbNonLinear },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        FakeChain.DeviceExtensionsOffered = [Swapchain, "VK_EXT_hdr_metadata", "VK_KHR_image_format_list"];
        Assert.Equal(VkResult.Success, _loader.CreateInstance(true, Surface, WaylandSurface));
        Assert.Equal(VkResult.Success, _loader.CreateDevice(queues: 2, secondFamilyQueues: 1, extensions: [Swapchain]));
        _surface = _loader.CreateWaylandSurface(0x1111, 0x2222);
    }

    public void Dispose()
    {
        _loader.Dispose();
        FakeChain.Reset();
        FakeVulkan.Reset();
    }

    private DeviceState Device => LayerState.Devices.Find(DispatchKey.Of(_loader.Device))!;

    private VkQueue Queue => new(_loader.Queue);

    private ulong Create(ulong surface = 0, VkFormat format = VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR colorSpace = VkColorSpaceKHR.SrgbNonLinear)
    {
        var asked = new VkSwapchainCreateInfoKHR
        {
            surface = new VkSurfaceKHR(surface == 0 ? _surface : surface),
            minImageCount = 3,
            imageFormat = format,
            imageColorSpace = colorSpace,
            imageExtent = new VkExtent2D(1920, 1080),
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment,
            imageSharingMode = VkSharingMode.Exclusive,
            compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
            presentMode = VkPresentModeKHR.Fifo,
        };
        Assert.Equal(VkResult.Success, _loader.CreateSwapchain(&asked, out var swapchain));
        return swapchain;
    }

    private void Destroy(ulong swapchain)
    {
        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)_loader.DeviceFunction(_loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(_loader.Device), new VkSwapchainKHR(swapchain), null);
    }

    /// <summary>A present of one image of each swapchain, waiting on a semaphore of the game's that is signalled, as after a frame.</summary>
    private VkResult Present(VkQueue queue, uint image, params ReadOnlySpan<ulong> swapchains)
    {
        var handles = stackalloc VkSwapchainKHR[swapchains.Length];
        var images = stackalloc uint[swapchains.Length];
        for (var i = 0; i < swapchains.Length; i++)
        {
            handles[i] = new VkSwapchainKHR(swapchains[i]);
            images[i] = image;
        }

        var games = FakeVulkan.NewSignalledSemaphore();
        var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = (uint)swapchains.Length, pSwapchains = handles, pImageIndices = images };
        var result = _loader.Present(queue, &present);

        // The game's own structure and semaphore array are as they were.
        Assert.True(present.waitSemaphoreCount == 1 && present.pWaitSemaphores == &games && present.pSwapchains == handles);
        _games.Add(games.Handle);
        return result;
    }

    private readonly List<ulong> _games = [];

    [Fact]
    public void A_converted_swapchain_is_hdr10_below_and_the_games_images_are_the_layers_own()
    {
        var swapchain = Create();
        var device = Device;
        Assert.True(ConversionRefusal.None == device.LastDecision, $"{device.LastDecision}: {device.LastDetail}");
        Assert.Equal((1, 1), (device.SwapchainsCreated, device.SwapchainsConverted));

        var seen = Assert.Single(FakeChain.SwapchainsSeen);
        // Drawn into, and copied from when a frame is asked for (nvhdr ctl dump-frame): the surface allows both.
        Assert.Equal((VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT, VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc), (seen.Format, seen.ColorSpace, seen.Usage));
        Assert.Equal(seen.Handle, swapchain);

        // No table here: SDR inside HDR, which goes up to the paper white.
        Assert.Equal([203f], FakeVulkan.HdrMetadata);

        // Vulkan's two-call answer, with images that are not the chain's.
        var images = (delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult>)_loader.DeviceFunction(_loader.Device, "vkGetSwapchainImagesKHR");
        uint count = 0;
        Assert.Equal(VkResult.Success, images(new VkDevice(_loader.Device), new VkSwapchainKHR(swapchain), &count, null));
        Assert.Equal(3u, count);
        var got = stackalloc VkImage[3];
        count = 2;
        Assert.Equal(VkResult.Incomplete, images(new VkDevice(_loader.Device), new VkSwapchainKHR(swapchain), &count, got));
        Assert.Equal(2u, count);
        count = 3;
        Assert.Equal(VkResult.Success, images(new VkDevice(_loader.Device), new VkSwapchainKHR(swapchain), &count, got));
        Assert.Equal(3, new[] { got[0].Handle, got[1].Handle, got[2].Handle }.Distinct().Count());
        Assert.All(new[] { got[0].Handle, got[1].Handle, got[2].Handle }, handle => Assert.NotEqual(swapchain << 8, handle & ~0xFFUL));

        // The game's own HDR metadata for it goes nowhere; for a swapchain that is not converted it goes down.
        var set = (delegate* unmanaged<VkDevice, uint, VkSwapchainKHR*, VkHdrMetadataEXT*, void>)_loader.DeviceFunction(_loader.Device, "vkSetHdrMetadataEXT");
        var other = Create(_loader.CreateWaylandSurface(3, 4), VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        Assert.Equal(ConversionRefusal.GameIsHdr, device.LastDecision);
        var both = stackalloc VkSwapchainKHR[2] { new VkSwapchainKHR(swapchain), new VkSwapchainKHR(other) };
        var metadata = stackalloc VkHdrMetadataEXT[2] { new VkHdrMetadataEXT { maxLuminance = 4000 }, new VkHdrMetadataEXT { maxLuminance = 600 } };
        set(new VkDevice(_loader.Device), 2, both, metadata);
        Assert.Equal([203f, 600f], FakeVulkan.HdrMetadata);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>Ten bits of SDR, as DXVK takes for a game with a 10-bit back buffer, are SDR: converted like eight.</summary>
    [Theory]
    [InlineData(VkFormat.A2B10G10R10UnormPack32)]
    [InlineData(VkFormat.A2R10G10B10UnormPack32)]
    public void A_swapchain_of_ten_bits_of_sdr_is_converted(VkFormat format)
    {
        var swapchain = Create(format: format);
        var device = Device;
        Assert.True(ConversionRefusal.None == device.LastDecision, $"{device.LastDecision}: {device.LastDetail}");
        var seen = Assert.Single(FakeChain.SwapchainsSeen);
        Assert.Equal((VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT), (seen.Format, seen.ColorSpace));
        Assert.Equal(format.ToPixelFormat(), Assert.Single(device.Swapchains.Values()).Binding.Info.SourceFormat);
        FakeVulkan.Submissions.Clear();
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, swapchain));
        Assert.Single(FakeVulkan.Submissions);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_present_is_a_conversion_that_waits_for_the_game_and_a_present_that_waits_for_the_conversion()
    {
        var swapchain = Create();
        FakeVulkan.Submissions.Clear();
        foreach (var image in (uint[])[1, 0, 2, 1, 0, 2, 2])
        {
            Assert.Equal(FakeChain.PresentResult, Present(Queue, image, swapchain));

            var submitted = FakeVulkan.Submissions[^1];
            Assert.Equal([_games[^1]], submitted.Waits);
            Assert.Equal((1, true, (ulong)_loader.Queue), (submitted.CommandBuffers, submitted.HasFence, submitted.Queue));
            var done = Assert.Single(submitted.Signals);

            var below = FakeChain.PresentsSeen[^1];
            Assert.Equal([done], below.Waits);
            Assert.Equal([swapchain], below.Swapchains);
            Assert.Equal([image], below.Images);
            Assert.Empty(FakeVulkan.Signalled);
        }

        // One submission a frame and nothing else; three images, three semaphores of the layer's.
        Assert.Equal(7, FakeVulkan.Submissions.Count);
        Assert.Equal(3, FakeVulkan.Submissions.Select(s => s.Signals[0]).Distinct().Count());
        Assert.Equal(7, Device.ConvertedStats.Presents);
        Assert.Equal(0, Device.Stats.Presents);
        Assert.Empty(FakeVulkan.Errors);
        Assert.Equal(0, FakeChain.UnexpectedCalls);
    }

    [Fact]
    public void Swapchains_that_are_not_converted_ride_along_in_the_same_present_untouched()
    {
        var converted = Create();
        var other = Create(_loader.CreateWaylandSurface(3, 4), VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        var second = Create(_loader.CreateWaylandSurface(5, 6));
        FakeVulkan.Submissions.Clear();

        var handles = stackalloc VkSwapchainKHR[3] { new VkSwapchainKHR(other), new VkSwapchainKHR(converted), new VkSwapchainKHR(second) };
        var images = stackalloc uint[3] { 2, 0, 1 };
        var results = stackalloc VkResult[3];
        var games = FakeVulkan.NewSignalledSemaphore();
        var chained = new VkPresentTimesInfoGOOGLE { swapchainCount = 3 };
        var present = new VkPresentInfoKHR { pNext = &chained, waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 3, pSwapchains = handles, pImageIndices = images, pResults = results };
        Assert.Equal(FakeChain.PresentResult, _loader.Present(Queue, &present));

        // Two conversions: the first waits for the game, the second for nothing; the present waits for both.
        Assert.Equal(2, FakeVulkan.Submissions.Count);
        Assert.Equal([games.Handle], FakeVulkan.Submissions[0].Waits);
        Assert.Empty(FakeVulkan.Submissions[1].Waits);
        var below = FakeChain.PresentsSeen[^1];
        Assert.Equal([FakeVulkan.Submissions[0].Signals[0], FakeVulkan.Submissions[1].Signals[0]], below.Waits);

        // Everything that is indexed by swapchain is as the game passed it: the order, the images, the results, the chain.
        Assert.Equal([other, converted, second], below.Swapchains);
        Assert.Equal([2u, 0u, 1u], below.Images);
        Assert.Equal(((nint)results, (nint)(&chained)), (below.Results, below.Next));
        Assert.Equal([FakeChain.PresentResult, FakeChain.PresentResult, FakeChain.PresentResult], new ReadOnlySpan<VkResult>(results, 3).ToArray());
        Assert.Empty(FakeVulkan.Signalled);
        Assert.Empty(FakeVulkan.Errors);

        // A present that names only what is not converted is the game's own structure.
        var index = 0u;
        var alone = new VkSwapchainKHR(other);
        var untouched = new VkPresentInfoKHR { swapchainCount = 1, pSwapchains = &alone, pImageIndices = &index };
        _loader.Present(Queue, &untouched);
        Assert.Equal((nint)(&untouched), FakeChain.LastPresentInfo);
        Assert.Equal(1, Device.Stats.Presents);
    }

    /// <summary>
    /// The second conversion of a present cannot be submitted. The first one's semaphore will be signalled and no
    /// present is going to wait on it: left like that, the next frame of that image would signal it a second time.
    /// </summary>
    [Fact]
    public void When_a_later_conversion_fails_the_earlier_ones_semaphores_are_not_left_signalled()
    {
        var first = Create();
        var second = Create(_loader.CreateWaylandSurface(5, 6));
        FakeVulkan.Submissions.Clear();
        var presentsBefore = FakeChain.PresentsSeen.Count;

        FakeVulkan.FailAt = FakeVulkan.FallibleCalls + 2; // the second vkQueueSubmit
        FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
        var handles = stackalloc VkSwapchainKHR[2] { new VkSwapchainKHR(first), new VkSwapchainKHR(second) };
        var images = stackalloc uint[2] { 0, 0 };
        var results = stackalloc VkResult[2];
        var games = FakeVulkan.NewSignalledSemaphore();
        var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 2, pSwapchains = handles, pImageIndices = images, pResults = results };
        Assert.Equal(VkResult.ErrorOutOfDeviceMemory, _loader.Present(Queue, &present));
        Assert.Equal("vkQueueSubmit", FakeVulkan.Failed);
        Assert.Equal([VkResult.ErrorOutOfDeviceMemory, VkResult.ErrorOutOfDeviceMemory], new ReadOnlySpan<VkResult>(results, 2).ToArray());

        // Nothing was presented; the first conversion's semaphore was waited on by a submission of nothing.
        Assert.Equal(presentsBefore, FakeChain.PresentsSeen.Count);
        Assert.Equal(2, FakeVulkan.Submissions.Count);
        Assert.Equal(FakeVulkan.Submissions[0].Signals, FakeVulkan.Submissions[1].Waits);
        Assert.Equal((0, false), (FakeVulkan.Submissions[1].CommandBuffers, FakeVulkan.Submissions[1].HasFence));
        Assert.Empty(FakeVulkan.Submissions[1].Signals);
        Assert.Empty(FakeVulkan.Signalled);

        // And the next frame of the same images goes through.
        FakeVulkan.FailAt = 0;
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, first, second));
        Assert.Empty(FakeVulkan.Signalled);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A present that is refused for want of memory was never queued, so its waits never happen; one that finds the
    /// surface out of date was queued, and they do. The layer's semaphores must come out unsignalled either way.
    /// </summary>
    [Theory]
    [InlineData(VkResult.ErrorOutOfHostMemory, 1)]
    [InlineData(VkResult.ErrorOutOfDeviceMemory, 1)]
    [InlineData(VkResult.ErrorOutOfDateKHR, 0)]
    [InlineData(VkResult.ErrorSurfaceLostKHR, 0)]
    [InlineData(VkResult.SuboptimalKHR, 0)]
    [InlineData(VkResult.Success, 0)]
    public void Whatever_the_present_below_returns_the_layers_semaphore_is_waited_on_once(VkResult below, int drains)
    {
        var swapchain = Create();
        FakeVulkan.Submissions.Clear();
        FakeChain.PresentResults.Enqueue(below);
        Assert.Equal(below, Present(Queue, 1, swapchain));
        Assert.Equal(1 + drains, FakeVulkan.Submissions.Count);
        Assert.Empty(FakeVulkan.Signalled);

        Assert.Equal(FakeChain.PresentResult, Present(Queue, 1, swapchain));
        Assert.Empty(FakeVulkan.Signalled);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A frame is asked for (nvhdr ctl dump-frame), the first swapchain of a present captures it, and the present
    /// fails at the second. That frame is never shown and never written: the request is not lost with it, and
    /// nothing is left on the first swapchain for a later present to write under the wrong frame's name.
    /// </summary>
    [Fact]
    public void A_frame_asked_for_is_asked_for_again_when_its_present_fails_at_another_swapchain()
    {
        var first = Create();
        var second = Create(_loader.CreateWaylandSurface(5, 6));
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, second));
        var prefix = Path.Combine(IsolatedSettings.Directory, "frames-" + Guid.NewGuid().ToString("N"), "x-");
        Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);
        try
        {
            LayerRuntime.RequestDump(prefix);

            // The second swapchain's image is still being converted, as far as the GPU says: its conversion cannot start.
            FakeVulkan.FenceStatus = VkResult.NotReady;
            Assert.Equal(VkResult.ErrorOutOfDateKHR, Present(Queue, 0, first, second));
            Assert.True(LayerRuntime.DumpRequested, "the request went with the present that failed");
            Assert.Null(Device.Swapchains.Find((nint)first)!.DumpPending);
            Assert.Null(LayerRuntime.LastRequestedDump);
            Assert.Null(LayerRuntime.RequestedDumpFailure);

            // The next present that is converted takes it.
            FakeVulkan.FenceStatus = VkResult.Success;
            Assert.Equal(FakeChain.PresentResult, Present(Queue, 1, first));
            Assert.False(LayerRuntime.DumpRequested);
            Assert.True(LayerRuntime.LastRequestedDump is not null || LayerRuntime.RequestedDumpFailure is not null, "the frame was neither written nor said to have failed");
        }
        finally
        {
            FakeVulkan.FenceStatus = VkResult.Success;
            LayerRuntime.TakeDumpRequest();
            Directory.Delete(Path.GetDirectoryName(prefix)!, recursive: true);
        }
    }

    /// <summary>An image whose last conversion the GPU never finished: the game is told to make its swapchain again, not that the device is lost.</summary>
    [Fact]
    public void A_conversion_that_cannot_start_because_the_last_one_never_finished_reads_as_out_of_date()
    {
        var swapchain = Create();
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, swapchain));
        FakeVulkan.Submissions.Clear();
        var presentsBefore = FakeChain.PresentsSeen.Count;

        FakeVulkan.FenceStatus = VkResult.NotReady;
        Assert.Equal(VkResult.ErrorOutOfDateKHR, Present(Queue, 0, swapchain));
        Assert.Empty(FakeVulkan.Submissions);
        Assert.Equal(presentsBefore, FakeChain.PresentsSeen.Count);

        // Another image of the same swapchain is not held up by it.
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 1, swapchain));

        // The swapchain goes with its conversions unfinished: nothing of it is destroyed, and the log's count says so.
        var alive = FakeVulkan.Live.Length;
        Destroy(swapchain);
        Assert.Equal(alive, FakeVulkan.Live.Length);
        Assert.Equal(1, Device.SwapchainsLeaked);
        Assert.Equal([swapchain], FakeChain.SwapchainsDestroyed);
        Assert.Equal(1, Device.FenceWaits);
        FakeVulkan.FenceStatus = VkResult.Success;
    }

    [Fact]
    public void A_present_from_a_queue_family_that_cannot_draw_fails_and_one_from_a_family_that_can_goes_through()
    {
        // The device has a compute family that could present; the game asked for a queue of it, as vkd3d-proton does.
        var swapchain = Create();
        Assert.Equal(ConversionRefusal.None, Device.LastDecision);
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, swapchain));
        Assert.Equal(FakeChain.PresentResult, Present(new VkQueue(FakeChain.QueueOf(_loader.Device, 0, 1)), 1, swapchain));

        var presentsBefore = FakeChain.PresentsSeen.Count;
        Assert.Equal(VkResult.ErrorUnknown, Present(new VkQueue(FakeChain.QueueOf(_loader.Device, 1, 0)), 2, swapchain));
        Assert.Equal(presentsBefore, FakeChain.PresentsSeen.Count);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void Destroying_a_swapchain_frees_what_the_layer_made_for_it_and_its_semaphores_a_moment_later()
    {
        var before = FakeVulkan.Live;
        var swapchain = Create();
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 0, swapchain));
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 1, swapchain));
        Assert.True(FakeVulkan.Live.Length > before.Length + 20, string.Join(", ", FakeVulkan.Live));

        // The last present waits on one of the three semaphores and nothing says when that wait is over: they are kept.
        Destroy(swapchain);
        Assert.Equal([swapchain], FakeChain.SwapchainsDestroyed);
        Assert.Equal([.. before, "semaphore", "semaphore", "semaphore", .. _games.Select(_ => "semaphore")], FakeVulkan.Live.Order());
        Assert.Equal(3, Device.RetiredSemaphores.Count);
        Assert.Equal(0, Device.Swapchains.Count);

        // Not yet a second old: another swapchain coming and going leaves them, and adds its own.
        Destroy(Create());
        Assert.Equal(6, Device.RetiredSemaphores.Count);

        // The device going takes them all.
        SwapchainHooks.Sweep(Device, all: true);
        Assert.Empty(Device.RetiredSemaphores);
        Assert.Equal([.. before, .. _games.Select(_ => "semaphore")], FakeVulkan.Live.Order());
        Assert.Equal(0, Device.SwapchainsLeaked);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_device_destroyed_with_its_swapchains_alive_leaves_nothing_of_the_layers_behind()
    {
        var before = FakeVulkan.Live;
        var first = Create();
        Create(_loader.CreateWaylandSurface(5, 6));
        Assert.Equal(FakeChain.PresentResult, Present(Queue, 2, first));
        _loader.DestroyDevice();
        Assert.Equal([.. before, .. _games.Select(_ => "semaphore")], FakeVulkan.Live.Order());
        Assert.Empty(FakeVulkan.Errors);
        Assert.Equal(0, LayerState.Devices.Count);
    }

    /// <summary>Every step of making a converted swapchain fails once: each time the game gets the swapchain it asked for and nothing is left on the device.</summary>
    [Fact]
    public void Whichever_step_of_the_layers_setup_fails_the_game_gets_its_swapchain_and_nothing_is_left_behind()
    {
        // How many calls that can fail a creation makes.
        var before = FakeVulkan.Live;
        var start = FakeVulkan.FallibleCalls;
        Destroy(Create());
        var steps = FakeVulkan.FallibleCalls - start;
        Assert.True(steps > 20, $"{steps} steps");
        SwapchainHooks.Sweep(Device, all: true);
        Assert.Equal(before, FakeVulkan.Live);

        for (var step = 1; step <= steps; step++)
        {
            FakeChain.SwapchainsSeen.Clear();
            FakeChain.SwapchainsDestroyed.Clear();
            FakeVulkan.FailAt = FakeVulkan.FallibleCalls + step;
            FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
            var swapchain = Create();
            FakeVulkan.FailAt = 0;

            // The HDR10 one was made, could not be used, and was replaced by what the game asked for.
            Assert.True(ConversionRefusal.SetupFailed == Device.LastDecision, $"step {step} ({FakeVulkan.Failed})");
            Assert.Equal(2, FakeChain.SwapchainsSeen.Count);
            Assert.Equal((VkFormat.B8G8R8A8Srgb, FakeChain.SwapchainsSeen[0].Handle), (FakeChain.SwapchainsSeen[1].Format, FakeChain.SwapchainsSeen[1].OldSwapchain));
            Assert.Equal(FakeChain.SwapchainsSeen[1].Handle, swapchain);
            Assert.Equal([FakeChain.SwapchainsSeen[0].Handle], FakeChain.SwapchainsDestroyed);
            Assert.True(before.SequenceEqual(FakeVulkan.Live), $"step {step} ({FakeVulkan.Failed}) left {string.Join(", ", FakeVulkan.Live.Except(before))}");
            Assert.Equal(0, Device.Swapchains.Count);
            Destroy(swapchain);
        }

        // And with nothing failing it converts again.
        Create();
        Assert.Equal(ConversionRefusal.None, Device.LastDecision);
        Assert.Empty(FakeVulkan.Errors);
    }
}
