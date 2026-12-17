using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LayerSerialDefinition : ICollectionFixture<NvHdrVk.Tests.Shared.GpuMachineLock>
{
    public const string Name = "The layer (serial: one made-up chain, and exact allocation counts)";
}

/// <summary>
/// The layer's entry points, called in this process the way the loader calls them, with a made-up chain below. No
/// Vulkan library and no GPU are involved, so these run everywhere, Windows included. The same conversation is held
/// with the published library by the C harness and with the real loader by the test host.
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public unsafe class FakeLoaderTests
{
    public FakeLoaderTests() => FakeChain.Reset();

    [Fact]
    public void Negotiation_gives_the_loader_the_two_lookup_functions_at_interface_version_2()
    {
        var negotiate = (delegate* unmanaged<NegotiateLayerInterface*, VkResult>)&Exports.Negotiate;
        var version = new NegotiateLayerInterface { SType = NegotiateLayerStructType.InterfaceStruct, LoaderLayerInterfaceVersion = 2 };
        Assert.Equal(VkResult.Success, negotiate(&version));
        Assert.Equal(2u, version.LoaderLayerInterfaceVersion);
        Assert.True(version.GetInstanceProcAddr != null && version.GetDeviceProcAddr != null);
        Assert.True(version.GetPhysicalDeviceProcAddr == null);

        // A newer loader: the layer answers with the version it implements.
        version = new NegotiateLayerInterface { SType = NegotiateLayerStructType.InterfaceStruct, LoaderLayerInterfaceVersion = 7 };
        Assert.Equal(VkResult.Success, negotiate(&version));
        Assert.Equal(2u, version.LoaderLayerInterfaceVersion);

        // A loader too old for this function to exist, a structure of another kind, and nothing at all.
        version = new NegotiateLayerInterface { SType = NegotiateLayerStructType.InterfaceStruct, LoaderLayerInterfaceVersion = 1 };
        Assert.Equal(VkResult.ErrorInitializationFailed, negotiate(&version));
        Assert.True(version.GetInstanceProcAddr == null);
        version = new NegotiateLayerInterface { SType = NegotiateLayerStructType.Uninitialized, LoaderLayerInterfaceVersion = 2 };
        Assert.Equal(VkResult.ErrorInitializationFailed, negotiate(&version));
        Assert.Equal(VkResult.ErrorInitializationFailed, negotiate(null));
    }

    [Fact]
    public void An_instance_and_a_device_are_created_through_the_chain_and_frames_pass_down_it()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(1, FakeChain.InstancesCreated);
        Assert.NotNull(LayerState.Instances.Find(DispatchKey.Of(loader.Instance)));

        Assert.Equal(VkResult.Success, loader.CreateDevice());
        Assert.Equal(1, FakeChain.DevicesCreated);
        var device = LayerState.Devices.Find(DispatchKey.Of(loader.Device));
        Assert.NotNull(device);
        Assert.True(device.Dispatch.HasSwapchain);
        Assert.True(loader.Present != null);
        Assert.NotEqual(FakeChain.PresentPointer, (nint)loader.Present);

        var info = new VkPresentInfoKHR();
        for (var i = 1; i <= 100; i++)
        {
            // What the chain returns comes back, and it was given the very structure the application passed.
            Assert.Equal(FakeChain.PresentResult, loader.Present(new VkQueue(loader.Queue), &info));
            Assert.Equal(i, FakeChain.Presents);
            Assert.Equal((nint)(&info), FakeChain.LastPresentInfo);
        }

        Assert.Equal(100, device.Stats.Presents);
        Assert.Equal(100 - PresentStats.WarmUpPresents, device.Stats.Measured);

        var deviceKey = DispatchKey.Of(loader.Device);
        var instanceKey = DispatchKey.Of(loader.Instance);
        loader.DestroyDevice();
        Assert.Equal(1, FakeChain.DevicesDestroyed);
        Assert.Null(LayerState.Devices.Find(deviceKey));
        loader.DestroyInstance();
        Assert.Equal(1, FakeChain.InstancesDestroyed);
        Assert.Null(LayerState.Instances.Find(instanceKey));

        // The layer looked up many functions and called only the ones it is there for.
        Assert.Equal(0, FakeChain.UnexpectedCalls);
    }

    [Fact]
    public void A_present_allocates_nothing()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(VkResult.Success, loader.CreateDevice());
        var info = new VkPresentInfoKHR();
        var queue = new VkQueue(loader.Queue);
        for (var i = 0; i < 1_000; i++)
        {
            loader.Present(queue, &info);
        }

        var total = 0L;
        for (var window = 0; window < 3; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
            {
                loader.Present(queue, &info);
            }

            total += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, total);

        // And the layer's own count, which is what a run in a real game reports, agrees.
        var stats = LayerState.Devices.Find(DispatchKey.Of(loader.Device))!.Stats;
        Assert.Equal(31_000, stats.Presents);
        Assert.Equal(0, stats.AllocatedBytes);
    }

    [Fact]
    public void Each_lookup_function_offers_its_own_functions_and_otherwise_the_chains()
    {
        using var loader = new LoaderSession();
        Assert.Equal(0, loader.NullName());

        // Without an instance: what needs none, and vkCreateDevice, which layers above fetch that way.
        Assert.NotEqual(0, loader.InstanceFunction(0, "vkCreateDevice"));
        Assert.NotEqual(FakeChain.UnexpectedPointer, loader.InstanceFunction(0, "vkCreateDevice"));
        Assert.NotEqual(0, loader.InstanceFunction(0, "vkCreateInstance"));
        Assert.NotEqual(0, loader.InstanceFunction(0, "vkGetInstanceProcAddr"));
        Assert.NotEqual(0, loader.InstanceFunction(0, "vkEnumerateInstanceLayerProperties"));
        Assert.NotEqual(0, loader.InstanceFunction(0, "vkEnumerateInstanceExtensionProperties"));
        Assert.Equal(0, loader.InstanceFunction(0, "vkDestroyInstance"));
        Assert.Equal(0, loader.InstanceFunction(0, "vkQueuePresentKHR"));
        Assert.Equal(0, loader.InstanceFunction(0, ""));

        Assert.Equal(VkResult.Success, loader.CreateInstance());
        var chainsOwn = FakeChain.UnexpectedPointer;
        Assert.NotEqual(0, loader.InstanceFunction(loader.Instance, "vkDestroyInstance"));
        Assert.NotEqual(chainsOwn, loader.InstanceFunction(loader.Instance, "vkDestroyInstance"));
        Assert.NotEqual(chainsOwn, loader.InstanceFunction(loader.Instance, "vkCreateDevice"));
        Assert.NotEqual(chainsOwn, loader.InstanceFunction(loader.Instance, "vkEnumerateDeviceLayerProperties"));
        Assert.Equal(chainsOwn, loader.InstanceFunction(loader.Instance, "vkEnumeratePhysicalDevices"));
        Assert.Equal(chainsOwn, loader.InstanceFunction(loader.Instance, "vkGetPhysicalDeviceSurfaceFormats2KHR"));

        // A surface's creation and destruction are the layer's: it notes the window system.
        foreach (var taken in (string[])["vkCreateWaylandSurfaceKHR", "vkCreateXcbSurfaceKHR", "vkCreateXlibSurfaceKHR", "vkDestroySurfaceKHR"])
        {
            Assert.NotEqual(0, loader.InstanceFunction(loader.Instance, taken));
            Assert.NotEqual(chainsOwn, loader.InstanceFunction(loader.Instance, taken));
        }

        Assert.Equal(0, loader.InstanceFunction(loader.Instance, "vkNoSuchFunction"));
        Assert.Equal(chainsOwn, loader.InstanceFunction(loader.Instance, "")); // passed down as it is, not read through a null pointer
        Assert.Equal(loader.InstanceFunction(0, "vkCreateDevice"), loader.InstanceFunction(loader.Instance, "vkCreateDevice"));
        Assert.Equal(loader.InstanceFunction(0, "vkGetInstanceProcAddr"), loader.InstanceFunction(loader.Instance, "vkGetInstanceProcAddr"));

        // An instance or device the layer never saw: nothing to offer and no chain to ask.
        var stranger = FakeChain.NewHandle();
        Assert.Equal(0, loader.InstanceFunction(stranger, "vkDestroyInstance"));
        Assert.Equal(0, loader.DeviceFunction(stranger, "vkQueuePresentKHR"));
        Assert.Equal(0, loader.DeviceFunction(0, "vkQueuePresentKHR"));
        FakeChain.Free(stranger);

        Assert.Equal(VkResult.Success, loader.CreateDevice());
        Assert.Equal((nint)loader.Present, loader.InstanceFunction(loader.Instance, "vkQueuePresentKHR"));
        Assert.NotEqual(chainsOwn, loader.DeviceFunction(loader.Device, "vkDestroyDevice"));
        Assert.NotEqual(0, loader.DeviceFunction(loader.Device, "vkGetDeviceProcAddr"));
        Assert.Equal(chainsOwn, loader.DeviceFunction(loader.Device, "vkQueueSubmit"));
        Assert.Equal(chainsOwn, loader.DeviceFunction(loader.Device, "vkAcquireNextImageKHR"));

        // The swapchain's creation, destruction and images are the layer's.
        foreach (var taken in (string[])["vkCreateSwapchainKHR", "vkDestroySwapchainKHR", "vkGetSwapchainImagesKHR", "vkSetHdrMetadataEXT"])
        {
            Assert.NotEqual(chainsOwn, loader.DeviceFunction(loader.Device, taken));
            Assert.NotEqual(0, loader.DeviceFunction(loader.Device, taken));
            Assert.Equal(loader.DeviceFunction(loader.Device, taken), loader.InstanceFunction(loader.Instance, taken));
        }

        Assert.Equal(0, loader.DeviceFunction(loader.Device, "vkNoSuchFunction"));
        Assert.Equal(chainsOwn, loader.DeviceFunction(loader.Device, ""));
        Assert.Equal(0, FakeChain.UnexpectedCalls);
    }

    /// <summary>
    /// A layer above this one that fetches the next link's <c>vkCreateDevice</c> with a null instance (vkBasalt, RTSS and
    /// everything built on the Khronos sample layer do) gets this layer's function, and a device made through it is
    /// followed like any other. Returning null there made the game's device creation fail, or jump to address 0.
    /// </summary>
    [Fact]
    public void A_device_can_be_created_through_a_function_fetched_without_an_instance()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(VkResult.Success, loader.CreateDevice(lookUpWithoutInstance: true));
        Assert.Equal(1, FakeChain.DevicesCreated);
        Assert.NotNull(LayerState.Devices.Find(DispatchKey.Of(loader.Device)));
        Assert.True(loader.Present != null && (nint)loader.Present != FakeChain.PresentPointer);

        var info = default(VkPresentInfoKHR);
        Assert.Equal(FakeChain.PresentResult, loader.Present(new VkQueue(loader.Queue), &info));
        Assert.Equal(1, FakeChain.Presents);
    }

    /// <summary>A function whose extension is not enabled must come back null, also where the layer would take it.</summary>
    [Fact]
    public void A_device_without_the_swapchain_extension_gets_no_present_function()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        FakeChain.SwapchainEnabled = false;
        Assert.Equal(VkResult.Success, loader.CreateDevice());
        Assert.True(loader.Present == null);
        Assert.Equal(0, loader.InstanceFunction(loader.Instance, "vkQueuePresentKHR"));
        Assert.False(LayerState.Devices.Find(DispatchKey.Of(loader.Device))!.Dispatch.HasSwapchain);
        Assert.NotEqual(0, loader.DeviceFunction(loader.Device, "vkDestroyDevice"));
    }

    [Fact]
    public void Creation_fails_cleanly_without_the_loaders_chain_or_when_the_chain_fails()
    {
        using var loader = new LoaderSession();
        var instances = LayerState.Instances.Count;
        var devices = LayerState.Devices.Count;

        // No chain information: not called by a loader. Nothing below is called.
        Assert.Equal(VkResult.ErrorInitializationFailed, loader.CreateInstance(withLink: false));
        Assert.Equal(0, FakeChain.InstancesCreated);

        // The chain below fails: its error is the answer, and nothing is kept.
        FakeChain.CreateResult = VkResult.ErrorIncompatibleDriver;
        Assert.Equal(VkResult.ErrorIncompatibleDriver, loader.CreateInstance());
        Assert.Equal(instances, LayerState.Instances.Count);

        FakeChain.CreateResult = VkResult.Success;
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(VkResult.ErrorInitializationFailed, loader.CreateDevice(withLink: false));
        Assert.Equal(0, FakeChain.DevicesCreated);
        FakeChain.CreateResult = VkResult.ErrorTooManyObjects;
        Assert.Equal(VkResult.ErrorTooManyObjects, loader.CreateDevice());
        Assert.Equal(devices, LayerState.Devices.Count);

        FakeChain.CreateResult = VkResult.Success;
        Assert.Equal(VkResult.Success, loader.CreateDevice());
        Assert.Equal(devices + 1, LayerState.Devices.Count);
    }

    [Fact]
    public void Destroying_nothing_or_a_stranger_does_nothing()
    {
        using var loader = new LoaderSession();
        Assert.Equal(VkResult.Success, loader.CreateInstance());
        Assert.Equal(VkResult.Success, loader.CreateDevice());
        var destroyDevice = (delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)loader.DeviceFunction(loader.Device, "vkDestroyDevice");
        var destroyInstance = (delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)loader.InstanceFunction(loader.Instance, "vkDestroyInstance");

        // Vulkan allows destroying a null handle.
        destroyDevice(default, null);
        destroyInstance(default, null);

        // A handle this layer never saw has no chain to be passed to; the call returns without touching anything.
        var stranger = FakeChain.NewHandle();
        destroyDevice(new VkDevice(stranger), null);
        destroyInstance(new VkInstance(stranger), null);
        FakeChain.Free(stranger);
        Assert.Equal(0, FakeChain.DevicesDestroyed + FakeChain.InstancesDestroyed);
        Assert.NotNull(LayerState.Devices.Find(DispatchKey.Of(loader.Device)));
    }

    /// <summary>
    /// A queue whose key matches no device cannot happen with a working loader. If it does, a process with one device
    /// keeps presenting through it; with more than one there is no telling whose queue it is, and the call fails.
    /// </summary>
    [Fact]
    public void A_queue_that_matches_no_device_uses_the_only_device_or_fails()
    {
        using var first = new LoaderSession();
        Assert.Equal(VkResult.Success, first.CreateInstance());
        Assert.Equal(VkResult.Success, first.CreateDevice());
        var before = LayerState.Devices.Count;
        var strangeQueue = FakeChain.NewHandle();
        var info = new VkPresentInfoKHR();
        try
        {
            if (before == 1)
            {
                Assert.Equal(FakeChain.PresentResult, first.Present(new VkQueue(strangeQueue), &info));
                Assert.Equal(1, FakeChain.Presents);
            }

            using var second = new LoaderSession();
            Assert.Equal(VkResult.Success, second.CreateInstance());
            Assert.Equal(VkResult.Success, second.CreateDevice());
            var presents = FakeChain.Presents;
            Assert.Equal(VkResult.ErrorDeviceLost, first.Present(new VkQueue(strangeQueue), &info));
            Assert.Equal(presents, FakeChain.Presents);

            // Each device's own queue still reaches its own device.
            Assert.Equal(FakeChain.PresentResult, second.Present(new VkQueue(second.Queue), &info));
            Assert.Equal(FakeChain.PresentResult, first.Present(new VkQueue(first.Queue), &info));
            Assert.Equal(1, LayerState.Devices.Find(DispatchKey.Of(second.Device))!.Stats.Presents);
        }
        finally
        {
            FakeChain.Free(strangeQueue);
        }
    }

    [Fact]
    public void The_layer_describes_itself_and_adds_no_extensions()
    {
        using var loader = new LoaderSession();
        var layers = (delegate* unmanaged<uint*, VkLayerProperties*, VkResult>)loader.InstanceFunction(0, "vkEnumerateInstanceLayerProperties");
        uint count = 9;
        Assert.Equal(VkResult.Success, layers(&count, null));
        Assert.Equal(1u, count);

        var properties = stackalloc VkLayerProperties[2];
        new Span<byte>(properties, 2 * sizeof(VkLayerProperties)).Fill(0xEE);
        count = 2;
        Assert.Equal(VkResult.Success, layers(&count, properties));
        Assert.Equal(1u, count);
        var bytes = new ReadOnlySpan<byte>(properties, sizeof(VkLayerProperties));
        Assert.Equal("VK_LAYER_NVHDRVK_sdr_to_hdr", System.Text.Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]));
        Assert.Equal(LayerIdentity.SpecVersion, properties[0].specVersion.Value);
        Assert.Equal(1u, properties[0].implementationVersion);
        Assert.Equal("nv-hdr-vk: SDR to HDR conversion", System.Text.Encoding.UTF8.GetString(bytes[264..(264 + bytes[264..].IndexOf((byte)0))]));
        Assert.Equal(0xEE, *(byte*)(properties + 1)); // only the one element was written

        count = 0;
        Assert.Equal(VkResult.Incomplete, layers(&count, properties));
        Assert.Equal(VkResult.ErrorInitializationFailed, layers(null, null));

        var extensions = (delegate* unmanaged<byte*, uint*, VkExtensionProperties*, VkResult>)loader.InstanceFunction(0, "vkEnumerateInstanceExtensionProperties");
        fixed (byte* own = "VK_LAYER_NVHDRVK_sdr_to_hdr\0"u8, other = "VK_LAYER_other\0"u8)
        {
            count = 9;
            Assert.Equal(VkResult.Success, extensions(own, &count, null));
            Assert.Equal(0u, count);
            Assert.Equal(VkResult.ErrorLayerNotPresent, extensions(other, &count, null));
            Assert.Equal(VkResult.ErrorLayerNotPresent, extensions(null, &count, null));

            Assert.Equal(VkResult.Success, loader.CreateInstance());
            var deviceExtensions = (delegate* unmanaged<VkPhysicalDevice, byte*, uint*, VkExtensionProperties*, VkResult>)loader.InstanceFunction(loader.Instance, "vkEnumerateDeviceExtensionProperties");
            var physical = new VkPhysicalDevice(loader.PhysicalDevice);
            count = 9;
            Assert.Equal(VkResult.Success, deviceExtensions(physical, own, &count, null));
            Assert.Equal(0u, count);

            // Anything else is the chain's to answer.
            Assert.Equal(VkResult.Success, deviceExtensions(physical, null, &count, null));
            Assert.Equal(42u, count);
            count = 9;
            Assert.Equal(VkResult.Success, deviceExtensions(physical, other, &count, null));
            Assert.Equal(42u, count);

            var deviceLayers = (delegate* unmanaged<VkPhysicalDevice, uint*, VkLayerProperties*, VkResult>)loader.InstanceFunction(loader.Instance, "vkEnumerateDeviceLayerProperties");
            Assert.Equal(VkResult.Success, deviceLayers(physical, &count, null));
            Assert.Equal(1u, count);
        }
    }

    /// <summary>What launchers do: many instances and devices, one after another, each used briefly.</summary>
    [Fact]
    public void A_thousand_instances_and_devices_leave_nothing_behind()
    {
        var instances = LayerState.Instances.Count;
        var devices = LayerState.Devices.Count;
        var info = new VkPresentInfoKHR();
        for (var i = 0; i < 1_000; i++)
        {
            using var loader = new LoaderSession();
            Assert.Equal(VkResult.Success, loader.CreateInstance());
            Assert.Equal(VkResult.Success, loader.CreateDevice());
            Assert.Equal(FakeChain.PresentResult, loader.Present(new VkQueue(loader.Queue), &info));
        }

        Assert.Equal(1_000, FakeChain.InstancesCreated);
        Assert.Equal(1_000, FakeChain.InstancesDestroyed);
        Assert.Equal(1_000, FakeChain.DevicesDestroyed);
        Assert.Equal(1_000, FakeChain.Presents);
        Assert.Equal(instances, LayerState.Instances.Count);
        Assert.Equal(devices, LayerState.Devices.Count);
    }
}
