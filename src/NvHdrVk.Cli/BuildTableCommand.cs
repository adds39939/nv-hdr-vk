using System.Diagnostics;
using System.Globalization;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr build-table --peak N --middle-grey N --contrast N --saturation N --out &lt;file&gt; [--detach]</c>: builds
/// TrueHDR's table for those four values with the SDK and writes it as a table file. Not in the usage text: the layer
/// runs it, so that CUDA and the SDK are loaded in a process of their own and never in a game.
/// <para>
/// It reports through files, for a caller that does not wait for it: the table at the path given (whole, or not
/// there), and beside it <c>.failed</c> with one line saying why the last build failed, removed by a build that
/// works. The exit code says the same to a caller that does wait.
/// </para>
/// <para>
/// With <c>--detach</c> it starts itself again without that switch, as a process that shares nothing with its caller,
/// and exits at once.
/// </para>
/// </summary>
internal static class BuildTableCommand
{
    public const string CommandName = "build-table";

    /// <summary>The SDK was not found, or its files are not all there.</summary>
    public const int ExitNoSdk = 3;

    /// <summary>CUDA does not start or there is no GPU for it.</summary>
    public const int ExitNoGpu = 4;

    /// <summary>The SDK did not load, or TrueHDR failed while the table was being built.</summary>
    public const int ExitSdkFailed = 5;

    /// <summary>The table was built and could not be written, or its directory could not be made or locked.</summary>
    public const int ExitNotWritten = 6;

    /// <summary>Another builder had this table's lock and left no table: it failed, or was still at it after <see cref="LockPatience"/>.</summary>
    public const int ExitBusy = 7;

    /// <summary><c>--detach</c>: the process that was to build the table could not be started.</summary>
    public const int ExitNotStarted = 8;

    /// <summary>How long a builder waits for another that is building the same table.</summary>
    internal static readonly TimeSpan LockPatience = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(20);

    private static readonly string[] SwitchNames = ["detach"];

    /// <summary>The options of this command that take no value.</summary>
    public static ReadOnlySpan<string> Switches => SwitchNames;

