namespace NvHdrVk.Vulkan.Dispatch;

/// <summary>
/// One <c>vkGet*ProcAddr</c> and the handle to ask it with. All of the libraries' Vulkan calls go through tables filled
/// from one of these and never through the loader's global entry points: inside a layer that would re-enter the layer.
/// A layer passes the next link of its chain; an application passes the loader's own function.
/// </summary>
public readonly unsafe struct ProcAddr
{
    private readonly delegate* unmanaged<nint, byte*, nint> _get;
    private readonly nint _handle;

    public ProcAddr(delegate* unmanaged<nint, byte*, nint> getProcAddr, nint handle)
    {
        _get = getProcAddr;
        _handle = handle;
    }

    public bool IsNull => _get == null;

    /// <summary>The same function, asked with another handle: the instance or device once it exists.</summary>
    public ProcAddr For(nint handle) => new(_get, handle);

    /// <summary>
    /// The address of a function, or 0 when the chain below does not have it (an extension that is not enabled).
    /// <paramref name="name"/> is a <c>"vkFunction"u8</c> literal: the compiler stores those NUL-terminated.
    /// </summary>
    public nint Get(ReadOnlySpan<byte> name)
    {
        // An empty span pins to a null pointer, and the chain below would read through it.
        if (name.IsEmpty)
        {
            return 0;
        }

        fixed (byte* p = name)
        {
            return _get == null ? 0 : _get(_handle, p);
        }
    }

    /// <summary>
    /// The same for a name that came from a caller as a C string: it is passed on as it is, whatever it holds (an
    /// empty name included), so the chain below answers exactly what it would have answered the caller.
    /// </summary>
    public nint Get(byte* name) => _get == null || name == null ? 0 : _get(_handle, name);
}
