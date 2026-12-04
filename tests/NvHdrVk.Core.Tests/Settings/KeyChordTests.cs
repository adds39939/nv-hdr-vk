using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class KeyChordTests
{
    /// <summary>Key codes are Linux evdev codes from linux/input-event-codes.h.</summary>
    [Theory]
    [InlineData("F1", 59)]
    [InlineData("F2", 60)]
    [InlineData("F10", 68)]
    [InlineData("F11", 87)]
    [InlineData("F12", 88)]
    [InlineData("F13", 183)]
    [InlineData("F24", 194)]
    [InlineData("A", 30)]
    [InlineData("Q", 16)]
    [InlineData("P", 25)]
    [InlineData("L", 38)]
    [InlineData("Z", 44)]
    [InlineData("M", 50)]
    [InlineData("1", 2)]
    [InlineData("9", 10)]
    [InlineData("0", 11)]
    [InlineData("Escape", 1)]
    [InlineData("Tab", 15)]
    [InlineData("Enter", 28)]
    [InlineData("Space", 57)]
    [InlineData("Grave", 41)]
    [InlineData("Home", 102)]
    [InlineData("End", 107)]
    [InlineData("Insert", 110)]
    [InlineData("Delete", 111)]
    [InlineData("PageUp", 104)]
    [InlineData("PageDown", 109)]
    [InlineData("Up", 103)]
    [InlineData("Down", 108)]
    [InlineData("Left", 105)]
    [InlineData("Right", 106)]
    [InlineData("ScrollLock", 70)]
    [InlineData("Pause", 119)]
    [InlineData("PrintScreen", 99)]
    public void Key_names_map_to_evdev_codes(string name, int code)
    {
        Assert.True(KeyChord.TryParse(name, out var chord));
        Assert.Equal(new KeyChord(KeyModifiers.None, code), chord);
        Assert.Equal(name, chord.ToString());
    }

    [Theory]
    [InlineData("Shift+F2", KeyModifiers.Shift, 60, "Shift+F2")]
    [InlineData("shift+f2", KeyModifiers.Shift, 60, "Shift+F2")]
    [InlineData(" Shift + F2 ", KeyModifiers.Shift, 60, "Shift+F2")]
    [InlineData("F2+Shift", KeyModifiers.Shift, 60, "Shift+F2")]
    [InlineData("Shift+Ctrl+Alt+Super+Home", KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Super, 102, "Ctrl+Alt+Shift+Super+Home")]
    [InlineData("Control+Meta+b", KeyModifiers.Control | KeyModifiers.Super, 48, "Ctrl+Super+B")]
    [InlineData("Win+Ctrl+Ctrl+F12", KeyModifiers.Control | KeyModifiers.Super, 88, "Ctrl+Super+F12")]
    public void Chords_parse_in_any_order_and_case_and_print_canonically(string text, KeyModifiers modifiers, int code, string canonical)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.Equal(new KeyChord(modifiers, code), chord);
        Assert.Equal(canonical, chord.ToString());
        Assert.True(KeyChord.TryParse(canonical, out var again));
        Assert.Equal(chord, again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_text_is_no_key(string? text)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.False(chord.IsBound);
        Assert.Equal(KeyChord.Unbound, chord);
        Assert.Equal("", chord.ToString());
    }

    [Theory]
    [InlineData("Shift")] // modifiers alone
    [InlineData("Ctrl+Alt")]
    [InlineData("F2+F3")] // two keys
    [InlineData("Shift+Banana")]
    [InlineData("Shift++F2")]
    [InlineData("+")]
    [InlineData("F25")]
    [InlineData("F0")]
    [InlineData("Shift-F2")]
    public void Unusable_chords_are_refused(string text) => Assert.False(KeyChord.TryParse(text, out _));

    [Fact]
    public void Every_name_has_its_own_code()
    {
        var codes = new HashSet<int>();
        foreach (var name in "QWERTYUIOPASDFGHJKLZXCVBNM1234567890".Select(c => c.ToString())
            .Concat(Enumerable.Range(1, 24).Select(f => $"F{f}"))
            .Concat(["Escape", "Minus", "Equal", "Backspace", "Tab", "LeftBracket", "RightBracket", "Enter", "Semicolon", "Apostrophe", "Grave", "Backslash", "Comma", "Period", "Slash", "Space", "ScrollLock", "PrintScreen", "Home", "Up", "PageUp", "Left", "Right", "End", "Down", "PageDown", "Insert", "Delete", "Pause"]))
        {
            Assert.True(KeyChord.TryParse(name, out var chord), name);
            Assert.True(codes.Add(chord.KeyCode), $"{name} shares code {chord.KeyCode}");
        }

        Assert.Equal(26 + 10 + 24 + 29, codes.Count);
    }

    [Fact]
    public void A_code_with_no_name_prints_and_parses_by_number()
    {
        var chord = new KeyChord(KeyModifiers.Shift, 300);
        Assert.Equal("Shift+Key300", chord.ToString());
        Assert.True(KeyChord.TryParse("shift+key300", out var parsed));
        Assert.Equal(chord, parsed);

        // A number that has a name is the same key, printed by its name.
        Assert.True(KeyChord.TryParse("Key60", out var f2));
        Assert.Equal("F2", f2.ToString());
        Assert.False(KeyChord.TryParse("Key0", out _));
        Assert.False(KeyChord.TryParse("Key768", out _));
        Assert.False(KeyChord.TryParse("Key-1", out _));
        Assert.False(KeyChord.TryParse("Key", out _));
        Assert.False(KeyChord.TryParse("Key 30", out _));
    }
}
