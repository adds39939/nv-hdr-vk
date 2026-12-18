using System.Diagnostics;
using System.Runtime.InteropServices;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.TestHost;

/// <summary>
/// The stand-in game: a window, an SDR swapchain (BGRA8 sRGB when the surface offers it) and one frame after another,
/// drawn with transfer commands only so that it needs no shaders. It does what a simple game does and nothing a layer
/// would have to know about: the same binary runs with and without the layer.
/// </summary>
internal sealed unsafe class Game : IDisposable
{
    private const int PatternWidth = 1280;
    private const int PatternHeight = 720;
    private const int LoadWidth = 3840;
    private const int LoadHeight = 2160;

    private readonly Options _options;
    private readonly VulkanContext _context;
    private readonly List<Target> _targets = [];
    private VkSemaphore[] _rendered = [];
    private VkSurfaceFormatKHR _format;
    /// <summary>What <c>pResults</c> holds before a present: no result Vulkan has.</summary>
    private const VkResult NotWritten = (VkResult)0x7FFF_FFFF;

    private VkFence _frameDone;
    private VkCommandPool _pool;
    private VkCommandBuffer _commands;
    private VkImage _pattern;
    private VkDeviceMemory _patternMemory;
    private VkImage _load;
    private VkDeviceMemory _loadMemory;
    private bool _small;
    private long _lastRecreateFrame = -1;

    private Game(Options options, VulkanContext context, nint window, VkSurfaceKHR surface)
    {
        _options = options;
        _context = context;
        _targets.Add(new Target(window) { Surface = surface });
    }

    /// <summary>A window and what presents to it. The first is the game's own; <c>--twin</c> adds a second.</summary>
    private sealed class Target(nint window)
    {
        public nint Window { get; } = window;

        public VkSurfaceKHR Surface { get; set; }

        public VkSwapchainKHR Swapchain { get; set; }

        public VkExtent2D Extent { get; set; }

        public VkImage[] Images { get; set; } = [];

        /// <summary>Signalled when an image of this target has been acquired.</summary>
        public VkSemaphore Acquired { get; set; }

        /// <summary>The image acquired for the frame being drawn.</summary>
        public uint Index { get; set; }
    }

    private Target Main => _targets[0];

    public int Swapchains { get; private set; }

    /// <summary>How many formats the surface said it offers: what a game sees when it asks.</summary>
    public int SurfaceFormats { get; private set; }

    /// <summary>Collections this program forced in its own runtime (<c>--collect-every</c>).</summary>
    public int HostCollections { get; private set; }

    private DeviceDispatch Device => _context.Device;

    public long Frames { get; private set; }

    /// <summary>The run ended because the window was closed or given Escape, not because it had presented what was asked for.</summary>
    public bool StoppedByWindow { get; private set; }

    public string VideoDriver { get; private init; } = "";

    public static Game Create(Options options, VulkanLibrary library)
    {
        if (options.VideoDriver is { } driver)
        {
            SdlNative.SetHint("SDL_VIDEO_DRIVER", driver);
        }

        if (!SdlNative.Init(SdlNative.InitVideo))
        {
            throw new CannotRunHereException($"SDL video: {SdlNative.LastError()}");
        }

        var window = SdlNative.CreateWindow("nvhdr-testhost", options.Width, options.Height, SdlNative.WindowVulkan | SdlNative.WindowResizable | SdlNative.WindowHighPixelDensity);
        if (window == 0)
        {
            var error = SdlNative.LastError();
            SdlNative.QuitSubSystem(SdlNative.InitVideo);
            throw new CannotRunHereException($"SDL window: {error}");
        }

        VulkanContext? context = null;
        try
        {
            uint count;
            var names = SdlNative.VulkanGetInstanceExtensions(&count);
            if (names == null)
            {
                throw new CannotRunHereException($"SDL Vulkan: {SdlNative.LastError()}");
            }

            context = VulkanContext.Create(library, options.Validate, new ReadOnlySpan<nint>(names, (int)count), options.ColorSpace);
            VkSurfaceKHR surface;
            if (!SdlNative.VulkanCreateSurface(window, context.Instance.Instance.Handle, 0, (ulong*)&surface))
            {
                throw new CannotRunHereException($"SDL Vulkan surface: {SdlNative.LastError()}");
            }

            // From here the game owns the window, the surface and the context, and disposes of them.
            var game = new Game(options, context, window, surface)
            {
                VideoDriver = Marshal.PtrToStringUTF8((nint)SdlNative.GetCurrentVideoDriver()) ?? "?",
            };
            context = null;
            try
            {
                game._context.CreateDevice(surface, options.Mutable);
                if (options.Twin)
                {
                    game.AddTwin();
                }

                game.CreateResources();
                return game;
            }
            catch
            {
                game.Dispose();
                throw;
            }
        }
        catch
        {
            if (context is not null)
            {
                context.Dispose();
                SdlNative.DestroyWindow(window);
                SdlNative.QuitSubSystem(SdlNative.InitVideo);
            }

            throw;
        }
    }

