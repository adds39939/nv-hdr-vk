using System.Runtime.InteropServices;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>A buffer in host-visible memory that stays mapped: what pixels are uploaded from and read back into.</summary>
internal sealed unsafe class HostBuffer : IDisposable
{
    private readonly ChainDevice _device;
    private VkDeviceMemory _memory;

    public HostBuffer(ChainDevice device, long bytes, VkBufferUsageFlags usage)
    {
        _device = device;
        Size = bytes;
        var d = device.Dispatch;
        try
        {
            var info = new VkBufferCreateInfo { size = (ulong)bytes, usage = usage, sharingMode = VkSharingMode.Exclusive };
            VkBuffer buffer;
            VulkanRig.Check(d.CreateBuffer(device.Handle, &info, null, &buffer), "vkCreateBuffer");
            Buffer = buffer;

            VkMemoryRequirements requirements;
            d.GetBufferMemoryRequirements(device.Handle, buffer, &requirements);
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = HostMemoryType(device, requirements.memoryTypeBits) };
            VkDeviceMemory memory;
            VulkanRig.Check(d.AllocateMemory(device.Handle, &allocation, null, &memory), "vkAllocateMemory");
            _memory = memory;
            VulkanRig.Check(d.BindBufferMemory(device.Handle, buffer, memory, 0), "vkBindBufferMemory");

            void* mapped;
            VulkanRig.Check(d.MapMemory(device.Handle, memory, 0, (ulong)bytes, 0, &mapped), "vkMapMemory");
            Mapped = (byte*)mapped;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public VkBuffer Buffer { get; private set; }

    public byte* Mapped { get; private set; }

    public long Size { get; }

    public Span<T> AsSpan<T>()
        where T : unmanaged => new(Mapped, checked((int)(Size / sizeof(T))));

    public void Dispose()
    {
        var d = _device.Dispatch;
        if (Buffer.IsNotNull)
        {
            d.DestroyBuffer(_device.Handle, Buffer, null);
            Buffer = default;
        }

        Mapped = null;
        if (_memory.IsNotNull)
        {
            d.FreeMemory(_device.Handle, _memory, null);
            _memory = default;
        }
    }

    /// <summary>Cached host memory where there is some (reading tens of megabytes back from write-combined memory is slow).</summary>
    private static uint HostMemoryType(ChainDevice device, uint typeBits)
    {
        const VkMemoryPropertyFlags Coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        try
        {
            return device.FindMemoryType(typeBits, Coherent | VkMemoryPropertyFlags.HostCached);
        }
        catch (VulkanException)
        {
            return device.FindMemoryType(typeBits, Coherent);
        }
    }
}

/// <summary>
/// An instance and a device of the tests' own, made through the real loader the way the plainest game makes them:
/// Vulkan 1.0, no surface, no extension and no feature enabled on the device. That is the least a game's device can
/// be, so the validation layer objects to anything the converter uses beyond it.
/// <para>
/// With <c>VK_LAYER_KHRONOS_validation</c> installed the instance has it, synchronisation checks included, and every
/// warning and error it reports is kept in <see cref="Messages"/>: the tests fail on any.
/// </para>
/// </summary>
internal sealed unsafe class VulkanRig : IDisposable
{
    private readonly List<string> _messages = [];
    private readonly List<string> _loaderMessages = [];
    private readonly InstanceDispatch _instance;
    private GCHandle _self;
    private VkDebugUtilsMessengerEXT _messenger;
    private DeviceDispatch? _dispatch;
    private VkCommandPool _pool;

