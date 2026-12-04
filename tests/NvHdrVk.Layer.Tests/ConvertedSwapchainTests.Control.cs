using System.Globalization;
using System.Net.Sockets;
using System.Text;
using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// A game that is running, told things from outside: over its control socket, and with the published <c>nvhdr ctl</c>.
/// Each game here has a state directory of its own for its log and its socket, so the tests see their own game and no other.
/// <para>
/// These games also have their keyboard listened to for the hotkeys, as every converted game has: on the desktop's
/// own compositor, where nothing is pressed for them. That the listener costs nothing and disturbs nothing is part of
/// what the allocation and timing figures of every test in this class say.
/// </para>
/// </summary>
public partial class ConvertedSwapchainTests
{
    /// <summary>A test host that is running: its control socket while it runs, and its result when it has ended.</summary>
    private sealed class RunningGame
    {
        private readonly Task<ProgramResult> _run;

        private RunningGame(Task<ProgramResult> run, string stateHome, string configHome)
        {
            _run = run;
            StateHome = stateHome;
            ConfigHome = configHome;
        }

        public string StateHome { get; }

        public string ConfigHome { get; }

        /// <param name="arguments">The host's.</param>
        /// <param name="extra">More of its environment.</param>
        /// <param name="underWineAs">The Windows program it pretends to be.</param>
        /// <param name="leftAloneOn">
        /// Null for a game on Wayland whose swapchain is converted (the test is skipped where it cannot be); or the
        /// video driver of a game the layer is expected to leave as it is.
        /// </param>
        public static RunningGame Start(string[] arguments, Dictionary<string, string?>? extra = null, string? underWineAs = null, string? leftAloneOn = null)
        {
            // Short names: a socket's path has 107 bytes at most.
            var state = Path.Combine(IsolatedSettings.Directory, "st-" + Guid.NewGuid().ToString("N")[..8]);
            var config = Path.Combine(IsolatedSettings.Directory, "config-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(config);
            var environment = new Dictionary<string, string?>(extra ?? []) { ["XDG_STATE_HOME"] = state };
            environment.TryAdd("XDG_CONFIG_HOME", config);
            return new RunningGame(
                Task.Run(() => leftAloneOn is null
                    ? RunConverting(arguments, environment, underWineAs: underWineAs)
                    : TestHostTests.RunHost(layer: true, [.. arguments, "--video-driver", leftAloneOn], environment)),
                state,
                environment["XDG_CONFIG_HOME"]!);
        }

        /// <summary>The game's socket, once it listens. A game that ends first says why (or that the test is skipped here).</summary>
        public string Socket()
        {
            var directory = Path.Combine(StateHome, "nv-hdr-vk", "control");
            while (!_run.IsCompleted)
            {
                if (Directory.Exists(directory) && Directory.GetFiles(directory, "*.sock") is [var socket])
                {
                    return socket;
                }

                Thread.Sleep(5);
            }

            Result();
            throw new InvalidOperationException("the game ended without ever listening on a control socket");
        }

        public bool HasEnded => _run.IsCompleted;

        public ProgramResult Result() => _run.GetAwaiter().GetResult();

        /// <summary>What a tool started now, as the published <c>nvhdr</c> is, needs to find this game and its settings.</summary>
        public Dictionary<string, string?> ToolEnvironment() => new()
        {
            ["XDG_STATE_HOME"] = StateHome,
            ["XDG_CONFIG_HOME"] = ConfigHome,
        };
    }

    /// <summary>A client of the control socket that writes what it is told to, so that a test can put two requests in one write.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly byte[] _buffer = new byte[4096];
        private readonly List<byte> _line = [];
        private int _at;
        private int _length;

        public Connection(string path)
        {
            _socket.ReceiveTimeout = 20_000;
            _socket.Connect(new UnixDomainSocketEndPoint(path));
        }

        public void Send(string text) => _socket.Send(Encoding.UTF8.GetBytes(text));

        /// <summary>The line that ends the next response; the data lines before it go to <paramref name="data"/>.</summary>
        public string Final(List<string>? data = null)
        {
            while (true)
            {
                var line = Line();
                if (!line.StartsWith(' '))
                {
                    return line;
                }

                data?.Add(line[1..]);
            }
        }

