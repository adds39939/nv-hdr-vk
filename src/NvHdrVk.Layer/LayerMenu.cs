using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Overlay;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;
using NvVkCommon.Overlay;

namespace NvHdrVk.Layer;

/// <summary>A present, as the menu is told of it.</summary>
/// <param name="Device">The device it is on.</param>
/// <param name="Converted">Which of the present's swapchains may get the menu: the converted ones, or the ones left as the game asked.</param>
internal readonly record struct MenuPresent(DeviceState Device, bool Converted);

/// <summary>
/// The menu drawn over the game: opened and closed by its hotkey or by <c>nvhdr ctl menu</c>, and while it is open
/// drawn into every frame of one swapchain. On a converted one that is after the conversion and in the same
/// submission, in HDR10; on one the layer left as the game asked it is a submission of its own before the present,
/// in the game's own format, and the menu says why the game is not converted.
/// <para>
/// What a menu over a game is, its keys, its pointer and its frames, is <see cref="GameMenu{TMenu, THost, TPresent}"/>.
/// This is what nv-hdr-vk's is told: where its swapchains and its settings are, and what <see cref="HdrMenu"/> says.
/// </para>
/// </summary>
internal sealed class LayerMenu : GameMenu<HdrMenu, KeptSwapchain, MenuPresent>
{
    /// <summary>Names Dear ImGui's library, for a layer that is run from where it was built and for tests.</summary>
    public const string LibraryVariable = "NV_HDR_VK_MENU_LIBRARY";

    /// <summary>TrueHDR's table on the GPU: every one of 256 cubed colours, four bytes each.</summary>
    private const long TableBytes = 256L * 256 * 256 * 4;

    /// <summary>The settings this frame of the menu began with.</summary>
    private ResolvedSettings? _read;

    /// <summary>Why TrueHDR could not be had, as the status page says it now: null while it does not.</summary>
    private string? _unavailable;

    private int _pattern;

    private LayerMenu()
        : base("nv-hdr-vk", LibraryVariable, "nvhdr install")
    {
    }

    /// <summary>The one menu of this process.</summary>
    public static LayerMenu Instance { get; } = new();

    protected override string? DataDirectory => LayerRuntime.Paths?.DataDirectory;

    protected override IMenuSettings? Settings => LayerControl.Live;

    /// <summary>
    /// The calibration pattern the menu's last frame drew over <paramref name="swapchain"/>'s picture: none while the
    /// menu is closed, on a swapchain the menu is not shown on, and on one it has moved to and not yet drawn on.
    /// </summary>
    public CalibrationPattern PatternOn(KeptSwapchain swapchain) =>
        IsOpen && IsShownOn(swapchain) ? (CalibrationPattern)Volatile.Read(ref _pattern) : CalibrationPattern.None;

    protected override HdrMenu CreateModel() => new();

    protected override KeptSwapchain? Find(MenuPresent present, nint swapchain) =>
        present.Converted ? present.Device.Swapchains.Find(swapchain) : present.Device.Plain.Find(swapchain);

    protected override string NameOf(MenuPresent present, KeptSwapchain swapchain) => $"d{present.Device.Number}-s{swapchain.Number}";

    protected override MenuRenderer CreateRenderer(MenuPresent present, KeptSwapchain swapchain)
    {
        // The target first: making it makes the device's resources, where there were none yet.
        var target = swapchain.CreateMenuTarget(present.Device);
        return MenuRenderer.Create(present.Device.Resources!.Device, target);
    }

    /// <summary>Nothing has been drawn on this one yet: no pattern is on it until a frame says so.</summary>
    protected override void OnMoved() => Volatile.Write(ref _pattern, 0);

    protected override void OnFrame(HdrMenu menu) => Volatile.Write(ref _pattern, (int)menu.Showing);

    protected override void Read(HdrMenu menu)
    {
        if (LayerControl.Live?.Current is not { } current)
        {
            return;
        }

        _read = current;
        menu.Hdr = current.Hdr;
        menu.Overlay = current.Overlay;
        menu.SetKey(Hotkey.Menu, current.MenuKey);
        menu.SetKey(Hotkey.Toggle, current.ToggleKey);
        menu.Display = LayerControl.Display;
    }

