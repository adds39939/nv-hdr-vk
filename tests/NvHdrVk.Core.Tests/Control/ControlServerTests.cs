using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using NvHdrVk.Core.Control;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>
/// The control server over a real socket, in a directory of the test's own. The test is the game: it calls
/// <see cref="ControlServer.Poll"/> itself and hands it the time, so nothing here waits for a clock. What a client
/// has sent is in the socket when its send returns, and what the server answers is there when Poll returns.
/// </summary>
public class ControlServerTests
{
    private const long Millisecond = 1_000_000;
    private const long Second = 1_000_000_000;

    private const string LinuxOnly = "the control socket is for Linux only";

    /// <summary>A directory for one test's sockets, which is not there yet. Short: a socket's path may have 107 bytes.</summary>
    internal static string NewDirectory()
    {
        var parent = Path.Combine(IsolatedSettings.Directory, "ctl", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(parent);
        return Path.Combine(parent, "nv-hdr-vk");
    }

    private static ControlServer Start(string? directory = null, int processId = 4242)
    {
        var server = ControlServer.TryStart(directory ?? NewDirectory(), processId, out var error);
        Assert.Null(error);
        return Assert.IsType<ControlServer>(server);
    }

    [Fact]
    public void The_socket_is_named_after_the_process_and_is_its_owners_only()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var directory = NewDirectory();
        Assert.False(Directory.Exists(directory));

        using var server = Start(directory, 31337);
        Assert.True(server.IsOpen);
        Assert.Equal(Path.Combine(directory, "31337.sock"), server.SocketPath);
        Assert.Equal(ControlSockets.PathFor(directory, 31337), server.SocketPath);
        Assert.True(File.Exists(server.SocketPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(server.SocketPath));
        }

        Assert.Equal([(31337, server.SocketPath)], ControlSockets.Find(directory));
        Assert.Equal([server.SocketPath], Directory.GetFileSystemEntries(directory)); // and nothing else is left there
    }

