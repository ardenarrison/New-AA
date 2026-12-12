#version 450

// The game's sky stars, drawn by New AA after DLAA, FSR or TAA with the camera's unjittered view-projection. It feeds the game's own
// star fragment shader (StarFrag), so it produces the same outputs from the same instance data as the game's star vertex shader:
// an octagon sprite around each star direction, sized and brightened by the observer's distance to the star.
layout(location = 0) in vec3 inDirection;     // unit direction from Sol
layout(location = 1) in float inInverseParsecs;
layout(location = 2) in uint inPacked;        // rgb colour, a = sprite scale (8 bits each, r in the high byte)

layout(location = 0) out vec3 outColor;
layout(location = 1) out vec2 outUv;
layout(location = 2) out float outMaxTheta;

layout(push_constant) uniform StarPush
{
    mat4 viewProjection;  // unjittered
    vec4 observer;        // xyz: observer offset from Sol in parsecs, w: distance brightness exponent
    vec4 screen;          // x = width, y = height, z = aspect ratio
    vec4 sampleOffset;    // xy: sub-pixel offset of this pass in pixels (the overlay draws the stars several times and averages)
} pc;

const float SkyDistance = 19.5;
const float ArrivedFraction = 1e-3;
const float DegreesPerPixel = 0.01;
const float MaxSquareSize = 512.0;
const float GlowScale = 0.123;
const float MaxIrradiation = pow(DegreesPerPixel * MaxSquareSize / GlowScale, 2.0) / (2.0 * 3.141592653);

// Triangle fan: the centre, then the eight corners of the octagon and the first corner again.
const vec2 Corners[10] = vec2[10](
    vec2(0.5, 0.5),
    vec2(1.0, 0.5), vec2(0.854, 0.854), vec2(0.5, 1.0), vec2(0.146, 0.854),
    vec2(0.0, 0.5), vec2(0.146, 0.146), vec2(0.5, 0.0), vec2(0.854, 0.146),
    vec2(1.0, 0.5));

void main()
{
    vec4 packedColor = vec4((inPacked >> 24) & 0xFFu, (inPacked >> 16) & 0xFFu, (inPacked >> 8) & 0xFFu, inPacked & 0xFFu) / 255.0;

    // Seen from the observer, the star lies along its direction from Sol minus the observer's offset scaled by 1/distance.
    vec3 seen = inDirection - pc.observer.xyz * inInverseParsecs;
    float distanceFraction = length(seen);
    float radius = distanceFraction < ArrivedFraction ? 0.0 : min(packedColor.a * pow(distanceFraction, pc.observer.w), 1.0);

    outUv = Corners[gl_VertexIndex];
    vec2 corner = (outUv - 0.5) * radius;

    vec4 centre = pc.viewProjection * vec4(seen / max(distanceFraction, ArrivedFraction) * SkyDistance, 1.0);
    gl_Position = centre + vec4(corner.x, corner.y * pc.screen.z, 1.0, 0.0);
    gl_Position.xy += pc.sampleOffset.xy * 2.0 / pc.screen.xy * gl_Position.w;
    gl_Position.z = 0.0; // the far plane (reverse-Z): only sky pixels pass the depth test
    outColor = packedColor.rgb;

    float irradiation = atan(radius / MaxIrradiation) * MaxIrradiation;
    outMaxTheta = GlowScale * sqrt(irradiation);
}
