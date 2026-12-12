using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Core.Tests.TrueHdr;

/// <summary>
/// The table file: what is written is what is read, and everything else a file at that name can be is told apart.
/// A table is 64 MiB, so one made-up table and one file of it are shared (<see cref="TableFixture"/>), tests that
/// damage a file take a copy and delete it, and tests of the header alone use a file with no data behind it.
/// </summary>
[Collection(TableFiles.Name)]
public class TrueHdrTableFileTests(TableFixture tables)
{
    private const long FileBytes = TrueHdrTableFile.HeaderBytes + (long)TrueHdrTableFile.DataBytes;

    private static readonly TrueHdrTableKey OtherKey = new(650, 30, 40, 60);

    private TableFileStatus Read(string path, out string? detail) => TrueHdrTableFile.Read(path, tables.Key, tables.Buffer, out detail);

    /// <summary>All three ways of looking at a file agree on <paramref name="expected"/>, and say something about it.</summary>
    private void AssertAll(TableFileStatus expected, string path)
    {
        Assert.Equal(expected, Read(path, out var detail));
        Assert.False(string.IsNullOrWhiteSpace(detail));
        Assert.DoesNotContain('\n', detail);
        Assert.Equal(expected, TrueHdrTableFile.Verify(path, tables.Key, out detail));
        Assert.False(string.IsNullOrWhiteSpace(detail));
        Assert.Equal(expected, TrueHdrTableFile.ReadHeader(path, out _, out _, out detail));
        Assert.False(string.IsNullOrWhiteSpace(detail));
    }

