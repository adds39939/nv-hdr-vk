using NvHdrVk.Core.Settings;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>The evdev codes the tests press (<c>linux/input-event-codes.h</c>).</summary>
internal static class Keys
{
    public const int A = 30;
    public const int F1 = 59;
    public const int F2 = 60;
    public const int F3 = 61;
    public const int F12 = 88;
    public const int Down = 108;
    public const int LeftControl = 29;
    public const int LeftShift = 42;
    public const int RightShift = 54;
    public const int LeftAlt = 56;
    public const int RightControl = 97;
    public const int RightAlt = 100;
    public const int LeftMeta = 125;
    public const int RightMeta = 126;

    /// <summary>The eight modifier keys with the modifier each one is.</summary>
    public static readonly (int Code, KeyModifiers Modifier)[] ModifierKeys =
    [
        (LeftShift, KeyModifiers.Shift), (RightShift, KeyModifiers.Shift),
        (LeftControl, KeyModifiers.Control), (RightControl, KeyModifiers.Control),
        (LeftAlt, KeyModifiers.Alt), (RightAlt, KeyModifiers.Alt),
        (LeftMeta, KeyModifiers.Super), (RightMeta, KeyModifiers.Super),
    ];

    public static KeyChord Chord(string text)
    {
        Assert.True(KeyChord.TryParse(text, out var chord), $"'{text}' is not a chord");
        return chord;
    }
}
