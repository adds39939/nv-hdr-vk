using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace NvHdrVk.Core.Control;

/// <summary>What became of a request sent to a game.</summary>
public enum ControlOutcome
{
    /// <summary>The game answered: <see cref="ControlReply.Succeeded"/> says whether with <c>ok</c> or <c>error</c>.</summary>
    Answered = 0,

    /// <summary>Nothing listens on the socket: the process that made it is gone, and the file is stale.</summary>
    NoGame = 1,

    /// <summary>The game is there and did not answer in time. It answers from its presents: one that is loading, paused or minimised may present none.</summary>
    NoAnswer = 2,

    /// <summary>Something else went wrong; <see cref="ControlReply.Text"/> says what.</summary>
    Failed = 3,
}

/// <summary>A game's answer to one request, or why there is none.</summary>
public sealed class ControlReply
{
    internal ControlReply(ControlOutcome outcome, bool succeeded, string text, IReadOnlyList<string> lines)
    {
        Outcome = outcome;
        Succeeded = succeeded;
        Text = text;
        Lines = lines;
    }

    public ControlOutcome Outcome { get; }

    /// <summary>True when the game answered <c>ok</c>.</summary>
    public bool Succeeded { get; }

    /// <summary>What follows <c>ok</c> or <c>error</c> (empty when nothing does); for the other outcomes, what went wrong.</summary>
    public string Text { get; }

    /// <summary>The data lines, without the space each begins with.</summary>
    public IReadOnlyList<string> Lines { get; }
}

/// <summary>
/// The tool's end of the control channel: connect to a game's socket, send one request, read the answer, with a limit
/// on how long all of that may take. An ordinary program's code (<c>System.Net.Sockets</c>): nothing here runs in a
/// game.
/// </summary>
public static class ControlClient
{
    /// <summary>How long <c>nvhdr ctl</c> gives a game.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>An answer longer than this is not one.</summary>
    private const int MaxReplyBytes = 1024 * 1024;

    /// <summary>Sends <paramref name="request"/> (one line, without its line feed) to the game behind <paramref name="socketPath"/>. Never throws.</summary>
    public static ControlReply Request(string socketPath, string request, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(socketPath);
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return Exchange(socketPath, request, timeout);
        }
        catch (Exception e) when (e is SocketException or IOException or ArgumentException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException)
        {
            return Failure(ControlOutcome.Failed, e.Message);
        }
    }

    private static ControlReply Exchange(string socketPath, string request, TimeSpan timeout)
    {
        var bytes = Encoding.UTF8.GetBytes(request + "\n");
        if (bytes.Length > ControlProtocol.MaxLineBytes || request.AsSpan().ContainsAny('\n', '\r'))
        {
            return Failure(ControlOutcome.Failed, string.Create(CultureInfo.InvariantCulture, $"a request is one line of at most {ControlProtocol.MaxLineBytes - 1} bytes"));
        }

        var started = Stopwatch.GetTimestamp();
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // Connecting to a Unix socket is immediate: the game need not look for it to succeed. Unless the game has
            // not looked for so long that its queue of waiting clients is full: then the kernel says "try again", or,
            // to a socket that would wait, nothing at all. Either is a game that is there and not answering.
            using var limit = new CancellationTokenSource(timeout);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), limit.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return NoAnswer(timeout);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.OperationAborted or SocketError.WouldBlock or SocketError.TryAgain or SocketError.TimedOut)
        {
            return NoAnswer(timeout);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused || !File.Exists(socketPath))
        {
            // Refused: the file is there and nothing listens on it. No file: the game ended between the listing
            // and now.
            return Failure(ControlOutcome.NoGame, "no game is listening");
        }

        try
        {
            return Converse(socket, bytes, started, timeout);
        }
        finally
        {
            HangUp(socket);
        }
    }

    /// <summary>
    /// Says that this end is gone, and not only by closing: a game does not carry out what a client that has gone
    /// asked, and closing alone says nothing for as long as some other process holds a copy of the descriptor (a
    /// child that was started at that moment and has not yet become its program).
    /// </summary>
    internal static void HangUp(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // Not connected any more: there is nobody to tell.
        }
    }

    private static ControlReply Converse(Socket socket, byte[] bytes, long started, TimeSpan timeout)
    {
        try
        {
            socket.SendTimeout = Remaining(started, timeout);
            socket.Send(bytes);
        }
        catch (SocketException)
        {
            // A game with all its places taken says so and closes without reading: what it said is still there to
            // be read.
        }

        var reply = new List<byte>();
        var lines = new List<string>();
        var buffer = new byte[4096];
        var consumed = 0;
        while (true)
        {
            int received;
            try
            {
                socket.ReceiveTimeout = Remaining(started, timeout);
                received = socket.Receive(buffer);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut)
            {
                return NoAnswer(timeout);
            }

            if (received == 0)
            {
                return Failure(ControlOutcome.Failed, "the game closed the connection before it had answered");
            }

            reply.AddRange(buffer.AsSpan(0, received));
            if (reply.Count > MaxReplyBytes)
            {
                return Failure(ControlOutcome.Failed, "the answer does not end");
            }

            while (reply.IndexOf((byte)'\n', consumed) is var feed and >= 0)
            {
                var line = Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(reply)[consumed..feed]);
                consumed = feed + 1;
                if (line.StartsWith(' '))
                {
                    lines.Add(line[1..]);
                }
                else if (line == "ok" || line.StartsWith("ok ", StringComparison.Ordinal))
                {
                    return new ControlReply(ControlOutcome.Answered, true, line.Length > 3 ? line[3..] : "", lines);
                }
                else if (line == "error" || line.StartsWith("error ", StringComparison.Ordinal))
                {
                    return new ControlReply(ControlOutcome.Answered, false, line.Length > 6 ? line[6..] : "", lines);
                }
                else
                {
                    return Failure(ControlOutcome.Failed, "what answered does not speak the control protocol");
                }
            }

            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                return NoAnswer(timeout);
            }
        }
    }

    /// <summary>What is left of the time, in milliseconds for a socket's timeout: at least 1, since 0 there means "for ever".</summary>
    private static int Remaining(long started, TimeSpan timeout) =>
        (int)Math.Clamp((timeout - Stopwatch.GetElapsedTime(started)).TotalMilliseconds, 1, int.MaxValue);

    private static ControlReply NoAnswer(TimeSpan timeout) =>
        Failure(ControlOutcome.NoAnswer, string.Create(CultureInfo.InvariantCulture, $"no answer within {timeout.TotalSeconds:0.###} s"));

    private static ControlReply Failure(ControlOutcome outcome, string text) => new(outcome, false, text, []);
}
