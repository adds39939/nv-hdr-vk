using System.Runtime.CompilerServices;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Input;

/// <summary>One key going down: which key, and the modifiers that were held at that moment.</summary>
/// <param name="KeyCode">The key, as a Linux evdev code.</param>
/// <param name="Modifiers">The modifiers held by other keys when it went down.</param>
public readonly record struct KeyPress(int KeyCode, KeyModifiers Modifiers);

/// <summary>
/// What is known of the game's keyboard after a poll: which keys are down, and which went down since the poll before.
/// <para>
/// Keys are Linux evdev codes (<c>linux/input-event-codes.h</c>), which is what a Wayland keyboard reports and what an
/// X11 keycode is once 8 is taken off. Nothing here knows a keymap: the modifiers are the modifier keys themselves
/// (either Shift, either Ctrl, either Alt, either Meta), wherever a layout has put its letters. Right Alt counts as
/// Alt also on layouts where it is AltGr.
/// </para>
/// <para>
/// The rules of a hotkey live here, in the order events are applied, so that both window systems follow the same
/// ones. A key counts only while the game has the keyboard focus. A key that goes down is recorded once, as a
/// <see cref="KeyPress"/>, with the modifiers of that moment; it is not recorded again until it has come up. Keys that
/// are already down when the focus arrives are held (they count as modifiers) but are not presses. Losing the focus
/// lets go of everything.
/// </para>
/// <para>
/// The presses are those since <see cref="BeginPoll"/>, which a listener calls first thing in every poll: whoever
/// wants them looks once after each poll (<see cref="HotkeyTracker.Update"/>). A plain structure of fixed size with
/// no references in it: listeners keep one in unmanaged memory, and copying it allocates nothing.
/// </para>
/// </summary>
public struct KeyboardState : IEquatable<KeyboardState>
{
    /// <summary>The key codes there are: 0 to <see cref="KeyChord.MaxKeyCode"/>.</summary>
    public const int KeyCount = KeyChord.MaxKeyCode + 1;

    /// <summary>
    /// How many presses of one poll are kept with their modifiers. More than a person can produce between two
    /// presents, and between two presents a second apart; the ones beyond it are counted and otherwise forgotten.
    /// </summary>
    public const int PressCapacity = 32;

    private KeyBits _down;
    private PressList _presses;
    private int _pressCount;
    private bool _hasFocus;

    /// <summary>The game has the keyboard focus. Without it no key is down and none is recorded.</summary>
    public readonly bool HasFocus => _hasFocus;

    /// <summary>
    /// How many keys went down since the poll before. Can be more than <see cref="PressCapacity"/>: the first
    /// <see cref="PressCapacity"/> are to be had from <see cref="GetPress"/>.
    /// </summary>
    public readonly int PressCount => _pressCount;

    /// <summary>The modifiers that are held now, from the modifier keys that are down.</summary>
    public readonly KeyModifiers Modifiers
    {
        get
        {
            var modifiers = KeyModifiers.None;
            if (_down.Get(EvdevKey.LeftShift) || _down.Get(EvdevKey.RightShift))
            {
                modifiers |= KeyModifiers.Shift;
            }

            if (_down.Get(EvdevKey.LeftControl) || _down.Get(EvdevKey.RightControl))
            {
                modifiers |= KeyModifiers.Control;
            }

            if (_down.Get(EvdevKey.LeftAlt) || _down.Get(EvdevKey.RightAlt))
            {
                modifiers |= KeyModifiers.Alt;
            }

            if (_down.Get(EvdevKey.LeftMeta) || _down.Get(EvdevKey.RightMeta))
            {
                modifiers |= KeyModifiers.Super;
            }

            return modifiers;
        }
    }

    /// <summary>Whether a key is down. A code that is no key is never down.</summary>
    public readonly bool IsDown(int keyCode) => IsKey(keyCode) && _down.Get(keyCode);

    /// <summary>How many keys are down.</summary>
    public readonly int DownCount => _down.Count();

