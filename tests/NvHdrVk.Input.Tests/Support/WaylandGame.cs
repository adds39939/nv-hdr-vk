using System.Runtime.InteropServices;
using NvHdrVk.Input.Interop;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// The test process playing the game: a Wayland client made with libwayland-client as a toolkit would make one. It
/// connects, binds <c>wl_compositor</c> and creates a surface, optionally binds the seat and listens to its keyboard
/// on the default queue, and then a thread of its own sits in <c>wl_display_dispatch</c>, as a game's event thread
/// does. The listener under test is given <see cref="Display"/>, as the layer is given the game's.
/// </summary>
internal sealed unsafe partial class WaylandGame : IDisposable
{
    private const string Library = "libwayland-client.so.0";

    private static readonly Lock Gate = new();
    private static void** _listeners;
    private static void* _registryInterface;
    private static void* _compositorInterface;
    private static void* _surfaceInterface;
    private static void* _seatInterface;
    private static void* _keyboardInterface;
    private static void* _callbackInterface;

    private readonly void* _display;
    private readonly Seen* _seen;
    private void* _registry;
    private void* _compositor;
    private void* _surface;
    private void* _secondSurface;
    private void* _seat;
    private void* _keyboard;
    private Thread? _thread;

    private WaylandGame(void* display)
    {
        _display = display;
        _seen = (Seen*)NativeMemory.AllocZeroed((nuint)sizeof(Seen));
    }

    /// <summary>The game's <c>wl_display*</c>.</summary>
    public nint Display => (nint)_display;

    /// <summary>The game's <c>wl_surface*</c>: the one its picture would be on.</summary>
    public nint Surface => (nint)_surface;

    /// <summary>
    /// A second surface of the game's, as a title bar it draws itself is, or another window: the compositor's
    /// surface 1. Sent, not waited for: the compositor's <c>await-surfaces</c> says when it is there.
    /// </summary>
    public nint AddSurface()
    {
        Assert.True(_secondSurface == null);
        WlArgument none = default;
        _secondSurface = Wl.ProxyMarshalArrayFlags(_compositor, 0, _surfaceInterface, Wl.ProxyGetVersion(_compositor), 0, &none);
        Assert.True(_secondSurface != null);
        _ = Wl.DisplayFlush(_display);
        return (nint)_secondSurface;
    }

    /// <summary>What the game's own listeners, on its default queue, have been told so far.</summary>
    public int Globals => Volatile.Read(ref _seen->Globals);

    public int Keymaps => Volatile.Read(ref _seen->Keymaps);

    public int Enters => Volatile.Read(ref _seen->Enters);

    public int Leaves => Volatile.Read(ref _seen->Leaves);

    public long KeyEvents => Volatile.Read(ref _seen->Keys);

    /// <summary>The display's error, as <c>errno</c>; 0 while it works.</summary>
    public int Error => Wl.DisplayGetError(_display);

    /// <summary>True once the game's thread has left <c>wl_display_dispatch</c> for good: stopped, or the display died.</summary>
    public bool DispatchEnded => _thread is { IsAlive: false };

    /// <summary>
    /// Connects to the compositor at <paramref name="socketPath"/> (an absolute path: the environment is not
    /// consulted) and creates a surface.
    /// </summary>
    /// <param name="ownKeyboard">The game listens to the keyboard of the first seat itself, as most games do.</param>
    public static WaylandGame Connect(string socketPath, bool ownKeyboard)
    {
        EnsureLibrary();
        var display = Wl.DisplayConnect(socketPath);
        Assert.True(display != null, $"no connection to {socketPath}");
        var game = new WaylandGame(display);
        game.SetUp(ownKeyboard);
        return game;
    }

    /// <summary>Starts the game's event thread.</summary>
    public void StartDispatching()
    {
        _thread = new Thread(() =>
        {
            while (Volatile.Read(ref _seen->Stop) == 0 && Wl.DisplayDispatch(_display) >= 0)
            {
            }
        })
        {
            IsBackground = true,
            Name = "game: wl_display_dispatch",
        };
        _thread.Start();
    }