    public string Describe() =>
        $"{_context.DeviceName}, {VideoDriver}, {_format.format} {_format.colorSpace}, {Main.Extent.width}x{Main.Extent.height}, {Main.Images.Length} images{(_options.Mutable ? ", mutable format" : "")}{(_targets.Count > 1 ? $", {_targets.Count} windows" : "")}";

    /// <summary>A second window on the same device, to be presented in the same call as the first.</summary>
    private void AddTwin()
    {
        var window = SdlNative.CreateWindow("nvhdr-testhost (twin)", _options.Width, _options.Height, SdlNative.WindowVulkan | SdlNative.WindowResizable | SdlNative.WindowHighPixelDensity);
        if (window == 0)
        {
            throw new CannotRunHereException($"SDL window: {SdlNative.LastError()}");
        }

        var target = new Target(window);
        _targets.Add(target);
        VkSurfaceKHR surface;
        if (!SdlNative.VulkanCreateSurface(window, _context.Instance.Instance.Handle, 0, (ulong*)&surface))
        {
            throw new CannotRunHereException($"SDL Vulkan surface: {SdlNative.LastError()}");
        }

        target.Surface = surface;
        uint presents = 0;
        VulkanContext.Check(_context.Instance.GetPhysicalDeviceSurfaceSupportKHR(_context.PhysicalDevice, _context.QueueFamily, surface, (VkBool32*)&presents), "vkGetPhysicalDeviceSurfaceSupportKHR");
        if (presents == 0)
        {
            throw new CannotRunHereException("the queue cannot present to the second window");
        }
    }

