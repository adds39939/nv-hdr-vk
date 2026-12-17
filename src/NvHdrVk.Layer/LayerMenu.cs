using System.Runtime.InteropServices;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Settings;
using NvHdrVk.Overlay;
using NvHdrVk.Pipeline;
using NvVkCommon.Core.Settings;
using NvVkCommon.Input;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// The menu drawn over the game: opened and closed by its hotkey or by <c>nvhdr ctl menu</c>, and while it is open
/// drawn into every frame of one swapchain. On a converted one that is after the conversion and in the same
/// submission, in HDR10; on one the layer left as the game asked it is a submission of its own before the present,
/// in the game's own format, and the menu says why the game is not converted.
/// <para>
/// Closed, it is one read of a field in a present, and nothing of it exists until it is first opened: Dear ImGui's
/// library is loaded then, and what draws it is made at the first frame that shows it. A game whose menu is never
/// opened has none of it. When the library is not there, or cannot be loaded, opening is refused with the reason and
/// everything else goes on as it did.
/// </para>
/// <para>
/// There is one menu in a process, shown on one swapchain at a time: the first one presented after it was
/// opened, and another only when that one is no longer presented (a window that is resized makes swapchain after
/// swapchain). Two threads that present at once do not both draw it: the toolkit is one, and the one that finds the
/// menu taken presents without it.
/// </para>
/// <para>
/// A frame of the open menu allocates nothing. A change made in it allocates what a change made any other way does
/// (the new settings), which is counted here and kept out of what a converted present is said to allocate.
/// </para>
/// </summary>
internal static unsafe partial class LayerMenu
{
    /// <summary>Names Dear ImGui's library, for a layer that is run from where it was built and for tests.</summary>
    public const string LibraryVariable = "NV_HDR_VK_MENU_LIBRARY";

    /// <summary>How often the figures on the status page are worked out.</summary>
    public const long StatusIntervalNs = 500_000_000;

    /// <summary>The menu moves to another swapchain when the one it is on has not shown it for this long.</summary>
    public const long MoveAfterNs = 100_000_000;

    /// <summary>How long a sentence about a save or a refusal stays in the menu.</summary>
    public const long MessageNs = 6_000_000_000;

    /// <summary>How long a save button says "Saved" after it saved.</summary>
    public const long SavedNs = 2_000_000_000;

    /// <summary>The keys the menu is worked with, as evdev numbers them, and what each means to it.</summary>
    private const int EscapeCode = 1;

    private static readonly (int Code, MenuKeys Key)[] Keyboard =
    [
        (103, MenuKeys.Up), (108, MenuKeys.Down), (105, MenuKeys.Left), (106, MenuKeys.Right),
        (28, MenuKeys.Accept), (96, MenuKeys.Accept), (57, MenuKeys.Press), (1, MenuKeys.Cancel), (15, MenuKeys.Next),
        (104, MenuKeys.PageUp), (109, MenuKeys.PageDown), (102, MenuKeys.Home), (107, MenuKeys.End),
        (42, MenuKeys.Shift), (54, MenuKeys.Shift),
    ];

    /// <summary>Held while the menu is being opened or closed from outside a frame, and while its library is loaded.</summary>
    private static readonly Lock Setup = new();

    /// <summary>Held from the menu's frame until that frame's triangles are recorded, and by whatever destroys what draws it.</summary>
    private static readonly Lock Gate = new();

    private static readonly Drawer Drawn = new();
    private static int _open;
    private static int _justOpened;

    /// <summary>The key control that listens for a key, as its <see cref="MenuSetting"/> plus one; 0 while none does.</summary>
    private static int _listening;

    /// <summary>When a frame last said a control listens: a listening that no frame renews lapses (<see cref="ListenLapseNs"/>).</summary>
    private static long _listenedNs;

    /// <summary>
    /// The menu's keys that were down while a key control listened. The toolkit is not told of them until they have
    /// been let go of: it would take a key it hears is down for a key that has just been pressed.
    /// </summary>
    private static int _swallowed;

    /// <summary>The key heard for it since the menu's last frame (<see cref="Pack"/>); 0 while none has been.</summary>
    private static long _heard;

    /// <summary>The keys whose names the menu shows: the names are made again only when the keys change.</summary>
    private static KeyChord _menuKeyShown;
    private static KeyChord _toggleKeyShown;
    private static int _held;
    private static int _pressed;
    private static bool _tried;
    private static string? _problem;
    private static string? _library;
    private static ImGuiMenu? _menu;
    private static MenuModel? _model;
    private static MenuRenderer? _renderer;
    private static MenuHost? _shownOn;
    private static MenuHost? _describes;

    /// <summary>Why TrueHDR could not be had, as the status page says it now: null while it does not.</summary>
    private static string? _unavailable;
    /// <summary>TrueHDR's table on the GPU: every one of 256 cubed colours, four bytes each.</summary>
    private const long TableBytes = 256L * 256 * 256 * 4;

    private static string? _drawProblem;

