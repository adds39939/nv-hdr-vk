using System.Diagnostics;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Tests.Control;
using NvVkCommon.Core.Control;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// <c>nvhdr ctl</c> from its command line to a game and back: the command runs in-process against a made-up machine
/// whose state directory holds the sockets of made-up games, each a real <see cref="ControlServer"/> polled by a
/// thread as a game's presents would poll it.
/// </summary>
public class CtlCommandTests
{
    private const string LinuxOnly = "the control socket is for Linux only";

    private static FakeGame Game(FakeMachine machine, int processId, string executable = "vkcube", bool presents = true) =>
        new(machine.ControlDirectory, processId, new FakeControlTarget(machine.SettingsFile, new GameIdentity(executable, null)), presents);

    private static string LeaveStaleSocket(FakeMachine machine, int processId)
    {
        var path = ControlSockets.PathFor(machine.ControlDirectory, processId);
        StaleSocket.Leave(path);
        return path;
    }

    [Fact]
    public void Help_names_ctl()
    {
        var (exit, output, _) = new FakeMachine().Invoke("ctl", "--help");
        Assert.Equal(0, exit);
        Assert.Contains("nvhdr ctl list", output, StringComparison.Ordinal);
        Assert.Contains("nvhdr ctl [--pid <n>] set <name> <value>", output, StringComparison.Ordinal);
        Assert.Contains("nvhdr ctl [--pid <n>] save [--game]", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ctl")]
    [InlineData("ctl", "frobnicate")]
    [InlineData("ctl", "list", "extra")]
    [InlineData("ctl", "list", "--pid", "5")]
    [InlineData("ctl", "status", "extra")]
    [InlineData("ctl", "status", "--verbose", "1")]
    [InlineData("ctl", "--pid", "abc", "status")]
    [InlineData("ctl", "--pid", "0", "status")]
    [InlineData("ctl", "--pid", "-4", "status")]
    [InlineData("ctl", "--pid")]
    [InlineData("ctl", "get", "hdr.peekNits")]
    [InlineData("ctl", "get", "hdr.peakNits", "hdr.contrast")]
    [InlineData("ctl", "set")]
    [InlineData("ctl", "set", "hdr.peakNits")]
    [InlineData("ctl", "set", "hdr.peakNits", "800", "extra")]
    [InlineData("ctl", "set", "hdr.peakNits", "80")]
    [InlineData("ctl", "set", "hdr.peekNits", "800")]
    [InlineData("ctl", "set", "hotkeys.menu", "F5")] // saved settings only: a running game does not take it
    [InlineData("ctl", "unset", "nope")]
    [InlineData("ctl", "unset", "sdk.path")]
    [InlineData("ctl", "toggle", "now")]
    [InlineData("ctl", "toggle", "--game")] // --game is save's
    [InlineData("ctl", "cycle-backend")]
    [InlineData("ctl", "menu", "sideways")]
    [InlineData("ctl", "menu", "open", "wide")]
    [InlineData("ctl", "save", "game")]
    [InlineData("ctl", "save", "--game=vkcube")] // the running game's profile: there is no name to give
    [InlineData("ctl", "dump-frame", "a", "b")]
    [InlineData("ctl", "dump-frame", "/tmp/a\nb")]
    public void Bad_command_lines_exit_2_with_one_message_before_any_game_is_asked(params string[] args)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        var (exit, output, error) = machine.Invoke(args);
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvhdr: ", error, StringComparison.Ordinal);
        Assert.EndsWith("Run 'nvhdr --help' for usage.\n", error, StringComparison.Ordinal);
        Assert.Equal(2, error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Empty(game.Target.Calls);
        Assert.Equal(ResolvedSettings.Default, game.Target.Current);
    }

    [Fact]
    public void A_mistake_is_answered_as_settings_set_answers_it()
    {
        var machine = new FakeMachine();
        var (_, _, forSettings) = machine.Invoke("settings", "set", "hdr.peakNits", "80");
        var (exit, _, forCtl) = machine.Invoke("ctl", "set", "hdr.peakNits", "80");
        Assert.Equal(2, exit);
        Assert.Equal(forSettings, forCtl);

        (_, _, forSettings) = machine.Invoke("settings", "unset", "hdr.peekNits");
        (_, _, forCtl) = machine.Invoke("ctl", "get", "hdr.peekNits");
        Assert.Equal(forSettings, forCtl);
        Assert.False(File.Exists(machine.SettingsFile));
    }

    [Fact]
    public void With_no_home_to_keep_sockets_under_there_is_no_control_channel_to_use()
    {
        var machine = new FakeMachine();
        machine.Environment.Remove("XDG_STATE_HOME");
        machine.Environment.Remove("HOME");
        foreach (var args in new string[][] { ["ctl", "list"], ["ctl", "status"], ["ctl", "--pid", "5", "toggle"] })
        {
            var (exit, output, error) = machine.Invoke(args);
            Assert.Equal(1, exit);
            Assert.Equal("", output);
            Assert.StartsWith("nvhdr: neither XDG_STATE_HOME nor HOME is set", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void With_no_game_running_it_says_so()
    {
        var machine = new FakeMachine();

        // Listing nothing is not a failure; asking a game that is not there is.
        var (exit, output, error) = machine.Invoke("ctl", "list");
        Assert.Equal((0, "", $"nvhdr: no game is running with nv-hdr-vk (no control socket in {machine.ControlDirectory}).\n"), (exit, output, error));

        foreach (var args in new string[][] { ["ctl", "status"], ["ctl", "toggle"], ["ctl", "set", "hdr.peakNits", "800"], ["ctl", "save", "--game"] })
        {
            (exit, output, error) = machine.Invoke(args);
            Assert.Equal((1, "", $"nvhdr: no game is running with nv-hdr-vk (no control socket in {machine.ControlDirectory}).\n"), (exit, output, error));
        }

        (exit, output, error) = machine.Invoke("ctl", "--pid", "4001", "status");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvhdr: process 4001 is not a game running with nv-hdr-vk", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(machine.StateHome)); // looking makes nothing
    }

    [Fact]
    public void One_running_game_needs_no_pid()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);

        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=none swapchains=1 converter=trueHdr table=ready\n", ""), machine.Invoke("ctl", "list"));
        Assert.Equal((0, "pid=4242\nexecutable=vkcube\nsteam_app_id=none\nprofile=none\nlive=none\nswapchains=1\nconverter=trueHdr\ntable=ready\n", ""), machine.Invoke("ctl", "status"));

        // set and unset say nothing when they worked, as 'nvhdr settings set' does.
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "set", "hdr.peakNits", "800"));
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "set", "hdr.paperWhiteNits", " 250.5 "));
        Assert.Equal(800, game.Target.Current.Hdr.PeakNits);
        Assert.Equal(250.5f, game.Target.Current.Hdr.PaperWhiteNits);
        Assert.Equal((0, "800\n", ""), machine.Invoke("ctl", "get", "hdr.peakNits"));
        Assert.Equal((0, "\n", ""), machine.Invoke("ctl", "get", "sdk.path"));

