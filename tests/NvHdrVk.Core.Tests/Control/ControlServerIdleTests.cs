using System.Diagnostics;
using NvHdrVk.Core.Control;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>
/// What the control channel costs a present when nobody is using it, which is nearly every present there is: no
/// managed memory at all, and a time that is printed. Measured on their own, after the parallel tests (see
/// <see cref="AllocationMeasurementDefinition"/>).
/// </summary>
[Collection(AllocationMeasurementDefinition.Name)]
public class ControlServerIdleTests
{
    private const int Calls = 100_000;
    private const long Millisecond = 1_000_000;

    /// <summary>
    /// The time handed to the server goes round inside four seconds: every call is a millisecond after the one before,
    /// so every call looks at the socket, and no client is ever five seconds silent. (Where it starts again the clock
    /// goes backwards, which the server takes as "look".)
    /// </summary>
    private static long TimeOf(int call) => (call % 4000) * Millisecond;

    private static (long Bytes, double NsPerCall) Measure(ControlServer server, IControlTarget target, Func<int, long> time)
    {
        for (var i = 0; i < 20_000; i++)
        {
            server.Poll(target, time(i));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < Calls; i++)
        {
            server.Poll(target, time(i));
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        return (GC.GetAllocatedBytesForCurrentThread() - before, elapsed.TotalNanoseconds / Calls);
    }

    [Fact]
    public void Poll_with_nothing_arriving_allocates_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is for Linux only");
        var target = new FakeControlTarget();
        using var server = ControlServer.TryStart(ControlServerTests.NewDirectory(), 4242, out var error);
        Assert.Null(error);
        Assert.NotNull(server);

        // Nobody connected: the game is played and nobody is running nvhdr ctl.
        var (bytes, alone) = Measure(server, target, TimeOf);
        Assert.Equal(0, bytes);
        Assert.Equal(0, server.ClientCount);

        // Called again within the millisecond: no look at the socket at all.
        server.Poll(target, 0);
        (bytes, var limited) = Measure(server, target, static _ => 1);
        Assert.Equal(0, bytes);

        // Every place taken by a client that says nothing, and one of them half way through a line.
        var clients = Enumerable.Range(0, ControlServer.MaxClients).Select(_ => new TestClient(server.SocketPath)).ToList();
        try
        {
            clients[0].Send("set hdr.peakNits 80");
            server.Poll(target, 3999 * Millisecond);
            Assert.Equal(ControlServer.MaxClients, server.ClientCount);
            (bytes, var full) = Measure(server, target, TimeOf);
            Assert.Equal(0, bytes);
            Assert.Equal(ControlServer.MaxClients, server.ClientCount);
            Assert.Empty(target.Calls);

            TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
                $"ControlServer.Poll, idle, per call over {Calls:N0} calls: {alone:F0} ns with no client, {full:F0} ns with {ControlServer.MaxClients} silent clients, {limited:F1} ns within a millisecond of the last; 0 bytes allocated"));

            // The server was listening all along: the measurement was of a channel that works.
            clients[0].Send("0\nget hdr.peakNits\n");
            server.Poll(target, TimeOf(Calls));
            Assert.Equal("ok\nok 800\n", clients[0].ReadAvailable());
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    /// <summary>
    /// A change of settings is not free of allocation and need not be (it happens when somebody presses a key or runs
    /// a command, not per frame), but it is small: a new snapshot and what resolving it takes. Printed, and held
    /// under a kilobyte, so that what a hotkey costs a game is known.
    /// </summary>
    [Fact]
    public void A_live_change_allocates_less_than_a_kilobyte()
    {
        const int Changes = 2000;
        var target = new FakeControlTarget();
        var live = target.Live;
        for (var i = 0; i < 200; i++)
        {
            live.Toggle();
            live.Set("hdr.peakNits", "800");
            live.Unset("hdr.peakNits");
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Changes; i++)
        {
            live.Toggle();
        }

        var toggle = (GC.GetAllocatedBytesForCurrentThread() - before) / Changes;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Changes; i++)
        {
            live.Set("hdr.peakNits", i % 2 == 0 ? "800" : "900");
        }

        var set = (GC.GetAllocatedBytesForCurrentThread() - before) / Changes;
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant($"LiveSettings, per change over {Changes:N0} changes: Toggle {toggle} bytes, Set {set} bytes"));
        Assert.InRange(toggle, 1, 1023);
        Assert.InRange(set, 1, 1023);
        Assert.Equal(1 + (3 * 200) + (2 * Changes), target.Publisher.Current.Version); // every one of them was published
    }
}
