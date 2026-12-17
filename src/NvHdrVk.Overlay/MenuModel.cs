using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Overlay;

/// <summary>Every value the menu shows and lets a person change.</summary>
public enum MenuSetting
{
    Enabled = 0,
    PeakNits,
    MiddleGrey,
    Contrast,
    Saturation,
    Debanding,
    Compare,
    MenuScale,
    MenuPosition,
    MenuBrightnessAsPaperWhite,
    MenuBrightnessNits,
    MenuOpacity,
    MenuPointerScale,

    /// <summary>The key that opens and closes the menu: 1 while its control listens for a new one.</summary>
    MenuKey,

    /// <summary>The key that switches conversion on and off: 1 while its control listens for a new one.</summary>
    ToggleKey,

    /// <summary>The pattern of the calibration page: a <see cref="CalibrationPattern"/>. Not a setting that is kept.</summary>
    Pattern,
}

/// <summary>What the calibration page draws over the game's picture, while it is the page that is open.</summary>
public enum CalibrationPattern
{
    None = 0,

    /// <summary>
    /// A square at the peak setting inside a field at <see cref="MenuModel.PatternFieldNits"/>: where the display
    /// shows no more than its own peak, the square is gone once the setting has reached it.
    /// </summary>
    Peak,

    /// <summary>
    /// TrueHDR's middle grey beside the middle grey of the desktop's own white: 203 nits of a picture is what a desktop
    /// that follows the colour-management protocol shows its own white windows at.
    /// </summary>
    Brightness,
}

/// <summary>How a value is changed.</summary>
public enum MenuControlKind
{
    /// <summary>On or off: 1 or 0.</summary>
    Toggle = 0,

    /// <summary>One of a few names: its place among <see cref="MenuControl.Choice"/>.</summary>
    Choice,

    /// <summary>A number between two limits, in steps.</summary>
    Slider,

    /// <summary>
    /// A hotkey, shown by its name (<see cref="MenuModel.KeyName"/>). Pressed, it listens for the next key pressed,
    /// which the host hears and makes the hotkey: 1 while it listens, 0 otherwise.
    /// </summary>
    Key,
}

/// <summary>The menu's pages.</summary>
public enum MenuPage
{
    Picture = 0,
    Status,
    Menu,

    /// <summary>Matching the peak and the brightness to the display, by what the desktop says and by eye.</summary>
    Calibrate,
}

/// <summary>What a person asked of the menu in a frame, other than a value.</summary>
[Flags]
public enum MenuRequests
{
    None = 0,

    /// <summary>Write the changes into this game's profile.</summary>
    SaveForGame = 1,

    /// <summary>Write the changes into the settings of every game.</summary>
    SaveForAll = 2,

    /// <summary>Take back every change made while the game runs.</summary>
    Reset = 4,

    /// <summary>Close the menu.</summary>
    Close = 8,

    /// <summary>Bring back the default keys of the menu and of conversion.</summary>
    DefaultKeys = 16,
}

/// <summary>Where TrueHDR is with a converted picture.</summary>
public enum TrueHdrState
{
    /// <summary>TrueHDR converts the picture.</summary>
    Converting = 0,

    /// <summary>Conversion is switched off: the picture is SDR inside HDR.</summary>
    SwitchedOff,

    /// <summary>TrueHDR's table for the settings is on its way: the picture is SDR inside HDR until it is there.</summary>
    Waiting,

    /// <summary>TrueHDR's table cannot be had: the picture is SDR inside HDR, and <see cref="MenuModel.Reason"/> says why.</summary>
    Unavailable,
}

/// <summary>
/// One control of the menu: which value, how it is changed, and between what limits. The text is UTF-8 with a zero
/// after it, ready for a toolkit that takes C strings, so that drawing the menu makes no string.
/// </summary>
public sealed class MenuControl
{
    private readonly byte[] _label;
    private readonly byte[] _unit;
    private readonly byte[][] _choices;

    internal MenuControl(MenuSetting setting, MenuPage page, MenuControlKind kind, string label, float minimum, float maximum, float step, int decimals, string unit, string[] choices)
    {
        Setting = setting;
        Page = page;
        Kind = kind;
        Name = label;
        _label = MenuText.Terminated(label);
        Minimum = minimum;
        Maximum = maximum;
        Step = step;
        Decimals = decimals;
        _unit = MenuText.Terminated(unit);
        _choices = Array.ConvertAll(choices, MenuText.Terminated);
    }

    public MenuSetting Setting { get; }

    /// <summary>The page it is on.</summary>
    public MenuPage Page { get; }

    public MenuControlKind Kind { get; }

