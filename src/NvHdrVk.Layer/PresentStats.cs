namespace NvHdrVk.Layer;

/// <summary>
/// What the layer itself costs each present, kept per device: how long the layer's own code ran around the call it
/// passes on, and how much it allocated. Everything is preallocated; recording is a handful of interlocked additions,
/// so presents from two queues at once do not lose counts.
/// </summary>
/// <param name="bucketNs">
/// The histogram's resolution. 25 ns for presents passed on untouched, which take well under a microsecond; coarser
/// for converted presents, whose cost is a queue submission.
/// </param>
internal sealed class PresentStats(int bucketNs = PresentStats.BucketNs)
{
    /// <summary>The first presents are left out of the timing and allocation figures: they run code for the first time.</summary>
    public const int WarmUpPresents = 16;

    /// <summary>The histogram's resolution unless another is asked for.</summary>
    public const int BucketNs = 25;

    /// <summary>Buckets up to 50 µs at the usual resolution; anything slower is counted in the last one.</summary>
    public const int Buckets = 2001;

    private readonly int _bucketNs = bucketNs > 0 ? bucketNs : BucketNs;

    private readonly int[] _histogram = new int[Buckets];
    private long _presents;
    private long _measured;
    private long _totalNs;
    private long _maxNs;
    private long _allocatedBytes;
    private long _warmUpAllocatedBytes;

    public long Presents => Interlocked.Read(ref _presents);

    /// <summary>Presents after the warm-up: what the timing and allocation figures cover.</summary>
    public long Measured => Interlocked.Read(ref _measured);

    public long AllocatedBytes => Interlocked.Read(ref _allocatedBytes);

    public long WarmUpAllocatedBytes => Interlocked.Read(ref _warmUpAllocatedBytes);

    public long MaxNs => Interlocked.Read(ref _maxNs);

    public long MeanNs => Measured == 0 ? 0 : Interlocked.Read(ref _totalNs) / Measured;

    /// <summary>Counts one present. Returns its number, from 1.</summary>
    /// <param name="overheadNs">How long the layer's own code ran.</param>
    /// <param name="allocatedBytes">What it allocated.</param>
    /// <param name="timed">
    /// False for a present whose time is somebody else's figure (one with the menu drawn into it): it is counted,
    /// and what it allocated, but not how long it took.
    /// </param>
    public long Record(long overheadNs, long allocatedBytes, bool timed = true)
    {
        var number = Interlocked.Increment(ref _presents);
        if (number <= WarmUpPresents)
        {
            Interlocked.Add(ref _warmUpAllocatedBytes, allocatedBytes);
            return number;
        }

        if (allocatedBytes != 0)
        {
            Interlocked.Add(ref _allocatedBytes, allocatedBytes);
        }

        if (!timed)
        {
            return number;
        }

        Interlocked.Increment(ref _measured);
        Interlocked.Add(ref _totalNs, overheadNs);

        var bucket = overheadNs <= 0 ? 0 : Math.Min(overheadNs / _bucketNs, Buckets - 1);
        Interlocked.Increment(ref _histogram[bucket]);

        var max = Volatile.Read(ref _maxNs);
        while (overheadNs > max)
        {
            var seen = Interlocked.CompareExchange(ref _maxNs, overheadNs, max);
            if (seen == max)
            {
                break;
            }

            max = seen;
        }

        return number;
    }

    /// <summary>
    /// The overhead that <paramref name="fraction"/> of the measured presents stayed at or under, to the histogram's
    /// resolution (the upper edge of the bucket, or the maximum when that is less). The slowest bucket has no upper
    /// edge: the maximum is returned for it.
    /// </summary>
    public long PercentileNs(double fraction)
    {
        var total = 0L;
        for (var i = 0; i < Buckets; i++)
        {
            total += Volatile.Read(ref _histogram[i]);
        }

        if (total == 0)
        {
            return 0;
        }

        var wanted = Math.Max(1, (long)Math.Ceiling(total * Math.Clamp(fraction, 0, 1)));
        var seen = 0L;
        for (var i = 0; i < Buckets; i++)
        {
            seen += Volatile.Read(ref _histogram[i]);
            if (seen >= wanted)
            {
                // A bucket's upper edge, but never more than the largest value seen, which is known exactly.
                return i == Buckets - 1 ? Math.Max(MaxNs, (long)i * _bucketNs) : Math.Min(MaxNs, (long)(i + 1) * _bucketNs);
            }
        }

        return MaxNs;
    }
}
