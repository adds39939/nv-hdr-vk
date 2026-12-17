using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;
using NvHdrVk.Core.TrueHdr;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Layer;

/// <summary>What the layer sets up once per process, the first time an instance is created through it.</summary>
internal static class LayerRuntime
{
    /// <summary>
    /// For tests only: force a garbage collection every this many presents, to show that one is safe in a game's
    /// process. Never set it to play: a collection is exactly what the layer otherwise avoids.
    /// </summary>
    public const string TestCollectEveryVariable = "NV_HDR_VK_TEST_GC_EVERY";

    /// <summary>
    /// For tests and for looking at what was presented: a path prefix. Frames named by
    /// <see cref="DumpFrameAtVariable"/> are written as <c>&lt;prefix&gt;s&lt;swapchain&gt;-f&lt;present&gt;-&lt;w&gt;x&lt;h&gt;.r10</c>
    /// (the HDR10 picture, packed 10-bit words) beside a <c>.bgra</c> or <c>.rgba</c> file (<c>.bgr10</c> or
    /// <c>.rgb10</c> for a game that draws ten bits) with the game's picture as it was stored. Writing one waits for the GPU and for the disk on the present thread: never set it to play.
    /// </summary>
    public const string DumpFrameVariable = "NV_HDR_VK_DUMP_FRAME";

    /// <summary>Which presents of each converted swapchain to dump, counted from 1 and separated by commas (30 when not given).</summary>
    public const string DumpFrameAtVariable = "NV_HDR_VK_DUMP_FRAME_AT";

    /// <summary>
    /// The program that builds TrueHDR tables, in place of the <c>nvhdr</c> installed beside the layer: for running the
    /// layer from a build directory, and for tests.
    /// </summary>
    public const string TableBuilderVariable = "NV_HDR_VK_TABLE_BUILDER";

    /// <summary>
    /// A test setting: every this many presents the settings change, going round <see cref="TestCycleLength"/> variations
    /// of the ones that were loaded (as loaded; more saturation, which with TrueHDR is another table; conversion switched
    /// off; more contrast, another table again).
    /// </summary>
    public const string TestCycleEveryVariable = "NV_HDR_VK_TEST_CYCLE_EVERY";

    public const int TestCycleLength = 4;

    /// <summary>A test setting: how long, in milliseconds, a table's builder is waited for, in place of <see cref="DeviceTables.BuilderTimeoutNs"/>.</summary>
    public const string TestBuilderTimeoutVariable = "NV_HDR_VK_TEST_BUILDER_TIMEOUT_MS";

    /// <summary>No more dumps than this in one process, whatever is asked for.</summary>
    public const int MaxDumps = 64;

    private static readonly Lock StartLock = new();
    private static bool _started;

    /// <summary>0 when off.</summary>
    public static int TestCollectEvery { get; private set; }

    /// <summary>
    /// The settings every present reads (its <see cref="ResolvedSettings.Hdr"/> part): the defaults, the settings file, the game's profile and the
    /// environment, resolved once when the layer starts. Changes are published here (the menu, <c>nvhdr ctl</c>).
    /// </summary>
    public static SnapshotPublisher<ResolvedSettings> Settings { get; private set; } = new(ResolvedSettings.Default);

    /// <summary>How the desktop takes this program's HDR10 pictures (a Proton game on KDE: as a Windows application's).</summary>
    public static PictureTreatment Treatment { get; private set; } = PictureTreatment.Standard;

    /// <summary>True when <see cref="EnvironmentOverrides.PassThroughVariable"/> says to convert nothing.</summary>
    public static bool PassThrough { get; private set; }

    /// <summary>0, or how many presents there are between changes of the settings (<see cref="TestCycleEveryVariable"/>).</summary>
    public static int TestCycleEvery { get; private set; }

    /// <summary>How long a table's builder is given.</summary>
    public static long BuilderTimeoutNs { get; private set; } = DeviceTables.BuilderTimeoutNs;

