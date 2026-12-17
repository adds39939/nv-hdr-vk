using System.Globalization;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Cli;

/// <summary><c>nvhdr settings show | set | unset | keys | path</c>.</summary>
internal static class SettingsCommand
{
    private const string NoHome = "No settings file location: neither XDG_CONFIG_HOME nor HOME is set. Use --settings <file>.";

    public static int Run(Arguments args, CliHost host)
    {
        var action = args.Required("what to do with the settings: show, set, unset, keys or path");
        switch (action)
        {
            case "path":
                {
                    var path = Path(args, host);
                    args.EnsureAllConsumed();
                    host.Out.WriteLine(path ?? throw new UsageException(NoHome));
                    return CommandDispatcher.ExitOk;
                }

            case "keys":
                args.EnsureAllConsumed();
                foreach (var name in SettingsKeys.Names)
                {
                    host.Out.WriteLine($"{name,-24} {SettingsKeys.EnvironmentName(name) ?? "",-28} {SettingsKeys.Accepts(name)}");
                }

                return CommandDispatcher.ExitOk;

            case "show":
                {
                    var path = Path(args, host);
                    var game = Game(args);
                    args.EnsureAllConsumed();
                    return Show(path, game, host);
                }

            case "set":
                {
                    var path = Path(args, host);
                    var game = Game(args);
                    var name = args.Required("the setting's name");
                    var value = args.Required($"a value for {name}");
                    args.EnsureAllConsumed();

                    // What is saved must mean the same from any directory: a game's working directory is its own.
                    if (name == "sdk.path" && value.Trim().Length > 0)
                    {
                        value = System.IO.Path.GetFullPath(value.Trim());
                    }

                    return Change(path, host, file => SettingsKeys.TrySet(file, game, name, value));
                }

            case "unset":
                {
                    var path = Path(args, host);
                    var game = Game(args);
                    var name = args.Required("the setting's name");
                    args.EnsureAllConsumed();
                    return Change(path, host, file => SettingsKeys.TryUnset(file, game, name));
                }

            default:
                throw new UsageException($"Unknown settings action '{action}': expected show, set, unset, keys or path.");
        }
    }

    /// <summary>
    /// A profile's name as it is looked up when a game runs: an executable's file name, or <c>steam:</c> and an app
    /// id. Anything else could be saved but would never match a game, so it is refused.
    /// </summary>
    internal static string ProfileName(string name)
    {
        if (name.StartsWith(GameIdentity.SteamPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = name.AsSpan(GameIdentity.SteamPrefix.Length);
            return ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number != 0
                ? GameIdentity.SteamPrefix + number.ToString(CultureInfo.InvariantCulture)
                : throw new UsageException($"'{name}' is not a profile name: after 'steam:' comes the app id, a number.");
        }

        return name.AsSpan().ContainsAny('/', '\\') || string.IsNullOrWhiteSpace(name)
            ? throw new UsageException($"'{name}' is not a profile name: give the executable's file name without its directory (Game.exe, vkcube), or steam:<app id>.")
            : name;
    }

    /// <summary>The game a profile name stands for.</summary>
    internal static GameIdentity Identity(string? profile) => profile is null ? GameIdentity.None
        : profile.StartsWith(GameIdentity.SteamPrefix, StringComparison.Ordinal) ? new GameIdentity(null, profile[GameIdentity.SteamPrefix.Length..])
        : new GameIdentity(profile, null);

    private static string? Path(Arguments args, CliHost host) => args.Option("settings") ?? host.Paths.SettingsFile;

    private static string? Game(Arguments args) => args.Option("game") is { } name ? ProfileName(name) : null;

    private static int Show(string? path, string? game, CliHost host)
    {
        var loaded = SettingsStore.Load(path);
        if (loaded.Error is not null)
        {
            host.Error.WriteLine($"nvhdr: {path} is not usable, so the defaults apply: {loaded.Error}");
        }

        var notes = new List<string>();
        foreach (var unknown in loaded.Unknown)
        {
            notes.Add($"{unknown} in {path} is not a setting this version knows; it is ignored");
        }

        var environment = EnvironmentOverrides.Parse(host.Environment, notes);
        var resolved = SettingsResolver.Resolve(loaded.File, Identity(game), environment, null, notes);

        var view = new SettingsFile
        {
            Hdr = HdrOverrides.From(resolved.Hdr),
            Hotkeys = new HotkeySettings
            {
                Menu = resolved.MenuKey.ToString(),
                Toggle = resolved.ToggleKey.ToString(),
            },
            Overlay = new OverlaySettings
            {
                Scale = resolved.Overlay.Scale,
                Position = resolved.Overlay.Position,
                BrightnessNits = resolved.Overlay.BrightnessNits,
                Opacity = resolved.Overlay.Opacity,
                PointerScale = resolved.Overlay.PointerScale,
            },
            Sdk = new SdkSettings { Path = resolved.SdkPath },
        };

        // For one game the profiles are already folded into hdr; otherwise list them as saved.
        if (game is null)
        {
            foreach (var (name, profile) in loaded.File.Games)
            {
                view.Games[name] = profile;
            }
        }

        host.Out.WriteLine(SettingsSerializer.Serialize(view));
        foreach (var note in notes)
        {
            host.Error.WriteLine($"nvhdr: note: {note}");
        }

        return loaded.Error is null ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    private static int Change(string? path, CliHost host, Func<SettingsFile, string?> change)
    {
        if (path is null)
        {
            throw new UsageException(NoHome);
        }

        // Saving writes the file afresh. Whatever of the user's would not survive that is a reason to leave it alone.
        var loaded = SettingsStore.Load(path);
        if (loaded.WhyNotToOverwrite is { } reason)
        {
            host.Error.WriteLine($"nvhdr: {path} was left as it is: {reason}. Edit it by hand, or use another file with --settings.");
            return CommandDispatcher.ExitCheckFailed;
        }

        if (change(loaded.File) is { } problem)
        {
            throw new UsageException(problem);
        }

        try
        {
            SettingsStore.Save(path, loaded.File);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: {path} could not be written: {e.Message.ReplaceLineEndings(" ").Trim()}");
            return CommandDispatcher.ExitCheckFailed;
        }

        return CommandDispatcher.ExitOk;
    }
}
