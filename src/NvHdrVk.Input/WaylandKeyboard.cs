using System.Numerics;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Input.Interop;

namespace NvHdrVk.Input;

/// <summary>
/// The game's keyboard on Wayland, heard on the game's own <c>wl_display</c>.
/// <para>
/// A second connection would hear nothing: a compositor sends keys to the connection that owns the focused surface.
/// So the listener lives on the game's connection, and everything here is about not being noticed there. It has an
/// event queue of its own (<c>wl_display_create_queue</c>), and its <c>wl_registry</c> is made through a wrapper of
/// the display that is assigned to that queue (<c>wl_proxy_create_wrapper</c>, <c>wl_proxy_set_queue</c>): a proxy
/// takes the queue of the proxy that made it, so the registry, the seats bound through it and their keyboards are on
/// the listener's queue from the moment they exist, and no event of theirs can ever land on a queue the game
/// dispatches. The game's own objects, their listeners and their queues are never touched.
/// </para>
/// <para>
/// <b>Reading.</b> The listener does not read the socket. <see cref="Poll"/> dispatches what is in its queue
/// (<c>wl_display_dispatch_queue_pending</c>) and nothing more: whichever thread reads the socket sorts every event
/// into the queue of its object, the listener's included, and the game reads it for its own events at least once a
/// frame, as its Vulkan driver does inside every present. A key is therefore heard at the present after the game
/// next reads: a frame late at the worst, which a hotkey does not notice.
/// </para>
/// <para>
/// Reading from here too (libwayland's scheme for a second thread: <c>wl_display_prepare_read_queue</c>, a look at
/// the socket, then <c>wl_display_read_events</c> or <c>wl_display_cancel_read</c>) would hear the key that frame
/// sooner, and was how this was first written. It costs the presenting thread a system call at every poll, and worse:
/// when several threads have announced a read, libwayland has all but the last of them to call
/// <c>wl_display_read_events</c> sleep until that one has read. A game's event thread is nearly always waiting in
/// <c>poll</c> with a read announced, so the presenting thread slept until that thread was scheduled: measured, the
/// 99th percentile of a converted present went from 12 to 31 microseconds. See <see cref="Connection.Pump"/>.
/// </para>
/// <para>
/// <b>Lifetime.</b> Everything made here (keyboards, seats, the registry, the wrapper, the queue) belongs to the
/// game's display and is destroyed by <see cref="GameKeyboard.Dispose()"/>, which the layer calls from
/// <c>vkDestroySurfaceKHR</c>: Vulkan requires the display to outlive the surface, so the display is still there.
/// After that nothing here holds or uses the display. A game that breaks that rule and disconnects the display with
/// the surface still alive leaves this with pointers into freed memory, and there is no way to find that out from
/// here: the next poll or the disposal reads memory that is gone, as the driver's own swapchain would, and so does a
/// keyboard made later for a new display that the allocator happened to put at the old one's address. A display
/// that is merely dead (the compositor went away, a protocol error) is another matter: libwayland reports it, the
/// listener becomes inert, and disposal still frees what it made without sending anything.
/// </para>
/// <para>
/// <b>One listener for a display.</b> A compositor gives the keyboard to a client, not to a surface: two listeners
/// on one display would both hear every key, and a hotkey would fire once for each of the game's surfaces. So the
/// keyboards made for one display share a single listener, which lives until the last of them is disposed, and a
/// press is handed to one of them only: the one whose poll comes first. What is down is the same for all. Two
/// displays in one process are two listeners that know nothing of each other.
/// </para>
/// <para>
/// <b>The pointer</b> is heard the same way, on the same queue, but only while somebody wants it
/// (<see cref="GameKeyboard.WatchPointer"/>, which the layer sets while its menu is open): each seat that has one
/// is asked for a <c>wl_pointer</c> then, and gives it back when the pointer is no longer wanted, so that a game
/// with the menu closed is sent no movement twice. Unlike the keyboard it is over one surface at a time, and a
/// game has others than the one its picture is on (a title bar it draws itself, a second window): a keyboard made
/// for a surface says the pointer is inside only while it is over that one, in that surface's units.
/// <c>wl_pointer.set_cursor</c> is never sent, so the game's cursor stays the game's.
/// </para>
/// <para>
/// The listener tables and everything the callbacks touch are in unmanaged memory: no delegate, no handle to a
/// managed object, nothing the collector could move or free. The tables are made once and never freed.
/// </para>
/// </summary>
public sealed unsafe partial class WaylandKeyboard : GameKeyboard
{
    /// <summary>
    /// The newest <c>wl_seat</c> (and so <c>wl_keyboard</c>) spoken here. Version 10 has a third key state for
    /// repeats that the compositor makes; up to 9 a key is down or up and repeating is left to the client.
    /// </summary>
    public const uint MaxSeatVersion = 9;

    /// <summary><c>WL_SEAT_CAPABILITY_KEYBOARD</c>.</summary>
    private const uint CapabilityKeyboard = 2;

    /// <summary><c>WL_SEAT_CAPABILITY_POINTER</c>.</summary>
    private const uint CapabilityPointer = 1;

    private const uint SeatGetPointer = 0;
    private const uint PointerRelease = 1;
    private const uint PointerReleaseSince = 3;

