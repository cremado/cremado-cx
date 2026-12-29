// d = detail thresholds (bound for level 0 / for level 1), a point view's near plane (0 for the sun's), one spare
struct CxView { mat4 vp; vec4 a; vec4 b; vec4 c; vec4 d; };   // a = focus/reach, b = dir/along, c = receiver/point/set/layer
layout(std430, binding = 6) readonly buffer CxBakeViews { CxView uViewTbl[]; };
// The clip step that moves world point w push metres away from view v's light: along the sun's travel, or out along a
// point light's ray, so the point keeps its texel and only its depth moves. On a point light's face it moves no point
// the near plane clips (what the light skips up close stays skipped), and none past the far plane (a.w).
vec4 CxCastPush(CxView v, vec3 w, float push)
{
    vec3 u = v.c.y != 0.0 ? w - v.a.xyz : v.b.xyz;
    float len = max(length(u), 1e-6);
    if (v.c.y != 0.0)
    {
        float z = dot(u, v.b.xyz);
        push = z < v.d.z ? 0.0 : min(push, len * (v.a.w / max(z, 1e-6) - 1.0));
    }
    return v.vp * vec4(u * (max(push, 0.0) / len), 0.0);
}
