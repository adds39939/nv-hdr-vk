using System.Reflection;

namespace NvHdrVk.Cli;

internal static class CommandDispatcher
{
    public const int ExitOk = 0;

    /// <summary>The command ran and the answer is "no": doctor found a problem, a settings file is unusable.</summary>
    public const int ExitCheckFailed = 1;

    public const int ExitUsage = 2;

    /// <summary>A bug: an exception nothing else handled. EX_SOFTWARE in sysexits.h.</summary>
    public const int ExitInternalError = 70;

    private const string Usage =
        """
        nvhdr - nv-hdr-vk: SDR to HDR for Vulkan games on Linux, with NVIDIA TrueHDR

        Usage:
          nvhdr doctor                      Check this machine: GPU and driver, the NVIDIA VFX SDK, the layer, the
                                            desktop session, each output's HDR state, the settings file. Exit 1
                                            when something is missing
          nvhdr install [--layer <file>] [--sdk <directory> | --no-sdk]
                                            Install the Vulkan layer for this user: the library under
                                            ~/.local/share/nv-hdr-vk, this program beside it (the layer runs it
                                            to build TrueHDR's tables) and the layer's manifest under
                                            ~/.local/share/vulkan/implicit_layer.d. A game uses it when started
                                            with NV_HDR_VK=1 (Steam launch options: NV_HDR_VK=1 %command%). The files
                                            TrueHDR loads of NVIDIA's VFX SDK (about 120 MiB) are copied there too,
                                            from --sdk or wherever an SDK is found, so that a game inside the Steam
                                            Runtime's container finds them; on a machine without the SDK they are
                                            downloaded from NVIDIA, as fetch-sdk does
          nvhdr fetch-sdk [--wheel <file> | --ngc [--version <v>] | --core-archive <file> --feature-archive <file>]
                                            Get the files TrueHDR loads of NVIDIA's VFX SDK and install them: from
                                            NVIDIA's nvidia-vfx wheel on NVIDIA's package index (423 MiB, no account
                                            needed), or that wheel downloaded already; or from NGC with the NGC CLI
                                            (ngc, and an NGC account's key), or the two archives NGC gives. NVIDIA's
                                            licence terms apply to them
          nvhdr uninstall                   Remove those files and the cache of tables. Settings are kept
          nvhdr settings show [--game <g>]  The settings in force, as JSON: defaults, the settings file, the game's
                                            profile and NV_HDR_VK_* variables, in that order
          nvhdr settings set [--game <g>] <name> <value>
                                            Save one setting, for every game or for one
          nvhdr settings unset [--game <g>] <name>
                                            Return one setting to its default
          nvhdr settings keys               Every setting's name, its NV_HDR_VK_ variable and the values it takes
          nvhdr settings path               Where the settings file is
          nvhdr ctl list                    The games running with the layer now: process id, executable, profile,
                                            what converts them
          nvhdr ctl [--pid <n>] status      One running game's state. --pid says which game when there are several
          nvhdr ctl [--pid <n>] get [<name>]
                                            The settings in force in the running game, or one of them
          nvhdr ctl [--pid <n>] set <name> <value>
                                            Change an hdr. setting in the running game, from its next frame and
                                            until it ends
          nvhdr ctl [--pid <n>] unset [<name>]
                                            Take that change back, or all of them
          nvhdr ctl [--pid <n>] toggle      Conversion on or off
          nvhdr ctl [--pid <n>] save [--game]
                                            Save the changes made to the running game: for every game, or with
                                            --game into that game's profile
          nvhdr ctl [--pid <n>] menu [open|close]
                                            Open or close the menu drawn over the game, as its hotkey does
          nvhdr ctl [--pid <n>] dump-frame [<path prefix>]
                                            Write a frame as the game presented it and as it was converted
          nvhdr convert <picture.png> --output <file> [--game <g>]
                                            One SDR picture through TrueHDR with the settings a game would get.
                                            The output's extension says what is written: .png (16 bits, marked as
                                            BT.2020 PQ, for a viewer that shows HDR), .r10 (the 10-bit words as an
                                            HDR10 swapchain takes them) or .rgb48 (16-bit samples)
          nvhdr convert <frames> --raw <w>x<h> --output <file> [--stats <file>] [--frames <n>]
                                            A clip: raw RGBA frames in, raw r10 or rgb48 frames out. '-' is
                                            standard input or output (then say --format r10 or rgb48), so FFmpeg
                                            can decode on one side and encode on the other. --stats writes each
                                            frame's mean and peak luminance as CSV
          nvhdr bench [--sizes <w>x<h>,...] [--runs <n>] [--output <file>]
                                            What TrueHDR costs on this machine, as Markdown: the GPU time of a run
                                            at each size with debanding on and off, loading, memory
          nvhdr --version
          nvhdr --help

        Options for settings (and, where they apply, for convert, bench and doctor):
          --game <g>        A game's profile: its executable's file name (Game.exe, vkcube) or steam:<app id>.
                            Only the hdr. settings exist per game
          --settings <file> Use this file instead of the saved settings
          --                Ends the options: what follows is taken as it is, even if it begins with dashes

        A setting can also be given for one launch through its NV_HDR_VK_ variable; 'nvhdr settings keys' lists them.
        'set' and 'unset' write the file afresh, so they leave alone a file that has comments or anything this
        version does not understand.

        Settings are saved in $XDG_CONFIG_HOME/nv-hdr-vk/settings.json (~/.config/nv-hdr-vk/settings.json).

        'ctl' reaches a game through a socket of its own in $XDG_STATE_HOME/nv-hdr-vk/control
        (~/.local/state/nv-hdr-vk/control), beside the layer's log. A game answers when it
        presents a frame; one that does not within 2 seconds is reported and not waited for.

        """;

