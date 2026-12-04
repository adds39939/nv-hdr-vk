using NvHdrVk.Cli;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>A made-up machine for the command-line tests: files, loadable libraries, programs and environment.</summary>
internal sealed class FakeMachine : ISystemProbe
{
    public const string KscreenTwoOutputs =
        """
        { "outputs": [
          { "name": "HDMI-A-1", "enabled": true, "connected": true, "hdr": true, "wcg": true, "sdr-brightness": 500, "size": { "width": 3840, "height": 2160 } },
          { "name": "DP-3", "enabled": true, "connected": true, "hdr": false, "wcg": false, "size": { "width": 2560, "height": 1440 } },
          { "name": "DP-1", "enabled": false, "connected": false, "hdr": false }
        ] }
        """;

    private readonly string _directory = Path.Combine(NvHdrVk.Tests.Shared.IsolatedSettings.Directory, "cli", Guid.NewGuid().ToString("N"));

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Libraries { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, ProcessResult> Programs { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    public StringWriter Out { get; } = new();

    public StringWriter Error { get; } = new();

    public string ConfigHome => Path.Combine(_directory, "config");

    public string SettingsFile => Path.Combine(ConfigHome, "nv-hdr-vk", "settings.json");

    public string BaseDirectory => Path.Combine(_directory, "bin");

    /// <summary>A directory of this machine's own, for files a test makes up.</summary>
    public string Scratch => _directory;

    public FakeMachine()
    {
        Environment["XDG_CONFIG_HOME"] = ConfigHome;
        Environment["XDG_DATA_HOME"] = DataHome;
        Environment["XDG_CACHE_HOME"] = CacheHome;
        Environment["XDG_STATE_HOME"] = StateHome;
        Environment["HOME"] = Path.Combine(_directory, "home");
    }

    /// <summary>A machine on which everything doctor checks is in order.</summary>
    public static FakeMachine Healthy()
    {
        var machine = new FakeMachine();
        machine.Files["/proc/driver/nvidia/version"] =
            "NVRM version: NVIDIA UNIX Open Kernel Module for x86_64  620.70.06  Release Build  (root@)  \nGCC version:  gcc version 16.2.1 20260810 (GCC) \n";
        machine.Files["/proc/driver/nvidia/gpus/0000:01:00.0/information"] = "Model: \t\t NVIDIA GeForce RTX 5090\nIRQ:   \t\t 174\n";
        machine.Libraries.Add("libcuda.so.1");
        machine.Libraries.Add("libnvidia-ngx.so.1");
        machine.AddSdk(Path.Combine(machine._directory, "sdk"));
        machine.Environment["NV_HDR_VK_SDK"] = Path.Combine(machine._directory, "sdk");
        machine.Environment["XDG_SESSION_TYPE"] = "wayland";
        machine.Environment["WAYLAND_DISPLAY"] = "wayland-1";
        machine.Environment["XDG_CURRENT_DESKTOP"] = "KDE";
        machine.Programs["kscreen-doctor"] = new ProcessResult(0, KscreenTwoOutputs);
        machine.AddInstalledLayer();
        machine.TrueHdr = new TrueHdrCheck(true, "SDK 1.3.0 on NVIDIA GeForce RTX 5090: mid grey converted to 51 nits in 0.05 ms");
        return machine;
    }

    /// <summary>Where this machine's user data goes (<c>XDG_DATA_HOME</c>).</summary>
    public string DataHome => Path.Combine(_directory, "data");

    public string InstalledManifest => Path.Combine(DataHome, "vulkan", "implicit_layer.d", "nvhdrvk.x86_64.json");

    public string InstalledLibrary => Path.Combine(DataHome, "nv-hdr-vk", "libVkLayer_nvhdrvk.so");

    /// <summary>The program that builds TrueHDR's tables, where <c>nvhdr install</c> puts it: beside the library.</summary>
    public string InstalledBuilder => Path.Combine(DataHome, "nv-hdr-vk", "nvhdr");

    /// <summary>Dear ImGui's library, which draws the menu, where <c>nvhdr install</c> puts it: beside the library.</summary>
    public string InstalledMenuLibrary => Path.Combine(DataHome, "nv-hdr-vk", "cimgui.so");

    /// <summary>Where this machine's cache goes (<c>XDG_CACHE_HOME</c>).</summary>
    public string CacheHome => Path.Combine(_directory, "cache");

    /// <summary>The cache of TrueHDR's tables.</summary>
    public string TableDirectory => Path.Combine(CacheHome, "nv-hdr-vk", "tables");

    /// <summary>
    /// This machine's <c>XDG_STATE_HOME</c>: never the real one, where the user's games have their logs and their
    /// sockets. Nothing is in it until a test starts a made-up game there.
    /// </summary>
    public string StateHome => Path.Combine(_directory, "state");

    /// <summary>Where this machine's games have their control sockets.</summary>
    public string ControlDirectory => Path.Combine(StateHome, "nv-hdr-vk", "control");

    /// <summary>
    /// How long <c>nvhdr ctl</c> gives a game here. Long, so that a test of a game that answers never fails for a
    /// machine being busy; a test of a game that does not answer makes it short.
    /// </summary>
    public TimeSpan ControlTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The file this machine's nvhdr is running from; null when it is not the program itself that runs (as in a test host).</summary>
    public string? ProgramFile { get; set; }

    /// <summary>What was started to run on its own, in order.</summary>
    public List<(string Program, string[] Arguments)> Started { get; } = [];

    /// <summary>Why nothing can be started on its own on this machine; null when it can.</summary>
    public string? StartError { get; set; }

    /// <summary>The layer as <c>nvhdr install</c> leaves it, for the questions doctor asks (no files are made).</summary>
    public void AddInstalledLayer()
    {
        Files[InstalledLibrary] = "";
        Files[InstalledBuilder] = "";
        Files[InstalledMenuLibrary] = "";
        Files[InstalledManifest] = NvHdrVk.Core.Install.LayerInstall.RenderManifest(InstallCommand.ManifestTemplate(), InstalledLibrary);
    }

    public void AddSdk(string directory)
    {
        foreach (var library in new[] { "libVideoFX.so", "libVideoFXLocal.so", "libNVCVImage.so", "libnvngxruntime.so" })
        {
            Files[Path.Combine(directory, "VideoFX", "lib", library)] = "";
        }

        Files[Path.Combine(directory, "VideoFX", "external", "cuda", "lib", "libcudart.so.12")] = "";
        Files[Path.Combine(directory, "nvvfxtruehdr", "lib", "libnvVFXTrueHDR.so")] = "";
        Files[Path.Combine(directory, "nvvfxtruehdr", "include", "nvVFXTrueHDR.h")] = "#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n";
    }

    /// <summary>This machine as a command sees it.</summary>
    /// <summary>What a program run with the terminal does and exits with; none can be started when this is null.</summary>
    public Func<string, IReadOnlyList<string>, int?>? Visible { get; set; }

    /// <summary>The programs run with the terminal, in order.</summary>
    public List<(string Program, string[] Arguments)> Ran { get; } = [];

    /// <summary>
    /// What a download does: writes the file and returns null, or returns why it failed. Null, the default, is a
    /// machine without a network, on which every download fails.
    /// </summary>
    public Func<string, string, string?>? Downloader { get; set; }

    /// <summary>The URLs downloaded, in order.</summary>
    public List<string> Downloaded { get; } = [];

    /// <summary>NVIDIA's wheel as this machine's nvhdr knows it: the real one unless a test makes up its own.</summary>
    public SdkWheel.Pin Wheel { get; set; } = SdkWheel.Pinned;

    public CliHost Host() => new()
    {
        Out = Out,
        Error = Error,
        Environment = name => Environment.GetValueOrDefault(name),
        System = this,
        BaseDirectory = BaseDirectory,
        IsWindows = false, // the made-up machine is a Linux one wherever the tests run
        ProgramFile = ProgramFile,
        ControlTimeout = ControlTimeout,
        RunVisible = (program, arguments) =>
        {
            Ran.Add((program, [.. arguments]));
            return Visible?.Invoke(program, arguments);
        },
        Download = (url, path, _) =>
        {
            Downloaded.Add(url);
            return Downloader is null ? "there is no network on this made-up machine" : Downloader(url, path);
        },
        Wheel = Wheel,
        StartDetached = (program, arguments) =>
        {
            Started.Add((program, [.. arguments]));
            return StartError;
        },
    };

    public int Run(params string[] args) => CommandDispatcher.Run(args, Host());

    /// <summary>Runs a command and returns what it printed, clearing both streams for the next run.</summary>
    public (int Exit, string Out, string Error) Invoke(params string[] args)
    {
        var exit = Run(args);
        var result = (exit, Out.ToString().ReplaceLineEndings("\n"), Error.ToString().ReplaceLineEndings("\n"));
        Out.GetStringBuilder().Clear();
        Error.GetStringBuilder().Clear();
        return result;
    }

    public bool FileExists(string path) => Key(path) is not null;

    public string? ReadText(string path) => Key(path) is { } key ? Files[key] : null;

    public IReadOnlyList<string> ListDirectories(string path)
    {
        var prefix = Slashes(path).TrimEnd('/') + "/";
        return [.. Files.Keys
            .Where(f => Slashes(f).StartsWith(prefix, StringComparison.Ordinal) && Slashes(f).IndexOf('/', prefix.Length) > 0)
            .Select(f => f[..Slashes(f).IndexOf('/', prefix.Length)])
            .Distinct()
            .Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<string> ListFiles(string path)
    {
        var prefix = Slashes(path).TrimEnd('/') + "/";
        return [.. Files.Keys
            .Where(f => Slashes(f).StartsWith(prefix, StringComparison.Ordinal) && Slashes(f).IndexOf('/', prefix.Length) < 0)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The made-up machine is a Linux one wherever the tests run: on Windows what is being tested joins the parts of
    /// a path with the other stroke, and means the same file.
    /// </summary>
    private static string Slashes(string path) => path.Replace('\\', '/');

    private string? Key(string path)
    {
        if (Files.ContainsKey(path))
        {
            return path;
        }

        var wanted = Slashes(path);
        foreach (var key in Files.Keys)
        {
            if (Slashes(key) == wanted)
            {
                return key;
            }
        }

        return null;
    }

    public bool CanLoadLibrary(string name) => Libraries.Contains(name);

    /// <summary>What running TrueHDR on this machine gives; null when it cannot be tried.</summary>
    public TrueHdrCheck? TrueHdr { get; set; }

    /// <summary>The SDK the check was last asked to load.</summary>
    public NvHdrVk.Core.Sdk.SdkLocation? TrueHdrCheckedAt { get; private set; }

    public TrueHdrCheck? CheckTrueHdr(NvHdrVk.Core.Sdk.SdkLocation sdk)
    {
        TrueHdrCheckedAt = sdk;
        return TrueHdr;
    }

    /// <summary>What a program prints: by its name and first argument ("kscreen-doctor -o") where that is given, else by its name.</summary>
    public ProcessResult? Run(string fileName, params string[] arguments) =>
        arguments.Length > 0 && Programs.TryGetValue($"{fileName} {arguments[0]}", out var exact) ? exact
        : Programs.TryGetValue(fileName, out var result) ? result : null;
}
