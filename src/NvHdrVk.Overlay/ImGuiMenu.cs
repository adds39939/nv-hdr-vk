using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Overlay;

/// <summary>
/// The menu drawn with Dear ImGui: a <see cref="MenuModel"/> and a <see cref="MenuInput"/> in, lists of triangles out
/// (<see cref="DrawData"/>) for <see cref="MenuRenderer"/> or any renderer. This and the renderer are all that knows
/// the toolkit.
/// <para>
/// Dear ImGui keeps one context for the process here, and everything is called from one thread at a time: the host
/// draws under the lock it presents under. A frame makes no managed object: labels are UTF-8 held by the model, and
/// text that changes is written into a buffer on the stack.
/// </para>
/// </summary>
public sealed unsafe class ImGuiMenu : IDisposable
{
    /// <summary>The height of the text at scale 1 on a picture 1080 pixels high, in pixels.</summary>
    private const float TextHeight = 18f;

    /// <summary>The gap between the menu and the picture's edge, likewise.</summary>
    private const float Margin = 24f;

    private const int PageCount = 4;

    /// <summary>The least and the most the menu is scaled by, whatever the setting and the picture's size come to.</summary>
    private const float MinimumScale = 0.7f;

    private const float MaximumScale = 8f;

    private static long _toolkitErrors;

    private readonly byte[][] _formats;
    private readonly nint _font;
    private ImGuiContextPtr _context;
    private ImGuiStyle _plainStyle;
    private float _scale;
    private bool _focus = true;
    private bool _highlightFirst = true;
    private MenuPage _drawn;

    /// <summary>Escape stopped a key control's listening, and is nobody else's until it has been let go of.</summary>
    private bool _escapeTaken;

    private ImGuiMenu(ImGuiContextPtr context, nint font)
    {
        _context = context;
        _font = font;
        var controls = MenuModel.Controls;
        _formats = new byte[controls.Length][];
        for (var i = 0; i < controls.Length; i++)
        {
            // printf's form, which is what the toolkit takes: "%.0f nits", and "%.0f%%" for a percentage, whose sign
            // follows the number without a space.
            var unit = System.Text.Encoding.UTF8.GetString(controls[i].Unit);
            unit = unit.Length == 0 ? "" : unit == "%" ? "%%" : " " + unit.Replace("%", "%%", StringComparison.Ordinal);
            _formats[i] = MenuText.Terminated($"%.{controls[i].Decimals}f{unit}");
        }
    }

    /// <summary>What the last <see cref="Frame"/> drew, until the next one. Null before the first.</summary>
    public ImDrawData* DrawData { get; private set; }

    /// <summary>Makes the menu with the font this library carries. <see cref="ImGuiLibrary.TryLoad"/> must have succeeded.</summary>
    public static ImGuiMenu Create() => Create(MenuResources.Font());

    /// <summary>Makes the menu. <see cref="ImGuiLibrary.TryLoad"/> must have succeeded.</summary>
    /// <param name="font">A TrueType font, whole. It is copied.</param>
    public static ImGuiMenu Create(ReadOnlySpan<byte> font)
    {
        if (!ImGuiLibrary.IsLoaded)
        {
            throw new InvalidOperationException("Dear ImGui's library is not loaded.");
        }

        var context = ImGui.CreateContext();
        ImGui.SetCurrentContext(context);
        var io = ImGui.GetIO();

        // Nothing is read from or written to the game's directory.
        io.IniFilename = null;
        io.LogFilename = null;
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard | ImGuiConfigFlags.NoMouseCursorChange;

        // What the toolkit can put right itself (a window or a list left open at the end of a frame) it puts right
        // and counts: its other ways of saying so are an assertion, and a failed assertion ends the game, or a
        // note drawn over the menu. It insists on being heard somewhere, so it is given somebody to tell.
        io.ConfigErrorRecovery = true;
        io.ConfigErrorRecoveryEnableAssert = false;
        io.ConfigErrorRecoveryEnableDebugLog = false;
        io.ConfigErrorRecoveryEnableTooltip = false;
        context.Handle->ErrorCallback = (void*)(delegate* unmanaged<ImGuiContext*, void*, byte*, void>)&OnToolkitError;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures | ImGuiBackendFlags.RendererHasVtxOffset;

        // The font's bytes stay where they are for as long as the context lives: the atlas reads them whenever a
        // size it has not drawn yet is asked for.
        var copy = (nint)NativeMemory.Alloc((nuint)font.Length);
        font.CopyTo(new Span<byte>((void*)copy, font.Length));
        var config = ImGui.ImFontConfig();
        config.FontDataOwnedByAtlas = false;
        io.Fonts.AddFontFromMemoryTTF((void*)copy, font.Length, TextHeight, config);
        config.Destroy();

        ImGui.StyleColorsDark();
        var style = ImGui.GetStyle();
        style.WindowRounding = 6f;
        style.FrameRounding = 4f;
        style.GrabRounding = 4f;
        style.WindowBorderSize = 1f;
        style.FontSizeBase = TextHeight;

        var menu = new ImGuiMenu(context, copy);
        menu._plainStyle = *style.Handle;
        return menu;
    }

