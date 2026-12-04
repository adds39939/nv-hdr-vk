using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class EnvironmentAndIdentityTests
{
    private static Func<string, string?> Lookup(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void Every_variable_is_read()
    {
        var problems = new List<string>();
        var env = EnvironmentOverrides.Parse(
            Lookup(
                ("NV_HDR_VK_ENABLED", "0"), ("NV_HDR_VK_PEAK_NITS", "800"), ("NV_HDR_VK_MIDDLE_GREY", "40"),
                ("NV_HDR_VK_CONTRAST", "20"), ("NV_HDR_VK_SATURATION", "-20"), ("NV_HDR_VK_DEBANDING", "off"), ("NV_HDR_VK_PAPER_WHITE_NITS", "250"),
                ("NV_HDR_VK_SDR_TRANSFER", "gamma22"), ("NV_HDR_VK_COMPARE", "split"),
                ("NV_HDR_VK_SDK", "/opt/sdk"), ("NV_HDR_VK_LOG", "1"), ("NV_HDR_VK_PASS_THROUGH", "yes")),
            problems);

        Assert.Empty(problems);
        Assert.Equal(
            new HdrSettings(false, 800, 40, 20, -20, false, 250f, SdrTransfer.Gamma22, CompareMode.Split),
            env.Hdr.ApplyTo(HdrSettings.Default));
        Assert.Equal("/opt/sdk", env.SdkPath);
        Assert.True(env.LogToStderr);
        Assert.True(env.PassThrough);
    }

    [Fact]
    public void Nothing_set_overrides_nothing()
    {
        var env = EnvironmentOverrides.Parse(_ => null);
        Assert.True(env.Hdr.IsEmpty());
        Assert.Null(env.SdkPath);
        Assert.False(env.LogToStderr);
        Assert.False(env.PassThrough);
        Assert.False(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_PASS_THROUGH", "0"))).PassThrough);

        // The peak follows the display unless told not to; a value that is no yes or no leaves it following.
        Assert.True(env.MatchDisplay);
        Assert.True(EnvironmentOverrides.None.MatchDisplay);
        Assert.False(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MATCH_DISPLAY", "0"))).MatchDisplay);
        Assert.True(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MATCH_DISPLAY", "on"))).MatchDisplay);
        var problems = new List<string>();
        Assert.True(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MATCH_DISPLAY", "sometimes")), problems).MatchDisplay);
        Assert.Equal(["NV_HDR_VK_MATCH_DISPLAY=sometimes ignored: expected on or off"], problems);
        Assert.True(EnvironmentOverrides.None.Hdr.IsEmpty());

        // The menu takes the keyboard and the pointer unless told not to.
        Assert.True(env.MenuCapture);
        Assert.False(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MENU_CAPTURE", "0"))).MenuCapture);
        Assert.True(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MENU_CAPTURE", "1"))).MenuCapture);
        problems.Clear();
        Assert.True(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK_MENU_CAPTURE", "perhaps")), problems).MenuCapture);
        Assert.Equal(["NV_HDR_VK_MENU_CAPTURE=perhaps ignored: expected on or off"], problems);

        // "None" cannot be changed for everyone by writing to one copy of it.
        EnvironmentOverrides.None.Hdr.PeakNits = 444;
        Assert.Null(EnvironmentOverrides.None.Hdr.PeakNits);
        Assert.Equal(1000, SettingsResolver.ResolveHdr(new SettingsFile(), GameIdentity.None, EnvironmentOverrides.None, null, null).PeakNits);

        // The loader's own switch is not a setting.
        Assert.True(EnvironmentOverrides.Parse(Lookup(("NV_HDR_VK", "1"), ("DISABLE_NV_HDR_VK", "1"))).Hdr.IsEmpty());
    }

    /// <summary>A mistyped launch option is skipped and reported; it must never stop the game or half-apply.</summary>
    [Fact]
    public void An_unusable_value_is_skipped_and_reported()
    {
        var problems = new List<string>();
        var env = EnvironmentOverrides.Parse(
            Lookup(("NV_HDR_VK_PEAK_NITS", "9000"), ("NV_HDR_VK_COMPARE", "dlss"), ("NV_HDR_VK_CONTRAST", "20"), ("NV_HDR_VK_LOG", "loud"), ("NV_HDR_VK_ENABLED", "  "), ("NV_HDR_VK_SDK", ""), ("NV_HDR_VK_PASS_THROUGH", "maybe")),
            problems);

        Assert.Null(env.Hdr.PeakNits);
        Assert.Null(env.Hdr.Compare);
        Assert.Null(env.Hdr.Enabled);
        Assert.Equal(20, env.Hdr.Contrast);
        Assert.Null(env.SdkPath);
        Assert.False(env.LogToStderr);
        Assert.False(env.PassThrough);
        Assert.Equal(
            ["NV_HDR_VK_PEAK_NITS=9000 ignored: expected 400 to 2000", "NV_HDR_VK_COMPARE=dlss ignored: expected off, split, sideBySide", "NV_HDR_VK_LOG=loud ignored: expected on or off", "NV_HDR_VK_PASS_THROUGH=maybe ignored: expected on or off"],
            problems);
    }

    [Theory]
    [InlineData("/usr/bin/vkcube", "vkcube")]
    [InlineData("vkcube", "vkcube")]
    [InlineData(@"Z:\games\My Game\Game.exe", "Game.exe")]
    [InlineData(@"C:\Program Files/Mixed\bin/Game.exe", "Game.exe")]
    [InlineData("/games/dir/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_game_is_known_by_its_executables_file_name(string? path, string? expected) =>
        Assert.Equal(expected, GameIdentity.From(path, _ => null).ExecutableName);

    /// <summary>
    /// Every Windows game runs Wine's loader, which names none of them. The command lines are what
    /// <c>/proc/&lt;pid&gt;/cmdline</c> holds for Wine 11's processes: Wine moves the arguments down over the loader's
    /// name and leaves zero bytes behind them.
    /// </summary>
    [Theory]
    [InlineData("/usr/bin/wine-preloader", "C:\\windows\\system32\\services.exe\0\0\0\0", "services.exe")]
    [InlineData("/proton/files/bin/wine64-preloader", "Z:\\games\\My Game\\Game.exe\0-fullscreen\0\0\0", "Game.exe")]
    [InlineData("/proton/files/bin/wine64", "Z:\\games\\Game.exe", "Game.exe")]
    [InlineData("/usr/bin/wine", "/home/u/Games/Game.exe\0--window\0", "Game.exe")]
    [InlineData("/usr/bin/wine-preloader", "/usr/bin/wine-preloader\0/usr/bin/wine\0Game.exe\0", "Game.exe")] // a Wine that left its arguments alone
    [InlineData("/usr/bin/wine-preloader", "\0\0\0", "wine-preloader")] // nothing to go by
    [InlineData("/usr/bin/wine-preloader", "", "wine-preloader")]
    [InlineData("/usr/bin/wine-preloader", "/usr/bin/wine-preloader\0", "wine-preloader")]
    [InlineData("/usr/bin/vkcube", "Z:\\games\\Game.exe\0", "vkcube")] // not Wine: what it was started as is the game
    [InlineData("/games/winery", "Game.exe\0", "winery")]
    [InlineData(null, "Game.exe\0", null)]
    public void A_game_under_wine_is_known_by_the_program_wine_was_asked_to_run(string? executable, string commandLine, string? expected)
    {
        var path = GameIdentity.ProcessPath(executable, System.Text.Encoding.UTF8.GetBytes(commandLine));
        Assert.Equal(expected, GameIdentity.From(path, _ => null).ExecutableName);
    }

    [Fact]
    public void A_command_line_that_is_not_text_does_not_stop_a_game_from_having_a_name()
    {
        byte[] commandLine = [0xFF, 0xFE, (byte)'\\', (byte)'G', (byte)'.', (byte)'e', (byte)'x', (byte)'e', 0];
        Assert.Equal("G.exe", GameIdentity.From(GameIdentity.ProcessPath("/usr/bin/wine64-preloader", commandLine), _ => null).ExecutableName);
    }

    [Theory]
    [InlineData("1091500", null, "steam:1091500")]
    [InlineData(null, "620", "steam:620")]
    [InlineData("0", "620", "steam:620")]
    [InlineData("0", null, null)]
    [InlineData("abc", null, null)]
    [InlineData("-5", null, null)]
    [InlineData(" 42 ", null, "steam:42")]
    [InlineData(null, null, null)]
    public void A_steam_game_is_also_known_by_its_app_id(string? appId, string? gameId, string? key)
    {
        var identity = GameIdentity.From("/x/Game.exe", name => name == "SteamAppId" ? appId : name == "SteamGameId" ? gameId : null);
        Assert.Equal(key, identity.SteamKey);
        Assert.Equal("Game.exe", identity.ExecutableName);
    }

    [Fact]
    public void No_game_matches_no_profile()
    {
        Assert.Null(GameIdentity.None.ExecutableName);
        Assert.Null(GameIdentity.None.SteamKey);
    }
}
