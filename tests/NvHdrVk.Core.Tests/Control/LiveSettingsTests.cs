using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Tests.Cli;
using NvHdrVk.Core.Threading;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>
/// The settings of a running game: changes made while it runs, what is then in force, and saving. The settings file
/// is a made-up machine's, so that what is saved can be read back with <c>nvhdr settings show</c>.
/// </summary>
public class LiveSettingsTests
{
    private static readonly GameIdentity Vkcube = new("vkcube", null);

    private static LiveSettings Start(FakeMachine machine, GameIdentity game, out SnapshotPublisher<ResolvedSettings> publisher, params (string Name, string Value)[] environment)
    {
        var target = new FakeControlTarget(machine.SettingsFile, game, environment.ToDictionary(e => e.Name, e => e.Value));
        publisher = target.Publisher;
        return target.Live;
    }

    /// <summary>
    /// A Proton game on a desktop whose SDR white is brighter than BT.2408's: middle grey and paper white follow it
    /// where nothing states them, with the display's peak, and none of it is a change to be saved.
    /// </summary>
    [Fact]
    public void Middle_grey_and_paper_white_follow_the_desktop_until_something_states_them()
    {
        var machine = new FakeMachine();
        var desktop = new DesktopMatch(9999, 100, 500f);
        var target = new FakeControlTarget(machine.SettingsFile, Vkcube, null, desktop);
        var live = target.Live;
        Assert.Equal(new DesktopMatch(null, 100, 500f), live.Desktop);
        Assert.Equal(HdrSettings.Default with { MiddleGrey = 100, PaperWhiteNits = 500f }, live.Current.Hdr);

        live.MatchDisplay(800);
        Assert.Equal(new DesktopMatch(800, 100, 500f), live.Desktop);
        Assert.Equal(HdrSettings.Default with { PeakNits = 800, MiddleGrey = 100, PaperWhiteNits = 500f }, live.Current.Hdr);
        Assert.True(live.Changes.IsEmpty());

        live.Set("hdr.middleGrey", "70");
        Assert.Equal(70, live.Current.Hdr.MiddleGrey);
        live.Unset("hdr.middleGrey");
        Assert.Equal(100, live.Current.Hdr.MiddleGrey);

        // The menu moved away and back: back is the desktop's again, not a change of the user's.
        live.Take(live.Current.Hdr with { MiddleGrey = 95, PaperWhiteNits = 480f }, live.Current.Overlay);
        Assert.Equal((95, 480f), (live.Changes.MiddleGrey, live.Changes.PaperWhiteNits));
        live.Take(live.Current.Hdr with { MiddleGrey = 100 }, live.Current.Overlay);
        Assert.Equal((null, 480f), (live.Changes.MiddleGrey, live.Changes.PaperWhiteNits));
        live.Take(live.Current.Hdr with { PaperWhiteNits = 500f, PeakNits = 800 }, live.Current.Overlay);
        Assert.True(live.Changes.IsEmpty());

        // Saved, nothing that only followed the desktop is written.
        live.Set("hdr.contrast", "10");
        Assert.True(live.Save(game: false).Succeeded);
        var saved = Saved(machine);
        Assert.Equal((null, null, null, 10), (saved.Hdr.PeakNits, saved.Hdr.MiddleGrey, saved.Hdr.PaperWhiteNits, saved.Hdr.Contrast));

        // Told not to follow the display, the desktop is not followed either.
        var notFollowing = new FakeControlTarget(new FakeMachine().SettingsFile, Vkcube, new Dictionary<string, string> { ["NV_HDR_VK_MATCH_DISPLAY"] = "0" }, desktop).Live;
        Assert.Equal(default, notFollowing.Desktop);
        Assert.Equal(HdrSettings.Default, notFollowing.Current.Hdr);
    }

    private static SettingsFile Saved(FakeMachine machine) => SettingsSerializer.Deserialize(File.ReadAllText(machine.SettingsFile));

