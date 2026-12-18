using System.Numerics;
using Hexa.NET.ImGui;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;
using NvVkCommon.Overlay;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// The renderer on a real device, under the validation layer: that a colour arrives in each kind of picture as the
/// value it should be, that it lands on the pixels it was drawn at and no others, that the picture's own alpha is left
/// alone, and what becomes of the toolkit's textures.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
public sealed unsafe class MenuRendererTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 64;
    private const int Height = 32;

    // A rectangle well inside the picture, and what is drawn in it.
    private static readonly (int Left, int Top, int Right, int Bottom) Box = (16, 8, 48, 24);

    [Theory]
    [InlineData(VkFormat.R8G8B8A8Unorm)]
    [InlineData(VkFormat.B8G8R8A8Unorm)]
    public void A_colour_goes_into_an_sdr_picture_as_it_is_and_only_where_it_was_drawn(VkFormat format)
    {
        using var painter = new Painter();
        using var picture = NewPicture(format, 40 / 255f, 80 / 255f, 120 / 255f, 128 / 255f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list => list.AddRectFilled(new Vector2(Box.Left, Box.Top), new Vector2(Box.Right, Box.Bottom), Painter.Colour(200, 100, 50))));

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var inside = x >= Box.Left && x < Box.Right && y >= Box.Top && y < Box.Bottom;
                var expected = inside ? (200u, 100u, 50u, 128u) : (40u, 80u, 120u, 128u);
                Assert.True(expected == Bytes(format, pixels[(y * Width) + x]), $"({x},{y}) holds {Bytes(format, pixels[(y * Width) + x])}, expected {expected}");
            }
        }
    }

    [Fact]
    public void A_colour_that_is_half_there_is_mixed_with_the_picture_and_the_pictures_alpha_stays()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 40 / 255f, 80 / 255f, 120 / 255f, 64 / 255f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list => list.AddRectFilled(new Vector2(Box.Left, Box.Top), new Vector2(Box.Right, Box.Bottom), Painter.Colour(200, 100, 50, 128))));

        var (red, green, blue, alpha) = Bytes(VkFormat.R8G8B8A8Unorm, pixels[(16 * Width) + 32]);
        const double Share = 128 / 255.0;
        Assert.InRange(red, Mix(200, 40, Share) - 1, Mix(200, 40, Share) + 1);
        Assert.InRange(green, Mix(100, 80, Share) - 1, Mix(100, 80, Share) + 1);
        Assert.InRange(blue, Mix(50, 120, Share) - 1, Mix(50, 120, Share) + 1);
        Assert.Equal(64u, alpha);

        static double Mix(double over, double under, double share) => (over * share) + (under * (1 - share));
    }

    [Fact]
    public void Into_an_srgb_format_a_colour_is_decoded_so_that_the_format_stores_it_as_it_was()
    {
        if (!Rig.CanRenderTo(VkFormat.R8G8B8A8Srgb))
        {
            Assert.Skip($"{Rig.DeviceName} cannot render to R8G8B8A8_SRGB");
        }

        using var painter = new Painter();

        // The clear value of an sRGB format is linear light, and stored encoded.
        using var picture = NewPicture(VkFormat.R8G8B8A8Srgb, (float)TransferFunctions.SrgbDecode(40 / 255.0), (float)TransferFunctions.SrgbDecode(80 / 255.0), (float)TransferFunctions.SrgbDecode(120 / 255.0), 1f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbFormat));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list =>
        {
            list.AddRectFilled(new Vector2(0, 0), new Vector2(16, Height), Painter.Colour(200, 100, 50));
            list.AddRectFilled(new Vector2(32, 0), new Vector2(48, Height), Painter.Colour(200, 100, 50, 128));
        }));

        var (red, green, blue, _) = Bytes(VkFormat.R8G8B8A8Unorm, pixels[(16 * Width) + 8]);
        Assert.InRange(red, 199u, 201u);
        Assert.InRange(green, 99u, 101u);
        Assert.InRange(blue, 49u, 51u);
        Assert.Equal((40u, 80u, 120u, 255u), Bytes(VkFormat.R8G8B8A8Unorm, pixels[(16 * Width) + 24]));

        // Where it is half there the device mixes light, not encoded values: that is what an sRGB format does.
        (red, green, blue, _) = Bytes(VkFormat.R8G8B8A8Unorm, pixels[(16 * Width) + 40]);
        Assert.InRange(red, Mixed(200, 40) - 2, Mixed(200, 40) + 2);
        Assert.InRange(green, Mixed(100, 80) - 2, Mixed(100, 80) + 2);
        Assert.InRange(blue, Mixed(50, 120) - 2, Mixed(50, 120) + 2);

        static double Mixed(double over, double under)
        {
            const double Share = 128 / 255.0;
            return 255 * TransferFunctions.SrgbEncode((TransferFunctions.SrgbDecode(over / 255) * Share) + (TransferFunctions.SrgbDecode(under / 255) * (1 - Share)));
        }
    }

    [Theory]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, 203f)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, 80f)]
    [InlineData(VkFormat.A2B10G10R10UnormPack32, 500f)]
    [InlineData(VkFormat.A2R10G10B10UnormPack32, 203f)]
    public void Into_hdr10_a_colour_is_given_the_menus_luminance_in_bt2020_and_pq(VkFormat format, float whiteNits)
    {
        if (!Rig.CanRenderTo(format))
        {
            Assert.Skip($"{Rig.DeviceName} cannot render to {format}");
        }

        (uint Red, uint Green, uint Blue)[] colours = [(255, 255, 255), (255, 0, 0), (0, 255, 0), (0, 0, 255), (128, 128, 128), (200, 100, 50), (0, 0, 0), (12, 6, 3)];
        using var painter = new Painter();

        // Underneath: a PQ picture with one of the four alphas its two bits can hold.
        using var picture = NewPicture(format, 400 / 1023f, 450 / 1023f, 500 / 1023f, 1 / 3f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.Hdr10));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list =>
        {
            for (var i = 0; i < colours.Length; i++)
            {
                list.AddRectFilled(new Vector2(i * 4, 0), new Vector2((i * 4) + 4, 16), Painter.Colour(colours[i].Red, colours[i].Green, colours[i].Blue));
            }

            list.AddRectFilled(new Vector2(40, 0), new Vector2(48, 16), Painter.Colour(255, 255, 255, 128));
        }), whiteNits);

        for (var i = 0; i < colours.Length; i++)
        {
            var expected = Hdr10(colours[i].Red, colours[i].Green, colours[i].Blue, whiteNits);
            var (red, green, blue, alpha) = Codes(format, pixels[(8 * Width) + (i * 4) + 2]);
            Assert.True(Math.Abs(red - expected.Red) <= 2 && Math.Abs(green - expected.Green) <= 2 && Math.Abs(blue - expected.Blue) <= 2,
                $"{colours[i]} at {whiteNits} nits is ({red}, {green}, {blue}), expected ({expected.Red:F1}, {expected.Green:F1}, {expected.Blue:F1})");
            Assert.Equal(1u, alpha);
        }

        // White is the luminance asked for, whatever the colour space did to it.
        var white = Codes(format, pixels[(8 * Width) + 2]);
        Assert.InRange(Hdr10Picture.NitsOf((uint)white.Red), whiteNits * 0.98, whiteNits * 1.02);

        // Half there: mixed with the picture as PQ values, as an SDR picture's are mixed as sRGB values.
        var mixed = Codes(format, pixels[(8 * Width) + 44]);
        var whiteCode = 1023 * TransferFunctions.PqEncode(whiteNits);
        var expectedMix = (whiteCode * (128 / 255.0)) + (400 * (1 - (128 / 255.0)));
        Assert.InRange(mixed.Red, expectedMix - 2, expectedMix + 2);
        Assert.Equal((400.0, 450.0, 500.0, 1u), Codes(format, pixels[(24 * Width) + 2]));
    }

    /// <summary>A game's own scRGB: linear light of BT.709, with 1.0 at 80 nits, and mixed as light is.</summary>
    [Theory]
    [InlineData(203f)]
    [InlineData(80f)]
    [InlineData(500f)]
    public void Into_scrgb_a_colour_is_decoded_and_given_the_menus_luminance(float whiteNits)
    {
        const VkFormat Format = VkFormat.R16G16B16A16Sfloat;
        if (!Rig.CanRenderTo(Format))
        {
            Assert.Skip($"{Rig.DeviceName} cannot render to {Format}");
        }

        (uint Red, uint Green, uint Blue)[] colours = [(255, 255, 255), (255, 0, 0), (0, 255, 0), (0, 0, 255), (128, 128, 128), (200, 100, 50), (0, 0, 0), (12, 6, 3)];
        using var painter = new Painter();

        // Underneath: brighter than any white of SDR, and a colour outside BT.709, which scRGB has as a negative value.
        using var picture = NewPicture(Format, 12.5f, 2.5f, -0.25f, 0.5f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.ScRgb));
        Record(renderer, painter.Frame(Width, Height, list =>
        {
            for (var i = 0; i < colours.Length; i++)
            {
                list.AddRectFilled(new Vector2(i * 4, 0), new Vector2((i * 4) + 4, 16), Painter.Colour(colours[i].Red, colours[i].Green, colours[i].Blue));
            }

            list.AddRectFilled(new Vector2(40, 0), new Vector2(48, 16), Painter.Colour(255, 255, 255, 128));
        }), whiteNits);
        var pixels = Rig.Read<ulong>(picture);

        var white = whiteNits / 80.0;
        for (var i = 0; i < colours.Length; i++)
        {
            var (red, green, blue, alpha) = Halves(pixels[(8 * Width) + (i * 4) + 2]);
            AssertLight(colours[i].Red, red);
            AssertLight(colours[i].Green, green);
            AssertLight(colours[i].Blue, blue);
            Assert.Equal(0.5, alpha);
        }

        const double Share = 128 / 255.0;
        var mixed = Halves(pixels[(8 * Width) + 44]);
        Assert.Equal((white * Share) + (12.5 * (1 - Share)), mixed.Red, 0.02);
        Assert.Equal((white * Share) + (2.5 * (1 - Share)), mixed.Green, 0.02);
        Assert.Equal((white * Share) + (-0.25 * (1 - Share)), mixed.Blue, 0.02);
        Assert.Equal((12.5, 2.5, -0.25, 0.5), Halves(pixels[(24 * Width) + 2]));

        void AssertLight(uint code, double light)
        {
            var expected = TransferFunctions.SrgbDecode(code / 255.0) * white;
            Assert.True(Math.Abs(light - expected) <= (expected * 0.005) + 1e-4, $"{code} at {whiteNits} nits is {light}, expected {expected}");
        }

        static (double Red, double Green, double Blue, double Alpha) Halves(ulong pixel) =>
            ((double)BitConverter.UInt16BitsToHalf((ushort)pixel), (double)BitConverter.UInt16BitsToHalf((ushort)(pixel >> 16)),
                (double)BitConverter.UInt16BitsToHalf((ushort)(pixel >> 32)), (double)BitConverter.UInt16BitsToHalf((ushort)(pixel >> 48)));
    }

    /// <summary>The calibration patterns: brighter than the menu, or dimmer, in the same list of triangles.</summary>
    [Fact]
    public void What_follows_a_luminance_marker_has_its_white_there_and_the_menus_white_comes_back()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.A2B10G10R10UnormPack32, 400 / 1023f, 450 / 1023f, 500 / 1023f, 1 / 3f);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.Hdr10));
        var white = Painter.Colour(255, 255, 255);
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list =>
        {
            list.AddRectFilled(new Vector2(0, 0), new Vector2(8, 16), white);
            MenuRenderer.Luminance(list, 2000f);
            list.AddRectFilled(new Vector2(8, 0), new Vector2(16, 16), white);
            MenuRenderer.Luminance(list, 43.5f);
            list.AddRectFilled(new Vector2(16, 0), new Vector2(24, 16), white);
            list.AddRectFilled(new Vector2(24, 0), new Vector2(32, 16), Painter.Colour(0, 0, 0));
            MenuRenderer.Luminance(list, 0f);
            list.AddRectFilled(new Vector2(32, 0), new Vector2(40, 16), white);
        }), 150f);

        double Nits(int x) => Hdr10Picture.NitsOf((uint)Codes(VkFormat.A2B10G10R10UnormPack32, pixels[(8 * Width) + x]).Red);
        Assert.InRange(Nits(4), 150 * 0.98, 150 * 1.02);
        Assert.InRange(Nits(12), 2000 * 0.98, 2000 * 1.02);
        Assert.InRange(Nits(20), 43.5 * 0.98, 43.5 * 1.02);
        Assert.Equal(0, Nits(28), 3);
        Assert.InRange(Nits(36), 150 * 0.98, 150 * 1.02);
        Assert.Equal((400.0, 450.0, 500.0, 1u), Codes(VkFormat.A2B10G10R10UnormPack32, pixels[(24 * Width) + 2]));
    }

    [Fact]
    public void In_an_sdr_picture_a_luminance_marker_changes_nothing()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list =>
        {
            MenuRenderer.Luminance(list, 2000f);
            list.AddRectFilled(new Vector2(0, 0), new Vector2(8, 16), Painter.Colour(200, 100, 50));
            MenuRenderer.Luminance(list, 0f);
            list.AddRectFilled(new Vector2(8, 0), new Vector2(16, 16), Painter.Colour(200, 100, 50));
        }));

        Assert.Equal((200u, 100u, 50u, 255u), Bytes(VkFormat.R8G8B8A8Unorm, pixels[(8 * Width) + 4]));
        Assert.Equal((200u, 100u, 50u, 255u), Bytes(VkFormat.R8G8B8A8Unorm, pixels[(8 * Width) + 12]));
        Assert.Equal((0u, 0u, 0u, 255u), Bytes(VkFormat.R8G8B8A8Unorm, pixels[(8 * Width) + 20]));
    }

    [Fact]
    public void Nothing_is_drawn_outside_the_toolkits_clip_rectangle()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var pixels = Draw(renderer, picture, painter.Frame(Width, Height, list =>
        {
            list.PushClipRect(new Vector2(10, 6), new Vector2(20, 12), false);
            list.AddRectFilled(new Vector2(-50, -50), new Vector2(500, 500), Painter.Colour(255, 255, 255));
            list.PopClipRect();
        }));

        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var inside = x >= 10 && x < 20 && y >= 6 && y < 12;
                Assert.True((pixels[(y * Width) + x] & 0xFFFFFF) == (inside ? 0xFFFFFFu : 0u), $"({x},{y}) is {pixels[(y * Width) + x]:x8}");
            }
        }
    }

    [Fact]
    public void A_frame_drawn_for_a_bigger_display_is_spread_over_the_picture()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));

        // The toolkit's display is twice the picture each way: its right-hand half is the picture's.
        var pixels = Draw(renderer, picture, painter.Frame(Width * 2, Height * 2, list => list.AddRectFilled(new Vector2(Width, 0), new Vector2(Width * 2, Height * 2), Painter.Colour(255, 255, 255))));
        Assert.Equal(0u, pixels[(16 * Width) + 31] & 0xFFFFFF);
        Assert.Equal(0xFFFFFFu, pixels[(16 * Width) + 32] & 0xFFFFFF);
        Assert.Equal(0xFFFFFFu, pixels[(31 * Width) + 63] & 0xFFFFFF);
    }

    [Fact]
    public void Each_picture_of_several_is_drawn_from_its_own_buffers()
    {
        using var painter = new Painter();
        DeviceImage[] pictures = [NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1), NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1), NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1)];
        try
        {
            using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(Width, Height, VkFormat.R8G8B8A8Unorm, [.. pictures.Select(p => p.Image)], VkImageLayout.TransferSrcOptimal, MenuEncoding.SrgbEncoded));
            Assert.Equal(3, renderer.ImageCount);

            // All three recorded before any is run, each with a rectangle of its own: what one wrote, the next must
            // not have written over.
            var commands = new VkCommandBuffer[3];
            for (var i = 0; i < 3; i++)
            {
                var at = i * 16;
                commands[i] = Rig.NewCommandBuffer();
                Rig.Begin(commands[i]);
                Assert.True(renderer.Record(commands[i], i, painter.Frame(Width, Height, list => list.AddRectFilled(new Vector2(at, 0), new Vector2(at + 16, Height), Painter.Colour(255, 255, 255))), 203f));
                Rig.End(commands[i]);
            }

            for (var i = 0; i < 3; i++)
            {
                Rig.Run(commands[i]);
                Rig.Free(commands[i]);
            }

            for (var i = 0; i < 3; i++)
            {
                var pixels = Rig.Read(pictures[i]);
                for (var column = 0; column < 4; column++)
                {
                    Assert.Equal(column == i ? 0xFFFFFFu : 0u, pixels[(16 * Width) + (column * 16) + 8] & 0xFFFFFF);
                }
            }

            Assert.Equal(3, renderer.Frames);
            Assert.Equal(1, renderer.TexturesCreated);
        }
        finally
        {
            foreach (var picture in pictures)
            {
                picture.Dispose();
            }
        }
    }

    [Fact]
    public void The_menu_is_drawn_and_a_frame_of_it_allocates_nothing()
    {
        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();
        var input = new MenuInput { Width = 640, Height = 360, Seconds = 1f / 60 };
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1, 640, 360);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var commands = Rig.NewCommandBuffer();
        void Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                model.Status = model.Status with { FramesPerSecond = 100 + (i % 40) };
                menu.Frame(model, input);
                Rig.Begin(commands);
                Assert.True(renderer.Record(commands, 0, menu.DrawData, 203f), renderer.LastFailure);
                Rig.End(commands);
                Rig.Run(commands);
            }
        }

        Opened(menu, model, input);
        Frames(3);
        var drawn = Rig.Read(picture).Count(p => (p & 0xFFFFFF) != 0);
        Assert.InRange(drawn, 640 * 360 / 50, 640 * 360);
        Assert.Equal(0, Allocations.Measure(() => Frames(200)));
        Assert.Equal(1, renderer.TexturesAlive);
        Rig.Free(commands);
    }

    [Fact]
    public void A_renderer_that_goes_hands_the_textures_back_and_the_next_one_draws_the_same()
    {
        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();
        var input = new MenuInput { Width = 640, Height = 360, Seconds = 1f / 60 };
        using var first = NewPicture(VkFormat.R8G8B8A8Unorm, 0.2f, 0.2f, 0.2f, 1, 640, 360);
        using var second = NewPicture(VkFormat.R8G8B8A8Unorm, 0.2f, 0.2f, 0.2f, 1, 640, 360);
        uint[] before;
        Opened(menu, model, input);
        using (var renderer = MenuRenderer.Create(Rig.Device, Target(first, MenuEncoding.SrgbEncoded)))
        {
            menu.Frame(model, input);
            before = Draw(renderer, first, menu.DrawData);
            Assert.Equal((1L, 1), (renderer.TexturesCreated, renderer.TexturesAlive));
        }

        // Frames go by with nobody to draw them: the menu is open on a swapchain that is being made again.
        menu.Frame(model, input);
        menu.Frame(model, input);
        using (var renderer = MenuRenderer.Create(Rig.Device, Target(second, MenuEncoding.SrgbEncoded)))
        {
            menu.Frame(model, input);
            var after = Draw(renderer, second, menu.DrawData);
            Assert.Equal((1L, 1), (renderer.TexturesCreated, renderer.TexturesAlive));
            Assert.Equal(before, after);
        }
    }

    [Fact]
    public void A_menu_that_grows_gets_its_bigger_letters_and_the_old_texture_goes_when_no_picture_draws_with_it()
    {
        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();

        // Drawn for a 2160-line display, where the letters are biggest, and shown small: what is under test is the
        // texture, not where the pixels land.
        var input = new MenuInput { Width = 3840, Height = 2160, Seconds = 1f / 60 };
        DeviceImage[] pictures = [NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1, 640, 360), NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1, 640, 360), NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1, 640, 360)];
        try
        {
            using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(640, 360, VkFormat.R8G8B8A8Unorm, [.. pictures.Select(p => p.Image)], VkImageLayout.TransferSrcOptimal, MenuEncoding.SrgbEncoded));
            var most = 0;
            var frame = 0;
            void Frames(int count)
            {
                for (var i = 0; i < count; i++, frame++)
                {
                    menu.Frame(model, input);
                    var commands = Rig.NewCommandBuffer();
                    Rig.Begin(commands);
                    Assert.True(renderer.Record(commands, frame % 3, menu.DrawData, 203f), renderer.LastFailure);
                    Rig.End(commands);
                    Rig.Run(commands);
                    Rig.Free(commands);
                    most = Math.Max(most, renderer.TexturesAlive);
                }
            }

            Opened(menu, model, input);
            Frames(6);
            var small = Rig.Read(pictures[(frame - 1) % 3]).Count(p => (p & 0xFFFFFF) != 0);

            // Every size the setting has, one after another: letters of sizes the texture has not held yet, and
            // more of them than it has room for.
            for (var scale = 0.5f; scale <= 3.01f; scale += 0.25f)
            {
                model.MenuSettings.Scale.Set(scale);
                Frames(4);
            }

            Frames(12);
            var big = Rig.Read(pictures[(frame - 1) % 3]).Count(p => (p & 0xFFFFFF) != 0);
            Log($"textures created {renderer.TexturesCreated}, most alive at once {most}, alive at the end {renderer.TexturesAlive}; pixels drawn {small} then {big}");
            Assert.True(big > small * 2, $"{big} pixels drawn at three times the size against {small}");
            Assert.True(renderer.TexturesCreated > 1, "the letters of every size fitted the first texture: this test no longer makes the toolkit ask for a bigger one");
            Assert.Equal(1, renderer.TexturesAlive);
            Assert.InRange(most, 2, 4);
        }
        finally
        {
            foreach (var picture in pictures)
            {
                picture.Dispose();
            }
        }
    }

    /// <summary>
    /// A swapchain need not hand out every image it has: a driver that gives the first free one goes round two or
    /// three of five. A texture the menu has outgrown waits for the pictures whose frames draw with it, not for
    /// ones that never come, or each size the menu is given would keep one until there was no place left.
    /// </summary>
    [Fact]
    public void An_old_texture_does_not_wait_for_pictures_that_are_never_drawn()
    {
        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();
        var input = new MenuInput { Width = 3840, Height = 2160, Seconds = 1f / 60 };
        var pictures = new DeviceImage[5];
        for (var i = 0; i < pictures.Length; i++)
        {
            pictures[i] = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1, 640, 360);
        }

        try
        {
            using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(640, 360, VkFormat.R8G8B8A8Unorm, [.. pictures.Select(p => p.Image)], VkImageLayout.TransferSrcOptimal, MenuEncoding.SrgbEncoded));
            var most = 0;
            var frame = 0;
            void Frames(int count)
            {
                for (var i = 0; i < count; i++, frame++)
                {
                    menu.Frame(model, input);
                    var commands = Rig.NewCommandBuffer();
                    Rig.Begin(commands);

                    // Only the first two of the five, ever.
                    Assert.True(renderer.Record(commands, frame % 2, menu.DrawData, 203f), renderer.LastFailure);
                    Rig.End(commands);
                    Rig.Run(commands);
                    Rig.Free(commands);
                    most = Math.Max(most, renderer.TexturesAlive);
                }
            }

            Opened(menu, model, input);
            Frames(6);

            // Every size there is, up and down, several times over: many more textures than there are places.
            for (var round = 0; round < 6; round++)
            {
                for (var scale = 0.5f; scale <= 3.01f; scale += 0.25f)
                {
                    model.MenuSettings.Scale.Set(round % 2 == 0 ? scale : 3.5f - scale);
                    Frames(4);
                }
            }

            Frames(8);
            Log($"textures created {renderer.TexturesCreated}, most alive at once {most}, alive at the end {renderer.TexturesAlive}");
            Assert.True(renderer.TexturesCreated > 1, "the letters of every size fitted the first texture: this test no longer makes the toolkit ask for a bigger one");
            Assert.Equal(1, renderer.TexturesAlive);
            Assert.InRange(most, 2, 4);
        }
        finally
        {
            foreach (var picture in pictures)
            {
                picture.Dispose();
            }
        }
    }

    /// <summary>
    /// The menu changing size, page, place and contents at random while three pictures take turns, as a swapchain's
    /// do: every frame is recorded and run, the validation layer says nothing, and textures do not pile up.
    /// </summary>
    [Fact]
    public void Whatever_the_menu_does_the_renderer_draws_it()
    {
        using var menu = MenuSupport.NewMenu();
        var model = new HdrMenu();
        var input = new MenuInput { Width = 640, Height = 360, Seconds = 1f / 60 };
        DeviceImage[] pictures = [NewPicture(VkFormat.A2B10G10R10UnormPack32, 0.4f, 0.4f, 0.4f, 1, 640, 360), NewPicture(VkFormat.A2B10G10R10UnormPack32, 0.4f, 0.4f, 0.4f, 1, 640, 360), NewPicture(VkFormat.A2B10G10R10UnormPack32, 0.4f, 0.4f, 0.4f, 1, 640, 360)];
        try
        {
            using var renderer = MenuRenderer.Create(Rig.Device, new MenuTarget(640, 360, VkFormat.A2B10G10R10UnormPack32, [.. pictures.Select(p => p.Image)], VkImageLayout.TransferSrcOptimal, MenuEncoding.Hdr10));
            var random = new Random(7);
            (int Width, int Height)[] sizes = [(64, 36), (640, 360), (1920, 1080), (3840, 2160), (7680, 4320), (1, 1)];
            var keys = Enum.GetValues<MenuKeys>();
            var controls = model.Pages.ToArray().SelectMany(p => p.Controls.ToArray()).Distinct().ToArray();
            var commands = Rig.NewCommandBuffer();
            var (drawn, most) = (0, 0);
            for (var frame = 0; frame < 3000; frame++)
            {
                if (random.Next(100) == 0)
                {
                    (input.Width, input.Height) = sizes[random.Next(sizes.Length)];
                }

                if (random.Next(20) == 0)
                {
                    var control = controls[random.Next(controls.Length)];
                    control.Set(control.Minimum + ((float)random.NextDouble() * (control.Maximum - control.Minimum)));
                }

                input.Held = random.Next(3) == 0 ? keys[random.Next(keys.Length)] : MenuKeys.None;
                input.Pressed = input.Held;
                input.HasPointer = random.Next(2) == 0;
                (input.PointerX, input.PointerY) = (random.Next(0, Math.Max(input.Width, 1)), random.Next(0, Math.Max(input.Height, 1)));
                input.Buttons = random.Next(10) == 0 ? MenuButtons.Left : MenuButtons.None;
                model.Requests = MenuRequests.None;
                menu.Frame(model, input);

                // A frame the renderer has nothing for is a frame without a menu, and says no more than that.
                Rig.Begin(commands);
                var recorded = renderer.Record(commands, frame % 3, menu.DrawData, model.WhiteNits);
                Assert.True(recorded || renderer.LastFailure is null, renderer.LastFailure);
                Rig.End(commands);
                if (recorded)
                {
                    Rig.Run(commands);
                    drawn++;
                }

                most = Math.Max(most, renderer.TexturesAlive);
            }

            Rig.Free(commands);
            Log($"{drawn} of 3000 frames drawn, {renderer.TexturesCreated} textures made, at most {most} alive at once, {renderer.TexturesAlive} at the end");
            Assert.InRange(drawn, 2500, 3000);
            Assert.InRange(most, 1, 6);
        }
        finally
        {
            foreach (var picture in pictures)
            {
                picture.Dispose();
            }
        }
    }

    [Fact]
    public void A_target_the_menu_cannot_be_drawn_into_is_refused_before_anything_is_made()
    {
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1);
        var good = Target(picture, MenuEncoding.SrgbEncoded);
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Width = 0 }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Height = -1 }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Format = VkFormat.Undefined }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Layout = VkImageLayout.Undefined }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Encoding = (MenuEncoding)7 }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Images = [] }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Images = [picture.Image, default] }));
        Assert.Throws<ArgumentException>(() => MenuRenderer.Create(Rig.Device, good with { Images = new VkImage[33] }));
    }

    [Fact]
    public void A_frame_with_nothing_in_it_records_nothing()
    {
        using var painter = new Painter();
        using var picture = NewPicture(VkFormat.R8G8B8A8Unorm, 0, 0, 0, 1);
        using var renderer = MenuRenderer.Create(Rig.Device, Target(picture, MenuEncoding.SrgbEncoded));
        var commands = Rig.NewCommandBuffer();
        Rig.Begin(commands);
        Assert.False(renderer.Record(commands, 0, null, 203f));
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.Record(commands, 1, null, 203f));
        Assert.Throws<ArgumentOutOfRangeException>(() => renderer.Record(commands, -1, null, 203f));
        Rig.End(commands);
        Rig.Free(commands);
        Assert.Equal(0, renderer.Frames);
    }

    [Fact]
    public void The_vertex_the_pipeline_is_told_of_is_the_toolkits()
    {
        // The pipeline reads a position at 0, a place in the texture at 8 and four bytes of colour at 16, and the
        // indices as 16 bits.
        Assert.Equal(20, sizeof(ImDrawVert));
        ImDrawVert vertex = default;
        Assert.Equal(8, (int)((byte*)&vertex.Uv - (byte*)&vertex));
        Assert.Equal(16, (int)((byte*)&vertex.Col - (byte*)&vertex));

        // Does not compile where the toolkit was built with indices of 32 bits.
        ImDrawList list = default;
        ushort* indices = list.IdxBuffer.Data;
        Assert.True(indices == null);
    }

    /// <summary>
    /// The frames a menu that has just been opened draws nothing in: the toolkit lays a window out before it shows
    /// it. The renderer records nothing for them, which is what it says of a frame with nothing in it.
    /// </summary>
    private static void Opened(ImGuiMenu menu, MenuModel model, in MenuInput input)
    {
        menu.Frame(model, input);
        Assert.Equal(0, menu.DrawData->TotalVtxCount);
        menu.Frame(model, input);
        Assert.NotEqual(0, menu.DrawData->TotalVtxCount);
    }

    private static MenuTarget Target(DeviceImage picture, MenuEncoding encoding) =>
        new(picture.Width, picture.Height, picture.Format, [picture.Image], VkImageLayout.TransferSrcOptimal, encoding);

    /// <summary>A picture of one colour, in the layout the tests read it in.</summary>
    private DeviceImage NewPicture(VkFormat format, float red, float green, float blue, float alpha, int width = Width, int height = Height)
    {
        var picture = Rig.CreateDestination(width, height, format);
        var commands = Rig.NewCommandBuffer();
        Rig.Begin(commands);
        Rig.Transition(commands, picture.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal);
        var value = new VkClearColorValue(red, green, blue, alpha);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        Rig.D.CmdClearColorImage(commands, picture.Image, VkImageLayout.TransferDstOptimal, &value, 1, &range);
        Rig.Transition(commands, picture.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
        Rig.End(commands);
        Rig.Run(commands);
        Rig.Free(commands);
        return picture;
    }

    /// <summary>Records a frame over the picture, runs it and reads the picture back.</summary>
    private uint[] Draw(MenuRenderer renderer, DeviceImage picture, ImDrawData* frame, float whiteNits = 203f)
    {
        Record(renderer, frame, whiteNits);
        return Rig.Read(picture);
    }

    /// <summary>Records a frame over the picture the renderer is for, and runs it.</summary>
    private void Record(MenuRenderer renderer, ImDrawData* frame, float whiteNits)
    {
        var commands = Rig.NewCommandBuffer();
        Rig.Begin(commands);
        Assert.True(renderer.Record(commands, 0, frame, whiteNits), renderer.LastFailure);
        Rig.End(commands);
        Rig.Run(commands);
        Rig.Free(commands);
    }

    private static (uint Red, uint Green, uint Blue, uint Alpha) Bytes(VkFormat format, uint pixel) => format == VkFormat.B8G8R8A8Unorm
        ? ((pixel >> 16) & 0xFF, (pixel >> 8) & 0xFF, pixel & 0xFF, pixel >> 24)
        : (pixel & 0xFF, (pixel >> 8) & 0xFF, (pixel >> 16) & 0xFF, pixel >> 24);

    private static (double Red, double Green, double Blue, uint Alpha) Codes(VkFormat format, uint pixel) => format == VkFormat.A2R10G10B10UnormPack32
        ? ((pixel >> 20) & 0x3FF, (pixel >> 10) & 0x3FF, pixel & 0x3FF, pixel >> 30)
        : (pixel & 0x3FF, (pixel >> 10) & 0x3FF, (pixel >> 20) & 0x3FF, pixel >> 30);

    /// <summary>What an sRGB colour is in HDR10 with white at <paramref name="whiteNits"/>, as ten-bit codes, by the library's own arithmetic.</summary>
    private static (double Red, double Green, double Blue) Hdr10(uint red, uint green, uint blue, double whiteNits)
    {
        ColorMatrices.Bt709ToBt2020.Transform(TransferFunctions.SrgbDecode(red / 255.0), TransferFunctions.SrgbDecode(green / 255.0), TransferFunctions.SrgbDecode(blue / 255.0), out var wideRed, out var wideGreen, out var wideBlue);
        return (1023 * TransferFunctions.PqEncode(wideRed * whiteNits), 1023 * TransferFunctions.PqEncode(wideGreen * whiteNits), 1023 * TransferFunctions.PqEncode(wideBlue * whiteNits));
    }
}
