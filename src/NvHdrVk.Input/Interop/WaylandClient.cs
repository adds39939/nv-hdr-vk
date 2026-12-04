using System.Runtime.InteropServices;

namespace NvHdrVk.Input.Interop;

/// <summary><c>struct wl_interface</c> (wayland-util.h): what libwayland knows of one protocol interface.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlInterface
{
    public byte* Name;
    public int Version;
    public int MethodCount;
    public void* Methods;
    public int EventCount;
    public void* Events;
}

/// <summary>One message of an interface, as libwayland's <c>struct wl_message</c> (wayland-util.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlMessage
{
    public byte* Name;
    public byte* Signature;
    public WlInterface** Types;
}

/// <summary>
/// Descriptions of protocols that libwayland-client does not carry, made by hand as wayland-scanner would make them.
/// A request's number is its place, so every request up to the last one sent is described. Never freed.
/// </summary>
internal static unsafe class WaylandProtocol
{
    /// <summary>The most arguments a message described here has (the colour manager's primaries: eight).</summary>
    public const int MostArguments = 8;

    /// <summary>An interface of version 1 with room for its messages.</summary>
    public static WlInterface* Interface(ReadOnlySpan<byte> name, int methods, int events)
    {
        var made = (WlInterface*)NativeMemory.AllocZeroed((nuint)sizeof(WlInterface));
        made->Name = Text(name);
        made->Version = 1;
        made->MethodCount = methods;
        made->Methods = methods == 0 ? null : NativeMemory.AllocZeroed((nuint)methods, (nuint)sizeof(WlMessage));
        made->EventCount = events;
        made->Events = events == 0 ? null : NativeMemory.AllocZeroed((nuint)events, (nuint)sizeof(WlMessage));
        return made;
    }

    /// <summary>A message, and the interfaces of its first arguments that are objects (null for one that is not, or any).</summary>
    public static void Message(void* messages, int index, ReadOnlySpan<byte> name, ReadOnlySpan<byte> signature, WlInterface* first = null, WlInterface* second = null, WlInterface* third = null)
    {
        var message = (WlMessage*)messages + index;
        message->Name = Text(name);
        message->Signature = Text(signature);
        message->Types = (WlInterface**)NativeMemory.AllocZeroed(MostArguments, (nuint)sizeof(void*));
        message->Types[0] = first;
        message->Types[1] = second;
        message->Types[2] = third;
    }

    /// <summary>A copy of a text that ends in a zero, where the library can keep a pointer to it.</summary>
    public static byte* Text(ReadOnlySpan<byte> zeroEnded)
    {
        var copy = (byte*)NativeMemory.Alloc((nuint)zeroEnded.Length);
        zeroEnded.CopyTo(new Span<byte>(copy, zeroEnded.Length));
        return copy;
    }
}

/// <summary><c>union wl_argument</c> (wayland-util.h): one argument of a request, whatever its type.</summary>
[StructLayout(LayoutKind.Explicit, Size = 8)]
internal unsafe struct WlArgument
{
    [FieldOffset(0)]
    public int Int;

    [FieldOffset(0)]
    public uint UInt;

    [FieldOffset(0)]
    public byte* String;

    /// <summary>An object, or null where the request makes one (<c>new_id</c>): libwayland fills that in.</summary>
    [FieldOffset(0)]
    public void* Object;
}

/// <summary><c>struct wl_array</c> (wayland-util.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlArray
{
    public nuint Size;
    public nuint Allocated;
    public void* Data;
}

/// <summary>
/// libwayland-client as the game has it loaded: the functions and protocol descriptions <see cref="WaylandKeyboard"/>
/// uses, as function pointers.
/// <para>
/// It has to be the very instance that made the game's <c>wl_display</c>: a display is a structure private to the
/// library that created it. So the library is not loaded here, only found (<see cref="LoadedLibrary"/>), by its
/// soname <c>libwayland-client.so.0</c>, and <see cref="Owns"/> then checks the display against it. A game that
/// carries a private copy under another name, or has the library linked in, gets no listener.
/// </para>
/// <para>
/// The oldest libwayland this works with is 1.20 (January 2022), for <c>wl_proxy_marshal_array_flags</c>: the one
/// way to send a request that is not a C variadic function, which a function pointer here cannot call correctly, and
/// that destroys the proxy in the same step as its destructor request. Everything else used is older
/// (<c>wl_proxy_create_wrapper</c> is 1.11). Any symbol missing means no
/// listener.
/// </para>
/// </summary>
internal sealed unsafe class WaylandClient
{
    /// <summary><c>WL_MARSHAL_FLAG_DESTROY</c>: the request is the proxy's destructor; destroy the proxy with it.</summary>
    public const uint MarshalDestroy = 1;

