using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;
using NvVkCommon.Input;
using NvVkCommon.Overlay;

namespace NvHdrVk.Layer;

/// <summary>
/// How a running game is told things from outside it: the control socket <c>nvhdr ctl</c> talks to, and the hotkeys.
/// <para>
/// Both are looked at by the thread that presents, between the game's call and the conversion: a change made here
/// is in the settings the same present reads. Nothing here waits: the socket is polled without blocking, and so are
/// the keyboards. Nothing starts a thread but the menu's capture of the keyboard and the pointer, which has a timer while
/// it lasts (<see cref="GameMenu.CaptureTimeoutMs"/>). Neither is looked at with every present: the socket twenty times a
/// second while nobody is connected to it, the keyboards sixty times (see <see cref="IdleSocketIntervalNs"/> and
/// <see cref="KeyboardIntervalNs"/> for why).
/// </para>
/// <para>
/// Nothing is made until the game has a swapchain. One the layer converts gets the socket and the keyboard, and so
/// does one it had to leave as the game asked (a game that does its own HDR, a display without it): that game is
/// asked why with <c>nvhdr ctl status</c>, and its menu opens and says why. A layer told to pass everything through
/// (<c>NV_HDR_VK_PASS_THROUGH</c>) makes neither.
/// </para>
/// <para>
/// A request or a hotkey allocates a little (a few hundred bytes: the new settings and the snapshot that publishes
/// them, see <see cref="LiveSettings"/>). That is counted here and kept out of what a converted present is said to
/// allocate, which stays nothing: a present that only looks, as all but a handful do, allocates nothing here either.
/// </para>
/// </summary>
internal static class LayerControl
{
    /// <summary>How many changes get a line in the log: somebody dragging a slider does not fill it.</summary>
    public const int ChangesLogged = 64;

    /// <summary>
    /// The socket and the keyboards are looked at this often at most. A game that presents thousands of frames a
    /// second does not pay for a look with each, and nobody presses a key or sends a request that a millisecond
    /// matters to.
    /// </summary>
    public const long LookIntervalNs = ControlServer.MinPollIntervalNs;

    /// <summary>
    /// How often the socket is looked at while nobody is connected to it. A look is a system call, about a
    /// microsecond of a present when the game presents at a display's rate and nothing of it is in the processor's
    /// caches; nobody is connected but for the moment <c>nvhdr ctl</c> runs, and a twentieth of a second more before
    /// its first answer is not noticed. With somebody connected it is looked at every <see cref="LookIntervalNs"/>.
    /// </summary>
    public const long IdleSocketIntervalNs = 50_000_000;

    /// <summary>
    /// How often the keyboards are looked at. A look is a call into the game's window system library and its lock,
    /// most of a microsecond of a present; a hotkey that acts a sixtieth of a second after the key is not late, and
    /// no press is lost in between (a Wayland keyboard's presses wait in its queue; an X11 keyboard is asked what
    /// is down, as often as this). While the menu is open they are looked at with every present: the menu is worked
    /// with them, and a highlight that follows a key a frame late is felt.
    /// </summary>
    public const long KeyboardIntervalNs = 16_000_000;

    /// <summary><see cref="LookIntervalNs"/>, but for tests that present faster than a game and want each present to look: 0 makes every present look at everything.</summary>
    internal static long LookEveryNs { get; set; } = LookIntervalNs;

    /// <summary>How many swapchains <c>status</c> describes.</summary>
    private const int SwapchainsListed = 8;

    private static readonly Lock Gate = new();
    private static LiveSettings? _live;

    /// <summary>The display's most and its reference white, in nits, as two halves; 0 while nothing is known.</summary>
    private static long _display;
    private static Target? _target;
    private static ControlServer? _server;
    private static int _serverProcess;
    private static GameKeyboard[] _keyboards = [];
    private static int _active;
    private static int _polling;
    private static long _lookedNs;
    private static long _socketLookedNs;
    private static long _keysLookedNs;
    private static int _changesLogged;
    private static long _changes;
    private static long _hotkeys;
    private static long _allocated;
    private static long _failures;

