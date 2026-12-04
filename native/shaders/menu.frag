#version 450

// The menu's pixels. Dear ImGui's colours are sRGB-encoded with an alpha that is not premultiplied, and they are
// blended over the picture as they are: in an SDR target that is how every toolkit draws. In an HDR10 target the
// colour is first given the luminance the menu is set to and encoded as PQ, the form the picture underneath is in,
// or the menu would be far too dim or (taken as PQ as it is) blinding. Blending then happens between PQ-encoded
// values, which is close to blending by eye, as blending sRGB-encoded values is.

layout(set = 0, binding = 0) uniform sampler2D atlas;   // R8G8B8A8_UNORM: Dear ImGui's glyphs, white with coverage in alpha

layout(push_constant) uniform Constants
{
    vec2 scale;
    vec2 translate;
    float white;
    int encoding;
} c;

layout(location = 0) in vec2 fragmentTexturePosition;
layout(location = 1) in vec4 fragmentColour;

layout(location = 0) out vec4 color;

// SMPTE ST 2084, as the exact rationals the standard gives (as in hdr.frag).
const float PQ_M1 = 2610.0 / 16384.0;
const float PQ_M2 = 2523.0 / 4096.0 * 128.0;
const float PQ_C1 = 3424.0 / 4096.0;
const float PQ_C2 = 2413.0 / 4096.0 * 32.0;
const float PQ_C3 = 2392.0 / 4096.0 * 32.0;

// Linear BT.709 to linear BT.2020 (BT.2087), rows.
const vec3 TO_2020_R = vec3(0.627403896, 0.329283038, 0.043313066);
const vec3 TO_2020_G = vec3(0.069097289, 0.919540395, 0.011362316);
const vec3 TO_2020_B = vec3(0.016391439, 0.088013308, 0.895595253);

vec3 decode(vec3 encoded)
{
    // IEC 61966-2-1: the piecewise curve.
    return mix(pow((encoded + 0.055) / 1.055, vec3(2.4)), encoded / 12.92, lessThanEqual(encoded, vec3(0.04045)));
}

vec3 pqEncode(vec3 y)
{
    vec3 p = pow(clamp(y, 0.0, 1.0), vec3(PQ_M1));
    return pow((PQ_C1 + PQ_C2 * p) / (1.0 + PQ_C3 * p), vec3(PQ_M2));
}

void main()
{
    vec4 encoded = fragmentColour * texture(atlas, fragmentTexturePosition);
    if (c.encoding == 0)
    {
        color = encoded;
        return;
    }

    vec3 linear = decode(encoded.rgb);
    if (c.encoding == 1)
    {
        color = vec4(linear, encoded.a);
        return;
    }

    vec3 wide = vec3(dot(TO_2020_R, linear), dot(TO_2020_G, linear), dot(TO_2020_B, linear));
    color = vec4(pqEncode(wide * c.white), encoded.a);
}