    /// <summary><c>wl_pointer.frame</c> ends a group of events from version 5; before it each event stands alone.</summary>
    private const uint PointerFrameSince = 5;

    /// <summary><c>BTN_LEFT</c>, <c>BTN_RIGHT</c> and <c>BTN_MIDDLE</c> (linux/input-event-codes.h).</summary>
    private const uint ButtonLeft = 0x110;
    private const uint ButtonRight = 0x111;
    private const uint ButtonMiddle = 0x112;

    /// <summary><c>WL_POINTER_AXIS_VERTICAL_SCROLL</c>.</summary>
    private const uint AxisVertical = 0;

    /// <summary>
    /// What a notch of a wheel is in <c>wl_pointer.axis</c>'s own units where nothing says it in notches: 15, as
    /// libinput and the compositors built on it send it, in 24.8 fixed point.
    /// </summary>
    private const int AxisUnitsPerNotch = 15 * 256;

    private const uint DisplayGetRegistry = 1;
    private const uint RegistryBind = 0;
    private const uint SeatGetKeyboard = 1;
    private const uint SeatRelease = 3;
    private const uint SeatReleaseSince = 5;
    private const uint KeyboardRelease = 0;
    private const uint KeyboardReleaseSince = 3;

    /// <summary><c>WL_KEYBOARD_KEY_STATE_RELEASED</c> and <c>_PRESSED</c>.</summary>
    private const uint KeyReleased = 0;
    private const uint KeyPressed = 1;

    private static readonly Lock TablesGate = new();
    private static void** _registryListener;
    private static void** _seatListener;
    private static void** _keyboardListener;
    private static void** _pointerListener;

    private static readonly Lock DisplaysGate = new();
    private static readonly Dictionary<nint, Connection> Displays = [];

    private Connection? _connection;
    private int _repeatRate;
    private int _repeatDelay;

    /// <summary>The object id of the surface this keyboard is for; 0 when it was not said, and any surface will do.</summary>
    private readonly uint _surface;

    /// <summary>The object id of the surface the pointer was last seen over.</summary>
    private uint _over;

    private WaylandKeyboard(Connection connection, uint surface, nint surfacePointer)
    {
        _connection = connection;
        _surface = surface;
        _surfacePointer = surfacePointer;
    }

    public override bool IsAlive => Volatile.Read(ref _connection) is { IsAlive: true };

    /// <summary>The keys a second that the compositor asks a held key to repeat at; 0 for none, or not told yet.</summary>
    public int RepeatRate => _repeatRate;

    /// <summary>The milliseconds a key is held before it repeats; 0 when not told yet.</summary>
    public int RepeatDelayMilliseconds => _repeatDelay;

