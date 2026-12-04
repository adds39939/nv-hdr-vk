using System.Text;
using System.Text.Unicode;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Control;

/// <summary>
/// The control channel's line protocol (docs/control-protocol.md): one request to a line, answered by data lines that
/// begin with a space and one final line, <c>ok</c> or <c>error</c>. Settings are named and valued exactly as
/// <see cref="SettingsKeys"/> names and values them, so <c>nvhdr ctl set</c> takes what <c>nvhdr settings set</c> takes.
/// <para>
/// This is the part with no socket in it: bytes of one line in, bytes of the answer out.
/// </para>
/// </summary>
public static class ControlProtocol
{
    /// <summary>What <c>ping</c> answers with. Raised when a request changes its meaning; new requests do not raise it.</summary>
    public const int Version = 1;

    /// <summary>The most bytes a request line may have, its line feed included.</summary>
    public const int MaxLineBytes = 1024;

    private const string Requests = "ping, status, get, set, unset, toggle, save, menu, dump-frame";

    /// <summary>
    /// Carries out one request and writes its answer, which always ends with exactly one final line: whatever the
    /// line holds, and whatever <paramref name="target"/> does, nothing is thrown.
    /// </summary>
    /// <param name="line">The request without its line ending.</param>
    /// <param name="target">What the request acts on.</param>
    /// <param name="response">Where the answer is added.</param>
    public static void Handle(ReadOnlySpan<byte> line, IControlTarget target, ControlResponse response)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(response);
        var start = response.Length;
        try
        {
            Dispatch(line, target, response);
        }
#pragma warning disable CA1031 // This runs inside a game's present: a request that goes wrong is answered, never thrown.
        catch (Exception e)
#pragma warning restore CA1031
        {
            response.Truncate(start);
            response.Error($"internal error: {e.GetType().Name}");
        }
    }

    /// <summary>
    /// Takes the next request out of a client's buffer, if a whole one is there, and puts its answer, alone, in
    /// <paramref name="response"/>. A buffer that is full and holds no line end is a line longer than a line may be:
    /// the answer says so, and the client is to be closed, since where its next request begins is unknown.
    /// </summary>
    internal static ControlStep Next(ControlLineBuffer buffer, IControlTarget target, ControlResponse response)
    {
        if (buffer.TryRead(out var line))
        {
            response.Clear();
            Handle(line, target, response);
            return ControlStep.Answered;
        }

        if (!buffer.IsFull)
        {
            return ControlStep.Incomplete;
        }

        response.Clear();
        response.Error("line too long");
        return ControlStep.LineTooLong;
    }

    private static void Dispatch(ReadOnlySpan<byte> line, IControlTarget target, ControlResponse response)
    {
        line = line.Trim((byte)' ');
        if (line.IsEmpty)
        {
            response.Error("empty request");
            return;
        }

        if (line.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0 || line.Contains((byte)0x7F))
        {
            response.Error("control characters in the request");
            return;
        }

        if (!Utf8.IsValid(line))
        {
            response.Error("the request is not UTF-8");
            return;
        }

        var text = Encoding.UTF8.GetString(line);
        Split(text, out var verb, out var rest);
        switch (verb)
        {
            case "ping":
                if (NoArgument(verb, rest, response))
                {
                    response.Ok(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"nv-hdr-vk {Version}"));
                }

                break;

            case "status":
                if (NoArgument(verb, rest, response))
                {
                    var lines = new List<string>();
                    target.Status(lines);
                    foreach (var status in lines)
                    {
                        response.Data(status);
                    }

                    response.Ok();
                }

                break;

            case "get":
                Get(rest, target, response);
                break;

            case "set":
                {
                    Split(rest, out var key, out var value);
                    if (key.Length == 0 || value.Length == 0)
                    {
                        response.Error("set needs a setting and a value");
                    }
                    else
                    {
                        response.Finish(target.Set(key, value));
                    }

                    break;
                }

            case "unset":
                if (OneWordAtMost(verb, rest, response))
                {
                    response.Finish(target.Unset(rest.Length == 0 ? null : rest));
                }

                break;

            case "toggle":
                if (NoArgument(verb, rest, response))
                {
                    response.Finish(target.Toggle());
                }

                break;

            case "save":
                if (rest.Length == 0 || rest == "game")
                {
                    response.Finish(target.Save(game: rest.Length != 0));
                }
                else
                {
                    response.Error("save takes 'game' or nothing");
                }

                break;

            case "menu":
                if (rest.Length == 0 || rest is "open" or "close")
                {
                    response.Finish(target.Menu(rest.Length == 0 ? null : rest));
                }
                else
                {
                    response.Error("menu takes 'open', 'close' or nothing");
                }

                break;

            case "dump-frame":
                // The game's working directory is its own: a relative path would land where nobody looks for it.
                if (rest.Length != 0 && rest[0] != '/')
                {
                    response.Error("dump-frame takes an absolute path prefix, or nothing");
                }
                else
                {
                    response.Finish(target.DumpFrame(rest.Length == 0 ? null : rest));
                }

                break;

            default:
                response.Error($"unknown request '{(verb.Length > 32 ? verb[..32] + "..." : verb)}': expected {Requests}");
                break;
        }
    }

    private static void Get(string rest, IControlTarget target, ControlResponse response)
    {
        if (!OneWordAtMost("get", rest, response))
        {
            return;
        }

        var settings = target.Current;
        if (rest.Length == 0)
        {
            foreach (var name in SettingsKeys.Names)
            {
                response.Data($"{name}={SettingsKeys.Read(settings, name)}");
            }

            response.Ok();
        }
        else if (SettingsKeys.Read(settings, rest) is { } value)
        {
            response.Ok(value);
        }
        else
        {
            response.Error(SettingsKeys.NoSuchSetting(rest));
        }
    }

    /// <summary>The first word, and what follows the spaces after it (which may itself hold spaces).</summary>
    private static void Split(string text, out string word, out string rest)
    {
        var space = text.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            word = text;
            rest = "";
        }
        else
        {
            word = text[..space];
            rest = text[space..].TrimStart(' ');
        }
    }

    private static bool NoArgument(string verb, string rest, ControlResponse response)
    {
        if (rest.Length == 0)
        {
            return true;
        }

        response.Error($"{verb} takes no argument");
        return false;
    }

    private static bool OneWordAtMost(string verb, string rest, ControlResponse response)
    {
        if (!rest.Contains(' ', StringComparison.Ordinal))
        {
            return true;
        }

        response.Error($"{verb} takes one setting's name, or nothing");
        return false;
    }
}

/// <summary>What <see cref="ControlProtocol.Next"/> found in a client's buffer.</summary>
internal enum ControlStep
{
    /// <summary>No whole line yet: more bytes are needed.</summary>
    Incomplete = 0,

    /// <summary>A request was carried out; its answer is to be sent.</summary>
    Answered = 1,

    /// <summary>The line is longer than a line may be; the answer is to be sent and the client closed.</summary>
    LineTooLong = 2,
}
