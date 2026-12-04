using NvHdrVk.Core.Settings;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// The rules of a hotkey, on made-up keyboards: it fires on the edge, with exactly its modifiers, once.
/// </summary>
public class HotkeyTrackerTests
{
    private static readonly HotkeyTracker Defaults = new(Keys.Chord("Shift+F2"), Keys.Chord("Shift+F3"));

    /// <summary>A keyboard that is polled, and a present after each poll: what the layer does.</summary>
    private sealed class Game(HotkeyTracker tracker)
    {
        private KeyboardState _state;

        public Game Focus()
        {
            _state.GainFocus();
            return this;
        }

        public Game Unfocus()
        {
            _state.LoseFocus();
            return this;
        }

        public Game Held(params int[] codes)
        {
            foreach (var code in codes)
            {
                _state.Hold(code);
            }

            return this;
        }

        public Game Down(params int[] codes)
        {
            foreach (var code in codes)
            {
                _state.Press(code);
            }

            return this;
        }

        public Game Up(params int[] codes)
        {
            foreach (var code in codes)
            {
                _state.Release(code);
            }

            return this;
        }

        /// <summary>The end of a poll: what fired, and the next poll begins.</summary>
        public HotkeyActions Present()
        {
            var fired = tracker.Update(in _state);
            _state.BeginPoll();
            return fired;
        }
    }

