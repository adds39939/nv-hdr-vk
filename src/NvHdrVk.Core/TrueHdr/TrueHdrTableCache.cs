using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.TrueHdr;

/// <summary>
/// Where TrueHDR's tables are kept between games: <c>tables/</c> under the cache directory, one file for each
/// <see cref="TrueHdrTableKey"/> that has been asked for, and no more than a handful of them (a table is 64 MiB).
/// Everything in it can be made again by <c>nvhdr build-table</c>.
/// </summary>
public static class TrueHdrTableCache
{
    /// <summary>How many tables the builder leaves in the cache: the newest.</summary>
    public const int MaxTables = 8;

    /// <summary>The cache's directory under <see cref="SettingsPaths.CacheDirectory"/>.</summary>
    public const string DirectoryName = "tables";

    /// <summary>A file that is being written, a failure's record or a lock that nothing has touched for this long is taken to be left over.</summary>
    private static readonly TimeSpan LeftOverAfter = TimeSpan.FromMinutes(10);

    /// <summary>The cache's directory, or null when there is no cache directory (the environment names no home).</summary>
    public static string? DirectoryFor(SettingsPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return paths.CacheDirectory is null ? null : Path.Combine(paths.CacheDirectory, DirectoryName);
    }

    /// <summary>Where the table for <paramref name="key"/> is kept, or null when there is no cache directory.</summary>
    public static string? PathFor(SettingsPaths paths, in TrueHdrTableKey key) =>
        DirectoryFor(paths) is { } directory ? Path.Combine(directory, key.FileName) : null;

    /// <summary>
    /// Deletes all but the <paramref name="keep"/> most recently modified table files of <paramref name="directory"/>,
    /// and never <paramref name="except"/> (the table just written, say), with the failure records of the tables it
    /// deletes. Also cleared away: temporary files older than ten minutes, which a writer that was killed left, and
    /// failure records and lock files as old as that which belong to no table that is kept. Returns how many tables
    /// it deleted. Never throws: a directory that is not there, or a file that will not go, is passed over.
    /// </summary>
    public static int Trim(string directory, int keep, string? except)
    {
        var deleted = 0;
        try
        {
            var folder = new DirectoryInfo(directory);
            if (!folder.Exists)
            {
                return 0;
            }

            var tables = new List<FileInfo>();
            var others = new List<FileInfo>();
            foreach (var file in folder.EnumerateFiles())
            {
                (file.Name.EndsWith(TrueHdrTableFile.Extension, StringComparison.Ordinal) ? tables : others).Add(file);
            }

            // Newest first; among files of one time, by name, so that which ones stay does not depend on the order
            // the directory lists them in.
            tables.Sort(static (a, b) =>
            {
                var byTime = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
                return byTime != 0 ? byTime : string.CompareOrdinal(a.Name, b.Name);
            });

            var exceptPath = except is null ? null : Path.GetFullPath(except);
            var kept = new HashSet<string>(StringComparer.Ordinal);
            if (exceptPath is not null)
            {
                kept.Add(exceptPath);
            }

            for (var i = 0; i < tables.Count; i++)
            {
                var path = tables[i].FullName;
                if (i < keep || path == exceptPath)
                {
                    kept.Add(path);
                }
                else if (TryDelete(path))
                {
                    deleted++;
                    TryDelete(path + TrueHdrTableFile.FailedSuffix);
                }
            }

            var old = DateTime.UtcNow - LeftOverAfter;
            foreach (var file in others)
            {
                var path = file.FullName;
                var leftOver = file.LastWriteTimeUtc < old
                    && (path.EndsWith(TrueHdrTableFile.TemporarySuffix, StringComparison.Ordinal)
                        || (TableOf(path) is { } table && !kept.Contains(table)));
                if (leftOver)
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            // The directory went away or cannot be listed: what was deleted so far was.
        }

        return deleted;
    }

    /// <summary>The table a failure record or a lock file belongs to; null for any other file.</summary>
    private static string? TableOf(string path)
    {
        foreach (var suffix in (ReadOnlySpan<string>)[TrueHdrTableFile.FailedSuffix, TrueHdrTableFile.LockSuffix])
        {
            if (path.EndsWith(suffix, StringComparison.Ordinal) && path.AsSpan(0, path.Length - suffix.Length).EndsWith(TrueHdrTableFile.Extension, StringComparison.Ordinal))
            {
                return path[..^suffix.Length];
            }
        }

        return null;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return false;
        }
    }

    private static bool IsFileFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
