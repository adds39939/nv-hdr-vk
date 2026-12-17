using System.Globalization;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Settings;

/// <summary>
/// One conversion setting as text: its name in the file (<c>peakNits</c>), its environment variable
/// (<c>NV_HDR_VK_PEAK_NITS</c>), what values it takes, and how to set it from a string. The command line, the environment
/// and the control channel all go through this one table, so they accept the same values.
/// </summary>
public sealed class HdrKey
{
    private readonly Func<HdrOverrides, string, bool> _set;
    private readonly Action<HdrOverrides> _clear;
    private readonly Func<HdrOverrides, string?> _get;

    internal HdrKey(string name, string environmentName, string accepts, Func<HdrOverrides, string, bool> set, Action<HdrOverrides> clear, Func<HdrOverrides, string?> get)
    {
        Name = name;
        EnvironmentName = environmentName;
        Accepts = accepts;
        _set = set;
        _clear = clear;
        _get = get;
    }

    public string Name { get; }

    public string EnvironmentName { get; }

    /// <summary>The values taken, for a message: <c>400 to 2000</c>, <c>on or off</c>, <c>srgb, gamma22</c>.</summary>
    public string Accepts { get; }

    /// <summary>States the value. False, changing nothing, when <paramref name="value"/> is not one this setting takes (out of range included).</summary>
    public bool TrySet(HdrOverrides target, string value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);
        return _set(target, value.Trim());
    }

    public void Clear(HdrOverrides target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _clear(target);
    }

    /// <summary>The stated value as text, or null when it is not stated.</summary>
    public string? Get(HdrOverrides source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return _get(source);
    }
}

/// <summary>Every setting that can be named in text.</summary>
public static class SettingsKeys
{
    private const string OnOrOff = "on or off";

    /// <summary>The conversion settings, in the order the file writes them.</summary>
    public static IReadOnlyList<HdrKey> Hdr { get; } =
    [
        Bool("enabled", "NV_HDR_VK_ENABLED", static (o, v) => o.Enabled = v, static o => o.Enabled),
        Int("peakNits", "NV_HDR_VK_PEAK_NITS", HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits, static (o, v) => o.PeakNits = v, static o => o.PeakNits),
        Int("middleGrey", "NV_HDR_VK_MIDDLE_GREY", HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey, static (o, v) => o.MiddleGrey = v, static o => o.MiddleGrey),
        Int("contrast", "NV_HDR_VK_CONTRAST", HdrLimits.MinContrast, HdrLimits.MaxContrast, static (o, v) => o.Contrast = v, static o => o.Contrast),
        Int("saturation", "NV_HDR_VK_SATURATION", HdrLimits.MinSaturation, HdrLimits.MaxSaturation, static (o, v) => o.Saturation = v, static o => o.Saturation),
        Bool("debanding", "NV_HDR_VK_DEBANDING", static (o, v) => o.Debanding = v, static o => o.Debanding),
        Float("paperWhiteNits", "NV_HDR_VK_PAPER_WHITE_NITS", HdrLimits.MinPaperWhiteNits, HdrLimits.MaxPaperWhiteNits, static (o, v) => o.PaperWhiteNits = v, static o => o.PaperWhiteNits),
        Enum<SdrTransfer>("sdrTransfer", "NV_HDR_VK_SDR_TRANSFER", static (o, v) => o.SdrTransfer = v, static o => o.SdrTransfer),
        Enum<CompareMode>("compare", "NV_HDR_VK_COMPARE", static (o, v) => o.Compare = v, static o => o.Compare),
    ];