    /// <summary>Stops the game's event thread. Fails the test when it does not come back: that is a deadlock.</summary>
    public void StopDispatching()
    {
        if (_thread is null)
        {
            return;
        }

        // The thread is asleep in poll: wl_display.sync is answered with an event for its queue, which wakes it.
        Volatile.Write(ref _seen->Stop, 1);
        WlArgument argument = default;
        var callback = Wl.ProxyMarshalArrayFlags(_display, 0, _callbackInterface, 1, 0, &argument);
        _ = Wl.DisplayFlush(_display);
        var ended = _thread.Join(TimeSpan.FromSeconds(30));
        if (callback != null)
        {
            Wl.ProxyDestroy(callback);
        }

        Assert.True(ended, "the game's thread did not come back from wl_display_dispatch");
        _thread = null;
    }

    public void Dispose()
    {
        StopDispatching();
        Destroy(ref _keyboard);
        Destroy(ref _seat);
        Destroy(ref _secondSurface);
        Destroy(ref _surface);
        Destroy(ref _compositor);
        Destroy(ref _registry);
        Wl.DisplayDisconnect(_display);
        NativeMemory.Free(_seen);
    }

    private static void Destroy(ref void* proxy)
    {
        if (proxy != null)
        {
            Wl.ProxyDestroy(proxy);
            proxy = null;
        }
    }

    private void SetUp(bool ownKeyboard)
    {
        WlArgument none = default;
        _registry = Wl.ProxyMarshalArrayFlags(_display, 1, _registryInterface, Wl.ProxyGetVersion(_display), 0, &none);
        Assert.True(_registry != null);
        _ = Wl.ProxyAddListener(_registry, _listeners, _seen);
        Assert.True(Wl.DisplayRoundtrip(_display) >= 0, "the first round trip failed");
        Assert.True(_seen->CompositorName != 0, "the compositor offers no wl_compositor");

        _compositor = Bind(_seen->CompositorName, _compositorInterface, Math.Min(_seen->CompositorVersion, 4));
        _surface = Wl.ProxyMarshalArrayFlags(_compositor, 0, _surfaceInterface, Wl.ProxyGetVersion(_compositor), 0, &none);
        Assert.True(_surface != null);
        if (ownKeyboard)
        {
            Assert.True(_seen->SeatName != 0, "the compositor offers no wl_seat");
            _seat = Bind(_seen->SeatName, _seatInterface, Math.Min(_seen->SeatVersion, 5));
            _ = Wl.ProxyAddListener(_seat, _listeners + 2, _seen);
            _keyboard = Wl.ProxyMarshalArrayFlags(_seat, 1, _keyboardInterface, Wl.ProxyGetVersion(_seat), 0, &none);
            Assert.True(_keyboard != null);
            _ = Wl.ProxyAddListener(_keyboard, _listeners + 4, _seen);
        }

        Assert.True(Wl.DisplayRoundtrip(_display) >= 0, "the second round trip failed");
    }

    private void* Bind(uint name, void* @interface, uint version)
    {
        var arguments = stackalloc WlArgument[4];
        arguments[0].UInt = name;
        arguments[1].String = ((WlInterface*)@interface)->Name;
        arguments[2].UInt = version;
        arguments[3].Object = null;
        var proxy = Wl.ProxyMarshalArrayFlags(_registry, 0, @interface, version, 0, arguments);
        Assert.True(proxy != null);
        return proxy;
    }

