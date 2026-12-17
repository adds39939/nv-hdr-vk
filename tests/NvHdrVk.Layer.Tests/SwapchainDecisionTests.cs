using NvHdrVk.Core.Conversion;
using NvVkCommon.Input;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// What the layer adds around a swapchain's creation, with a made-up chain below: the extensions the layer asks for on
/// its own account, what it keeps from an instance's and a device's creation, and every way a swapchain is left as the
/// game asked. No GPU is involved; the conversion itself is tested on a real device (the test host, and the converter's
/// own tests).
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public unsafe class SwapchainDecisionTests
{
    private const string Surface = "VK_KHR_surface";
    private const string WaylandSurface = "VK_KHR_wayland_surface";
    private const string ColorSpace = "VK_EXT_swapchain_colorspace";
    private const string Swapchain = "VK_KHR_swapchain";
    private const string HdrMetadata = "VK_EXT_hdr_metadata";
    private const string FormatList = "VK_KHR_image_format_list";

    /// <summary><c>VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR</c>.</summary>
    private const uint MutableFormat = 0x4;

    private static readonly VkSurfaceFormatKHR Sdr = new() { format = VkFormat.B8G8R8A8Srgb, colorSpace = VkColorSpaceKHR.SrgbNonLinear };
    private static readonly VkSurfaceFormatKHR Hdr10 = new() { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT };

    public SwapchainDecisionTests() => FakeChain.Reset();

    private static InstanceState InstanceOf(LoaderSession loader) => LayerState.Instances.Find(DispatchKey.Of(loader.Instance))!;

    private static DeviceState DeviceOf(LoaderSession loader) => LayerState.Devices.Find(DispatchKey.Of(loader.Device))!;

    /// <summary>A game on a surface that offers HDR10, with a device that can present: everything a conversion needs up to the layer's own images.</summary>
    private static LoaderSession GameOnAnHdrSurface(out ulong surface)
    {
        FakeChain.SurfaceFormats = [Sdr, Hdr10];
        FakeChain.DeviceExtensionsOffered = [Swapchain, HdrMetadata, FormatList];
        var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface, WaylandSurface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: [Swapchain]));
        surface = loader.CreateWaylandSurface(0x1111, 0x2222);
        return loader;
    }

    private static VkSwapchainCreateInfoKHR Asked(ulong surface) => new()
    {
        surface = new VkSurfaceKHR(surface),
        minImageCount = 3,
        imageFormat = VkFormat.B8G8R8A8Srgb,
        imageColorSpace = VkColorSpaceKHR.SrgbNonLinear,
        imageExtent = new VkExtent2D(1920, 1080),
        imageArrayLayers = 1,
        imageUsage = VkImageUsageFlags.ColorAttachment,
        imageSharingMode = VkSharingMode.Exclusive,
        compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
        presentMode = VkPresentModeKHR.Fifo,
    };

    [Fact]
    public void An_instance_that_will_show_something_gets_the_colour_space_extension()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface, WaylandSurface));
        Assert.Equal([Surface, WaylandSurface, ColorSpace], Assert.Single(FakeChain.InstanceExtensionLists));
        Assert.True(InstanceOf(loader).HasColorSpaceExtension);
    }

    [Fact]
    public void An_instance_with_no_surface_extension_is_created_exactly_as_asked()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, "VK_KHR_get_physical_device_properties2"));
        Assert.Equal(["VK_KHR_get_physical_device_properties2"], Assert.Single(FakeChain.InstanceExtensionLists));
        Assert.False(InstanceOf(loader).HasColorSpaceExtension);
    }

    [Fact]
    public void A_game_that_asked_for_the_colour_space_extension_itself_gets_it_once()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface, ColorSpace));
        Assert.Equal([Surface, ColorSpace], Assert.Single(FakeChain.InstanceExtensionLists));
        Assert.True(InstanceOf(loader).HasColorSpaceExtension);
    }

    /// <summary>
    /// The layers below have each taken their link off the chain by the time the creation fails; the second attempt
    /// has to find the chain as this layer first left it.
    /// </summary>
    [Fact]
    public void When_the_chain_does_not_have_the_extension_the_instance_is_created_as_the_game_asked()
    {
        FakeChain.MissingExtension = ColorSpace;
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(2, FakeChain.InstanceExtensionLists.Count);
        Assert.Equal([Surface, ColorSpace], FakeChain.InstanceExtensionLists[0]);
        Assert.Equal([Surface], FakeChain.InstanceExtensionLists[1]);
        Assert.Equal(FakeChain.InstanceLinksSeen[0], FakeChain.InstanceLinksSeen[1]);
        Assert.NotEqual(FakeChain.MovedOn, FakeChain.InstanceLinksSeen[1]);
        Assert.False(InstanceOf(loader).HasColorSpaceExtension);
        Assert.Equal(1, FakeChain.InstancesCreated);
    }

    [Fact]
    public void An_instance_the_chain_refuses_for_the_games_own_extension_fails_as_it_would_have()
    {
        FakeChain.MissingExtension = "VK_KHR_no_such_thing";
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.ErrorExtensionNotPresent, loader.CreateInstance(true, Surface, "VK_KHR_no_such_thing"));

        // Once with the layer's extension and once without: the game's own request is what fails.
        Assert.Equal(2, FakeChain.InstanceExtensionLists.Count);
        Assert.Equal(0, FakeChain.InstancesCreated);
        Assert.Equal(0, LayerState.Instances.Count);
    }

    [Fact]
    public void A_device_that_will_present_gets_hdr_metadata_and_the_format_list_where_the_driver_has_them()
    {
        FakeChain.DeviceExtensionsOffered = ["VK_KHR_maintenance1", Swapchain, HdrMetadata, FormatList];
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 2, extensions: [Swapchain]));
        Assert.Equal([Swapchain, HdrMetadata, FormatList], Assert.Single(FakeChain.DeviceExtensionLists));

        var device = DeviceOf(loader);
        Assert.True(device.HasHdrMetadata && device.HasImageFormatList);
        Assert.Equal([new QueueRequest(0, 2, 0)], device.QueueRequests);
        Assert.Equal(FakeChain.LoaderDataPointer, device.SetLoaderData);
        Assert.Same(InstanceOf(loader), device.Instance);
        Assert.Equal(loader.PhysicalDevice, device.PhysicalDevice.Handle);

        // Nothing of the device was asked for beyond its creation: what converting needs is made with the first swapchain.
        Assert.Null(device.Resources);
        Assert.Equal(0, FakeChain.LoaderDataCalls);
        Assert.Equal(0, FakeChain.UnexpectedCalls);
    }

    [Fact]
    public void Only_what_the_driver_has_and_the_game_did_not_ask_for_is_added_to_a_device()
    {
        FakeChain.DeviceExtensionsOffered = [Swapchain, FormatList];
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: [Swapchain, FormatList]));
        Assert.Equal([Swapchain, FormatList], Assert.Single(FakeChain.DeviceExtensionLists));
        Assert.False(DeviceOf(loader).HasHdrMetadata);
        Assert.True(DeviceOf(loader).HasImageFormatList);
    }

    [Fact]
    public void A_device_that_will_not_present_is_created_exactly_as_asked()
    {
        FakeChain.DeviceExtensionsOffered = [Swapchain, HdrMetadata, FormatList];
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: ["VK_KHR_maintenance1"]));
        Assert.Equal(["VK_KHR_maintenance1"], Assert.Single(FakeChain.DeviceExtensionLists));
        Assert.False(DeviceOf(loader).HasHdrMetadata || DeviceOf(loader).HasImageFormatList);
    }

    /// <summary>A chain that counts its extensions and writes none (the made-up chain's old answer) adds nothing.</summary>
    [Fact]
    public void A_chain_that_cannot_say_what_the_device_has_gets_nothing_added()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: [Swapchain]));
        Assert.Equal([Swapchain], Assert.Single(FakeChain.DeviceExtensionLists));
    }

    [Fact]
    public void When_the_chain_refuses_what_the_layer_added_the_device_is_created_as_the_game_asked()
    {
        FakeChain.DeviceExtensionsOffered = [Swapchain, HdrMetadata, FormatList];
        FakeChain.MissingExtension = HdrMetadata;
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: [Swapchain]));
        Assert.Equal(2, FakeChain.DeviceExtensionLists.Count);
        Assert.Equal([Swapchain], FakeChain.DeviceExtensionLists[1]);
        Assert.Equal(FakeChain.DeviceLinksSeen[0], FakeChain.DeviceLinksSeen[1]);
        Assert.False(DeviceOf(loader).HasHdrMetadata || DeviceOf(loader).HasImageFormatList);
        Assert.Equal(1, FakeChain.DevicesCreated);
    }

    [Fact]
    public void A_surface_is_remembered_with_its_window_system_until_it_is_destroyed()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface, WaylandSurface));
        var instance = InstanceOf(loader);

        var wayland = loader.CreateWaylandSurface(0x1111, 0x2222);
        var xcb = loader.CreateXcbSurface(0x3333, 0x00C00007);
        Assert.Equal(2, FakeChain.SurfacesCreated);
        var first = instance.Surfaces.Find((nint)wayland)!;
        Assert.Equal((WindowSystem.Wayland, (nint)0x1111, (nint)0x2222), (first.WindowSystem, first.Display, first.Window));
        var second = instance.Surfaces.Find((nint)xcb)!;
        Assert.Equal((WindowSystem.Xcb, (nint)0x3333, (nint)0x00C00007), (second.WindowSystem, second.Display, second.Window));

        loader.DestroySurface(wayland);
        Assert.Null(instance.Surfaces.Find((nint)wayland));
        Assert.NotNull(instance.Surfaces.Find((nint)xcb));
        loader.DestroySurface(xcb);
        loader.DestroySurface(0);
        Assert.Equal(3, FakeChain.SurfacesDestroyed);
        Assert.Equal(0, instance.Surfaces.Count);
    }

    [Fact]
    public void A_game_that_asks_for_hdr_itself_is_passed_on_untouched_and_nothing_is_asked_of_the_surface()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);
        asked.imageFormat = VkFormat.A2B10G10R10UnormPack32;
        asked.imageColorSpace = VkColorSpaceKHR.Hdr10St2084EXT;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out var swapchain));

        var seen = Assert.Single(FakeChain.SwapchainsSeen);
        Assert.Equal((nint)(&asked), seen.CreateInfo);
        Assert.Equal(seen.Handle, swapchain);
        Assert.Equal(0, FakeChain.SurfaceQueries);
        Assert.Equal(ConversionRefusal.GameIsHdr, DeviceOf(loader).LastDecision);
        Assert.Null(DeviceOf(loader).Resources);
    }

    [Fact]
    public void A_surface_without_hdr10_leaves_the_swapchain_as_asked()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SurfaceFormats = [Sdr, new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.SrgbNonLinear }];
        var asked = Asked(surface);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal((nint)(&asked), Assert.Single(FakeChain.SwapchainsSeen).CreateInfo);
        Assert.Equal(ConversionRefusal.NoHdrFormat, DeviceOf(loader).LastDecision);
        Assert.Equal(0, DeviceOf(loader).Swapchains.Count);
    }

    [Fact]
    public void Each_thing_the_surface_or_the_device_cannot_do_has_its_own_reason()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);

        FakeChain.SurfaceUsage = VkImageUsageFlags.TransferDst;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.NoColorAttachment, DeviceOf(loader).LastDecision);
        FakeChain.SurfaceUsage = VkImageUsageFlags.ColorAttachment;

        FakeChain.ImageFormatResult = VkResult.ErrorFormatNotSupported;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.ProxyUnsupported, DeviceOf(loader).LastDecision);
        FakeChain.ImageFormatResult = VkResult.Success;

        asked.imageArrayLayers = 2;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.Layered, DeviceOf(loader).LastDecision);

        // Every one of them went down exactly as the game passed it, and nothing of the layer's was made.
        Assert.Equal(3, FakeChain.SwapchainsSeen.Count);
        var passed = (nint)(&asked);
        Assert.Equal([passed, passed, passed], FakeChain.SwapchainsSeen.Select(seen => seen.CreateInfo));
        Assert.Equal(0, FakeChain.ImagesCreated);
        Assert.Equal(3, DeviceOf(loader).SwapchainsCreated);
        Assert.Equal(0, DeviceOf(loader).SwapchainsConverted);
    }

    [Fact]
    public void When_no_presenting_queue_can_draw_the_swapchain_is_left_as_asked()
    {
        FakeChain.QueueFlags = VkQueueFlags.Transfer;
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.PresentQueueCannotDraw, DeviceOf(loader).LastDecision);
        Assert.Equal((nint)(&asked), Assert.Single(FakeChain.SwapchainsSeen).CreateInfo);
    }

    [Fact]
    public void An_instance_without_the_colour_space_extension_converts_nothing()
    {
        FakeChain.SurfaceFormats = [Sdr, Hdr10];
        FakeChain.MissingExtension = ColorSpace;
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance(true, Surface));
        Assert.Equal(VkResult.Success, loader.CreateDevice(queues: 1, extensions: [Swapchain]));
        var asked = Asked(loader.CreateWaylandSurface(1, 2));
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.NoColorSpaceExtension, DeviceOf(loader).LastDecision);
        Assert.Equal(0, FakeChain.SurfaceQueries);
    }

    /// <summary>
    /// The HDR10 swapchain is made and then the layer's own images cannot be (the made-up chain refuses
    /// <c>vkCreateImage</c>). The game must still get the swapchain it asked for: made in the HDR one's place, which is
    /// then destroyed.
    /// </summary>
    [Fact]
    public void When_the_layers_own_setup_fails_the_game_gets_the_swapchain_it_asked_for()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);
        asked.flags = (VkSwapchainCreateFlagsKHR)MutableFormat;
        asked.imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferDst;
        asked.oldSwapchain = new VkSwapchainKHR(0x4242);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out var swapchain));

        Assert.Equal(2, FakeChain.SwapchainsSeen.Count);
        var hdr = FakeChain.SwapchainsSeen[0];
        Assert.Equal((VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT), (hdr.Format, hdr.ColorSpace));
        Assert.Equal(0u, hdr.Flags & MutableFormat);
        Assert.Equal(VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc, hdr.Usage);
        Assert.Equal(0x4242UL, hdr.OldSwapchain);
        Assert.NotEqual((nint)(&asked), hdr.CreateInfo);

        var given = FakeChain.SwapchainsSeen[1];
        Assert.Equal((VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR.SrgbNonLinear), (given.Format, given.ColorSpace));
        Assert.Equal(MutableFormat, given.Flags);
        Assert.Equal(asked.imageUsage, given.Usage);
        Assert.Equal(hdr.Handle, given.OldSwapchain);
        Assert.Equal(given.Handle, swapchain);
        Assert.Equal([hdr.Handle], FakeChain.SwapchainsDestroyed);

        // The game's own structure was not written to.
        Assert.Equal(0x4242UL, asked.oldSwapchain.Handle);
        Assert.Equal(VkFormat.B8G8R8A8Srgb, asked.imageFormat);

        var device = DeviceOf(loader);
        Assert.Equal(ConversionRefusal.SetupFailed, device.LastDecision);
        Assert.Equal(0, device.Swapchains.Count);
        Assert.Equal(1, FakeChain.ImagesCreated);

        // The device's queue was fetched down the chain and shown to the loader, as a layer must.
        Assert.NotNull(device.Resources);
        Assert.Equal(1, FakeChain.LoaderDataCalls);
        Assert.True(device.Resources.TryFamilyOf(new VkQueue(loader.Queue), out var family));
        Assert.Equal(0u, family);
        Assert.False(device.Resources.TryFamilyOf(new VkQueue(loader.PhysicalDevice), out _));
    }

    [Fact]
    public void When_the_hdr_swapchain_itself_cannot_be_made_the_games_request_goes_down_as_it_is()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SwapchainResults.Enqueue(VkResult.ErrorInitializationFailed);
        var asked = Asked(surface);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out var swapchain));
        Assert.Equal(2, FakeChain.SwapchainsSeen.Count);
        Assert.Equal(VkResult.ErrorInitializationFailed, FakeChain.SwapchainsSeen[0].Result);
        Assert.Equal((nint)(&asked), FakeChain.SwapchainsSeen[1].CreateInfo);
        Assert.Equal(FakeChain.SwapchainsSeen[1].Handle, swapchain);
        Assert.Empty(FakeChain.SwapchainsDestroyed);
        Assert.Equal(ConversionRefusal.SetupFailed, DeviceOf(loader).LastDecision);
    }

    /// <summary>
    /// A swapchain named as <c>oldSwapchain</c> is retired by the attempt whether or not it succeeds, and a retired
    /// swapchain may not be named again: the second attempt goes without it.
    /// </summary>
    [Fact]
    public void When_the_hdr_swapchain_cannot_be_made_the_games_old_swapchain_is_not_named_a_second_time()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SurfaceFormats = [Sdr];
        var first = Asked(surface);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&first, out var old));
        FakeChain.SurfaceFormats = [Sdr, Hdr10];
        FakeChain.SwapchainsSeen.Clear();

        FakeChain.SwapchainResults.Enqueue(VkResult.ErrorInitializationFailed);
        var asked = Asked(surface);
        asked.oldSwapchain = new VkSwapchainKHR(old);
        asked.minImageCount = 4;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out var swapchain));
        Assert.Equal(2, FakeChain.SwapchainsSeen.Count);
        Assert.Equal((VkResult.ErrorInitializationFailed, old), (FakeChain.SwapchainsSeen[0].Result, FakeChain.SwapchainsSeen[0].OldSwapchain));
        Assert.Equal((VkFormat.B8G8R8A8Srgb, 0UL, swapchain), (FakeChain.SwapchainsSeen[1].Format, FakeChain.SwapchainsSeen[1].OldSwapchain, FakeChain.SwapchainsSeen[1].Handle));

        // The game's own structure still names its old swapchain: the layer changed a copy.
        Assert.Equal(old, asked.oldSwapchain.Handle);
        Assert.Empty(FakeChain.SwapchainsDestroyed);
        Assert.Equal(ConversionRefusal.SetupFailed, DeviceOf(loader).LastDecision);
    }

    /// <summary>Flags that are about presenting go down with the HDR10 swapchain; the mutable-format flag is the proxy images' business and does not.</summary>
    [Theory]
    [InlineData(0x40u, 0x40u)] // present id 2
    [InlineData(0x80u, 0x80u)] // present wait 2
    [InlineData(0x200u, 0x200u)] // present timing
    [InlineData(0x2C4u, 0x2C0u)] // all three and mutable format
    [InlineData(0x8u, 0x0u)] // deferred memory allocation: the layer needs the images at once
    public void Flags_about_presenting_go_down_with_the_hdr_swapchain(uint flags, uint below)
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);
        asked.flags = (VkSwapchainCreateFlagsKHR)flags;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));

        // Here the layer's own images cannot be made (there is no device below), so the attempt is all there is to see.
        Assert.Equal(ConversionRefusal.SetupFailed, DeviceOf(loader).LastDecision);
        Assert.Equal((VkFormat.A2B10G10R10UnormPack32, below), (FakeChain.SwapchainsSeen[0].Format, (uint)FakeChain.SwapchainsSeen[0].Flags));
        Assert.Equal((VkFormat.B8G8R8A8Srgb, flags), (FakeChain.SwapchainsSeen[1].Format, (uint)FakeChain.SwapchainsSeen[1].Flags));
    }

    /// <summary>What the layer's ordinary images cannot be: protected, bound by region, resolved into, shared with the display, or something not invented yet.</summary>
    [Theory]
    [InlineData(0x1u, VkPresentModeKHR.Fifo)] // split-instance bind regions
    [InlineData(0x2u, VkPresentModeKHR.Fifo)] // protected
    [InlineData(0x100u, VkPresentModeKHR.Fifo)] // multisampled render to single sampled
    [InlineData(0x10u, VkPresentModeKHR.Fifo)] // no such flag yet
    [InlineData(0x40000000u, VkPresentModeKHR.Fifo)]
    [InlineData(0x44u, VkPresentModeKHR.SharedDemandRefresh)]
    [InlineData(0u, VkPresentModeKHR.SharedContinuousRefresh)]
    public void Flags_and_present_modes_the_layers_images_cannot_honour_leave_the_swapchain_as_asked(uint flags, VkPresentModeKHR mode)
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var asked = Asked(surface);
        asked.flags = (VkSwapchainCreateFlagsKHR)flags;
        asked.presentMode = mode;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(ConversionRefusal.UnsupportedFlags, DeviceOf(loader).LastDecision);
        Assert.Equal((nint)(&asked), Assert.Single(FakeChain.SwapchainsSeen).CreateInfo);
        Assert.Equal(0, FakeChain.SurfaceQueries);
    }

    [Fact]
    public void A_swapchain_the_chain_refuses_is_refused_to_the_game_with_the_chains_error()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SurfaceFormats = [Sdr];
        FakeChain.SwapchainResults.Enqueue(VkResult.ErrorNativeWindowInUseKHR);
        var asked = Asked(surface);
        Assert.Equal(VkResult.ErrorNativeWindowInUseKHR, loader.CreateSwapchain(&asked, out var swapchain));
        Assert.Equal(0UL, swapchain);
    }

    /// <summary>
    /// The game's list of view formats is about the images the game gets: the HDR10 swapchain goes down without it and
    /// with everything else of the chain, and the game's own structures are not written to.
    /// </summary>
    [Fact]
    public void The_hdr_swapchain_gets_the_games_chain_without_its_list_of_view_formats()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var formats = stackalloc VkFormat[2] { VkFormat.B8G8R8A8Srgb, VkFormat.B8G8R8A8Unorm };
        var modes = stackalloc VkPresentModeKHR[2] { VkPresentModeKHR.Fifo, VkPresentModeKHR.Mailbox };

        // { sType, pNext, latencyModeEnable }, { sType, pNext, count, pointer } twice.
        var latency = stackalloc nint[3];
        var list = stackalloc nint[4];
        var presentModes = stackalloc nint[4];
        ((ChainHeader*)presentModes)->SType = (VkStructureType)1000275002;
        ((ChainHeader*)presentModes)->PNext = (ChainHeader*)list;
        presentModes[2] = 2;
        presentModes[3] = (nint)modes;
        ((ChainHeader*)list)->SType = SwapchainChain.FormatList;
        ((ChainHeader*)list)->PNext = (ChainHeader*)latency;
        list[2] = 2;
        list[3] = (nint)formats;
        ((ChainHeader*)latency)->SType = (VkStructureType)1000505007;
        latency[2] = 1;

        var asked = Asked(surface);
        asked.flags = (VkSwapchainCreateFlagsKHR)MutableFormat;
        asked.pNext = presentModes;
        FakeChain.KeepSwapchainChains = true;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));

        // The HDR10 one: the present modes (a copy, with what they point to) and the latency structure (the game's own).
        var hdr = FakeChain.SwapchainsSeen[0];
        Assert.Equal([(1000275002, 32), (1000505007, 24)], hdr.Chain.Select(c => (c.Type, c.Bytes.Length)));
        Assert.NotEqual((nint)presentModes, hdr.Chain[0].Address);
        Assert.Equal((nint)latency, hdr.Chain[1].Address);
        Assert.Equal(new ReadOnlySpan<byte>(&presentModes[2], 16), hdr.Chain[0].Bytes.AsSpan(16));

        // The one the game gets when the layer's own setup then fails: its chain, list and all.
        Assert.Equal([1000275002, 1000147000, 1000505007], FakeChain.SwapchainsSeen[1].Chain.Select(c => c.Type));
        Assert.Equal((nint)presentModes, FakeChain.SwapchainsSeen[1].Chain[0].Address);
        Assert.True(((ChainHeader*)presentModes)->PNext == (ChainHeader*)list && ((ChainHeader*)list)->PNext == (ChainHeader*)latency);
    }

    [Fact]
    public void A_chain_without_a_list_goes_down_as_the_games_own_and_one_that_is_only_a_list_as_nothing()
    {
        var storage = stackalloc byte[SwapchainChain.StorageBytes];
        var latency = stackalloc nint[3];
        ((ChainHeader*)latency)->SType = (VkStructureType)1000505007;
        Assert.True(SwapchainChain.WithoutFormatList(latency, storage) == latency);
        Assert.True(SwapchainChain.WithoutFormatList(null, storage) == null);
        Assert.False(SwapchainChain.HasFormatList(latency));

        var list = stackalloc nint[4];
        ((ChainHeader*)list)->SType = SwapchainChain.FormatList;
        Assert.True(SwapchainChain.WithoutFormatList(list, storage) == null);
        Assert.True(SwapchainChain.HasFormatList(list));

        // First in the chain, the usual place: nothing is copied.
        ((ChainHeader*)list)->PNext = (ChainHeader*)latency;
        Assert.True(SwapchainChain.WithoutFormatList(list, storage) == latency);

        // Two lists, which nothing allows and nothing prevents: both are left out.
        var second = stackalloc nint[4];
        ((ChainHeader*)second)->SType = SwapchainChain.FormatList;
        ((ChainHeader*)second)->PNext = (ChainHeader*)list;
        Assert.True(SwapchainChain.WithoutFormatList(second, storage) == latency);
        ((ChainHeader*)latency)->PNext = (ChainHeader*)second;
        ((ChainHeader*)second)->PNext = null;
        var result = (ChainHeader*)SwapchainChain.WithoutFormatList(list, storage);
        Assert.True(result == (ChainHeader*)storage && result->SType == (VkStructureType)1000505007 && result->PNext == null);
        Assert.True(((ChainHeader*)latency)->PNext == (ChainHeader*)second);
    }

    /// <summary>What a structure the layer has never heard of asks for cannot be judged: the swapchain is the game's.</summary>
    [Theory]
    [InlineData(1000668002)] // VkImageUsageFlags2CreateInfoKHR: replaces the usage the layer would set
    [InlineData(1000999000)]
    [InlineData(0)]
    public void A_swapchain_with_a_structure_the_layer_does_not_know_is_left_alone(int type)
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        var unknown = stackalloc nint[8];
        ((ChainHeader*)unknown)->SType = (VkStructureType)type;
        var known = stackalloc nint[3];
        ((ChainHeader*)known)->SType = (VkStructureType)1000505007;
        ((ChainHeader*)known)->PNext = (ChainHeader*)unknown;
        var asked = Asked(surface);
        asked.pNext = known;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal((nint)(&asked), Assert.Single(FakeChain.SwapchainsSeen).CreateInfo);
        Assert.Equal(ConversionRefusal.UnknownStructure, DeviceOf(loader).LastDecision);
        Assert.Equal(0, FakeChain.SurfaceQueries);
    }

    [Fact]
    public void A_chain_that_never_ends_is_not_followed_for_ever()
    {
        var first = stackalloc nint[3];
        var second = stackalloc nint[3];
        ((ChainHeader*)first)->SType = ((ChainHeader*)second)->SType = (VkStructureType)1000505007;
        ((ChainHeader*)first)->PNext = (ChainHeader*)second;
        ((ChainHeader*)second)->PNext = (ChainHeader*)first;
        Assert.Equal(SwapchainChain.TooLong, SwapchainChain.FirstUnknown(first));
        Assert.Equal((VkStructureType)0, SwapchainChain.FirstUnknown(null));
        ((ChainHeader*)second)->PNext = null;
        Assert.Equal((VkStructureType)0, SwapchainChain.FirstUnknown(first));
    }

    /// <summary>The sizes are the table's own claim about structures it copies: here against the compiler's where the binding has the type.</summary>
    [Fact]
    public void The_sizes_of_the_structures_that_are_copied_are_the_real_ones()
    {
        Assert.Equal(sizeof(VkImageFormatListCreateInfo), SwapchainChain.SizeOf(VkStructureType.ImageFormatListCreateInfo));
        Assert.Equal(sizeof(VkDeviceGroupSwapchainCreateInfoKHR), SwapchainChain.SizeOf(VkStructureType.DeviceGroupSwapchainCreateInfoKHR));
        Assert.Equal(sizeof(VkSwapchainCounterCreateInfoEXT), SwapchainChain.SizeOf(VkStructureType.SwapchainCounterCreateInfoEXT));
        Assert.Equal(sizeof(VkSwapchainDisplayNativeHdrCreateInfoAMD), SwapchainChain.SizeOf(VkStructureType.SwapchainDisplayNativeHdrCreateInfoAMD));
        Assert.Equal(sizeof(VkSurfaceFullScreenExclusiveInfoEXT), SwapchainChain.SizeOf(VkStructureType.SurfaceFullScreenExclusiveInfoEXT));
        Assert.Equal(sizeof(VkSwapchainPresentBarrierCreateInfoNV), SwapchainChain.SizeOf(VkStructureType.SwapchainPresentBarrierCreateInfoNV));
        Assert.Equal(sizeof(VkImageCompressionControlEXT), SwapchainChain.SizeOf(VkStructureType.ImageCompressionControlEXT));
        Assert.Equal(sizeof(VkSwapchainLatencyCreateInfoNV), SwapchainChain.SizeOf(VkStructureType.SwapchainLatencyCreateInfoNV));
        Assert.Equal(sizeof(VkSurfaceFullScreenExclusiveWin32InfoEXT), SwapchainChain.SizeOf((VkStructureType)1000255001));
        Assert.Equal(sizeof(VkSwapchainPresentModesCreateInfoKHR), SwapchainChain.SizeOf((VkStructureType)1000275002));
        Assert.Equal(sizeof(VkSwapchainPresentScalingCreateInfoKHR), SwapchainChain.SizeOf((VkStructureType)1000275004));
        Assert.Equal(0, SwapchainChain.SizeOf(VkStructureType.SwapchainCreateInfoKHR));
        Assert.Equal(0, SwapchainChain.SizeOf((VkStructureType)1000668002));
        foreach (var type in Enum.GetValues<VkStructureType>())
        {
            Assert.InRange(SwapchainChain.SizeOf(type), 0, SwapchainChain.MaxStructureBytes);
        }
    }

    /// <summary>A swapchain the layer left alone is the chain's in every way: its images and its destruction go straight down.</summary>
    [Fact]
    public void A_swapchain_left_alone_is_never_looked_at_again()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SurfaceFormats = [Sdr];
        var asked = Asked(surface);
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out var swapchain));

        var images = (delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult>)loader.DeviceFunction(loader.Device, "vkGetSwapchainImagesKHR");
        uint count = 0;
        Assert.Equal(VkResult.Success, images(new VkDevice(loader.Device), new VkSwapchainKHR(swapchain), &count, null));
        Assert.Equal(3u, count);
        var got = stackalloc VkImage[3];
        Assert.Equal(VkResult.Success, images(new VkDevice(loader.Device), new VkSwapchainKHR(swapchain), &count, got));
        Assert.Equal((swapchain << 8) + 1, got[0].Handle);

        // A present that names it is the game's own structure, untouched.
        var index = 0u;
        var handle = new VkSwapchainKHR(swapchain);
        var present = new VkPresentInfoKHR { swapchainCount = 1, pSwapchains = &handle, pImageIndices = &index };
        Assert.Equal(FakeChain.PresentResult, loader.Present(new VkQueue(loader.Queue), &present));
        Assert.Equal((nint)(&present), FakeChain.LastPresentInfo);

        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)loader.DeviceFunction(loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(loader.Device), new VkSwapchainKHR(swapchain), null);
        destroy(new VkDevice(loader.Device), default, null);
        Assert.Equal([swapchain, 0UL], FakeChain.SwapchainsDestroyed);
        Assert.Equal(0, FakeChain.UnexpectedCalls);
    }

    /// <summary>A resize makes a swapchain for every size on the way: after the first few, a repeated outcome is counted and not logged.</summary>
    [Fact]
    public void A_storm_of_swapchains_with_the_same_outcome_is_counted_not_logged()
    {
        using var loader = GameOnAnHdrSurface(out var surface);
        FakeChain.SurfaceFormats = [Sdr];
        var asked = Asked(surface);
        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        }

        var device = DeviceOf(loader);
        Assert.Equal(50, device.SwapchainsCreated);
        Assert.Equal(46, device.SwapchainsNotLogged);

        // A different outcome is said again.
        asked.imageColorSpace = VkColorSpaceKHR.Hdr10St2084EXT;
        Assert.Equal(VkResult.Success, loader.CreateSwapchain(&asked, out _));
        Assert.Equal(46, device.SwapchainsNotLogged);
    }
}
