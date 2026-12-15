#version 450

layout(push_constant) uniform Workload { int phase; uint frame; } workload;
layout(set = 0, binding = 0) uniform sampler2D sourceTexture;
layout(location = 0) in vec2 uv;
layout(location = 0) out vec4 color;

void main()
{
    if (workload.phase == 2)
    {
        ivec2 size = textureSize(sourceTexture, 0);
        uvec2 seed = uvec2(gl_FragCoord.xy) + workload.frame * uvec2(31, 23);
        vec4 sum = vec4(0);
        for (int i = 0; i < 16; ++i)
        {
            seed = seed.yx * uvec2(1664525, 22695477) + uvec2(1013904223, 1);
            sum += texelFetch(sourceTexture, ivec2(seed % uvec2(size)), 0);
        }
        color = sum / 16.0;
    }
    else if (workload.phase == 1)
    {
        color = vec4(uv, 0.75, 1);
    }
    else
    {
        vec2 value = uv * 2.0 - 1.0;
        float angle = float(workload.frame % 720u) * 0.0087;
        for (int i = 0; i < 48; ++i)
            value = sin(value.yx * vec2(1.8, 2.1) + angle + float(i));
        color = vec4(value * 0.5 + 0.5, abs(value.x * value.y), 1);
    }
}
