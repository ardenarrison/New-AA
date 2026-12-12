#version 450

// The game's distant-body dots (other stars, planets, moons and vehicles too far away to draw as spheres), drawn by New AA after
// DLAA, FSR or TAA with the camera's unjittered view-projection. It feeds the game's own fragment shader
// (StaticCelestialDistanceFrag), so it produces the same outputs from the same instance data as the game's vertex shader: an octagon
// sprite a few pixels wide around each body.
struct InstanceData
{
    vec3 positionEgo;
    vec3 color;
    float scalePixel;
};

// The game's instance buffer for this frame (StaticCelestialDistanceRendering's descriptor set).
layout(std430, set = 1, binding = 0) readonly buffer InstanceStorageBlock
{
    InstanceData Data[];
} InstanceStorage;

layout(location = 0) out flat vec3 outColor;
layout(location = 1) out float outDepth;
layout(location = 2) out flat float outScalePixel;
layout(location = 3) out vec2 outUV;

// Same block as DlaaStarVert.vert (one push range for both pipelines). observer is unused here.
layout(push_constant) uniform StarPush
{
    mat4 viewProjection;  // unjittered
    vec4 observer;
    vec4 screen;          // x = width, y = height, z = aspect ratio
    vec4 sampleOffset;    // xy: sub-pixel offset of this pass in pixels (the overlay draws several times and averages)
} pc;

// Triangle fan: the centre, then the eight corners of the octagon and the first corner again.
const vec2 Corners[10] = vec2[10](
    vec2(0.5, 0.5),
    vec2(1.0, 0.5), vec2(0.854, 0.854), vec2(0.5, 1.0), vec2(0.146, 0.854),
    vec2(0.0, 0.5), vec2(0.146, 0.146), vec2(0.5, 0.0), vec2(0.854, 0.146),
    vec2(1.0, 0.5));

void main()
{
    InstanceData instance = InstanceStorage.Data[gl_InstanceIndex];

    vec2 corner = Corners[gl_VertexIndex] - 0.5;
    corner *= instance.scalePixel / pc.screen.xy;

    vec4 centre = pc.viewProjection * vec4(instance.positionEgo, 1.0);
    centre /= centre.w;
    outDepth = centre.z;

    gl_Position = centre + vec4(corner + pc.sampleOffset.xy * 2.0 / pc.screen.xy, 0.0, 0.0);
    gl_Position.z = max(0.0, gl_Position.z);
    outColor = instance.color;
    outScalePixel = instance.scalePixel;
    outUV = Corners[gl_VertexIndex];
}
