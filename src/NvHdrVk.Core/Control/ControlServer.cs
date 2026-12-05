using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NvHdrVk.Core.Control;

/// <summary>
/// The game's end of the control channel: a Unix stream socket, <c>&lt;directory&gt;/&lt;process id&gt;.sock</c>, that
/// <c>nvhdr ctl</c> connects to. It has no thread: <see cref="Poll"/> is called from a present and does what there is
/// to do without ever waiting.
/// <para>
/// The C library is called directly, not <c>System.Net.Sockets</c>. That class says "no client yet" by throwing,
/// which would be memory allocated at every present; its asynchronous half starts threads in the process; and it
/// throws where a peer misbehaves. Here a game is the host: no thread, no signal handler, no <c>SIGPIPE</c> (every
/// send says <c>MSG_NOSIGNAL</c>), nothing inherited by a program the game starts (every descriptor is
/// close-on-exec), and nothing a client does is an exception.
/// </para>
/// <para>
/// What an idle <see cref="Poll"/> costs is one <c>poll(2)</c> over the listening socket and the clients, and no
/// managed memory; called again within a millisecond it costs no system call at all.
/// </para>
/// </summary>
public sealed unsafe partial class ControlServer : IDisposable
{
    /// <summary>Clients served at once. One more is told <c>error busy</c> and closed.</summary>
    public const int MaxClients = 4;

    /// <summary>A client that has sent nothing for this long, and is owed no answer, is closed.</summary>
    public const long IdleTimeoutNs = 5_000_000_000;

    /// <summary>Calls of <see cref="Poll"/> closer together than this do nothing.</summary>
    public const long MinPollIntervalNs = 1_000_000;

    /// <summary>
    /// The most requests of one client answered in one call of <see cref="Poll"/>: a client that sends them by the
    /// hundred has them answered over several presents, can make none of them long, and takes nothing from the other
    /// clients.
    /// </summary>
    public const int MaxRequestsPerPoll = 4;

    /// <summary>How many sockets' files a starting server looks at for ones whose games are gone.</summary>
    public const int AbandonedLookedAt = 256;

    /// <summary>
    /// A socket is bound under a name of its own for the few microseconds until it listens. One that still has
    /// that name after this long was left by a game that was killed in those microseconds.
    /// </summary>
    public static readonly TimeSpan BindingAbandonedAfter = TimeSpan.FromMinutes(1);

    private const int ForkMarkBytes = 4096;

    /// <summary>What the socket's file is called until it is listening. No longer than <see cref="ControlSockets.Extension"/>, so the name fits wherever the final one does.</summary>
    private const string TemporaryExtension = ".new";

    private static ReadOnlySpan<byte> Busy => "error busy\n"u8;

    private readonly Client[] _clients = new Client[MaxClients];
    private readonly ControlResponse _response = new();
    private readonly byte[] _pathBytes;
    private int _ownerProcessId;

    /// <summary>
    /// A page the kernel empties in the child of a fork (<c>MADV_WIPEONFORK</c>), holding 1: how <see cref="Poll"/>
    /// learns, without a system call, that this is a copy in a child and the sockets are the parent's. Null where
    /// the kernel cannot do it (before Linux 4.14): there every look asks for the process's id, a second system call.
    /// </summary>
    private byte* _forkMark;

    private int _listen;
    private long _lastPollNs;
    private bool _polled;

    /// <summary>1 while a thread is inside <see cref="Poll"/> or closing.</summary>
    private int _busy;
    private int _closing;
    private int _letGo;

    private ControlServer(string path, byte[] pathBytes, int listen, int ownerProcessId, byte* forkMark)
    {
        SocketPath = path;
        _pathBytes = pathBytes;
        _listen = listen;
        _ownerProcessId = ownerProcessId;
        _forkMark = forkMark;
        for (var i = 0; i < _clients.Length; i++)
        {
            _clients[i] = new Client();
        }
    }

    /// <summary>The socket's file.</summary>
    public string SocketPath { get; }

    /// <summary>
    /// False once the server has been disposed of, and in the child of a fork once <see cref="Poll"/> or
    /// <see cref="Dispose"/> has run there: the socket is the parent's, and the child's copy has let go of it.
    /// </summary>
    public bool IsOpen => Volatile.Read(ref _listen) >= 0;

