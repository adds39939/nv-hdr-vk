using System.Runtime.InteropServices;
using NvHdrVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// The system's Vulkan loader, for an ordinary application: where the first <c>vkGetInstanceProcAddr</c> comes from.
/// A layer never uses this (it is handed the next link of its chain instead); the test host and any application that
/// embeds the pipeline do.
/// </summary>
public sealed unsafe class VulkanLibrary
{
    private readonly delegate* unmanaged<nint, byte*, nint> _getInstanceProcAddr;

    private VulkanLibrary(nint getInstanceProcAddr)
    {
        _getInstanceProcAddr = (delegate* unmanaged<nint, byte*, nint>)getInstanceProcAddr;
        var global = new ProcAddr(_getInstanceProcAddr, 0);
        CreateInstance = (delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult>)global.Get("vkCreateInstance"u8);
        EnumerateInstanceExtensionProperties = (delegate* unmanaged<byte*, uint*, VkExtensionProperties*, VkResult>)global.Get("vkEnumerateInstanceExtensionProperties"u8);
        EnumerateInstanceLayerProperties = (delegate* unmanaged<uint*, VkLayerProperties*, VkResult>)global.Get("vkEnumerateInstanceLayerProperties"u8);
    }

    /// <summary>Opens the loader (<c>libvulkan.so.1</c>, <c>vulkan-1.dll</c>). Null when there is none.</summary>
    public static VulkanLibrary? TryLoad()
    {
        var name = OperatingSystem.IsWindows() ? "vulkan-1.dll" : "libvulkan.so.1";
        if (!NativeLibrary.TryLoad(name, out var library)
            || !NativeLibrary.TryGetExport(library, "vkGetInstanceProcAddr", out var getInstanceProcAddr))
        {
            return null;
        }

        var loaded = new VulkanLibrary(getInstanceProcAddr);
        return loaded.CreateInstance == null ? null : loaded;
    }

    /// <summary>The functions of an instance created with <see cref="CreateInstance"/>.</summary>
    public InstanceDispatch Instance(VkInstance instance) => new(instance, new ProcAddr(_getInstanceProcAddr, instance.Handle));

    /// <summary>The functions of a device, through the instance's <c>vkGetDeviceProcAddr</c>.</summary>
    public static DeviceDispatch Device(InstanceDispatch instance, VkDevice device)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return new DeviceDispatch(device, new ProcAddr(instance.GetDeviceProcAddr, device.Handle));
    }

#pragma warning disable CA1051
    public readonly delegate* unmanaged<VkInstanceCreateInfo*, VkAllocationCallbacks*, VkInstance*, VkResult> CreateInstance;
    public readonly delegate* unmanaged<byte*, uint*, VkExtensionProperties*, VkResult> EnumerateInstanceExtensionProperties;
    public readonly delegate* unmanaged<uint*, VkLayerProperties*, VkResult> EnumerateInstanceLayerProperties;
#pragma warning restore CA1051
}