    [Fact]
    public void A_change_is_published_and_one_that_changes_nothing_is_not()
    {
        var live = Start(new FakeMachine(), Vkcube, out var publisher);
        Assert.Equal(1, publisher.Current.Version);
        Assert.True(live.Changes.IsEmpty());

        Assert.Equal(ControlResult.Ok(), live.Set("hdr.peakNits", "800"));
        Assert.Equal(2, publisher.Current.Version);
        Assert.Equal(800, publisher.Current.Value.Hdr.PeakNits);
        Assert.Equal(ResolvedSettings.Default with { Hdr = HdrSettings.Default with { PeakNits = 800 } }, live.Current);
        Assert.Equal(800, live.Changes.PeakNits);

        // The same value again, or the default stated: readers are not told of a change that is none.
        Assert.Equal(ControlResult.Ok(), live.Set("hdr.peakNits", " 800 "));
        Assert.Equal(ControlResult.Ok(), live.Set("hdr.contrast", "0"));
        Assert.Equal(2, publisher.Current.Version);
        Assert.Equal(0, live.Changes.Contrast); // but it is a live change, and would be saved as one
    }

    [Fact]
    public void Unset_takes_back_one_change_or_all()
    {
        var live = Start(new FakeMachine(), Vkcube, out _);
        live.Set("hdr.peakNits", "800");
        live.Set("hdr.sdrTransfer", "gamma22");
        live.Set("hdr.paperWhiteNits", "250.5");

        Assert.Equal(ControlResult.Ok(), live.Unset("hdr.sdrTransfer"));
        Assert.Equal(HdrSettings.Default with { PeakNits = 800, PaperWhiteNits = 250.5f }, live.Current.Hdr);

        Assert.Equal(ControlResult.Ok(), live.Unset("hdr.sdrTransfer")); // not changed: nothing to take back, and no error
        Assert.Equal(ControlResult.Ok(), live.Unset(null));
        Assert.Equal(ResolvedSettings.Default, live.Current);
        Assert.True(live.Changes.IsEmpty());
    }

    [Theory]
    [InlineData("hdr.peakNits", "80")]
    [InlineData("hdr.peakNits", "2001")]
    [InlineData("hdr.peakNits", "bright")]
    [InlineData("hdr.sdrTransfer", "7")]
    [InlineData("hdr.enabled", "maybe")]
    [InlineData("hdr.paperWhiteNits", "NaN")]
    [InlineData("hdr.paperWhiteNits", "501")]
    public void A_value_the_settings_do_not_take_is_refused_with_their_sentence(string name, string value)
    {
        var live = Start(new FakeMachine(), Vkcube, out var publisher);
        live.Set("hdr.saturation", "20");

        var expected = SettingsKeys.TrySet(new SettingsFile(), null, name, value); // what 'nvhdr settings set' says
        Assert.NotNull(expected);
        Assert.Equal(ControlResult.Error(expected), live.Set(name, value));
        Assert.Equal(2, publisher.Current.Version);
        Assert.Equal(HdrSettings.Default with { Saturation = 20 }, live.Current.Hdr);
    }

    [Fact]
    public void Only_conversion_settings_can_be_changed_while_a_game_runs()
    {
        var live = Start(new FakeMachine(), Vkcube, out var publisher);
        foreach (var name in SettingsKeys.Names.Where(n => !n.StartsWith("hdr.", StringComparison.Ordinal)))
        {
            var refused = live.Set(name, "F5");
            Assert.False(refused.Succeeded);
            Assert.Equal($"{name} cannot be changed while a game runs: only the hdr. settings can. 'nvhdr settings set' saves it for the next start.", refused.Text);
            Assert.Equal(refused, live.Unset(name));
        }

        Assert.Equal(ControlResult.Error(SettingsKeys.NoSuchSetting("peakNits")), live.Set("peakNits", "800"));
        Assert.Equal(ControlResult.Error(SettingsKeys.NoSuchSetting("peakNits")), live.Unset("peakNits"));
        Assert.Equal(1, publisher.Current.Version);
    }

