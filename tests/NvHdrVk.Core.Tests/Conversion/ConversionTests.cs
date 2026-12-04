using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Conversion;

public class ConversionTests
{
    [Fact]
    public void Formats_describe_themselves()
    {
        Assert.Equal(0, PixelFormat.Unknown.BytesPerPixel());
        foreach (var format in Enum.GetValues<PixelFormat>().Where(f => f != PixelFormat.Unknown))
        {
            Assert.Equal(4, format.BytesPerPixel());
            Assert.True(format.Is8Bit() ^ format.Is10Bit(), format.ToString());
        }

        Assert.True(PixelFormat.Bgra8Unorm.IsBlueFirst());
        Assert.True(PixelFormat.Bgra8Srgb.IsBlueFirst());
        Assert.True(PixelFormat.A2R10G10B10Unorm.IsBlueFirst());
        Assert.False(PixelFormat.Rgba8Unorm.IsBlueFirst());
        Assert.False(PixelFormat.A2B10G10R10Unorm.IsBlueFirst()); // red in the low bits: what TrueHDR writes

        Assert.True(PixelFormat.Bgra8Srgb.IsSrgbEncoded());
        Assert.False(PixelFormat.Bgra8Unorm.IsSrgbEncoded());
        Assert.Equal(PixelFormat.Bgra8Unorm, PixelFormat.Bgra8Srgb.UnormSibling());
        Assert.Equal(PixelFormat.Rgba8Unorm, PixelFormat.Rgba8Srgb.UnormSibling());
        Assert.Equal(PixelFormat.A2B10G10R10Unorm, PixelFormat.A2B10G10R10Unorm.UnormSibling());
        Assert.False(PixelFormat.Unknown.Is8Bit());

        // What the shader pass converts from, and what a file of a frame as the game stored it is called.
        Assert.All(Enum.GetValues<PixelFormat>(), f => Assert.Equal(f != PixelFormat.Unknown, f.IsSdrSource()));
        Assert.Equal(
            ["rgba", "rgba", "bgra", "bgra", "rgb10", "bgr10"],
            ((PixelFormat[])[PixelFormat.Rgba8Unorm, PixelFormat.Rgba8Srgb, PixelFormat.Bgra8Unorm, PixelFormat.Bgra8Srgb, PixelFormat.A2B10G10R10Unorm, PixelFormat.A2R10G10B10Unorm]).Select(f => f.RawExtension()));
    }

    [Theory]
    [InlineData(1920, 1080, PixelFormat.Bgra8Unorm, SurfaceColorSpace.SrgbNonlinear, true)]
    [InlineData(1920, 1080, PixelFormat.Rgba8Srgb, SurfaceColorSpace.SrgbNonlinear, true)]
    [InlineData(1920, 1080, PixelFormat.A2B10G10R10Unorm, SurfaceColorSpace.SrgbNonlinear, false)] // 10-bit SDR: not what TrueHDR takes
    [InlineData(1920, 1080, PixelFormat.A2B10G10R10Unorm, SurfaceColorSpace.Hdr10St2084, false)] // the game does its own HDR
    [InlineData(1920, 1080, PixelFormat.Bgra8Unorm, SurfaceColorSpace.OtherHdr, false)]
    [InlineData(0, 1080, PixelFormat.Bgra8Unorm, SurfaceColorSpace.SrgbNonlinear, false)]
    [InlineData(1920, 1080, PixelFormat.Unknown, SurfaceColorSpace.SrgbNonlinear, false)]
    [InlineData(1920, 1080, PixelFormat.Bgra8Unorm, SurfaceColorSpace.Unknown, false)]
    public void Only_eight_bit_srgb_pictures_are_converted(int width, int height, PixelFormat format, SurfaceColorSpace space, bool convertible) =>
        Assert.Equal(convertible, new SourceDescription(width, height, format, space).IsConvertibleSdr);

    private sealed class FakeConverter : IHdrConverter
    {
        public HdrConverterCapabilities Capabilities => new(RequiresCuda: false, AcceptsBlueFirst: true, LoadMayBlock: false, ReloadsOnResize: false);

        public bool IsReady { get; private set; } = true;

        public HdrSettings Applied { get; private set; }

        public void Apply(in HdrSettings settings) => Applied = settings;

        public void Dispose() => IsReady = false;
    }

    /// <summary>The seam every converter shares is usable through the interface alone.</summary>
    [Fact]
    public void A_converter_is_driven_through_the_interface()
    {
        IHdrConverter converter = new FakeConverter();
        Assert.True(converter.IsReady);
        Assert.False(converter.Capabilities.RequiresCuda);
        converter.Apply(HdrSettings.Default with { PeakNits = 800 });
        Assert.Equal(800, ((FakeConverter)converter).Applied.PeakNits);
        converter.Dispose();
        Assert.False(converter.IsReady);
    }
}
