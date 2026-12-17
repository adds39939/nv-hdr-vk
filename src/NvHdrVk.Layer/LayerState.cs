using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Pipeline;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Dispatch;
using NvVkCommon.Input;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>The window system a surface belongs to.</summary>
internal enum SurfaceKind
{
    Unknown = 0,
    Wayland,
    Xcb,
    Xlib,
}

/// <summary>
/// What the layer knows of a surface from its creation: which window system, and the game's connection to it and
/// window on it, which input is listened for on, and the window system named in the log.
/// </summary>
internal sealed class SurfaceState(SurfaceKind kind, nint display, nint window)
{
    public SurfaceKind Kind { get; } = kind;

    /// <summary>The game's <c>wl_display*</c>, <c>xcb_connection_t*</c> or <c>Display*</c>.</summary>
    public nint Display { get; } = display;

    /// <summary>The <c>wl_surface*</c>, or the X11 window's id.</summary>
    public nint Window { get; } = window;

    /// <summary>
    /// The keyboard of the game's window, for the hotkeys, once a swapchain on this surface has been converted and
    /// when there is one to be had. <see cref="LayerControl"/> makes it and disposes of it.
    /// </summary>
    public GameKeyboard? Keyboard { get; set; }

    /// <summary>What the menu's pointer has shown of this surface's size in its own units. The menu's, under its gate.</summary>
    public SurfaceUnits Units;

    /// <summary>A keyboard has been asked for once: a surface that has none is not asked again at every swapchain.</summary>
    public bool KeyboardTried { get; set; }
}

/// <summary>What the layer keeps for one <c>VkInstance</c>: the chain below it and what its creation settled.</summary>
internal sealed class InstanceState(VkInstance instance, ProcAddr next)
{
    /// <summary>Which instance of this process it is, from 1.</summary>
    public int Number { get; } = LayerState.CountInstance();

    /// <summary>The first few are logged; a program that makes thousands does not get a line for each.</summary>
    public bool IsLogged => Number <= LayerLog.LifecyclesLogged;

    public VkInstance Instance { get; } = instance;

    /// <summary>The next layer's <c>vkGetInstanceProcAddr</c>, for every function this layer does not take.</summary>
    public ProcAddr Next { get; } = next;

    public InstanceDispatch Dispatch { get; } = new(instance, next);

    /// <summary>
    /// <c>VK_EXT_swapchain_colorspace</c> is on, whoever asked for it. Without it no HDR colour space can be named, so
    /// nothing on this instance is converted.
    /// </summary>
    public bool HasColorSpaceExtension { get; init; }

    /// <summary>The surfaces created on this instance, by handle.</summary>
    public HandleTable<SurfaceState> Surfaces { get; } = new();
}

/// <summary>One entry of the game's <c>VkDeviceCreateInfo.pQueueCreateInfos</c>.</summary>
internal readonly record struct QueueRequest(uint Family, uint Count, uint Flags);

/// <summary>
/// What converting needs of a device and is made only when the first swapchain is to be converted: launchers and
/// translation layers create devices only to look at them, and those cost nothing more than before.
/// </summary>
internal sealed unsafe class DeviceResources(VulkanDevice device, HdrPipeline pipeline, DeviceTables tables, nint[] queues, uint[] queueFamilies, VkQueueFlags[] familyFlags)
{
    /// <summary>The families of the game's queues that can draw: the ones a frame drawn over can be submitted on.</summary>
    public uint[] DrawFamilies { get; } = [.. queueFamilies.Distinct().Where(f => f < (uint)familyFlags.Length && (familyFlags[f] & VkQueueFlags.Graphics) != 0)];

    /// <summary>TrueHDR's tables for this device.</summary>
    public DeviceTables Tables { get; } = tables;

    public VulkanDevice Device { get; } = device;

    public HdrPipeline Pipeline { get; } = pipeline;

    /// <summary>What each queue family of the physical device can do, by family index.</summary>
    public VkQueueFlags[] FamilyFlags { get; } = familyFlags;

