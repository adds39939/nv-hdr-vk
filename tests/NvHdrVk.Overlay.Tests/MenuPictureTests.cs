using NvHdrVk.Core.Color;
using NvHdrVk.Core.Imaging;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;
using NvVkCommon.Core.Settings;
using NvVkCommon.Overlay;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// The whole menu, drawn over a plain picture and compared with what it looked like when it was last looked at
/// (<c>Golden/*.png</c>): in SDR, and in HDR10 with white at 203 nits.
/// <para>
/// The letters are made on the CPU and are the same everywhere; two GPUs differ in how they round a blend and where
/// exactly a slanted edge falls, so a pixel may be a little off and a few may be more. (The pictures were made on an
/// NVIDIA GPU; Mesa's software device draws every pixel within 1 of 255 of them in SDR and within 2 of 1023 in
/// HDR10.) Anything a person would see (a control missing, text moved, the wrong colour) is thousands of pixels far
/// off.
/// </para>
/// <para>
/// When the menu is changed on purpose: run these with <c>NV_HDR_VK_UPDATE_GOLDEN=1</c>, look at the pictures it
/// writes into the source tree, and check them in.
/// </para>
/// </summary>
[Collection(GpuSerialDefinition.Name)]
public sealed unsafe class MenuPictureTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 1280;
    private const int Height = 720;

    /// <summary>How far a sample may be from the golden one and still be the same to the eye, of 255 or of 1023.</summary>
    private const int Near8 = 3;
    private const int Near10 = 8;

    /// <summary>How many pixels in a thousand may be further off than that: edges that fell half a pixel elsewhere.</summary>
    private const double FarPerMille = 0.5;

    [Theory]
    [InlineData("Picture")]
    [InlineData("Status")]
    [InlineData("Menu")]
    [InlineData("Calibrate")]
    public void The_menu_in_sdr_looks_as_it_did(string page)
    {
        using var menu = MenuSupport.NewMenu();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0.30f, 0.36f, 0.42f);
        using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(Width, Height, VkFormat.R8G8B8A8Unorm, [picture.Image], VkImageLayout.TransferSrcOptimal, MenuEncoding.SrgbEncoded));
        LooksAsItDid8($"menu-{page.ToLowerInvariant()}-sdr.png", Draw(menu, renderer, picture, page));
    }

    /// <summary>A save button that has saved says so, at the width it always has: the row does not move.</summary>
    [Fact]
    public void A_save_button_that_saved_says_saved_where_it_was()
    {
        using var menu = MenuSupport.NewMenu();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0.30f, 0.36f, 0.42f);
        using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(Width, Height, VkFormat.R8G8B8A8Unorm, [picture.Image], VkImageLayout.TransferSrcOptimal, MenuEncoding.SrgbEncoded));
        LooksAsItDid8("menu-picture-saved-sdr.png", Draw(menu, renderer, picture, "Picture", m => m.Saved = MenuRequests.SaveForAll));
    }

    /// <summary>Compares an 8-bit picture with its golden one, or writes that when the goldens are being updated.</summary>
    private static void LooksAsItDid8(string name, uint[] pixels)
    {
        // Red in the low byte, as the PNG writer takes it.
        if (Updating(name, out var path))
        {
            using var file = File.Create(path);
            Png.WriteRgb8(file, Width, Height, pixels);
            return;
        }

        var golden = Png.Read(File.ReadAllBytes(path));
        Assert.Equal((Width, Height), (golden.Width, golden.Height));
        var expected = golden.ToRgba8();
        var (far, furthest) = (0, 0);
        for (var i = 0; i < pixels.Length; i++)
        {
            var distance = Math.Max(Math.Max(Distance(pixels[i], expected[i], 0, 0xFF), Distance(pixels[i], expected[i], 8, 0xFF)), Distance(pixels[i], expected[i], 16, 0xFF));
            far += distance > Near8 ? 1 : 0;
            furthest = Math.Max(furthest, distance);
        }

        Judge(name, far, furthest, pixels.Length, () =>
        {
            using var file = File.Create(Failed(name));
            Png.WriteRgb8(file, Width, Height, pixels);
        });
    }

    [Fact]
    public void The_menu_in_hdr10_looks_as_it_did()
    {
        using var menu = MenuSupport.NewMenu();

        // A PQ picture of about 90 nits.
        using var picture = NewPicture(VkFormat.A2B10G10R10UnormPack32, 480 / 1023f, 500 / 1023f, 520 / 1023f);
        using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(Width, Height, VkFormat.A2B10G10R10UnormPack32, [picture.Image], VkImageLayout.TransferSrcOptimal, MenuEncoding.Hdr10));
        var pixels = Draw(menu, renderer, picture, "Picture");
        var samples = new ushort[Width * Height * 3];
        Hdr10Picture.ToRgb48(pixels, samples);

        const string Name = "menu-picture-hdr10.png";
        if (Updating(Name, out var path))
        {
            using var file = File.Create(path);
            Png.WriteRgb16(file, Width, Height, samples, PngColour.Bt2020Pq);
            return;
        }

        var golden = Png.Read(File.ReadAllBytes(path));
        Assert.Equal((Width, Height, 16), (golden.Width, golden.Height, golden.BitDepth));
        var (far, furthest) = (0, 0);
        for (var i = 0; i < pixels.Length; i++)
        {
            var distance = 0;
            for (var channel = 0; channel < 3; channel++)
            {
                distance = Math.Max(distance, Math.Abs((int)Hdr10Picture.Narrow(samples[(i * 3) + channel]) - (int)Hdr10Picture.Narrow(golden.Samples[(i * 4) + channel])));
            }

            far += distance > Near10 ? 1 : 0;
            furthest = Math.Max(furthest, distance);
        }

        Judge(Name, far, furthest, pixels.Length, () =>
        {
            using var file = File.Create(Failed(Name));
            Png.WriteRgb16(file, Width, Height, samples, PngColour.Bt2020Pq);
        });

        // And it is as bright as it was told to be: the brightest thing in the menu is its white text, at 203 nits.
        var brightest = 0.0;
        foreach (var pixel in pixels)
        {
            brightest = Math.Max(brightest, Hdr10Picture.LuminanceOf(pixel));
        }

        Assert.InRange(brightest, 190, 210);
    }

    /// <summary>
    /// The calibration patterns in HDR10, read back: each patch is as bright as the page says, everything else of
    /// the picture is black, and the menu beside them is as bright as a menu is.
    /// </summary>
    [Theory]
    [InlineData(CalibrationPattern.Peak, 2000.0, 800.0)]
    [InlineData(CalibrationPattern.Brightness, 43.45, 70.0)]
    public void The_patterns_are_as_bright_as_they_say(CalibrationPattern pattern, double first, double second)
    {
        using var menu = MenuSupport.NewMenu();
        using var picture = NewPicture(VkFormat.A2B10G10R10UnormPack32, 480 / 1023f, 500 / 1023f, 520 / 1023f);
        using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(Width, Height, VkFormat.A2B10G10R10UnormPack32, [picture.Image], VkImageLayout.TransferSrcOptimal, MenuEncoding.Hdr10));
        var pixels = Draw(menu, renderer, picture, "Calibrate", model =>
        {
            model.Pattern = pattern;
            model.Hdr = model.Hdr with { PeakNits = 800, MiddleGrey = 70, PaperWhiteNits = 320f };
        });

        // The middle row, from the right: black, then the patches. A level is a run of pixels of one luminance.
        var levels = new List<(double Nits, int From, int To)>();
        for (var x = Width - 1; x >= 0; x--)
        {
            var nits = Hdr10Picture.LuminanceOf(pixels[((Height / 2) * Width) + x]);
            if (levels.Count != 0 && Math.Abs(levels[^1].Nits - nits) <= Math.Max(0.5, nits * 0.01))
            {
                levels[^1] = (levels[^1].Nits, x, levels[^1].To);
            }
            else
            {
                levels.Add((nits, x, x));
            }
        }

        levels.RemoveAll(l => l.To - l.From < 8);
        var said = string.Join(", ", levels.Select(l => $"{l.Nits:0.#} nits over {l.From}..{l.To}"));
        Assert.True(levels.Count >= 5, said);
        Assert.Equal(0, levels[0].Nits, 2);
        if (pattern == CalibrationPattern.Peak)
        {
            // The field, the square in it at the peak, the field again.
            Assert.InRange(levels[1].Nits, first * 0.98, first * 1.02);
            Assert.InRange(levels[2].Nits, second * 0.98, second * 1.02);
            Assert.InRange(levels[3].Nits, first * 0.98, first * 1.02);
            Assert.Equal(0, levels[4].Nits, 2);
            Assert.InRange((levels[2].To - levels[2].From + 1) / (double)(levels[1].To - levels[3].From + 1), 0.49, 0.51);
        }
        else
        {
            // From the right: the converter's patch, the gap, the desktop's patch.
            Assert.InRange(levels[1].Nits, second * 0.98, second * 1.02);
            Assert.Equal(0, levels[2].Nits, 2);
            Assert.InRange(levels[3].Nits, first * 0.98, first * 1.02);
            Assert.Equal(0, levels[4].Nits, 2);
            Assert.Equal(levels[1].To - levels[1].From, levels[3].To - levels[3].From);
        }

        // Left of the patches is the menu, over black: nothing there is brighter than the menu's white (which is
        // the paper white's 320 nits), and its white is there. And the corners are black: the game's picture is
        // nowhere.
        var leftmost = levels[3].From;
        var brightest = 0.0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < leftmost - 2; x++)
            {
                brightest = Math.Max(brightest, Hdr10Picture.LuminanceOf(pixels[(y * Width) + x]));
            }
        }

        Assert.InRange(brightest, 320 * 0.97, 320 * 1.02);
        Assert.Equal(0, Hdr10Picture.LuminanceOf(pixels[Width - 1]), 2);
        Assert.Equal(0, Hdr10Picture.LuminanceOf(pixels[(Width * Height) - 1]), 2);
        Assert.Equal(0, Hdr10Picture.LuminanceOf(pixels[(Height - 1) * Width]), 2);
    }

    private static int Distance(uint a, uint b, int shift, uint mask) => Math.Abs((int)((a >> shift) & mask) - (int)((b >> shift) & mask));

    private static void Judge(string name, int far, int furthest, int pixels, Action keep)
    {
        var perMille = far * 1000.0 / pixels;
        Log($"{name}: {far} of {pixels} pixels ({perMille:0.000} in a thousand) are further than near from the golden picture; the furthest is {furthest} away");
        if (perMille > FarPerMille)
        {
            keep();
            Assert.Fail($"{name}: {far} pixels ({perMille:0.00} in a thousand) differ from the golden picture, the furthest by {furthest}. What was drawn is in {Failed(name)}.");
        }
    }

    private static string Failed(string name)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "golden-failed");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name);
    }

    /// <summary>
    /// Where the golden picture is. True when the run is to write it (into the source tree) instead of comparing with
    /// it.
    /// </summary>
    private static bool Updating(string name, out string path)
    {
        if (Environment.GetEnvironmentVariable("NV_HDR_VK_UPDATE_GOLDEN") == "1")
        {
            for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
            {
                if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
                {
                    path = Path.Combine(directory, "tests", "NvHdrVk.Overlay.Tests", "Golden", name);
                    return true;
                }
            }

            Assert.Fail("NV_HDR_VK_UPDATE_GOLDEN is set and the source tree is not where these tests were built.");
        }

        path = Path.Combine(AppContext.BaseDirectory, "Golden", name);
        return false;
    }

    /// <summary>The menu with everything on it that a game would put there, a few frames in, over the picture.</summary>
    private uint[] Draw(ImGuiMenu menu, MenuRenderer renderer, DeviceImage picture, string page, Action<HdrMenu>? prepare = null)
    {
        var model = new HdrMenu { Display = new DisplayLuminance(800, 500) };
        prepare?.Invoke(model);
        model.Game.Set("Game.exe");
        model.Source.Set("B8G8R8A8_UNORM, sRGB");
        model.Target.Set("A2B10G10R10_UNORM, HDR10 (BT.2020, PQ)");
        model.KeyName(Hotkey.Menu).Set("Shift+F6");
        model.KeyName(Hotkey.Toggle).Set("Shift+F7");
        model.Status = new MenuStatus { Width = 3840, Height = 2160, Converting = true, TrueHdr = TrueHdrState.Converting, PresentMedianNs = 4750, PresentHighNs = 8000, FramesPerSecond = 120, GpuMemoryBytes = 207L << 20 };
        var input = new MenuInput { Width = Width, Height = Height, Seconds = 1f / 60 };

        // The pages are turned to with the key, as a person turns to them.
        for (var i = 0; i < 3; i++)
        {
            menu.Frame(model, input);
        }

        for (var turns = 0; model.Page.Name != page && turns < 4; turns++)
        {
            input.Held = input.Pressed = MenuKeys.Next;
            menu.Frame(model, input);
            input.Held = input.Pressed = MenuKeys.None;
            menu.Frame(model, input);
            menu.Frame(model, input);
        }

        Assert.Equal(page, model.Page.Name);
        var commands = Rig.NewCommandBuffer();
        Rig.Begin(commands);
        Assert.True(renderer.Record(commands, 0, menu.DrawData, model.WhiteNits), renderer.LastFailure);
        Rig.End(commands);
        Rig.Run(commands);
        Rig.Free(commands);
        return Rig.Read(picture);
    }

    private DeviceImage NewPicture(VkFormat format, float red, float green, float blue)
    {
        var picture = Rig.CreateDestination(Width, Height, format);
        var commands = Rig.NewCommandBuffer();
        Rig.Begin(commands);
        Rig.Transition(commands, picture.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        var value = new VkClearColorValue(red, green, blue, 1f);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        Rig.D.CmdClearColorImage(commands, picture.Image, VkImageLayout.TransferDstOptimal, &value, 1, &range);
        Rig.Transition(commands, picture.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
        Rig.End(commands);
        Rig.Run(commands);
        Rig.Free(commands);
        return picture;
    }
}
