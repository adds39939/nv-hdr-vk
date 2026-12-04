namespace NvHdrVk.Input;

/// <summary>The window system a game's surface is on. The numbers are those of the layer's own list of surface kinds.</summary>
public enum WindowSystem
{
    Unknown = 0,

    /// <summary><c>VK_KHR_wayland_surface</c>: the display is the game's <c>wl_display*</c>.</summary>
    Wayland,

    /// <summary><c>VK_KHR_xcb_surface</c>: the window is an <c>xcb_window_t</c>.</summary>
    Xcb,

    /// <summary><c>VK_KHR_xlib_surface</c>: the window is a <c>Window</c>.</summary>
    Xlib,
}

/// <summary>
/// The keyboard of the game the layer is loaded into, watched for the layer's hotkeys: one per surface, made when the
/// game creates the surface and disposed when it destroys it.
/// <para>
/// The keyboard is observed, never taken: the game gets every key it would get without the layer.
/// <see cref="WaylandKeyboard"/> listens on the game's own connection, <see cref="X11Keyboard"/> asks the X server on
/// a connection of its own. Both are driven by <see cref="Poll"/>, once per present, from the presenting thread; they
/// start no thread, never wait, and allocate nothing after they are made.
/// </para>
/// <para>
/// One keyboard is polled by one thread at a time, whichever thread that is: <see cref="State"/> is written by
/// <see cref="Poll"/> and read by its caller, so the layer polls and looks under the lock it presents under.
/// Different keyboards may be polled at the same moment by different threads, those of one Wayland display
/// included, and <see cref="Dispose()"/> may come from any thread at any time: a poll of the display that is under
/// way is waited for when the display's last keyboard goes, and a poll of a disposed keyboard does nothing.
/// </para>
/// <para>
/// A press is reported once in the process for Wayland, however many surfaces the game has on the display: see
/// <see cref="WaylandKeyboard"/>. On X11 each window has its own poller, and a press is reported by every poller
/// whose window the focus is in or around: two surfaces on nested windows both report it.
/// </para>
/// <para>
/// There is no finalizer. A keyboard that is never disposed keeps its small piece of unmanaged memory: better than a
/// finalizer thread reaching into the game's connection at a time of its own choosing.
/// </para>
/// </summary>
public abstract class GameKeyboard : IDisposable
{
    private static readonly KeyboardState Nothing;
    private static readonly PointerState NoPointer;

    private KeyboardState _state;
    private PointerState _pointer;
    private NvHdrVk.Core.Color.DisplayLuminance _luminance;
    private volatile bool _watchPointer;
    private volatile bool _disposed;

    /// <summary>
    /// The keyboard as the last <see cref="Poll"/> left it: what is down, and the presses that poll saw. Give it to
    /// <see cref="HotkeyTracker.Update"/> once after each poll. Once disposed: no focus, no keys.
    /// </summary>
    /// <remarks>
    /// Only <see cref="Poll"/> ever writes what this refers to. Disposing from another thread does not wipe it under
    /// a reader that is in the middle of it: readers that come later are shown an empty state instead.
    /// </remarks>
    public ref readonly KeyboardState State => ref _disposed ? ref Nothing : ref _state;

    /// <summary>
    /// Whether the pointer is followed as well, from the next <see cref="Poll"/> on: the menu's mouse, wanted only
    /// while the menu is open. While it is false nothing is asked or heard about the pointer, and
    /// <see cref="Mouse"/> is empty. The keyboards of one Wayland display share its pointer: what the one polled
    /// last wants is what holds.
    /// </summary>
    public bool WatchPointer
    {
        get => _watchPointer;
        set => _watchPointer = value;
    }

    /// <summary>
    /// The pointer as the last <see cref="Poll"/> left it, read as <see cref="State"/> is. Empty unless
    /// <see cref="WatchPointer"/> was set before that poll.
    /// </summary>
    public ref readonly PointerState Mouse => ref _disposed ? ref NoPointer : ref _pointer;

