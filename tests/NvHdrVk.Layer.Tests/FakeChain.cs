using System.Runtime.InteropServices;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The chain below the layer, made up: functions with Vulkan's signatures that count their calls, and handles laid out
/// the way the loader lays them out (the first word of a dispatchable handle points at its dispatch table).
/// The counters are static, so the tests that use it run one at a time.
/// </summary>
internal static unsafe class FakeChain
{
    /// <summary>What <c>vkQueuePresentKHR</c> below returns: an unusual success code, to see that it comes back up.</summary>
    public const VkResult PresentResult = VkResult.SuboptimalKHR;

    public static int InstancesCreated { get; private set; }

    public static int InstancesDestroyed { get; private set; }

    public static int DevicesCreated { get; private set; }

    public static int DevicesDestroyed { get; private set; }

    public static int UnexpectedCalls { get; private set; }

    /// <summary>
    /// Lookups the chain was asked with a handle that is not what the function takes: <c>vkGetInstanceProcAddr</c>
    /// with something other than a live instance (or null), <c>vkGetDeviceProcAddr</c> with something other than a
    /// live device. The real loader answers such a lookup with null or a crash; here it is counted and refused.
    /// </summary>
    public static int WrongHandleLookups { get; private set; }

    public static long Presents => Interlocked.Read(ref _presents);

    /// <summary>The <c>pPresentInfo</c> the last present below was given.</summary>
    public static nint LastPresentInfo { get; private set; }

    /// <summary>False: the chain has no swapchain functions, as when <c>VK_KHR_swapchain</c> is not enabled.</summary>
    public static bool SwapchainEnabled { get; set; } = true;

    /// <summary>What the next <c>vkCreateInstance</c> and <c>vkCreateDevice</c> below return.</summary>
    public static VkResult CreateResult { get; set; } = VkResult.Success;

    private static long _presents;

    // ---- What the swapchain decisions ask of the chain. ----

    /// <summary>The extension names the last <c>vkCreateInstance</c> below was given, one entry for each attempt.</summary>
    public static List<string[]> InstanceExtensionLists { get; } = [];

    /// <summary>The same for <c>vkCreateDevice</c>.</summary>
    public static List<string[]> DeviceExtensionLists { get; } = [];

    /// <summary>Where the chain's link pointed when each <c>vkCreateInstance</c> below was entered (-1: no link).</summary>
    public static List<nint> InstanceLinksSeen { get; } = [];

    /// <summary>The same for <c>vkCreateDevice</c>.</summary>
    public static List<nint> DeviceLinksSeen { get; } = [];

    /// <summary>What a failing create below leaves in the link, as a layer below that had taken its own entry would.</summary>
    public const nint MovedOn = 0x0D15EA5E;

    /// <summary>An extension the chain says it does not have: a create whose list names it fails with <c>VK_ERROR_EXTENSION_NOT_PRESENT</c>.</summary>
    public static string? MissingExtension { get; set; }

    /// <summary>What the device has, for <c>vkEnumerateDeviceExtensionProperties</c>. Null: the old made-up answer (a count of 42 and nothing written).</summary>
    public static string[]? DeviceExtensionsOffered { get; set; }

    /// <summary>What a surface offers.</summary>
    public static VkSurfaceFormatKHR[] SurfaceFormats { get; set; } = [];

    public static VkImageUsageFlags SurfaceUsage { get; set; } = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;

    public static VkQueueFlags QueueFlags { get; set; } = VkQueueFlags.Graphics | VkQueueFlags.Compute | VkQueueFlags.Transfer;

    public static VkResult ImageFormatResult { get; set; } = VkResult.Success;

    /// <summary>The largest side of a 3D image the physical device says it can make.</summary>
    public static uint Max3D { get; set; } = 2048;

    /// <summary>
    /// True: below the chain there is a device, the made-up one of the converter's tests (<see cref="FakeVulkan"/>), so
    /// that the layer's own images, pipeline, command buffers and submissions can be made and a swapchain is really
    /// converted, as far as anything is real here. Set before the device is created: the layer asks for its functions then.
    /// </summary>
    public static bool DeviceBelow { get; set; }

    /// <summary>The flags of a second queue family, which can present like the first; null: the device has one family.</summary>
    public static VkQueueFlags? SecondFamilyFlags { get; set; }

    /// <summary>What the next <c>vkQueuePresentKHR</c> calls below return, in order; <see cref="PresentResult"/> once it is empty.</summary>
    public static Queue<VkResult> PresentResults { get; } = new();

    /// <summary>Every present the chain saw while <see cref="DeviceBelow"/> is on.</summary>
    public static List<PresentSeen> PresentsSeen { get; } = [];

