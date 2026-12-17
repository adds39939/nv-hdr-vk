using System.Text.Json.Serialization;
using NvVkCommon.Core.Settings;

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

/// <summary>Where the NVIDIA VFX SDK is, when it is not in one of the places looked in by default.</summary>
public sealed class SdkSettings
{
    public string? Path { get; set; }
}
