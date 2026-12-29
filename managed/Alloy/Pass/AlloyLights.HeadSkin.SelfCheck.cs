using System;
using System.Numerics;
using System.Text.RegularExpressions;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>Headless check of <c>shadow.headskin</c>: the record's head mark, the shipped share pinned to the text this mirrors
/// and the compare depth the one place it reaches, the lines that set the per-fragment term in the lit stage and in the
/// deferred ones, and the one library that declares its loose term (the translator gathers a loose uniform past any #if).</summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>The shipped <c>CxHeadSkinKeep</c>, character for character: the check fails on a library that differs.</summary>
    private const string HeadSkinKeepGlsl = "float CxHeadSkinKeep(vec3 d)\n{\n    float len = length(d);\n"
                                          + "    return cxHeadSkin > 0.0 && len > 0.0 ? max(len - cxHeadSkin, 0.0) / len : 1.0;\n}";

    // P60b (the P60 review's b1): the one place in each lamp filter that takes the head skin, into the compare depth alone,
    // after today's reference; every gate, ray, bias, search and disc above and below it reads today's distance.
    /// <summary>The two disc filters' compare depths (the live one and the record's), the still cube's and the moving page's.</summary>
    private const string HeadSkinDiscGlsl = "    if (keep < 1.0)\n    {\n        cm = clamp(max(max(abs(d.x), abs(d.y)), abs(d.z)) * keep"
                                          + " - CX_LOCAL_BIAS * (1.0 + slope), dnear, far);\n        cs = max(cm, near);\n"
                                          + "        ref = far / (far - near) * (1.0 - near / cs);\n        dref = far / (far - dnear) * (1.0 - dnear / cm);\n    }\n";
    /// <summary>The single static tap's (the weak lanes'), the still cube's alone.</summary>
    private const string HeadSkinRefGlsl = "    if (keep < 1.0) ref = far / (far - near) * (1.0 - near / clamp(max(max(abs(d.x), abs(d.y)), abs(d.z)) * keep"
                                         + " - CX_LOCAL_BIAS * (1.0 + slope), near, far));\n";

    /// <summary>The C# twin of <c>CxHeadSkinKeep</c>: the share of the light-to-point offset <paramref name="d"/> the compare
    /// depth keeps, the point moved <paramref name="skin"/> toward the light and never past it; exactly 1 at 0.</summary>
    internal static float HeadSkinKeep(Vector3 d, float skin)
    {
        float len = d.Length();
        return skin > 0f && len > 0f ? MathF.Max(len - skin, 0f) / len : 1f;
    }

    /// <summary>The rule's promises. Oracle: a point 2 m from its lamp at skin 0.25 compares at 1.75 m on the same ray, worked
    /// by hand; at skin 0 every offset keeps all of itself; a point nearer than the skin compares on the light.</summary>
    internal static void HeadSkinSelfCheck(Checker check, string litFs)
    {
        // the slot mask has no bit left (21 no snow, 22 no wet, 23 the border), so the head mark rides emi.w
        check.Expect(AlloyRenderer.HeadSkinEmi == -2f && AlloyRenderer.EmiClass(false, true, false, true) == AlloyRenderer.HeadSkinEmi
                     && AlloyRenderer.EmiClass(false, true, false, false) == -1f && AlloyRenderer.EmiClass(false, false, true, false) == -1f
                     && AlloyRenderer.EmiClass(true, false, false, false) == 1f && AlloyRenderer.EmiClass(false, false, false, false) == 0f,
                     "headskin: a head part's record says -2 in emi.w, any other creature part or an effect -1, a tile 1, an object 0");
        // ...and every other test of emi.w reads -2 as a creature's -1: each compares against 0.5, 0 or -0.5, never for equality
        // (the -1.5 is the head test itself)
        int tests = 0, apart = 0;
        foreach (string src in (ReadOnlySpan<string>)[litFs, ShaderSource.Get("cx_water_fmain.glsl"), ShaderSource.Get("cx_ownlit_glow.glsl"),
                                                      ShaderSource.Get("cx_ownlit_fol.glsl")])
            foreach (Match m in Regex.Matches(Regex.Replace(src, "//[^\n]*", ""), @"emi\.w\s*(==|!=|<=|>=|<|>)\s*(-?[0-9]+(?:\.[0-9]+)?)"))
            {
                tests++;
                if (m.Groups[1].Value is "==" or "!=" || m.Groups[2].Value is not ("0.0" or "0.5" or "-0.5" or "-1.5")) apart++;
            }
        check.Expect(tests >= 8 && apart == 0,
                     $"headskin: every emi.w test reads a head part's -2 as a creature's -1 ({tests} tests, {apart} that would not)");
        Vector3 d = new(1.2f, -1.6f, 0f);
        float keep = HeadSkinKeep(d, 0.25f);
        check.Expect(MathF.Abs(keep - 0.875f) < 1e-6f && MathF.Abs((d * keep).Length() - 1.75f) < 1e-5f,
                     $"headskin: a point 2 m from its lamp at 0.25 compares 1.75 m out along its own ray (keeps {keep:F6})");
        check.Expect(HeadSkinKeep(d, 0f) == 1f && HeadSkinKeep(Vector3.Zero, 0.25f) == 1f && HeadSkinKeep(d, 3f) == 0f,
                     "headskin: at 0 the offset keeps all of itself, a point on the light stays there, and a point nearer than the skin compares on the light");
        check.Expect(Shadows.HeadSkin.Default == Shadows.HeadSkinDefault && Shadows.HeadSkin.Min == 0f && Shadows.HeadSkin.Max >= 2f * Shadows.HeadSkinDefault,
                     "headskin: the knob defaults to a head's depth, reaches 0 (heads shadow themselves as before) and leaves room past the default");
        string local = ShaderSource.Get("cx_localshadow.glsl"), sun = ShaderSource.Get("cx_sunshadow.glsl");
        check.Expect(local.Contains(HeadSkinKeepGlsl) && Count(local, "    float keep = CxHeadSkinKeep(d);\n") == 3
                     && Count(local, HeadSkinDiscGlsl) == 2 && Count(local, HeadSkinRefGlsl) == 1,
                     "headskin: cx_localshadow's CxHeadSkinKeep is the text this check mirrors, and all three lamp filters (the live one, the record's and the single tap) take it into the compare depth");
        // P60b (the P60 review's b1): nothing moves the offset itself, so the shell, the carrier's band, the dyn page's band, the
        // taps' rays, the bias, the searches and the discs all read today's distance; what a disc's tap compares from is the
        // centre's own moved depth (cs, cm), or a head's soft edge would keep the shadow its centre dropped
        int uses = Regex.Matches(Regex.Replace(local, "//[^\n]*", ""), @"\bkeep\b").Count;
        check.Expect(!local.Contains("CxHeadSkinPull") && uses == 9,
                     $"headskin: no lamp filter moves its offset; the share is read in the compare lines alone ({uses} uses of it, want 9)");
        check.Expect(!local.Contains("CxTapDist(dt, d, CxShadowPlaneN(N), ms,") && Count(local, "CxTapDist(dt, d, CxShadowPlaneN(N), cs,") == 2,
                     "headskin: a still cube's disc taps compare from the depth the centre compared at");
        check.Expect(sun.Contains("if (cxHeadSkin > 0.0) worldPos += uAreaDir * cxHeadSkin;"),
                     "headskin: the sun receiver looks a head part's sun up from that far toward the sun");
        check.Expect(litFs.Contains("cxHeadSkin = d.emi.w < -1.5 ? uHeadSkin : 0.0;"),
                     "headskin: the lit stage sets the term off the record's head mark");
        check.Expect(!ShaderSource.Get("cx_slotbits.glsl").Contains("HEADSKIN") && !ShaderSource.Get("cx_gbuf.glsl").Contains("HEADSKIN"),
                     "headskin: the record's emi.w is the one mark: no slot bit (the mask is full) and no G-buffer flag");
        foreach (string cs in (ReadOnlySpan<string>)["cx_deferred_cs.glsl", "cx_defshadow_cs.glsl", "cx_defsun_cs.glsl"])
        {
            string t = ShaderSource.Get(cs);
            int said = t.IndexOf("#define CX_HEADSKIN 1\nuniform float uHeadSkin;\n", StringComparison.Ordinal);
            check.Expect(said >= 0 && said < t.IndexOf(ShaderSource.LibMark, StringComparison.Ordinal)
                         && t.Contains("cxHeadSkin = uDraw[g.slot].emi.w < -1.5 ? uHeadSkin : 0.0;"),
                         $"headskin: {cs} reads a head pixel's record into the term before its shadow lookups");
        }
        // the hazard the define alone does not cover: a loose uniform in a library is gathered past its #if, so one library
        // says it, ahead of the shadow libraries, for the stock lit stage and every content pair spliced from it
        foreach (string lib in (ReadOnlySpan<string>)["cx_localshadow.glsl", "cx_sunshadow.glsl", "cx_lightfrag.glsl", "cx_gbuf.glsl",
                                                       "cx_slotbits.glsl", "cx_ownlit_synth.glsl", "cx_ownlit_light.glsl", "cx_ownlit_tail.glsl"])
            check.Expect(!ShaderSource.Get(lib).Contains("uHeadSkin;"),
                         $"headskin: {lib}, which other stages are spliced from, declares no uHeadSkin of its own");
        string head = ShaderSource.Get("cx_ownlit_head.glsl");
        int own = head.IndexOf("#define CX_HEADSKIN 1\nuniform float uHeadSkin;\n#endif\n", StringComparison.Ordinal);
        check.Expect(own > 0 && own < head.IndexOf(ShaderSource.LibMark, StringComparison.Ordinal) && Count(head, "uHeadSkin;") == 1
                     && Count(litFs, "uniform float uHeadSkin;") == 1,
                     "headskin: the lit head takes the define and its loose term together, once, ahead of the shadow libraries");
    }

    /// <summary>How many times <paramref name="what"/> occurs in <paramref name="text"/>, without overlap.</summary>
    private static int Count(string text, string what)
    {
        int n = 0;
        for (int at = text.IndexOf(what, StringComparison.Ordinal); at >= 0; at = text.IndexOf(what, at + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
