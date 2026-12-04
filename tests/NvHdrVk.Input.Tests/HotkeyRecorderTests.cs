using NvHdrVk.Core.Settings;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>The key a person presses in the menu to make it a hotkey, with the modifiers they hold.</summary>
public class HotkeyRecorderTests
{
    private KeyboardState _state;

    public HotkeyRecorderTests() => _state.GainFocus();

    /// <summary>The end of a poll: what was heard, and the next poll begins.</summary>
    private KeyChord Poll()
    {
        var heard = HotkeyRecorder.Heard(in _state);
        _state.BeginPoll();
        return heard;
    }

    [Fact]
    public void A_key_is_heard_with_the_modifiers_held_as_it_went_down()
    {
        _state.Press(Keys.LeftControl);
        _state.Press(Keys.LeftShift);
        _state.Press(Keys.A);
        Assert.Equal(Keys.Chord("Ctrl+Shift+A"), Poll());
    }

    [Fact]
    public void Modifiers_alone_are_not_a_key_and_the_key_after_them_is()
    {
        _state.Press(Keys.LeftAlt);
        Assert.Equal(KeyChord.Unbound, Poll());
        _state.Press(Keys.RightControl);
        Assert.Equal(KeyChord.Unbound, Poll());
        _state.Press(Keys.F12);
        Assert.Equal(Keys.Chord("Ctrl+Alt+F12"), Poll());
    }

    [Fact]
    public void A_key_without_modifiers_is_heard_as_it_is()
    {
        _state.Press(Keys.F1);
        Assert.Equal(new KeyChord(KeyModifiers.None, Keys.F1), Poll());
    }

    [Fact]
    public void Of_two_keys_in_one_poll_the_first_is_heard()
    {
        _state.Press(Keys.F2);
        _state.Release(Keys.F2);
        _state.Press(Keys.LeftShift);
        _state.Press(Keys.F3);
        Assert.Equal(new KeyChord(KeyModifiers.None, Keys.F2), Poll());
    }

    [Fact]
    public void A_key_that_was_down_before_is_not_heard_until_it_goes_down_again()
    {
        _state.LoseFocus();
        _state.GainFocus();
        _state.Hold(Keys.F3);
        Assert.Equal(KeyChord.Unbound, Poll());
        _state.Release(Keys.F3);
        Assert.Equal(KeyChord.Unbound, Poll());
        _state.Press(Keys.F3);
        Assert.Equal(new KeyChord(KeyModifiers.None, Keys.F3), Poll());
    }

    [Fact]
    public void Nothing_pressed_is_nothing_heard()
    {
        Assert.Equal(KeyChord.Unbound, Poll());
        _state.Press(Keys.Down);
        _state.BeginPoll();
        Assert.Equal(KeyChord.Unbound, Poll());
    }
}