    public static int Run(Arguments args, CliHost host)
    {
        var key = new TrueHdrTableKey(
            Number(args, "peak", HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits),
            Number(args, "middle-grey", HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey),
            Number(args, "contrast", HdrLimits.MinContrast, HdrLimits.MaxContrast),
            Number(args, "saturation", HdrLimits.MinSaturation, HdrLimits.MaxSaturation));
        var output = args.Option("out") ?? throw new UsageException("build-table needs --out <file>.");
        var detach = args.Switch("detach");
        args.EnsureAllConsumed();

        string path;
        try
        {
            path = Path.GetFullPath(output);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UsageException($"--out '{output}' is not a file's path.", e);
        }

        try
        {
            return detach ? Detach(host, key, path) : Build(host, key, path, LockPatience);
        }
        catch (Exception e)
        {
            // Whoever started this may never see its exit code: the reason goes where they will look.
            return Fail(host, path, CommandDispatcher.ExitInternalError, $"internal error: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>The arguments that build the table for <paramref name="key"/> at <paramref name="path"/>, after the program's name.</summary>
    internal static string[] Arguments(in TrueHdrTableKey key, string path) =>
    [
        CommandName,
        "--peak", key.PeakNits.ToString(CultureInfo.InvariantCulture),
        "--middle-grey", key.MiddleGrey.ToString(CultureInfo.InvariantCulture),
        "--contrast", key.Contrast.ToString(CultureInfo.InvariantCulture),
        "--saturation", key.Saturation.ToString(CultureInfo.InvariantCulture),
        "--out", path,
    ];

    private static int Number(Arguments args, string name, int min, int max)
    {
        var text = args.Option(name) ?? throw new UsageException($"build-table needs --{name} <number>.");
        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new UsageException($"--{name} takes a whole number from {min} to {max}, and '{text}' is not one.");
    }

    private static int Detach(CliHost host, in TrueHdrTableKey key, string path)
    {
        if (host.ProgramFile is not { } program)
        {
            return Fail(host, path, ExitNotStarted, "the table's builder could not be started on its own: this process is not the nvhdr program itself");
        }

        return host.StartDetached(program, Arguments(key, path)) is { } error
            ? Fail(host, path, ExitNotStarted, $"the table's builder could not be started on its own: {error}")
            : CommandDispatcher.ExitOk;
    }

    /// <summary>
    /// Leaves a good table for <paramref name="key"/> at <paramref name="path"/>, building it unless one is there. One
    /// builder at a time for a path: whoever holds <c>&lt;path&gt;.lock</c> builds, and anyone else waits for it up to
    /// <paramref name="patience"/> and then takes what it left.
    /// </summary>
    internal static int Build(CliHost host, in TrueHdrTableKey key, string path, TimeSpan patience)
    {
        var started = Stopwatch.GetTimestamp();
        if (AlreadyThere(host, key, path))
        {
            return CommandDispatcher.ExitOk;
        }

        var directory = Path.GetDirectoryName(path);
        try
        {
            Directory.CreateDirectory(directory ?? throw new IOException("it is not a file's path"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail(host, path, ExitNotWritten, $"the table cannot be written to {path}: {e.Message}");
        }

        // A failure's record older than this was not left by the builder that is waited for below.
        var waitingSince = DateTime.UtcNow;
        var waited = false;
        FileStream? held;
        while ((held = TryLock(path + TrueHdrTableFile.LockSuffix, out var lockError)) is null)
        {
            if (lockError is not null)
            {
                return Fail(host, path, ExitNotWritten, $"the table cannot be written to {path}: {lockError}");
            }

            if (Stopwatch.GetElapsedTime(started) >= patience)
            {
                return AlreadyThere(host, key, path)
                    ? CommandDispatcher.ExitOk
                    : Fail(host, path, ExitBusy, string.Create(CultureInfo.InvariantCulture, $"another nvhdr has held this table's lock for {patience.TotalSeconds:0.#} s and there is still no table"));
            }

            waited = true;
            Thread.Sleep(LockPoll);
        }

        using (held)
        {
            // Whoever had the lock before may have built it. If it failed instead, it said why a moment ago, and
            // trying the same again would only take as long to fail the same way.
            if (AlreadyThere(host, key, path))
            {
                return CommandDispatcher.ExitOk;
            }

            if (waited && FailureSince(path, waitingSince) is { } theirs)
            {
                Say(host.Error, $"nvhdr: another nvhdr could not build this table: {theirs}");
                return ExitBusy;
            }

            return BuildLocked(host, key, path, started);
        }
    }

    /// <summary>Whether <paramref name="path"/> holds a good table for <paramref name="key"/>: all of it is read and checked.</summary>
    private static bool AlreadyThere(CliHost host, in TrueHdrTableKey key, string path)
    {
        if (TrueHdrTableFile.Verify(path, key, out _) != TableFileStatus.Ok)
        {
            return false;
        }

        Say(host.Out, $"{path} already holds TrueHDR's table for {key}");
        return true;
    }

    private static int BuildLocked(CliHost host, in TrueHdrTableKey key, string path, long started)
    {
        var loaded = SettingsStore.Load(host.Paths.SettingsFile);
        var environment = EnvironmentOverrides.Parse(host.Environment, null);
        var sdk = TrueHdrSession.FindSdk(host, loaded.File, environment, out var reason);
        if (sdk is null)
        {
            // A settings file that cannot be read loses its sdk.path with everything else: said, or the advice to set
            // sdk.path sends the user round in a circle.
            return Fail(host, path, ExitNoSdk, loaded.Error is null ? reason : $"{reason} ({host.Paths.SettingsFile} is not usable, so its sdk.path is not known: {loaded.Error})");
        }

        // Taken before the library is loaded: a library replaced while the table is being built then leaves a table
        // that is stale, not one that looks current and may be the old library's.
        if (TableSdkStamp.Of(sdk.FeatureLibrary, "") is not { } stamp)
        {
            return Fail(host, path, ExitNoSdk, $"the NVIDIA VFX SDK's TrueHDR library is not at {sdk.FeatureLibrary}");
        }

        var settings = key.ApplyTo(HdrSettings.Default);
        using var session = TrueHdrSession.TryOpen(sdk, settings, out reason, out var obstacle);
        if (session is null)
        {
            var exit = obstacle switch
            {
                TrueHdrObstacle.Sdk => ExitNoSdk,
                TrueHdrObstacle.Gpu => ExitNoGpu,
                _ => ExitSdkFailed,
            };
            return Fail(host, path, exit, reason);
        }

        var table = GC.AllocateUninitializedArray<uint>(TrueHdrTable.Entries);
        try
        {
            TrueHdrTable.Build(session.Context, settings, table);
        }
        catch (Exception e) when (e is VfxException or CudaException)
        {
            return Fail(host, path, ExitSdkFailed, $"TrueHDR failed while the table was being built: {e.Message}");
        }

        stamp = stamp with { Version = VfxSdk.Version ?? "" };
        try
        {
            TrueHdrTableFile.Write(path, key, stamp, table);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Fail(host, path, ExitNotWritten, $"the table cannot be written to {path}: {e.Message}");
        }

        TrueHdrTableFile.ClearFailure(path);
        if (InCache(host, path))
        {
            // Only the cache is kept small. A table asked for anywhere else is in a directory that is not this
            // program's to tidy: it may hold other people's tables, and other programs' temporary files.
            TrueHdrTableCache.Trim(Path.GetDirectoryName(path)!, TrueHdrTableCache.MaxTables, path);
        }

        Say(host.Out, string.Create(
            CultureInfo.InvariantCulture,
            $"Built {path}: TrueHDR's table for {key}, with SDK {stamp.Version} on {session.Context.Device.Name}, in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms"));
        return CommandDispatcher.ExitOk;
    }

    /// <summary>Whether <paramref name="path"/> is a file directly in the cache of tables.</summary>
    private static bool InCache(CliHost host, string path)
    {
        if (TrueHdrTableCache.DirectoryFor(host.Paths) is not { } cache)
        {
            return false;
        }

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(cache)), comparison);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// The lock, held for as long as the stream is open and let go of by the system if this process dies. Null when
    /// another process holds it, or with <paramref name="error"/> when it cannot be had at all.
    /// </summary>
    private static FileStream? TryLock(string path, out string? error)
    {
        error = null;
        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                // Who holds it, for whoever looks; and written now, so the file is seen to be in use by its time.
                stream.SetLength(0);
                stream.Write(System.Text.Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Environment.ProcessId}\n")));
                stream.Flush();
            }
            catch (IOException)
            {
                // The lock is held all the same.
            }

            return stream;
        }
        catch (IOException e) when (IsHeldByAnother(e))
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = e.Message;
            return null;
        }
    }

    /// <summary>
    /// Whether opening a file failed because another process has it open unshared, which is all that tells a lock
    /// that is held from a file that cannot be opened. The runtime says so only in the exception's number: Windows'
    /// sharing and lock violations there, and elsewhere the system's own EAGAIN, which is what trying a lock that is
    /// held gives (11 on Linux, 35 on macOS and the BSDs).
    /// </summary>
    private static bool IsHeldByAnother(IOException e) =>
        OperatingSystem.IsWindows() ? (e.HResult & 0xFFFF) is 32 or 33 : e.HResult is 11 or 35;

    /// <summary>The line of a failure's record written at or after <paramref name="since"/>; null when there is none as new as that.</summary>
    private static string? FailureSince(string path, DateTime since)
    {
        try
        {
            // File systems keep times more coarsely than the clock: a record of the same second counts.
            var written = File.GetLastWriteTimeUtc(path + TrueHdrTableFile.FailedSuffix);
            return written >= since - TimeSpan.FromSeconds(2) ? TrueHdrTableFile.ReadFailure(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int Fail(CliHost host, string path, int exit, string? reason)
    {
        var line = (reason ?? "TrueHDR cannot be used").ReplaceLineEndings(" ").Trim();
        TrueHdrTableFile.WriteFailure(path, line);
        Say(host.Error, $"nvhdr: {line}");
        return exit;
    }

    /// <summary>A line for whoever is watching. Nobody may be: a stream that is closed or broken is not this command's failure.</summary>
    private static void Say(TextWriter writer, string line)
    {
        try
        {
            writer.WriteLine(line);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
        }
    }
}
