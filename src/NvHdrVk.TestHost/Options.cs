using System.Globalization;
using Vortice.Vulkan;

namespace NvHdrVk.TestHost;

internal enum Pattern
{
    /// <summary>Colour bars, a grey ramp and a moving white box.</summary>
    Bars,

    /// <summary>The whole image cleared to a colour that changes every frame.</summary>
    Clear,
}

/// <summary>The swapchain format the stand-in game asks for.</summary>
internal enum SwapchainFormat
{
    /// <summary>What most games take: BGRA8 sRGB, else BGRA8 UNORM, else RGBA8 sRGB, else the surface's first.</summary>
    Auto,
    Bgra8Srgb,
    Bgra8Unorm,
    Rgba8Srgb,
    Rgba8Unorm,

    /// <summary><c>A2B10G10R10_UNORM_PACK32</c> with the SDR colour space: ten bits of SDR, as DXVK asks for.</summary>
    Rgb10,

    /// <summary><c>A2R10G10B10_UNORM_PACK32</c> with the SDR colour space.</summary>
    Bgr10,

    /// <summary><c>A2B10G10R10_UNORM_PACK32</c> with <c>HDR10_ST2084</c>: a game doing its own HDR.</summary>
    Hdr10,

    /// <summary><c>R16G16B16A16_SFLOAT</c> with <c>EXTENDED_SRGB_LINEAR</c>: a game doing its own HDR in scRGB.</summary>
    ScRgb,
}

/// <summary>What the test host was asked to do.</summary>
internal sealed class Options
{
    public const string Usage =
        """
        nvhdr-testhost - a stand-in game for testing the nv-hdr-vk layer: an SDR Vulkan swapchain in an SDL3 window

        Usage: nvhdr-testhost [options]

          --frames <n>          present this many frames, then exit (300)
          --seconds <s>         or run for this long instead
          --size <w>x<h>        window size (1280x720)
          --pattern <p>         bars or clear (bars)
          --present-mode <m>    fifo, mailbox or immediate (fifo; falls back to fifo when not offered)
          --format <f>          bgra8-srgb, bgra8-unorm, rgba8-srgb, rgba8-unorm, rgb10, bgr10 (ten bits of SDR)
                                hdr10 or scrgb (a game's own HDR); the surface must offer it
                                (the first of bgra8-srgb, bgra8-unorm, rgba8-srgb that it offers)
          --colorspace          enable VK_EXT_swapchain_colorspace, as a game that knows about HDR does
                                (implied by --format hdr10 and scrgb)
          --mutable             a mutable-format swapchain with both the UNORM and the sRGB format listed, and a
                                view of an image made in each, as DXVK does
          --twin                a second window with a swapchain of its own, both presented in one call
          --no-idle             replace swapchains as soon as the program's own last frame is drawn, without
                                vkDeviceWaitIdle, as many games do
          --resize-every <n>    resize the window every n frames, between the size given and three quarters of it
          --recreate-every <n>  recreate the swapchain every n frames without a resize
          --load <n>            extra GPU work: n full-screen 4K blits each frame (0)
          --collect-every <n>   force a garbage collection in this program every n frames: a game with a managed
                                runtime of its own, beside the layer's
          --cycles <n>          before anything else, create and destroy an instance and device n times (0)
          --no-window           stop after the cycles: no window, no swapchain
          --validate            enable the Khronos validation layer and count what it reports
          --video-driver <d>    SDL video driver: wayland or x11 (SDL's choice)
          --help

        Exit codes: 0 done, 1 failed, 2 usage, 3 cannot run here (no display, no Vulkan device),
        4 stopped by its window being closed or the Escape key before all that was asked for.
        The last line printed is name=value pairs: frames, swapchains, cycles, surface_formats, validation_messages,
        host_collections, seconds.
        """;

    public int Frames { get; private set; } = 300;

    public double Seconds { get; private set; }

    public int Width { get; private set; } = 1280;

    public int Height { get; private set; } = 720;

    public Pattern Pattern { get; private set; } = Pattern.Bars;

    public VkPresentModeKHR PresentMode { get; private set; } = VkPresentModeKHR.Fifo;

    public int ResizeEvery { get; private set; }

    public int RecreateEvery { get; private set; }

    public int Load { get; private set; }

    public int CollectEvery { get; private set; }

    public int Cycles { get; private set; }

    public bool NoWindow { get; private set; }

    public bool Validate { get; private set; }

    public string? VideoDriver { get; private set; }

    public SwapchainFormat Format { get; private set; } = SwapchainFormat.Auto;

    public bool ColorSpace { get; private set; }

    public bool Mutable { get; private set; }