    /// <summary>The label as a string, for logs and tests.</summary>
    public string Name { get; }

    /// <summary>The label: UTF-8, followed in memory by a zero that the span does not count.</summary>
    public ReadOnlySpan<byte> Label => _label.AsSpan(0, _label.Length - 1);

    /// <summary>The least value: 0 for a toggle and a choice.</summary>
    public float Minimum { get; }

    /// <summary>The greatest value: 1 for a toggle, the last place for a choice.</summary>
    public float Maximum { get; }

    /// <summary>What one press of a key changes the value by. A value is always the minimum and a whole number of steps.</summary>
    public float Step { get; }

    /// <summary>How many digits after the point a slider's value is shown with.</summary>
    public int Decimals { get; }

    /// <summary>What a slider's value is a number of ("nits"), or nothing: UTF-8, followed in memory by a zero that the span does not count.</summary>
    public ReadOnlySpan<byte> Unit => _unit.AsSpan(0, _unit.Length - 1);

    /// <summary>How many names a choice has.</summary>
    public int ChoiceCount => _choices.Length;

    /// <summary>The name of a choice: UTF-8, followed in memory by a zero that the span does not count.</summary>
    public ReadOnlySpan<byte> Choice(int index) => _choices[index].AsSpan(0, _choices[index].Length - 1);
}

/// <summary>
/// What the menu shows, and what a person has asked of it: the model a view draws and writes into, whichever toolkit
/// the view is made with. It names no toolkit, no window system and no Vulkan.
/// <para>
/// The host (the layer, or another program) puts the settings in force into <see cref="Hdr"/> and
/// <see cref="Overlay"/> before a frame of the menu, and afterwards takes what the frame changed: the same two, and
/// <see cref="Requests"/>. A view reads and writes values through <see cref="Get"/> and <see cref="Set"/> as plain
/// numbers, which holds every control to its limits and steps whatever the view does.
/// </para>
/// <para>Nothing here allocates once the type is loaded.</para>
/// </summary>
public sealed class MenuModel
{
    private static readonly string[] NoChoices = [];

    private static readonly MenuControl[] All =
    [
        Toggle(MenuSetting.Enabled, MenuPage.Picture, "Enable"),
        Slider(MenuSetting.PeakNits, MenuPage.Picture, "Peak brightness", HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits, 10, 0, "nits"),
        Slider(MenuSetting.MiddleGrey, MenuPage.Picture, "Middle grey", HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey, 1, 0, "nits"),
        Slider(MenuSetting.Contrast, MenuPage.Picture, "Contrast", HdrLimits.MinContrast, HdrLimits.MaxContrast, 1, 0, "%"),
        Slider(MenuSetting.Saturation, MenuPage.Picture, "Saturation", HdrLimits.MinSaturation, HdrLimits.MaxSaturation, 1, 0, "%"),
        Toggle(MenuSetting.Debanding, MenuPage.Picture, "Debanding"),
        Choice(MenuSetting.Compare, MenuPage.Picture, "Compare", "Off", "Split", "Side by side"),
        Slider(MenuSetting.MenuScale, MenuPage.Menu, "Size", OverlaySettings.MinScale, OverlaySettings.MaxScale, 0.05f, 2, ""),
        Choice(MenuSetting.MenuPosition, MenuPage.Menu, "Position", "Top left", "Top right", "Bottom left", "Bottom right", "Centre"),
        Toggle(MenuSetting.MenuBrightnessAsPaperWhite, MenuPage.Menu, "As bright as paper white"),
        Slider(MenuSetting.MenuBrightnessNits, MenuPage.Menu, "Brightness", OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits, 1, 0, "nits"),
        Slider(MenuSetting.MenuOpacity, MenuPage.Menu, "Opacity", OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity, 0.01f, 2, ""),
        Slider(MenuSetting.MenuPointerScale, MenuPage.Menu, "Display scale (pointer)", OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale, 0.05f, 2, ""),
        Key(MenuSetting.MenuKey, MenuPage.Menu, "Menu key"),
        Key(MenuSetting.ToggleKey, MenuPage.Menu, "Conversion on/off key"),
        Choice(MenuSetting.Pattern, MenuPage.Calibrate, "Pattern", "None", "Peak", "Brightness"),
    ];

    /// <summary>
    /// The luminance of the peak pattern's field: the most the peak can be set to. While the pattern shows, the host
    /// states it as the picture's peak, so that a desktop that fits pictures to the display by what they state does
    /// not cut the field down to the setting.
    /// </summary>
    public const float PatternFieldNits = HdrLimits.MaxPeakNits;