    [Fact]
    public void Toggle_switches_conversion_whatever_said_it_was_on_or_off()
    {
        var live = Start(new FakeMachine(), Vkcube, out _);
        Assert.Equal(ControlResult.Ok("off"), live.Toggle());
        Assert.False(live.Current.Hdr.Enabled);
        Assert.Equal(ControlResult.Ok("on"), live.Toggle());
        Assert.True(live.Current.Hdr.Enabled);

        // Switched off for this launch by the environment: the toggle still switches it on.
        live = Start(new FakeMachine(), Vkcube, out _, ("NV_HDR_VK_ENABLED", "0"));
        Assert.False(live.Current.Hdr.Enabled);
        Assert.Equal(ControlResult.Ok("on"), live.Toggle());
        Assert.True(live.Current.Hdr.Enabled);
        Assert.Equal(ControlResult.Ok("off"), live.Toggle());
    }

    [Fact]
    public void The_environment_beats_the_file_and_a_live_change_beats_the_environment()
    {
        var machine = new FakeMachine();
        machine.Invoke("settings", "set", "hdr.peakNits", "600");
        machine.Invoke("settings", "set", "hdr.contrast", "10");
        machine.Invoke("settings", "set", "--game", "vkcube", "hdr.contrast", "20");
        var live = Start(machine, Vkcube, out _, ("NV_HDR_VK_PEAK_NITS", "800"));

        Assert.Equal(800, live.Current.Hdr.PeakNits); // the environment, not the file's 600
        Assert.Equal(20, live.Current.Hdr.Contrast); // the profile, not the global 10

        live.Set("hdr.peakNits", "900");
        live.Set("hdr.contrast", "30");
        Assert.Equal(900, live.Current.Hdr.PeakNits);
        Assert.Equal(30, live.Current.Hdr.Contrast);

        live.Unset(null);
        Assert.Equal(800, live.Current.Hdr.PeakNits);
        Assert.Equal(20, live.Current.Hdr.Contrast);
    }

    [Fact]
    public void Save_writes_the_changes_for_every_game_and_they_stop_being_live()
    {
        var machine = new FakeMachine();
        var live = Start(machine, Vkcube, out var publisher);
        live.Set("hdr.peakNits", "800");
        live.Set("hdr.sdrTransfer", "gamma22");
        live.Set("hdr.paperWhiteNits", "250");
        var before = publisher.Current;

        var result = live.Save(game: false);
        Assert.Equal(ControlResult.Ok($"saved hdr.peakNits, hdr.paperWhiteNits, hdr.sdrTransfer to {machine.SettingsFile}"), result);

        var saved = Saved(machine);
        Assert.Equal(800, saved.Hdr.PeakNits);
        Assert.Equal(SdrTransfer.Gamma22, saved.Hdr.SdrTransfer);
        Assert.Equal(250f, saved.Hdr.PaperWhiteNits);
        Assert.Null(saved.Hdr.Contrast); // only what was changed
        Assert.Empty(saved.Games);

        // The game goes on exactly as it was: nothing is published, and nothing is a live change any more.
        Assert.Same(before, publisher.Current);
        Assert.True(live.Changes.IsEmpty());
        Assert.Equal(ControlResult.Ok("nothing to save: no setting has been changed"), live.Save(game: false));

        // What 'nvhdr settings show' says now is what the game has.
        var (_, shown, _) = machine.Invoke("settings", "show");
        Assert.Equal(live.Current.Hdr, SettingsSerializer.Deserialize(shown).Hdr.ApplyTo(default));

        // And taking back "all changes" no longer takes these back.
        live.Unset(null);
        Assert.Equal(800, live.Current.Hdr.PeakNits);
    }

    [Fact]
    public void Save_for_the_game_writes_its_profile_and_leaves_the_rest()
    {
        var machine = new FakeMachine();
        machine.Invoke("settings", "set", "hdr.peakNits", "600");
        machine.Invoke("settings", "set", "--game", "other.exe", "hdr.contrast", "-10");
        var live = Start(machine, Vkcube, out _);
        live.Set("hdr.peakNits", "800");
        live.Toggle();

        Assert.Equal(ControlResult.Ok($"saved hdr.enabled, hdr.peakNits to {machine.SettingsFile} for vkcube"), live.Save(game: true));

        var saved = Saved(machine);
        Assert.Equal(600, saved.Hdr.PeakNits);
        Assert.Null(saved.Hdr.Enabled);
        Assert.Equal(800, saved.Games["vkcube"].PeakNits);
        Assert.False(saved.Games["vkcube"].Enabled);
        Assert.Equal(-10, saved.Games["other.exe"].Contrast);
        Assert.True(live.Changes.IsEmpty());
        Assert.Equal(800, live.Current.Hdr.PeakNits);

        // As 'nvhdr settings set --game vkcube' would have left it: show says the same for that game, and not for another.
        var (_, shown, _) = machine.Invoke("settings", "show", "--game", "vkcube");
        Assert.Equal(live.Current.Hdr, SettingsSerializer.Deserialize(shown).Hdr.ApplyTo(default));
        (_, shown, _) = machine.Invoke("settings", "show", "--game", "another");
        Assert.Equal(600, SettingsSerializer.Deserialize(shown).Hdr.PeakNits);

        var status = new List<string>();
        live.AddStatus(status);
        Assert.Equal(["executable=vkcube", "steam_app_id=none", "profile=vkcube", "live=none"], status);
    }

