#version 450

// The menu's triangles, as Dear ImGui hands them over: a position in pixels of the picture, a place in the texture
// and a colour. Only what core Vulkan 1.0 gives every device is used.

layout(location = 0) in vec2 position;
layout(location = 1) in vec2 texturePosition;
layout(location = 2) in vec4 colour;    // R8G8B8A8_UNORM: sRGB-encoded, alpha not premultiplied

// Written by MenuRenderer for every frame it draws (MenuConstants in C#, same layout).
layout(push_constant) uniform Constants
{
    vec2 scale;         // 2 / the picture's size in pixels
    vec2 translate;     // -1 - the menu's origin * scale
    float white;        // HDR10: the menu's white as a fraction of PQ's 10,000 nits
    int encoding;       // 0: the target holds sRGB-encoded values; 1: it encodes sRGB itself; 2: HDR10
} c;

layout(location = 0) out vec2 fragmentTexturePosition;
layout(location = 1) out vec4 fragmentColour;

void main()
{
    fragmentTexturePosition = texturePosition;
    fragmentColour = colour;
    gl_Position = vec4(position * c.scale + c.translate, 0.0, 1.0);
}
