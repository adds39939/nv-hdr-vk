namespace NvHdrVk.Core.Settings;

/// <summary>
/// How a running game is recognised when its profile is looked up: by the file name of its executable and, when Steam
/// launched it, by its app id.
/// </summary>
public readonly record struct GameIdentity(string? ExecutableName, string? SteamAppId)
{
    /// <summary>The prefix of a profile keyed by Steam app id: <c>steam:1091500</c>.</summary>
    public const string SteamPrefix = "steam:";

    /// <summary>No game: only the global settings apply.</summary>
    public static GameIdentity None => default;

    /// <summary>The profile key for the Steam app id, or null when there is none.</summary>
    public string? SteamKey => SteamAppId is null ? null : SteamPrefix + SteamAppId;

    /// <summary>
    /// From the path a process was started as and its environment. The path may be a Windows one (a game under Wine is
    /// started as <c>Z:\games\Game.exe</c>), so both separators end a directory. Steam sets <c>SteamAppId</c> (and
    /// <c>SteamGameId</c>) for what it launches; 0 means "not a Steam game".
    /// </summary>
    public static GameIdentity From(string? executablePath, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        string? name = null;
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var cut = executablePath.LastIndexOfAny(['/', '\\']);
            name = cut >= 0 ? executablePath[(cut + 1)..] : executablePath;
            name = name.Length == 0 ? null : name;
        }

        return new GameIdentity(name, AppId(environment("SteamAppId")) ?? AppId(environment("SteamGameId")));
    }

    /// <summary>
    /// The path a process is to be known by: the file it runs, unless that is Wine's loader. Every Windows game
    /// under Wine or Proton runs <c>wine-preloader</c> or <c>wine64-preloader</c> (or <c>wine</c>, <c>wine64</c>),
    /// which names no game. Wine rewrites the process's arguments so that the first is the program as Windows
    /// knows it (<c>Z:\games\Game.exe</c>, <c>C:\Program Files\Game\Game.exe</c>); that is the path then.
    /// <para>
    /// <paramref name="commandLine"/> is <c>/proc/self/cmdline</c> as it is: arguments each ended by a zero byte,
    /// and after Wine's rewriting more zero bytes behind them. An argument that is itself Wine's loader (a Wine
    /// that left them alone) is passed over.
    /// </para>
    /// </summary>
    public static string? ProcessPath(string? executablePath, ReadOnlySpan<byte> commandLine)
    {
        if (!IsWineLoader(executablePath))
        {
            return executablePath;
        }

        while (!commandLine.IsEmpty)
        {
            var end = commandLine.IndexOf((byte)0);
            var argument = end < 0 ? commandLine : commandLine[..end];
            commandLine = end < 0 ? default : commandLine[(end + 1)..];
            if (argument.IsEmpty)
            {
                continue;
            }

            var text = System.Text.Encoding.UTF8.GetString(argument);
            if (!string.IsNullOrWhiteSpace(text) && !IsWineLoader(text))
            {
                return text;
            }
        }

        return executablePath;
    }

    private static bool IsWineLoader(string? path)
    {
        if (path is null)
        {
            return false;
        }

        var name = path.AsSpan(path.LastIndexOfAny(['/', '\\']) + 1);
        return name is "wine-preloader" or "wine64-preloader" or "wine" or "wine64";
    }

    private static string? AppId(string? text)
    {
        text = text?.Trim();
        return ulong.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id != 0
            ? text
            : null;
    }
}
