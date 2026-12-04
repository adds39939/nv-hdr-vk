using System.Runtime.InteropServices;

namespace NvHdrVk.Input.Interop;

/// <summary>
/// libxcb (<c>libxcb.so.1</c>), for <see cref="X11Keyboard"/>'s own connection: the functions it uses, as function
/// pointers. Unlike libwayland this need not be the game's instance, because nothing of the game's is handed to it;
/// it is loaded if the game has not loaded it already. Every function used has been in libxcb since 1.6 (<c>xcb_discard_reply</c>; the others since 1.2); any symbol
/// missing means no listener.
/// <para>
/// The request functions return their cookie, a structure of one <c>unsigned int</c> (the request's sequence
/// number), by value: in the C calling conventions of x86-64 and arm64 that is returned exactly as the integer is.
/// </para>
/// </summary>
internal sealed unsafe class Xcb
{
    private static readonly Lock Gate = new();
    private static Xcb? _loaded;

#pragma warning disable CA1051 // Function pointers, as in WaylandClient.
    /// <summary><c>xcb_connection_t *xcb_connect(const char *displayname, int *screenp)</c>. Never null: ask <see cref="ConnectionHasError"/>.</summary>
    public readonly delegate* unmanaged<byte*, int*, void*> Connect;

    /// <summary><c>void xcb_disconnect(xcb_connection_t *)</c></summary>
    public readonly delegate* unmanaged<void*, void> Disconnect;

    /// <summary><c>int xcb_connection_has_error(xcb_connection_t *)</c>. Reads a field: no input or output.</summary>
    public readonly delegate* unmanaged<void*, int> ConnectionHasError;

    /// <summary><c>int xcb_flush(xcb_connection_t *)</c></summary>
    public readonly delegate* unmanaged<void*, int> Flush;

    /// <summary><c>xcb_query_keymap_cookie_t xcb_query_keymap(xcb_connection_t *)</c></summary>
    public readonly delegate* unmanaged<void*, uint> QueryKeymap;

    /// <summary><c>xcb_get_input_focus_cookie_t xcb_get_input_focus(xcb_connection_t *)</c></summary>
    public readonly delegate* unmanaged<void*, uint> GetInputFocus;

    /// <summary><c>xcb_query_tree_cookie_t xcb_query_tree(xcb_connection_t *, xcb_window_t)</c></summary>
    public readonly delegate* unmanaged<void*, uint, uint> QueryTree;

    /// <summary><c>xcb_query_pointer_cookie_t xcb_query_pointer(xcb_connection_t *, xcb_window_t)</c></summary>
    public readonly delegate* unmanaged<void*, uint, uint> QueryPointer;

    /// <summary>
    /// <c>int xcb_poll_for_reply(xcb_connection_t *, unsigned int request, void **reply, xcb_generic_error_t
    /// **error)</c>: nonzero when the request is answered (a reply, an error, or neither when the connection broke),
    /// zero when it is not yet. Reads what the socket has without waiting.
    /// </summary>
    public readonly delegate* unmanaged<void*, uint, void**, void**, int> PollForReply;

    /// <summary><c>xcb_generic_event_t *xcb_poll_for_queued_event(xcb_connection_t *)</c>: an event already read, or null.</summary>
    public readonly delegate* unmanaged<void*, void*> PollForQueuedEvent;

    /// <summary><c>void xcb_discard_reply(xcb_connection_t *, unsigned int sequence)</c></summary>
    public readonly delegate* unmanaged<void*, uint, void> DiscardReply;
#pragma warning restore CA1051

    private bool _complete = true;

    private Xcb(nint library)
    {
        Connect = (delegate* unmanaged<byte*, int*, void*>)Export(library, "xcb_connect");
        Disconnect = (delegate* unmanaged<void*, void>)Export(library, "xcb_disconnect");
        ConnectionHasError = (delegate* unmanaged<void*, int>)Export(library, "xcb_connection_has_error");
        Flush = (delegate* unmanaged<void*, int>)Export(library, "xcb_flush");
        QueryKeymap = (delegate* unmanaged<void*, uint>)Export(library, "xcb_query_keymap");
        GetInputFocus = (delegate* unmanaged<void*, uint>)Export(library, "xcb_get_input_focus");
        QueryTree = (delegate* unmanaged<void*, uint, uint>)Export(library, "xcb_query_tree");
        QueryPointer = (delegate* unmanaged<void*, uint, uint>)Export(library, "xcb_query_pointer");
        PollForReply = (delegate* unmanaged<void*, uint, void**, void**, int>)Export(library, "xcb_poll_for_reply");
        PollForQueuedEvent = (delegate* unmanaged<void*, void*>)Export(library, "xcb_poll_for_queued_event");
        DiscardReply = (delegate* unmanaged<void*, uint, void>)Export(library, "xcb_discard_reply");
    }

    /// <summary>libxcb, or null: not Linux, not installed, or without one of the functions.</summary>
    public static Xcb? TryGet()
    {
        if (Volatile.Read(ref _loaded) is { } loaded)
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
                if (!NativeLibrary.TryLoad("libxcb.so.1", out var library))
                {
                    return null;
                }

                var xcb = new Xcb(library);
                if (!xcb._complete)
                {
                    return null;
                }

                Volatile.Write(ref _loaded, xcb);
            }

            return _loaded;
        }
    }

    private nint Export(nint library, string name)
    {
        if (NativeLibrary.TryGetExport(library, name, out var address) && address != 0)
        {
            return address;
        }

        _complete = false;
        return 0;
    }
}
