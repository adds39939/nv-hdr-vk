using NvHdrVk.Core.Color;

namespace NvHdrVk.Core.Tests.Color;

public class ColorMatrixTests
{
    /// <summary>ITU-R BT.2087-0, the matrix from BT.709 to BT.2020 primaries, to its four published decimals.</summary>
    [Fact]
    public void Bt709_to_bt2020_matches_bt2087()
    {
        var m = ColorMatrices.Bt709ToBt2020;
        double[] actual = [m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33];
        double[] published = [0.6274, 0.3293, 0.0433, 0.0691, 0.9195, 0.0114, 0.0164, 0.0880, 0.8956];
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(published[i], actual[i], 4);
        }
    }

    /// <summary>BT.709's luma coefficients are the Y row of its RGB-to-XYZ matrix.</summary>
    [Fact]
    public void Bt709_luminance_weights_are_the_published_ones()
    {
        var (r, g, b) = ColorMatrices.Bt709Luminance;
        Assert.Equal(0.2126, r, 4);
        Assert.Equal(0.7152, g, 4);
        Assert.Equal(0.0722, b, 4);
        Assert.Equal(1.0, r + g + b, 12);
    }

    /// <summary>BT.2020's luma coefficients, from the same derivation, check the derivation rather than one table.</summary>
    [Fact]
    public void Bt2020_luminance_weights_fall_out_of_the_same_derivation()
    {
        var m = ColorMatrices.RgbToXyz(Primaries.Bt2020);
        Assert.Equal(0.2627, m.M21, 4);
        Assert.Equal(0.6780, m.M22, 4);
        Assert.Equal(0.0593, m.M23, 4);
    }

    [Fact]
    public void White_and_greys_are_unchanged_by_the_gamut_conversion()
    {
        foreach (var v in new[] { 0.0, 0.18, 0.5, 1.0 })
        {
            ColorMatrices.Bt709ToBt2020.Transform(v, v, v, out var r, out var g, out var b);
            Assert.Equal(v, r, 12);
            Assert.Equal(v, g, 12);
            Assert.Equal(v, b, 12);
        }
    }

    [Fact]
    public void Bt709_colours_land_inside_bt2020()
    {
        // Every BT.709 colour is inside BT.2020, so no component may come out negative or above 1.
        for (var r = 0; r <= 4; r++)
        {
            for (var g = 0; g <= 4; g++)
            {
                for (var b = 0; b <= 4; b++)
                {
                    ColorMatrices.Bt709ToBt2020.Transform(r / 4.0, g / 4.0, b / 4.0, out var x, out var y, out var z);
                    Assert.InRange(x, -1e-12, 1 + 1e-12);
                    Assert.InRange(y, -1e-12, 1 + 1e-12);
                    Assert.InRange(z, -1e-12, 1 + 1e-12);
                }
            }
        }
    }

    [Fact]
    public void The_two_directions_are_inverses()
    {
        var product = ColorMatrices.Bt709ToBt2020 * ColorMatrices.Bt2020ToBt709;
        double[] actual = [product.M11, product.M12, product.M13, product.M21, product.M22, product.M23, product.M31, product.M32, product.M33];
        double[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(identity[i], actual[i], 12);
        }
    }

    [Fact]
    public void Matrix_inverse_and_determinant()
    {
        var m = new Matrix3(2, 0, 1, 1, 3, 2, 1, 0, 4);
        Assert.Equal(21, m.Determinant, 12);
        var back = m * m.Inverse();
        Assert.Equal(1, back.M11, 12);
        Assert.Equal(0, back.M12, 12);
        Assert.Equal(1, back.M22, 12);
        Assert.Equal(0, back.M31, 12);
        Assert.Equal(1, back.M33, 12);
        Assert.Equal(Matrix3.Identity, Matrix3.Identity.Inverse());
        Assert.Throws<InvalidOperationException>(() => new Matrix3(1, 2, 3, 2, 4, 6, 0, 0, 1).Inverse());
    }
}