    [Fact]
    public void A_directory_that_is_there_is_used_as_it_is()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var directory = NewDirectory();
        Directory.CreateDirectory(directory);
        using var first = Start(directory, 1);
        using var second = Start(directory, 2);
        Assert.Equal([(1, first.SocketPath), (2, second.SocketPath)], ControlSockets.Find(directory));
    }

    [Fact]
    public void No_place_for_the_socket_is_no_control_channel_and_a_reason()
    {
        Assert.Null(ControlServer.TryStart(null, 4242, out var error));
        Assert.NotNull(error);
        Assert.Null(ControlServer.TryStart("", 4242, out error));
        Assert.NotNull(error);
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        Assert.Contains("XDG_STATE_HOME", error, StringComparison.Ordinal);

        // What is above the directory cannot be made: a file is in the way.
        var blocked = NewDirectory();
        File.WriteAllText(blocked, "");
        Assert.Null(ControlServer.TryStart(Path.Combine(blocked, "nv-hdr-vk", "control"), 4242, out error));
        Assert.NotNull(error);

        // Its place is taken by a file.
        var file = NewDirectory();
        File.WriteAllText(file, "");
        Assert.Null(ControlServer.TryStart(file, 4242, out error));
        Assert.Contains("could not be bound", error, StringComparison.Ordinal);

        // A path longer than a socket's name may be.
        var deep = Path.Combine(NewDirectory(), new string('d', 120));
        Assert.Null(ControlServer.TryStart(deep, 4242, out error));
        Assert.Contains("longer than a socket's name may be (107 bytes)", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stale_file_of_the_same_name_is_replaced()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var directory = NewDirectory();
        Directory.CreateDirectory(directory);

        // What a game that crashed leaves: a socket nothing listens on. And, for good measure, something that is no socket.
        var stale = ControlSockets.PathFor(directory, 4242);
        StaleSocket.Leave(stale);
        Assert.Equal(ControlOutcome.NoGame, ControlClient.Request(stale, "ping", TimeSpan.FromSeconds(60)).Outcome);
        File.WriteAllText(ControlSockets.PathFor(directory, 4243), "not a socket");

        using var server = Start(directory, 4242);
        using var other = Start(directory, 4243);
        using var client = new TestClient(server.SocketPath);
        using var otherClient = new TestClient(other.SocketPath);
        client.Send("ping\n");
        otherClient.Send("ping\n");
        server.Poll(new FakeControlTarget(), 0);
        other.Poll(new FakeControlTarget(), 0);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
        Assert.Equal("ok nv-hdr-vk 1\n", otherClient.ReadAvailable());
    }

    [Fact]
    public void A_starting_server_clears_away_the_sockets_of_games_that_are_gone_and_no_others()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();

        // The directory is not there yet, nor is the one above it: both are made.
        var directory = Path.Combine(NewDirectory(), "control");
        using var running = Start(directory, 4001);

        // What games that were killed leave, in a directory that outlives a login: sockets nothing listens on.
        var gone = new[] { ControlSockets.PathFor(directory, 3001), ControlSockets.PathFor(directory, 3002) };
        foreach (var path in gone)
        {
            StaleSocket.Leave(path);
        }

        var notOurs = Path.Combine(directory, "notes.txt");
        File.WriteAllText(notOurs, "not a socket, and not named as one");

        using var starting = Start(directory, 4002);
        Assert.Equal(
            new[] { running.SocketPath, starting.SocketPath, notOurs }.Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal));

        // The game that was running was looked at and left alone: it sees a client come and go, and still answers.
        running.Poll(target, 0);
        using var client = new TestClient(running.SocketPath);
        client.Send("ping\n");
        running.Poll(target, 2 * ControlServer.MinPollIntervalNs);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
    }

    /// <summary>
    /// The two names a socket has for a moment, left behind by whoever was killed in that moment: a socket a tool
    /// had moved aside to ask it once more, and one a game had bound and not yet listened on.
    /// </summary>
    [Fact]
    public void A_starting_server_clears_away_what_was_left_half_done_and_gives_a_live_socket_its_name_back()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        var directory = Path.Combine(NewDirectory(), "control");
        using var running = Start(directory, 4001);

        // A tool was killed between moving the running game's socket aside and putting it back.
        var stranded = Path.ChangeExtension(running.SocketPath, ".old77001");
        File.Move(running.SocketPath, stranded);

        // Somebody was killed between moving a dead socket aside and deleting it.
        var deadAside = Path.Combine(directory, "3001.old77002");
        StaleSocket.Leave(deadAside);

        // A game was killed between binding its socket and listening on it, some time ago. And one that is being
        // started this instant.
        var deadBinding = Path.Combine(directory, "3003.new");
        StaleSocket.Leave(deadBinding);
        File.SetLastWriteTimeUtc(deadBinding, DateTime.UtcNow - ControlServer.BindingAbandonedAfter - TimeSpan.FromSeconds(5));
        var liveBinding = Path.Combine(directory, "3004.new");
        StaleSocket.Leave(liveBinding);

        using var starting = Start(directory, 4002);
        Assert.Equal(
            new[] { running.SocketPath, starting.SocketPath, liveBinding }.Order(StringComparer.Ordinal),
            Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal));

        // The game whose socket was stranded is reachable under its name again.
        running.Poll(target, 0);
        using var client = new TestClient(running.SocketPath);
        client.Send("ping\n");
        running.Poll(target, 2 * ControlServer.MinPollIntervalNs);
        running.Poll(target, 4 * ControlServer.MinPollIntervalNs);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
    }

    [Fact]
    public void Dispose_closes_the_clients_and_removes_the_socket()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        var server = Start();
        using var client = new TestClient(server.SocketPath);
        server.Poll(target, 0);
        Assert.Equal(1, server.ClientCount);

        server.Dispose();
        Assert.False(server.IsOpen);
        Assert.False(File.Exists(server.SocketPath));
        Assert.True(client.IsClosedByServer());
        Assert.Equal(0, server.ClientCount);

        // Again, and a present that still comes by, do nothing.
        server.Dispose();
        server.Poll(target, Second);
        Assert.False(server.IsOpen);
        Assert.Throws<SocketException>(() => new TestClient(server.SocketPath));
    }

    [Fact]
    public void A_request_is_answered_by_the_poll_after_it_was_sent()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);

        // Connecting and asking before the game looks: one look takes the client and answers it.
        client.Send("set hdr.peakNits 800\n");
        Assert.Equal("", client.ReadAvailable());
        server.Poll(target, 0);
        Assert.Equal("ok\n", client.ReadAvailable());
        Assert.Equal(800, target.Current.Hdr.PeakNits);

        client.Send("get hdr.peakNits\nstatus\n");
        server.Poll(target, Millisecond);
        Assert.Equal("ok 800\n pid=4242\n executable=unknown\n steam_app_id=none\n profile=none\n live=hdr.peakNits\n swapchains=1\n converter=trueHdr\n table=ready\nok\n", client.ReadAvailable());

        // Nothing sent, nothing said.
        server.Poll(target, 2 * Millisecond);
        Assert.Equal("", client.ReadAvailable());
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public void A_poll_within_a_millisecond_of_the_last_does_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);
        var now = 50 * Second;
        server.Poll(target, now);
        Assert.Equal(1, server.ClientCount);

        client.Send("ping\n");
        server.Poll(target, now);
        server.Poll(target, now + 1);
        server.Poll(target, now + Millisecond - 1);
        Assert.Equal("", client.ReadAvailable());

        server.Poll(target, now + Millisecond);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());

        // A clock that went backwards (it should not) does not stop the channel.
        client.Send("ping\n");
        server.Poll(target, now - Second);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
    }

    [Fact]
    public void Malformed_requests_get_errors_and_the_connection_stays_usable()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);

        client.Send("\n");
        client.Send("bogus\r\n");
        client.Send([(byte)'g', (byte)'e', (byte)'t', (byte)' ', 0xFF, (byte)'\n']);
        client.Send([(byte)'p', 0, (byte)'n', (byte)'g', (byte)'\n']);
        client.Send("set hdr.peakNits\n");
        client.Send("ping\r\n");
        server.Poll(target, 0);
        server.Poll(target, Millisecond);

        var lines = client.ReadAvailable().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(6, lines.Length);
        Assert.All(lines[..5], line => Assert.StartsWith("error ", line, StringComparison.Ordinal));
        Assert.Equal("ok nv-hdr-vk 1", lines[5]);
        Assert.Empty(target.Calls);
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public void Many_requests_in_one_write_are_answered_a_few_to_a_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);

        // 300 requests, 1,500 bytes: more than the client's buffer holds, and far more than one present is given to.
        client.Send(string.Concat(Enumerable.Repeat("ping\n", 300)));
        var answers = new StringBuilder();
        long now = 0;
        server.Poll(target, now);
        answers.Append(client.ReadAvailable());
        Assert.Equal(string.Concat(Enumerable.Repeat("ok nv-hdr-vk 1\n", ControlServer.MaxRequestsPerPoll)), answers.ToString());

        var polls = 1;
        while (answers.Length < 300 * "ok nv-hdr-vk 1\n".Length && polls < 1000)
        {
            server.Poll(target, now += Millisecond);
            answers.Append(client.ReadAvailable());
            polls++;
        }

        Assert.Equal(300 / ControlServer.MaxRequestsPerPoll, polls);
        Assert.Equal(string.Concat(Enumerable.Repeat("ok nv-hdr-vk 1\n", 300)), answers.ToString());
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public void A_request_split_across_many_writes_is_answered_when_its_line_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);
        long now = 0;

        foreach (var piece in new[] { "se", "t hdr.pe", "akNits", " ", "80", "0" })
        {
            client.Send(piece);
            server.Poll(target, now += Millisecond);
            Assert.Equal("", client.ReadAvailable());
        }

        Assert.Equal(1000, target.Current.Hdr.PeakNits);
        client.Send("\r");
        server.Poll(target, now += Millisecond);
        client.Send("\nget hdr.pea");
        server.Poll(target, now += Millisecond);
        Assert.Equal("ok\n", client.ReadAvailable());
        Assert.Equal(800, target.Current.Hdr.PeakNits);

        client.Send("kNits\n");
        server.Poll(target, now += Millisecond);
        Assert.Equal("ok 800\n", client.ReadAvailable());
    }

    [Fact]
    public void A_client_that_sends_nothing_for_five_seconds_is_closed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var silent = new TestClient(server.SocketPath);
        using var talking = new TestClient(server.SocketPath);
        using var halfway = new TestClient(server.SocketPath);
        var start = 1000 * Second;
        server.Poll(target, start);
        Assert.Equal(3, server.ClientCount);

        // Four seconds in, one of them asks something, and one sends half a line.
        talking.Send("ping\n");
        halfway.Send("set hdr.peakNits ");
        server.Poll(target, start + (4 * Second));
        Assert.Equal("ok nv-hdr-vk 1\n", talking.ReadAvailable());

        server.Poll(target, start + ControlServer.IdleTimeoutNs - Millisecond);
        Assert.Equal(3, server.ClientCount);
        Assert.False(silent.IsClosedByServer());

        server.Poll(target, start + ControlServer.IdleTimeoutNs);
        Assert.Equal(2, server.ClientCount);
        Assert.True(silent.IsClosedByServer());
        Assert.False(talking.IsClosedByServer());
        Assert.False(halfway.IsClosedByServer());

        // Each of the others is given five seconds from when it was last heard, half a line or whole.
        server.Poll(target, start + (4 * Second) + ControlServer.IdleTimeoutNs);
        Assert.Equal(0, server.ClientCount);
        Assert.True(talking.IsClosedByServer());
        Assert.True(halfway.IsClosedByServer());
        Assert.Empty(target.Calls);

        // The server itself goes on.
        using var next = new TestClient(server.SocketPath);
        next.Send("ping\n");
        server.Poll(target, start + (20 * Second));
        Assert.Equal("ok nv-hdr-vk 1\n", next.ReadAvailable());
    }

    [Fact]
    public async Task A_fifth_client_is_told_busy_and_closed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        var clients = Enumerable.Range(0, ControlServer.MaxClients).Select(_ => new TestClient(server.SocketPath)).ToList();
        try
        {
            server.Poll(target, 0);
            Assert.Equal(ControlServer.MaxClients, server.ClientCount);

            using var fifth = new TestClient(server.SocketPath);
            using var sixth = new TestClient(server.SocketPath);
            fifth.Send("toggle\n");
            server.Poll(target, Millisecond);
            Assert.Equal("error busy\n", fifth.ReadAvailable());
            Assert.True(fifth.IsClosedByServer());
            Assert.Equal("error busy\n", sixth.ReadAvailable());
            Assert.Empty(target.Calls);

            // The tool reads that as the game's answer.
            var asking = Task.Run(() => ControlClient.Request(server.SocketPath, "ping", TimeSpan.FromSeconds(60)), TestContext.Current.CancellationToken);
            // While it is awaited the clock only ticks to and fro (every call a millisecond from the last, so every
            // call looks): however long a busy machine takes to start the tool's thread, the four do not sit silent
            // for five seconds by this clock and lose their places.
            long now = 2 * Millisecond;
            for (var poll = 0; !asking.IsCompleted; poll++)
            {
                server.Poll(target, now + (poll % 2 * Millisecond));
                Thread.Yield();
            }

            var reply = await asking;
            Assert.Equal((ControlOutcome.Answered, false, "busy"), (reply.Outcome, reply.Succeeded, reply.Text));
            Assert.Equal(ControlServer.MaxClients, server.ClientCount);
            now += 2 * Millisecond;

            // The four that were there are still served.
            for (var i = 0; i < clients.Count; i++)
            {
                clients[i].Send($"set hdr.contrast {10 + i}\nget hdr.contrast\n");
            }

            server.Poll(target, now += Millisecond);
            for (var i = 0; i < clients.Count; i++)
            {
                Assert.Equal($"ok\nok {10 + i}\n", clients[i].ReadAvailable());
            }

            // One leaves, and its place is the next client's.
            clients[2].Dispose();
            server.Poll(target, now += Millisecond);
            Assert.Equal(ControlServer.MaxClients - 1, server.ClientCount);
            using var seventh = new TestClient(server.SocketPath);
            seventh.Send("ping\n");
            server.Poll(target, now += Millisecond);
            Assert.Equal("ok nv-hdr-vk 1\n", seventh.ReadAvailable());
            Assert.Equal(ControlServer.MaxClients, server.ClientCount);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public void A_client_that_disconnects_in_the_middle_of_a_line_changes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using (var client = new TestClient(server.SocketPath))
        {
            client.Send("set hdr.peakNits 80");
            server.Poll(target, 0);
            Assert.Equal(1, server.ClientCount);
        }

        server.Poll(target, Millisecond);
        Assert.Equal(0, server.ClientCount);
        Assert.Empty(target.Calls);

        using var next = new TestClient(server.SocketPath);
        next.Send("get hdr.peakNits\n");
        server.Poll(target, 2 * Millisecond);
        Assert.Equal("ok 1000\n", next.ReadAvailable());
    }

    /// <summary>
    /// <c>nvhdr ctl</c> gives a game two seconds and then tells its user that nothing happened. The request it sent is
    /// still in the socket when the game next presents, perhaps minutes later: it must not happen then.
    /// </summary>
    [Fact]
    public void A_request_whose_client_has_gone_is_not_carried_out()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();

        // Gone before the game ever looked: three of them, as after three tries.
        for (var i = 0; i < 3; i++)
        {
            using var impatient = new TestClient(server.SocketPath);
            impatient.Send("toggle\nsave\n");
        }

        server.Poll(target, 0);
        Assert.Equal(0, server.ClientCount);
        Assert.Empty(target.Calls);

        // Gone with requests still waiting their turn: those that were answered happened, the rest do not.
        using (var client = new TestClient(server.SocketPath))
        {
            client.Send(string.Concat(Enumerable.Repeat("toggle\n", ControlServer.MaxRequestsPerPoll + 3)));
            server.Poll(target, Millisecond);
            Assert.Equal(ControlServer.MaxRequestsPerPoll, client.ReadAvailable().Count(c => c == '\n'));
        }

        server.Poll(target, 2 * Millisecond);
        server.Poll(target, 3 * Millisecond);
        Assert.Equal(0, server.ClientCount);
        Assert.Equal(ControlServer.MaxRequestsPerPoll, target.Calls.Count);

        // A client that is still there is served as ever.
        using var patient = new TestClient(server.SocketPath);
        patient.Send("get hdr.enabled\n");
        server.Poll(target, 4 * Millisecond);
        Assert.Equal("ok on\n", patient.ReadAvailable());
    }

    [Fact]
    public async Task A_game_whose_queue_of_clients_is_full_is_one_that_does_not_answer()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();

        // The game presents nothing, and clients keep coming until the kernel takes no more.
        var waiting = new List<Socket>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
                waiting.Add(socket);
                try
                {
                    socket.Connect(new UnixDomainSocketEndPoint(server.SocketPath));
                }
                catch (SocketException)
                {
                    break;
                }
            }

            Assert.InRange(waiting.Count, 2, 63);
            var reply = await Task.Run(() => ControlClient.Request(server.SocketPath, "ping", TimeSpan.FromMilliseconds(200)), TestContext.Current.CancellationToken);
            Assert.Equal(ControlOutcome.NoAnswer, reply.Outcome);

            // Not answering is not gone: the tool leaves the socket where it is.
            ControlSockets.RemoveStale(server.SocketPath);
            Assert.True(File.Exists(server.SocketPath));
        }
        finally
        {
            foreach (var socket in waiting)
            {
                ControlClient.HangUp(socket);
                socket.Dispose();
            }
        }

        // When the game presents again it finds that they all gave up, and goes on.
        for (var poll = 0; poll < 32; poll++)
        {
            server.Poll(target, poll * Millisecond);
        }

        Assert.Equal(0, server.ClientCount);
        using var client = new TestClient(server.SocketPath);
        client.Send("ping\n");
        server.Poll(target, Second);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
    }

    [Fact]
    public void Only_a_socket_nothing_listens_on_is_removed_as_stale()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        var directory = NewDirectory();
        using var server = Start(directory, 4242);
        var stale = ControlSockets.PathFor(directory, 4000);
        StaleSocket.Leave(stale);

        ControlSockets.RemoveStale(stale);
        ControlSockets.RemoveStale(stale); // gone already: nothing to do
        Assert.False(File.Exists(stale));

        // A game that took the name between the tool's finding and its removing (a process id used again) keeps it.
        ControlSockets.RemoveStale(server.SocketPath);
        Assert.Equal([server.SocketPath], Directory.GetFileSystemEntries(directory));
        using var client = new TestClient(server.SocketPath);
        client.Send("ping\n");
        server.Poll(target, 0);
        Assert.Equal("ok nv-hdr-vk 1\n", client.ReadAvailable());
        Assert.Equal(1, server.ClientCount); // the look the tool took at it was not a client
    }

    [Fact]
    public void A_client_that_has_said_all_it_will_is_answered_and_then_closed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);

        // What "echo toggle | socat - UNIX-CONNECT:..." does: send, shut the sending side, read. With more requests
        // than one poll answers.
        client.Send(string.Concat(Enumerable.Repeat("toggle\n", 20)));
        client.Socket.Shutdown(SocketShutdown.Send);
        var answers = new StringBuilder();
        for (var poll = 0; poll <= 20 / ControlServer.MaxRequestsPerPoll; poll++)
        {
            Assert.Equal(poll == 0 ? 0 : 1, server.ClientCount);
            server.Poll(target, poll * Millisecond);
            answers.Append(client.ReadAvailable());
        }

        Assert.Equal(string.Concat(Enumerable.Repeat("ok off\nok on\n", 10)), answers.ToString());
        Assert.Equal(0, server.ClientCount);
        Assert.True(client.IsClosedByServer());
    }

    [Fact]
    public void A_line_of_a_megabyte_is_told_it_is_too_long_and_closed()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var client = new TestClient(server.SocketPath);
        var chunk = new byte[64 * 1024];
        chunk.AsSpan().Fill((byte)'x');

        // The client pushes as much as the socket takes; the game looks once and has seen enough.
        var sent = 0;
        while (sent < 1024 * 1024 && client.TrySend(chunk))
        {
            sent += chunk.Length;
        }

        Assert.True(sent >= chunk.Length);
        server.Poll(target, 0);
        Assert.Equal(0, server.ClientCount);
        Assert.Equal("error line too long\n", client.ReadAvailable());
        Assert.True(client.IsClosedByServer());
        Assert.Empty(target.Calls);
    }

    [Fact]
    public async Task A_client_that_never_reads_its_answers_is_closed_and_never_waited_for()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        using var server = Start();
        using var greedy = new TestClient(server.SocketPath);
        using var polite = new TestClient(server.SocketPath);
        var requests = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("get\n", 64)));
        var answered = 0;
        var polls = 0;
        server.Poll(target, 0);
        Assert.Equal(2, server.ClientCount);

        // On a thread of its own: were the server ever to wait for the client to read, this would not come back,
        // and the wait for it below would give up.
        var game = Task.Run(() =>
        {
            long now = 0;
            while (server.ClientCount == 2 && polls < 100_000)
            {
                greedy.TrySend(requests);
                polite.Send("ping\n");
                server.Poll(target, now += Millisecond);
                polls++;
                answered += polite.ReadAvailable() == "ok nv-hdr-vk 1\n" ? 1 : 0;
            }
        }, TestContext.Current.CancellationToken);

        await game.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);

        // Its answers piled up until the socket took no more; then it was dropped. The other client never noticed.
        Assert.InRange(polls, 2, 99_999);
        Assert.Equal(1, server.ClientCount);
        Assert.Equal(polls, answered);
        Assert.False(polite.IsClosedByServer());
        TestContext.Current.TestOutputHelper?.WriteLine($"dropped after {polls} polls");
    }

    [Fact]
    public void A_target_that_throws_does_not_reach_the_caller_of_poll()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget { Throws = new InvalidOperationException("a bug in the layer") };
        using var server = Start();
        using var client = new TestClient(server.SocketPath);
        client.Send("status\ntoggle\nping\n");
        server.Poll(target, 0);
        Assert.Equal("error internal error: InvalidOperationException\nerror internal error: InvalidOperationException\nok nv-hdr-vk 1\n", client.ReadAvailable());

        server.Poll(null!, Millisecond); // not even this
        Assert.Equal(1, server.ClientCount);
    }

    [Fact]
    public async Task Presents_on_two_threads_and_a_dispose_among_them_are_safe()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();
        var server = Start();
        using var stop = new CancellationTokenSource();

        // The clock moves when the test moves it: a millisecond after each request is sent, so that exactly one look
        // (by whichever thread comes first) finds the request, and every other call is one too soon after it.
        long clock = 0;
        var presenters = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                server.Poll(target, Volatile.Read(ref clock));
            }
        }, TestContext.Current.CancellationToken)).ToArray();

        try
        {
            // Whichever thread it is that looks, every request is carried out once and answered once.
            using var client = new TestClient(server.SocketPath);
            var buffer = new byte[64];
            for (var i = 0; i < 200; i++)
            {
                client.Send("toggle\n");
                Interlocked.Add(ref clock, Millisecond);
                var read = client.Socket.Receive(buffer);
                Assert.Equal(i % 2 == 0 ? "ok off\n" : "ok on\n", Encoding.UTF8.GetString(buffer, 0, read));
            }

            Assert.Equal(200, target.Calls.Count);

            server.Dispose();
            Assert.True(SpinWait.SpinUntil(() => !server.IsOpen, TimeSpan.FromMinutes(1)));
            Assert.False(File.Exists(server.SocketPath));
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(presenters);
            server.Dispose();
        }
    }

    [Fact]
    public void In_the_child_of_a_fork_the_server_lets_go_and_leaves_the_parents_socket()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), LinuxOnly);
        var target = new FakeControlTarget();

        // What the child's copy does, done here to this one: the kernel empties the mark in a child. (Not by forking
        // this process: a forked copy of a .NET test host has one thread and none of the runtime's own, and cannot
        // be relied on even to exit. The layer's harness, which is C, forks for real.)
        var server = Start();
        Assert.SkipUnless(server.HasForkMark, "this kernel cannot mark memory to be emptied in a forked child (MADV_WIPEONFORK, Linux 4.14)");
        using var client = new TestClient(server.SocketPath);
        client.Send("toggle\n");
        server.PretendToBeAForkedChild();
        server.Poll(target, 0);
        Assert.False(server.IsOpen);
        Assert.Empty(target.Calls); // the request was the parent's to read
        Assert.True(File.Exists(server.SocketPath));
        server.Dispose();
        Assert.True(File.Exists(server.SocketPath));
        File.Delete(server.SocketPath);

        // The same when the child's first act is to dispose.
        server = Start();
        server.PretendToBeAForkedChild();
        server.Dispose();
        Assert.False(server.IsOpen);
        Assert.True(File.Exists(server.SocketPath));
        File.Delete(server.SocketPath);

        // And when the fork came while another thread was inside Poll: that thread is not in the child, and the copy
        // says "somebody is looking" for ever. The child lets go all the same, at a present or at dispose.
        server = Start();
        server.PretendToBeAForkedChild(whileLooking: true);
        Assert.True(server.IsOpen);
        server.Poll(target, 0);
        Assert.False(server.IsOpen);
        server.Dispose();
        Assert.True(File.Exists(server.SocketPath));
        File.Delete(server.SocketPath);

        server = Start();
        server.PretendToBeAForkedChild(whileLooking: true);
        server.Dispose();
        Assert.False(server.IsOpen);
        Assert.True(File.Exists(server.SocketPath));
        File.Delete(server.SocketPath);
    }

    [Fact]
    public void The_structures_handed_to_the_kernel_have_its_layout()
    {
        // struct pollfd { int fd; short events; short revents; } and struct sockaddr_un { sa_family_t sun_family; char sun_path[108]; }
        Assert.Equal(8, Marshal.SizeOf<ControlServer.PollDescriptor>());
        Assert.Equal(0, (int)Marshal.OffsetOf<ControlServer.PollDescriptor>(nameof(ControlServer.PollDescriptor.Descriptor)));
        Assert.Equal(4, (int)Marshal.OffsetOf<ControlServer.PollDescriptor>(nameof(ControlServer.PollDescriptor.Events)));
        Assert.Equal(6, (int)Marshal.OffsetOf<ControlServer.PollDescriptor>(nameof(ControlServer.PollDescriptor.Returned)));
        Assert.Equal(110, ControlServer.SocketAddress.Bytes);
    }

    [Fact]
    public void The_tool_side_finds_sockets_by_process_id_and_nothing_else()
    {
        var directory = NewDirectory();
        Assert.Empty(ControlSockets.Find(directory)); // not there
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { "30.sock", "4.sock", "notes.txt", "x.sock", "-5.sock", "0.sock", "7.sock.tmp", "12.SOCKET" })
        {
            File.WriteAllText(Path.Combine(directory, name), "");
        }

        Assert.Equal([(4, Path.Combine(directory, "4.sock")), (30, Path.Combine(directory, "30.sock"))], ControlSockets.Find(directory));
    }
}
