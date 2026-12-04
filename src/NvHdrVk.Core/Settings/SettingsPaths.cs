namespace NvHdrVk.Core.Settings;

/// <summary>
/// Where nv-hdr-vk keeps its files, from the environment alone (no file system access): the XDG base directories on
/// Linux, <c>%APPDATA%</c> on Windows. Everything is under the home directory, which is what the Steam Runtime
/// container shares with the host.
/// </summary>
public sealed class SettingsPaths
{
    public const string DirectoryName = "nv-hdr-vk";
    public const string SettingsFileName = "settings.json";

    private SettingsPaths(string? config, string? data, string? state, string? cache)
    {
        ConfigDirectory = config;
        DataDirectory = data;
        StateDirectory = state;
        CacheDirectory = cache;
    }

    /// <summary>The saved settings' directory, or null when the environment names no home.</summary>
    public string? ConfigDirectory { get; }

    /// <summary>Installed files: the layer and the SDK's run-time subset.</summary>
    public string? DataDirectory { get; }

    /// <summary>The log.</summary>
    public string? StateDirectory { get; }

    /// <summary>
    /// The control sockets of running games: a directory beside the log.
    /// <para>
    /// Not <c>XDG_RUNTIME_DIR</c>, where such sockets usually go: inside the Steam Runtime container, where every
    /// Proton game runs, that is a directory of the container's own with a handful of the host's sockets linked into
    /// it, and a socket a game made there could not be reached by <c>nvhdr ctl</c> outside. The home directory is
    /// the same on both sides. What it costs is that a game which is killed leaves its socket's file behind for
    /// longer than a login: the next game to start, and <c>nvhdr ctl</c>, clear such files away.
    /// </para>
    /// </summary>
    public string? ControlDirectory => StateDirectory is null ? null : Path.Combine(StateDirectory, "control");

    /// <summary>
    /// What can be made again: TrueHDR's tables. <c>$XDG_CACHE_HOME/nv-hdr-vk</c>, else <c>~/.cache/nv-hdr-vk</c>; on
    /// Windows <c>%LOCALAPPDATA%\nv-hdr-vk\cache</c>.
    /// </summary>
    public string? CacheDirectory { get; }

    public string? SettingsFile => ConfigDirectory is null ? null : Path.Combine(ConfigDirectory, SettingsFileName);

    /// <summary>Where <c>nvhdr install</c> puts the layer's library.</summary>
    public string? InstalledLayerLibrary => DataDirectory is null ? null : Path.Combine(DataDirectory, Install.LayerInstall.LibraryFileName);

    /// <summary>
    /// Where the Vulkan loader looks for a user's implicit layers: <c>vulkan/implicit_layer.d</c> beside this project's
    /// own data directory (<c>~/.local/share/vulkan/implicit_layer.d</c>).
    /// </summary>
    public string? ImplicitLayerDirectory =>
        DataDirectory is null || Path.GetDirectoryName(DataDirectory) is not { } dataHome ? null : Path.Combine(dataHome, "vulkan", "implicit_layer.d");

    /// <summary>The layer's manifest as installed.</summary>
    public string? InstalledLayerManifest => ImplicitLayerDirectory is null ? null : Path.Combine(ImplicitLayerDirectory, Install.LayerInstall.ManifestFileName);

    /// <summary>
    /// Where <c>nvhdr install</c> puts <c>nvhdr</c> itself: beside the layer's library, which starts it from there to
    /// build TrueHDR's tables.
    /// </summary>
    public string? InstalledBuilder => DataDirectory is null ? null : Path.Combine(DataDirectory, Install.LayerInstall.BuilderFileName);

    /// <summary>Dear ImGui's library beside the installed layer, which loads it when the menu is first opened.</summary>
    public string? InstalledMenuLibrary => DataDirectory is null ? null : Path.Combine(DataDirectory, Install.LayerInstall.MenuLibraryFileName);

    /// <summary>The SDK's run-time subset as <c>nvhdr install</c> lays it out.</summary>
    public string? InstalledSdkDirectory => DataDirectory is null ? null : Path.Combine(DataDirectory, "sdk");

    public static SettingsPaths From(Func<string, string?> environment, bool windows)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (windows)
        {
            var roaming = Absolute(environment("APPDATA"));
            var local = Absolute(environment("LOCALAPPDATA")) ?? roaming;
            return new SettingsPaths(Under(roaming), Under(local), Under(local), Under(local) is { } data ? Path.Combine(data, "cache") : null);
        }

        var home = Absolute(environment("HOME"));
        return new SettingsPaths(
            Under(Absolute(environment("XDG_CONFIG_HOME")) ?? Home(home, ".config")),
            Under(Absolute(environment("XDG_DATA_HOME")) ?? Home(home, ".local", "share")),
            Under(Absolute(environment("XDG_STATE_HOME")) ?? Home(home, ".local", "state")),
            Under(Absolute(environment("XDG_CACHE_HOME")) ?? Home(home, ".cache")));
    }

    /// <summary>The paths for this process.</summary>
    public static SettingsPaths ForCurrentProcess() => From(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows());

    // The XDG specification: a relative path in one of these variables is invalid and is to be ignored.
    private static string? Absolute(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) ? path : null;

    private static string? Home(string? home, params ReadOnlySpan<string> parts)
    {
        if (home is null)
        {
            return null;
        }

        var path = home;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
        }

        return path;
    }

    private static string? Under(string? directory) => directory is null ? null : Path.Combine(directory, DirectoryName);
}
