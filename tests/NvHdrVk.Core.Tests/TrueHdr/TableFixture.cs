using System.Runtime.InteropServices;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Core.Tests.TrueHdr;

/// <summary>
/// What the table file tests share, made once because a table is 64 MiB: a made-up table, a file holding it, a
/// buffer to read one back into, and a file standing in for the SDK library a table is stamped with. All of it in the
/// test process's own temporary directory, and shared by the classes of <see cref="TableFiles"/>.
/// </summary>
public sealed class TableFixture : IDisposable
{
    public TableFixture()
    {
        Directory = Path.Combine(IsolatedSettings.Directory, "tables", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);

        // No table TrueHDR would write, and nothing that repeats: every entry a scramble of its own index.
        Table = GC.AllocateUninitializedArray<uint>(TrueHdrTableFile.Entries);
        for (var i = 0; i < Table.Length; i++)
        {
            var x = (uint)i * 0x9E37_79B9u;
            Table[i] = x ^ (x >> 15) ^ 0xC000_0000u;
        }

        Buffer = GC.AllocateUninitializedArray<byte>(TrueHdrTableFile.DataBytes);
        Library = NewLibrary("fixture");
        Stamp = TableSdkStamp.Of(Library, "1.3.0") ?? throw new InvalidOperationException("The stand-in library is not there.");
        Good = Path.Combine(Directory, Key.FileName);
        TrueHdrTableFile.Write(Good, Key, Stamp, Table);
    }

    public string Directory { get; }

    public TrueHdrTableKey Key { get; } = new(1000, 50, 0, 0);

    public uint[] Table { get; }

    /// <summary>Room for one table's data, for whichever test is reading. The tests of a class run one at a time.</summary>
    public byte[] Buffer { get; }

    /// <summary>The file the fixture's table is stamped with.</summary>
    public string Library { get; }

    public TableSdkStamp Stamp { get; }

    /// <summary>A whole, sound table file for <see cref="Key"/>. Not to be changed: a test that damages a table takes a <see cref="Copy"/>.</summary>
    public string Good { get; }

    /// <summary>A file standing in for the SDK's TrueHDR library, with a time in the past that a file system keeps exactly.</summary>
    public string NewLibrary(string name)
    {
        var path = Path.Combine(Directory, $"{name}-{Guid.NewGuid():N}.so");
        File.WriteAllText(path, "not really a library");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 8, 22, 9, 23, 0, DateTimeKind.Utc));
        return path;
    }

    /// <summary>A directory of the caller's own under the fixture's.</summary>
    public string NewDirectory()
    {
        var path = Path.Combine(Directory, Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A copy of <see cref="Good"/> for a test to damage. The caller deletes it: each is 64 MiB.</summary>
    public string Copy()
    {
        var path = Path.Combine(NewDirectory(), Key.FileName);
        File.Copy(Good, path);
        return path;
    }

    /// <summary>
    /// A file with a table's header and length and no data to speak of (a hole, where the file system has them): all
    /// that a test of what the header says needs.
    /// </summary>
    public string HeaderOnly(in TrueHdrTableKey key, in TableSdkStamp stamp)
    {
        var path = Path.Combine(NewDirectory(), key.FileName);
        var header = new byte[TrueHdrTableFile.HeaderBytes];
        TrueHdrTableFile.FormatHeader(header, key, stamp, dataChecksum: 0);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(header);
        file.SetLength(TrueHdrTableFile.HeaderBytes + (long)TrueHdrTableFile.DataBytes);
        return path;
    }

    public bool BufferHoldsTheTable() => MemoryMarshal.Cast<byte, uint>(Buffer.AsSpan()).SequenceEqual(Table);

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The process's whole temporary directory goes when it ends.
        }
    }
}

/// <summary>The tests that need a whole table share one <see cref="TableFixture"/>, and so run one class at a time.</summary>
[CollectionDefinition(Name)]
public sealed class TableFiles : ICollectionFixture<TableFixture>
{
    public const string Name = "TrueHDR table files";
}