    /// <summary>
    /// Held for the few words of the pointer as they are written and as they are read: where it is and whether it
    /// is inside are one fact, and a place read from one poll with "inside, nothing held" from the next would be
    /// taken for a place inside the window (<see cref="SurfaceUnits"/> keeps the farthest it has seen).
    /// </summary>
    private static readonly Lock MouseGate = new();
    private static GameKeyboard? _mouseOver;
    private static string? _closeReason;
    private static int _closures;
    private static int _mouseInside;
    private static float _mouseX;
    private static float _mouseY;
    private static int _mouseButtons;
    private static int _steered;
    private static float _steeredX = float.NaN;
    private static float _steeredY;
    private static float _movedX;
    private static float _movedY;
    private static int _steeredWidth;
    private static int _wheel;
    private static long _pointed;
    private static long _lastFrameNs;
    private static long _statusNs;
    private static long _statusFrames;
    private static int _pattern;
    private static long _messageUntilNs;
    private static long _savedUntilNs;
    private static long _frames;
    private static long _opens;
    private static long _changes;
    private static long _failures;
    private static long _allocated;
    private static long _recorded;

    /// <summary>True while the menu is open. What a present reads when it is not.</summary>
    public static bool IsOpen => Volatile.Read(ref _open) != 0;

    /// <summary>
    /// The calibration pattern the menu's last frame drew over <paramref name="swapchain"/>'s picture: none while the
    /// menu is closed, on a swapchain the menu is not shown on, and on one it has moved to and not yet drawn on.
    /// </summary>
    public static CalibrationPattern PatternOn(MenuHost swapchain) =>
        IsOpen && ReferenceEquals(Volatile.Read(ref _shownOn), swapchain) ? (CalibrationPattern)Volatile.Read(ref _pattern) : CalibrationPattern.None;

    /// <summary>How many frames of the menu have been drawn.</summary>
    public static long Frames => Interlocked.Read(ref _frames);

    /// <summary>How many of them had the game's pointer over them, and so the layer's cursor in them.</summary>
    public static long Pointed => Interlocked.Read(ref _pointed);

    /// <summary>What the menu's frames have allocated in all: nothing, but for the changes made in it.</summary>
    public static long AllocatedBytes => Interlocked.Read(ref _allocated);

    /// <summary>What the menu shows, once there is a menu: for tests.</summary>
    internal static MenuModel? Model => Volatile.Read(ref _model);

    /// <summary>Why there is no menu, when it was tried and there is none.</summary>
    internal static string? Problem => Volatile.Read(ref _problem);

    /// <summary>How many of the menu's frames were recorded into a present's submission: for tests.</summary>
    internal static long Recorded => Interlocked.Read(ref _recorded);

    /// <summary>What draws the frame <see cref="Begin"/> made, into a converted frame's own submission.</summary>
    public static IFrameOverlay Overlay => Drawn;

    /// <summary>
    /// Opens or closes the menu: <paramref name="open"/>, or whichever it is not. Opening it the first time loads
    /// Dear ImGui's library and makes the menu, a few milliseconds of the present that hears the key.
    /// </summary>
    /// <returns><c>open</c> or <c>closed</c>; or an error that says why there is no menu to open.</returns>
    public static ControlResult Set(bool? open)
    {
        lock (Setup)
        {
            var isOpen = IsOpen;
            var wanted = open ?? !isOpen;
            if (wanted && !isOpen)
            {
                if (!Load())
                {
                    return ControlResult.Error(_problem ?? "there is no menu");
                }

                // The key that opened it is not a key pressed in it, and where the pointer was when it was last
                // open is not where it is.
                Interlocked.Exchange(ref _pressed, 0);
                Interlocked.Exchange(ref _wheel, 0);
                lock (MouseGate)
                {
                    _mouseInside = 0;
                    _mouseOver = null;
                    _mouseButtons = 0;
                    _steered = 0;
                    _steeredX = float.NaN;
                    _movedX = 0f;
                    _movedY = 0f;
                }

                Volatile.Write(ref _closeReason, null);
                Interlocked.Exchange(ref _heard, 0);
                Volatile.Write(ref _listening, 0);
                Volatile.Write(ref _justOpened, 1);
                Interlocked.Increment(ref _opens);
            }

            Volatile.Write(ref _open, wanted ? 1 : 0);
            if (!wanted)
            {
                Volatile.Write(ref _listening, 0);
            }

            return ControlResult.Ok(wanted ? "open" : "closed");
        }
    }

    /// <summary>
    /// What a keyboard that has just been polled says to the menu: its presses are kept for the menu's next frame.
    /// </summary>
    /// <returns>The menu's keys that are down on it, for <see cref="Hold"/> once every keyboard has been asked.</returns>
    public static MenuKeys Keys(in KeyboardState keyboard)
    {
        var held = Down(in keyboard);
        var pressed = MenuKeys.None;
        var count = Math.Min(keyboard.PressCount, KeyboardState.PressCapacity);
        for (var i = 0; i < count; i++)
        {
            var code = keyboard.GetPress(i).KeyCode;
            foreach (var (known, key) in Keyboard)
            {
                if (known == code && key != MenuKeys.Shift)
                {
                    pressed |= key;
                }
            }
        }

        if (pressed != MenuKeys.None)
        {
            Interlocked.Or(ref _pressed, (int)pressed);
        }

        return held;
    }