        var (exit, output, error) = machine.Invoke("ctl", "get");
        Assert.Equal((0, ""), (exit, error));
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(SettingsKeys.Names, lines.Select(l => l[..l.IndexOf('=', StringComparison.Ordinal)]));
        Assert.Contains("hdr.peakNits=800", lines);
        Assert.Contains("hdr.paperWhiteNits=250.5", lines);

        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.True(game.Target.Current.Hdr.Enabled);

        // The menu, as its hotkey works it: the answer is what it then is.
        Assert.Equal((0, "open\n", ""), machine.Invoke("ctl", "menu"));
        Assert.Equal((0, "open\n", ""), machine.Invoke("ctl", "menu", "open"));
        Assert.True(game.Target.MenuOpen);
        Assert.Equal((0, "closed\n", ""), machine.Invoke("ctl", "menu", "close"));
        Assert.False(game.Target.MenuOpen);

        Assert.Equal((0, "", ""), machine.Invoke("ctl", "unset", "hdr.paperWhiteNits"));
        Assert.Equal(203f, game.Target.Current.Hdr.PaperWhiteNits);
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=hdr.enabled,hdr.peakNits swapchains=1 converter=trueHdr table=ready\n", ""), machine.Invoke("ctl", "list"));
        Assert.Equal((0, "", ""), machine.Invoke("ctl", "unset"));
        Assert.Equal(ResolvedSettings.Default, game.Target.Current);

        // The process can be named all the same, before or after the action.
        Assert.Equal((0, "1000\n", ""), machine.Invoke("ctl", "--pid", "4001", "get", "hdr.peakNits"));
        Assert.Equal((0, "1000\n", ""), machine.Invoke("ctl", "get", "hdr.peakNits", "--pid=4001"));
        (exit, _, error) = machine.Invoke("ctl", "--pid", "4002", "get", "hdr.peakNits");
        Assert.Equal(1, exit);
        Assert.StartsWith("nvhdr: process 4002 is not a game running with nv-hdr-vk", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_writes_what_settings_show_then_shows()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);