    [Fact]
    public void Save_for_a_steam_game_goes_to_the_profile_that_is_laid_on_top()
    {
        // No profile yet: the executable's name is the key.
        var machine = new FakeMachine();
        var live = Start(machine, new GameIdentity("Game.exe", "1091500"), out _);
        live.Set("hdr.peakNits", "800");
        Assert.EndsWith(" for Game.exe", live.Save(game: true).Text, StringComparison.Ordinal);
        Assert.Equal(800, Saved(machine).Games["Game.exe"].PeakNits);

        // A profile by app id is laid over the one by name: what is saved under the name would not show.
        machine = new FakeMachine();
        machine.Invoke("settings", "set", "--game", "steam:1091500", "hdr.peakNits", "700");
        machine.Invoke("settings", "set", "--game", "Game.exe", "hdr.contrast", "-10");
        live = Start(machine, new GameIdentity("Game.exe", "1091500"), out _);
        live.Set("hdr.peakNits", "800");
        Assert.EndsWith(" for steam:1091500", live.Save(game: true).Text, StringComparison.Ordinal);
        Assert.Equal(800, Saved(machine).Games["steam:1091500"].PeakNits);
        Assert.Null(Saved(machine).Games["Game.exe"].PeakNits);
        Assert.True(live.Changes.IsEmpty());

        var status = new List<string>();
        live.AddStatus(status);
        Assert.Equal(["executable=Game.exe", "steam_app_id=1091500", "profile=Game.exe,steam:1091500", "live=none"], status);

        // Only an app id is known.
        machine = new FakeMachine();
        live = Start(machine, new GameIdentity(null, "620"), out _);
        live.Set("hdr.peakNits", "800");
        Assert.EndsWith(" for steam:620", live.Save(game: true).Text, StringComparison.Ordinal);

        // Nothing is known: there is no profile to save to, and the change stays.
        live = Start(new FakeMachine(), GameIdentity.None, out _);
        live.Set("hdr.peakNits", "800");
        var refused = live.Save(game: true);
        Assert.False(refused.Succeeded);
        Assert.Contains("no profile", refused.Text, StringComparison.Ordinal);
        Assert.Equal(800, live.Changes.PeakNits);
    }

    [Fact]
    public void Save_keeps_what_another_program_saved_since_the_game_started()
    {
        var machine = new FakeMachine();
        machine.Invoke("settings", "set", "hdr.contrast", "10");
        var live = Start(machine, Vkcube, out _);

        // While the game runs: someone uses the command line.
        machine.Invoke("settings", "set", "hdr.saturation", "-20");
        machine.Invoke("settings", "set", "--game", "other.exe", "hdr.peakNits", "500");
        machine.Invoke("settings", "set", "hotkeys.toggle", "Ctrl+F9");
        Assert.Equal(0, live.Current.Hdr.Saturation); // the game has not looked at the file again

        live.Set("hdr.peakNits", "800");
        Assert.True(live.Save(game: false).Succeeded);

        var saved = Saved(machine);
        Assert.Equal(800, saved.Hdr.PeakNits);
        Assert.Equal(10, saved.Hdr.Contrast);
        Assert.Equal(-20, saved.Hdr.Saturation);
        Assert.Equal(500, saved.Games["other.exe"].PeakNits);
        Assert.Equal("Ctrl+F9", saved.Hotkeys.Toggle);

        // Having read the file to save into it, the game now has what the file says.
        Assert.Equal(-20, live.Current.Hdr.Saturation);
        Assert.Equal("Ctrl+F9", live.Current.ToggleKey.ToString());
    }

