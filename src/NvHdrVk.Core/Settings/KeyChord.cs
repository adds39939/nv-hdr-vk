using System.Text;

namespace NvHdrVk.Core.Settings;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Super = 8,
}

/// <summary>
/// A hotkey: modifiers plus one key, the key as a Linux evdev code (<c>linux/input-event-codes.h</c>), which is what a
/// Wayland keyboard reports and, plus 8, what X11 does. Written <c>Shift+F2</c>. The empty string is "not bound".
/// </summary>
public readonly record struct KeyChord(KeyModifiers Modifiers, int KeyCode)
{
    /// <summary>KEY_MAX in linux/input-event-codes.h.</summary>
    public const int MaxKeyCode = 0x2ff;

    private static readonly (string Name, int Code)[] Keys = BuildKeys();

    /// <summary>No key: the hotkey is switched off.</summary>
    public static KeyChord Unbound => default;

    public bool IsBound => KeyCode != 0;

    /// <summary>
    /// Parses <c>Ctrl+Shift+F2</c>, <c>Home</c> or the empty string (unbound). Names are case-insensitive. A chord
    /// needs exactly one key that is not a modifier. A key without a name of its own is written <c>Key</c> and its
    /// evdev code: <c>Key300</c>.
    /// </summary>
    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var modifiers = KeyModifiers.None;
        var code = 0;
        foreach (var part in text.Split('+'))
        {
            var name = part.Trim();
            if (TryModifier(name, out var modifier))
            {
                modifiers |= modifier;
            }
            else if (code == 0 && TryKey(name, out code))
            {
            }
            else
            {
                return false;
            }
        }

        if (code == 0)
        {
            return false;
        }

        chord = new KeyChord(modifiers, code);
        return true;
    }

    /// <summary>The canonical spelling: modifiers in the order Ctrl, Alt, Shift, Super, then the key.</summary>
    public override string ToString()
    {
        if (!IsBound)
        {
            return "";
        }

        var text = new StringBuilder();
        Append(text, KeyModifiers.Control, "Ctrl");
        Append(text, KeyModifiers.Alt, "Alt");
        Append(text, KeyModifiers.Shift, "Shift");
        Append(text, KeyModifiers.Super, "Super");
        return text.Append(KeyName(KeyCode)).ToString();
    }

    private void Append(StringBuilder text, KeyModifiers modifier, string name)
    {
        if ((Modifiers & modifier) != 0)
        {
            text.Append(name).Append('+');
        }
    }

    private static string KeyName(int code)
    {
        foreach (var (name, keyCode) in Keys)
        {
            if (keyCode == code)
            {
                return name;
            }
        }

        return FormattableString.Invariant($"Key{code}");
    }

    private static bool TryModifier(string name, out KeyModifiers modifier)
    {
        modifier = name.ToUpperInvariant() switch
        {
            "SHIFT" => KeyModifiers.Shift,
            "CTRL" or "CONTROL" => KeyModifiers.Control,
            "ALT" => KeyModifiers.Alt,
            "SUPER" or "META" or "WIN" => KeyModifiers.Super,
            _ => KeyModifiers.None,
        };
        return modifier != KeyModifiers.None;
    }

    private static bool TryKey(string name, out int code)
    {
        foreach (var (keyName, keyCode) in Keys)
        {
            if (string.Equals(keyName, name, StringComparison.OrdinalIgnoreCase))
            {
                code = keyCode;
                return true;
            }
        }

        // A key with no name here, as ToString writes it: Key300.
        const string Prefix = "Key";
        if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(Prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out code)
            && code is > 0 and <= MaxKeyCode)
        {
            return true;
        }

        code = 0;
        return false;
    }

    private static (string Name, int Code)[] BuildKeys()
    {
        var keys = new List<(string, int)>
        {
            ("Escape", 1), ("Minus", 12), ("Equal", 13), ("Backspace", 14), ("Tab", 15), ("LeftBracket", 26), ("RightBracket", 27),
            ("Enter", 28), ("Semicolon", 39), ("Apostrophe", 40), ("Grave", 41), ("Backslash", 43), ("Comma", 51), ("Period", 52),
            ("Slash", 53), ("Space", 57), ("ScrollLock", 70), ("PrintScreen", 99), ("Home", 102), ("Up", 103), ("PageUp", 104),
            ("Left", 105), ("Right", 106), ("End", 107), ("Down", 108), ("PageDown", 109), ("Insert", 110), ("Delete", 111),
            ("Pause", 119),
        };

        // Digits: KEY_1 is 2 ... KEY_9 is 10, KEY_0 is 11.
        for (var digit = 1; digit <= 9; digit++)
        {
            keys.Add((FormattableString.Invariant($"{digit}"), digit + 1));
        }

        keys.Add(("0", 11));

        // Letters follow the keyboard's rows, not the alphabet.
        AddRow(keys, "QWERTYUIOP", 16);
        AddRow(keys, "ASDFGHJKL", 30);
        AddRow(keys, "ZXCVBNM", 44);

        // KEY_F1..KEY_F10 are 59..68, KEY_F11 and KEY_F12 are 87 and 88, KEY_F13..KEY_F24 are 183..194.
        for (var f = 1; f <= 24; f++)
        {
            keys.Add((FormattableString.Invariant($"F{f}"), f <= 10 ? 58 + f : f <= 12 ? 76 + f : 170 + f));
        }

        return [.. keys];
    }

    private static void AddRow(List<(string, int)> keys, string row, int firstCode)
    {
        for (var i = 0; i < row.Length; i++)
        {
            keys.Add((row[i].ToString(), firstCode + i));
        }
    }
}
