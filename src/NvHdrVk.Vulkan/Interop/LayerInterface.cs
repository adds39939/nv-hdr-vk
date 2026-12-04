using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Interop;

/// <summary>
/// The loader-to-layer interface from <c>vulkan/vk_layer.h</c>: the structures the loader passes a layer when it
/// negotiates and when an instance or device is created. Vortice.Vulkan has no bindings for these (an application never
/// sees them), so they are declared here; a test checks their sizes and offsets against the header's.
/// </summary>
public static class LayerInterface
{
    /// <summary><c>CURRENT_LOADER_LAYER_INTERFACE_VERSION</c>.</summary>
    public const uint CurrentInterfaceVersion = 2;

    /// <summary><c>VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO</c>.</summary>
    public const VkStructureType LoaderInstanceCreateInfo = (VkStructureType)47;

    /// <summary><c>VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO</c>.</summary>
    public const VkStructureType LoaderDeviceCreateInfo = (VkStructureType)48;
}

/// <summary><c>VkNegotiateLayerStructType</c>.</summary>
public enum NegotiateLayerStructType
{
    Uninitialized = 0,
    InterfaceStruct = 1,
}

/// <summary><c>VkLayerFunction</c>: which member of the chain info's union is in use.</summary>
public enum LayerFunction
{
    LinkInfo = 0,
    LoaderDataCallback = 1,
    LoaderLayerCreateDeviceCallback = 2,
    LoaderFeatures = 3,
}

/// <summary><c>VkNegotiateLayerInterface</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NegotiateLayerInterface
{
    public NegotiateLayerStructType SType;
    public void* PNext;
    public uint LoaderLayerInterfaceVersion;
    public delegate* unmanaged<nint, byte*, nint> GetInstanceProcAddr;
    public delegate* unmanaged<nint, byte*, nint> GetDeviceProcAddr;
    public delegate* unmanaged<nint, byte*, nint> GetPhysicalDeviceProcAddr;
}

/// <summary><c>VkLayerInstanceLink</c>: one link of the chain below this layer.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LayerInstanceLink
{
    public LayerInstanceLink* PNext;
    public delegate* unmanaged<nint, byte*, nint> NextGetInstanceProcAddr;
    public delegate* unmanaged<nint, byte*, nint> NextGetPhysicalDeviceProcAddr;
}

/// <summary>
/// <c>VkLayerInstanceCreateInfo</c>, found in <c>VkInstanceCreateInfo.pNext</c>. The union's first member is all a layer
/// that only links itself in needs; the union is two pointers wide.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LayerInstanceCreateInfo
{
    public VkStructureType SType;
    public void* PNext;
    public LayerFunction Function;

    /// <summary><c>u.pLayerInfo</c>, valid when <see cref="Function"/> is <see cref="LayerFunction.LinkInfo"/>.</summary>
    public LayerInstanceLink* LayerInfo;

    /// <summary>The rest of the union (<c>u.layerDevice.pfnLayerDestroyDevice</c>).</summary>
    public void* UnionSecond;
}

/// <summary><c>VkLayerDeviceLink</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LayerDeviceLink
{
    public LayerDeviceLink* PNext;
    public delegate* unmanaged<nint, byte*, nint> NextGetInstanceProcAddr;
    public delegate* unmanaged<nint, byte*, nint> NextGetDeviceProcAddr;
}

/// <summary><c>VkLayerDeviceCreateInfo</c>, found in <c>VkDeviceCreateInfo.pNext</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LayerDeviceCreateInfo
{
    public VkStructureType SType;
    public void* PNext;
    public LayerFunction Function;

    /// <summary><c>u.pLayerInfo</c>, valid when <see cref="Function"/> is <see cref="LayerFunction.LinkInfo"/>.</summary>
    public LayerDeviceLink* LayerInfo;
}

/// <summary>The head every Vulkan structure with an <c>sType</c> shares: for walking a <c>pNext</c> chain.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ChainHeader
{
    public VkStructureType SType;
    public ChainHeader* PNext;
}