    public bool Twin { get; private set; }

    /// <summary>Swapchains are replaced as soon as the program's own last frame is drawn, without <c>vkDeviceWaitIdle</c>.</summary>
    public bool NoIdle { get; private set; }

    public bool Help { get; private set; }

    /// <summary>Reads the arguments. Null, with a sentence in <paramref name="error"/>, when they cannot be used.</summary>
    public static Options? Parse(ReadOnlySpan<string> args, out string? error)
    {
        var options = new Options();
        error = null;
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            switch (name)
            {
                case "--help" or "-h":
                    options.Help = true;
                    continue;
                case "--no-window":
                    options.NoWindow = true;
                    continue;
                case "--validate":
                    options.Validate = true;
                    continue;
                case "--colorspace":
                    options.ColorSpace = true;
                    continue;
                case "--mutable":
                    options.Mutable = true;
                    continue;
                case "--twin":
                    options.Twin = true;
                    continue;
                case "--no-idle":
                    options.NoIdle = true;
                    continue;
            }

            if (i + 1 >= args.Length)
            {
                error = $"{name} needs a value, or is not an option";
                return null;
            }

            var value = args[++i];
            var ok = name switch
            {
                "--frames" => Count(value, 0, out var n) && Set(() => options.Frames = n),
                "--seconds" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s is > 0 and < 86400 && Set(() => options.Seconds = s),
                "--size" => Size(value, out var w, out var h) && Set(() => (options.Width, options.Height) = (w, h)),
                "--pattern" => Enum.TryParse<Pattern>(value, ignoreCase: true, out var p) && Enum.IsDefined(p) && !char.IsAsciiDigit(value[0]) && Set(() => options.Pattern = p),
                "--present-mode" => PresentModeOf(value) is { } mode && Set(() => options.PresentMode = mode),
                "--format" => FormatOf(value) is { } format && Set(() => options.Format = format),
                "--resize-every" => Count(value, 1, out var n) && Set(() => options.ResizeEvery = n),
                "--recreate-every" => Count(value, 1, out var n) && Set(() => options.RecreateEvery = n),
                "--load" => Count(value, 0, out var n) && n <= 1000 && Set(() => options.Load = n),
                "--collect-every" => Count(value, 1, out var n) && Set(() => options.CollectEvery = n),
                "--cycles" => Count(value, 0, out var n) && Set(() => options.Cycles = n),
                "--video-driver" => value is "wayland" or "x11" && Set(() => options.VideoDriver = value),
                _ => Unknown(name, out error),
            };
            if (!ok)
            {
                error ??= $"'{value}' is not a value for {name}";
                return null;
            }
        }

        if (options.Format is SwapchainFormat.Hdr10 or SwapchainFormat.ScRgb)
        {
            options.ColorSpace = true;
        }

        if (options.Mutable && options.Format is SwapchainFormat.Hdr10 or SwapchainFormat.ScRgb or SwapchainFormat.Rgb10 or SwapchainFormat.Bgr10)
        {
            error = "--mutable is for the 8-bit formats, which have an sRGB and a UNORM form";
            return null;
        }

        return options;
    }

    private static bool Set(Action assign)
    {
        assign();
        return true;
    }

    private static bool Unknown(string name, out string? error)
    {
        error = $"unknown option {name}";
        return false;
    }

    private static bool Count(string text, int minimum, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= minimum;

    private static bool Size(string text, out int width, out int height)
    {
        width = height = 0;
        var x = text.IndexOf('x', StringComparison.Ordinal);
        return x > 0
            && Count(text[..x], 16, out width) && Count(text[(x + 1)..], 16, out height)
            && width <= 16384 && height <= 16384;
    }

    private static SwapchainFormat? FormatOf(string text) => text switch
    {
        "bgra8-srgb" => SwapchainFormat.Bgra8Srgb,
        "bgra8-unorm" => SwapchainFormat.Bgra8Unorm,
        "rgba8-srgb" => SwapchainFormat.Rgba8Srgb,
        "rgba8-unorm" => SwapchainFormat.Rgba8Unorm,
        "rgb10" => SwapchainFormat.Rgb10,
        "bgr10" => SwapchainFormat.Bgr10,
        "hdr10" => SwapchainFormat.Hdr10,
        "scrgb" => SwapchainFormat.ScRgb,
        _ => null,
    };

    private static VkPresentModeKHR? PresentModeOf(string text) => text switch
    {
        "fifo" => VkPresentModeKHR.Fifo,
        "mailbox" => VkPresentModeKHR.Mailbox,
        "immediate" => VkPresentModeKHR.Immediate,
        _ => null,
    };
}