    private VulkanRig(InstanceDispatch instance)
    {
        _instance = instance;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>The device, as the library takes it.</summary>
    public ChainDevice Device { get; private set; } = null!;

    public DeviceDispatch D => _dispatch!;

    public VkQueue Queue { get; private set; }

    /// <summary>The family of <see cref="Queue"/>.</summary>
    public uint QueueFamily { get; private set; }

    public string DeviceName { get; private set; } = "?";

    /// <summary>A software device (lavapipe): right for everything except judging GPU time.</summary>
    public bool IsCpu { get; private set; }

    /// <summary>The validation layer is in the chain.</summary>
    public bool Validating { get; private set; }

    /// <summary>The validation layer was also told to check synchronisation (it takes settings where it has <c>VK_EXT_layer_settings</c>).</summary>
    public bool SynchronisationChecks { get; private set; }

    /// <summary>Nanoseconds a timestamp query's tick lasts.</summary>
    public float TimestampPeriod { get; private set; }

    /// <summary>How many bits of a timestamp the queue writes; 0 when it cannot write any.</summary>
    public uint TimestampValidBits { get; private set; }

    public int MessageCount
    {
        get
        {
            lock (_messages)
            {
                return _messages.Count;
            }
        }
    }

    /// <summary>What the validation layer has said since message number <paramref name="from"/>.</summary>
    public string[] Messages(int from = 0)
    {
        lock (_messages)
        {
            return _messages.Skip(from).ToArray();
        }
    }

    /// <summary>What the loader itself has reported. These fail no test: they are about the machine's layers and drivers.</summary>
    public string[] LoaderMessages()
    {
        lock (_messages)
        {
            return [.. _loaderMessages];
        }
    }

    /// <summary>Fails the test, quoting them, if the validation layer has said anything since message number <paramref name="from"/>.</summary>
    public void AssertSilent(int from = 0)
    {
        var said = Messages(from);
        Assert.True(said.Length == 0, "The validation layer objected:\n" + string.Join("\n", said));
    }

    public static void Check(VkResult result, string call)
    {
        if (result < 0)
        {
            throw new VulkanException(result, call);
        }
    }

    /// <summary>A rig, or null and why not: no loader (hosted CI's build job, Windows), no instance, no device.</summary>
    public static VulkanRig? TryCreate(out string? missing)
    {
        var library = VulkanLibrary.TryLoad();
        if (library is null)
        {
            missing = "no Vulkan loader on this machine";
            return null;
        }

        var validate = HasLayer(library, "VK_LAYER_KHRONOS_validation"u8);
        var layerSettings = validate && LayerHasExtension(library, "VK_LAYER_KHRONOS_validation"u8, "VK_EXT_layer_settings"u8);
        VkInstance instance;
        fixed (byte* applicationName = "nvhdr-vulkan-tests"u8,
            debugUtils = "VK_EXT_debug_utils"u8,
            layerSettingsName = "VK_EXT_layer_settings"u8,
            validation = "VK_LAYER_KHRONOS_validation"u8,
            validateSync = "validate_sync"u8)
        {
            var extensions = stackalloc byte*[2];
            var extensionCount = 0u;
            if (validate)
            {
                extensions[extensionCount++] = debugUtils;
            }

            if (layerSettings)
            {
                extensions[extensionCount++] = layerSettingsName;
            }

            VkBool32 on = true;
            var setting = new VkLayerSettingEXT
            {
                pLayerName = validation,
                pSettingName = validateSync,
                type = VkLayerSettingTypeEXT.Bool32,
                valueCount = 1,
                pValues = &on,
            };
            var settings = new VkLayerSettingsCreateInfoEXT { settingCount = 1, pSettings = &setting };

            var layer = validation;
            var application = new VkApplicationInfo
            {
                pApplicationName = applicationName,
                applicationVersion = new VkVersion(0, 1, 0),
                pEngineName = applicationName,
                engineVersion = new VkVersion(0, 1, 0),
                apiVersion = VkVersion.Version_1_0,
            };
            var info = new VkInstanceCreateInfo
            {
                pNext = layerSettings ? &settings : null,
                pApplicationInfo = &application,
                enabledLayerCount = validate ? 1u : 0u,
                ppEnabledLayerNames = validate ? &layer : null,
                enabledExtensionCount = extensionCount,
                ppEnabledExtensionNames = extensions,
            };
            var result = library.CreateInstance(&info, null, &instance);
            if (result < 0)
            {
                missing = $"vkCreateInstance: {result}";
                return null;
            }
        }

        var rig = new VulkanRig(library.Instance(instance)) { Validating = validate, SynchronisationChecks = layerSettings };
        try
        {
            if (validate)
            {
                rig.CreateMessenger();
            }

            missing = rig.CreateDevice();
            if (missing is null)
            {
                return rig;
            }
        }
        catch
        {
            rig.Dispose();
            throw;
        }

        rig.Dispose();
        return null;
    }

    public HostBuffer CreateHostBuffer(long bytes, VkBufferUsageFlags usage) => new(Device, bytes, usage);

    /// <summary>
    /// An image holding <paramref name="picture"/>, in <c>SHADER_READ_ONLY_OPTIMAL</c> as the converter wants it. The
    /// picture's bytes are stored as they are: in an sRGB format they are the encoded values, as a game's would be.
    /// sRGB images are created mutable, so that a UNORM view of them can be made.
    /// </summary>
    public DeviceImage CreateSource(VkFormat format, Picture picture)
    {
        var info = new VkImageCreateInfo
        {
            flags = format is VkFormat.R8G8B8A8Srgb or VkFormat.B8G8R8A8Srgb ? VkImageCreateFlags.MutableFormat : 0,
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)picture.Width, (uint)picture.Height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        var image = DeviceImage.Create(Device, &info);
        try
        {
            using var staging = CreateHostBuffer(picture.Pixels.Length * 4L, VkBufferUsageFlags.TransferSrc);
            var bytes = staging.AsSpan<uint>();
            picture.Pixels.CopyTo(bytes);
            if (format is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb)
            {
                // Blue first in memory: exchange the first and third bytes.
                for (var i = 0; i < bytes.Length; i++)
                {
                    var p = bytes[i];
                    bytes[i] = (p & 0xFF00FF00) | ((p & 0xFF) << 16) | ((p >> 16) & 0xFF);
                }
            }

            var cmd = NewCommandBuffer();
            Begin(cmd);
            Transition(cmd, image.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
            var region = WholeImage(picture.Width, picture.Height);
            D.CmdCopyBufferToImage(cmd, staging.Buffer, image.Image, VkImageLayout.TransferDstOptimal, 1, &region);
            Transition(cmd, image.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);
            End(cmd);
            Run(cmd);
            Free(cmd);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>An HDR10 image the converter can render into and the tests can clear and read back. Its layout is undefined.</summary>
    public DeviceImage CreateDestination(int width, int height, VkFormat format = VkFormat.A2B10G10R10UnormPack32)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        return DeviceImage.Create(Device, &info);
    }

    /// <summary>Whether the device can render into images of <paramref name="format"/> (only one of the two HDR10 formats has to be).</summary>
    public bool CanRenderTo(VkFormat format)
    {
        VkFormatProperties properties;
        _instance.GetPhysicalDeviceFormatProperties(PhysicalDevice, format, &properties);
        return (properties.optimalTilingFeatures & VkFormatFeatureFlags.ColorAttachment) != 0;
    }

    public VkCommandBuffer NewCommandBuffer()
    {
        var info = new VkCommandBufferAllocateInfo { commandPool = _pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer cmd;
        Check(D.AllocateCommandBuffers(Device.Handle, &info, &cmd), "vkAllocateCommandBuffers");
        return cmd;
    }

    public void Free(VkCommandBuffer cmd) => D.FreeCommandBuffers(Device.Handle, _pool, 1, &cmd);

    /// <summary>Begins (again) a command buffer that may be submitted more than once.</summary>
    public void Begin(VkCommandBuffer cmd)
    {
        var info = new VkCommandBufferBeginInfo();
        Check(D.BeginCommandBuffer(cmd, &info), "vkBeginCommandBuffer");
    }

    public void End(VkCommandBuffer cmd) => Check(D.EndCommandBuffer(cmd), "vkEndCommandBuffer");

    /// <summary>Submits and waits until the GPU has finished.</summary>
    public void Run(VkCommandBuffer cmd)
    {
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &cmd };
        Check(D.QueueSubmit(Queue, 1, &submit, default), "vkQueueSubmit");
        Check(D.QueueWaitIdle(Queue), "vkQueueWaitIdle");
    }

    /// <summary>A layout change that comes after everything before it and before everything after it.</summary>
    public void Transition(VkCommandBuffer cmd, VkImage image, VkImageLayout from, VkImageLayout to)
    {
        var barrier = new VkImageMemoryBarrier
        {
            srcAccessMask = AccessIn(from),
            dstAccessMask = AccessIn(to),
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = ~0u,
            dstQueueFamilyIndex = ~0u,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        D.CmdPipelineBarrier(cmd, VkPipelineStageFlags.AllCommands, VkPipelineStageFlags.AllCommands, 0, 0, null, 0, null, 1, &barrier);
    }

    /// <summary>Records a copy of an image in <c>TRANSFER_SRC_OPTIMAL</c> into <paramref name="buffer"/>.</summary>
    public void CopyToBuffer(VkCommandBuffer cmd, DeviceImage image, HostBuffer buffer)
    {
        var region = WholeImage(image.Width, image.Height);
        D.CmdCopyImageToBuffer(cmd, image.Image, VkImageLayout.TransferSrcOptimal, buffer.Buffer, 1, &region);
    }

    /// <summary>
    /// Converts source <paramref name="index"/> and returns what destination <paramref name="index"/> then holds. The
    /// converter's final layout must be <c>TRANSFER_SRC_OPTIMAL</c>.
    /// </summary>
    public uint[] Convert(ShaderHdrConverter converter, int index, DeviceImage destination, HostBuffer? readback = null)
    {
        var own = readback is null ? CreateHostBuffer((long)destination.Width * destination.Height * 4, VkBufferUsageFlags.TransferDst) : null;
        var cmd = NewCommandBuffer();
        try
        {
            var buffer = readback ?? own!;
            Begin(cmd);
            converter.Record(cmd, index);
            CopyToBuffer(cmd, destination, buffer);
            End(cmd);
            Run(cmd);
            return buffer.AsSpan<uint>()[..(destination.Width * destination.Height)].ToArray();
        }
        finally
        {
            Free(cmd);
            own?.Dispose();
        }
    }

    /// <summary>Fills an image with one packed pixel and leaves it in <c>TRANSFER_SRC_OPTIMAL</c>.</summary>
    public void Fill(DeviceImage image, uint red, uint green, uint blue, uint alpha)
    {
        var cmd = NewCommandBuffer();
        Begin(cmd);
        Transition(cmd, image.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        var value = new VkClearColorValue(red / 1023f, green / 1023f, blue / 1023f, alpha / 3f);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        D.CmdClearColorImage(cmd, image.Image, VkImageLayout.TransferDstOptimal, &value, 1, &range);
        Transition(cmd, image.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
        End(cmd);
        Run(cmd);
        Free(cmd);
    }

    /// <summary>The pixels of an image that is in <c>TRANSFER_SRC_OPTIMAL</c>.</summary>
    public uint[] Read(DeviceImage image) => Read<uint>(image);

    /// <summary>The same for an image whose pixels are a <typeparamref name="T"/> each: a <c>ulong</c> for half floats.</summary>
    public T[] Read<T>(DeviceImage image)
        where T : unmanaged
    {
        using var buffer = CreateHostBuffer((long)image.Width * image.Height * sizeof(T), VkBufferUsageFlags.TransferDst);
        var cmd = NewCommandBuffer();
        Begin(cmd);
        CopyToBuffer(cmd, image, buffer);
        End(cmd);
        Run(cmd);
        Free(cmd);
        return buffer.AsSpan<T>().ToArray();
    }

    /// <summary>
    /// The bytes of a source image as they are stored, four to a pixel, to see that nothing wrote to it. The image is
    /// in <c>SHADER_READ_ONLY_OPTIMAL</c> before and after.
    /// </summary>
    public uint[] ReadSource(DeviceImage image)
    {
        using var buffer = CreateHostBuffer((long)image.Width * image.Height * 4, VkBufferUsageFlags.TransferDst);
        var cmd = NewCommandBuffer();
        Begin(cmd);
        Transition(cmd, image.Image, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferSrcOptimal);
        CopyToBuffer(cmd, image, buffer);
        Transition(cmd, image.Image, VkImageLayout.TransferSrcOptimal, VkImageLayout.ShaderReadOnlyOptimal);
        End(cmd);
        Run(cmd);
        Free(cmd);
        return buffer.AsSpan<uint>().ToArray();
    }

    public void WaitIdle() => Check(D.DeviceWaitIdle(Device.Handle), "vkDeviceWaitIdle");

    /// <summary>
    /// Destroys the device and the instance. The validation layer reports anything still alive on the device at this
    /// point; <see cref="Messages"/> can still be read afterwards.
    /// </summary>
    public void Dispose()
    {
        if (_dispatch is { } d)
        {
            d.DeviceWaitIdle(d.Device);
            if (_pool.IsNotNull)
            {
                d.DestroyCommandPool(d.Device, _pool, null);
                _pool = default;
            }

            d.DestroyDevice(d.Device, null);
            _dispatch = null;
        }

        if (_self.IsAllocated)
        {
            if (_messenger.IsNotNull)
            {
                _instance.DestroyDebugUtilsMessengerEXT(_instance.Instance, _messenger, null);
                _messenger = default;
            }

            _instance.DestroyInstance(_instance.Instance, null);
            _self.Free();
        }
    }

    private VkPhysicalDevice PhysicalDevice { get; set; }

    private static VkBufferImageCopy WholeImage(int width, int height) => new()
    {
        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
        imageExtent = new VkExtent3D((uint)width, (uint)height, 1),
    };

    private static VkAccessFlags AccessIn(VkImageLayout layout) => layout switch
    {
        VkImageLayout.Undefined => 0,
        VkImageLayout.TransferDstOptimal => VkAccessFlags.TransferWrite,
        VkImageLayout.TransferSrcOptimal => VkAccessFlags.TransferRead,
        VkImageLayout.ShaderReadOnlyOptimal => VkAccessFlags.ShaderRead,
        VkImageLayout.ColorAttachmentOptimal => VkAccessFlags.ColorAttachmentRead | VkAccessFlags.ColorAttachmentWrite,
        _ => VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite,
    };

    private static bool HasLayer(VulkanLibrary library, ReadOnlySpan<byte> name)
    {
        if (library.EnumerateInstanceLayerProperties == null)
        {
            return false;
        }

        uint count = 0;
        if (library.EnumerateInstanceLayerProperties(&count, null) < 0 || count == 0)
        {
            return false;
        }

        var layers = new VkLayerProperties[count];
        fixed (VkLayerProperties* p = layers)
        {
            if (library.EnumerateInstanceLayerProperties(&count, p) < 0)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                // char layerName[256] is the structure's first member.
                if (MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)&p[i]).SequenceEqual(name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool LayerHasExtension(VulkanLibrary library, ReadOnlySpan<byte> layer, ReadOnlySpan<byte> extension)
    {
        if (library.EnumerateInstanceExtensionProperties == null)
        {
            return false;
        }

        fixed (byte* layerName = layer)
        {
            uint count = 0;
            if (library.EnumerateInstanceExtensionProperties(layerName, &count, null) < 0 || count == 0)
            {
                return false;
            }

            var extensions = new VkExtensionProperties[count];
            fixed (VkExtensionProperties* p = extensions)
            {
                if (library.EnumerateInstanceExtensionProperties(layerName, &count, p) < 0)
                {
                    return false;
                }

                for (var i = 0; i < count; i++)
                {
                    // char extensionName[256] is the structure's first member.
                    if (MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)&p[i]).SequenceEqual(extension))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    [UnmanagedCallersOnly]
    private static uint OnMessage(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types, VkDebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        if (user != null && GCHandle.FromIntPtr((nint)user).Target is VulkanRig rig)
        {
            var id = data == null ? null : Marshal.PtrToStringUTF8((nint)data->pMessageIdName);
            var message = data == null ? null : Marshal.PtrToStringUTF8((nint)data->pMessage);
            lock (rig._messages)
            {
                // The loader reports through the same messenger, about the machine rather than about the calls made
                // here (a layer manifest it dislikes, a library it could not load): kept, but apart.
                (id == "Loader Message" ? rig._loaderMessages : rig._messages).Add($"{severity} {id}: {message}");
            }
        }

        return 0;
    }

    private void CreateMessenger()
    {
        if (_instance.CreateDebugUtilsMessengerEXT == null)
        {
            Validating = SynchronisationChecks = false;
            return;
        }

        var info = new VkDebugUtilsMessengerCreateInfoEXT
        {
            messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
            messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance,
            pfnUserCallback = &OnMessage,
            pUserData = (void*)GCHandle.ToIntPtr(_self),
        };
        VkDebugUtilsMessengerEXT messenger;
        Check(_instance.CreateDebugUtilsMessengerEXT(_instance.Instance, &info, null, &messenger), "vkCreateDebugUtilsMessengerEXT");
        _messenger = messenger;
    }

    /// <summary>Null when the device was created; otherwise why this machine has none to give.</summary>
    private string? CreateDevice()
    {
        uint count = 0;
        var result = _instance.EnumeratePhysicalDevices(_instance.Instance, &count, null);
        if (result < 0 || count == 0)
        {
            return result < 0 ? $"vkEnumeratePhysicalDevices: {result}" : "the loader found no Vulkan device";
        }

        var devices = stackalloc VkPhysicalDevice[(int)count];
        result = _instance.EnumeratePhysicalDevices(_instance.Instance, &count, devices);
        if (result < 0 || count == 0)
        {
            return $"vkEnumeratePhysicalDevices: {result}";
        }

        // The first discrete GPU, or failing that the first device of any kind (lavapipe on CI).
        var chosen = 0;
        VkPhysicalDeviceProperties properties;
        for (var i = 0; i < count; i++)
        {
            _instance.GetPhysicalDeviceProperties(devices[i], &properties);
            if (properties.deviceType == VkPhysicalDeviceType.DiscreteGpu)
            {
                chosen = i;
                break;
            }
        }

        PhysicalDevice = devices[chosen];
        _instance.GetPhysicalDeviceProperties(PhysicalDevice, &properties);
        DeviceName = Marshal.PtrToStringUTF8((nint)properties.deviceName) ?? "?";
        IsCpu = properties.deviceType == VkPhysicalDeviceType.Cpu;
        TimestampPeriod = properties.limits.timestampPeriod;

        uint familyCount = 0;
        _instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, null);
        var families = stackalloc VkQueueFamilyProperties[(int)familyCount];
        _instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, families);
        var family = -1;
        for (var i = 0; i < familyCount && family < 0; i++)
        {
            if ((families[i].queueFlags & VkQueueFlags.Graphics) != 0)
            {
                family = i;
            }
        }

        if (family < 0)
        {
            return $"{DeviceName} has no graphics queue";
        }

        TimestampValidBits = families[family].timestampValidBits;
        QueueFamily = (uint)family;

        // No extension, no feature: the least a device can be.
        var priority = 1.0f;
        var queueInfo = new VkDeviceQueueCreateInfo { queueFamilyIndex = (uint)family, queueCount = 1, pQueuePriorities = &priority };
        var info = new VkDeviceCreateInfo { queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo };
        VkDevice device;
        result = _instance.CreateDevice(PhysicalDevice, &info, null, &device);
        if (result < 0)
        {
            return $"vkCreateDevice on {DeviceName}: {result}";
        }

        _dispatch = VulkanLibrary.Device(_instance, device);
        VkPhysicalDeviceMemoryProperties memory;
        _instance.GetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);
        Device = new ChainDevice(device, _dispatch, memory);

        VkQueue queue;
        _dispatch.GetDeviceQueue(device, (uint)family, 0, &queue);
        Queue = queue;

        var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = (uint)family };
        VkCommandPool pool;
        Check(_dispatch.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;
        return null;
    }
}

/// <summary>
/// The rig the GPU tests share, made when the first of them asks and destroyed when the last has run. Destroying it is
/// itself a check: the validation layer reports whatever a test left alive on the device, and that fails the run.
/// </summary>
public sealed class GpuFixture : IDisposable
{
    private VulkanRig? _rig;
    private string? _missing;
    private bool _probed;

    /// <summary>The shared rig. Skips the calling test, saying why, on a machine without a Vulkan device.</summary>
    internal VulkanRig Need()
    {
        if (!_probed)
        {
            _probed = true;
            _rig = VulkanRig.TryCreate(out _missing);
        }

        if (_rig is null)
        {
            Assert.Skip($"These tests need a Vulkan device: {_missing}.");
        }

        return _rig;
    }

    public void Dispose()
    {
        if (_rig is not { } rig)
        {
            return;
        }

        var before = rig.MessageCount;
        rig.Dispose();
        var said = rig.Messages(before);
        if (said.Length > 0)
        {
            throw new InvalidOperationException("The validation layer objected when the shared device was destroyed:\n" + string.Join("\n", said));
        }
    }
}

/// <summary>
/// The tests that use a Vulkan device run one at a time, and not while another test project's hardware tests are
/// running: they share one GPU and one of them times it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GpuSerialDefinition : ICollectionFixture<NvHdrVk.Tests.Shared.GpuMachineLock>, ICollectionFixture<GpuFixture>
{
    public const string Name = "GPU (serial)";
}

/// <summary>
/// A class of tests on the shared rig. A test fails if the validation layer said anything, warning or error, while it
/// ran: no message is expected from anything these tests do, so there is no list of exceptions.
/// </summary>
public abstract class GpuTest : IDisposable
{
    private readonly GpuFixture _fixture;
    private VulkanRig? _rig;
    private int _messagesBefore;

    protected GpuTest(GpuFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>The shared rig; skips the test on a machine without a Vulkan device.</summary>
    internal VulkanRig Rig
    {
        get
        {
            if (_rig is null)
            {
                _rig = _fixture.Need();
                _messagesBefore = _rig.MessageCount;
            }

            return _rig;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>A line in the test's output: the numbers a run is reported with.</summary>
    protected static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    protected virtual void Dispose(bool disposing)
    {
        if (disposing && _rig is { } rig)
        {
            rig.WaitIdle();
            rig.AssertSilent(_messagesBefore);
        }
    }
}
