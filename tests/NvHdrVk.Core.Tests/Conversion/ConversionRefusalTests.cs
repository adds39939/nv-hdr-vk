using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Core.Tests.Conversion;

public class ConversionRefusalTests
{
    private static readonly SwapchainRequest Usual = new(PixelFormat.Bgra8Srgb, SurfaceColorSpace.SrgbNonlinear, 2560, 1440, 1, false, false, false);

    [Theory]
    [InlineData(PixelFormat.Bgra8Srgb)]
    [InlineData(PixelFormat.Bgra8Unorm)]
    [InlineData(PixelFormat.Rgba8Srgb)]
    [InlineData(PixelFormat.Rgba8Unorm)]
    public void An_ordinary_sdr_swapchain_is_converted(PixelFormat format)
    {
        Assert.Equal(ConversionRefusal.None, ConversionRefusals.OfRequest(Usual with { Format = format }));
    }

    [Fact]
    public void Each_thing_a_request_can_rule_out_has_its_own_reason()
    {
        Assert.Equal(ConversionRefusal.GameIsHdr, ConversionRefusals.OfRequest(Usual with { ColorSpace = SurfaceColorSpace.Hdr10St2084 }));
        Assert.Equal(ConversionRefusal.GameIsHdr, ConversionRefusals.OfRequest(Usual with { ColorSpace = SurfaceColorSpace.OtherHdr }));
        Assert.Equal(ConversionRefusal.GameIsHdr, ConversionRefusals.OfRequest(Usual with { ColorSpace = SurfaceColorSpace.Unknown }));

        // Ten bits of SDR is SDR: DXVK gives it to a game that asked Direct3D for a 10-bit back buffer.
        Assert.Equal(ConversionRefusal.None, ConversionRefusals.OfRequest(Usual with { Format = PixelFormat.A2B10G10R10Unorm }));
        Assert.Equal(ConversionRefusal.None, ConversionRefusals.OfRequest(Usual with { Format = PixelFormat.A2R10G10B10Unorm }));
        Assert.Equal(ConversionRefusal.GameIsHdr, ConversionRefusals.OfRequest(Usual with { Format = PixelFormat.A2B10G10R10Unorm, ColorSpace = SurfaceColorSpace.Hdr10St2084 }));
        Assert.Equal(ConversionRefusal.NotAnSdrFormat, ConversionRefusals.OfRequest(Usual with { Format = PixelFormat.Unknown }));
        Assert.Equal(ConversionRefusal.Layered, ConversionRefusals.OfRequest(Usual with { ArrayLayers = 2 }));
        Assert.Equal(ConversionRefusal.Layered, ConversionRefusals.OfRequest(Usual with { ArrayLayers = 0 }));
        Assert.Equal(ConversionRefusal.UnsupportedFlags, ConversionRefusals.OfRequest(Usual with { HasUnsupportedFlags = true }));
        Assert.Equal(ConversionRefusal.UnknownStructure, ConversionRefusals.OfRequest(Usual with { HasUnknownStructure = true }));
        Assert.Equal(ConversionRefusal.Translucent, ConversionRefusals.OfRequest(Usual with { BlendsWithAlpha = true }));
    }

    [Theory]
    [InlineData(0, 1080)]
    [InlineData(1920, 0)]
    [InlineData(-1, 1080)]
    [InlineData(ConversionRefusals.MaxSide + 1, 1080)]
    [InlineData(1920, int.MaxValue)]
    public void A_size_of_nothing_or_beyond_an_image_is_refused(int width, int height)
    {
        Assert.Equal(ConversionRefusal.BadExtent, ConversionRefusals.OfRequest(Usual with { Width = width, Height = height }));
        Assert.Equal(ConversionRefusal.None, ConversionRefusals.OfRequest(Usual with { Width = 1, Height = 1 }));
        Assert.Equal(ConversionRefusal.None, ConversionRefusals.OfRequest(Usual with { Width = ConversionRefusals.MaxSide, Height = ConversionRefusals.MaxSide }));
    }

