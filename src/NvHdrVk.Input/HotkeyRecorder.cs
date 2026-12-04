using NvHdrVk.Core.Settings;

namespace NvHdrVk.Input;

/// <summary>The key a person presses to make it a hotkey, with the modifiers held as it goes down.</summary>
public static class HotkeyRecorder
{
    /// <summary>
    /// The first key that went down since the poll before and is not a modifier, as a chord with the modifiers held at
    /// its moment; <see cref="KeyChord.Unbound"/> when there is none. A modifier alone is not a key: Shift, then F9,
    /// is Shift+F9. Allocates nothing.
    /// </summary>
    public static KeyChord Heard(in KeyboardState state)
    {
        var count = Math.Min(state.PressCount, KeyboardState.PressCapacity);
        for (var i = 0; i < count; i++)
        {
            var press = state.GetPress(i);
            if (!EvdevKey.IsModifier(press.KeyCode) && press.KeyCode is > 0 and <= KeyChord.MaxKeyCode)
            {
                return new KeyChord(press.Modifiers, press.KeyCode);
            }
        }

        return KeyChord.Unbound;
    }
}
