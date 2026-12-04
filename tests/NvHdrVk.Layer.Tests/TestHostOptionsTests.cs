using NvHdrVk.TestHost;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>The test host's own parts that need no GPU: its arguments and its pictures.</summary>
public class TestHostOptionsTests
{
    [Fact]
    public void The_defaults_are_a_short_run_in_a_720p_window()
    {
        var options = Options.Parse([], out var error);
        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal((300, 1280, 720, Pattern.Bars, VkPresentModeKHR.Fifo), (options.Frames, options.Width, options.Height, options.Pattern, options.PresentMode));
        Assert.False(options.Validate || options.NoWindow || options.Help);
        Assert.Equal((0, 0, 0, 0), (options.Cycles, options.Load, options.ResizeEvery, options.RecreateEvery));
    }

    [Fact]
    public void Every_option_is_read()
    {
        var options = Options.Parse(
            ["--frames", "10", "--seconds", "2.5", "--size", "1920x1080", "--pattern", "clear", "--present-mode", "mailbox", "--resize-every", "5",
             "--recreate-every", "7", "--load", "3", "--cycles", "9", "--collect-every", "11", "--no-window", "--validate", "--video-driver", "x11"], out var error);
        Assert.Null(error);
        Assert.NotNull(options);
        Assert.Equal((10, 2.5, 1920, 1080), (options.Frames, options.Seconds, options.Width, options.Height));
        Assert.Equal((Pattern.Clear, VkPresentModeKHR.Mailbox), (options.Pattern, options.PresentMode));
        Assert.Equal((5, 7, 3, 9, 11), (options.ResizeEvery, options.RecreateEvery, options.Load, options.Cycles, options.CollectEvery));
        Assert.True(options.NoWindow && options.Validate);
        Assert.Equal("x11", options.VideoDriver);
        Assert.True(Options.Parse(["--help"], out _)!.Help);
    }

    [Theory]
    [InlineData("--frames")]
    [InlineData("--frames", "-1")]
    [InlineData("--frames", "many")]
    [InlineData("--seconds", "0")]
    [InlineData("--seconds", "NaN")]
    [InlineData("--size", "1280")]
    [InlineData("--size", "0x720")]
    [InlineData("--size", "99999x720")]
    [InlineData("--pattern", "1")]
    [InlineData("--pattern", "stripes")]
    [InlineData("--present-mode", "fast")]
    [InlineData("--resize-every", "0")]
    [InlineData("--collect-every", "0")]
    [InlineData("--load", "5000")]
    [InlineData("--video-driver", "cocoa")]
    [InlineData("--unknown", "x")]
    [InlineData("stray")]
    public void What_cannot_be_used_is_refused_with_a_sentence(params string[] args)
    {
        Assert.Null(Options.Parse(args, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void The_bars_picture_is_bars_over_a_grey_ramp_with_a_white_square()
    {
        const int Width = 640, Height = 360;
        var pixels = new byte[Width * Height * 4];
        Patterns.Bars(pixels, Width, Height);
        (byte B, byte G, byte R, byte A) At(int x, int y) => (pixels[((y * Width) + x) * 4], pixels[(((y * Width) + x) * 4) + 1], pixels[(((y * Width) + x) * 4) + 2], pixels[(((y * Width) + x) * 4) + 3]);

        Assert.Equal((255, 255, 255, 255), At(10, 10));                   // the square
        Assert.Equal((255, 255, 255, 255), At(70, 100));                  // white bar
        Assert.Equal((0, 255, 255, 255), At(Width / 8 + 5, 100));         // yellow: no blue
        Assert.Equal((0, 0, 255, 255), At((Width * 5 / 8) + 5, 100));     // red
        Assert.Equal((255, 0, 0, 255), At((Width * 6 / 8) + 5, 100));     // blue
        Assert.Equal((0, 0, 0, 255), At(Width - 1, 100));                 // black
        Assert.Equal((0, 0, 0, 255), At(0, Height - 1));                  // the ramp's dark end
        Assert.Equal((255, 255, 255, 255), At(Width - 1, Height - 1));    // and its bright end
        var middle = At(Width / 2, Height - 1);
        Assert.InRange(middle.G, 126, 129);
        Assert.Equal((middle.G, middle.G), (middle.B, middle.R));

        Assert.Throws<ArgumentOutOfRangeException>(() => Patterns.Bars(new byte[16], Width, Height));
    }

    [Fact]
    public void The_clear_colour_walks_round_the_hues_and_repeats()
    {
        Assert.Equal((1f, 0f, 0f), Patterns.ClearColor(0));
        Assert.Equal((0f, 1f, 0f), Patterns.ClearColor(120));
        Assert.Equal((0f, 0f, 1f), Patterns.ClearColor(240));
        Assert.Equal(Patterns.ClearColor(30), Patterns.ClearColor(390));
        for (var frame = 0; frame < 720; frame++)
        {
            var (r, g, b) = Patterns.ClearColor(frame);
            Assert.InRange(r, 0f, 1f);
            Assert.InRange(g, 0f, 1f);
            Assert.InRange(b, 0f, 1f);
        }
    }
}