    private static ResolvedSettings[] _cycle = [];
    private static int _cycleAt;

    /// <summary>Where this process's settings, state and cache are.</summary>
    public static SettingsPaths Paths { get; private set; } = SettingsPaths.From(static _ => null, false);

    /// <summary>
    /// <c>nvhdr</c>, which builds the TrueHDR tables the layer looks conversions up in: the one <c>nvhdr install</c>
    /// put beside the layer, or the one <see cref="TableBuilderVariable"/> names. Null when there is none: TrueHDR then
    /// works only with tables already in the cache.
    /// </summary>
    public static string? TableBuilder { get; private set; }

    /// <summary>Null when frames are not dumped.</summary>
    public static string? DumpPrefix { get; private set; }

    /// <summary>The presents of each swapchain that are dumped, in rising order.</summary>
    public static int[] DumpAt { get; private set; } = [];

    /// <summary>What <see cref="RequestDump"/> was last given, until a present takes it.</summary>
    private static string? _dumpRequest;

    /// <summary>The files of the frame last written because it was asked for (without their extensions), or null.</summary>
    private static string? _lastRequestedDump;

    /// <summary>Why the frame last asked for was not written, or null.</summary>
    private static string? _requestedDumpFailure;

    /// <summary>True while a frame asked for with <see cref="RequestDump"/> has not been captured yet.</summary>
    public static bool DumpRequested => Volatile.Read(ref _dumpRequest) is not null;

    /// <summary>The files of the frame last written because it was asked for (without their extensions), or null when none has been.</summary>
    public static string? LastRequestedDump
    {
        get => Volatile.Read(ref _lastRequestedDump);
        set => Volatile.Write(ref _lastRequestedDump, value);
    }

    /// <summary>
    /// Asks for one frame to be written out: the next converted present whose swapchain can be read back captures
    /// its frame and writes it to files whose names begin with <paramref name="prefix"/>. A frame asked for before
    /// and not yet captured is forgotten: the newest request is the one that counts.
    /// </summary>
    public static void RequestDump(string prefix)
    {
        Volatile.Write(ref _requestedDumpFailure, null);
        Volatile.Write(ref _lastRequestedDump, null);
        Volatile.Write(ref _dumpRequest, prefix);
    }

    /// <summary>Why the frame last asked for was not written, or null when it was, or is still to come.</summary>
    public static string? RequestedDumpFailure
    {
        get => Volatile.Read(ref _requestedDumpFailure);
        set => Volatile.Write(ref _requestedDumpFailure, value);
    }

    /// <summary>The prefix of the frame asked for, once: the present that gets it captures the frame.</summary>
    public static string? TakeDumpRequest() => Interlocked.Exchange(ref _dumpRequest, null);

    public static void EnsureStarted()
    {
        if (Volatile.Read(ref _started))
        {
            return;
        }

        lock (StartLock)
        {
            if (_started)
            {
                return;
            }

            try
            {
                Start(Environment.GetEnvironmentVariable, GameIdentity.ProcessPath(Environment.ProcessPath, CommandLine()), Environment.ProcessPath);
            }
            finally
            {
                // Whatever happened, do not try again on every instance.
                Volatile.Write(ref _started, true);
            }
        }
    }

    /// <summary>The process's arguments as the kernel shows them, which is where a game under Wine has its name. Empty when they cannot be read.</summary>
    private static byte[] CommandLine()
    {
        try
        {
            return File.ReadAllBytes("/proc/self/cmdline");
        }
#pragma warning disable CA1031 // No command line is no reason to fail: the game is then known by its executable.
        catch (Exception)
#pragma warning restore CA1031
        {
            return [];
        }
    }