    public sealed record PresentSeen(ulong Queue, ulong[] Swapchains, uint[] Images, ulong[] Waits, nint Results, nint Next, VkResult Result);

    /// <summary>What <c>vkCreateImage</c> below returns: by default a failure, so that the layer's own setup fails after the HDR swapchain was made.</summary>
    public static VkResult CreateImageResult { get; set; } = VkResult.ErrorOutOfDeviceMemory;

    /// <summary>What the next <c>vkCreateSwapchainKHR</c> calls below return, in order; success once it is empty.</summary>
    public static Queue<VkResult> SwapchainResults { get; } = new();

    /// <summary>Every <c>vkCreateSwapchainKHR</c> the chain saw.</summary>
    public static List<SwapchainSeen> SwapchainsSeen { get; } = [];

    public static List<ulong> SwapchainsDestroyed { get; } = [];

    public static int SurfacesCreated { get; private set; }

    public static int SurfacesDestroyed { get; private set; }

    public static int SurfaceQueries { get; private set; }

    public static int ImagesCreated { get; private set; }

    public static int LoaderDataCalls { get; private set; }

    /// <summary>The queues the chain handed out, as <c>vkGetDeviceQueue</c> answers: the same handle for the same family and index.</summary>
    private static readonly Dictionary<(nint Device, uint Family, uint Index), nint> Queues = [];

    public static nint LoaderDataPointer => (nint)(delegate* unmanaged<VkDevice, void*, VkResult>)&SetLoaderData;

    /// <summary>The queue of a device the chain would hand out, made if need be.</summary>
    public static nint QueueOf(nint device, uint family, uint index)
    {
        if (!Queues.TryGetValue((device, family, index), out var queue))
        {
            queue = NewHandleOf(device);
            Queues[(device, family, index)] = queue;
        }

        return queue;
    }

    public sealed record SwapchainSeen(ulong Handle, VkFormat Format, VkColorSpaceKHR ColorSpace, uint Flags, VkImageUsageFlags Usage, ulong OldSwapchain, nint CreateInfo, VkResult Result, ChainEntry[] Chain);

    /// <summary>One structure of a create info's chain as the chain below saw it: where it was and, for the ones whose size the layer's table knows, its bytes.</summary>
    public sealed record ChainEntry(int Type, nint Address, byte[] Bytes);

    /// <summary>True: the chain of each swapchain's create info is recorded (it is read, so it has to be a real one).</summary>
    public static bool KeepSwapchainChains { get; set; }

    public static delegate* unmanaged<nint, byte*, nint> GetInstanceProcAddrPointer => &GetInstanceProcAddr;

    public static delegate* unmanaged<nint, byte*, nint> GetDeviceProcAddrPointer => &GetDeviceProcAddr;

    public static nint UnexpectedPointer => (nint)(delegate* unmanaged<void>)&Unexpected;

    public static nint PresentPointer => (nint)(delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult>)&QueuePresent;

    public static void Reset()
    {
        InstancesCreated = InstancesDestroyed = DevicesCreated = DevicesDestroyed = UnexpectedCalls = WrongHandleLookups = 0;
        Interlocked.Exchange(ref _presents, 0);
        LastPresentInfo = 0;
        SwapchainEnabled = true;
        CreateResult = VkResult.Success;

        InstanceExtensionLists.Clear();
        DeviceExtensionLists.Clear();
        InstanceLinksSeen.Clear();
        DeviceLinksSeen.Clear();
        MissingExtension = null;
        DeviceExtensionsOffered = null;
        SurfaceFormats = [];
        SurfaceUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
        QueueFlags = VkQueueFlags.Graphics | VkQueueFlags.Compute | VkQueueFlags.Transfer;
        ImageFormatResult = VkResult.Success;
        Max3D = 2048;
        CreateImageResult = VkResult.ErrorOutOfDeviceMemory;
        SwapchainResults.Clear();
        DeviceBelow = false;
        SecondFamilyFlags = null;
        PresentResults.Clear();
        PresentsSeen.Clear();
        KeepSwapchainChains = false;
        SwapchainsSeen.Clear();
        SwapchainsDestroyed.Clear();
        SurfacesCreated = SurfacesDestroyed = SurfaceQueries = ImagesCreated = LoaderDataCalls = 0;
        foreach (var queue in Queues.Values)
        {
            Free(queue);
        }

        Queues.Clear();
    }

    private const nint InstanceTag = 0x494E5354; // "INST"
    private const nint DeviceTag = 0x44455643;   // "DEVC"
    private const nint ChildTag = 0x4348494C;    // "CHIL"
    private const int TagWord = 3;

