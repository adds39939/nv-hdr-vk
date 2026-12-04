using System.Diagnostics;
using System.Globalization;
using System.Text;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr ctl</c>: talk to a game that is running with the layer, over its control socket
/// (docs/control-protocol.md). What <c>set</c> changes lasts for that run of the game; <c>save</c> writes it to the
/// settings file, as <c>nvhdr settings set</c> would have.
/// </summary>
internal static class CtlCommand
{
    public const string CommandName = "ctl";

    /// <summary><c>--game</c> takes no value here: it says that <c>save</c> is for the running game's profile.</summary>
    public static readonly string[] Switches = ["game"];

    private const string Actions = "list, status, get, set, unset, toggle, save, menu or dump-frame";

    /// <summary>The least a question to the game is given, however little of the caller's time is left.</summary>
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(50);

    public static int Run(Arguments args, CliHost host)
    {
        var action = args.Required($"what to ask the running game: {Actions}");
        if (action == "list")
        {
            args.EnsureAllConsumed();
            return List(host);
        }

        // Everything about the command line is settled before a game is spoken to.
        var printText = false;
        string request;
        switch (action)
        {
            case "status":
                request = "status";
                break;

            case "get":
                {
                    var name = args.Next();
                    if (name is not null && SettingsKeys.Accepts(name) is null)
                    {
                        throw new UsageException(SettingsKeys.NoSuchSetting(name));
                    }

                    request = name is null ? "get" : $"get {name}";
                    printText = name is not null;
                    break;
                }

            case "set":
                {
                    var name = args.Required("the setting's name");
                    var value = args.Required($"a value for {name}");

                    // The game checks again; checked here first, a mistake is answered as 'nvhdr settings set' answers it.
                    if (SettingsKeys.TrySetLive(new HdrOverrides(), name, value) is { } problem)
                    {
                        throw new UsageException(problem);
                    }

                    request = $"set {name} {value.Trim()}";
                    break;
                }

            case "unset":
                {
                    var name = args.Next();
                    if (name is not null && SettingsKeys.TryUnsetLive(new HdrOverrides(), name) is { } problem)
                    {
                        throw new UsageException(problem);
                    }

                    request = name is null ? "unset" : $"unset {name}";
                    break;
                }

            case "toggle":
                request = "toggle";
                printText = true;
                break;

            case "save":
                request = args.Switch("game") ? "save game" : "save";
                printText = true;
                break;

            case "menu":
                {
                    var what = args.Next();
                    if (what is not (null or "open" or "close"))
                    {
                        throw new UsageException($"ctl menu takes 'open', 'close' or nothing, not '{what}'.");
                    }

                    request = what is null ? "menu" : $"menu {what}";
                    printText = true;
                    break;
                }

            case "dump-frame":
                {
                    // The game's working directory is not this one: the game is told the whole path.
                    var prefix = args.Next();
                    request = prefix is null ? "dump-frame" : $"dump-frame {Path.GetFullPath(prefix)}";
                    printText = true;
                    break;
                }

            default:
                throw new UsageException($"Unknown ctl action '{action}': expected {Actions}.");
        }

        var processId = ProcessId(args);
        args.EnsureAllConsumed();
        if (Encoding.UTF8.GetByteCount(request) >= ControlProtocol.MaxLineBytes || request.AsSpan().ContainsAnyInRange('\0', '\u001F'))
        {
            throw new UsageException($"That does not fit in one request: a line of at most {ControlProtocol.MaxLineBytes - 1} bytes.");
        }

        if (host.Paths.ControlDirectory is not { } directory)
        {
            return NoControlDirectory(host);
        }

        if (Select(directory, processId, host, out var game) is { } exit)
        {
            return exit;
        }

        var reply = ControlClient.Request(game.Path, request, host.ControlTimeout);
        switch (reply.Outcome)
        {
            case ControlOutcome.Answered when reply.Succeeded && action == "dump-frame":
                return AwaitFrame(host, game.Path, reply.Text);

            case ControlOutcome.Answered when reply.Succeeded:
                foreach (var line in reply.Lines)
                {
                    host.Out.WriteLine(line);
                }

                if (printText && (reply.Text.Length > 0 || action == "get"))
                {
                    host.Out.WriteLine(reply.Text);
                }

                return CommandDispatcher.ExitOk;

            case ControlOutcome.Answered:
                host.Error.WriteLine($"nvhdr: {reply.Text}");
                return CommandDispatcher.ExitCheckFailed;

            case ControlOutcome.NoGame:
                host.Error.WriteLine(ControlSockets.RemoveStale(game.Path)
                    ? string.Create(CultureInfo.InvariantCulture, $"nvhdr: no game listens as process {game.ProcessId} any more; the socket it left behind was removed.")
                    : string.Create(CultureInfo.InvariantCulture, $"nvhdr: no game listened as process {game.ProcessId} a moment ago, and its socket is still there: a game may just have started under that number. Try again."));
                return CommandDispatcher.ExitCheckFailed;

            case ControlOutcome.NoAnswer:
                host.Error.WriteLine(NotAnswering(game.ProcessId, host));
                return CommandDispatcher.ExitCheckFailed;

            default:
                host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvhdr: process {game.ProcessId}: {reply.Text}"));
                return CommandDispatcher.ExitCheckFailed;
        }
    }

    /// <summary>
    /// The game has taken the request and writes the frame with the next present it converts, which is after it
    /// answered. It is asked how that went until it says which files there are, or that there are none.
    /// </summary>
    private static int AwaitFrame(CliHost host, string socket, string prefix)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            // What is left of the time, and not the whole of it again for each question.
            var left = host.ControlTimeout - Stopwatch.GetElapsedTime(started);
            var status = ControlClient.Request(socket, "status", left > MinimumWait ? left : MinimumWait);
            if (status.Outcome != ControlOutcome.Answered || !status.Succeeded)
            {
                break;
            }

