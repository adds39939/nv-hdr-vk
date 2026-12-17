using System.Buffers;
using System.Globalization;
using System.Text.Json;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Sdk;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvVkCommon.Core.Color;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr doctor</c>: checks what the layer will need on this machine and says, in one line each, what it found.
/// A line is <c>ok</c>, a <c>note</c> (worth knowing, nothing to fix) or a <c>problem</c> (something will not work);
/// the exit code is 1 when there is any problem. It only looks: nothing is changed. The one thing it runs is TrueHDR
/// on a small picture, in a process of its own, to see that the SDK found really works.
/// </summary>
internal static class DoctorCommand
{
    private const string DriverVersionFile = "/proc/driver/nvidia/version";
    private const string DriverGpusDirectory = "/proc/driver/nvidia/gpus";

    // The driver's own libraries the SDK needs but does not bring: CUDA and the NGX loader.
    private static readonly string[] DriverLibraries = ["libcuda.so.1", "libnvidia-ngx.so.1"];

    private static readonly SearchValues<char> VersionCharacters = SearchValues.Create("0123456789.");

    public static int Run(Arguments args, CliHost host)
    {
        var settingsPath = args.Option("settings") ?? host.Paths.SettingsFile;
        args.EnsureAllConsumed();

        var report = new Report(host.Out);
        var loaded = SettingsStore.Load(settingsPath);
        var environment = EnvironmentOverrides.Parse(host.Environment, null);

        Driver(report, host.System);
        var trueHdrRuns = Sdk(report, host, loaded.File, environment);
        var layerInstalled = Layer(report, host);
        var wayland = Session(report, host);
        var inForce = SettingsResolver.Resolve(loaded.File, GameIdentity.None, environment, null, null);

        // Nothing states a peak when it moves with what the display is said to show: then a game's follows its display.
        var follows = environment.MatchDisplay
            && SettingsResolver.ResolveHdr(loaded.File, GameIdentity.None, environment, null, null, new DesktopMatch(HdrLimits.MinPeakNits, null, null)).PeakNits
                != SettingsResolver.ResolveHdr(loaded.File, GameIdentity.None, environment, null, null, new DesktopMatch(HdrLimits.MaxPeakNits, null, null)).PeakNits;

        // What KWin makes of a Proton game's pictures, and what such a game's settings come to on each display.
        var windowsHdr = PictureTreatment.ReadKwinWindowsHdr(name => host.Environment(name), host.System.ReadText);
        HdrSettings ForProton(DesktopMatch desktop) =>
            SettingsResolver.ResolveHdr(loaded.File, GameIdentity.None, environment, null, null, environment.MatchDisplay ? desktop : default);
        var hdrOutputs = Outputs(report, host.System, inForce.Overlay.PointerScale, inForce.Hdr, follows, windowsHdr, ForProton);
        var hdr = Settings(report, host, settingsPath, loaded, follows);
        Tables(report, host, hdr);
        Summary(report, layerInstalled, wayland, hdrOutputs, trueHdrRuns, hdr);

        host.Out.WriteLine();
        host.Out.WriteLine(report.Problems == 0
            ? "No problems found."
            : report.Problems == 1 ? "1 problem found." : $"{report.Problems} problems found.");
        return report.Problems == 0 ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    /// <summary>The driver's version from <c>/proc/driver/nvidia/version</c>: the first word of the NVRM line that is digits and dots.</summary>
    internal static string? ParseDriverVersion(string? text)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith("NVRM version:", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var range in line.Split(' '))
            {
                var word = line[range];
                if (word.Length >= 3 && char.IsAsciiDigit(word[0]) && word.Contains('.') && !word.ContainsAnyExcept(VersionCharacters))
                {
                    return word.ToString();
                }
            }
        }

