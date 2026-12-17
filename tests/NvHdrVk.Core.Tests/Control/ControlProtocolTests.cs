using System.Text;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Control;

namespace NvHdrVk.Core.Tests.Control;

/// <summary>The line protocol with no socket in it: requests as bytes in, answers as bytes out, against a made-up game.</summary>
public class ControlProtocolTests
{
    private static string Ask(IControlTarget target, string request) => Ask(target, Encoding.UTF8.GetBytes(request));

    private static string Ask(IControlTarget target, ReadOnlySpan<byte> request)
    {
        var response = new ControlResponse();
        ControlProtocol.Handle(request, target, response);
        return Encoding.UTF8.GetString(response.Bytes);
    }

    /// <summary>
    /// What a client gets back for the bytes it sends, in the pieces it sends them in: each piece goes into the
    /// client's buffer as a socket's would, and every request that is complete is answered. Closed is true when the
    /// conversation was ended from the game's side.
    /// </summary>
    private static (string Output, bool Closed) Converse(IControlTarget target, params byte[][] writes)
    {
        var buffer = new ControlLineBuffer();
        var response = new ControlResponse();
        var output = new StringBuilder();
        foreach (var write in writes)
        {
            var rest = write.AsSpan();
            while (!rest.IsEmpty)
            {
                var free = buffer.Free();
                var count = Math.Min(free.Length, rest.Length);
                rest[..count].CopyTo(free);
                buffer.Filled(count);
                rest = rest[count..];

                ControlStep step;
                while ((step = ControlProtocol.Next(buffer, target, response)) != ControlStep.Incomplete)
                {
                    output.Append(Encoding.UTF8.GetString(response.Bytes));
                    if (step == ControlStep.LineTooLong)
                    {
                        return (output.ToString(), true);
                    }
                }
            }
        }

        return (output.ToString(), false);
    }

    private static (string Output, bool Closed) Converse(IControlTarget target, string text) => Converse(target, Encoding.UTF8.GetBytes(text));

    /// <summary>An answer is data lines, each after a space, and then exactly one line that is ok or error.</summary>
    private static void AssertWellFormed(string answer)
    {
        Assert.EndsWith("\n", answer, StringComparison.Ordinal);
        var lines = answer[..^1].Split('\n');
        Assert.All(lines[..^1], line => Assert.StartsWith(" ", line, StringComparison.Ordinal));
        Assert.True(lines[^1] == "ok" || lines[^1].StartsWith("ok ", StringComparison.Ordinal) || lines[^1].StartsWith("error ", StringComparison.Ordinal), lines[^1]);
    }

