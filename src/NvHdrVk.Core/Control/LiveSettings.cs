using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Control;

/// <summary>
/// The settings of a running game and the changes made to them while it runs: the settings half of
/// <see cref="IControlTarget"/>, for the control channel, the hotkeys and the menu alike.
/// <para>
/// It holds what the game started with (the settings file, who the game is, the environment) and the live changes,
/// which rank above all of those. Every change resolves the lot again and publishes the result; the threads that
/// present read the publisher and never come here.
/// </para>
/// <para>
/// Changes are expected from one thread at a time. Should two arrive at once, the second is refused (<c>busy</c>)
/// rather than made to wait: a present must not wait for another thread's file write, and in the child of a fork
/// there may be no thread left to wait for.
/// </para>
/// </summary>
public sealed class LiveSettings : IMenuSettings
{
    private readonly SnapshotPublisher<ResolvedSettings> _publisher;
    private readonly EnvironmentOverrides _environment;
    private readonly string? _settingsPath;
    private SettingsFile _file;

    /// <summary>Replaced whole at every change, never written to: another thread may be reading it.</summary>
    private HdrOverrides _live = new();

    /// <summary>The menu's own settings as changed while the game runs, laid over the file's: null when they are the file's.</summary>
    private LiveOverlay? _overlay;
    private int _changing;

    /// <summary>The peak that matches the display, as the desktop said; 0 while it has not.</summary>
    private int _displayPeakNits;

    /// <summary>The middle grey and paper white that match the desktop's SDR white, which do not change while the game runs.</summary>
    private readonly DesktopMatch _desktop;

    /// <param name="file">The settings file as the game read it when it started (the defaults when it could not be used).</param>
    /// <param name="settingsPath">Where <see cref="Save"/> writes; null when there is nowhere.</param>
    /// <param name="game">Who the game is: which profiles apply, and which one <see cref="Save"/> writes for it.</param>
    /// <param name="environment">The <c>NV_HDR_VK_*</c> variables the game was started with.</param>
    /// <param name="publisher">
    /// Where each change is published. It is expected to hold already what these sources resolve to; nothing is
    /// published here until something changes.
    /// </param>
    /// <param name="desktop">
    /// The middle grey and paper white that match the desktop the game is on (<see cref="Color.PictureTreatment.Defaults"/>),
    /// where nothing states them; its peak is ignored, <see cref="MatchDisplay"/> says that. Nothing of it is used where
    /// the environment says not to follow the display.
    /// </param>
    public LiveSettings(SettingsFile file, string? settingsPath, GameIdentity game, EnvironmentOverrides environment, SnapshotPublisher<ResolvedSettings> publisher, DesktopMatch desktop = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(publisher);
        _file = file;
        _settingsPath = settingsPath;
        Game = game;
        _environment = environment;
        _publisher = publisher;
        _desktop = environment.MatchDisplay ? desktop with { PeakNits = null } : default;
    }

    public GameIdentity Game { get; }

    /// <summary>
    /// The peak that matches the display the game is on, where the desktop has said what the display shows: it
    /// stands in for the built-in default of <c>hdr.peakNits</c> until a file, a profile, the environment or a
    /// live change states a peak. Null while nothing is known.
    /// </summary>
    public int? DisplayPeakNits => Volatile.Read(ref _displayPeakNits) is var nits and not 0 ? nits : null;

    /// <summary>
    /// The desktop has said what the display shows, or says something else now, or (null) no longer says: the
    /// settings in force follow, where nothing states a peak.
    /// </summary>
    /// <remarks>Where the environment says not to follow the display (<see cref="FollowsDisplay"/>), nothing follows.</remarks>
    public ControlResult MatchDisplay(int? peakNits) => Change(static (self, peakNits) =>
    {
        Volatile.Write(ref self._displayPeakNits, self.FollowsDisplay && peakNits is { } nits ? Math.Clamp(nits, HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits) : 0);
        self.Apply(self._live);
        return ControlResult.Ok();
    }, peakNits);

