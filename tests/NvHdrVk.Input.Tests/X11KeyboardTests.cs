using System.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// The X11 poller against an X server that exists only for these tests (<see cref="ThrowawayXServer"/>): the windows
/// are the test's, the focus is moved by the test, and the keys are pressed with XTEST on that server and no other.
/// </summary>
[Collection(NativeKeyboardTestsDefinition.Name)]
[Trait("Category", "Display")]
public sealed partial class X11KeyboardTests(ThrowawayXServerFixture servers) : IClassFixture<ThrowawayXServerFixture>
{
    private static readonly HotkeyTracker Hotkeys = new(Keys.Chord("Shift+F2"), Keys.Chord("Shift+F3"));

    /// <summary>A third chord the presenters count, with two modifiers.</summary>
    private static readonly KeyChord Extra = Keys.Chord("Ctrl+Alt+F1");

    /// <summary>The "user" (a connection that makes windows and presses keys) and the poller watching one window.</summary>
    private sealed class Rig : IDisposable
    {
        public Rig(ThrowawayXServer server, Func<XClient, uint>? makeWindow = null, WindowSystem windowSystem = WindowSystem.Xcb)
        {
            User = new XClient(server.DisplayName);
            try
            {
                Window = makeWindow is null ? User.CreateWindow(User.Root) : makeWindow(User);
                Other = User.CreateWindow(User.Root, x: 200);
                User.Focus(Window);
                var keyboard = GameKeyboard.TryCreate(windowSystem, 0, (nint)Window, server.DisplayName);
                Assert.NotNull(keyboard);
                Assert.IsType<X11Keyboard>(keyboard);
                Keyboard = keyboard;
                Presenter = new Presenter(keyboard, Hotkeys, Extra);
            }
            catch
            {
                User.Dispose();
                throw;
            }
        }

        public XClient User { get; }

        /// <summary>The game's window.</summary>
        public uint Window { get; }

        /// <summary>Somebody else's window, beside it.</summary>
        public uint Other { get; }

        public GameKeyboard Keyboard { get; }

        public Presenter Presenter { get; }

        public ref readonly KeyboardState State => ref Keyboard.State;

        /// <summary>Moves the focus and presents until the poller agrees about whose it is.</summary>
        public void Focus(uint window, bool games)
        {
            User.Focus(window);
            Presenter.Until(() => Keyboard.State.HasFocus == games, games ? "the game's focus was not noticed" : "the focus leaving the game was not noticed");
        }

        /// <summary>
        /// Presents until the server's keymap as it is now has been sampled: a key nothing else uses is seen to go
        /// down and to come up. What a test says did <i>not</i> happen is asserted after this. Needs the game's focus.
        /// </summary>
        public void Settle()
        {
            User.Press(Keys.F12);
            Presenter.Until(() => Keyboard.State.IsDown(Keys.F12), "the marker key was not seen to go down");
            User.Release(Keys.F12);
            Presenter.Until(() => !Keyboard.State.IsDown(Keys.F12), "the marker key was not seen to come up");
        }

        public void Dispose()
        {
            Keyboard.Dispose();
            User.Dispose();
        }
    }

