using System.Net.Sockets;
using System.Text;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;
using NvVkCommon.Core.Control;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>
/// A made-up game for the control channel: real settings (<see cref="LiveSettings"/> over a file of the test's), and
/// a made-up layer that remembers what it was asked.
/// </summary>
internal sealed class FakeControlTarget : IControlTarget
{
    public FakeControlTarget(string? settingsPath = null, GameIdentity game = default, IReadOnlyDictionary<string, string>? environment = null, DesktopMatch desktop = default)
    {
        var file = SettingsStore.Load(settingsPath).File;
        var overrides = environment is null ? EnvironmentOverrides.None : EnvironmentOverrides.Parse(name => environment.GetValueOrDefault(name));
        // What the layer publishes before anything changes: the desktop's middle grey and paper white, and no peak yet.
        var followed = overrides.MatchDisplay ? desktop with { PeakNits = null } : default;
        Publisher = new SnapshotPublisher<ResolvedSettings>(SettingsResolver.Resolve(file, game, overrides, null, null, followed));
        Live = new LiveSettings(file, settingsPath, game, overrides, Publisher, desktop);
    }

    public SnapshotPublisher<ResolvedSettings> Publisher { get; }

    public LiveSettings Live { get; }

    /// <summary>Every request that reached the target, as <c>name(arguments)</c>.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>What the layer's part of <c>status</c> says, before and after the settings' part.</summary>
    public List<string> StatusBefore { get; } = ["pid=4242"];

    public List<string> StatusAfter { get; } = ["swapchains=1", "converter=trueHdr", "table=ready"];

    /// <summary>What <c>dump-frame</c> answers; null answers with where the files go.</summary>
    public ControlResult? DumpResult { get; set; }

    /// <summary>A game that answers and never presents again: the frame it was asked for stays pending.</summary>
    public bool NeverPresents { get; set; }

    /// <summary>Where a frame goes when the request names no place.</summary>
    public string DefaultDumpPrefix { get; set; } = "/made/up/dump-";

    /// <summary>The frame's file is really written (empty), as a tool that looks for it expects.</summary>
    public bool WritesFrames { get; set; }

    /// <summary>What <c>status</c> says of the frame last asked for, or null.</summary>
    public string? Dumped { get; private set; }

    /// <summary>When set, every member throws it: a layer with a bug.</summary>
    public Exception? Throws { get; set; }

    public ResolvedSettings Current => Throws is null ? Live.Current : throw Throws;

    public void Status(ICollection<string> lines)
    {
        Called("status");
        foreach (var line in StatusBefore)
        {
            lines.Add(line);
        }

        Live.AddStatus(lines);
        foreach (var line in StatusAfter)
        {
            lines.Add(line);
        }

        if (Dumped is not null)
        {
            lines.Add($"dump={Dumped}");
        }
    }

    public ControlResult Set(string key, string value)
    {
        Called($"set({key},{value})");
        return Live.Set(key, value);
    }

    public ControlResult Unset(string? key)
    {
        Called($"unset({key})");
        return Live.Unset(key);
    }

    public ControlResult Toggle()
    {
        Called("toggle");
        return Live.Toggle();
    }

    public ControlResult Save(bool game)
    {
        Called($"save({(game ? "game" : "")})");
        return Live.Save(game);
    }

    /// <summary>Whether the made-up menu is open.</summary>
    public bool MenuOpen { get; set; }

    public ControlResult Menu(string? action)
    {
        Called($"menu({action})");
        MenuOpen = action is null ? !MenuOpen : action == "open";
        return ControlResult.Ok(MenuOpen ? "open" : "closed");
    }

    public ControlResult DumpFrame(string? prefix)
    {
        Called($"dump-frame({prefix})");
        if (DumpResult is { } result)
        {
            return result;
        }

        // As the layer does: the answer is where the frame will go, and status says which files once it is there.
        prefix ??= DefaultDumpPrefix;
        Dumped = NeverPresents ? "pending" : $"{prefix}d1-s1-f30-64x64";
        if (WritesFrames && !NeverPresents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);
            File.WriteAllBytes(Dumped + ".r10", []);
        }

        return ControlResult.Ok(prefix);
    }

    private void Called(string call)
    {
        if (Throws is not null)
        {
            throw Throws;
        }

        lock (Calls)
        {
            Calls.Add(call);
        }
    }
}