    public static string Version =>
        typeof(CommandDispatcher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    public static int Run(string[] args, CliHost host)
    {
        if (args.Length == 0)
        {
            host.Out.Write(Usage);
            return ExitUsage;
        }

        // Help wherever it is asked for ("nvhdr settings --help"), up to a "--" that ends the options.
        var options = args.AsSpan();
        var end = options.IndexOf("--");
        if (args[0] == "help" || (end < 0 ? options : options[..end]).ContainsAny("-h", "--help"))
        {
            host.Out.Write(Usage);
            return ExitOk;
        }

        if (args[0] is "--version" or "version")
        {
            host.Out.WriteLine($"nvhdr {Version}");
            return ExitOk;
        }

        try
        {
            var switches = args[0] switch
            {
                BuildTableCommand.CommandName => BuildTableCommand.Switches,
                CtlCommand.CommandName => CtlCommand.Switches,
                "install" => InstallCommand.Switches,
                FetchSdkCommand.CommandName => FetchSdkCommand.Switches,
                _ => default(ReadOnlySpan<string>),
            };
            var rest = new Arguments(args.AsSpan(1), switches);
            return args[0] switch
            {
                "settings" => SettingsCommand.Run(rest, host),
                CtlCommand.CommandName => CtlCommand.Run(rest, host),
                "doctor" => DoctorCommand.Run(rest, host),
                "install" => InstallCommand.Install(rest, host),
                "uninstall" => InstallCommand.Uninstall(rest, host),
                FetchSdkCommand.CommandName => FetchSdkCommand.Run(rest, host),
                "convert" => ConvertCommand.Run(rest, host),
                "bench" => BenchCommand.Run(rest, host),
                TrueHdrCheck.CommandName => TrueHdrCheck.Run(rest, host),
                BuildTableCommand.CommandName => BuildTableCommand.Run(rest, host),
                _ => throw new UsageException($"Unknown command '{args[0]}'."),
            };
        }
        catch (UsageException e)
        {
            host.Error.WriteLine($"nvhdr: {e.Message}");
            host.Error.WriteLine("Run 'nvhdr --help' for usage.");
            return ExitUsage;
        }
        catch (Exception e)
        {
            // Last-chance handler: one line and an exit code instead of an unhandled-exception crash (exit 134).
            host.Error.WriteLine($"nvhdr: internal error: {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ").Trim()}");
            return ExitInternalError;
        }
    }
}
