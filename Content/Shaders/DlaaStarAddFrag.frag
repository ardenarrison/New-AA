#version 450

// The scene (HDR, before tonemapping) with the unjittered stars added. Tonemapped by the game's composite pass afterwards, so the
// stars fade into a bright sky exactly as they do when the game draws them into the scene.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D uScene;
layout(set = 0, binding = 1) uniform sampler2D uStars;

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    outColor = vec4(texelFetch(uScene, pixel, 0).rgb + texelFetch(uStars, pixel, 0).rgb, 1.0);
}
