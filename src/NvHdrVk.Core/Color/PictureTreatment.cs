using System.Globalization;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Color;

/// <summary>
/// What the desktop takes this program's HDR10 pictures to be. A picture that states no reference white (NVIDIA's
/// Vulkan driver states none) is taken to have BT.2408's, 203 nits, and its metadata says how bright it gets. KWin
/// (Plasma 6.8) makes an exception of a program whose file name ends in <c>wine-preloader</c>,
/// <c>wine64-preloader</c> or <c>gamescope</c>, which is every Proton game: it treats it as a Windows application,
/// takes its pictures' reference white and peak from the <c>Reference</c> and <c>MaxLuminance</c> of the
/// <c>[Windows_HDR]</c> group in <c>kwinrc</c> (203 and 1000 where they are not set) and ignores their metadata.
/// KDE's HDR calibration sets the two to the display's SDR brightness and peak when "Assume Windows HDR applications
/// are calibrated for this screen" is ticked, and a Windows application's nits are then the display's.
/// </summary>
/// <param name="WindowsApplication">KWin treats this program as a Windows application.</param>
/// <param name="ReferenceNits">The nits of the picture that the desktop shows at the display's reference luminance (its "SDR brightness").</param>
/// <param name="MaxNits">For a Windows application, the peak KWin takes its pictures to have, whatever they say; 0 otherwise.</param>
public readonly record struct PictureTreatment(bool WindowsApplication, float ReferenceNits, float MaxNits)
{
    /// <summary>What KWin takes a Windows application's peak to be where <c>kwinrc</c> does not say.</summary>
    public const float WindowsDefaultMaxNits = 1000f;

    /// <summary>The group of <c>kwinrc</c> that KWin reads for Windows applications.</summary>
    public const string KwinGroup = "Windows_HDR";

    /// <summary>A picture's reference white is BT.2408's and its metadata is heeded.</summary>
    public static PictureTreatment Standard { get; } = new(false, DisplayLuminance.PqReferenceNits, 0f);

    /// <summary>
    /// The middle grey that makes a TrueHDR picture as bright beside the desktop as the default makes it beside
    /// BT.2408's 203-nit white: 50 there, and in proportion to <see cref="ReferenceNits"/>, within TrueHDR's range.
    /// </summary>
    public int MiddleGreySetting =>
        (int)Math.Clamp(MathF.Round(HdrSettings.Default.MiddleGrey * Reference / DisplayLuminance.PqReferenceNits), HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey);

    /// <summary>The paper white that puts SDR white where the desktop shows its own: <see cref="ReferenceNits"/>, within the setting's range.</summary>
    public float PaperWhiteSetting => Math.Clamp(MathF.Round(Reference), HdrLimits.MinPaperWhiteNits, HdrLimits.MaxPaperWhiteNits);

    /// <summary>What the desktop's settings make the defaults of middle grey and paper white, for <see cref="SettingsResolver"/>.</summary>
    public DesktopMatch Defaults => new(null, MiddleGreySetting, PaperWhiteSetting);

    private float Reference => ReferenceNits > 0f && float.IsFinite(ReferenceNits) ? ReferenceNits : DisplayLuminance.PqReferenceNits;

    /// <summary>
    /// What the desktop says of a display, with what it takes this program's pictures to be: their reference white,
    /// and for a Windows application their peak, which decides whether KWin compresses them
    /// (<see cref="DisplayLuminance.Compressed"/>).
    /// </summary>
    public DisplayLuminance On(DisplayLuminance display) =>
        display with { PictureReferenceNits = Reference, PictureMaxNits = WindowsApplication ? MaxNits : 0f };

    /// <summary>
    /// KWin compresses every picture of this program into the display, whatever the layer writes: a Windows
    /// application's peak is <see cref="MaxNits"/>, which the layer cannot change, and shown as KWin scales it, it is
    /// beyond the display.
    /// </summary>
    public bool CompressesEverything(in DisplayLuminance display) => On(display).Compressed;

    /// <summary>A program KWin treats as a Windows application, by its file name (KWin's own test: the end of the path).</summary>
    public static bool IsWindowsApplicationProgram(string? executablePath) =>
        executablePath is { Length: > 0 } path
        && (path.EndsWith("wine-preloader", StringComparison.Ordinal)
            || path.EndsWith("wine64-preloader", StringComparison.Ordinal)
            || path.EndsWith("gamescope", StringComparison.Ordinal));

    /// <summary>
    /// The treatment of the program at <paramref name="executablePath"/> on the desktop <paramref name="environment"/>
    /// describes: <see cref="Standard"/> except for a Windows application on KDE Plasma, whose numbers come from
    /// <c>kwinrc</c>. <paramref name="readFile"/> gives a small file's text, or null where it cannot.
    /// </summary>
    public static PictureTreatment For(string? executablePath, Func<string, string?> environment, Func<string, string?> readFile)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(readFile);
        if (!IsWindowsApplicationProgram(executablePath) || !OnKde(environment))
        {
            return Standard;
        }

        var (reference, max) = ReadKwinWindowsHdr(environment, readFile);
        return new PictureTreatment(true, reference ?? DisplayLuminance.PqReferenceNits, max ?? WindowsDefaultMaxNits);
    }

    /// <summary><c>XDG_CURRENT_DESKTOP</c> names KDE: the compositor is KWin.</summary>
    public static bool OnKde(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        foreach (var name in (environment("XDG_CURRENT_DESKTOP") ?? "").Split(':'))
        {
            if (name.Equals("KDE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>Reference</c> and <c>MaxLuminance</c> of <c>kwinrc</c>'s <c>[Windows_HDR]</c>, each null where it is not
    /// set, as KDE's configuration reads them: the user's file over the system's (<c>$XDG_CONFIG_DIRS</c>,
    /// <c>/etc/xdg</c> by default, the first the strongest), except where a weaker file locks an entry with
    /// <c>[$i]</c>. Inside Steam's container the host's system files are under <c>/run/host</c>. A value that is not a
    /// positive number is not set.
    /// </summary>
    public static (float? Reference, float? MaxLuminance) ReadKwinWindowsHdr(Func<string, string?> environment, Func<string, string?> readFile)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(readFile);

        // Weakest first: the system's directories from the last named, then the user's. KDE's paths are POSIX ones:
        // a file's name is joined to its directory with a slash whatever this is built for.
        var texts = new List<string>();
        var dirs = environment("XDG_CONFIG_DIRS") is { Length: > 0 } list ? list : "/etc/xdg";
        foreach (var dir in dirs.Split(':').Reverse())
        {
            if (Path.IsPathRooted(dir) && (readFile(Kwinrc(dir)) ?? readFile("/run/host" + Kwinrc(dir))) is { } text)
            {
                texts.Add(text);
            }
        }

        var configHome = environment("XDG_CONFIG_HOME");
        var user = configHome is { Length: > 0 } && Path.IsPathRooted(configHome) ? Kwinrc(configHome)
            : environment("HOME") is { Length: > 0 } home ? Kwinrc(home.TrimEnd('/') + "/.config")
            : null;
        if (user is not null && readFile(user) is { } own)
        {
            texts.Add(own);
        }

        var reference = default(KwinEntry);
        var max = default(KwinEntry);
        foreach (var text in texts)
        {
            var (r, m) = ParseWindowsHdr(text);
            // A value a weaker file set stays unless a stronger one sets another; once an entry is locked, nothing
            // stronger counts.
            reference = reference.Locked ? reference : new KwinEntry(r.Value ?? reference.Value, r.Locked);
            max = max.Locked ? max : new KwinEntry(m.Value ?? max.Value, m.Locked);
        }

        return (reference.Value, max.Value);

        static string Kwinrc(string dir) => dir.TrimEnd('/') + "/kwinrc";
    }

    /// <summary>
    /// The two entries of <c>[Windows_HDR]</c> in one file's text, as KDE's configuration format writes it: each with
    /// its value, null where it is not set, and whether the file locks it against stronger files (<c>[$i]</c> on the
    /// entry, on the group, or alone before the first group, for the whole file).
    /// </summary>
    internal static (KwinEntry Reference, KwinEntry MaxLuminance) ParseWindowsHdr(string text)
    {
        var reference = default(KwinEntry);
        var max = default(KwinEntry);
        var inGroup = false;
        var seenGroup = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                if (line == "[$i]" && !seenGroup)
                {
                    // The whole file is locked.
                    reference = reference with { Locked = true };
                    max = max with { Locked = true };
                    continue;
                }

                // "[Windows_HDR]", locked as "[Windows_HDR][$i]"; "[Windows_HDR][Sub]" is another group.
                seenGroup = true;
                var locked = line.EndsWith("[$i]", StringComparison.Ordinal);
                inGroup = (locked ? line[..^4] : line) == "[" + KwinGroup + "]";
                if (inGroup && locked)
                {
                    reference = reference with { Locked = true };
                    max = max with { Locked = true };
                }

                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (!inGroup || equals <= 0)
            {
                continue;
            }

            // An entry's name may be followed by options, "[$i]" (locked) or "[$d]" (deleted) among them, or by a
            // language, whose value is a translation and not what KWin reads.
            var key = line[..equals].Trim();
            var bracket = key.IndexOf('[', StringComparison.Ordinal);
            bool entryLocked = false, deleted = false, translated = false;
            if (bracket >= 0)
            {
                foreach (var part in key[bracket..].Split('[', StringSplitOptions.RemoveEmptyEntries))
                {
                    var option = part.TrimEnd().TrimEnd(']');
                    entryLocked |= option.StartsWith('$') && option.Contains('i', StringComparison.Ordinal);
                    deleted |= option.StartsWith('$') && option.Contains('d', StringComparison.Ordinal);
                    translated |= !option.StartsWith('$');
                }

                key = key[..bracket].TrimEnd();
            }

            if (translated)
            {
                continue;
            }

            var entry = new KwinEntry(null, entryLocked);
            var value = line[(equals + 1)..].Trim();
            if (!deleted && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0f && float.IsFinite(number))
            {
                entry = entry with { Value = number };
            }

            if (key == "Reference")
            {
                reference = new KwinEntry(entry.Value, entry.Locked || reference.Locked);
            }
            else if (key == "MaxLuminance")
            {
                max = new KwinEntry(entry.Value, entry.Locked || max.Locked);
            }
        }

        return (reference, max);
    }
}

/// <summary>One entry of a KDE configuration file: its value, null where it is not set, and whether the file locks it.</summary>
internal readonly record struct KwinEntry(float? Value, bool Locked);
