using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using NvHdrVk.Input.Interop;

namespace NvHdrVk.Input;

/// <summary>
/// The capture on Wayland: an overlay surface of the layer's own (<c>zwlr_layer_shell_v1</c>, the layer above
/// everything, over the whole display, with the keyboard to itself), on a connection of its own to the desktop.
/// <para>
/// A Vulkan layer cannot keep an event from the game on the game's own connection, but the desktop sends the keyboard
/// and the pointer to one surface at a time. This surface is transparent (a 1x1 buffer with nothing in it, stretched
/// over the display by <c>wp_viewporter</c>) and takes both from the moment it is shown: the game is told the keyboard
/// left (Wine lets go of every key and keeps its window in front) and the pointer left, which ends a lock of the
/// game's on it (KWin keeps a lock only for the active window). Destroying the surface gives them back: KWin
/// activates the game's window again.
/// </para>
/// <para>
/// The pointer is locked over the surface and hidden (<c>zwp_pointer_constraints_v1</c>, <c>wl_pointer.set_cursor</c>
/// with no surface), and how far the mouse moves is told by <c>zwp_relative_pointer_v1</c>: where the game's window
/// is on the display is not something a Wayland client is told, so the menu moves a cursor of its own by as much.
/// </para>
/// <para>
/// Asked to leave the game its keyboard (<see cref="MenuCapture.TakesKeyboard"/> false), the surface takes no keyboard
/// (<c>keyboard_interactivity</c> none) and the game's window stays the active one: the pointer is the surface's all
/// the same, being over it, and hidden, and its movement is told. It is not held in place then (KWin locks a pointer
/// for the active window only), so on a desktop of several displays it can be moved off this one.
/// </para>
/// <para>
/// The connection is this object's alone, so unlike <see cref="WaylandKeyboard"/> it is read here, at each poll,
/// without waiting: nobody else reads it. Nothing is waited for at all: the surface appears over the next few polls,
/// as the desktop answers. Every callback touches unmanaged memory only.
/// </para>
/// </summary>
public sealed unsafe class WaylandMenuCapture : MenuCapture
{
    private const uint DisplaySync = 0;
    private const uint DisplayGetRegistry = 1;
    private const uint RegistryBind = 0;
    private const uint CompositorCreateSurface = 0;
    private const uint SurfaceAttach = 1;
    private const uint SurfaceDamage = 2;
    private const uint SurfaceCommit = 6;
    private const uint ShmCreatePool = 0;
    private const uint PoolCreateBuffer = 0;
    private const uint PoolDestroy = 1;
    private const uint ShellGetLayerSurface = 0;
    private const uint LayerSetSize = 0;
    private const uint LayerSetAnchor = 1;
    private const uint LayerSetExclusiveZone = 2;
    private const uint LayerSetKeyboardInteractivity = 4;
    private const uint LayerAckConfigure = 6;
    private const uint ViewporterGetViewport = 1;
    private const uint ViewportSetDestination = 2;
    private const uint ConstraintsLockPointer = 1;
    private const uint RelativeManagerGetRelativePointer = 1;
    private const uint SeatGetPointer = 0;
    private const uint SeatGetKeyboard = 1;
    private const uint PointerSetCursor = 0;
    private const uint PointerRelease = 1;
    private const uint KeyboardRelease = 0;
    private const uint SeatRelease = 3;
    private const uint LockedDestroy = 0;
    private const uint RelativeDestroy = 0;

    /// <summary><c>zwlr_layer_shell_v1.layer.overlay</c>: above everything, full-screen windows included.</summary>
    private const uint LayerOverlay = 3;

    /// <summary>Anchored to the top, bottom, left and right: the whole display.</summary>
    private const uint AnchorAll = 15;

    /// <summary><c>keyboard_interactivity</c> exclusive: the surface has the keyboard to itself while it is shown.</summary>
    private const uint KeyboardExclusive = 1;

    /// <summary><c>keyboard_interactivity</c> none: the surface is never given the keyboard.</summary>
    private const uint KeyboardNone = 0;

    /// <summary><c>zwp_pointer_constraints_v1.lifetime.persistent</c>: locked again whenever the pointer is over it.</summary>
    private const uint LifetimePersistent = 2;

    private const uint ShmFormatArgb8888 = 0;
    private const uint CapabilityPointer = 1;
    private const uint CapabilityKeyboard = 2;
    private const uint KeyPressed = 1;
    private const uint ButtonLeft = 0x110;
    private const uint ButtonRight = 0x111;
    private const uint ButtonMiddle = 0x112;
    private const uint AxisVertical = 0;
    private const int AxisUnitsPerNotch = 15 * 256;

    /// <summary>The newest <c>wl_seat</c> spoken here: from version 8 the pointer has events this does not describe.</summary>
    private const uint SeatVersion = 5;

    private const int MostArguments = 8;

    private static readonly Lock TablesGate = new();
    private static WlInterface* _shellInterface;
    private static WlInterface* _layerInterface;
    private static WlInterface* _viewporterInterface;
    private static WlInterface* _viewportInterface;
    private static WlInterface* _constraintsInterface;
    private static WlInterface* _lockedInterface;
    private static WlInterface* _relativeManagerInterface;
    private static WlInterface* _relativeInterface;
    private static void** _registryListener;
    private static void** _syncListener;
    private static void** _seatListener;
    private static void** _keyboardListener;
    private static void** _pointerListener;
    private static void** _layerListener;
    private static void** _lockedListener;
    private static void** _relativeListener;

    private readonly WaylandClient _wl;
    private Capture* _capture;

    private WaylandMenuCapture(WaylandClient wl, Capture* capture, bool keyboard)
    {
        _wl = wl;
        _capture = capture;
        TakesKeyboard = keyboard;
    }

