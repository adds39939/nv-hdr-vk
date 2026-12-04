using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using NvHdrVk.Input.Interop;

namespace NvHdrVk.Input;

/// <summary>
/// The game's keyboard on X11, asked of the X server on a connection of the layer's own.
/// <para>
/// X11 lets any client ask which keys are down (<c>QueryKeymap</c>) and which window has the input focus
/// (<c>GetInputFocus</c>), so the game's connection is not needed and is not used: nothing is added to its stream of
/// requests and replies, and no reply of the game's can be taken by mistake. The connection here is made with
/// <c>xcb_connect</c> to the same server.
/// </para>
/// <para>
/// A present never waits for the server. <see cref="Poll"/> sends the two questions at most every
/// <see cref="RequestIntervalNs"/> and picks the answers up with <c>xcb_poll_for_reply</c> at a later poll, usually
/// the next: what it knows is one present old. Being samples, a key pressed and released between two of them is not
/// seen, and keys that go down within the same sample are taken with the modifiers of that sample.
/// </para>
/// <para>
/// Keys count only while the input focus is with the game's window: the window itself, a window inside it (toolkits
/// and Wine focus a child), or a window around it up to the root (window managers that focus their frame). That last
/// includes the root and <c>PointerRoot</c>, which is how an X server with no window manager leaves the focus: the
/// keyboard then goes to whatever window the pointer is in, and on such a server that is the game. Which of these
/// holds is found by walking up the window tree with <c>QueryTree</c>, one window per round trip, from the game's
/// window and from the focus window at the same time; the answer is kept until the focus moves. While it is being
/// found the game counts as not having the focus.
/// </para>
/// <para>
/// A connection that breaks (the server went away) makes the keyboard inert: no focus, no keys, no further calls into
/// libxcb but the one that frees it at disposal.
/// </para>
/// </summary>
public sealed unsafe class X11Keyboard : GameKeyboard
{
    /// <summary>The shortest time between two rounds of questions: 8 ms, a present at 120 Hz.</summary>
    public const long RequestIntervalNs = 8_000_000;

    /// <summary>The focus values that are not windows (X.h): <c>None</c> and <c>PointerRoot</c>.</summary>
    private const uint FocusNone = 0;
    private const uint FocusPointerRoot = 1;

    /// <summary>An X keycode is the evdev code plus 8.</summary>
    private const int KeycodeOffset = 8;

    /// <summary>Deeper than any window tree is; a walk that long is given up as "not found".</summary>
    private const int MaxTreeDepth = 32;

    private const int MaxEventsDrained = 16;

    /// <summary><c>Button1Mask</c> to <c>Button3Mask</c> (X.h): left, middle, right.</summary>
    private const int Button1Mask = 1 << 8;
    private const int Button2Mask = 1 << 9;
    private const int Button3Mask = 1 << 10;

    private readonly Xcb _xcb;
    private readonly uint _window;
    private void* _connection;
    private int _busy;
    private volatile bool _alive;

    private bool _asked;
    private long _askedNs;
    private Request _focusRequest;
    private Request _keymapRequest;
    private Request _pointerRequest;
    private bool _needFlush;

    private bool _focusKnown;
    private uint _focus;
    private bool _resolving;
    private TreeWalk _fromWindow;
    private TreeWalk _fromFocus;

    private Keymap _sampled;
    private Keymap _applied;
    private bool _sampledSinceFocusMoved;
    private bool _nextSampleIsHeld;

    private X11Keyboard(Xcb xcb, void* connection, uint window)
    {
        _xcb = xcb;
        _connection = connection;
        _window = window;
        _alive = true;
    }

    public override bool IsAlive => _alive;

