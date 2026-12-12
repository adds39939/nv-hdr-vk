using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NvHdrVk.Core.TrueHdr;

/// <summary>What reading a table file found.</summary>
public enum TableFileStatus
{
    /// <summary>The file is a whole table for the key asked for, built with an SDK that has not changed since.</summary>
    Ok,

    /// <summary>There is no file at the path.</summary>
    Missing,

    /// <summary>The file is there and cannot be opened or read.</summary>
    Unreadable,

    /// <summary>The file does not begin as a table file does.</summary>
    NotATable,

    /// <summary>A table file of a version of the format this program does not read.</summary>
    WrongVersion,

    /// <summary>A sound table, for other values of the tunables than the ones asked for.</summary>
    WrongKey,

    /// <summary>The file ends before a table does.</summary>
    Truncated,

    /// <summary>The header or the data is not what was written: a checksum does not match, or the file is too long.</summary>
    Corrupt,

    /// <summary>A sound table whose SDK library has changed or gone since it was built.</summary>
    Stale,
}

/// <summary>
/// A TrueHDR table on disk: the output word for each of the 16,777,216 SDR colours under one
/// <see cref="TrueHdrTableKey"/>, built by <c>nvhdr build-table</c> in a process of its own and read by the layer inside
/// a game straight into the memory a texture is uploaded from.
/// <para>
/// The file is a header of <see cref="HeaderBytes"/> bytes followed by <see cref="DataBytes"/> bytes of data, and
/// nothing else. Everything is little endian. The header, by offset:
/// </para>
/// <list type="table">
/// <item><term>0</term><description>8 bytes: the magic, the ASCII characters <c>NVHDRTBL</c>.</description></item>
/// <item><term>8</term><description>32 bits, unsigned: the version of the format, <see cref="FormatVersion"/>.</description></item>
/// <item><term>12</term><description>32 bits, unsigned: the header's length in bytes, which is where the data starts (4096).</description></item>
/// <item><term>16</term><description>32 bits, signed: peak nits, as the settings have it.</description></item>
/// <item><term>20</term><description>32 bits, signed: middle grey, as the settings have it.</description></item>
/// <item><term>24</term><description>32 bits, signed: contrast, as TrueHDR takes it (0 to 200, 100 neutral).</description></item>
/// <item><term>28</term><description>32 bits, signed: saturation, as TrueHDR takes it (0 to 200, 100 neutral).</description></item>
/// <item><term>32</term><description>32 bits, unsigned: the number of entries (16,777,216).</description></item>
/// <item><term>36</term><description>32 bits, unsigned: bytes in an entry (4).</description></item>
/// <item><term>40</term><description>64 bits, unsigned: the checksum of the data (<see cref="TableChecksum"/>).</description></item>
/// <item><term>48</term><description>64 bits, signed: the length of the SDK's TrueHDR library when the table was built.</description></item>
/// <item><term>56</term><description>64 bits, signed: that library's modification time, in nanoseconds since 1970-01-01 UTC.</description></item>
/// <item><term>64</term><description>16 bits, unsigned: the length in bytes of the library's path.</description></item>
/// <item><term>66</term><description>16 bits, unsigned: the length in bytes of the SDK's version.</description></item>
/// <item><term>68</term><description>32 bits: zero.</description></item>
/// <item><term>72</term><description>64 bits, unsigned: the checksum of the header, taken with these eight bytes as zero.</description></item>
/// <item><term>80</term><description>The library's path and then the SDK's version, both UTF-8 with no terminator; zeros from there to the end of the header.</description></item>
/// </list>
/// <para>
/// The data is the table as <c>NvHdrVk.Vfx.TrueHdrTable.Build</c> fills it: one 32-bit <c>A2B10G10R10</c> word in
/// BT.2020 PQ for each colour, the entry for red r, green g and blue b at index <c>r | g &lt;&lt; 8 | b &lt;&lt; 16</c>.
/// </para>
/// <para>
/// Nothing here uses reflection or anything a trimmed, ahead-of-time compiled program lacks: this is read inside the
/// layer.
/// </para>
/// </summary>
public static class TrueHdrTableFile
{
    /// <summary>Colours in a table: one for each 8-bit red, green and blue.</summary>
    public const int Entries = 1 << 24;