    /// <summary>The linear value of an sRGB-encoded half: what "middle grey" is of a white.</summary>
    public const float MiddleGreyOfWhite = 0.21404114f;

    /// <summary>Every control, in the order it is shown on its page. One for each <see cref="MenuSetting"/>, at its number.</summary>
    public static ReadOnlySpan<MenuControl> Controls => All;

    /// <summary>The conversion settings the menu shows. A change by the person is written here.</summary>
    public HdrSettings Hdr { get; set; } = HdrSettings.Default;

    /// <summary>How the menu itself is drawn. A change by the person is written here.</summary>
    public OverlayOptions Overlay { get; set; } = ResolvedSettings.Default.Overlay;

    /// <summary>The page that is open.</summary>
    public MenuPage Page { get; set; }

    /// <summary>The pattern chosen on the calibration page. It is drawn only while that page is open: <see cref="Showing"/>.</summary>
    public CalibrationPattern Pattern { get; set; }

    /// <summary>
    /// The pattern that is drawn over the picture now: the one chosen, while the calibration page is open and the
    /// picture is an HDR one.
    /// </summary>
    public CalibrationPattern Showing => Page == MenuPage.Calibrate && Status.Converting ? Pattern : CalibrationPattern.None;

    /// <summary>What the desktop says of the display the picture is on, where it says. The host fills it in.</summary>
    public DisplayLuminance Display { get; set; }

    /// <summary>
    /// The key control that listens for a key, or null when none does: one at a time. The host hears the next key
    /// pressed, makes it that hotkey, and puts this back to null; leaving the page stops it too.
    /// </summary>
    public MenuSetting? Recording { get; set; }

    /// <summary>The name of the key that opens the menu, as the settings have it ("Shift+F6"). The host fills it in.</summary>
    public MenuLine MenuKeyName { get; } = new();

    /// <summary>The name of the key that switches conversion on and off. The host fills it in.</summary>
    public MenuLine ToggleKeyName { get; } = new();

    /// <summary>What the person asked for since the host last cleared it.</summary>
    public MenuRequests Requests { get; set; }

    /// <summary>
    /// The save button that saved a moment ago (<see cref="MenuRequests.SaveForGame"/> or
    /// <see cref="MenuRequests.SaveForAll"/>), which says "Saved" until the host clears it; none otherwise. A save that
    /// fails says why in <see cref="Message"/> instead.
    /// </summary>
    public MenuRequests Saved { get; set; }

    /// <summary>The numbers of the status page. The host fills them in; a view only reads them.</summary>
    public MenuStatus Status { get; set; }

    /// <summary>The game, as the settings know it.</summary>
    public MenuLine Game { get; } = new();

    /// <summary>The picture the game presents: its format and colour space.</summary>
    public MenuLine Source { get; } = new();

    /// <summary>The picture that goes to the display.</summary>
    public MenuLine Target { get; } = new();

    /// <summary>Why the picture is not converted, when it is not.</summary>
    public MenuLine Reason { get; } = new();

    /// <summary>
    /// What the person can do about <see cref="Reason"/>, when there is something. A line of its own: the two
    /// together are longer than a line holds.
    /// </summary>
    public MenuLine Advice { get; } = new();

    /// <summary>What the last thing asked for did, or why it could not be done: a save that worked shows on its button.</summary>
    public MenuLine Message { get; } = new();

    /// <summary>The name a key control shows: <see cref="MenuKeyName"/> or <see cref="ToggleKeyName"/>.</summary>
    public MenuLine KeyName(MenuSetting setting) => setting == MenuSetting.ToggleKey ? ToggleKeyName : MenuKeyName;

    /// <summary>The control of a setting.</summary>
    public static MenuControl ControlOf(MenuSetting setting) => All[(int)setting];

    /// <summary>Whether a control is shown now: all are, but the menu's brightness while it follows the paper white.</summary>
    public bool IsShown(MenuControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.Setting != MenuSetting.MenuBrightnessNits || Overlay.BrightnessNits != 0f;
    }

    /// <summary>The value of a setting as a number: 0 or 1 for a toggle, the place of the name for a choice.</summary>
    public float Get(MenuSetting setting) => setting switch
    {
        MenuSetting.Enabled => Hdr.Enabled ? 1 : 0,
        MenuSetting.PeakNits => Hdr.PeakNits,
        MenuSetting.MiddleGrey => Hdr.MiddleGrey,
        MenuSetting.Contrast => Hdr.Contrast,
        MenuSetting.Saturation => Hdr.Saturation,
        MenuSetting.Debanding => Hdr.Debanding ? 1 : 0,
        MenuSetting.Compare => (int)Hdr.Compare,
        MenuSetting.MenuScale => Overlay.Scale,
        MenuSetting.MenuPosition => (int)Overlay.Position,
        MenuSetting.MenuBrightnessAsPaperWhite => Overlay.BrightnessNits == 0f ? 1 : 0,
        MenuSetting.MenuBrightnessNits => Overlay.BrightnessNits == 0f ? Hdr.PaperWhiteNits : Overlay.BrightnessNits,
        MenuSetting.Pattern => (int)Pattern,
        MenuSetting.MenuOpacity => Overlay.Opacity,
        MenuSetting.MenuPointerScale => Overlay.PointerScale,
        MenuSetting.MenuKey or MenuSetting.ToggleKey => Recording == setting ? 1 : 0,
        _ => 0,
    };

