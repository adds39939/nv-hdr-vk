using System.Runtime.InteropServices;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.TestHost;

/// <summary>This machine cannot run the test host at all (no display, no Vulkan, no usable device): exit code 3.</summary>
internal sealed class CannotRunHereException(string message) : Exception(message);

/// <summary>A Vulkan instance and one device with one queue, made the way a simple game makes them.</summary>
internal sealed unsafe class VulkanContext : IDisposable
{
    private static int _validationMessages;
    private VkDebugUtilsMessengerEXT _messenger;
    private DeviceDispatch? _device;

    private VulkanContext(InstanceDispatch instance)
    {
        Instance = instance;
    }

    /// <summary>What the validation layer has reported so far, warnings and errors, in this process.</summary>
    public static int ValidationMessages => Volatile.Read(ref _validationMessages);

    public InstanceDispatch Instance { get; }

    public VkPhysicalDevice PhysicalDevice { get; private set; }

    public string DeviceName { get; private set; } = "";

    /// <summary>The device's functions. Only after <see cref="CreateDevice"/>: see <see cref="HasDevice"/>.</summary>
    public DeviceDispatch Device => _device ?? throw new InvalidOperationException("no device yet");

    public bool HasDevice => _device is not null;

    public uint QueueFamily { get; private set; }

    public VkQueue Queue { get; private set; }

    public static void Check(VkResult result, string what)
    {
        if (result < 0)
        {
            throw new InvalidOperationException($"{what} failed: {result}");
        }
    }

    /// <summary>
    /// Creates the instance. <paramref name="windowExtensions"/> are the instance extensions the window system needs,
    /// from SDL; none for a context that never presents.
    /// </summary>
    public static VulkanContext Create(VulkanLibrary library, bool validate, ReadOnlySpan<nint> windowExtensions, bool colorSpace = false)
    {
        var extensions = stackalloc byte*[windowExtensions.Length + 2];
        var extensionCount = 0u;
        foreach (var name in windowExtensions)
        {
            extensions[extensionCount++] = (byte*)name;
        }

        fixed (byte* applicationName = "nvhdr-testhost"u8, debugUtils = "VK_EXT_debug_utils"u8, validation = "VK_LAYER_KHRONOS_validation"u8, colorSpaceName = "VK_EXT_swapchain_colorspace"u8)
        {
            if (validate)
            {
                extensions[extensionCount++] = debugUtils;
            }

            if (colorSpace)
            {
                extensions[extensionCount++] = colorSpaceName;
            }

            var layer = validation;
            var application = new VkApplicationInfo
            {
                pApplicationName = applicationName,
                applicationVersion = new VkVersion(0, 1, 0),
                pEngineName = applicationName,
                engineVersion = new VkVersion(0, 1, 0),
                apiVersion = new VkVersion(1, 3, 0),
            };
            var info = new VkInstanceCreateInfo
            {
                pApplicationInfo = &application,
                enabledLayerCount = validate ? 1u : 0u,
                ppEnabledLayerNames = validate ? &layer : null,
                enabledExtensionCount = extensionCount,
                ppEnabledExtensionNames = extensions,
            };
            VkInstance instance;
            var result = library.CreateInstance(&info, null, &instance);
            if (result is VkResult.ErrorLayerNotPresent or VkResult.ErrorExtensionNotPresent or VkResult.ErrorIncompatibleDriver)
            {
                throw new CannotRunHereException($"vkCreateInstance: {result}{(validate ? " (is the validation layer installed?)" : "")}");
            }

            Check(result, "vkCreateInstance");
            var context = new VulkanContext(library.Instance(instance));
            try
            {
                if (validate)
                {
                    context.CreateMessenger();
                }

                context.PickPhysicalDevice();
                return context;
            }
            catch
            {
                context.Dispose();
                throw;
            }
        }
    }

