using System.Diagnostics;
using System.Globalization;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// The menu's capture against the stand-in compositor, which gives the keyboard and the pointer to a layer surface
/// that has the keyboard to itself, as KWin does, and to no other client while it is shown.
/// </summary>
public sealed class WaylandMenuCaptureTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>The compositor, a game with a keyboard of its own that has the keyboard focus, and the capture.</summary>
    private sealed class Rig : IDisposable
    {
        private Rig(FakeCompositor compositor, WaylandGame game)
        {
            Compositor = compositor;
            Game = game;
        }

        public FakeCompositor Compositor { get; }

        public WaylandGame Game { get; }

        public WaylandMenuCapture? Capture { get; private set; }

        public static Rig Start(params string[] setUp)
        {
            var compositor = FakeCompositor.Start();
            WaylandGame? game = null;
            try
            {
                compositor.Command("pcaps 0 3");
                foreach (var command in setUp)
                {
                    compositor.Command(command);
                }

                game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard: true);
                game.StartDispatching();
                compositor.Command("await 0 1 1");
                compositor.Command("enter 0");
                compositor.Command("pointer-enter 0 10 20");
                return new Rig(compositor, game);
            }
            catch
            {
                game?.Dispose();
                compositor.Dispose();
                throw;
            }
        }

        public WaylandMenuCapture Begin(bool keyboard = true)
        {
            var capture = WaylandMenuCapture.TryStart(Compositor.SocketPath, keyboard);
            Assert.NotNull(capture);
            Capture = capture;
            return capture;
        }

        public void Poll() => Capture?.Poll();

        public void Tell(string command) => Compositor.Command(command, Poll);

        public void Until(Func<bool> done, string what)
        {
            var started = Stopwatch.GetTimestamp();
            while (!done())
            {
                Poll();
                Assert.True(Stopwatch.GetElapsedTime(started) < Patience, what + "\n" + Compositor.Errors());
                Thread.Sleep(1);
            }
        }

        /// <summary>The overlay's state, as the compositor tells it: mapped, keys, locked, hidden, width, height, layer, anchor, zone, layers.</summary>
        public Dictionary<string, int> Overlay()
        {
            var line = Compositor.Query("overlay 0");
            return line.Split(' ').Skip(3).Select(w => w.Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1], CultureInfo.InvariantCulture));
        }

        public void Dispose()
        {
            Capture?.Dispose();
            Game.Dispose();
            Compositor.Dispose();
        }
    }

    [Fact]
    public void The_capture_takes_the_keyboard_and_the_pointer_from_the_game_and_gives_them_back()
    {
        using var rig = Rig.Start();
        var keysBefore = rig.Game.KeyEvents;
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.A} 1"));
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.A} 0"));
        WaitFor(() => rig.Game.KeyEvents >= keysBefore + 2, "the game did not hear its keys before the capture");
        var leavesBefore = rig.Game.Leaves;
        var entersBefore = rig.Game.Enters;

        var capture = rig.Begin();
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured && capture.Keys.HasFocus && capture.Mouse.Inside && capture.PointerLocked, "the capture did not get the keyboard and the pointer");
        WaitFor(() => rig.Game.Leaves > leavesBefore, "the game was not told the keyboard left it");

        // Over the whole display, above everything, with the keyboard to itself; the pointer held and hidden over it.
        var overlay = rig.Overlay();
        Assert.Equal(1, overlay["mapped"]);
        Assert.Equal(1, overlay["keys"]);
        Assert.True(capture.TakesKeyboard);
        Assert.Equal(1, overlay["locked"]);
        Assert.Equal(1, overlay["hidden"]);
        Assert.Equal((1920, 1080), (overlay["width"], overlay["height"]));
        Assert.Equal(3, overlay["layer"]);
        Assert.Equal(15, overlay["anchor"]);
        Assert.Equal(-1, overlay["zone"]);
        Assert.Null(capture.Problem);

        // Keys are the capture's, and the game is sent none (the compositor answers once it has sent what it will).
        var gameKeys = rig.Game.KeyEvents;
        var pressed = new List<int>();
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.Down} 1"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.Down} 0"));
        rig.Until(
            () =>
            {
                for (var i = 0; i < capture.Keys.PressCount; i++)
                {
                    pressed.Add(capture.Keys.GetPress(i).KeyCode);
                }

                return pressed.Contains(Keys.Down) && !capture.Keys.IsDown(Keys.Down);
            },
            "the capture did not hear the key");
        Assert.Equal(gameKeys, rig.Game.KeyEvents);

        // The mouse moves the menu's cursor by as much as it moves; buttons and the wheel are the capture's.
        float movedX = 0, movedY = 0;
        var wheel = 0;
        void Gather()
        {
            rig.Poll();
            movedX += capture.Mouse.MovedX;
            movedY += capture.Mouse.MovedY;
            wheel += capture.Mouse.Wheel;
        }

        rig.Compositor.Command("relative 0 12.5 -4", Gather);
        rig.Compositor.Command("relative 0 0.5 1", Gather);
        rig.Compositor.Command("button 0 272 1", Gather);
        rig.Compositor.Command("axis 0 -15 -120", Gather);
        var started = Stopwatch.GetTimestamp();
        while (movedX < 13f || (capture.Mouse.Buttons & PointerButtons.Left) == 0 || wheel == 0)
        {
            Gather();
            Assert.True(Stopwatch.GetElapsedTime(started) < Patience, $"moved {movedX},{movedY} wheel {wheel} buttons {capture.Mouse.Buttons}");
            Thread.Sleep(1);
        }

        Assert.Equal(13f, movedX);
        Assert.Equal(-3f, movedY);
        Assert.Equal(PointerButtons.Left, capture.Mouse.Buttons);
        Assert.Equal(PointerState.WheelNotch, wheel);
        rig.Tell("button 0 272 0");
        rig.Until(() => capture.Mouse.Buttons == PointerButtons.None, "the button was not let go of");

        // Given back: the game has the keyboard again.
        capture.Dispose();
        rig.Compositor.Command("await-overlay 0 0");
        WaitFor(() => rig.Game.Enters > entersBefore, "the game did not get the keyboard back");
        Assert.Equal(0, rig.Overlay()["layers"]);
        Assert.Equal(CaptureState.Lost, capture.State);
        capture.Poll();

        keysBefore = rig.Game.KeyEvents;
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.A} 1"));
        WaitFor(() => rig.Game.KeyEvents > keysBefore, "the game did not hear its keys after the capture");
    }

    /// <summary>
    /// A capture of the pointer alone, for a game that draws nothing while the keyboard is not its own: the game keeps
    /// the keyboard and hears every key, and the mouse and its buttons are the capture's.
    /// </summary>
    [Fact]
    public void A_capture_of_the_pointer_alone_leaves_the_game_its_keyboard()
    {
        using var rig = Rig.Start();
        var leavesBefore = rig.Game.Leaves;
        var entersBefore = rig.Game.Enters;

        var capture = rig.Begin(keyboard: false);
        Assert.False(capture.TakesKeyboard);
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured && capture.Mouse.Inside, "the capture did not get the pointer");

        // Over the whole display and above everything, as the other kind; with no keyboard, and the pointer hidden
        // over it but not held: the game's window is still the active one.
        rig.Until(() => rig.Overlay()["hidden"] == 1, "the pointer was not hidden over the capture");
        var overlay = rig.Overlay();
        Assert.Equal((1, 0, 0), (overlay["mapped"], overlay["keys"], overlay["locked"]));
        Assert.Equal((1920, 1080), (overlay["width"], overlay["height"]));
        Assert.Equal((3, 15, -1), (overlay["layer"], overlay["anchor"], overlay["zone"]));
        Assert.False(capture.PointerLocked);
        Assert.False(capture.Keys.HasFocus);
        Assert.Null(capture.Problem);

        // Keys are the game's still, and the capture hears none.
        var gameKeys = rig.Game.KeyEvents;
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.Down} 1"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.Down} 0"));
        WaitFor(() => rig.Game.KeyEvents >= gameKeys + 2, "the game did not hear its keys under a capture of the pointer alone");
        rig.Poll();
        Assert.Equal(0, capture.Keys.PressCount);
        Assert.False(capture.Keys.IsDown(Keys.Down));
        Assert.Equal((leavesBefore, entersBefore), (rig.Game.Leaves, rig.Game.Enters));

        // The mouse is the capture's: how far it moves, its buttons and its wheel.
        float movedX = 0, movedY = 0;
        var wheel = 0;
        void Gather()
        {
            rig.Poll();
            movedX += capture.Mouse.MovedX;
            movedY += capture.Mouse.MovedY;
            wheel += capture.Mouse.Wheel;
        }

        rig.Compositor.Command("relative 0 12.5 -4", Gather);
        rig.Compositor.Command("relative 0 0.5 1", Gather);
        rig.Compositor.Command("button 0 272 1", Gather);
        rig.Compositor.Command("axis 0 -15 -120", Gather);
        var started = Stopwatch.GetTimestamp();
        while (movedX < 13f || (capture.Mouse.Buttons & PointerButtons.Left) == 0 || wheel == 0)
        {
            Gather();
            Assert.True(Stopwatch.GetElapsedTime(started) < Patience, $"moved {movedX},{movedY} wheel {wheel} buttons {capture.Mouse.Buttons}");
            Thread.Sleep(1);
        }

        Assert.Equal((13f, -3f), (movedX, movedY));
        Assert.Equal(PointerState.WheelNotch, wheel);
        rig.Tell("button 0 272 0");
        rig.Until(() => capture.Mouse.Buttons == PointerButtons.None, "the button was not let go of");

        // Given back: the surface is gone, and the keyboard never left the game.
        capture.Dispose();
        rig.Compositor.Command("await-overlay 0 0");
        Assert.Equal(0, rig.Overlay()["layers"]);
        Assert.Equal((leavesBefore, entersBefore), (rig.Game.Leaves, rig.Game.Enters));
        gameKeys = rig.Game.KeyEvents;
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.A} 1"));
        WaitFor(() => rig.Game.KeyEvents > gameKeys, "the game did not hear its keys after the capture");
    }

    /// <summary>
    /// A mouse that goes away while the menu is open (asleep, unplugged) and comes back is the capture's again: what
    /// the capture had of it is destroyed with the protocol's requests, so that its new lock is not a second one.
    /// </summary>
    [Fact]
    public void A_mouse_that_goes_away_and_comes_back_is_the_captures_again()
    {
        using var rig = Rig.Start();
        var capture = rig.Begin();
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured && capture.Mouse.Inside && capture.PointerLocked, "the capture did not start");

        rig.Tell("pcaps 0 2");
        rig.Until(() => !capture.Mouse.Inside && !capture.PointerLocked, "the capture did not let go of the pointer");
        rig.Tell("pcaps 0 3");
        rig.Until(() => capture.State != CaptureState.Captured || (capture.Mouse.Inside && capture.PointerLocked), "the pointer did not come back");
        Assert.Equal(CaptureState.Captured, capture.State);
        Assert.Null(capture.Problem);
        Assert.Equal(1, rig.Overlay()["locked"]);

        float moved = 0;
        rig.Compositor.Command("relative 0 7 0", () =>
        {
            rig.Poll();
            moved += capture.Mouse.MovedX;
        });
        rig.Until(() => (moved += capture.Mouse.MovedX) >= 7f, "the pointer that came back did not move the capture's cursor");

        // The keyboard likewise.
        rig.Tell("pcaps 0 1");
        rig.Until(() => !capture.Keys.HasFocus, "the capture did not let go of the keyboard");
        rig.Tell("pcaps 0 3");
        rig.Until(() => capture.State != CaptureState.Captured || capture.Keys.HasFocus, "the keyboard did not come back");
        Assert.Equal(CaptureState.Captured, capture.State);
    }

    [Fact]
    public void Polling_the_capture_allocates_nothing()
    {
        using var rig = Rig.Start();
        var capture = rig.Begin();
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured && capture.Keys.HasFocus, "the capture did not start");
        for (var i = 0; i < 100; i++)
        {
            capture.Poll();
        }

        // Keys, movement, buttons and the wheel arriving, and polls with nothing to hear; the commands are the test's
        // and allocate, so only the polls are measured.
        var allocated = 0L;
        var moved = 0f;
        for (var i = 0; i < 40; i++)
        {
            rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.Down} {((i & 1) == 0 ? 1 : 0)}"));
            rig.Compositor.Command("relative 0 1 1");
            rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"button 0 272 {((i & 1) == 0 ? 1 : 0)}"));
            rig.Compositor.Command("axis 0 15 120");
            for (var j = 0; j < 20; j++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                capture.Poll();
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                moved += capture.Mouse.MovedX;
            }
        }

        rig.Until(() => (moved += capture.Mouse.MovedX) >= 40f, "the movement did not all arrive");
        Assert.Equal(0, allocated);
        Assert.Equal(CaptureState.Captured, capture.State);
    }

    [Theory]
    [InlineData("zwlr_layer_shell_v1")]
    public void A_desktop_without_what_the_capture_needs_leaves_the_game_its_input(string missing)
    {
        using var rig = Rig.Start("shell 0 off");
        var capture = rig.Begin();
        rig.Until(() => capture.State == CaptureState.Unavailable, "the capture did not find the layer shell missing");
        Assert.Equal($"the desktop does not offer {missing}", capture.Problem);
        Assert.Equal(0, rig.Overlay()["layers"]);

        var keys = rig.Game.KeyEvents;
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key 0 {Keys.A} 1"));
        WaitFor(() => rig.Game.KeyEvents > keys, "the game did not keep its keys");
    }

    [Fact]
    public void A_capture_the_desktop_closes_is_lost_and_the_game_has_its_input_again()
    {
        using var rig = Rig.Start();
        var entersBefore = rig.Game.Enters;
        var capture = rig.Begin();
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured && capture.Keys.HasFocus, "the capture did not start");

        rig.Tell("close-overlay 0");
        rig.Until(() => capture.State == CaptureState.Lost, "the capture did not hear it was closed");
        Assert.Equal("the desktop closed the capture's surface", capture.Problem);
        Assert.False(capture.Keys.HasFocus);
        Assert.False(capture.Mouse.Inside);

        capture.Dispose();
        rig.Compositor.Command("await-overlay 0 0");
        WaitFor(() => rig.Game.Enters > entersBefore, "the game did not get the keyboard back");
    }

    [Fact]
    public void A_compositor_that_goes_away_loses_the_capture()
    {
        using var rig = Rig.Start();
        var capture = rig.Begin();
        rig.Compositor.Command("await-overlay 0 1", rig.Poll);
        rig.Until(() => capture.State == CaptureState.Captured, "the capture did not start");

        rig.Compositor.Kill();
        rig.Until(() => capture.State == CaptureState.Lost, "the capture did not notice the compositor had gone");
        Assert.Equal("the connection to the desktop failed", capture.Problem);
    }

    [Fact]
    public void Nothing_is_captured_where_there_is_no_desktop_to_ask()
    {
        Assert.Null(WaylandMenuCapture.TryStart(null));
        Assert.Null(WaylandMenuCapture.TryStart(""));
        Assert.Null(WaylandMenuCapture.TryStart(Path.Combine(Artifacts.SocketDirectory(), "nobody-listens")));
    }

    [Theory]
    [InlineData("wayland-1", "/run/user/1000", "/run/user/1000/wayland-1")]
    [InlineData(null, "/run/user/1000", "/run/user/1000/wayland-0")]
    [InlineData("", "/run/user/1000", "/run/user/1000/wayland-0")]
    [InlineData("/tmp/elsewhere", null, "/tmp/elsewhere")]
    [InlineData("wayland-1", null, null)]
    [InlineData("wayland-1", "relative", null)]
    public void The_desktops_socket_is_found_as_libwayland_finds_it(string? display, string? runtime, string? path)
    {
        Assert.Equal(path, WaylandMenuCapture.SocketPath(name => name switch
        {
            "WAYLAND_DISPLAY" => display,
            "XDG_RUNTIME_DIR" => runtime,
            _ => null,
        }));
    }

    private static void WaitFor(Func<bool> done, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!done())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Patience, what);
            Thread.Sleep(1);
        }
    }
}