    /// <summary>Presents frames until the count or the time asked for is reached, or the window is closed.</summary>
    public void Run()
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_options.Seconds > 0 ? Stopwatch.GetElapsedTime(started).TotalSeconds >= _options.Seconds : Frames >= _options.Frames)
            {
                break;
            }

            if (!PumpEvents())
            {
                StoppedByWindow = true;
                break;
            }

            if (_options.ResizeEvery > 0 && Frames > 0 && Frames % _options.ResizeEvery == 0)
            {
                _small = !_small;
                foreach (var target in _targets)
                {
                    SdlNative.SetWindowSize(target.Window, _small ? _options.Width * 3 / 4 : _options.Width, _small ? _options.Height * 3 / 4 : _options.Height);
                    SdlNative.SyncWindow(target.Window);
                }
            }

            var hidden = false;
            var recreate = _options.RecreateEvery > 0 && Frames > 0 && Frames % _options.RecreateEvery == 0 && _lastRecreateFrame != Frames;
            foreach (var target in _targets)
            {
                var size = WindowSize(target);
                hidden |= size.width == 0 || size.height == 0;
                recreate |= target.Swapchain.Handle == 0 || size.width != target.Extent.width || size.height != target.Extent.height;
            }

            if (hidden)
            {
                Thread.Sleep(20);
                continue;
            }

            if (recreate)
            {
                CreateSwapchains();
                _lastRecreateFrame = Frames;
            }

            if (!DrawFrame())
            {
                // Out of date: make new swapchains for the same frame number.
                CreateSwapchains();
                _lastRecreateFrame = Frames;
            }
            else if (_options.CollectEvery > 0 && Frames % _options.CollectEvery == 0)
            {
                // This program's runtime stops its threads and collects, with the layer's runtime in the same process.
                GC.KeepAlive(new byte[4096]);
                GC.Collect();
                HostCollections++;
            }
        }

        VulkanContext.Check(Device.DeviceWaitIdle(Device.Device), "vkDeviceWaitIdle");
    }

    public void Dispose()
    {
        if (_context.HasDevice)
        {
            Device.DeviceWaitIdle(Device.Device);
            foreach (var semaphore in _rendered)
            {
                Device.DestroySemaphore(Device.Device, semaphore, null);
            }

            foreach (var target in _targets)
            {
                Destroy(target.Acquired, Device.DestroySemaphore);
            }

            Destroy(_frameDone, Device.DestroyFence);
            Destroy(_pattern, Device.DestroyImage);
            Destroy(_patternMemory, Device.FreeMemory);
            Destroy(_load, Device.DestroyImage);
            Destroy(_loadMemory, Device.FreeMemory);
            Destroy(_pool, Device.DestroyCommandPool);
            foreach (var target in _targets)
            {
                Destroy(target.Swapchain, Device.DestroySwapchainKHR);
            }
        }

        foreach (var target in _targets)
        {
            if (target.Surface.Handle != 0)
            {
                _context.Instance.DestroySurfaceKHR(_context.Instance.Instance, target.Surface, null);
                target.Surface = default;
            }
        }

        _context.Dispose();
        foreach (var target in _targets)
        {
            SdlNative.DestroyWindow(target.Window);
        }

        SdlNative.QuitSubSystem(SdlNative.InitVideo);
    }

    private void Destroy<T>(T handle, delegate* unmanaged<VkDevice, T, VkAllocationCallbacks*, void> destroy)
        where T : unmanaged
    {
        if (*(ulong*)&handle != 0)
        {
            destroy(Device.Device, handle, null);
        }
    }

    private static bool PumpEvents()
    {
        SdlNative.Event e;
        while (SdlNative.PollEvent(&e))
        {
            if (e.Type is SdlNative.EventQuit or SdlNative.EventWindowCloseRequested
                || (e.Type == SdlNative.EventKeyDown && e.Key == SdlNative.KeycodeEscape))
            {
                return false;
            }
        }

        return true;
    }

    private static VkExtent2D WindowSize(Target target)
    {
        int width, height;
        return SdlNative.GetWindowSizeInPixels(target.Window, &width, &height) ? new VkExtent2D(Math.Max(0, width), Math.Max(0, height)) : default;
    }

    private void CreateResources()
    {
        var device = Device.Device;
        var fenceInfo = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
        VkFence fence;
        VulkanContext.Check(Device.CreateFence(device, &fenceInfo, null, &fence), "vkCreateFence");
        _frameDone = fence;

        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = _context.QueueFamily };
        VkCommandPool pool;
        VulkanContext.Check(Device.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;

        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        VulkanContext.Check(Device.AllocateCommandBuffers(device, &allocate, &commands), "vkAllocateCommandBuffers");
        _commands = commands;

        // The swapchains first: the pattern is made in their format, so that copying it in changes no values.
        CreateSwapchains();
        UploadPattern();
    }

    /// <summary>New swapchains for every window, each replacing the one before it.</summary>
    private void CreateSwapchains()
    {
        // --no-idle: what many games do. They wait for their own last frame to be drawn and no longer: whatever is
        // below them (a layer's own work on that frame, the present itself) may still be going when the old swapchain
        // is replaced and destroyed.
        var idle = !_options.NoIdle || _rendered.Length == 0;
        if (idle)
        {
            VulkanContext.Check(Device.DeviceWaitIdle(Device.Device), "vkDeviceWaitIdle");
        }
        else
        {
            var fence = _frameDone;
            VulkanContext.Check(Device.WaitForFences(Device.Device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        }

        foreach (var target in _targets)
        {
            CreateSwapchain(target);
        }

        if (!idle && _rendered.Length == Main.Images.Length)
        {
            // The semaphores go on being used: the last present may not have finished its wait on one of them.
            return;
        }

        if (!idle)
        {
            VulkanContext.Check(Device.DeviceWaitIdle(Device.Device), "vkDeviceWaitIdle");
        }

        // One "the frame is drawn" semaphore for each image of the first window: a frame draws to every window in one
        // submission and presents them in one call.
        foreach (var semaphore in _rendered)
        {
            Device.DestroySemaphore(Device.Device, semaphore, null);
        }

        _rendered = new VkSemaphore[Main.Images.Length];
        var semaphoreInfo = new VkSemaphoreCreateInfo();
        for (var i = 0; i < _rendered.Length; i++)
        {
            VkSemaphore rendered;
            VulkanContext.Check(Device.CreateSemaphore(Device.Device, &semaphoreInfo, null, &rendered), "vkCreateSemaphore");
            _rendered[i] = rendered;
        }
    }

    private void CreateSwapchain(Target target)
    {
        var instance = _context.Instance;
        var physical = _context.PhysicalDevice;
        var surface = target.Surface;

        VkSurfaceCapabilitiesKHR capabilities;
        VulkanContext.Check(instance.GetPhysicalDeviceSurfaceCapabilitiesKHR(physical, surface, &capabilities), "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        if ((capabilities.supportedUsageFlags & VkImageUsageFlags.TransferDst) == 0)
        {
            throw new CannotRunHereException("the surface's images cannot be copied to");
        }

        if (_format.format == VkFormat.Undefined)
        {
            uint formatCount = 0;
            VulkanContext.Check(instance.GetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &formatCount, null), "vkGetPhysicalDeviceSurfaceFormatsKHR");
            var formats = new VkSurfaceFormatKHR[formatCount];
            fixed (VkSurfaceFormatKHR* p = formats)
            {
                VulkanContext.Check(instance.GetPhysicalDeviceSurfaceFormatsKHR(physical, surface, &formatCount, p), "vkGetPhysicalDeviceSurfaceFormatsKHR");
            }

            if (formatCount == 0)
            {
                throw new CannotRunHereException("the surface offers no formats");
            }

            SurfaceFormats = (int)formatCount;
            _format = _options.Format switch
            {
                // What most games ask for, in order.
                SwapchainFormat.Auto => Pick(formats, VkFormat.B8G8R8A8Srgb) ?? Pick(formats, VkFormat.B8G8R8A8Unorm) ?? Pick(formats, VkFormat.R8G8B8A8Srgb) ?? formats[0],
                SwapchainFormat.Bgra8Srgb => Need(Pick(formats, VkFormat.B8G8R8A8Srgb)),
                SwapchainFormat.Bgra8Unorm => Need(Pick(formats, VkFormat.B8G8R8A8Unorm)),
                SwapchainFormat.Rgba8Srgb => Need(Pick(formats, VkFormat.R8G8B8A8Srgb)),
                SwapchainFormat.Rgba8Unorm => Need(Pick(formats, VkFormat.R8G8B8A8Unorm)),
                SwapchainFormat.Rgb10 => Need(Pick(formats, VkFormat.A2B10G10R10UnormPack32)),
                SwapchainFormat.Bgr10 => Need(Pick(formats, VkFormat.A2R10G10B10UnormPack32)),
                SwapchainFormat.ScRgb => Need(Pick(formats, VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.ExtendedSrgbLinearEXT)),
                _ => Need(Pick(formats, VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT)),
            };
        }

        var presentMode = VkPresentModeKHR.Fifo;
        if (_options.PresentMode != VkPresentModeKHR.Fifo)
        {
            uint modeCount = 0;
            VulkanContext.Check(instance.GetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &modeCount, null), "vkGetPhysicalDeviceSurfacePresentModesKHR");
            var modes = stackalloc VkPresentModeKHR[(int)modeCount];
            VulkanContext.Check(instance.GetPhysicalDeviceSurfacePresentModesKHR(physical, surface, &modeCount, modes), "vkGetPhysicalDeviceSurfacePresentModesKHR");
            for (var i = 0; i < modeCount; i++)
            {
                if (modes[i] == _options.PresentMode)
                {
                    presentMode = _options.PresentMode;
                }
            }
        }

        // 0xFFFFFFFF: the surface takes its size from the swapchain (Wayland).
        var windowSize = WindowSize(target);
        var extent = capabilities.currentExtent.width != uint.MaxValue
            ? capabilities.currentExtent
            : new VkExtent2D(
                Math.Clamp(windowSize.width, capabilities.minImageExtent.width, capabilities.maxImageExtent.width),
                Math.Clamp(windowSize.height, capabilities.minImageExtent.height, capabilities.maxImageExtent.height));

        var imageCount = Math.Max(capabilities.minImageCount + 1, 3);
        if (capabilities.maxImageCount != 0)
        {
            imageCount = Math.Min(imageCount, capabilities.maxImageCount);
        }

        // --mutable: what DXVK asks for, so that it can view an image as sRGB or as UNORM.
        var sibling = Sibling(_format.format);
        var viewFormats = stackalloc VkFormat[2] { _format.format, sibling };
        var formatList = new VkImageFormatListCreateInfo { viewFormatCount = 2, pViewFormats = viewFormats };
        var mutable = _options.Mutable && sibling != VkFormat.Undefined;

        var old = target.Swapchain;
        var info = new VkSwapchainCreateInfoKHR
        {
            pNext = mutable ? &formatList : null,
            flags = mutable ? (VkSwapchainCreateFlagsKHR)MutableFormatFlag : 0,
            surface = surface,
            minImageCount = imageCount,
            imageFormat = _format.format,
            imageColorSpace = _format.colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferDst,
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = capabilities.currentTransform,
            compositeAlpha = (capabilities.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) != 0 ? VkCompositeAlphaFlagsKHR.Opaque : VkCompositeAlphaFlagsKHR.Inherit,
            presentMode = presentMode,
            clipped = true,
            oldSwapchain = old,
        };
        VkSwapchainKHR swapchain;
        VulkanContext.Check(Device.CreateSwapchainKHR(Device.Device, &info, null, &swapchain), "vkCreateSwapchainKHR");
        Destroy(old, Device.DestroySwapchainKHR);
        target.Swapchain = swapchain;
        target.Extent = extent;
        Swapchains++;

        uint count = 0;
        VulkanContext.Check(Device.GetSwapchainImagesKHR(Device.Device, swapchain, &count, null), "vkGetSwapchainImagesKHR");
        var images = new VkImage[count];
        fixed (VkImage* p = images)
        {
            VulkanContext.Check(Device.GetSwapchainImagesKHR(Device.Device, swapchain, &count, p), "vkGetSwapchainImagesKHR");
        }

        target.Images = images;

        // An image acquired from the swapchain this one replaces went with it, and may have left this signalled.
        Destroy(target.Acquired, Device.DestroySemaphore);
        var semaphoreInfo = new VkSemaphoreCreateInfo();
        VkSemaphore acquired;
        VulkanContext.Check(Device.CreateSemaphore(Device.Device, &semaphoreInfo, null, &acquired), "vkCreateSemaphore");
        target.Acquired = acquired;

        if (mutable)
        {
            // A view of the first image in each format, made and thrown away: what the flag is for.
            for (var i = 0; i < 2; i++)
            {
                var viewInfo = new VkImageViewCreateInfo
                {
                    image = images[0],
                    viewType = VkImageViewType.Image2D,
                    format = viewFormats[i],
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
                VkImageView view;
                VulkanContext.Check(Device.CreateImageView(Device.Device, &viewInfo, null, &view), "vkCreateImageView");
                Device.DestroyImageView(Device.Device, view, null);
            }
        }
    }

    /// <summary><c>VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR</c>.</summary>
    private const uint MutableFormatFlag = 0x4;

    private static VkSurfaceFormatKHR Need(VkSurfaceFormatKHR? format) =>
        format ?? throw new CannotRunHereException("the surface does not offer the format asked for with --format");

    private static VkFormat Sibling(VkFormat format) => format switch
    {
        VkFormat.B8G8R8A8Srgb => VkFormat.B8G8R8A8Unorm,
        VkFormat.B8G8R8A8Unorm => VkFormat.B8G8R8A8Srgb,
        VkFormat.R8G8B8A8Srgb => VkFormat.R8G8B8A8Unorm,
        VkFormat.R8G8B8A8Unorm => VkFormat.R8G8B8A8Srgb,
        _ => VkFormat.Undefined,
    };

    private static VkSurfaceFormatKHR? Pick(VkSurfaceFormatKHR[] formats, VkFormat wanted, VkColorSpaceKHR colorSpace = VkColorSpaceKHR.SrgbNonLinear)
    {
        foreach (var format in formats)
        {
            if (format.format == wanted && format.colorSpace == colorSpace)
            {
                return format;
            }
        }

        return null;
    }

    private VkImage CreateImage(int width, int height, VkImageUsageFlags usage, out VkDeviceMemory memory)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = _format.format,
            extent = new VkExtent3D(width, height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        VulkanContext.Check(Device.CreateImage(Device.Device, &info, null, &image), "vkCreateImage");
        VkMemoryRequirements requirements;
        Device.GetImageMemoryRequirements(Device.Device, image, &requirements);
        var allocate = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
        };
        VkDeviceMemory allocated;
        VulkanContext.Check(Device.AllocateMemory(Device.Device, &allocate, null, &allocated), "vkAllocateMemory");
        VulkanContext.Check(Device.BindImageMemory(Device.Device, image, allocated, 0), "vkBindImageMemory");
        memory = allocated;
        return image;
    }

    private void UploadPattern()
    {
        var device = Device.Device;
        _pattern = CreateImage(PatternWidth, PatternHeight, VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst, out _patternMemory);
        if (_options.Load > 0)
        {
            _load = CreateImage(LoadWidth, LoadHeight, VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst, out _loadMemory);
        }

        // scRGB has eight bytes to a pixel, half floats; everything else four.
        var half = _format.format == VkFormat.R16G16B16A16Sfloat;
        var bytes = (ulong)(PatternWidth * PatternHeight * (half ? 8 : 4));
        var bufferInfo = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferSrc, sharingMode = VkSharingMode.Exclusive };
        VkBuffer staging;
        VulkanContext.Check(Device.CreateBuffer(device, &bufferInfo, null, &staging), "vkCreateBuffer");
        VkMemoryRequirements requirements;
        Device.GetBufferMemoryRequirements(device, staging, &requirements);
        var allocate = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _context.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        VkDeviceMemory stagingMemory;
        VulkanContext.Check(Device.AllocateMemory(device, &allocate, null, &stagingMemory), "vkAllocateMemory");
        try
        {
            VulkanContext.Check(Device.BindBufferMemory(device, staging, stagingMemory, 0), "vkBindBufferMemory");
            void* mapped;
            VulkanContext.Check(Device.MapMemory(device, stagingMemory, 0, bytes, 0, &mapped), "vkMapMemory");
            if (half)
            {
                var bgra = new byte[PatternWidth * PatternHeight * 4];
                Patterns.Bars(bgra, PatternWidth, PatternHeight);
                Patterns.ToScRgb(bgra, new Span<ulong>(mapped, PatternWidth * PatternHeight));
            }
            else
            {
                Patterns.Bars(new Span<byte>(mapped, (int)bytes), PatternWidth, PatternHeight);
            }

            if (_format.format is VkFormat.R8G8B8A8Srgb or VkFormat.R8G8B8A8Unorm)
            {
                // The pattern is written blue first; this surface wants red first.
                var pixels = new Span<uint>(mapped, PatternWidth * PatternHeight);
                foreach (ref var pixel in pixels)
                {
                    pixel = (pixel & 0xFF00FF00) | ((pixel & 0xFF) << 16) | ((pixel >> 16) & 0xFF);
                }
            }

            Device.UnmapMemory(device, stagingMemory);

            Begin();
            Transition(_pattern, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageExtent = new VkExtent3D(PatternWidth, PatternHeight, 1),
            };
            Device.CmdCopyBufferToImage(_commands, staging, _pattern, VkImageLayout.TransferDstOptimal, 1, &region);
            Transition(_pattern, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
            if (_load.Handle != 0)
            {
                Transition(_load, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
            }

            VulkanContext.Check(Device.EndCommandBuffer(_commands), "vkEndCommandBuffer");
            var commands = _commands;
            var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
            VulkanContext.Check(Device.QueueSubmit(_context.Queue, 1, &submit, default), "vkQueueSubmit");
            VulkanContext.Check(Device.QueueWaitIdle(_context.Queue), "vkQueueWaitIdle");
        }
        finally
        {
            Device.DestroyBuffer(device, staging, null);
            Device.FreeMemory(device, stagingMemory, null);
        }
    }

    private void Begin()
    {
        VulkanContext.Check(Device.ResetCommandBuffer(_commands, 0), "vkResetCommandBuffer");
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        VulkanContext.Check(Device.BeginCommandBuffer(_commands, &begin), "vkBeginCommandBuffer");
    }

    private void Transition(VkImage image, VkImageLayout from, VkImageLayout to)
    {
        var barrier = new VkImageMemoryBarrier
        {
            srcAccessMask = from == VkImageLayout.TransferDstOptimal ? VkAccessFlags.TransferWrite : VkAccessFlags.None,
            dstAccessMask = to switch
            {
                VkImageLayout.TransferDstOptimal => VkAccessFlags.TransferWrite,
                VkImageLayout.TransferSrcOptimal => VkAccessFlags.TransferRead,
                _ => VkAccessFlags.None,
            },
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        Device.CmdPipelineBarrier(_commands, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Transfer, 0, 0, null, 0, null, 1, &barrier);
    }

    private void Blit(VkImage from, int fromX, int fromY, int fromWidth, int fromHeight, VkImage to, int toX, int toY, int toWidth, int toHeight, VkFilter filter)
    {
        var blit = new ImageBlit
        {
            SrcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            SrcFrom = new VkOffset3D(fromX, fromY, 0),
            SrcTo = new VkOffset3D(fromX + fromWidth, fromY + fromHeight, 1),
            DstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            DstFrom = new VkOffset3D(toX, toY, 0),
            DstTo = new VkOffset3D(toX + toWidth, toY + toHeight, 1),
        };
        Device.CmdBlitImage(_commands, from, VkImageLayout.TransferSrcOptimal, to, VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&blit, filter);
    }

    /// <summary>One frame. False when a swapchain is out of date and nothing was presented.</summary>
    private bool DrawFrame()
    {
        var device = Device.Device;
        var fence = _frameDone;
        VulkanContext.Check(Device.WaitForFences(device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences");

        var count = _targets.Count;
        var waits = stackalloc VkSemaphore[count];
        var stages = stackalloc VkPipelineStageFlags[count];
        var swapchains = stackalloc VkSwapchainKHR[count];
        var indices = stackalloc uint[count];
        var results = stackalloc VkResult[count];
        for (var i = 0; i < count; i++)
        {
            var target = _targets[i];
            uint index;
            var acquired = Device.AcquireNextImageKHR(device, target.Swapchain, ulong.MaxValue, target.Acquired, default, &index);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                // Images already acquired for this frame go with their swapchains, which are all made again.
                return false;
            }

            VulkanContext.Check(acquired, "vkAcquireNextImageKHR");
            target.Index = index;
            waits[i] = target.Acquired;
            stages[i] = VkPipelineStageFlags.Transfer;
            swapchains[i] = target.Swapchain;
            indices[i] = index;
        }

        VulkanContext.Check(Device.ResetFences(device, 1, &fence), "vkResetFences");
        Begin();
        // The load first and the swapchain's image last, as a game does it: the scene, then the picture of it.
        for (var i = 0; i < _options.Load; i++)
        {
            Blit(_pattern, 0, 0, PatternWidth, PatternHeight, _load, 0, 0, LoadWidth, LoadHeight, VkFilter.Linear);
        }

        foreach (var target in _targets)
        {
            Draw(target);
        }

        VulkanContext.Check(Device.EndCommandBuffer(_commands), "vkEndCommandBuffer");

        var commands = _commands;
        var signal = _rendered[Main.Index];
        var submit = new VkSubmitInfo
        {
            waitSemaphoreCount = (uint)count,
            pWaitSemaphores = waits,
            pWaitDstStageMask = stages,
            commandBufferCount = 1,
            pCommandBuffers = &commands,
            signalSemaphoreCount = 1,
            pSignalSemaphores = &signal,
        };
        VulkanContext.Check(Device.QueueSubmit(_context.Queue, 1, &submit, fence), "vkQueueSubmit");

        var present = new VkPresentInfoKHR
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &signal,
            swapchainCount = (uint)count,
            pSwapchains = swapchains,
            pImageIndices = indices,
            pResults = count > 1 ? results : null,
        };
        new Span<VkResult>(results, count).Fill(NotWritten);
        var presented = Device.QueuePresentKHR(_context.Queue, &present);
        Frames++;
        for (var i = 0; count > 1 && i < count; i++)
        {
            // A result for every swapchain, and none better or worse than the call's own says.
            var one = results[i];
            if (one == NotWritten || (one < 0 && presented >= 0) || (one < 0 && one != VkResult.ErrorOutOfDateKHR))
            {
                throw new InvalidOperationException($"vkQueuePresentKHR returned {presented} and pResults[{i}] is {(one == NotWritten ? "not written" : one.ToString())}");
            }
        }

        if (presented == VkResult.ErrorOutOfDateKHR)
        {
            // The frame was counted by anything watching vkQueuePresentKHR, so it is counted here too.
            return false;
        }

        VulkanContext.Check(presented, "vkQueuePresentKHR");
        return true;
    }

    /// <summary>The frame's picture into the image acquired for one window.</summary>
    private void Draw(Target target)
    {
        var image = target.Images[target.Index];
        int width = (int)target.Extent.width, height = (int)target.Extent.height;
        Transition(image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        if (_options.Pattern == Pattern.Clear)
        {
            var (r, g, b) = Patterns.ClearColor(Frames);
            var colour = new VkClearColorValue(r, g, b, 1.0f);
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            Device.CmdClearColorImage(_commands, image, VkImageLayout.TransferDstOptimal, &colour, 1, &range);
        }
        else
        {
            Blit(_pattern, 0, 0, PatternWidth, PatternHeight, image, 0, 0, width, height, VkFilter.Linear);

            // The white square, bouncing from side to side a third of the way down.
            var box = Math.Min(Patterns.BoxSize, Math.Min(width, height));
            var travel = Math.Max(1, width - box);
            var step = (int)(Frames * 4 % (travel * 2));
            Blit(_pattern, 0, 0, Patterns.BoxSize, Patterns.BoxSize, image, step < travel ? step : (travel * 2) - step, Math.Max(0, (height / 3) - (box / 2)), box, box, VkFilter.Nearest);
        }

        Transition(image, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR);
    }

    /// <summary><c>VkImageBlit</c>, with its two pairs of corners as fields.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ImageBlit
    {
        public VkImageSubresourceLayers SrcSubresource;
        public VkOffset3D SrcFrom;
        public VkOffset3D SrcTo;
        public VkImageSubresourceLayers DstSubresource;
        public VkOffset3D DstFrom;
        public VkOffset3D DstTo;
    }
}