        return null;
    }

    /// <summary>The <c>Model:</c> line of a GPU's <c>information</c> file.</summary>
    internal static string? ParseGpuModel(string? text)
    {
        const string Label = "Model:";
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(Label, StringComparison.Ordinal))
            {
                var model = line[Label.Length..].Trim();
                return model.IsEmpty ? null : model.ToString();
            }
        }

        return null;
    }

    private static void Driver(Report report, ISystemProbe system)
    {
        report.Section("GPU and driver");
        var version = ParseDriverVersion(system.ReadText(DriverVersionFile));
        if (version is null)
        {
            report.Problem($"no NVIDIA driver is loaded ({DriverVersionFile} is not there): TrueHDR needs an NVIDIA RTX GPU");
        }
        else
        {
            report.Ok($"NVIDIA driver {version}");
            int gpus = 0, rtx = 0;
            foreach (var directory in system.ListDirectories(DriverGpusDirectory))
            {
                // These are Linux paths whatever this was built for (a PCI address has ':' in it), so no Path helpers.
                if (ParseGpuModel(system.ReadText(directory + "/information")) is { } model)
                {
                    gpus++;
                    var gpu = $"{model} ({directory[(directory.LastIndexOf('/') + 1)..]})";
                    if (model.Contains("RTX", StringComparison.OrdinalIgnoreCase))
                    {
                        rtx++;
                        report.Ok(gpu);
                    }
                    else
                    {
                        report.Note($"{gpu} is not an RTX GPU: TrueHDR will not load on it");
                    }
                }
            }

            if (gpus == 0)
            {
                report.Problem($"the driver lists no GPU under {DriverGpusDirectory}");
            }
            else if (rtx == 0)
            {
                report.Problem("no RTX GPU: TrueHDR needs one, and without TrueHDR a game's picture is only shown inside HDR as it is");
            }
        }

        foreach (var library in DriverLibraries)
        {
            if (system.CanLoadLibrary(library))
            {
                report.Ok($"{library} loads");
            }
            else
            {
                report.Problem($"{library} does not load: it comes with the NVIDIA driver's user-space libraries and TrueHDR needs it");
            }
        }
    }

    /// <summary>
    /// What all of the above comes to for a game, in a sentence or two: the question the rest is asked for. Nothing
    /// here is counted as a problem a second time.
    /// </summary>
    private static void Summary(Report report, bool layerInstalled, bool wayland, int? hdrOutputs, bool? trueHdrRuns, in HdrSettings hdr)
    {
        report.Section($"A game started with {LayerInstall.EnableVariable}=1");
        if (!layerInstalled)
        {
            report.Note("is not touched: the layer is not installed (above)");
            return;
        }

        if (!wayland || hdrOutputs == 0)
        {
            report.Note(!wayland
                ? "is left as it is: there is no HDR for it outside a Wayland session (or gamescope --hdr-enabled)"
                : "is left as it is: no display has HDR switched on");
            return;
        }

        if (!hdr.Enabled)
        {
            report.Note("is presented in HDR10 as SDR, unconverted: hdr.enabled is off (the menu and 'nvhdr ctl toggle' turn it on while a game runs)");
        }
        else if (trueHdrRuns == false)
        {
            // A note, not a problem: the problem is counted once, where it was found.
            report.Note("is shown inside HDR as SDR, unconverted: TrueHDR cannot be had on this machine yet (NVIDIA VFX SDK, above)");
        }
        else
        {
            report.Ok(trueHdrRuns == true
                ? "is converted by TrueHDR, once the table for its settings is built, which the first time takes a moment: until then it is shown as SDR"
                : "is converted by TrueHDR if TrueHDR runs here, which was not tried; otherwise it is shown inside HDR as SDR");
        }

        report.Note("provided its window is a Wayland one and it draws SDR. A Proton game's is with PROTON_ENABLE_WAYLAND=1 on a Proton build that has Wine's Wayland driver, or inside gamescope --hdr-enabled; why a game was left alone is in the log and on the menu's Status page");
    }

    /// <summary>Returns whether TrueHDR was seen to run: null when it was not tried.</summary>
    private static bool? Sdk(Report report, CliHost host, SettingsFile file, EnvironmentOverrides environment)
    {
        report.Section("NVIDIA VFX SDK");
        var search = SdkLocator.Find(environment.SdkPath, file.Sdk.Path, host.Paths.InstalledSdkDirectory, host.BaseDirectory, host.System.FileExists);
        foreach (var tried in search.Tried)
        {
            // A place the user named is always worth a line; the default places only when nothing was found anywhere.
            if (tried.Missing is not null && (tried.Stated || search.Location is null))
            {
                report.Note($"{tried.Directory} (from {SdkLocator.Describe(tried.Source)}) is not a usable SDK: {tried.Missing}");
            }
        }

        if (search.Location is not { } sdk)
        {
            // A directory there that nvhdr did not make is never replaced: it has to be moved first.
            var installed = host.Paths.InstalledSdkDirectory;
            var inTheWay = installed is not null && Directory.Exists(installed) && !host.System.FileExists(Path.Combine(installed, SdkSubset.MarkerFileName));
            report.Problem(inTheWay
                ? $"the SDK with the TrueHDR feature was not found, and {installed}, which 'nvhdr install' did not make, is in the way: move it away and run 'nvhdr install' from a release, which includes the SDK. Without it nothing is converted: games are shown inside HDR as SDR"
                : "the SDK with the TrueHDR feature was not found: 'nvhdr install' from a release installs it, 'nvhdr install --sdk <directory>' takes one that is on this machine, and NV_HDR_VK_SDK or sdk.path say where one is. Without it nothing is converted: games are shown inside HDR as SDR");
            return false;
        }

        report.Ok($"core in {sdk.CoreDirectory} (found through {SdkLocator.Describe(sdk.Source)})");
        var version = SdkLocator.ReadFeatureVersion(host.System.ReadText(sdk.FeatureHeader));
        report.Ok($"TrueHDR feature{(version is null ? "" : " " + version)} in {sdk.FeatureDirectory}");
        if (!host.System.FileExists(Path.Combine(sdk.CudaLibraryDirectory, "libcudart.so.12")))
        {
            report.Problem($"the SDK's CUDA runtime is missing: no {Path.Combine(sdk.CudaLibraryDirectory, "libcudart.so.12")}");
            return false;
        }

        // A game is not started from this shell, and a Proton game runs in a container that has the home directory
        // and little else of the machine: the copy 'nvhdr install' makes is the one every game finds.
        if (sdk.Source != SdkSource.Installed)
        {
            report.Note($"this SDK was found through {SdkLocator.Describe(sdk.Source)}, which a game may not have: a Proton game runs in the Steam Runtime's container, where only the home directory is the machine's. 'nvhdr install' copies what TrueHDR loads of it to {host.Paths.InstalledSdkDirectory ?? "the data directory"}, where every game finds it");
        }

        // The files being there is not the SDK working: load it and convert a picture, in a process of its own.
        switch (host.System.CheckTrueHdr(sdk))
        {
            case { Works: true } check:
                report.Ok($"TrueHDR runs: {check.Detail}");
                return true;
            case { } check:
                report.Problem($"TrueHDR does not run: {check.Detail}");
                return false;
            default:
                report.Note("TrueHDR was not run to check it (that needs the published nvhdr on Linux)");
                return null;
        }
    }

    /// <summary>Returns whether the layer is where the loader finds it.</summary>
    private static bool Layer(Report report, CliHost host)
    {
        report.Section("Vulkan layer");
        if (host.Paths.InstalledLayerManifest is not { } manifestPath)
        {
            report.Problem("no home directory (neither XDG_DATA_HOME nor HOME is set), so no layer can be installed");
            return false;
        }

        var json = host.System.ReadText(manifestPath);
        var inContainer = false;
        if (json is null && InContainer(host) && ManifestInContainer(host) is { } shown)
        {
            // The Steam Runtime's container hides the user's own directory of layers and lists every layer of the
            // host under names of its own, in a directory of its own.
            report.Note($"inside the container the host's layers are listed in {Path.GetDirectoryName(shown.Path)}: this one is {Path.GetFileName(shown.Path)} there");
            (manifestPath, json, inContainer) = (shown.Path, shown.Json, true);
        }

        if (json is null)
        {
            report.Problem(InContainer(host)
                ? $"the layer is not among the layers the container lists, and {manifestPath} is not there: run 'nvhdr install' outside the container"
                : $"the layer is not installed ({manifestPath} is not there): run 'nvhdr install'");
            return false;
        }

        var installed = false;
        var manifest = LayerInstall.ReadManifest(json);
        if (manifest.Error is not null)
        {
            report.Problem($"{manifestPath} cannot be used: {manifest.Error}. Run 'nvhdr install' again");
        }
        else if (!host.System.FileExists(manifest.LibraryPath!))
        {
            report.Problem($"{manifestPath} names {manifest.LibraryPath}, which is not there: run 'nvhdr install' again");
        }
        else
        {
            installed = true;
            report.Ok($"installed: {manifest.LibraryPath}");
            report.Note($"a game uses it when started with {LayerInstall.EnableVariable}=1 (Steam launch options: {LayerInstall.EnableVariable}=1 %command%)");

            // Where the layer looks for the program that builds TrueHDR's tables: in the data directory, which is
            // where 'nvhdr install' puts the library too, whatever library the manifest names.
            var builder = host.Paths.InstalledBuilder;
            if (builder is not null && host.System.FileExists(builder))
            {
                report.Ok($"table builder installed: {builder}");
            }
            else
            {
                report.Problem($"the table builder is not installed ({builder ?? "there is no data directory"} is not there), so games are shown as SDR and not converted by TrueHDR: run 'nvhdr install' again, from the published nvhdr");
            }

            // Dear ImGui's library, which draws the menu: the layer looks beside its own file, then in the data
            // directory.
            var beside = Path.GetDirectoryName(manifest.LibraryPath) is { Length: > 0 } directory ? Path.Combine(directory, LayerInstall.MenuLibraryFileName) : null;
            var menu = beside is not null && host.System.FileExists(beside) ? beside : host.Paths.InstalledMenuLibrary;
            if (menu is not null && host.System.FileExists(menu))
            {
                report.Ok($"menu library installed: {menu}");
            }
            else
            {
                report.Problem($"the library that draws the menu is not installed ({menu ?? beside ?? "there is no data directory"} is not there), so the menu does not open: run 'nvhdr install' again, with the layer as it was published");
            }
        }

        if (InstallCommand.RelativeDataHome(host) is { } relative)
        {
            report.Problem(InstallCommand.RelativeDataHomeAdvice(relative));
        }

        // The loader asks only whether the variable exists: 0 and an empty value switch the layer off too.
        if (host.Environment(LayerInstall.DisableVariable) is not null)
        {
            report.Note($"{LayerInstall.DisableVariable} is set in this environment: the layer stays off for anything started from it, whatever its value");
        }

        OtherLayers(report, host, manifestPath, inContainer);
        LastGame(report, host);
        return installed;
    }

    /// <summary>True inside the Steam Runtime's container, or Flatpak's: what is outside the home directory is not the machine's.</summary>
    private static bool InContainer(CliHost host) =>
        host.System.FileExists("/run/host/container-manager") || !string.IsNullOrEmpty(host.Environment("PRESSURE_VESSEL_RUNTIME"));

    /// <summary>
    /// This layer's manifest among those of <c>XDG_DATA_DIRS</c>: where the Steam Runtime's container puts the
    /// host's layers (<c>/usr/lib/pressure-vessel/overrides/share/vulkan/implicit_layer.d/00-x86_64-linux-gnu.json</c>
    /// and so on), having hidden the directory they came from.
    /// </summary>
    private static (string Path, string Json)? ManifestInContainer(CliHost host)
    {
        foreach (var data in (host.Environment("XDG_DATA_DIRS") ?? string.Empty).Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var file in host.System.ListFiles(Path.Combine(data, "vulkan", "implicit_layer.d")))
            {
                if (file.EndsWith(".json", StringComparison.Ordinal) && host.System.ReadText(file) is { } text
                    && LayerInstall.ManifestLayerNames(text).Contains(LayerInstall.LayerName))
                {
                    return (file, text);
                }
            }
        }

        return null;
    }

    /// <summary>What the layer's own log says it did with the swapchains of the game that ran last: converted, or why not.</summary>
    private static void LastGame(Report report, CliHost host)
    {
        if (host.Paths.StateDirectory is not { } state)
        {
            return;
        }

        var log = System.IO.Path.Combine(state, LayerLogReport.LogFileName);
        foreach (var decision in LayerLogReport.LastGame(host.System.ReadText(log)))
        {
            var subject = $"last game through the layer ({decision.Game}, process {decision.ProcessId}), {decision.Request}";
            if (decision.Refusal == ConversionRefusal.None)
            {
                report.Ok($"{subject}: converted to HDR10");
            }
            else
            {
                var why = decision.Refusal is { } known ? known.Describe() : "A reason this version of nvhdr does not know: the layer installed is newer.";
                report.Note($"{subject}: not converted ({decision.Code}). {why} More in {log}");
            }
        }
    }

    /// <summary>Returns whether this is a Wayland session.</summary>
    private static bool Session(Report report, CliHost host)
    {
        report.Section("Session");
        var type = host.Environment("XDG_SESSION_TYPE");
        var wayland = host.Environment("WAYLAND_DISPLAY");
        var desktop = host.Environment("XDG_CURRENT_DESKTOP");
        if (!string.IsNullOrEmpty(wayland))
        {
            report.Ok($"Wayland session ({wayland}){(string.IsNullOrEmpty(desktop) ? "" : ", desktop " + desktop)}");
        }
        else
        {
            report.Problem($"not a Wayland session (XDG_SESSION_TYPE={(string.IsNullOrEmpty(type) ? "unset" : type)}, WAYLAND_DISPLAY unset): HDR surfaces are only offered to Wayland clients");
        }

        if (!string.IsNullOrEmpty(host.Environment("DISPLAY")))
        {
            report.Note("X11 is available too (DISPLAY is set). A game that opens an X11 window gets no HDR surface: under Proton, set PROTON_ENABLE_WAYLAND=1");
        }

        if (!string.IsNullOrEmpty(host.Environment("GAMESCOPE_WAYLAND_DISPLAY")))
        {
            report.Note("running inside gamescope: its own HDR settings decide what reaches the display");
        }

        if (InContainer(host))
        {
            report.Note("running inside a container (Steam Runtime or Flatpak): only files under the home directory are shared with the host");
        }

        Proton(report, host);
        return !string.IsNullOrEmpty(wayland);
    }

    /// <summary>
    /// The Proton builds here that can give a game a Wayland window: without one a Proton game is on XWayland, which
    /// has no HDR. Valve's own builds had no Wayland driver in December 2026; GE-Proton and proton-cachyos do.
    /// </summary>
    private static void Proton(Report report, CliHost host)
    {
        if (host.Environment("HOME") is not { Length: > 0 } home)
        {
            return;
        }

        var builds = 0;
        var withWayland = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in new[]
                 {
                     Path.Combine(home, ".local", "share", "Steam", "compatibilitytools.d"),
                     Path.Combine(home, ".steam", "root", "compatibilitytools.d"),
                     "/usr/share/steam/compatibilitytools.d",
                     Path.Combine(home, ".local", "share", "Steam", "steamapps", "common"),
                 })
        {
            foreach (var directory in host.System.ListDirectories(root))
            {
                if (!host.System.FileExists(Path.Combine(directory, "proton")) || !seen.Add(Path.GetFileName(directory)))
                {
                    continue;
                }

                builds++;
                if (host.System.FileExists(Path.Combine(directory, "files", "lib", "wine", "x86_64-unix", "winewayland.so"))
                    || host.System.FileExists(Path.Combine(directory, "dist", "lib64", "wine", "x86_64-unix", "winewayland.so")))
                {
                    withWayland.Add(Path.GetFileName(directory));
                }
            }
        }

        if (withWayland.Count > 0)
        {
            report.Ok($"Proton with Wine's Wayland driver: {string.Join(", ", withWayland)}. With one of these and PROTON_ENABLE_WAYLAND=1 a Proton game's window is a Wayland one");
        }
        else if (builds > 0)
        {
            report.Note($"none of the {builds} Proton builds found has Wine's Wayland driver, so a Proton game's window is XWayland's, which has no HDR. GE-Proton and proton-cachyos have it (then: PROTON_ENABLE_WAYLAND=1 {LayerInstall.EnableVariable}=1 %command%); or run the game inside gamescope --hdr-enabled");
        }
    }

    /// <summary>
    /// The implicit layers the loader knows besides this one, by their manifests, and on which side of this one each
    /// is. The loader looks in the configuration directories and <c>/etc</c> first, then in the user's data directory
    /// (this layer's), then in the system's; what it finds first is nearest the game, and within one directory the
    /// order is the directory's own. Inside a container every layer is in the one directory the container made.
    /// </summary>
    private static void OtherLayers(Report report, CliHost host, string manifestPath, bool inContainer)
    {
        var own = Path.GetDirectoryName(manifestPath)!;
        var names = new List<string>();
        var above = new List<string>();
        var beside = new List<string>();
        string[] before = Path.GetDirectoryName(host.Paths.ConfigDirectory) is { Length: > 0 } config
            ? [Path.Combine(config, "vulkan", "implicit_layer.d"), "/etc/xdg/vulkan/implicit_layer.d", "/etc/vulkan/implicit_layer.d"]
            : ["/etc/xdg/vulkan/implicit_layer.d", "/etc/vulkan/implicit_layer.d"];
        string[] directories = inContainer ? [own] : [.. before, own, "/usr/local/share/vulkan/implicit_layer.d", "/usr/share/vulkan/implicit_layer.d"];
        foreach (var directory in directories)
        {
            foreach (var file in host.System.ListFiles(directory))
            {
                if (!file.EndsWith(".json", StringComparison.Ordinal) || host.System.ReadText(file) is not { } text)
                {
                    continue;
                }

                foreach (var name in LayerInstall.ManifestLayerNames(text))
                {
                    // 32-bit twins say nothing new.
                    if (name != LayerInstall.LayerName && !names.Contains(name)
                        && !name.EndsWith("_32", StringComparison.Ordinal) && !name.EndsWith("_x86", StringComparison.Ordinal))
                    {
                        names.Add(name);
                        if (directory == own)
                        {
                            beside.Add(name);
                        }
                        else if (Array.IndexOf(before, directory) >= 0)
                        {
                            above.Add(name);
                        }
                    }
                }
            }
        }

        if (names.Count > 0)
        {
            var order = inContainer
                ? "They are all in the container's one directory: which side of this one each is on is the directory's order"
                : "The loader puts this one above the system's (nearer the game)"
                    + (above.Count > 0 ? $", and below {string.Join(", ", above)}, whose {(above.Count == 1 ? "manifest is" : "manifests are")} in a configuration directory" : string.Empty)
                    + (beside.Count > 0 ? $"; {string.Join(", ", beside)} {(beside.Count == 1 ? "is" : "are")} in this one's directory, where the order is the directory's" : string.Empty);
            report.Ok($"other implicit layers here: {string.Join(", ", names.Take(MaxLayersListed))}{(names.Count > MaxLayersListed ? $" and {names.Count - MaxLayersListed} more" : "")}. {order}");
        }

        if (names.Contains(LayerInstall.FrameGenerationLayerName))
        {
            report.Note($"nv-vfg-vk is installed too. For both in one game, frames generated first and each of them converted to HDR, its launch options: {LayerInstall.WithFrameGenerationLaunchOptions}. "
                + "Turned on by their own variables, which of the two is nearer the game is chance. Above nv-vfg-vk this layer hands it HDR10 pictures, with this layer's menu in them: nv-vfg-vk generates frames from them from 1.2.0, and none before");
        }
    }

    private const int MaxLayersListed = 12;

    /// <summary>
    /// Each output's peak brightness as the desktop takes it to be, from <c>kscreen-doctor -o</c>, whose JSON does
    /// not say it: the value the user overrode it with where there is one ("Peak brightness: unknown, overridden
    /// with: 800 nits"). An output without a number has no entry. The text is another program's, written for
    /// people: what is not understood is passed over.
    /// </summary>
    internal static Dictionary<string, double> ParseOutputPeaks(string? text)
    {
        var peaks = new Dictionary<string, double>(StringComparer.Ordinal);
        if (text is null)
        {
            return peaks;
        }

        string? output = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = WithoutColours(raw).Trim();
            if (line.StartsWith("Output:", StringComparison.Ordinal))
            {
                // "Output: 1 HDMI-A-1 <uuid>"
                var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                output = words.Length >= 3 ? words[2] : null;
            }
            else if (output is not null && line.StartsWith(PeakLabel, StringComparison.Ordinal))
            {
                var said = line[PeakLabel.Length..];
                var overridden = said.IndexOf(OverriddenLabel, StringComparison.Ordinal);
                var words = (overridden >= 0 ? said[(overridden + OverriddenLabel.Length)..] : said).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && double.TryParse(words[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var nits) && double.IsFinite(nits) && nits > 0)
                {
                    peaks[output] = nits;
                }
            }
        }

        return peaks;
    }

    private const string PeakLabel = "Peak brightness:";
    private const string OverriddenLabel = "overridden with:";

    /// <summary>A line without the terminal's colour sequences (ESC [ ... m), which kscreen-doctor writes even to a pipe.</summary>
    private static string WithoutColours(string line)
    {
        if (!line.Contains('\u001b', StringComparison.Ordinal))
        {
            return line;
        }

        var plain = new System.Text.StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\u001b' && i + 1 < line.Length && line[i + 1] == '[')
            {
                i += 2;
                while (i < line.Length && !char.IsAsciiLetter(line[i]))
                {
                    i++;
                }

                continue;
            }

            plain.Append(line[i]);
        }

        return plain.ToString();
    }

    /// <summary>PQ's reference white, which KWin shows at the output's SDR brightness.</summary>
    private const double ReferenceWhiteNits = 203;

    /// <summary>
    /// What the desktop's brightness settings for an HDR output make of the layer's nits, and what to set so that
    /// the two agree; null when they do, or nothing is known. KWin shows what a surface presents as 203 nits at the
    /// output's "SDR brightness", scales the rest with it, and compresses what then exceeds the output's peak (found
    /// in KWin's source by this project's sister, not measured with a meter).
    /// </summary>
    /// <param name="name">The output's.</param>
    /// <param name="sdr">Its "SDR brightness", in nits.</param>
    /// <param name="peak">Its peak as the desktop takes it to be, where that is known.</param>
    /// <param name="hdr">The settings in force.</param>
    /// <param name="follows">Nothing states <c>hdr.peakNits</c>: a game's follows what its display is said to show.</param>
    /// <param name="windowsReference">kwinrc's <c>Reference</c> for Windows applications, where it is set: what a Proton game's reference white is.</param>
    internal static string? BrightnessAdvice(string name, double sdr, double? peak, in HdrSettings hdr, bool follows, float? windowsReference = null)
    {
        static bool Near(double a, double b) => Math.Abs(a - b) <= 0.05 * b;

        if (!(sdr > 0))
        {
            return null;
        }

        // Where in the layer's nits the display's peak is reached, and the setting that is that.
        var asSet = Near(sdr, ReferenceWhiteNits);
        var reached = peak is { } known ? known * ReferenceWhiteNits / sdr : 0;
        var match = peak is { } nits ? new DisplayLuminance((float)nits, (float)sdr).PeakSetting : null;
        string? ofThePeak = null;
        if (match is { } matching)
        {
            if (follows)
            {
                ofThePeak = asSet ? null : FormattableString.Invariant($"hdr.peakNits is not set, so a game's follows the display: {matching}{(reached < HdrLimits.MinPeakNits ? ", the least it can be" : string.Empty)}");
            }
            else if (hdr.PeakNits != matching && !Near(hdr.PeakNits, reached))
            {
                ofThePeak = FormattableString.Invariant($"hdr.peakNits is {hdr.PeakNits}: {(hdr.PeakNits > reached ? "what is above the display's peak is compressed into it" : "the display's brightest is not used")}. To match the display: nvhdr settings set hdr.peakNits {matching}, or nvhdr settings unset hdr.peakNits to have it follow the display");
            }
        }

        if (asSet)
        {
            return ofThePeak is null ? null : FormattableString.Invariant($"{name}: the desktop takes the display's peak to be {peak:0} nits and {ofThePeak}");
        }

        var text = new System.Text.StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{name}: KWin shows what a native game presents as 203 nits at the desktop's SDR brightness, {sdr:0} nits here, so everything the layer writes is shown {sdr / ReferenceWhiteNits:0.0#} times as bright");
        if (peak is { } said)
        {
            text.Append(CultureInfo.InvariantCulture, $", and the display's peak ({said:0} nits) is reached at {reached:0} of the layer's nits");
        }

        if (ofThePeak is not null)
        {
            text.Append(". ").Append(ofThePeak);
        }

        text.Append(CultureInfo.InvariantCulture, $". For a native game's nits to be the display's: kscreen-doctor output.{name}.sdr-brightness.203 (the desktop's SDR windows get dimmer with it");
        text.Append(windowsReference is { } windows && Math.Abs(windows - DisplayLuminance.PqReferenceNits) > 0.05 * DisplayLuminance.PqReferenceNits
            ? FormattableString.Invariant($", and so do Proton games, whose {windows:0} nits kwinrc then has shown at 203, until KDE's HDR calibration is run again)")
            : ")");
        return text.ToString();
    }

    /// <summary>
    /// What KWin makes of a Proton game's pictures on an HDR output, and what the game's settings come to there: KWin
    /// treats Wine's programs as Windows applications, whose reference white and peak are kwinrc's
    /// (<see cref="PictureTreatment"/>), and the layer follows them. Null where nothing is known of the output.
    /// </summary>
    /// <param name="forProton">The settings in force for a Proton game, given what the desktop makes the defaults.</param>
    internal static string? WindowsApplicationAdvice(string name, double sdr, double? peak, (float? Reference, float? MaxLuminance) kwin, Func<DesktopMatch, HdrSettings> forProton)
    {
        ArgumentNullException.ThrowIfNull(forProton);
        if (!(sdr > 0))
        {
            return null;
        }

        var treatment = new PictureTreatment(true, kwin.Reference ?? DisplayLuminance.PqReferenceNits, kwin.MaxLuminance ?? PictureTreatment.WindowsDefaultMaxNits);
        var display = treatment.On(new DisplayLuminance((float)(peak ?? 0), (float)sdr));
        var game = forProton(new DesktopMatch(display.PeakSetting, treatment.MiddleGreySetting, treatment.PaperWhiteSetting));
        var reference = treatment.ReferenceNits;
        var text = new System.Text.StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{name}: KWin treats a Proton game as a Windows application, whatever the layer's metadata says, and ");
        text.Append(kwin.Reference is null && kwin.MaxLuminance is null
            ? FormattableString.Invariant($"with nothing in kwinrc's [{PictureTreatment.KwinGroup}] takes its pictures' reference white to be {reference:0} nits and their peak {treatment.MaxNits:0}")
            : FormattableString.Invariant($"takes its pictures' reference white and peak from kwinrc's [{PictureTreatment.KwinGroup}], Reference {reference:0} and MaxLuminance {treatment.MaxNits:0}"));
        text.Append(CultureInfo.InvariantCulture, $": what it presents as {reference:0} nits is shown at the SDR brightness, {sdr:0} nits here");
        text.Append(Math.Abs(sdr - reference) <= 0.05 * reference ? ", so its nits are the display's" : FormattableString.Invariant($", so it is shown {sdr / reference:0.0#} times as bright as written"));
        text.Append(CultureInfo.InvariantCulture, $". A Proton game's peak comes to {game.PeakNits}, its middle grey to {game.MiddleGrey} and its paper white to {game.PaperWhiteNits:0}");
        if (peak is { } most && display.Compressed)
        {
            text.Append(CultureInfo.InvariantCulture, $". KWin compresses its every picture into the display's {most:0} nits, mid-tones as well: ticking \"Assume Windows HDR applications are calibrated for this screen\" at the end of KDE's HDR calibration (System Settings > Display & Monitor) sets kwinrc to match the display");
        }

        return text.ToString();
    }

    private static int? Outputs(
        Report report, ISystemProbe system, float pointerScale, in HdrSettings inForce, bool follows, (float? Reference, float? MaxLuminance) windowsHdr, Func<DesktopMatch, HdrSettings> forProton)
    {
        report.Section("Outputs");
        var result = system.Run("kscreen-doctor", "-j");
        if (result is not { ExitCode: 0 } ran)
        {
            report.Note("kscreen-doctor did not run, so the outputs' HDR state was not checked (it is KDE Plasma's tool; other desktops are not checked yet)");
            return null;
        }

        var peaks = ParseOutputPeaks(system.Run("kscreen-doctor", "-o") is { ExitCode: 0 } listed ? listed.Output : null);
        var advice = new List<string>();

        int enabled = 0, hdr = 0;
        var largestScale = 0.0;
        try
        {
            // Nothing below assumes a value's kind: this is another program's output, and may be any JSON at all.
            using var document = JsonDocument.Parse(ran.Output);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("outputs", out var outputs)
                || outputs.ValueKind != JsonValueKind.Array)
            {
                report.Note("kscreen-doctor's answer has no list of outputs");
                return null;
            }

            foreach (var output in outputs.EnumerateArray())
            {
                if (output.ValueKind != JsonValueKind.Object || !Bool(output, "enabled") || !Bool(output, "connected", missing: true))
                {
                    continue;
                }

                enabled++;
                var name = output.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "?";
                var size = output.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Object
                    && Number(s, "width") is { } width && Number(s, "height") is { } height
                    ? FormattableString.Invariant($" {width:0}x{height:0}")
                    : "";
                var scaled = "";
                if (Number(output, "scale") is { } scale and >= OverlaySettings.MinPointerScale and <= OverlaySettings.MaxPointerScale)
                {
                    largestScale = Math.Max(largestScale, scale);
                    scaled = FormattableString.Invariant($", scale {scale:0.##}");
                }

                if (Bool(output, "hdr"))
                {
                    hdr++;
                    var sdr = Number(output, "sdr-brightness") is { } nits
                        ? FormattableString.Invariant($", SDR content shown at {nits:0} nits")
                        : "";
                    var peak = name is not null && peaks.TryGetValue(name, out var stated) ? stated : (double?)null;
                    var peaked = peak is { } p ? FormattableString.Invariant($", peak {p:0} nits") : "";
                    report.Ok($"{name}{size}: HDR on{(Bool(output, "wcg") ? ", wide colour gamut on" : "")}{sdr}{peaked}{scaled}");
                    if (Number(output, "sdr-brightness") is { } brightness)
                    {
                        if (BrightnessAdvice(name ?? "?", brightness, peak, inForce, follows, windowsHdr.Reference) is { } said)
                        {
                            advice.Add(said);
                        }

                        if (WindowsApplicationAdvice(name ?? "?", brightness, peak, windowsHdr, forProton) is { } proton)
                        {
                            advice.Add(proton);
                        }
                    }
                }
                else
                {
                    report.Note($"{name}{size}: HDR off{scaled}. Turn it on in System Settings > Display & Monitor, or: kscreen-doctor output.{name}.hdr.enable");
                }
            }
        }
        catch (JsonException)
        {
            report.Note("kscreen-doctor's answer could not be read as JSON");
            return null;
        }

        foreach (var said in advice)
        {
            report.Note(said);
        }

        if (enabled == 0)
        {
            report.Note("kscreen-doctor lists no enabled output");
        }
        else if (hdr == 0)
        {
            report.Problem("no output has HDR switched on, so there is nothing to convert for");
        }

        // A Wayland pointer is told in the desktop's units, and the menu has to be told how large those are where it
        // follows the game's pointer: where it has the mouse to itself, it moves its cursor by as much as the mouse.
        if (largestScale != 0 && Math.Abs(largestScale - pointerScale) > 0.005)
        {
            report.Note(FormattableString.Invariant(
                $"the largest display scale is {largestScale:0.##} and overlay.pointerScale is {pointerScale:0.##}: where the menu cannot have the mouse to itself (a desktop without the layer-shell protocol, or {EnvironmentOverrides.MenuCaptureVariable}=0), its pointer will be off in games the desktop scales (every Proton game). Set it: nvhdr settings set overlay.pointerScale {largestScale:0.##}"));
        }

        return hdr;
    }

    private static bool Bool(JsonElement element, string name, bool missing = false) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.True
            : missing;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : null;

    /// <summary>The settings file and what is in force; returns the conversion settings in force for a game with no profile.</summary>
    private static HdrSettings Settings(Report report, CliHost host, string? path, SettingsLoadResult loaded, bool follows)
    {
        report.Section("Settings");
        if (path is null)
        {
            report.Note("no settings file location: neither XDG_CONFIG_HOME nor HOME is set. The defaults apply");
        }
        else if (!loaded.Exists)
        {
            report.Ok($"{path} does not exist yet: the defaults apply");
        }
        else if (loaded.Error is not null)
        {
            report.Problem($"{path} is not usable, so the defaults apply: {loaded.Error}");
        }
        else
        {
            report.Ok(path);
        }

        var notes = new List<string>();
        foreach (var unknown in loaded.Unknown)
        {
            notes.Add($"{unknown} is not a setting this version knows; it is ignored");
        }

        var environment = EnvironmentOverrides.Parse(host.Environment, notes);
        var resolved = SettingsResolver.Resolve(loaded.File, GameIdentity.None, environment, null, notes);
        foreach (var note in notes)
        {
            report.Note(note);
        }

        var hdr = resolved.Hdr;
        report.Ok(FormattableString.Invariant(
            $"in force: {(hdr.Enabled ? "on" : "off")}, peak {hdr.PeakNits} nits, middle grey {hdr.MiddleGrey}, contrast {hdr.Contrast}%, saturation {hdr.Saturation}%, paper white {hdr.PaperWhiteNits:0.#} nits, menu key {(resolved.MenuKey.IsBound ? resolved.MenuKey.ToString() : "none")}"));
        if (follows)
        {
            report.Note($"hdr.peakNits is not set: in a game it follows what the desktop says the game's display shows, where the desktop says ({EnvironmentOverrides.MatchDisplayVariable}=0 stops that)");
        }

        return hdr;
    }

    /// <summary>
    /// The cache of TrueHDR's tables: where it is, what is in it, and whether the last build of the table for the
    /// settings in force failed. Only the tables' headers are read.
    /// </summary>
    private static void Tables(Report report, CliHost host, in HdrSettings hdr)
    {
        report.Section("TrueHDR tables");
        if (TrueHdrTableCache.DirectoryFor(host.Paths) is not { } directory)
        {
            report.Note("no cache directory: neither XDG_CACHE_HOME nor HOME is set, so a table cannot be kept and TrueHDR cannot be used by a game");
            return;
        }

        var files = TableFiles(directory);
        var inForce = TrueHdrTableKey.Of(hdr);
        var inForcePath = Path.Combine(directory, inForce.FileName);
        var inForceUsable = false;
        if (files.Count == 0)
        {
            report.Ok($"{directory}: no table yet. One is built, in a moment, the first time a game needs it");
        }
        else
        {
            var bytes = files.Sum(static f => f.Bytes);
            report.Ok(FormattableString.Invariant($"{directory}: {files.Count} {(files.Count == 1 ? "table" : "tables")}, {bytes / (1024.0 * 1024.0):0} MiB"));
        }

        foreach (var file in files.Take(TrueHdrTableCache.MaxTables))
        {
            var status = TrueHdrTableFile.ReadHeader(file.Path, out var key, out var sdk, out var detail);
            var which = file.Path == inForcePath && key == inForce ? " (the settings in force)" : "";
            switch (status)
            {
                case TableFileStatus.Ok when Path.GetFileName(file.Path) != key.FileName:
                    report.Note($"{Path.GetFileName(file.Path)}: not usable, it holds the table for {key} and not the one it is named for. It is built again when a game needs it");
                    break;
                case TableFileStatus.Ok:
                    inForceUsable |= which.Length > 0;
                    report.Ok($"{key}{which}: current, built with SDK {(sdk.Version.Length > 0 ? sdk.Version : "of an unknown version")}");
                    break;
                case TableFileStatus.Stale:
                    report.Note($"{key}{which}: stale, {detail}. It is built again when a game needs it");
                    break;
                default:
                    report.Note($"{Path.GetFileName(file.Path)}: not usable, {detail}. It is built again when a game needs it");
                    break;
            }
        }

        if (files.Count > TrueHdrTableCache.MaxTables)
        {
            report.Note($"and {files.Count - TrueHdrTableCache.MaxTables} more, not listed");
        }

        // The record a failed build leaves is removed by one that works, so one that is there is the latest word.
        if (TrueHdrTableFile.ReadFailure(inForcePath) is { } failure)
        {
            var text = $"the last build of the table for the settings in force ({inForce}) failed: {failure}";
            if (inForceUsable || !hdr.Enabled)
            {
                // Old news: the table is there all the same, or the settings have conversion off.
                report.Note(text);
            }
            else
            {
                report.Problem($"{text}. Games are shown as SDR until it can be built; a game tries again the next time it is started");
            }
        }
    }

    /// <summary>The table files of a cache directory with their sizes, newest first; none when it is not there or cannot be listed.</summary>
    private static List<(string Path, long Bytes)> TableFiles(string directory)
    {
        try
        {
            var folder = new DirectoryInfo(directory);
            if (!folder.Exists)
            {
                return [];
            }

            // Everything asked of a file is asked here: one that goes away meanwhile (a builder trimming the cache)
            // is an error of this listing, not of the report.
            var files = new List<(string Path, long Bytes, DateTime Written)>();
            foreach (var file in folder.EnumerateFiles())
            {
                if (file.Name.EndsWith(TrueHdrTableFile.Extension, StringComparison.Ordinal))
                {
                    files.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
                }
            }

            files.Sort(static (a, b) =>
            {
                var byTime = b.Written.CompareTo(a.Written);
                return byTime != 0 ? byTime : string.CompareOrdinal(a.Path, b.Path);
            });
            return [.. files.Select(static f => (f.Path, f.Bytes))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private enum Mark
    {
        Ok,
        Note,
        Problem,
    }

    private sealed class Report(TextWriter output)
    {
        private bool _any;

        public int Problems { get; private set; }

        public void Section(string title)
        {
            if (_any)
            {
                output.WriteLine();
            }

            _any = true;
            output.WriteLine(title);
        }

        public void Ok(string text) => Line(Mark.Ok, text);

        public void Note(string text) => Line(Mark.Note, text);

        public void Problem(string text) => Line(Mark.Problem, text);

        private void Line(Mark mark, string text)
        {
            if (mark == Mark.Problem)
            {
                Problems++;
            }

            output.WriteLine($"  {mark switch { Mark.Ok => "ok     ", Mark.Note => "note   ", _ => "problem" }}  {text}");
        }
    }
}