    /// <summary>
    /// One of the presses since the poll before, oldest first.
    /// </summary>
    /// <param name="index">From 0 to the smaller of <see cref="PressCount"/> and <see cref="PressCapacity"/>, less one.</param>
    public readonly KeyPress GetPress(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Math.Min(_pressCount, PressCapacity));
        var packed = _presses[index];
        return new KeyPress((int)(packed & 0xFFFF), (KeyModifiers)(packed >> 16));
    }

    /// <summary>Forgets the presses recorded so far. What is down stays down.</summary>
    public void BeginPoll() => _pressCount = 0;

    /// <summary>The focus has arrived. Nothing is down yet: what the user is holding is told with <see cref="Hold"/>.</summary>
    public void GainFocus()
    {
        if (!_hasFocus)
        {
            _down = default;
            _hasFocus = true;
        }
    }

    /// <summary>The focus has gone, and with it every key: the releases will be told to somebody else.</summary>
    public void LoseFocus()
    {
        _down = default;
        _hasFocus = false;
    }

    /// <summary>
    /// A key that was already down when the focus arrived. It is down, and a modifier if it is one, but it is not a
    /// press: the user pressed it for another window.
    /// </summary>
    public void Hold(int keyCode)
    {
        if (_hasFocus && IsKey(keyCode))
        {
            _down.Set(keyCode, true);
        }
    }

    /// <summary>A key went down.</summary>
    /// <returns>True when that is a press: the game has the focus and the key was up.</returns>
    public bool Press(int keyCode)
    {
        if (!_hasFocus || !IsKey(keyCode) || _down.Get(keyCode))
        {
            return false;
        }

        // The modifiers of the moment before: a modifier key is not a modifier of its own press, so a chord of a
        // bare Shift key (written Key42) is "no modifiers, key 42".
        var modifiers = Modifiers;
        _down.Set(keyCode, true);
        if (_pressCount < PressCapacity)
        {
            _presses[_pressCount] = (uint)keyCode | ((uint)modifiers << 16);
        }

        if (_pressCount < int.MaxValue)
        {
            _pressCount++;
        }

        return true;
    }

    /// <summary>A key came up.</summary>
    public void Release(int keyCode)
    {
        if (IsKey(keyCode))
        {
            _down.Set(keyCode, false);
        }
    }

    public readonly bool Equals(KeyboardState other)
    {
        if (_hasFocus != other._hasFocus || _pressCount != other._pressCount || !_down.SameAs(other._down))
        {
            return false;
        }

        for (var i = 0; i < Math.Min(_pressCount, PressCapacity); i++)
        {
            if (_presses[i] != other._presses[i])
            {
                return false;
            }
        }

        return true;
    }

    public override readonly bool Equals(object? obj) => obj is KeyboardState other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(_hasFocus, _pressCount, _down.Count());

    public static bool operator ==(KeyboardState left, KeyboardState right) => left.Equals(right);

    public static bool operator !=(KeyboardState left, KeyboardState right) => !left.Equals(right);

    /// <summary>Code 0 is KEY_RESERVED, and what an unbound chord has: never a key.</summary>
    private static bool IsKey(int keyCode) => keyCode is > 0 and < KeyCount;

    [InlineArray(PressCapacity)]
    private struct PressList
    {
        private uint _first;
    }
}

/// <summary>One bit for every key code: a keyboard's keys, down or up. Fixed size, no references.</summary>
[InlineArray(Words)]
internal struct KeyBits
{
    public const int Words = KeyboardState.KeyCount / 64;

    private ulong _first;

    /// <summary>Whether the key's bit is set. The caller has checked that <paramref name="keyCode"/> is in range.</summary>
    public readonly bool Get(int keyCode) => (this[keyCode >> 6] & (1UL << (keyCode & 63))) != 0;

    public void Set(int keyCode, bool down)
    {
        if (down)
        {
            this[keyCode >> 6] |= 1UL << (keyCode & 63);
        }
        else
        {
            this[keyCode >> 6] &= ~(1UL << (keyCode & 63));
        }
    }

    public readonly int Count()
    {
        var count = 0;
        for (var i = 0; i < Words; i++)
        {
            count += System.Numerics.BitOperations.PopCount(this[i]);
        }

        return count;
    }

    public readonly bool SameAs(in KeyBits other)
    {
        for (var i = 0; i < Words; i++)
        {
            if (this[i] != other[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>The evdev codes of the modifier keys (<c>linux/input-event-codes.h</c>).</summary>
internal static class EvdevKey
{
    public const int LeftControl = 29;
    public const int LeftShift = 42;
    public const int RightShift = 54;
    public const int LeftAlt = 56;
    public const int RightControl = 97;
    public const int RightAlt = 100;
    public const int LeftMeta = 125;
    public const int RightMeta = 126;

    /// <summary>Whether a code is one of the eight modifier keys.</summary>
    public static bool IsModifier(int keyCode) =>
        keyCode is LeftControl or LeftShift or RightShift or LeftAlt or RightControl or RightAlt or LeftMeta or RightMeta;
}
