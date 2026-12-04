using System.Reflection;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Sdk;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr install</c> and <c>nvhdr uninstall</c>: the layer's library goes under the user's data directory, with this
/// program beside it (the layer runs it to have TrueHDR's tables built outside the game), and the layer's manifest
/// where the Vulkan loader looks for a user's implicit layers. Everything is under the home directory, which is what
/// the Steam Runtime container shares with the host. So is the copy of what TrueHDR loads of NVIDIA's VFX SDK: the
/// libraries a release includes, once NVIDIA's licence terms for them are accepted, or an SDK on the machine (a game in
/// the container sees nothing under <c>/opt</c> or on another disk). Nothing else is touched, except that uninstalling
/// also empties the cache of tables.
/// </summary>
internal static class InstallCommand
{
    /// <summary>The switch that accepts NVIDIA's licence terms without asking, for a script.</summary>
    public const string AcceptSwitch = "accept-nvidia-license";

    /// <summary>The options of <c>install</c> that take no value.</summary>
    public static readonly string[] Switches = ["no-sdk", AcceptSwitch];

    /// <summary>Where a release has NVIDIA's TrueHDR libraries, beside this program.</summary>
    internal const string BundledSdkName = "sdk";

    /// <summary>Where a development checkout's published layer is, below the directory that holds the solution.</summary>
    private static readonly string[] CheckoutLayer = ["artifacts", "publish", "NvHdrVk.Layer", "release_linux-x64", LayerInstall.LibraryFileName];