    /// <summary>
    /// Starts listening on the game's display, or joins the listener that is already on it. Nothing is waited for:
    /// the seats and keyboards appear over the next few polls, as the compositor answers.
    /// </summary>
    /// <param name="display">The game's <c>wl_display*</c>.</param>
    /// <param name="surface">
    /// The game's <c>wl_surface*</c> this keyboard is for, alive now: the pointer counts as inside only over it.
    /// 0: over any surface of the game's.
    /// </param>
    /// <returns>
    /// Null when there is no listener to be had: not Linux, no display, libwayland-client not loaded in this process
    /// or older than 1.20, or the display is not that library's. Never throws.
    /// </returns>
    public static WaylandKeyboard? TryCreate(nint display, nint surface = 0)
    {
        try
        {
            if (display == 0 || ForkCanary.InChild)
            {
                return null;
            }

            lock (DisplaysGate)
            {
                if (!Displays.TryGetValue(display, out var connection))
                {
                    connection = Connection.Create((void*)display);
                    if (connection is null)
                    {
                        return null;
                    }

                    Displays.Add(display, connection);
                }

                // The id, not the pointer: what an event names is the proxy the id belongs to, and a game may have
                // handed Vulkan a wrapper of it.
                connection.References++;
                return new WaylandKeyboard(connection, surface != 0 && WaylandClient.Loaded is { } wl ? wl.ProxyGetId((void*)surface) : 0, surface);
            }
        }
#pragma warning disable CA1031 // The game's surface is created whether or not its keyboard can be heard.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    public override void Poll(long nowNs)
    {
        if (Volatile.Read(ref _connection) is { } connection)
        {
            connection.Poll(ref Keys, ref PointerNow, ref _over, WatchPointer, ref _repeatRate, ref _repeatDelay, ref _surfacePointer, ref _watch, ref LuminanceNow);
            if (_surface != 0 && _over != _surface && PointerNow.Inside)
            {
                // Over another of the game's surfaces: not this one's pointer. The wheel is whoever's it is.
                var wheel = PointerNow.Wheel;
                PointerNow = default;
                PointerNow.Wheel = wheel;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is null)
        {
            return;
        }

        // Before anything else: once this returns the game may destroy the surface.
        connection.Forget(ref _surfacePointer, ref _watch, leave: Abandoned);

        bool last;
        lock (DisplaysGate)
        {
            last = --connection.References == 0;
            if (last)
            {
                Displays.Remove(connection.Display);
            }
        }

        if (last)
        {
            connection.Close(leave: Abandoned);
        }
    }

    /// <summary>The listener on one display, shared by the keyboards of that display's surfaces.</summary>
    private sealed partial class Connection
    {
        private readonly WaylandClient _wl;
        private Listener* _listener;
        private int _busy;
        private volatile bool _alive = true;

        private Connection(WaylandClient wl, Listener* listener)
        {
            _wl = wl;
            _listener = listener;
            Display = (nint)listener->Display;
        }

        public nint Display { get; }

        /// <summary>How many keyboards share this. Changed under the lock of the table of displays.</summary>
        public int References { get; set; }

        public bool IsAlive => _alive;

        public static Connection? Create(void* display)
        {
            if (WaylandClient.TryGet() is not { } wl || !wl.Owns(display))
            {
                return null;
            }

            // The oldest of what the compositor offers, what this speaks and what the game's libwayland describes: a
            // proxy of a version the library has no description of would get events the library calls invalid, and an
            // invalid event is fatal to the whole connection, the game's part included.
            var version = Math.Min(MaxSeatVersion, (uint)Math.Max(0, Math.Min(wl.SeatInterface->Version, Math.Min(wl.KeyboardInterface->Version, wl.PointerInterface->Version))));
            if (version == 0)
            {
                return null;
            }

            // The C library's close is bound at its first call. That call is made here, where failing is harmless,
            // and not inside a callback.
            _ = Libc.Close(-1);
            EnsureListenerTables();

            var listener = (Listener*)NativeMemory.AllocZeroed((nuint)sizeof(Listener));
            listener->Display = display;
            listener->SeatVersionLimit = version;
            listener->Queue = wl.DisplayCreateQueue(display);
            if (listener->Queue != null)
            {
                listener->Wrapper = wl.ProxyCreateWrapper(display);
            }

            if (listener->Wrapper != null)
            {
                wl.ProxySetQueue(listener->Wrapper, listener->Queue);

                // wl_display.get_registry, sent through the wrapper so that the registry is born on this queue.
                WlArgument argument = default;
                listener->Registry = wl.ProxyMarshalArrayFlags(listener->Wrapper, DisplayGetRegistry, wl.RegistryInterface, wl.ProxyGetVersion(listener->Wrapper), 0, &argument);
            }

            if (listener->Registry == null)
            {
                if (listener->Wrapper != null)
                {
                    wl.ProxyWrapperDestroy(listener->Wrapper);
                }

                if (listener->Queue != null)
                {
                    wl.EventQueueDestroy(listener->Queue);
                }

                NativeMemory.Free(listener);
                return null;
            }

            _ = wl.ProxyAddListener(listener->Registry, _registryListener, listener);

            // The game may not flush for a long while (a thread asleep in wl_display_dispatch flushed before it slept).
            listener->NeedFlush = 1;
            Flush(wl, listener);
            return new Connection(wl, listener);
        }

        /// <summary>
        /// One poll for one of the keyboards: its state is brought up to date, and the presses heard by this poll
        /// are its own. When another keyboard of the display is polling at this very moment, that one has them:
        /// this one keeps what it knew and has no presses.
        /// </summary>
        public void Poll(
            ref KeyboardState state,
            ref PointerState pointer,
            ref uint pointerSurface,
            bool watchPointer,
            ref int repeatRate,
            ref int repeatDelay,
            ref nint surface,
            ref SurfaceWatch* watch,
            ref DisplayLuminance luminance)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                state.BeginPoll();
                pointer.Wheel = 0;
                return;
            }

            var listener = _listener;
            if (listener == null)
            {
                state = default;
                pointer = default;
                pointerSurface = 0;
                luminance = default;
            }
            else
            {
                if (listener->Dead == 0)
                {
                    if (ForkCanary.InChild)
                    {
                        // The connection is the parent's: nothing is dispatched for it here, and nothing sent.
                        Die(listener);
                    }
                    else
                    {
                        listener->State.BeginPoll();
                        listener->Pointer.Wheel = 0;
                        if (listener->WantPointer != (watchPointer ? 1 : 0))
                        {
                            // The menu opened or closed: the seats' pointers are asked for, or given back.
                            listener->WantPointer = (byte)(watchPointer ? 1 : 0);
                            for (var seat = listener->Seats; seat != null; seat = seat->Next)
                            {
                                MatchPointer(_wl, seat);
                            }
                        }

                        if (!Pump(listener))
                        {
                            Die(listener);
                        }
                    }
                }

                state = listener->State;
                pointer = listener->Pointer;
                pointerSurface = listener->PointerSurface;
                repeatRate = listener->RepeatRate;
                repeatDelay = listener->RepeatDelay;
                Follow(listener, ref surface, ref watch, ref luminance);
            }

            Volatile.Write(ref _busy, 0);
        }

        /// <summary>
        /// The last keyboard of the display is disposed: everything made on the display is destroyed, unless it is
        /// to be left (<paramref name="leave"/>: the display may be gone) or is another process's.
        /// </summary>
        public void Close(bool leave)
        {
            if (ForkCanary.InChild)
            {
                // The child of a fork. Nothing on the display is this process's to destroy, and if the fork came
                // while a thread of the parent was in a poll, the flag below is taken by a thread that does not
                // exist here: waiting for it would never end.
                _listener = null;
                _alive = false;
                return;
            }

            // A poll in flight is on the display right now, dispatching: wait it out.
            var wait = default(SpinWait);
            while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                wait.SpinOnce();
            }

            var listener = _listener;
            _listener = null;
            _alive = false;
            if (listener != null && !leave)
            {
                Destroy(listener);
                NativeMemory.Free(listener);
            }

            Volatile.Write(ref _busy, 0);
        }