    private static void EnsureLibrary()
    {
        lock (Gate)
        {
            if (_listeners != null)
            {
                return;
            }

            if (!NativeLibrary.TryLoad(Library, out var library))
            {
                Artifacts.Missing($"{Library} is not installed");
            }

            _registryInterface = (void*)NativeLibrary.GetExport(library, "wl_registry_interface");
            _compositorInterface = (void*)NativeLibrary.GetExport(library, "wl_compositor_interface");
            _surfaceInterface = (void*)NativeLibrary.GetExport(library, "wl_surface_interface");
            _seatInterface = (void*)NativeLibrary.GetExport(library, "wl_seat_interface");
            _keyboardInterface = (void*)NativeLibrary.GetExport(library, "wl_keyboard_interface");
            _callbackInterface = (void*)NativeLibrary.GetExport(library, "wl_callback_interface");

            var table = (void**)NativeMemory.AllocZeroed(10, (nuint)sizeof(void*));
            table[0] = (delegate* unmanaged<void*, void*, uint, byte*, uint, void>)&OnGlobal;
            table[1] = (delegate* unmanaged<void*, void*, uint, void>)&OnGlobalRemove;
            table[2] = (delegate* unmanaged<void*, void*, uint, void>)&OnCapabilities;
            table[3] = (delegate* unmanaged<void*, void*, byte*, void>)&OnName;
            table[4] = (delegate* unmanaged<void*, void*, uint, int, uint, void>)&OnKeymap;
            table[5] = (delegate* unmanaged<void*, void*, uint, void*, void*, void>)&OnEnter;
            table[6] = (delegate* unmanaged<void*, void*, uint, void*, void>)&OnLeave;
            table[7] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnKey;
            table[8] = (delegate* unmanaged<void*, void*, uint, uint, uint, uint, uint, void>)&OnModifiers;
            table[9] = (delegate* unmanaged<void*, void*, int, int, void>)&OnRepeatInfo;
            _listeners = table;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, void* registry, uint name, byte* interfaceName, uint version)
    {
        var seen = (Seen*)data;
        seen->Globals++;
        var text = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(interfaceName);
        if (text.SequenceEqual("wl_compositor"u8))
        {
            seen->CompositorName = name;
            seen->CompositorVersion = version;
        }
        else if (text.SequenceEqual("wl_seat"u8) && seen->SeatName == 0)
        {
            seen->SeatName = name;
            seen->SeatVersion = version;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, void* registry, uint name) => ((Seen*)data)->GlobalsRemoved++;

    [UnmanagedCallersOnly]
    private static void OnCapabilities(void* data, void* seat, uint capabilities) => ((Seen*)data)->Capabilities++;

    [UnmanagedCallersOnly]
    private static void OnName(void* data, void* seat, byte* name)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnKeymap(void* data, void* keyboard, uint format, int descriptor, uint size)
    {
        _ = Wl.Close(descriptor);
        ((Seen*)data)->Keymaps++;
    }

    [UnmanagedCallersOnly]
    private static void OnEnter(void* data, void* keyboard, uint serial, void* surface, void* keys) => ((Seen*)data)->Enters++;

    [UnmanagedCallersOnly]
    private static void OnLeave(void* data, void* keyboard, uint serial, void* surface) => ((Seen*)data)->Leaves++;

    [UnmanagedCallersOnly]
    private static void OnKey(void* data, void* keyboard, uint serial, uint time, uint key, uint state) => ((Seen*)data)->Keys++;

    [UnmanagedCallersOnly]
    private static void OnModifiers(void* data, void* keyboard, uint serial, uint depressed, uint latched, uint locked, uint group)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnRepeatInfo(void* data, void* keyboard, int rate, int delay)
    {
    }

    /// <summary>What the game's listeners write, in unmanaged memory as a C program's would be.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Seen
    {
        public uint CompositorName;
        public uint CompositorVersion;
        public uint SeatName;
        public uint SeatVersion;
        public int Globals;
        public int GlobalsRemoved;
        public int Capabilities;
        public int Keymaps;
        public int Enters;
        public int Leaves;
        public long Keys;
        public int Stop;
    }

    private static partial class Wl
    {
        [LibraryImport(Library, EntryPoint = "wl_display_connect", StringMarshalling = StringMarshalling.Utf8)]
        public static partial void* DisplayConnect(string name);

        [LibraryImport(Library, EntryPoint = "wl_display_disconnect")]
        public static partial void DisplayDisconnect(void* display);

        [LibraryImport(Library, EntryPoint = "wl_display_dispatch")]
        public static partial int DisplayDispatch(void* display);

        [LibraryImport(Library, EntryPoint = "wl_display_roundtrip")]
        public static partial int DisplayRoundtrip(void* display);

        [LibraryImport(Library, EntryPoint = "wl_display_get_error")]
        public static partial int DisplayGetError(void* display);

        [LibraryImport(Library, EntryPoint = "wl_display_flush")]
        public static partial int DisplayFlush(void* display);

        [LibraryImport(Library, EntryPoint = "wl_proxy_marshal_array_flags")]
        public static partial void* ProxyMarshalArrayFlags(void* proxy, uint opcode, void* @interface, uint version, uint flags, WlArgument* arguments);

        [LibraryImport(Library, EntryPoint = "wl_proxy_add_listener")]
        public static partial int ProxyAddListener(void* proxy, void** implementation, void* data);

        [LibraryImport(Library, EntryPoint = "wl_proxy_destroy")]
        public static partial void ProxyDestroy(void* proxy);

        [LibraryImport(Library, EntryPoint = "wl_proxy_get_version")]
        public static partial uint ProxyGetVersion(void* proxy);

        [LibraryImport("libc", EntryPoint = "close")]
        public static partial int Close(int descriptor);
    }
}
