using System.Diagnostics;

namespace NvHdrVk.Core.Time;

/// <summary>
/// The one clock domain: nanoseconds on the system's monotonic clock. On Linux <see cref="Stopwatch"/> reads
/// <c>CLOCK_MONOTONIC</c> in nanoseconds, so this is that clock's value unchanged and can be compared with timestamps
/// from Vulkan, CUDA and the kernel.
/// </summary>
public static class MonotonicClock
{
    private const long NanosecondsPerSecond = 1_000_000_000;

    public static long NowNs
    {
        get
        {
            var ticks = Stopwatch.GetTimestamp();
            if (Stopwatch.Frequency == NanosecondsPerSecond)
            {
                return ticks;
            }

            // Windows counts in 100 ns or CPU-dependent units: whole seconds and the remainder separately, so nothing overflows.
            var seconds = Math.DivRem(ticks, Stopwatch.Frequency, out var remainder);
            return (seconds * NanosecondsPerSecond) + (remainder * NanosecondsPerSecond / Stopwatch.Frequency);
        }
    }
}