        Assert.Equal((0, "nothing to save: no setting has been changed\n", ""), machine.Invoke("ctl", "save"));
        Assert.False(File.Exists(machine.SettingsFile));

        machine.Invoke("ctl", "set", "hdr.peakNits", "800");
        Assert.Equal((0, $"saved hdr.peakNits to {machine.SettingsFile}\n", ""), machine.Invoke("ctl", "save"));
        machine.Invoke("ctl", "set", "hdr.saturation", "-30");
        machine.Invoke("ctl", "set", "hdr.contrast", "20");
        Assert.Equal((0, $"saved hdr.contrast, hdr.saturation to {machine.SettingsFile} for vkcube\n", ""), machine.Invoke("ctl", "save", "--game"));
        Assert.Equal(["save()", "set(hdr.peakNits,800)", "save()", "set(hdr.saturation,-30)", "set(hdr.contrast,20)", "save(game)"], game.Target.Calls);

        var (_, shown, _) = machine.Invoke("settings", "show");
        var everyGame = SettingsSerializer.Deserialize(shown);
        Assert.Equal(HdrSettings.Default with { PeakNits = 800 }, everyGame.Hdr.ApplyTo(default));
        Assert.Equal(-30, everyGame.Games["vkcube"].Saturation);
        Assert.Equal(20, everyGame.Games["vkcube"].Contrast);