    /// <summary>False where <c>NV_HDR_VK_MATCH_DISPLAY=0</c> is set: <see cref="MatchDisplay"/> changes nothing.</summary>
    public bool FollowsDisplay => _environment.MatchDisplay;

    /// <summary>What the desktop makes the defaults now: the display's peak, as last said, and the desktop's middle grey and paper white.</summary>
    public DesktopMatch Desktop => _desktop with { PeakNits = DisplayPeakNits };

    /// <summary>The settings in force.</summary>
    public ResolvedSettings Current => _publisher.Current.Value;

    /// <summary>The changes made while the game runs and not yet saved or taken back. A copy.</summary>
    public HdrOverrides Changes => Volatile.Read(ref _live).Clone();

    /// <summary>Whether anything has been changed while the game runs, of the picture or the menu: what a <see cref="Save"/> writes.</summary>
    public bool HasChanges => !Volatile.Read(ref _live).IsEmpty() || Volatile.Read(ref _overlay) is not null;

    /// <summary>
    /// What <c>status</c> says about the game and its settings: <c>executable</c>, <c>steam_app_id</c>,
    /// <c>profile</c> (the profiles in the settings file that apply, weakest first) and <c>live</c> (the settings
    /// changed while the game runs).
    /// </summary>
    public void AddStatus(ICollection<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var file = Volatile.Read(ref _file);
        var live = Volatile.Read(ref _live);

        var profiles = new List<string>(2);
        if (Game.ExecutableName is { } executable && file.Games.ContainsKey(executable))
        {
            profiles.Add(executable);
        }

        if (Game.SteamKey is { } steam && file.Games.ContainsKey(steam))
        {
            profiles.Add(steam);
        }

        lines.Add($"executable={Game.ExecutableName ?? "unknown"}");
        lines.Add($"steam_app_id={Game.SteamAppId ?? "none"}");
        lines.Add($"profile={(profiles.Count == 0 ? "none" : string.Join(',', profiles))}");
        var stated = Stated(live);
        if (Volatile.Read(ref _overlay) is { } overlay)
        {
            stated.AddRange(Stated(overlay.Value, SettingsResolver.Resolve(file, Game, _environment, null, null).Overlay));
        }

        lines.Add($"live={(stated.Count == 0 ? "none" : string.Join(',', stated))}");
    }

    /// <summary>
    /// Changes one conversion setting, as <c>nvhdr settings set</c> would but for this run of the game only. A name
    /// or a value that <see cref="SettingsKeys"/> does not take is refused with its sentence, and nothing changes.
    /// </summary>
    public ControlResult Set(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return Change(static (self, argument) =>
        {
            var live = self._live.Clone();
            if (SettingsKeys.TrySetLive(live, argument.key, argument.value) is { } problem)
            {
                return ControlResult.Error(problem);
            }

            self.Apply(live);
            return ControlResult.Ok();
        }, (key, value));
    }

    /// <summary>Takes back the change to one setting, or all of them when <paramref name="key"/> is null: what the file, the profile and the environment say applies again.</summary>
    public ControlResult Unset(string? key) => Change(static (self, key) =>
    {
        var live = new HdrOverrides();
        if (key is null)
        {
            Volatile.Write(ref self._overlay, null);
        }
        else
        {
            live = self._live.Clone();
            if (SettingsKeys.TryUnsetLive(live, key) is { } problem)
            {
                return ControlResult.Error(problem);
            }
        }

        self.Apply(live);
        return ControlResult.Ok();
    }, key);

    /// <summary>Switches <c>hdr.enabled</c>. The result's text is the new state, <c>on</c> or <c>off</c>.</summary>
    public ControlResult Toggle() => Change(static (self, _) =>
    {
        var live = self._live.Clone();
        var enabled = !self.Current.Hdr.Enabled;
        live.Enabled = enabled;
        self.Apply(live);
        return ControlResult.Ok(enabled ? "on" : "off");
    }, 0);

