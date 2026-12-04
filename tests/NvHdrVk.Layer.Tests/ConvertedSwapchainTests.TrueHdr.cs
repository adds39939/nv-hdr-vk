using System.Globalization;
using System.Text.RegularExpressions;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// TrueHDR through the layer on a display: the game's frames looked up in a table. The table is a file
/// in a cache directory of the test's own. Most tests put one of made-up numbers there, so that they run without the
/// SDK and say exactly what they check: every pixel the layer writes is the entry of the table for the pixel the game
/// drew, to the bit. One test lets the real <c>nvhdr build-table</c> make the file, and needs the SDK for it.
/// </summary>
public partial class ConvertedSwapchainTests
{
    private const string DefaultTable = "truehdr-p1000-m50-c100-s100.tbl";

    [GeneratedRegex(@"swapchain (\d+): converted by TrueHDR from present (\d+)")]
    private static partial Regex TrueHdrFrom();

    /// <summary>A table nobody could mistake for another: every entry is a hash of its index and <paramref name="seed"/>, opaque.</summary>
    private static uint[] MadeUpTable(uint seed)
    {
        var table = new uint[TrueHdrTableFile.Entries];
        for (var i = 0; i < table.Length; i++)
        {
            var x = ((uint)i + (seed * 0x9E3779B9u)) * 2654435761u;
            x ^= x >> 15;
            x *= 0x2C1B3C6Du;
            x ^= x >> 12;
            table[i] = x | 0xC0000000u;
        }

        return table;
    }

