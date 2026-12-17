using System.Text.Json;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class SettingsSerializerTests
{
    private static SettingsFile Full()
    {
        var file = new SettingsFile
        {
            Hdr = HdrOverrides.From(new HdrSettings(false, 650, 40, 20, -20, false, 250.5f, SdrTransfer.Gamma22, CompareMode.SideBySide)),
            Hotkeys = new HotkeySettings { Menu = "Ctrl+Shift+F5", Toggle = "" },
            Overlay = new OverlaySettings { Scale = 1.5f, Position = OverlayPosition.BottomRight, BrightnessNits = 300f, Opacity = 0.5f },
            Sdk = new SdkSettings { Path = "/opt/nvidia/Vidéo FX" },
        };
        file.Games["Game.exe"] = new HdrOverrides { PeakNits = 800, SdrTransfer = SdrTransfer.Srgb };
        file.Games["steam:1091500"] = new HdrOverrides { Enabled = false };
        return file;
    }

    [Fact]
    public void Round_trips_every_value()
    {
        var json = SettingsSerializer.Serialize(Full());
        var back = SettingsSerializer.Deserialize(json);
        Assert.Equal(json, SettingsSerializer.Serialize(back));

        Assert.Equal(new HdrSettings(false, 650, 40, 20, -20, false, 250.5f, SdrTransfer.Gamma22, CompareMode.SideBySide), back.Hdr.ApplyTo(HdrSettings.Default));
        Assert.Equal(["Game.exe", "steam:1091500"], back.Games.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(800, back.Games["Game.exe"].PeakNits);
        Assert.Null(back.Games["Game.exe"].Contrast);
        Assert.False(back.Games["steam:1091500"].Enabled);
        Assert.Equal("Ctrl+Shift+F5", back.Hotkeys.Menu);
        Assert.Equal("", back.Hotkeys.Toggle);
        Assert.Equal(OverlayPosition.BottomRight, back.Overlay.Position);
        Assert.Equal(1.5f, back.Overlay.Scale);
        Assert.Equal("/opt/nvidia/Vidéo FX", back.Sdk.Path);
    }

    [Fact]
    public void Writes_what_a_person_would_type()
    {
        var json = SettingsSerializer.Serialize(Full());
        Assert.Contains("\"peakNits\": 650", json, StringComparison.Ordinal);
        Assert.Contains("\"sdrTransfer\": \"gamma22\"", json, StringComparison.Ordinal);
        Assert.Contains("\"compare\": \"sideBySide\"", json, StringComparison.Ordinal);
        Assert.Contains("\"position\": \"bottomRight\"", json, StringComparison.Ordinal);

        // No + for '+', no é for 'é', and nothing that is only for the program.
        Assert.Contains("\"menu\": \"Ctrl+Shift+F5\"", json, StringComparison.Ordinal);
        Assert.Contains("Vidéo FX", json, StringComparison.Ordinal);
        Assert.DoesNotContain("isEmpty", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", json, StringComparison.Ordinal);
    }

    [Fact]
    public void An_untouched_file_states_nothing()
    {
        var json = SettingsSerializer.Serialize(new SettingsFile());
        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
        Assert.DoesNotContain("peakNits", json, StringComparison.Ordinal);
        Assert.DoesNotContain("menu", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["hdr", "games", "hotkeys", "overlay", "sdk"], document.RootElement.EnumerateObject().Select(p => p.Name));
        foreach (var section in document.RootElement.EnumerateObject())
        {
            Assert.Empty(section.Value.EnumerateObject());
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "hdr": {} }""")]
    [InlineData("""{ "games": {} }""")]
    public void Missing_parts_mean_the_defaults(string json)
    {
        var file = SettingsSerializer.Deserialize(json);
        Assert.True(file.Hdr.IsEmpty());
        Assert.Empty(file.Games);
        Assert.Null(file.Hotkeys.Menu);
        Assert.Null(file.Overlay.Scale);
        Assert.Null(file.Sdk.Path);
        Assert.Equal(ResolvedSettings.Default, SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, null));
    }

    [Fact]
    public void A_hand_written_file_may_have_comments_and_trailing_commas()
    {
        var file = SettingsSerializer.Deserialize(
            """
            {
              // brighter than the default
              "hdr": { "peakNits": 1200, /* inline */ "debanding": false, },
              "games": { "vkcube": { "sdrTransfer": "gamma22" }, },
            }
            """);
        Assert.Equal(1200, file.Hdr.PeakNits);
        Assert.False(file.Hdr.Debanding);
        Assert.Equal(SdrTransfer.Gamma22, file.Games["vkcube"].SdrTransfer);
    }

    [Theory]
    [InlineData("""{ "hdr": { "peekNits": 800 } }""")] // misspelt
    [InlineData("""{ "peakNits": 800 }""")] // in the wrong place
    [InlineData("""{ "hdr": { "peakNits": 800, "peakNits": 900 } }""")] // twice
    [InlineData("""{ "hdr": null }""")]
    [InlineData("""{ "games": { "vkcube": null } }""")]
    [InlineData("""{ "games": null }""")] // System.Text.Json's own error for this is not a JsonException
    [InlineData("""{ "games": [] }""")]
    [InlineData("""{ "hotkeys": null }""")]
    [InlineData("""{ "hdr": { "paperWhiteNits": 1e40 } }""")] // reads as infinity
    [InlineData("""{ "games": { "g": { "paperWhiteNits": -1e40 } } }""")]
    [InlineData("""{ "overlay": { "scale": 1e39 } }""")]
    [InlineData("""{ "hdr": { "peakNits": 1e40 } }""")]
    [InlineData("""{ "hdr": { "peakNits": "800" } }""")] // a number as text
    [InlineData("""{ "hdr": { "peakNits": 800.5 } }""")]
    [InlineData("""{ "hdr": { "enabled": 1 } }""")]
    [InlineData("""{ "hdr": { "compare": 1 } }""")] // an enum by number
    [InlineData("""{ "hdr": { "compare": "auto" } }""")]
    [InlineData("""{ "hdr": { "compare": "split,off" } }""")]
    [InlineData("""{ "hdr": { "isEmpty": true } }""")]
    [InlineData("""{ "hdr": { "PeakNits": 800 } }""")] // names are case-sensitive
    [InlineData("""{ "overlay": { "position": "middle" } }""")]
    [InlineData("""{ "hdr": [] }""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{")]
    public void Strict_reading_rejects(string json) => Assert.Throws<JsonException>(() => SettingsSerializer.Deserialize(json));

    [Fact]
    public void Null_for_a_value_means_the_default()
    {
        var file = SettingsSerializer.Deserialize("""{ "hdr": { "peakNits": null }, "hotkeys": { "menu": null }, "sdk": { "path": null } }""");
        Assert.Null(file.Hdr.PeakNits);
        Assert.Null(file.Hotkeys.Menu);
        Assert.Null(file.Sdk.Path);
    }

    [Fact]
    public void Lenient_reading_skips_and_names_unknown_properties_at_every_level()
    {
        var unknown = new List<string>();
        var file = SettingsSerializer.DeserializeLenient(
            """
            {
              "hdr": { "peakNits": 900, "peekNits": 800, "tonemap": { "curve": "aces" } },
              "games": { "Game.exe": { "contrast": 20, "vibrance": 3 } },
              "overlay": { "font": "mono" },
              "future": { "x": 1 },
              "sdk": { "path": "/sdk" }
            }
            """,
            unknown);

        Assert.Equal(["hdr.peekNits", "hdr.tonemap", "games.Game.exe.vibrance", "overlay.font", "future"], unknown);
        Assert.Equal(900, file.Hdr.PeakNits);
        Assert.Equal(20, file.Games["Game.exe"].Contrast);
        Assert.Equal("/sdk", file.Sdk.Path);
    }

    [Fact]
    public void Lenient_reading_reports_nothing_for_a_file_this_version_wrote()
    {
        var unknown = new List<string>();
        SettingsSerializer.DeserializeLenient(SettingsSerializer.Serialize(Full()), unknown);
        Assert.Empty(unknown);
    }

    [Theory]
    [InlineData("""{ "hdr": { "peakNits": "800" } }""")]
    [InlineData("""{ "hdr": { "peakNits": 1, "peakNits": 2 } }""")]
    [InlineData("""{ "hdr": null }""")]
    [InlineData("""{ "games": { "g": null } }""")]
    [InlineData("""{ "games": null }""")]
    [InlineData("""{ "overlay": null }""")]
    [InlineData("""{ "hdr": { "paperWhiteNits": 1e40 } }""")]
    [InlineData("""{ "hdr": { "compare": "auto" } }""")]
    [InlineData("not json")]
    public void Lenient_reading_is_still_strict_about_everything_else(string json) =>
        Assert.Throws<JsonException>(() => SettingsSerializer.DeserializeLenient(json, []));

    [Theory]
    [InlineData("""{ "hdr": { "peakNits": 800 } }""", false)]
    [InlineData("""{ "hdr": { "peakNits": 800, }, }""", false)] // trailing commas are not comments
    [InlineData("""{ "sdk": { "path": "/a//b /* not a comment */" } }""", false)]
    [InlineData("// top\n{ }", true)]
    [InlineData("""{ "hdr": { /* why */ "peakNits": 800 } }""", true)]
    [InlineData("{ }\n// trailing", true)]
    [InlineData("not json", false)]
    public void Comments_are_detected(string json, bool expected) => Assert.Equal(expected, SettingsSerializer.HasComments(json));

    /// <summary>A value built in code that the reader would refuse is refused when writing too, rather than written.</summary>
    [Fact]
    public void An_undefined_enum_value_is_not_written()
    {
        var file = new SettingsFile { Hdr = new HdrOverrides { Compare = (CompareMode)7 } };
        Assert.Throws<JsonException>(() => SettingsSerializer.Serialize(file));
    }

    /// <summary>Out-of-range numbers are a resolver matter (clamped, with a note), not a parse error: an old file must still load.</summary>
    [Fact]
    public void Ranges_are_not_checked_when_parsing()
    {
        var file = SettingsSerializer.Deserialize("""{ "hdr": { "peakNits": 9000 } }""");
        Assert.Equal(9000, file.Hdr.PeakNits);
        var notes = new List<string>();
        Assert.Equal(2000, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, notes).PeakNits);
        Assert.Single(notes);
    }
}
