using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Settings;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// The Wayland listener on a real libwayland connection: this process is the game (<see cref="WaylandGame"/>), the
/// compositor is <c>tools/wayland-keys</c> on a socket of the test's own, and the keys are whatever the test says the
/// user pressed. Nothing is typed into anybody's desktop.
/// </summary>
[Collection(NativeKeyboardTestsDefinition.Name)]
[Trait("Category", "Artifacts")]
public sealed partial class WaylandKeyboardTests
{
    private static readonly HotkeyTracker Hotkeys = new(Keys.Chord("Shift+F2"), Keys.Chord("Shift+F3"));

    /// <summary>A third chord the presenters count, with two modifiers.</summary>
    private static readonly KeyChord Extra = Keys.Chord("Ctrl+Alt+F1");

    /// <summary>A compositor, the game connected to it with its event thread running, and the listener on the game's display.</summary>
    private sealed class Rig : IDisposable
    {
        private Rig(FakeCompositor compositor, WaylandGame game, bool ownKeyboard)
        {
            Compositor = compositor;
            Game = game;
            OwnKeyboards = ownKeyboard ? 1 : 0;
        }

        public FakeCompositor Compositor { get; }

        public WaylandGame Game { get; }

        public GameKeyboard Keyboard { get; private set; } = null!;

        public Presenter Presenter { get; private set; } = null!;

        /// <summary>How many seats and keyboards on seat 0 are the game's own: the listener's come on top.</summary>
        public int OwnKeyboards { get; }

        public ref readonly KeyboardState State => ref Keyboard.State;

        /// <param name="tracker">The hotkeys; the usual three when not given.</param>
        /// <param name="ownKeyboard">The game listens to the keyboard itself too.</param>
        /// <param name="setUp">Commands for the compositor before the game connects.</param>
        public static Rig Start(HotkeyTracker? tracker = null, bool ownKeyboard = true, params string[] setUp)
        {
            var compositor = FakeCompositor.Start();
            WaylandGame? game = null;
            Rig? rig = null;
            try
            {
                foreach (var command in setUp)
                {
                    compositor.Command(command);
                }

                game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard);
                game.StartDispatching();
                rig = new Rig(compositor, game, ownKeyboard);
                rig.Listen(tracker ?? Hotkeys);
                return rig;
            }
            catch
            {
                rig?.Keyboard?.Dispose();
                game?.Dispose();
                compositor.Dispose();
                throw;
            }
        }

