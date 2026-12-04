using System.Globalization;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Cli;

/// <summary>
/// CUDA's driver library under the name <c>libcuda.so</c>, for NVIDIA's TrueHDR.
/// <para>
/// The feature opens the library by that name, the one a linker is given, and not by <c>libcuda.so.1</c>, the name a
/// program runs with. A desktop's driver package has both. The Steam Runtime's container, in which every Proton game
/// and so the layer's builder runs, is given only <c>libcuda.so.1</c>, and there the feature does not fail: it ends
/// the process (<c>free(): double free detected</c>), seen with SDK 1.3.0 in <c>SteamLinuxRuntime_sniper</c> and
/// <c>SteamLinuxRuntime_4</c>.
/// </para>
/// <para>
/// Where a library is searched for is fixed when a process starts. So a command that is about to load the SDK, and
/// finds no <c>libcuda.so</c> where <c>libcuda.so.1</c> loads, makes a link by that name in the cache, to the file
/// that <c>libcuda.so.1</c> turned out to be, and starts itself again with the link's directory on
/// <c>LD_LIBRARY_PATH</c>: once, which <see cref="DoneVariable"/> says to the program started and to those it starts.
/// </para>
/// </summary>
internal static class CudaName
{
    /// <summary>Set in a process that was started again by <see cref="Ensure"/>: the name has been seen to.</summary>
    public const string DoneVariable = "NV_HDR_VK_LIBCUDA_NAMED";

    /// <summary>The name NVIDIA's feature asks for.</summary>
    public const string Unversioned = "libcuda.so";

    /// <summary>The name the driver's library has for programs.</summary>
    public const string Versioned = "libcuda.so.1";

    /// <summary>The directory under the cache that holds a directory for each file the name has been given to.</summary>
    public const string DirectoryName = "names";

    private const string SearchPathVariable = "LD_LIBRARY_PATH";

    /// <summary>Whether <paramref name="command"/> loads the SDK in this process.</summary>
    public static bool Loads(string command) =>
        command is BuildTableCommand.CommandName or TrueHdrCheck.CommandName or "convert" or "bench";

    /// <summary>
    /// Returns when there is nothing to do, or nothing that can be done: <c>libcuda.so</c> loads, CUDA is not there at
    /// all, or the link cannot be made. Otherwise this process becomes the same program with the same arguments and
    /// the name in reach, and the call never returns.
    /// </summary>
    public static void Ensure(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!OperatingSystem.IsLinux() || args.Length == 0 || !Loads(args[0])
            || Environment.GetEnvironmentVariable(DoneVariable) is not null
            || CliHost.RunningProgram() is not { } program)
        {
            return;
        }

        try
        {
            // Left loaded: the command loads it in a moment anyway.
            if (NativeLibrary.TryLoad(Unversioned, out _) || !NativeLibrary.TryLoad(Versioned, out _))
            {
                return;
            }

            var paths = SettingsPaths.From(Environment.GetEnvironmentVariable, false);
            if (paths.CacheDirectory is not { } cache || MappedFile(File.ReadAllText("/proc/self/maps"), Unversioned) is not { } target)
            {
                return;
            }

            _ = DetachedProcess.Replace(program, args,
            [
                new(SearchPathVariable, SearchPath(Link(cache, target), Environment.GetEnvironmentVariable(SearchPathVariable))),
                new(DoneVariable, "1"),
            ]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // No link, no second start: the command goes on as it would have, and says what the SDK does.
        }
    }

    /// <summary>
    /// Makes the link named <c>libcuda.so</c> to <paramref name="target"/> under <paramref name="cache"/>, or leaves
    /// the one that is there when it is that already, and returns the directory it is in. One that leads elsewhere
    /// (to a driver that has since been replaced, when a path came to mean another file) is made anew.
    /// </summary>
    public static string Link(string cache, string target)
    {
        var directory = DirectoryFor(cache, target);
        Directory.CreateDirectory(directory);
        var link = Path.Combine(directory, Unversioned);
        if (new FileInfo(link).LinkTarget != target)
        {
            // Another nvhdr may be making the same link: whoever is second finds it made.
            File.Delete(link);
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (IOException) when (new FileInfo(link).LinkTarget == target)
            {
            }
        }

        return directory;
    }

    /// <summary>
    /// The file mapped into a process whose name begins with <paramref name="name"/> (<c>libcuda.so.620.70.06</c> for
    /// <c>libcuda.so</c>), as <c>/proc/&lt;pid&gt;/maps</c> names it: with every link followed, and as this process's
    /// own view of the file system has it. Null when there is none.
    /// </summary>
    public static string? MappedFile(string maps, string name)
    {
        ArgumentNullException.ThrowIfNull(maps);
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var line in maps.AsSpan().EnumerateLines())
        {
            // address perms offset device inode path: the path is the first thing with a slash, and may have spaces.
            var at = line.IndexOf('/');
            if (at < 0)
            {
                continue;
            }

            var path = line[at..].TrimEnd();
            if (path.EndsWith(" (deleted)", StringComparison.Ordinal))
            {
                continue;
            }

            var file = path[(path.LastIndexOf('/') + 1)..];
            if (file.StartsWith(name, StringComparison.Ordinal) && (file.Length == name.Length || file[name.Length] == '.'))
            {
                return path.ToString();
            }
        }

        return null;
    }

    /// <summary>
    /// The directory the link to <paramref name="target"/> is kept in: one for each target, since the same cache is
    /// seen from the desktop and from inside containers, where the same library is at another path.
    /// </summary>
    public static string DirectoryFor(string cache, string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(cache);
        ArgumentException.ThrowIfNullOrEmpty(target);

        // FNV-1a over the path's UTF-16: only to tell one path from another.
        var hash = 2166136261u;
        foreach (var c in target)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return Path.Combine(cache, DirectoryName, hash.ToString("x8", CultureInfo.InvariantCulture));
    }

    /// <summary><c>LD_LIBRARY_PATH</c> with <paramref name="directory"/> before what it held.</summary>
    public static string SearchPath(string directory, string? existing) =>
        string.IsNullOrEmpty(existing) ? directory : $"{directory}:{existing}";

    /// <summary>
    /// Removes the links this class made under <paramref name="cache"/>, and their directories when that leaves them
    /// empty. Returns how many links went. Anything else found there is left.
    /// </summary>
    public static int RemoveAll(string cache)
    {
        ArgumentException.ThrowIfNullOrEmpty(cache);
        var names = Path.Combine(cache, DirectoryName);
        var removed = 0;
        try
        {
            if (!Directory.Exists(names))
            {
                return 0;
            }

            foreach (var directory in Directory.GetDirectories(names))
            {
                var link = Path.Combine(directory, Unversioned);
                if (new FileInfo(link).LinkTarget is not null)
                {
                    File.Delete(link);
                    removed++;
                }

                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }

            if (!Directory.EnumerateFileSystemEntries(names).Any())
            {
                Directory.Delete(names);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return removed;
    }
}