    /// <param name="processPath">The path the game is known by: under Wine, the Windows program's (<see cref="GameIdentity.ProcessPath"/>).</param>
    /// <param name="executablePath">The file the process runs, which is what KWin knows it by: Wine's loader under Wine. <paramref name="processPath"/> where null.</param>
    internal static void Start(Func<string, string?> environment, string? processPath, string? executablePath = null)
    {
        var problems = new List<string>();
        var overrides = EnvironmentOverrides.Parse(environment, problems);
        var paths = SettingsPaths.From(environment, OperatingSystem.IsWindows());
        LayerLog.Start(paths.StateDirectory, overrides.LogToStderr);
        Paths = paths;
        TableBuilder = FindTableBuilder(environment, paths);

        TestCollectEvery = int.TryParse(environment(TestCollectEveryVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var every) && every > 0 ? every : 0;

        var game = GameIdentity.From(processPath, environment);

        // How the desktop takes this program's pictures: a Proton game on KDE by kwinrc's numbers for Windows
        // applications. Middle grey and paper white follow the desktop's SDR white where nothing states them.
        Treatment = PictureTreatment.For(executablePath ?? processPath, environment, ReadSmallFile);
        var desktop = overrides.MatchDisplay ? Treatment.Defaults : default;
        var resolved = LoadSettings(paths, game, overrides, problems, desktop, out var file);
        Settings = new SnapshotPublisher<ResolvedSettings>(resolved);

        // What is changed while the game runs (nvhdr ctl, the hotkeys) is laid over the same sources and published
        // to the same place. Nothing is listened on or for until a swapchain is converted.
        LayerControl.Configure(new LiveSettings(file, paths.SettingsFile, game, overrides, Settings, desktop), overrides.MenuCapture);
        var settings = resolved.Hdr;
        ReadDumpSettings(environment, problems);
        PassThrough = overrides.PassThrough;

        var version = typeof(LayerRuntime).Assembly.GetName().Version;
        LayerLog.Buffer.Write(LogLevel.Info, $"nv-hdr-vk {version?.ToString(3)} in {game.ExecutableName ?? "?"} ({game.SteamKey ?? "no Steam app id"}), {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        LayerLog.Buffer.Write(LogLevel.Info, $"settings: enabled={(settings.Enabled ? "on" : "off")} peak_nits={settings.PeakNits} middle_grey={settings.MiddleGrey} contrast={settings.Contrast} saturation={settings.Saturation} paper_white_nits={settings.PaperWhiteNits} sdr_transfer={EnumNames.Of(settings.SdrTransfer)} compare={EnumNames.Of(settings.Compare)}");
        if (Treatment.WindowsApplication)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"picture: KWin treats this program as a Windows application, taking its reference white to be {Treatment.ReferenceNits:0} nits and its peak {Treatment.MaxNits:0} (kwinrc [{PictureTreatment.KwinGroup}]){(overrides.MatchDisplay ? ": middle grey and paper white follow it" : "")}");
        }

        if (settings.Enabled)
        {
            // A line each: either path may be long, and a line holds 240 bytes.
            LayerLog.Buffer.Write(LogLevel.Info, $"truehdr: table={TrueHdrTableKey.Of(settings).FileName} cache={TrueHdrTableCache.DirectoryFor(paths) ?? "none"}");
            LayerLog.Buffer.Write(LogLevel.Info, $"truehdr: builder={TableBuilder ?? "none"}");
        }

        foreach (var problem in problems)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"{problem}");
        }

        if (TestCollectEvery > 0)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"{TestCollectEveryVariable}={TestCollectEvery}: forcing a garbage collection every {TestCollectEvery} presents (a test setting)");
        }

        TestCycleEvery = int.TryParse(environment(TestCycleEveryVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var cycle) && cycle > 0 ? cycle : 0;
        if (TestCycleEvery > 0)
        {
            _cycle =
            [
                resolved,
                resolved with { Hdr = settings with { Saturation = settings.Saturation == HdrLimits.MaxSaturation ? settings.Saturation - 25 : Math.Min(HdrLimits.MaxSaturation, settings.Saturation + 25) } },
                resolved with { Hdr = settings with { Enabled = false } },
                resolved with { Hdr = settings with { Contrast = settings.Contrast == HdrLimits.MaxContrast ? settings.Contrast - 25 : Math.Min(HdrLimits.MaxContrast, settings.Contrast + 25) } },
            ];
            _cycleAt = 0;
            LayerLog.Buffer.Write(LogLevel.Warning, $"{TestCycleEveryVariable}={TestCycleEvery}: changing the settings every {TestCycleEvery} presents (a test setting)");
        }

        BuilderTimeoutNs = DeviceTables.BuilderTimeoutNs;
        if (int.TryParse(environment(TestBuilderTimeoutVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var builderMs) && builderMs > 0)
        {
            BuilderTimeoutNs = builderMs * 1_000_000L;
            LayerLog.Buffer.Write(LogLevel.Warning, $"{TestBuilderTimeoutVariable}={builderMs}: a table's builder is given {builderMs} ms (a test setting)");
        }

        if (PassThrough)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"{EnvironmentOverrides.PassThroughVariable} is set: every swapchain is left as the game asks");
        }

        if (DumpPrefix is not null)
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"{DumpFrameVariable}: writing presents {string.Join(',', DumpAt)} of each converted swapchain to {DumpPrefix}*, waiting for the GPU each time (a debugging setting)");
        }
    }

    /// <summary>
    /// The settings a game starts with. A settings file that cannot be read leaves the defaults, the profile and the
    /// environment in force and a sentence in the log: nothing here may stop the game.
    /// </summary>
    private static ResolvedSettings LoadSettings(SettingsPaths paths, GameIdentity game, EnvironmentOverrides overrides, List<string> problems, DesktopMatch desktop, out SettingsFile file)
    {
        file = new SettingsFile();
        try
        {
            var loaded = SettingsStore.Load(paths.SettingsFile);
            if (loaded.Error is { } error)
            {
                problems.Add($"{paths.SettingsFile} was not used: {error}");
            }
            else
            {
                file = loaded.File;
            }
        }
#pragma warning disable CA1031 // Whatever reading a file can throw: the defaults apply.
        catch (Exception e)
#pragma warning restore CA1031
        {
            problems.Add($"{paths.SettingsFile} was not used: {e.Message}");
        }

        return SettingsResolver.Resolve(file, game, overrides, null, problems, desktop);
    }

    /// <summary>A configuration file's text, or null where it is missing, unreadable or larger than such a file ever is.</summary>
    private static string? ReadSmallFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= 1 << 20 ? File.ReadAllText(path) : null;
        }