    /// <summary>The menu's keys that are down on a keyboard that has just been polled. Its presses are not kept.</summary>
    public static MenuKeys Down(in KeyboardState keyboard)
    {
        var held = MenuKeys.None;
        foreach (var (code, key) in Keyboard)
        {
            if (keyboard.IsDown(code))
            {
                held |= key;
            }
        }

        return held;
    }

    /// <summary>
    /// The menu's keys that are down now, on any keyboard (<see cref="Down"/>). While a key control listens
    /// (<paramref name="listening"/>) none of them is the menu's, and those are kept from it until they are let go of.
    /// </summary>
    public static void Hold(MenuKeys held, bool listening = false)
    {
        if (listening)
        {
            Interlocked.Or(ref _swallowed, (int)held);
            Volatile.Write(ref _held, 0);
            return;
        }

        var swallowed = (MenuKeys)Volatile.Read(ref _swallowed);
        if (swallowed != MenuKeys.None)
        {
            Volatile.Write(ref _swallowed, (int)(held & swallowed));
        }

        Volatile.Write(ref _held, (int)(held & ~swallowed));
    }

    /// <summary>
    /// A frame that says a control listens holds for this long. A menu open but not drawn (on a swapchain it cannot
    /// be drawn on, say) would otherwise keep every key from the hotkeys, its own included, with nothing to hear them.
    /// </summary>
    public const long ListenLapseNs = 1_000_000_000;

    /// <summary>
    /// Whether one of the menu's key controls listens for a key. While it does, the next key pressed is for it alone
    /// (<see cref="Hear"/>): it is not a hotkey, and not a key that works the menu.
    /// </summary>
    public static bool IsListening(long nowNs) =>
        IsOpen && Volatile.Read(ref _listening) != 0 && nowNs - Volatile.Read(ref _listenedNs) < ListenLapseNs;

    /// <summary>
    /// What a keyboard that has just been polled says while a key control listens: its first key that is not a
    /// modifier, with the modifiers held, is kept for the menu's next frame, which makes it the hotkey. The first
    /// key heard is the one kept. Allocates nothing.
    /// </summary>
    public static void Hear(in KeyboardState keyboard)
    {
        var chord = HotkeyRecorder.Heard(in keyboard);
        if (chord.IsBound)
        {
            Interlocked.CompareExchange(ref _heard, Pack(chord), 0);
        }
    }

    private static long Pack(KeyChord chord) => (1L << 40) | ((long)chord.Modifiers << 16) | (uint)chord.KeyCode;

    private static KeyChord Unpack(long packed) => new((KeyModifiers)((packed >> 16) & 0xFFFF), (int)(packed & 0xFFFF));

    /// <summary>
    /// The game's pointer as its keyboards were just told of it, for the menu's next frame: where it is in the
    /// game's window, what is held, and how far the wheel turned since the last time.
    /// </summary>
    /// <param name="mouse">The pointer.</param>
    /// <param name="wheel">How far the wheel turned.</param>
    /// <param name="over">
    /// The keyboard that has the pointer, which is the keyboard of one of the game's windows: where the pointer is,
    /// is counted from that window's corner, and it is the menu's only while the menu is in that window.
    /// </param>
    public static void Point(in PointerState mouse, int wheel, GameKeyboard? over)
    {
        lock (MouseGate)
        {
            _mouseOver = over;
            _mouseX = mouse.X;
            _mouseY = mouse.Y;
            _mouseButtons = (int)mouse.Buttons;
            _mouseInside = mouse.Inside ? 1 : 0;
        }

        if (wheel != 0)
        {
            Interlocked.Add(ref _wheel, wheel);
        }
    }

    /// <summary>
    /// The pointer as the menu's capture has it (<see cref="MenuCapture"/>), for the menu's next frame: the game's
    /// pointer counts for nothing until <see cref="Unsteer"/>. The desktop holds the pointer still and hidden, so the
    /// menu's own cursor is moved by as much as the mouse moved, from the middle of the picture at first.
    /// </summary>
    /// <param name="mouse">How far it moved since the last time, what is held, and how far the wheel turned.</param>
    /// <param name="surfaceWidth">How wide the capture's surface is in the desktop's units: the display's width.</param>
    public static void Steer(in CapturedPointer mouse, int surfaceWidth)
    {
        lock (MouseGate)
        {
            _steered = 1;
            _mouseOver = null;
            _mouseInside = mouse.Inside ? 1 : 0;
            _mouseButtons = (int)mouse.Buttons;
            _movedX += mouse.MovedX;
            _movedY += mouse.MovedY;
            _steeredWidth = surfaceWidth;
        }

        if (mouse.Wheel != 0)
        {
            Interlocked.Add(ref _wheel, mouse.Wheel);
        }
    }

    /// <summary>The capture is over: the game's pointer is the menu's again, as <see cref="Point"/> tells it.</summary>
    public static void Unsteer()
    {
        lock (MouseGate)
        {
            _steered = 0;
            _mouseInside = 0;
            _mouseButtons = 0;
            _movedX = 0f;
            _movedY = 0f;
        }
    }