    /// <summary>The settings as they are changed while the game runs. Null before the layer has started.</summary>
    public static LiveSettings? Live => Volatile.Read(ref _live);

    /// <summary>The socket this process answers on, or null when it has none.</summary>
    public static string? SocketPath => Volatile.Read(ref _server) is { IsOpen: true } server ? server.SocketPath : null;

    /// <summary>How many changes have been asked for, over the socket or with a hotkey, carried out or refused.</summary>
    public static long Changes => Interlocked.Read(ref _changes);

    /// <summary>How many hotkeys have fired.</summary>
    public static long Hotkeys => Interlocked.Read(ref _hotkeys);

    /// <summary>What looking at the socket and the keyboards has allocated in all: nothing, but for requests and hotkeys.</summary>
    public static long AllocatedBytes => Interlocked.Read(ref _allocated);

    /// <summary>How many keyboards are listened to.</summary>
    public static int Keyboards => Volatile.Read(ref _keyboards).Length;

    /// <summary>Called once, when the layer has read its settings. Makes nothing but the object.</summary>
    /// <param name="live">The settings.</param>
    /// <param name="captureMenu">The menu takes the keyboard and the pointer while it is open (<c>NV_HDR_VK_MENU_CAPTURE</c>).</param>
    public static void Configure(LiveSettings live, bool captureMenu = true)
    {
        lock (Gate)
        {
            _live = live;
            _target = new Target(live);
            LayerMenu.Instance.CaptureWanted = captureMenu;
        }
    }

