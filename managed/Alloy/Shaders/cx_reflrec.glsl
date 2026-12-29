// CX-51: the reflection record, beside the colour on draw buffers 2 and 3 while Ssr has them attached (the
// opaque, cutout and grass passes; elsewhere they land on NONE). Ssr's trace reads it back per block and its resolve per pixel; the format
// is cx_ssrrec's.
#ifndef CX_REFLREC
#define CX_REFLREC
#include "cx_ssrrec.glsl"
/// The light the lit stage mirrored the sky in on a water film for want of a probe (weather.puddlelayer), per unit of the
/// record's weight; -1 where it mirrored none. The record flags it past the roughness (CX_SSR_SKY) and carries it in the
/// weight's second lane, the weight grey in the first, so the resolve takes back what was added, as it does a probe.
/// Declared ahead of the record's own guard: cx_wx_litprobe and cx_ownlit_tail set it in every lit program, the blended
/// form (CX_BLENDED_LIT, which writes no record) included, where it is simply never read.
float cxReflSky = -1.0;
#ifndef CX_BLENDED_LIT
#ifdef CX_DECAL_WRITE
vec4 oReflN, oReflW;   // the decal layer's writer returns before any light: its own outputs take 2 and 3 (cx_oitout)
#else
layout(location = 2) out vec4 oReflN;   // octahedral world normal, roughness, view depth
layout(location = 3) out vec4 oReflW;   // the reflection's weight as it reaches the screen (split-sum, dissolve, fog); no alpha
#endif
/// A surface's record. The view depth lets the trace reject a record a later draw covered without writing one.
void CxReflOut(vec3 N, float rough, vec3 w)
{
    bool sky = cxReflSky >= 0.0;
    oReflN = vec4(CxOctEncode(N), sky ? rough + CX_SSR_SKY : rough, 1.0 / gl_FragCoord.w);
    oReflW = sky ? vec4(max(w.r, max(w.g, w.b)), cxReflSky, 0.0, 0.0) : vec4(w, 0.0);
}
/// A surface the trace must leave alone.
void CxReflNone() { oReflN = vec4(0.0); oReflW = vec4(0.0); }
#endif
#endif