    /// <summary>The family of one of the device's queues. False for a queue the device's creation did not announce.</summary>
    public bool TryFamilyOf(VkQueue queue, out uint family)
    {
        for (var i = 0; i < queues.Length; i++)
        {
            if (queues[i] == queue.Handle)
            {
                family = queueFamilies[i];
                return true;
            }
        }

        family = 0;
        return false;
    }
}

/// <summary>What the layer keeps for one <c>VkDevice</c>.</summary>
internal sealed unsafe class DeviceState(VkDevice device, ProcAddr next)
{
    public int Number { get; } = LayerState.CountDevice();

    public bool IsLogged => Number <= LayerLog.LifecyclesLogged;

    public VkDevice Device { get; } = device;

    /// <summary>The next layer's <c>vkGetDeviceProcAddr</c>.</summary>
    public ProcAddr Next { get; } = next;

    public DeviceDispatch Dispatch { get; } = new(device, next);

    /// <summary>Presents passed on untouched.</summary>
    public PresentStats Stats { get; } = new();

    /// <summary>Presents with a conversion in front of them: the layer's time there includes a queue submission.</summary>
    public PresentStats ConvertedStats { get; } = new(bucketNs: 250);

    /// <summary>
    /// The presents that had the menu drawn into them, converted or not: what the layer's code took in those, the
    /// menu's frame and its drawing included. They are counted in the other two, but not timed there.
    /// </summary>
    public PresentStats MenuStats { get; } = new(bucketNs: 250);

    /// <summary>Generation 0 collections in the layer's runtime when the device was created.</summary>
    public int CollectionsAtStart { get; } = GC.CollectionCount(0);

    /// <summary>The instance the device was created on. Null only when its creation was not seen.</summary>
    public InstanceState? Instance { get; init; }

    public VkPhysicalDevice PhysicalDevice { get; init; }

    /// <summary>
    /// The loader's <c>pfnSetDeviceLoaderData</c>, from the device's create info. Every dispatchable object the layer
    /// itself gets from the chain below (a queue, a command buffer) goes through it, or nothing below recognises the
    /// object. Null when the loader passed none.
    /// </summary>
    public nint SetLoaderData { get; init; }

    /// <summary>The queues the game asked for.</summary>
    public QueueRequest[] QueueRequests { get; init; } = [];

    /// <summary><c>VK_EXT_hdr_metadata</c> is on, whoever asked for it.</summary>
    public bool HasHdrMetadata { get; init; }

    /// <summary><c>VK_KHR_image_format_list</c> is on, whoever asked for it.</summary>
    public bool HasImageFormatList { get; init; }

    /// <summary>The swapchains this layer converts, by handle. One it left alone is not here.</summary>
    public HandleTable<SwapchainState> Swapchains { get; } = new();

    /// <summary>
    /// The swapchains the layer left as the game asked, by handle, so that the menu can be drawn on one and say why
    /// it is not converted. Those of a layer told to pass everything through are not here: nothing is known of them.
    /// </summary>
    public HandleTable<PlainSwapchain> Plain { get; } = new();

    /// <summary>Guards <see cref="Resources"/> being made, and the counters below.</summary>
    public Lock SetupLock { get; } = new();

    public DeviceResources? Resources { get; set; }

    private int _swapchainNumbers;

    /// <summary>Swapchains the game has asked this device for, converted or not.</summary>
    public int SwapchainsCreated => Volatile.Read(ref _swapchainNumbers);

    /// <summary>The number of the swapchain being created: each creation takes one, whatever thread it is on.</summary>
    public int NextSwapchainNumber() => Interlocked.Increment(ref _swapchainNumbers);

    /// <summary>
    /// The "converted" semaphores of swapchains already destroyed, with when each was retired. The last present of a
    /// swapchain waits on one of them, and nothing tells the layer when the driver has finished that wait, so they
    /// outlive their swapchain by a moment (see <c>SwapchainHooks.Release</c>). Guarded by <see cref="SetupLock"/>.
    /// </summary>
    public Queue<(VkSemaphore Semaphore, long RetiredNs)> RetiredSemaphores { get; } = new();

    public int SwapchainsConverted { get; set; }

    /// <summary>The decision about the last swapchain, so that a storm of identical ones is logged once.</summary>
    public ConversionRefusal? LastDecision { get; set; }