    /// <summary>
    /// Connects to the X server and starts watching the keyboard for one window. The connecting is a round trip on
    /// the calling thread; nothing after it is.
    /// </summary>
    /// <param name="displayName">The server, as in <c>DISPLAY</c>. Null or empty lets libxcb read <c>DISPLAY</c> itself.</param>
    /// <param name="window">The game's window, as the surface was created with.</param>
    /// <returns>Null when there is no listener to be had: not Linux, no window, no libxcb, or no connection. Never throws.</returns>
    public static X11Keyboard? TryCreate(string? displayName, uint window)
    {
        try
        {
            if (window == 0 || ForkCanary.InChild || Xcb.TryGet() is not { } xcb)
            {
                return null;
            }

            // Bound at its first call, which is made here and not at a present: free(NULL) does nothing.
            Libc.Free(null);

            var name = string.IsNullOrEmpty(displayName) ? null : Encoding.UTF8.GetBytes(displayName + "\0");
            void* connection;
            fixed (byte* namePointer = name)
            {
                connection = xcb.Connect(namePointer, null);
            }

            if (connection == null)
            {
                return null;
            }

            if (xcb.ConnectionHasError(connection) != 0)
            {
                // A connection that failed is still an object to free.
                xcb.Disconnect(connection);
                return null;
            }

            return new X11Keyboard(xcb, connection, window);
        }
#pragma warning disable CA1031 // The game's surface is created whether or not its keyboard can be watched.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    public override void Poll(long nowNs)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        var connection = _connection;
        if (connection != null && _alive)
        {
            // In the child of a fork the socket is the parent's too: nothing is read from it or written to it.
            if (ForkCanary.InChild || _xcb.ConnectionHasError(connection) != 0)
            {
                _alive = false;
                Keys = default;
                PointerNow = default;
            }
            else
            {
                Keys.BeginPoll();
                Collect(connection);
                Ask(connection, nowNs);
                if (!WatchPointer || !Keys.HasFocus)
                {
                    // Not watched, or the window under it is not known to be the game's: there is no pointer.
                    PointerNow = default;
                }
            }
        }

        Volatile.Write(ref _busy, 0);
    }

    protected override void Dispose(bool disposing)
    {
        if (ForkCanary.InChild)
        {
            // The child of a fork: the connection is the parent's, and a poll the parent was in at the fork holds
            // the flag below with no thread here to give it back.
            _connection = null;
            _alive = false;
            return;
        }

        var wait = default(SpinWait);
        while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            wait.SpinOnce();
        }

        var connection = _connection;
        _connection = null;
        _alive = false;
        if (connection != null)
        {
            // Frees the connection and everything still waiting on it, whether it works or not.
            _xcb.Disconnect(connection);
        }

