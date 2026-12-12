#version 450

// The scene (HDR, before tonemapping) with the unjittered stars and distant-body dots added. Tonemapped by the game's composite pass
// afterwards, so they fade into a bright sky exactly as they do when the game draws them into the scene.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outColor;

layout(set = 0, binding = 0) uniform sampler2D uScene;
layout(set = 0, binding = 1) uniform sampler2D uStars;

// The stars target holds the sum of this many sub-pixel offset draws (DlaaStarOverlay.SampleOffsets).
const float StarSamples = 16.0;

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    // rgb: stars (added) plus distant-body dots premultiplied by their alpha. a: the dots' alpha (the stars write none). The game
    // alpha-blends the dots over the scene, so the averaged alpha covers the scene the same way.
    vec4 overlay = texelFetch(uStars, pixel, 0) / StarSamples;
    vec3 scene = texelFetch(uScene, pixel, 0).rgb;
    outColor = vec4(scene * (1.0 - clamp(overlay.a, 0.0, 1.0)) + overlay.rgb, 1.0);
}