    private static void Flip(string path, long position, int bit)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        file.Position = position;
        var value = file.ReadByte();
        file.Position = position;
        file.WriteByte((byte)(value ^ (1 << bit)));
    }

    private static void DeleteWithDirectory(string path) => Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);

    [Fact]
    public void A_table_written_is_the_table_read_back_word_for_word()
    {
        Array.Clear(tables.Buffer);
        Assert.Equal(TableFileStatus.Ok, Read(tables.Good, out var detail));
        Assert.Null(detail);
        Assert.True(tables.BufferHoldsTheTable());

        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(tables.Good, tables.Key, out detail));
        Assert.Null(detail);

        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(tables.Good, out var key, out var sdk, out detail));
        Assert.Null(detail);
        Assert.Equal(tables.Key, key);
        Assert.Equal(tables.Stamp, sdk);
        Assert.Equal("1.3.0", sdk.Version);
        Assert.Equal(FileBytes, new FileInfo(tables.Good).Length);
    }

    /// <summary>The layout the documentation gives, read here without the reader: another program could be written from it.</summary>
    [Fact]
    public void The_file_is_laid_out_as_documented()
    {
        Assert.Equal(1 << 24, TrueHdrTableFile.Entries);
        Assert.Equal(64 * 1024 * 1024, TrueHdrTableFile.DataBytes);
        Assert.Equal(4096, TrueHdrTableFile.HeaderBytes);
        Assert.Equal(".tbl", TrueHdrTableFile.Extension);
        Assert.Equal(".failed", TrueHdrTableFile.FailedSuffix);

        var head = new byte[TrueHdrTableFile.HeaderBytes + 16];
        using (var file = File.OpenRead(tables.Good))
        {
            file.ReadExactly(head);
        }

        var path = Encoding.UTF8.GetBytes(tables.Stamp.LibraryPath);
        Assert.Equal("NVHDRTBL"u8, head.AsSpan(0, 8));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8)));
        Assert.Equal(4096u, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12)));
        Assert.Equal(1000, BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(16)));
        Assert.Equal(50, BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(20)));
        Assert.Equal(100, BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(24)));
        Assert.Equal(100, BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(28)));
        Assert.Equal(1u << 24, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(32)));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(36)));
        Assert.Equal(TableChecksum.Of(MemoryMarshal.AsBytes(tables.Table.AsSpan())), BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(40)));
        Assert.Equal(tables.Stamp.LibraryLength, BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(48)));
        Assert.Equal(tables.Stamp.LibraryModifiedUnixNs, BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(56)));
        Assert.Equal(path.Length, BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(64)));
        Assert.Equal(5, BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(66)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(68)));
        Assert.Equal(path, head.AsSpan(80, path.Length));
        Assert.Equal("1.3.0"u8, head.AsSpan(80 + path.Length, 5));
        Assert.All(head[(85 + path.Length)..4096], b => Assert.Equal(0, b));

        // The header's own checksum is of the header with those eight bytes as zero.
        var stated = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(72));
        var zeroed = head.AsSpan(0, 4096).ToArray();
        zeroed.AsSpan(72, 8).Clear();
        Assert.Equal(TableChecksum.Of(zeroed), stated);

        // The data follows at once: entry r | g << 8 | b << 16, each a little-endian word.
        Assert.Equal(tables.Table[0], BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4096)));
        Assert.Equal(tables.Table[3], BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4096 + 12)));
        using (var file = File.OpenRead(tables.Good))
        {
            var word = new byte[4];
            var index = 0x12 | (0x34 << 8) | (0x56 << 16);
            file.Position = 4096 + (index * 4L);
            file.ReadExactly(word);
            Assert.Equal(tables.Table[index], BinaryPrimitives.ReadUInt32LittleEndian(word));
        }
    }

    [Fact]
    public void A_file_or_a_directory_that_is_not_there_is_missing()
    {
        AssertAll(TableFileStatus.Missing, Path.Combine(tables.Directory, "no-such.tbl"));
        AssertAll(TableFileStatus.Missing, Path.Combine(tables.Directory, "no-such-directory", "no-such.tbl"));
    }

    [Fact]
    public void Something_that_cannot_be_read_is_unreadable_and_nothing_is_thrown()
    {
        // A directory at the table's name.
        AssertAll(TableFileStatus.Unreadable, tables.NewDirectory());

        // A name no file can have.
        var status = Read(Path.Combine(tables.Directory, "nul\0name.tbl"), out var detail);
        Assert.Contains(status, new[] { TableFileStatus.Unreadable, TableFileStatus.Missing });
        Assert.NotNull(detail);

        if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
        {
            var locked = tables.HeaderOnly(tables.Key, tables.Stamp);
            File.SetUnixFileMode(locked, UnixFileMode.None);
            AssertAll(TableFileStatus.Unreadable, locked);
            DeleteWithDirectory(locked);
        }
    }

    [Fact]
    public void A_file_that_is_something_else_is_not_a_table()
    {
        var directory = tables.NewDirectory();
        var text = Path.Combine(directory, "text.tbl");
        File.WriteAllText(text, "peak 1000, middle grey 50\n");
        AssertAll(TableFileStatus.NotATable, text);

        // As long as a table, with a table's header but for one letter of the magic.
        var almost = tables.HeaderOnly(tables.Key, tables.Stamp);
        Flip(almost, 7, 0);
        AssertAll(TableFileStatus.NotATable, almost);
        Flip(almost, 7, 0);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(almost, out _, out _, out _));
        Flip(almost, 0, 5);
        AssertAll(TableFileStatus.NotATable, almost);
        DeleteWithDirectory(almost);

        // A PNG, which is neither short nor text.
        var png = Path.Combine(directory, "picture.tbl");
        File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[5000]]);
        AssertAll(TableFileStatus.NotATable, png);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(3u)]
    [InlineData(0x0100_0000u)]
    [InlineData(uint.MaxValue)]
    public void Another_version_of_the_format_is_refused_as_that(uint version)
    {
        var path = tables.HeaderOnly(tables.Key, tables.Stamp);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, version);
            file.Position = 8;
            file.Write(bytes);
        }

        AssertAll(TableFileStatus.WrongVersion, path);
        TrueHdrTableFile.ReadHeader(path, out _, out _, out var detail);
        Assert.Equal($"it is version {version} of the format, and this program reads version {TrueHdrTableFile.FormatVersion}", detail);
        DeleteWithDirectory(path);
    }

    /// <summary>A writer that was killed, a disk that filled, a copy that stopped: wherever the file ends, it is known to be short.</summary>
    [Fact]
    public void A_file_cut_short_anywhere_is_truncated()
    {
        var path = tables.Copy();
        try
        {
            long[] lengths =
            [
                FileBytes - 1, FileBytes - 4, FileBytes - 4096, TrueHdrTableFile.HeaderBytes + (TrueHdrTableFile.DataBytes / 2) + 3,
                TrueHdrTableFile.HeaderBytes + (1 << 20), TrueHdrTableFile.HeaderBytes + 1, TrueHdrTableFile.HeaderBytes,
                TrueHdrTableFile.HeaderBytes - 1, 2048, 80, 13, 12, 11, 8, 3, 0,
            ];
            foreach (var length in lengths)
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
                {
                    file.SetLength(length);
                }

                Assert.True(TableFileStatus.Truncated == Read(path, out var detail), $"cut to {length} bytes: {detail}");
                Assert.True(TableFileStatus.Truncated == TrueHdrTableFile.Verify(path, tables.Key, out detail), $"cut to {length} bytes: {detail}");
                Assert.True(TableFileStatus.Truncated == TrueHdrTableFile.ReadHeader(path, out var key, out _, out detail), $"cut to {length} bytes: {detail}");

                // With its header whole the file still says what it was.
                Assert.Equal(length >= TrueHdrTableFile.HeaderBytes ? tables.Key : default, key);
            }
        }
        finally
        {
            DeleteWithDirectory(path);
        }
    }

    /// <summary>
    /// A file that is as long as a table and has lost its end all the same: a hole where data was, as a file system
    /// leaves after a crash. Only the checksum can tell.
    /// </summary>
    [Fact]
    public void A_file_of_the_right_length_whose_end_is_zeros_is_corrupt()
    {
        var path = tables.Copy();
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                file.SetLength(FileBytes - 4096);
                file.SetLength(FileBytes);
            }

            Assert.Equal(TableFileStatus.Corrupt, Read(path, out _));
            Assert.Equal(TableFileStatus.Corrupt, TrueHdrTableFile.Verify(path, tables.Key, out _));
        }
        finally
        {
            DeleteWithDirectory(path);
        }
    }

    [Fact]
    public void A_file_longer_than_a_table_is_corrupt()
    {
        var path = tables.HeaderOnly(tables.Key, tables.Stamp);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            file.SetLength(FileBytes + 1);
        }

        AssertAll(TableFileStatus.Corrupt, path);
        DeleteWithDirectory(path);
    }

    /// <summary>The name is only where the cache looks: what a file is a table of is what its header says.</summary>
    [Fact]
    public void A_table_for_other_values_is_the_wrong_key_whatever_it_is_called()
    {
        Assert.Equal(TableFileStatus.WrongKey, TrueHdrTableFile.Read(tables.Good, OtherKey, tables.Buffer, out var detail));
        Assert.Equal("it is the table for peak 1000, middle grey 50, contrast 0, saturation 0, not for peak 650, middle grey 30, contrast 40, saturation 60", detail);
        Assert.Equal(TableFileStatus.WrongKey, TrueHdrTableFile.Verify(tables.Good, OtherKey, out _));

        // Each of the four values on its own is enough.
        foreach (var near in new[] { tables.Key with { PeakNits = 999 }, tables.Key with { MiddleGrey = 51 }, tables.Key with { Contrast = -1 }, tables.Key with { Saturation = 1 } })
        {
            Assert.Equal(TableFileStatus.WrongKey, TrueHdrTableFile.Verify(tables.Good, near, out _));
        }

        // A sound table under another key's name: the reader of that name's key is not given it.
        var misnamed = Path.Combine(tables.NewDirectory(), OtherKey.FileName);
        File.Copy(tables.Good, misnamed);
        try
        {
            Assert.Equal(TableFileStatus.WrongKey, TrueHdrTableFile.Read(misnamed, OtherKey, tables.Buffer, out _));
            Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(misnamed, out var key, out _, out _));
            Assert.Equal(tables.Key, key);
        }
        finally
        {
            DeleteWithDirectory(misnamed);
        }
    }

    [Fact]
    public void One_flipped_bit_in_the_data_is_corrupt()
    {
        var path = tables.Copy();
        try
        {
            (long Position, int Bit)[] flips = [(TrueHdrTableFile.HeaderBytes, 0), (TrueHdrTableFile.HeaderBytes + 33_554_437, 6), (FileBytes - 1, 7)];
            foreach (var (position, bit) in flips)
            {
                Flip(path, position, bit);
                Assert.Equal(TableFileStatus.Corrupt, Read(path, out var detail));
                Assert.Matches("^its data has the checksum [0-9a-f]{16} where its header says [0-9a-f]{16}$", detail);
                Assert.Equal(TableFileStatus.Corrupt, TrueHdrTableFile.Verify(path, tables.Key, out _));

                // The header knows nothing of it: only reading the data finds out.
                Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));
                Flip(path, position, bit);
            }

            Assert.Equal(TableFileStatus.Ok, Read(path, out _));
            Assert.True(tables.BufferHoldsTheTable());
        }
        finally
        {
            DeleteWithDirectory(path);
        }
    }

    [Theory]
    [InlineData(40, 0)] // the data's checksum
    [InlineData(47, 7)]
    [InlineData(72, 0)] // the header's own
    [InlineData(79, 7)]
    [InlineData(16, 3)] // the key
    [InlineData(56, 1)] // the library's time
    [InlineData(64, 0)] // the path's length
    [InlineData(90, 2)] // the path
    [InlineData(4095, 7)] // the padding
    public void One_flipped_bit_in_the_header_is_corrupt(int position, int bit)
    {
        var path = tables.HeaderOnly(tables.Key, tables.Stamp);
        Flip(path, position, bit);
        AssertAll(TableFileStatus.Corrupt, path);
        Flip(path, position, bit);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));
        DeleteWithDirectory(path);
    }

    /// <summary>Every bit of the header, one at a time: none can flip and leave a file that is taken for sound.</summary>
    [Fact]
    public void No_single_bit_of_the_header_can_flip_unseen()
    {
        var header = new byte[TrueHdrTableFile.HeaderBytes];
        TrueHdrTableFile.FormatHeader(header, tables.Key, tables.Stamp, 0x0123_4567_89AB_CDEF);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ParseHeader(header, FileBytes, out var key, out var sdk, out var checksum, out _));
        Assert.Equal((tables.Key, tables.Stamp, 0x0123_4567_89AB_CDEFul), (key, sdk, checksum));

        for (var bit = 0; bit < header.Length * 8; bit++)
        {
            header[bit / 8] ^= (byte)(1 << (bit % 8));
            var status = TrueHdrTableFile.ParseHeader(header, FileBytes, out _, out _, out _, out var detail);
            var expected = bit < 8 * 8 ? TableFileStatus.NotATable : bit < 12 * 8 ? TableFileStatus.WrongVersion : TableFileStatus.Corrupt;
            Assert.True(expected == status, $"bit {bit % 8} of byte {bit / 8}: {status} ({detail})");
            header[bit / 8] ^= (byte)(1 << (bit % 8));
        }
    }

    /// <summary>A header whose checksum is right and whose contents are not a table's of this version: a writer's mistake, not damage.</summary>
    [Theory]
    [InlineData(12, 8192u)] // another header length
    [InlineData(32, 1u << 20)] // another number of entries
    [InlineData(36, 8u)] // another size of entry
    [InlineData(64, 0x0FFF_0FFFu)] // text that runs past the header
    public void A_header_that_describes_something_else_is_corrupt(int offset, uint value)
    {
        var header = new byte[TrueHdrTableFile.HeaderBytes];
        TrueHdrTableFile.FormatHeader(header, tables.Key, tables.Stamp, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(offset), value);
        header.AsSpan(72, 8).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(72), TableChecksum.Of(header));
        Assert.Equal(TableFileStatus.Corrupt, TrueHdrTableFile.ParseHeader(header, FileBytes, out _, out _, out _, out var detail));
        Assert.Equal("its header describes something other than a table of this version", detail);
    }

    /// <summary>A table is the SDK's work: when the library it was built with is no longer that file, it is built again.</summary>
    [Fact]
    public void A_table_is_stale_once_its_sdk_library_changes_length_or_time_or_goes()
    {
        var library = tables.NewLibrary("stamped");
        var stamp = TableSdkStamp.Of(library, "1.3.0")!.Value;
        var path = tables.HeaderOnly(tables.Key, stamp);
        var time = File.GetLastWriteTimeUtc(library);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));
        Assert.True(stamp.StillCurrent());

        // Written again with the same bytes: a later time.
        File.SetLastWriteTimeUtc(library, time.AddSeconds(1));
        Assert.False(stamp.StillCurrent());
        Assert.Equal(TableFileStatus.Stale, Read(path, out var detail));
        Assert.Equal($"the SDK library it was built with ({library}) has changed or is gone", detail);
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.Verify(path, tables.Key, out _));
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out var key, out var sdk, out detail));
        Assert.Equal($"the SDK library it was built with ({library}) has changed or is gone", detail);
        Assert.Equal((tables.Key, stamp), (key, sdk));

        // The smallest change of time a file system keeps is enough.
        File.SetLastWriteTimeUtc(library, time.AddTicks(OperatingSystem.IsWindows() ? 1 : 10));
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));

        // The file as it was: current again.
        File.SetLastWriteTimeUtc(library, time);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));

        // Another length at the same time.
        File.AppendAllText(library, "!");
        File.SetLastWriteTimeUtc(library, time);
        Assert.False(stamp.StillCurrent());
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));

        // Gone, and a directory in its place.
        File.Delete(library);
        Assert.False(stamp.StillCurrent());
        Assert.Equal(TableFileStatus.Stale, Read(path, out _));
        Directory.CreateDirectory(library);
        Assert.Equal(TableFileStatus.Stale, TrueHdrTableFile.ReadHeader(path, out _, out _, out _));

        // Staleness is found before the data is read: the wrong key of a stale table is still the wrong key.
        Assert.Equal(TableFileStatus.WrongKey, TrueHdrTableFile.Verify(path, OtherKey, out _));
        DeleteWithDirectory(path);
    }

    [Fact]
    public void A_stamp_is_of_the_file_as_it_is_now_and_there_is_none_for_no_file()
    {
        var library = tables.NewLibrary("stamp");
        var stamp = TableSdkStamp.Of(library, "1.3.0");
        Assert.NotNull(stamp);
        Assert.Equal(library, stamp.Value.LibraryPath);
        Assert.Equal("not really a library".Length, stamp.Value.LibraryLength);
        Assert.Equal(new DateTimeOffset(2026, 8, 22, 9, 23, 0, TimeSpan.Zero).ToUnixTimeSeconds() * 1_000_000_000, stamp.Value.LibraryModifiedUnixNs);
        Assert.Equal("1.3.0", stamp.Value.Version);
        Assert.True(stamp.Value.StillCurrent());

        // The version is for people: it takes no part in whether the file is the same file.
        Assert.True((stamp.Value with { Version = "9" }).StillCurrent());
        Assert.False((stamp.Value with { LibraryLength = 1 }).StillCurrent());
        Assert.False((stamp.Value with { LibraryModifiedUnixNs = 1 }).StillCurrent());

        Assert.Null(TableSdkStamp.Of(Path.Combine(tables.Directory, "no-such.so"), "1.3.0"));
        Assert.Null(TableSdkStamp.Of(tables.Directory, "1.3.0"));
        Assert.Null(TableSdkStamp.Of("", "1.3.0"));
        Assert.Null(TableSdkStamp.Of("bad\0name", "1.3.0"));
        Assert.False(default(TableSdkStamp).StillCurrent());

        // A relative path is stamped as the absolute one it is now: a game's working directory is not this one.
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, library);
        Assert.Equal(library, TableSdkStamp.Of(relative, "")!.Value.LibraryPath);
    }

    /// <summary>An SDK installed as links to versioned files: the stamp is of the file that would be loaded.</summary>
    [Fact]
    public void A_stamp_follows_a_symbolic_link_to_the_library()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symbolic links need a privilege on Windows");
        var library = tables.NewLibrary("real");
        var link = library + ".link";
        File.CreateSymbolicLink(link, library);
        var stamp = TableSdkStamp.Of(link, "1.3.0")!.Value;
        Assert.Equal(link, stamp.LibraryPath);
        Assert.Equal("not really a library".Length, stamp.LibraryLength);
        Assert.Equal(TableSdkStamp.Of(library, "1.3.0")!.Value.LibraryModifiedUnixNs, stamp.LibraryModifiedUnixNs);
        Assert.True(stamp.StillCurrent());

        File.AppendAllText(library, "more");
        Assert.False(stamp.StillCurrent());
        File.Delete(library);
        Assert.False(stamp.StillCurrent());
        Assert.Null(TableSdkStamp.Of(link, "1.3.0"));
    }

    /// <summary>
    /// The layer reads a table while a builder may be writing it. Whatever moment it looks, there is no file, or the
    /// whole table that was there, or the whole new one.
    /// </summary>
    [Fact]
    public void A_reader_sees_no_table_or_a_whole_one_while_tables_are_written()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a file that is open cannot be replaced on Windows, and the layer is not used there");
        var directory = tables.NewDirectory();
        var path = Path.Combine(directory, tables.Key.FileName);
        var first = tables.Stamp with { Version = "first" };
        var second = tables.Stamp with { Version = "second" };
        var statuses = new List<(TableFileStatus Status, string? Detail, string Version)>();
        var leftovers = 0;
        using var done = new ManualResetEventSlim();

        var reader = new Thread(() =>
        {
            while (!done.IsSet)
            {
                var header = TrueHdrTableFile.ReadHeader(path, out _, out var sdk, out var detail);
                statuses.Add((header, detail, sdk.Version ?? ""));
                statuses.Add((Read(path, out detail), detail, ""));

                // Nothing but the table is ever at the table's name; what is being written has another.
                leftovers += File.Exists(path) && new FileInfo(path).Length != FileBytes ? 1 : 0;
            }
        });
        reader.Start();
        try
        {
            Thread.Sleep(20);
            for (var i = 0; i < 6; i++)
            {
                TrueHdrTableFile.Write(path, tables.Key, i % 2 == 0 ? first : second, tables.Table);
            }
        }
        finally
        {
            done.Set();
            reader.Join();
        }

        Assert.Equal(0, leftovers);
        Assert.All(statuses, s => Assert.True(s.Status is TableFileStatus.Missing or TableFileStatus.Ok, $"{s.Status}: {s.Detail}"));
        Assert.Contains(statuses, s => s.Status == TableFileStatus.Missing);
        Assert.Contains(statuses, s => s.Status == TableFileStatus.Ok);

        // Once there, always there; and each one seen is one of the two that were written.
        var firstOk = statuses.FindIndex(s => s.Status == TableFileStatus.Ok);
        Assert.All(statuses.Skip(firstOk), s => Assert.Equal(TableFileStatus.Ok, s.Status));
        Assert.All(statuses.Where(s => s.Status == TableFileStatus.Ok && s.Version.Length > 0), s => Assert.Contains(s.Version, new[] { "first", "second" }));

        // The last one written is the one that stays, and nothing else is left in the directory.
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(path, out _, out var last, out _));
        Assert.Equal("second", last.Version);
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));
        Assert.Equal(TableFileStatus.Ok, Read(path, out _));
        Assert.True(tables.BufferHoldsTheTable());
    }

    [Fact]
    public void Writing_creates_the_directory_and_replaces_what_was_at_the_name()
    {
        var directory = Path.Combine(tables.NewDirectory(), "not", "there", "yet");
        var path = Path.Combine(directory, tables.Key.FileName);
        TrueHdrTableFile.Write(path, tables.Key, tables.Stamp, tables.Table);
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, tables.Key, out _));

        // Over a table for other values, and over something that is no table.
        TrueHdrTableFile.Write(path, OtherKey, tables.Stamp, tables.Table);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, OtherKey, out _));
        File.WriteAllText(path, "rubbish");
        TrueHdrTableFile.Write(path, tables.Key, tables.Stamp, tables.Table);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(path, tables.Key, out _));
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));

        // A relative path is the working directory's, as for any file.
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(directory, "relative.tbl"));
        TrueHdrTableFile.Write(relative, tables.Key, tables.Stamp, tables.Table);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(Path.Combine(directory, "relative.tbl"), out _, out _, out _));
        Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void A_write_that_fails_throws_leaves_nothing_behind_and_keeps_what_was_there()
    {
        var directory = tables.NewDirectory();

        // A directory, with something in it, where the table should go: the rename fails after the whole file was written.
        var blocked = Path.Combine(directory, "blocked.tbl");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "in-the-way"), "");
        var thrown = Record.Exception(() => TrueHdrTableFile.Write(blocked, tables.Key, tables.Stamp, tables.Table));
        Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString());
        Assert.Equal([blocked], Directory.GetFileSystemEntries(directory));
        Assert.True(File.Exists(Path.Combine(blocked, "in-the-way")));

        // A file where the directory should be.
        var file = Path.Combine(directory, "a-file");
        File.WriteAllText(file, "x");
        thrown = Record.Exception(() => TrueHdrTableFile.Write(Path.Combine(file, "under.tbl"), tables.Key, tables.Stamp, tables.Table));
        Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString());
        Assert.Equal("x", File.ReadAllText(file));

        // Mistakes of the caller's are refused before anything is made.
        var path = Path.Combine(directory, "never.tbl");
        Assert.Throws<ArgumentException>(() => TrueHdrTableFile.Write(path, tables.Key, tables.Stamp, tables.Table.AsSpan(1)));
        Assert.Throws<ArgumentException>(() => TrueHdrTableFile.Write(path, tables.Key, tables.Stamp, []));
        Assert.Throws<ArgumentException>(() => TrueHdrTableFile.Write(path, tables.Key, tables.Stamp with { LibraryPath = new string('p', 4017) }, tables.Table));
        Assert.Throws<ArgumentException>(() => TrueHdrTableFile.Read(tables.Good, tables.Key, new byte[100], out _));
        Assert.False(File.Exists(path));
        Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);

        if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
        {
            // A directory that cannot be written to, with a table in it: the table stays as it was.
            var kept = Path.Combine(tables.NewDirectory(), tables.Key.FileName);
            File.Copy(tables.Good, kept);
            File.SetUnixFileMode(Path.GetDirectoryName(kept)!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                thrown = Record.Exception(() => TrueHdrTableFile.Write(kept, OtherKey, tables.Stamp, tables.Table));
                Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString());
                Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(kept, tables.Key, out _));
                Assert.Equal([kept], Directory.GetFileSystemEntries(Path.GetDirectoryName(kept)!));
            }
            finally
            {
                File.SetUnixFileMode(Path.GetDirectoryName(kept)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                DeleteWithDirectory(kept);
            }
        }
    }

    /// <summary>The path and version of the longest stamp the header holds come back as they went in, and so does text that is not ASCII.</summary>
    [Fact]
    public void A_stamp_of_any_text_that_fits_comes_back_as_it_was()
    {
        var header = new byte[TrueHdrTableFile.HeaderBytes];
        foreach (var stamp in new[]
        {
            new TableSdkStamp("/opt/Größe/проба/库/libnvVFXTrueHDR.so", long.MaxValue, long.MinValue, "1.3.0-β"),
            new TableSdkStamp(new string('p', 4000), 1, 2, new string('v', 16)),
            new TableSdkStamp("", 0, 0, ""),
        })
        {
            TrueHdrTableFile.FormatHeader(header, OtherKey, stamp, ulong.MaxValue);
            Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ParseHeader(header, FileBytes, out var key, out var sdk, out var checksum, out _));
            Assert.Equal((OtherKey, stamp, ulong.MaxValue), (key, sdk, checksum));
        }

        // A stamp that was never filled in is written as an empty one, not refused.
        TrueHdrTableFile.FormatHeader(header, OtherKey, default, 0);
        Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ParseHeader(header, FileBytes, out _, out var empty, out _, out _));
        Assert.Equal(new TableSdkStamp("", 0, 0, ""), empty);
    }

    [Fact]
    public void A_failed_build_leaves_one_line_saying_why_until_it_is_cleared()
    {
        var directory = Path.Combine(tables.NewDirectory(), "made", "for", "it");
        var path = Path.Combine(directory, tables.Key.FileName);
        Assert.Null(TrueHdrTableFile.ReadFailure(path));

        TrueHdrTableFile.WriteFailure(path, "the NVIDIA VFX SDK was not found");
        Assert.Equal("the NVIDIA VFX SDK was not found\n", File.ReadAllText(path + ".failed"));
        Assert.Equal("the NVIDIA VFX SDK was not found", TrueHdrTableFile.ReadFailure(path));
        Assert.Equal([path + ".failed"], Directory.GetFileSystemEntries(directory));

        // The latest word replaces the one before; a reason of several lines is one line in the file.
        TrueHdrTableFile.WriteFailure(path, "  CUDA is not usable:\r\n  no device\n");
        Assert.Equal("CUDA is not usable:   no device\n", File.ReadAllText(path + ".failed"));
        Assert.Equal("CUDA is not usable:   no device", TrueHdrTableFile.ReadFailure(path));
        TrueHdrTableFile.WriteFailure(path, "Größe: проба");
        Assert.Equal("Größe: проба", TrueHdrTableFile.ReadFailure(path));
        Assert.Equal([path + ".failed"], Directory.GetFileSystemEntries(directory));

        TrueHdrTableFile.ClearFailure(path);
        Assert.Null(TrueHdrTableFile.ReadFailure(path));
        Assert.Empty(Directory.GetFileSystemEntries(directory));
        TrueHdrTableFile.ClearFailure(path);
        TrueHdrTableFile.ClearFailure(Path.Combine(directory, "no", "such", "directory.tbl"));
    }

    /// <summary>A record is read inside a game: whatever is in the file, one line of bounded length comes back and nothing is thrown.</summary>
    [Fact]
    public void A_failure_record_of_any_content_is_read_as_one_bounded_line()
    {
        var path = Path.Combine(tables.NewDirectory(), tables.Key.FileName);
        File.WriteAllText(path + ".failed", "first line\nsecond line\n");
        Assert.Equal("first line", TrueHdrTableFile.ReadFailure(path));

        foreach (var nothing in new[] { "", "\n", "   \r\n" })
        {
            File.WriteAllText(path + ".failed", nothing);
            Assert.Equal("the build failed and left no reason", TrueHdrTableFile.ReadFailure(path));
        }

        File.WriteAllText(path + ".failed", new string('x', 100_000));
        Assert.Equal(new string('x', 1000), TrueHdrTableFile.ReadFailure(path));
        TrueHdrTableFile.WriteFailure(path, new string('y', 5000) + "\nmore");
        Assert.Equal(new string('y', 1000), TrueHdrTableFile.ReadFailure(path));
        TrueHdrTableFile.WriteFailure(path, "");
        Assert.Equal("the build failed and left no reason", TrueHdrTableFile.ReadFailure(path));

        File.WriteAllBytes(path + ".failed", [0xFF, 0xFE, 0x00, 0x80, (byte)'a']);
        Assert.NotNull(TrueHdrTableFile.ReadFailure(path));

        // A directory where the record would be: nothing to read, and nothing thrown.
        File.Delete(path + ".failed");
        Directory.CreateDirectory(path + ".failed");
        Assert.Null(TrueHdrTableFile.ReadFailure(path));
    }

    /// <summary>The builder records a failure on its way out: a record that cannot be written must not become a second failure.</summary>
    [Fact]
    public void A_failure_that_cannot_be_recorded_is_given_up_on_quietly()
    {
        var directory = tables.NewDirectory();
        var file = Path.Combine(directory, "a-file");
        File.WriteAllText(file, "x");
        TrueHdrTableFile.WriteFailure(Path.Combine(file, "under.tbl"), "nowhere to say so");
        Assert.Equal("x", File.ReadAllText(file));

        var blocked = Path.Combine(directory, "blocked.tbl");
        Directory.CreateDirectory(blocked + ".failed");
        File.WriteAllText(Path.Combine(blocked + ".failed", "in-the-way"), "");
        TrueHdrTableFile.WriteFailure(blocked, "a directory is in the way");
        Assert.Null(TrueHdrTableFile.ReadFailure(blocked));
        TrueHdrTableFile.ClearFailure(blocked);
        Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
    }

    /// <summary>
    /// What a table costs to check and to read, written to the test's output. The checksum of 64 MiB is held to 30 ms,
    /// where the code is optimised: that is on the path of a game starting up. On a build service's shared machine
    /// (the <c>CI</c> variable) the same checksum has taken 34 ms with nothing changed, so there it is held to four
    /// times that, which a checksum done a byte at a time still fails by a wide margin.
    /// </summary>
    [Fact]
    public void Checking_and_reading_a_whole_table_is_quick()
    {
        var data = MemoryMarshal.AsBytes(tables.Table.AsSpan());
        static double Best(int runs, Action action)
        {
            var best = double.MaxValue;
            for (var i = 0; i < runs; i++)
            {
                var started = Stopwatch.GetTimestamp();
                action();
                best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            return best;
        }

        var expected = TableChecksum.Of(MemoryMarshal.AsBytes(tables.Table.AsSpan()));
        var checksum = Best(7, () => Assert.Equal(expected, TableChecksum.Of(MemoryMarshal.AsBytes(tables.Table.AsSpan()))));
        var read = Best(5, () => Assert.Equal(TableFileStatus.Ok, Read(tables.Good, out _)));
        var verify = Best(5, () => Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.Verify(tables.Good, tables.Key, out _)));
        var header = Best(5, () => Assert.Equal(TableFileStatus.Ok, TrueHdrTableFile.ReadHeader(tables.Good, out _, out _, out _)));
        var path = Path.Combine(tables.NewDirectory(), tables.Key.FileName);
        var write = Best(3, () => TrueHdrTableFile.Write(path, tables.Key, tables.Stamp, tables.Table));
        DeleteWithDirectory(path);

        var optimised = !(typeof(TrueHdrTableFile).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled ?? false);
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"64 MiB table, best of several ({(optimised ? "optimised" : "not optimised")} build): checksum {checksum:F1} ms ({data.Length / 1e9 / (checksum / 1e3):F1} GB/s), Read {read:F1} ms, Verify {verify:F1} ms, ReadHeader {header:F3} ms, Write {write:F1} ms"));
        if (optimised)
        {
            var limit = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) ? 30 : 120;
            Assert.True(checksum < limit, FormattableString.Invariant($"the checksum of 64 MiB took {checksum:F1} ms, and {limit} ms is the most it may"));
        }
    }
}