    /// <summary>
    /// A present while the menu is open: draws the menu's frame for one of its swapchains, and carries out what was
    /// changed in it, before the present reads the settings. When a swapchain is returned, the caller has
    /// <see cref="Overlay"/> record into that swapchain's frame and then calls <see cref="End"/>, whatever happens
    /// in between.
    /// </summary>
    /// <param name="state">The device presenting.</param>
    /// <param name="info">The game's present info.</param>
    /// <param name="nowNs">The time.</param>
    /// <param name="converted">Which of the present's swapchains may get it: the converted ones, or the ones left as the game asked.</param>
    /// <param name="allocated">The bytes this allocated: none, unless something was changed in the menu.</param>
    /// <returns>The swapchain whose frame gets the menu, or null when none does this time.</returns>
    public static MenuHost? Begin(DeviceState state, VkPresentInfoKHR* info, long nowNs, bool converted, out long allocated)
    {
        allocated = 0;
        if (!Gate.TryEnter())
        {
            // Another thread is drawing it into its own present.
            return null;
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        MenuHost? shown = null;
        try
        {
            shown = Frame(state, info, nowNs, converted);
        }
#pragma warning disable CA1031 // A menu that cannot be drawn is a frame without it, and then a menu that is closed.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Fail($"its frame failed: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated != 0)
            {
                Interlocked.Add(ref _allocated, allocated);
            }

            if (shown is null)
            {
                Gate.Exit();
            }
        }

        return shown;
    }

    /// <summary>After <see cref="Begin"/> returned a swapchain and its conversion has been submitted, or has not.</summary>
    public static void End()
    {
        Drawn.Clear();
        Gate.Exit();
    }

    /// <summary>
    /// A swapchain's images are going: what draws the menu on them goes first. <paramref name="idle"/> says that
    /// the GPU has finished everything submitted for the swapchain; when it has not, what was made is left alone.
    /// </summary>
    public static void OnSwapchainReleased(MenuHost swapchain, bool idle)
    {
        if (Volatile.Read(ref _shownOn) is null && Volatile.Read(ref _describes) is null && swapchain.NoMenu is null)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (ReferenceEquals(_describes, swapchain))
                {
                    _describes = null;
                }

                if (swapchain.NoMenu is { } reason && ReferenceEquals(Volatile.Read(ref _drawProblem), reason))
                {
                    // The swapchain it could not be drawn on is gone, and the reason with it.
                    Volatile.Write(ref _drawProblem, null);
                }

                if (!ReferenceEquals(_shownOn, swapchain))
                {
                    return;
                }

                var renderer = _renderer;
                _renderer = null;
                Volatile.Write(ref _drawProblem, null);
                Volatile.Write(ref _shownOn, null);
                if (idle)
                {
                    renderer?.Dispose();
                }
                else
                {
                    renderer?.Abandon();
                }
            }
        }
#pragma warning disable CA1031 // The swapchain is destroyed whether or not this could be.
        catch (Exception)
