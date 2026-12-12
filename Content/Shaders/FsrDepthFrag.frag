#version 450

// Copies the scene depth into a plain R32_SFLOAT image for FSR. The game's depth image is D32_SFLOAT_S8_UINT, and FSR makes its own
// views of the images it is given, with a format chosen from the format it is told. It has no depth/stencil format, so it is given
// this copy instead of the game's image.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outDepth;

layout(set = 0, binding = 0) uniform sampler2D uDepth; // reverse-Z depth (the depth aspect of the game's depth image)

void main()
{
    outDepth = vec4(texelFetch(uDepth, ivec2(gl_FragCoord.xy), 0).r, 0.0, 0.0, 1.0);
}