    /// <summary>Bytes of data: an <c>A2B10G10R10</c> word, little endian, for each entry.</summary>
    public const int DataBytes = Entries * 4;

    /// <summary>Bytes of header: the data starts here.</summary>
    public const int HeaderBytes = 4096;

    /// <summary>The version of the format this program writes and reads.</summary>
    /// <remarks>2: a table for a peak above 1,000 nits is TrueHDR's for 1,000 multiplied up (<see cref="TrueHdrScale"/>); in version 1 it was cut off there.</remarks>
    public const int FormatVersion = 2;

    public const string Extension = ".tbl";

    /// <summary><c>&lt;table path&gt;.failed</c>: one line of text saying why the last build of that table failed.</summary>
    public const string FailedSuffix = ".failed";

    /// <summary><c>&lt;table path&gt;.lock</c>: held by the builder of that table for as long as it builds.</summary>
    public const string LockSuffix = ".lock";

    /// <summary>What every file being written ends in until it is renamed to its name.</summary>
    public const string TemporarySuffix = ".tmp";

    private const int VersionOffset = 8;
    private const int HeaderLengthOffset = 12;
    private const int KeyOffset = 16;
    private const int EntriesOffset = 32;
    private const int EntryBytesOffset = 36;
    private const int DataChecksumOffset = 40;
    private const int LibraryLengthOffset = 48;
    private const int LibraryModifiedOffset = 56;
    private const int PathBytesOffset = 64;
    private const int VersionBytesOffset = 66;
    private const int HeaderChecksumOffset = 72;
    private const int TextOffset = 80;
    private const long FileBytes = HeaderBytes + (long)DataBytes;

    /// <summary>The most a failure's line is allowed to be, in characters and (read back) in bytes.</summary>
    private const int MaxFailureLength = 1000;

    private static int _temporarySerial;

    private static ReadOnlySpan<byte> Magic => "NVHDRTBL"u8;

    /// <summary>
    /// Reads the table at <paramref name="path"/> into <paramref name="destination"/>, which must be exactly
    /// <see cref="DataBytes"/> long and may be any memory at all (the bytes are read from the file straight into it).
    /// Checked, in this order: that the file is there and opens, the magic, the version, the header's checksum, the
    /// file's length, that the table is for <paramref name="key"/>, that the SDK library named in the header is still
    /// the file it was (<see cref="TableSdkStamp.StillCurrent"/>), and the checksum of the data as it was read.
    /// <para>
    /// Never throws for anything a file can hold or an operating system can refuse; only for a destination of the
    /// wrong length. On any result but <see cref="TableFileStatus.Ok"/> the contents of <paramref name="destination"/>
    /// are unspecified and <paramref name="detail"/> is one short sentence for a log.
    /// </para>
    /// </summary>
    public static TableFileStatus Read(string path, in TrueHdrTableKey key, Span<byte> destination, out string? detail)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (destination.Length != DataBytes)
        {
            throw new ArgumentException($"A table's data is {DataBytes} bytes; the destination has {destination.Length}.", nameof(destination));
        }