    private static readonly Lock Gate = new();
    private static WaylandClient? _loaded;

#pragma warning disable CA1051 // Function pointers, read on every poll: fields, as in NvHdrVk.Vulkan's dispatch tables.
    /// <summary><c>struct wl_event_queue *wl_display_create_queue(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, void*> DisplayCreateQueue;

    /// <summary><c>void wl_event_queue_destroy(struct wl_event_queue *)</c></summary>
    public readonly delegate* unmanaged<void*, void> EventQueueDestroy;

    /// <summary><c>int wl_display_dispatch_queue_pending(struct wl_display *, struct wl_event_queue *)</c></summary>
    public readonly delegate* unmanaged<void*, void*, int> DisplayDispatchQueuePending;

    /// <summary><c>int wl_display_flush(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, int> DisplayFlush;

    /// <summary><c>void *wl_proxy_create_wrapper(void *proxy)</c></summary>
    public readonly delegate* unmanaged<void*, void*> ProxyCreateWrapper;

    /// <summary><c>void wl_proxy_wrapper_destroy(void *wrapper)</c></summary>
    public readonly delegate* unmanaged<void*, void> ProxyWrapperDestroy;

    /// <summary><c>void wl_proxy_set_queue(struct wl_proxy *, struct wl_event_queue *)</c></summary>
    public readonly delegate* unmanaged<void*, void*, void> ProxySetQueue;

    /// <summary><c>uint32_t wl_proxy_get_version(struct wl_proxy *)</c></summary>
    public readonly delegate* unmanaged<void*, uint> ProxyGetVersion;

    /// <summary><c>uint32_t wl_proxy_get_id(struct wl_proxy *)</c></summary>
    public readonly delegate* unmanaged<void*, uint> ProxyGetId;

    /// <summary><c>int wl_proxy_add_listener(struct wl_proxy *, void (**implementation)(void), void *data)</c></summary>
    public readonly delegate* unmanaged<void*, void**, void*, int> ProxyAddListener;

    /// <summary><c>void wl_proxy_destroy(struct wl_proxy *)</c></summary>
    public readonly delegate* unmanaged<void*, void> ProxyDestroy;

    /// <summary>
    /// <c>struct wl_proxy *wl_proxy_marshal_array_flags(struct wl_proxy *, uint32_t opcode, const struct wl_interface
    /// *interface, uint32_t version, uint32_t flags, union wl_argument *args)</c>
    /// </summary>
    public readonly delegate* unmanaged<void*, uint, WlInterface*, uint, uint, WlArgument*, void*> ProxyMarshalArrayFlags;

    /// <summary><c>struct wl_display *wl_display_connect_to_fd(int)</c>: a connection of the capture's own (<see cref="WaylandMenuCapture"/>).</summary>
    public readonly delegate* unmanaged<int, void*> DisplayConnectToFd;

    /// <summary><c>void wl_display_disconnect(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, void> DisplayDisconnect;

    /// <summary><c>int wl_display_prepare_read(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, int> DisplayPrepareRead;

    /// <summary><c>int wl_display_read_events(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, int> DisplayReadEvents;

    /// <summary><c>void wl_display_cancel_read(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, void> DisplayCancelRead;

    /// <summary><c>int wl_display_dispatch_pending(struct wl_display *)</c></summary>
    public readonly delegate* unmanaged<void*, int> DisplayDispatchPending;

    public readonly WlInterface* RegistryInterface;
    public readonly WlInterface* SeatInterface;
    public readonly WlInterface* KeyboardInterface;
    public readonly WlInterface* PointerInterface;
    public readonly WlInterface* CallbackInterface;
    public readonly WlInterface* CompositorInterface;
    public readonly WlInterface* SurfaceInterface;
    public readonly WlInterface* ShmInterface;
    public readonly WlInterface* ShmPoolInterface;
    public readonly WlInterface* BufferInterface;
#pragma warning restore CA1051

    private readonly void* _displayInterface;
    private readonly void* _displayInterfaceOfProgram;
    private bool _complete = true;