#pragma warning disable CA1031 // Whatever reading a file can throw: it is as if it were not there.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>The next of the test settings (<see cref="TestCycleEveryVariable"/>).</summary>
    public static void TestCycleSettings()
    {
        var cycle = _cycle;
        if (cycle.Length != 0)
        {
            Settings.Publish(cycle[Interlocked.Increment(ref _cycleAt) % cycle.Length]);
        }
    }

    private static string? FindTableBuilder(Func<string, string?> environment, SettingsPaths paths)
    {
        try
        {
            if (environment(TableBuilderVariable) is { Length: > 0 } named)
            {
                return File.Exists(named) ? named : null;
            }

            return paths.DataDirectory is { } data && Path.Combine(data, "nvhdr") is var installed && File.Exists(installed) ? installed : null;
        }
#pragma warning disable CA1031 // A path that cannot be looked at is a builder that is not there.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static void ReadDumpSettings(Func<string, string?> environment, List<string> problems)
    {
        DumpPrefix = null;
        DumpAt = [];
        var prefix = environment(DumpFrameVariable);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return;
        }

        var at = new List<int>();
        var text = environment(DumpFrameAtVariable);
        foreach (var part in (string.IsNullOrWhiteSpace(text) ? "30" : text).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
            {
                at.Add(number);
            }
            else
            {
                problems.Add($"{DumpFrameAtVariable}={text} ignored: expected present numbers from 1, separated by commas");
                return;
            }
        }

        at.Sort();
        DumpPrefix = prefix;
        DumpAt = [.. at.Distinct()];
    }
}