#pragma warning restore CA1031
        {
            Interlocked.Increment(ref _failures);
        }
    }

    /// <summary>What <c>status</c> says of the menu.</summary>
    public static void AddStatus(ICollection<string> lines)
    {
        lines.Add($"menu={(IsOpen ? "open" : Volatile.Read(ref _problem) is not null ? "unavailable" : "closed")}");
        if ((Volatile.Read(ref _problem) ?? Volatile.Read(ref _closeReason) ?? Volatile.Read(ref _drawProblem)) is { } problem)
        {
            lines.Add($"menu_problem={problem}");
        }

        lines.Add($"menu_frames={Frames}");
    }

    /// <summary>The menu's figures, for the log when the last device goes. Null when it was never opened.</summary>
    public static string? Summary() =>
        Interlocked.Read(ref _opens) == 0 && Volatile.Read(ref _problem) is null
            ? null
            : $"menu: menu_opened={Interlocked.Read(ref _opens)} menu_frames={Frames} menu_recorded={Recorded} menu_pointed={Pointed} menu_changes={Interlocked.Read(ref _changes)} menu_allocated_bytes={AllocatedBytes} menu_failures={Interlocked.Read(ref _failures)}";

    private static MenuHost? Frame(DeviceState state, VkPresentInfoKHR* info, long nowNs, bool converted)
    {
        var menu = _menu;
        var model = _model;
        var live = LayerControl.Live;
        if (!IsOpen || menu is null || model is null || live is null || info->pSwapchains == null)
        {
            return null;
        }

        // The swapchain that has it keeps it; without one, the first swapchain of this present that may takes it.
        var shownOn = _shownOn;
        MenuHost? chosen = null;
        MenuHost? refused = null;
        for (var i = 0u; i < info->swapchainCount; i++)
        {
            var handle = (nint)info->pSwapchains[i].Handle;
            MenuHost? found = converted ? state.Swapchains.Find(handle) : state.Plain.Find(handle);
            if (found is null)
            {
                continue;
            }

            if (found.NoMenu is not null)
            {
                // One it cannot be drawn on is passed over: another of the game's may have it.
                refused ??= found;
                continue;
            }

            if (ReferenceEquals(found, shownOn))
            {
                chosen = found;
                break;
            }

            chosen ??= found;
        }

        if (chosen is null)
        {
            if (refused is not null && shownOn is null)
            {
                // Open and nowhere to be seen: status says why, for as long as that is so.
                Volatile.Write(ref _drawProblem, refused.NoMenu);
            }

            return null;
        }

        if (!ReferenceEquals(chosen, shownOn))
        {
            if (shownOn is not null)
            {
                // It is another swapchain's. That one may be a window still being presented, which keeps the menu,
                // or one the game has replaced and not destroyed yet. What drew the menu there is destroyed only
                // when the GPU has finished the frames it is in; this thread does not wait for that.
                if (nowNs - _lastFrameNs < MoveAfterNs || (_renderer is not null && !shownOn.OverlaysFinished()))
                {
                    return null;
                }

                _renderer?.Dispose();
                _renderer = null;
            }

            // Nothing has been drawn on this one yet: no pattern is on it until a frame says so.
            Volatile.Write(ref _pattern, 0);
            Volatile.Write(ref _shownOn, chosen);
            _lastFrameNs = 0;
        }

        if (_renderer is null)
        {
            try
            {
                var target = chosen.CreateMenuTarget(state);
                _renderer = MenuRenderer.Create(state.Resources!.Device, target);
                Volatile.Write(ref _drawProblem, null);
            }
#pragma warning disable CA1031 // Said once for the swapchain; the game goes on without a menu on it.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Refuse(state, chosen, e.Message);
                return null;
            }
        }

        if (Interlocked.Exchange(ref _justOpened, 0) != 0)
        {
            menu.Opened();
            model.Recording = null;
            _lastFrameNs = 0;
            _statusNs = 0;
        }

        // A key heard for the control that listens: made the hotkey before what is in force is read, so that this
        // frame shows it.
        if (Interlocked.Exchange(ref _heard, 0) is var heard and not 0 && model.Recording is { } listening)
        {
            model.Recording = null;
            Record(listening, Unpack(heard), model, live, nowNs);
        }

        // What is in force is what the menu shows: a change made over the socket or with a hotkey moves its sliders.
        var current = live.Current;
        model.Hdr = current.Hdr;
        model.Overlay = current.Overlay;
        if (current.MenuKey != _menuKeyShown || (current.MenuKey.IsBound && model.MenuKeyName.IsEmpty))
        {
            _menuKeyShown = current.MenuKey;
            model.MenuKeyName.Set(current.MenuKey.ToString());
        }

        if (current.ToggleKey != _toggleKeyShown || (current.ToggleKey.IsBound && model.ToggleKeyName.IsEmpty))
        {
            _toggleKeyShown = current.ToggleKey;
            model.ToggleKeyName.Set(current.ToggleKey.ToString());
        }

        model.Display = LayerControl.Display;
        model.Requests = MenuRequests.None;
        if (_statusNs == 0 || nowNs - _statusNs >= StatusIntervalNs || !ReferenceEquals(_describes, chosen))
        {
            Describe(state, chosen, model, live, nowNs);
        }

        if (_messageUntilNs != 0 && nowNs >= _messageUntilNs)
        {
            model.Message.Clear();
            _messageUntilNs = 0;
        }

        if (_savedUntilNs != 0 && nowNs >= _savedUntilNs)
        {
            model.Saved = MenuRequests.None;
            _savedUntilNs = 0;
        }

        // The pointer counts while it is over the picture the menu is drawn in. On Wayland its place is in the
        // surface's own units, which are the picture's pixels only where neither the desktop nor the game scales:
        // SurfaceUnits has how they are told apart. The layer's own cursor, drawn with the menu, shows where the
        // menu takes the pointer to be.
        float mouseX;
        float mouseY;
        PointerButtons buttons;
        bool over;
        bool steered;
        // A window whose keyboard is not listened to has no pointer of its own to compare with: any will do.
        var own = chosen.Surface?.Keyboard;
        lock (MouseGate)
        {
            steered = _steered != 0;
            if (steered)
            {
                // Moved by the capture, so that the cursor crosses the picture as the desktop's would cross the
                // display: a fullscreen game's picture is the display. Until the desktop has said how wide that is,
                // the display's scale is the best guess (a picture of the display's pixels).
                var scale = _steeredWidth > 0 ? chosen.Width / (float)_steeredWidth : current.Overlay.PointerScale;
                if (float.IsNaN(_steeredX))
                {
                    _steeredX = chosen.Width * 0.5f;
                    _steeredY = chosen.Height * 0.5f;
                }

                _steeredX = Math.Clamp(_steeredX + (_movedX * scale), 0f, Math.Max(chosen.Width - 1, 0));
                _steeredY = Math.Clamp(_steeredY + (_movedY * scale), 0f, Math.Max(chosen.Height - 1, 0));
                _movedX = 0f;
                _movedY = 0f;
                mouseX = _steeredX;
                mouseY = _steeredY;
                over = _mouseInside != 0;
            }
            else
            {
                mouseX = _mouseX;
                mouseY = _mouseY;
                over = _mouseInside != 0 && (own is null || ReferenceEquals(own, _mouseOver));
            }

            buttons = (PointerButtons)_mouseButtons;
        }

        var wheel = Interlocked.Exchange(ref _wheel, 0);
        if (!steered && chosen.Surface is { Kind: SurfaceKind.Wayland } surface)
        {
            var units = surface.Units.Scale(current.Overlay.PointerScale, chosen.Width, chosen.Height, mouseX, mouseY, over, buttons != PointerButtons.None);
            mouseX *= units;
            mouseY *= units;
        }

        var pointed = over && mouseX >= 0f && mouseY >= 0f && mouseX < chosen.Width && mouseY < chosen.Height;
        var input = new MenuInput
        {
            Width = chosen.Width,
            Height = chosen.Height,
            Seconds = _lastFrameNs == 0 ? 1f / 60f : (nowNs - _lastFrameNs) / 1e9f,
            Held = (MenuKeys)Volatile.Read(ref _held),
            Pressed = (MenuKeys)Interlocked.Exchange(ref _pressed, 0),
            HasPointer = pointed,
            PointerX = pointed ? mouseX : 0f,
            PointerY = pointed ? mouseY : 0f,
            Buttons = !pointed ? MenuButtons.None
                : ((buttons & PointerButtons.Left) != 0 ? MenuButtons.Left : 0)
                | ((buttons & PointerButtons.Right) != 0 ? MenuButtons.Right : 0)
                | ((buttons & PointerButtons.Middle) != 0 ? MenuButtons.Middle : 0),
            Wheel = pointed ? wheel / (float)PointerState.WheelNotch : 0f,
        };
        if (pointed)
        {
            Interlocked.Increment(ref _pointed);
        }

        _lastFrameNs = nowNs;
        menu.Frame(model, in input);
        Interlocked.Increment(ref _frames);
        _statusFrames++;

        if (model.Hdr != current.Hdr || model.Overlay != current.Overlay)
        {
            // In the settings before this present reads them: the frame the menu is drawn into is converted with them.
            Interlocked.Increment(ref _changes);
            var changed = live.Take(model.Hdr, model.Overlay);
            if (!changed.Succeeded)
            {
                Say(model, changed.Text, nowNs);
            }
        }

        var requests = model.Requests;
        if (requests != MenuRequests.None)
        {
            Act(requests, model, live, nowNs);
        }

        Volatile.Write(ref _listenedNs, nowNs);
        Volatile.Write(ref _listening, model.Recording is { } recording && IsOpen ? (int)recording + 1 : 0);
        Volatile.Write(ref _pattern, (int)model.Showing);
        Drawn.Set(_renderer, menu, model.WhiteNits);
        return chosen;
    }

    private static void Act(MenuRequests requests, MenuModel model, LiveSettings live, long nowNs)
    {
        if ((requests & MenuRequests.SaveForGame) != 0)
        {
            var changed = live.HasChanges;
            Saved(model, MenuRequests.SaveForGame, changed, LayerControl.Note("menu save game", live.Save(game: true)), nowNs);
        }

        if ((requests & MenuRequests.SaveForAll) != 0)
        {
            var changed = live.HasChanges;
            Saved(model, MenuRequests.SaveForAll, changed, LayerControl.Note("menu save", live.Save(game: false)), nowNs);
        }

        if ((requests & MenuRequests.Reset) != 0)
        {
            var reset = LayerControl.Note("menu reset", live.Unset(null));
            Say(model, reset.Succeeded ? "every change made while the game runs has been taken back" : reset.Text, nowNs);
        }

        if ((requests & MenuRequests.DefaultKeys) != 0)
        {
            Say(model, LayerControl.Note("menu default keys", live.DefaultHotkeys()).Text, nowNs);
        }

        if ((requests & MenuRequests.Close) != 0)
        {
            Volatile.Write(ref _open, 0);
        }
    }

    /// <summary>
    /// The key heard for a key control, made the hotkey it is for, and kept: a key the menu is worked with is refused,
    /// as it would be two things at once, and Escape alone is no key at all.
    /// </summary>
    private static void Record(MenuSetting listening, KeyChord chord, MenuModel model, LiveSettings live, long nowNs)
    {
        if (chord == new KeyChord(KeyModifiers.None, EscapeCode))
        {
            return;
        }

        foreach (var (code, key) in Keyboard)
        {
            if (code == chord.KeyCode && key != MenuKeys.Shift)
            {
                Say(model, $"{new KeyChord(KeyModifiers.None, code)} is one of the menu's keys: choose another", nowNs);
                return;
            }
        }

        var which = listening == MenuSetting.ToggleKey ? Hotkey.Toggle : Hotkey.Menu;
        Say(model, LayerControl.Note(which == Hotkey.Menu ? "menu key" : "menu toggle key", live.SetHotkey(which, chord)).Text, nowNs);
    }

    /// <summary>
    /// A save that wrote shows on its button for a moment, with nothing below. One that did not says why, and so does
    /// one with nothing to write (<paramref name="changed"/> false), which a "Saved" would make out wrote something.
    /// </summary>
    private static void Saved(MenuModel model, MenuRequests button, bool changed, ControlResult result, long nowNs)
    {
        if (!result.Succeeded || !changed)
        {
            model.Saved = MenuRequests.None;
            _savedUntilNs = 0;
            Say(model, result.Text, nowNs);
            return;
        }

        model.Saved = button;
        _savedUntilNs = nowNs + SavedNs;
        model.Message.Clear();
        _messageUntilNs = 0;
    }

    private static void Say(MenuModel model, string? text, long nowNs)
    {
        if (text is { Length: > 0 })
        {
            model.Message.Set(text);
            _messageUntilNs = nowNs + MessageNs;
        }
    }

    /// <summary>The status page: the lines that say what the swapchain is when it is a new one, and the figures.</summary>
    private static void Describe(DeviceState state, MenuHost swapchain, MenuModel model, LiveSettings live, long nowNs)
    {
        var converted = swapchain as SwapchainState;
        if (!ReferenceEquals(_describes, swapchain))
        {
            _describes = swapchain;
            _unavailable = null;
            model.Game.Set(live.Game.ExecutableName ?? live.Game.SteamKey ?? string.Empty);
            if (converted is not null)
            {
                model.Source.Set($"{converted.Binding.Info.SourceFormat}, as the game draws it");
                model.Target.Set("HDR10: BT.2020 with the PQ curve, 10 bits");
                model.Reason.Clear();
                model.Advice.Clear();
            }
            else if (swapchain is PlainSwapchain plain)
            {
                // Left as the game asked: what it is, and the sentence that says why.
                model.Source.Set($"{plain.Format} in {plain.ColorSpace}, as the game asked");
                model.Target.Clear();
                model.Reason.Set($"This game is not converted. {plain.Refusal.Why()}");
                model.Advice.Set(plain.Refusal.Advice());
            }

            _statusNs = 0;
        }

        // TrueHDR converts where its table is in use. Otherwise the picture is SDR inside HDR: with conversion off,
        // while the table is on its way, and when it cannot be had, which the page then says why.
        var hdr = live.Current.Hdr;
        var trueHdr = TrueHdrState.SwitchedOff;
        if (converted is not null && hdr.Enabled)
        {
            trueHdr = converted.Binding.Table is not null ? TrueHdrState.Converting : TrueHdrState.Waiting;
            if (trueHdr == TrueHdrState.Waiting && state.Resources?.Tables.Failure is { } failure)
            {
                trueHdr = TrueHdrState.Unavailable;
                if (!ReferenceEquals(failure, _unavailable))
                {
                    model.Reason.Set($"TrueHDR does not convert: {failure}. The picture is SDR inside HDR.");
                    model.Advice.Set("nvhdr doctor says what is missing; the layer's log has the rest.");
                    _unavailable = failure;
                }
            }
        }

        if (trueHdr != TrueHdrState.Unavailable && _unavailable is not null && converted is not null)
        {
            model.Reason.Clear();
            model.Advice.Clear();
            _unavailable = null;
        }

        model.Status = new MenuStatus
        {
            Width = swapchain.Width,
            Height = swapchain.Height,
            Converting = converted is not null,
            TrueHdr = trueHdr,
            // What a conversion adds to a present. Where nothing is converted there is no such figure: the presents
            // go down as they are, but for the menu's own drawing while it is open.
            PresentMedianNs = converted is not null ? state.ConvertedStats.PercentileNs(0.5) : 0,
            PresentHighNs = converted is not null ? state.ConvertedStats.PercentileNs(0.99) : 0,
            FramesPerSecond = _statusNs == 0 || nowNs <= _statusNs ? model.Status.FramesPerSecond : _statusFrames * 1e9f / (nowNs - _statusNs),

            // What the layer itself holds on the GPU for this swapchain: the pictures the game draws into in place
            // of the real ones, four bytes a pixel, and TrueHDR's table while it converts.
            GpuMemoryBytes = converted is null ? 0
                : ((long)converted.Proxies.Length * swapchain.Width * swapchain.Height * 4) + (converted.Binding.Table is not null ? TableBytes : 0),
        };
        _statusNs = nowNs;
        _statusFrames = 0;
    }

    /// <summary>
    /// The menu is not drawn on this swapchain, now or later: said once, in the log and to <c>status</c>, and the
    /// swapchain is passed over from then on. What drew it there, if anything did, is destroyed when the GPU has
    /// finished every frame it is in, and otherwise given up as it is. With the gate held: from the menu's own frame, or
    /// from the present between <see cref="Begin"/> and <see cref="End"/>.
    /// </summary>
    internal static void Refuse(DeviceState state, MenuHost swapchain, string why)
    {
        try
        {
            if (swapchain.NoMenu is not null)
            {
                return;
            }

            var problem = $"it cannot be drawn on swapchain d{state.Number}-s{swapchain.Number}: {why}";
            swapchain.NoMenu = problem;
            Interlocked.Increment(ref _failures);
            Volatile.Write(ref _drawProblem, problem);
            LayerLog.Buffer.Write(LogLevel.Warning, $"menu: {problem}");
            if (ReferenceEquals(_shownOn, swapchain))
            {
                Drawn.Clear();
                var renderer = _renderer;
                _renderer = null;
                Volatile.Write(ref _shownOn, null);
                if (swapchain.OverlaysFinished())
                {
                    // Nothing submitted names what it made; what was recorded and not submitted never will be.
                    renderer?.Dispose();
                }
                else
                {
                    renderer?.Abandon();
                }
            }
        }
#pragma warning disable CA1031 // Called from a present's clean-up: nothing may leave it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>Closes a menu that cannot be drawn, and says why: in the log the first few times, and to <c>status</c>.</summary>
    private static void Fail(string what)
    {
        Volatile.Write(ref _open, 0);
        Volatile.Write(ref _listening, 0);
        Interlocked.Increment(ref _failures);
        Volatile.Write(ref _closeReason, $"it was closed: {what}");
        if (Interlocked.Increment(ref _closures) <= 5)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"menu: closed: {what}");
        }
    }

    /// <summary>Under <see cref="Setup"/>: the library and the menu, made once; or why there is none, found out once.</summary>
    private static bool Load()
    {
        if (_menu is not null)
        {
            return true;
        }

        if (_tried)
        {
            return false;
        }

        _tried = true;
        string? problem = null;
        try
        {
            var path = FindLibrary(out problem);
            if (path is null)
            {
                problem ??= $"Dear ImGui's library, {LayerInstall.MenuLibraryFileName}, is not beside the layer: 'nvhdr install' puts it there";
            }
            else if (!ImGuiLibrary.TryLoad(path, out var why))
            {
                problem = $"Dear ImGui's library could not be loaded from {path}: {why}";
            }
            else
            {
                _library = path;
                _model = new MenuModel();
                Volatile.Write(ref _menu, ImGuiMenu.Create());
            }
        }
#pragma warning disable CA1031 // Whatever it is, there is no menu and the game goes on.
        catch (Exception e)
#pragma warning restore CA1031
        {
            problem = $"it could not be made: {e.GetType().Name}: {e.Message}";
        }

        if (problem is not null)
        {
            Volatile.Write(ref _problem, problem);
            LayerLog.Buffer.Write(LogLevel.Warning, $"menu: none: {problem}");
            return false;
        }

        LayerLog.Buffer.Write(LogLevel.Info, $"menu: Dear ImGui {ImGuiLibrary.Version} from {_library}");
        return true;
    }

    /// <summary>
    /// Where Dear ImGui's library is: where <see cref="LibraryVariable"/> says, or beside the layer's own file, or in
    /// the directory the layer is installed to. Loaded by its whole path, never by a name the game's own libraries
    /// could answer to.
    /// </summary>
    private static string? FindLibrary(out string? problem)
    {
        problem = null;
        if (Environment.GetEnvironmentVariable(LibraryVariable) is { Length: > 0 } named)
        {
            if (Path.IsPathFullyQualified(named) && File.Exists(named))
            {
                return named;
            }

            problem = $"{LibraryVariable} names {named}, which is not there{(Path.IsPathFullyQualified(named) ? string.Empty : " (it must be a whole path)")}";
            return null;
        }

        if (OwnDirectory() is { } beside && Path.Combine(beside, LayerInstall.MenuLibraryFileName) is var first && File.Exists(first))
        {
            return first;
        }

        return LayerRuntime.Paths?.DataDirectory is { } data && Path.Combine(data, LayerInstall.MenuLibraryFileName) is var installed && File.Exists(installed) ? installed : null;
    }

    /// <summary>The directory of the file this code was loaded from, when the dynamic linker knows it.</summary>
    private static string? OwnDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            delegate* unmanaged<void> here = &Anchor;
            if (dladdr((nint)here, out var found) == 0 || found.FileName == 0 || Marshal.PtrToStringUTF8(found.FileName) is not { Length: > 0 } file)
            {
                return null;
            }

            return Path.GetDirectoryName(Path.GetFullPath(file));
        }