    [Fact]
    public void A_saved_change_stays_live_where_something_stronger_says_otherwise()
    {
        // The environment says 800 for this launch; the change to 900 is saved for later launches and still holds now.
        var machine = new FakeMachine();
        var live = Start(machine, Vkcube, out var publisher, ("NV_HDR_VK_PEAK_NITS", "800"));
        live.Set("hdr.peakNits", "900");
        live.Set("hdr.contrast", "20");
        var before = publisher.Current;

        var result = live.Save(game: false);
        Assert.Equal(
            ControlResult.Ok($"saved hdr.peakNits, hdr.contrast to {machine.SettingsFile}; still a live change, because the game's profile or the environment says otherwise: hdr.peakNits"),
            result);
        Assert.Equal(900, Saved(machine).Hdr.PeakNits);
        Assert.Same(before, publisher.Current);
        Assert.Equal(900, live.Current.Hdr.PeakNits);
        Assert.Equal(900, live.Changes.PeakNits);
        Assert.Null(live.Changes.Contrast);

        // The same when a change is saved for every game and this game's profile has its own word.
        machine = new FakeMachine();
        machine.Invoke("settings", "set", "--game", "vkcube", "hdr.saturation", "-20");
        live = Start(machine, Vkcube, out _);
        live.Set("hdr.saturation", "50");
        Assert.True(live.Save(game: false).Succeeded);
        Assert.Equal(50, Saved(machine).Hdr.Saturation);
        Assert.Equal(-20, Saved(machine).Games["vkcube"].Saturation);
        Assert.Equal(50, live.Current.Hdr.Saturation);
        Assert.Equal(50, live.Changes.Saturation);

        // Saved into the profile, it is the profile's word.
        Assert.True(live.Save(game: true).Succeeded);
        Assert.Equal(50, Saved(machine).Games["vkcube"].Saturation);
        Assert.True(live.Changes.IsEmpty());
        Assert.Equal(50, live.Current.Hdr.Saturation);
    }

