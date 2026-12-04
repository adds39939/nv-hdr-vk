using System.Formats.Tar;
using System.IO.Compression;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr fetch-sdk</c>: gets what TrueHDR loads of NVIDIA's VFX SDK and installs it (<see cref="SdkSubset"/>), as
/// <c>nvhdr install</c> does on a machine without it.
/// <para>
/// The SDK is NVIDIA's to hand out, and this project ships none of it. By default it comes from NVIDIA's own package
/// index, in NVIDIA's <c>nvidia-vfx</c> wheel (<see cref="SdkWheel"/>), which anyone may download without an account:
/// the pinned version, checked against its SHA-256. <c>--wheel</c> takes that wheel downloaded by other means. Or from
/// NGC, to an account that has accepted NVIDIA's terms there: with NVIDIA's own tool, the NGC CLI (<c>--ngc</c>), or as
/// the two archives downloaded from NGC's web site and named here.
/// </para>
/// <para>
/// Of a download only the libraries TrueHDR loads and NVIDIA's licence terms are taken, about 120 MiB: nothing is
/// unpacked that is not kept. A download is NVIDIA's, but it is still a file from the network: only entries with the
/// expected names are written, each a file, or in an archive a link to a file beside it.
/// </para>
/// </summary>
internal static class FetchSdkCommand
{
    public const string CommandName = "fetch-sdk";

    /// <summary>The options of <c>fetch-sdk</c> that take no value.</summary>
    public static readonly string[] Switches = ["ngc"];

    /// <summary>The SDK version this build was written against and is tested with, as NGC names it.</summary>
    public const string DefaultVersion = "1.3.0.0";

    private const string OrgTeam = "nvidia/maxine";
    private const string CoreResource = "vfx_sdk_core";
    private const string CoreName = "VideoFX";
    private static readonly System.Buffers.SearchValues<char> VersionCharacters = System.Buffers.SearchValues.Create("0123456789.");

    public static int Run(Arguments args, CliHost host)
    {
        var ngc = args.Switch("ngc");
        var version = args.Option("version");
        var wheel = args.Option("wheel");
        var coreArchive = args.Option("core-archive");
        var featureArchive = args.Option("feature-archive");
        args.EnsureAllConsumed();
        if ((coreArchive is null) != (featureArchive is null))
        {
            throw new UsageException("--core-archive and --feature-archive go together: the SDK's core and the TrueHDR feature are two downloads.");
        }

        if ((ngc ? 1 : 0) + (wheel is null ? 0 : 1) + (coreArchive is null ? 0 : 1) > 1)
        {
            throw new UsageException("--ngc, --wheel and the two archives are three ways to the SDK: give one of them.");
        }

        if (version is not null && !ngc)
        {
            throw new UsageException($"--version goes with --ngc alone: it chooses the version that NGC downloads. NVIDIA's wheel is the version this nvhdr was made for, the SDK {DefaultVersion}, and archives are the version they are.");
        }

        version ??= DefaultVersion;
        if (version.Length == 0 || version.AsSpan().ContainsAnyExcept(VersionCharacters))
        {
            throw new UsageException($"'{version}' is not a version (like {DefaultVersion}).");
        }

        if (host.IsWindows)
        {
            host.Error.WriteLine("nvhdr: the layer is for Linux: there is no SDK to fetch for it on Windows.");
            return CommandDispatcher.ExitCheckFailed;
        }

        using var held = HoldSdkLock(host);
        if (held is null || !NothingInTheWay(host))
        {
            return CommandDispatcher.ExitCheckFailed;
        }

        if (!ngc && coreArchive is null)
        {
            return FromWheel(host, wheel) ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
        }

        if (WorkDirectory(host) is not { } work)
        {
            return CommandDispatcher.ExitCheckFailed;
        }

        try
        {
            Directory.CreateDirectory(work);
            string[] coreArchives;
            string[] featureArchives;
            if (coreArchive is null)
            {
                if (!Download(host, work, version, out coreArchives, out featureArchives))
                {
                    return CommandDispatcher.ExitCheckFailed;
                }
            }
            else
            {
                (coreArchives, featureArchives) = ([Path.GetFullPath(coreArchive)], [Path.GetFullPath(featureArchive!)]);
                foreach (var archive in new[] { coreArchives[0], featureArchives[0] })
                {
                    if (!File.Exists(archive))
                    {
                        host.Error.WriteLine($"nvhdr: {archive} is not there.");
                        return CommandDispatcher.ExitCheckFailed;
                    }
                }
            }

            var unpacked = Path.Combine(work, "sdk");
            var taken = TakeFrom(host, coreArchives, unpacked, WantedOfCore, "what TrueHDR loads of the SDK's core");
            taken += TakeFrom(host, featureArchives, unpacked, WantedOfFeature, "the TrueHDR feature");
            if (SdkLocator.At(unpacked, File.Exists, out var missing) is null)
            {
                host.Error.WriteLine($"nvhdr: the archives did not hold a usable SDK ({taken} files were taken from them): {missing}. Are they the SDK's core for Linux and the TrueHDR feature's library for Linux, of the same version?");
                return CommandDispatcher.ExitCheckFailed;
            }

            if (!InstallCommand.InstallSdk(host, unpacked, File.Exists, "NGC's archives"))
            {
                return CommandDispatcher.ExitCheckFailed;
            }

            host.Out.WriteLine(LicenceNote);
            return CommandDispatcher.ExitOk;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            host.Error.WriteLine($"nvhdr: could not fetch the SDK: {e.Message}");
            return CommandDispatcher.ExitCheckFailed;
        }
        finally
        {
            Remove(host, work);
        }
    }

