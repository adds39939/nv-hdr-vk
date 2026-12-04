using NvHdrVk.Cli;
using NvHdrVk.Core.Tests.TrueHdr;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// <c>nvhdr build-table</c> up to the point where it would load the SDK, on a made-up machine that has none: what it
/// refuses, what it takes as already built, how builders of one table wait for each other, and what it leaves when
/// it fails. The building itself is tested on the GPU in NvHdrVk.Vfx.Tests.
/// </summary>
[Collection(TableFiles.Name)]
public class BuildTableCommandTests(TableFixture tables)
{
    private static readonly string[] Default = ["--peak", "1000", "--middle-grey", "50", "--contrast", "0", "--saturation", "0"];

    private static string[] Command(string path, params string[] more) => ["build-table", .. Default, "--out", path, .. more];

    private static string TablePath(FakeMachine machine) => Path.Combine(machine.TableDirectory, new TrueHdrTableKey(1000, 50, 0, 0).FileName);

    private static string[] Names(string directory) => [.. Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    [Fact]
    public void The_command_is_not_in_the_usage_text()
    {
        var (exit, output, _) = new FakeMachine().Invoke("--help");
        Assert.Equal(0, exit);
        Assert.DoesNotContain(BuildTableCommand.CommandName, output, StringComparison.Ordinal);
        Assert.DoesNotContain("--detach", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--peak", "399")]
    [InlineData("--peak", "2001")]
    [InlineData("--peak", "1e3")]
    [InlineData("--peak", "1000.0")]
    [InlineData("--peak", " 1000")]
    [InlineData("--middle-grey", "9")]
    [InlineData("--middle-grey", "101")]
    [InlineData("--contrast", "-101")]
    [InlineData("--contrast", "101")]
    [InlineData("--saturation", "101")]
    [InlineData("--saturation", "many")]
    public void A_value_truehdr_does_not_take_is_a_usage_error(string option, string value)
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        string[] args = ["build-table", "--peak", "1000", "--middle-grey", "50", "--contrast", "0", "--saturation", "0", "--out", path];
        args[Array.IndexOf(args, option) + 1] = value;

        var (exit, output, error) = machine.Invoke(args);
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Equal("", output);
        Assert.StartsWith($"nvhdr: {option} takes a whole number from ", error, StringComparison.Ordinal);
        Assert.Contains($"and '{value}' is not one.", error, StringComparison.Ordinal);

        // Refused before anything is made: no directory, no record of a failure, nothing started.
        Assert.False(Directory.Exists(machine.TableDirectory));
        (exit, _, _) = machine.Invoke([.. args, "--detach"]);
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Empty(machine.Started);
    }

    [Fact]
    public void The_limits_themselves_are_taken()
    {
        var machine = new FakeMachine { ProgramFile = "/opt/nvhdr" };
        var path = TablePath(machine);
        Assert.Equal(0, machine.Invoke("build-table", "--peak", "400", "--middle-grey", "10", "--contrast", "-100", "--saturation", "-100", "--out", path, "--detach").Exit);
        Assert.Equal(0, machine.Invoke("build-table", "--peak=2000", "--middle-grey=100", "--contrast=100", "--saturation=100", "--out", path, "--detach").Exit);
        Assert.Equal(2, machine.Started.Count);
        Assert.Equal(["build-table", "--peak", "2000", "--middle-grey", "100", "--contrast", "100", "--saturation", "100", "--out", path], machine.Started[1].Arguments);
    }

    [Fact]
    public void Missing_unknown_and_malformed_arguments_are_usage_errors()
    {
        var machine = new FakeMachine { ProgramFile = "/opt/nvhdr" };
        var path = TablePath(machine);
        string[][] wrong =
        [
            ["build-table"],
            ["build-table", .. Default],
            ["build-table", "--out", path],
            ["build-table", "--peak", "1000", "--middle-grey", "50", "--contrast", "0", "--out", path],
            Command(path, "extra"),
            Command(path, "--game", "x"),
            Command(path, "--detach=yes"),
            Command(path, "--detach", "--detach"),
            Command(path, "--peak", "1000"),
            ["build-table", .. Default, "--out", ""],
            ["build-table", .. Default, "--out"],
        ];
        foreach (var args in wrong)
        {
            var (exit, output, error) = machine.Invoke(args);
            Assert.True(exit == CommandDispatcher.ExitUsage, $"{string.Join(' ', args)}: exit {exit}, {error}");
            Assert.Equal("", output);
            Assert.EndsWith("Run 'nvhdr --help' for usage.\n", error, StringComparison.Ordinal);
        }

        Assert.Contains("Option '--detach' takes no value.", machine.Invoke(Command(path, "--detach=yes")).Error, StringComparison.Ordinal);
        Assert.Contains("build-table needs --out <file>.", machine.Invoke(["build-table", .. Default]).Error, StringComparison.Ordinal);
        Assert.Contains("build-table needs --saturation <number>.", machine.Invoke("build-table", "--peak", "1000", "--middle-grey", "50", "--contrast", "0", "--out", path).Error, StringComparison.Ordinal);
        Assert.Empty(machine.Started);
        Assert.False(Directory.Exists(machine.TableDirectory));

        // A switch is this command's alone: elsewhere "--detach" is an option like any other, and unknown.
        Assert.Equal(CommandDispatcher.ExitUsage, machine.Invoke("doctor", "--detach", "x").Exit);
    }

    /// <summary>The layer asks for a table every time a game starts; one that is there and good costs nothing but a read.</summary>
    [Fact]
    public void A_good_table_already_there_is_left_as_it_is_and_nothing_is_loaded()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        Directory.CreateDirectory(machine.TableDirectory);
        File.Copy(tables.Good, path);
        var written = File.GetLastWriteTimeUtc(path);

        // This machine has no SDK and no GPU: only a command that needs neither can succeed.
        var (exit, output, error) = machine.Invoke(Command(path));
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Equal($"{path} already holds TrueHDR's table for peak 1000, middle grey 50, contrast 0, saturation 0\n", output);
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal([Path.GetFileName(path)], Names(machine.TableDirectory));
    }

    /// <summary>A table at the name that is for other values, damaged, cut short or stale is not taken for the one asked for.</summary>
    [Fact]
    public void A_table_that_is_there_and_not_good_is_built_again_which_here_fails_and_leaves_it()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        Directory.CreateDirectory(machine.TableDirectory);

        // For other values, under this key's name.
        File.Copy(tables.Good, path);
        string[] other = ["build-table", "--peak", "999", "--middle-grey", "50", "--contrast", "0", "--saturation", "0", "--out", path];
        Assert.Equal(BuildTableCommand.ExitNoSdk, machine.Invoke(other).Exit);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, tables.Key, out _));

        // One bit of the data flipped.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = 50_000_000;
            var value = file.ReadByte();
            file.Position = 50_000_000;
            file.WriteByte((byte)(value ^ 4));
        }

        Assert.Equal(BuildTableCommand.ExitNoSdk, machine.Invoke(Command(path)).Exit);
        Assert.Equal(TableFileStatus.Corrupt, TrueHdrTableFile.Verify(path, tables.Key, out _));

        // Built with a library that has changed since.
        File.Delete(path);
        var library = tables.NewLibrary("changing");
        File.Move(tables.HeaderOnly(tables.Key, TableSdkStamp.Of(library, "1.3.0")!.Value), path);
        File.AppendAllText(library, "an update");
        Assert.Equal(BuildTableCommand.ExitNoSdk, machine.Invoke(Command(path)).Exit);
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));

        Assert.StartsWith("the NVIDIA VFX SDK with the TrueHDR feature was not found", TrueHdrTableFile.ReadFailure(path), StringComparison.Ordinal);
    }

    /// <summary>A settings file that cannot be read loses its <c>sdk.path</c>: the reason says so, not only that there is no SDK.</summary>
    [Fact]
    public void A_settings_file_that_cannot_be_read_is_part_of_the_reason_for_no_sdk()
    {
        var machine = new FakeMachine();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, "{ \"sdk\": { \"path\": ");
        var path = TablePath(machine);
        Assert.Equal(BuildTableCommand.ExitNoSdk, machine.Invoke(Command(path)).Exit);
        var reason = TrueHdrTableFile.ReadFailure(path);
        Assert.StartsWith("the NVIDIA VFX SDK with the TrueHDR feature was not found", reason, StringComparison.Ordinal);
        Assert.Contains($"({machine.SettingsFile} is not usable, so its sdk.path is not known: ", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_an_sdk_the_reason_is_left_beside_where_the_table_would_be()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        var (exit, output, error) = machine.Invoke(Command(path));
        Assert.Equal(BuildTableCommand.ExitNoSdk, exit);
        Assert.Equal("", output);
        Assert.StartsWith("nvhdr: the NVIDIA VFX SDK with the TrueHDR feature was not found: ", error, StringComparison.Ordinal);
        Assert.Equal(error, $"nvhdr: {TrueHdrTableFile.ReadFailure(path)}\n");
        Assert.Equal(error["nvhdr: ".Length..], File.ReadAllText(path + ".failed"));
        Assert.False(File.Exists(path));
        Assert.Equal([Path.GetFileName(path) + ".failed", Path.GetFileName(path) + ".lock"], Names(machine.TableDirectory));

        // A place the user named that is no SDK is the reason given.
        machine.Environment["NV_HDR_VK_SDK"] = Path.Combine(machine.Scratch, "no-sdk-here");
        (exit, _, error) = machine.Invoke(Command(path));
        Assert.Equal(BuildTableCommand.ExitNoSdk, exit);
        Assert.StartsWith($"nvhdr: the NVIDIA VFX SDK is not usable at {Path.Combine(machine.Scratch, "no-sdk-here")} (the NV_HDR_VK_SDK environment variable): ", error, StringComparison.Ordinal);
        Assert.Equal(error, $"nvhdr: {TrueHdrTableFile.ReadFailure(path)}\n");

        // An SDK that is found and is not all there (on this machine, no file at all really exists).
        machine.AddSdk(Path.Combine(machine.Scratch, "sdk"));
        machine.Environment["NV_HDR_VK_SDK"] = Path.Combine(machine.Scratch, "sdk");
        (exit, _, error) = machine.Invoke(Command(path));
        Assert.Equal(BuildTableCommand.ExitNoSdk, exit);
        Assert.StartsWith("nvhdr: the NVIDIA VFX SDK's TrueHDR library is not at ", error, StringComparison.Ordinal);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void With_detach_the_program_is_started_again_without_it_and_nothing_else_is_done()
    {
        var machine = new FakeMachine { ProgramFile = "/opt/nv-hdr-vk/nvhdr" };
        var path = TablePath(machine);
        var (exit, output, error) = machine.Invoke("build-table", "--detach", "--peak", "650", "--middle-grey", "30", "--contrast=40", "--saturation", "60", "--out", path);
        Assert.Equal(0, exit);
        Assert.Equal(("", ""), (output, error));
        var started = Assert.Single(machine.Started);
        Assert.Equal("/opt/nv-hdr-vk/nvhdr", started.Program);
        Assert.Equal(["build-table", "--peak", "650", "--middle-grey", "30", "--contrast", "40", "--saturation", "60", "--out", path], started.Arguments);
        Assert.False(Directory.Exists(machine.TableDirectory));

        // The other process's working directory need not be this one's: the path it is given is whole.
        machine.Started.Clear();
        Assert.Equal(0, machine.Invoke(Command(Path.Combine("some", "relative.tbl"), "--detach")).Exit);
        Assert.Equal(Path.Combine(Environment.CurrentDirectory, "some", "relative.tbl"), machine.Started[0].Arguments[^1]);
        Assert.False(Directory.Exists("some"));
    }

    [Fact]
    public void A_builder_that_cannot_be_started_on_its_own_leaves_the_reason_and_fails()
    {
        // A test host is not the program: there is nothing to start again.
        var machine = new FakeMachine();
        var path = TablePath(machine);
        var (exit, output, error) = machine.Invoke(Command(path, "--detach"));
        Assert.Equal(BuildTableCommand.ExitNotStarted, exit);
        Assert.Equal("", output);
        Assert.Equal("nvhdr: the table's builder could not be started on its own: this process is not the nvhdr program itself\n", error);
        Assert.Equal("the table's builder could not be started on its own: this process is not the nvhdr program itself", TrueHdrTableFile.ReadFailure(path));
        Assert.Empty(machine.Started);

        machine.ProgramFile = "/opt/nvhdr";
        machine.StartError = "/opt/nvhdr did not start: No such file or directory";
        (exit, _, error) = machine.Invoke(Command(path, "--detach"));
        Assert.Equal(BuildTableCommand.ExitNotStarted, exit);
        Assert.Equal("nvhdr: the table's builder could not be started on its own: /opt/nvhdr did not start: No such file or directory\n", error);
        Assert.Equal(error, $"nvhdr: {TrueHdrTableFile.ReadFailure(path)}\n");
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void The_real_start_of_a_program_that_is_not_there_says_so()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a program is started on its own on Linux only");
        var nowhere = Path.Combine(tables.Directory, "no-such-program");
        Assert.Equal($"{nowhere} did not start: No such file or directory", DetachedProcess.Start(nowhere, ["build-table"]));
    }

    [Fact]
    public void A_place_that_cannot_be_written_to_fails_as_that_and_says_so_on_the_error_stream()
    {
        var machine = new FakeMachine();
        var file = Path.Combine(machine.Scratch, "a-file");
        Directory.CreateDirectory(machine.Scratch);
        File.WriteAllText(file, "x");
        var (exit, output, error) = machine.Invoke(Command(Path.Combine(file, "under.tbl")));
        Assert.Equal(BuildTableCommand.ExitNotWritten, exit);
        Assert.Equal("", output);
        Assert.StartsWith($"nvhdr: the table cannot be written to {Path.Combine(file, "under.tbl")}: ", error, StringComparison.Ordinal);
        Assert.DoesNotContain("internal error", error, StringComparison.Ordinal);
        Assert.Equal("x", File.ReadAllText(file));

        // A directory where the lock would be.
        var path = TablePath(machine);
        Directory.CreateDirectory(path + ".lock");
        (exit, _, error) = machine.Invoke(Command(path));
        Assert.Equal(BuildTableCommand.ExitNotWritten, exit);
        Assert.StartsWith($"nvhdr: the table cannot be written to {path}: ", error, StringComparison.Ordinal);
        Assert.NotNull(TrueHdrTableFile.ReadFailure(path));
    }

    /// <summary>
    /// A builder at work on a thread of its own, started now: a pool that is busy with other tests must not be what
    /// decides whether it reaches the lock while the lock is still held.
    /// </summary>
    private Task<int> StartBuilder(FakeMachine machine, string path) => Task.Factory.StartNew(
        () => BuildTableCommand.Build(machine.Host(), tables.Key, path, TimeSpan.FromSeconds(60)),
        TestContext.Current.CancellationToken,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);

    /// <summary>Holds a table's lock as another builder would, until disposed.</summary>
    private static FileStream Hold(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Two games starting at once ask for the same table. The builder that finds the lock held waits, and when the
    /// other has built the table takes it: on this machine, which has no SDK, building it itself would fail.
    /// </summary>
    [Fact]
    public async Task A_builder_that_finds_another_at_work_waits_and_takes_the_table_it_built()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        var other = Hold(path);
        var waiting = StartBuilder(machine, path);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted, "it did not wait for the lock");

        // The other builder finishes: the table appears whole, and then the lock is let go of.
        File.Copy(tables.Good, path + ".other.tmp");
        File.Move(path + ".other.tmp", path);
        await other.DisposeAsync();

        Assert.Equal(0, await waiting);
        Assert.Equal("", machine.Error.ToString());
        Assert.Null(TrueHdrTableFile.ReadFailure(path));
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, tables.Key, out _));
    }

    [Fact]
    public async Task A_builder_that_waited_for_one_that_failed_reports_that_failure_and_does_not_try_again()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        var other = Hold(path);
        var waiting = StartBuilder(machine, path);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        TrueHdrTableFile.WriteFailure(path, "TrueHDR failed while the table was being built: out of memory");
        await other.DisposeAsync();

        Assert.Equal(BuildTableCommand.ExitBusy, await waiting);
        Assert.Equal("nvhdr: another nvhdr could not build this table: TrueHDR failed while the table was being built: out of memory\n", machine.Error.ToString().ReplaceLineEndings("\n"));
        Assert.Equal("TrueHDR failed while the table was being built: out of memory", TrueHdrTableFile.ReadFailure(path));
        Assert.False(File.Exists(path));
    }

    /// <summary>A builder that was killed lets go of the lock without a word: the one waiting takes over.</summary>
    [Fact]
    public async Task A_builder_that_waited_for_one_that_vanished_builds_the_table_itself()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);

        // An old record, from a failure long before this builder came: not the vanished one's.
        TrueHdrTableFile.WriteFailure(path, "something long ago");
        File.SetLastWriteTimeUtc(path + ".failed", DateTime.UtcNow.AddMinutes(-5));
        var other = Hold(path);
        var waiting = StartBuilder(machine, path);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        await other.DisposeAsync();

        // It tried: which on this machine ends at the SDK.
        Assert.Equal(BuildTableCommand.ExitNoSdk, await waiting);
        Assert.StartsWith("the NVIDIA VFX SDK with the TrueHDR feature was not found", TrueHdrTableFile.ReadFailure(path), StringComparison.Ordinal);
    }

    [Fact]
    public void A_builder_gives_up_on_a_lock_that_is_never_let_go_of_unless_the_table_is_there_by_then()
    {
        var machine = new FakeMachine();
        var path = TablePath(machine);
        using (Hold(path))
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.Equal(BuildTableCommand.ExitBusy, BuildTableCommand.Build(machine.Host(), tables.Key, path, TimeSpan.FromMilliseconds(250)));
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, 240, 5000);
            Assert.Equal("nvhdr: another nvhdr has held this table's lock for 0.3 s and there is still no table\n", machine.Error.ToString().ReplaceLineEndings("\n"));
            Assert.Equal("another nvhdr has held this table's lock for 0.3 s and there is still no table", TrueHdrTableFile.ReadFailure(path));

            // Wrong about the table (it is for other values): still busy, and the file is left.
            File.Copy(tables.Good, path);
            Assert.Equal(BuildTableCommand.ExitBusy, BuildTableCommand.Build(machine.Host(), new TrueHdrTableKey(999, 50, 0, 0), path, TimeSpan.FromMilliseconds(50)));
            Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, tables.Key, out _));
        }

        Assert.Equal(60, BuildTableCommand.LockPatience.TotalSeconds);
    }
}
