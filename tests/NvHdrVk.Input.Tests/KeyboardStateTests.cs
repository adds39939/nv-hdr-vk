using System.Runtime.CompilerServices;
using NvHdrVk.Core.Settings;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// The keyboard as the listeners keep it: what is down, what counts as a press, and what the focus does to both.
/// </summary>
public class KeyboardStateTests
{
    private static KeyboardState Focused()
    {
        var state = default(KeyboardState);
        state.GainFocus();
        return state;
    }

    [Fact]
    public void A_new_state_has_no_focus_no_keys_and_no_presses()
    {
        var state = default(KeyboardState);
        Assert.False(state.HasFocus);
        Assert.Equal(0, state.DownCount);
        Assert.Equal(0, state.PressCount);
        Assert.Equal(KeyModifiers.None, state.Modifiers);
        for (var code = -1; code <= KeyboardState.KeyCount; code++)
        {
            Assert.False(state.IsDown(code));
        }
    }

    [Fact]
    public void It_is_a_plain_block_of_memory()
    {
        // Listeners keep one in unmanaged memory and copy it out at every poll.
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<KeyboardState>());
        Assert.Equal(KeyChord.MaxKeyCode + 1, KeyboardState.KeyCount);
        Assert.Equal(0, KeyboardState.KeyCount % 64);
        Assert.True(Unsafe.SizeOf<KeyboardState>() <= 256, $"{Unsafe.SizeOf<KeyboardState>()} bytes are copied at every poll");
    }

    [Fact]
    public void Every_key_can_go_down_and_up_and_is_a_press_once()
    {
        for (var code = 1; code < KeyboardState.KeyCount; code++)
        {
            var state = Focused();
            Assert.True(state.Press(code));
            Assert.True(state.IsDown(code));
            Assert.Equal(1, state.DownCount);
            Assert.Equal(1, state.PressCount);
            Assert.Equal(code, state.GetPress(0).KeyCode);

            // Down already: not a press again, however often it is said.
            Assert.False(state.Press(code));
            Assert.Equal(1, state.PressCount);

            state.Release(code);
            Assert.False(state.IsDown(code));
            Assert.Equal(0, state.DownCount);

            // Up again: the next time down is a press.
            Assert.True(state.Press(code));
            Assert.Equal(2, state.PressCount);
        }
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(KeyboardState.KeyCount)]
    [InlineData(KeyboardState.KeyCount + 8)]
    [InlineData(int.MaxValue)]
    public void A_code_that_is_no_key_is_ignored(int code)
    {
        var state = Focused();
        Assert.False(state.Press(code));
        state.Hold(code);
        state.Release(code);
        Assert.False(state.IsDown(code));
        Assert.Equal(0, state.DownCount);
        Assert.Equal(0, state.PressCount);
    }

    [Fact]
    public void Without_the_focus_nothing_is_down_and_nothing_is_a_press()
    {
        var state = default(KeyboardState);
        Assert.False(state.Press(Keys.F2));
        state.Hold(Keys.LeftShift);
        Assert.Equal(0, state.DownCount);
        Assert.Equal(0, state.PressCount);
        Assert.Equal(KeyModifiers.None, state.Modifiers);
    }

    [Fact]
    public void Losing_the_focus_lets_go_of_every_key()
    {
        var state = Focused();
        state.Press(Keys.LeftShift);
        state.Press(Keys.F2);
        state.Hold(Keys.A);
        state.LoseFocus();
        Assert.False(state.HasFocus);
        Assert.Equal(0, state.DownCount);
        Assert.Equal(KeyModifiers.None, state.Modifiers);

        // What was pressed before it went was pressed: the presses of this poll stay until the next begins.
        Assert.Equal(2, state.PressCount);

        // And the focus coming back brings none of them with it.
        state.GainFocus();
        Assert.Equal(0, state.DownCount);
    }

    [Fact]
    public void Gaining_the_focus_twice_keeps_what_is_held()
    {
        // Two seats: the second one's focus arrives while the first one's keys are down.
        var state = Focused();
        state.Press(Keys.F2);
        state.GainFocus();
        Assert.True(state.IsDown(Keys.F2));
    }

    [Fact]
    public void A_key_held_when_the_focus_arrives_is_down_but_is_not_a_press()
    {
        var state = Focused();
        state.Hold(Keys.F2);
        state.Hold(Keys.LeftShift);
        Assert.True(state.IsDown(Keys.F2));
        Assert.Equal(KeyModifiers.Shift, state.Modifiers);
        Assert.Equal(0, state.PressCount);

        // The same key reported down again (an X11 sample, a compositor repeating itself) is still not a press.
        Assert.False(state.Press(Keys.F2));
        Assert.Equal(0, state.PressCount);

        // Once it has come up it is a key like any other, and the Shift that was held all along is its modifier.
        state.Release(Keys.F2);
        Assert.True(state.Press(Keys.F2));
        Assert.Equal(new KeyPress(Keys.F2, KeyModifiers.Shift), state.GetPress(0));
    }

    [Fact]
    public void Each_modifier_key_is_its_modifier_and_both_sides_count()
    {
        foreach (var (code, modifier) in Keys.ModifierKeys)
        {
            var state = Focused();
            state.Press(code);
            Assert.Equal(modifier, state.Modifiers);
            state.Release(code);
            Assert.Equal(KeyModifiers.None, state.Modifiers);
        }

        var both = Focused();
        both.Press(Keys.LeftShift);
        both.Press(Keys.RightShift);
        both.Release(Keys.LeftShift);
        Assert.Equal(KeyModifiers.Shift, both.Modifiers);
        both.Release(Keys.RightShift);
        Assert.Equal(KeyModifiers.None, both.Modifiers);

        var all = Focused();
        all.Press(Keys.LeftShift);
        all.Press(Keys.RightControl);
        all.Press(Keys.LeftAlt);
        all.Press(Keys.RightMeta);
        Assert.Equal(KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Super, all.Modifiers);
    }

    [Fact]
    public void No_other_key_is_a_modifier()
    {
        for (var code = 1; code < KeyboardState.KeyCount; code++)
        {
            if (Array.Exists(Keys.ModifierKeys, k => k.Code == code))
            {
                continue;
            }

            var state = Focused();
            state.Press(code);
            Assert.Equal(KeyModifiers.None, state.Modifiers);
        }
    }

    [Fact]
    public void A_press_carries_the_modifiers_of_its_moment()
    {
        var state = Focused();
        state.Press(Keys.F1);
        state.Press(Keys.LeftShift);
        state.Press(Keys.F2);
        state.Press(Keys.LeftControl);
        state.Release(Keys.LeftShift);
        state.Press(Keys.F3);
        state.Release(Keys.LeftControl);

        Assert.Equal(5, state.PressCount);
        Assert.Equal(new KeyPress(Keys.F1, KeyModifiers.None), state.GetPress(0));
        Assert.Equal(new KeyPress(Keys.F2, KeyModifiers.Shift), state.GetPress(2));
        Assert.Equal(new KeyPress(Keys.F3, KeyModifiers.Control), state.GetPress(4));

        // A modifier key is not its own modifier: Shift went down with nothing held, Ctrl with Shift held.
        Assert.Equal(new KeyPress(Keys.LeftShift, KeyModifiers.None), state.GetPress(1));
        Assert.Equal(new KeyPress(Keys.LeftControl, KeyModifiers.Shift), state.GetPress(3));
    }

    [Fact]
    public void A_new_poll_forgets_the_presses_and_keeps_the_keys()
    {
        var state = Focused();
        state.Press(Keys.LeftShift);
        state.Press(Keys.F2);
        state.BeginPoll();
        Assert.Equal(0, state.PressCount);
        Assert.True(state.IsDown(Keys.F2));
        Assert.Equal(KeyModifiers.Shift, state.Modifiers);
        Assert.Throws<ArgumentOutOfRangeException>(() => Peek(state, 0));
    }

    [Fact]
    public void More_presses_than_are_kept_are_counted_and_the_first_ones_kept()
    {
        var state = Focused();
        const int Presses = KeyboardState.PressCapacity + 9;
        for (var i = 0; i < Presses; i++)
        {
            Assert.True(state.Press(100 + i + (i >= 25 ? 1 : 0))); // not 125, a modifier
        }

        Assert.Equal(Presses, state.PressCount);
        Assert.Equal(100, state.GetPress(0).KeyCode);
        Assert.Equal(100 + KeyboardState.PressCapacity, state.GetPress(KeyboardState.PressCapacity - 1).KeyCode);
        Assert.Throws<ArgumentOutOfRangeException>(() => Peek(state, KeyboardState.PressCapacity));
        Assert.Throws<ArgumentOutOfRangeException>(() => Peek(state, -1));
        Assert.Equal(Presses, state.DownCount);
    }

    [Fact]
    public void Two_states_are_equal_when_they_show_the_same()
    {
        var one = Focused();
        var other = Focused();
        Assert.Equal(one, other);
        one.Press(Keys.F2);
        Assert.NotEqual(one, other);
        other.Press(Keys.F2);
        Assert.True(one == other);
        Assert.Equal(one.GetHashCode(), other.GetHashCode());
        other.BeginPoll();
        Assert.True(one != other);
        Assert.NotEqual(default, one);
    }

    private static KeyPress Peek(KeyboardState state, int index) => state.GetPress(index);
}