    /// <summary>A cache of this test's own. Every test here begins with it, so here is where one without a desktop stops: before 64 MiB tables are made for nothing.</summary>
    private static string CacheHome()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "WAYLAND_DISPLAY is not set: HDR surfaces are Wayland's");
        var directory = Path.Combine(IsolatedSettings.Directory, "cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string TablePath(string cacheHome, in TrueHdrTableKey key) =>
        TrueHdrTableCache.PathFor(SettingsPaths.From(name => name == "XDG_CACHE_HOME" ? cacheHome : null, false), key)!;

    private static void WriteTable(string cacheHome, in TrueHdrTableKey key, uint[] table)
    {
        // Stamped with a file that is there and stays as it is, which is all the stamp is checked for.
        var stamp = TableSdkStamp.Of(typeof(ConvertedSwapchainTests).Assembly.Location, "made up for a test");
        Assert.NotNull(stamp);
        TrueHdrTableFile.Write(TablePath(cacheHome, key), key, stamp.Value, table);
    }

    /// <summary>How many pixels of the picture are not the table's entry for what the game stored there.</summary>
    private static int NotLookedUp(Dump dump, uint[] table, out string first)
    {
        var wrong = 0;
        first = "";
        for (var i = 0; i < dump.Source.Length; i++)
        {
            var stored = dump.Source[i];
            var want = table[dump.TableIndex(stored)] | 0xC0000000u;
            if (dump.Target[i] != want && wrong++ == 0)
            {
                first = $"swapchain {dump.Swapchain} present {dump.Present}, pixel {i % dump.Width},{i / dump.Width}: stored 0x{stored:X8}, written 0x{dump.Target[i]:X8}, the table says 0x{want:X8}";
            }
        }

        return wrong;
    }

    /// <summary>Every pixel is its entry, exactly: a table is looked up, nothing is computed and nothing is filtered.</summary>
    private static void AssertLookedUp(Dump dump, uint[] table)
    {
        var wrong = NotLookedUp(dump, table, out var first);
        Assert.True(wrong == 0, $"{wrong} of {dump.Source.Length} pixels are not the table's: {first}");
    }

    /// <summary>The present of each swapchain from which the log says TrueHDR converted it (the first time).</summary>
    private static Dictionary<int, int> TrueHdrSince(ProgramResult result)
    {
        var since = new Dictionary<int, int>();
        foreach (var line in TestHostTests.LayerLines(result))
        {
            if (TrueHdrFrom().Match(line) is { Success: true } match)
            {
                since.TryAdd(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
            }
        }

        return since;
    }

    private static string[] Warnings(ProgramResult result) =>
        [.. TestHostTests.LayerLines(result).Where(l => (l.Contains(" warn ", StringComparison.Ordinal) || l.Contains(" error ", StringComparison.Ordinal)) && !l.Contains("(a test setting)", StringComparison.Ordinal) && !l.Contains("(a debugging setting)", StringComparison.Ordinal))];

    [Theory]
    [InlineData("bgra8-srgb")]
    [InlineData("bgra8-unorm")]
    [InlineData("rgba8-srgb")]
    [InlineData("rgba8-unorm")]
    [InlineData("rgb10")] // Ten bits: each pixel is the entry of the nearest 8-bit colour.
    [InlineData("bgr10")]
    public void With_a_table_in_the_cache_every_pixel_the_display_gets_is_its_entry(string format)
    {
        var (directory, cache, table) = (DumpDirectory(), CacheHome(), MadeUpTable(1));
        WriteTable(cache, TrueHdrTableKey.Of(HdrSettings.Default), table);
        var result = RunConverting(
            ["--frames", "300", "--format", format, "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "1,250,290"), ("XDG_CACHE_HOME", cache)));
        var lines = TestHostTests.LayerLines(result);
        Assert.Contains(lines, l => l.Contains($"TrueHDR table {DefaultTable} read from the cache in ", StringComparison.Ordinal));

        // The game is not kept waiting for the table: its first frames are the shader's, and from the present the log
        // names every frame is the table's.
        var since = Assert.Single(TrueHdrSince(result)).Value;
        Assert.InRange(since, 2, 250);
        var dumps = ReadDumps(directory);
        Assert.Equal([1, 250, 290], dumps.Select(d => d.Present));
        AssertConverted(dumps[0], HdrSettings.Default);
        AssertLookedUp(dumps[1], table);
        AssertLookedUp(dumps[2], table);
        Assert.False(dumps[1].Source.AsSpan().SequenceEqual(dumps[2].Source));

        var layer = LayerValues(result);
        Assert.Equal((1L, 0L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.Equal(300, ProgramResult.Number(layer, "converted_presents"));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>The hot path: a present looked up in the table allocates nothing, waits for nothing, and costs the game's thread what a shader present does.</summary>
    [Fact]
    public void Presents_looked_up_in_a_table_allocate_nothing_and_wait_for_nothing()
    {
        var cache = CacheHome();
        WriteTable(cache, TrueHdrTableKey.Of(HdrSettings.Default), MadeUpTable(2));

        // No dump here: writing one allocates. That these frames are the table's is the log's word, and the tests beside this one's proof.
        var result = RunConverting(["--frames", "6000", "--present-mode", "immediate", "--validate"], With(("XDG_CACHE_HOME", cache)));
        var layer = LayerValues(result);
        Assert.Equal(6000, ProgramResult.Number(layer, "converted_presents"));
        Assert.True(
            layer.GetValueOrDefault("truehdr_tables") == "1" && layer.GetValueOrDefault("truehdr_failures") == "0",
            string.Join('\n', TestHostTests.LayerLines(result).Where(l => l.Contains("truehdr", StringComparison.OrdinalIgnoreCase))) + "\n" + result.Output);
        Assert.InRange(Assert.Single(TrueHdrSince(result)).Value, PresentStats.WarmUpPresents + 1, 5000);
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));

        // The table arrives in the middle of the measured presents: asking for it, submitting its upload and switching to it are in these numbers.
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.InRange(ProgramResult.Number(layer, "converted_ns_p50"), 1, 200_000);
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Assert.Contains(TestHostTests.LayerLines(result), l => l.Contains("instance 1 destroyed (0 live)", StringComparison.Ordinal));
        Directory.Delete(cache, recursive: true);
    }

    [Fact]
    public void Two_swapchains_presented_together_are_both_looked_up_in_the_one_table()
    {
        var (directory, cache, table) = (DumpDirectory(), CacheHome(), MadeUpTable(3));
        WriteTable(cache, TrueHdrTableKey.Of(HdrSettings.Default), table);
        var result = RunConverting(
            ["--frames", "300", "--twin", "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "280"), ("XDG_CACHE_HOME", cache)));
        var layer = LayerValues(result);
        Assert.Equal(2, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(1, ProgramResult.Number(layer, "truehdr_tables"));
        Assert.Equal([1, 2], TrueHdrSince(result).Keys.Order());

        var dumps = ReadDumps(directory);
        Assert.Equal([1, 2], dumps.Select(d => d.Swapchain));
        Assert.All(dumps, dump => AssertLookedUp(dump, table));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>Swapchain after swapchain, each taking up the table at its first present: nothing is uploaded twice and nothing is left behind.</summary>
    [Fact]
    public void A_storm_of_resizes_and_recreations_with_a_table_loses_no_frame_and_leaves_nothing_behind()
    {
        var (directory, cache, table) = (DumpDirectory(), CacheHome(), MadeUpTable(4));
        WriteTable(cache, TrueHdrTableKey.Of(HdrSettings.Default), table);
        var result = RunConverting(
            ["--frames", "2400", "--present-mode", "immediate", "--resize-every", "23", "--recreate-every", "17", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "9"), ("XDG_CACHE_HOME", cache)),
            timeoutSeconds: 300);
        var host = ProgramResult.Values(result.Output);
        var layer = LayerValues(result);
        var swapchains = ProgramResult.Number(host, "swapchains");
        Assert.True(swapchains > 150, result.Output);
        Assert.Equal(swapchains, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal((1L, 0L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));

        // As many dumps as a process writes, one of each of the first swapchains. Until the table is on the GPU a
        // swapchain's frames are the shader's; from then on every new swapchain is the table's from its first frame.
        var dumps = ReadDumps(directory).OrderBy(d => d.Swapchain).ToList();
        Assert.True(dumps.Count >= 40, $"{dumps.Count} dumps");
        var shaders = dumps.TakeWhile(d => NotLookedUp(d, table, out _) != 0).ToList();
        Assert.True(dumps.Count - shaders.Count >= 8, $"{dumps.Count - shaders.Count} of {dumps.Count} dumps are the table's");
        Assert.All(shaders, d => AssertConverted(d, HdrSettings.Default));
        Assert.All(dumps.Skip(shaders.Count), d => AssertLookedUp(d, table));

        // The log says which converter a swapchain has for the first few swapchains only: one line for each of
        // hundreds fills the log's buffer, and what is said at the end of the run is then lost.
        Assert.InRange(TrueHdrSince(result).Count, 0, 4);
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>
    /// The settings changing while the game runs, as the menu will change them (here the layer's test setting does):
    /// TrueHDR, TrueHDR with more saturation, the shader, TrueHDR with more contrast, and round again. Each stretch
    /// ends with the picture its settings ask for, and validation has nothing to say about how the layer got there.
    /// </summary>
    [Fact]
    public void Settings_changed_while_the_game_runs_change_the_table_and_the_converter()
    {
        var (directory, cache) = (DumpDirectory(), CacheHome());
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var (plain, saturated, contrasted) = (MadeUpTable(5), MadeUpTable(6), MadeUpTable(7));
        WriteTable(cache, key, plain);
        WriteTable(cache, key with { Saturation = key.Saturation + 25 }, saturated);
        WriteTable(cache, key with { Contrast = key.Contrast + 25 }, contrasted);

        var result = RunConverting(
            // The settings change after presents 110, 220, 330 and 440; the game ends before the fifth change.
            ["--frames", "548", "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(
                ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "105,215,325,435,545"),
                ("XDG_CACHE_HOME", cache), (LayerRuntime.TestCycleEveryVariable, "110")));
        var dumps = ReadDumps(directory);
        Assert.Equal([105, 215, 325, 435, 545], dumps.Select(d => d.Present));
        AssertLookedUp(dumps[0], plain);
        AssertLookedUp(dumps[1], saturated);
        AssertConverted(dumps[2], HdrSettings.Default with { Enabled = false });
        AssertLookedUp(dumps[3], contrasted);
        AssertLookedUp(dumps[4], plain);

        var layer = LayerValues(result);
        Assert.Equal((4L, 0L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.Equal(548, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Assert.Contains(TestHostTests.LayerLines(result), l => l.Contains("instance 1 destroyed (0 live)", StringComparison.Ordinal));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    [Fact]
    public void Without_a_table_or_a_builder_the_shader_converts_every_frame_and_the_log_says_why()
    {
        var (directory, cache) = (DumpDirectory(), CacheHome());
        var result = RunConverting(
            ["--frames", "200", "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "2,190"), ("XDG_CACHE_HOME", cache)));
        Assert.All(ReadDumps(directory), dump => AssertConverted(dump, HdrSettings.Default));
        var layer = LayerValues(result);
        Assert.Equal((0L, 1L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.Equal(200, ProgramResult.Number(layer, "converted_presents"));
        var warnings = Warnings(result);
        Assert.Equal(2, warnings.Length);
        Assert.EndsWith($"no TrueHDR table for {DefaultTable}: SDR is shown inside HDR instead", warnings[0], StringComparison.Ordinal);
        Assert.Contains("is not in the cache (Missing", warnings[1], StringComparison.Ordinal);
        Assert.Contains(TestHostTests.LayerLines(result), l => l.EndsWith("truehdr: builder=none", StringComparison.Ordinal));
        Assert.Empty(OwnValidationMessages(result));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>
    /// The builder as the layer sees it: a program that is started, not waited for, and leaves a file. A script stands
    /// in for it here (it takes its time and then copies a table made beforehand), so this runs without the SDK; what
    /// is real is everything of the layer's: the thread, the start of the process from inside a game, the wait.
    /// </summary>
    [Fact]
    public void A_table_that_has_to_be_built_arrives_while_the_game_runs_and_the_frames_before_it_are_the_shaders()
    {
        var (directory, cache, table) = (DumpDirectory(), CacheHome(), MadeUpTable(8));
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var elsewhere = CacheHome();
        WriteTable(elsewhere, key, table);
        var builder = Path.Combine(cache, "stand-in-builder.sh");
        File.WriteAllText(
            builder,
            $"#!/bin/sh\nout=\nwhile [ $# -gt 0 ]; do if [ \"$1\" = \"--out\" ]; then out=$2; fi; shift; done\nsleep 0.4\nmkdir -p \"$(dirname \"$out\")\"\ncp '{TablePath(elsewhere, key)}' \"$out.part\" && mv \"$out.part\" \"$out\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(builder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var result = RunConverting(
            ["--seconds", "4", "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(
                ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "2,20"),
                ("XDG_CACHE_HOME", cache), (LayerRuntime.TableBuilderVariable, builder)));
        var lines = TestHostTests.LayerLines(result);
        Assert.Contains(lines, l => l.Contains($"TrueHDR table {DefaultTable} is not in the cache (Missing", StringComparison.Ordinal) && l.EndsWith("building it; SDR is shown inside HDR until it is ready", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.EndsWith($"the builder is {builder}", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains($"TrueHDR table {DefaultTable} built in ", StringComparison.Ordinal));

        // Not before the settle time and the builder's own time; and the frames until then were converted all the same.
        var since = Assert.Single(TrueHdrSince(result)).Value;
        Assert.True(since > 20, $"TrueHDR from present {since}");
        Assert.All(ReadDumps(directory), dump => AssertConverted(dump, HdrSettings.Default));
        var layer = LayerValues(result);
        Assert.Equal((1L, 0L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.InRange(ProgramResult.Number(layer, "truehdr_ready_ms"), 600, 3500);
        Assert.True(File.Exists(TablePath(cache, key)));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
        Directory.Delete(elsewhere, recursive: true);
    }

    /// <summary>A builder that never finishes costs the game nothing but the table: the frames go on, and the log says what was waited for.</summary>
    [Fact]
    public void A_builder_that_hangs_is_given_up_on_and_the_game_never_notices()
    {
        var cache = CacheHome();
        var builder = Path.Combine(cache, "hangs.sh");
        File.WriteAllText(builder, "#!/bin/sh\nsleep 20\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(builder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var result = RunConverting(
            ["--seconds", "3", "--size", "640x360", "--present-mode", "fifo", "--validate"],
            With(("XDG_CACHE_HOME", cache), (LayerRuntime.TableBuilderVariable, builder), (LayerRuntime.TestBuilderTimeoutVariable, "700")));
        var layer = LayerValues(result);
        Assert.Equal((0L, 1L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.Equal(ProgramResult.Number(ProgramResult.Values(result.Output), "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        var warnings = Warnings(result);
        Assert.Equal(2, warnings.Length);
        Assert.EndsWith("the builder had not finished after 700 ms", warnings[1], StringComparison.Ordinal);
        Assert.Empty(OwnValidationMessages(result));
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>
    /// The whole of it with nothing made up: no table in the cache, the real <c>nvhdr build-table</c> started by the
    /// layer from inside the game, the SDK building the table in a process of its own, and the game's frames looked up
    /// in what it wrote. A second game then finds the table in the cache. Needs the SDK and the published nvhdr.
    /// </summary>
    [Fact]
    [Trait("Category", "Sdk")]
    public void The_real_builder_builds_the_table_for_a_running_game_and_the_next_game_finds_it_in_the_cache()
    {
        var nvhdr = Path.Combine(Artifacts.RepositoryRoot, "artifacts", "publish", "NvHdrVk.Cli", "release_linux-x64", "nvhdr");
        Assert.SkipUnless(File.Exists(nvhdr), "nvhdr is not published: dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64");
        var sdk = Path.Combine(Artifacts.RepositoryRoot, "lib");
        Assert.SkipUnless(File.Exists(Path.Combine(sdk, "VideoFX", "lib", "libVideoFX.so")), "the TrueHDR SDK is not in lib/ (docs/sdk-setup.md)");

        var (directory, cache) = (DumpDirectory(), CacheHome());
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var variables = With(
            ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "2"),
            ("XDG_CACHE_HOME", cache), (LayerRuntime.TableBuilderVariable, nvhdr), ("NV_HDR_VK_SDK", sdk));
        var first = RunConverting(["--seconds", "12", "--size", "640x360", "--present-mode", "fifo", "--validate"], variables);
        var lines = TestHostTests.LayerLines(first);
        Assert.Contains(lines, l => l.Contains($"TrueHDR table {DefaultTable} built in ", StringComparison.Ordinal));
        Assert.Empty(Warnings(first));
        Assert.Equal(1, ProgramResult.Number(LayerValues(first), "truehdr_tables"));
        Assert.Empty(OwnValidationMessages(first));

        // What the builder wrote is a table the reader accepts, and it is what the second game's frames are looked up in.
        var table = new uint[TrueHdrTableFile.Entries];
        var status = TrueHdrTableFile.Read(TablePath(cache, key), key, System.Runtime.InteropServices.MemoryMarshal.AsBytes(table.AsSpan()), out var detail);
        Assert.True(status == TableFileStatus.Ok, $"{status}: {detail}");
        Directory.Delete(directory, recursive: true);

        directory = DumpDirectory();
        variables["NV_HDR_VK_DUMP_FRAME"] = Path.Combine(directory, "x-");
        variables["NV_HDR_VK_DUMP_FRAME_AT"] = "280";
        variables[LayerRuntime.TableBuilderVariable] = Path.Combine(cache, "not-needed");
        var second = RunConverting(["--frames", "300", "--size", "640x360", "--present-mode", "fifo", "--validate"], variables);
        Assert.Contains(TestHostTests.LayerLines(second), l => l.Contains($"TrueHDR table {DefaultTable} read from the cache in ", StringComparison.Ordinal));
        AssertLookedUp(Assert.Single(ReadDumps(directory)), table);
        Assert.Empty(Warnings(second));
        Assert.Empty(OwnValidationMessages(second));
        Directory.Delete(directory, recursive: true);
        Directory.Delete(cache, recursive: true);
    }

    /// <summary>
    /// The long run: ten minutes of presents looked up in a table under the validation layer, with a resize now
    /// and then. Only with <c>NV_HDR_VK_TEST_LONG=1</c>.
    /// </summary>
    [Fact]
    [Trait("Category", "Long")]
    public void Ten_minutes_of_frames_looked_up_in_a_table_without_a_collection_or_a_word_from_validation()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_LONG") == "1", "a ten-minute run: set NV_HDR_VK_TEST_LONG=1 to include it");
        var (cache, table) = (CacheHome(), MadeUpTable(9));
        WriteTable(cache, TrueHdrTableKey.Of(HdrSettings.Default), table);
        var result = RunConverting(
            ["--seconds", "600", "--present-mode", "mailbox", "--resize-every", "20000", "--validate"],
            With(("XDG_CACHE_HOME", cache)),
            timeoutSeconds: 700);
        var host = ProgramResult.Values(result.Output);
        var layer = LayerValues(result);

        // For the record of the run: what the layer counted.
        foreach (var line in TestHostTests.LayerLines(result).Where(l => l.Contains(" destroyed: ", StringComparison.Ordinal)))
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line[line.IndexOf(" destroyed: ", StringComparison.Ordinal)..].Trim());
        }

        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(ProgramResult.Number(layer, "swapchains"), ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal((1L, 0L), (ProgramResult.Number(layer, "truehdr_tables"), ProgramResult.Number(layer, "truehdr_failures")));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Empty(Warnings(result));
        Directory.Delete(cache, recursive: true);
    }
}