/// <summary>What a game that ended without tidying up leaves behind: a socket's file that nothing listens on.</summary>
internal static class StaleSocket
{
    public static void Leave(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // .NET removes the file a socket was bound to when the socket is closed, so it is bound under another name
        // and the file is renamed: closing then finds nothing to remove, and the socket's file stays, dead.
        var bound = path + ".bound";
        using (var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            dead.Bind(new UnixDomainSocketEndPoint(bound));
            File.Move(bound, path);
        }

        Assert.True(File.Exists(path));
    }
}

/// <summary>A client of the control socket as a test needs one: it can send any bytes, in any pieces, and need not read.</summary>
internal sealed class TestClient : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    public TestClient(string socketPath)
    {
        _socket.Connect(new UnixDomainSocketEndPoint(socketPath));

        // What the server sends is there when its Poll returns; a read that waits this long has found a bug.
        _socket.ReceiveTimeout = 60_000;
        _socket.SendTimeout = 60_000;
    }

    public Socket Socket => _socket;

    public void Send(string text) => _socket.Send(Encoding.UTF8.GetBytes(text));

    public void Send(ReadOnlySpan<byte> bytes) => _socket.Send(bytes);

    /// <summary>Sends without waiting; false when the server's end is gone or takes no more.</summary>
    public bool TrySend(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _socket.Blocking = false;
            return _socket.Send(bytes, SocketFlags.None, out var error) == bytes.Length && error == SocketError.Success;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            _socket.Blocking = true;
        }
    }

    /// <summary>What has arrived, without waiting for more.</summary>
    public string ReadAvailable()
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        while (_socket.Poll(0, SelectMode.SelectRead))
        {
            int received;
            try
            {
                received = _socket.Receive(buffer);
            }
            catch (SocketException)
            {
                break;
            }

            if (received == 0)
            {
                break;
            }

            text.Append(Encoding.UTF8.GetString(buffer, 0, received));
        }

        return text.ToString();
    }

    /// <summary>
    /// True when the server has closed its end and nothing more is to be read: a read finds the end of the stream at
    /// once (or, where the server closed with bytes of ours unread, the reset that says so).
    /// </summary>
    public bool IsClosedByServer()
    {
        if (!_socket.Poll(0, SelectMode.SelectRead))
        {
            return false;
        }

        try
        {
            return _socket.Receive(new byte[1], SocketFlags.Peek) == 0;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    /// <summary>
    /// Hangs up and closes. The hanging up is what the server sees at once; closing alone it would see only when no
    /// other process holds a copy of the descriptor, and a test that starts a program at that moment (others run
    /// beside this one) holds one until the program has started.
    /// </summary>
    public void Dispose()
    {
        ControlClient.HangUp(_socket);
        _socket.Dispose();
    }
}

/// <summary>
/// A made-up game for <c>nvhdr ctl</c> to find: a control server in a directory of the test's, a target, and a thread
/// that does what a game's presents do, calling <see cref="ControlServer.Poll"/> again and again.
/// </summary>
internal sealed class FakeGame : IDisposable
{
    private readonly Thread? _thread;
    private volatile bool _stop;

    /// <param name="directory">Where the socket goes.</param>
    /// <param name="processId">The process id the socket is named after: made up, so that one test process can be several games.</param>
    /// <param name="target">What the game is; a new <see cref="FakeControlTarget"/> when not given.</param>
    /// <param name="presents">False for a game that is there and presents nothing: it takes connections and never answers.</param>
    public FakeGame(string directory, int processId, FakeControlTarget? target = null, bool presents = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
        Target = target ?? new FakeControlTarget();
        Server = ControlServer.TryStart(directory, processId, out var error) ?? throw new InvalidOperationException(error);
        if (presents)
        {
            _thread = new Thread(Present) { IsBackground = true, Name = $"fake game {processId}" };
            _thread.Start();
        }
    }

    public ControlServer Server { get; }

    public FakeControlTarget Target { get; }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join();
        Server.Dispose();
    }

    /// <summary>
    /// The game's clock is made up: a millisecond passes with every present, and after four seconds it starts again
    /// (a clock going backwards makes the server look, no more). So every present looks at the socket, and a client is
    /// never closed for having been silent five seconds, however long the machine takes over a test.
    /// </summary>
    private void Present()
    {
        for (var present = 0; !_stop; present++)
        {
            Server.Poll(Target, present % 4000 * 1_000_000L);
            Thread.Sleep(1);
        }
    }
}