    /// <summary>What the log said in brackets about the last swapchain: the Vulkan error of a setup that failed, the structure that was not known.</summary>
    public string? LastDetail { get; set; }

    /// <summary>Swapchains whose creation was not logged because it repeated the one before.</summary>
    public int SwapchainsNotLogged { get; set; }

    /// <summary>Layer objects not destroyed because the GPU had not finished with them when their swapchain went.</summary>
    public int SwapchainsLeaked { get; set; }

    /// <summary>The fence waits of swapchains already destroyed (<see cref="SwapchainBinding.FenceWaits"/>).</summary>
    public long FenceWaits { get; set; }
}

/// <summary>A swapchain the layer converts: the real HDR10 one below, and the SDR images the game draws to instead.</summary>
internal sealed class SwapchainState(VkSwapchainKHR swapchain, int number, DeviceImage[] proxies, SwapchainBinding binding) : MenuHost
{
    private readonly VkImage[] _images = Array.ConvertAll(proxies, static p => p.Image);

    /// <summary>The real swapchain. The game holds this handle too: only its images are not the real ones.</summary>
    public VkSwapchainKHR Swapchain { get; } = swapchain;

    public override int Number { get; } = number;

    public override int Width => Binding.Info.Width;

    public override int Height => Binding.Info.Height;

    public override bool OverlaysFinished() => Binding.OverlaysFinished();

    /// <summary>The menu is drawn into the real images, after the conversion, in HDR10 as they are.</summary>
    public override NvHdrVk.Overlay.MenuTarget CreateMenuTarget(DeviceState state) =>
        new(Binding.Info.Width, Binding.Info.Height, Binding.Info.TargetFormat, Binding.Targets, Binding.Info.TargetLayout, NvHdrVk.Overlay.MenuEncoding.Hdr10);

    /// <summary>The images the game was given, in the order of the real ones.</summary>
    public ReadOnlySpan<VkImage> Images => _images;

    public DeviceImage[] Proxies { get; } = proxies;

    public SwapchainBinding Binding { get; } = binding;

    /// <summary>The version of the settings snapshot last applied.</summary>
    public long SettingsVersion { get; set; }

    /// <summary>The peak of the settings the table in the binding was built for: what its pictures go up to. 0 with no table.</summary>
    public int TablePeakNits { get; set; }

    /// <summary>The metadata last handed to the swapchain.</summary>
    public Hdr10Metadata Metadata { get; set; }

    /// <summary>That metadata was the calibration page's peak pattern's, not the settings'.</summary>
    public bool StatesPattern { get; set; }

    /// <summary>
    /// Not null when a frame of this swapchain was captured by the present under way and is still to be written
    /// out: what its files' names begin with.
    /// </summary>
    public string? DumpPending { get; set; }

    /// <summary>The frame that is <see cref="DumpPending"/> was asked for while the game ran, not named before it started.</summary>
    public bool DumpAsked { get; set; }

    /// <summary>A present of this swapchain that could not be converted has been logged; the next ones are not.</summary>
    public bool FailureLogged { get; set; }

    /// <summary>Presents of this swapchain so far.</summary>
    public long Presents { get; set; }
}

/// <summary>Everything live in this process that the layer knows about.</summary>
internal static class LayerState
{
    public static readonly HandleTable<InstanceState> Instances = new();

    public static readonly HandleTable<DeviceState> Devices = new();

    private static int _instancesCreated;
    private static int _devicesCreated;
    private static int _fallbackLookups;
    private static int _dumps;

    public static int CountInstance() => Interlocked.Increment(ref _instancesCreated);

    public static int CountDevice() => Interlocked.Increment(ref _devicesCreated);

    /// <summary>True the first time only: a present whose queue's key matched no device and went to the only device there is.</summary>
    public static bool FirstFallbackLookup() => Interlocked.Increment(ref _fallbackLookups) == 1;

    /// <summary>True while the process may still write a frame dump.</summary>
    public static bool TakeDump() => Interlocked.Increment(ref _dumps) <= LayerRuntime.MaxDumps;
}