    protected override ControlResult? Take(HdrMenu menu)
    {
        // Against what was read, not what is in force by now: what another thread's present changed meanwhile is not
        // the person's to take back.
        if (LayerControl.Live is not { } live || _read is not { } read || (menu.Hdr == read.Hdr && menu.Overlay == read.Overlay))
        {
            return null;
        }

        // The frame the menu is drawn into is converted with them.
        return live.Take(menu.Hdr, menu.Overlay);
    }

    /// <summary>The status page: the lines that say what the swapchain is when it is a new one, and the figures.</summary>
    protected override void Describe(MenuPresent present, KeptSwapchain swapchain, HdrMenu menu, bool anew, float? framesPerSecond)
    {
        var state = present.Device;
        var converted = swapchain as SwapchainState;
        if (anew)
        {
            _unavailable = null;
            menu.Game.Set(LayerControl.Live?.Game.ExecutableName ?? LayerControl.Live?.Game.SteamKey ?? string.Empty);
            if (converted is not null)
            {
                menu.Source.Set($"{converted.Binding.Info.SourceFormat}, as the game draws it");
                menu.Target.Set("HDR10: BT.2020 with the PQ curve, 10 bits");
                menu.Reason.Clear();
                menu.Advice.Clear();
            }
            else if (swapchain is PlainSwapchain plain)
            {
                // Left as the game asked: what it is, and the sentence that says why.
                menu.Source.Set($"{plain.Format} in {plain.ColorSpace}, as the game asked");
                menu.Target.Clear();
                menu.Reason.Set($"This game is not converted. {plain.Refusal.Why()}");
                menu.Advice.Set(plain.Refusal.Advice());
            }
        }

        // TrueHDR converts where its table is in use. Otherwise the picture is SDR inside HDR: with conversion off,
        // while the table is on its way, and when it cannot be had, which the page then says why.
        var trueHdr = TrueHdrState.SwitchedOff;
        if (converted is not null && LayerControl.Live is { Current.Hdr.Enabled: true })
        {
            trueHdr = converted.Binding.Table is not null ? TrueHdrState.Converting : TrueHdrState.Waiting;
            if (trueHdr == TrueHdrState.Waiting && state.Resources?.Tables.Failure is { } failure)
            {
                trueHdr = TrueHdrState.Unavailable;
                if (!ReferenceEquals(failure, _unavailable))
                {
                    menu.Reason.Set($"TrueHDR does not convert: {failure}. The picture is SDR inside HDR.");
                    menu.Advice.Set("nvhdr doctor says what is missing; the layer's log has the rest.");
                    _unavailable = failure;
                }
            }
        }

        if (trueHdr != TrueHdrState.Unavailable && _unavailable is not null && converted is not null)
        {
            menu.Reason.Clear();
            menu.Advice.Clear();
            _unavailable = null;
        }

        menu.Status = new MenuStatus
        {
            Width = swapchain.Width,
            Height = swapchain.Height,
            Converting = converted is not null,
            TrueHdr = trueHdr,

            // What a conversion adds to a present. Where nothing is converted there is no such figure: the presents
            // go down as they are, but for the menu's own drawing while it is open.
            PresentMedianNs = converted is not null ? state.ConvertedStats.PercentileNs(0.5) : 0,
            PresentHighNs = converted is not null ? state.ConvertedStats.PercentileNs(0.99) : 0,
            FramesPerSecond = framesPerSecond ?? menu.Status.FramesPerSecond,

            // What the layer itself holds on the GPU for this swapchain: the pictures the game draws into in place
            // of the real ones, four bytes a pixel, and TrueHDR's table while it converts.
            GpuMemoryBytes = converted is null ? 0
                : ((long)converted.Proxies.Length * swapchain.Width * swapchain.Height * 4) + (converted.Binding.Table is not null ? TableBytes : 0),
        };
    }

    protected override ControlResult Note(string what, ControlResult result) => LayerControl.Note(what, result);

    protected override void Log(string line, bool warning) => LayerLog.Buffer.Write(warning ? LogLevel.Warning : LogLevel.Info, $"{line}");
}