        (_, shown, _) = machine.Invoke("settings", "show", "--game", "vkcube");
        Assert.Equal(game.Target.Current.Hdr, SettingsSerializer.Deserialize(shown).Hdr.ApplyTo(default));
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=vkcube live=none swapchains=1 converter=trueHdr table=ready\n", ""), machine.Invoke("ctl", "list"));
    }

    [Fact]
    public void What_the_game_refuses_is_exit_1_with_its_sentence()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, "{ } // mine\n");
        using var game = Game(machine, 4001);
        game.Target.DumpResult = ControlResult.Error("no swapchain is converted");

        machine.Invoke("ctl", "set", "hdr.peakNits", "800");
        Assert.Equal((1, "", $"nvhdr: {machine.SettingsFile} was left as it is: it has comments, which saving would remove\n"), machine.Invoke("ctl", "save"));
        Assert.Equal((1, "", "nvhdr: no swapchain is converted\n"), machine.Invoke("ctl", "dump-frame"));
        Assert.Equal("{ } // mine\n", File.ReadAllText(machine.SettingsFile));
    }

    [Fact]
    public void Dump_frame_tells_the_game_the_whole_path()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);

        var chosen = Path.Combine(machine.Scratch, "state", "frames", "dump-");
        var named = Path.Combine(machine.Scratch, "my frames", "a-");
        game.Target.DefaultDumpPrefix = chosen;
        game.Target.WritesFrames = true;

        Assert.Equal((0, $"{chosen}d1-s1-f30-64x64.r10\n", ""), machine.Invoke("ctl", "dump-frame"));
        Assert.Equal((0, $"{named}d1-s1-f30-64x64.r10\n", ""), machine.Invoke("ctl", "dump-frame", named));
        Assert.True(File.Exists($"{named}d1-s1-f30-64x64.r10"));

        // The game's working directory is not the tool's: a relative prefix is resolved here. (This game writes
        // nothing there, so that the test leaves nothing in its working directory: see the next test for that.)
        game.Target.WritesFrames = false;
        var relative = Path.GetFullPath("frames/a-");
        Assert.Equal(1, machine.Invoke("ctl", "dump-frame", "frames/a-").Exit);
        Assert.Equal(["dump-frame()", "status", $"dump-frame({named})", "status", $"dump-frame({relative})", "status"], game.Target.Calls);
    }

    /// <summary>
    /// A game in a container writes where the container lets it. The tool does not print the name of a file that is
    /// not there for whoever reads the name.
    /// </summary>
    [Fact]
    public void A_frame_the_game_wrote_where_the_tool_cannot_see_it_is_not_reported_as_written()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        var prefix = Path.Combine(machine.Scratch, "elsewhere", "f-");

        var (exit, output, error) = machine.Invoke("ctl", "dump-frame", prefix);
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Equal($"nvhdr: the game says it wrote {prefix}d1-s1-f30-64x64.r10, and there is no such file here. A game in a container (the Steam Runtime, Flatpak) may not see that directory as this terminal does: name a place under the home directory, or none.\n", error);
    }

    [Fact]
    public void A_frame_the_game_never_gets_to_write_is_said_and_not_waited_for()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine { ControlTimeout = TimeSpan.FromMilliseconds(300) };
        using var game = Game(machine, 4001);
        game.Target.NeverPresents = true;

        Assert.Equal(
            (1, "", "nvhdr: the game has not written the frame yet (it does so with its next frame, and one that is loading, paused or minimised has none); it goes to /tmp/f-* when it does.\n"),
            machine.Invoke("ctl", "dump-frame", "/tmp/f-"));
    }

    [Fact]
    public void A_frame_that_could_not_be_written_is_an_error_with_the_games_reason()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        game.Target.StatusAfter.Add("dump_failure=the frame could not be read back from the GPU");
        game.Target.NeverPresents = true;

        Assert.Equal((1, "", "nvhdr: the frame was not written: the frame could not be read back from the GPU\n"), machine.Invoke("ctl", "dump-frame", "/tmp/f-"));
    }

    [Fact]
    public void Several_running_games_are_listed_and_one_must_be_named()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var cube = Game(machine, 4001);
        using var game = Game(machine, 4002, "Game.exe");
        using var third = Game(machine, 37, "third");

        const string Listing =
            "pid=37 executable=third steam_app_id=none profile=none live=none swapchains=1 converter=trueHdr table=ready\n" +
            "pid=4001 executable=vkcube steam_app_id=none profile=none live=none swapchains=1 converter=trueHdr table=ready\n" +
            "pid=4002 executable=Game.exe steam_app_id=none profile=none live=none swapchains=1 converter=trueHdr table=ready\n";
        Assert.Equal((0, Listing, ""), machine.Invoke("ctl", "list"));

        foreach (var args in new string[][] { ["ctl", "status"], ["ctl", "toggle"], ["ctl", "set", "hdr.peakNits", "800"], ["ctl", "save"] })
        {
            var (exit, output, error) = machine.Invoke(args);
            Assert.Equal(2, exit);
            Assert.Equal("", output);
            Assert.Equal("nvhdr: 3 games are running with nv-hdr-vk. Say which with --pid <n>:\n" + string.Concat(Listing.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => $"  {l}\n")), error);
        }

        Assert.All(cube.Target.Calls.Concat(game.Target.Calls).Concat(third.Target.Calls), call => Assert.Equal("status", call));

        Assert.Equal((0, "", ""), machine.Invoke("ctl", "--pid", "4002", "set", "hdr.peakNits", "800"));
        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle", "--pid", "37"));
        Assert.Equal(800, game.Target.Current.Hdr.PeakNits);
        Assert.Equal(1000, cube.Target.Current.Hdr.PeakNits);
        Assert.False(third.Target.Current.Hdr.Enabled);
        Assert.True(cube.Target.Current.Hdr.Enabled);
        Assert.Equal((0, "800\n", ""), machine.Invoke("ctl", "--pid", "4002", "get", "hdr.peakNits"));
        Assert.Equal((0, "1000\n", ""), machine.Invoke("ctl", "--pid", "4001", "get", "hdr.peakNits"));
    }

    [Fact]
    public void A_game_that_has_ended_is_no_longer_listed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var cube = Game(machine, 4001);
        using (Game(machine, 4002, "Game.exe"))
        {
            Assert.Equal(2, machine.Invoke("ctl", "status").Exit);
        }

        // It took its socket with it: the one that is left needs no --pid.
        Assert.Equal([(4001, cube.Server.SocketPath)], ControlSockets.Find(machine.ControlDirectory).ToArray());
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "get", "hdr.enabled"));
    }

    [Fact]
    public void A_stale_socket_is_removed_and_is_not_a_game()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);

        // Alone: there is no game.
        var machine = new FakeMachine();
        var stale = LeaveStaleSocket(machine, 4000);
        var (exit, output, error) = machine.Invoke("ctl", "status");
        Assert.Equal((1, "", "nvhdr: no game listens as process 4000 any more; the socket it left behind was removed.\n"), (exit, output, error));
        Assert.False(File.Exists(stale));

        stale = LeaveStaleSocket(machine, 4000);
        Assert.Equal((0, "", $"nvhdr: no game is running with nv-hdr-vk (no control socket in {machine.ControlDirectory}).\n"), machine.Invoke("ctl", "list"));
        Assert.False(File.Exists(stale));

        stale = LeaveStaleSocket(machine, 4000);
        (exit, _, error) = machine.Invoke("ctl", "--pid", "4000", "toggle");
        Assert.Equal((1, "nvhdr: no game listens as process 4000 any more; the socket it left behind was removed.\n"), (exit, error));
        Assert.False(File.Exists(stale));

        // Beside a game: the game is the only one, and is used without being named.
        var first = LeaveStaleSocket(machine, 4000);
        var second = LeaveStaleSocket(machine, 5000);
        File.WriteAllText(Path.Combine(machine.ControlDirectory, "6000.sock"), "not a socket at all");
        using var game = Game(machine, 4001);
        Assert.Equal((0, "off\n", ""), machine.Invoke("ctl", "toggle"));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.False(File.Exists(Path.Combine(machine.ControlDirectory, "6000.sock")));
        Assert.True(File.Exists(game.Server.SocketPath));
        Assert.Equal((0, "pid=4001 executable=vkcube steam_app_id=none profile=none live=hdr.enabled swapchains=1 converter=trueHdr table=ready\n", ""), machine.Invoke("ctl", "list"));
    }

    /// <summary>Several games that do not answer are given their time together, not one after another.</summary>
    [Fact]
    public void Three_games_that_do_not_answer_take_the_time_of_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine { ControlTimeout = TimeSpan.FromMilliseconds(600) };
        using var first = Game(machine, 4001, presents: false);
        using var second = Game(machine, 4002, presents: false);
        using var third = Game(machine, 4003, presents: false);

        var started = Stopwatch.GetTimestamp();
        var (exit, output, _) = machine.Invoke("ctl", "list");
        var took = Stopwatch.GetElapsedTime(started);
        Assert.Equal(0, exit);
        Assert.Equal(3, output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.All(output.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.Contains("not answering", line, StringComparison.Ordinal));
        Assert.True(took >= TimeSpan.FromMilliseconds(550), $"{took.TotalMilliseconds:F0} ms: they were not given their time");
        Assert.True(took < TimeSpan.FromMilliseconds(1150), $"{took.TotalMilliseconds:F0} ms for three games given 600 ms each: one after another");
    }

    [Fact]
    public void A_game_that_does_not_answer_is_reported_and_not_waited_for()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);

        // A game that is there and presents nothing: it takes the connection and never looks at it.
        var machine = new FakeMachine { ControlTimeout = TimeSpan.FromMilliseconds(150) };
        using var stuck = Game(machine, 4001, presents: false);
        const string NotAnswering = "nvhdr: process 4001 did not answer within 0.15 s. A game answers when it presents a frame: one that is loading, paused or minimised may not.\n";

        var started = Stopwatch.GetTimestamp();
        Assert.Equal((1, "", NotAnswering), machine.Invoke("ctl", "status"));
        Assert.Equal((1, "", NotAnswering), machine.Invoke("ctl", "--pid", "4001", "set", "hdr.peakNits", "800"));
        Assert.Equal((0, "pid=4001 not answering (a game answers when it presents a frame)\n", ""), machine.Invoke("ctl", "list"));
        Assert.True(File.Exists(stuck.Server.SocketPath)); // not answering is not gone
        Assert.Empty(stuck.Target.Calls);

        // The game presents at last. What the tool asked, and said was not answered, does not happen now.
        stuck.Server.Poll(stuck.Target, 0);
        stuck.Server.Poll(stuck.Target, 1_000_000);
        Assert.Empty(stuck.Target.Calls);
        Assert.Equal(ResolvedSettings.Default, stuck.Target.Current);

        // Beside a game that answers: both are listed, and the one that answers can be named and asked.
        using var game = Game(machine, 4002, "Game.exe");
        machine.ControlTimeout = TimeSpan.FromSeconds(60);
        Assert.Equal((0, "on\n", ""), machine.Invoke("ctl", "--pid", "4002", "get", "hdr.enabled"));

        // (Long enough for the one that answers to do so on a busy machine: this wait is for the one that does not.)
        machine.ControlTimeout = TimeSpan.FromSeconds(3);
        var (exit, output, error) = machine.Invoke("ctl", "toggle");
        Assert.Equal((2, ""), (exit, output));
        Assert.Contains("  pid=4001 not answering", error, StringComparison.Ordinal);
        Assert.Contains("  pid=4002 executable=Game.exe", error, StringComparison.Ordinal);

        // Each wait was the time given and no more (three of 0.15 s and one of 3 s, with room for a busy machine).
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_game_with_every_place_taken_says_busy()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var machine = new FakeMachine();
        using var game = Game(machine, 4001);
        var clients = Enumerable.Range(0, ControlServer.MaxClients).Select(_ => new TestClient(game.Server.SocketPath)).ToList();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => game.Server.ClientCount == ControlServer.MaxClients, TimeSpan.FromMinutes(1)));
            Assert.Equal((1, "", "nvhdr: busy\n"), machine.Invoke("ctl", "toggle"));
            Assert.Empty(game.Target.Calls);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }
}