    public static int Install(Arguments args, CliHost host)
    {
        var given = args.Option("layer");
        var givenSdk = args.Option("sdk");
        var withoutSdk = args.Switch("no-sdk");
        var accepted = args.Switch(AcceptSwitch);
        args.EnsureAllConsumed();
        if (givenSdk is not null && withoutSdk)
        {
            throw new UsageException("--sdk and --no-sdk cannot both be given.");
        }

        if (host.IsWindows)
        {
            host.Error.WriteLine("nvhdr: the layer is for Linux: there is nothing to install on Windows.");
            return CommandDispatcher.ExitCheckFailed;
        }

        var paths = host.Paths;
        if (paths.InstalledLayerLibrary is not { } library || paths.InstalledLayerManifest is not { } manifest || paths.InstalledBuilder is not { } builder)
        {
            host.Error.WriteLine("nvhdr: no home directory: neither XDG_DATA_HOME nor HOME is set, so there is nowhere to install to.");
            return CommandDispatcher.ExitCheckFailed;
        }

        var source = given is not null ? Path.GetFullPath(given) : FindLayer(host.BaseDirectory);
        if (source is null || !File.Exists(source))
        {
            host.Error.WriteLine(given is not null
                ? $"nvhdr: {source} is not there."
                : $"nvhdr: {LayerInstall.LibraryFileName} was not found beside nvhdr or in a checkout's artifacts. Build it with 'dotnet publish src/NvHdrVk.Layer -c Release -r linux-x64', or say where it is with --layer.");
            return CommandDispatcher.ExitCheckFailed;
        }

        // The TrueHDR libraries a release includes are NVIDIA's, which may be installed only for someone who accepts
        // NVIDIA's terms for them. Nothing else is installed without them either: the layer would convert nothing.
        // Run from the installed copy, the SDK beside nvhdr is the copy an install made once they were accepted.
        var bundledSdk = Path.Combine(host.BaseDirectory, BundledSdkName);
        var ownCopy = File.Exists(Path.Combine(bundledSdk, SdkSubset.MarkerFileName));
        string? broken = null;
        var bundled = withoutSdk || givenSdk is not null || ownCopy || !Directory.Exists(bundledSdk) ? null : SdkLocator.At(bundledSdk, host.System.FileExists, out broken);
        if (broken is not null)
        {
            host.Error.WriteLine($"nvhdr: note: {bundledSdk}, the SDK this release includes, is not usable ({broken}): unpack the release again.");
        }

        if (bundled is not null && !NvidiaTermsAccepted(host, bundled, accepted))
        {
            return CommandDispatcher.ExitCheckFailed;
        }

        // Dear ImGui's library, which draws the menu, is beside the layer where the layer was built.
        var menuSource = Path.Combine(Path.GetDirectoryName(source)!, LayerInstall.MenuLibraryFileName);
        var menu = paths.InstalledMenuLibrary!;
        var menuInstalled = false;
        string? builderMissing;
        try
        {
            // Never written over in place: a game that is running has the old file mapped, and keeps it this way.
            // Whatever is at the temporary name (a copy an interrupted install left, a link someone put there) is
            // removed first, so the copy makes a new file and never writes through a link.
            Directory.CreateDirectory(Path.GetDirectoryName(library)!);
            Replace(library, source);

            // This program beside the library, where the layer looks for it. The copy keeps the file's mode, so it
            // can be run from there.
            builderMissing = WhyNotInstallable(host.ProgramFile);
            if (builderMissing is null)
            {
                Replace(builder, host.ProgramFile!);
            }

            if (File.Exists(menuSource))
            {
                Replace(menu, menuSource);
                menuInstalled = true;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            var temporary = manifest + TemporarySuffix;
            File.Delete(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(LayerInstall.RenderManifest(ManifestTemplate(), library));
            }

            File.Move(temporary, manifest, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: could not install: {e.Message}");
            return CommandDispatcher.ExitCheckFailed;
        }

        host.Out.WriteLine($"Installed {library}");
        if (builderMissing is null)
        {
            host.Out.WriteLine($"Installed {builder}");
        }
        else if (File.Exists(builder))
        {
            // An earlier install's: the layer goes on running it, so TrueHDR is not lost, only not brought up to date.
            host.Out.WriteLine($"Not replaced: {builder}, the program that builds TrueHDR's tables for the layer, because {builderMissing}. The one an earlier install left is still there and the layer uses it; run 'nvhdr install' from the published nvhdr to bring it up to date.");
        }
        else
        {
            host.Out.WriteLine($"Not installed: {builder}, the program that builds TrueHDR's tables for the layer, because {builderMissing}. Until 'nvhdr install' is run from the published nvhdr, games are shown as SDR and not converted.");
        }
        if (menuInstalled)
        {
            host.Out.WriteLine($"Installed {menu}");
        }
        else if (File.Exists(menu))
        {
            host.Out.WriteLine($"Not replaced: {menu}, the library that draws the menu, because {menuSource} is not there. The one an earlier install left is still there and the layer uses it.");
        }
        else
        {
            host.Out.WriteLine($"Not installed: {menu}, the library that draws the menu, because {menuSource} is not there: it is published with the layer. Until it is installed the menu does not open; games are converted all the same.");
        }

        host.Out.WriteLine($"Installed {manifest}");
        var sdkInstalled = true;
        if (!withoutSdk)
        {
            using var held = HoldSdkLock(host);
            sdkInstalled = held is not null && InstallSdk(host, givenSdk ?? (bundled is null ? null : bundledSdk), host.System.FileExists);
        }

        host.Out.WriteLine();
        host.Out.WriteLine($"The layer is off until a game is started with {LayerInstall.EnableVariable}=1. In Steam, a game's launch options:");
        host.Out.WriteLine($"  {LayerInstall.EnableVariable}=1 %command%");
        host.Out.WriteLine($"{LayerInstall.DisableVariable} set to anything, even 0 or nothing, keeps it off whatever else is set. 'nvhdr uninstall' removes these files.");
        if (RelativeDataHome(host) is { } relative)
        {
            host.Error.WriteLine($"nvhdr: note: {RelativeDataHomeAdvice(relative)}");
        }

        return sdkInstalled ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    /// <summary>
    /// Whether NVIDIA's licence terms for the TrueHDR libraries a release includes are accepted: with
    /// <c>--accept-nvidia-license</c>, or by the person at the terminal, who is told where the terms are and asked.
    /// NVIDIA's terms let this project distribute those libraries only to users who accept terms as protective as
    /// NVIDIA's own. False, having said so, when they are not accepted.
    /// </summary>
    private static bool NvidiaTermsAccepted(CliHost host, SdkLocation bundled, bool acceptedByOption)
    {
        if (acceptedByOption)
        {
            return true;
        }

        host.Out.WriteLine("nv-hdr-vk includes NVIDIA's TrueHDR libraries, from NVIDIA's VFX SDK. They are NVIDIA's software, under");
        host.Out.WriteLine("NVIDIA's licence terms, not nv-hdr-vk's. The terms are in:");
        host.Out.WriteLine($"  {Path.Combine(bundled.FeatureDirectory, "license")}");
        if (host.Ask is not { } ask)
        {
            host.Error.WriteLine($"nvhdr: NVIDIA's licence terms have to be accepted to install. Once you have read them, run 'nvhdr install --{AcceptSwitch}'. Nothing was installed.");
            return false;
        }

        host.Out.Write("Do you accept NVIDIA's licence terms? [y/N] ");
        host.Out.Flush();
        if (ask()?.Trim().ToLowerInvariant() is "y" or "yes")
        {
            return true;
        }

        host.Error.WriteLine("nvhdr: NVIDIA's licence terms were not accepted, so nothing was installed.");
        return false;
    }

    /// <summary>
    /// Copies what TrueHDR loads of NVIDIA's VFX SDK to the data directory, from <paramref name="given"/> (a release's
    /// own, or one named) or, when there is none, from wherever an SDK is found (<c>NV_HDR_VK_SDK</c>, the settings
    /// file, a checkout's <c>lib/</c>, NVIDIA's installer location). False when there is no usable SDK where the layer
    /// looks for it, having said why: the layer is installed all the same, and converts once the SDK is there. A copy
    /// that fails part-way leaves the one before in place, and is false only for a <paramref name="given"/>
    /// directory. The caller holds <see cref="HoldSdkLock"/>.
    /// </summary>
    internal static bool InstallSdk(CliHost host, string? given, Func<string, bool> fileExists)
    {
        var target = host.Paths.InstalledSdkDirectory!;
        var marker = Path.Combine(target, SdkSubset.MarkerFileName);
        SdkLocation? source;
        if (given is not null)
        {
            var directory = Path.GetFullPath(given);
            source = SdkLocator.At(directory, fileExists, out var missing);
            if (source is null)
            {
                host.Error.WriteLine($"nvhdr: {directory} is not a usable NVIDIA VFX SDK: {missing}. Nothing of it was installed.");
                return false;
            }
        }
        else
        {
            var file = SettingsStore.Load(host.Paths.SettingsFile).File;
            var environment = EnvironmentOverrides.Parse(host.Environment, null);
            var search = SdkLocator.Find(environment.SdkPath, file.Sdk.Path, null, host.BaseDirectory, fileExists);
            foreach (var tried in search.Tried)
            {
                // A place the user named that is not an SDK is said, not passed over for one found or downloaded.
                if (tried.Missing is not null && tried.Stated)
                {
                    host.Error.WriteLine($"nvhdr: note: {tried.Directory} (from {SdkLocator.Describe(tried.Source)}) is not a usable SDK: {tried.Missing}");
                }
            }

            source = search.Location;
        }

        if (source is null)
        {
            if (Directory.Exists(target))
            {
                // The copy is files of this machine's, whatever the SDK was looked for with.
                var usable = SdkLocator.At(target, File.Exists, out var problem) is not null;
                if (!File.Exists(marker))
                {
                    host.Out.WriteLine(usable
                        ? $"Kept: {target}, which 'nvhdr install' did not make."
                        : $"Kept: {target}, which 'nvhdr install' did not make, though it is not a usable SDK ({problem}).");
                    return usable;
                }

                if (usable)
                {
                    host.Out.WriteLine($"Kept: {target}, the copy of NVIDIA's VFX SDK an earlier install made. No SDK was found to bring it up to date from.");
                    return true;
                }

                host.Out.WriteLine($"The copy of NVIDIA's VFX SDK an earlier install made, {target}, is not usable ({problem}).");
            }

            host.Error.WriteLine("nvhdr: the layer is installed, but NVIDIA's VFX SDK, which TrueHDR is part of, was not found, so games are shown as SDR and not converted. A release includes it: run 'nvhdr install' from an unpacked release, or 'nvhdr install --sdk <directory>' to take an SDK that is on this machine.");
            return false;
        }

        if (Path.GetFullPath(source.CoreDirectory).StartsWith(Path.GetFullPath(target) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            host.Out.WriteLine($"Kept: {target}, which is the SDK that was named.");
            return true;
        }

        if (Directory.Exists(target) && !File.Exists(marker))
        {
            // Somebody's own: a whole SDK unpacked there by hand, perhaps. It is found there as it is.
            host.Out.WriteLine($"Kept: {target}, which 'nvhdr install' did not make. Remove it to have the SDK's run-time files copied there from {source.CoreDirectory}.");
            return true;
        }

        try
        {
            var files = SdkSubset.Files(source, d => Directory.Exists(d) ? Directory.GetFiles(d) : []);
            if (UpToDate(files, target))
            {
                host.Out.WriteLine($"Up to date: {target} (NVIDIA's VFX SDK, the {files.Count} files TrueHDR loads, from {source.CoreDirectory})");
                return true;
            }

            // Beside the old copy and then in its place: a game that is running has the old files mapped and keeps
            // them, and a copy that was interrupted is never the one that is found.
            var staging = target + TemporarySuffix;
            var old = target + ".old";
            DeleteTree(staging);
            DeleteTree(old);
            long bytes = 0;
            foreach (var item in files)
            {
                var to = Path.Combine(staging, item.Target);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                var from = Resolved(item.Source);
                File.Copy(from, to, overwrite: false);
                File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
                bytes += new FileInfo(to).Length;
            }

            File.WriteAllText(Path.Combine(staging, SdkSubset.MarkerFileName), $"Copied by nvhdr install from {source.CoreDirectory} and {source.FeatureDirectory}. NVIDIA's licence terms apply to these files: see {SdkSubset.FeatureDirectory}/license.\n");
            if (Directory.Exists(target))
            {
                Directory.Move(target, old);
            }

            Directory.Move(staging, target);
            DeleteTree(old);
            host.Out.WriteLine($"Installed {target} (NVIDIA's VFX SDK, the {files.Count} files TrueHDR loads, {bytes / (1024 * 1024)} MiB, from {source.CoreDirectory})");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: could not copy NVIDIA's VFX SDK to {target}: {e.Message}");
            return given is null;
        }
    }

    /// <summary>The file that has the bytes: an SDK names its libraries through links (libcudart.so.12 to libcudart.so.12.8.90).</summary>
    private static string Resolved(string path) => File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;

    /// <summary>Whether the copy at <paramref name="target"/> has every one of <paramref name="files"/>, each of the size and time its source has.</summary>
    private static bool UpToDate(IReadOnlyList<SdkFile> files, string target)
    {
        if (!File.Exists(Path.Combine(target, SdkSubset.MarkerFileName)))
        {
            return false;
        }

        foreach (var item in files)
        {
            var (from, to) = (new FileInfo(Resolved(item.Source)), new FileInfo(Path.Combine(target, item.Target)));
            if (!from.Exists || !to.Exists || from.Length != to.Length || from.LastWriteTimeUtc != to.LastWriteTimeUtc)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Removes a directory this command made and all that is in it; a link by that name is removed as a link.</summary>
    private static void DeleteTree(string directory)
    {
        if (new FileInfo(directory).LinkTarget is not null || File.Exists(directory))
        {
            File.Delete(directory);
        }
        else if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static int Uninstall(Arguments args, CliHost host)
    {
        args.EnsureAllConsumed();
        var paths = host.Paths;
        if (paths.InstalledLayerLibrary is not { } library || paths.InstalledLayerManifest is not { } manifest || paths.InstalledBuilder is not { } builder)
        {
            host.Error.WriteLine("nvhdr: no home directory: neither XDG_DATA_HOME nor HOME is set, so there is nothing installed to remove.");
            return CommandDispatcher.ExitCheckFailed;
        }

        try
        {
            // A file at the manifest's name that describes some other layer is not this program's to delete.
            if (ReadIfThere(manifest) is { } json && LayerInstall.ReadManifest(json) is { Name: not null and not LayerInstall.LayerName } other)
            {
                host.Error.WriteLine($"nvhdr: {manifest} was left as it is: it describes {other.Name}, not {LayerInstall.LayerName}.");
                return CommandDispatcher.ExitCheckFailed;
            }

            // The manifest first: without it the loader no longer looks for the library. A link that points nowhere
            // is removed too, and so is what an interrupted install left.
            var removed = 0;
            foreach (var file in new[] { manifest, library, builder, paths.InstalledMenuLibrary! })
            {
                if (File.Exists(file) || new FileInfo(file).LinkTarget is not null)
                {
                    File.Delete(file);
                    host.Out.WriteLine($"Removed {file}");
                    removed++;
                }

                // File.Delete is silent about a missing file but not about a missing directory.
                if (Directory.Exists(Path.GetDirectoryName(file)))
                {
                    File.Delete(file + TemporarySuffix);
                }
            }

            if (removed == 0)
            {
                host.Out.WriteLine("The layer is not installed: nothing to remove.");
            }

            // The copy of the SDK's run-time files, when it is this program's copy. A whole SDK somebody put there
            // is theirs.
            if (paths.InstalledSdkDirectory is { } sdk && Directory.Exists(sdk))
            {
                if (File.Exists(Path.Combine(sdk, SdkSubset.MarkerFileName)))
                {
                    Directory.Delete(sdk, recursive: true);
                    host.Out.WriteLine($"Removed {sdk}");
                }
                else
                {
                    host.Out.WriteLine($"Kept: {sdk}, which 'nvhdr install' did not make.");
                }
            }

            foreach (var leftover in new[] { paths.InstalledSdkDirectory + TemporarySuffix, paths.InstalledSdkDirectory + ".old" })
            {
                DeleteTree(leftover);
            }

            // The directory too when nothing else is in it.
            if (paths.DataDirectory is { } data && Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any())
            {
                Directory.Delete(data);
            }

            RemoveSdkLock(host);
            RemoveTables(host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: could not uninstall: {e.Message}");
            return CommandDispatcher.ExitCheckFailed;
        }

        host.Out.WriteLine("Settings and the log are kept. A game that is running keeps the layer until it exits.");
        return CommandDispatcher.ExitOk;
    }

    /// <summary>
    /// Held while NVIDIA's SDK is copied to the data directory, by one nvhdr at a time: two at once would copy over each
    /// other's half-made copy. Null, having said why, when another nvhdr holds it. Without a cache directory there is
    /// nothing to hold.
    /// </summary>
    internal static IDisposable? HoldSdkLock(CliHost host)
    {
        if (host.Paths.CacheDirectory is not { } cache)
        {
            return NotHeld.Instance;
        }

        var path = Path.Combine(cache, SdkLockFileName);
        try
        {
            Directory.CreateDirectory(cache);

            // An exclusive lock (flock) for as long as the file is open: a process that ends, however it ends, lets go.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when (e.HResult is EWouldBlock or SharingViolation)
        {
            host.Error.WriteLine($"nvhdr: another nvhdr is installing NVIDIA's SDK now ({path} is held). Run this again once it has finished.");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: could not open {path}, which one nvhdr at a time holds while it installs NVIDIA's SDK: {e.Message}");
            return null;
        }
    }

    /// <summary>For <c>nvhdr uninstall</c>: removes the lock file, unless an install that is running holds it.</summary>
    private static void RemoveSdkLock(CliHost host)
    {
        if (host.Paths.CacheDirectory is not { } cache || !File.Exists(Path.Combine(cache, SdkLockFileName)))
        {
            return;
        }

        try
        {
            using var held = new FileStream(Path.Combine(cache, SdkLockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Held by an install that is running, or not ours to remove: left for the next uninstall.
        }
    }

    /// <summary>The lock file, in the cache directory.</summary>
    internal const string SdkLockFileName = "sdk.lock";

    private const int EWouldBlock = 11;
    private const int SharingViolation = unchecked((int)0x80070020);

    private sealed class NotHeld : IDisposable
    {
        public static readonly NotHeld Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="target"/> through a temporary name and a rename. Whatever is
    /// at the temporary name (a copy an interrupted install left, a link someone put there) is removed first, so the
    /// copy makes a new file and never writes through a link.
    /// </summary>
    private static void Replace(string target, string source)
    {
        var temporary = target + TemporarySuffix;
        File.Delete(temporary);
        File.Copy(source, temporary, overwrite: false);
        File.Move(temporary, target, overwrite: true);
    }

    /// <summary>
    /// Why the program at <paramref name="program"/> cannot be installed as the layer's table builder; null when it
    /// can. It has to be a file that runs on its own: the published program, not a build that needs the files (and
    /// the .NET runtime) beside it.
    /// </summary>
    internal static string? WhyNotInstallable(string? program) =>
        program is null ? "this is not the nvhdr program itself running"
        : !File.Exists(program) ? $"{program} is not there"
        : File.Exists(Path.ChangeExtension(program, ".dll")) ? $"{program} is a development build that needs the files beside it (publish it: dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64)"
        : null;

    /// <summary>
    /// The cache of TrueHDR's tables goes with the layer: nothing else reads it, a table is 64 MiB, and every one of
    /// them is built again when asked for. Only the files the cache is made of are removed, and its directories only
    /// when that leaves them empty.
    /// </summary>
    private static void RemoveTables(CliHost host)
    {
        if (TrueHdrTableCache.DirectoryFor(host.Paths) is not { } tables || host.Paths.CacheDirectory is not { } cache)
        {
            return;
        }

        // The links that give NVIDIA's feature libcuda.so by that name (CudaName) are made again when needed.
        _ = CudaName.RemoveAll(cache);

        var removed = 0;
        foreach (var file in Directory.Exists(tables) ? Directory.GetFiles(tables) : [])
        {
            var isTable = file.EndsWith(TrueHdrTableFile.Extension, StringComparison.Ordinal);
            if (isTable
                || file.EndsWith(TrueHdrTableFile.FailedSuffix, StringComparison.Ordinal)
                || file.EndsWith(TrueHdrTableFile.LockSuffix, StringComparison.Ordinal)
                || file.EndsWith(TrueHdrTableFile.TemporarySuffix, StringComparison.Ordinal))
            {
                File.Delete(file);
                removed += isTable ? 1 : 0;
            }
        }

        if (removed > 0)
        {
            host.Out.WriteLine(removed == 1 ? $"Removed 1 TrueHDR table from {tables}" : $"Removed {removed} TrueHDR tables from {tables}");
        }

        foreach (var directory in new[] { tables, cache })
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
    }

    /// <summary>A file's text; null when there is none to read (no file, or a link that points nowhere).</summary>
    private static string? ReadIfThere(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>What a file is called while it is being installed, before it is moved to its name.</summary>
    internal const string TemporarySuffix = ".new";

    /// <summary>
    /// <c>XDG_DATA_HOME</c> when it holds a relative path. The XDG specification says to ignore such a value, and this
    /// program does; the Vulkan loader takes it as it is, relative to wherever a game is started, and then does not
    /// look under the home directory at all.
    /// </summary>
    internal static string? RelativeDataHome(CliHost host) =>
        !host.IsWindows && host.Environment("XDG_DATA_HOME") is { } value && !string.IsNullOrWhiteSpace(value) && !Path.IsPathFullyQualified(value) ? value : null;

    internal static string RelativeDataHomeAdvice(string value) =>
        $"XDG_DATA_HOME is '{value}', a relative path: the Vulkan loader looks for layers under it as it is, not under the home directory, so a game started from this environment does not find the layer. Unset it or make it absolute";

    /// <summary>The layer's manifest template, as built into this program.</summary>
    internal static string ManifestTemplate()
    {
        using var stream = typeof(InstallCommand).Assembly.GetManifestResourceStream("NvHdrVk.Cli.LayerManifest")
            ?? throw new InvalidOperationException("The layer manifest template is missing from this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The layer's library beside this program (a release), or in the checkout this program was built in.</summary>
    internal static string? FindLayer(string baseDirectory)
    {
        var beside = Path.Combine(baseDirectory, LayerInstall.LibraryFileName);
        if (File.Exists(beside))
        {
            return beside;
        }

        for (var directory = baseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, Core.Sdk.SdkLocator.CheckoutMarker)))
            {
                var built = Path.Combine([directory, .. CheckoutLayer]);
                return File.Exists(built) ? built : null;
            }
        }

        return null;
    }
}