    /// <summary>
    /// False once there is nothing more to hear: disposed, the connection lost, or this process is the child of a
    /// fork. A keyboard that is not alive has no focus and no keys, and polling it does nothing.
    /// </summary>
    public abstract bool IsAlive { get; }

    /// <summary>For the listener: the state <see cref="State"/> shows.</summary>
    protected ref KeyboardState Keys => ref _state;

    /// <summary>For the listener: the pointer <see cref="Mouse"/> shows.</summary>
    protected ref PointerState PointerNow => ref _pointer;

    /// <summary>For the listener: what <see cref="Luminance"/> shows.</summary>
    protected ref NvHdrVk.Core.Color.DisplayLuminance LuminanceNow => ref _luminance;

    /// <summary>
    /// What the desktop says of the display the surface is on, as the last <see cref="Poll"/> left it: nothing
    /// (<see cref="NvHdrVk.Core.Color.DisplayLuminance.IsKnown"/> false) until the compositor has answered, where
    /// it does not say (X11, a compositor without the colour-management protocol), where the keyboard was made for
    /// no surface, and once disposed. It changes when the window is moved to another display or the desktop's
    /// brightness is set otherwise.
    /// </summary>
    public NvHdrVk.Core.Color.DisplayLuminance Luminance => _disposed ? default : _luminance;

    /// <summary>
    /// Makes the listener for a surface, or returns null where there is none to be had: a window system that is not
    /// known, a library that is not there or is too old, a connection that fails. Never throws.
    /// <para>
    /// For X11 this connects to the X server, which is a round trip on the calling thread (a millisecond on a local
    /// server): call it where the game creates the surface, not at a present.
    /// </para>
    /// </summary>
    /// <param name="windowSystem">Which window system the surface is on.</param>
    /// <param name="display">
    /// Wayland: the game's <c>wl_display*</c>, from <c>VkWaylandSurfaceCreateInfoKHR</c>. X11: not used (the game's
    /// connection is left alone).
    /// </param>
    /// <param name="window">
    /// X11: the surface's window. Wayland: the surface's <c>wl_surface*</c>, which only the pointer is asked about
    /// (the keyboard is the client's, not a surface's); 0 takes the pointer over any of the client's surfaces.
    /// </param>
    /// <param name="x11DisplayName">
    /// X11: the server to connect to, normally the game's <c>DISPLAY</c>. Null or empty lets libxcb read
    /// <c>DISPLAY</c> itself.
    /// </param>
    public static GameKeyboard? TryCreate(WindowSystem windowSystem, nint display, nint window, string? x11DisplayName)
    {
        return windowSystem switch
        {
            WindowSystem.Wayland => WaylandKeyboard.TryCreate(display, window),
            WindowSystem.Xcb or WindowSystem.Xlib => X11Keyboard.TryCreate(x11DisplayName, (uint)(nuint)window),
            _ => null,
        };
    }

    /// <summary>
    /// Looks for news of the keyboard without waiting, and leaves it in <see cref="State"/>. Allocates nothing.
    /// </summary>
    /// <param name="nowNs">The time on <c>CLOCK_MONOTONIC</c>, in nanoseconds: the layer's one clock.</param>
    public abstract void Poll(long nowNs);

    /// <summary>
    /// Lets go of the connection: call it when the game destroys the surface, while the game's display is still
    /// there. Nothing of the game's is touched afterwards.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// As <see cref="Dispose()"/>, for a keyboard whose display may be gone already: the game destroyed its Vulkan
    /// instance with the surface still alive, and nothing says whether the display followed. Nothing more is asked
    /// of the display and nothing made on it is destroyed. On a display that is gone that touches no freed
    /// memory. On one that is still there it leaves the listener's objects alive with nobody dispatching their
    /// queue: what the compositor sends them is kept by libwayland until the game disconnects, which is the price
    /// of not knowing.
    /// </summary>
    public void Abandon()
    {
        Abandoned = true;
        Dispose();
    }

    /// <summary>Disposal is to leave the game's display alone: see <see cref="Abandon"/>.</summary>
    protected bool Abandoned { get; private set; }

    protected abstract void Dispose(bool disposing);
}