        /// <summary>Makes the listener, as the layer does when the game creates its surface, and presents until it has its keyboard.</summary>
        public void Listen(HotkeyTracker tracker)
        {
            var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, Game.Display, 0, null);
            Assert.NotNull(keyboard);
            Assert.IsType<WaylandKeyboard>(keyboard);
            Assert.True(keyboard.IsAlive);
            Keyboard = keyboard;
            Presenter = new Presenter(keyboard, tracker, Extra);
            Await(OwnKeyboards + 1, OwnKeyboards + 1);
        }

        public void Tell(string command) => Compositor.Command(command, Presenter.Present);

        /// <summary>Presents until the compositor has exactly this many seat and keyboard objects of the client on seat 0.</summary>
        public void Await(int seats, int keyboards, int seat = 0) =>
            Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"await {seat} {seats} {keyboards}"), Presenter.Present);

        /// <summary>
        /// Presents until everything sent so far has been heard: a key nothing else uses is pressed and released, and
        /// events arrive in the order they were sent. What a test says did <i>not</i> happen is asserted after this.
        /// </summary>
        public void Settle(int seat = 0)
        {
            var before = Presenter.Presses;
            Tell(string.Create(CultureInfo.InvariantCulture, $"key {seat} {Keys.F12} 1"));
            Tell(string.Create(CultureInfo.InvariantCulture, $"key {seat} {Keys.F12} 0"));
            Presenter.Until(() => Presenter.Presses > before && !Keyboard.State.IsDown(Keys.F12), "the marker key was not heard");
        }

        public void Dispose()
        {
            // The order a game keeps: the surface (and with it the listener) goes before the display.
            Keyboard?.Dispose();
            Game.Dispose();
            Compositor.Dispose();
        }
    }

    [Fact]
    public void Keys_and_chords_arrive()
    {
        using var rig = Rig.Start();
        Assert.False(rig.State.HasFocus);

        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");
        Assert.Equal(0, rig.State.DownCount);

        rig.Tell($"key 0 {Keys.A} 1");
        rig.Presenter.Until(() => rig.State.IsDown(Keys.A), "A did not go down");
        Assert.Equal(KeyModifiers.None, rig.State.Modifiers);
        rig.Tell($"key 0 {Keys.A} 0");
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.A), "A did not come up");

        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.State.IsDown(Keys.F2), "F2 did not go down");
        Assert.Equal(KeyModifiers.Shift, rig.State.Modifiers);
        Assert.Equal(2, rig.State.DownCount);
        Assert.Equal(1, rig.Presenter.Menus);
        Assert.Equal(0, rig.Presenter.Toggles);

        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.F3} 1");
        rig.Presenter.Until(() => rig.Presenter.Toggles == 1, "Shift+F3 did not fire");
        rig.Tell($"key 0 {Keys.F3} 0");
        rig.Tell($"key 0 {Keys.LeftShift} 0");

        rig.Tell($"key 0 {Keys.RightControl} 1");
        rig.Tell($"key 0 {Keys.RightAlt} 1");
        rig.Tell($"key 0 {Keys.F1} 1");
        rig.Presenter.Until(() => rig.Presenter.Extras == 1, "Ctrl+Alt+F1 did not fire");
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Alt, rig.State.Modifiers);

        rig.Tell($"key 0 {Keys.F1} 0");
        rig.Tell($"key 0 {Keys.RightAlt} 0");
        rig.Tell($"key 0 {Keys.RightControl} 0");
        rig.Settle();
        Assert.Equal(0, rig.State.DownCount);
        Assert.Equal((1, 1, 1), (rig.Presenter.Menus, rig.Presenter.Toggles, rig.Presenter.Extras));

        // The compositor told the keyboard how keys repeat; the listener keeps that for the menu.
        var wayland = Assert.IsType<WaylandKeyboard>(rig.Keyboard);
        Assert.Equal((25, 600), (wayland.RepeatRate, wayland.RepeatDelayMilliseconds));
    }

    [Fact]
    public void A_hotkey_fires_on_the_edge_only()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");

        // Held over a thousand presents: once is once.
        for (var present = 0; present < 1000; present++)
        {
            rig.Presenter.Present();
        }

        rig.Settle();
        Assert.Equal(1, rig.Presenter.Menus);

        // Up and down again: twice.
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 2, "Shift+F2 did not fire the second time");

        // With one modifier too many it is another chord.
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.LeftControl} 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Settle();
        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Control, rig.State.Modifiers);
        Assert.Equal(2, rig.Presenter.Menus);

        // And with none it is yet another.
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.LeftControl} 0");
        rig.Tell($"key 0 {Keys.LeftShift} 0");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Settle();
        Assert.Equal(2, rig.Presenter.Menus);
        Assert.Equal((0, 0), (rig.Presenter.Toggles, rig.Presenter.Extras));
    }

    [Fact]
    public void Two_hotkeys_on_one_chord_both_fire_and_an_unbound_one_never_does()
    {
        var chord = Keys.Chord("Ctrl+F3");
        using var rig = Rig.Start(new HotkeyTracker(chord, chord));
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftControl} 1");
        rig.Tell($"key 0 {Keys.F3} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1 && rig.Presenter.Toggles == 1, "the two hotkeys did not both fire");
        rig.Settle();
        Assert.Equal(0, rig.Presenter.Extras);
    }

    [Fact]
    public void The_modifiers_event_is_ignored()
    {
        using var rig = Rig.Start(new HotkeyTracker(Keys.Chord("F2"), Keys.Chord("Shift+F2")));
        rig.Tell("enter 0");

        // The keymap's Shift bit, with no Shift key down: a latched or locked modifier, or another layout's idea.
        rig.Tell("modifiers 0 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "F2 did not fire");
        rig.Settle();
        Assert.Equal(KeyModifiers.None, rig.State.Modifiers);
        Assert.Equal(0, rig.Presenter.Toggles);
    }

    [Fact]
    public void Leaving_lets_go_of_every_key_and_keys_without_the_focus_do_not_count()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 0 {Keys.A} 1");
        rig.Presenter.Until(() => rig.State.DownCount == 2, "the keys did not go down");

        rig.Tell("leave 0");
        rig.Presenter.Until(() => !rig.State.HasFocus, "the focus did not leave");
        Assert.Equal(0, rig.State.DownCount);
        Assert.Equal(KeyModifiers.None, rig.State.Modifiers);

        // No compositor sends these to a client without the focus; one that did would not be believed.
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.LeftShift} 0");
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not come back");
        rig.Settle();
        Assert.Equal(0, rig.Presenter.Menus);
        Assert.Equal(0, rig.State.DownCount);
    }

    [Fact]
    public void Keys_held_when_the_focus_arrives_do_not_fire()
    {
        using var rig = Rig.Start();

        // The user comes over from another window with Shift and F2 down.
        rig.Tell($"enter 0 {Keys.LeftShift} {Keys.F2}");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");
        Assert.True(rig.State.IsDown(Keys.F2));
        Assert.Equal(KeyModifiers.Shift, rig.State.Modifiers);
        rig.Settle();
        Assert.Equal(0, rig.Presenter.Menus);

        // F2 again, Shift never let go of: this one is meant for the game.
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire after the key came up");
    }

    [Fact]
    public void A_listener_made_while_the_game_has_the_focus_is_told_so()
    {
        using var compositor = FakeCompositor.Start();
        using var game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard: true);
        game.StartDispatching();
        compositor.Command($"enter 0 {Keys.LeftShift}");

        using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, game.Display, 0, null);
        Assert.NotNull(keyboard);
        var presenter = new Presenter(keyboard, Hotkeys, Extra);
        presenter.Until(() => keyboard.State.HasFocus, "the new keyboard was not given the focus");
        Assert.Equal(KeyModifiers.Shift, keyboard.State.Modifiers);
        compositor.Command($"key 0 {Keys.F2} 1", presenter.Present);
        presenter.Until(() => presenter.Menus == 1, "Shift+F2 did not fire");
    }

    [Fact]
    public void A_seat_that_is_removed_takes_its_keys_with_it_and_one_that_is_added_is_heard()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");

        // The listener gives its seat and keyboard back; the game's own stay (this game does nothing about it).
        rig.Tell("remove 0");
        rig.Await(rig.OwnKeyboards, rig.OwnKeyboards);
        rig.Presenter.Until(() => !rig.State.HasFocus, "the removed seat kept the focus");
        Assert.Equal(0, rig.State.DownCount);
        Assert.True(rig.Keyboard.IsAlive);

        rig.Tell("add 0");
        rig.Await(rig.OwnKeyboards + 1, rig.OwnKeyboards + 1);
        rig.Tell($"enter 0 {Keys.LeftShift}");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "the new seat's Shift+F2 did not fire");
    }

    [Fact]
    public void A_seat_that_loses_its_keyboard_lets_go_and_hears_again_when_it_is_back()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");

        // The keyboard is unplugged: the listener releases its wl_keyboard and keeps the seat.
        rig.Tell("caps 0 0");
        rig.Await(rig.OwnKeyboards + 1, rig.OwnKeyboards);
        rig.Presenter.Until(() => !rig.State.HasFocus, "the keyboard that went kept the focus");
        Assert.Equal(0, rig.State.DownCount);

        // Plugged in again. The compositor still has the surface focused and both keys down, and says so to the new
        // keyboard: held, so no second fire.
        rig.Tell("caps 0 1");
        rig.Await(rig.OwnKeyboards + 1, rig.OwnKeyboards + 1);
        rig.Presenter.Until(() => rig.State.HasFocus, "the new keyboard was not given the focus");
        Assert.True(rig.State.IsDown(Keys.F2));
        rig.Settle();
        Assert.Equal(1, rig.Presenter.Menus);

        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 2, "Shift+F2 did not fire on the new keyboard");
    }

    [Fact]
    public void Two_seats_are_two_keyboards_in_front_of_one_game()
    {
        using var rig = Rig.Start();
        rig.Tell("add 1");
        rig.Await(1, 1, seat: 1);
        rig.Tell("enter 0");
        rig.Tell("enter 1");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");

        // Shift on one keyboard, F2 on the other.
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Tell($"key 1 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift on one seat and F2 on the other did not fire");

        // F2 on the first as well: the key is down already, so that is no press, and it stays down until both are up.
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Tell($"key 1 {Keys.F2} 0");
        rig.Settle(seat: 1);
        Assert.Equal(1, rig.Presenter.Menus);
        Assert.True(rig.State.IsDown(Keys.F2));
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Presenter.Until(() => !rig.State.IsDown(Keys.F2), "F2 did not come up");

        // One seat's focus leaving takes that seat's keys, not the other's, and not the focus.
        rig.Tell($"key 1 {Keys.LeftControl} 1");
        rig.Presenter.Until(() => rig.State.Modifiers == (KeyModifiers.Shift | KeyModifiers.Control), "Ctrl did not go down");
        rig.Tell("leave 1");
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "the leaving seat's Ctrl stayed down");
        Assert.True(rig.State.HasFocus);
        rig.Tell("leave 0");
        rig.Presenter.Until(() => !rig.State.HasFocus, "the focus stayed after both seats left");
        Assert.Equal(0, rig.State.DownCount);

        // The second seat going away altogether is survived, and the first goes on working.
        rig.Tell("remove 1");
        rig.Await(0, 0, seat: 1);
        rig.Tell($"enter 0 {Keys.LeftShift}");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 2, "the remaining seat's Shift+F2 did not fire");
    }

    /// <summary>
    /// Every version of <c>wl_seat</c> a compositor may offer: what is bound, and how each object is given back
    /// (<c>wl_keyboard.release</c> exists from 3, <c>wl_seat.release</c> from 5; before that the proxy is dropped).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void Every_seat_version_works(int version)
    {
        using var rig = Rig.Start(ownKeyboard: false, setUp: ["remove 0", string.Create(CultureInfo.InvariantCulture, $"add 0 {version}")]);
        rig.Tell($"enter 0 {Keys.LeftShift}");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 1, "Shift+F2 did not fire");

        rig.Tell("caps 0 0");
        rig.Presenter.Until(() => !rig.State.HasFocus, "the keyboard that went kept the focus");
        if (version >= 3)
        {
            rig.Await(1, 0);
        }

        rig.Tell("caps 0 1");
        rig.Presenter.Until(() => rig.State.HasFocus, "the new keyboard was not given the focus");
        rig.Tell($"key 0 {Keys.F2} 0");
        rig.Tell($"key 0 {Keys.F2} 1");
        rig.Presenter.Until(() => rig.Presenter.Menus == 2, "Shift+F2 did not fire on the new keyboard");

        rig.Keyboard.Dispose();
        Assert.False(rig.Keyboard.IsAlive);
        if (version >= 5)
        {
            rig.Compositor.Command("await 0 0 0");
        }
        else if (version >= 3)
        {
            rig.Compositor.Command("await 0 1 0");
        }
    }

    [Fact]
    public void The_game_still_gets_everything_that_is_its_own()
    {
        using var rig = Rig.Start();
        Assert.True(rig.Game.Keymaps >= 1, "the game's keyboard was not sent its keymap");
        var globals = rig.Game.Globals;

        // The listener polls as fast as it can throughout, dispatching its queue while the game's thread reads the
        // socket and dispatches its own.
        rig.Tell("enter 0");
        rig.Tell($"burst 0 {Keys.A} 500");
        rig.Presenter.Until(() => rig.Game.KeyEvents == 1000 && rig.Presenter.Presses == 500, "not every key reached both the game and the listener");
        Assert.Equal(1, rig.Game.Enters);

        rig.Tell("leave 0");
        rig.Tell("keymap 0");
        rig.Tell("add 1");
        rig.Presenter.Until(() => rig.Game.Leaves == 1 && rig.Game.Keymaps >= 2 && rig.Game.Globals == globals + 1, "the game missed an event on its own queue");
    }

    [Fact]
    public void Every_keymap_descriptor_is_closed()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Settle();
        var before = OpenDescriptors();
        for (var i = 0; i < 200; i++)
        {
            rig.Tell("keymap 0");
        }

        rig.Settle();
        Presenter.Wait(() => rig.Game.Keymaps >= 201, "the game did not get its keymaps");
        var after = OpenDescriptors();
        Assert.True(after - before < 20, $"{after - before} more descriptors are open after 200 keymaps");
    }

    [Fact]
    public void A_hundred_thousand_idle_polls_allocate_nothing()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");
        var keyboard = rig.Keyboard;

        // The game's thread is asleep in wl_display_dispatch, having announced its read: the usual state of a game.
        var (asleepBytes, asleepNs) = MeasureIdle(keyboard);
        rig.Game.StopDispatching();
        var (aloneBytes, aloneNs) = MeasureIdle(keyboard);

        // And as a game calls it: once per frame, with everything gone cold in between.
        var paced = new Presenter(keyboard, Hotkeys, Extra).PacedNanoseconds(presents: 300, millisecondsApart: 2);

        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"Wayland idle poll: {asleepNs:0} ns with the game's thread in wl_display_dispatch, {aloneNs:0} ns with no other reader, {paced:0} ns at one poll every 2 ms"));
        Assert.Equal(0, asleepBytes);
        Assert.Equal(0, aloneBytes);
        Assert.True(rig.State.HasFocus);
        Assert.True(asleepNs < 100_000 && aloneNs < 100_000, $"an idle poll took {asleepNs:0} ns and {aloneNs:0} ns");
    }

    [Fact]
    public void Polls_that_hear_keys_allocate_nothing()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");

        // Warm: the callbacks and the tracker have run. Then the measured keys are sent, and heard by this thread.
        rig.Tell($"burst 0 {Keys.A} 200");
        rig.Presenter.Until(() => rig.Presenter.Presses == 200, "the first keys were not heard");
        rig.Compositor.Command($"burst 0 {Keys.A} 2000");
        var keyboard = rig.Keyboard;
        long presses = 0;
        var started = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        while (presses < 2000 && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
        {
            keyboard.Poll(0);
            presses += keyboard.State.PressCount;
            _ = Hotkeys.Update(in keyboard.State);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(2000, presses);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void A_stream_of_keys_polled_while_the_game_dispatches_loses_none()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");

        // The presenting thread polls flat out and the game's thread sits in wl_display_dispatch, reading for both,
        // for a few seconds of keys arriving as fast as the compositor can write them.
        var stop = false;
        var presenter = rig.Presenter;
        var presenting = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                presenter.Present();
            }
        })
        {
            IsBackground = true,
            Name = "presenting",
        };
        presenting.Start();

        long sent = 0;
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(3))
            {
                rig.Compositor.Command($"burst 0 {Keys.A} 250");
                sent += 250;
            }

            Presenter.Wait(
                () => presenter.Presses == sent && rig.Game.KeyEvents == 2 * sent,
                () => FormattableString.Invariant($"of {sent} presses the listener heard {presenter.Presses} in {presenter.Presents} polls, and the game got {rig.Game.KeyEvents} of {2 * sent} events; alive={rig.Keyboard.IsAlive} error={rig.Game.Error}\n{rig.Compositor.Errors()}"));
        }
        finally
        {
            Volatile.Write(ref stop, true);
            Assert.True(presenting.Join(TimeSpan.FromSeconds(30)), "the presenting thread did not come back from a poll");
        }

        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"Wayland stream: {sent} presses in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s over {presenter.Presents} polls, none lost"));
        Assert.Equal(sent, presenter.Presses);
        Assert.Equal(2 * sent, rig.Game.KeyEvents);
        Assert.Equal(0, rig.State.DownCount);
        Assert.True(rig.Keyboard.IsAlive);
    }

    [Fact]
    public void Disposing_while_the_game_dispatches_gives_everything_back()
    {
        using var compositor = FakeCompositor.Start();
        using var game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard: true);
        game.StartDispatching();
        compositor.Command("enter 0");
        var before = OpenDescriptors();
        const int Rounds = 40;
        for (var round = 0; round < Rounds; round++)
        {
            var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, game.Display, 0, null);
            Assert.NotNull(keyboard);
            var presenter = new Presenter(keyboard, Hotkeys, Extra);

            // Half of them are disposed before they were ever polled, with their first events still on the way.
            if (round % 2 == 0)
            {
                compositor.Command("await 0 2 2", presenter.Present);
            }

            // Keys in flight, and (the game's thread having read them) in the listener's queue, when it goes.
            compositor.Command($"burst 0 {Keys.A} 300");
            if (round % 4 == 0)
            {
                presenter.Present();
            }

            keyboard.Dispose();
            Assert.False(keyboard.IsAlive);
            Assert.False(keyboard.State.HasFocus);

            // The compositor has the game's own seat and keyboard left, and nothing of the listener's.
            compositor.Command("await 0 1 1");

            // Nothing happens after disposal, however often it is asked.
            keyboard.Poll(0);
            keyboard.Dispose();
            Assert.Equal(0, keyboard.State.PressCount);
        }

        Presenter.Wait(() => game.KeyEvents == 2 * 300 * Rounds, "the game did not get all of its keys");
        var after = OpenDescriptors();
        Assert.True(after - before < 10, $"{after - before} more descriptors are open after {Rounds} listeners");
    }

    [Fact]
    public void Disposing_from_another_thread_while_a_thread_presents_is_safe()
    {
        using var compositor = FakeCompositor.Start();
        using var game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard: true);
        game.StartDispatching();
        compositor.Command("enter 0");
        for (var round = 0; round < 20; round++)
        {
            var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, game.Display, 0, null);
            Assert.NotNull(keyboard);
            var presenter = new Presenter(keyboard, Hotkeys, Extra);
            var stop = false;
            var presenting = new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    presenter.Present();
                }
            })
            {
                IsBackground = true,
                Name = "presenting",
            };
            presenting.Start();
            try
            {
                // The other thread's presents are what brings the keyboard about.
                compositor.Command("await 0 2 2");
                compositor.Command($"burst 0 {Keys.A} 100");
                Presenter.Wait(() => presenter.Presses > 0, "the presenting thread heard nothing");
                keyboard.Dispose();
                compositor.Command("await 0 1 1");
            }
            finally
            {
                Volatile.Write(ref stop, true);
                Assert.True(presenting.Join(TimeSpan.FromSeconds(30)), "the presenting thread did not come back from a poll");
            }

            Assert.False(keyboard.IsAlive);
        }
    }

    [Fact]
    public void A_compositor_that_goes_away_leaves_the_listener_inert()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");

        rig.Compositor.Kill();
        rig.Presenter.Until(() => !rig.Keyboard.IsAlive, "the listener did not notice that the compositor is gone");
        Assert.False(rig.State.HasFocus);
        Assert.Equal(0, rig.State.DownCount);
        Assert.Equal(KeyModifiers.None, rig.State.Modifiers);

        for (var present = 0; present < 1000; present++)
        {
            rig.Presenter.Present();
        }

        Assert.Equal(0, rig.State.PressCount);
        Presenter.Wait(() => rig.Game.DispatchEnded, "the game's thread did not see the connection end");

        // The display object is still the game's to free: disposal frees what was made on it and sends nothing.
        rig.Keyboard.Dispose();
        rig.Keyboard.Poll(0);
    }

    /// <summary>
    /// The game destroyed its instance and left the surface: whether the display is still there is not known. The
    /// keyboard is abandoned: nothing is sent, nothing destroyed, and the display, which here is still there, can
    /// be listened to afresh.
    /// </summary>
    [Fact]
    public void An_abandoned_keyboard_asks_nothing_more_of_the_display_and_leaves_what_it_made()
    {
        using var rig = Rig.Start();
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");
        Assert.Equal((2, 2), rig.Compositor.Count(0));
        var keysBefore = rig.Game.KeyEvents;

        rig.Keyboard.Abandon();
        rig.Keyboard.Poll(0);
        Assert.False(rig.Keyboard.IsAlive);

        // The game's thread flushes the display with every event it waits for: a destructor sent by the
        // abandoned keyboard would have gone out with this one. None did.
        rig.Compositor.Command($"key 0 {Keys.A} 1");
        Presenter.Wait(() => rig.Game.KeyEvents == keysBefore + 1, "the game did not get its key");
        Assert.Equal((2, 2), rig.Compositor.Count(0));

        // Asked again, the display gets a listener of its own again, which goes as listeners do.
        var again = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, 0, null);
        Assert.NotNull(again);
        var presenter = new Presenter(again, Hotkeys);
        presenter.Until(() => rig.Compositor.Count(0) == (3, 3), "the new listener did not get its seat and keyboard");
        again.Dispose();
        rig.Compositor.Command($"key 0 {Keys.A} 0");
        Presenter.Wait(() => rig.Compositor.Count(0) == (2, 2), "the new listener's seat and keyboard were not given back");
    }

    [Fact]
    public void Two_surfaces_on_one_display_share_one_listener_and_a_press_fires_once()
    {
        using var rig = Rig.Start();

        // The game creates a second surface on the same display: the layer asks for a second keyboard.
        var second = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, 0, null);
        Assert.NotNull(second);
        Assert.NotSame(rig.Keyboard, second);
        var other = new Presenter(second, Hotkeys);

        void PresentBoth()
        {
            rig.Presenter.Present();
            other.Present();
        }

        void Until(Func<bool> seen, string what) => rig.Presenter.Until(
            () =>
            {
                other.Present();
                return seen();
            },
            what);

        // Still one seat and one keyboard of the listener's at the compositor, beside the game's own.
        rig.Compositor.Command("enter 0", PresentBoth);
        Until(() => rig.State.HasFocus && second.State.HasFocus, "the focus did not reach both keyboards");
        Assert.Equal((2, 2), rig.Compositor.Count(0));

        // Ten presses of the hotkey, each heard by whichever surface presents first, and by that one only.
        rig.Compositor.Command($"key 0 {Keys.LeftShift} 1", PresentBoth);
        for (var press = 1; press <= 10; press++)
        {
            rig.Compositor.Command($"key 0 {Keys.F2} 1", PresentBoth);
            Until(() => rig.State.IsDown(Keys.F2) && second.State.IsDown(Keys.F2), "F2 did not go down for both keyboards");
            Assert.Equal(press, rig.Presenter.Menus + other.Menus);
            rig.Compositor.Command($"key 0 {Keys.F2} 0", PresentBoth);
            Until(() => !rig.State.IsDown(Keys.F2) && !second.State.IsDown(Keys.F2), "F2 did not come up for both keyboards");
        }

        Assert.Equal(KeyModifiers.Shift, rig.State.Modifiers);
        Assert.Equal(KeyModifiers.Shift, second.State.Modifiers);

        // The first surface is destroyed: the second goes on hearing, on the same listener.
        rig.Keyboard.Dispose();
        Assert.False(rig.Keyboard.IsAlive);
        Assert.True(second.IsAlive);
        rig.Compositor.Command($"key 0 {Keys.F2} 1", other.Present);
        other.Until(() => other.Menus + rig.Presenter.Menus == 11, "the remaining keyboard did not hear Shift+F2");
        Assert.Equal((2, 2), rig.Compositor.Count(0));

        // The second is destroyed too: now the listener gives its seat and keyboard back.
        second.Dispose();
        rig.Compositor.Command("await 0 1 1");

        // And a surface created afterwards starts a new one.
        using var third = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, 0, null);
        Assert.NotNull(third);
        var again = new Presenter(third, Hotkeys);
        rig.Compositor.Command("await 0 2 2", again.Present);
        again.Until(() => third.State.HasFocus, "the new listener was not given the focus");
    }

    [Fact]
    public void Two_surfaces_presenting_on_two_threads_lose_no_press_and_hear_none_twice()
    {
        using var rig = Rig.Start();
        var second = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, 0, null);
        Assert.NotNull(second);
        rig.Tell("enter 0");
        rig.Presenter.Until(() => rig.State.HasFocus, "the focus did not arrive");

        var stop = false;
        var presenters = new[] { rig.Presenter, new Presenter(second, Hotkeys) };
        var threads = presenters.Select(presenter => new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                presenter.Present();
            }
        })
        {
            IsBackground = true,
            Name = "presenting",
        }).ToArray();
        foreach (var thread in threads)
        {
            thread.Start();
        }

        long sent = 0;
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            {
                rig.Compositor.Command($"burst 0 {Keys.A} 250");
                sent += 250;
            }

            Presenter.Wait(
                () => presenters.Sum(p => p.Presses) >= sent && rig.Game.KeyEvents == 2 * sent,
                () => FormattableString.Invariant($"of {sent} presses the two keyboards heard {presenters[0].Presses} and {presenters[1].Presses}"));
        }
        finally
        {
            Volatile.Write(ref stop, true);
            foreach (var thread in threads)
            {
                Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "a presenting thread did not come back from a poll");
            }
        }

        Assert.Equal(sent, presenters.Sum(p => p.Presses));
        second.Dispose();
    }

    /// <summary>
    /// The child of a fork has the parent's socket. The kernel empties the canary page in a real child
    /// (<see cref="InteropTests.The_child_of_a_fork_knows_that_it_is_one"/>); here the test empties it, and looks at
    /// what the listener then does to the connection: nothing.
    /// </summary>
    [Fact]
    public unsafe void In_the_child_of_a_fork_the_connection_is_left_alone()
    {
        using var rig = Rig.Start();
        Assert.SkipUnless(Interop.ForkCanary.Page != null, "this kernel has no MADV_WIPEONFORK (Linux 4.14)");
        rig.Tell("enter 0");
        rig.Tell($"key 0 {Keys.LeftShift} 1");
        rig.Presenter.Until(() => rig.State.Modifiers == KeyModifiers.Shift, "Shift did not go down");
        var keysBefore = rig.Game.KeyEvents;

        *Interop.ForkCanary.Page = 0;
        try
        {
            // Keys arrive on the shared socket: they are the parent's, and nothing of them is dispatched here.
            rig.Compositor.Command($"burst 0 {Keys.A} 50");
            rig.Presenter.Present();
            Assert.False(rig.Keyboard.IsAlive);
            Assert.False(rig.State.HasFocus);
            Assert.Equal(0, rig.State.DownCount);
            Assert.Equal(0, rig.State.PressCount);
            Assert.Null(GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, 0, null));

            // Disposal sends no destructor: the parent's listener still has its seat and its keyboard.
            rig.Keyboard.Dispose();
            rig.Compositor.Command($"key 0 {Keys.LeftShift} 0");
            Assert.Equal((2, 2), rig.Compositor.Count(0));
        }
        finally
        {
            *Interop.ForkCanary.Page = 1;
        }

        // The game's own thread, which reads the socket, went on getting its events meanwhile.
        Presenter.Wait(() => rig.Game.KeyEvents == keysBefore + 101, "the game missed keys");
    }

    [Fact]
    public unsafe void What_is_not_a_display_of_the_game_s_libwayland_gets_no_listener()
    {
        // A connection, so that the library is in this process as it is in a game's.
        using var compositor = FakeCompositor.Start();
        using var game = WaylandGame.Connect(compositor.SocketPath, ownKeyboard: false);

        Assert.Null(WaylandKeyboard.TryCreate(0));
        Assert.Null(GameKeyboard.TryCreate(WindowSystem.Wayland, 0, 0, null));
        Assert.Null(GameKeyboard.TryCreate(WindowSystem.Unknown, game.Display, 0, null));
        Assert.Null(GameKeyboard.TryCreate((WindowSystem)99, game.Display, 0, null));

        // Memory that is not a wl_display of this library: empty, and pointing at something else.
        var impostor = (nint*)NativeMemory.AllocZeroed(64, (nuint)sizeof(nint));
        try
        {
            Assert.Null(WaylandKeyboard.TryCreate((nint)impostor));
            impostor[0] = (nint)(impostor + 8);
            Assert.Null(WaylandKeyboard.TryCreate((nint)impostor));
        }
        finally
        {
            NativeMemory.Free(impostor);
        }

        // And the real one does.
        using var keyboard = WaylandKeyboard.TryCreate(game.Display);
        Assert.NotNull(keyboard);
    }

    private static (long Bytes, double NanosecondsPerPoll) MeasureIdle(GameKeyboard keyboard)
    {
        const int Polls = 100_000;
        for (var warm = 0; warm < 2000; warm++)
        {
            keyboard.Poll(0);
            _ = Hotkeys.Update(in keyboard.State);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var poll = 0; poll < Polls; poll++)
        {
            keyboard.Poll(0);
            _ = Hotkeys.Update(in keyboard.State);
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        return (bytes, elapsed.TotalNanoseconds / Polls);
    }

    private static int OpenDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
}
