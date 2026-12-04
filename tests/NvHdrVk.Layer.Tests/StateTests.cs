namespace NvHdrVk.Layer.Tests;

public class HandleTableTests
{
    [Fact]
    public void Entries_are_found_by_key_until_removed()
    {
        var table = new HandleTable<string>();
        Assert.Null(table.Find(1));
        Assert.Null(table.Only());
        Assert.Equal(0, table.Count);

        Assert.Null(table.Add(1, "one"));
        Assert.Equal("one", table.Find(1));
        Assert.Equal("one", table.Only());
        Assert.Null(table.Add(2, "two"));
        Assert.Null(table.Add(3, "three"));
        Assert.Equal(3, table.Count);
        Assert.Null(table.Only()); // more than one: no guessing
        Assert.Equal("two", table.Find(2));
        Assert.Null(table.Find(4));
        Assert.Null(table.Find(0));

        Assert.Equal("two", table.Remove(2));
        Assert.Null(table.Remove(2));
        Assert.Null(table.Find(2));
        Assert.Equal("one", table.Find(1));
        Assert.Equal("three", table.Find(3));
        Assert.Equal("one", table.Remove(1));
        Assert.Equal("three", table.Only());
        Assert.Equal("three", table.Remove(3));
        Assert.Equal(0, table.Count);
    }

    /// <summary>The loader reuses a key once its device has gone: the new entry takes the old one's place.</summary>
    [Fact]
    public void A_key_added_twice_keeps_the_newer_entry_and_returns_the_older()
    {
        var table = new HandleTable<string>();
        table.Add(1, "old");
        table.Add(2, "other");
        Assert.Equal("old", table.Add(1, "new"));
        Assert.Equal(2, table.Count);
        Assert.Equal("new", table.Find(1));
        Assert.Equal("other", table.Find(2));
    }

    [Fact]
    public void Readers_never_see_a_half_changed_table()
    {
        var table = new HandleTable<object>();
        var constant = new object();
        table.Add(1000, constant);
        var stop = false;
        var lost = 0;
        long looked = 0;

        // Threads of their own, and every reader looking before the first writer starts: on a machine with few
        // processors a pool would run the writers to their end before the last reader had begun.
        using var started = new CountdownEvent(4);
        var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            started.Signal();
            long found = 0;
            do
            {
                // The entry that is never removed must be there on every look, whatever the writers are doing.
                if (!ReferenceEquals(table.Find(1000), constant))
                {
                    Interlocked.Increment(ref lost);
                }

                found++;
            }
            while (!Volatile.Read(ref stop));
            Interlocked.Add(ref looked, found);
        })).ToArray();
        foreach (var reader in readers)
        {
            reader.Start();
        }

        Assert.True(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var writers = Enumerable.Range(0, 4).Select(w => new Thread(() =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                nint key = (w * 100) + (i % 50) + 1;
                table.Add(key, new object());
                table.Remove(key);
            }
        })).ToArray();
        foreach (var writer in writers)
        {
            writer.Start();
        }

        foreach (var writer in writers)
        {
            writer.Join();
        }

        Volatile.Write(ref stop, true);
        foreach (var reader in readers)
        {
            reader.Join();
        }

        Assert.Equal(0, lost);
        Assert.True(Interlocked.Read(ref looked) >= 4);
        Assert.Equal(1, table.Count);
    }

    [Fact]
    public void Finding_allocates_nothing()
    {
        var table = new HandleTable<string>();
        table.Add(7, "seven");
        table.Add(8, "eight");
        _ = table.Find(8);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            _ = table.Find(8);
            _ = table.Find(9);
            _ = table.Only();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}

public class PresentStatsTests
{
    [Fact]
    public void The_first_presents_are_counted_but_not_measured()
    {
        var stats = new PresentStats();
        for (var i = 1; i <= PresentStats.WarmUpPresents; i++)
        {
            Assert.Equal(i, stats.Record(overheadNs: 1_000_000, allocatedBytes: 100));
        }

        Assert.Equal(PresentStats.WarmUpPresents, stats.Presents);
        Assert.Equal(0, stats.Measured);
        Assert.Equal(0, stats.AllocatedBytes);
        Assert.Equal(PresentStats.WarmUpPresents * 100, stats.WarmUpAllocatedBytes);
        Assert.Equal(0, stats.MaxNs);
        Assert.Equal(0, stats.MeanNs);
        Assert.Equal(0, stats.PercentileNs(0.99));

        stats.Record(200, 24);
        Assert.Equal(1, stats.Measured);
        Assert.Equal(24, stats.AllocatedBytes);
        Assert.Equal(200, stats.MaxNs);
        Assert.Equal(200, stats.MeanNs);
    }

    [Fact]
    public void Percentiles_are_the_upper_edge_of_the_bucket_the_present_fell_in()
    {
        var stats = Warm();
        for (var i = 0; i < 99; i++)
        {
            stats.Record(60, 0); // bucket 50 to 74
        }

        stats.Record(1_000, 0);
        Assert.Equal(100, stats.Measured);
        Assert.Equal(75, stats.PercentileNs(0.5));
        Assert.Equal(75, stats.PercentileNs(0.99));

        // Never more than the largest value seen, which is known exactly: the edge of its bucket would be 1,025.
        Assert.Equal(1_000, stats.PercentileNs(1.0));
        Assert.Equal(1_000, stats.MaxNs);
        Assert.Equal(((99 * 60) + 1_000) / 100, stats.MeanNs);
    }

    [Fact]
    public void A_present_slower_than_the_histogram_reaches_is_reported_by_the_maximum()
    {
        var stats = Warm();
        stats.Record(10, 0);
        stats.Record(3_000_000, 0);
        stats.Record(-5, 0); // a clock that stepped back is counted as nothing, not as an index below zero
        Assert.Equal(3_000_000, stats.MaxNs);
        Assert.Equal(3_000_000, stats.PercentileNs(1.0));
        Assert.Equal(25, stats.PercentileNs(0.5));
        Assert.Equal(PresentStats.BucketNs * (PresentStats.Buckets - 1), 50_000);
    }

    [Fact]
    public void Recording_allocates_nothing()
    {
        var stats = Warm();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            stats.Record(i, 0);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(10_000, stats.Measured);
    }

    [Fact]
    public async Task Presents_from_several_threads_are_all_counted()
    {
        var stats = Warm();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 50_000; i++)
            {
                stats.Record(100, 1);
            }
        })));
        Assert.Equal(200_000, stats.Measured);
        Assert.Equal(200_000, stats.AllocatedBytes);
        Assert.Equal(100, stats.PercentileNs(1.0));
    }

    private static PresentStats Warm()
    {
        var stats = new PresentStats();
        for (var i = 0; i < PresentStats.WarmUpPresents; i++)
        {
            stats.Record(0, 0);
        }

        return stats;
    }
}
