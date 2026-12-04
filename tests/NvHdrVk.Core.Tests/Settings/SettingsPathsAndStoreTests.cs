using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class SettingsPathsAndStoreTests
{
    private static Func<string, string?> Lookup(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    private static string P(params string[] parts) => Path.Combine(parts);

    [Fact]
    public void Linux_defaults_are_under_the_home_directory()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // "/home/u" is not a fully qualified path there
        }

        var paths = SettingsPaths.From(Lookup(("HOME", "/home/u")), windows: false);
        Assert.Equal("/home/u/.config/nv-hdr-vk", paths.ConfigDirectory);
        Assert.Equal("/home/u/.config/nv-hdr-vk/settings.json", paths.SettingsFile);
        Assert.Equal("/home/u/.local/share/nv-hdr-vk", paths.DataDirectory);
        Assert.Equal("/home/u/.local/share/nv-hdr-vk/sdk", paths.InstalledSdkDirectory);
        Assert.Equal("/home/u/.local/state/nv-hdr-vk", paths.StateDirectory);
        Assert.Equal("/home/u/.cache/nv-hdr-vk", paths.CacheDirectory);
        Assert.Equal("/home/u/.local/share/nv-hdr-vk/nvhdr", paths.InstalledBuilder);
        Assert.Equal("/home/u/.local/state/nv-hdr-vk/control", paths.ControlDirectory);
    }

    [Fact]
    public void Xdg_variables_win_and_relative_ones_are_ignored()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var paths = SettingsPaths.From(
            Lookup(("HOME", "/home/u"), ("XDG_CONFIG_HOME", "/cfg"), ("XDG_DATA_HOME", "relative/data"), ("XDG_STATE_HOME", ""), ("XDG_RUNTIME_DIR", "/run/user/1000")),
            windows: false);
        Assert.Equal("/cfg/nv-hdr-vk/settings.json", paths.SettingsFile);
        Assert.Equal("/home/u/.local/share/nv-hdr-vk", paths.DataDirectory);
        Assert.Equal("/home/u/.local/state/nv-hdr-vk", paths.StateDirectory);

        // Not the runtime directory: the Steam Runtime container has one of its own.
        Assert.Equal("/home/u/.local/state/nv-hdr-vk/control", paths.ControlDirectory);
        Assert.Equal("/home/u/.cache/nv-hdr-vk", paths.CacheDirectory);
    }

    /// <summary>What can be made again goes where the desktop keeps such things, so that clearing caches clears it.</summary>
    [Fact]
    public void The_cache_directory_is_xdg_cache_home_or_dot_cache_under_home()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal("/var/cache/u/nv-hdr-vk", SettingsPaths.From(Lookup(("HOME", "/home/u"), ("XDG_CACHE_HOME", "/var/cache/u")), windows: false).CacheDirectory);
        Assert.Equal("/var/cache/u/nv-hdr-vk", SettingsPaths.From(Lookup(("XDG_CACHE_HOME", "/var/cache/u")), windows: false).CacheDirectory);

        // Relative, empty or blank: ignored, as the specification says, and the home directory's is used.
        foreach (var ignored in new[] { "cache", "./cache", "", "  " })
        {
            Assert.Equal("/home/u/.cache/nv-hdr-vk", SettingsPaths.From(Lookup(("HOME", "/home/u"), ("XDG_CACHE_HOME", ignored)), windows: false).CacheDirectory);
        }

        // The other directories' variables are not the cache's.
        Assert.Equal(
            "/home/u/.cache/nv-hdr-vk",
            SettingsPaths.From(Lookup(("HOME", "/home/u"), ("XDG_DATA_HOME", "/d"), ("XDG_STATE_HOME", "/s"), ("XDG_CONFIG_HOME", "/c")), windows: false).CacheDirectory);
        Assert.Null(SettingsPaths.From(Lookup(("HOME", "relative/home")), windows: false).CacheDirectory);
    }

    [Fact]
    public void No_home_means_no_paths_rather_than_a_guess()
    {
        var paths = SettingsPaths.From(_ => null, windows: false);
        Assert.Null(paths.ConfigDirectory);
        Assert.Null(paths.SettingsFile);
        Assert.Null(paths.DataDirectory);
        Assert.Null(paths.InstalledSdkDirectory);
        Assert.Null(paths.StateDirectory);
        Assert.Null(paths.CacheDirectory);
        Assert.Null(paths.InstalledBuilder);

        var windows = SettingsPaths.From(_ => null, windows: true);
        Assert.Null(windows.SettingsFile);
        Assert.Null(windows.CacheDirectory);
    }

    [Fact]
    public void Windows_uses_appdata()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // "C:\..." is not a fully qualified path here
        }

        var paths = SettingsPaths.From(Lookup(("APPDATA", @"C:\Users\u\AppData\Roaming"), ("LOCALAPPDATA", @"C:\Users\u\AppData\Local")), windows: true);
        Assert.Equal(@"C:\Users\u\AppData\Roaming\nv-hdr-vk\settings.json", paths.SettingsFile);
        Assert.Equal(@"C:\Users\u\AppData\Local\nv-hdr-vk", paths.DataDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Local\nv-hdr-vk\cache", paths.CacheDirectory);

        // Without a local directory the roaming one serves, as it does for the data.
        Assert.Equal(@"C:\Users\u\AppData\Roaming\nv-hdr-vk\cache", SettingsPaths.From(Lookup(("APPDATA", @"C:\Users\u\AppData\Roaming")), windows: true).CacheDirectory);
    }

    /// <summary>The test host's settings directory is a throwaway one (tests/Shared/IsolatedSettings.cs), never the user's.</summary>
    [Fact]
    public void Tests_never_see_the_users_settings()
    {
        var paths = SettingsPaths.ForCurrentProcess();
        var file = paths.SettingsFile;
        Assert.NotNull(file);
        Assert.StartsWith(Path.GetTempPath(), file, StringComparison.Ordinal);

        // Nor the user's cache of tables, their installed files or their log.
        foreach (var directory in new[] { paths.CacheDirectory, paths.DataDirectory, paths.StateDirectory })
        {
            Assert.NotNull(directory);
            Assert.StartsWith(NvHdrVk.Tests.Shared.IsolatedSettings.Directory, directory, StringComparison.Ordinal);
        }
    }

    private static string NewDirectory()
    {
        var directory = P(NvHdrVk.Tests.Shared.IsolatedSettings.Directory, "store", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public void A_missing_file_is_the_defaults_and_not_an_error()
    {
        var loaded = SettingsStore.Load(P(NewDirectory(), "settings.json"));
        Assert.False(loaded.Exists);
        Assert.Null(loaded.Error);
        Assert.Empty(loaded.Unknown);
        Assert.True(loaded.File.Hdr.IsEmpty());

        var none = SettingsStore.Load(null);
        Assert.False(none.Exists);
        Assert.Null(none.Error);
    }

    [Fact]
    public void Save_then_load_round_trips_and_creates_the_directory()
    {
        var path = P(NewDirectory(), "deeper", "nv-hdr-vk", "settings.json");
        var file = new SettingsFile { Hdr = new HdrOverrides { PeakNits = 800 } };
        file.Games["vkcube"] = new HdrOverrides { SdrTransfer = SdrTransfer.Gamma22 };
        SettingsStore.Save(path, file);

        var text = File.ReadAllText(path);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        var loaded = SettingsStore.Load(path);
        Assert.True(loaded.Exists);
        Assert.Null(loaded.Error);
        Assert.Equal(800, loaded.File.Hdr.PeakNits);
        Assert.Equal(SdrTransfer.Gamma22, loaded.File.Games["vkcube"].SdrTransfer);

        // Saving over an existing file replaces it and leaves no temporary file beside it.
        file.Hdr.PeakNits = 900;
        SettingsStore.Save(path, file);
        Assert.Equal(900, SettingsStore.Load(path).File.Hdr.PeakNits);
        Assert.Equal(["settings.json"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("{ \"hdr\": { \"peakNits\": \"bright\" } }")]
    [InlineData("{ \"hdr\": ")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"games\": null }")]
    [InlineData("{ \"hdr\": { \"paperWhiteNits\": 1e40 } }")]
    public void An_unusable_file_gives_the_defaults_and_says_why(string content)
    {
        var path = P(NewDirectory(), "settings.json");
        File.WriteAllText(path, content);
        var loaded = SettingsStore.Load(path);
        Assert.True(loaded.Exists);
        Assert.False(string.IsNullOrWhiteSpace(loaded.Error));
        Assert.DoesNotContain('\n', loaded.Error);
        Assert.True(loaded.File.Hdr.IsEmpty());
        Assert.Equal(content, File.ReadAllText(path)); // never rewritten
        Assert.StartsWith("it is not usable: ", loaded.WhyNotToOverwrite, StringComparison.Ordinal);
    }

    [Fact]
    public void A_file_with_comments_loads_and_says_that_saving_would_lose_them()
    {
        var path = P(NewDirectory(), "settings.json");
        File.WriteAllText(path, "{\n  // my TV tops out at 800\n  \"hdr\": { \"peakNits\": 800 }\n}\n");
        var loaded = SettingsStore.Load(path);
        Assert.Null(loaded.Error);
        Assert.Equal(800, loaded.File.Hdr.PeakNits);
        Assert.True(loaded.HasComments);
        Assert.Equal("it has comments, which saving would remove", loaded.WhyNotToOverwrite);

        File.WriteAllText(path, "{ \"hdr\": { \"peakNits\": 800, }, }");
        loaded = SettingsStore.Load(path);
        Assert.False(loaded.HasComments);
        Assert.Null(loaded.WhyNotToOverwrite);
        Assert.Null(SettingsStore.Load(P(NewDirectory(), "none.json")).WhyNotToOverwrite);
    }

    /// <summary>A dotfiles setup links the settings file into a repository: saving must write through the link, not replace it.</summary>
    [Fact]
    public void Saving_through_a_symbolic_link_keeps_the_link()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // creating a link needs a privilege there
        }

        var directory = NewDirectory();
        var real = P(directory, "dotfiles", "nvhdr.json");
        var link = P(directory, "config", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(real)!);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.WriteAllText(real, "{}");
        File.CreateSymbolicLink(link, real);

        SettingsStore.Save(link, new SettingsFile { Hdr = new HdrOverrides { PeakNits = 800 } });

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Contains("\"peakNits\": 800", File.ReadAllText(real), StringComparison.Ordinal);
        Assert.Equal(800, SettingsStore.Load(link).File.Hdr.PeakNits);
        Assert.Equal(["nvhdr.json"], Directory.GetFiles(Path.GetDirectoryName(real)!).Select(Path.GetFileName));
    }

    [Fact]
    public void A_save_that_cannot_be_written_throws_an_io_error_and_leaves_no_temporary_file()
    {
        var directory = NewDirectory();
        var path = P(directory, "settings.json");
        Directory.CreateDirectory(path); // a directory where the file should be
        var thrown = Record.Exception(() => SettingsStore.Save(path, new SettingsFile()));
        Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.GetType().Name ?? "nothing thrown");

        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public void A_file_from_a_newer_version_loads_with_its_unknown_names_listed()
    {
        var path = P(NewDirectory(), "settings.json");
        File.WriteAllText(path, """{ "hdr": { "peakNits": 700, "localDimming": true }, "network": {} }""");
        var loaded = SettingsStore.Load(path);
        Assert.Null(loaded.Error);
        Assert.Equal(700, loaded.File.Hdr.PeakNits);
        Assert.Equal(["hdr.localDimming", "network"], loaded.Unknown);
    }

    [Fact]
    public void A_directory_where_the_file_should_be_loads_as_no_file()
    {
        var path = P(NewDirectory(), "settings.json");
        Directory.CreateDirectory(path);
        var loaded = SettingsStore.Load(path);
        Assert.False(loaded.Exists); // File.Exists is false for a directory
        Assert.Null(loaded.Error);
    }
}
