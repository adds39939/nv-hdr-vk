#version 450

// SDR inside HDR10, where TrueHDR's table does not convert (built with -DTABLE it does, below): the GPU form of
// NvHdrVk.Core.Color.ShaderReference, which the tests hold this to within one 10-bit code. Decode the SDR signal to
// linear BT.709, convert to BT.2020, scale so that SDR white is the paper white, PQ encode.
//
// Only what core Vulkan 1.0 gives every device is used: the game's device may have no feature enabled.

// The game's picture, viewed as UNORM whatever the image's own format, so these are the encoded values.
layout(set = 0, binding = 0) uniform sampler2D source;

// Written by ShaderHdrConverter.Apply (ShaderUniforms in C#, same layout). The matrix, which is derived rather than
// typed in, comes from the same C# that the CPU reference uses.
layout(set = 0, binding = 1, std140) uniform Parameters
{
    vec4 toBt2020[3];   // rows of the linear BT.709 to BT.2020 matrix (xyz)
    vec4 squeeze;       // side by side: x = 1 / width of the left picture, y = 1 / width of the right, z = 1 / height
    float paperWhite;   // SDR white as a fraction of PQ's 10,000 nits
    int transfer;       // 0: sRGB, 1: gamma 2.2
    int splitColumn;    // columns left of this one show the reference (SDR inside HDR); 0 when not comparing
    int lineColumn;     // the column of the divider between the two, or -1
    int sideBySide;     // 1: the whole picture twice, each squeezed to its half
} u;

#ifdef TABLE
// Built with -DTABLE (hdr.table.frag.spv): the conversion is looked up, not computed. The table has one entry for
// every 8-bit colour, red along x, green along y, blue along z, each the HDR10 colour TrueHDR writes for it
// (NvHdrVk.Vulkan.LookupTable). The reference half of a compare view and the divider are still computed below.
layout(set = 1, binding = 0) uniform sampler3D table;
#endif

layout(location = 0) out vec4 color;

// SMPTE ST 2084, as the exact rationals the standard gives.
const float PQ_M1 = 2610.0 / 16384.0;
const float PQ_M2 = 2523.0 / 4096.0 * 128.0;
const float PQ_C1 = 3424.0 / 4096.0;
const float PQ_C2 = 2413.0 / 4096.0 * 32.0;
const float PQ_C3 = 2392.0 / 4096.0 * 32.0;

vec3 decode(vec3 encoded)
{
    if (u.transfer == 1)
    {
        return pow(encoded, vec3(2.2));
    }

    // IEC 61966-2-1: the piecewise curve.
    return mix(pow((encoded + 0.055) / 1.055, vec3(2.4)), encoded / 12.92, lessThanEqual(encoded, vec3(0.04045)));
}

// Each row of the matrix sums to 1 (white stays white), so a row is written as its own channel plus weighted
// differences from the other two. For a grey pixel the differences are exactly zero: grey comes out exactly grey,
// which three rounded products would not guarantee.
vec3 toBt2020(vec3 c)
{
    return vec3(
        c.r + u.toBt2020[0].g * (c.g - c.r) + u.toBt2020[0].b * (c.b - c.r),
        c.g + u.toBt2020[1].r * (c.r - c.g) + u.toBt2020[1].b * (c.b - c.g),
        c.b + u.toBt2020[2].r * (c.r - c.b) + u.toBt2020[2].g * (c.g - c.b));
}

// Luminance as a fraction of 10,000 nits to a PQ signal.
vec3 pqEncode(vec3 y)
{
    vec3 p = pow(clamp(y, 0.0, 1.0), vec3(PQ_M1));
    return pow((PQ_C1 + PQ_C2 * p) / (1.0 + PQ_C3 * p), vec3(PQ_M2));
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    bool converted = pixel.x >= u.splitColumn;

    vec3 encoded;
    if (u.sideBySide != 0)
    {
        // The only place the sampler's filter is used: the picture is squeezed to half its width.
        float x = converted ? (gl_FragCoord.x - float(u.splitColumn)) * u.squeeze.y : gl_FragCoord.x * u.squeeze.x;
        encoded = textureLod(source, vec2(x, gl_FragCoord.y * u.squeeze.z), 0.0).rgb;
    }
    else
    {
        encoded = texelFetch(source, pixel, 0).rgb;
    }

#ifdef TABLE
    if (converted && pixel.x != u.lineColumn)
    {
        // The stored codes are exact in a float; so are the table's 10-bit codes, which the render target takes as
        // they are. Squeezed side by side the picture is filtered, and the nearest entry is taken.
        color = vec4(texelFetch(table, ivec3(encoded * 255.0 + 0.5), 0).rgb, 1.0);
        return;
    }
#endif

    if (pixel.x == u.lineColumn)
    {
        // The divider: SDR white.
        encoded = vec3(1.0);
    }

    vec3 pq = pqEncode(max(toBt2020(decode(encoded)), 0.0) * u.paperWhite);

    // Rounded to a 10-bit code here (halves up, as Rgb10A2.Quantize does) rather than left to the render target:
    // where exactly a GPU's own conversion rounds is its business, and on an RTX 5090 leaving it to the target put
    // seventeen times as many pixels a code away from the reference. An exact code survives the conversion unchanged.
    color = vec4(floor(pq * 1023.0 + 0.5) / 1023.0, 1.0);
}