        Volatile.Write(ref _busy, 0);
    }

    /// <summary>Takes the answers that have arrived, in the order the questions were sent.</summary>
    private void Collect(void* connection)
    {
        if (!_focusRequest.Waiting && !_keymapRequest.Waiting && !_pointerRequest.Waiting && !_fromWindow.Waiting && !_fromFocus.Waiting)
        {
            return;
        }

        if (_focusRequest.Waiting && TryTake(connection, ref _focusRequest.Waiting, _focusRequest.Sequence, out var reply) && reply != null)
        {
            // xcb_get_input_focus_reply_t: the focus is the third 32-bit word.
            var focus = ((uint*)reply)[2];
            Libc.Free(reply);
            FocusIs(connection, focus);
        }

        if (_keymapRequest.Waiting && TryTake(connection, ref _keymapRequest.Waiting, _keymapRequest.Sequence, out reply) && reply != null)
        {
            // xcb_query_keymap_reply_t: 32 bytes of keys after the 8 of the header, bit N of byte K is keycode 8K + N.
            Unsafe.CopyBlockUnaligned(ref Unsafe.As<Keymap, byte>(ref _sampled), ref *((byte*)reply + 8), Keymap.Bytes);
            Libc.Free(reply);
            _sampledSinceFocusMoved = true;
            if (Keys.HasFocus)
            {
                ApplySample();
            }
        }

        if (_pointerRequest.Waiting && TryTake(connection, ref _pointerRequest.Waiting, _pointerRequest.Sequence, out reply))
        {
            // xcb_query_pointer_reply_t: same_screen is the second byte; after the 8 of the header come the root and
            // the child (4 each), then root_x, root_y, win_x, win_y and the mask of what is held, 2 each. No reply:
            // the window is gone.
            var pointer = default(PointerState);
            if (reply != null)
            {
                var bytes = (byte*)reply;
                var mask = *(ushort*)(bytes + 24);
                pointer.Inside = bytes[1] != 0;
                pointer.X = *(short*)(bytes + 20);
                pointer.Y = *(short*)(bytes + 22);
                pointer.Buttons = ((mask & Button1Mask) != 0 ? PointerButtons.Left : 0)
                    | ((mask & Button2Mask) != 0 ? PointerButtons.Middle : 0)
                    | ((mask & Button3Mask) != 0 ? PointerButtons.Right : 0);
                Libc.Free(reply);
            }

            PointerNow = pointer;
        }

        Step(connection, ref _fromWindow);
        Step(connection, ref _fromFocus);
        if (_resolving && !_fromWindow.Waiting && !_fromFocus.Waiting)
        {
            // Neither walk met the other window: the focus is somewhere else on the screen.
            Resolved(connection, related: false);
        }

        // Nothing is selected for, but a server sends some events to every client (a changed keyboard mapping).
        // libxcb queued them while it read the replies: they are freed here, or they would pile up for good.
        for (var i = 0; i < MaxEventsDrained; i++)
        {
            var queued = _xcb.PollForQueuedEvent(connection);
            if (queued == null)
            {
                break;
            }

            Libc.Free(queued);
        }
    }

    /// <summary>Sends the next round of questions when the last one is answered and old enough.</summary>
    private void Ask(void* connection, long nowNs)
    {
        // Compared as unsigned: a clock that went backwards asks at once and does not wait for the old time to return.
        if (!_focusRequest.Waiting && !_keymapRequest.Waiting && !_pointerRequest.Waiting && (!_asked || unchecked((ulong)(nowNs - _askedNs)) >= RequestIntervalNs))
        {
            // The focus first: its answer says whether the keys that follow are the game's.
            _focusRequest.Sequence = _xcb.GetInputFocus(connection);
            _focusRequest.Waiting = true;
            _keymapRequest.Sequence = _xcb.QueryKeymap(connection);
            _keymapRequest.Waiting = true;
            if (WatchPointer)
            {
                // Only while somebody wants it (the menu is open): where the pointer is in the game's window.
                _pointerRequest.Sequence = _xcb.QueryPointer(connection, _window);
                _pointerRequest.Waiting = true;
            }

            _asked = true;
            _askedNs = nowNs;
            _needFlush = true;
        }

        if (_needFlush)
        {
            // A few bytes into a socket whose earlier requests have all been answered: this does not wait.
            _ = _xcb.Flush(connection);
            _needFlush = false;
        }
    }

    /// <summary>
    /// Asks for one answer without waiting. True when the request is finished with; the reply is null when the
    /// answer was an error (a window that no longer exists) or the connection broke.
    /// </summary>
    private bool TryTake(void* connection, ref bool waiting, uint sequence, out void* reply)
    {
        void* answer = null;
        void* error = null;
        reply = null;
        if (_xcb.PollForReply(connection, sequence, &answer, &error) == 0)
        {
            return false;
        }

        waiting = false;
        if (error != null)
        {
            Libc.Free(error);
        }

        reply = answer;
        return true;
    }

    private void FocusIs(void* connection, uint focus)
    {
        if (_focusKnown && focus == _focus)
        {
            return;
        }

        _focusKnown = true;
        _focus = focus;
        _sampledSinceFocusMoved = false;
        CancelWalks(connection);
        if (focus == _window || focus == FocusPointerRoot)
        {
            SetFocus(true);
        }
        else if (focus == FocusNone)
        {
            SetFocus(false);
        }
        else
        {
            // Another window: inside the game's, around it, or neither. Not the game's until that is known.
            SetFocus(false);
            _resolving = true;
            Start(connection, ref _fromWindow, from: _window, lookingFor: focus);
            Start(connection, ref _fromFocus, from: focus, lookingFor: _window);
        }
    }

    private void Start(void* connection, ref TreeWalk walk, uint from, uint lookingFor)
    {
        walk.LookingFor = lookingFor;
        walk.Steps = 0;
        walk.Sequence = _xcb.QueryTree(connection, from);
        walk.Waiting = true;
        _needFlush = true;
    }

    /// <summary>One window further up for one of the two walks, if its answer has come.</summary>
    private void Step(void* connection, ref TreeWalk walk)
    {
        if (!walk.Waiting || !TryTake(connection, ref walk.Waiting, walk.Sequence, out var reply))
        {
            return;
        }

        uint root = 0;
        uint parent = 0;
        if (reply != null)
        {
            // xcb_query_tree_reply_t: the root and the parent are the third and fourth 32-bit words. The list of
            // children that follows is not looked at.
            root = ((uint*)reply)[2];
            parent = ((uint*)reply)[3];
            Libc.Free(reply);
        }

        if (!_resolving)
        {
            return;
        }

        if (parent != 0 && parent == walk.LookingFor)
        {
            Resolved(connection, related: true);
        }
        else if (parent != 0 && parent != root && ++walk.Steps < MaxTreeDepth)
        {
            // The root is compared (above) and not asked about on the way up: it has every window on the screen for
            // children. (A focus that is the root itself is asked about once, where the walk starts.)
            walk.Sequence = _xcb.QueryTree(connection, parent);
            walk.Waiting = true;
            _needFlush = true;
        }
    }

    private void Resolved(void* connection, bool related)
    {
        CancelWalks(connection);
        SetFocus(related);
    }

    private void CancelWalks(void* connection)
    {
        _resolving = false;
        if (_fromWindow.Waiting)
        {
            _xcb.DiscardReply(connection, _fromWindow.Sequence);
            _fromWindow.Waiting = false;
        }

        if (_fromFocus.Waiting)
        {
            _xcb.DiscardReply(connection, _fromFocus.Sequence);
            _fromFocus.Waiting = false;
        }
    }

    private void SetFocus(bool focused)
    {
        if (!focused)
        {
            if (Keys.HasFocus)
            {
                Keys.LoseFocus();
            }

            return;
        }

        if (Keys.HasFocus)
        {
            return;
        }

        // What is down in the first sample taken with the focus here was pressed for another window: held, not
        // pressed. A sample from before the focus moved would not do: a key that went down since would then count.
        Keys.GainFocus();
        _nextSampleIsHeld = true;
        if (_sampledSinceFocusMoved)
        {
            ApplySample();
        }
    }

    /// <summary>Brings the state in line with the newest sample of the server's keymap.</summary>
    private void ApplySample()
    {
        if (_nextSampleIsHeld)
        {
            _nextSampleIsHeld = false;
            for (var keycode = KeycodeOffset; keycode < Keymap.Bytes * 8; keycode++)
            {
                if (_sampled.IsDown(keycode))
                {
                    Keys.Hold(keycode - KeycodeOffset);
                }
            }

            _applied = _sampled;
            return;
        }

        // The modifier keys first, so that a press is judged with the modifiers of the sample it appears in: Shift and
        // F2 arriving together are Shift+F2.
        Follow(EvdevKey.LeftShift);
        Follow(EvdevKey.RightShift);
        Follow(EvdevKey.LeftControl);
        Follow(EvdevKey.RightControl);
        Follow(EvdevKey.LeftAlt);
        Follow(EvdevKey.RightAlt);
        Follow(EvdevKey.LeftMeta);
        Follow(EvdevKey.RightMeta);
        for (var index = 0; index < Keymap.Bytes; index++)
        {
            var changed = (uint)(_sampled[index] ^ _applied[index]);
            while (changed != 0)
            {
                Follow((index * 8) + BitOperations.TrailingZeroCount(changed) - KeycodeOffset);
                changed &= changed - 1;
            }
        }

        _applied = _sampled;
    }

    /// <summary>One key, to where the sample has it. A key that is already there is left alone.</summary>
    private void Follow(int code)
    {
        if (code <= 0)
        {
            return;
        }

        if (_sampled.IsDown(code + KeycodeOffset))
        {
            _ = Keys.Press(code);
        }
        else
        {
            Keys.Release(code);
        }
    }

    /// <summary>A question that has been sent: its sequence number, and whether its answer is still to come.</summary>
    private struct Request
    {
        public uint Sequence;
        public bool Waiting;
    }

    /// <summary>A walk up the window tree, one <c>QueryTree</c> at a time, looking for one window among the ancestors.</summary>
    private struct TreeWalk
    {
        public uint Sequence;
        public bool Waiting;
        public uint LookingFor;
        public int Steps;
    }

    /// <summary>The server's keymap: one bit for each of the 256 keycodes.</summary>
    [InlineArray(Bytes)]
    private struct Keymap
    {
        public const int Bytes = 32;

        private byte _first;

        public readonly bool IsDown(int keycode) => (this[keycode >> 3] & (1 << (keycode & 7))) != 0;
    }
}