            foreach (var line in status.Lines)
            {
                if (line.StartsWith("dump_failure=", StringComparison.Ordinal))
                {
                    host.Error.WriteLine($"nvhdr: the frame was not written: {line["dump_failure=".Length..]}");
                    return CommandDispatcher.ExitCheckFailed;
                }

                if (line.StartsWith("dump=", StringComparison.Ordinal) && line.AsSpan("dump=".Length).StartsWith(prefix, StringComparison.Ordinal))
                {
                    // The HDR10 picture; the game's own, as it stored it, is beside it (.rgba or .bgra; .rgb10 or .bgr10).
                    var picture = $"{line["dump=".Length..]}.r10";
                    if (!File.Exists(picture))
                    {
                        // A game in a container writes where the container lets it, which need not be here.
                        host.Error.WriteLine($"nvhdr: the game says it wrote {picture}, and there is no such file here. A game in a container (the Steam Runtime, Flatpak) may not see that directory as this terminal does: name a place under the home directory, or none.");
                        return CommandDispatcher.ExitCheckFailed;
                    }

                    host.Out.WriteLine(picture);
                    return CommandDispatcher.ExitOk;
                }
            }

            Thread.Sleep(10);
        }
        while (Stopwatch.GetElapsedTime(started) < host.ControlTimeout);

        host.Error.WriteLine($"nvhdr: the game has not written the frame yet (it does so with its next frame, and one that is loading, paused or minimised has none); it goes to {prefix}* when it does.");
        return CommandDispatcher.ExitCheckFailed;
    }

    private static int List(CliHost host)
    {
        if (host.Paths.ControlDirectory is not { } directory)
        {
            return NoControlDirectory(host);
        }

        var games = ControlSockets.Running(directory, host.ControlTimeout);
        if (games.Count == 0)
        {
            host.Error.WriteLine(NoGame(directory));
        }

        foreach (var game in games)
        {
            host.Out.WriteLine(Describe(game));
        }

        return CommandDispatcher.ExitOk;
    }

    /// <summary>
    /// The game to speak to: the one named, or the only one there is. Returns null when <paramref name="game"/> is it,
    /// otherwise the exit code, having said why.
    /// </summary>
    private static int? Select(string directory, int? processId, CliHost host, out (int ProcessId, string Path) game)
    {
        if (processId is { } named)
        {
            game = (named, ControlSockets.PathFor(directory, named));
            if (File.Exists(game.Path))
            {
                return null;
            }

            host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvhdr: process {named} is not a game running with nv-hdr-vk: there is no {game.Path}. 'nvhdr ctl list' shows the ones that are."));
            return CommandDispatcher.ExitCheckFailed;
        }

        game = default;
        var found = ControlSockets.Find(directory);
        if (found.Count == 1)
        {
            // Asked directly: if nothing is behind the socket, the request finds that out as well as a probe would.
            game = found[0];
            return null;
        }

        // Several files: which of them are games is only known by asking.
        var games = ControlSockets.Running(directory, host.ControlTimeout);
        switch (games.Count)
        {
            case 0:
                host.Error.WriteLine(NoGame(directory));
                return CommandDispatcher.ExitCheckFailed;

            case 1 when games[0].Status.Outcome == ControlOutcome.NoAnswer:
                // It has just been given its time: not twice.
                host.Error.WriteLine(NotAnswering(games[0].ProcessId, host));
                return CommandDispatcher.ExitCheckFailed;

            case 1:
                game = (games[0].ProcessId, games[0].SocketPath);
                return null;

            default:
                host.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nvhdr: {games.Count} games are running with nv-hdr-vk. Say which with --pid <n>:"));
                foreach (var running in games)
                {
                    host.Error.WriteLine("  " + Describe(running));
                }

                return CommandDispatcher.ExitUsage;
        }
    }

    /// <summary>One game on one line: its process id, then what it says of itself.</summary>
    private static string Describe(RunningGame game)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"pid={game.ProcessId}"));
        switch (game.Status.Outcome)
        {
            case ControlOutcome.Answered when game.Status.Succeeded:
                foreach (var line in game.Status.Lines)
                {
                    if (!line.StartsWith("pid=", StringComparison.Ordinal))
                    {
                        text.Append(' ').Append(line);
                    }
                }

                break;

            case ControlOutcome.NoAnswer:
                text.Append(" not answering (a game answers when it presents a frame)");
                break;

            default:
                text.Append(" no status: ").Append(game.Status.Text);
                break;
        }

        return text.ToString();
    }

    private static int? ProcessId(Arguments args)
    {
        if (args.Option("pid") is not { } text)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) && processId > 0
            ? processId
            : throw new UsageException($"'{text}' is not a process id.");
    }

    private static int NoControlDirectory(CliHost host)
    {
        host.Error.WriteLine("nvhdr: neither XDG_STATE_HOME nor HOME is set, so there is no place for a game's control socket and none to look in.");
        return CommandDispatcher.ExitCheckFailed;
    }

    private static string NoGame(string directory) => $"nvhdr: no game is running with nv-hdr-vk (no control socket in {directory}).";

    private static string NotAnswering(int processId, CliHost host) => string.Create(
        CultureInfo.InvariantCulture,
        $"nvhdr: process {processId} did not answer within {host.ControlTimeout.TotalSeconds:0.###} s. A game answers when it presents a frame: one that is loading, paused or minimised may not.");
}