    /// <summary>How many pieces of memory the toolkit holds at this moment: for tests that look for one that is never given back.</summary>
    internal int ToolkitAllocations
    {
        get
        {
            ref var counted = ref _context.Handle->DebugAllocInfo;
            return counted.TotalAllocCount - counted.TotalFreeCount;
        }
    }

    /// <summary>The menu has just been opened: the next frame gives it the keyboard's attention.</summary>
    public void Opened()
    {
        _focus = true;
        _highlightFirst = true;
    }

    /// <summary>
    /// Draws one frame of the menu: tells the toolkit what <paramref name="input"/> says, shows
    /// <paramref name="model"/>, writes what the person changed back into it, and leaves the triangles in
    /// <see cref="DrawData"/>. Allocates nothing on the managed heap.
    /// </summary>
    public void Frame(MenuModel model, in MenuInput input)
    {
        ArgumentNullException.ThrowIfNull(model);
        ObjectDisposedException.ThrowIf(_context.IsNull, this);
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(Math.Max(input.Width, 1), Math.Max(input.Height, 1));
        io.DeltaTime = float.IsFinite(input.Seconds) ? Math.Clamp(input.Seconds, 1e-4f, 1f) : 1f / 60f;

        // Escape while a key control listens stops it, and while it is held it is neither the toolkit's (which would
        // take the highlight away) nor the menu's (which would close).
        var keys = input;
        if (_escapeTaken && ((keys.Held | keys.Pressed) & MenuKeys.Cancel) == 0)
        {
            _escapeTaken = false;
        }

        if ((keys.Pressed & MenuKeys.Cancel) != 0 && model.Recording is not null)
        {
            model.Recording = null;
            _escapeTaken = true;
        }

        if (_escapeTaken)
        {
            keys.Pressed &= ~MenuKeys.Cancel;
            keys.Held &= ~MenuKeys.Cancel;
        }

        Tell(io, keys);

        // Sized for the picture: the same share of a 2160-line picture as of a 1080-line one. Never so small that
        // its letters cannot be read (thirteen pixels), nor bigger than anything could want.
        var scale = Math.Clamp(model.Overlay.Scale * input.Height / 1080f, MinimumScale, MaximumScale);
        if (scale != _scale)
        {
            _scale = scale;
            var style = ImGui.GetStyle();
            *style.Handle = _plainStyle;
            style.ScaleAllSizes(scale);
            style.FontScaleDpi = scale;

            // Scaling rounds sizes down, and the toolkit asserts that these two have not reached nothing. Its
            // assertions are in the library as packaged, and one that fails ends the game.
            style.WindowBorderHoverPadding = Math.Max(style.WindowBorderHoverPadding, 1f);
            style.WindowMinSize = Vector2.Max(style.WindowMinSize, Vector2.One);
        }

        // Asked before the toolkit hears of the keys: Escape closes what is open inside the menu first (a list of
        // choices, a slider that was pressed), and the menu itself only when nothing is.
        var inside = ImGuiP.GetActiveID() != 0 || ImGui.IsPopupOpen((byte*)null, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

        ImGui.NewFrame();
        try
        {
            Draw(model, in keys, io, scale, inside);
        }
        catch
        {
            // The frame is ended whatever happened in it, or the next one would begin inside this one.
            ImGui.EndFrame();
            throw;
        }

        ImGui.Render();
        DrawData = ImGui.GetDrawData().Handle;
    }

    /// <summary>How many times the toolkit put right a mistake in how it was called. None is expected.</summary>
    public static long ToolkitErrors => Interlocked.Read(ref _toolkitErrors);

    [UnmanagedCallersOnly]
    private static void OnToolkitError(ImGuiContext* context, void* userData, byte* message) => Interlocked.Increment(ref _toolkitErrors);

    private void Draw(MenuModel model, in MenuInput input, ImGuiIOPtr io, float scale, bool inside)
    {
        Place(model.Overlay.Position, io.DisplaySize, Margin * scale);
        ImGui.SetNextWindowBgAlpha(model.Overlay.Opacity);
        if (_focus)
        {
            ImGui.SetNextWindowFocus();
            _focus = false;
        }

        const ImGuiWindowFlags Flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
        if (ImGui.Begin("nv-hdr-vk"u8, Flags))
        {
            Pages(model, input);
        }

        var left = ImGui.GetWindowPos().X;
        var right = left + ImGui.GetWindowSize().X;
        ImGui.End();

        // After the pages: which of them is open is known now, and the list it goes into is drawn first whenever
        // it is filled.
        Pattern(model, io.DisplaySize, left, right);

        if ((input.Pressed & MenuKeys.Cancel) != 0 && !inside)
        {
            model.Requests |= MenuRequests.Close;
        }

        // A press of the pointer beside the menu takes the keys from it, and there is nothing else here to have them.
        if (_context.Handle->NavWindow == null)
        {
            _focus = true;
        }

        if (!input.HasPointer)
        {
            // With the keys alone the highlight is the only sign of where they are: it is always shown. (The
            // toolkit hides it until a key has moved it, which is right only where there is a pointer.)
            ImGui.SetNavCursorVisible(true);
        }
    }

    public void Dispose()
    {
        if (_context.IsNull)
        {
            return;
        }

        DrawData = null;
        ImGui.DestroyContext(_context);
        _context = default;
        NativeMemory.Free((void*)_font);
    }

    private static void Tell(ImGuiIOPtr io, in MenuInput input)
    {
        Key(io, input, MenuKeys.Up, ImGuiKey.UpArrow);
        Key(io, input, MenuKeys.Down, ImGuiKey.DownArrow);
        Key(io, input, MenuKeys.Left, ImGuiKey.LeftArrow);
        Key(io, input, MenuKeys.Right, ImGuiKey.RightArrow);
        Key(io, input, MenuKeys.Accept, ImGuiKey.Enter);
        Key(io, input, MenuKeys.Press, ImGuiKey.Space);
        Key(io, input, MenuKeys.Cancel, ImGuiKey.Escape);
        Key(io, input, MenuKeys.Home, ImGuiKey.Home);
        Key(io, input, MenuKeys.End, ImGuiKey.End);

        // Tab and the page keys turn the menu's pages (Pages); the toolkit would do other things with them.

        io.MouseDrawCursor = input.HasPointer;
        if (input.HasPointer)
        {
            io.AddMousePosEvent(input.PointerX, input.PointerY);
            io.AddMouseButtonEvent(0, (input.Buttons & MenuButtons.Left) != 0);
            io.AddMouseButtonEvent(1, (input.Buttons & MenuButtons.Right) != 0);
            io.AddMouseButtonEvent(2, (input.Buttons & MenuButtons.Middle) != 0);
            if (input.Wheel != 0f)
            {
                io.AddMouseWheelEvent(0f, input.Wheel);
            }
        }
        else
        {
            // Gone, and with it whatever it held: a slider that was being dragged is let go of where it is. Told of
            // the buttons first, the toolkit lets go before it hears that the pointer is nowhere; told only that,
            // it would take the pointer to be at the slider's far left with the button still down.
            io.AddMouseButtonEvent(0, false);
            io.AddMouseButtonEvent(1, false);
            io.AddMouseButtonEvent(2, false);
            io.AddMousePosEvent(-float.MaxValue, -float.MaxValue);
        }
    }

    private static void Key(ImGuiIOPtr io, in MenuInput input, MenuKeys key, ImGuiKey toolkitKey)
    {
        var held = (input.Held & key) != 0;
        if (!held && (input.Pressed & key) != 0)
        {
            // Down and up again between two frames: the toolkit is told both, and takes them a frame apart.
            io.AddKeyEvent(toolkitKey, true);
        }

        // Telling it what it already knows adds nothing to its queue.
        io.AddKeyEvent(toolkitKey, held);
    }

    private static void Place(OverlayPosition position, Vector2 picture, float margin)
    {
        var (x, y) = position switch
        {
            OverlayPosition.TopRight => (1f, 0f),
            OverlayPosition.BottomLeft => (0f, 1f),
            OverlayPosition.BottomRight => (1f, 1f),
            OverlayPosition.Center => (0.5f, 0.5f),
            _ => (0f, 0f),
        };
        var at = new Vector2(margin + ((picture.X - (2 * margin)) * x), margin + ((picture.Y - (2 * margin)) * y));
        ImGui.SetNextWindowPos(at, ImGuiCond.Always, new Vector2(x, y));
    }

    /// <summary>
    /// A save button: <paramref name="saved"/> for a moment after it saved, <paramref name="label"/> otherwise, with the
    /// one identity (after ###), so the highlight stays on it, and the width of what it says otherwise, so the row does
    /// not move. <paramref name="text"/> is the label as it is shown.
    /// </summary>
    private static bool SaveButton(ReadOnlySpan<byte> text, ReadOnlySpan<byte> label, ReadOnlySpan<byte> savedLabel, bool saved)
    {
        var width = ImGui.CalcTextSize(text).X + (2f * ImGui.GetStyle().FramePadding.X);
        return ImGui.Button(saved ? savedLabel : label, new Vector2(width, 0f));
    }

    private void Pages(MenuModel model, in MenuInput input)
    {
        if (!ImGui.BeginTabBar("pages"u8))
        {
            return;
        }

        // Tab and Page Down turn to the next page, Shift with Tab and Page Up to the one before, round and round.
        var turn = (input.Pressed & (MenuKeys.Next | MenuKeys.PageDown | MenuKeys.PageUp)) switch
        {
            MenuKeys.Next => (input.Held & MenuKeys.Shift) != 0 ? -1 : 1,
            MenuKeys.PageDown => 1,
            MenuKeys.PageUp => -1,
            _ => 0,
        };
        var turned = turn == 0 ? (MenuPage)(-1) : (MenuPage)(((int)model.Page + turn + PageCount) % PageCount);

        if (ImGui.BeginTabItem("Picture"u8, Selected(turned, MenuPage.Picture)))
        {
            Turned(model, MenuPage.Picture, hasControls: true);
            if (!model.Status.Converting && !model.Reason.IsEmpty)
            {
                Wrapped(model.Reason.Text);
                if (!model.Advice.IsEmpty)
                {
                    Wrapped(model.Advice.Text);
                }

                ImGui.Separator();
            }

            Controls(model, MenuPage.Picture, input);
            ImGui.Separator();
            if (SaveButton("Save for this game"u8, "Save for this game###game"u8, "Saved###game"u8, (model.Saved & MenuRequests.SaveForGame) != 0))
            {
                model.Requests |= MenuRequests.SaveForGame;
            }

            ImGui.SameLine();
            if (SaveButton("Save for all games"u8, "Save for all games###all"u8, "Saved###all"u8, (model.Saved & MenuRequests.SaveForAll) != 0))
            {
                model.Requests |= MenuRequests.SaveForAll;
            }

            ImGui.SameLine();
            if (ImGui.Button("Reset"u8))
            {
                model.Requests |= MenuRequests.Reset;
            }

            if (!model.Message.IsEmpty)
            {
                Wrapped(model.Message.Text);
            }

            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Status"u8, Selected(turned, MenuPage.Status)))
        {
            Turned(model, MenuPage.Status, hasControls: false);
            Status(model);
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Menu"u8, Selected(turned, MenuPage.Menu)))
        {
            Turned(model, MenuPage.Menu, hasControls: true);
            Controls(model, MenuPage.Menu, input);
            ImGui.Separator();
            if (ImGui.Button("Default keys"u8))
            {
                model.Requests |= MenuRequests.DefaultKeys;
            }

            if (!model.Message.IsEmpty)
            {
                Wrapped(model.Message.Text);
            }

            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Calibrate"u8, Selected(turned, MenuPage.Calibrate)))
        {
            Turned(model, MenuPage.Calibrate, hasControls: true);
            Calibrate(model, input);
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    /// <summary>
    /// A page is about to be drawn, its tab having just been. When it is not the page drawn last, or the menu has
    /// just been opened, the highlight is sent to the first control on it, or to its tab when it has none: where it
    /// was is no longer there.
    /// </summary>
    private void Turned(MenuModel model, MenuPage page, bool hasControls)
    {
        model.Page = page;
        if (_drawn != page)
        {
            // A key control that listens is on the page that was left.
            _drawn = page;
            _highlightFirst = true;
            model.Recording = null;
        }

        // Only of the window the keys are in, which the menu's is from the frame after it was last given them: the
        // toolkit asserts it, and its assertions are in the library as packaged. One that fails ends the game.
        var window = ImGuiP.GetCurrentWindow();
        if (_highlightFirst && _context.Handle->NavWindow == window.Handle)
        {
            _highlightFirst = false;
            if (hasControls)
            {
                ImGuiP.NavInitWindow(window, true);
            }
            else
            {
                // The last thing drawn is the page's own tab.
                ImGuiP.FocusItem();
            }
        }
    }

    private static ImGuiTabItemFlags Selected(MenuPage turned, MenuPage page) => turned == page ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

    /// <summary>
    /// Left and right on the control the keys have brought the highlight to: how many steps to move it, which is none
    /// when it is not highlighted, when the pointer has hold of it, or when neither key went down. A key that is
    /// held repeats; with Shift a step is ten.
    /// </summary>
    private static int Steps(in MenuInput input)
    {
        if (!ImGui.IsItemFocused() || ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            return 0;
        }

        var steps = (ImGui.IsKeyPressed(ImGuiKey.RightArrow, true) ? 1 : 0) - (ImGui.IsKeyPressed(ImGuiKey.LeftArrow, true) ? 1 : 0);
        return (input.Held & MenuKeys.Shift) != 0 ? steps * 10 : steps;
    }

    /// <summary>
    /// The calibration page: what the desktop says of the display, the pattern, and the settings the pattern is for,
    /// which are the Picture page's own.
    /// </summary>
    private void Calibrate(MenuModel model, in MenuInput input)
    {
        Span<byte> buffer = stackalloc byte[MenuLine.Capacity + 1];
        var display = model.Display;
        if (display.IsKnown)
        {
            var line = new LineWriter(buffer);
            line.Add("The desktop shows "u8);
            line.Add(display.PictureReference, 0);
            line.Add(" nits of this picture at "u8);
            line.Add(display.ReferenceNits, 0);
            line.Add(" nits, and takes the display's peak to be "u8);
            line.Add(display.MaxNits, 0);
            line.Add(" nits: that is reached at "u8);
            line.Add(display.PeakInPictureNits, 0);
            line.Add(" nits here."u8);
            line.Terminate();
            Wrapped(line.Written);
            if (display.Compressed)
            {
                // KWin's peak for a Proton game, which it fits to the display's whatever the layer says.
                line = new LineWriter(buffer);
                line.Add("It takes this game's peak to be "u8);
                line.Add(display.PictureMaxNits, 0);
                line.Add(" nits, and fits that to the display's, mid-tones and all."u8);
                line.Terminate();
                Wrapped(line.Written);
            }
            if (display.PeakSetting is { } match && match != model.Hdr.PeakNits)
            {
                if (ImGui.Button("Match the display"u8))
                {
                    model.Set(MenuSetting.PeakNits, match);
                }
            }
            else
            {
                Wrapped("Peak brightness matches the display."u8);
            }
        }
        else
        {
            Wrapped("The desktop does not say what the display shows. The Peak pattern finds it by eye."u8);
        }

        ImGui.Separator();
        if (model.Status.Converting)
        {
            Control(model, (int)MenuSetting.Pattern, input);
        }
        else
        {
            Wrapped("The patterns need the picture in HDR."u8);
        }

        Control(model, (int)MenuSetting.PeakNits, input);
        Control(model, (int)MenuSetting.MiddleGrey, input);
        switch (model.Showing)
        {
            case CalibrationPattern.Peak:
                Wrapped("Raise Peak brightness until the inner square is gone, then go back until it only just shows. If it never goes, the desktop is fitting the picture to the display itself: use what it says."u8);
                break;
            case CalibrationPattern.Brightness:
                Wrapped("Left: the middle grey of a white window on the desktop. Right: TrueHDR's middle grey."u8);
                break;
        }
    }

    /// <summary>
    /// The pattern, behind the menu and over the whole picture, which it blacks out: a display dims a picture that
    /// is bright all over, and what is measured by eye is a patch. The patches are in the middle of the wider of
    /// the two parts of the picture beside the menu, so that the menu, which lets through some of what is behind
    /// it, is over black.
    /// </summary>
    /// <param name="menuLeft">Where the menu's window begins, in pixels from the picture's left.</param>
    /// <param name="menuRight">Where it ends.</param>
    private static void Pattern(MenuModel model, Vector2 picture, float menuLeft, float menuRight)
    {
        var pattern = model.Showing;
        if (pattern == CalibrationPattern.None)
        {
            return;
        }

        const uint White = 0xFFFFFFFF;
        const uint Black = 0xFF000000;
        var list = ImGui.GetBackgroundDrawList();
        menuLeft = Math.Clamp(menuLeft, 0f, picture.X);
        menuRight = Math.Clamp(menuRight, menuLeft, picture.X);
        var (from, to) = picture.X - menuRight >= menuLeft ? (menuRight, picture.X) : (0f, menuLeft);
        var centre = new Vector2((from + to) / 2f, picture.Y / 2f);
        var unit = MathF.Min(to - from, picture.Y);
        list.AddRectFilled(Vector2.Zero, picture, Black);
        if (pattern == CalibrationPattern.Peak)
        {
            var outer = new Vector2(unit * 0.25f);
            var inner = new Vector2(unit * 0.125f);
            Luminance(list, MenuModel.PatternFieldNits);
            list.AddRectFilled(centre - outer, centre + outer, White);
            Luminance(list, model.Hdr.PeakNits);
            list.AddRectFilled(centre - inner, centre + inner, White);
        }
        else
        {
            // The desktop's own white is so many nits of a picture (203, or kwinrc's for a Proton game on KDE): its
            // middle grey beside TrueHDR's, which has no white of its own to set. TrueHDR's is the one its picture has:
            // above a peak of 1,000 nits not every middle grey the slider names can be had.
            var half = new Vector2(unit * 0.18f, unit * 0.2f);
            var apart = new Vector2(unit * 0.2f, 0f);
            Luminance(list, model.Display.PictureReference * MenuModel.MiddleGreyOfWhite);
            list.AddRectFilled(centre - apart - half, centre - apart + half, White);
            Luminance(list, TrueHdrScale.Of(model.Hdr).MiddleGrey);
            list.AddRectFilled(centre + apart - half, centre + apart + half, White);
        }

        Luminance(list, 0f);
    }

    /// <summary>
    /// What is added to the list after this is drawn with its white at so many nits, and with 0 at the menu's white
    /// again: a command that draws nothing and that <see cref="MenuRenderer"/> knows by its callback, which is how
    /// the toolkit lets a list carry a word for whoever draws it.
    /// </summary>
    internal static void Luminance(ImDrawListPtr list, float nits)
    {
        list.AddDrawCmd();
        var commands = &list.Handle->CmdBuffer;
        var command = &commands->Data[commands->Size - 1];
        command->UserCallback = MenuRenderer.LuminanceMarker;
        command->UserCallbackData = (void*)(nuint)BitConverter.SingleToUInt32Bits(nits);
        list.AddDrawCmd();
    }

    private void Controls(MenuModel model, MenuPage page, in MenuInput input)
    {
        var controls = MenuModel.Controls;
        for (var i = 0; i < controls.Length; i++)
        {
            if (controls[i].Page == page)
            {
                Control(model, i, input);
            }
        }
    }

    /// <summary>One control, where it is one that is shown now.</summary>
    private void Control(MenuModel model, int i, in MenuInput input)
    {
        var control = MenuModel.Controls[i];
        if (!model.IsShown(control))
        {
            return;
        }

        var value = model.Get(control.Setting);
        switch (control.Kind)
        {
            case MenuControlKind.Toggle:
                var on = value != 0f;
                if (ImGui.Checkbox(control.Label, ref on))
                {
                    model.Set(control.Setting, on ? 1f : 0f);
                }

                break;

            case MenuControlKind.Choice:
                var chosen = Math.Clamp((int)value, 0, control.ChoiceCount - 1);
                if (ImGui.BeginCombo(control.Label, control.Choice(chosen)))
                {
                    for (var c = 0; c < control.ChoiceCount; c++)
                    {
                        if (ImGui.Selectable(control.Choice(c), c == chosen))
                        {
                            model.Set(control.Setting, c);
                        }

                        if (c == chosen)
                        {
                            ImGui.SetItemDefaultFocus();
                        }
                    }

                    ImGui.EndCombo();
                }
                else if (Steps(input) is not 0 and var turn)
                {
                    // Without opening the list: the next name, or the one before.
                    model.Set(control.Setting, Math.Clamp(chosen + Math.Sign(turn), 0, control.ChoiceCount - 1));
                }

                break;

            case MenuControlKind.Key:
                // The control's name in the toolkit is its own and not its text, which changes while it listens: the
                // highlight stays on it.
                Span<byte> text = stackalloc byte[MenuLine.Capacity + 16];
                var line = new LineWriter(text);
                var name = model.KeyName(control.Setting);
                line.Add(value != 0f ? "Press a key (Escape: cancel)"u8 : name.IsEmpty ? "None"u8 : name.Text);
                line.Add("###key"u8);
                line.Terminate();
                ImGui.PushID(i);
                if (ImGui.Button(line.Written, new Vector2(ImGui.CalcItemWidth(), 0f)))
                {
                    model.Set(control.Setting, value != 0f ? 0f : 1f);
                }

                ImGui.PopID();
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.TextUnformatted(control.Label);
                break;

            default:
                var dragged = value;
                var changed = ImGui.SliderFloat(control.Label, ref dragged, control.Minimum, control.Maximum, _formats[i], ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.NoInput);
                if (Steps(input) is not 0 and var steps)
                {
                    // The toolkit wants a slider pressed before the keys move it, and then moves it by a
                    // hundredth of its range, which for some of these is less than a step and so nothing. Here
                    // the keys move it as soon as it is highlighted, pressed or not, by the control's own step.
                    model.Set(control.Setting, value + (steps * control.Step));
                }
                else if (changed)
                {
                    model.Set(control.Setting, dragged);
                }

                break;
        }
    }

    private static void Status(MenuModel model)
    {
        var status = model.Status;
        Span<byte> buffer = stackalloc byte[128];

        // The values in one column, clear of the longest label.
        var column = ImGui.CalcTextSize("Added to a present"u8).X + ImGui.GetFontSize();

        if (!model.Game.IsEmpty)
        {
            Line("Game"u8, model.Game.Text, column);
        }

        var line = new LineWriter(buffer);
        line.Add(status.Width);
        line.Add(" x "u8);
        line.Add(status.Height);
        Line("Picture"u8, line, column);

        if (!model.Source.IsEmpty)
        {
            Line("From"u8, model.Source.Text, column);
        }

        if (!model.Target.IsEmpty)
        {
            Line("To"u8, model.Target.Text, column);
        }

        Line("TrueHDR"u8, !status.Converting ? "no"u8 : status.TrueHdr switch
        {
            TrueHdrState.Converting => "converting"u8,
            TrueHdrState.SwitchedOff => "switched off"u8,
            TrueHdrState.Waiting => "its table is on its way"u8,
            _ => "not available"u8,
        }, column);
        if (status.PresentMedianNs > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.PresentMedianNs / 1000.0, 1);
            line.Add(" µs at the median, "u8);
            line.Add(status.PresentHighNs / 1000.0, 1);
            line.Add(" µs at the 99th percentile"u8);
            Line("Added to a present"u8, line, column);
        }

        if (status.FramesPerSecond > 0f)
        {
            line = new LineWriter(buffer);
            line.Add(status.FramesPerSecond, 0);
            Line("Frames a second"u8, line, column);
        }

        if (status.GpuMemoryBytes > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.GpuMemoryBytes / (1024 * 1024));
            line.Add(" MiB"u8);
            Line("GPU memory"u8, line, column);
        }

        if ((!status.Converting || status.TrueHdr == TrueHdrState.Unavailable) && !model.Reason.IsEmpty)
        {
            ImGui.Separator();
            Wrapped(model.Reason.Text);
            if (!model.Advice.IsEmpty)
            {
                Wrapped(model.Advice.Text);
            }
        }
    }

    /// <summary>A sentence, on as many lines as it needs. Never given to the toolkit as a format: it is the host's words.</summary>
    private static void Wrapped(ReadOnlySpan<byte> text)
    {
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private static void Line(ReadOnlySpan<byte> label, LineWriter value, float column)
    {
        value.Terminate();
        Line(label, value.Written, column);
    }

    /// <summary>A label and its value, the values of all lines in one column.</summary>
    private static void Line(ReadOnlySpan<byte> label, ReadOnlySpan<byte> value, float column)
    {
        ImGui.TextUnformatted(label);
        ImGui.SameLine(column);
        ImGui.TextUnformatted(value);
    }
}