    [Theory]
    [InlineData("{ \"hdr\": { \"peakNits\": 600 } } // mine", "it has comments")]
    [InlineData("{ \"hdr\": { \"peakNits\": 600, \"gamma\": 2.4 } }", "it has settings this version does not know (hdr.gamma)")]
    [InlineData("{ \"hdr\": ", "it is not usable")]
    public void A_file_that_saving_would_spoil_is_left_alone_and_the_changes_stay_live(string content, string reason)
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, content);
        var live = Start(machine, Vkcube, out _);
        live.Set("hdr.contrast", "20");

        foreach (var game in new[] { false, true })
        {
            var refused = live.Save(game);
            Assert.False(refused.Succeeded);
            Assert.StartsWith($"{machine.SettingsFile} was left as it is: {reason}", refused.Text, StringComparison.Ordinal);
        }

        Assert.Equal(content, File.ReadAllText(machine.SettingsFile));
        Assert.Equal(20, live.Changes.Contrast);
        Assert.Equal(20, live.Current.Hdr.Contrast);
    }

    /// <summary>
    /// What the desktop says of the display stands in for the built-in peak, and for nothing else: anything that
    /// states a peak overrules it, and a peak that only follows the display is not a change to be saved.
    /// </summary>
    [Fact]
    public void The_peak_follows_the_display_until_something_states_one()
    {
        var machine = new FakeMachine();
        var live = Start(machine, Vkcube, out var publisher);
        Assert.Null(live.DisplayPeakNits);

        Assert.Equal(ControlResult.Ok(), live.MatchDisplay(460));
        Assert.Equal(460, live.DisplayPeakNits);
        Assert.Equal(2, publisher.Current.Version);
        Assert.Equal(HdrSettings.Default with { PeakNits = 460 }, live.Current.Hdr);
        Assert.True(live.Changes.IsEmpty());

        // Said again: nothing is published. Out of range: as near as the setting goes.
        Assert.Equal(ControlResult.Ok(), live.MatchDisplay(460));
        Assert.Equal(2, publisher.Current.Version);
        live.MatchDisplay(120);
        Assert.Equal(HdrLimits.MinPeakNits, live.Current.Hdr.PeakNits);
        live.MatchDisplay(460);

        // A live change overrules it, and taking the change back brings the display's peak back, not 1000.
        live.Set("hdr.peakNits", "900");
        Assert.Equal(900, live.Current.Hdr.PeakNits);
        live.MatchDisplay(600);
        Assert.Equal(900, live.Current.Hdr.PeakNits);
        live.Unset("hdr.peakNits");
        Assert.Equal(600, live.Current.Hdr.PeakNits);
        live.Unset(null);
        Assert.Equal(600, live.Current.Hdr.PeakNits);

        // The menu hands back everything it shows: a peak it was only shown is not a change, one moved in it is.
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, live.Current.Overlay));
        Assert.True(live.Changes.IsEmpty());
        live.Take(live.Current.Hdr with { PeakNits = 610, Contrast = 20 }, live.Current.Overlay);
        Assert.Equal(610, live.Changes.PeakNits);
        live.Take(live.Current.Hdr with { PeakNits = 600 }, live.Current.Overlay);
        Assert.Equal(600, live.Current.Hdr.PeakNits);

        // Saved: what was changed goes into the file, and the display's peak, which nobody chose, does not.
        live.Unset("hdr.peakNits");
        Assert.True(live.Save(game: false).Succeeded);
        var saved = Saved(machine);
        Assert.Equal(20, saved.Hdr.Contrast);
        Assert.Null(saved.Hdr.PeakNits);
        Assert.Equal(600, live.Current.Hdr.PeakNits);

        // The desktop no longer says: the built-in peak again.
        live.MatchDisplay(null);
        Assert.Null(live.DisplayPeakNits);
        Assert.Equal(HdrSettings.Default.PeakNits, live.Current.Hdr.PeakNits);

        // A peak in the file, in the game's profile or in the environment is a stated one.
        machine.Invoke("settings", "set", "hdr.peakNits", "1200");
        var withFile = Start(machine, Vkcube, out _);
        withFile.MatchDisplay(460);
        Assert.Equal(1200, withFile.Current.Hdr.PeakNits);
        var withEnvironment = Start(new FakeMachine(), Vkcube, out _, ("NV_HDR_VK_PEAK_NITS", "700"));
        withEnvironment.MatchDisplay(460);
        Assert.Equal(700, withEnvironment.Current.Hdr.PeakNits);

        // Told not to follow: what the display says changes nothing.
        var notFollowing = Start(new FakeMachine(), Vkcube, out var unchanged, ("NV_HDR_VK_MATCH_DISPLAY", "0"));
        Assert.False(notFollowing.FollowsDisplay);
        Assert.True(live.FollowsDisplay);
        Assert.Equal(ControlResult.Ok(), notFollowing.MatchDisplay(460));
        Assert.Null(notFollowing.DisplayPeakNits);
        Assert.Equal(HdrSettings.Default.PeakNits, notFollowing.Current.Hdr.PeakNits);
        Assert.Equal(1, unchanged.Current.Version);
    }

    [Fact]
    public void Save_says_so_when_there_is_nowhere_to_save_or_the_file_cannot_be_written()
    {
        var publisher = new SnapshotPublisher<ResolvedSettings>(ResolvedSettings.Default);
        var nowhere = new LiveSettings(new SettingsFile(), null, Vkcube, EnvironmentOverrides.None, publisher);
        nowhere.Set("hdr.contrast", "20");
        var refused = nowhere.Save(game: false);
        Assert.False(refused.Succeeded);
        Assert.StartsWith("there is no settings file to save to", refused.Text, StringComparison.Ordinal);

        // The settings directory's place is taken by a file: nothing can be written under it.
        var machine = new FakeMachine();
        Directory.CreateDirectory(machine.ConfigHome);
        File.WriteAllText(Path.Combine(machine.ConfigHome, "nv-hdr-vk"), "in the way");
        var live = Start(machine, Vkcube, out _);
        live.Set("hdr.contrast", "20");
        refused = live.Save(game: false);
        Assert.False(refused.Succeeded);
        Assert.StartsWith($"{machine.SettingsFile} ", refused.Text, StringComparison.Ordinal);
        Assert.Equal(20, live.Changes.Contrast);
    }

    [Fact]
    public void Nothing_changed_saves_nothing_and_makes_no_file()
    {
        var machine = new FakeMachine();
        var live = Start(machine, Vkcube, out _);
        Assert.Equal(ControlResult.Ok("nothing to save: no setting has been changed"), live.Save(game: false));
        Assert.Equal(ControlResult.Ok("nothing to save: no setting has been changed"), live.Save(game: true));
        Assert.False(File.Exists(machine.SettingsFile));
    }

    [Fact]
    public void Status_names_the_game_its_profiles_and_the_live_changes()
    {
        var live = Start(new FakeMachine(), GameIdentity.None, out _);
        var status = new List<string>();
        live.AddStatus(status);
        Assert.Equal(["executable=unknown", "steam_app_id=none", "profile=none", "live=none"], status);

        live.Set("hdr.saturation", "20");
        live.Toggle();
        status.Clear();
        live.AddStatus(status);
        Assert.Equal("live=hdr.enabled,hdr.saturation", status[3]);
    }

    /// <summary>
    /// The menu's way: the settings as it shows them, whole. What differs from what is in force becomes a live
    /// change, as if each had been set by name; what does not is left as it was.
    /// </summary>
    [Fact]
    public void The_menus_settings_taken_whole_change_what_differs_and_nothing_else()
    {
        var live = Start(new FakeMachine(), Vkcube, out var publisher);
        live.Set("hdr.saturation", "20");
        var version = publisher.Current.Version;

        // As they are: nothing changes, nobody is told.
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, live.Current.Overlay));
        Assert.Equal(version, publisher.Current.Version);
        Assert.Null(live.Changes.PeakNits);

        var wanted = live.Current.Hdr with { PeakNits = 900, Compare = CompareMode.Split, Enabled = false };
        Assert.Equal(ControlResult.Ok(), live.Take(wanted, live.Current.Overlay));
        Assert.Equal(version + 1, publisher.Current.Version);
        Assert.Equal(wanted, live.Current.Hdr);
        var changes = live.Changes;
        Assert.Equal((900, CompareMode.Split, false, 20), (changes.PeakNits, changes.Compare, changes.Enabled, changes.Saturation));
        Assert.Null(changes.Contrast);
        Assert.Null(changes.PaperWhiteNits);

        // Back to what it was before: the value is in force again. (It stays a live change, as a value set by name does.)
        Assert.Equal(ControlResult.Ok(), live.Take(wanted with { PeakNits = HdrSettings.Default.PeakNits }, live.Current.Overlay));
        Assert.Equal(HdrSettings.Default.PeakNits, live.Current.Hdr.PeakNits);

        // Taken back like any other change.
        Assert.Equal(ControlResult.Ok(), live.Unset(null));
        Assert.Equal(ResolvedSettings.Default, live.Current);
    }

    [Fact]
    public void Settings_outside_their_limits_are_not_taken()
    {
        var live = Start(new FakeMachine(), Vkcube, out var publisher);
        var (hdr, overlay) = (live.Current.Hdr, live.Current.Overlay);
        foreach (var refused in new[]
        {
            live.Take(hdr with { PeakNits = 80 }, overlay),
            live.Take(hdr with { PaperWhiteNits = float.NaN }, overlay),
            live.Take(hdr with { Compare = (CompareMode)9 }, overlay),
            live.Take(hdr, overlay with { Scale = 0.1f }),
            live.Take(hdr, overlay with { Opacity = 2f }),
            live.Take(hdr, overlay with { PointerScale = 0f }),
            live.Take(hdr, overlay with { PointerScale = float.NaN }),
            live.Take(hdr, overlay with { BrightnessNits = 40f }),
            live.Take(hdr, overlay with { BrightnessNits = float.NaN }),
            live.Take(hdr, overlay with { Position = (OverlayPosition)9 }),
        })
        {
            Assert.Equal(ControlResult.Error("a value is outside its limits"), refused);
        }

        Assert.Equal(1, publisher.Current.Version);
        Assert.Equal(ResolvedSettings.Default, live.Current);
        Assert.Equal(ControlResult.Ok(), live.Take(hdr, overlay with { BrightnessNits = 0f }));
        Assert.Equal(ControlResult.Ok(), live.Take(hdr, overlay with { BrightnessNits = 80f }));
    }

    /// <summary>
    /// The menu's own settings (its size, place, brightness and opacity) have no <c>hdr.</c> name and no profile:
    /// changed in the menu they are in force until the game ends, saved they are everybody's, whichever save it was,
    /// and taken back with the rest.
    /// </summary>
    [Fact]
    public void The_menus_own_settings_are_in_force_while_the_game_runs_and_saved_for_every_game()
    {
        var machine = new FakeMachine();
        var live = Start(machine, Vkcube, out var publisher);
        var mine = new OverlayOptions(1.5f, OverlayPosition.BottomRight, 120f, 0.5f, 1.45f);
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, mine));
        Assert.Equal(2, publisher.Current.Version);
        Assert.Equal(mine, live.Current.Overlay);
        Assert.True(live.Changes.IsEmpty());

        var status = new List<string>();
        live.AddStatus(status);
        Assert.Contains("live=overlay.scale,overlay.position,overlay.brightnessNits,overlay.opacity,overlay.pointerScale", status);

        // A change by name leaves them as they are.
        live.Set("hdr.peakNits", "800");
        Assert.Equal(mine, live.Current.Overlay);

        // Saved into the game's profile, the picture's settings go there and the menu's go to the file's own.
        var saved = live.Save(game: true);
        Assert.True(saved.Succeeded, saved.Text);
        Assert.Contains("saved hdr.peakNits to ", saved.Text, StringComparison.Ordinal);
        Assert.EndsWith(" for vkcube, and overlay.scale, overlay.position, overlay.brightnessNits, overlay.opacity, overlay.pointerScale for every game", saved.Text, StringComparison.Ordinal);
        var file = Saved(machine);
        Assert.Equal(800, file.Games["vkcube"].PeakNits);
        Assert.Equal((1.5f, OverlayPosition.BottomRight, 120f, 0.5f, 1.45f), (file.Overlay.Scale, file.Overlay.Position, file.Overlay.BrightnessNits, file.Overlay.Opacity, file.Overlay.PointerScale));
        Assert.Equal(mine, live.Current.Overlay);
        status.Clear();
        live.AddStatus(status);
        Assert.Contains("live=none", status);

        // One of them changed again and taken back: the file's, which is what was saved.
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, mine with { Opacity = 1f }));
        Assert.Equal(1f, live.Current.Overlay.Opacity);
        Assert.Equal(ControlResult.Ok(), live.Unset(null));
        Assert.Equal(mine, live.Current.Overlay);

        // Only what differs from the file is written: a file that says nothing of the menu's place goes on saying nothing.
        var other = new FakeMachine();
        var second = Start(other, Vkcube, out _);
        Assert.Equal(ControlResult.Ok(), second.Take(second.Current.Hdr, second.Current.Overlay with { Scale = 2f }));
        Assert.True(second.Save(game: false).Succeeded);
        var written = Saved(other);
        Assert.Equal((2f, null, null, null, null), (written.Overlay.Scale, (OverlayPosition?)written.Overlay.Position, written.Overlay.BrightnessNits, written.Overlay.Opacity, written.Overlay.PointerScale));

        // Saved "for this game" with nothing of the game's changed: the menu's settings are everybody's, the answer
        // says so, and no empty profile is made for the game.
        var third = new FakeMachine();
        var live3 = Start(third, Vkcube, out _);
        Assert.Equal(ControlResult.Ok(), live3.Take(live3.Current.Hdr, live3.Current.Overlay with { Scale = 2f }));
        var forGame = live3.Save(game: true);
        Assert.True(forGame.Succeeded, forGame.Text);
        Assert.StartsWith("saved overlay.scale to ", forGame.Text, StringComparison.Ordinal);
        Assert.EndsWith(" for every game", forGame.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("vkcube", forGame.Text, StringComparison.Ordinal);
        var kept = Saved(third);
        Assert.Empty(kept.Games);
        Assert.Equal(2f, kept.Overlay.Scale);
    }
}
