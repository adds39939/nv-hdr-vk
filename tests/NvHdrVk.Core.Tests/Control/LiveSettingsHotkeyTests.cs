using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Tests.Cli;
using NvHdrVk.Core.Threading;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>
/// The menu's keys, recorded in the menu: in force at once, and written to the settings file at once for every game,
/// with no Save, because there is one menu whatever the game.
/// </summary>
public class LiveSettingsHotkeyTests
{
    private static readonly GameIdentity Vkcube = new("vkcube", null);
    private static readonly KeyChord CtrlF8 = Chord("Ctrl+F8");
    private static readonly KeyChord CtrlF9 = Chord("Ctrl+F9");

    private static KeyChord Chord(string text)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        return chord;
    }

    private static LiveSettings Start(FakeMachine machine, out SnapshotPublisher<ResolvedSettings> publisher)
    {
        var target = new FakeControlTarget(machine.SettingsFile, Vkcube);
        publisher = target.Publisher;
        return target.Live;
    }

    private static SettingsFile Saved(FakeMachine machine) => SettingsSerializer.Deserialize(File.ReadAllText(machine.SettingsFile));

    [Fact]
    public void A_recorded_key_is_in_force_at_once_and_kept_for_the_next_game()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out var publisher);
        live.Set("hdr.contrast", "20");
        var version = publisher.Current.Version;

        var set = live.SetHotkey(Hotkey.Menu, CtrlF8);
        Assert.Equal(ControlResult.Ok($"the menu key is Ctrl+F8 now: saved to {machine.SettingsFile}"), set);
        Assert.Equal(CtrlF8, live.Current.MenuKey);
        Assert.Equal(Chord(HotkeySettings.DefaultToggle), live.Current.ToggleKey);
        Assert.Equal(version + 1, publisher.Current.Version);
        Assert.Equal("Ctrl+F8", Saved(machine).Hotkeys.Menu);
        Assert.Null(Saved(machine).Hotkeys.Toggle);

        // A key is not a change to the picture: those stay live, and unsaved, as they were.
        Assert.Equal(20, live.Changes.Contrast);
        Assert.Null(Saved(machine).Hdr.Contrast);

        Assert.Equal(ControlResult.Ok($"the conversion on/off key is Ctrl+F9 now: saved to {machine.SettingsFile}"), live.SetHotkey(Hotkey.Toggle, CtrlF9));
        Assert.Equal((CtrlF8, CtrlF9), (live.Current.MenuKey, live.Current.ToggleKey));

        // The next game starts with them.
        var next = Start(machine, out _);
        Assert.Equal((CtrlF8, CtrlF9), (next.Current.MenuKey, next.Current.ToggleKey));
    }

    [Fact]
    public void The_default_key_recorded_again_is_the_default_and_not_a_stated_key()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out _);
        live.SetHotkey(Hotkey.Menu, CtrlF8);
        Assert.True(live.SetHotkey(Hotkey.Menu, Chord("Shift+F6")).Succeeded);
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), live.Current.MenuKey);
        Assert.Null(Saved(machine).Hotkeys.Menu);
    }

    [Fact]
    public void The_key_it_is_already_writes_nothing()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out var publisher);
        Assert.Equal(ControlResult.Ok("Shift+F6 is the menu key already"), live.SetHotkey(Hotkey.Menu, Chord("Shift+F6")));
        Assert.False(File.Exists(machine.SettingsFile));
        Assert.Equal(1, publisher.Current.Version);
    }

    [Fact]
    public void A_key_the_other_hotkey_has_is_refused()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out var publisher);
        var refused = live.SetHotkey(Hotkey.Toggle, Chord("Shift+F6"));
        Assert.Equal(ControlResult.Error("Shift+F6 is the menu key already: choose another"), refused);
        Assert.False(File.Exists(machine.SettingsFile));
        Assert.Equal(1, publisher.Current.Version);

        // As the file is now: another program gave the conversion Ctrl+F8 after the game started.
        machine.Invoke("settings", "set", "hotkeys.toggle", "Ctrl+F8");
        refused = live.SetHotkey(Hotkey.Menu, CtrlF8);
        Assert.Equal(ControlResult.Error("Ctrl+F8 is the conversion on/off key already: choose another"), refused);
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), live.Current.MenuKey);

        // Having been read, the file is what the game goes by: its conversion key is Ctrl+F8 now too.
        Assert.Equal(CtrlF8, live.Current.ToggleKey);
    }

    [Fact]
    public void A_key_another_program_saved_since_the_game_started_is_the_key_it_already_is()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out _);
        machine.Invoke("settings", "set", "hotkeys.menu", "Ctrl+F8");
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), live.Current.MenuKey);

        // Recorded in the menu, it is the menu key already as the file says, and from then on in this game too.
        Assert.Equal(ControlResult.Ok("Ctrl+F8 is the menu key already"), live.SetHotkey(Hotkey.Menu, CtrlF8));
        Assert.Equal(CtrlF8, live.Current.MenuKey);
    }

    [Fact]
    public void No_key_is_not_a_key_to_record()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out _);
        Assert.False(live.SetHotkey(Hotkey.Menu, KeyChord.Unbound).Succeeded);
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), live.Current.MenuKey);
        Assert.False(File.Exists(machine.SettingsFile));
    }

    [Fact]
    public void What_another_program_saved_since_the_game_started_is_kept()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out _);
        machine.Invoke("settings", "set", "hdr.peakNits", "1200");
        Assert.True(live.SetHotkey(Hotkey.Menu, CtrlF8).Succeeded);
        Assert.Equal(1200, Saved(machine).Hdr.PeakNits);
        Assert.Equal("Ctrl+F8", Saved(machine).Hotkeys.Menu);

        // Having been read, it applies, as a Save makes it.
        Assert.Equal(1200, live.Current.Hdr.PeakNits);
    }

    [Fact]
    public void The_default_keys_come_back_together()
    {
        var machine = new FakeMachine();
        var live = Start(machine, out _);

        // Each the other's default: put back one at a time, the first would be the other's key.
        live.SetHotkey(Hotkey.Menu, CtrlF8);
        live.SetHotkey(Hotkey.Toggle, Chord("Shift+F6"));
        live.SetHotkey(Hotkey.Menu, Chord("Shift+F7"));
        Assert.Equal((Chord("Shift+F7"), Chord("Shift+F6")), (live.Current.MenuKey, live.Current.ToggleKey));

        Assert.Equal(ControlResult.Ok($"the menu key is Shift+F6 and the conversion on/off key Shift+F7 again: saved to {machine.SettingsFile}"), live.DefaultHotkeys());
        Assert.Equal((Chord(HotkeySettings.DefaultMenu), Chord(HotkeySettings.DefaultToggle)), (live.Current.MenuKey, live.Current.ToggleKey));
        Assert.Null(Saved(machine).Hotkeys.Menu);
        Assert.Null(Saved(machine).Hotkeys.Toggle);

        var written = File.GetLastWriteTimeUtc(machine.SettingsFile);
        File.SetLastWriteTimeUtc(machine.SettingsFile, written.AddMinutes(-1));
        Assert.Equal(ControlResult.Ok("the menu key is Shift+F6 and the conversion on/off key Shift+F7 already"), live.DefaultHotkeys());
        Assert.Equal(written.AddMinutes(-1), File.GetLastWriteTimeUtc(machine.SettingsFile));
    }

    [Theory]
    [InlineData("{ \"hdr\": { \"peakNits\": 600 } } // mine", "it has comments")]
    [InlineData("{ \"hdr\": { \"peakNits\": 600, \"gamma\": 2.4 } }", "it has settings this version does not know (hdr.gamma)")]
    [InlineData("{ \"hdr\": ", "it is not usable")]
    public void A_file_that_saving_would_spoil_is_left_alone_and_the_key_stays_as_it_was(string content, string reason)
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, content);
        var live = Start(machine, out _);

        foreach (var refused in new[] { live.SetHotkey(Hotkey.Menu, CtrlF8), live.DefaultHotkeys() })
        {
            Assert.False(refused.Succeeded);
            Assert.StartsWith($"{machine.SettingsFile} was left as it is: {reason}", refused.Text, StringComparison.Ordinal);
        }

        Assert.Equal(content, File.ReadAllText(machine.SettingsFile));
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), live.Current.MenuKey);
    }

    [Fact]
    public void With_nowhere_to_save_a_key_is_refused()
    {
        var publisher = new SnapshotPublisher<ResolvedSettings>(ResolvedSettings.Default);
        var nowhere = new LiveSettings(new SettingsFile(), null, Vkcube, EnvironmentOverrides.None, publisher);
        var refused = nowhere.SetHotkey(Hotkey.Menu, CtrlF8);
        Assert.False(refused.Succeeded);
        Assert.StartsWith("there is no settings file to save to", refused.Text, StringComparison.Ordinal);
        Assert.Equal(Chord(HotkeySettings.DefaultMenu), nowhere.Current.MenuKey);
    }
}
