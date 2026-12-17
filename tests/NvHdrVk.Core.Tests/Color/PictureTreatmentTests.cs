using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Tests.Color;

public class PictureTreatmentTests
{
    private const string Kde = "KDE";

    private static Func<string, string?> Env(params (string Name, string? Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    private static Func<string, string?> Files(params (string Path, string Text)[] files) =>
        path => files.FirstOrDefault(f => f.Path == path).Text;

    /// <summary>KWin's own test, the end of the program's path: every Proton game, and gamescope.</summary>
    [Theory]
    [InlineData("/home/u/.steam/compatibilitytools.d/GE-Proton11-14/files/lib/wine/i386-unix/wine64-preloader", true)]
    [InlineData("/opt/proton/files/lib/wine/x86_64-unix/wine-preloader", true)]
    [InlineData("/usr/bin/gamescope", true)]
    [InlineData("/usr/bin/vkcube", false)]
    [InlineData("/usr/bin/wine-preloader-helper", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_windows_application_is_known_by_the_end_of_its_programs_path(string? path, bool windows)
    {
        Assert.Equal(windows, PictureTreatment.IsWindowsApplicationProgram(path));
    }

    [Fact]
    public void A_native_program_or_another_desktop_is_treated_as_the_standard_says()
    {
        var kwinrc = Files(("/home/u/.config/kwinrc", "[Windows_HDR]\nReference=500\nMaxLuminance=800\n"));
        Assert.Equal(PictureTreatment.Standard, PictureTreatment.For("/usr/bin/vkcube", Env(("XDG_CURRENT_DESKTOP", Kde), ("HOME", "/home/u")), kwinrc));
        Assert.Equal(PictureTreatment.Standard, PictureTreatment.For("/x/wine64-preloader", Env(("XDG_CURRENT_DESKTOP", "GNOME"), ("HOME", "/home/u")), kwinrc));
        Assert.Equal(PictureTreatment.Standard, PictureTreatment.For("/x/wine64-preloader", Env(("HOME", "/home/u")), kwinrc));
        Assert.Equal(new PictureTreatment(false, 203f, 0f), PictureTreatment.Standard);
    }

    /// <summary>What KDE's HDR calibration writes when Windows applications are to be taken as calibrated for the screen.</summary>
    [Fact]
    public void A_proton_game_on_kde_takes_kwinrcs_numbers_for_windows_applications()
    {
        var treatment = PictureTreatment.For(
            "/x/wine64-preloader",
            Env(("XDG_CURRENT_DESKTOP", "ubuntu:KDE"), ("HOME", "/home/u")),
            Files(("/home/u/.config/kwinrc", "[Compositing]\nReference=1\n\n[Windows_HDR]\nMaxLuminance=800\nReference=500\n\n[Xwayland]\nScale=1\n")));
        Assert.Equal(new PictureTreatment(true, 500f, 800f), treatment);

        // Middle grey keeps to the default's proportion of the desktop's white, within TrueHDR's range; paper white is
        // the desktop's white.
        Assert.Equal(100, treatment.MiddleGreySetting);
        Assert.Equal(500f, treatment.PaperWhiteSetting);
        Assert.Equal(new DesktopMatch(null, 100, 500f), treatment.Defaults);
    }

    [Fact]
    public void Where_kwinrc_says_nothing_kwins_own_defaults_apply()
    {
        var treatment = PictureTreatment.For("/x/wine-preloader", Env(("XDG_CURRENT_DESKTOP", Kde), ("HOME", "/home/u")), Files());
        Assert.Equal(new PictureTreatment(true, 203f, 1000f), treatment);
        Assert.Equal(HdrSettings.Default.MiddleGrey, treatment.MiddleGreySetting);
        Assert.Equal(HdrSettings.Default.PaperWhiteNits, treatment.PaperWhiteSetting);
    }

    /// <summary>The user's file over the system's, which are stronger in the order XDG_CONFIG_DIRS gives them, key by key.</summary>
    [Fact]
    public void The_users_kwinrc_is_read_before_the_systems()
    {
        var files = Files(
            ("/cfg/kwinrc", "[Windows_HDR]\nReference=400\n"),
            ("/etc/a/kwinrc", "[Windows_HDR]\nReference=300\nMaxLuminance=900\n"),
            ("/etc/b/kwinrc", "[Windows_HDR]\nMaxLuminance=700\n"));
        Assert.Equal((400f, 900f), PictureTreatment.ReadKwinWindowsHdr(Env(("XDG_CONFIG_HOME", "/cfg"), ("XDG_CONFIG_DIRS", "/etc/a:/etc/b")), files));
        Assert.Equal((300f, 900f), PictureTreatment.ReadKwinWindowsHdr(Env(("XDG_CONFIG_HOME", "/nothing"), ("XDG_CONFIG_DIRS", "/etc/a:/etc/b")), files));

        // Without XDG_CONFIG_HOME the home's .config, and without XDG_CONFIG_DIRS /etc/xdg.
        var home = Files(("/home/u/.config/kwinrc", "[Windows_HDR]\nReference=250\n"), ("/etc/xdg/kwinrc", "[Windows_HDR]\nMaxLuminance=600\n"));
        Assert.Equal((250f, 600f), PictureTreatment.ReadKwinWindowsHdr(Env(("HOME", "/home/u")), home));
        Assert.Equal((250f, 600f), PictureTreatment.ReadKwinWindowsHdr(Env(("XDG_CONFIG_HOME", "relative"), ("HOME", "/home/u")), home));
    }

    /// <summary>
    /// What a file locks with [$i] (an entry, the group, or the whole file) the files stronger than it cannot change,
    /// as KDE's configuration has it; a value a weaker file set stays where a stronger one locks without setting it.
    /// </summary>
    [Fact]
    public void An_entry_a_weaker_file_locks_is_not_changed_by_a_stronger_one()
    {
        var environment = Env(("XDG_CONFIG_HOME", "/cfg"), ("XDG_CONFIG_DIRS", "/etc/a:/etc/b"));
        const string User = "[Windows_HDR]\nReference=500\nMaxLuminance=800\n";
        Assert.Equal((300f, 800f), PictureTreatment.ReadKwinWindowsHdr(environment, Files(("/cfg/kwinrc", User), ("/etc/a/kwinrc", "[Windows_HDR]\nReference[$i]=300\n"))));
        Assert.Equal((300f, null), PictureTreatment.ReadKwinWindowsHdr(environment, Files(("/cfg/kwinrc", User), ("/etc/a/kwinrc", "[Windows_HDR][$i]\nReference=300\n"))));
        Assert.Equal((null, 700f), PictureTreatment.ReadKwinWindowsHdr(environment, Files(("/cfg/kwinrc", User), ("/etc/a/kwinrc", "[$i]\n[Windows_HDR]\nMaxLuminance=700\n"))));
        Assert.Equal((300f, null), PictureTreatment.ReadKwinWindowsHdr(environment, Files(("/cfg/kwinrc", User), ("/etc/a/kwinrc", "[Windows_HDR][$i]\n"), ("/etc/b/kwinrc", "[Windows_HDR]\nReference=300\n"))));

        // Locked in another group, or after the first group, it is nothing to this one.
        Assert.Equal((500f, 800f), PictureTreatment.ReadKwinWindowsHdr(environment, Files(("/cfg/kwinrc", User), ("/etc/a/kwinrc", "[Compositing][$i]\nReference=300\n[Windows_HDR]\n[$i]\n"))));
    }

    /// <summary>Inside Steam's container /etc/xdg is the runtime's, and the host's is under /run/host.</summary>
    [Fact]
    public void Inside_steams_container_the_hosts_system_files_are_read()
    {
        var files = Files(("/run/host/etc/xdg/kwinrc", "[Windows_HDR]\nReference=350\n"));
        Assert.Equal((350f, null), PictureTreatment.ReadKwinWindowsHdr(Env(), files));
        Assert.Equal((340f, null), PictureTreatment.ReadKwinWindowsHdr(Env(), Files(("/run/host/etc/xdg/kwinrc", "[Windows_HDR]\nReference=350\n"), ("/etc/xdg/kwinrc", "[Windows_HDR]\nReference=340\n"))));
    }

    [Theory]
    [InlineData("[Windows_HDR]\nReference=500\nMaxLuminance=800", 500f, 800f)]
    [InlineData("[Windows_HDR]\nReference[$i]=500\nMaxLuminance[$e]=800", 500f, 800f)]
    [InlineData("[Windows_HDR]\nReference[de]=500\nMaxLuminance[$d]=800", null, null)]
    [InlineData("[Windows_HDR]\r\n Reference = 480.5 \r\nMaxLuminance=1000\r\n", 480.5f, 1000f)]
    [InlineData("# a comment\n[Windows_HDR]\n#Reference=500\nMaxLuminance=800", null, 800f)]
    [InlineData("[Windows_HDR][Sub]\nReference=500", null, null)]
    [InlineData("[Other]\nReference=500\n[Windows_HDR]\n", null, null)]
    [InlineData("[Windows_HDR]\nReference=bright\nMaxLuminance=-5", null, null)]
    [InlineData("[Windows_HDR]\nReference=0\nMaxLuminance=inf", null, null)]
    [InlineData("[Windows_HDR]\nReference=300\nReference=500", 500f, null)]
    [InlineData("", null, null)]
    public void Kwinrc_is_read_as_kdes_configuration_writes_it(string text, float? reference, float? max)
    {
        var (r, m) = PictureTreatment.ParseWindowsHdr(text);
        Assert.Equal((reference, max), (r.Value, m.Value));
    }

    /// <summary>KWin compresses a Windows application's every picture where the peak it takes it to have, scaled, is above the display's.</summary>
    [Fact]
    public void Kwin_compresses_everything_where_kwinrcs_peak_is_beyond_the_display()
    {
        var display = new DisplayLuminance(800, 500);
        Assert.False(new PictureTreatment(true, 500f, 800f).CompressesEverything(display));
        Assert.True(new PictureTreatment(true, 203f, 1000f).CompressesEverything(display));
        Assert.True(new PictureTreatment(true, 500f, 1000f).CompressesEverything(display));
        Assert.False(new PictureTreatment(true, 500f, 1000f).CompressesEverything(default));
        Assert.False(PictureTreatment.Standard.CompressesEverything(display));

        // What the treatment makes of the display: the picture's reference white, and for a Windows application its peak.
        Assert.Equal(new DisplayLuminance(800, 500, 500f, 1000f), new PictureTreatment(true, 500f, 1000f).On(display));
        Assert.Equal(new DisplayLuminance(800, 500, 203f, 0f), PictureTreatment.Standard.On(display));
        Assert.Equal(new DisplayLuminance(800, 500, 203f, 1000f), new PictureTreatment(true, float.NaN, 1000f).On(display));
    }

    [Theory]
    [InlineData(203f, 50, 203f)]
    [InlineData(500f, 100, 500f)]
    [InlineData(300f, 74, 300f)]
    [InlineData(40f, 10, 80f)]
    [InlineData(0f, 50, 203f)]
    [InlineData(float.NaN, 50, 203f)]
    public void Middle_grey_and_paper_white_follow_the_desktops_white_within_their_ranges(float reference, int middleGrey, float paperWhite)
    {
        var treatment = new PictureTreatment(true, reference, 1000f);
        Assert.Equal(middleGrey, treatment.MiddleGreySetting);
        Assert.Equal(paperWhite, treatment.PaperWhiteSetting);
    }
}