        try
        {
            using var file = Open(path);
            var status = ReadHeader(file, key, out var checksum, out detail);
            if (status != TableFileStatus.Ok)
            {
                return status;
            }

            var read = ReadFully(file, destination, HeaderBytes);
            if (read < DataBytes)
            {
                detail = $"it ended after {read} of its {DataBytes} bytes of data";
                return TableFileStatus.Truncated;
            }

            return CheckData(TableChecksum.Of(destination), checksum, out detail);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return Failed(e, out detail);
        }
    }

    /// <summary>
    /// Everything <see cref="Read"/> checks, without keeping the data: the file is read through a small buffer. For
    /// whoever only needs to know whether the table at <paramref name="path"/> is good (the builder, before it loads
    /// an SDK to build what is already there).
    /// </summary>
    public static TableFileStatus Verify(string path, in TrueHdrTableKey key, out string? detail)
    {
        ArgumentNullException.ThrowIfNull(path);
        const int BufferBytes = 1 << 20;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            using var file = Open(path);
            var status = ReadHeader(file, key, out var expected, out detail);
            if (status != TableFileStatus.Ok)
            {
                return status;
            }

            var checksum = TableChecksum.Start();
            var chunk = buffer.AsSpan(0, BufferBytes);
            for (long done = 0; done < DataBytes; done += BufferBytes)
            {
                var read = ReadFully(file, chunk, HeaderBytes + done);
                if (read < BufferBytes)
                {
                    detail = $"it ended after {done + read} of its {DataBytes} bytes of data";
                    return TableFileStatus.Truncated;
                }

                checksum.Add(chunk);
            }

            return CheckData(checksum.Finish([]), expected, out detail);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return Failed(e, out detail);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Reads only the header of the table at <paramref name="path"/> (cheap: 4 KiB and the file's length): what it is a
    /// table of and what it was built with. For <c>nvhdr doctor</c>, and for deciding whether a build is needed without
    /// reading 64 MiB. The data is not looked at, so <see cref="TableFileStatus.Ok"/> here says the header is sound,
    /// the file is as long as a table and its SDK library has not changed; it never says
    /// <see cref="TableFileStatus.WrongKey"/>, the key being the caller's to compare.
    /// <para>
    /// <paramref name="key"/> and <paramref name="sdk"/> are the file's whenever its header is sound: with
    /// <see cref="TableFileStatus.Ok"/> and <see cref="TableFileStatus.Stale"/>, and for a file cut short or grown
    /// after its header. Otherwise they are empty. Never throws for any file content or I/O failure.
    /// </para>
    /// </summary>
    public static TableFileStatus ReadHeader(string path, out TrueHdrTableKey key, out TableSdkStamp sdk, out string? detail)
    {
        ArgumentNullException.ThrowIfNull(path);
        key = default;
        sdk = default;
        try
        {
            using var file = Open(path);
            Span<byte> header = stackalloc byte[HeaderBytes];
            var read = ReadFully(file, header, 0);
            var status = ParseHeader(header[..read], RandomAccess.GetLength(file), out key, out sdk, out _, out detail);
            return status == TableFileStatus.Ok ? CheckSdk(sdk, out detail) : status;
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return Failed(e, out detail);
        }
    }

    /// <summary>
    /// Writes a table file whole or not at all: to a temporary file in the same directory, whose name no other
    /// process uses, which is flushed to the disk and then renamed over <paramref name="path"/>. A reader of
    /// <paramref name="path"/> sees the table that was there before or this one, never part of one. The directory is
    /// created when it is not there.
    /// <para>
    /// Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the file cannot be written
    /// (nothing is left behind then), and <see cref="ArgumentException"/> for a table of the wrong size or a stamp
    /// whose path and version do not fit the header.
    /// </para>
    /// </summary>
    public static void Write(string path, in TrueHdrTableKey key, in TableSdkStamp sdk, ReadOnlySpan<uint> table)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (table.Length != Entries)
        {
            throw new ArgumentException($"A table has {Entries} entries; this one has {table.Length}.", nameof(table));
        }

        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Table files are written on little-endian machines only.");
        }

        var data = MemoryMarshal.AsBytes(table);
        Span<byte> header = stackalloc byte[HeaderBytes];
        FormatHeader(header, key, sdk, TableChecksum.Of(data));

        path = Path.GetFullPath(path);
        var temporary = TemporaryFor(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new IOException($"{path} is not a file's path."));

            // Whatever is at the temporary name (a link someone put there) is removed first, so that a new file is
            // made and nothing is written through a link.
            File.Delete(temporary);
            using (var file = File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.None, preallocationSize: FileBytes))
            {
                RandomAccess.Write(file, header, 0);
                RandomAccess.Write(file, data, HeaderBytes);
                RandomAccess.FlushToDisk(file);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>
    /// Records, in <c>&lt;path&gt;.failed</c>, why the last build of the table at <paramref name="path"/> failed:
    /// <paramref name="reason"/> as one line (line ends in it become spaces). Written through a temporary file and a rename, as the table is. A
    /// record that cannot be written is given up on without an exception: whoever calls this is already failing.
    /// </summary>
    public static void WriteFailure(string path, string reason)
    {
        ArgumentNullException.ThrowIfNull(path);
        var line = OneLine((reason ?? "").ReplaceLineEndings(" "));
        string? temporary = null;
        try
        {
            var target = Path.GetFullPath(path) + FailedSuffix;
            if (Path.GetDirectoryName(target) is not { } directory)
            {
                return;
            }

            Directory.CreateDirectory(directory);
            temporary = TemporaryFor(target);
            File.Delete(temporary);
            using (var file = File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                RandomAccess.Write(file, Encoding.UTF8.GetBytes(line + "\n"), 0);
            }

            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            if (temporary is not null)
            {
                TryDelete(temporary);
            }
        }
    }

    /// <summary>Removes <c>&lt;path&gt;.failed</c>, after a build that worked. Never throws for a file that is not there or cannot be removed.</summary>
    public static void ClearFailure(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        TryDelete(path + FailedSuffix);
    }

    /// <summary>
    /// Why the last build of the table at <paramref name="path"/> failed, as <see cref="WriteFailure"/> recorded it:
    /// one line. Null when there is no record (or it cannot be read). Never throws.
    /// </summary>
    public static string? ReadFailure(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var record = path + FailedSuffix;
        if (!File.Exists(record))
        {
            // The usual answer, and asked for a hundred times a second while a builder runs: without an exception.
            return null;
        }

        try
        {
            using var file = File.OpenHandle(record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> bytes = stackalloc byte[MaxFailureLength * 3];
            var line = OneLine(Encoding.UTF8.GetString(bytes[..ReadFully(file, bytes, 0)]));
            return line.Length > 0 ? line : "the build failed and left no reason";
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            return null;
        }
    }

    /// <summary>A name beside <paramref name="path"/> that only this call uses, ending in <see cref="TemporarySuffix"/>.</summary>
    private static string TemporaryFor(string path) =>
        $"{path}.{Environment.ProcessId}-{Interlocked.Increment(ref _temporarySerial)}{TemporarySuffix}";

    /// <summary>The first line of <paramref name="text"/>, trimmed and no longer than a failure's line may be.</summary>
    private static string OneLine(string? text)
    {
        var line = (text ?? "").AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        line = (end < 0 ? line : line[..end]).TrimEnd();
        return (line.Length > MaxFailureLength ? line[..MaxFailureLength] : line).ToString();
    }

    private static SafeFileHandle Open(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);

    /// <summary>Reads until <paramref name="destination"/> is full or the file ends; returns how many bytes were read.</summary>
    private static int ReadFully(SafeFileHandle file, Span<byte> destination, long offset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(file, destination[total..], offset + total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>The header of an open file, held to everything that can be asked of it before the data is read.</summary>
    private static TableFileStatus ReadHeader(SafeFileHandle file, in TrueHdrTableKey key, out ulong dataChecksum, out string? detail)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        var read = ReadFully(file, header, 0);
        var status = ParseHeader(header[..read], RandomAccess.GetLength(file), out var fileKey, out var sdk, out dataChecksum, out detail);
        if (status != TableFileStatus.Ok)
        {
            return status;
        }

        if (fileKey != key)
        {
            detail = $"it is the table for {fileKey}, not for {key}";
            return TableFileStatus.WrongKey;
        }

        return CheckSdk(sdk, out detail);
    }

    private static TableFileStatus CheckSdk(in TableSdkStamp sdk, out string? detail)
    {
        if (sdk.StillCurrent())
        {
            detail = null;
            return TableFileStatus.Ok;
        }

        detail = $"the SDK library it was built with ({sdk.LibraryPath}) has changed or is gone";
        return TableFileStatus.Stale;
    }

    private static TableFileStatus CheckData(ulong checksum, ulong expected, out string? detail)
    {
        if (checksum == expected)
        {
            detail = null;
            return TableFileStatus.Ok;
        }

        detail = $"its data has the checksum {checksum:x16} where its header says {expected:x16}";
        return TableFileStatus.Corrupt;
    }

    private static bool IsFileFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException
        || (e is ArgumentException and not ArgumentNullException);

    private static TableFileStatus Failed(Exception e, out string? detail)
    {
        if (e is FileNotFoundException or DirectoryNotFoundException)
        {
            detail = "there is no such file";
            return TableFileStatus.Missing;
        }

        detail = $"it cannot be read: {e.Message.ReplaceLineEndings(" ").Trim()}";
        return TableFileStatus.Unreadable;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (IsFileFailure(e))
        {
            // Not there, or not to be removed: either way there is nothing more to do about it here.
        }
    }

    /// <summary>
    /// What the first bytes of a file say. <paramref name="header"/> is as much of the header as the file had (up to
    /// <see cref="HeaderBytes"/>) and <paramref name="fileLength"/> the whole file's length. The SDK stamp is read out
    /// but not held against the file system: that is the caller's next step.
    /// </summary>
    internal static TableFileStatus ParseHeader(ReadOnlySpan<byte> header, long fileLength, out TrueHdrTableKey key, out TableSdkStamp sdk, out ulong dataChecksum, out string? detail)
    {
        key = default;
        sdk = default;
        dataChecksum = 0;

        // A file that stops inside the magic is a table cut short when what there is of it is the magic's beginning.
        var seen = Math.Min(header.Length, Magic.Length);
        if (!header[..seen].SequenceEqual(Magic[..seen]))
        {
            detail = "it does not begin as a table file does";
            return TableFileStatus.NotATable;
        }

        if (header.Length < HeaderLengthOffset)
        {
            detail = $"it ends after {header.Length} bytes, inside its header";
            return TableFileStatus.Truncated;
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(header[VersionOffset..]);
        if (version != FormatVersion)
        {
            detail = $"it is version {version} of the format, and this program reads version {FormatVersion}";
            return TableFileStatus.WrongVersion;
        }

        if (header.Length < HeaderBytes)
        {
            detail = $"it ends after {header.Length} bytes, inside its header";
            return TableFileStatus.Truncated;
        }

        header = header[..HeaderBytes];
        var stated = BinaryPrimitives.ReadUInt64LittleEndian(header[HeaderChecksumOffset..]);
        var actual = HeaderChecksum(header);
        if (stated != actual)
        {
            detail = $"its header has the checksum {actual:x16} where it says {stated:x16}";
            return TableFileStatus.Corrupt;
        }

        int pathBytes = BinaryPrimitives.ReadUInt16LittleEndian(header[PathBytesOffset..]);
        int versionBytes = BinaryPrimitives.ReadUInt16LittleEndian(header[VersionBytesOffset..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[HeaderLengthOffset..]) != HeaderBytes
            || BinaryPrimitives.ReadUInt32LittleEndian(header[EntriesOffset..]) != Entries
            || BinaryPrimitives.ReadUInt32LittleEndian(header[EntryBytesOffset..]) != sizeof(uint)
            || TextOffset + pathBytes + versionBytes > HeaderBytes)
        {
            detail = "its header describes something other than a table of this version";
            return TableFileStatus.Corrupt;
        }

        key = TrueHdrTableKey.FromTrueHdr(
            BinaryPrimitives.ReadInt32LittleEndian(header[KeyOffset..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[(KeyOffset + 4)..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[(KeyOffset + 8)..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[(KeyOffset + 12)..]));
        sdk = new TableSdkStamp(
            Encoding.UTF8.GetString(header.Slice(TextOffset, pathBytes)),
            BinaryPrimitives.ReadInt64LittleEndian(header[LibraryLengthOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(header[LibraryModifiedOffset..]),
            Encoding.UTF8.GetString(header.Slice(TextOffset + pathBytes, versionBytes)));
        dataChecksum = BinaryPrimitives.ReadUInt64LittleEndian(header[DataChecksumOffset..]);

        if (fileLength < FileBytes)
        {
            detail = $"it has {fileLength} bytes where a table has {FileBytes}";
            return TableFileStatus.Truncated;
        }

        if (fileLength > FileBytes)
        {
            detail = $"it has {fileLength} bytes where a table has {FileBytes}";
            return TableFileStatus.Corrupt;
        }

        detail = null;
        return TableFileStatus.Ok;
    }

    /// <summary>Fills <paramref name="header"/> (<see cref="HeaderBytes"/> long) for a table with this key, stamp and data checksum.</summary>
    internal static void FormatHeader(Span<byte> header, in TrueHdrTableKey key, in TableSdkStamp sdk, ulong dataChecksum)
    {
        var path = Encoding.UTF8.GetBytes(sdk.LibraryPath ?? "");
        var version = Encoding.UTF8.GetBytes(sdk.Version ?? "");
        if (TextOffset + path.Length + version.Length > HeaderBytes)
        {
            throw new ArgumentException($"The SDK library's path and version take {path.Length + version.Length} bytes, and a table's header has room for {HeaderBytes - TextOffset}.", nameof(sdk));
        }

        header.Clear();
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[VersionOffset..], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(header[HeaderLengthOffset..], HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[KeyOffset..], key.PeakNits);
        BinaryPrimitives.WriteInt32LittleEndian(header[(KeyOffset + 4)..], key.MiddleGrey);
        BinaryPrimitives.WriteInt32LittleEndian(header[(KeyOffset + 8)..], key.TrueHdrContrast);
        BinaryPrimitives.WriteInt32LittleEndian(header[(KeyOffset + 12)..], key.TrueHdrSaturation);
        BinaryPrimitives.WriteUInt32LittleEndian(header[EntriesOffset..], Entries);
        BinaryPrimitives.WriteUInt32LittleEndian(header[EntryBytesOffset..], sizeof(uint));
        BinaryPrimitives.WriteUInt64LittleEndian(header[DataChecksumOffset..], dataChecksum);
        BinaryPrimitives.WriteInt64LittleEndian(header[LibraryLengthOffset..], sdk.LibraryLength);
        BinaryPrimitives.WriteInt64LittleEndian(header[LibraryModifiedOffset..], sdk.LibraryModifiedUnixNs);
        BinaryPrimitives.WriteUInt16LittleEndian(header[PathBytesOffset..], (ushort)path.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header[VersionBytesOffset..], (ushort)version.Length);
        path.CopyTo(header[TextOffset..]);
        version.CopyTo(header[(TextOffset + path.Length)..]);
        BinaryPrimitives.WriteUInt64LittleEndian(header[HeaderChecksumOffset..], HeaderChecksum(header));
    }

    /// <summary>The checksum of a whole header, with the eight bytes that hold it taken as zero.</summary>
    private static ulong HeaderChecksum(ReadOnlySpan<byte> header)
    {
        Span<byte> copy = stackalloc byte[HeaderBytes];
        header[..HeaderBytes].CopyTo(copy);
        copy.Slice(HeaderChecksumOffset, sizeof(ulong)).Clear();
        return TableChecksum.Of(copy);
    }
}