    /// <summary>Creates the device, with <c>VK_KHR_swapchain</c>. A <paramref name="surface"/> narrows the queue to one that can present to it.</summary>
    /// <param name="surface">The surface the device's queue must be able to present to, or none.</param>
    /// <param name="mutableFormat">Enable <c>VK_KHR_swapchain_mutable_format</c> (its dependencies are core in the Vulkan 1.3 this program asks for).</param>
    public void CreateDevice(VkSurfaceKHR surface, bool mutableFormat = false)
    {
        uint familyCount = 0;
        Instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, null);
        var families = stackalloc VkQueueFamilyProperties[(int)familyCount];
        Instance.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, &familyCount, families);
        var chosen = -1;
        for (var i = 0; i < familyCount && chosen < 0; i++)
        {
            if ((families[i].queueFlags & VkQueueFlags.Graphics) == 0)
            {
                continue;
            }

            uint presents = 1;
            if (surface.Handle != 0)
            {
                Check(Instance.GetPhysicalDeviceSurfaceSupportKHR(PhysicalDevice, (uint)i, surface, (VkBool32*)&presents), "vkGetPhysicalDeviceSurfaceSupportKHR");
            }

            if (presents != 0)
            {
                chosen = i;
            }
        }

        if (chosen < 0)
        {
            throw new CannotRunHereException($"{DeviceName} has no queue that can draw and present to this window");
        }

        QueueFamily = (uint)chosen;
        var priority = 1.0f;
        var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = QueueFamily, queueCount = 1, pQueuePriorities = &priority };
        fixed (byte* swapchain = "VK_KHR_swapchain"u8, mutable = "VK_KHR_swapchain_mutable_format"u8)
        {
            var names = stackalloc byte*[2] { swapchain, mutable };
            var info = new VkDeviceCreateInfo
            {
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queue,
                enabledExtensionCount = mutableFormat ? 2u : 1u,
                ppEnabledExtensionNames = names,
            };
            VkDevice device;
            var created = Instance.CreateDevice(PhysicalDevice, &info, null, &device);
            if (created == VkResult.ErrorExtensionNotPresent && mutableFormat)
            {
                throw new CannotRunHereException($"{DeviceName} has no VK_KHR_swapchain_mutable_format");
            }

            Check(created, "vkCreateDevice");
            _device = VulkanLibrary.Device(Instance, device);
        }

        VkQueue got;
        Device.GetDeviceQueue(Device.Device, QueueFamily, 0, &got);
        Queue = got;
    }

    public uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags wanted)
    {
        VkPhysicalDeviceMemoryProperties memory;
        Instance.GetPhysicalDeviceMemoryProperties(PhysicalDevice, &memory);

        // uint32_t memoryTypeCount; VkMemoryType memoryTypes[32], each { flags, heap }.
        var types = (VkMemoryType*)((byte*)&memory + sizeof(uint));
        for (var i = 0; i < memory.memoryTypeCount; i++)
        {
            if ((typeBits & (1u << i)) != 0 && (types[i].propertyFlags & wanted) == wanted)
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"no memory type with {wanted}");
    }

    public void Dispose()
    {
        if (_device is { } device)
        {
            device.DeviceWaitIdle(device.Device);
            device.DestroyDevice(device.Device, null);
            _device = null;
        }

        if (_messenger.Handle != 0)
        {
            Instance.DestroyDebugUtilsMessengerEXT(Instance.Instance, _messenger, null);
            _messenger = default;
        }

        Instance.DestroyInstance(Instance.Instance, null);
    }

    [UnmanagedCallersOnly]
    private static uint OnValidationMessage(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types, VkDebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        Interlocked.Increment(ref _validationMessages);
        var id = data == null ? null : Marshal.PtrToStringUTF8((nint)data->pMessageIdName);
        var message = data == null ? null : Marshal.PtrToStringUTF8((nint)data->pMessage);
        Console.Out.WriteLine($"validation: {severity} {id}: {message}");
        return 0;
    }

    private void CreateMessenger()
    {
        if (Instance.CreateDebugUtilsMessengerEXT == null)
        {
            throw new CannotRunHereException("VK_EXT_debug_utils is not available");
        }

        var info = new VkDebugUtilsMessengerCreateInfoEXT
        {
            messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Warning | VkDebugUtilsMessageSeverityFlagsEXT.Error,
            messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance,
            pfnUserCallback = &OnValidationMessage,
        };
        VkDebugUtilsMessengerEXT messenger;
        Check(Instance.CreateDebugUtilsMessengerEXT(Instance.Instance, &info, null, &messenger), "vkCreateDebugUtilsMessengerEXT");
        _messenger = messenger;
    }

    private void PickPhysicalDevice()
    {
        uint count = 0;
        Check(Instance.EnumeratePhysicalDevices(Instance.Instance, &count, null), "vkEnumeratePhysicalDevices");
        if (count == 0)
        {
            throw new CannotRunHereException("no Vulkan device");
        }

        var devices = stackalloc VkPhysicalDevice[(int)count];
        Check(Instance.EnumeratePhysicalDevices(Instance.Instance, &count, devices), "vkEnumeratePhysicalDevices");

        // The first discrete GPU, or failing that the first device of any kind.
        var chosen = 0;
        VkPhysicalDeviceProperties properties;
        for (var i = 0; i < count; i++)
        {
            Instance.GetPhysicalDeviceProperties(devices[i], &properties);
            if (properties.deviceType == VkPhysicalDeviceType.DiscreteGpu)
            {
                chosen = i;
                break;
            }
        }

        PhysicalDevice = devices[chosen];
        Instance.GetPhysicalDeviceProperties(PhysicalDevice, &properties);
        DeviceName = Marshal.PtrToStringUTF8((nint)properties.deviceName) ?? "?";
    }
}