    /// <summary>
    /// Writes the live changes to the settings file, into the section for every game or into this game's profile, as
    /// <c>nvhdr settings set [--game]</c> would have. The file is read again first, so what another program saved
    /// since the game started is kept (and from then on applies to this game too), and it is replaced in one step.
    /// A file that saving would spoil (comments, settings this version does not know, not JSON) is left alone.
    /// <para>
    /// A change that is saved stops being a live one, unless the game's profile or the environment says otherwise
    /// about that setting: then the saved value would not be the one in force, and the change stays live, so that
    /// saving a change never undoes it. (What does alter at a save is whatever another program wrote to the file
    /// meanwhile: having been read, it applies.)
    /// </para>
    /// <para>This reads and writes a small file on the calling thread.</para>
    /// </summary>
    public ControlResult Save(bool game) => Change(static (self, game) => self.SaveChanges(game), game);

    /// <summary>
    /// Makes <paramref name="chord"/> the key that opens the menu or the one that switches conversion, from now on
    /// and for every game: it is written to the settings file at once, with no Save, because there is one menu
    /// whatever the game. The file is read again first and replaced in one step, as at a <see cref="Save"/>, so what
    /// another program saved since the game started is kept, and from then on applies here too. The live changes
    /// stay as they are.
    /// <para>
    /// Refused, and nothing changes, where the other key is that key already (as the file now says), where there is
    /// no file to write or it cannot be written, and where writing would spoil it. The default key is written as no
    /// key at all, so that it goes on following the default.
    /// </para>
    /// <para>This reads and writes a small file on the calling thread.</para>
    /// </summary>
    public ControlResult SetHotkey(Hotkey which, KeyChord chord) =>
        Change(static (self, wanted) => self.SaveHotkeys(wanted.which, wanted.chord), (which, chord));

    /// <summary>
    /// Brings back the default keys, both in one write: each may be the other's now. Otherwise as
    /// <see cref="SetHotkey"/>.
    /// </summary>
    public ControlResult DefaultHotkeys() => Change(static (self, _) => self.SaveHotkeys(null, KeyChord.Unbound), 0);

    /// <summary>
    /// The menu's way of changing things: the settings as it now shows them, whole. Each value that is not what is in
    /// force becomes a live change, as <see cref="Set"/> would make it, and the menu's own settings (its size, place,
    /// brightness and opacity), which no <c>hdr.*</c> key names, are laid over the file's until they are saved or
    /// reset.
    /// </summary>
    /// <param name="hdr">Within limits (<see cref="HdrSettings.IsValid"/>), or refused.</param>
    /// <param name="overlay">The menu's own settings.</param>
    public ControlResult Take(HdrSettings hdr, OverlayOptions overlay) => Change(static (self, wanted) =>
    {
        if (!wanted.hdr.IsValid || !IsValid(wanted.overlay))
        {
            return ControlResult.Error("a value is outside its limits");
        }

        var now = self.Current.Hdr;
        var live = self._live;
        if (wanted.hdr != now)
        {
            live = live.Clone();
            live.Enabled = wanted.hdr.Enabled != now.Enabled ? wanted.hdr.Enabled : live.Enabled;
            live.PeakNits = wanted.hdr.PeakNits != now.PeakNits ? wanted.hdr.PeakNits : live.PeakNits;
            live.MiddleGrey = wanted.hdr.MiddleGrey != now.MiddleGrey ? wanted.hdr.MiddleGrey : live.MiddleGrey;
            live.Contrast = wanted.hdr.Contrast != now.Contrast ? wanted.hdr.Contrast : live.Contrast;
            live.Saturation = wanted.hdr.Saturation != now.Saturation ? wanted.hdr.Saturation : live.Saturation;
            live.Debanding = wanted.hdr.Debanding != now.Debanding ? wanted.hdr.Debanding : live.Debanding;
            live.PaperWhiteNits = wanted.hdr.PaperWhiteNits != now.PaperWhiteNits ? wanted.hdr.PaperWhiteNits : live.PaperWhiteNits;
            live.SdrTransfer = wanted.hdr.SdrTransfer != now.SdrTransfer ? wanted.hdr.SdrTransfer : live.SdrTransfer;
            live.Compare = wanted.hdr.Compare != now.Compare ? wanted.hdr.Compare : live.Compare;
            live = self.Necessary(self._file, live);
        }

        var fromFile = SettingsResolver.Resolve(self._file, self.Game, self._environment, null, null).Overlay;
        Volatile.Write(ref self._overlay, wanted.overlay == fromFile ? null : new LiveOverlay(wanted.overlay));
        self.Apply(live);
        return ControlResult.Ok();
    }, (hdr, overlay));

