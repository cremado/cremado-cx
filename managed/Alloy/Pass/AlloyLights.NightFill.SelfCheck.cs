using System;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Headless check of <c>shadow.nightfill</c>: the share the pass block carries and the keep beside it, worked by
/// hand, and the lines that spend them pinned to the shipped text: the diffuse terms through <c>CxSunFill</c>, every
/// highlight on the shadow's own visibility.</summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>The receiver's last line, character for character: a shadowed texel keeps <c>uSunKeep</c> of the light, a lit
    /// one all of it. Every highlight takes this visibility as it is.</summary>
    private const string SunKeepGlsl = "return mix(uSunKeep, 1.0, v);";

    /// <summary>The fill's two lines in <c>cx_pass</c>: the share read back from its word, and given to the diffuse alone.</summary>
    private const string FillReadGlsl = "float f = intBitsToFloat(uSceneEnv);", FillMixGlsl = "return f > 0.0 ? vis + f * (1.0 - vis) : vis;";

    /// <summary>The split at each site that takes the moon: the highlight on the visibility, the diffuse through the fill.</summary>
    private static readonly (string Stage, string Highlight, string Diffuse)[] FillSites =
    {
        ("cx_lightfrag.glsl", "spec = uAreaDiffuse * (CxWrap(ndl, 0.0) * vis * fade);",
         "return uAreaDiffuse * (CxWrap(ndl, uWrapN) * CxSunFill(vis) * fade)"),
        ("cx_water_fmain.glsl", "vec3 ShadedColor = (uAreaDiffuse * (sunRaw * sunVis) * CxSpecLobe(",
         "vec3 SubsurfaceLight = (uAreaDiffuse * (sunWrap * CxSunFill(sunBodyVis))"),
        ("cx_grass_fmain.glsl", "lit += uAreaDiffuse * sh * (albedo * uMatDiffuse * (back * bMul) + sheen * bSpec);", "float shLit = CxSunFill(sh);"),
        ("cx_gblade_fmain.glsl", "lit = lit * bMul + uAreaDiffuse * sh * (sheen * bSpec);", "float shLit = CxSunFill(sh);"),
        ("cx_wx_litprobe.glsl", "vec3 wxSparkLit = uAreaDiffuse * sunVis + point * 0.85;",
         "diffuse += uAreaDiffuse * CxSunFill(sunVis) * (wxWrap"),
        // the lit stage's own subsurface leak, and the two compute stages that light in its place: the deferred sun, which
        // drops a pixel only where the fill leaves it nothing, and the blended foliage
        ("cx_ownlit_light.glsl", "vec3 sun = CxSunLight(N, sunVis, sunFade, sunSpec);",
         "vec3 sunSss = uAreaDiffuse * (CxSunFill(sunVis) * max(dot(N, uAreaDir) + uSss.x, 0.0) * uSss.y);"),
        ("cx_defsun_cs.glsl", "vec3 sunSpecIn = uAreaDiffuse * (CxWrap(sunDot, 0.0) * sunVis * sunFade);",
         "float sunFill = CxSunFill(sunVis);\n    if (!(sunFill > 0.0)) return;"),
        ("cx_defsun_cs.glsl", "vec3 sun = uAreaDiffuse * (sunNdl * sunFill * sunFade);",
         "vec3 sunSss = uAreaDiffuse * (sunFill * max(sunDot + uSss.x, 0.0) * uSss.y);"),
        ("cx_oitfol_cs.glsl", "vec3 sun = CxSunLight(N, sunVis, 1.0, sunSpec);",
         "vec3 sunSss = uAreaDiffuse * (CxSunFill(sunVis) * max(sunDot + uSss.x, 0.0) * uSss.y);"),
    };

    /// <summary>Oracles: the shipped lines (the keep, the fill's read and mix, each site's split); the share worked by hand
    /// (0 under the sun, indoors and at fill 0, not a number or below; the fill itself under the moon, 1 past 1); the diffuse
    /// visibility against P56's keep formula <c>mix(keep + fill (1 - keep), 1, v)</c> written out; the live keep and share
    /// under the frame's flags. A failure keeps the fill at 0 for the session.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void NightFillSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyLights.NightFillSelfCheck");
        string pass = ShaderSource.Get("cx_pass.glsl");
        check.Expect(ShaderSource.Get("cx_sunshadow.glsl").Contains(SunKeepGlsl), "cx_sunshadow's receiver ends on the keep, which every highlight takes");
        check.Expect(pass.Contains(FillReadGlsl) && pass.Contains(FillMixGlsl), "cx_pass reads the share from its word and gives it to the diffuse alone");
        foreach ((string stage, string hl, string dif) in FillSites)
        {
            string src = ShaderSource.Get(stage);
            check.Expect(src.Contains(hl) && src.Contains(dif), $"{stage}: the highlight takes the shadow's visibility, the diffuse the fill");
        }
        ReadOnlySpan<float> none = [0f, -1f, float.NaN];
        int lifted = 0;
        foreach (float f in (ReadOnlySpan<float>)[0.1f, 0.25f, 1f, 3f])
            if (FillShareAt(false, false, f) != 0f || FillShareAt(true, true, f) != 0f || FillShareAt(false, true, f) != 0f) lifted++;
        foreach (float f in none) if (BitConverter.SingleToInt32Bits(FillShareAt(true, false, f)) != 0) lifted++;
        check.Expect(lifted == 0, $"under the sun, indoors and at fill 0 the share is +0 ({lifted} lifted)");
        // Given a moonlit night outdoors
        // When the fill is 0.1, 0.25 and more than 1
        // Then the block carries exactly 0.1 and 0.25, and 1 past 1
        check.Expect(FillShareAt(true, false, 0.1f) == 0.1f && FillShareAt(true, false, 0.25f) == 0.25f && FillShareAt(true, false, 3f) == 1f,
                     $"the moon's share is the fill itself (0.1 -> {FillShareAt(true, false, 0.1f)}, 3 -> {FillShareAt(true, false, 3f)})");
        int moved = 0;
        foreach (float v in (ReadOnlySpan<float>)[0f, 0.3f, 0.75f, 1f])
            if (BitConverter.SingleToInt32Bits(FillMix(v, 0f)) != BitConverter.SingleToInt32Bits(v)) moved++;
        check.Expect(moved == 0 && FillMix(0f, 0.1f) == 0.1f && FillMix(1f, 0.1f) == 1f && MathF.Abs(FillMix(0.5f, 0.1f) - 0.55f) < 1e-6f,
                     $"a share of 0 leaves the visibility bit for bit ({moved} moved); a full shadow takes 0.1, a lit texel 1, half 0.55");
        double worst = 0;
        foreach (float keep in (ReadOnlySpan<float>)[0f, 0.4f, 0.9f])
            foreach (float v in (ReadOnlySpan<float>)[0f, 0.25f, 0.5f, 1f])
                foreach (float f in (ReadOnlySpan<float>)[0.1f, 0.25f, 1f])
                {
                    double p56Keep = keep + f * (1.0 - keep);
                    double p56 = p56Keep * (1.0 - v) + v;
                    worst = Math.Max(worst, Math.Abs(FillMix(keep * (1f - v) + v, f) - p56));
                }
        check.Expect(worst < 1e-6, $"the diffuse visibility is P56's keep formula's (worst {worst:E2} off)");
        float keep0 = 0f, keep1 = 0f, keep2 = 0f, keep3 = 0f, share0 = 0f, share1 = 0f, share2 = 0f, share3 = 0f;
        bool night = FrameInputs.Night, inside = FrameInputs.Interior;
        float alpha = FrameInputs.ShadowAlpha, opacity = Shadows.Opacity.V, fill = Shadows.NightFill.V;
        try
        {
            FrameInputs.ShadowAlpha = 0.6f; Shadows.Opacity.V = 1f; Shadows.NightFill.V = 0.1f;
            FrameInputs.Night = false; FrameInputs.Interior = false; (keep0, share0) = (SunShadowKeep, SunShadowFill);
            FrameInputs.Night = true; (keep1, share1) = (SunShadowKeep, SunShadowFill);
            FrameInputs.Interior = true; (keep2, share2) = (SunShadowKeep, SunShadowFill);
            FrameInputs.Interior = false; Shadows.NightFill.V = 0f; (keep3, share3) = (SunShadowKeep, SunShadowFill);
        }
        finally
        {
            FrameInputs.Night = night; FrameInputs.Interior = inside;
            FrameInputs.ShadowAlpha = alpha; Shadows.Opacity.V = opacity; Shadows.NightFill.V = fill;
        }
        int keepBits = BitConverter.SingleToInt32Bits(SunKeepAt(0.6f, 1f));
        check.Expect(BitConverter.SingleToInt32Bits(keep0) == keepBits && BitConverter.SingleToInt32Bits(keep1) == keepBits
                     && BitConverter.SingleToInt32Bits(keep2) == keepBits && BitConverter.SingleToInt32Bits(keep3) == keepBits && MathF.Abs(keep0 - 0.4f) < 1e-6f,
                     $"the live keep is the area's own (0.4) whatever the fill: sun {keep0}, moon {keep1}, moon indoors {keep2}, moon at fill 0 {keep3}");
        check.Expect(BitConverter.SingleToInt32Bits(share0) == 0 && share1 == 0.1f && BitConverter.SingleToInt32Bits(share2) == 0
                     && BitConverter.SingleToInt32Bits(share3) == 0,
                     $"the live share follows the frame: sun {share0}, moon {share1}, moon indoors {share2}, moon at fill 0 {share3}");
        if (!check.Ok) _nightFill.Refused = "its boot check failed";
        log.Info(check.Ok
            ? "AlloyLights.NightFillSelfCheck: passed (the keep is the old one under every fill; the share is +0 under the sun, indoors "
            + "and at fill 0 and the fill itself under the moon outdoors; the diffuse takes it through CxSunFill at P56's value, every "
            + "highlight the shadow's own visibility)"
            : "AlloyLights.NightFillSelfCheck: FAILED -- shadow.nightfill stays off for the session (moon shadows at full strength, as before)");
    }
}
