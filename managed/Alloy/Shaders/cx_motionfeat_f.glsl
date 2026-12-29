#version 460 core
// post.dlssfxmv: the velocity of a moving unlit see-through part on a frame DLSS rebuilds. DLSS has no reactive mask to
// soften a vector most of the pixel does not share, so the part writes its own only where it covers half the pixel. Under
// that it writes the motion of what stands behind it, which no other stage can: the depth here is the part's own, laid from
// 0.2 of the pixel on, so the camera stage moved a point of the part, and a mover behind it failed the test against it. The
// sweep tests EQUAL against that depth, so the keyhole and a part faded out are cut there already.
in vec4 vCur;
in vec4 vPrev;
in vec2 vUV;
flat in int vDraw;
#include "cx_drawbuf.glsl"
#include "cx_featdecl.glsl"
uniform sampler2D uTex;
#include "cx_plt.glsl"
#include "cx_motionout.glsl"
layout(binding = 14) uniform sampler2D uFront;   // the blended class's front depth: the scene's, and what covers over half a pixel
layout(binding = 15) uniform usampler2D uVisId;  // whose surface that depth is (cx_idout), where uVisIdOn says this frame wrote it
uniform int uVisIdOn;
uniform mat4 uReproj;    // these as cx_motioncam_f's block has them
uniform mat4 uInvVP;
uniform mat4 uPrevVP;
uniform vec4 uSkyDome;
uniform vec4 uSkyStep;
out vec2 frag;
const float CX_MOTION_FEAT_CUT = 0.5;

// The camera stage's vector for depth d, in cx_motioncam_f's own lines: a still point's, or the sky's on its dome
void CxMotionStill(vec4 ndc, float d)
{
    if (d <= 0.0 && uSkyDome.w > 0.0)
    {
        vec4 a = uInvVP * vec4(ndc.xy, 1.0, 1.0), b = uInvVP * vec4(ndc.xy, 0.0, 1.0), e = uInvVP * vec4(0.0, 0.0, 1.0, 0.0);
        vec3 eye = e.xyz / e.w, dir = b.xyz / b.w - a.xyz / a.w, oc = eye - uSkyDome.xyz;
        float qa = dot(dir, dir), qb = dot(oc, dir), qc = dot(oc, oc) - uSkyDome.w * uSkyDome.w, disc = qb * qb - qa * qc;
        float q = -(qb + (qb >= 0.0 ? sqrt(max(disc, 0.0)) : -sqrt(max(disc, 0.0))));
        float t = qb >= 0.0 ? qc / q : q / qa;
        if (disc >= 0.0 && q != 0.0 && t > 0.0)
        {
            vec4 p = uPrevVP * vec4(eye + t * dir - uSkyStep.xyz, 1.0);
            if (!(p.w > 1e-6)) { frag = vec2(0.0); return; }
            vec2 s = (p.xy / p.w - (ndc.xy - uJitter)) * 0.5 * uSize;
            if (any(isnan(s)) || any(isinf(s))) s = vec2(0.0);
            frag = clamp(s, -uSize, uSize);
            return;
        }
    }
    vec4 prev = uReproj * ndc;
    if (abs(prev.w) < 1e-6) { frag = vec2(0.0); return; }
    vec2 v = (prev.xy / prev.w - (ndc.xy - uJitter)) * 0.5 * uSize;
    if (any(isnan(v)) || any(isinf(v))) v = vec2(0.0);
    frag = clamp(v, -uSize, uSize);
}

void main()
{
    // cx_depthfeat_f's coverage, but for a leaf-card level's gain, which no mover's command carries; the diffuse alpha of an
    // env-mapped part is none
    float cover = uDraw[vDraw].rot.w;
    if ((int(uDraw[vDraw].pbr.w) & 64) == 0) cover *= CxDiffuse(uTex, vUV, uLodBias, vDraw).a;
    if (cover >= CX_MOTION_FEAT_CUT) { frag = CxMotionVec(vCur, vPrev); return; }
    ivec2 at = ivec2(gl_FragCoord.xy);
    float d = texelFetch(uFront, at, 0).r;
    vec4 ndc = vec4(gl_FragCoord.xy / uSize * 2.0 - 1.0, d, 1.0);
    // A surface whose record moved goes back through it: its point, less the step that record took. The step alone is added to the
    // camera's fold, so nothing of the world's size is subtracted. One that stood still, the sky and one nobody named the camera moves.
    uint id = uVisIdOn != 0 && d > 0.0 ? texelFetch(uVisId, at, 0).r >> 14 : 0u;
    if (id != 0u)
    {
        mat4 now = uDraw[id - 1u].model, was = uDraw[id - 1u].prev;
        if (was != now)
        {
            vec4 p = uInvVP * ndc, went = (was - now) * (inverse(now) * vec4(p.xyz / p.w, 1.0));
            frag = CxMotionVec(ndc, uReproj * ndc + uPrevVP * vec4(went.xyz * p.w, 0.0));
            return;
        }
    }
    CxMotionStill(ndc, d);
}