    [Fact]
    public void Ping_answers_with_the_protocol_version()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok nv-hdr-vk 1\n", Ask(target, "ping"));
        Assert.Equal("ok nv-hdr-vk 1\n", Ask(target, "  ping  ")); // spaces around a request are not part of it
        Assert.Empty(target.Calls);
    }

    [Fact]
    public void Status_is_the_targets_lines_each_after_a_space_and_then_ok()
    {
        var target = new FakeControlTarget(game: new GameIdentity("vkcube", "620"));
        Assert.Equal(
            " pid=4242\n executable=vkcube\n steam_app_id=620\n profile=none\n live=none\n swapchains=1\n converter=trueHdr\n table=ready\nok\n",
            Ask(target, "status"));
    }

    [Fact]
    public void A_line_break_in_what_the_target_says_does_not_break_the_answer()
    {
        var target = new FakeControlTarget { DumpResult = ControlResult.Error("no\nsuch\rdirectory\0") };
        target.StatusBefore.Add("executable_path=/games/odd\nname");
        var status = Ask(target, "status");
        AssertWellFormed(status);
        Assert.Contains(" executable_path=/games/odd name\n", status, StringComparison.Ordinal);
        Assert.Equal("error no such directory \n", Ask(target, "dump-frame"));
    }

    [Fact]
    public void Get_lists_every_setting_in_force_as_set_would_take_it()
    {
        var target = new FakeControlTarget();
        var answer = Ask(target, "get");
        AssertWellFormed(answer);
        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("ok", lines[^1]);
        Assert.Equal(SettingsKeys.Names, lines[..^1].Select(l => l[1..l.IndexOf('=', StringComparison.Ordinal)]));
        Assert.Contains(" hdr.enabled=on", lines);
        Assert.Contains(" hdr.peakNits=1000", lines);
        Assert.Contains(" hdr.paperWhiteNits=203", lines);
        Assert.Contains(" hotkeys.menu=Shift+F6", lines);
        Assert.Contains(" hotkeys.toggle=Shift+F7", lines);
        Assert.Contains(" overlay.position=topLeft", lines);
        Assert.Contains(" sdk.path=", lines);

        // What get says of a conversion setting, set takes back unchanged.
        foreach (var line in lines[..^1].Where(l => l.StartsWith(" hdr.", StringComparison.Ordinal)))
        {
            var (name, value) = (line[1..line.IndexOf('=', StringComparison.Ordinal)], line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..]);
            Assert.Equal("ok\n", Ask(target, $"set {name} {value}"));
            Assert.Equal($"ok {value}\n", Ask(target, $"get {name}"));
        }

        Assert.Equal(ResolvedSettings.Default, target.Current);
    }

    [Fact]
    public void Get_of_one_setting_answers_with_its_value()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok 1000\n", Ask(target, "get hdr.peakNits"));
        Assert.Equal("ok Shift+F7\n", Ask(target, "get hotkeys.toggle"));
        Assert.Equal("ok\n", Ask(target, "get sdk.path")); // not stated: nothing after ok
        Assert.Equal($"error {SettingsKeys.NoSuchSetting("hdr.peekNits")}\n", Ask(target, "get hdr.peekNits"));
    }

    [Fact]
    public void Set_changes_what_is_in_force_and_unset_takes_it_back()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok\n", Ask(target, "set hdr.peakNits 800"));
        Assert.Equal("ok\n", Ask(target, "set   hdr.sdrTransfer    gamma22  ")); // the value is the rest of the line, less the spaces around it
        Assert.Equal("ok\n", Ask(target, "set hdr.debanding yes"));
        Assert.Equal(800, target.Current.Hdr.PeakNits);
        Assert.Equal(SdrTransfer.Gamma22, target.Current.Hdr.SdrTransfer);
        Assert.True(target.Current.Hdr.Debanding);
        Assert.Contains(" live=hdr.peakNits,hdr.debanding,hdr.sdrTransfer\n", Ask(target, "status"), StringComparison.Ordinal);

        Assert.Equal("ok\n", Ask(target, "unset hdr.peakNits"));
        Assert.Equal(1000, target.Current.Hdr.PeakNits);
        Assert.Equal(SdrTransfer.Gamma22, target.Current.Hdr.SdrTransfer);

        Assert.Equal("ok\n", Ask(target, "unset"));
        Assert.Equal(ResolvedSettings.Default, target.Current);
        Assert.Equal(["set(hdr.peakNits,800)", "set(hdr.sdrTransfer,gamma22)", "set(hdr.debanding,yes)", "status", "unset(hdr.peakNits)", "unset()"], target.Calls);
    }

    [Fact]
    public void What_the_settings_refuse_is_an_error_with_their_sentence_and_changes_nothing()
    {
        var target = new FakeControlTarget();
        var version = target.Publisher.Current.Version;

        // Word for word what 'nvhdr settings set' says of the same mistake.
        var expected = SettingsKeys.TrySet(new SettingsFile(), null, "hdr.peakNits", "80");
        Assert.Equal($"error {expected}\n", Ask(target, "set hdr.peakNits 80"));
        Assert.Equal("error 'purple' is not a value for hdr.compare: expected off, split, sideBySide.\n", Ask(target, "set hdr.compare purple"));
        Assert.Equal($"error {SettingsKeys.NoSuchSetting("hdr.peekNits")}\n", Ask(target, "set hdr.peekNits 800"));
        Assert.StartsWith("error hotkeys.menu cannot be changed while a game runs", Ask(target, "set hotkeys.menu F5"), StringComparison.Ordinal);
        Assert.StartsWith("error There is no setting 'nope'.", Ask(target, "unset nope"), StringComparison.Ordinal);
        Assert.StartsWith("error sdk.path cannot be changed while a game runs", Ask(target, "unset sdk.path"), StringComparison.Ordinal);

        Assert.Equal(version, target.Publisher.Current.Version);
        Assert.Equal(ResolvedSettings.Default, target.Current);
    }

    [Fact]
    public void Toggle_answers_with_where_it_went()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok off\n", Ask(target, "toggle"));
        Assert.False(target.Current.Hdr.Enabled);
        Assert.Equal("ok on\n", Ask(target, "toggle"));
        Assert.True(target.Current.Hdr.Enabled);
    }

    [Fact]
    public void Menu_opens_closes_or_switches_and_answers_with_what_the_menu_then_is()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok open\n", Ask(target, "menu"));
        Assert.Equal("ok closed\n", Ask(target, "menu"));
        Assert.Equal("ok open\n", Ask(target, "menu open"));
        Assert.Equal("ok open\n", Ask(target, "menu open"));
        Assert.Equal("ok closed\n", Ask(target, "menu close"));
        Assert.Equal(["menu()", "menu()", "menu(open)", "menu(open)", "menu(close)"], target.Calls);
        Assert.Equal("error menu takes 'open', 'close' or nothing\n", Ask(target, "menu sideways"));
    }

    [Fact]
    public void Save_and_save_game_reach_the_target_as_such()
    {
        var target = new FakeControlTarget();
        Assert.StartsWith("ok nothing to save", Ask(target, "save"), StringComparison.Ordinal);
        Assert.StartsWith("ok nothing to save", Ask(target, "save game"), StringComparison.Ordinal);
        Assert.Equal(["save()", "save(game)"], target.Calls);

        Ask(target, "set hdr.contrast 20");
        Assert.StartsWith("error there is no settings file to save to", Ask(target, "save"), StringComparison.Ordinal);
    }

    [Fact]
    public void Dump_frame_takes_an_absolute_prefix_or_none()
    {
        var target = new FakeControlTarget();
        Assert.Equal("ok /made/up/dump-\n", Ask(target, "dump-frame"));
        Assert.Equal("ok /tmp/my frames/a-\n", Ask(target, "dump-frame /tmp/my frames/a-")); // the prefix is the rest of the line
        Assert.Equal("error dump-frame takes an absolute path prefix, or nothing\n", Ask(target, "dump-frame frames/a-"));
        Assert.Equal(["dump-frame()", "dump-frame(/tmp/my frames/a-)"], target.Calls);

        target.DumpResult = ControlResult.Error("no swapchain is converted");
        Assert.Equal("error no swapchain is converted\n", Ask(target, "dump-frame"));
        target.DumpResult = new ControlResult(false, null);
        Assert.Equal("error refused\n", Ask(target, "dump-frame")); // an error always says something
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("frobnicate")]
    [InlineData("PING")] // requests are lower case
    [InlineData("ping pong")]
    [InlineData("status now")]
    [InlineData("get hdr.peakNits hdr.contrast")]
    [InlineData("set")]
    [InlineData("set hdr.peakNits")]
    [InlineData("set hdr.peakNits ")]
    [InlineData("unset hdr.peakNits hdr.contrast")]
    [InlineData("toggle twice")]
    [InlineData("cycle-backend")]
    [InlineData("save everything")]
    [InlineData("save game now")]
    [InlineData("menu sideways")]
    [InlineData("menu open now")]
    [InlineData("dump-frame relative/prefix-")]
    [InlineData("get\thdr.peakNits")] // a tab is a control character, not a separator
    [InlineData("set hdr.peakNits 800\0")]
    [InlineData("\u0001")]
    [InlineData("toggle\u007F")]
    public void A_malformed_request_is_one_error_line_and_reaches_nothing(string request)
    {
        var target = new FakeControlTarget();
        var answer = Ask(target, request);
        Assert.StartsWith("error ", answer, StringComparison.Ordinal);
        Assert.Equal(1, answer.Count(c => c == '\n'));
        Assert.EndsWith("\n", answer, StringComparison.Ordinal);
        Assert.Empty(target.Calls);
        Assert.Equal(ResolvedSettings.Default, target.Current);
    }

    [Fact]
    public void An_unknown_request_is_named_in_the_error_but_not_at_any_length()
    {
        var target = new FakeControlTarget();
        Assert.Equal("error unknown request 'frobnicate': expected ping, status, get, set, unset, toggle, save, menu, dump-frame\n", Ask(target, "frobnicate now"));
        var answer = Ask(target, new string('x', 900));
        Assert.StartsWith($"error unknown request '{new string('x', 32)}...'", answer, StringComparison.Ordinal);
        Assert.True(answer.Length < 200);
    }

    [Fact]
    public void Bytes_that_are_not_utf8_are_an_error()
    {
        var target = new FakeControlTarget();
        Assert.Equal("error the request is not UTF-8\n", Ask(target, [(byte)'g', (byte)'e', (byte)'t', (byte)' ', 0xFF, 0xFE]));
        Assert.Equal("error the request is not UTF-8\n", Ask(target, [(byte)'s', (byte)'e', (byte)'t', (byte)' ', (byte)'a', (byte)' ', 0xC3])); // cut off inside a character
        Assert.Equal("error the request is not UTF-8\n", Ask(target, [0xED, 0xA0, 0x80])); // a lone surrogate
        Assert.Empty(target.Calls);

        // UTF-8 that is not ASCII is taken as it is.
        Assert.Equal("ok /tmp/Bildschirmfotos/größe-\n", Ask(target, "dump-frame /tmp/Bildschirmfotos/größe-"));
    }

    [Fact]
    public void A_target_that_throws_is_answered_with_an_error_and_nothing_is_thrown()
    {
        var target = new FakeControlTarget { Throws = new InvalidOperationException("a bug in the layer") };
        foreach (var request in new[] { "status", "get", "get hdr.peakNits", "set hdr.peakNits 800", "unset", "toggle", "save", "save game", "menu", "menu open", "dump-frame" })
        {
            Assert.Equal("error internal error: InvalidOperationException\n", Ask(target, request));
        }

        Assert.Equal("ok nv-hdr-vk 1\n", Ask(target, "ping"));
    }

    [Fact]
    public void A_carriage_return_before_the_line_feed_is_ignored()
    {
        var target = new FakeControlTarget();
        Assert.Equal(("ok nv-hdr-vk 1\nok\nok 800\n", false), Converse(target, "ping\r\nset hdr.peakNits 800\r\nget hdr.peakNits\r\n"));

        // Only there: anywhere else it is a control character like another.
        Assert.Equal(("error control characters in the request\n", false), Converse(target, "pi\rng\n"));
    }

    [Fact]
    public void Many_requests_in_one_write_are_each_answered_in_order()
    {
        var target = new FakeControlTarget();
        var (output, closed) = Converse(target, "ping\nset hdr.peakNits 800\nget hdr.peakNits\ntoggle\nnonsense\nget hdr.enabled\n");
        Assert.False(closed);
        Assert.Equal("ok nv-hdr-vk 1\nok\nok 800\nok off\nerror unknown request 'nonsense': expected ping, status, get, set, unset, toggle, save, menu, dump-frame\nok off\n", output);

        // More than a buffer of them: 400 requests, 2,000 bytes.
        (output, closed) = Converse(target, string.Concat(Enumerable.Repeat("ping\n", 400)));
        Assert.False(closed);
        Assert.Equal(string.Concat(Enumerable.Repeat("ok nv-hdr-vk 1\n", 400)), output);
    }

    [Fact]
    public void A_request_split_across_many_writes_is_one_request()
    {
        var target = new FakeControlTarget();
        var bytes = Encoding.UTF8.GetBytes("set hdr.peakNits 800\r\nget hdr.peakNits\ndump-frame /tmp/größe-\n");
        var (output, closed) = Converse(target, [.. bytes.Select(b => new[] { b })]); // a byte at a time, characters cut in two included
        Assert.False(closed);
        Assert.Equal("ok\nok 800\nok /tmp/größe-\n", output);
        Assert.Equal(["set(hdr.peakNits,800)", "dump-frame(/tmp/größe-)"], target.Calls);

        // Nothing is answered before the line ends.
        Assert.Equal(("", false), Converse(target, "set hdr.peakNits 9"));
        Assert.Equal(800, target.Current.Hdr.PeakNits);
    }

    [Fact]
    public void Empty_lines_and_mistakes_leave_the_conversation_usable()
    {
        var target = new FakeControlTarget();
        var (output, closed) = Converse(target, "\n\r\n   \nbogus\nset\nset hdr.peakNits 1\nping\n");
        Assert.False(closed);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(7, lines.Length); // one answer to a line, empty lines included
        Assert.All(lines[..6], line => Assert.StartsWith("error ", line, StringComparison.Ordinal));
        Assert.Equal(["error empty request", "error empty request", "error empty request"], lines[..3]);
        Assert.Equal("ok nv-hdr-vk 1", lines[6]);
    }

    [Fact]
    public void A_line_of_a_megabyte_is_refused_at_1024_bytes_and_ends_the_conversation()
    {
        var target = new FakeControlTarget();
        var huge = new byte[1024 * 1024];
        huge.AsSpan().Fill((byte)'x');
        huge[^1] = (byte)'\n';
        Assert.Equal(("error line too long\n", true), Converse(target, huge));

        // The same in small pieces, and after requests that were fine.
        var pieces = Enumerable.Repeat(Encoding.UTF8.GetBytes("ping\n"), 3).Concat(huge.Chunk(100)).ToArray();
        Assert.Equal(("ok nv-hdr-vk 1\nok nv-hdr-vk 1\nok nv-hdr-vk 1\nerror line too long\n", true), Converse(target, pieces));
        Assert.Empty(target.Calls);
    }

    [Fact]
    public void A_line_may_be_1024_bytes_with_its_line_feed_and_no_more()
    {
        var target = new FakeControlTarget();
        var longest = "dump-frame /" + new string('p', ControlProtocol.MaxLineBytes - 1 - "dump-frame /".Length);
        Assert.Equal(ControlProtocol.MaxLineBytes - 1, longest.Length);

        var (output, closed) = Converse(target, longest + "\nping\n");
        Assert.False(closed);
        Assert.StartsWith("ok /ppp", output, StringComparison.Ordinal);
        Assert.EndsWith("\nok nv-hdr-vk 1\n", output, StringComparison.Ordinal);

        // Wherever in the buffer it begins.
        (output, closed) = Converse(target, "ping\n" + longest + "\nping\n");
        Assert.False(closed);
        Assert.Equal(3, output.Count(c => c == '\n'));

        Assert.Equal(("error line too long\n", true), Converse(target, longest + "p\n"));
        Assert.Equal(("ok nv-hdr-vk 1\nerror line too long\n", true), Converse(target, "ping\n" + longest + "p\n"));
    }

    [Fact]
    public void The_line_buffer_gives_out_lines_and_keeps_what_is_left()
    {
        var buffer = new ControlLineBuffer();
        Assert.Equal(ControlProtocol.MaxLineBytes, buffer.Free().Length);
        Assert.False(buffer.TryRead(out _));

        "one\ntwo\r\nthr"u8.CopyTo(buffer.Free());
        buffer.Filled(12);
        Assert.True(buffer.TryRead(out var line));
        Assert.Equal("one", Encoding.UTF8.GetString(line));
        Assert.True(buffer.TryRead(out line));
        Assert.Equal("two", Encoding.UTF8.GetString(line));
        Assert.False(buffer.TryRead(out _));
        Assert.Equal(3, buffer.Count);

        "ee\n\n"u8.CopyTo(buffer.Free());
        buffer.Filled(4);
        Assert.True(buffer.TryRead(out line));
        Assert.Equal("three", Encoding.UTF8.GetString(line));
        Assert.True(buffer.TryRead(out line));
        Assert.True(line.IsEmpty);
        Assert.False(buffer.TryRead(out _));
        Assert.Equal(0, buffer.Count);
        Assert.False(buffer.IsFull);

        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Filled(ControlProtocol.MaxLineBytes + 1));
    }
}
