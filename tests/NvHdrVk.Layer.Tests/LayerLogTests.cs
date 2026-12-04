using System.Text.RegularExpressions;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The layer's log and what it sets up once per process. The log is one for the process, so these tests point it at
/// directories of their own and put it back afterwards, and run in the collection that runs one test at a time.
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public sealed partial class LayerLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(IsolatedSettings.Directory, "log-tests", Guid.NewGuid().ToString("N"));

    private string LogFile => Path.Combine(_directory, LayerLog.FileName);

    public void Dispose()
    {
        // Back to what a process has without any of this: the test process's own state directory, nothing on stderr.
        LayerLog.Flush();
        LayerRuntime.Start(Environment.GetEnvironmentVariable, Environment.ProcessPath);
        LayerLog.Flush();
    }

    private static void Skip() => Assert.SkipUnless(OperatingSystem.IsLinux(), "the layer's log writes with Linux system calls");

    [GeneratedRegex(@"^nvhdr\[(\d+)\] \[\d+\.\d{6}\] ")]
    private static partial Regex LinePrefix();

    [Fact]
    public void Lines_reach_the_file_one_a_line_with_the_process_id_in_front()
    {
        Skip();
        LayerLog.Flush();
        LayerLog.Start(_directory, alsoStderr: false);
        Assert.True(LayerLog.WritesToFile);
        Assert.False(LayerLog.WritesToStderr);

        LayerLog.Buffer.Write(LogLevel.Info, $"hello {42}");
        LayerLog.Buffer.Write(LogLevel.Warning, $"two\nlines");
        Assert.False(File.Exists(LogFile) && new FileInfo(LogFile).Length > 0, "a line was written before the flush");
        LayerLog.Flush();

        var lines = File.ReadAllLines(LogFile);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.Equal($"{Environment.ProcessId}", LinePrefix().Match(line).Groups[1].Value));
        Assert.EndsWith("hello 42", lines[0], StringComparison.Ordinal);
        Assert.EndsWith("two lines", lines[1], StringComparison.Ordinal);

        // Appended to, not replaced, when logging starts again (another process, or this one).
        LayerLog.Start(_directory, alsoStderr: false);
        LayerLog.Buffer.Write(LogLevel.Info, $"again");
        LayerLog.Flush();
        Assert.Equal(3, File.ReadAllLines(LogFile).Length);
    }

    [Fact]
    public void A_log_file_past_its_size_is_set_aside_when_logging_starts()
    {
        Skip();
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(LogFile, new byte[LayerLog.RotateAtBytes + 1]);
        File.WriteAllText(LogFile + ".1", "the one before");

        LayerLog.Flush();
        LayerLog.Start(_directory, alsoStderr: false);
        LayerLog.Buffer.Write(LogLevel.Info, $"fresh");
        LayerLog.Flush();

        Assert.Equal(LayerLog.RotateAtBytes + 1, new FileInfo(LogFile + ".1").Length);
        Assert.Single(File.ReadAllLines(LogFile));
    }

    [Fact]
    public void One_process_writes_no_more_than_its_share_of_the_file()
    {
        Skip();
        LayerLog.Flush();
        LayerLog.Start(_directory, alsoStderr: false);
        var filler = new string('x', 200);
        for (var i = 0; i < 12_000; i++)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"{i} {filler}");
            if (i % 100 == 99)
            {
                LayerLog.Flush();
            }
        }

        LayerLog.Flush();
        var length = new FileInfo(LogFile).Length;
        Assert.InRange(length, LayerLog.RotateAtBytes - 1024, LayerLog.RotateAtBytes + 1024);
        Assert.EndsWith("has written its share of the log; nothing more from it here", File.ReadLines(LogFile).Last(), StringComparison.Ordinal);

        LayerLog.Buffer.Write(LogLevel.Info, $"one more");
        LayerLog.Flush();
        Assert.Equal(length, new FileInfo(LogFile).Length);
    }

    [Fact]
    public void Lines_lost_to_a_full_buffer_are_reported()
    {
        Skip();
        LayerLog.Flush();
        LayerLog.Start(_directory, alsoStderr: false);
        for (var i = 0; i < LayerLog.Buffer.Capacity + 44; i++)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"line {i}");
        }

        LayerLog.Flush();
        var lines = File.ReadAllLines(LogFile);
        Assert.Equal(LayerLog.Buffer.Capacity + 1, lines.Length);
        Assert.EndsWith("44 log lines were dropped: the buffer was full", lines[^1], StringComparison.Ordinal);

        // Reported once, not at every flush after.
        LayerLog.Flush();
        Assert.Equal(lines.Length, File.ReadAllLines(LogFile).Length);
    }

    [Fact]
    public void A_state_directory_that_cannot_be_used_is_not_an_error()
    {
        Skip();
        Directory.CreateDirectory(_directory);
        var notADirectory = Path.Combine(_directory, "a-file");
        File.WriteAllText(notADirectory, "");

        LayerLog.Flush();
        foreach (var directory in new[] { Path.Combine(notADirectory, "below"), null, "" })
        {
            LayerLog.Start(directory, alsoStderr: false);
            Assert.False(LayerLog.WritesToFile);
            LayerLog.Buffer.Write(LogLevel.Info, $"nowhere to go");
            LayerLog.Flush();
        }

        // The log file's own name taken by a directory.
        Directory.CreateDirectory(Path.Combine(_directory, "taken", LayerLog.FileName));
        LayerLog.Start(Path.Combine(_directory, "taken"), alsoStderr: false);
        Assert.False(LayerLog.WritesToFile);
        LayerLog.Buffer.Write(LogLevel.Info, $"still nowhere");
        LayerLog.Flush();
    }

    /// <summary>The layer writes to stderr only when asked to: a game's stderr is not the layer's.</summary>
    [Fact]
    public void Stderr_is_written_only_with_the_log_variable()
    {
        Skip();
        Dictionary<string, string?> environment = new() { ["XDG_STATE_HOME"] = _directory };
        LayerLog.Flush();

        LayerRuntime.Start(environment.GetValueOrDefault, "/games/Some Game/game.exe");
        Assert.False(LayerLog.WritesToStderr);
        Assert.True(LayerLog.WritesToFile);
        LayerLog.Flush();
        var banner = File.ReadAllLines(Path.Combine(_directory, "nv-hdr-vk", LayerLog.FileName));
        Assert.Equal(4, banner.Length);
        Assert.Contains("nv-hdr-vk ", banner[0], StringComparison.Ordinal);
        Assert.Contains(" in game.exe (no Steam app id)", banner[0], StringComparison.Ordinal);

        // The settings the game starts with, as name=value: the defaults here, with nothing saved and nothing set.
        Assert.Contains("settings: enabled=on peak_nits=1000 middle_grey=50 contrast=0 saturation=0 paper_white_nits=203 sdr_transfer=srgb compare=off", banner[1], StringComparison.Ordinal);
        Assert.True(LayerRuntime.Settings.Current.Value.Hdr.Enabled);
        Assert.Null(LayerRuntime.DumpPrefix);

        // With TrueHDR chosen: which table those settings are, where tables are kept, and what would build one.
        // Nothing here has a cache directory (no XDG_CACHE_HOME and no HOME) or an installed nvhdr.
        Assert.EndsWith("truehdr: table=truehdr-p1000-m50-c100-s100.tbl cache=none", banner[2], StringComparison.Ordinal);
        Assert.EndsWith("truehdr: builder=none", banner[3], StringComparison.Ordinal);
        Assert.Null(LayerRuntime.TableBuilder);

        foreach (var off in new[] { "0", "" })
        {
            environment[EnvironmentOverrides.LogVariable] = off;
            LayerRuntime.Start(environment.GetValueOrDefault, null);
            Assert.False(LayerLog.WritesToStderr);
        }

        environment[EnvironmentOverrides.LogVariable] = "1";
        LayerRuntime.Start(environment.GetValueOrDefault, null);
        Assert.True(LayerLog.WritesToStderr);

        // Not flushed while stderr is on: the lines waiting go to the file once the log is pointed back.
        LayerLog.Start(_directory, alsoStderr: false);
        Assert.False(LayerLog.WritesToStderr);
    }

    /// <summary>
    /// A Proton game on KDE is known by the file its process runs, Wine's loader, as KWin knows it: its middle grey and
    /// paper white follow kwinrc's reference white for Windows applications, and the log says so.
    /// </summary>
    [Fact]
    public void A_proton_game_on_kde_starts_with_the_middle_grey_and_paper_white_of_kwinrcs_reference()
    {
        Skip();
        var config = Path.Combine(_directory, "config");
        var system = Path.Combine(config, "system");
        Directory.CreateDirectory(system);
        File.WriteAllText(Path.Combine(config, "kwinrc"), "[Windows_HDR]\nMaxLuminance=800\nReference=500\n");

        // The system's configuration is an empty directory of the test's: the machine's own is not read.
        Dictionary<string, string?> environment = new()
        {
            ["XDG_STATE_HOME"] = _directory,
            ["XDG_CONFIG_HOME"] = config,
            ["XDG_CONFIG_DIRS"] = system,
            ["XDG_CURRENT_DESKTOP"] = "KDE",
        };
        const string Loader = "/proton/files/lib/wine/x86_64-unix/wine64-preloader";
        LayerLog.Flush();
        LayerRuntime.Start(environment.GetValueOrDefault, @"Z:\games\Game.exe", Loader);
        LayerLog.Flush();
        var log = File.ReadAllLines(Path.Combine(_directory, "nv-hdr-vk", LayerLog.FileName));
        Assert.Contains(log, l => l.Contains(" in Game.exe (no Steam app id), ", StringComparison.Ordinal));
        Assert.Contains(log, l => l.EndsWith("picture: KWin treats this program as a Windows application, taking its reference white to be 500 nits and its peak 800 (kwinrc [Windows_HDR]): middle grey and paper white follow it", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("paper_white_nits=500 ", StringComparison.Ordinal));
        Assert.Contains(log, l => l.EndsWith("truehdr: table=truehdr-p1000-m100-c100-s100.tbl cache=none", StringComparison.Ordinal));
        Assert.Equal(new PictureTreatment(true, 500f, 800f), LayerRuntime.Treatment);
        Assert.Equal((100, 500f), (LayerRuntime.Settings.Current.Value.Hdr.MiddleGrey, LayerRuntime.Settings.Current.Value.Hdr.PaperWhiteNits));

        // Told not to follow the display: the built-in ones.
        environment[EnvironmentOverrides.MatchDisplayVariable] = "0";
        LayerRuntime.Start(environment.GetValueOrDefault, @"Z:\games\Game.exe", Loader);
        Assert.Equal((HdrSettings.Default.MiddleGrey, HdrSettings.Default.PaperWhiteNits), (LayerRuntime.Settings.Current.Value.Hdr.MiddleGrey, LayerRuntime.Settings.Current.Value.Hdr.PaperWhiteNits));

        // The Windows program's path alone is not Wine's loader: a native game's numbers.
        environment[EnvironmentOverrides.MatchDisplayVariable] = null;
        LayerRuntime.Start(environment.GetValueOrDefault, @"Z:\games\Game.exe");
        Assert.Equal(PictureTreatment.Standard, LayerRuntime.Treatment);
        Assert.Equal(HdrSettings.Default.MiddleGrey, LayerRuntime.Settings.Current.Value.Hdr.MiddleGrey);
    }

    [Fact]
    public void The_test_collection_setting_is_read_at_start_and_is_off_without_it()
    {
        Skip();
        Dictionary<string, string?> environment = new() { ["XDG_STATE_HOME"] = _directory, [LayerRuntime.TestCollectEveryVariable] = "25" };
        LayerLog.Flush();
        LayerRuntime.Start(environment.GetValueOrDefault, null);
        Assert.Equal(25, LayerRuntime.TestCollectEvery);
        LayerLog.Flush();
        Assert.Contains(File.ReadAllLines(Path.Combine(_directory, "nv-hdr-vk", LayerLog.FileName)), l => l.Contains("forcing a garbage collection every 25 presents", StringComparison.Ordinal));

        foreach (var off in new[] { "0", "-3", "many", null })
        {
            environment[LayerRuntime.TestCollectEveryVariable] = off;
            LayerRuntime.Start(environment.GetValueOrDefault, null);
            Assert.Equal(0, LayerRuntime.TestCollectEvery);
        }
    }
}
