using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Core.Tests.TrueHdr;

/// <summary>
/// The cache's housekeeping, on small files with tables' names: trimming goes by name and time and never opens a
/// file.
/// </summary>
public class TrueHdrTableCacheTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private static string NewDirectory()
    {
        var directory = Path.Combine(IsolatedSettings.Directory, "table-cache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>A file last written <paramref name="minutesAgo"/> minutes ago.</summary>
    private static string Make(string directory, string name, double minutesAgo)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, name);
        File.SetLastWriteTimeUtc(path, Now.AddMinutes(-minutesAgo));
        return path;
    }

    private static string Table(int peak) => new TrueHdrTableKey(peak, 50, 0, 0).FileName;

    private static string[] Names(string directory) => [.. Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    [Fact]
    public void A_table_is_kept_under_tables_in_the_cache_directory_by_its_keys_name()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // "/home/u" is not a fully qualified path there
        }

        var paths = SettingsPaths.From(name => name == "HOME" ? "/home/u" : null, windows: false);
        Assert.Equal("/home/u/.cache/nv-hdr-vk/tables", TrueHdrTableCache.DirectoryFor(paths));
        Assert.Equal("/home/u/.cache/nv-hdr-vk/tables/truehdr-p1000-m50-c100-s100.tbl", TrueHdrTableCache.PathFor(paths, TrueHdrTableKey.Of(HdrSettings.Default)));
        Assert.Equal("/home/u/.cache/nv-hdr-vk/tables/truehdr-p650-m30-c140-s160.tbl", TrueHdrTableCache.PathFor(paths, new TrueHdrTableKey(650, 30, 40, 60)));

        var xdg = SettingsPaths.From(name => name == "XDG_CACHE_HOME" ? "/c" : null, windows: false);
        Assert.Equal("/c/nv-hdr-vk/tables/truehdr-p1000-m50-c100-s100.tbl", TrueHdrTableCache.PathFor(xdg, TrueHdrTableKey.Of(HdrSettings.Default)));
    }

    [Fact]
    public void Without_a_cache_directory_there_is_no_path()
    {
        var nowhere = SettingsPaths.From(_ => null, windows: false);
        Assert.Null(TrueHdrTableCache.DirectoryFor(nowhere));
        Assert.Null(TrueHdrTableCache.PathFor(nowhere, TrueHdrTableKey.Of(HdrSettings.Default)));
        Assert.Equal(8, TrueHdrTableCache.MaxTables);
    }

    [Fact]
    public void Trimming_keeps_the_newest_tables_and_deletes_the_rest_with_their_failure_records()
    {
        var directory = NewDirectory();
        for (var i = 0; i < 6; i++)
        {
            Make(directory, Table(400 + i), minutesAgo: 60 - i); // 405 is the newest
        }

        Make(directory, Table(400) + ".failed", minutesAgo: 1);
        Make(directory, Table(405) + ".failed", minutesAgo: 1);
        Make(directory, "notes.txt", minutesAgo: 600);

        Assert.Equal(4, TrueHdrTableCache.Trim(directory, keep: 2, except: null));
        Assert.Equal([.. new[] { "notes.txt", Table(404), Table(405), Table(405) + ".failed" }.Order(StringComparer.Ordinal)], Names(directory));

        // Nothing more to do the second time, and nothing at all when there is room.
        Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: 2, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: TrueHdrTableCache.MaxTables, except: null));
        Assert.Equal(4, Names(directory).Length);

        Assert.Equal(2, TrueHdrTableCache.Trim(directory, keep: 0, except: null));
        Assert.Equal(["notes.txt"], Names(directory));
    }

    /// <summary>The table just written is never the one that goes, even where the clock says it is the oldest.</summary>
    [Fact]
    public void Trimming_never_deletes_the_table_it_is_told_to_spare()
    {
        var directory = NewDirectory();
        var spared = Make(directory, Table(1000), minutesAgo: 10_000);
        Make(directory, Table(1000) + ".failed", minutesAgo: 10_000);
        Make(directory, Table(1000) + ".lock", minutesAgo: 10_000);
        for (var i = 0; i < 4; i++)
        {
            Make(directory, Table(400 + i), minutesAgo: 10 + i); // 400 is the newest
        }

        Assert.Equal(2, TrueHdrTableCache.Trim(directory, keep: 2, except: spared));
        Assert.Equal([.. new[] { Table(1000), Table(1000) + ".failed", Table(1000) + ".lock", Table(400), Table(401) }.Order(StringComparer.Ordinal)], Names(directory));

        // Spared whichever way its path is written, and when it is among the newest it is one of those kept.
        Assert.Equal(2, TrueHdrTableCache.Trim(directory, keep: 0, except: Path.Combine(directory, ".", "x", "..", Table(1000))));
        File.SetLastWriteTimeUtc(spared, Now);
        Make(directory, Table(500), minutesAgo: 5);
        Make(directory, Table(501), minutesAgo: 6);
        Assert.Equal(1, TrueHdrTableCache.Trim(directory, keep: 2, except: spared));
        Assert.Equal([.. new[] { Table(1000), Table(1000) + ".failed", Table(1000) + ".lock", Table(500) }.Order(StringComparer.Ordinal)], Names(directory));

        // A table that is not there yet is spared too: what belongs to it stays.
        Make(directory, Table(700) + ".lock", minutesAgo: 30);
        Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: 2, except: Path.Combine(directory, Table(700))));
        Assert.Contains(Table(700) + ".lock", Names(directory));
    }

    /// <summary>A writer that was killed leaves its temporary file; one still writing is not older than ten minutes.</summary>
    [Fact]
    public void Trimming_clears_away_what_has_been_left_over_for_ten_minutes_and_nothing_newer()
    {
        var directory = NewDirectory();
        Make(directory, Table(1000), minutesAgo: 1);
        Make(directory, Table(1000) + ".lock", minutesAgo: 600);
        Make(directory, Table(1000) + ".1234-1.tmp", minutesAgo: 11);
        Make(directory, Table(1000) + ".1234-2.tmp", minutesAgo: 9);
        Make(directory, Table(1000) + ".failed.1234-3.tmp", minutesAgo: 11);

        // Records and locks of tables that are not there: a build that failed and was never tried again.
        Make(directory, Table(600) + ".failed", minutesAgo: 11);
        Make(directory, Table(600) + ".lock", minutesAgo: 11);
        Make(directory, Table(601) + ".failed", minutesAgo: 9);
        Make(directory, Table(601) + ".lock", minutesAgo: 9);

        // Not the cache's: left alone however old.
        Make(directory, "readme.txt", minutesAgo: 6000);
        Make(directory, "other.lock", minutesAgo: 6000);
        Make(directory, "other.failed", minutesAgo: 6000);
        Directory.CreateDirectory(Path.Combine(directory, "sub.tbl"));

        Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: 8, except: null));
        Assert.Equal(
            [.. new[]
            {
                Table(1000), Table(1000) + ".lock", Table(1000) + ".1234-2.tmp", Table(601) + ".failed", Table(601) + ".lock",
                "readme.txt", "other.lock", "other.failed",
            }.Order(StringComparer.Ordinal)],
            Names(directory));
        Assert.True(Directory.Exists(Path.Combine(directory, "sub.tbl")));
    }

    [Fact]
    public void Trimming_tables_of_one_time_keeps_the_same_ones_every_time()
    {
        var directory = NewDirectory();
        foreach (var peak in new[] { 900, 500, 700, 600, 800 })
        {
            Make(directory, Table(peak), minutesAgo: 30);
        }

        Assert.Equal(3, TrueHdrTableCache.Trim(directory, keep: 2, except: null));
        Assert.Equal([Table(500), Table(600)], Names(directory));
    }

    [Fact]
    public void Trimming_what_is_not_there_or_cannot_be_trimmed_does_nothing_and_throws_nothing()
    {
        var directory = NewDirectory();
        Assert.Equal(0, TrueHdrTableCache.Trim(Path.Combine(directory, "no-such-directory"), keep: 0, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: 0, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim(Make(directory, "a-file", minutesAgo: 0), keep: 0, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim("", keep: 0, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim("bad\0name", keep: 0, except: null));
        Assert.Equal(0, TrueHdrTableCache.Trim(null!, keep: 0, except: null));

        // A number that makes no sense keeps nothing but the one spared.
        var spared = Make(directory, Table(1000), minutesAgo: 1);
        Make(directory, Table(900), minutesAgo: 2);
        Assert.Equal(1, TrueHdrTableCache.Trim(directory, keep: -3, except: spared));
        Assert.Equal(["a-file", Table(1000)], Names(directory));

        if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
        {
            // A directory nothing can be deleted from: every table counts as still there.
            Make(directory, Table(800), minutesAgo: 3);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Assert.Equal(0, TrueHdrTableCache.Trim(directory, keep: 0, except: null));
            }
            finally
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Assert.Equal(3, Names(directory).Length);
        }
    }
}