    /// <summary>
    /// The game has a swapchain, converted or left as it asked: from now on there is something to ask about, and
    /// to change. Starts the socket when this process has none, and the keyboard of the swapchain's surface when a
    /// hotkey is bound.
    /// </summary>
    public static void OnSwapchain(GameSurface? surface)
    {
        try
        {
            lock (Gate)
            {
                if (_live is null)
                {
                    return;
                }

                StartServer();
                if (surface is { KeyboardTried: false })
                {
                    // Tried once for a surface, and only once a key is bound: one bound later (a save reads the
                    // file again) is listened for from the surface's next swapchain.
                    surface.KeyboardTried = StartKeyboard(surface);
                }

                Volatile.Write(ref _active, 1);
            }
        }
#pragma warning disable CA1031 // The game has its swapchain whether or not it can be talked to.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LayerLog.Buffer.Write(LogLevel.Warning, $"control: could not be set up: {e.Message}");
        }
    }

    /// <summary>The game destroys a surface: its keyboard goes first, while the display it listens on is still there.</summary>
    public static void OnSurfaceDestroyed(GameSurface surface) => Take(surface)?.Dispose();

    /// <summary>
    /// The game destroyed an instance and left a surface of it alive, which Vulkan forbids and nothing prevents.
    /// Whether the surface's display is still there cannot be known any more, so its keyboard is not disposed of,
    /// which would speak to the display, but abandoned: no longer looked at, and what it made on the display left
    /// where it is.
    /// </summary>
    public static void OnSurfaceAbandoned(GameSurface surface) => Take(surface)?.Abandon();

    /// <summary>
    /// Takes the surface's keyboard out of what a present looks at. A present that still holds the array from before
    /// may poll it once more: disposal waits for a poll that is under way, and a poll after it does nothing.
    /// </summary>
    private static GameKeyboard? Take(GameSurface surface)
    {
        lock (Gate)
        {
            var keyboard = surface.Keyboard;
            surface.Keyboard = null;
            if (keyboard is not null)
            {
                Volatile.Write(ref _keyboards, Array.FindAll(_keyboards, k => !ReferenceEquals(k, keyboard)));
            }

            return keyboard;
        }
    }

    /// <summary>A device is gone. With the last one the socket goes too: there is nothing left to ask about.</summary>
    public static void OnDeviceGone()
    {
        if (LayerState.Devices.Count != 0)
        {
            return;
        }

        // Nothing presents any more: the desktop's keyboard and pointer are given back now, not when the timer notices.
        LayerMenu.Instance.EndCapture();

        ControlServer? server;
        lock (Gate)
        {
            server = _server;
            _server = null;
            _serverProcess = 0;
            Volatile.Write(ref _active, _keyboards.Length != 0 ? 1 : 0);
        }

        if (server is null)
        {
            return;
        }

        server.Dispose();
        LayerLog.Buffer.Write(LogLevel.Info, $"control: closed: changes={Changes} hotkeys={Hotkeys} control_allocated_bytes={AllocatedBytes} control_failures={Interlocked.Read(ref _failures)}");
        if (LayerMenu.Instance.Summary() is { } menu)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"{menu}");
        }

        LayerLog.Flush();
    }

    /// <summary>
    /// One look at the socket and at the keyboards, by the thread that is about to convert a present. When another
    /// thread is looking at this moment (two devices presenting at once), this one does not: once per present is a
    /// rate, not a promise to each.
    /// </summary>
    /// <returns>The bytes this look allocated: none, unless a request was answered or a hotkey fired.</returns>
    public static long OnPresent(DeviceState device, long nowNs)
    {
        var every = LookEveryNs;
        if (Volatile.Read(ref _active) == 0 || nowNs - Volatile.Read(ref _lookedNs) < every)
        {
            return 0;
        }

        // What is due: the socket seldom while nobody is connected, the keyboards at a display's rate. Most
        // presents of a fast game find neither, and have cost a few comparisons.
        var server = Volatile.Read(ref _server);
        var keyboards = Volatile.Read(ref _keyboards);
        var socketDue = server is not null && (every == 0 || nowNs - Volatile.Read(ref _socketLookedNs) >= IdleSocketIntervalNs || server.HasClients);
        var keysDue = keyboards.Length != 0 && (every == 0 || LayerMenu.Instance.IsOpen || nowNs - Volatile.Read(ref _keysLookedNs) >= KeyboardIntervalNs);
        if ((!socketDue && !keysDue) || Interlocked.CompareExchange(ref _polling, 1, 0) != 0)
        {
            return 0;
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            Volatile.Write(ref _lookedNs, nowNs);
            var target = _target!;
            target.Device = device;
            if (socketDue)
            {
                Volatile.Write(ref _socketLookedNs, nowNs);
                server!.Poll(target, nowNs);
            }

            if (keysDue)
            {
                Volatile.Write(ref _keysLookedNs, nowNs);
                var settings = target.Current;
                var fired = LayerMenu.Instance.Look(keyboards, settings.MenuKey, settings.ToggleKey, nowNs);

                // The first surface the desktop has spoken of: a game has one, as near as makes no difference. Only what
                // a surface is known to be shown at is learned. A surface the desktop has not spoken of yet (a window
                // made again a moment ago) says nothing, and what was known stays.
                var luminance = default(DisplayLuminance);
                for (var i = 0; i < keyboards.Length && !luminance.IsKnown; i++)
                {
                    luminance = keyboards[i].Luminance;
                }

                luminance = LayerRuntime.Treatment.On(luminance);
                if (luminance.IsKnown && luminance != Display)
                {
                    Learn(luminance);
                }

                if (fired != HotkeyActions.None)
                {
                    target.Fire(fired);

                    // A hotkey that closed the menu gives the keyboard back with it, not a poll later.
                    if (!LayerMenu.Instance.IsOpen)
                    {
                        LayerMenu.Instance.EndCapture();
                    }
                }
            }
        }
#pragma warning disable CA1031 // Nothing that goes wrong with a socket or a keyboard is worth a frame.
        catch (Exception)
#pragma warning restore CA1031
        {
            Interlocked.Increment(ref _failures);
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated != 0)
        {
            Interlocked.Add(ref _allocated, allocated);
        }

        return allocated;
    }

    /// <summary>Counts something the menu did to the settings, and says it in the log while changes are few.</summary>
    internal static ControlResult Note(string what, ControlResult result) => Volatile.Read(ref _target) is { } target ? target.Note(what, result) : result;

    /// <summary>
    /// For tests, whose made-up surfaces have no display behind the pointers they give: false keeps the layer from
    /// listening on them (a Wayland listener would follow the pointer, an X11 one would connect to the desktop the
    /// tests run on).
    /// </summary>
    internal static bool ListensToSurfaces { get; set; } = true;

    /// <summary>For tests: a keyboard that is not a window system's.</summary>
    internal static void Attach(GameKeyboard keyboard)
    {
        lock (Gate)
        {
            Volatile.Write(ref _keyboards, [.. _keyboards, keyboard]);
            Volatile.Write(ref _active, 1);
        }
    }

    /// <summary>For tests: takes away what <see cref="Attach"/> added. The keyboard is the caller's to dispose of.</summary>
    internal static void Detach(GameKeyboard keyboard)
    {
        lock (Gate)
        {
            Volatile.Write(ref _keyboards, Array.FindAll(_keyboards, k => !ReferenceEquals(k, keyboard)));
        }
    }

    private static void StartServer()
    {
        // By process and not once: the child of a fork has the parent's server object, which knows it is not the
        // child's and answers nothing there. A child that converts gets a socket under its own number.
        var process = ControlServer.CurrentProcessId();
        if (_serverProcess == process)
        {
            return;
        }

        if (_serverProcess != 0)
        {
            // The child of a fork. The parent's server lets go of the parent's socket here without touching it
            // (left alone, its descriptors would keep the parent's socket answering nobody after the parent is
            // gone), and a look the parent was in the middle of at the fork is no thread's of this process.
            Volatile.Read(ref _server)?.Dispose();
            Volatile.Write(ref _polling, 0);
            LayerMenu.Instance.OnFork();
        }

        _serverProcess = process;
        _server = ControlServer.TryStart(LayerRuntime.Paths?.ControlDirectory, process, out var error);
        if (_server is { } server)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"control: listening on {server.SocketPath}");
        }
        else
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"control: no socket, nvhdr ctl cannot reach this game: {error}");
        }
    }

    /// <summary>False when there was nothing to try: no key is bound.</summary>
    private static bool StartKeyboard(GameSurface surface)
    {
        var settings = _live!.Current;
        if (!ListensToSurfaces || (!settings.MenuKey.IsBound && !settings.ToggleKey.IsBound))
        {
            // No key to wait for: nothing is asked of the game's display.
            return false;
        }

        // An X11 keyboard is heard on a connection of the layer's own, to the display the game's environment names.
        var keyboard = GameKeyboard.TryCreate(surface.WindowSystem, surface.Display, surface.Window, null, followLuminance: true);
        if (keyboard is null)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"hotkeys: none on this {SwapchainHooks.SurfaceName(surface.WindowSystem)} surface: its keyboard cannot be listened to");
            return true;
        }

        surface.Keyboard = keyboard;
        Volatile.Write(ref _keyboards, [.. _keyboards, keyboard]);
        LayerLog.Buffer.Write(LogLevel.Info, $"hotkeys: toggle={Name(settings.ToggleKey)} menu={Name(settings.MenuKey)}, heard on the {SwapchainHooks.SurfaceName(surface.WindowSystem)} surface's keyboard");
        return true;
    }

    private static string Name(KeyChord chord) => chord.IsBound ? chord.ToString() : "none";

    /// <summary>
    /// What the desktop says of the display the game's surface is on, as the keyboard's listener last heard it (the
    /// colour-management protocol, on Wayland): nothing where it does not say.
    /// </summary>
    public static DisplayLuminance Display
    {
        get
        {
            var bits = Volatile.Read(ref _display);
            return LayerRuntime.Treatment.On(new DisplayLuminance((uint)(bits >> 32), (uint)bits));
        }
    }

    /// <summary>
    /// What was learned of the display is forgotten, and the peak follows nothing until a keyboard says again. For
    /// the tests, whose games are all the one process: a game learns of its display and keeps what it learned.
    /// </summary>
    internal static void ForgetDisplay()
    {
        Volatile.Write(ref _display, 0);
        _live?.MatchDisplay(null);
    }

    /// <summary>
    /// The desktop has said what the display shows, or says something else. The peak follows where
    /// nothing states one (<see cref="LiveSettings.MatchDisplay"/>), and the log has what was said: it explains a
    /// picture that is brighter or dimmer than the settings' numbers.
    /// </summary>
    private static void Learn(DisplayLuminance luminance)
    {
        // A change that is being made at this moment is not waited for: the next look tries again.
        var live = _live;
        if (live is null || !live.MatchDisplay(luminance.PeakSetting).Succeeded)
        {
            return;
        }

        Volatile.Write(ref _display, ((long)(uint)luminance.MaxNits << 32) | (uint)luminance.ReferenceNits);
        var peak = live.Current.Hdr.PeakNits;
        var match = luminance.PeakSetting ?? 0;
        LayerLog.Buffer.Write(LogLevel.Info, $"display: the desktop shows {(int)luminance.PictureReference} nits of the picture at {(int)luminance.ReferenceNits} and the display's peak is {(int)luminance.MaxNits} nits, reached at {(int)MathF.Round(luminance.PeakInPictureNits)} of the picture's");
        if (luminance.Compressed)
        {
            // KWin takes a Windows application's peak from kwinrc, whatever the layer's metadata says.
            LayerLog.Buffer.Write(LogLevel.Warning, $"display: KWin fits this game's {(int)luminance.PictureMaxNits} nits into the display's {(int)luminance.MaxNits}, mid-tones too: tick \"Assume Windows HDR applications are calibrated for this screen\" in KDE's HDR calibration");
        }
        if (!live.FollowsDisplay)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"display: hdr.peakNits is {peak} and is not to follow the display ({EnvironmentOverrides.MatchDisplayVariable}): {match} would match it");
        }
        else if (peak == match)
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"display: hdr.peakNits is {peak}, which matches it");
        }
        else
        {
            LayerLog.Buffer.Write(LogLevel.Info, $"display: hdr.peakNits is {peak}, as it was set: {match} would match the display");
        }
    }

    /// <summary>What the socket's requests and the hotkeys act on: the live settings, and the layer's own state.</summary>
    private sealed class Target(LiveSettings live) : IControlTarget
    {
        /// <summary>The device whose present is looking: what "now" means in a log line.</summary>
        public DeviceState? Device { get; set; }

        public ResolvedSettings Current => live.Current;

        public void Status(ICollection<string> lines)
        {
            lines.Add($"pid={ControlServer.CurrentProcessId()}");
            live.AddStatus(lines);
            lines.Add($"layer={typeof(LayerControl).Assembly.GetName().Version?.ToString(3)}");

            var devices = LayerState.Devices.Values();
            var hdr = live.Current.Hdr;
            var converted = 0;
            var leftAlone = 0;
            string? table = null;
            string? noTrueHdr = null;
            foreach (var device in devices)
            {
                foreach (var swapchain in device.Swapchains.Values())
                {
                    if (++converted > SwapchainsListed)
                    {
                        continue;
                    }

                    // What converts it now: TrueHDR where its table is in use, and otherwise nothing, SDR being shown
                    // inside HDR as it is.
                    var info = swapchain.Binding.Info;
                    var converter = hdr.Enabled && swapchain.Binding.Table is not null ? "trueHdr" : "sdrInHdr";
                    lines.Add($"swapchain=d{device.Number}-s{swapchain.Number} {info.Width}x{info.Height} {info.SourceFormat.ToString()} converter={converter} presents={swapchain.Presents}");
                }

                foreach (var plain in device.Plain.Values())
                {
                    if (++leftAlone <= SwapchainsListed)
                    {
                        lines.Add($"left_alone=d{device.Number}-s{plain.Number} {plain.Width}x{plain.Height} {plain.Format} reason={plain.Refusal.Code()}");
                        lines.Add($"why=d{device.Number}-s{plain.Number} {plain.Refusal.Describe()}");
                    }
                }

                if (device.Resources?.Tables is { } tables)
                {
                    table ??= tables.Current is not null ? "in use" : tables.IsBusy ? "being made" : tables.TableFailures != 0 ? "failed" : null;
                    noTrueHdr ??= hdr.Enabled ? tables.Failure : null;
                }
            }

            lines.Add($"converted_swapchains={converted}");
            lines.Add($"truehdr_table={table ?? "none"}");
            if (noTrueHdr is not null)
            {
                lines.Add($"truehdr_failure={noTrueHdr}");
            }
            lines.Add($"hotkey_keyboards={Keyboards}");
            lines.Add(Display is { IsKnown: true } display
                ? string.Create(CultureInfo.InvariantCulture, $"display=max {display.MaxNits:0} reference {display.ReferenceNits:0} picture_reference {display.PictureReference:0} peak_here {display.PeakInPictureNits:0} matching_peak_nits {display.PeakSetting}")
                : "display=unknown");
            LayerMenu.Instance.AddStatus(lines);
            if (LayerRuntime.DumpRequested)
            {
                lines.Add("dump=pending");
            }
            else if (LayerRuntime.RequestedDumpFailure is { } failure)
            {
                lines.Add($"dump_failure={failure}");
            }
            else if (LayerRuntime.LastRequestedDump is { } dump)
            {
                lines.Add($"dump={dump}");
            }
        }

        public ControlResult Set(string key, string value) => Note($"set {key} {value}", live.Set(key, value));

        public ControlResult Unset(string? key) => Note(key is null ? "unset" : $"unset {key}", live.Unset(key));

        public ControlResult Toggle() => Note("toggle", live.Toggle());

        public ControlResult Save(bool game) => Note(game ? "save game" : "save", live.Save(game));

        public ControlResult DumpFrame(string? prefix) => Note("dump-frame", AskForFrame(prefix));

        public ControlResult Menu(string? action) => Note(action is null ? "menu" : $"menu {action}", LayerMenu.Instance.Set(action is null ? null : action == "open"));

        public void Fire(HotkeyActions fired)
        {
            if ((fired & HotkeyActions.Menu) != 0)
            {
                Interlocked.Increment(ref _hotkeys);
                Note("hotkey menu", LayerMenu.Instance.Set(null));
            }

            if ((fired & HotkeyActions.Toggle) != 0)
            {
                Interlocked.Increment(ref _hotkeys);
                Note("hotkey toggle", live.Toggle());
            }
        }

        private ControlResult AskForFrame(string? prefix)
        {
            var readable = false;
            foreach (var device in LayerState.Devices.Values())
            {
                foreach (var swapchain in device.Swapchains.Values())
                {
                    readable |= swapchain.Binding.Info.CanCapture;
                }
            }

            if (!readable)
            {
                return ControlResult.Error("no converted swapchain here can be read back: the surface does not let its images be copied from");
            }

            if (prefix is null)
            {
                if (LayerRuntime.Paths?.StateDirectory is not { } state)
                {
                    return ControlResult.Error("there is nowhere to write it: give a path prefix");
                }

                prefix = Path.Combine(state, "frames", $"{live.Game.ExecutableName ?? "game"}-{ControlServer.CurrentProcessId()}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-");
            }

            try
            {
                if (Path.GetDirectoryName(prefix) is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return ControlResult.Error($"{prefix} cannot be written to: {e.Message}");
            }

            LayerRuntime.RequestDump(prefix);
            return ControlResult.Ok(prefix);
        }

        /// <summary>Counts a change, and says it in the log while changes are few.</summary>
        public ControlResult Note(string what, ControlResult result)
        {
            Interlocked.Increment(ref _changes);
            if (Interlocked.Increment(ref _changesLogged) <= ChangesLogged)
            {
                var device = Device;
                var present = device is null ? 0 : device.Stats.Presents + device.ConvertedStats.Presents + 1;
                LayerLog.Buffer.Write(
                    result.Succeeded ? LogLevel.Info : LogLevel.Warning,
                    $"control: {what} at present {present} of device {device?.Number ?? 0}: {(result.Succeeded ? "ok" : "refused")}{(result.Text is { Length: > 0 } text ? $" {text}" : string.Empty)}");
            }

            return result;
        }
    }
}
