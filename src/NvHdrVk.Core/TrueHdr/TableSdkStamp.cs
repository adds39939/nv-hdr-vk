namespace NvHdrVk.Core.TrueHdr;

/// <summary>
/// What a table was built with: the SDK's TrueHDR feature library (<c>libnvVFXTrueHDR.so</c>) as a file, by its path,
/// length and modification time, and the SDK's version as it reported it. A table is only as good as the SDK that
/// made it, so a table whose library has since been replaced, updated or removed is stale and is built again.
/// </summary>
/// <param name="LibraryPath">The library's absolute path.</param>
/// <param name="LibraryLength">Its length in bytes when the table was built.</param>
/// <param name="LibraryModifiedUnixNs">Its modification time then, in nanoseconds since 1970-01-01 UTC.</param>
/// <param name="Version">The SDK's version, e.g. "1.3.0". For people: it takes no part in <see cref="StillCurrent"/>.</param>
public readonly record struct TableSdkStamp(string LibraryPath, long LibraryLength, long LibraryModifiedUnixNs, string Version)
{
    /// <summary>
    /// The stamp of the library at <paramref name="libraryPath"/> as it is now; null when there is no such file or it
    /// cannot be looked at. A symbolic link is followed: the stamp is of the file that would be loaded.
    /// </summary>
    public static TableSdkStamp? Of(string libraryPath, string version) =>
        TryStat(libraryPath, out var length, out var modified)
            ? new TableSdkStamp(Path.GetFullPath(libraryPath), length, modified, version ?? "")
            : null;

    /// <summary>
    /// True when the file at <see cref="LibraryPath"/> has the length and modification time it had when the stamp was
    /// taken. False when it has changed, has gone or cannot be looked at. Never throws.
    /// </summary>
    public bool StillCurrent() =>
        TryStat(LibraryPath, out var length, out var modified) && length == LibraryLength && modified == LibraryModifiedUnixNs;

    private static bool TryStat(string? path, out long length, out long modifiedUnixNs)
    {
        length = 0;
        modifiedUnixNs = 0;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        try
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null)
            {
                if (file.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target)
                {
                    return false;
                }

                file = target;
            }

            if (!file.Exists)
            {
                return false;
            }

            length = file.Length;
            modifiedUnixNs = (file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
