using System.Globalization;
using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Core.Diagnostics;

/// <summary>What the layer's log says it did with one swapchain.</summary>
/// <param name="ProcessId">The game's process.</param>
/// <param name="Game">The executable's name as the layer logged it; "?" when the process's first line is no longer in the log.</param>
/// <param name="Request">What the game asked for: size, format and colour space, as logged.</param>
/// <param name="Refusal"><see cref="ConversionRefusal.None"/> when the swapchain was converted; null for a reason code this version does not know.</param>
/// <param name="Code">The reason code as written ("none" for a converted swapchain).</param>
public sealed record LoggedDecision(int ProcessId, string Game, string Request, ConversionRefusal? Refusal, string Code);

/// <summary>
/// Reading the layer's log back: what <c>nvhdr doctor</c> says about the game that ran last. The layer writes one line
/// when a process loads it and one for each swapchain decision that differs from the one before; this reads those two
/// kinds and nothing else.
/// </summary>
public static class LayerLogReport
{
    /// <summary>The log's file name, in the state directory.</summary>
    public const string LogFileName = "layer.log";

    private const string Prefix = "nvhdr[";
    private const string Started = " nv-hdr-vk ";
    private const string Converted = " converted to HDR10";
    private const string LeftAlone = " left as it is, reason=";

    /// <summary>
    /// The decisions of the process that logged the last one, each different one once, in the order they were made.
    /// Empty for a log without any (no game has made a swapchain through the layer, or there is no log).
    /// </summary>
    public static IReadOnlyList<LoggedDecision> LastGame(string? logText)
    {
        if (string.IsNullOrEmpty(logText))
        {
            return [];
        }

        var games = new Dictionary<int, string>();
        var decisions = new List<LoggedDecision>();
        foreach (var raw in logText.Split('\n'))
        {
            var line = raw.AsSpan().TrimEnd('\r');
            if (!line.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var close = line.IndexOf(']');
            if (close < 0 || !int.TryParse(line[Prefix.Length..close], NumberStyles.None, CultureInfo.InvariantCulture, out var process))
            {
                continue;
            }

            var started = line.IndexOf(Started, StringComparison.Ordinal);
            var swapchain = line.IndexOf(" swapchain ", StringComparison.Ordinal);
            if (started >= 0 && swapchain < 0)
            {
                // "nv-hdr-vk 0.1.0 in game.exe (steam:570), 2026-12-03 02:18:47 UTC"
                var rest = line[(started + Started.Length)..];
                var name = rest.IndexOf(" in ", StringComparison.Ordinal);
                var end = rest.LastIndexOf(" (", StringComparison.Ordinal);
                if (name >= 0 && end > name + 4)
                {
                    games[process] = rest[(name + 4)..end].ToString();
                }

                continue;
            }

            if (swapchain < 0)
            {
                continue;
            }

            // "device 1 swapchain 2: 1600x900 B8G8R8A8Srgb SrgbNonLinear converted to HDR10 (...)"
            // "device 1 swapchain 2: 1600x900 ... left as it is, reason=no-hdr-format: The surface ..."
            var colon = line[swapchain..].IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
            {
                continue;
            }

            var said = line[(swapchain + colon + 2)..];
            var converted = said.IndexOf(Converted, StringComparison.Ordinal);
            var left = said.IndexOf(LeftAlone, StringComparison.Ordinal);
            if (left >= 0)
            {
                var code = said[(left + LeftAlone.Length)..];
                var end = code.IndexOfAny(':', ' ');
                var text = (end < 0 ? code : code[..end]).ToString();
                decisions.Add(new LoggedDecision(process, "?", said[..left].ToString(), ConversionRefusals.FromCode(text), text));
            }
            else if (converted >= 0)
            {
                decisions.Add(new LoggedDecision(process, "?", said[..converted].ToString(), ConversionRefusal.None, ConversionRefusal.None.Code()));
            }
        }

        if (decisions.Count == 0)
        {
            return [];
        }

        var last = decisions[^1].ProcessId;
        var game = games.GetValueOrDefault(last, "?");
        var result = new List<LoggedDecision>();
        foreach (var decision in decisions)
        {
            if (decision.ProcessId != last)
            {
                continue;
            }

            var named = decision with { Game = game };
            if (!result.Contains(named))
            {
                result.Add(named);
            }
        }

        return result;
    }
}
