#version 450

layout(push_constant) uniform Workload { int phase; uint frame; } workload;
layout(location = 0) out vec2 uv;

void main()
{
    if (workload.phase == 1)
    {
        const vec2 corner[6] = vec2[6](vec2(0,0), vec2(1,0), vec2(0,1),
                                      vec2(0,1), vec2(1,0), vec2(1,1));
        uint cell = uint(gl_VertexIndex) / 6u;
        uv = (vec2(cell % 192u, cell / 192u) + corner[gl_VertexIndex % 6]) / 192.0;
        vec2 position = uv * 2.0 - 1.0;
        position.y += sin(position.x * 12.0 + float(workload.frame % 360u) * 0.02) * 0.025;
        gl_Position = vec4(position, 0, 1);
    }
    else
    {
        uv = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
        gl_Position = vec4(uv * 2.0 - 1.0, 0, 1);
    }
}