    /// <summary>The settings outside the <c>hdr</c> section, by dotted name. <c>Read</c> gives the value in force as <c>Set</c> takes it.</summary>
    private static readonly (string Name, string Accepts, Func<SettingsFile, string, bool> Set, Action<SettingsFile> Reset, Func<ResolvedSettings, string> Read)[] Other =
    [
        ("hotkeys.menu", "a key such as Shift+F6, or \"\" for none", static (f, v) => Chord(v, c => f.Hotkeys.Menu = c), static f => f.Hotkeys.Menu = null, static s => s.MenuKey.ToString()),
        ("hotkeys.toggle", "a key such as Shift+F7, or \"\" for none", static (f, v) => Chord(v, c => f.Hotkeys.Toggle = c), static f => f.Hotkeys.Toggle = null, static s => s.ToggleKey.ToString()),
        ("overlay.scale", Range(OverlaySettings.MinScale, OverlaySettings.MaxScale),
            static (f, v) => InRange(v, OverlaySettings.MinScale, OverlaySettings.MaxScale, out var x) && Do(() => f.Overlay.Scale = x),
            static f => f.Overlay.Scale = null,
            static s => Number(s.Overlay.Scale)),
        ("overlay.position", EnumNames.Choices<OverlayPosition>(),
            static (f, v) => EnumNames.TryParse<OverlayPosition>(v, out var x) && Do(() => f.Overlay.Position = x),
            static f => f.Overlay.Position = null,
            static s => EnumNames.Of(s.Overlay.Position)),
        ("overlay.brightnessNits", $"0 (the paper white) or {Range(OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits)}",
            static (f, v) => (SettingText.TryFloat(v, out var x) && (x == 0f || (x >= OverlaySettings.MinBrightnessNits && x <= OverlaySettings.MaxBrightnessNits))) && Do(() => f.Overlay.BrightnessNits = x),
            static f => f.Overlay.BrightnessNits = null,
            static s => Number(s.Overlay.BrightnessNits)),
        ("overlay.opacity", Range(OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity),
            static (f, v) => InRange(v, OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity, out var x) && Do(() => f.Overlay.Opacity = x),
            static f => f.Overlay.Opacity = null,
            static s => Number(s.Overlay.Opacity)),
        ("overlay.pointerScale", $"{Range(OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale)}: the display's scale, 1.5 where the desktop is at 150%",
            static (f, v) => InRange(v, OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale, out var x) && Do(() => f.Overlay.PointerScale = x),
            static f => f.Overlay.PointerScale = null,
            static s => Number(s.Overlay.PointerScale)),
        ("sdk.path", "a directory, as an absolute path", static (f, v) => Path.IsPathFullyQualified(v) && Do(() => f.Sdk.Path = v), static f => f.Sdk.Path = null, static s => s.SdkPath ?? ""),
    ];

    /// <summary>Every dotted name: <c>hdr.peakNits</c>, <c>hotkeys.menu</c> ...</summary>
    public static IReadOnlyList<string> Names { get; } = BuildNames();

