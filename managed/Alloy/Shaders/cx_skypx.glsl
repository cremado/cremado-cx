// post.dlssskypx: the hosted sky's own pixel under DLSS. A DLSS frame draws the dome at the render size, and DLSS
// enlarges whatever a content sky stage sizes in pixels (its stars, the moon's edge, Selune's Tears, its clouds' finest
// detail) by display / render. cx_core::alloy::shader::pairs puts this ahead of the hosted region of the DLSS frames' sky
// program only, so the stage measures in the pixel post.dlssskypx names: its screen derivatives scaled by uSkyPx.xy (that
// pixel in render pixels, at most 1), its own texture2D taps biased by uSkyPx.z (DLSS's texture bias, which every CX
// material sample takes and the stage's taps otherwise miss). Every other frame, and the probe's faces, draw the program
// built without it. The dFdx and dFdy inside each macro are the built-ins: a macro never expands inside its own expansion.
uniform vec3 uSkyPx;
vec4 CxSkyTex(sampler2D s, vec2 uv) { return texture(s, uv, uSkyPx.z); }
vec4 CxSkyTex(sampler2D s, vec2 uv, float bias) { return texture(s, uv, bias + uSkyPx.z); }
#undef texture2D
#define texture2D CxSkyTex
#define dFdx(v) (dFdx(v) * uSkyPx.x)
#define dFdy(v) (dFdy(v) * uSkyPx.y)
#define fwidth(v) (abs(dFdx(v)) + abs(dFdy(v)))
