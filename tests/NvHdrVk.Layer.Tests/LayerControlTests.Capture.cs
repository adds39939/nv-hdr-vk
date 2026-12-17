using System.Diagnostics;
using NvHdrVk.Overlay;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Input;
using NvVkCommon.Overlay;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The menu's capture of the keyboard and the pointer as the layer uses it, with a capture of the test's own:
/// WaylandMenuCaptureTests has the real one against a compositor of its own.
/// </summary>
public sealed unsafe partial class LayerControlTests
{
    /// <summary>Opens the menu with a capture of the test's own in force, and presents until the capture has been polled.</summary>
    private FakeCapture OpenWithCapture(ulong swapchain, List<FakeCapture> made, Func<FakeCapture>? make = null)
    {
        LayerMenu.Instance.CaptureWanted = true;
        LayerMenu.Instance.CaptureFactory = (keyboards, keyboardToo) =>
        {
            var capture = make?.Invoke() ?? new FakeCapture(keyboard: keyboardToo);
            made.Add(capture);
            return capture;
        };

        OpenWithTheHotkey(swapchain);
        Present(swapchain, 2);
        Assert.True(LayerMenu.Instance.IsOpen);
        Assert.NotEmpty(made);
        return made[^1];
    }

    private void TapOn(FakeCapture capture, ulong swapchain, int key)
    {
        capture.Key(key, true);
        Present(swapchain, 0);
        capture.Key(key, false);
        Present(swapchain, 1);
    }

    private static void StopCapturing()
    {
        LayerMenu.Instance.CaptureFactory = static (_, _) => null;
        LayerMenu.Instance.CaptureWanted = false;
        LayerMenu.Instance.KeyboardStaysWithGame = false;
        LayerMenu.Instance.KeyboardTimeoutMs = int.MaxValue;
    }

