using System.Runtime.InteropServices;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// The test's own connection to the throwaway X server: it makes the windows a game and its neighbours would have,
/// moves the input focus between them, and presses keys with the XTEST extension. Every call here ends with a round
/// trip, so when it returns the server has done what was asked.
/// </summary>
internal sealed unsafe partial class XClient : IDisposable
{
    private const string Xcb = "libxcb.so.1";
    private const string XcbTest = "libxcb-xtest.so.0";

    /// <summary>The core protocol's event codes, which XTEST takes for what to fake.</summary>
    private const byte KeyPress = 2;
    private const byte KeyRelease = 3;
    private const byte ButtonPress = 4;
    private const byte ButtonRelease = 5;
    private const byte MotionNotify = 6;

    private readonly void* _connection;
    private readonly HashSet<int> _down = [];
    private readonly HashSet<byte> _buttons = [];

    public XClient(string displayName)
    {
        _connection = Connect(displayName, null);
        Assert.True(_connection != null && ConnectionHasError(_connection) == 0, $"no connection to the X server at {displayName}");

        // xcb_screen_t begins with its root window.
        var screens = SetupRootsIterator(GetSetup(_connection));
        Assert.True(screens.Data != null);
        Root = *(uint*)screens.Data;
    }

    public uint Root { get; }

    /// <summary>The focus value for "whatever window the pointer is in": how a server with no window manager starts.</summary>
    public static uint PointerRoot => 1;

    /// <summary>The focus value for "nowhere": keys are dropped.</summary>
    public static uint None => 0;

    /// <summary>Creates a window and maps it, so that it can be given the focus.</summary>
    public uint CreateWindow(uint parent, short x = 0, short y = 0)
    {
        var window = GenerateId(_connection);
        _ = CreateWindow(_connection, 0, window, parent, x, y, 100, 100, 0, 1, 0, 0, null);
        _ = MapWindow(_connection, window);
        Sync();
        return window;
    }

    public void DestroyWindow(uint window)
    {
        _ = DestroyWindow(_connection, window);
        Sync();
    }

    /// <summary>Gives a window (or <see cref="PointerRoot"/>, or <see cref="None"/>) the input focus, and checks that it took.</summary>
    public void Focus(uint window)
    {
        _ = SetInputFocus(_connection, 0, window, 0);
        Assert.Equal(window, Sync());
    }

    /// <summary>A key goes down or up, by its evdev code.</summary>
    public void Key(int code, bool down)
    {
        _ = FakeInput(_connection, down ? KeyPress : KeyRelease, (byte)(code + 8), 0, 0, 0, 0, 0);
        if (down)
        {
            _down.Add(code);
        }
        else
        {
            _down.Remove(code);
        }

        Sync();
    }

    /// <summary>The pointer goes to a place on the screen.</summary>
    public void MovePointer(short x, short y)
    {
        _ = FakeInput(_connection, MotionNotify, 0, 0, Root, x, y, 0);
        Sync();
    }

    /// <summary>A button of the mouse goes down or up: 1 left, 2 middle, 3 right, 4 and 5 the wheel.</summary>
    public void Button(byte button, bool down)
    {
        _ = FakeInput(_connection, down ? ButtonPress : ButtonRelease, button, 0, 0, 0, 0, 0);
        if (down)
        {
            _buttons.Add(button);
        }
        else
        {
            _buttons.Remove(button);
        }

        Sync();
    }

    public void Press(params int[] codes)
    {
        foreach (var code in codes)
        {
            Key(code, down: true);
        }
    }

    public void Release(params int[] codes)
    {
        foreach (var code in codes)
        {
            Key(code, down: false);
        }
    }

    /// <summary>Several keys down within one request buffer: the server takes them one after another with nothing in between.</summary>
    public void PressTogether(params int[] codes)
    {
        foreach (var code in codes)
        {
            _ = FakeInput(_connection, KeyPress, (byte)(code + 8), 0, 0, 0, 0, 0);
            _down.Add(code);
        }

        Sync();
    }