    [Fact]
    public void Keys_and_chords_arrive()
    {
        using var rig = new Rig(servers.Need());
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        Assert.Equal(0, rig.State.DownCount);

        rig.User.Press(Keys.A);
        rig.Presenter.Until(() => rig.State.IsDown(Keys.A), "A did not go down");
        Assert.Equal(KeyModifiers.None, rig.State.Modifiers);
        rig.User.Release(Keys.A);
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.A), "A did not come up");

        rig.User.Press(Keys.LeftShift);
        rig.User.Press(Keys.F2);
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");
        Assert.Equal(KeyModifiers.Shift, rig.State.Modifiers);
        Assert.Equal(2, rig.State.DownCount);
        rig.User.Release(Keys.F2, Keys.LeftShift);
        rig.Presenter.Until(() => rig.State.DownCount == 0, "the keys did not come up");

        // All three in one request buffer, so in one sample: the modifiers of that sample are the chord's.
        rig.User.PressTogether(Keys.F1, Keys.RightControl, Keys.RightAlt);
        rig.Presenter.Until(() => rig.Presenter.Extras == 1, "Ctrl+Alt+F1 pressed at once did not fire");
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt, rig.State.Modifiers);
        rig.User.Release(Keys.F1, Keys.RightControl, Keys.RightAlt);
        rig.Settle();
        Assert.Equal(0, rig.State.DownCount);
        Assert.Equal((1, 0, 1), (rig.Presenter.Menus, rig.Presenter.Toggles, rig.Presenter.Extras));
    }

    [Fact]
    public void An_xlib_surface_is_watched_the_same_way()
    {
        using var rig = new Rig(servers.Need(), windowSystem: WindowSystem.Xlib);
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.RightShift, Keys.F3);
        rig.Presenter.Until(() => rig.Presenter.Toggles == 1, "Shift+F3 did not fire");
    }

    [Fact]
    public void A_hotkey_fires_on_the_edge_only()
    {
        using var rig = new Rig(servers.Need());
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.LeftShift, Keys.F2);
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");

        // Held over many samples: once is once.
        for (var sample = 0; sample < 20; sample++)
        {
            rig.Settle();
        }

        Assert.Equal(1, rig.Presenter.Menus);
        Assert.True(rig.State.IsDown(Keys.F2));

        // Up and down again: twice.
        rig.User.Release(Keys.F2);
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.F2), "F2 did not come up");
        rig.User.Press(Keys.F2);
        rig.Presenter.Until(() => rig.Presenter.Menus == 2, "Shift+F2 did not fire the second time");

        // With one modifier too many it is another chord; with none, another again.
        rig.User.Release(Keys.F2);
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.F2), "F2 did not come up");
        rig.User.Press(Keys.LeftControl, Keys.F2);
        rig.Settle();
        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Control, rig.State.Modifiers);
        rig.User.Release(Keys.F2, Keys.LeftControl, Keys.LeftShift);
        rig.Presenter.Until(() => rig.State.DownCount == 0, "the keys did not come up");
        rig.User.Press(Keys.F2);
        rig.Settle();
        Assert.Equal(2, rig.Presenter.Menus);
        Assert.Equal((0, 0), (rig.Presenter.Toggles, rig.Presenter.Extras));
    }

    [Fact]
    public void Keys_count_only_while_the_focus_is_the_game_s()
    {
        using var rig = new Rig(servers.Need());
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.A);
        rig.Presenter.Until(() => rig.State.IsDown(Keys.A), "A did not go down");

        // The focus goes to the window beside it: everything is let go of, and what is typed there is not heard.
        rig.Focus(rig.Other, games: false);
        Assert.Equal(0, rig.State.DownCount);
        rig.User.Release(Keys.A);
        rig.User.Press(Keys.LeftShift, Keys.F2);
        rig.User.Release(Keys.F2);
        rig.User.Press(Keys.F2);

        // And comes back with Shift and F2 still down: held, not pressed.
        rig.Focus(rig.Window, games: true);
        rig.Settle();
        Assert.True(rig.State.IsDown(Keys.F2));
        Assert.Equal(KeyModifiers.Shift, rig.State.Modifiers);
        Assert.Equal(0, rig.Presenter.Menus);

        // F2 again, Shift never let go of: this one is meant for the game.
        rig.User.Release(Keys.F2);
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.F2), "F2 did not come up");
        rig.User.Press(Keys.F2);
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire after the key came up");
    }

    [Fact]
    public void The_focus_is_the_game_s_inside_its_window_and_around_it_and_nowhere_else()
    {
        // A window manager's frame, the game's window in it, a toolkit's child and grandchild inside that, and a
        // sibling in the same frame that is not the game's.
        uint frame = 0;
        using var rig = new Rig(servers.Need(), user =>
        {
            frame = user.CreateWindow(user.Root, y: 200);
            return user.CreateWindow(frame);
        });
        var child = rig.User.CreateWindow(rig.Window);
        var grandchild = rig.User.CreateWindow(child);
        var sibling = rig.User.CreateWindow(frame, x: 50);
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");

        // Each change goes by way of a window that is certainly not the game's, so that "has the focus" afterwards
        // is the new answer and not the old one.
        void Expect(uint focus, bool games, string what)
        {
            rig.Focus(rig.Other, games: false);
            rig.User.Focus(focus);
            if (games)
            {
                rig.Presenter.Until(() => rig.State.HasFocus, what);
                rig.User.Press(Keys.LeftShift, Keys.F3);
                var toggles = rig.Presenter.Toggles;
                rig.Presenter.Until(() => rig.Presenter.Toggles == toggles + 1, what + ": Shift+F3 did not fire");
                rig.User.Release(Keys.F3, Keys.LeftShift);
                rig.Presenter.Until(() => rig.State.DownCount == 0, "the keys did not come up");
            }
            else
            {
                // Give the poller every chance to get it wrong: the walk up the tree takes a few round trips.
                for (var present = 0; present < 200; present++)
                {
                    rig.Presenter.Present();
                    Assert.False(rig.State.HasFocus, what);
                    Thread.Sleep(1);
                }
            }
        }

        Expect(rig.Window, games: true, "the game's own window");
        Expect(child, games: true, "a window inside the game's");
        Expect(grandchild, games: true, "a window two deep inside the game's");
        Expect(frame, games: true, "the frame around the game's window");
        Expect(rig.User.Root, games: true, "the root window");
        Expect(XClient.PointerRoot, games: true, "PointerRoot");
        Expect(sibling, games: false, "a sibling in the same frame");
        Expect(XClient.None, games: false, "no focus at all");

        // The focus window is destroyed under the poller: the focus falls to None, and nothing is upset.
        rig.Focus(rig.Other, games: false);
        rig.User.Focus(grandchild);
        rig.User.DestroyWindow(grandchild);
        for (var present = 0; present < 200; present++)
        {
            rig.Presenter.Present();
        }

        Expect(child, games: true, "a window inside the game's, after another was destroyed");
        Assert.True(rig.Keyboard.IsAlive);
    }

    [Fact]
    public void The_game_s_window_going_away_is_survived()
    {
        using var rig = new Rig(servers.Need());
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.DestroyWindow(rig.Window);
        rig.Presenter.Until(() => !rig.State.HasFocus, "the focus stayed with a window that is gone");

        // Every question about the window is now answered with an error.
        rig.User.Focus(rig.Other);
        for (var present = 0; present < 500; present++)
        {
            rig.Presenter.Present();
        }

        Assert.False(rig.State.HasFocus);
        Assert.True(rig.Keyboard.IsAlive);
    }

    [Fact]
    public void Polls_allocate_nothing()
    {
        using var rig = new Rig(servers.Need());
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.LeftShift, Keys.F2);
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");
        var keyboard = rig.Keyboard;
        const int Polls = 100_000;

        // Between two rounds of questions: the clock stands still, so after the answers are in nothing is due.
        const long Still = long.MaxValue / 2;
        for (var warm = 0; warm < 2000; warm++)
        {
            keyboard.Poll(Still);
            _ = Hotkeys.Update(in keyboard.State);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var poll = 0; poll < Polls; poll++)
        {
            keyboard.Poll(Still);
            _ = Hotkeys.Update(in keyboard.State);
        }

        var restingNs = Stopwatch.GetElapsedTime(started).TotalNanoseconds / Polls;
        var restingBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // The clock runs 8 ms a poll: every poll either sends a round of questions or looks for its answers, and
        // keys go down and up meanwhile (from this thread, between measurements).
        var now = Still;
        long askingBytes = 0;
        double askingNs = 0;
        for (var round = 0; round < 10; round++)
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            started = Stopwatch.GetTimestamp();
            for (var poll = 0; poll < Polls / 10; poll++)
            {
                now += X11Keyboard.RequestIntervalNs;
                keyboard.Poll(now);
                _ = Hotkeys.Update(in keyboard.State);
            }

            askingNs += Stopwatch.GetElapsedTime(started).TotalNanoseconds;
            askingBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            rig.User.Key(Keys.A, down: round % 2 == 0);
        }

        askingNs /= Polls;

        // And as a game calls it: once per frame, each poll finding the last round answered and sending the next.
        var paced = rig.Presenter.PacedNanoseconds(presents: 300, millisecondsApart: 2);

        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"X11 poll ({servers.Need().Kind}): {restingNs:0} ns between rounds of questions, {askingNs:0} ns back to back when every poll asks or looks for answers, {paced:0} ns at one poll every 2 ms, each collecting a round and sending the next"));
        Assert.Equal(0, restingBytes);
        Assert.Equal(0, askingBytes);
        Assert.True(keyboard.State.HasFocus);
        Assert.True(restingNs < 100_000 && askingNs < 1_000_000, $"a poll took {restingNs:0} ns resting and {askingNs:0} ns asking");
    }

    [Fact]
    public void A_server_that_goes_away_leaves_the_poller_inert()
    {
        _ = servers.Need();

        // A server of this test's own: the others still need theirs.
        using var server = ThrowawayXServer.TryStart(out var whyNot);
        Assert.True(server is not null, whyNot);
        var user = new XClient(server.DisplayName);
        var window = user.CreateWindow(user.Root);
        user.Focus(window);
        using var keyboard = X11Keyboard.TryCreate(server.DisplayName, window);
        Assert.NotNull(keyboard);
        var presenter = new Presenter(keyboard, Hotkeys, Extra);
        presenter.Until(() => keyboard.State.HasFocus, "the game's focus was not noticed");
        user.Press(Keys.LeftShift);
        presenter.Until(() => keyboard.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");

        server.Terminate();
        presenter.Until(() => !keyboard.IsAlive, "the poller did not notice that the server is gone");
        Assert.False(keyboard.State.HasFocus);
        Assert.Equal(0, keyboard.State.DownCount);
        for (var present = 0; present < 1000; present++)
        {
            presenter.Present();
        }

        Assert.Equal(0, keyboard.State.PressCount);

        // No server, no poller, and no exception about it.
        Assert.Null(X11Keyboard.TryCreate(server.DisplayName, window));
        Assert.Null(GameKeyboard.TryCreate(WindowSystem.Xcb, 0, (nint)window, server.DisplayName));
        keyboard.Dispose();
        keyboard.Poll(0);
        user.Dispose();
    }

    /// <summary>As for Wayland: with the canary page emptied, as the kernel empties it in a forked child, the poller stops.</summary>
    [Fact]
    public unsafe void In_the_child_of_a_fork_the_connection_is_left_alone()
    {
        var server = servers.Need();
        using var rig = new Rig(server);
        Assert.SkipUnless(Interop.ForkCanary.Page != null, "this kernel has no MADV_WIPEONFORK (Linux 4.14)");
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.LeftShift);
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");

        *Interop.ForkCanary.Page = 0;
        try
        {
            rig.Presenter.Present();
            Assert.False(rig.Keyboard.IsAlive);
            Assert.False(rig.State.HasFocus);
            Assert.Equal(0, rig.State.DownCount);
            Assert.Null(GameKeyboard.TryCreate(WindowSystem.Xcb, 0, (nint)rig.Window, server.DisplayName));
            for (var present = 0; present < 100; present++)
            {
                rig.Presenter.Present();
            }
        }
        finally
        {
            *Interop.ForkCanary.Page = 1;
        }

        // Back in the "parent" it stays stopped (it cannot know what it missed), and is freed as usual.
        rig.Presenter.Present();
        Assert.False(rig.Keyboard.IsAlive);
    }

    [Fact]
    public void Disposing_stops_everything_and_can_be_repeated()
    {
        var server = servers.Need();
        using var rig = new Rig(server);
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.Press(Keys.LeftShift);
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");

        // With questions on the way, as at any present.
        rig.Presenter.Present();
        rig.Keyboard.Dispose();
        Assert.False(rig.Keyboard.IsAlive);
        Assert.False(rig.State.HasFocus);
        Assert.Equal(0, rig.State.DownCount);
        rig.Keyboard.Poll(0);
        rig.Keyboard.Dispose();

        // A window that is no window gets no poller.
        Assert.Null(X11Keyboard.TryCreate(server.DisplayName, 0));
        Assert.Null(GameKeyboard.TryCreate(WindowSystem.Xlib, 0, 0, server.DisplayName));
    }
}
