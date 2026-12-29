#version 460 core
#extension GL_ARB_shader_viewport_layer_array : require
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec2 aUV;
#include "cx_drawbuf.glsl"
#include "cx_featdecl.glsl"
#include "cx_bone_v.glsl"

#include "cx_viewtbl.glsl"
invariant gl_Position;
out vec2 vUV;
flat out float vAlpha;
flat out int vDraw;
void main()
{
    int vi = gl_BaseInstance >> 18;
    CxDraw d = uDraw[gl_BaseInstance & 0x3ffff];
    gl_Layer = int(uViewTbl[vi].c.w);
    mat4 uVP = uViewTbl[vi].vp;
    // CX-227: the layered twin's skinning arm, the solid stage's, for the same posed-coverage reason
    int bb = CxBoneBase(d);
    if (bb >= 0) gl_Position = uVP * d.model * (CxSkinMat(bb) * vec4(aPos, 1.0));
    else gl_Position = uVP * d.model * vec4(aPos, 1.0);
    // occ.w: shadow.headself / hatself, a head's shadow 0 mesh or a hat cast from beyond the head (0 = where it is; the creature lane, -1, never pushes)
    if (d.occ.w > 0.0)
        gl_Position += CxCastPush(uViewTbl[vi], (d.model * (bb >= 0 ? CxSkinMat(bb) * vec4(aPos, 1.0) : vec4(aPos, 1.0))).xyz, d.occ.w);
    vUV = aUV;
    // occ.z: the alpha the camera's own fades took off the record, given back so a faded part casts as it stands
    vAlpha = d.rot.w + d.occ.z;
    vDraw = gl_BaseInstance & 0x3ffff;
}