    /// <summary>Whether the server itself has a key down: its keymap, asked for directly.</summary>
    public bool IsDown(int code)
    {
        var reply = QueryKeymapReply(_connection, QueryKeymap(_connection), null);
        Assert.True(reply != null, "the X server did not answer");

        // xcb_query_keymap_reply_t: 32 bytes of keys after the 8 of the header.
        var keycode = code + 8;
        var down = (((byte*)reply)[8 + (keycode >> 3)] & (1 << (keycode & 7))) != 0;
        Free(reply);
        return down;
    }

    /// <summary>
    /// Presses a key until the server shows it down, and lets it go: true when made-up keys work on this server.
    /// <para>
    /// A fresh Xwayland drops the first XTEST event it is sent (it spends it finding out that there is no
    /// input-emulation service to pass such events to, and handles the ones after it itself). Whoever starts a
    /// server does this once, so that no test's first key is the one that goes missing.
    /// </para>
    /// </summary>
    public bool Prime()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            Key(Keys.F12, down: true);
            var seen = IsDown(Keys.F12);
            Key(Keys.F12, down: false);
            if (seen)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A round trip: everything sent before it has been done when it returns. The answer is the focus window.</summary>
    public uint Sync()
    {
        var reply = GetInputFocusReply(_connection, GetInputFocus(_connection), null);
        Assert.True(reply != null, "the X server did not answer");
        var focus = ((uint*)reply)[2];
        Free(reply);
        return focus;
    }

    public void Dispose()
    {
        // The server is shared by the tests of a class: no key stays down for the next one.
        // The server may be gone by now (one test stops it on purpose), so nothing here insists on an answer.
        foreach (var code in _down)
        {
            _ = FakeInput(_connection, KeyRelease, (byte)(code + 8), 0, 0, 0, 0, 0);
        }

        foreach (var button in _buttons)
        {
            _ = FakeInput(_connection, ButtonRelease, button, 0, 0, 0, 0, 0);
        }

        _ = SetInputFocus(_connection, 0, PointerRoot, 0);
        var reply = GetInputFocusReply(_connection, GetInputFocus(_connection), null);
        if (reply != null)
        {
            Free(reply);
        }

        Disconnect(_connection);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenIterator
    {
        public void* Data;
        public int Remaining;
        public int Index;
    }

    [LibraryImport(Xcb, EntryPoint = "xcb_connect", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void* Connect(string displayName, int* screen);

    [LibraryImport(Xcb, EntryPoint = "xcb_disconnect")]
    private static partial void Disconnect(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_connection_has_error")]
    private static partial int ConnectionHasError(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_get_setup")]
    private static partial void* GetSetup(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_setup_roots_iterator")]
    private static partial ScreenIterator SetupRootsIterator(void* setup);

    [LibraryImport(Xcb, EntryPoint = "xcb_generate_id")]
    private static partial uint GenerateId(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_create_window")]
    private static partial uint CreateWindow(void* connection, byte depth, uint window, uint parent, short x, short y, ushort width, ushort height, ushort borderWidth, ushort windowClass, uint visual, uint valueMask, void* values);

    [LibraryImport(Xcb, EntryPoint = "xcb_map_window")]
    private static partial uint MapWindow(void* connection, uint window);

    [LibraryImport(Xcb, EntryPoint = "xcb_destroy_window")]
    private static partial uint DestroyWindow(void* connection, uint window);

    [LibraryImport(Xcb, EntryPoint = "xcb_set_input_focus")]
    private static partial uint SetInputFocus(void* connection, byte revertTo, uint focus, uint time);

    [LibraryImport(Xcb, EntryPoint = "xcb_get_input_focus")]
    private static partial uint GetInputFocus(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_get_input_focus_reply")]
    private static partial void* GetInputFocusReply(void* connection, uint cookie, void** error);

    [LibraryImport(Xcb, EntryPoint = "xcb_query_keymap")]
    private static partial uint QueryKeymap(void* connection);

    [LibraryImport(Xcb, EntryPoint = "xcb_query_keymap_reply")]
    private static partial void* QueryKeymapReply(void* connection, uint cookie, void** error);

    [LibraryImport(XcbTest, EntryPoint = "xcb_test_fake_input")]
    private static partial uint FakeInput(void* connection, byte type, byte detail, uint time, uint root, short rootX, short rootY, byte deviceId);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(void* memory);
}