    /// <summary>
    /// The live changes less those that say only what the other sources say already: taking one away leaves the same
    /// value in force. So a value the menu was moved back to (a peak or a middle grey that follows the desktop
    /// included) is not a change, and is not saved.
    /// </summary>
    private HdrOverrides Necessary(SettingsFile file, HdrOverrides live)
    {
        var inForce = HdrOverrides.From(SettingsResolver.ResolveHdr(file, Game, _environment, live, null, Desktop));
        var remaining = live.Clone();
        foreach (var key in SettingsKeys.Hdr)
        {
            if (key.Get(live) is null)
            {
                continue;
            }

            var without = remaining.Clone();
            key.Clear(without);
            if (key.Get(HdrOverrides.From(SettingsResolver.ResolveHdr(file, Game, _environment, without, null, Desktop))) == key.Get(inForce))
            {
                remaining = without;
            }
        }

        return remaining;
    }

    private ControlResult SaveChanges(bool game)
    {
        var live = _live;
        var overlay = _overlay;
        if (live.IsEmpty() && overlay is null)
        {
            return ControlResult.Ok("nothing to save: no setting has been changed");
        }

        if (_settingsPath is null)
        {
            return ControlResult.Error("there is no settings file to save to: neither XDG_CONFIG_HOME nor HOME is set");
        }

        var loaded = SettingsStore.Load(_settingsPath);
        if (loaded.WhyNotToOverwrite is { } reason)
        {
            return ControlResult.Error($"{_settingsPath} was left as it is: {reason}");
        }

        var file = loaded.File;
        string? profile = null;
        HdrOverrides section;
        if (game)
        {
            profile = ProfileToSave(file);
            if (profile is null)
            {
                return ControlResult.Error("this game has no profile: neither its executable's name nor a Steam app id is known");
            }

            if (!file.Games.TryGetValue(profile, out section!))
            {
                // A profile is made only for something to put in it: the menu's own settings are not a game's.
                section = new HdrOverrides();
                if (!live.IsEmpty())
                {
                    file.Games[profile] = section;
                }
            }
        }
        else
        {
            section = file.Hdr;
        }

        foreach (var key in SettingsKeys.Hdr)
        {
            if (key.Get(live) is { } value)
            {
                key.TrySet(section, value);
            }
        }

        // The menu's own settings are everybody's: there is one menu, whatever the game.
        var savedOverlay = new List<string>();
        if (overlay is not null)
        {
            var inFile = SettingsResolver.Resolve(file, Game, _environment, null, null).Overlay;
            savedOverlay = Stated(overlay.Value, inFile);
            file.Overlay.Scale = overlay.Value.Scale != inFile.Scale ? overlay.Value.Scale : file.Overlay.Scale;
            file.Overlay.Position = overlay.Value.Position != inFile.Position ? overlay.Value.Position : file.Overlay.Position;
            file.Overlay.BrightnessNits = overlay.Value.BrightnessNits != inFile.BrightnessNits ? overlay.Value.BrightnessNits : file.Overlay.BrightnessNits;
            file.Overlay.Opacity = overlay.Value.Opacity != inFile.Opacity ? overlay.Value.Opacity : file.Overlay.Opacity;
            file.Overlay.PointerScale = overlay.Value.PointerScale != inFile.PointerScale ? overlay.Value.PointerScale : file.Overlay.PointerScale;
        }

        try
        {
            SettingsStore.Save(_settingsPath, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ControlResult.Error($"{_settingsPath} could not be written: {e.Message}");
        }

        // What the file now says need not be said again by a live change; what something stronger than that part
        // of the file contradicts must be, or the picture would change at the moment of saving.
        string[] savedHdr = [.. Stated(live)];
        var remaining = Necessary(file, live);
        Volatile.Write(ref _file, file);
        Volatile.Write(ref _overlay, null);
        Apply(remaining);

        string text;
        if (profile is null)
        {
            text = $"saved {string.Join(", ", [.. savedHdr, .. savedOverlay])} to {_settingsPath}";
        }
        else if (savedHdr.Length == 0 && savedOverlay.Count != 0)
        {
            text = $"saved {string.Join(", ", savedOverlay)} to {_settingsPath} for every game";
        }
        else
        {
            text = $"saved {string.Join(", ", savedHdr)} to {_settingsPath} for {profile}";
            if (savedOverlay.Count != 0)
            {
                text += $", and {string.Join(", ", savedOverlay)} for every game";
            }
        }

        if (!remaining.IsEmpty())
        {
            text += $"; still a live change, because the game's profile or the environment says otherwise: {string.Join(", ", Stated(remaining))}";
        }

        return ControlResult.Ok(text);
    }

    private ControlResult SaveHotkeys(Hotkey? which, KeyChord chord)
    {
        if (which is not null && !chord.IsBound)
        {
            return ControlResult.Error("no key was given");
        }

        if (_settingsPath is null)
        {
            return ControlResult.Error("there is no settings file to save to: neither XDG_CONFIG_HOME nor HOME is set");
        }

        var loaded = SettingsStore.Load(_settingsPath);
        if (loaded.WhyNotToOverwrite is { } reason)
        {
            return ControlResult.Error($"{_settingsPath} was left as it is: {reason}");
        }

        var file = loaded.File;
        string done;
        if (which is { } one)
        {
            var keys = SettingsResolver.Resolve(file, Game, _environment, null, null);
            var (mine, other) = one == Hotkey.Menu ? (keys.MenuKey, keys.ToggleKey) : (keys.ToggleKey, keys.MenuKey);
            if (chord == mine)
            {
                Adopt(file);
                return ControlResult.Ok($"{chord} is the {KeyName(one)} already");
            }

            if (chord == other)
            {
                Adopt(file);
                return ControlResult.Error($"{chord} is the {KeyName(one == Hotkey.Menu ? Hotkey.Toggle : Hotkey.Menu)} already: choose another");
            }

            var stated = chord == DefaultKey(one) ? null : chord.ToString();
            if (one == Hotkey.Menu)
            {
                file.Hotkeys.Menu = stated;
            }
            else
            {
                file.Hotkeys.Toggle = stated;
            }

            done = $"the {KeyName(one)} is {chord} now";
        }
        else
        {
            var defaults = $"the {KeyName(Hotkey.Menu)} is {HotkeySettings.DefaultMenu} and the {KeyName(Hotkey.Toggle)} {HotkeySettings.DefaultToggle}";
            if (file.Hotkeys.Menu is null && file.Hotkeys.Toggle is null)
            {
                Adopt(file);
                return ControlResult.Ok($"{defaults} already");
            }

            file.Hotkeys.Menu = null;
            file.Hotkeys.Toggle = null;
            done = $"{defaults} again";
        }

        try
        {
            SettingsStore.Save(_settingsPath, file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ControlResult.Error($"{_settingsPath} could not be written: {e.Message}");
        }

        Adopt(file);
        return ControlResult.Ok($"{done}: saved to {_settingsPath}");
    }

    /// <summary>
    /// The settings file as it was just read is the one the game goes by from now on, as after a <see cref="Save"/>:
    /// what another program saved meanwhile applies here too, whether or not anything was written.
    /// </summary>
    private void Adopt(SettingsFile file)
    {
        Volatile.Write(ref _file, file);
        Apply(_live);
    }

    private static string KeyName(Hotkey which) => which == Hotkey.Menu ? "menu key" : "conversion on/off key";

    private static KeyChord DefaultKey(Hotkey which) =>
        KeyChord.TryParse(which == Hotkey.Menu ? HotkeySettings.DefaultMenu : HotkeySettings.DefaultToggle, out var chord) ? chord : KeyChord.Unbound;

    /// <summary>
    /// The profile a save for this game goes to: the one named after its executable, unless the file has one for its
    /// Steam app id, which is laid over the other and would hide what was saved there.
    /// </summary>
    private string? ProfileToSave(SettingsFile file) =>
        Game.SteamKey is { } steam && (Game.ExecutableName is null || file.Games.ContainsKey(steam)) ? steam : Game.ExecutableName;

    private static List<string> Stated(HdrOverrides overrides)
    {
        var names = new List<string>();
        foreach (var key in SettingsKeys.Hdr)
        {
            if (key.Get(overrides) is not null)
            {
                names.Add("hdr." + key.Name);
            }
        }

        return names;
    }

    private static bool IsValid(OverlayOptions overlay) =>
        overlay.Scale is >= OverlaySettings.MinScale and <= OverlaySettings.MaxScale
        && Enum.IsDefined(overlay.Position)
        && overlay.BrightnessNits is 0f or (>= OverlaySettings.MinBrightnessNits and <= OverlaySettings.MaxBrightnessNits)
        && overlay.Opacity is >= OverlaySettings.MinOpacity and <= OverlaySettings.MaxOpacity
        && overlay.PointerScale is >= OverlaySettings.MinPointerScale and <= OverlaySettings.MaxPointerScale;

    /// <summary>The names of the menu's own settings that differ between two sets of them.</summary>
    private static List<string> Stated(OverlayOptions overlay, OverlayOptions from)
    {
        var names = new List<string>();
        if (overlay.Scale != from.Scale)
        {
            names.Add("overlay.scale");
        }

        if (overlay.Position != from.Position)
        {
            names.Add("overlay.position");
        }

        if (overlay.BrightnessNits != from.BrightnessNits)
        {
            names.Add("overlay.brightnessNits");
        }

        if (overlay.Opacity != from.Opacity)
        {
            names.Add("overlay.opacity");
        }

        if (overlay.PointerScale != from.PointerScale)
        {
            names.Add("overlay.pointerScale");
        }

        return names;
    }

    /// <summary>Makes <paramref name="live"/> the live changes and publishes what is then in force, when that differs from what was.</summary>
    private void Apply(HdrOverrides live)
    {
        Volatile.Write(ref _live, live);
        var resolved = SettingsResolver.Resolve(_file, Game, _environment, live, null, Desktop);
        if (_overlay is { } overlay)
        {
            resolved = resolved with { Overlay = overlay.Value };
        }

        if (!resolved.Equals(_publisher.Current.Value))
        {
            _publisher.Publish(resolved);
        }
    }

    private ControlResult Change<TArgument>(Func<LiveSettings, TArgument, ControlResult> change, TArgument argument)
    {
        if (Interlocked.CompareExchange(ref _changing, 1, 0) != 0)
        {
            return ControlResult.Error("busy: another change is being made");
        }

        try
        {
            return change(this, argument);
        }
#pragma warning disable CA1031 // Called from a game's present (the control channel, a hotkey, the menu): refused, never thrown.
        catch (Exception e)
#pragma warning restore CA1031
        {
            return ControlResult.Error($"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _changing, 0);
        }
    }

    /// <summary>The menu's own settings, as an object, so that a reader on another thread sees all of them or none.</summary>
    private sealed record LiveOverlay(OverlayOptions Value);
}
