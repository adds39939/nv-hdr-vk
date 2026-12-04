using System.Text.Json.Serialization;

namespace NvHdrVk.Core.Settings;

/// <summary>
/// The saved settings, <c>~/.config/nv-hdr-vk/settings.json</c>. Everything is optional: a missing file, section or
/// value means the default, and the file holds only what the user has stated (a value left out, or null, follows the
/// default even when a later version changes it). Read with <see cref="SettingsSerializer"/>; turned into what a game
/// uses by <see cref="SettingsResolver"/>.
/// </summary>
public sealed class SettingsFile
{
    /// <summary>Conversion settings for every game.</summary>
    public HdrOverrides Hdr { get; set; } = new();

    /// <summary>
    /// Conversion settings for one game, laid over <see cref="Hdr"/>. The key is the game's executable name
    /// (<c>Game.exe</c>, <c>vkcube</c>) or <c>steam:</c> and its Steam app id.
    /// </summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, HdrOverrides> Games { get; } = new(StringComparer.Ordinal);

    public HotkeySettings Hotkeys { get; set; } = new();

    public OverlaySettings Overlay { get; set; } = new();

    public SdkSettings Sdk { get; set; } = new();
}

/// <summary>
/// Hotkeys as <see cref="KeyChord"/> text. An empty string switches one off; null is the default.
/// <para>
/// The defaults are keys that KWin, Steam, gamescope and MangoHud leave alone. Shift with F1 to F4 is MangoHud's (its
/// Shift+F3 uploads a log), and Shift with F9 to F12 on the right is its too; Ctrl, Alt and Meta with F1 to F4 are
/// KWin's.
/// </para>
/// </summary>
public sealed class HotkeySettings
{
    public const string DefaultMenu = "Shift+F6";
    public const string DefaultToggle = "Shift+F7";

    /// <summary>Opens and closes the menu.</summary>
    public string? Menu { get; set; }

    /// <summary>Switches conversion on and off.</summary>
    public string? Toggle { get; set; }
}

/// <summary>The two keys of <see cref="HotkeySettings"/>.</summary>
public enum Hotkey
{
    /// <summary>Opens and closes the menu: <see cref="HotkeySettings.Menu"/>.</summary>
    Menu = 0,

    /// <summary>Switches conversion on and off: <see cref="HotkeySettings.Toggle"/>.</summary>
    Toggle,
}

/// <summary>How the menu is drawn. Null is the default.</summary>
public sealed class OverlaySettings
{
    public const float MinScale = 0.5f;
    public const float MaxScale = 3f;
    public const float MinBrightnessNits = 80f;
    public const float MaxBrightnessNits = 500f;
    public const float MinOpacity = 0.2f;
    public const float MaxOpacity = 1f;
    public const float DefaultScale = 1f;
    public const OverlayPosition DefaultPosition = OverlayPosition.TopLeft;
    public const float DefaultBrightnessNits = 0f;
    public const float DefaultOpacity = 0.9f;
    public const float MinPointerScale = 0.25f;
    public const float MaxPointerScale = 4f;
    public const float DefaultPointerScale = 1f;

    public float? Scale { get; set; }

    public OverlayPosition? Position { get; set; }

    /// <summary>The luminance of the menu's white on an HDR picture. 0 means "the paper white".</summary>
    public float? BrightnessNits { get; set; }

    public float? Opacity { get; set; }

    /// <summary>
    /// How many pixels of a game's picture one unit of the desktop is, at most: the display's scale (1.5 where the
    /// desktop is at 150%). A Wayland pointer is reported in those units, and nothing tells the layer how large a
    /// game's window is in them; where the pointer has been tells it more (see the menu's pointer).
    /// </summary>
    public float? PointerScale { get; set; }
}

/// <summary>Where the NVIDIA VFX SDK is, when it is not in one of the places looked in by default.</summary>
public sealed class SdkSettings
{
    public string? Path { get; set; }
}
