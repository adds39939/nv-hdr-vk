using NvHdrVk.Core.Collections;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Statistics;
using NvHdrVk.Core.Telemetry;
using NvHdrVk.Core.Threading;
using NvHdrVk.Core.Time;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Tests;

/// <summary>
/// Allocation measurements run on their own, after every parallel test: nothing else in the process allocates (and
/// so triggers collections) while they read the thread's allocation counter. Together with non-concurrent GC in the
/// test project (see <see cref="GcConfigurationTests"/>) this keeps <see cref="GC.GetAllocatedBytesForCurrentThread"/>
/// exact, so the hot-path tests can demand exactly zero bytes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationMeasurementDefinition
{
    public const string Name = "Allocation measurement (serial)";
}

/// <summary>
/// Hot-path rule: anything the layer will run per frame allocates nothing. Each test warms the path up first (JIT,
/// static initialisation), then measures this thread's allocated bytes over several windows.
/// </summary>
[Collection(AllocationMeasurementDefinition.Name)]
public class AllocationTests
{
    private const int Windows = 3;
    private const int Frames = 10_000;

    private static long _sink;

    /// <summary>
    /// Bytes this thread allocates over <see cref="Windows"/> calls of <paramref name="window"/> after a warm-up call:
    /// the total, so an allocation in any one window counts.
    /// </summary>
    private static long Measure(Action window)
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

    /// <summary>The measurement itself must be able to see an allocation, or every zero below means nothing.</summary>
    [Fact]
    public void The_measurement_sees_an_allocation()
    {
        Assert.True(Measure(static () => GC.KeepAlive(new byte[64])) >= 3 * 64);
        Assert.Equal(0, Measure(static () => _sink++));
    }

    [Fact]
    public void Reading_the_published_settings_allocates_nothing()
    {
        var publisher = new SnapshotPublisher<ResolvedSettings>(ResolvedSettings.Default);
        Assert.Equal(0, Measure(() =>
        {
            for (var i = 0; i < Frames; i++)
            {
                var snapshot = publisher.Current;
                var hdr = snapshot.Value.Hdr;
                _sink += snapshot.Version + hdr.PeakNits + (hdr.IsValid ? 1 : 0) + (hdr.Enabled ? 1 : 0);
            }
        }));
    }

    [Fact]
    public void Clamping_and_laying_settings_over_each_other_allocates_nothing()
    {
        var overrides = new HdrOverrides { PeakNits = 800, Contrast = 20 };
        Assert.Equal(0, Measure(() =>
        {
            for (var i = 0; i < Frames; i++)
            {
                var settings = overrides.ApplyTo(HdrSettings.Default) with { Saturation = i % 400 };
                var clamped = settings.Clamped(null);
                var p = ShaderTransferParameters.From(clamped);
                _sink += clamped.Saturation + (long)p.PaperWhiteNits + Hdr10Metadata.ForPeak(clamped.PeakNits).MaxLuminanceNits.GetHashCode();
            }
        }));
    }

    [Fact]
    public void Colour_maths_allocates_nothing()
    {
        var p = ShaderTransferParameters.From(HdrSettings.Default);
        Assert.Equal(0, Measure(() =>
        {
            for (var i = 0; i < Frames; i++)
            {
                var packed = ShaderReference.ConvertPixel((byte)i, (byte)(i >> 3), (byte)(i >> 5), p);
                Rgb10A2.Unpack(packed, out var r, out _, out _, out _);
                _sink += r + (long)TransferFunctions.PqDecode(Rgb10A2.Dequantize(r));
            }
        }));
    }

    [Fact]
    public void Logging_allocates_nothing()
    {
        var log = new LogBuffer(capacity: 64, minimumLevel: LogLevel.Info);
        var name = "DP-3";
        using var stream = new MemoryStream(new byte[64 * 1024]);
        Assert.Equal(0, Measure(() =>
        {
            for (var i = 0; i < Frames; i++)
            {
                log.Write(LogLevel.Info, $"frame {i} on {name}: {i * 0.001:0.000} ms, {(long)i << 20} B, ready {i % 2 == 0}, {"u8"u8}");
                log.Write(LogLevel.Debug, $"not kept {i}");
                log.Write(LogLevel.Warning, "fixed text"u8);
                if (i % 16 == 15)
                {
                    // Draining is off the hot path, but it must not allocate either: it will run on a timer in the layer.
                    stream.Position = 0;
                    _sink += log.DrainTo(stream);
                }
                else if (i % 16 == 7)
                {
                    while (log.TryRead(out var entry))
                    {
                        _sink += entry.Length;
                    }
                }
            }
        }));
        Assert.Equal(0, log.Dropped);
    }

    [Fact]
    public void Telemetry_allocates_nothing()
    {
        var ring = new TelemetryRing(64);
        using var stream = new MemoryStream(new byte[1024 * 1024]);
        using var writer = new TelemetryCsvWriter(stream, leaveOpen: true, bufferSize: 4096);
        Assert.Equal(0, Measure(() =>
        {
            stream.Position = 0;
            for (var i = 0; i < Frames; i++)
            {
                ring.Write(new FrameRecord
                {
                    Frame = i,
                    PresentNs = MonotonicClock.NowNs,
                    LayerCpuNs = 40_000 + i,
                    ConvertGpuNs = 570_000,
                    TrueHdr = i % 3 == 0,
                    Width = 3840,
                    Height = 2160,
                    Events = (FrameEvents)(i % 8),
                });
                if (i % 32 == 31)
                {
                    _sink += ring.DrainTo(writer);
                }
            }

            writer.Flush();
        }));
        Assert.Equal(0, ring.Dropped);

        // Everything written was drained except the tail after the last multiple of 32, which is still queued.
        Assert.Equal(((Windows + 1) * Frames) - ring.Count, writer.RecordsWritten);
        Assert.Equal(Frames % 32, ring.Count);
    }

    [Fact]
    public void Rolling_statistics_and_the_ring_allocate_nothing()
    {
        var percentile = new RollingPercentile(240);
        var ring = new SpscRing<long>(256);
        Assert.Equal(0, Measure(() =>
        {
            for (var i = 0; i < Frames; i++)
            {
                percentile.Add((i * 7919L) % 1000);
                ring.TryEnqueue(i);
                if (ring.TryDequeue(out var value))
                {
                    _sink += value;
                }

                _sink += percentile.Percentile(0.99) + percentile.Max + (long)percentile.Mean;
            }
        }));
    }
}
