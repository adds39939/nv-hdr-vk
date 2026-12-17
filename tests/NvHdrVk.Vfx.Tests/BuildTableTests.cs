using System.Diagnostics;
using System.Runtime.InteropServices;
using NvHdrVk.Cli;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vfx.Tests.Support;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// <c>nvhdr build-table</c> with the real SDK on the GPU: in this process where one builder is enough, and as the
/// program itself (the build's <c>nvhdr</c>, beside these tests) where what matters is processes: a builder that is
/// started and left, builders racing, a builder whose SDK does not load, a builder nobody listens to. One of those
/// needs the published program (see <see cref="Published"/>). What the command does before it needs an SDK is tested
/// in NvHdrVk.Core.Tests.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public class BuildTableTests
{
    private static readonly TrueHdrTableKey DefaultKey = TrueHdrTableKey.Of(HdrSettings.Default);
    private static readonly TrueHdrTableKey OtherKey = new(650, 30, 40, 60);

    /// <summary>The program as this build made it: a launcher beside the tests, with nvhdr.dll.</summary>
    private static string Program => Path.Combine(AppContext.BaseDirectory, "nvhdr");

    /// <summary>
    /// The program as it is released, compiled ahead of time. The runtime of .NET 11 does not start at all with
    /// standard input closed ("Failed to create CoreCLR, HRESULT: 0x8007FF07"), so <see cref="Program"/> cannot show
    /// what nvhdr does then; this one has no such runtime to start.
    /// </summary>
    private static string Published => Path.Combine(Hardware.RepositoryRoot, "artifacts", "publish", "NvHdrVk.Cli", "release_linux-x64", "nvhdr");

    private static string NewDirectory()
    {
        var directory = Path.Combine(IsolatedSettings.Directory, "build-table", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string[] Arguments(in TrueHdrTableKey key, string path, params string[] more) => [.. BuildTableCommand.Arguments(key, path), .. more];

    private static string[] Names(string directory) => [.. Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    /// <summary>The command in this process, with the test process's environment (its directories are temporary ones).</summary>
    private static (int Exit, string Out, string Error) RunHere(params string[] args) => RunHere(null, args);

    /// <summary><see cref="RunHere(string[])"/> with the cache's home at <paramref name="cacheHome"/>, when one is given.</summary>
    private static (int Exit, string Out, string Error) RunHere(string? cacheHome, string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = CommandDispatcher.Run(args, new CliHost
        {
            Out = output,
            Error = error,
            Environment = name => name == "XDG_CACHE_HOME" && cacheHome is not null ? cacheHome : Environment.GetEnvironmentVariable(name),
            System = new RealSystemProbe(),
            BaseDirectory = AppContext.BaseDirectory,
        });
        return (exit, output.ToString().ReplaceLineEndings("\n"), error.ToString().ReplaceLineEndings("\n"));
    }

    /// <param name="StreamsClosedUtc">When the last holder of the program's standard output and error had let go of them.</param>
    private sealed record Ran(int Exit, string Out, string Error, DateTime ExitedUtc, DateTime StreamsClosedUtc);

    /// <summary>The settings a program started by these tests finds the SDK with: the one the tests themselves use.</summary>
    private static ProcessStartInfo Start(string file, IEnumerable<string> arguments, string? sdk = null)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["NV_HDR_VK_SDK"] = sdk ?? Hardware.Sdk!.CoreDirectory;
        return start;
    }

    /// <summary>Runs the program itself to its end. Its streams are read to their ends too: whoever still holds them open holds this up.</summary>
    private static Ran RunProgram(string[] arguments, string? sdk = null)
    {
        using var process = Process.Start(Start(Program, arguments, sdk))!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"nvhdr {string.Join(' ', arguments)} was still running after 120 s");
        }

        Assert.True(Task.WaitAll([output, error], TimeSpan.FromSeconds(30)), "the program has exited and something still holds its standard streams open");
        var closed = DateTime.UtcNow;
        return new Ran(process.ExitCode, output.Result.ReplaceLineEndings("\n"), error.Result.ReplaceLineEndings("\n"), process.ExitTime.ToUniversalTime(), closed);
    }

    /// <summary>
    /// A directory that passes for an SDK until it is loaded: every file the search and the first checks ask for is
    /// there, and none of them is a library.
    /// </summary>
    private static string BrokenSdk()
    {
        var directory = Path.Combine(NewDirectory(), "sdk");
        string[] files =
        [
            .. new[] { "libVideoFX.so", "libVideoFXLocal.so", "libNVCVImage.so", "libnvngxruntime.so" }.Select(f => Path.Combine("VideoFX", "lib", f)),
            Path.Combine("VideoFX", "external", "cuda", "lib", "libcudart.so.12"),
            Path.Combine("nvvfxtruehdr", "lib", "libnvVFXTrueHDR.so"),
        ];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, file))!);
            File.WriteAllText(Path.Combine(directory, file), "not a library");
        }

        return directory;
    }

    private static uint[] Expected(in TrueHdrTableKey key)
    {
        using var context = CudaContext.RetainPrimary();
        var table = new uint[TrueHdrTable.Entries];
        TrueHdrTable.Build(context, key.ApplyTo(HdrSettings.Default), table);
        return table;
    }

    /// <summary>Reads a table file the way the layer will: into memory that is not the runtime's, and compares every word.</summary>
    private static unsafe void AssertHolds(string path, in TrueHdrTableKey key, uint[] expected)
    {
        var memory = NativeMemory.Alloc(TrueHdrTableFile.DataBytes);
        try
        {
            var destination = new Span<byte>(memory, TrueHdrTableFile.DataBytes);
            var status = TrueHdrTableFile.Read(path, key, destination, out var detail);
            Assert.True(status == TableFileStatus.Ok, $"{status}: {detail}");
            var words = MemoryMarshal.Cast<byte, uint>(destination);
            var differing = 0;
            var first = -1;
            for (var i = 0; i < words.Length; i++)
            {
                if (words[i] != expected[i])
                {
                    differing++;
                    first = first < 0 ? i : first;
                }
            }

            Assert.True(differing == 0, differing == 0 ? "" : $"{differing} entries of the file are not what TrueHDR gives; the first is entry {first:x6}: file {words[first]:x8}, TrueHDR {expected[first]:x8}");
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    public static TheoryData<int, int, int, int> Keys => new()
    {
        { 1000, 50, 0, 0 },
        { 650, 30, 40, 60 },
    };

    [Theory]
    [MemberData(nameof(Keys))]
    public void The_file_built_holds_what_truehdr_gives_for_those_values_word_for_word(int peak, int grey, int contrast, int saturation)
    {
        Hardware.Need();
        var key = new TrueHdrTableKey(peak, grey, contrast, saturation);

        // The cache itself, as the layer names the file: only there does the builder tidy up after itself.
        var cacheHome = NewDirectory();
        var directory = Path.Combine(cacheHome, "nv-hdr-vk", "tables");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, key.FileName);

        // A record of an earlier failure, and more old tables than the cache keeps.
        TrueHdrTableFile.WriteFailure(path, "an earlier failure");
        for (var i = 0; i < 9; i++)
        {
            var old = Path.Combine(directory, new TrueHdrTableKey(400 + i, 10, -100, -100).FileName);
            File.WriteAllText(old, "old");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1 - i));
        }

        var (exit, output, error) = RunHere(cacheHome, Arguments(key, path));
        Assert.True(exit == 0, error);
        Assert.Equal("", error);
        Assert.Matches($@"^Built {System.Text.RegularExpressions.Regex.Escape(path)}: TrueHDR's table for peak {peak}, middle grey {grey}, contrast {contrast}, saturation {saturation}, with SDK {VfxSdk.Version} on .+, in \d+ ms\n$", output);

        AssertHolds(path, key, Expected(key));
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out var fileKey, out var sdk, out _));
        Assert.Equal(key, fileKey);
        Assert.Equal(Hardware.Sdk!.FeatureLibrary, sdk.LibraryPath);
        Assert.Equal(VfxSdk.Version, sdk.Version);
        Assert.Equal(TableSdkStamp.Of(Hardware.Sdk.FeatureLibrary, VfxSdk.Version!), sdk);

        // The failure's record is gone, and of the old tables the newest seven are left with the new one.
        Assert.Null(TrueHdrTableFile.ReadFailure(path));
        var names = Names(directory);
        Assert.Equal(TrueHdrTableCache.MaxTables, names.Count(n => n.EndsWith(".tbl", StringComparison.Ordinal)));
        Assert.Contains(key.FileName, names);
        Assert.DoesNotContain(new TrueHdrTableKey(407, 10, -100, -100).FileName, names);
        Assert.DoesNotContain(new TrueHdrTableKey(408, 10, -100, -100).FileName, names);
        Assert.DoesNotContain(names, n => n.EndsWith(".tmp", StringComparison.Ordinal) || n.EndsWith(".failed", StringComparison.Ordinal));

        // Asked again, there is nothing to do.
        var written = File.GetLastWriteTimeUtc(path);
        (exit, output, error) = RunHere(cacheHome, Arguments(key, path));
        Assert.True(exit == 0, error);
        Assert.Equal($"{path} already holds TrueHDR's table for {key}\n", output);
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
    }

    /// <summary>
    /// A table can be asked for anywhere. Outside the cache the directory is not the builder's to tidy: other tables
    /// there, and other programs' old temporary files, are left exactly as they were.
    /// </summary>
    [Fact]
    public void A_table_built_outside_the_cache_leaves_everything_else_in_its_directory_alone()
    {
        Hardware.Need();
        var directory = NewDirectory();
        var path = Path.Combine(directory, DefaultKey.FileName);
        for (var i = 0; i < 9; i++)
        {
            File.WriteAllText(Path.Combine(directory, new TrueHdrTableKey(400 + i, 10, -100, -100).FileName), "somebody's");
        }

        File.WriteAllText(Path.Combine(directory, "report.tmp"), "somebody's");
        File.WriteAllText(Path.Combine(directory, "other.tbl.failed"), "somebody's");
        File.WriteAllText(Path.Combine(directory, "other.tbl.lock"), "somebody's");
        foreach (var file in Directory.GetFiles(directory))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        }

        var before = Names(directory);
        var (exit, _, error) = RunHere(Arguments(DefaultKey, path));
        Assert.True(exit == 0, error);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, DefaultKey, out _));
        Assert.Equal([.. before.Append(DefaultKey.FileName).Append(DefaultKey.FileName + ".lock").Order(StringComparer.Ordinal)], Names(directory));
    }

    /// <summary>
    /// A table carries the stamp of the library that built it. Here that is a copy of the SDK's library (the SDK's own
    /// files are not to be touched): while the copy is as it was the table is taken as it is, and once the copy's
    /// time changes the table is stale and the builder makes it again, with the SDK it finds now.
    /// </summary>
    [Fact]
    public void A_table_is_stale_once_the_library_it_was_built_with_changes_and_is_then_built_again()
    {
        Hardware.Need();
        var directory = NewDirectory();
        var path = Path.Combine(directory, DefaultKey.FileName);
        var library = Path.Combine(directory, "libnvVFXTrueHDR.so");
        File.Copy(Hardware.Sdk!.FeatureLibrary, library);
        var stamp = TableSdkStamp.Of(library, "0.0.1")!.Value;

        // Not TrueHDR's table: a builder that left it alone is told from one that built it again by what it holds.
        var made = new uint[TrueHdrTable.Entries];
        Array.Fill(made, 0xC000_0000u);
        TrueHdrTableFile.Write(path, DefaultKey, stamp, made);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, DefaultKey, out _));

        var (exit, output, error) = RunHere(Arguments(DefaultKey, path));
        Assert.True(exit == 0, error);
        Assert.StartsWith($"{path} already holds ", output, StringComparison.Ordinal);
        AssertHolds(path, DefaultKey, made);

        File.SetLastWriteTimeUtc(library, File.GetLastWriteTimeUtc(library).AddSeconds(1));
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.Verify(path, DefaultKey, out var detail));
        Assert.Equal($"the SDK library it was built with ({library}) has changed or is gone", detail);
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out _, out var sdk, out _));
        Assert.Equal("0.0.1", sdk.Version);

        (exit, output, error) = RunHere(Arguments(DefaultKey, path));
        Assert.True(exit == 0, error);
        Assert.StartsWith($"Built {path}: ", output, StringComparison.Ordinal);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out sdk, out _));
        Assert.Equal(Hardware.Sdk.FeatureLibrary, sdk.LibraryPath);
        AssertHolds(path, DefaultKey, Expected(DefaultKey));
    }

    /// <summary>
    /// The program on its own, as the layer's detached builder runs it. With a table there it has nothing to load:
    /// shown by giving it an SDK that cannot be loaded. Without one, that SDK is a failure with a reason, an exit code
    /// and no table; and the next build that works clears the reason away.
    /// </summary>
    [Fact]
    public void The_program_builds_a_table_takes_one_that_is_there_without_an_sdk_and_says_why_when_it_cannot()
    {
        Hardware.Need();
        var directory = NewDirectory();
        var path = Path.Combine(directory, DefaultKey.FileName);
        var broken = BrokenSdk();

        var ran = RunProgram(Arguments(DefaultKey, path));
        Assert.True(ran.Exit == 0, ran.Error);
        Assert.Equal("", ran.Error);
        Assert.StartsWith($"Built {path}: TrueHDR's table for peak 1000, middle grey 50, contrast 0, saturation 0, with SDK ", ran.Out, StringComparison.Ordinal);
        AssertHolds(path, DefaultKey, Expected(DefaultKey));
        Assert.Equal([DefaultKey.FileName, DefaultKey.FileName + ".lock"], Names(directory));

        // There already: an SDK that would not load is never tried.
        var started = Stopwatch.GetTimestamp();
        ran = RunProgram(Arguments(DefaultKey, path), sdk: broken);
        var took = Stopwatch.GetElapsedTime(started);
        Assert.True(ran.Exit == 0, ran.Error);
        Assert.Equal(($"{path} already holds TrueHDR's table for {DefaultKey}\n", ""), (ran.Out, ran.Error));
        Assert.True(took < TimeSpan.FromSeconds(5), $"taking a table that is there took {took.TotalMilliseconds:F0} ms");

        // Another table, with that SDK: it fails where it loads, and says so in every place it can.
        var other = Path.Combine(directory, OtherKey.FileName);
        ran = RunProgram(Arguments(OtherKey, other), sdk: broken);
        Assert.Equal(BuildTableCommand.ExitSdkFailed, ran.Exit);
        Assert.Equal("", ran.Out);
        Assert.StartsWith("nvhdr: cannot load the VFX SDK from ", ran.Error, StringComparison.Ordinal);
        Assert.Equal(1, ran.Error.Count(c => c == '\n'));
        Assert.Equal(ran.Error, $"nvhdr: {TrueHdrTableFile.ReadFailure(other)}\n");
        Assert.False(File.Exists(other));
        Assert.Equal([DefaultKey.FileName, DefaultKey.FileName + ".lock", OtherKey.FileName + ".failed", OtherKey.FileName + ".lock"], Names(directory));

        // With the SDK that works, the same table is built and the reason is cleared away.
        ran = RunProgram(Arguments(OtherKey, other));
        Assert.True(ran.Exit == 0, ran.Error);
        Assert.Null(TrueHdrTableFile.ReadFailure(other));
        AssertHolds(other, OtherKey, Expected(OtherKey));
        Assert.Equal([DefaultKey.FileName, DefaultKey.FileName + ".lock", OtherKey.FileName, OtherKey.FileName + ".lock"], Names(directory));
    }

    /// <summary>
    /// What the layer does from inside a game: start the program with <c>--detach</c> and get it back at once. The
    /// table is built by another process, which holds none of the caller's streams (they reach their end when the
    /// first process exits) and is finished only later.
    /// </summary>
    [Fact]
    public void With_detach_the_program_returns_at_once_and_the_table_appears_afterwards()
    {
        Hardware.Need();
        var directory = NewDirectory();
        var path = Path.Combine(directory, DefaultKey.FileName);

        var started = Stopwatch.GetTimestamp();
        var ran = RunProgram(Arguments(DefaultKey, path, "--detach"));
        var returned = Stopwatch.GetElapsedTime(started);
        Assert.True(ran.Exit == 0, ran.Error);
        Assert.Equal(("", ""), (ran.Out, ran.Error));

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (TrueHdrTableFile.ReadHeader(path, out _, out _, out _) != TableFileStatus.Ok && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        var appeared = Stopwatch.GetElapsedTime(started);
        AssertHolds(path, DefaultKey, Expected(DefaultKey));
        Assert.Null(TrueHdrTableFile.ReadFailure(path));

        // The first process was gone before the table's data was written: it did not wait for the build. And its
        // streams had reached their end by then: the process that was still building held neither.
        var written = File.GetLastWriteTimeUtc(path);
        Assert.True(ran.ExitedUtc < written, $"the program exited at {ran.ExitedUtc:HH:mm:ss.fff} and the table was written at {written:HH:mm:ss.fff}");
        Assert.True(ran.StreamsClosedUtc < written, $"the program's streams were let go of at {ran.StreamsClosedUtc:HH:mm:ss.fff} and the table was written at {written:HH:mm:ss.fff}");
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"nvhdr build-table --detach (the build's own, not the published program): returned after {returned.TotalMilliseconds:F0} ms, table there after {appeared.TotalMilliseconds:F0} ms"));

        // A detached builder that fails has nobody to tell but the file.
        var other = Path.Combine(directory, OtherKey.FileName);
        ran = RunProgram(Arguments(OtherKey, other, "--detach"), sdk: BrokenSdk());
        Assert.Equal((0, "", ""), (ran.Exit, ran.Out, ran.Error));
        deadline = DateTime.UtcNow.AddSeconds(60);
        while (TrueHdrTableFile.ReadFailure(other) is null && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.StartsWith("cannot load the VFX SDK from ", TrueHdrTableFile.ReadFailure(other), StringComparison.Ordinal);
        Assert.False(File.Exists(other));
    }

    /// <summary>Two games started together, or two swapchains of one: several builders for one table, and one build.</summary>
    [Fact]
    public async Task Builders_of_the_same_table_at_once_leave_one_good_table_and_only_one_of_them_builds_it()
    {
        Hardware.Need();
        var directory = NewDirectory();
        var path = Path.Combine(directory, OtherKey.FileName);
        var builders = Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunProgram(Arguments(OtherKey, path)), TestContext.Current.CancellationToken));
        var results = await Task.WhenAll(builders).WaitAsync(TimeSpan.FromSeconds(180), TestContext.Current.CancellationToken);
        Assert.All(results, r => Assert.True(r.Exit == 0 && r.Error.Length == 0, $"exit {r.Exit}: {r.Error}"));
        Assert.Single(results, r => r.Out.StartsWith($"Built {path}: ", StringComparison.Ordinal));
        Assert.Equal(3, results.Count(r => r.Out == $"{path} already holds TrueHDR's table for {OtherKey}\n"));
        AssertHolds(path, OtherKey, Expected(OtherKey));
        Assert.Equal([OtherKey.FileName, OtherKey.FileName + ".lock"], Names(directory));
    }

    /// <summary>
    /// A builder nobody listens to: started with its standard streams closed (the next files it opens would get
    /// their numbers). It reports through the files all the same, and nothing it meant for a stream ends up in one of
    /// them.
    /// </summary>
    [Fact]
    public void A_builder_with_closed_standard_streams_still_leaves_the_table_or_the_reason()
    {
        Hardware.Need();
        Assert.SkipUnless(File.Exists("/bin/sh"), "the streams are closed by a shell");
        Assert.SkipUnless(File.Exists(Published), "nvhdr is not published: dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64");
        var directory = NewDirectory();
        var path = Path.Combine(directory, DefaultKey.FileName);
        const string Closed = "exec \"$0\" \"$@\" <&- >&- 2>&-";

        using (var process = Process.Start(Start("/bin/sh", ["-c", Closed, Published, .. Arguments(DefaultKey, path)]))!)
        {
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(120)));
            Assert.Equal(0, process.ExitCode);
        }

        AssertHolds(path, DefaultKey, Expected(DefaultKey));
        Assert.Matches(@"^\d+\n$", File.ReadAllText(path + ".lock"));

        var other = Path.Combine(directory, OtherKey.FileName);
        var broken = BrokenSdk();
        using (var process = Process.Start(Start("/bin/sh", ["-c", Closed, Published, .. Arguments(OtherKey, other)], sdk: broken))!)
        {
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(120)));
            Assert.Equal(BuildTableCommand.ExitSdkFailed, process.ExitCode);
        }

        Assert.Matches(@"^cannot load the VFX SDK from [^\n]+\n$", File.ReadAllText(other + ".failed"));
        Assert.Matches(@"^\d+\n$", File.ReadAllText(other + ".lock"));
        Assert.False(File.Exists(other));
    }

    /// <summary>Pipes, and the reader gone before a word is written: a write to them fails, and the builder goes on.</summary>
    [Fact]
    public void A_builder_whose_reader_has_gone_still_leaves_the_reason()
    {
        Hardware.Need();
        var other = Path.Combine(NewDirectory(), OtherKey.FileName);
        using (var process = Process.Start(Start(Program, Arguments(OtherKey, other), sdk: BrokenSdk()))!)
        {
            process.StandardOutput.Close();
            process.StandardError.Close();
            process.StandardInput.Close();
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(120)));
            Assert.Equal(BuildTableCommand.ExitSdkFailed, process.ExitCode);
        }

        Assert.StartsWith("cannot load the VFX SDK from ", TrueHdrTableFile.ReadFailure(other), StringComparison.Ordinal);
    }
}