    [Fact]
    public void A_hotkey_fires_when_its_key_goes_down_with_its_modifiers_held()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftShift).Present());
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.F2).Present());
    }

    [Fact]
    public void Each_hotkey_fires_for_its_own_chord()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Toggle, game.Down(Keys.RightShift, Keys.F3).Present());
        game.Up(Keys.RightShift, Keys.F3);
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Present());
    }

    [Fact]
    public void Holding_the_key_does_not_fire_again()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Present());
        for (var present = 0; present < 1000; present++)
        {
            // A compositor's or a sample's "still down" is not a press.
            Assert.Equal(HotkeyActions.None, game.Down(Keys.F2).Present());
        }
    }

    [Fact]
    public void The_key_must_come_up_before_it_fires_again()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Present());

        // Letting go of the modifier and taking it again is not the key going down.
        Assert.Equal(HotkeyActions.None, game.Up(Keys.LeftShift).Present());
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftShift).Present());

        Assert.Equal(HotkeyActions.None, game.Up(Keys.F2).Present());
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.F2).Present());
        Assert.Equal(HotkeyActions.None, game.Up(Keys.F2).Present());
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.F2).Present());
    }

    [Fact]
    public void A_tap_shorter_than_a_present_fires()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Up(Keys.F2, Keys.LeftShift).Present());
        Assert.Equal(HotkeyActions.None, game.Present());
    }

    [Fact]
    public void Two_taps_within_one_present_fire_once()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Up(Keys.F2).Down(Keys.F2).Present());
    }

    [Fact]
    public void An_extra_modifier_means_no_fire()
    {
        foreach (var (extra, modifier) in Keys.ModifierKeys)
        {
            if (modifier == KeyModifiers.Shift)
            {
                continue;
            }

            var game = new Game(Defaults).Focus();
            Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftShift, extra, Keys.F2).Present());

            // Still held with the extra modifier gone: the press was the other chord's.
            Assert.Equal(HotkeyActions.None, game.Up(extra).Present());
        }
    }

    [Fact]
    public void A_missing_modifier_means_no_fire()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.None, game.Down(Keys.F2).Present());
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftShift).Present());
        game.Up(Keys.F2, Keys.LeftShift);
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftControl, Keys.F1).Present());
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftAlt).Present());
    }

    [Fact]
    public void The_modifier_must_be_down_before_the_key_and_still_down()
    {
        var late = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.None, late.Down(Keys.F2, Keys.LeftShift).Present());

        var early = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.None, early.Down(Keys.LeftShift).Up(Keys.LeftShift).Down(Keys.F2).Present());
    }

    /// <summary>Every combination of modifiers held against every combination a chord can ask for.</summary>
    [Fact]
    public void A_chord_fires_for_exactly_its_modifiers_and_no_others()
    {
        const int Combinations = 16;
        for (var asked = 0; asked < Combinations; asked++)
        {
            var tracker = new HotkeyTracker(KeyChord.Unbound, new KeyChord((KeyModifiers)asked, Keys.F3));
            for (var held = 0; held < Combinations; held++)
            {
                // Once with the left keys, once with the right ones.
                foreach (var side in new[] { 0, 1 })
                {
                    var game = new Game(tracker).Focus();
                    foreach (var (code, modifier) in Keys.ModifierKeys.Where((_, i) => i % 2 == side))
                    {
                        if (((KeyModifiers)held & modifier) != 0)
                        {
                            game.Down(code);
                        }
                    }

                    var expected = held == asked ? HotkeyActions.Toggle : HotkeyActions.None;
                    Assert.Equal(expected, game.Down(Keys.F3).Present());
                }
            }
        }
    }

    [Fact]
    public void Keys_already_down_when_the_focus_arrives_do_not_fire()
    {
        var game = new Game(Defaults);
        Assert.Equal(HotkeyActions.None, game.Focus().Held(Keys.LeftShift, Keys.F2).Present());
        Assert.Equal(HotkeyActions.None, game.Present());

        // The key comes up and goes down again, with the Shift that was held throughout: that one is for the game.
        Assert.Equal(HotkeyActions.None, game.Up(Keys.F2).Present());
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.F2).Present());
    }

    [Fact]
    public void A_key_held_across_a_loss_of_focus_does_not_fire_when_the_focus_returns()
    {
        var game = new Game(Defaults).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift, Keys.F2).Present());
        Assert.Equal(HotkeyActions.None, game.Unfocus().Present());
        Assert.Equal(HotkeyActions.None, game.Focus().Held(Keys.LeftShift, Keys.F2).Present());
    }

    [Fact]
    public void Nothing_fires_without_the_focus()
    {
        var game = new Game(Defaults);
        Assert.Equal(HotkeyActions.None, game.Down(Keys.LeftShift, Keys.F2).Present());
        Assert.Equal(HotkeyActions.None, game.Focus().Unfocus().Down(Keys.LeftShift, Keys.F2).Present());
    }

    [Fact]
    public void An_unbound_hotkey_never_fires()
    {
        var tracker = new HotkeyTracker(KeyChord.Unbound, new KeyChord(KeyModifiers.Shift, 0));
        var game = new Game(tracker).Focus();
        Assert.Equal(HotkeyActions.None, game.Down(0).Present());
        for (var code = 1; code < KeyboardState.KeyCount; code++)
        {
            Assert.Equal(HotkeyActions.None, game.Down(code).Present());
        }

        Assert.Equal(HotkeyActions.None, new HotkeyTracker().Update(default));
    }

    [Fact]
    public void Hotkeys_bound_to_the_same_chord_all_fire()
    {
        var chord = Keys.Chord("Ctrl+F2");
        var two = new Game(new HotkeyTracker(chord, chord)).Focus();
        Assert.Equal(HotkeyActions.Menu | HotkeyActions.Toggle, two.Down(Keys.LeftControl, Keys.F2).Present());
    }

    [Fact]
    public void Different_hotkeys_pressed_within_one_present_all_fire()
    {
        var game = new Game(Defaults).Focus();
        var fired = game.Down(Keys.LeftShift, Keys.F2, Keys.F3).Present();
        Assert.Equal(HotkeyActions.Menu | HotkeyActions.Toggle, fired);
    }

    [Fact]
    public void Every_key_can_be_a_hotkey_and_only_that_key_fires_it()
    {
        for (var code = 1; code < KeyboardState.KeyCount; code++)
        {
            var tracker = new HotkeyTracker(KeyChord.Unbound, new KeyChord(KeyModifiers.None, code));
            var game = new Game(tracker).Focus();
            var other = code == Keys.A ? Keys.A + 1 : Keys.A;
            Assert.Equal(HotkeyActions.None, game.Down(other).Up(other).Present());
            Assert.Equal(HotkeyActions.Toggle, game.Down(code).Present());
        }
    }

    [Fact]
    public void A_modifier_key_can_be_a_hotkey_of_its_own()
    {
        // Written Key42 in the settings: the left Shift key, with nothing else held.
        var tracker = new HotkeyTracker(Keys.Chord("Key42"), Keys.Chord("Ctrl+Key42"));
        var game = new Game(tracker).Focus();
        Assert.Equal(HotkeyActions.Menu, game.Down(Keys.LeftShift).Present());
        game.Up(Keys.LeftShift);
        Assert.Equal(HotkeyActions.Toggle, game.Down(Keys.LeftControl, Keys.LeftShift).Present());
    }

    [Fact]
    public void Presses_beyond_what_a_poll_keeps_are_not_looked_at()
    {
        var game = new Game(Defaults).Focus();
        game.Down(Keys.LeftShift);
        for (var i = 0; i < KeyboardState.PressCapacity; i++)
        {
            game.Down(200 + i);
        }

        // The 34th press of one poll: counted, not kept, so it cannot fire. Nobody types that between two presents.
        Assert.Equal(HotkeyActions.None, game.Down(Keys.F2).Present());
    }

    [Fact]
    public void Trackers_with_the_same_chords_are_equal()
    {
        var same = new HotkeyTracker(Keys.Chord("Shift+F2"), Keys.Chord("Shift+F3"));
        Assert.Equal(Defaults, same);
        Assert.True(Defaults == same);
        Assert.Equal(Defaults.GetHashCode(), same.GetHashCode());
        Assert.True(Defaults != new HotkeyTracker(Keys.Chord("Shift+F2"), KeyChord.Unbound));
    }

    [Fact]
    public void Looking_for_hotkeys_allocates_nothing()
    {
        var state = default(KeyboardState);
        state.GainFocus();
        var tracker = Defaults;
        long fired = 0;

        void Presents()
        {
            for (var present = 0; present < 10_000; present++)
            {
                state.BeginPoll();
                state.Press(Keys.LeftShift);
                state.Press(Keys.F2);
                fired += (int)tracker.Update(in state);
                state.Release(Keys.F2);
                state.Release(Keys.LeftShift);
                var copy = state;
                fired += copy.DownCount + (int)copy.Modifiers;
            }
        }

        Presents();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Presents();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(2 * 10_000 * (long)HotkeyActions.Menu, fired);
    }
}
