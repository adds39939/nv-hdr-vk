using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Dispatch;

/// <summary>
/// The instance-level functions the libraries call, as pointers into the chain below. A pointer is null when the chain
/// does not provide the function (its extension was not enabled); callers that depend on an extension check first.
/// </summary>
public sealed unsafe class InstanceDispatch
{
    public InstanceDispatch(VkInstance instance, ProcAddr next)
    {
        Instance = instance;
        DestroyInstance = (delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void>)next.Get("vkDestroyInstance"u8);
        EnumeratePhysicalDevices = (delegate* unmanaged<VkInstance, uint*, VkPhysicalDevice*, VkResult>)next.Get("vkEnumeratePhysicalDevices"u8);
        GetPhysicalDeviceProperties = (delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceProperties*, void>)next.Get("vkGetPhysicalDeviceProperties"u8);
        GetPhysicalDeviceQueueFamilyProperties = (delegate* unmanaged<VkPhysicalDevice, uint*, VkQueueFamilyProperties*, void>)next.Get("vkGetPhysicalDeviceQueueFamilyProperties"u8);
        GetPhysicalDeviceMemoryProperties = (delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceMemoryProperties*, void>)next.Get("vkGetPhysicalDeviceMemoryProperties"u8);
        EnumerateDeviceExtensionProperties = (delegate* unmanaged<VkPhysicalDevice, byte*, uint*, VkExtensionProperties*, VkResult>)next.Get("vkEnumerateDeviceExtensionProperties"u8);
        CreateDevice = (delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult>)next.Get("vkCreateDevice"u8);
        GetDeviceProcAddr = (delegate* unmanaged<nint, byte*, nint>)next.Get("vkGetDeviceProcAddr"u8);
        DestroySurfaceKHR = (delegate* unmanaged<VkInstance, VkSurfaceKHR, VkAllocationCallbacks*, void>)next.Get("vkDestroySurfaceKHR"u8);
        GetPhysicalDeviceSurfaceSupportKHR = (delegate* unmanaged<VkPhysicalDevice, uint, VkSurfaceKHR, VkBool32*, VkResult>)next.Get("vkGetPhysicalDeviceSurfaceSupportKHR"u8);
        GetPhysicalDeviceSurfaceCapabilitiesKHR = (delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, VkSurfaceCapabilitiesKHR*, VkResult>)next.Get("vkGetPhysicalDeviceSurfaceCapabilitiesKHR"u8);
        GetPhysicalDeviceSurfaceFormatsKHR = (delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, uint*, VkSurfaceFormatKHR*, VkResult>)next.Get("vkGetPhysicalDeviceSurfaceFormatsKHR"u8);
        GetPhysicalDeviceSurfacePresentModesKHR = (delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, uint*, VkPresentModeKHR*, VkResult>)next.Get("vkGetPhysicalDeviceSurfacePresentModesKHR"u8);
        CreateDebugUtilsMessengerEXT = (delegate* unmanaged<VkInstance, VkDebugUtilsMessengerCreateInfoEXT*, VkAllocationCallbacks*, VkDebugUtilsMessengerEXT*, VkResult>)next.Get("vkCreateDebugUtilsMessengerEXT"u8);
        DestroyDebugUtilsMessengerEXT = (delegate* unmanaged<VkInstance, VkDebugUtilsMessengerEXT, VkAllocationCallbacks*, void>)next.Get("vkDestroyDebugUtilsMessengerEXT"u8);

        // What deciding about a swapchain needs.
        GetPhysicalDeviceFeatures = (delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceFeatures*, void>)next.Get("vkGetPhysicalDeviceFeatures"u8);
        GetPhysicalDeviceFormatProperties = (delegate* unmanaged<VkPhysicalDevice, VkFormat, VkFormatProperties*, void>)next.Get("vkGetPhysicalDeviceFormatProperties"u8);
        GetPhysicalDeviceImageFormatProperties = (delegate* unmanaged<VkPhysicalDevice, VkFormat, VkImageType, VkImageTiling, VkImageUsageFlags, VkImageCreateFlags, VkImageFormatProperties*, VkResult>)next.Get("vkGetPhysicalDeviceImageFormatProperties"u8);
        GetPhysicalDeviceSurfaceFormats2KHR = (delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceSurfaceInfo2KHR*, uint*, VkSurfaceFormat2KHR*, VkResult>)next.Get("vkGetPhysicalDeviceSurfaceFormats2KHR"u8);
        GetPhysicalDeviceSurfaceCapabilities2KHR = (delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceSurfaceInfo2KHR*, VkSurfaceCapabilities2KHR*, VkResult>)next.Get("vkGetPhysicalDeviceSurfaceCapabilities2KHR"u8);
        CreateWaylandSurfaceKHR = (delegate* unmanaged<VkInstance, VkWaylandSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)next.Get("vkCreateWaylandSurfaceKHR"u8);
        CreateXcbSurfaceKHR = (delegate* unmanaged<VkInstance, VkXcbSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)next.Get("vkCreateXcbSurfaceKHR"u8);
        CreateXlibSurfaceKHR = (delegate* unmanaged<VkInstance, VkXlibSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult>)next.Get("vkCreateXlibSurfaceKHR"u8);
    }

