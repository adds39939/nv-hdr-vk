namespace NvHdrVk.Core.Color;

/// <summary>A CIE 1931 xy chromaticity.</summary>
public readonly record struct Chromaticity(double X, double Y);

/// <summary>An RGB colour space's primaries and white point.</summary>
public readonly record struct Primaries(Chromaticity Red, Chromaticity Green, Chromaticity Blue, Chromaticity White)
{
    private static readonly Chromaticity D65 = new(0.3127, 0.3290);

    /// <summary>ITU-R BT.709 (and sRGB).</summary>
    public static Primaries Bt709 { get; } = new(new(0.640, 0.330), new(0.300, 0.600), new(0.150, 0.060), D65);

    /// <summary>ITU-R BT.2020 (and BT.2100).</summary>
    public static Primaries Bt2020 { get; } = new(new(0.708, 0.292), new(0.170, 0.797), new(0.131, 0.046), D65);
}

/// <summary>A 3x3 matrix applied to column vectors of linear RGB or XYZ, row-major.</summary>
public readonly record struct Matrix3(
    double M11, double M12, double M13,
    double M21, double M22, double M23,
    double M31, double M32, double M33)
{
    public static Matrix3 Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public double Determinant =>
        (M11 * ((M22 * M33) - (M23 * M32))) - (M12 * ((M21 * M33) - (M23 * M31))) + (M13 * ((M21 * M32) - (M22 * M31)));

    public static Matrix3 operator *(Matrix3 a, Matrix3 b) => Multiply(a, b);

    public static Matrix3 Multiply(Matrix3 a, Matrix3 b) => new(
        (a.M11 * b.M11) + (a.M12 * b.M21) + (a.M13 * b.M31),
        (a.M11 * b.M12) + (a.M12 * b.M22) + (a.M13 * b.M32),
        (a.M11 * b.M13) + (a.M12 * b.M23) + (a.M13 * b.M33),
        (a.M21 * b.M11) + (a.M22 * b.M21) + (a.M23 * b.M31),
        (a.M21 * b.M12) + (a.M22 * b.M22) + (a.M23 * b.M32),
        (a.M21 * b.M13) + (a.M22 * b.M23) + (a.M23 * b.M33),
        (a.M31 * b.M11) + (a.M32 * b.M21) + (a.M33 * b.M31),
        (a.M31 * b.M12) + (a.M32 * b.M22) + (a.M33 * b.M32),
        (a.M31 * b.M13) + (a.M32 * b.M23) + (a.M33 * b.M33));

    public Matrix3 Inverse()
    {
        var d = Determinant;
        if (d == 0.0 || !double.IsFinite(d))
        {
            throw new InvalidOperationException("The matrix has no inverse.");
        }

        var s = 1.0 / d;
        return new Matrix3(
            ((M22 * M33) - (M23 * M32)) * s, ((M13 * M32) - (M12 * M33)) * s, ((M12 * M23) - (M13 * M22)) * s,
            ((M23 * M31) - (M21 * M33)) * s, ((M11 * M33) - (M13 * M31)) * s, ((M13 * M21) - (M11 * M23)) * s,
            ((M21 * M32) - (M22 * M31)) * s, ((M12 * M31) - (M11 * M32)) * s, ((M11 * M22) - (M12 * M21)) * s);
    }

    public void Transform(double a, double b, double c, out double x, out double y, out double z)
    {
        x = (M11 * a) + (M12 * b) + (M13 * c);
        y = (M21 * a) + (M22 * b) + (M23 * c);
        z = (M31 * a) + (M32 * b) + (M33 * c);
    }
}

/// <summary>Conversions between linear RGB colour spaces, derived from the primaries rather than typed in.</summary>
public static class ColorMatrices
{
    /// <summary>Linear BT.709 to linear BT.2020: what ITU-R BT.2087 tabulates to four decimals.</summary>
    public static Matrix3 Bt709ToBt2020 { get; } = RgbToXyz(Primaries.Bt2020).Inverse() * RgbToXyz(Primaries.Bt709);

    public static Matrix3 Bt2020ToBt709 { get; } = RgbToXyz(Primaries.Bt709).Inverse() * RgbToXyz(Primaries.Bt2020);

    /// <summary>The luminance of each BT.709 primary: the Y row of its RGB to XYZ matrix (0.2126, 0.7152, 0.0722).</summary>
    public static (double Red, double Green, double Blue) Bt709Luminance { get; } = LuminanceOf(Primaries.Bt709);

    /// <summary>The luminance of each BT.2020 primary (0.2627, 0.6780, 0.0593).</summary>
    public static (double Red, double Green, double Blue) Bt2020Luminance { get; } = LuminanceOf(Primaries.Bt2020);

    /// <summary>Linear RGB (white = 1,1,1) to CIE XYZ with Y = 1 for white.</summary>
    public static Matrix3 RgbToXyz(Primaries primaries)
    {
        static (double X, double Y, double Z) Xyz(Chromaticity c) => (c.X / c.Y, 1.0, (1.0 - c.X - c.Y) / c.Y);

        var (rx, ry, rz) = Xyz(primaries.Red);
        var (gx, gy, gz) = Xyz(primaries.Green);
        var (bx, by, bz) = Xyz(primaries.Blue);
        var (wx, wy, wz) = Xyz(primaries.White);

        // Scale each primary so that R = G = B = 1 lands on the white point.
        new Matrix3(rx, gx, bx, ry, gy, by, rz, gz, bz).Inverse().Transform(wx, wy, wz, out var sr, out var sg, out var sb);
        return new Matrix3(
            rx * sr, gx * sg, bx * sb,
            ry * sr, gy * sg, by * sb,
            rz * sr, gz * sg, bz * sb);
    }

    private static (double Red, double Green, double Blue) LuminanceOf(Primaries primaries)
    {
        var m = RgbToXyz(primaries);
        return (m.M21, m.M22, m.M23);
    }
}