    /// <summary>
    /// True while somebody is connected: a request may be on its way, or half of one has arrived. A caller that
    /// looks seldom while nobody is there looks often while this is true. Read without a lock: a moment out of date
    /// costs a look too many or one too late, nothing else.
    /// </summary>
    public bool HasClients
    {
        get
        {
            foreach (var client in _clients)
            {
                if (client.Descriptor >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Clients connected now.</summary>
    internal int ClientCount
    {
        get
        {
            var count = 0;
            foreach (var client in _clients)
            {
                count += client.Descriptor >= 0 ? 1 : 0;
            }

            return count;
        }
    }

    /// <summary>
    /// This process's id as the kernel says it now. <see cref="Environment.ProcessId"/> is remembered by the runtime
    /// and, in the child of a fork, is still the parent's.
    /// </summary>
    public static int CurrentProcessId() => OperatingSystem.IsLinux() ? Libc.GetPid() : Environment.ProcessId;

    /// <summary>
    /// Opens the socket <c>&lt;directory&gt;/&lt;processId&gt;.sock</c>, for its owner only (the directory is made
    /// with mode 0700 when it is not there, the socket has mode 0600). A file of that name left by an earlier process
    /// with the same id is replaced, and the files other processes left behind when they were killed are removed.
    /// <para>
    /// One server to a process: a second one started with the same id takes the name from the first, and disposing
    /// of the first afterwards would remove it. Dispose of one before starting another.
    /// </para>
    /// </summary>
    /// <param name="directory">
    /// Where control sockets are: <see cref="Settings.SettingsPaths.ControlDirectory"/>. Null, when the environment
    /// names no home to keep them under, means no control channel.
    /// </param>
    /// <param name="processId">The process the socket is named after: <see cref="CurrentProcessId"/>.</param>
    /// <param name="error">Why there is no control channel, when null is returned.</param>
    public static ControlServer? TryStart(string? directory, int processId, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsLinux())
        {
            error = "the control channel is for Linux only";
            return null;
        }

        if (string.IsNullOrEmpty(directory))
        {
            error = "there is no directory for it (neither XDG_STATE_HOME nor HOME is set)";
            return null;
        }

        try
        {
            return Start(directory, processId, out error);
        }
#pragma warning disable CA1031 // Whatever goes wrong, the game goes on without a control channel.
        catch (Exception e)
#pragma warning restore CA1031
        {
            error = $"{e.GetType().Name}: {e.Message}";
            return null;
        }
    }

    private static ControlServer? Start(string directory, int processId, out string? error)
    {
        var path = ControlSockets.PathFor(directory, processId);
        var pathBytes = NullTerminated(path);
        if (pathBytes.Length > SocketAddress.PathBytes)
        {
            error = $"{path} is longer than a socket's name may be ({SocketAddress.PathBytes - 1} bytes)";
            return null;
        }

        // What is above it is made as any directory is; the one the sockets are in is its owner's alone.
        if (Path.GetDirectoryName(directory) is { Length: > 0 } parent)
        {
            Directory.CreateDirectory(parent);
        }

        fixed (byte* directoryName = NullTerminated(directory))
        {
            if (Libc.MakeDirectory(directoryName, Libc.OwnerOnlyDirectory) != 0 && Marshal.GetLastPInvokeError() != Libc.FileExists)
            {
                error = $"{directory} could not be made: {LastError()}";
                return null;
            }
        }

        RemoveAbandoned(directory, path);

        var listen = Libc.Socket(Libc.AddressFamilyUnix, Libc.SocketStream | Libc.SocketNonBlocking | Libc.SocketCloseOnExec, 0);
        if (listen < 0)
        {
            error = $"no socket: {LastError()}";
            return null;
        }

        // The socket is bound under another name and given its own only once it is listening. A socket's file that
        // refuses a connection is taken for one whose game has gone, and removed (ControlSockets.Running): under its
        // own name this one must never be seen in that state, not even for the moment between bind and listen.
        var bound = false;
        fixed (byte* name = pathBytes)
        fixed (byte* temporary = NullTerminated(Path.ChangeExtension(path, TemporaryExtension)))
        {
            _ = Libc.Unlink(temporary);

            // The file bind makes takes the socket's own mode (less the umask, which is the game's and not to be
            // touched), so it is never there with a wider one; chmod then makes it exact.
            _ = Libc.ChangeMode(listen, Libc.OwnerOnlyFile);

            var address = stackalloc byte[SocketAddress.Bytes];
            new Span<byte>(address, SocketAddress.Bytes).Clear();
            *(ushort*)address = Libc.AddressFamilyUnix;
            for (var i = 0; temporary[i] != 0; i++)
            {
                address[SocketAddress.PathOffset + i] = temporary[i];
            }

            string? problem;
            if (Libc.Bind(listen, address, SocketAddress.Bytes) != 0)
            {
                problem = $"{path} could not be bound: {LastError()}";
            }
            else
            {
                bound = true;
                if (Libc.ChangeMode(temporary, Libc.OwnerOnlyFile) != 0)
                {
                    problem = $"{path} could not be made its owner's only: {LastError()}";
                }
                else if (Libc.Listen(listen, MaxClients * 2) != 0)
                {
                    problem = $"{path} could not be listened on: {LastError()}";
                }
                else if (Libc.Rename(temporary, name) != 0)
                {
                    problem = $"{path} could not be put in place: {LastError()}";
                }
                else
                {
                    // Whatever had the name, left by a process that had this id before, has been replaced.
                    error = null;
                    return new ControlServer(path, pathBytes, listen, Libc.GetPid(), MakeForkMark());
                }
            }

            _ = Libc.Close(listen);
            if (bound)
            {
                _ = Libc.Unlink(temporary);
            }

            error = problem;
            return null;
        }
    }

    /// <summary>
    /// Removes the sockets whose games are gone: a game that is killed, as most are when they are closed, does not
    /// get to remove its own, and in a directory that outlives a login they would gather for ever. A socket nobody
    /// listens on refuses a connection at once; one that is listened on is left alone (its game sees a client come
    /// and go). Looks at no more than <see cref="AbandonedLookedAt"/> files and never waits.
    /// <para>
    /// A refusal is not yet a reason to delete what has the name: between the refusal and the deletion a new
    /// process with the same number may have put its own socket there (a launcher that loads Vulkan and then
    /// becomes the game keeps its number). So the file is moved aside first, which takes whatever has the name at
    /// that instant and no later, asked once more under a name nothing can replace it under, and put back if it
    /// answers after all: what <see cref="ControlSockets.RemoveStale"/> does on the tool's side.
    /// </para>
    /// <para>
    /// The two names a socket has for a moment are cleared away as well when they were left behind: one moved
    /// aside by somebody who was killed before finishing (<c>.old</c> and the mover's process id: deleted when it
    /// refuses, given its name back when it listens), and one bound by a game that was killed before it listened
    /// (<c>.new</c>: deleted when it is older than <see cref="BindingAbandonedAfter"/>; a newer one is a game that
    /// is starting right now, and its age says so whatever container it starts in).
    /// </para>
    /// </summary>
    private static void RemoveAbandoned(string directory, string own)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not a directory that can be looked through: whether it can hold a socket is found out next.
            return;
        }

        var looked = 0;
        foreach (var file in files)
        {
            if (file == own || !int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            if (++looked > AbandonedLookedAt)
            {
                return;
            }

            var extension = Path.GetExtension(file);
            if (extension == ControlSockets.Extension)
            {
                var aside = ControlSockets.AsideFor(file, Libc.GetPid());
                if (Refuses(file) != true || !Rename(file, aside))
                {
                    continue;
                }

                if (Refuses(aside) == true)
                {
                    Unlink(aside);
                }
                else
                {
                    // Somebody listens after all: a socket that took the name in between.
                    _ = Rename(aside, file);
                }
            }
            else if (extension.StartsWith(ControlSockets.AsideExtension, StringComparison.Ordinal))
            {
                switch (Refuses(file))
                {
                    case true:
                        Unlink(file);
                        break;

                    case false when !File.Exists(Path.ChangeExtension(file, ControlSockets.Extension)):
                        _ = Rename(file, Path.ChangeExtension(file, ControlSockets.Extension));
                        break;
                }
            }
            else if (extension == TemporaryExtension && IsOlderThan(file, BindingAbandonedAfter))
            {
                Unlink(file);
            }
        }
    }

    /// <summary>
    /// True when nothing listens behind the file, false when something does or may (a queue that is full), null
    /// when it could not be asked: only true makes a socket abandoned.
    /// </summary>
    private static bool? Refuses(string file)
    {
        var name = NullTerminated(file);
        if (name.Length > SocketAddress.PathBytes)
        {
            return null;
        }

        var probe = Libc.Socket(Libc.AddressFamilyUnix, Libc.SocketStream | Libc.SocketNonBlocking | Libc.SocketCloseOnExec, 0);
        if (probe < 0)
        {
            return null;
        }

        var address = stackalloc byte[SocketAddress.Bytes];
        new Span<byte>(address, SocketAddress.Bytes).Clear();
        *(ushort*)address = Libc.AddressFamilyUnix;
        name.AsSpan().CopyTo(new Span<byte>(address + SocketAddress.PathOffset, SocketAddress.PathBytes));
        bool? refused = Libc.Connect(probe, address, SocketAddress.Bytes) == 0
            ? false
            : Marshal.GetLastPInvokeError() switch { Libc.ConnectionRefused => true, Libc.NoSuchFile => null, _ => false };
        _ = Libc.Close(probe);
        return refused;
    }

    private static bool IsOlderThan(string file, TimeSpan age)
    {
        try
        {
            // A file that is not there has the year 1601 for its time; one that vanished is not there to remove.
            return File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > age;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Rename(string from, string to)
    {
        fixed (byte* source = NullTerminated(from))
        fixed (byte* target = NullTerminated(to))
        {
            return Libc.Rename(source, target) == 0;
        }
    }

    private static void Unlink(string file)
    {
        fixed (byte* path = NullTerminated(file))
        {
            _ = Libc.Unlink(path);
        }
    }

    /// <summary>
    /// Looks at the socket once and does what has arrived: takes new clients, reads requests, carries them out
    /// against <paramref name="target"/> and answers. Never waits, never throws. Call it once per present, from any
    /// thread: when two threads call at once, one of them does nothing.
    /// </summary>
    /// <param name="target">What requests act on. Its members run on this thread, inside this call.</param>
    /// <param name="nowNs">The monotonic clock, in nanoseconds: what the rate limit and the idle time are measured by.</param>
    public void Poll(IControlTarget target, long nowNs)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            LetGoIfForkedWhileLooking();
            return;
        }

        try
        {
            if (_listen < 0)
            {
                return;
            }

            var since = nowNs - _lastPollNs;
            if (_polled && since >= 0 && since < MinPollIntervalNs)
            {
                return;
            }

            _polled = true;
            _lastPollNs = nowNs;

            if (_forkMark != null ? *_forkMark == 0 : Libc.GetPid() != _ownerProcessId)
            {
                // A forked child: these descriptors are copies of the parent's, and anything read from them would
                // be taken from under it. Let go of them and stay out of it.
                Close();
                return;
            }

            if (target is not null)
            {
                Serve(target, nowNs);
            }
        }
#pragma warning disable CA1031 // A present must go on whatever the control channel runs into.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>
    /// Closes the clients and the socket and removes its file. Safe to call more than once, from any thread, and in
    /// the child of a fork, where the file is the parent's and stays. Requests that were waiting are not carried out.
    /// </summary>
    public void Dispose()
    {
        // When a thread is inside Poll it finds this on its way out and closes there: waiting for it here could be
        // waiting for a thread that, in the child of a fork, does not exist.
        Volatile.Write(ref _closing, 1);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            Leave();
        }
        else
        {
            LetGoIfForkedWhileLooking();
        }
    }

    /// <summary>
    /// Somebody is inside <see cref="Poll"/>. Usually that is another thread, which will be out in a moment. But in
    /// the child of a fork made at such a moment it is nobody: the thread was not copied, and the copy of this object
    /// says "looking" for ever. Left like that the child would keep its copy of the parent's listening socket open
    /// for as long as it lives, and after the parent's death the socket's file would never be seen to be stale. So
    /// the question is put to the kernel (one system call, on this path only), and a child closes its copies here.
    /// </summary>
    private void LetGoIfForkedWhileLooking()
    {
        if (Volatile.Read(ref _listen) < 0 || Libc.GetPid() == _ownerProcessId || Interlocked.Exchange(ref _letGo, 1) != 0)
        {
            return;
        }

        var listen = _listen;
        Volatile.Write(ref _listen, -1);
        foreach (var client in _clients)
        {
            Drop(client, hangUp: false);
        }

        _ = Libc.Close(listen);
    }

    /// <summary>
    /// For tests: what a fork does to the child's copy, done to this one so that it takes itself for a child's. The
    /// kernel empties the mark and gives the child an id of its own; and when a thread was inside <see cref="Poll"/>
    /// at that moment (<paramref name="whileLooking"/>), the copy says so for ever.
    /// </summary>
    internal void PretendToBeAForkedChild(bool whileLooking = false)
    {
        if (_forkMark != null)
        {
            *_forkMark = 0;
        }

        _ownerProcessId = 0;
        if (whileLooking)
        {
            Volatile.Write(ref _busy, 1);
        }
    }

    /// <summary>For tests: whether the kernel took the request to empty the mark in a forked child.</summary>
    internal bool HasForkMark => _forkMark != null;

    private void Leave()
    {
        // Close on the way out when asked to meanwhile; and again should the request arrive between that look and
        // the release, which whoever asked then could not have seen.
        while (true)
        {
            if (Volatile.Read(ref _closing) != 0)
            {
                Close();
            }

            Interlocked.Exchange(ref _busy, 0);
            if (Volatile.Read(ref _closing) == 0 || Volatile.Read(ref _listen) < 0 || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                return;
            }
        }
    }

    /// <summary>Only inside <see cref="_busy"/>.</summary>
    private void Close()
    {
        var listen = _listen;
        if (listen < 0)
        {
            return;
        }

        // The name goes first, so that nobody finds it and is refused. Not in the child of a fork: there the file
        // is the parent's socket, which is still listening.
        var mine = (_forkMark == null || *_forkMark != 0) && Libc.GetPid() == _ownerProcessId;
        if (mine)
        {
            fixed (byte* name = _pathBytes)
            {
                _ = Libc.Unlink(name);
            }
        }

        // Closed only once the name is gone: whoever sees IsOpen false, on any thread, finds no file either.
        Volatile.Write(ref _listen, -1);

        foreach (var client in _clients)
        {
            Drop(client, hangUp: mine);
        }

        _ = Libc.Close(listen);

        if (_forkMark != null)
        {
            _ = Libc.Unmap(_forkMark, ForkMarkBytes);
            _forkMark = null;
        }
    }

    private void Serve(IControlTarget target, long nowNs)
    {
        // One system call says what there is to do; nearly always, nothing. A slot that is free holds -1, which
        // poll passes over.
        var descriptors = stackalloc PollDescriptor[1 + MaxClients];
        descriptors[0] = new PollDescriptor { Descriptor = _listen, Events = Libc.PollIn };
        for (var i = 0; i < MaxClients; i++)
        {
            descriptors[1 + i] = new PollDescriptor { Descriptor = _clients[i].Descriptor, Events = Libc.PollIn };
        }

        var ready = Libc.Poll(descriptors, 1 + MaxClients, 0);
        for (var i = 0; i < MaxClients; i++)
        {
            var client = _clients[i];
            if (client.Descriptor < 0)
            {
                continue;
            }

            var returned = ready > 0 ? descriptors[1 + i].Returned : (short)0;
            if ((returned & Libc.PollHangUp) != 0)
            {
                // It has closed its end (not merely finished sending, which reads as the end of its requests): nobody
                // is waiting for an answer, so whatever it asked and has not been carried out is not carried out.
                Drop(client, hangUp: false);
                continue;
            }

            if (returned != 0)
            {
                Receive(client, nowNs);
            }

            if (client.Descriptor >= 0)
            {
                Answer(client, target, nowNs);
            }

            if (client.Descriptor >= 0 && nowNs - client.LastHeardNs >= IdleTimeoutNs)
            {
                Drop(client, hangUp: true);
            }
        }

        if (ready > 0 && (descriptors[0].Returned & Libc.PollIn) != 0)
        {
            Accept(target, nowNs);
        }
    }

    private void Accept(IControlTarget target, long nowNs)
    {
        for (var accepted = 0; accepted < MaxClients; accepted++)
        {
            var descriptor = Libc.Accept(_listen, null, null, Libc.SocketNonBlocking | Libc.SocketCloseOnExec);
            if (descriptor < 0)
            {
                return;
            }

            // A client that gave up before the game looked (nvhdr ctl waits two seconds, and a game that is loading
            // may present nothing for longer) has told its user that nothing happened. Its request, still in the
            // socket, must not be carried out now.
            var arrived = new PollDescriptor { Descriptor = descriptor, Events = Libc.PollIn };
            _ = Libc.Poll(&arrived, 1, 0);
            if ((arrived.Returned & Libc.PollHangUp) != 0)
            {
                _ = Libc.Close(descriptor);
                continue;
            }

            Client? free = null;
            foreach (var client in _clients)
            {
                if (client.Descriptor < 0)
                {
                    free = client;
                    break;
                }
            }

            if (free is null)
            {
                _ = Send(descriptor, Busy);
                Shut(descriptor, hangUp: true);
                continue;
            }

            free.Descriptor = descriptor;
            free.LastHeardNs = nowNs;
            free.PeerClosed = false;
            free.Buffer.Clear();

            // A client connects and asks in one go, so its request is nearly always here already: answering it now
            // and not at the next present is a frame less to wait.
            if (arrived.Returned != 0)
            {
                Receive(free, nowNs);
                if (free.Descriptor >= 0)
                {
                    Answer(free, target, nowNs);
                }
            }
        }
    }

    private static void Receive(Client client, long nowNs)
    {
        var free = client.Buffer.Free();
        if (free.IsEmpty)
        {
            // Full of requests that are waiting for their turn: what the client sent after them waits in the socket.
            return;
        }

        nint received;
        fixed (byte* to = free)
        {
            received = Libc.Receive(client.Descriptor, to, (nuint)free.Length, Libc.DoNotWait);
        }

        if (received > 0)
        {
            client.Buffer.Filled((int)received);
            client.LastHeardNs = nowNs;
        }
        else if (received == 0)
        {
            client.PeerClosed = true;
        }
        else if (Marshal.GetLastPInvokeError() is not (Libc.TryAgain or Libc.Interrupted))
        {
            Drop(client, hangUp: true);
        }
    }

    private void Answer(Client client, IControlTarget target, long nowNs)
    {
        for (var answered = 0; answered < MaxRequestsPerPoll; answered++)
        {
            switch (ControlProtocol.Next(client.Buffer, target, _response))
            {
                case ControlStep.Answered:
                    // A client whose requests are still being worked through is not a silent one.
                    client.LastHeardNs = nowNs;

                    // All of it at once or not at all: a client that does not read what it asked for is not waited for.
                    if (!Send(client.Descriptor, _response.Bytes))
                    {
                        Drop(client, hangUp: true);
                        return;
                    }

                    break;

                case ControlStep.LineTooLong:
                    _ = Send(client.Descriptor, _response.Bytes);
                    Drop(client, hangUp: true);
                    return;

                default:
                    if (client.PeerClosed)
                    {
                        // It has said all it will; half a line, if that is what is left, is nothing to carry out.
                        Drop(client, hangUp: true);
                    }

                    return;
            }
        }
    }

    private static bool Send(int descriptor, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* from = bytes)
        {
            return Libc.Send(descriptor, from, (nuint)bytes.Length, Libc.DoNotWait | Libc.NoSignal) == bytes.Length;
        }
    }

    /// <summary>
    /// Closes a client. With <paramref name="hangUp"/> the client is told so first: closing alone tells it nothing
    /// for as long as another process holds a copy of the descriptor, and a program the game is starting at that
    /// moment holds one until it has started. Never in the child of a fork, where the connection is the parent's
    /// and hanging up would end it for the parent too.
    /// </summary>
    private static void Drop(Client client, bool hangUp)
    {
        if (client.Descriptor >= 0)
        {
            Shut(client.Descriptor, hangUp);
            client.Descriptor = -1;
        }
    }

    private static void Shut(int descriptor, bool hangUp)
    {
        if (hangUp)
        {
            _ = Libc.Shutdown(descriptor, Libc.ShutdownBoth);
        }

        _ = Libc.Close(descriptor);
    }

    private static byte* MakeForkMark()
    {
        var page = (byte*)Libc.Map(null, ForkMarkBytes, Libc.ProtectionReadWrite, Libc.MapPrivate | Libc.MapAnonymous, -1, 0);
        if (page == (byte*)-1)
        {
            return null;
        }

        if (Libc.Advise(page, ForkMarkBytes, Libc.AdviseWipeOnFork) != 0)
        {
            _ = Libc.Unmap(page, ForkMarkBytes);
            return null;
        }

        *page = 1;
        return page;
    }

    private static byte[] NullTerminated(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    private static string LastError()
    {
        var number = Marshal.GetLastPInvokeError();
        return string.Create(CultureInfo.InvariantCulture, $"{Marshal.GetPInvokeErrorMessage(number)} (errno {number})");
    }

    private sealed class Client
    {
        public int Descriptor = -1;
        public long LastHeardNs;

        /// <summary>The client has shut its side: what is in the buffer is the last of it.</summary>
        public bool PeerClosed;

        public ControlLineBuffer Buffer { get; } = new();
    }

    /// <summary><c>struct sockaddr_un</c>: the family, then the path with its terminating zero.</summary>
    internal static class SocketAddress
    {
        public const int PathOffset = 2;
        public const int PathBytes = 108;
        public const int Bytes = PathOffset + PathBytes;
    }

    /// <summary><c>struct pollfd</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short Returned;
    }

    /// <summary>The C library, with Linux's numbers (the same on x86-64 and arm64).</summary>
    private static partial class Libc
    {
        public const int AddressFamilyUnix = 1;
        public const int SocketStream = 1;
        public const int SocketNonBlocking = 0x800;
        public const int SocketCloseOnExec = 0x80000;
        public const int DoNotWait = 0x40;
        public const int NoSignal = 0x4000;
        public const short PollIn = 1;
        public const short PollHangUp = 0x10;
        public const int ShutdownBoth = 2;
        public const int Interrupted = 4;
        public const int TryAgain = 11;
        public const int FileExists = 17;
        public const int ConnectionRefused = 111;
        public const int NoSuchFile = 2;
        public const uint OwnerOnlyDirectory = 0x1C0; // 0700
        public const uint OwnerOnlyFile = 0x180; // 0600
        public const int ProtectionReadWrite = 3;
        public const int MapPrivate = 2;
        public const int MapAnonymous = 0x20;
        public const int AdviseWipeOnFork = 18;

        [LibraryImport("libc", EntryPoint = "getpid")]
        public static partial int GetPid();

        [LibraryImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        public static partial int MakeDirectory(byte* path, uint mode);

        [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
        public static partial int Socket(int family, int type, int protocol);

        [LibraryImport("libc", EntryPoint = "bind", SetLastError = true)]
        public static partial int Bind(int descriptor, byte* address, uint length);

        [LibraryImport("libc", EntryPoint = "listen", SetLastError = true)]
        public static partial int Listen(int descriptor, int backlog);

        [LibraryImport("libc", EntryPoint = "connect", SetLastError = true)]
        public static partial int Connect(int descriptor, byte* address, uint length);

        [LibraryImport("libc", EntryPoint = "accept4", SetLastError = true)]
        public static partial int Accept(int descriptor, void* address, void* length, int flags);

        [LibraryImport("libc", EntryPoint = "poll")]
        public static partial int Poll(PollDescriptor* descriptors, nuint count, int timeoutMs);

        [LibraryImport("libc", EntryPoint = "recv", SetLastError = true)]
        public static partial nint Receive(int descriptor, byte* buffer, nuint length, int flags);

        [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
        public static partial nint Send(int descriptor, byte* buffer, nuint length, int flags);

        [LibraryImport("libc", EntryPoint = "shutdown")]
        public static partial int Shutdown(int descriptor, int how);

        [LibraryImport("libc", EntryPoint = "close")]
        public static partial int Close(int descriptor);

        [LibraryImport("libc", EntryPoint = "unlink")]
        public static partial int Unlink(byte* path);

        [LibraryImport("libc", EntryPoint = "rename", SetLastError = true)]
        public static partial int Rename(byte* from, byte* to);

        [LibraryImport("libc", EntryPoint = "fchmod")]
        public static partial int ChangeMode(int descriptor, uint mode);

        [LibraryImport("libc", EntryPoint = "chmod", SetLastError = true)]
        public static partial int ChangeMode(byte* path, uint mode);

        [LibraryImport("libc", EntryPoint = "mmap")]
        public static partial void* Map(void* address, nuint length, int protection, int flags, int descriptor, nint offset);

        [LibraryImport("libc", EntryPoint = "madvise")]
        public static partial int Advise(void* address, nuint length, int advice);

        [LibraryImport("libc", EntryPoint = "munmap")]
        public static partial int Unmap(void* address, nuint length);
    }
}