    public VkInstance Instance { get; }

#pragma warning disable CA1051 // Function pointers are called as fields; a property would copy nothing useful.
    public readonly delegate* unmanaged<VkInstance, VkAllocationCallbacks*, void> DestroyInstance;
    public readonly delegate* unmanaged<VkInstance, uint*, VkPhysicalDevice*, VkResult> EnumeratePhysicalDevices;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceProperties*, void> GetPhysicalDeviceProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, uint*, VkQueueFamilyProperties*, void> GetPhysicalDeviceQueueFamilyProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceMemoryProperties*, void> GetPhysicalDeviceMemoryProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, byte*, uint*, VkExtensionProperties*, VkResult> EnumerateDeviceExtensionProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkDeviceCreateInfo*, VkAllocationCallbacks*, VkDevice*, VkResult> CreateDevice;
    public readonly delegate* unmanaged<nint, byte*, nint> GetDeviceProcAddr;
    public readonly delegate* unmanaged<VkInstance, VkSurfaceKHR, VkAllocationCallbacks*, void> DestroySurfaceKHR;
    public readonly delegate* unmanaged<VkPhysicalDevice, uint, VkSurfaceKHR, VkBool32*, VkResult> GetPhysicalDeviceSurfaceSupportKHR;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, VkSurfaceCapabilitiesKHR*, VkResult> GetPhysicalDeviceSurfaceCapabilitiesKHR;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, uint*, VkSurfaceFormatKHR*, VkResult> GetPhysicalDeviceSurfaceFormatsKHR;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkSurfaceKHR, uint*, VkPresentModeKHR*, VkResult> GetPhysicalDeviceSurfacePresentModesKHR;
    public readonly delegate* unmanaged<VkInstance, VkDebugUtilsMessengerCreateInfoEXT*, VkAllocationCallbacks*, VkDebugUtilsMessengerEXT*, VkResult> CreateDebugUtilsMessengerEXT;
    public readonly delegate* unmanaged<VkInstance, VkDebugUtilsMessengerEXT, VkAllocationCallbacks*, void> DestroyDebugUtilsMessengerEXT;

    public readonly delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceFeatures*, void> GetPhysicalDeviceFeatures;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkFormat, VkFormatProperties*, void> GetPhysicalDeviceFormatProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkFormat, VkImageType, VkImageTiling, VkImageUsageFlags, VkImageCreateFlags, VkImageFormatProperties*, VkResult> GetPhysicalDeviceImageFormatProperties;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceSurfaceInfo2KHR*, uint*, VkSurfaceFormat2KHR*, VkResult> GetPhysicalDeviceSurfaceFormats2KHR;
    public readonly delegate* unmanaged<VkPhysicalDevice, VkPhysicalDeviceSurfaceInfo2KHR*, VkSurfaceCapabilities2KHR*, VkResult> GetPhysicalDeviceSurfaceCapabilities2KHR;
    public readonly delegate* unmanaged<VkInstance, VkWaylandSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult> CreateWaylandSurfaceKHR;
    public readonly delegate* unmanaged<VkInstance, VkXcbSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult> CreateXcbSurfaceKHR;
    public readonly delegate* unmanaged<VkInstance, VkXlibSurfaceCreateInfoKHR*, VkAllocationCallbacks*, VkSurfaceKHR*, VkResult> CreateXlibSurfaceKHR;
#pragma warning restore CA1051
}