    /// <summary>A dispatchable handle: memory whose first word points at a dispatch table of its own.</summary>
    public static nint NewHandle() => NewHandle(ChildTag);

    private static nint NewHandle(nint tag)
    {
        var handle = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        handle[0] = (nint)(handle + 1);
        handle[TagWord] = tag;
        return (nint)handle;
    }

    /// <summary>A handle that shares another's dispatch table: a device's queue, an instance's physical device.</summary>
    public static nint NewHandleOf(nint parent)
    {
        var handle = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        handle[0] = DispatchKey.Of(parent);
        handle[TagWord] = ChildTag;
        return (nint)handle;
    }

    public static void Free(nint handle)
    {
        ((nint*)handle)[TagWord] = 0;
        NativeMemory.Free((void*)handle);
    }

    private static bool Is(nint handle, nint tag) => handle != 0 && ((nint*)handle)[TagWord] == tag;

    [UnmanagedCallersOnly]
    private static nint GetInstanceProcAddr(nint instance, byte* name)
    {
        var wanted = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name);
        if (instance == 0)
        {
            // What the loader's end of the chain answers without an instance, and nothing else.
            return wanted.SequenceEqual("vkCreateInstance"u8) ? (nint)(delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)&CreateInstance
                : wanted.SequenceEqual("vkCreateDevice"u8) ? (nint)(delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)&CreateDevice
                : wanted.SequenceEqual("vkGetInstanceProcAddr"u8) ? (nint)GetInstanceProcAddrPointer
                : 0;
        }

        if (!Is(instance, InstanceTag))
        {
            WrongHandleLookups++;
            return 0;
        }

        if (wanted.SequenceEqual("vkCreateInstance"u8))
        {
            return (nint)(delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)&CreateInstance;
        }

        if (wanted.SequenceEqual("vkDestroyInstance"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)&DestroyInstance;
        }

        if (wanted.SequenceEqual("vkCreateDevice"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)&CreateDevice;
        }

        if (wanted.SequenceEqual("vkGetInstanceProcAddr"u8))
        {
            return (nint)GetInstanceProcAddrPointer;
        }

        if (wanted.SequenceEqual("vkEnumerateDeviceExtensionProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, byte*, uint*, VkExtensionProperties*, VkResult>)&EnumerateDeviceExtensionProperties;
        }

        if (wanted.SequenceEqual("vkCreateWaylandSurfaceKHR"u8) || wanted.SequenceEqual("vkCreateXcbSurfaceKHR"u8) || wanted.SequenceEqual("vkCreateXlibSurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, void*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)&CreateSurface;
        }

        if (wanted.SequenceEqual("vkDestroySurfaceKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkInstance, VkSurfaceKHR, VkAllocationCallbacks*, void>)&DestroySurface;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceSurfaceFormatsKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, uint*, VkSurfaceFormatKHR*, VkResult>)&GetSurfaceFormats;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceSurfaceCapabilitiesKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, VkSurfaceCapabilitiesKHR*, VkResult>)&GetSurfaceCapabilities;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceSurfaceSupportKHR"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, uint, VkSurfaceKHR, VkBool32*, VkResult>)&GetSurfaceSupport;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceImageFormatProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkFormat, VkImageType, VkImageTiling, VkImageUsageFlags, VkImageCreateFlags, VkImageFormatProperties*, VkResult>)&GetImageFormatProperties;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceQueueFamilyProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, uint*, VkQueueFamilyProperties*, void>)&GetQueueFamilyProperties;
        }

        if (wanted.SequenceEqual("vkGetPhysicalDeviceMemoryProperties"u8))
        {
            return (nint)(delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceMemoryProperties*, void>)&GetMemoryProperties;
        }