        /// <summary>
        /// Dispatches what has been read for this queue. False when the display is dead.
        /// <para>
        /// The socket is not read here. Whichever thread reads it sorts every event into the queue of its object, and
        /// the game reads it for its own events (and its Vulkan driver does, inside the present that follows this)
        /// at least once a frame: a key is heard here a frame later at the worst. Reading it from here as well was
        /// tried and measured: libwayland lets the last of the threads that announced a read do the reading and has
        /// the others sleep until it has, so with a game's event thread waiting in <c>poll</c>, as most have, the
        /// presenting thread slept until that thread was scheduled. At 3840 by 2160 and 120 frames a second that took
        /// a converted present from 4.75 to 6.25 microseconds at the median and from 12 to 31 at the 99th percentile,
        /// for a key heard a few milliseconds sooner.
        /// </para>
        /// </summary>
        private bool Pump(Listener* listener)
        {
            var wl = _wl;

            // What an earlier poll asked for and could not send.
            Flush(wl, listener);
            if (wl.DisplayDispatchQueuePending(listener->Display, listener->Queue) < 0)
            {
                return false;
            }

            // What the callbacks asked for (binding a seat, getting or releasing a keyboard).
            Flush(wl, listener);
            return true;
        }

        /// <summary>The display is dead, or not this process's to use. Nothing is held, and nothing more is asked of it.</summary>
        private void Die(Listener* listener)
        {
            listener->Dead = 1;
            listener->State = default;
            listener->Pointer = default;
            _alive = false;
        }