    /// <summary>What says most about the game is named first: a game doing its own HDR is not told about its flags.</summary>
    [Fact]
    public void When_several_things_stand_in_the_way_the_one_about_the_game_is_named()
    {
        var everything = new SwapchainRequest(PixelFormat.Unknown, SurfaceColorSpace.OtherHdr, 0, 0, 4, true, true, true);
        Assert.Equal(ConversionRefusal.GameIsHdr, ConversionRefusals.OfRequest(everything));
        Assert.Equal(ConversionRefusal.NotAnSdrFormat, ConversionRefusals.OfRequest(everything with { ColorSpace = SurfaceColorSpace.SrgbNonlinear }));
    }

    [Fact]
    public void Every_reason_has_a_code_of_its_own_that_reads_back_and_a_sentence()
    {
        var all = ConversionRefusals.All.ToArray();
        Assert.Equal(Enum.GetValues<ConversionRefusal>().Order(), all.Order());

        var codes = all.Select(r => r.Code()).ToArray();
        Assert.Equal(codes.Length, codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(codes, code => Assert.Matches("^[a-z][a-z0-9-]*$", code));
        Assert.All(all, r => Assert.Equal(r, ConversionRefusals.FromCode(r.Code())));
        Assert.All(all, r => Assert.EndsWith(".", r.Describe(), StringComparison.Ordinal));
        Assert.Equal(all.Length, all.Select(r => r.Describe()).Distinct(StringComparer.Ordinal).Count());

        // What to do is a sentence of its own, short enough for a line of the layer's log (240 bytes, of which the
        // line's start takes some), and the whole text is the two together.
        Assert.All(all, r => Assert.EndsWith(".", r.Why(), StringComparison.Ordinal));
        Assert.All(all.Where(r => r.Advice().Length != 0), r =>
        {
            Assert.EndsWith(".", r.Advice(), StringComparison.Ordinal);
            Assert.InRange(r.Advice().Length, 1, 200);
            Assert.Equal($"{r.Why()} {r.Advice()}", r.Describe());
        });
        Assert.All(all.Where(r => r.Advice().Length == 0), r => Assert.Equal(r.Why(), r.Describe()));
        Assert.All(all, r => Assert.InRange(r.Why().Length, 1, ConversionRefusals.MaxWhyLength));
        Assert.All(all, r => Assert.True(System.Text.Ascii.IsValid(r.Why()) && System.Text.Ascii.IsValid(r.Advice()), r.ToString()));

        // The layer's line for a swapchain left alone, at its longest, holds the sentence whole.
        Assert.All(all, r => Assert.InRange(
            $"device 10 swapchain 10: 16384x16384 A2B10G10R10UnormPack32 ExtendedSrgbNonLinearEXT left as it is, reason={r.Code()}: {r.Why()}".Length, 1, NvHdrVk.Core.Diagnostics.LogMessage.Capacity));
        Assert.Contains("PROTON_ENABLE_WAYLAND=1", ConversionRefusal.NoHdrFormat.Advice(), StringComparison.Ordinal);
        Assert.Contains("gamescope --hdr-enabled", ConversionRefusal.NoHdrFormat.Advice(), StringComparison.Ordinal);

        Assert.Null(ConversionRefusals.FromCode("no-such-reason"));
        Assert.Null(ConversionRefusals.FromCode(null));
        Assert.Null(ConversionRefusals.FromCode("unknown"));
        Assert.Equal("unknown", ((ConversionRefusal)999).Code());
    }

    /// <summary>The codes are read by tools and written in notes: one that is released does not change.</summary>
    [Fact]
    public void The_codes_are_the_ones_released()
    {
        Assert.Equal(
            "none game-is-hdr not-an-sdr-format layered unsupported-flags unknown-structure translucent bad-extent no-colorspace-extension surface-query-failed no-hdr-format no-color-attachment proxy-unsupported present-queue-cannot-draw setup-failed pass-through",
            string.Join(' ', ConversionRefusals.All.ToArray().Select(r => r.Code())));
    }
}
