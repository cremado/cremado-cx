#version 460 core
in vec2 vUV;
out vec2 frag;
layout(binding = 0) uniform sampler2D uDepth;
// Filled by Rust (cx_alloy::motion::MotionBlock); pinned by MotionCamBlock.Pin.
layout(std140, binding = 3) uniform CxMotionCam
{
    mat4 uReproj;    // this frame's inverse view-projection folded into last frame's
    vec2 uSize;      // the render size, pixels
    vec2 uJitter;    // #389: this frame's sub-pixel jitter, NDC (0 with TAA off)
    mat4 uInvVP;     // the sky on its dome: this frame's inverse view-projection, the pixel's ray...
    mat4 uPrevVP;    // ...and last frame's view-projection, which the dome's point goes through
    vec4 uSkyDome;   // the dome's centre this frame (the player, world) and its radius; radius 0: the sky is the far plane
    vec4 uSkyStep;   // xyz: how far that centre moved since last frame (this frame's minus last frame's)
};

void main()
{
    float d = texture(uDepth, vUV).r;
    vec4 ndc = vec4(vUV * 2.0 - 1.0, d, 1.0);
    // post.dlssskymv, a frame NVIDIA DLSS rebuilds: the sky and the bare clear sit at depth exactly 0, the far plane, but the
    // dome is parked on the player (AlloyRenderer.DbSky), uSkyDome.w metres around it. Such a pixel is where its ray leaves
    // that sphere, and last frame that point of the dome sat one player step back: a walk carries the dome with the eye, an
    // orbit or a zoom moves the eye inside it, and each lands where the dome was. The eye is where this frame's clip w and x, y
    // are 0; the jitter shears the projection, so the ray's clean NDC is ndc.xy - uJitter, as for any point. No dome, or a ray
    // that misses the sphere: the far-plane point below. Behind last frame's camera: none.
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