    /// <summary>
    /// While the menu is open the capture has the keyboard and the pointer: its keys work the menu and its hotkeys, and
    /// the mouse moves the menu's own cursor by as much as it moves, from the middle of the picture, and clicks.
    /// Closing the menu gives them back.
    /// </summary>
    [Fact]
    public void While_the_menu_is_open_the_capture_works_it_with_the_keyboard_and_the_mouse()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var made = new List<FakeCapture>();
        try
        {
            for (var i = 0u; i < 3; i++)
            {
                Present(swapchain, i);
            }

            var captures = LayerMenu.Instance.Captures;
            var capture = OpenWithCapture(swapchain, made);
            Assert.Single(made);
            Assert.True(capture.Polls > 0);
            Assert.Equal(captures + 1, LayerMenu.Instance.Captures);

            // Its keys turn the menu's pages.
            for (var i = 0; i < 4 && LayerMenu.Instance.Model!.Page.Name != "Picture"; i++)
            {
                TapOn(capture, swapchain, Tab);
            }

            Assert.Equal("Picture", LayerMenu.Instance.Model!.Page.Name);

            // The cursor starts in the middle; the surface is as wide as the picture, so a unit is a pixel. Into the
            // corner, then down the menu at one place across it, a click at each step, until the first control that
            // is a setting takes one.
            capture.SetWidth(1920);
            capture.Move(-5000, -5000);
            Present(swapchain, 0);
            capture.Move(60, 16);
            Assert.True(InForce.Enabled);
            var pointed = LayerMenu.Instance.Pointed;
            var clicked = false;
            for (var y = 20; y < 300 && !clicked; y += 4)
            {
                capture.Move(0, 4);
                Present(swapchain, 0);
                capture.Hold(PointerButtons.Left);
                Present(swapchain, 1);
                capture.Hold(PointerButtons.None);
                Present(swapchain, 2);
                clicked = !InForce.Enabled;
            }

            Assert.True(clicked, "no click down the menu switched HDR off");
            Assert.True(LayerMenu.Instance.Pointed > pointed);

            // The same click again switches it back on: the cursor stayed where it was.
            capture.Hold(PointerButtons.Left);
            Present(swapchain, 0);
            capture.Hold(PointerButtons.None);
            Present(swapchain, 1);
            Assert.True(InForce.Enabled);

            // Frames with the mouse moving and keys going down and up allocate nothing.
            var allocated = LayerMenu.Instance.AllocatedBytes;
            var control = LayerControl.AllocatedBytes;
            for (var i = 0u; i < 600; i++)
            {
                capture.Move((i % 2 == 0) ? 3 : -3, 0);
                if (i % 50 == 0)
                {
                    capture.Key(Down, i % 100 == 0);
                }

                Present(swapchain, i % 3);
            }

            Assert.Equal(allocated, LayerMenu.Instance.AllocatedBytes);
            Assert.Equal(control, LayerControl.AllocatedBytes);
            capture.Key(Down, false);

            // The menu's hotkey, pressed on the capture, closes it and gives the keyboard and the pointer back in the
            // same present.
            capture.Key(LeftShift, true);
            capture.Key(F6, true);
            Present(swapchain, 0);
            Assert.False(LayerMenu.Instance.IsOpen);
            Assert.True(capture.Disposed);
            capture.Key(F6, false);
            capture.Key(LeftShift, false);
            Present(swapchain, 1);

            // Opened again, it asks again; closed another way (Escape, the socket), the capture goes at the next look.
            capture = OpenWithCapture(swapchain, made);
            Assert.Equal(2, made.Count);
            TapOn(capture, swapchain, Escape);
            Assert.False(LayerMenu.Instance.IsOpen);
            Present(swapchain, 2);
            Assert.True(capture.Disposed);
            Assert.Empty(FakeVulkan.Errors);
        }
        finally
        {
            StopCapturing();
        }
    }

    /// <summary>
    /// A desktop that cannot give the menu the keyboard and the pointer, or takes them away, leaves them the game's,
    /// and the game's keyboard and pointer work the menu as they do without a capture. It is not asked again until
    /// the menu opens again.
    /// </summary>
    [Fact]
    public void A_capture_the_desktop_refuses_leaves_the_menu_to_the_games_keyboard_and_pointer()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var made = new List<FakeCapture>();
        try
        {
            var refused = OpenWithCapture(swapchain, made, () => new FakeCapture(CaptureState.Unavailable, "the desktop does not offer zwlr_layer_shell_v1"));
            Assert.True(refused.Disposed);
            var page = LayerMenu.Instance.Model!.Page.Name;
            Tap(swapchain, Tab);
            Assert.NotEqual(page, LayerMenu.Instance.Model.Page.Name);

            // The menu's page is the process's: the next test finds it where this one did.
            TurnTo(swapchain, page);
            for (var i = 0u; i < 6; i++)
            {
                Present(swapchain, i % 3);
            }

            Assert.Single(made);

            // One that worked and was then lost: the game's pointer is the menu's again.
            LayerMenu.Instance.Set(false);
            Present(swapchain, 0);
            var lost = OpenWithCapture(swapchain, made);
            Assert.Equal(2, made.Count);
            lost.Lose("the desktop closed the capture's surface");
            Present(swapchain, 0);
            Assert.True(lost.Disposed);
            var pointed = LayerMenu.Instance.Pointed;
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = 20 };
            Present(swapchain, 1);
            Present(swapchain, 2);
            Assert.True(LayerMenu.Instance.Pointed > pointed);
            _keyboard.Pointing = default;
            Assert.Equal(2, made.Count);
        }
        finally
        {
            StopCapturing();
        }
    }

    /// <summary>
    /// A capture that has the keyboard and not the pointer (its surface on another display than the pointer, where the
    /// desktop put it) leaves the game's pointer to work the menu, and its keys still work it.
    /// </summary>
    [Fact]
    public void Where_the_capture_does_not_have_the_pointer_the_games_works_the_menu()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var made = new List<FakeCapture>();
        try
        {
            var capture = OpenWithCapture(swapchain, made, () => new FakeCapture { PointerElsewhere = true });
            var pointed = LayerMenu.Instance.Pointed;
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = 20 };
            Present(swapchain, 0);
            Present(swapchain, 1);
            Assert.True(LayerMenu.Instance.Pointed > pointed);
            _keyboard.Pointing = default;

            var page = LayerMenu.Instance.Model!.Page.Name;
            TapOn(capture, swapchain, Tab);
            Assert.NotEqual(page, LayerMenu.Instance.Model.Page.Name);
            Assert.False(capture.Disposed);
            TurnTo(swapchain, page);
        }
        finally
        {
            StopCapturing();
        }
    }

    /// <summary>Waits, with nothing presenting, until the capture is given up; returns how long that took.</summary>
    private static TimeSpan UntilGivenUp(FakeCapture capture)
    {
        var started = Stopwatch.GetTimestamp();
        while (!capture.Disposed)
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10), "the capture was kept with nothing presenting");
            Thread.Sleep(5);
        }

        return Stopwatch.GetElapsedTime(started);
    }

    /// <summary>
    /// A game that stops presenting with the menu open does not keep the desktop's keyboard and pointer: the capture
    /// is polled only as the game presents, and a timer gives it up.
    /// </summary>
    [Fact]
    public void A_capture_is_given_up_when_the_game_stops_presenting()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var made = new List<FakeCapture>();
        try
        {
            var capture = OpenWithCapture(swapchain, made);
            var waited = UntilGivenUp(capture);
            Assert.True(waited >= TimeSpan.FromMilliseconds(GameMenu.CaptureTimeoutMs * 0.9), $"given up after {waited.TotalMilliseconds} ms");
            Assert.False(LayerMenu.Instance.KeyboardStaysWithGame);

            // The menu is still open, on the game's keyboard; the capture is not asked for again while it is.
            Assert.True(LayerMenu.Instance.IsOpen);
            Present(swapchain, 0);
            Present(swapchain, 1);
            Assert.Single(made);
        }
        finally
        {
            StopCapturing();
        }
    }

    /// <summary>
    /// A game that draws nothing while the keyboard is not its own stops presenting the moment the menu takes it, and
    /// would show no menu to work. It has the keyboard back sooner than a capture is given up for a game that has
    /// merely stopped, and from then on the menu takes the pointer alone: the game's keyboard works the menu.
    /// </summary>
    [Fact]
    public void A_game_that_stops_when_it_loses_the_keyboard_has_it_back_and_the_menu_takes_the_pointer_alone()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var made = new List<FakeCapture>();
        try
        {
            // The rule the other tests go without: their presents are steps, and may be this far apart.
            LayerMenu.Instance.KeyboardTimeoutMs = GameMenu.DefaultKeyboardTimeoutMs;
            var capture = OpenWithCapture(swapchain, made);
            Assert.True(capture.TakesKeyboard);
            UntilGivenUp(capture);

            // Given up for the keyboard's sake, which the rule for a game that has merely stopped never says.
            Assert.True(LayerMenu.Instance.KeyboardStaysWithGame);

            // With its keyboard back the game presents again, and the menu, still open, takes the pointer alone.
            Assert.True(LayerMenu.Instance.IsOpen);
            var started = Stopwatch.GetTimestamp();
            for (var i = 0u; made.Count < 2; i++)
            {
                Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10), "no capture of the pointer alone was asked for");
                Present(swapchain, i % 3);
            }

            var pointer = made[1];
            Assert.False(pointer.TakesKeyboard);
            Assert.False(pointer.Disposed);
            Present(swapchain, 0);
            Assert.True(pointer.Polls > 0);

            // The game's keyboard works the menu, as it does where there is no capture.
            var page = LayerMenu.Instance.Model!.Page.Name;
            Tap(swapchain, Tab);
            Assert.NotEqual(page, LayerMenu.Instance.Model.Page.Name);
            TurnTo(swapchain, page);

            // This one is not given up early, though the game stops as soon after it: the keyboard is not why.
            var waited = UntilGivenUp(pointer);
            Assert.True(waited >= TimeSpan.FromMilliseconds(GameMenu.CaptureTimeoutMs * 0.9), $"given up after {waited.TotalMilliseconds} ms");

            // Closed and opened again: the pointer alone from the start, with nothing to wait for.
            Present(swapchain, 0);
            Tap(swapchain, Escape);
            Assert.False(LayerMenu.Instance.IsOpen);
            OpenWithTheHotkey(swapchain);
            Present(swapchain, 2);
            Assert.Equal(3, made.Count);
            Assert.False(made[2].TakesKeyboard);
        }
        finally
        {
            StopCapturing();
        }
    }

    [Fact]
    public void Told_not_to_the_menu_takes_nothing_from_the_game()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var asked = 0;
        try
        {
            LayerMenu.Instance.CaptureWanted = false;
            LayerMenu.Instance.CaptureFactory = (_, _) =>
            {
                asked++;
                return new FakeCapture();
            };
            OpenWithTheHotkey(swapchain);
            for (var i = 0u; i < 6; i++)
            {
                Present(swapchain, i % 3);
            }

            Assert.True(LayerMenu.Instance.IsOpen);
            Assert.Equal(0, asked);
        }
        finally
        {
            StopCapturing();
        }
    }

    /// <summary>A capture whose keys, mouse and fate the test decides.</summary>
    private sealed class FakeCapture : MenuCapture
    {
        private readonly Queue<(int Code, bool Down)> _keys = new();
        private CaptureState _state;
        private float _movedX;
        private float _movedY;
        private PointerButtons _buttons;

        public FakeCapture(CaptureState state = CaptureState.Captured, string? problem = null, bool keyboard = true)
        {
            _state = state;
            Problem = problem;
            TakesKeyboard = keyboard;
        }

        public override CaptureState State => Disposed ? CaptureState.Lost : _state;

        public bool Disposed { get; private set; }

        public int Polls { get; private set; }

        /// <summary>The desktop gives it the keyboard and not the pointer.</summary>
        public bool PointerElsewhere { get; init; }

        public void Key(int code, bool down) => _keys.Enqueue((code, down));

        public void Move(float x, float y)
        {
            _movedX += x;
            _movedY += y;
        }

        public void Hold(PointerButtons buttons) => _buttons = buttons;

        public void SetWidth(int width) => SurfaceWidth = width;

        public void Lose(string problem)
        {
            _state = CaptureState.Lost;
            Problem = problem;
        }

        public override void Poll()
        {
            Polls++;
            KeysNow.BeginPoll();
            if (_state != CaptureState.Captured)
            {
                return;
            }

            KeysNow.GainFocus();
            while (_keys.TryDequeue(out var key))
            {
                if (key.Down)
                {
                    _ = KeysNow.Press(key.Code);
                }
                else
                {
                    KeysNow.Release(key.Code);
                }
            }

            MouseNow = PointerElsewhere ? default : new CapturedPointer { Inside = true, MovedX = _movedX, MovedY = _movedY, Buttons = _buttons };
            _movedX = 0f;
            _movedY = 0f;
        }

        protected override void Dispose(bool disposing) => Disposed = true;
    }
}