#pragma warning disable CA1031 // Not knowing is an answer.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    [UnmanagedCallersOnly]
    private static void Anchor()
    {
    }

    [LibraryImport("libc", EntryPoint = "dladdr")]
    private static partial int dladdr(nint address, out LinkerInfo info);

    /// <summary>The C library's <c>Dl_info</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct LinkerInfo
    {
        public nint FileName;
        public nint FileBase;
        public nint SymbolName;
        public nint SymbolAddress;
    }

    /// <summary>Records the frame <see cref="Frame"/> made. Told what to draw with while the gate is held, and nothing outside it.</summary>
    private sealed class Drawer : IFrameOverlay
    {
        private MenuRenderer? _with;
        private ImGuiMenu? _what;
        private float _whiteNits;

        public void Set(MenuRenderer? renderer, ImGuiMenu menu, float whiteNits)
        {
            _with = renderer;
            _what = menu;
            _whiteNits = whiteNits;
        }

        public void Clear()
        {
            _with = null;
            _what = null;
        }

        public bool Record(VkCommandBuffer commands, int image)
        {
            if (_with is not { } renderer || _what is not { } menu)
            {
                return false;
            }

            try
            {
                var recorded = renderer.Record(commands, image, menu.DrawData, _whiteNits);
                if (recorded)
                {
                    Interlocked.Increment(ref _recorded);
                }

                return recorded;
            }
#pragma warning disable CA1031 // The frame goes without the menu, and the menu is closed: what was half recorded is not submitted.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Fail($"it could not be recorded: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }
    }
}