    private const string LicenceNote = "NVIDIA's licence terms apply to these files; they are beside them. 'nvhdr doctor' says whether TrueHDR runs.";

    /// <summary>
    /// Whether the SDK can be installed where it goes: not when a directory 'nvhdr install' did not make is there,
    /// which is left as it is. Said before anything is downloaded, not after.
    /// </summary>
    private static bool NothingInTheWay(CliHost host)
    {
        if (host.Paths.InstalledSdkDirectory is { } target && Directory.Exists(target) && !File.Exists(Path.Combine(target, SdkSubset.MarkerFileName)))
        {
            host.Error.WriteLine($"nvhdr: {target} is there and 'nvhdr install' did not make it, so it is left as it is. Move it away to have the SDK installed there; nothing was downloaded.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Held while NVIDIA's SDK is downloaded or copied to the data directory, by one nvhdr at a time: two at once would
    /// download it twice, and copy over each other's half-made copy. Once it is held, what a download that was
    /// interrupted (Ctrl+C, when no finally runs) left in the cache is removed: no other nvhdr can be using it. Null,
    /// having said why, when another nvhdr holds it. Without a cache directory there is nothing to hold, and nothing
    /// to download into either, which <see cref="WorkDirectory"/> says when it comes to it.
    /// </summary>
    internal static IDisposable? HoldSdkLock(CliHost host)
    {
        if (host.Paths.CacheDirectory is not { } cache)
        {
            return NotHeld.Instance;
        }

        var path = Path.Combine(cache, SdkLockFileName);
        FileStream held;
        try
        {
            Directory.CreateDirectory(cache);

            // An exclusive lock (flock) for as long as the file is open: a process that ends, however it ends, lets go.
            held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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

        foreach (var abandoned in Downloads(cache))
        {
            Remove(host, abandoned);
        }

        return held;
    }

    /// <summary>
    /// For <c>nvhdr uninstall</c>: removes what interrupted downloads left in the cache, and the lock file, unless
    /// another nvhdr is installing the SDK at the time.
    /// </summary>
    internal static void RemoveDownloads(CliHost host)
    {
        if (host.Paths.CacheDirectory is not { } cache || !File.Exists(Path.Combine(cache, SdkLockFileName)) && Downloads(cache).Length == 0)
        {
            return;
        }

        try
        {
            using var held = new FileStream(Path.Combine(cache, SdkLockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            foreach (var abandoned in Downloads(cache))
            {
                Remove(host, abandoned);
            }

            File.Delete(Path.Combine(cache, SdkLockFileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Held by an install that is running, or not ours to remove: left for the next uninstall.
        }
    }

    private static string[] Downloads(string cache)
    {
        try
        {
            return Directory.Exists(cache) ? Directory.GetDirectories(cache, DownloadPrefix + "*") : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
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
    /// Installs what TrueHDR loads of NVIDIA's VFX SDK out of NVIDIA's wheel: the one at <paramref name="wheel"/>, or
    /// the one <see cref="CliHost.Wheel"/> pins, downloaded from NVIDIA's package index and checked against its
    /// SHA-256. Returns false, having said why, when it could not; the download is removed either way. The caller
    /// holds <see cref="HoldSdkLock"/>.
    /// </summary>
    internal static bool FromWheel(CliHost host, string? wheel)
    {
        if (WorkDirectory(host) is not { } work)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(work);
            string origin;
            if (wheel is null)
            {
                var pin = host.Wheel;
                var url = new Uri(pin.Url);
                wheel = Path.Combine(work, Path.GetFileName(url.AbsolutePath));
                origin = $"NVIDIA's {pin.Description}";
                host.Out.WriteLine($"Downloading NVIDIA's {pin.Description} from {url.Host}, {(pin.Size + (1 << 19)) >> 20} MiB: TrueHDR's libraries are in it");
                if (host.Download(pin.Url, wheel, pin.Size) is { } failure)
                {
                    host.Error.WriteLine(
                        $"nvhdr: could not download {pin.Url}: {failure}. 'nvhdr fetch-sdk' tries again; or download that file by other means and name it: "
                        + "nvhdr fetch-sdk --wheel <file>. With an NGC account, 'nvhdr fetch-sdk --ngc' downloads the SDK from NGC instead.");
                    return false;
                }

                var sha256 = SdkWheel.Sha256Of(wheel);
                if (!sha256.Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    host.Error.WriteLine($"nvhdr: what was downloaded from {pin.Url} is not the file this nvhdr was made for: its SHA-256 is {sha256}, not {pin.Sha256}. Nothing of it was installed.");
                    return false;
                }
            }
            else
            {
                wheel = Path.GetFullPath(wheel);
                origin = wheel;
                if (!File.Exists(wheel))
                {
                    host.Error.WriteLine($"nvhdr: {wheel} is not there.");
                    return false;
                }

                // Named, so taken; but said when it is not the file this nvhdr was made for, which is known.
                if (SdkWheel.Sha256Of(wheel) is var sha256 && !sha256.Equals(host.Wheel.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    host.Error.WriteLine($"nvhdr: note: {wheel} is not the wheel this nvhdr was made for ({host.Wheel.Url}): its SHA-256 is {sha256}, not {host.Wheel.Sha256}. It is used as it was named.");
                }
            }

            var unpacked = Path.Combine(work, "sdk");
            host.Out.WriteLine($"Taking what TrueHDR loads out of {Path.GetFileName(wheel)}");
            var taken = SdkWheel.Extract(wheel, unpacked);
            if (SdkLocator.At(unpacked, File.Exists, out var missing) is null)
            {
                host.Error.WriteLine($"nvhdr: {wheel} did not hold a usable SDK ({taken} files were taken from it): {missing}. Is it NVIDIA's nvidia-vfx wheel for Linux ({host.Wheel.Url})?");
                return false;
            }

            if (!InstallCommand.InstallSdk(host, unpacked, File.Exists, origin))
            {
                return false;
            }

            host.Out.WriteLine(LicenceNote);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            host.Error.WriteLine($"nvhdr: could not take the SDK out of {wheel}: {e.Message}");
            return false;
        }
        finally
        {
            Remove(host, work);
        }
    }

    /// <summary>
    /// A directory of the cache's for a download to be unpacked in, under <see cref="HoldSdkLock"/>; null, having said
    /// why, when there is no home.
    /// </summary>
    private static string? WorkDirectory(CliHost host)
    {
        if (host.Paths.InstalledSdkDirectory is null)
        {
            host.Error.WriteLine("nvhdr: no home directory: neither XDG_DATA_HOME nor HOME is set, so there is nowhere to put the SDK.");
            return null;
        }

        if (host.Paths.CacheDirectory is not { } cache)
        {
            host.Error.WriteLine("nvhdr: no home directory: neither XDG_CACHE_HOME nor HOME is set, so there is nowhere to download the SDK to.");
            return null;
        }

        return Path.Combine(cache, DownloadPrefix + Guid.NewGuid().ToString("N")[..8]);
    }

    private const string DownloadPrefix = "sdk-download-";

    private static void Remove(CliHost host, string work)
    {
        try
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: note: {work} could not be removed ({e.Message}): it may be deleted.");
        }
    }

    /// <summary>Has the NGC CLI download the two archives into <paramref name="work"/>; false, having said why, when it did not.</summary>
    private static bool Download(CliHost host, string work, string version, out string[] core, out string[] feature)
    {
        (core, feature) = ([], []);
        host.Out.WriteLine($"NVIDIA VFX SDK {version}, core: downloading with the NGC CLI (about 2.6 GB)");
        var coreDirectory = Path.Combine(work, "core");
        var featureDirectory = Path.Combine(work, "feature");
        Directory.CreateDirectory(coreDirectory);
        Directory.CreateDirectory(featureDirectory);
        if (!Ngc(host, "resource", $"{OrgTeam}/{CoreResource}:{version}_linux", coreDirectory))
        {
            return false;
        }

        host.Out.WriteLine($"TrueHDR feature {version}: downloading (about 2 MB)");
        if (!Ngc(host, "model", $"{OrgTeam}/{SdkLocator.FeatureName}:{version}_lib_linux", featureDirectory))
        {
            return false;
        }

        core = Archives(coreDirectory);
        feature = Archives(featureDirectory);
        if (core.Length == 0 || feature.Length == 0)
        {
            var directory = core.Length == 0 ? coreDirectory : featureDirectory;
            var there = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(directory, f));
            host.Error.WriteLine($"nvhdr: the NGC CLI reported success but left no archive (.tgz or .tar.gz) in {directory}; it holds: {string.Join(", ", there)}.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Goes through <paramref name="archives"/> until one holds something wanted, and returns how many files it gave.
    /// A download from NGC is a directory that may hold more than the SDK's archive.
    /// </summary>
    private static int TakeFrom(CliHost host, string[] archives, string into, Func<string, string?> wanted, string what)
    {
        foreach (var archive in archives)
        {
            host.Out.WriteLine($"Taking {what} out of {archive}");
            if (Extract(archive, into, wanted) is > 0 and var taken)
            {
                return taken;
            }
        }

        return 0;
    }

    private static bool Ngc(CliHost host, string kind, string what, string into)
    {
        var exit = host.RunVisible("ngc", ["registry", kind, "download-version", what, "--dest", into]);
        if (exit is null)
        {
            host.Error.WriteLine(
                "nvhdr: the NGC CLI (ngc) could not be started. Install it from https://org.ngc.nvidia.com/setup/installers/cli and give it your key with 'ngc config set' (or NGC_CLI_API_KEY). "
                + "Or download the two archives from NGC by other means and name them: nvhdr fetch-sdk --core-archive <VFXSDK_linux_...tgz> --feature-archive <..._lib_linux.tar.gz>. "
                + "Without an NGC account, 'nvhdr fetch-sdk' alone downloads the SDK from NVIDIA's package index.");
            return false;
        }

        if (exit != 0)
        {
            host.Error.WriteLine($"nvhdr: 'ngc registry {kind} download-version {what}' failed (exit code {exit}); what it said is above. An account that has not accepted the terms of the Maxine SDKs on NGC, or a key that is missing or expired, is the usual reason.");
            return false;
        }

        return true;
    }

    /// <summary>The archives under a download's directory, wherever the NGC CLI put them, the largest first: that is the SDK.</summary>
    private static string[] Archives(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".tgz", StringComparison.Ordinal) || f.EndsWith(".tar.gz", StringComparison.Ordinal))
            .OrderByDescending(f => new FileInfo(f).Length)
            .ThenBy(f => f, StringComparer.Ordinal)];

    /// <summary>
    /// Where an entry of the core's archive goes, relative to the unpacked SDK; null for one that is not taken. The
    /// libraries are named through links (<c>libcudart.so.12</c> to <c>libcudart.so.12.8.90</c>), so every name
    /// that begins with a wanted one is taken: the link and what it leads to.
    /// </summary>
    internal static string? WantedOfCore(string entry)
    {
        var parts = Parts(entry);
        if (parts is [CoreName, "lib", var name] && Begins(name, SdkSubset.CoreLibraries))
        {
            return Path.Combine(CoreName, "lib", name);
        }

        if (parts is [CoreName, "external", "cuda", "lib", var runtime] && Begins(runtime, SdkSubset.RuntimeLibraries))
        {
            return Path.Combine(CoreName, "external", "cuda", "lib", runtime);
        }

        return null;
    }

    /// <summary>Where an entry of the feature's archive goes: all of it is taken, under the feature's name beside the core.</summary>
    internal static string? WantedOfFeature(string entry)
    {
        var parts = Parts(entry);
        return parts is [SdkLocator.FeatureName, _, ..] ? Path.Combine(parts) : null;
    }

    private static bool Begins(string name, IReadOnlyList<string> wanted)
    {
        foreach (var library in wanted)
        {
            if (name.StartsWith(library, StringComparison.Ordinal) && (name.Length == library.Length || name[library.Length] == '.'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An entry's name as its parts, without a leading "./"; null for a name that is absolute, empty, or goes up or nowhere.</summary>
    internal static string[]? Parts(string entry)
    {
        if (entry.StartsWith('/') || entry.Contains('\\', StringComparison.Ordinal) || entry.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        var parts = entry.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is [".", ..])
        {
            parts = parts[1..];
        }

        return parts.Length == 0 || Array.Exists(parts, p => p is "." or "..") ? null : parts;
    }

    /// <summary>
    /// Writes the entries of a gzip-compressed tar <paramref name="archive"/> that <paramref name="wanted"/> gives a
    /// place to, under <paramref name="into"/>, and returns how many. Files, and links to a file in the same
    /// directory; anything else (a directory, a link that leads elsewhere, a device) is passed over.
    /// </summary>
    internal static int Extract(string archive, string into, Func<string, string?> wanted)
    {
        var count = 0;
        using var file = File.OpenRead(archive);
        using var unzipped = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(unzipped);
        while (tar.GetNextEntry() is { } entry)
        {
            if (wanted(entry.Name) is not { } relative)
            {
                continue;
            }

            var target = Path.Combine(into, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            switch (entry.EntryType)
            {
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile when entry.DataStream is { } data:
                    using (var output = new FileStream(target, FileMode.Create, FileAccess.Write))
                    {
                        data.CopyTo(output);
                    }

                    File.SetLastWriteTimeUtc(target, entry.ModificationTime.UtcDateTime);
                    count++;
                    break;
                case TarEntryType.SymbolicLink when entry.LinkName is { Length: > 0 } link && !link.Contains('/', StringComparison.Ordinal) && link is not ("." or ".."):
                    File.Delete(target);
                    File.CreateSymbolicLink(target, link);
                    count++;
                    break;
                default:
                    break;
            }
        }

        return count;
    }
}
