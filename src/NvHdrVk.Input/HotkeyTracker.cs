using NvHdrVk.Core.Settings;

namespace NvHdrVk.Input;

/// <summary>What the layer's hotkeys do. More than one can fire at once: they may be bound to the same chord.</summary>
[Flags]
public enum HotkeyActions
{
    None = 0,

    /// <summary>Open or close the menu.</summary>
    Menu = 1,

    /// <summary>Switch the conversion on or off.</summary>
    Toggle = 2,
}

/// <summary>
/// The hotkeys of the settings, and which of them the keyboard has just fired.
/// <para>
/// A hotkey fires when its key goes down while exactly its modifiers are held: one more modifier and it is another
/// chord, which is not this hotkey. It fires once for a press. Holding the key does not fire it again, a key that was
/// down before the game had the focus does not fire it, and an unbound hotkey never fires. Those rules are
/// <see cref="KeyboardState"/>'s, which records each press once with the modifiers of its moment; this compares the
/// presses with the chords.
/// </para>
/// <para>
/// It keeps nothing between calls, so <see cref="Update"/> is called exactly once after each poll of the keyboard:
/// a poll that is not looked at loses its presses, and one looked at twice fires twice. Two presses of one hotkey
/// within a single poll fire it once. A structure: making another when the settings change costs nothing.
/// </para>
/// </summary>
public readonly struct HotkeyTracker : IEquatable<HotkeyTracker>
{
    private readonly KeyChord _menu;
    private readonly KeyChord _toggle;

    /// <summary>The two chords, as <c>ResolvedSettings</c> has them. <see cref="KeyChord.Unbound"/> switches one off.</summary>
    public HotkeyTracker(KeyChord menu, KeyChord toggle)
    {
        _menu = menu;
        _toggle = toggle;
    }

    /// <summary>Which hotkeys the presses since the poll before have fired. Allocates nothing.</summary>
    public HotkeyActions Update(in KeyboardState state)
    {
        var fired = HotkeyActions.None;
        var count = Math.Min(state.PressCount, KeyboardState.PressCapacity);
        for (var i = 0; i < count; i++)
        {
            var press = state.GetPress(i);
            if (Matches(_menu, press))
            {
                fired |= HotkeyActions.Menu;
            }

            if (Matches(_toggle, press))
            {
                fired |= HotkeyActions.Toggle;
            }
        }

        return fired;
    }

    public bool Equals(HotkeyTracker other) => _menu == other._menu && _toggle == other._toggle;

    public override bool Equals(object? obj) => obj is HotkeyTracker other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_menu, _toggle);

    public static bool operator ==(HotkeyTracker left, HotkeyTracker right) => left.Equals(right);

    public static bool operator !=(HotkeyTracker left, HotkeyTracker right) => !left.Equals(right);

    private static bool Matches(KeyChord chord, KeyPress press) =>
        chord.IsBound && chord.KeyCode == press.KeyCode && chord.Modifiers == press.Modifiers;
}