    /// <summary>The environment variable that sets a dotted name for one launch, or null when it has none.</summary>
    public static string? EnvironmentName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return FindHdr(name)?.EnvironmentName;
    }

    /// <summary>What values a dotted name takes, or null when there is no such setting.</summary>
    public static string? Accepts(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (FindHdr(name) is { } key)
        {
            return key.Accepts;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return other.Accepts;
            }
        }

        return null;
    }

    /// <summary>
    /// Sets one value in <paramref name="file"/>, in the profile of <paramref name="game"/> when one is named (only the
    /// <c>hdr.</c> settings exist per game). Returns null on success, otherwise the sentence to show the user.
    /// </summary>
    public static string? TrySet(SettingsFile file, string? game, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (FindHdr(name) is { } key)
        {
            var target = game is null ? file.Hdr : file.Games.TryGetValue(game, out var existing) ? existing : new HdrOverrides();
            if (!key.TrySet(target, value))
            {
                return $"'{value}' is not a value for {name}: expected {key.Accepts}.";
            }

            if (game is not null)
            {
                file.Games[game] = target;
            }

            return null;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return game is not null ? PerGameOnly(name)
                    : other.Set(file, value.Trim()) ? null
                    : $"'{value}' is not a value for {name}: expected {other.Accepts}.";
            }
        }

        return NoSuchSetting(name);
    }

    /// <summary>Returns one value to its default (for a game: to whatever the global settings say). Null on success.</summary>
    public static string? TryUnset(SettingsFile file, string? game, string name)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(name);

        if (FindHdr(name) is { } key)
        {
            if (game is null)
            {
                key.Clear(file.Hdr);
            }
            else if (file.Games.TryGetValue(game, out var profile))
            {
                key.Clear(profile);
                if (profile.IsEmpty())
                {
                    file.Games.Remove(game);
                }
            }

            return null;
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                if (game is not null)
                {
                    return PerGameOnly(name);
                }

                other.Reset(file);
                return null;
            }
        }

        return NoSuchSetting(name);
    }

    /// <summary>
    /// The value in force of one dotted name, as text that <see cref="TrySet(SettingsFile, string?, string, string)"/>
    /// takes; null when there is no such setting. A hotkey that is switched off and an SDK path that is not stated are
    /// the empty string.
    /// </summary>
    public static string? Read(ResolvedSettings settings, string name)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(name);

        if (FindHdr(name) is { } key)
        {
            return key.Get(HdrOverrides.From(settings.Hdr));
        }

        foreach (var other in Other)
        {
            if (other.Name == name)
            {
                return other.Read(settings);
            }
        }

        return null;
    }

    /// <summary>
    /// States one value among the changes made to a running game, which are conversion settings only: the rest is read
    /// when a game starts. Returns null on success, otherwise the sentence to show the user.
    /// </summary>
    public static string? TrySetLive(HdrOverrides live, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (FindHdr(name) is { } key)
        {
            return key.TrySet(live, value) ? null : $"'{value}' is not a value for {name}: expected {key.Accepts}.";
        }

        return Accepts(name) is null ? NoSuchSetting(name) : NotLive(name);
    }

    /// <summary>Takes one value out of the changes made to a running game. Null on success, also when it was not among them.</summary>
    public static string? TryUnsetLive(HdrOverrides live, string name)
    {
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(name);

        if (FindHdr(name) is { } key)
        {
            key.Clear(live);
            return null;
        }

        return Accepts(name) is null ? NoSuchSetting(name) : NotLive(name);
    }

    private static HdrKey? FindHdr(string name)
    {
        const string Prefix = "hdr.";
        if (!name.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var key in Hdr)
        {
            if (name.AsSpan(Prefix.Length).SequenceEqual(key.Name))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>The sentence for a name that is no setting's.</summary>
    public static string NoSuchSetting(string name) => $"There is no setting '{name}'. Settings: {string.Join(", ", Names)}.";

    private static string PerGameOnly(string name) => $"{name} cannot be set for one game: only the hdr. settings can.";

    private static string NotLive(string name) => $"{name} cannot be changed while a game runs: only the hdr. settings can. 'nvhdr settings set' saves it for the next start.";

    private static string[] BuildNames()
    {
        var names = new List<string>();
        foreach (var key in Hdr)
        {
            names.Add("hdr." + key.Name);
        }

        foreach (var other in Other)
        {
            names.Add(other.Name);
        }

        return [.. names];
    }

    private static HdrKey Bool(string name, string env, Action<HdrOverrides, bool?> set, Func<HdrOverrides, bool?> get) => new(
        name, env, OnOrOff,
        (o, v) => SettingText.TryBool(v, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o) is { } x ? (x ? "on" : "off") : null);

    private static HdrKey Int(string name, string env, int min, int max, Action<HdrOverrides, int?> set, Func<HdrOverrides, int?> get) => new(
        name, env, string.Create(CultureInfo.InvariantCulture, $"{min} to {max}"),
        (o, v) => SettingText.TryInt(v, out var x) && x >= min && x <= max && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o)?.ToString(CultureInfo.InvariantCulture));

    private static HdrKey Float(string name, string env, float min, float max, Action<HdrOverrides, float?> set, Func<HdrOverrides, float?> get) => new(
        name, env, Range(min, max),
        (o, v) => InRange(v, min, max, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o)?.ToString(CultureInfo.InvariantCulture));

    private static HdrKey Enum<TEnum>(string name, string env, Action<HdrOverrides, TEnum?> set, Func<HdrOverrides, TEnum?> get)
        where TEnum : struct, Enum => new(
        name, env, EnumNames.Choices<TEnum>(),
        (o, v) => EnumNames.TryParse<TEnum>(v, out var x) && Do(() => set(o, x)),
        o => set(o, null),
        o => get(o) is { } x ? EnumNames.Of(x) : null);

    private static string Number(float value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Range(float min, float max) => string.Create(CultureInfo.InvariantCulture, $"{min} to {max}");

    private static bool InRange(string text, float min, float max, out float value) => SettingText.TryFloat(text, out value) && value >= min && value <= max;

    private static bool Chord(string text, Action<string> store)
    {
        if (!KeyChord.TryParse(text, out var chord))
        {
            return false;
        }

        store(chord.ToString());
        return true;
    }

    private static bool Do(Action action)
    {
        action();
        return true;
    }
}

/// <summary>Reading single values from text, the same way wherever text comes from. Culture-invariant.</summary>
internal static class SettingText
{
    /// <summary><c>1</c>, <c>true</c>, <c>on</c>, <c>yes</c> and <c>0</c>, <c>false</c>, <c>off</c>, <c>no</c>, in any letter case.</summary>
    public static bool TryBool(string? text, out bool value)
    {
        switch (text?.Trim().ToUpperInvariant())
        {
            case "1" or "TRUE" or "ON" or "YES":
                value = true;
                return true;
            case "0" or "FALSE" or "OFF" or "NO":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    public static bool TryInt(string? text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    /// <summary>A finite number.</summary>
    public static bool TryFloat(string? text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);
}
