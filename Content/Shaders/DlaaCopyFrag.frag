#version 450

// Copies the DLAA output (or the LDR scene when DLAA is unavailable) to the final target, with the stars drawn after anti-aliasing
// added (zero when the stars stayed in the scene). No sharpening: DLAA is already sharp.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outColor;
layout(set = 0, binding = 0) uniform sampler2D uColor;
layout(set = 0, binding = 1) uniform sampler2D uStars;

void main()
{
    outColor = vec4(texture(uColor, vTexcoord).rgb + texture(uStars, vTexcoord).rgb, 1.0);
}
