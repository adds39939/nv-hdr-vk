using System.Runtime.InteropServices;
using NvVkCommon.Input;
using NvVkCommon.Overlay;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// The instance-level functions about surfaces that the layer takes: creation and destruction, to know which window
/// system a surface is on and to keep the game's connection to it, on which its keyboard is heard for the hotkeys.
/// <para>
/// What a surface says it offers is not touched. The layer turns <c>VK_EXT_swapchain_colorspace</c> on for instances
/// whose game did not, and hiding the colour spaces that brings was considered and measured: NVIDIA's driver lists the
/// HDR colour spaces whether the extension is on or not (30 formats either way on this project's desktop), so hiding
/// them would have taken away what the game sees without the layer.
/// </para>
/// </summary>
internal static unsafe class SurfaceHooks
{
    [UnmanagedCallersOnly]
    public static VkResult CreateWaylandSurface(VkInstance instance, VkWaylandSurfaceCreateInfoKHR* createInfo, VkAllocationCallbacks* allocator, VkSurfaceKHR* surface)
    {
        var state = LayerState.Instances.Find(DispatchKey.Of(instance.Handle));
        if (state is null || state.Dispatch.CreateWaylandSurfaceKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        var result = state.Dispatch.CreateWaylandSurfaceKHR(instance, createInfo, allocator, surface);

        // { sType, pNext, flags, wl_display*, wl_surface* }
        var info = (PointerSurfaceCreateInfo*)createInfo;
        Remember(state, result, surface, WindowSystem.Wayland, info == null ? 0 : info->Display, info == null ? 0 : info->Window);
        return result;
    }

    [UnmanagedCallersOnly]
    public static VkResult CreateXcbSurface(VkInstance instance, VkXcbSurfaceCreateInfoKHR* createInfo, VkAllocationCallbacks* allocator, VkSurfaceKHR* surface)
    {
        var state = LayerState.Instances.Find(DispatchKey.Of(instance.Handle));
        if (state is null || state.Dispatch.CreateXcbSurfaceKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        var result = state.Dispatch.CreateXcbSurfaceKHR(instance, createInfo, allocator, surface);

        // { sType, pNext, flags, xcb_connection_t*, xcb_window_t }: the window is 32 bits.
        var info = (PointerSurfaceCreateInfo*)createInfo;
        Remember(state, result, surface, WindowSystem.Xcb, info == null ? 0 : info->Display, info == null ? 0 : (nint)(uint)info->Window);
        return result;
    }

    [UnmanagedCallersOnly]
    public static VkResult CreateXlibSurface(VkInstance instance, VkXlibSurfaceCreateInfoKHR* createInfo, VkAllocationCallbacks* allocator, VkSurfaceKHR* surface)
    {
        var state = LayerState.Instances.Find(DispatchKey.Of(instance.Handle));
        if (state is null || state.Dispatch.CreateXlibSurfaceKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        var result = state.Dispatch.CreateXlibSurfaceKHR(instance, createInfo, allocator, surface);

        // { sType, pNext, flags, Display*, Window }: the window is an unsigned long.
        var info = (PointerSurfaceCreateInfo*)createInfo;
        Remember(state, result, surface, WindowSystem.Xlib, info == null ? 0 : info->Display, info == null ? 0 : info->Window);
        return result;
    }

    [UnmanagedCallersOnly]
    public static void DestroySurface(VkInstance instance, VkSurfaceKHR surface, VkAllocationCallbacks* allocator)
    {
        var state = LayerState.Instances.Find(DispatchKey.Of(instance.Handle));
        if (state is null || state.Dispatch.DestroySurfaceKHR == null)
        {
            return;
        }

        try
        {
            if (surface.Handle != 0 && state.Surfaces.Count != 0 && state.Surfaces.Remove((nint)surface.Handle) is { } gone)
            {
                // Before the surface, and so before the display the game may close next.
                LayerControl.OnSurfaceDestroyed(gone);
            }
        }
#pragma warning disable CA1031 // Nothing is thrown into native code; the surface is destroyed whatever happened here.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        state.Dispatch.DestroySurfaceKHR(instance, surface, allocator);
    }

    private static void Remember(InstanceState state, VkResult result, VkSurfaceKHR* surface, WindowSystem kind, nint display, nint window)
    {
        if (result != VkResult.Success || surface == null || surface->Handle == 0)
        {
            return;
        }

        try
        {
            state.Surfaces.Add((nint)surface->Handle, new GameSurface(kind, display, window));
        }
#pragma warning disable CA1031 // The surface exists whether or not the layer could note it down.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>The three window systems' create infos all start alike: a pointer to the connection, then the window.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PointerSurfaceCreateInfo
    {
        public VkStructureType SType;
        public void* PNext;
        public uint Flags;
        public nint Display;
        public nint Window;
    }
}
