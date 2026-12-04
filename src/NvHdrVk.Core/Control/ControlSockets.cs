using System.Globalization;
using System.Net.Sockets;

namespace NvHdrVk.Core.Control;

/// <summary>A game found by its control socket, and what it said when asked for its status.</summary>
/// <param name="ProcessId">The process the socket is named after.</param>
/// <param name="SocketPath">The socket's file.</param>
/// <param name="Status">The answer to <c>status</c>, or why there is none. Never <see cref="ControlOutcome.NoGame"/>: those are not listed.</param>
public sealed record RunningGame(int ProcessId, string SocketPath, ControlReply Status);

/// <summary>
/// Where control sockets are and which of them have a game behind them: one file to a process,
/// <c>&lt;state directory&gt;/nv-hdr-vk/control/&lt;process id&gt;.sock</c> (see <c>SettingsPaths.ControlDirectory</c> for why there).
/// </summary>
public static class ControlSockets
{
    public const string Extension = ".sock";

    /// <summary>
    /// How the name begins that a socket's file has for the moment in which it is asked, under a name nothing can
    /// replace it under, whether anybody listens. The mover's own process id follows, so that two movers at the
    /// same moment do not take each other's file for their own. Not a name <see cref="Find"/> takes for a socket.
    /// </summary>
    internal const string AsideExtension = ".old";

    /// <summary>The name a mover with this process id moves a socket's file aside to.</summary>
    internal static string AsideFor(string path, int moverProcessId) =>
        Path.ChangeExtension(path, string.Create(CultureInfo.InvariantCulture, $"{AsideExtension}{moverProcessId}"));

    /// <summary>How many games are asked at the same moment; more are asked in rounds of this many.</summary>
    private const int AskedAtOnce = 16;

    /// <summary>The socket of the process <paramref name="processId"/> in <paramref name="directory"/>.</summary>
    public static string PathFor(string directory, int processId)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return Path.Combine(directory, processId.ToString(CultureInfo.InvariantCulture) + Extension);
    }

    /// <summary>
    /// The socket files in <paramref name="directory"/>, by process id, whether or not anything listens on them. A
    /// directory that is not there, or cannot be read, has none.
    /// </summary>
    public static IReadOnlyList<(int ProcessId, string Path)> Find(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var found = new List<(int ProcessId, string Path)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*" + Extension))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) && processId > 0)
                {
                    found.Add((processId, path));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nothing can be said about what is in it.
        }

        found.Sort(static (a, b) => a.ProcessId.CompareTo(b.ProcessId));
        return found;
    }

    /// <summary>
    /// The games that are running with a control socket in <paramref name="directory"/>, each asked for its status
    /// and given <paramref name="timeout"/> to answer. A socket nothing listens on is what a game that ended without
    /// tidying up left behind: it is removed and not listed.
    /// </summary>
    public static IReadOnlyList<RunningGame> Running(string directory, TimeSpan timeout)
    {
        // All at once: a game that does not answer (it is loading, or paused) takes the whole of the time it is
        // given, and several of them one after another would take several times what the caller was told.
        var found = Find(directory);
        var statuses = new ControlReply[found.Count];
        for (var start = 0; start < found.Count; start += AskedAtOnce)
        {
            var end = Math.Min(found.Count, start + AskedAtOnce);
            var threads = new Thread?[end - start];
            for (var i = start; i < end; i++)
            {
                var index = i;
                if (i == end - 1)
                {
                    // The last of them (and the only one, most days) on this thread.
                    statuses[index] = ControlClient.Request(found[index].Path, "status", timeout);
                    break;
                }

                threads[i - start] = new Thread(() => statuses[index] = ControlClient.Request(found[index].Path, "status", timeout)) { IsBackground = true, Name = "nvhdr: asking a game" };
                threads[i - start]!.Start();
            }

            foreach (var thread in threads)
            {
                thread?.Join();
            }
        }

        var games = new List<RunningGame>();
        for (var i = 0; i < found.Count; i++)
        {
            if (statuses[i].Outcome == ControlOutcome.NoGame)
            {
                RemoveStale(found[i].Path);
            }
            else
            {
                games.Add(new RunningGame(found[i].ProcessId, found[i].Path, statuses[i]));
            }
        }

        return games;
    }

    /// <summary>
    /// Removes a socket file that was found to have nothing listening on it. Best effort: a stale file is in nobody's
    /// way.
    /// <para>
    /// Between that finding and this removal a new process with the same id may have put its own socket under the
    /// name (a launcher that loads Vulkan and then becomes the game keeps its id). So the file is first moved aside,
    /// which takes whatever has the name at that instant and no later, and asked once more under a name nothing can
    /// replace it under. A socket that listens after all is put back.
    /// </para>
    /// </summary>
    /// <returns>True when the file is gone; false when a game was behind it after all, or it could not be removed.</returns>
    public static bool RemoveStale(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var aside = AsideFor(path, Environment.ProcessId);
        try
        {
            File.Move(path, aside, overwrite: true);
        }
        catch (FileNotFoundException)
        {
            // Somebody else cleared it away first.
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            if (Refuses(aside))
            {
                File.Delete(aside);
                return true;
            }

            // A game is behind it after all. (Should a starting game's own sweep have given it its name back in
            // this instant, there is nothing left to move, and nothing to do.)
            File.Move(aside, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    /// <summary>True when nothing listens behind the file: the one finding that makes it stale.</summary>
    private static bool Refuses(string path)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { Blocking = false };
            socket.Connect(new UnixDomainSocketEndPoint(path));
            ControlClient.HangUp(socket); // a game is there: this look at it is over, and it is to know at once
            return false;
        }
        catch (SocketException e)
        {
            return e.SocketErrorCode == SocketError.ConnectionRefused;
        }
        catch (Exception e) when (e is ArgumentException or ObjectDisposedException)
        {
            return false;
        }
    }
}