        return Device(wanted);
    }

    [UnmanagedCallersOnly]
    private static nint GetDeviceProcAddr(nint device, byte* name)
    {
        if (!Is(device, DeviceTag))
        {
            WrongHandleLookups++;
            return 0;
        }

        return Device(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name));
    }

    private static nint Device(ReadOnlySpan<byte> wanted)
    {
        if (wanted.SequenceEqual("vkDestroyDevice"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)&DestroyDevice;
        }

        if (wanted.SequenceEqual("vkGetDeviceProcAddr"u8))
        {
            return (nint)GetDeviceProcAddrPointer;
        }

        if (wanted.SequenceEqual("vkNoSuchFunction"u8))
        {
            return 0;
        }

        if (wanted.IndexOf("Swapchain"u8) >= 0 || wanted.SequenceEqual("vkQueuePresentKHR"u8) || wanted.SequenceEqual("vkAcquireNextImageKHR"u8))
        {
            return !SwapchainEnabled ? 0
                : wanted.SequenceEqual("vkQueuePresentKHR"u8) ? PresentPointer
                : wanted.SequenceEqual("vkCreateSwapchainKHR"u8) ? (nint)(delegate* unmanaged<VkDevice, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, VkSwapchainKHR*, VkResult>)&CreateSwapchain
                : wanted.SequenceEqual("vkDestroySwapchainKHR"u8) ? (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)&DestroySwapchain
                : wanted.SequenceEqual("vkGetSwapchainImagesKHR"u8) ? (nint)(delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult>)&GetSwapchainImages
                : UnexpectedPointer;
        }

        if (wanted.SequenceEqual("vkGetDeviceQueue"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, uint, uint, VkQueue*, void>)&GetDeviceQueue;
        }

        if (DeviceBelow)
        {
            return FakeVulkan.Lookup(System.Text.Encoding.UTF8.GetString(wanted));
        }

        if (wanted.SequenceEqual("vkCreateImage"u8))
        {
            return (nint)(delegate* unmanaged<VkDevice, VkImageCreateInfo*, VkAllocationCallbacks*, VkImage*, VkResult>)&CreateImage;
        }

        return UnexpectedPointer;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateInstance(VkInstanceCreateInfo* info, VkAllocationCallbacks* allocator, VkInstance* instance)
    {
        var names = Names(info->ppEnabledExtensionNames, info->enabledExtensionCount);
        InstanceExtensionLists.Add(names);
        if (CreateResult != VkResult.Success)
        {
            return CreateResult;
        }

        // A layer below would have taken its own link off the chain by now, whether or not creation then succeeds.
        var link = FindLink((ChainHeader*)info, LayerInterface.LoaderInstanceCreateInfo);
        InstanceLinksSeen.Add(link == null ? -1 : (nint)((LayerInstanceCreateInfo*)link)->LayerInfo);
        if (MissingExtension is { } missing && names.Contains(missing))
        {
            if (link != null)
            {
                ((LayerInstanceCreateInfo*)link)->LayerInfo = (LayerInstanceLink*)MovedOn;
            }

            return VkResult.ErrorExtensionNotPresent;
        }

        *(nint*)instance = NewHandle(InstanceTag);
        InstancesCreated++;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyInstance(VkInstance instance, VkAllocationCallbacks* allocator)
    {
        Free(instance.Handle);
        InstancesDestroyed++;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateDevice(VkPhysicalDevice physicalDevice, VkDeviceCreateInfo* info, VkAllocationCallbacks* allocator, VkDevice* device)
    {
        var names = Names(info->ppEnabledExtensionNames, info->enabledExtensionCount);
        DeviceExtensionLists.Add(names);
        if (CreateResult != VkResult.Success)
        {
            return CreateResult;
        }

        var link = FindLink((ChainHeader*)info, LayerInterface.LoaderDeviceCreateInfo);
        DeviceLinksSeen.Add(link == null ? -1 : (nint)((LayerDeviceCreateInfo*)link)->LayerInfo);
        if (MissingExtension is { } missing && names.Contains(missing))
        {
            if (link != null)
            {
                ((LayerDeviceCreateInfo*)link)->LayerInfo = (LayerDeviceLink*)MovedOn;
            }

            return VkResult.ErrorExtensionNotPresent;
        }

        *(nint*)device = NewHandle(DeviceTag);
        DevicesCreated++;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyDevice(VkDevice device, VkAllocationCallbacks* allocator)
    {
        Free(device.Handle);
        DevicesDestroyed++;
    }

    [UnmanagedCallersOnly]
    private static VkResult QueuePresent(VkQueue queue, VkPresentInfoKHR* info)
    {
        Interlocked.Increment(ref _presents);
        LastPresentInfo = (nint)info;
        if (!DeviceBelow)
        {
            return PresentResult;
        }

        // As a device does it: the waits are part of the present once it is queued, which it is unless memory ran out.
        var result = PresentResults.Count > 0 ? PresentResults.Dequeue() : PresentResult;
        var count = (int)info->swapchainCount;
        PresentsSeen.Add(new PresentSeen(
            (ulong)queue.Handle,
            [.. new ReadOnlySpan<VkSwapchainKHR>(info->pSwapchains, count).ToArray().Select(s => s.Handle)],
            new ReadOnlySpan<uint>(info->pImageIndices, count).ToArray(),
            [.. new ReadOnlySpan<VkSemaphore>(info->pWaitSemaphores, (int)info->waitSemaphoreCount).ToArray().Select(s => s.Handle)],
            (nint)info->pResults,
            (nint)info->pNext,
            result));
        if (result is not (VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory))
        {
            FakeVulkan.Wait(info->pWaitSemaphores, info->waitSemaphoreCount, "a present");
        }

        for (var i = 0; info->pResults != null && i < count; i++)
        {
            info->pResults[i] = result;
        }

        return result;
    }

    [UnmanagedCallersOnly]
    private static VkResult EnumerateDeviceExtensionProperties(VkPhysicalDevice physicalDevice, byte* layerName, uint* count, VkExtensionProperties* properties)
    {
        if (DeviceExtensionsOffered is not { } offered)
        {
            *count = 42;
            return VkResult.Success;
        }

        if (properties == null)
        {
            *count = (uint)offered.Length;
            return VkResult.Success;
        }

        var written = Math.Min(*count, (uint)offered.Length);
        for (var i = 0; i < written; i++)
        {
            // char extensionName[256]; uint32_t specVersion.
            var entry = new Span<byte>(&properties[i], sizeof(VkExtensionProperties));
            entry.Clear();
            System.Text.Encoding.UTF8.GetBytes(offered[i], entry);
        }

        *count = written;
        return written < offered.Length ? VkResult.Incomplete : VkResult.Success;
    }

    /// <summary>The chain's link entry: the same structure for an instance and a device as far as its head and function go.</summary>
    private static ChainHeader* FindLink(ChainHeader* info, VkStructureType type)
    {
        for (var item = info == null ? null : info->PNext; item != null; item = item->PNext)
        {
            if (item->SType == type && ((LayerDeviceCreateInfo*)item)->Function == LayerFunction.LinkInfo)
            {
                return item;
            }
        }

        return null;
    }

    private static string[] Names(byte** names, uint count)
    {
        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = Marshal.PtrToStringUTF8((nint)names[i]) ?? "";
        }

        return result;
    }

    [UnmanagedCallersOnly]
    private static VkResult SetLoaderData(VkDevice device, void* handle)
    {
        LoaderDataCalls++;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateSurface(VkInstance instance, void* info, VkAllocationCallbacks* allocator, VkSurfaceKHR* surface)
    {
        *(ulong*)surface = 0x5000UL + (ulong)(++SurfacesCreated);
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroySurface(VkInstance instance, VkSurfaceKHR surface, VkAllocationCallbacks* allocator) => SurfacesDestroyed++;

    [UnmanagedCallersOnly]
    private static VkResult GetSurfaceFormats(VkPhysicalDevice physicalDevice, VkSurfaceKHR surface, uint* count, VkSurfaceFormatKHR* formats)
    {
        SurfaceQueries++;
        if (formats == null)
        {
            *count = (uint)SurfaceFormats.Length;
            return VkResult.Success;
        }

        var written = Math.Min(*count, (uint)SurfaceFormats.Length);
        SurfaceFormats.AsSpan(0, (int)written).CopyTo(new Span<VkSurfaceFormatKHR>(formats, (int)written));
        *count = written;
        return written < SurfaceFormats.Length ? VkResult.Incomplete : VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult GetSurfaceCapabilities(VkPhysicalDevice physicalDevice, VkSurfaceKHR surface, VkSurfaceCapabilitiesKHR* capabilities)
    {
        SurfaceQueries++;
        *capabilities = new VkSurfaceCapabilitiesKHR { minImageCount = 2, supportedUsageFlags = SurfaceUsage };
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult GetSurfaceSupport(VkPhysicalDevice physicalDevice, uint family, VkSurfaceKHR surface, VkBool32* supported)
    {
        *(uint*)supported = 1;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult GetImageFormatProperties(VkPhysicalDevice physicalDevice, VkFormat format, VkImageType type, VkImageTiling tiling, VkImageUsageFlags usage, VkImageCreateFlags flags, VkImageFormatProperties* properties)
    {
        *properties = new VkImageFormatProperties
        {
            maxExtent = type == VkImageType.Image3D ? new VkExtent3D(Max3D, Max3D, Max3D) : new VkExtent3D(16384, 16384, 1),
            maxMipLevels = 1,
            maxArrayLayers = 1,
        };
        return ImageFormatResult;
    }

    [UnmanagedCallersOnly]
    private static void GetQueueFamilyProperties(VkPhysicalDevice physicalDevice, uint* count, VkQueueFamilyProperties* properties)
    {
        var families = SecondFamilyFlags is null ? 1u : 2u;
        if (properties != null && *count >= 1)
        {
            properties[0] = new VkQueueFamilyProperties { queueFlags = QueueFlags, queueCount = 4 };
        }

        if (properties != null && *count >= 2 && SecondFamilyFlags is { } second)
        {
            properties[1] = new VkQueueFamilyProperties { queueFlags = second, queueCount = 4 };
        }

        *count = properties == null ? families : Math.Min(*count, families);
    }

    [UnmanagedCallersOnly]
    private static void GetMemoryProperties(VkPhysicalDevice physicalDevice, VkPhysicalDeviceMemoryProperties* properties)
    {
        new Span<byte>(properties, sizeof(VkPhysicalDeviceMemoryProperties)).Clear();
        if (DeviceBelow)
        {
            // One type that is everything, which is what the made-up device's buffers and images ask for.
            properties->memoryTypeCount = 1;
            properties->memoryTypes[0] = new VkMemoryType { propertyFlags = VkMemoryPropertyFlags.DeviceLocal | VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent };
        }
    }

    [UnmanagedCallersOnly]
    private static void GetDeviceQueue(VkDevice device, uint family, uint index, VkQueue* queue) =>
        *(nint*)queue = QueueOf(device.Handle, family, index);

    [UnmanagedCallersOnly]
    private static VkResult CreateSwapchain(VkDevice device, VkSwapchainCreateInfoKHR* info, VkAllocationCallbacks* allocator, VkSwapchainKHR* swapchain)
    {
        var result = SwapchainResults.Count > 0 ? SwapchainResults.Dequeue() : VkResult.Success;
        var handle = result == VkResult.Success ? 0x7000UL + (ulong)SwapchainsSeen.Count + 1 : 0;
        var chain = new List<ChainEntry>();
        for (var item = KeepSwapchainChains ? (ChainHeader*)info->pNext : null; item != null; item = item->PNext)
        {
            chain.Add(new ChainEntry((int)item->SType, (nint)item, new ReadOnlySpan<byte>(item, SwapchainChain.SizeOf(item->SType)).ToArray()));
        }

        SwapchainsSeen.Add(new SwapchainSeen(handle, info->imageFormat, info->imageColorSpace, (uint)info->flags, info->imageUsage, info->oldSwapchain.Handle, (nint)info, result, [.. chain]));
        *(ulong*)swapchain = handle;
        return result;
    }

    [UnmanagedCallersOnly]
    private static void DestroySwapchain(VkDevice device, VkSwapchainKHR swapchain, VkAllocationCallbacks* allocator) =>
        SwapchainsDestroyed.Add(swapchain.Handle);

    [UnmanagedCallersOnly]
    private static VkResult GetSwapchainImages(VkDevice device, VkSwapchainKHR swapchain, uint* count, VkImage* images)
    {
        const uint Images = 3;
        if (images == null)
        {
            *count = Images;
            return VkResult.Success;
        }

        var written = Math.Min(*count, Images);
        for (var i = 0u; i < written; i++)
        {
            *(ulong*)&images[i] = (swapchain.Handle << 8) + i + 1;
        }

        *count = written;
        return written < Images ? VkResult.Incomplete : VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateImage(VkDevice device, VkImageCreateInfo* info, VkAllocationCallbacks* allocator, VkImage* image)
    {
        ImagesCreated++;
        return CreateImageResult;
    }

    [UnmanagedCallersOnly]
    private static void Unexpected() => UnexpectedCalls++;
}

/// <summary>The loader's side of the conversation with the layer: what it passes at each step, as the real one does.</summary>
internal sealed unsafe class LoaderSession : IDisposable
{
    private readonly delegate* unmanaged<nint, byte*, nint> _getInstanceProcAddr;
    private readonly delegate* unmanaged<nint, byte*, nint> _getDeviceProcAddr;
    private readonly List<nint> _owned = [];
    private readonly List<nint> _strings = [];

    public LoaderSession()
    {
        var negotiate = (delegate* unmanaged<NegotiateLayerInterface*, VkResult>)&Exports.Negotiate;
        var version = new NegotiateLayerInterface { SType = NegotiateLayerStructType.InterfaceStruct, LoaderLayerInterfaceVersion = LayerInterface.CurrentInterfaceVersion };
        Assert.Equal(VkResult.Success, negotiate(&version));
        _getInstanceProcAddr = version.GetInstanceProcAddr;
        _getDeviceProcAddr = version.GetDeviceProcAddr;
    }

    public nint Instance { get; private set; }

    public nint PhysicalDevice { get; private set; }

    public nint Device { get; private set; }

    public nint Queue { get; private set; }

    public delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult> Present { get; private set; }

    public nint InstanceFunction(nint instance, string name)
    {
        fixed (byte* p = System.Text.Encoding.UTF8.GetBytes(name + "\0"))
        {
            return _getInstanceProcAddr(instance, p);
        }
    }

    public nint DeviceFunction(nint device, string name)
    {
        fixed (byte* p = System.Text.Encoding.UTF8.GetBytes(name + "\0"))
        {
            return _getDeviceProcAddr(device, p);
        }
    }

    public nint NullName() => _getInstanceProcAddr(0, null) | _getDeviceProcAddr(0, null);

    /// <summary>Creates an instance through the layer. <paramref name="withLink"/> false: the loader's chain information is left out.</summary>
    /// <param name="withLink">False: the loader's chain information is left out.</param>
    /// <param name="extensions">The instance extensions the application asks for.</param>
    public VkResult CreateInstance(bool withLink = true, params ReadOnlySpan<string> extensions)
    {
        var names = stackalloc byte*[extensions.Length];
        for (var i = 0; i < extensions.Length; i++)
        {
            names[i] = (byte*)Own(Marshal.StringToCoTaskMemUTF8(extensions[i]), coTaskMem: true);
        }

        var below = new LayerInstanceLink { NextGetInstanceProcAddr = FakeChain.GetInstanceProcAddrPointer };

        // The loader passes other structures of the same type with other functions; the layer has to skip them.
        var other = new LayerInstanceCreateInfo { SType = LayerInterface.LoaderInstanceCreateInfo, Function = LayerFunction.LoaderDataCallback };
        var chain = new LayerInstanceCreateInfo { SType = LayerInterface.LoaderInstanceCreateInfo, PNext = &other, Function = LayerFunction.LinkInfo, LayerInfo = &below };
        var info = new VkInstanceCreateInfo { pNext = withLink ? &chain : &other, enabledExtensionCount = (uint)extensions.Length, ppEnabledExtensionNames = names };
        var create = (delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)InstanceFunction(0, "vkCreateInstance");
        Assert.True(create != null);
        VkInstance instance = default;
        var result = create(&info, null, &instance);
        if (withLink)
        {
            // Null: this layer took its link. MovedOn: the made-up chain refused the creation after "taking" its own.
            Assert.True(chain.LayerInfo == null || (nint)chain.LayerInfo == FakeChain.MovedOn, "the layer did not move the chain on to the next link");
        }

        if (result == VkResult.Success)
        {
            Instance = instance.Handle;
            PhysicalDevice = Own(FakeChain.NewHandleOf(Instance));
        }
        else
        {
            Assert.Equal(0, instance.Handle);
        }

        return result;
    }

    /// <param name="lookUpWithoutInstance">
    /// Fetch <c>vkCreateDevice</c> with a null instance, as layers above this one do (vkBasalt, RTSS, the sample layer).
    /// </param>
    /// <param name="queues">How many queues the application asks of family 0 (none: no queue create info at all).</param>
    /// <param name="extensions">The device extensions the application asks for.</param>
    public VkResult CreateDevice(bool withLink = true, bool lookUpWithoutInstance = false, uint queues = 0, uint secondFamilyQueues = 0, params ReadOnlySpan<string> extensions)
    {
        var names = stackalloc byte*[extensions.Length];
        for (var i = 0; i < extensions.Length; i++)
        {
            names[i] = (byte*)Own(Marshal.StringToCoTaskMemUTF8(extensions[i]), coTaskMem: true);
        }

        var priorities = stackalloc float[(int)Math.Max(queues, secondFamilyQueues)];
        var queueInfos = stackalloc VkDeviceQueueCreateInfo[2];
        queueInfos[0] = new VkDeviceQueueCreateInfo { queueFamilyIndex = 0, queueCount = queues, pQueuePriorities = priorities };
        queueInfos[1] = new VkDeviceQueueCreateInfo { queueFamilyIndex = 1, queueCount = secondFamilyQueues, pQueuePriorities = priorities };

        // As the loader passes them: its callback for objects a layer fetches itself, then the link.
        var below = new LayerDeviceLink { NextGetInstanceProcAddr = FakeChain.GetInstanceProcAddrPointer, NextGetDeviceProcAddr = FakeChain.GetDeviceProcAddrPointer };
        var callback = new LayerDeviceCreateInfo { SType = LayerInterface.LoaderDeviceCreateInfo, Function = LayerFunction.LoaderDataCallback, LayerInfo = (LayerDeviceLink*)FakeChain.LoaderDataPointer };
        var chain = new LayerDeviceCreateInfo { SType = LayerInterface.LoaderDeviceCreateInfo, PNext = &callback, Function = LayerFunction.LinkInfo, LayerInfo = &below };
        var info = new VkDeviceCreateInfo
        {
            pNext = withLink ? &chain : null,
            queueCreateInfoCount = queues == 0 ? 0u : secondFamilyQueues == 0 ? 1u : 2u,
            pQueueCreateInfos = queues > 0 ? queueInfos : null,
            enabledExtensionCount = (uint)extensions.Length,
            ppEnabledExtensionNames = names,
        };
        var create = (delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)InstanceFunction(lookUpWithoutInstance ? 0 : Instance, "vkCreateDevice");
        Assert.True(create != null);
        VkDevice device = default;
        var result = create(new VkPhysicalDevice(PhysicalDevice), &info, null, &device);
        if (withLink)
        {
            Assert.True(chain.LayerInfo == null || (nint)chain.LayerInfo == FakeChain.MovedOn, "the layer did not move the device chain on to the next link");
        }

        if (result == VkResult.Success)
        {
            Device = device.Handle;
            Queue = queues > 0 ? FakeChain.QueueOf(Device, 0, 0) : Own(FakeChain.NewHandleOf(Device)); // what the loader does in vkGetDeviceQueue
            Present = (delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult>)DeviceFunction(Device, "vkQueuePresentKHR");
        }
        else
        {
            Assert.Equal(0, device.Handle);
        }

        return result;
    }

    /// <summary>A Wayland surface through the layer, with made-up pointers for the display and the surface.</summary>
    public ulong CreateWaylandSurface(nint display, nint window)
    {
        var create = (delegate* unmanaged<VkInstance, void*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)InstanceFunction(Instance, "vkCreateWaylandSurfaceKHR");
        Assert.True(create != null);
        var info = stackalloc nint[5];
        info[3] = display;
        info[4] = window;
        VkSurfaceKHR surface = default;
        Assert.Equal(VkResult.Success, create(new VkInstance(Instance), info, null, &surface));
        return surface.Handle;
    }

    /// <summary>An xcb surface: the window is 32 bits, with whatever follows it in memory beside it.</summary>
    public ulong CreateXcbSurface(nint connection, uint window)
    {
        var create = (delegate* unmanaged<VkInstance, void*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)InstanceFunction(Instance, "vkCreateXcbSurfaceKHR");
        Assert.True(create != null);
        var info = stackalloc nint[5];
        info[3] = connection;
        info[4] = unchecked((nint)0x7777777700000000L) | (nint)window;
        VkSurfaceKHR surface = default;
        Assert.Equal(VkResult.Success, create(new VkInstance(Instance), info, null, &surface));
        return surface.Handle;
    }

    public void DestroySurface(ulong surface)
    {
        var destroy = (delegate* unmanaged<VkInstance, VkSurfaceKHR, VkAllocationCallbacks*, void>)InstanceFunction(Instance, "vkDestroySurfaceKHR");
        Assert.True(destroy != null);
        destroy(new VkInstance(Instance), new VkSurfaceKHR(surface), null);
    }

    /// <summary>A swapchain through the layer, as a game asks for one. Returns what the game is told.</summary>
    public VkResult CreateSwapchain(VkSwapchainCreateInfoKHR* info, out ulong swapchain)
    {
        var create = (delegate* unmanaged<VkDevice, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, VkSwapchainKHR*, VkResult>)DeviceFunction(Device, "vkCreateSwapchainKHR");
        Assert.True(create != null);
        VkSwapchainKHR created = default;
        var result = create(new VkDevice(Device), info, null, &created);
        swapchain = created.Handle;
        return result;
    }

    public void DestroyDevice()
    {
        var destroy = (delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)DeviceFunction(Device, "vkDestroyDevice");
        Assert.True(destroy != null);
        destroy(new VkDevice(Device), null);
        Device = 0;
    }

    public void DestroyInstance()
    {
        var destroy = (delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)InstanceFunction(Instance, "vkDestroyInstance");
        Assert.True(destroy != null);
        destroy(new VkInstance(Instance), null);
        Instance = 0;
    }

    public void Dispose()
    {
        if (Device != 0)
        {
            DestroyDevice();
        }

        if (Instance != 0)
        {
            DestroyInstance();
        }

        foreach (var handle in _owned)
        {
            FakeChain.Free(handle);
        }

        _owned.Clear();
        foreach (var text in _strings)
        {
            Marshal.FreeCoTaskMem(text);
        }

        _strings.Clear();
        Assert.Equal(0, FakeChain.WrongHandleLookups);
    }

    private nint Own(nint handle, bool coTaskMem = false)
    {
        (coTaskMem ? _strings : _owned).Add(handle);
        return handle;
    }
}
