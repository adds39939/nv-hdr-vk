using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;

namespace NvHdrVk.Core.Tests.Threading;

public class SnapshotPublisherTests
{
    private sealed record Box(long A, long B);

    [Fact]
    public void Starts_at_version_one_with_the_initial_value()
    {
        var initial = new Box(1, 1);
        var publisher = new SnapshotPublisher<Box>(initial);
        Assert.Same(initial, publisher.Current.Value);
        Assert.Equal(1, publisher.Current.Version);
        Assert.Same(publisher.Current, publisher.Current);
        Assert.Throws<ArgumentNullException>(() => new SnapshotPublisher<Box>(null!));
    }

    [Fact]
    public void Publishing_replaces_the_value_and_counts()
    {
        var publisher = new SnapshotPublisher<Box>(new Box(0, 0));
        var before = publisher.Current;
        var next = new Box(5, 5);
        var published = publisher.Publish(next);
        Assert.Same(next, published.Value);
        Assert.Equal(2, published.Version);
        Assert.Same(published, publisher.Current);

        // What a reader took earlier is untouched: it finishes its frame with the settings it started with.
        Assert.Equal(new Box(0, 0), before.Value);
        Assert.Equal(1, before.Version);
        Assert.Throws<ArgumentNullException>(() => publisher.Publish(null!));
    }

    [Fact]
    public void Update_derives_from_the_current_value_and_skips_no_change()
    {
        var publisher = new SnapshotPublisher<Box>(new Box(1, 10));
        var updated = publisher.Update(static (box, add) => box with { A = box.A + add }, 4L);
        Assert.Equal(new Box(5, 10), updated.Value);
        Assert.Equal(2, updated.Version);

        var same = publisher.Update(static (box, _) => box, 0);
        Assert.Same(updated, same);
        Assert.Equal(2, publisher.Current.Version);
    }

    [Fact]
    public void Carries_resolved_settings()
    {
        var publisher = new SnapshotPublisher<ResolvedSettings>(ResolvedSettings.Default);
        publisher.Update(static (settings, peak) => settings.WithHdr(settings.Hdr with { PeakNits = peak }), 800);
        Assert.Equal(800, publisher.Current.Value.Hdr.PeakNits);
        Assert.Equal(ResolvedSettings.Default.MenuKey, publisher.Current.Value.MenuKey);
    }

    /// <summary>
    /// Writers on several threads each add to their own half of the value; a reader spins on Current throughout. No
    /// update may be lost (compare-and-swap, not last-writer-wins), versions seen by the reader never go backwards, and
    /// every snapshot it sees is internally consistent with its version.
    /// </summary>
    [Fact]
    public void Concurrent_updates_all_take_effect_and_readers_see_only_whole_snapshots()
    {
        const int Writers = 4;
        const int PerWriter = 20_000;
        var publisher = new SnapshotPublisher<Box>(new Box(0, 0));
        var stop = 0;
        string? readerFailure = null;
        long reads = 0;

        var reader = new Thread(() =>
        {
            long lastVersion = 0;
            while (Volatile.Read(ref stop) == 0)
            {
                var snapshot = publisher.Current;
                if (snapshot.Version < lastVersion)
                {
                    readerFailure = $"version went back from {lastVersion} to {snapshot.Version}";
                    return;
                }

                // Each update adds exactly 1 to A or to B, so a whole snapshot has A + B = Version - 1.
                if (snapshot.Value.A + snapshot.Value.B != snapshot.Version - 1)
                {
                    readerFailure = $"torn snapshot: {snapshot.Value} at version {snapshot.Version}";
                    return;
                }

                lastVersion = snapshot.Version;
                Volatile.Write(ref reads, reads + 1);
            }
        });

        var writers = Enumerable.Range(0, Writers).Select(w => new Thread(() =>
        {
            for (var i = 0; i < PerWriter; i++)
            {
                publisher.Update(static (box, first) => first ? box with { A = box.A + 1 } : box with { B = box.B + 1 }, w % 2 == 0);
            }
        })).ToArray();

        // The writers start once the reader is reading, so "the reader saw snapshots" does not depend on scheduling.
        reader.Start();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref reads) > 0 || !reader.IsAlive, TimeSpan.FromSeconds(60)), "the reader did not start");
        foreach (var writer in writers)
        {
            writer.Start();
        }

        foreach (var writer in writers)
        {
            Assert.True(writer.Join(TimeSpan.FromSeconds(60)), "a writer did not finish");
        }

        Volatile.Write(ref stop, 1);
        Assert.True(reader.Join(TimeSpan.FromSeconds(60)), "the reader did not stop");

        Assert.Null(readerFailure);
        var final = publisher.Current;
        Assert.Equal(Writers / 2 * PerWriter, final.Value.A);
        Assert.Equal(Writers / 2 * PerWriter, final.Value.B);
        Assert.Equal(1 + (Writers * PerWriter), final.Version);
        Assert.True(reads > 0);
    }
}
