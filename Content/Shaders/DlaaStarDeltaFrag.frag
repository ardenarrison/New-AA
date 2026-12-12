#version 450

// What the stars add to the final image: the tonemapped scene with stars minus the tonemapped scene without them. The final pass adds
// it to the DLAA, FSR or TAA output.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outDelta;

layout(set = 0, binding = 0) uniform sampler2D uWithStars;
layout(set = 0, binding = 1) uniform sampler2D uWithoutStars;

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    vec3 delta = texelFetch(uWithStars, pixel, 0).rgb - texelFetch(uWithoutStars, pixel, 0).rgb;
    outDelta = vec4(max(delta, vec3(0.0)), 1.0);
}
