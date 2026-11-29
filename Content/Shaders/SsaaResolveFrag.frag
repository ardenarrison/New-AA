#version 450

// SSAA resolve. The scene was rendered and tonemapped at a larger size than the window. Each window pixel takes the average of the
// supersampled pixels its area covers, each weighted by how much of it lies inside (an exact box filter, so the image stays sharp).
// SSAA 4x covers 2 x 2 supersampled pixels, SSAA 2x about 1.41 x 1.41 (up to 3 x 3 partly covered ones).
// SDR scenes are gamma encoded, so they are decoded to linear light before averaging and encoded again after. HDR scenes are linear.
layout(location = 0) in vec2 vTexcoord;
layout(location = 0) out vec4 outColor;
layout(set = 0, binding = 0) uniform sampler2D uScene;

layout(push_constant) uniform SsaaResolveData
{
    // x = scene width / window width, y = scene height / window height, z = scene width, w = scene height
    vec4 scale;
    // x = display gamma to decode and encode with (SDR), or 0 when the scene is linear (HDR); yzw unused
    vec4 params;
};

// Supersampled pixels per axis that one window pixel can touch. Enough for ratios up to 3.
const int MAX_TAPS = 4;

// How much of each supersampled pixel along one axis lies inside window pixel 'pixel'.
void axisWeights(float pixel, float ratio, int size, out int first, out float weights[MAX_TAPS])
{
    float lo = pixel * ratio;
    float hi = lo + ratio;
    first = int(floor(lo));
    for (int i = 0; i < MAX_TAPS; i++)
    {
        float edge = float(first + i);
        float overlap = clamp(min(edge + 1.0, hi) - max(edge, lo), 0.0, 1.0);
        weights[i] = (first + i < size) ? overlap : 0.0;
    }
}

void main()
{
    vec2 pixel = floor(gl_FragCoord.xy);
    ivec2 size = ivec2(scale.zw);
    int firstX;
    int firstY;
    float weightsX[MAX_TAPS];
    float weightsY[MAX_TAPS];
    axisWeights(pixel.x, scale.x, size.x, firstX, weightsX);
    axisWeights(pixel.y, scale.y, size.y, firstY, weightsY);

    float gamma = params.x;
    vec3 sum = vec3(0.0);
    float total = 0.0;
    for (int y = 0; y < MAX_TAPS; y++)
    {
        if (weightsY[y] <= 0.0)
        {
            continue;
        }
        for (int x = 0; x < MAX_TAPS; x++)
        {
            float weight = weightsX[x] * weightsY[y];
            if (weight <= 0.0)
            {
                continue;
            }
            vec3 color = texelFetch(uScene, ivec2(firstX + x, firstY + y), 0).rgb;
            if (gamma > 0.0)
            {
                color = pow(max(color, vec3(0.0)), vec3(gamma));
            }
            sum += color * weight;
            total += weight;
        }
    }
    vec3 resolved = sum / max(total, 1e-6);
    if (gamma > 0.0)
    {
        resolved = pow(resolved, vec3(1.0 / gamma));
    }
    outColor = vec4(resolved, 1.0);
}