    /// <summary>
    /// Changes a setting to the value nearest <paramref name="value"/> that its control allows: inside its limits and
    /// a whole number of steps from the least. Anything that is not a number changes nothing.
    /// </summary>
    /// <returns>True when the setting is now different.</returns>
    public bool Set(MenuSetting setting, float value)
    {
        if (!float.IsFinite(value) || (uint)setting >= (uint)All.Length)
        {
            return false;
        }

        var control = All[(int)setting];
        var steps = MathF.Round((Math.Clamp(value, control.Minimum, control.Maximum) - control.Minimum) / control.Step);
        var allowed = Math.Clamp(control.Minimum + (steps * control.Step), control.Minimum, control.Maximum);
        var whole = (int)MathF.Round(allowed);
        var on = whole != 0;
        var (hdr, overlay, pattern, recording) = (Hdr, Overlay, Pattern, Recording);
        switch (setting)
        {
            case MenuSetting.Pattern: Pattern = (CalibrationPattern)whole; break;
            case MenuSetting.Enabled: Hdr = hdr with { Enabled = on }; break;
            case MenuSetting.PeakNits: Hdr = hdr with { PeakNits = whole }; break;
            case MenuSetting.MiddleGrey: Hdr = hdr with { MiddleGrey = whole }; break;
            case MenuSetting.Contrast: Hdr = hdr with { Contrast = whole }; break;
            case MenuSetting.Saturation: Hdr = hdr with { Saturation = whole }; break;
            case MenuSetting.Debanding: Hdr = hdr with { Debanding = on }; break;
            case MenuSetting.Compare: Hdr = hdr with { Compare = (CompareMode)whole }; break;
            case MenuSetting.MenuScale: Overlay = overlay with { Scale = allowed }; break;
            case MenuSetting.MenuPosition: Overlay = overlay with { Position = (OverlayPosition)whole }; break;
            case MenuSetting.MenuBrightnessAsPaperWhite:
                // Let go of the paper white at the brightness it had: the menu does not jump.
                Overlay = overlay with { BrightnessNits = on ? 0f : Math.Clamp(MathF.Round(hdr.PaperWhiteNits), OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits) };
                break;
            case MenuSetting.MenuBrightnessNits: Overlay = overlay with { BrightnessNits = allowed }; break;
            case MenuSetting.MenuOpacity: Overlay = overlay with { Opacity = allowed }; break;
            case MenuSetting.MenuPointerScale: Overlay = overlay with { PointerScale = allowed }; break;
            case MenuSetting.MenuKey or MenuSetting.ToggleKey:
                // Listening starts here and stops here; stopping a control that does not listen stops nothing.
                Recording = on ? setting : recording == setting ? null : recording;
                break;
            default: return false;
        }

        return Hdr != hdr || Overlay != overlay || Pattern != pattern || Recording != recording;
    }

    /// <summary>The luminance of the menu's white on an HDR picture: what was set, or the paper white.</summary>
    public float WhiteNits => Overlay.BrightnessNits == 0f ? Hdr.PaperWhiteNits : Overlay.BrightnessNits;

    private static MenuControl Toggle(MenuSetting setting, MenuPage page, string label) =>
        new(setting, page, MenuControlKind.Toggle, label, 0, 1, 1, 0, "", NoChoices);

    private static MenuControl Key(MenuSetting setting, MenuPage page, string label) =>
        new(setting, page, MenuControlKind.Key, label, 0, 1, 1, 0, "", NoChoices);

    private static MenuControl Choice(MenuSetting setting, MenuPage page, string label, params string[] choices) =>
        new(setting, page, MenuControlKind.Choice, label, 0, choices.Length - 1, 1, 0, "", choices);

    private static MenuControl Slider(MenuSetting setting, MenuPage page, string label, float minimum, float maximum, float step, int decimals, string unit) =>
        new(setting, page, MenuControlKind.Slider, label, minimum, maximum, step, decimals, unit, NoChoices);
}