        public void Dispose() => _socket.Dispose();

        private string Line()
        {
            _line.Clear();
            while (true)
            {
                if (_at == _length)
                {
                    _length = _socket.Receive(_buffer);
                    _at = 0;
                    Assert.True(_length > 0, "the game closed the connection");
                }

                var value = _buffer[_at++];
                if (value == (byte)'\n')
                {
                    return Encoding.UTF8.GetString([.. _line]);
                }

                _line.Add(value);
            }
        }
    }

    private static long PresentOf(string[] lines, string change)
    {
        var line = Assert.Single(lines, l => l.Contains($"control: {change} at present ", StringComparison.Ordinal));
        var from = line.IndexOf(" at present ", StringComparison.Ordinal) + " at present ".Length;
        return long.Parse(line.AsSpan(from, line.IndexOf(' ', from) - from), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The phase's gate: a setting changed from outside is in the picture within two presents. The change and the
    /// request for a frame go in one write, so the game takes both at one look; the frame it writes is the present
    /// that looked or the one after, and it is converted with the new setting.
    /// </summary>
    [Fact]
    public void A_setting_changed_from_outside_is_in_the_picture_within_two_presents()
    {
        var directory = DumpDirectory();
        var game = RunningGame.Start(["--seconds", "4", "--format", "bgra8-srgb", "--size", "640x360"]);
        var socket = game.Socket();
        using (var connection = new Connection(socket))
        {
            var status = new List<string>();
            connection.Send("status\n");
            Assert.Equal("ok", connection.Final(status));
            Assert.Contains("converted_swapchains=1", status);
            // Whatever size the desktop's scale makes of the window.
            Assert.True(status.Exists(l => l.StartsWith("swapchain=d1-s1 ", StringComparison.Ordinal) && l.Contains(" Bgra8Srgb converter=sdrInHdr ", StringComparison.Ordinal)), string.Join('|', status));
            Assert.Contains("live=none", status);

            // As it is before: a frame of the settings the game started with.
            connection.Send($"dump-frame {Path.Combine(directory, "a-")}\n");
            Assert.Equal($"ok {Path.Combine(directory, "a-")}", connection.Final());
            for (var written = false; !written;)
            {
                status.Clear();
                connection.Send("status\n");
                Assert.Equal("ok", connection.Final(status));
                Assert.DoesNotContain(status, l => l.StartsWith("dump_failure=", StringComparison.Ordinal));
                written = status.Exists(l => l.StartsWith("dump=" + Path.Combine(directory, "a-"), StringComparison.Ordinal));
            }

            connection.Send($"set hdr.paperWhiteNits 320\ndump-frame {Path.Combine(directory, "b-")}\n");
            Assert.Equal("ok", connection.Final());
            Assert.Equal($"ok {Path.Combine(directory, "b-")}", connection.Final());
        }

        var result = game.Result();
        var lines = TestHostTests.LayerLines(result);
        var dumps = ReadDumps(directory);
        Assert.Equal(2, dumps.Count);
        AssertConverted(dumps[0], HdrSettings.Default);
        AssertConverted(dumps[1], HdrSettings.Default with { PaperWhiteNits = 320 });
        Assert.NotEqual(dumps[0].Target, dumps[1].Target);

        var changed = PresentOf(lines, "set hdr.paperWhiteNits 320");
        Assert.InRange(dumps[1].Present - changed, 0, 1);
        Assert.Contains(lines, l => l.Contains("control: listening on " + socket, StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("control: closed: changes=3 ", StringComparison.Ordinal));
        Assert.False(File.Exists(socket), "the game left its socket behind");
        Assert.Equal(0, ProgramResult.Number(LayerValues(result), "allocated_bytes"));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// A setting changed 2,000 times while the game runs, one change a present at most, as somebody dragging a slider
    /// does it: the conversion allocates nothing, nothing is collected, no present is late. What the changes
    /// themselves allocate (the new settings, published) is the control's own figure, and is written to the output.
    /// </summary>
    [Fact]
    public void Two_thousand_changes_while_the_game_runs_allocate_nothing_in_the_conversion_and_make_no_present_late()
    {
        const int Changes = 2000;
        var game = RunningGame.Start(["--seconds", "8", "--present-mode", "mailbox", "--size", "640x360", "--validate"]);
        var socket = game.Socket();
        var done = 0;
        using (var connection = new Connection(socket))
        {
            for (; done < Changes && !game.HasEnded; done++)
            {
                // Paper white and saturation reach the shader; the peak reaches the display's metadata as well.
                var request = (done % 3) switch
                {
                    0 => string.Create(CultureInfo.InvariantCulture, $"set hdr.paperWhiteNits {120 + (done % 300)}"),
                    1 => string.Create(CultureInfo.InvariantCulture, $"set hdr.peakNits {600 + (done % 1000)}"),
                    _ => string.Create(CultureInfo.InvariantCulture, $"set hdr.saturation {(done % 100) - 50}"),
                };
                connection.Send(request + "\n");
                Assert.Equal("ok", connection.Final());
            }
        }

        var result = game.Result();
        Assert.True(done == Changes, $"only {done} of {Changes} changes were made before the game ended: the display is too slow for this test");
        var lines = TestHostTests.LayerLines(result);
        var layer = LayerValues(result);
        Assert.Equal(Changes, ProgramResult.Number(layer, "changes"));
        Assert.Equal(0, ProgramResult.Number(layer, "control_failures"));

        // The conversion's own figures, with the changes applied in it: nothing allocated, nothing collected,
        // nothing waited for.
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));

        // No late present: the slowest of them all, a change read and applied in it, is far below a frame.
        Assert.InRange(ProgramResult.Number(layer, "converted_ns_p99"), 1, 500_000);
        Assert.InRange(ProgramResult.Number(layer, "converted_ns_max"), 1, 4_000_000);

        var presents = ProgramResult.Number(layer, "converted_presents");
        var bytes = ProgramResult.Number(layer, "control_allocated_bytes");
        Assert.InRange(bytes, 1, Changes * 4096L);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{Changes} changes in {presents} presents: the control allocated {bytes} bytes ({bytes / (double)Changes:0} a change); converted presents p50 {ProgramResult.Number(layer, "converted_ns_p50")} ns, p99 {ProgramResult.Number(layer, "converted_ns_p99")} ns, max {ProgramResult.Number(layer, "converted_ns_max")} ns"));

        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(lines, TestHostTests.IsComplaint);
    }

    /// <summary>
    /// The tool as it is installed, against a game: found, asked, changed, switched off and on, a frame written, the
    /// changes saved to the game's profile, and that profile in force the next time the game is started.
    /// </summary>
    [Fact]
    public void The_published_nvhdr_ctl_finds_a_game_changes_it_and_saves_its_profile()
    {
        Artifacts.NeedCli();
        var directory = DumpDirectory();
        var game = RunningGame.Start(["--seconds", "8", "--format", "bgra8-srgb", "--size", "640x360"]);
        var socket = game.Socket();
        var processId = Path.GetFileNameWithoutExtension(socket);
        var tool = game.ToolEnvironment();
        ProgramResult Ctl(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", .. arguments], tool, 30);

        var list = Ctl("list");
        Assert.True(list.ExitCode == 0, list.Output + list.Error);
        var listed = Assert.Single(list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains(processId, listed, StringComparison.Ordinal);
        Assert.Contains("nvhdr-testhost", listed, StringComparison.Ordinal);

        var status = Ctl("status");
        Assert.True(status.ExitCode == 0, status.Output + status.Error);
        Assert.Contains("converted_swapchains=1", status.Output, StringComparison.Ordinal);
        Assert.Contains("hotkey_keyboards=1", status.Output, StringComparison.Ordinal);

        Assert.Equal((0, ""), (Ctl("set", "hdr.paperWhiteNits", "300").ExitCode, Ctl("set", "hdr.peakNits", "800").Error));
        Assert.Equal("300\n", Ctl("get", "hdr.paperWhiteNits").Output);
        var refused = Ctl("set", "hdr.peakNits", "80");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("is not a value for hdr.peakNits", refused.Error, StringComparison.Ordinal);
        Assert.Equal("800\n", Ctl("get", "hdr.peakNits").Output);

        // Off: the next frame is the game's picture placed in HDR10 as it is, not expanded.
        Assert.Equal("off\n", Ctl("toggle").Output);
        var off = Ctl("dump-frame", Path.Combine(directory, "off-"));
        Assert.True(off.ExitCode == 0, off.Output + off.Error);
        Assert.StartsWith(Path.Combine(directory, "off-d1-s1-f"), off.Output, StringComparison.Ordinal);
        Assert.True(File.Exists(off.Output.Trim()), off.Output);
        Assert.Equal("on\n", Ctl("toggle").Output);
        var on = Ctl("--pid", processId, "dump-frame", Path.Combine(directory, "on-"));
        Assert.True(on.ExitCode == 0, on.Output + on.Error);

        var saved = Ctl("save", "--game");
        Assert.True(saved.ExitCode == 0, saved.Output + saved.Error);
        var file = File.ReadAllText(Path.Combine(game.ConfigHome, "nv-hdr-vk", "settings.json"));
        Assert.Contains("\"nvhdr-testhost\"", file, StringComparison.Ordinal);
        Assert.Contains("\"paperWhiteNits\": 300", file, StringComparison.Ordinal);
        Assert.Contains("\"peakNits\": 800", file, StringComparison.Ordinal);

        var result = game.Result();
        var changed = HdrSettings.Default with { PaperWhiteNits = 300, PeakNits = 800 };
        var dumps = ReadDumps(directory);
        Assert.Equal(2, dumps.Count);
        AssertConverted(dumps[0], changed with { Enabled = false });
        AssertConverted(dumps[1], changed);
        Assert.NotEqual(dumps[0].Target, dumps[1].Target);
        Assert.DoesNotContain(TestHostTests.LayerLines(result), l => l.Contains(" error ", StringComparison.Ordinal));

        // The game has ended: nothing is listed, and nothing was left behind for the tool to clear away.
        Assert.False(File.Exists(socket));
        var none = Ctl("list");
        Assert.Equal("", none.Output);

        // The next launch: the profile is the game's own, with nothing said from outside.
        Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        var again = RunConverting(
            ["--frames", "30", "--format", "bgra8-srgb", "--size", "640x360"],
            With(("XDG_CONFIG_HOME", game.ConfigHome), ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "20")));
        AssertConverted(Assert.Single(ReadDumps(directory)), changed);
        Assert.Contains(TestHostTests.LayerLines(again), l => l.Contains("peak_nits=800", StringComparison.Ordinal));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// A Windows game under Wine or Proton: the process runs Wine's loader, as every such game does, and its name is
    /// in its arguments. The layer knows it by that name, and a profile saved from it is that game's and no other's.
    /// </summary>
    [Fact]
    public void A_game_under_wine_is_known_by_its_windows_name_and_its_profile_is_saved_under_it()
    {
        Artifacts.NeedCli();
        var game = RunningGame.Start(["--seconds", "6", "--format", "bgra8-srgb", "--size", "640x360"], underWineAs: @"Z:\games\Some Game\Game.exe");
        game.Socket();
        var tool = game.ToolEnvironment();
        ProgramResult Ctl(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", .. arguments], tool, 30);

        var status = Ctl("status");
        Assert.True(status.ExitCode == 0, status.Output + status.Error);
        Assert.Contains("executable=Game.exe", status.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("preloader", status.Output, StringComparison.Ordinal);

        Assert.Equal(0, Ctl("set", "hdr.paperWhiteNits", "250").ExitCode);
        var saved = Ctl("save", "--game");
        Assert.True(saved.ExitCode == 0, saved.Output + saved.Error);
        Assert.Contains("for Game.exe", saved.Output, StringComparison.Ordinal);

        var file = SettingsSerializer.Deserialize(File.ReadAllText(Path.Combine(game.ConfigHome, "nv-hdr-vk", "settings.json")));
        Assert.Equal(250, Assert.Single(file.Games, g => g.Key == "Game.exe").Value.PaperWhiteNits);
        Assert.Single(file.Games);

        var result = game.Result();
        Assert.DoesNotContain(TestHostTests.LayerLines(result), l => l.Contains(" error ", StringComparison.Ordinal));
    }
}