    private WaylandClient(nint library)
    {
        DisplayCreateQueue = (delegate* unmanaged<void*, void*>)Export(library, "wl_display_create_queue");
        EventQueueDestroy = (delegate* unmanaged<void*, void>)Export(library, "wl_event_queue_destroy");
        DisplayDispatchQueuePending = (delegate* unmanaged<void*, void*, int>)Export(library, "wl_display_dispatch_queue_pending");
        DisplayFlush = (delegate* unmanaged<void*, int>)Export(library, "wl_display_flush");
        ProxyCreateWrapper = (delegate* unmanaged<void*, void*>)Export(library, "wl_proxy_create_wrapper");
        ProxyWrapperDestroy = (delegate* unmanaged<void*, void>)Export(library, "wl_proxy_wrapper_destroy");
        ProxySetQueue = (delegate* unmanaged<void*, void*, void>)Export(library, "wl_proxy_set_queue");
        ProxyGetVersion = (delegate* unmanaged<void*, uint>)Export(library, "wl_proxy_get_version");
        ProxyGetId = (delegate* unmanaged<void*, uint>)Export(library, "wl_proxy_get_id");
        ProxyAddListener = (delegate* unmanaged<void*, void**, void*, int>)Export(library, "wl_proxy_add_listener");
        ProxyDestroy = (delegate* unmanaged<void*, void>)Export(library, "wl_proxy_destroy");
        ProxyMarshalArrayFlags = (delegate* unmanaged<void*, uint, WlInterface*, uint, uint, WlArgument*, void*>)Export(library, "wl_proxy_marshal_array_flags");
        RegistryInterface = (WlInterface*)Export(library, "wl_registry_interface");
        SeatInterface = (WlInterface*)Export(library, "wl_seat_interface");
        KeyboardInterface = (WlInterface*)Export(library, "wl_keyboard_interface");
        PointerInterface = (WlInterface*)Export(library, "wl_pointer_interface");
        DisplayConnectToFd = (delegate* unmanaged<int, void*>)Export(library, "wl_display_connect_to_fd");
        DisplayDisconnect = (delegate* unmanaged<void*, void>)Export(library, "wl_display_disconnect");
        DisplayPrepareRead = (delegate* unmanaged<void*, int>)Export(library, "wl_display_prepare_read");
        DisplayReadEvents = (delegate* unmanaged<void*, int>)Export(library, "wl_display_read_events");
        DisplayCancelRead = (delegate* unmanaged<void*, void>)Export(library, "wl_display_cancel_read");
        DisplayDispatchPending = (delegate* unmanaged<void*, int>)Export(library, "wl_display_dispatch_pending");
        CallbackInterface = (WlInterface*)Export(library, "wl_callback_interface");
        CompositorInterface = (WlInterface*)Export(library, "wl_compositor_interface");
        SurfaceInterface = (WlInterface*)Export(library, "wl_surface_interface");
        ShmInterface = (WlInterface*)Export(library, "wl_shm_interface");
        ShmPoolInterface = (WlInterface*)Export(library, "wl_shm_pool_interface");
        BufferInterface = (WlInterface*)Export(library, "wl_buffer_interface");
        _displayInterface = (void*)Export(library, "wl_display_interface");

        // A program that names wl_display_interface itself has a copy of it (a copy relocation), and it is that copy
        // the library then points its displays at: the same trap as environ, see the layer's NativeSpawn.
        _displayInterfaceOfProgram = NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "wl_display_interface", out var ofProgram)
            ? (void*)ofProgram
            : null;
    }

    /// <summary>The library, once a listener has been made with it. For the callbacks, which are handed nothing else.</summary>
    public static WaylandClient? Loaded => Volatile.Read(ref _loaded);

    /// <summary>
    /// The game's libwayland-client, or null: not Linux, not loaded in this process, or too old. Nothing is kept of
    /// a failure, so a later surface asks again.
    /// </summary>
    public static WaylandClient? TryGet()
    {
        if (Loaded is { } loaded)
        {
            return loaded;
        }

        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        lock (Gate)
        {
            if (_loaded is null)
            {
                var library = LoadedLibrary.Find("libwayland-client.so.0\0"u8);
                if (library == 0)
                {
                    return null;
                }

                var client = new WaylandClient(library);
                if (!client._complete)
                {
                    return null;
                }

                Volatile.Write(ref _loaded, client);
            }

            return _loaded;
        }
    }

    /// <summary>
    /// Whether this library made <paramref name="display"/>.
    /// <para>
    /// A <c>wl_display</c> begins with its <c>wl_proxy</c>, which begins with its <c>wl_object</c>, whose first member
    /// is the interface: the address of the <c>wl_display_interface</c> of the library that created it. That layout is
    /// private to libwayland but has been so since 1.0, and it is only read here to say no: a display of some other
    /// copy of the library fails the comparison and is left alone.
    /// </para>
    /// </summary>
    public bool Owns(void* display)
    {
        if (display == null)
        {
            return false;
        }

        var itsInterface = *(void**)display;
        return itsInterface != null && (itsInterface == _displayInterface || itsInterface == _displayInterfaceOfProgram);
    }

    private nint Export(nint library, string name)
    {
        if (NativeLibrary.TryGetExport(library, name, out var address) && address != 0)
        {
            return address;
        }

        // Not in this libwayland: too old, or not libwayland at all.
        _complete = false;
        return 0;
    }
}