        /// <summary>Destroys everything that was made on the game's display, the queue last.</summary>
        private void Destroy(Listener* listener)
        {
            var wl = _wl;
            var live = listener->Dead == 0;

            // What is still queued is dispatched first, so that nothing is left for a queue that is about to go.
            // (An undelivered keymap is an open file descriptor; the handler closes it, and so does libwayland for
            // an event it throws away.)
            if (live && wl.DisplayDispatchQueuePending(listener->Display, listener->Queue) < 0)
            {
                live = false;
            }

            while (listener->Seats != null)
            {
                var seat = listener->Seats;
                listener->Seats = seat->Next;
                DestroySeat(wl, seat, live);
            }

            // Every keyboard has let go of its watch by now, except one that was abandoned: its watch is only freed.
            DropColourManager(wl, listener, live);
            while (listener->Watches != null)
            {
                var watch = listener->Watches;
                listener->Watches = watch->Next;
                NativeMemory.Free(watch);
            }

            // A registry has no destructor request of its own (wl_fixes.destroy_registry, libwayland 1.24, is not
            // used here): the compositor keeps its side until the game disconnects.
            wl.ProxyDestroy(listener->Registry);
            wl.ProxyWrapperDestroy(listener->Wrapper);
            if (live)
            {
                _ = wl.DisplayFlush(listener->Display);
            }

            // Last: a queue must outlive the proxies assigned to it. Events still in it are freed with it.
            wl.EventQueueDestroy(listener->Queue);
        }
    }

    private static void Flush(WaylandClient wl, Listener* listener)
    {
        // A flush that fails because the socket is full is tried again at the next poll; one that fails because
        // the display is dead is found out by the dispatch.
        if (listener->NeedFlush != 0 && wl.DisplayFlush(listener->Display) >= 0)
        {
            listener->NeedFlush = 0;
        }
    }

    private static void EnsureListenerTables()
    {
        lock (TablesGate)
        {
            if (_pointerListener != null)
            {
                return;
            }

            // libwayland keeps the pointer it is given for as long as the proxy lives, and calls through it with the
            // C signature of each event, in the order of the protocol. One block for all four, never freed. The
            // pointer's is every event up to version 9, the newest spoken here (MaxSeatVersion).
            var table = (void**)NativeMemory.AllocZeroed(21, (nuint)sizeof(void*));
            table[0] = (delegate* unmanaged<void*, void*, uint, byte*, uint, void>)&OnGlobal;
            table[1] = (delegate* unmanaged<void*, void*, uint, void>)&OnGlobalRemove;
            table[2] = (delegate* unmanaged<void*, void*, uint, void>)&OnSeatCapabilities;
            table[3] = (delegate* unmanaged<void*, void*, byte*, void>)&OnSeatName;
            table[4] = (delegate* unmanaged<void*, void*, uint, int, uint, void>)&OnKeymap;
            table[5] = (delegate* unmanaged<void*, void*, uint, void*, WlArray*, void>)&OnEnter;
            table[6] = (delegate* unmanaged<void*, void*, uint, void*, void>)&OnLeave;
            table[7] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnKey;
            table[8] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, uint, void>)&OnModifiers;
            table[9] = (delegate* unmanaged<void*, void*, int, int, void>)&OnRepeatInfo;
            table[10] = (delegate* unmanaged<void*, void*, uint, void*, int, int, void>)&OnPointerEnter;
            table[11] = (delegate* unmanaged<void*, void*, uint, void*, void>)&OnPointerLeave;
            table[12] = (delegate* unmanaged<void*, void*, uint, int, int, void>)&OnPointerMotion;
            table[13] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnPointerButton;
            table[14] = (delegate* unmanaged<void*, void*, uint, uint, int, void>)&OnPointerAxis;
            table[15] = (delegate* unmanaged<void*, void*, void>)&OnPointerFrame;
            table[16] = (delegate* unmanaged<void*, void*, uint, void>)&OnPointerAxisSource;
            table[17] = (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisStop;
            table[18] = (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisDiscrete;
            table[19] = (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisValue120;
            table[20] = (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisRelativeDirection;
            _registryListener = table;
            _seatListener = table + 2;
            _keyboardListener = table + 4;
            MakeColourTables();
            _pointerListener = table + 10;
        }
    }

    // The callbacks. libwayland calls them from wl_display_dispatch_queue_pending, so on the thread that is in Poll
    // (or in Dispose) and nowhere else. No exception may leave one: they touch unmanaged memory only, and the one
    // call that can throw is caught.

    /// <summary><c>wl_registry.global</c>: every <c>wl_seat</c> is bound, the ones that appear later too.</summary>
    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, void* registry, uint name, byte* interfaceName, uint version)
    {
        var listener = (Listener*)data;
        if (listener == null || interfaceName == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        if (IsColourManager(interfaceName))
        {
            BindColourManager(wl, listener, registry, name);
            return;
        }

        if (!IsSeat(interfaceName))
        {
            return;
        }

        Seat* seat;
        try
        {
            seat = (Seat*)NativeMemory.AllocZeroed((nuint)sizeof(Seat));
        }
        catch (OutOfMemoryException)
        {
            return;
        }

        // wl_registry.bind(name, interface, version, new_id).
        var bound = Math.Min(version, listener->SeatVersionLimit);
        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = name;
        arguments[1].String = wl.SeatInterface->Name;
        arguments[2].UInt = bound;
        arguments[3].Object = null;
        var proxy = wl.ProxyMarshalArrayFlags(registry, RegistryBind, wl.SeatInterface, bound, 0, arguments);
        if (proxy == null)
        {
            NativeMemory.Free(seat);
            return;
        }

        seat->Owner = listener;
        seat->Proxy = proxy;
        seat->Name = name;
        seat->Version = bound;
        seat->Next = listener->Seats;
        listener->Seats = seat;
        _ = wl.ProxyAddListener(proxy, _seatListener, seat);
        listener->NeedFlush = 1;
    }

    /// <summary><c>wl_registry.global_remove</c>: a seat that is gone takes its keyboard, and what it held, with it.</summary>
    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, void* registry, uint name)
    {
        var listener = (Listener*)data;
        if (listener == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        for (var link = &listener->Seats; *link != null; link = &(*link)->Next)
        {
            var seat = *link;
            if (seat->Name == name)
            {
                *link = seat->Next;
                DestroySeat(wl, seat, send: true);
                listener->NeedFlush = 1;
                return;
            }
        }

        if (listener->ColourManager != null && listener->ColourManagerName == name)
        {
            DropColourManager(wl, listener, send: true);
            listener->NeedFlush = 1;
        }
    }

    /// <summary><c>wl_seat.capabilities</c>: a keyboard is asked for when the seat has one and released when it has not.</summary>
    [UnmanagedCallersOnly]
    private static void OnSeatCapabilities(void* data, void* proxy, uint capabilities)
    {
        var seat = (Seat*)data;
        if (seat == null || WaylandClient.Loaded is not { } wl)
        {
            return;
        }

        var hasKeyboard = (capabilities & CapabilityKeyboard) != 0;
        if (hasKeyboard && seat->Keyboard == null)
        {
            // wl_seat.get_keyboard(new_id).
            WlArgument argument = default;
            seat->Keyboard = wl.ProxyMarshalArrayFlags(seat->Proxy, SeatGetKeyboard, wl.KeyboardInterface, seat->Version, 0, &argument);
            if (seat->Keyboard != null)
            {
                _ = wl.ProxyAddListener(seat->Keyboard, _keyboardListener, seat);
            }

            seat->Owner->NeedFlush = 1;
        }
        else if (!hasKeyboard && seat->Keyboard != null)
        {
            DestroyKeyboard(wl, seat, send: true);
            seat->Owner->NeedFlush = 1;
        }

        seat->Capabilities = capabilities;
        MatchPointer(wl, seat);
    }

    /// <summary>
    /// The seat's pointer is had while it is wanted and the seat has one, and given back otherwise. A pointer made
    /// while it is already over one of the game's surfaces is told so at once, as a new keyboard is told of the focus.
    /// </summary>
    private static void MatchPointer(WaylandClient wl, Seat* seat)
    {
        var wanted = seat->Owner->WantPointer != 0 && (seat->Capabilities & CapabilityPointer) != 0;
        if (wanted && seat->Pointer == null)
        {
            // wl_seat.get_pointer(new_id).
            WlArgument argument = default;
            seat->Pointer = wl.ProxyMarshalArrayFlags(seat->Proxy, SeatGetPointer, wl.PointerInterface, seat->Version, 0, &argument);
            if (seat->Pointer != null)
            {
                _ = wl.ProxyAddListener(seat->Pointer, _pointerListener, seat);
            }

            seat->Owner->NeedFlush = 1;
        }
        else if (!wanted && seat->Pointer != null)
        {
            DestroyPointer(wl, seat, send: true);
            seat->Owner->NeedFlush = 1;
        }
    }

    /// <summary><c>wl_pointer.enter</c>: the pointer is over one of this client's surfaces, at this place in it (24.8 fixed point).</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerEnter(void* data, void* pointer, uint serial, void* surface, int x, int y)
    {
        var seat = (Seat*)data;
        if (seat == null)
        {
            return;
        }

        seat->PointerInside = 1;
        seat->Buttons = 0;
        seat->OthersDown = 0;
        seat->AxisPending = 0;
        seat->NotchesPending = 0;
        var listener = seat->Owner;

        // Null when the surface was destroyed as the event came: it is over nothing a keyboard was made for.
        listener->PointerSurface = surface != null && WaylandClient.Loaded is { } wl ? wl.ProxyGetId(surface) : 0;
        listener->Pointer.X = x / 256f;
        listener->Pointer.Y = y / 256f;
        SumPointers(listener);
    }

    /// <summary><c>wl_pointer.leave</c>: it is somebody else's, and nothing of this seat's is held here any more.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerLeave(void* data, void* pointer, uint serial, void* surface)
    {
        var seat = (Seat*)data;
        if (seat != null)
        {
            DropPointer(seat);
        }
    }

    /// <summary><c>wl_pointer.motion</c>.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerMotion(void* data, void* pointer, uint time, int x, int y)
    {
        var seat = (Seat*)data;
        if (seat != null && seat->PointerInside != 0)
        {
            seat->Owner->Pointer.X = x / 256f;
            seat->Owner->Pointer.Y = y / 256f;
        }
    }

    /// <summary>
    /// <c>wl_pointer.button</c>: an evdev button going down or up. The three the menu knows are kept, and of the
    /// others how many are down.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnPointerButton(void* data, void* pointer, uint serial, uint time, uint button, uint state)
    {
        var seat = (Seat*)data;
        if (seat == null || seat->PointerInside == 0)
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
            seat->Buttons = (byte)(state == KeyPressed ? seat->Buttons | (byte)which : seat->Buttons & ~(byte)which);
        }
        else
        {
            // Several may be down at once, and the last to come up is the one that counts.
            seat->OthersDown = (byte)(state == KeyPressed ? Math.Min(seat->OthersDown + 1, byte.MaxValue) : Math.Max(seat->OthersDown - 1, 0));
            seat->Buttons = (byte)(seat->OthersDown != 0 ? seat->Buttons | (byte)PointerButtons.Other : seat->Buttons & ~(byte)PointerButtons.Other);
        }

        SumPointers(seat->Owner);
    }

    /// <summary>
    /// <c>wl_pointer.axis</c>: scrolling, in the pointer's own units, positive towards the user. Kept until the
    /// frame ends, where it counts only if nothing said the same turn in notches.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxis(void* data, void* pointer, uint time, uint axis, int value)
    {
        var seat = (Seat*)data;
        if (seat == null || seat->PointerInside == 0 || axis != AxisVertical)
        {
            return;
        }

        seat->AxisPending += value;
        if (seat->Version < PointerFrameSince)
        {
            EndPointerFrame(seat);
        }
    }

    /// <summary><c>wl_pointer.frame</c> (from version 5): the events since the last one belong together.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerFrame(void* data, void* pointer)
    {
        var seat = (Seat*)data;
        if (seat != null)
        {
            EndPointerFrame(seat);
        }
    }

    /// <summary><c>wl_pointer.axis_source</c> (from version 5): not needed.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisSource(void* data, void* pointer, uint source)
    {
    }

    /// <summary><c>wl_pointer.axis_stop</c> (from version 5): not needed.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisStop(void* data, void* pointer, uint time, uint axis)
    {
    }

    /// <summary><c>wl_pointer.axis_discrete</c> (versions 5 to 7): a wheel's turn in whole notches.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisDiscrete(void* data, void* pointer, uint axis, int discrete)
    {
        var seat = (Seat*)data;
        if (seat != null && seat->PointerInside != 0 && axis == AxisVertical)
        {
            seat->NotchesPending += discrete * PointerState.WheelNotch;
        }
    }

    /// <summary><c>wl_pointer.axis_value120</c> (from version 8): a wheel's turn in 120ths of a notch.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisValue120(void* data, void* pointer, uint axis, int value120)
    {
        var seat = (Seat*)data;
        if (seat != null && seat->PointerInside != 0 && axis == AxisVertical)
        {
            seat->NotchesPending += value120;
        }
    }

    /// <summary><c>wl_pointer.axis_relative_direction</c> (from version 9): not needed.</summary>
    [UnmanagedCallersOnly]
    private static void OnPointerAxisRelativeDirection(void* data, void* pointer, uint axis, uint direction)
    {
    }

    /// <summary>What a frame of the pointer scrolled goes to the wheel: in notches where the compositor said so.</summary>
    private static void EndPointerFrame(Seat* seat)
    {
        // The protocol counts towards the user as positive; the wheel here turns away from the user as positive.
        var turned = seat->NotchesPending != 0 ? seat->NotchesPending : (int)((long)seat->AxisPending * PointerState.WheelNotch / AxisUnitsPerNotch);
        seat->AxisPending = 0;
        seat->NotchesPending = 0;
        if (turned != 0)
        {
            seat->Owner->Pointer.Wheel -= turned;
        }
    }

    /// <summary>The seat's pointer is no longer over the game: nothing of it is held.</summary>
    private static void DropPointer(Seat* seat)
    {
        seat->PointerInside = 0;
        seat->Buttons = 0;
        seat->OthersDown = 0;
        seat->AxisPending = 0;
        seat->NotchesPending = 0;
        SumPointers(seat->Owner);
    }

    /// <summary>The pointer as a whole: over the game while any seat's is, holding what any of them holds.</summary>
    private static void SumPointers(Listener* listener)
    {
        var inside = false;
        var buttons = 0;
        for (var seat = listener->Seats; seat != null; seat = seat->Next)
        {
            if (seat->PointerInside != 0)
            {
                inside = true;
                buttons |= seat->Buttons;
            }
        }

        listener->Pointer.Inside = inside;
        listener->Pointer.Buttons = (PointerButtons)buttons;
        if (!inside)
        {
            listener->Pointer.X = 0;
            listener->Pointer.Y = 0;
            listener->PointerSurface = 0;
        }
    }

    /// <summary><c>wl_seat.name</c> (from version 2): not needed.</summary>
    [UnmanagedCallersOnly]
    private static void OnSeatName(void* data, void* proxy, byte* name)
    {
    }

    /// <summary>
    /// <c>wl_keyboard.keymap</c>: the descriptor is this listener's own copy and must be closed, or every keymap the
    /// compositor sends (one per layout change) leaks one in the game. It is not mapped: key codes are enough.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnKeymap(void* data, void* keyboard, uint format, int descriptor, uint size)
    {
        if (descriptor >= 0)
        {
            _ = Libc.Close(descriptor);
        }
    }

    /// <summary>
    /// <c>wl_keyboard.enter</c>: one of this client's surfaces has the keyboard (no other client's enter is ever
    /// sent here). The array is what is down at this moment: held, not pressed.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnEnter(void* data, void* keyboard, uint serial, void* surface, WlArray* keys)
    {
        var seat = (Seat*)data;
        if (seat == null)
        {
            return;
        }

        var listener = seat->Owner;
        if (seat->Focused != 0)
        {
            DropKeys(seat);
        }

        seat->Focused = 1;
        listener->State.GainFocus();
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
                seat->Down.Set((int)codes[i], true);
                listener->State.Hold((int)codes[i]);
            }
        }
    }

    /// <summary><c>wl_keyboard.leave</c>: every key of this seat is up, whatever the user is still holding.</summary>
    [UnmanagedCallersOnly]
    private static void OnLeave(void* data, void* keyboard, uint serial, void* surface)
    {
        var seat = (Seat*)data;
        if (seat != null)
        {
            DropKeys(seat);
        }
    }

    /// <summary><c>wl_keyboard.key</c>: an evdev code going down or up. Counts only between enter and leave.</summary>
    [UnmanagedCallersOnly]
    private static void OnKey(void* data, void* keyboard, uint serial, uint time, uint key, uint state)
    {
        var seat = (Seat*)data;
        if (seat == null || seat->Focused == 0 || key is 0 or >= KeyboardState.KeyCount)
        {
            return;
        }

        var code = (int)key;
        var listener = seat->Owner;
        if (state == KeyPressed && !seat->Down.Get(code))
        {
            // A press only if no other seat is holding the same key: the key must come up before it counts again.
            seat->Down.Set(code, true);
            _ = listener->State.Press(code);
        }
        else if (state == KeyReleased && seat->Down.Get(code))
        {
            seat->Down.Set(code, false);
            if (!HeldByAnotherSeat(listener, seat, code))
            {
                listener->State.Release(code);
            }
        }
    }

    /// <summary>
    /// <c>wl_keyboard.modifiers</c>: ignored. It is the keymap's view (latched, locked, layout group), and reading
    /// it needs the keymap; the modifiers here are the modifier keys.
    /// </summary>
    [UnmanagedCallersOnly]
    private static void OnModifiers(void* data, void* keyboard, uint serial, uint depressed, uint latched, uint locked, uint group)
    {
    }

    /// <summary><c>wl_keyboard.repeat_info</c> (from version 4): kept for whoever repeats keys (the menu).</summary>
    [UnmanagedCallersOnly]
    private static void OnRepeatInfo(void* data, void* keyboard, int rate, int delay)
    {
        var seat = (Seat*)data;
        if (seat != null)
        {
            seat->Owner->RepeatRate = rate;
            seat->Owner->RepeatDelay = delay;
        }
    }

    /// <summary>The seat no longer has the focus: its keys are up, and so is the keyboard as a whole if no other seat has it.</summary>
    private static void DropKeys(Seat* seat)
    {
        var listener = seat->Owner;
        seat->Focused = 0;
        for (var word = 0; word < KeyBits.Words; word++)
        {
            var bits = seat->Down[word];
            seat->Down[word] = 0;
            while (bits != 0)
            {
                var code = (word << 6) + BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                if (!HeldByAnotherSeat(listener, seat, code))
                {
                    listener->State.Release(code);
                }
            }
        }

        for (var other = listener->Seats; other != null; other = other->Next)
        {
            if (other->Focused != 0)
            {
                return;
            }
        }

        listener->State.LoseFocus();
    }

    /// <summary>Whether a global's interface is <c>wl_seat</c>. Compared a byte at a time: the name ends where it ends.</summary>
    private static bool IsSeat(byte* interfaceName)
    {
        var seat = "wl_seat\0"u8;
        for (var i = 0; i < seat.Length; i++)
        {
            if (interfaceName[i] != seat[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool HeldByAnotherSeat(Listener* listener, Seat* seat, int code)
    {
        for (var other = listener->Seats; other != null; other = other->Next)
        {
            if (other != seat && other->Down.Get(code))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Destroys a seat's keyboard proxy: with the <c>release</c> request where the version has one (3), so that the
    /// compositor frees its side, and without where it has not or where nothing can be sent any more.
    /// </summary>
    private static void DestroyKeyboard(WaylandClient wl, Seat* seat, bool send)
    {
        if (seat->Keyboard == null)
        {
            return;
        }

        if (send && seat->Version >= KeyboardReleaseSince)
        {
            WlArgument none = default;
            _ = wl.ProxyMarshalArrayFlags(seat->Keyboard, KeyboardRelease, null, seat->Version, WaylandClient.MarshalDestroy, &none);
        }
        else
        {
            wl.ProxyDestroy(seat->Keyboard);
        }

        seat->Keyboard = null;
        DropKeys(seat);
    }

    /// <summary>Destroys a seat that has already been taken off the list: its keyboard, its proxy (<c>release</c> from version 5), its memory.</summary>
    private static void DestroyPointer(WaylandClient wl, Seat* seat, bool send)
    {
        if (seat->Pointer == null)
        {
            return;
        }

        if (send && seat->Version >= PointerReleaseSince)
        {
            WlArgument none = default;
            _ = wl.ProxyMarshalArrayFlags(seat->Pointer, PointerRelease, null, seat->Version, WaylandClient.MarshalDestroy, &none);
        }
        else
        {
            wl.ProxyDestroy(seat->Pointer);
        }

        seat->Pointer = null;
        DropPointer(seat);
    }

    private static void DestroySeat(WaylandClient wl, Seat* seat, bool send)
    {
        // Its keys go with its keyboard. The seat is off the list by now, so only the others still count as holding
        // a key or having the focus.
        DestroyKeyboard(wl, seat, send);
        DestroyPointer(wl, seat, send);

        if (send && seat->Version >= SeatReleaseSince)
        {
            WlArgument none = default;
            _ = wl.ProxyMarshalArrayFlags(seat->Proxy, SeatRelease, null, seat->Version, WaylandClient.MarshalDestroy, &none);
        }
        else
        {
            wl.ProxyDestroy(seat->Proxy);
        }

        NativeMemory.Free(seat);
    }

    /// <summary>What one listener keeps, in unmanaged memory: the callbacks are handed a pointer to it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Listener
    {
        public void* Display;
        public void* Queue;
        public void* Wrapper;
        public void* Registry;
        public Seat* Seats;

        /// <summary>Every seat's keys together. Copied to <see cref="GameKeyboard.State"/> at the end of each poll.</summary>
        public KeyboardState State;

        /// <summary>Every seat's pointer together, while it is wanted. Copied to <see cref="GameKeyboard.Mouse"/> at the end of each poll.</summary>
        public PointerState Pointer;

        /// <summary>The object id of the surface the pointer last came over; 0 while it is over none of the game's.</summary>
        public uint PointerSurface;
        public uint SeatVersionLimit;
        public int RepeatRate;
        public int RepeatDelay;

        /// <summary>A callback has sent a request.</summary>
        public byte NeedFlush;

        /// <summary>The display reported an error, or this is the child of a fork: nothing more is asked of it.</summary>
        public byte Dead;

        /// <summary>The last poll wanted the pointer followed.</summary>
        public byte WantPointer;

        /// <summary>The compositor's <c>wp_color_manager_v1</c>, where it has one, and the name the registry gave it.</summary>
        public void* ColourManager;
        public uint ColourManagerName;

        /// <summary>The surfaces whose displays are asked about.</summary>
        public SurfaceWatch* Watches;
    }

    /// <summary>One <c>wl_seat</c> and its keyboard. Two seats are two users' keyboards: each has its own focus and keys.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Seat
    {
        public Listener* Owner;
        public Seat* Next;
        public void* Proxy;
        public void* Keyboard;

        /// <summary>The seat's <c>wl_pointer</c>, while the pointer is wanted and the seat has one.</summary>
        public void* Pointer;
        public uint Capabilities;
        public int AxisPending;
        public int NotchesPending;
        public byte PointerInside;
        public byte Buttons;

        /// <summary>How many buttons other than the menu's three are down.</summary>
        public byte OthersDown;

        /// <summary>The registry's name for the global, which is how its removal is announced.</summary>
        public uint Name;
        public uint Version;
        public KeyBits Down;
        public byte Focused;
    }
}
