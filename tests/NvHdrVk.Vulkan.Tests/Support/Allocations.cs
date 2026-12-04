namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>
/// Counting what a thread allocates, for the hot-path rule (calls made for every frame allocate nothing). With
/// non-concurrent GC in this test project (see <c>GcConfigurationTests</c>) and the measuring tests in serial
/// collections, <see cref="GC.GetAllocatedBytesForCurrentThread"/> is exact.
/// </summary>
internal static class Allocations
{
    public const int Windows = 3;

    /// <summary>
    /// Bytes this thread allocates over <see cref="Windows"/> calls of <paramref name="window"/> after a warm-up call:
    /// the total, so an allocation in any one window counts.
    /// </summary>
    public static long Measure(Action window)
    {
        window();
        long total = 0;
        for (var k = 0; k < Windows; k++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            window();
            total += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        return total;
    }
}