    public override CaptureState State
    {
        get
        {
            var capture = _capture;
            return capture == null || ForkCanary.InChild ? CaptureState.Lost
                : capture->Missing != 0 ? CaptureState.Unavailable
                : capture->Dead != 0 || capture->Closed != 0 ? CaptureState.Lost
                : capture->Attached != 0 ? CaptureState.Captured
                : CaptureState.Starting;
        }
    }

    /// <summary>The pointer is held in place over the surface (the desktop said <c>locked</c>).</summary>
    public bool PointerLocked => _capture != null && _capture->IsLocked != 0;

    /// <summary>
    /// The path of the desktop's socket, as libwayland finds it: <c>WAYLAND_DISPLAY</c> (<c>wayland-0</c> where it is
    /// not set) under <c>XDG_RUNTIME_DIR</c>, or as it is where it is a whole path. Null where it cannot be known.
    /// </summary>
    public static string? SocketPath(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var name = environment("WAYLAND_DISPLAY") is { Length: > 0 } named ? named : "wayland-0";
        if (name[0] == '/')
        {
            return name;
        }

        // Joined as libwayland joins them, whatever this is built for.
        return environment("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && runtime[0] == '/' ? runtime + "/" + name : null;
    }

    /// <summary>
    /// Connects to the desktop at <paramref name="socketPath"/> and asks for what the capture needs. Null where there
    /// is no connection to be had: not Linux, libwayland-client not loaded in this process, or the socket refuses.
    /// Never throws.
    /// </summary>
    /// <param name="socketPath">The desktop's socket.</param>
    /// <param name="keyboard">False leaves the game its keyboard: the capture takes the pointer alone.</param>
    public static WaylandMenuCapture? TryStart(string? socketPath, bool keyboard = true)
    {
        if (!OperatingSystem.IsLinux() || socketPath is not { Length: > 0 } path || ForkCanary.InChild)
        {
            return null;
        }

        var wl = WaylandClient.TryGet();
        if (wl is null)
        {
            return null;
        }

        try
        {
            MakeTables(wl);
            var descriptor = Connect(path);
            if (descriptor < 0)
            {
                return null;
            }

            // The display owns the descriptor from here, and closes it itself where it cannot be made.
            var display = wl.DisplayConnectToFd(descriptor);
            if (display == null)
            {
                return null;
            }

            var capture = (Capture*)NativeMemory.AllocZeroed((nuint)sizeof(Capture));
            capture->Display = display;
            capture->Descriptor = descriptor;
            capture->PointerOnly = (byte)(keyboard ? 0 : 1);

            // The globals, and a sync whose answer comes after the last of them.
            WlArgument none = default;
            capture->Registry = wl.ProxyMarshalArrayFlags(display, DisplayGetRegistry, wl.RegistryInterface, 1, 0, &none);
            capture->Sync = wl.ProxyMarshalArrayFlags(display, DisplaySync, wl.CallbackInterface, 1, 0, &none);
            if (capture->Registry == null || capture->Sync == null)
            {
                Free(wl, capture);
                return null;
            }

            _ = wl.ProxyAddListener(capture->Registry, _registryListener, capture);
            _ = wl.ProxyAddListener(capture->Sync, _syncListener, capture);
            _ = wl.DisplayFlush(display);
            return new WaylandMenuCapture(wl, capture, keyboard);
        }
        catch (OutOfMemoryException)
        {
            return null;
        }
    }

    public override void Poll()
    {
        var capture = _capture;
        if (capture == null)
        {
            return;
        }

        if (ForkCanary.InChild)
        {
            // A process forked from the game holds a copy of the connection's socket, and the desktop would not see the
            // connection end while it did. Its copy is closed, without libwayland, whose state is the parent's; and it
            // has none of the parent's keys or pointer.
            LeaveChild(capture);
            Problem ??= "a forked process does not keep the game's capture";
            return;
        }

        capture->State.BeginPoll();
        if (capture->Dead == 0)
        {
            Read(_wl, capture);
        }

        KeysNow = capture->State;
        MouseNow = new CapturedPointer
        {
            Inside = capture->PointerInside != 0,
            MovedX = capture->MovedX,
            MovedY = capture->MovedY,
            Buttons = (PointerButtons)capture->Buttons,
            Wheel = capture->Wheel,
        };
        capture->MovedX = 0;
        capture->MovedY = 0;
        capture->Wheel = 0;
        SurfaceWidth = capture->Width;
        if (Problem is null && State is CaptureState.Unavailable or CaptureState.Lost)
        {
            Problem = Describe(capture);
        }
    }

    protected override void Dispose(bool disposing)
    {
        var capture = _capture;
        _capture = null;
        if (capture == null)
        {
            return;
        }

        if (ForkCanary.InChild)
        {
            LeaveChild(capture);
            return;
        }

        // Closing the connection is what gives the keyboard and the pointer back: the desktop destroys everything of it
        // at once.
        Free(_wl, capture);
    }

    /// <summary>In a forked process: the socket's copy closed, once, and nothing of the parent's input kept.</summary>
    private void LeaveChild(Capture* capture)
    {
        if (capture->Descriptor >= 0)
        {
            _ = Libc.Close(capture->Descriptor);
            capture->Descriptor = -1;
        }

        KeysNow = default;
        MouseNow = default;
    }

    /// <summary>Everything that arrived, without waiting: the connection is this object's alone.</summary>
    private static void Read(WaylandClient wl, Capture* capture)
    {
        var display = capture->Display;
        while (wl.DisplayPrepareRead(display) != 0)
        {
            if (wl.DisplayDispatchPending(display) < 0)
            {
                capture->Dead = 1;
                return;
            }
        }

        _ = wl.DisplayFlush(display);
        var ready = new Libc.PollDescriptor { Descriptor = capture->Descriptor, Events = Libc.PollIn };
        if (Libc.Poll(&ready, 1, 0) > 0 && ready.Returned != 0)
        {
            if (wl.DisplayReadEvents(display) < 0)
            {
                capture->Dead = 1;
                return;
            }
        }
        else
        {
            wl.DisplayCancelRead(display);
        }

        if (wl.DisplayDispatchPending(display) < 0)
        {
            capture->Dead = 1;
            return;
        }

        if (capture->NeedFlush != 0)
        {
            capture->NeedFlush = 0;
            _ = wl.DisplayFlush(display);
        }
    }

    private static string Describe(Capture* capture)
    {
        if (capture->Missing != 0)
        {
            var missing = new StringBuilder();
            foreach (var (bit, name) in GlobalNames)
            {
                if ((capture->Missing & bit) != 0)
                {
                    missing.Append(missing.Length == 0 ? "" : ", ").Append(name);
                }
            }

            return $"the desktop does not offer {missing}";
        }

        return capture->Closed != 0 ? "the desktop closed the capture's surface" : "the connection to the desktop failed";
    }

    private static readonly (uint Bit, string Name)[] GlobalNames =
    [
        (GlobalCompositor, "wl_compositor"),
        (GlobalShm, "wl_shm"),
        (GlobalShell, "zwlr_layer_shell_v1"),
        (GlobalViewporter, "wp_viewporter"),
        (GlobalConstraints, "zwp_pointer_constraints_v1"),
        (GlobalRelative, "zwp_relative_pointer_manager_v1"),
        (GlobalSeat, "wl_seat"),
    ];

    private const uint GlobalCompositor = 1;
    private const uint GlobalShm = 2;
    private const uint GlobalShell = 4;
    private const uint GlobalViewporter = 8;
    private const uint GlobalConstraints = 16;
    private const uint GlobalRelative = 32;
    private const uint GlobalSeat = 64;

    /// <summary>A stream socket connected to <paramref name="path"/>, or -1.</summary>
    private static int Connect(string path)
    {
        var address = default(Libc.UnixAddress);
        var bytes = Encoding.UTF8.GetBytes(path);
        if (bytes.Length >= Libc.UnixAddress.PathLength)
        {
            return -1;
        }

        address.Family = Libc.AddressFamilyUnix;
        bytes.CopyTo(new Span<byte>(address.Path, Libc.UnixAddress.PathLength));
        var descriptor = Libc.Socket(Libc.AddressFamilyUnix, Libc.SocketStream | Libc.SocketCloseOnExec, 0);
        if (descriptor < 0)
        {
            return -1;
        }

        if (Libc.ConnectSocket(descriptor, &address, (uint)sizeof(Libc.UnixAddress)) != 0)
        {
            _ = Libc.Close(descriptor);
            return -1;
        }

        return descriptor;
    }

    /// <summary>Destroys every proxy here (nothing is sent: the connection closes with them) and the connection.</summary>
    private static void Free(WaylandClient wl, Capture* capture)
    {
        void** proxies = stackalloc void*[17]
        {
            capture->Relative, capture->Locked, capture->Viewport, capture->Layer, capture->Buffer, capture->Surface,
            capture->Keyboard, capture->Pointer, capture->Seat, capture->RelativeManager, capture->Constraints,
            capture->Viewporter, capture->Shell, capture->Shm, capture->Compositor, capture->Sync, capture->Registry,
        };
        for (var i = 0; i < 17; i++)
        {
            if (proxies[i] != null)
            {
                wl.ProxyDestroy(proxies[i]);
            }
        }

        wl.DisplayDisconnect(capture->Display);
        NativeMemory.Free(capture);
    }

    /// <summary>The protocols this speaks beyond the core, and the listeners. Made once and never freed.</summary>
    private static void MakeTables(WaylandClient wl)
    {
        lock (TablesGate)
        {
            if (_relativeListener != null)
            {
                return;
            }

            var layer = WaylandProtocol.Interface("zwlr_layer_surface_v1\0"u8, 8, 2);
            WaylandProtocol.Message(layer->Methods, 0, "set_size\0"u8, "uu\0"u8);
            WaylandProtocol.Message(layer->Methods, 1, "set_anchor\0"u8, "u\0"u8);
            WaylandProtocol.Message(layer->Methods, 2, "set_exclusive_zone\0"u8, "i\0"u8);
            WaylandProtocol.Message(layer->Methods, 3, "set_margin\0"u8, "iiii\0"u8);
            WaylandProtocol.Message(layer->Methods, 4, "set_keyboard_interactivity\0"u8, "u\0"u8);
            WaylandProtocol.Message(layer->Methods, 5, "get_popup\0"u8, "o\0"u8);
            WaylandProtocol.Message(layer->Methods, 6, "ack_configure\0"u8, "u\0"u8);
            WaylandProtocol.Message(layer->Methods, 7, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(layer->Events, 0, "configure\0"u8, "uuu\0"u8);
            WaylandProtocol.Message(layer->Events, 1, "closed\0"u8, "\0"u8);

            var shell = WaylandProtocol.Interface("zwlr_layer_shell_v1\0"u8, 1, 0);
            WaylandProtocol.Message(shell->Methods, 0, "get_layer_surface\0"u8, "no?ous\0"u8, layer, wl.SurfaceInterface);

            var viewport = WaylandProtocol.Interface("wp_viewport\0"u8, 3, 0);
            WaylandProtocol.Message(viewport->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(viewport->Methods, 1, "set_source\0"u8, "ffff\0"u8);
            WaylandProtocol.Message(viewport->Methods, 2, "set_destination\0"u8, "ii\0"u8);

            var viewporter = WaylandProtocol.Interface("wp_viewporter\0"u8, 2, 0);
            WaylandProtocol.Message(viewporter->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(viewporter->Methods, 1, "get_viewport\0"u8, "no\0"u8, viewport, wl.SurfaceInterface);

            var locked = WaylandProtocol.Interface("zwp_locked_pointer_v1\0"u8, 3, 2);
            WaylandProtocol.Message(locked->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(locked->Methods, 1, "set_cursor_position_hint\0"u8, "ff\0"u8);
            WaylandProtocol.Message(locked->Methods, 2, "set_region\0"u8, "?o\0"u8);
            WaylandProtocol.Message(locked->Events, 0, "locked\0"u8, "\0"u8);
            WaylandProtocol.Message(locked->Events, 1, "unlocked\0"u8, "\0"u8);

            var constraints = WaylandProtocol.Interface("zwp_pointer_constraints_v1\0"u8, 3, 0);
            WaylandProtocol.Message(constraints->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(constraints->Methods, 1, "lock_pointer\0"u8, "noo?ou\0"u8, locked, wl.SurfaceInterface, wl.PointerInterface);
            WaylandProtocol.Message(constraints->Methods, 2, "confine_pointer\0"u8, "noo?ou\0"u8, null, wl.SurfaceInterface, wl.PointerInterface);

            var relative = WaylandProtocol.Interface("zwp_relative_pointer_v1\0"u8, 1, 1);
            WaylandProtocol.Message(relative->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(relative->Events, 0, "relative_motion\0"u8, "uuffff\0"u8);

            var relativeManager = WaylandProtocol.Interface("zwp_relative_pointer_manager_v1\0"u8, 2, 0);
            WaylandProtocol.Message(relativeManager->Methods, 0, "destroy\0"u8, "\0"u8);
            WaylandProtocol.Message(relativeManager->Methods, 1, "get_relative_pointer\0"u8, "no\0"u8, relative, wl.PointerInterface);

            // The listeners: each event's handler, in the protocol's order, with the C signature of the event.
            var table = (void**)NativeMemory.AllocZeroed(33, (nuint)sizeof(void*));
            table[0] = (delegate* unmanaged<void*, void*, uint, byte*, uint, void>)&OnGlobal;
            table[1] = (delegate* unmanaged<void*, void*, uint, void>)&OnGlobalRemove;
            table[2] = (delegate* unmanaged<void*, void*, uint, void>)&OnSyncDone;
            table[3] = (delegate* unmanaged<void*, void*, uint, void>)&OnSeatCapabilities;
            table[4] = (delegate* unmanaged<void*, void*, byte*, void>)&OnSeatName;
            table[5] = (delegate* unmanaged<void*, void*, uint, int, uint, void>)&OnKeymap;
            table[6] = (delegate* unmanaged<void*, void*, uint, void*, WlArray*, void>)&OnKeyboardEnter;
            table[7] = (delegate* unmanaged<void*, void*, uint, void*, void>)&OnKeyboardLeave;
            table[8] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnKey;
            table[9] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, uint, void>)&OnModifiers;
            table[10] = (delegate* unmanaged<void*, void*, int, int, void>)&OnRepeatInfo;
            table[11] = (delegate* unmanaged<void*, void*, uint, void*, int, int, void>)&OnPointerEnter;
            table[12] = (delegate* unmanaged<void*, void*, uint, void*, void>)&OnPointerLeave;
            table[13] = (delegate* unmanaged<void*, void*, uint, int, int, void>)&OnPointerMotion;
            table[14] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnPointerButton;
            table[15] = (delegate* unmanaged<void*, void*, uint, uint, int, void>)&OnPointerAxis;
            table[16] = (delegate* unmanaged<void*, void*, void>)&OnPointerFrame;
            table[17] = (delegate* unmanaged<void*, void*, uint, void>)&OnPointerAxisSource;
            table[18] = (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisStop;
            table[19] = (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisDiscrete;
            table[20] = (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisDiscrete;
            table[21] = (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisStop;
            table[22] = (delegate* unmanaged<void*, void*, uint, uint, uint, void>)&OnLayerConfigure;
            table[23] = (delegate* unmanaged<void*, void*, void>)&OnLayerClosed;
            table[24] = (delegate* unmanaged<void*, void*, void>)&OnLocked;
            table[25] = (delegate* unmanaged<void*, void*, void>)&OnUnlocked;
            table[26] = (delegate* unmanaged<void*, void*, uint, uint, int, int, int, int, void>)&OnRelativeMotion;
            _registryListener = table;
            _syncListener = table + 2;
            _seatListener = table + 3;
            _keyboardListener = table + 5;
            _pointerListener = table + 11;
            _layerListener = table + 22;
            _lockedListener = table + 24;

            _layerInterface = layer;
            _shellInterface = shell;
            _viewportInterface = viewport;
            _viewporterInterface = viewporter;
            _lockedInterface = locked;
            _constraintsInterface = constraints;
            _relativeInterface = relative;
            _relativeManagerInterface = relativeManager;
            _relativeListener = table + 26;
        }
    }

    // The callbacks. libwayland calls them from the dispatches in Read, so on the thread that is in Poll and nowhere
    // else. No exception may leave one.

    /// <summary><c>wl_registry.global</c>: what the capture needs is bound as it is announced; one seat, the first.</summary>
    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, void* registry, uint name, byte* interfaceName, uint version)
    {
        var capture = (Capture*)data;
        if (capture == null || interfaceName == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        var named = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(interfaceName);
        if (named.SequenceEqual("wl_compositor"u8) && capture->Compositor == null)
        {
            capture->Compositor = Bind(wl, registry, name, wl.CompositorInterface, Math.Min(version, 4));
        }
        else if (named.SequenceEqual("wl_shm"u8) && capture->Shm == null)
        {
            capture->Shm = Bind(wl, registry, name, wl.ShmInterface, 1);
        }
        else if (named.SequenceEqual("zwlr_layer_shell_v1"u8) && capture->Shell == null)
        {
            capture->Shell = Bind(wl, registry, name, _shellInterface, 1);
        }
        else if (named.SequenceEqual("wp_viewporter"u8) && capture->Viewporter == null)
        {
            capture->Viewporter = Bind(wl, registry, name, _viewporterInterface, 1);
        }
        else if (named.SequenceEqual("zwp_pointer_constraints_v1"u8) && capture->Constraints == null)
        {
            capture->Constraints = Bind(wl, registry, name, _constraintsInterface, 1);
        }
        else if (named.SequenceEqual("zwp_relative_pointer_manager_v1"u8) && capture->RelativeManager == null)
        {
            capture->RelativeManager = Bind(wl, registry, name, _relativeManagerInterface, 1);
        }
        else if (named.SequenceEqual("wl_seat"u8) && capture->Seat == null)
        {
            capture->SeatVersion = Math.Min(version, SeatVersion);
            capture->Seat = Bind(wl, registry, name, wl.SeatInterface, capture->SeatVersion);
            capture->SeatName = name;
            if (capture->Seat != null)
            {
                _ = wl.ProxyAddListener(capture->Seat, _seatListener, capture);
            }
        }
    }

    /// <summary><c>wl_registry.global_remove</c>: the seat gone takes its keyboard and pointer with it.</summary>
    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, void* registry, uint name)
    {
        var capture = (Capture*)data;
        if (capture != null && capture->Seat != null && capture->SeatName == name && WaylandClient.Loaded is { } wl)
        {
            DropKeyboard(wl, capture);
            DropPointer(wl, capture);
            Release(wl, capture->Seat, SeatRelease, capture->SeatVersion >= 5);
            capture->Seat = null;
            capture->NeedFlush = 1;
        }
    }

    /// <summary>The sync's answer: every global has been announced. The surface is made if everything is there.</summary>
    [UnmanagedCallersOnly]
    private static void OnSyncDone(void* data, void* callback, uint serial)
    {
        var capture = (Capture*)data;
        if (capture == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        wl.ProxyDestroy(capture->Sync);
        capture->Sync = null;
        capture->Missing =
            (capture->Compositor == null ? GlobalCompositor : 0)
            | (capture->Shm == null ? GlobalShm : 0)
            | (capture->Shell == null ? GlobalShell : 0)
            | (capture->Viewporter == null ? GlobalViewporter : 0)
            | (capture->Constraints == null ? GlobalConstraints : 0)
            | (capture->RelativeManager == null ? GlobalRelative : 0)
            | (capture->Seat == null ? GlobalSeat : 0);
        if (capture->Missing == 0)
        {
            Build(wl, capture);
        }
    }

    /// <summary>
    /// The surface: a layer surface above everything, over the whole display, with the keyboard to itself (or with no
    /// keyboard, for a capture of the pointer alone), committed without a buffer so that the desktop says its size; and
    /// the transparent buffer it will be shown with.
    /// </summary>
    private static void Build(WaylandClient wl, Capture* capture)
    {
        var arguments = stackalloc WlArgument[MostArguments];
        arguments[0].Object = null;
        capture->Surface = wl.ProxyMarshalArrayFlags(capture->Compositor, CompositorCreateSurface, wl.SurfaceInterface, wl.ProxyGetVersion(capture->Compositor), 0, arguments);
        if (capture->Surface == null)
        {
            capture->Dead = 1;
            return;
        }

        arguments[0].Object = null;
        arguments[1].Object = capture->Surface;
        capture->Viewport = wl.ProxyMarshalArrayFlags(capture->Viewporter, ViewporterGetViewport, _viewportInterface, 1, 0, arguments);

        var space = "nv-hdr-vk\0"u8;
        fixed (byte* text = space)
        {
            arguments[0].Object = null;
            arguments[1].Object = capture->Surface;
            arguments[2].Object = null;
            arguments[3].UInt = LayerOverlay;
            arguments[4].String = text;
            capture->Layer = wl.ProxyMarshalArrayFlags(capture->Shell, ShellGetLayerSurface, _layerInterface, 1, 0, arguments);
        }

        if (capture->Viewport == null || capture->Layer == null)
        {
            capture->Dead = 1;
            return;
        }

        _ = wl.ProxyAddListener(capture->Layer, _layerListener, capture);
        arguments[0].UInt = 0;
        arguments[1].UInt = 0;
        _ = wl.ProxyMarshalArrayFlags(capture->Layer, LayerSetSize, null, 1, 0, arguments);
        arguments[0].UInt = AnchorAll;
        _ = wl.ProxyMarshalArrayFlags(capture->Layer, LayerSetAnchor, null, 1, 0, arguments);
        arguments[0].Int = -1; // over panels too: other surfaces' exclusive zones are not kept clear
        _ = wl.ProxyMarshalArrayFlags(capture->Layer, LayerSetExclusiveZone, null, 1, 0, arguments);
        arguments[0].UInt = capture->PointerOnly != 0 ? KeyboardNone : KeyboardExclusive;
        _ = wl.ProxyMarshalArrayFlags(capture->Layer, LayerSetKeyboardInteractivity, null, 1, 0, arguments);
        _ = wl.ProxyMarshalArrayFlags(capture->Surface, SurfaceCommit, null, wl.ProxyGetVersion(capture->Surface), 0, arguments);

        // A 1x1 buffer of nothing: four zero bytes in a memory file.
        var memory = Libc.MemoryFile("nv-hdr-vk-menu\0"u8, Libc.MemoryFileCloseOnExec);
        if (memory < 0 || Libc.Truncate(memory, 4) != 0)
        {
            if (memory >= 0)
            {
                _ = Libc.Close(memory);
            }

            capture->Dead = 1;
            return;
        }

        arguments[0].Object = null;
        arguments[1].Int = memory;
        arguments[2].Int = 4;
        var pool = wl.ProxyMarshalArrayFlags(capture->Shm, ShmCreatePool, wl.ShmPoolInterface, 1, 0, arguments);
        _ = Libc.Close(memory);
        if (pool == null)
        {
            capture->Dead = 1;
            return;
        }

        arguments[0].Object = null;
        arguments[1].Int = 0;
        arguments[2].Int = 1;
        arguments[3].Int = 1;
        arguments[4].Int = 4;
        arguments[5].UInt = ShmFormatArgb8888;
        capture->Buffer = wl.ProxyMarshalArrayFlags(pool, PoolCreateBuffer, wl.BufferInterface, 1, 0, arguments);
        _ = wl.ProxyMarshalArrayFlags(pool, PoolDestroy, null, 1, WaylandClient.MarshalDestroy, arguments);
        if (capture->Buffer == null)
        {
            capture->Dead = 1;
            return;
        }

        MatchPointer(wl, capture);
        capture->NeedFlush = 1;
    }

    /// <summary>The pointer locked over the surface and its movement followed, once both the pointer and the surface are there.</summary>
    private static void MatchPointer(WaylandClient wl, Capture* capture)
    {
        if (capture->Pointer == null || capture->Surface == null || capture->Relative != null)
        {
            return;
        }

        var arguments = stackalloc WlArgument[MostArguments];
        arguments[0].Object = null;
        arguments[1].Object = capture->Pointer;
        capture->Relative = wl.ProxyMarshalArrayFlags(capture->RelativeManager, RelativeManagerGetRelativePointer, _relativeInterface, 1, 0, arguments);
        if (capture->Relative != null)
        {
            _ = wl.ProxyAddListener(capture->Relative, _relativeListener, capture);
        }

        arguments[0].Object = null;
        arguments[1].Object = capture->Surface;
        arguments[2].Object = capture->Pointer;
        arguments[3].Object = null;
        arguments[4].UInt = LifetimePersistent;
        capture->Locked = wl.ProxyMarshalArrayFlags(capture->Constraints, ConstraintsLockPointer, _lockedInterface, 1, 0, arguments);
        if (capture->Locked != null)
        {
            _ = wl.ProxyAddListener(capture->Locked, _lockedListener, capture);
        }

        capture->NeedFlush = 1;
    }

    private static void* Bind(WaylandClient wl, void* registry, uint name, WlInterface* face, uint version)
    {
        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = name;
        arguments[1].String = face->Name;
        arguments[2].UInt = version;
        arguments[3].Object = null;
        return wl.ProxyMarshalArrayFlags(registry, RegistryBind, face, version, 0, arguments);
    }

    /// <summary><c>zwlr_layer_surface_v1.configure</c>: acknowledged, the surface sized to it, and shown.</summary>
    [UnmanagedCallersOnly]
    private static void OnLayerConfigure(void* data, void* layer, uint serial, uint width, uint height)
    {
        var capture = (Capture*)data;
        if (capture == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = serial;
        _ = wl.ProxyMarshalArrayFlags(capture->Layer, LayerAckConfigure, null, 1, 0, arguments);
        var w = (int)Math.Clamp(width, 1u, int.MaxValue);
        var h = (int)Math.Clamp(height, 1u, int.MaxValue);
        capture->Width = width == 0 ? 0 : w;
        arguments[0].Int = w;
        arguments[1].Int = h;
        _ = wl.ProxyMarshalArrayFlags(capture->Viewport, ViewportSetDestination, null, 1, 0, arguments);
        var version = wl.ProxyGetVersion(capture->Surface);
        if (capture->Attached == 0)
        {
            arguments[0].Object = capture->Buffer;
            arguments[1].Int = 0;
            arguments[2].Int = 0;
            _ = wl.ProxyMarshalArrayFlags(capture->Surface, SurfaceAttach, null, version, 0, arguments);
            arguments[0].Int = 0;
            arguments[1].Int = 0;
            arguments[2].Int = w;
            arguments[3].Int = h;
            _ = wl.ProxyMarshalArrayFlags(capture->Surface, SurfaceDamage, null, version, 0, arguments);
            capture->Attached = 1;
        }

        _ = wl.ProxyMarshalArrayFlags(capture->Surface, SurfaceCommit, null, version, 0, arguments);
        capture->NeedFlush = 1;
    }

    /// <summary><c>zwlr_layer_surface_v1.closed</c>: the desktop will not show it any more.</summary>
    [UnmanagedCallersOnly]
    private static void OnLayerClosed(void* data, void* layer)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            capture->Closed = 1;
            DropKeys(capture);
            capture->PointerInside = 0;
            capture->Buttons = 0;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnLocked(void* data, void* locked)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            capture->IsLocked = 1;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnUnlocked(void* data, void* locked)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            capture->IsLocked = 0;
        }
    }

    /// <summary><c>zwp_relative_pointer_v1.relative_motion</c>: how far the mouse moved, accelerated, in 24.8 fixed point.</summary>
    [UnmanagedCallersOnly]
    private static void OnRelativeMotion(void* data, void* relative, uint high, uint low, int dx, int dy, int unacceleratedX, int unacceleratedY)
    {
        var capture = (Capture*)data;
        if (capture != null && capture->PointerInside != 0)
        {
            capture->MovedX += dx / 256f;
            capture->MovedY += dy / 256f;
        }
    }

    /// <summary><c>wl_seat.capabilities</c>: its keyboard and pointer are had while it has them.</summary>
    [UnmanagedCallersOnly]
    private static void OnSeatCapabilities(void* data, void* seat, uint capabilities)
    {
        var capture = (Capture*)data;
        if (capture == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        WlArgument argument = default;
        if (capture->PointerOnly != 0)
        {
            // The keyboard is the game's: none is asked for.
        }
        else if ((capabilities & CapabilityKeyboard) != 0 && capture->Keyboard == null)
        {
            capture->Keyboard = wl.ProxyMarshalArrayFlags(capture->Seat, SeatGetKeyboard, wl.KeyboardInterface, capture->SeatVersion, 0, &argument);
            if (capture->Keyboard != null)
            {
                _ = wl.ProxyAddListener(capture->Keyboard, _keyboardListener, capture);
            }
        }
        else if ((capabilities & CapabilityKeyboard) == 0)
        {
            DropKeyboard(wl, capture);
        }

        if ((capabilities & CapabilityPointer) != 0 && capture->Pointer == null)
        {
            capture->Pointer = wl.ProxyMarshalArrayFlags(capture->Seat, SeatGetPointer, wl.PointerInterface, capture->SeatVersion, 0, &argument);
            if (capture->Pointer != null)
            {
                _ = wl.ProxyAddListener(capture->Pointer, _pointerListener, capture);
                MatchPointer(wl, capture);
            }
        }
        else if ((capabilities & CapabilityPointer) == 0)
        {
            DropPointer(wl, capture);
        }

        capture->NeedFlush = 1;
    }

    [UnmanagedCallersOnly]
    private static void OnSeatName(void* data, void* seat, byte* name)
    {
    }

    /// <summary><c>wl_keyboard.keymap</c>: the descriptor is closed unread; key codes are enough.</summary>
    [UnmanagedCallersOnly]
    private static void OnKeymap(void* data, void* keyboard, uint format, int descriptor, uint size)
    {
        if (descriptor >= 0)
        {
            _ = Libc.Close(descriptor);
        }
    }

    /// <summary><c>wl_keyboard.enter</c>: the capture has the keyboard. What is down now is held, not pressed.</summary>
    [UnmanagedCallersOnly]
    private static void OnKeyboardEnter(void* data, void* keyboard, uint serial, void* surface, WlArray* keys)
    {
        var capture = (Capture*)data;
        if (capture == null)
        {
            return;
        }

        DropKeys(capture);
        capture->Focused = 1;
        capture->State.GainFocus();
        if (keys == null || keys->Data == null)
        {
            return;
        }

        var codes = (uint*)keys->Data;
        var count = keys->Size / sizeof(uint);
        for (nuint i = 0; i < count; i++)
        {
            if (codes[i] is > 0 and < KeyboardState.KeyCount)
            {
                capture->Down.Set((int)codes[i], true);
                capture->State.Hold((int)codes[i]);
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardLeave(void* data, void* keyboard, uint serial, void* surface)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            DropKeys(capture);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnKey(void* data, void* keyboard, uint serial, uint time, uint key, uint state)
    {
        var capture = (Capture*)data;
        if (capture == null || capture->Focused == 0 || key is 0 or >= KeyboardState.KeyCount)
        {
            return;
        }

        var code = (int)key;
        if (state == KeyPressed && !capture->Down.Get(code))
        {
            capture->Down.Set(code, true);
            _ = capture->State.Press(code);
        }
        else if (state != KeyPressed && capture->Down.Get(code))
        {
            capture->Down.Set(code, false);
            capture->State.Release(code);
        }
    }

    /// <summary><c>wl_keyboard.modifiers</c>: ignored, as <see cref="WaylandKeyboard"/> does; the modifiers here are the modifier keys.</summary>
    [UnmanagedCallersOnly]
    private static void OnModifiers(void* data, void* keyboard, uint serial, uint depressed, uint latched, uint locked, uint group)
    {
    }

    /// <summary><c>wl_keyboard.repeat_info</c>: not needed; the menu repeats a held key itself.</summary>
    [UnmanagedCallersOnly]
    private static void OnRepeatInfo(void* data, void* keyboard, int rate, int delay)
    {
    }

    /// <summary>
    /// <c>wl_pointer.enter</c>: the pointer is over the surface. It is hidden there (a cursor of no surface): the menu
    /// draws its own.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnPointerEnter(void* data, void* pointer, uint serial, void* surface, int x, int y)
    {
        var capture = (Capture*)data;
        if (capture == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        capture->PointerInside = 1;
        capture->Buttons = 0;
        capture->OthersDown = 0;
        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = serial;
        arguments[1].Object = null;
        arguments[2].Int = 0;
        arguments[3].Int = 0;
        _ = wl.ProxyMarshalArrayFlags(pointer, PointerSetCursor, null, capture->SeatVersion, 0, arguments);
        capture->NeedFlush = 1;
    }

    [UnmanagedCallersOnly]
    private static void OnPointerLeave(void* data, void* pointer, uint serial, void* surface)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            capture->PointerInside = 0;
            capture->Buttons = 0;
            capture->OthersDown = 0;
            capture->AxisPending = 0;
            capture->NotchesPending = 0;
        }
    }

    /// <summary><c>wl_pointer.motion</c>: not needed while the pointer is locked; the movement comes as relative motion.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerMotion(void* data, void* pointer, uint time, int x, int y)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerButton(void* data, void* pointer, uint serial, uint time, uint button, uint state)
    {
        var capture = (Capture*)data;
        if (capture == null || capture->PointerInside == 0)
        {
            return;
        }

        var which = button switch
        {
            ButtonLeft => PointerButtons.Left,
            ButtonRight => PointerButtons.Right,
            ButtonMiddle => PointerButtons.Middle,
            _ => PointerButtons.Other,
        };
        if (which != PointerButtons.Other)
        {
            capture->Buttons = (byte)(state == KeyPressed ? capture->Buttons | (byte)which : capture->Buttons & ~(byte)which);
        }
        else
        {
            capture->OthersDown = (byte)(state == KeyPressed ? Math.Min(capture->OthersDown + 1, byte.MaxValue) : Math.Max(capture->OthersDown - 1, 0));
            capture->Buttons = (byte)(capture->OthersDown != 0 ? capture->Buttons | (byte)PointerButtons.Other : capture->Buttons & ~(byte)PointerButtons.Other);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxis(void* data, void* pointer, uint time, uint axis, int value)
    {
        var capture = (Capture*)data;
        if (capture == null || capture->PointerInside == 0 || axis != AxisVertical)
        {
            return;
        }

        capture->AxisPending += value;
        if (capture->SeatVersion < 5)
        {
            EndPointerFrame(capture);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnPointerFrame(void* data, void* pointer)
    {
        var capture = (Capture*)data;
        if (capture != null)
        {
            EndPointerFrame(capture);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxisSource(void* data, void* pointer, uint source)
    {
    }

    /// <summary><c>wl_pointer.axis_stop</c>, and <c>axis_relative_direction</c> (version 9), which has the same arguments: not needed.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisStop(void* data, void* pointer, uint time, uint axis)
    {
    }

    /// <summary>
    /// <c>wl_pointer.axis_discrete</c> (versions 5 to 7), whole notches; and <c>axis_value120</c> (from 8), which is
    /// never sent at the version bound here and is described only so that its place in the table is filled.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisDiscrete(void* data, void* pointer, uint axis, int discrete)
    {
        var capture = (Capture*)data;
        if (capture != null && capture->PointerInside != 0 && axis == AxisVertical)
        {
            capture->NotchesPending += discrete * PointerState.WheelNotch;
        }
    }

    /// <summary>What a frame scrolled goes to the wheel, in notches where the desktop said so, positive away from the user.</summary>
    private static void EndPointerFrame(Capture* capture)
    {
        var turned = capture->NotchesPending != 0 ? capture->NotchesPending : (int)((long)capture->AxisPending * PointerState.WheelNotch / AxisUnitsPerNotch);
        capture->AxisPending = 0;
        capture->NotchesPending = 0;
        capture->Wheel -= turned;
    }

    private static void DropKeys(Capture* capture)
    {
        capture->Focused = 0;
        for (var word = 0; word < KeyBits.Words; word++)
        {
            var bits = capture->Down[word];
            capture->Down[word] = 0;
            while (bits != 0)
            {
                capture->State.Release((word << 6) + BitOperations.TrailingZeroCount(bits));
                bits &= bits - 1;
            }
        }

        capture->State.LoseFocus();
    }

    // The seat lost its keyboard or pointer (a wireless mouse asleep, a keyboard unplugged) while the connection goes
    // on: each object is destroyed with its destructor request, so that the desktop forgets it too. A lock it kept
    // would make the next lock on the surface, when the pointer comes back, a protocol error that ends the capture.

    private static void DropKeyboard(WaylandClient wl, Capture* capture)
    {
        if (capture->Keyboard != null)
        {
            Release(wl, capture->Keyboard, KeyboardRelease, capture->SeatVersion >= 3);
            capture->Keyboard = null;
        }

        DropKeys(capture);
    }

    private static void DropPointer(WaylandClient wl, Capture* capture)
    {
        if (capture->Relative != null)
        {
            Release(wl, capture->Relative, RelativeDestroy, true);
            capture->Relative = null;
        }

        if (capture->Locked != null)
        {
            Release(wl, capture->Locked, LockedDestroy, true);
            capture->Locked = null;
        }

        if (capture->Pointer != null)
        {
            Release(wl, capture->Pointer, PointerRelease, capture->SeatVersion >= 3);
            capture->Pointer = null;
        }

        capture->PointerInside = 0;
        capture->Buttons = 0;
        capture->IsLocked = 0;
    }

    /// <summary>A proxy destroyed with its destructor request where it has one at its version; otherwise only here.</summary>
    private static void Release(WaylandClient wl, void* proxy, uint destructor, bool hasDestructor)
    {
        if (hasDestructor)
        {
            WlArgument none = default;
            _ = wl.ProxyMarshalArrayFlags(proxy, destructor, null, wl.ProxyGetVersion(proxy), WaylandClient.MarshalDestroy, &none);
        }
        else
        {
            wl.ProxyDestroy(proxy);
        }
    }

    /// <summary>What a capture keeps, in unmanaged memory: the callbacks are handed a pointer to it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Capture
    {
        public void* Display;
        public int Descriptor;
        public void* Registry;
        public void* Sync;
        public void* Compositor;
        public void* Shm;
        public void* Shell;
        public void* Viewporter;
        public void* Constraints;
        public void* RelativeManager;
        public void* Seat;
        public uint SeatName;
        public uint SeatVersion;
        public void* Keyboard;
        public void* Pointer;
        public void* Surface;
        public void* Viewport;
        public void* Layer;
        public void* Buffer;
        public void* Locked;
        public void* Relative;

        /// <summary>The globals the desktop does not have, once the sync has answered (the Global bits).</summary>
        public uint Missing;
        public KeyboardState State;
        public KeyBits Down;
        public float MovedX;
        public float MovedY;
        public int Wheel;
        public int AxisPending;
        public int NotchesPending;
        public int Width;
        public byte Attached;
        public byte Closed;
        public byte Dead;
        public byte NeedFlush;
        public byte Focused;
        public byte PointerInside;
        public byte Buttons;
        public byte OthersDown;
        public byte IsLocked;

        /// <summary>The capture leaves the game its keyboard.</summary>
        public byte PointerOnly;
    }
}
