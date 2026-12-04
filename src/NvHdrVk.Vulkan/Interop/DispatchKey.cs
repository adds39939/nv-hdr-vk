namespace NvHdrVk.Vulkan.Interop;

/// <summary>
/// The loader's dispatch key. Every dispatchable Vulkan handle (instance, physical device, device, queue, command
/// buffer) points at memory whose first word is a pointer to the loader's dispatch table for the instance or device it
/// belongs to, so two handles of the same device have the same key. That is how a layer finds its own state from
/// whatever handle a call is given, without a map of every queue and command buffer.
/// </summary>
public static unsafe class DispatchKey
{
    /// <summary>The key of a dispatchable handle, or 0 for a null handle.</summary>
    public static nint Of(nint dispatchableHandle) => dispatchableHandle == 0 ? 0 : *(nint*)dispatchableHandle;
}
