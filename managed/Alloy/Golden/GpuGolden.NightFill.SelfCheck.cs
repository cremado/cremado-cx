using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// <c>shadow.nightfill</c>: the shipped sun receiver (<c>cx_sunshadow</c>'s <c>CxSunShadow</c>, then <c>cx_lightfrag</c>'s
/// <c>CxSunLight</c> and <c>cx_lobe</c>'s lobe) on this device over ground texels under a moon cascade that holds one caster,
/// each pass block filled by the frames' own fill (<see cref="AlloyRenderer.PassBlockForCheck"/>), under the moon and the sun.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The fixture's cascade: texels a side, its half-size in metres, and the caster's square of texels in it.</summary>
    private const int FillSide = 64, FillCasterLo = 24, FillCasterHi = 40;
    private const float FillReach = 8f;

    /// <summary>The ground grid: texels a side over the square of <see cref="FillGround"/> metres either way of the focus.</summary>
    private const int FillGrid = 32;
    private const float FillGround = 6f;

    /// <summary>Floats a texel: the diffuse sun term's three channels, the visibility, the highlight's three channels, and a
    /// wet floor's moon highlight (a puddle's lobe seen along the mirror direction, at its peak).</summary>
    private const int FillOut = 8;

    /// <summary>The fixture's light: the moon of a zero-ambient area at night (direction surface to light, linear colour).</summary>
    private static readonly Vector3 FillMoonDir = Vector3.Normalize(new Vector3(0.18f, -0.43f, 0.88f));
    private static readonly Vector3 FillMoonColour = new(0.128f, 0.128f, 0.586f);

    /// <summary>Oracles: a texel the caster shadows whole keeps exactly the fill's share of the diffuse the same texel takes with
    /// no caster, an edge texel P56's <c>mix(keep + fill (1 - keep), 1, v)</c> of it, a lit one all of it bit for bit; the
    /// visibility, every highlight channel and the wet floor's highlight the fill-0 frame's bit for bit, 0 in a full shadow at
    /// keep 0; under the sun every texel and the block equal the fill-0 ones bit for bit.</summary>
    private static unsafe void NightFillSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        float fill = Shadows.NightFillDefault;
        string lf = ShaderSource.Get("cx_lightfrag.glsl");
        string wrap = Function(lf, "float CxWrap("), sun = Function(lf, "vec3 CxSunLight("), through = Function(lf, "vec3 CxTranslucent(");
        check.Expect(wrap.Length > 0 && sun.Length > 0 && through.Length > 0, "night fill: cx_lightfrag declares CxWrap, CxTranslucent and CxSunLight");
        if (wrap.Length == 0 || sun.Length == 0 || through.Length == 0) return;
        string text = ShaderSource.Expand(Version + "layout(local_size_x = 1) in;\n" + CaseBlocks(3, FillOut) + "#include \"cx_sunshadow.glsl\"\n"
            + Declaration(lf, "CX_SOFTEN") + "bool cxFragNormal = false;\nfloat cxTransl = 0.0;\nconst vec4 uMaterial = vec4(0.0);\n"
            + "#include \"cx_lobe.glsl\"\n" + wrap + through + sun + """
            void main()
            {
                uint i = gl_WorkGroupID.x;
                vec3 p = vec3(uIn[i * uint(CX_GOLD_IN)], uIn[i * uint(CX_GOLD_IN) + 1u], uIn[i * uint(CX_GOLD_IN) + 2u]);
                vec3 n = vec3(0.0, 0.0, 1.0);
                float ndl = dot(n, uAreaDir);
                float vis = CxSunShadow(p, n, ndl, ndl);
                vec3 spec;
                vec3 lit = CxSunLight(n, vis, 1.0, spec);
                vec3 v = reflect(-uAreaDir, n);
                float wet = spec.b * CxSpecLobe(n, v, uAreaDir, 0.03, 0.02) * CxSpecBase(max(dot(n, v), 0.0), 0.03);
                uint o = i * uint(CX_GOLD_OUT);
                uOut[o] = lit.r; uOut[o + 1u] = lit.g; uOut[o + 2u] = lit.b; uOut[o + 3u] = vis;
                uOut[o + 4u] = spec.r; uOut[o + 5u] = spec.g; uOut[o + 6u] = spec.b; uOut[o + 7u] = wet;
            }
            """, "golden night fill");
        VkProgramText t = RustHost.GlslCompute(text, RustHost.ProgUnits(RustHost.ProgUnitsWorld));
        check.Expect(t.Error == null, $"night fill: the receiver stage did not translate ({t.Error})");
        if (t.Error != null) return;
        PipelineId pipe = GoldCompute(vk, t.Cs, "golden night fill");
        ImageId cast = FillMap(vk, true), open = FillMap(vk, false);
        SamplerId cmp = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp, GlDepth.NearerOrEqual));
        bool night = FrameInputs.Night, inside = FrameInputs.Interior, hasAmb = FrameInputs.HasAreaAmbient, hasDif = FrameInputs.HasAreaDiffuse;
        Vector3 amb = FrameInputs.AreaAmbient, dif = FrameInputs.AreaDiffuse, dir = FrameInputs.AreaDiffuseDir;
        float alpha = FrameInputs.ShadowAlpha, opacity = Shadows.Opacity.V, knob = Shadows.NightFill.V;
        try
        {
            check.Expect(!pipe.IsNull && !cast.IsNull && !open.IsNull && !cmp.IsNull, "night fill: the stage, a map or the sampler was refused (logged above)");
            if (pipe.IsNull || cast.IsNull || open.IsNull || cmp.IsNull) return;
            FrameInputs.HasAreaAmbient = true; FrameInputs.AreaAmbient = Vector3.Zero;
            FrameInputs.HasAreaDiffuse = true; FrameInputs.AreaDiffuse = FillMoonColour; FrameInputs.AreaDiffuseDir = FillMoonDir;
            FrameInputs.Interior = false; FrameInputs.ShadowAlpha = 1f; Shadows.Opacity.V = 0f;
            byte[] moonFill = FillPass(true, fill), moon0 = FillPass(true, 0f), sunFill = FillPass(false, fill), sun0 = FillPass(false, 0f);
            FrameInputs.ShadowAlpha = 0.6f; Shadows.Opacity.V = 1f;
            byte[] keptFill = FillPass(true, fill), kept0 = FillPass(true, 0f);
            float keepFill = MemoryMarshal.Read<float>(moonFill.AsSpan(AlloyRenderer.PbSunKeep));
            float shareFill = MemoryMarshal.Read<float>(moonFill.AsSpan(AlloyRenderer.PbSceneEnv));
            float keep0 = MemoryMarshal.Read<float>(sun0.AsSpan(AlloyRenderer.PbSunKeep));
            check.Expect(sunFill.AsSpan().SequenceEqual(sun0) && moon0.AsSpan().SequenceEqual(sun0)
                         && BitConverter.SingleToInt32Bits(keep0) == BitConverter.SingleToInt32Bits(AlloyLights.SunKeepAt(1f, 0f)),
                         "night fill: under the sun, and at fill 0 under the moon, the pass block is the fill-0 block byte for byte, its keep the old one");
            check.Expect(BitConverter.SingleToInt32Bits(keepFill) == BitConverter.SingleToInt32Bits(keep0) && shareFill == fill,
                         $"night fill: under the moon the block keeps the old keep ({keepFill}) and carries the fill {fill} beside it ({shareFill})");
            float[] cases = FillCases();
            float[]? a = FillRun(vk, log, pipe, t.Opaques, moonFill, cast, cmp, cases);
            float[]? b = FillRun(vk, log, pipe, t.Opaques, moon0, cast, cmp, cases);
            float[]? u = FillRun(vk, log, pipe, t.Opaques, moon0, open, cmp, cases);
            float[]? d = FillRun(vk, log, pipe, t.Opaques, sunFill, cast, cmp, cases);
            float[]? e = FillRun(vk, log, pipe, t.Opaques, sun0, cast, cmp, cases);
            float[]? k1 = FillRun(vk, log, pipe, t.Opaques, keptFill, cast, cmp, cases);
            float[]? k0 = FillRun(vk, log, pipe, t.Opaques, kept0, cast, cmp, cases);
            check.Expect(a != null && b != null && u != null && d != null && e != null && k1 != null && k0 != null,
                         "night fill: a dispatch or a readback was refused");
            if (a == null || b == null || u == null || d == null || e == null || k1 == null || k0 == null) return;
            FillJudge(check, log, fill, a, b, u, d, e);
            FillJudgeHighlights(check, log, fill, a, b, u, k1, k0);
        }
        finally
        {
            FrameInputs.Night = night; FrameInputs.Interior = inside; FrameInputs.HasAreaAmbient = hasAmb; FrameInputs.HasAreaDiffuse = hasDif;
            FrameInputs.AreaAmbient = amb; FrameInputs.AreaDiffuse = dif; FrameInputs.AreaDiffuseDir = dir;
            FrameInputs.ShadowAlpha = alpha; Shadows.Opacity.V = opacity; Shadows.NightFill.V = knob;
            vk.Destroy(pipe);
            vk.Destroy(cast);
            vk.Destroy(open);
            vk.Destroy(cmp);
        }
    }

    /// <summary>The diffuse verdicts over the five runs: the moon with the fill and at 0, the moon with no caster, the sun with
    /// the fill and at 0 (all at keep 0).</summary>
    private static void FillJudge(Checker check, ExtenderLog log, float fill, float[] a, float[] b, float[] u, float[] d, float[] e)
    {
        int shadowed = 0, lit = 0, edge = 0, wrong = 0, black = 0, moved = 0;
        double worst = 0, share = 0;
        for (int k = 0; k < FillGrid * FillGrid; k++)
        {
            int o = k * FillOut;
            float v = b[o + 3];
            if (v == 0f) shadowed++; else if (v == 1f) lit++; else edge++;
            float want = v == 0f ? fill : v == 1f ? 1f : v + fill * (1f - v);
            for (int c = 0; c < 3; c++)
            {
                if (v == 1f)
                {
                    if (BitConverter.SingleToInt32Bits(a[o + c]) != BitConverter.SingleToInt32Bits(b[o + c])
                        || BitConverter.SingleToInt32Bits(b[o + c]) != BitConverter.SingleToInt32Bits(u[o + c])) wrong++;
                    continue;
                }
                double err = Math.Abs(a[o + c] - (double)want * u[o + c]) / Math.Max(Math.Abs(u[o + c]), 1e-12);
                worst = Math.Max(worst, err);
                if (err > 1e-5) wrong++;
                if (v == 0f && b[o + c] != 0f) black++;
                if (v == 0f && c == 2) share += a[o + c] / Math.Max(u[o + c], 1e-12);
            }
        }
        for (int i = 0; i < d.Length; i++) if (BitConverter.SingleToInt32Bits(d[i]) != BitConverter.SingleToInt32Bits(e[i])) moved++;
        share = shadowed > 0 ? share / shadowed : 0;
        log.Info(FormattableString.Invariant($"GpuGolden: night fill ran -- a {FillSide}-texel moon cascade with one caster over {FillGrid * FillGrid} ground texels: ")
                 + FormattableString.Invariant($"{shadowed} in its shadow, {edge} on its edge, {lit} lit; at fill {fill} a shadowed texel keeps {share:F6} of its ")
                 + FormattableString.Invariant($"unshadowed moonlight (worst {worst:E2} off), {wrong} texels off, {black} not black at fill 0; under the sun {moved} floats apart"));
        check.Expect(shadowed >= 64 && lit >= 64, $"night fill: the fixture is vacuous ({shadowed} shadowed, {lit} lit texels)");
        check.Expect(wrong == 0, $"night fill: {wrong} channel(s) under the moon are not the fill's share of the unshadowed term, or a lit one moved");
        check.Expect(black == 0, $"night fill: {black} shadowed channel(s) at fill 0 are not the full-strength shadow's 0");
        check.Expect(moved == 0, $"night fill: under the sun {moved} float(s) differ from the fill-0 frame");
        if (shadowed >= 64 && lit >= 64 && wrong == 0 && black == 0 && moved == 0)
            log.Info(FormattableString.Invariant($"GpuGolden: night fill HELD -- under the moon a texel in the caster's shadow keeps {fill} of the ")
                     + "diffuse moonlight it takes with no caster, an edge texel its visibility's share plus the fill's of the rest, every lit texel "
                     + "bit for bit the fill-0 frame's; under the sun the block and every texel are the fill-0 ones bit for bit");
    }

    /// <summary>The highlight verdicts: at keep 0 (<paramref name="a"/> against <paramref name="b"/>) and at the area's keep 0.4
    /// (<paramref name="k1"/> against <paramref name="k0"/>) the visibility, the highlight and the wet floor's highlight are the
    /// fill-0 frame's bit for bit, 0 in a full shadow at keep 0 while the lit floor beside it shines; at keep 0.4 the diffuse is
    /// P56's <c>mix(0.46, 1, v)</c> share and the highlight P55b's <c>mix(0.4, 1, v)</c> share of the no-caster term.</summary>
    private static void FillJudgeHighlights(Checker check, ExtenderLog log, float fill, float[] a, float[] b, float[] u, float[] k1, float[] k0)
    {
        int moved = 0, lifted = 0, shining = 0, wrongKept = 0;
        float peakLit = 0f, peakShadow = 0f;
        double worst = 0;
        const float keep = 0.4f;
        float keepDiffuse = keep + fill * (1f - keep);
        for (int k = 0; k < FillGrid * FillGrid; k++)
        {
            int o = k * FillOut;
            for (int c = 3; c < FillOut; c++)
            {
                if (BitConverter.SingleToInt32Bits(a[o + c]) != BitConverter.SingleToInt32Bits(b[o + c])) moved++;
                if (BitConverter.SingleToInt32Bits(k1[o + c]) != BitConverter.SingleToInt32Bits(k0[o + c])) moved++;
            }
            float v = b[o + 3];
            if (v == 0f)
            {
                for (int c = 4; c < FillOut; c++) if (a[o + c] != 0f) lifted++;
                peakShadow = MathF.Max(peakShadow, a[o + 7]);
            }
            else if (v == 1f) { peakLit = MathF.Max(peakLit, a[o + 7]); if (a[o + 7] > 0f) shining++; }
            if (v == 1f) continue;
            for (int c = 0; c < 3; c++)
            {
                double dif = Math.Abs(k1[o + c] - (keepDiffuse + v * (1.0 - keepDiffuse)) * u[o + c]) / Math.Max(Math.Abs(u[o + c]), 1e-12);
                double hl = Math.Abs(k1[o + 4 + c] - (keep + v * (1.0 - keep)) * u[o + 4 + c]) / Math.Max(Math.Abs(u[o + 4 + c]), 1e-12);
                worst = Math.Max(worst, Math.Max(dif, hl));
                if (dif > 1e-5 || hl > 1e-5) wrongKept++;
            }
        }
        // P57b (the P57 review's c7): the lines name what this golden holds, the shipped sun receiver's highlight and a wet floor's
        // lobe over it; water, grass, blades, particles and splashes are held by AlloyLights.NightFillSelfCheck's text pins
        log.Info(FormattableString.Invariant($"GpuGolden: night fill sun-receiver highlights ran -- at fill {fill}: {moved} visibility or highlight floats apart from the fill-0 frame, ")
                 + FormattableString.Invariant($"{lifted} highlight channels lit inside the full shadow (a wet floor's peak there {peakShadow:G4}, {peakLit:G4} on the lit floor, ")
                 + FormattableString.Invariant($"{shining} lit texels shining); at the area's keep 0.4 {wrongKept} channels off P56's diffuse or P55b's highlight (worst {worst:E2})"));
        check.Expect(moved == 0, $"night fill: {moved} visibility or highlight float(s) moved with the fill");
        check.Expect(lifted == 0, $"night fill: {lifted} highlight channel(s) inside the moon's full shadow are not 0");
        check.Expect(shining >= 64 && peakLit > 0f, $"night fill: the wet floor beside the shadow does not shine ({shining} texels, peak {peakLit})");
        check.Expect(wrongKept == 0, $"night fill: at keep 0.4, {wrongKept} channel(s) are off P56's diffuse or P55b's highlight");
        if (moved == 0 && lifted == 0 && shining >= 64 && peakLit > 0f && wrongKept == 0)
            log.Info(FormattableString.Invariant($"GpuGolden: night fill sun-receiver highlights HELD -- at fill {fill} CxSunLight's highlight and a wet floor's lobe over it, ")
                     + FormattableString.Invariant($"in the moon's shadow, are the fill-0 frame's bit for bit: the wet floor's moon highlight peaks {peakLit:G4} beside the caster's ")
                     + "shadow and is 0 inside it; dry ground keeps P56's fill, at keep 0 and at the area's keep 0.4 (water, grass, blades, particles "
                     + "and splashes: AlloyLights.NightFillSelfCheck's text pins)");
    }

    /// <summary>A pass block filled by the frames' own fill under the moon (<paramref name="night"/>) or the sun at
    /// <paramref name="fill"/>, then the fixture's one cascade, round the origin, written over the cascade terms.</summary>
    private static unsafe byte[] FillPass(bool night, float fill)
    {
        FrameInputs.Night = night;
        Shadows.NightFill.V = fill;
        var pb = default(PassBlock);
        AlloyRenderer.PassBlockForCheck(&pb);
        Vector3 up = MathF.Abs(FillMoonDir.Z) > 0.7f ? Vector3.UnitY : Vector3.UnitZ;
        Matrix4x4 view = Matrix4x4.CreateLookAt(FillMoonDir * 60f, Vector3.Zero, up);
        pb.SunVp[0] = view * Matrix4x4.CreateOrthographic(2f * FillReach, 2f * FillReach, 1f, 120f);
        for (int i = 1; i < 4; i++) { pb.SunVp[i] = default; pb.SunTexel[i] = 0f; pb.SunBias[i] = 0f; pb.SunRadius[i] = 0f; pb.SunDyn[i] = 0f; }
        pb.SunTexel[0] = 2f * FillReach / FillSide;
        pb.SunBias[0] = 0.002f;
        pb.SunRadius[0] = FillReach;
        pb.SunDyn[0] = 0f;
        pb.SunFocus = Vector3.Zero;
        pb.SunCascades = 1;
        pb.SunPenum = 0f;
        pb.SunDynBias = 0f;
        var bytes = new byte[AlloyRenderer.PassBytes];
        MemoryMarshal.Write(bytes, in pb);
        return bytes;
    }

    /// <summary>The ground texels, flat at height 0, a <see cref="FillGrid"/> square grid over the fixture's ground.</summary>
    private static float[] FillCases()
    {
        var c = new float[FillGrid * FillGrid * 3];
        for (int y = 0; y < FillGrid; y++)
            for (int x = 0; x < FillGrid; x++)
            {
                int k = (y * FillGrid + x) * 3;
                c[k] = -FillGround + 2f * FillGround * (x + 0.5f) / FillGrid;
                c[k + 1] = -FillGround + 2f * FillGround * (y + 0.5f) / FillGrid;
                c[k + 2] = 0f;
            }
        return c;
    }

    /// <summary>The moon's one cascade layer: open sky at the far depth, and with <paramref name="caster"/> one square of a
    /// caster well in front of the ground, in the bake's own GL depth. Null id when refused.</summary>
    private static ImageId FillMap(VkBackend vk, bool caster)
    {
        ImageId img = vk.CreateImage(new ImageDesc(ImageKind.Tex2DArray, Format.D32F, FillSide, FillSide, 1, 1, 1, 1,
                                                   ImageUse.Sampled | ImageUse.CopyDst, caster ? "golden night fill caster" : "golden night fill open"));
        if (img.IsNull) return img;
        var depth = new float[FillSide * FillSide];
        for (int y = 0; y < FillSide; y++)
        {
            Span<float> row = depth.AsSpan(y * FillSide, FillSide);
            for (int x = 0; x < FillSide; x++)
                row[x] = caster && x >= FillCasterLo && x < FillCasterHi && y >= FillCasterLo && y < FillCasterHi ? 0.25f : 1f;
        }
        if (vk.Upload(img, 0, 0, MemoryMarshal.AsBytes(depth.AsSpan()))) return img;
        vk.Destroy(img);
        return default;
    }

    /// <summary>One dispatch of the receiver stage over <paramref name="cases"/> with <paramref name="pass"/> as its pass block
    /// and <paramref name="map"/> on both sun samplers; <see cref="FillOut"/> floats a texel back, or null when a step was refused.</summary>
    private static float[]? FillRun(VkBackend vk, ExtenderLog log, PipelineId pipe, List<VkOpaque> opaques,
                                    byte[] pass, ImageId map, SamplerId cmp, float[] cases)
    {
        int n = cases.Length / 3;
        BufferId pb = vk.CreateBuffer(new BufferDesc(pass.Length, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden night fill pass"));
        BufferId loose = vk.CreateBuffer(new BufferDesc(256, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden night fill loose"));
        BufferId inb = vk.CreateBuffer(new BufferDesc(cases.Length * sizeof(float), BufferUse.Storage | BufferUse.CopyDst, MemoryKind.Device,
                                                      "golden night fill cases"));
        BufferId outb = vk.CreateBuffer(new BufferDesc(n * FillOut * sizeof(float), BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device,
                                                       "golden night fill answers"));
        try
        {
            if (pb.IsNull || loose.IsNull || inb.IsNull || outb.IsNull) return null;
            Span<BufferBinding> ubo = stackalloc BufferBinding[4];
            Span<BufferBinding> ssbo = stackalloc BufferBinding[4];
            Span<ImageBinding> sampled = stackalloc ImageBinding[4];
            int nu = 0, ns = 0, nt = 0;
            foreach (VkOpaque o in opaques)
            {
                if (o.Set != 0) continue;
                if (o.Kind == VkBindKind.UniformBlock && nu < ubo.Length) ubo[nu++] = new BufferBinding(o.Binding, o.Binding == UboSlots.Pass ? pb : loose);
                else if (o.Kind == VkBindKind.StorageBlock && ns < ssbo.Length)
                    ssbo[ns++] = new BufferBinding(o.Binding, o.Binding == SsboSlots.GoldenIn ? inb : outb);
                else if (o.Kind == VkBindKind.Sampled && nt < sampled.Length) sampled[nt++] = new ImageBinding(o.Binding, map, cmp);
            }
            var cl = new CommandList("golden night fill", 1 << 16, log);
            cl.UpdateBuffer(pb, 0, pass);
            cl.UpdateBuffer(loose, 0, new byte[256]);
            cl.UpdateBuffer(inb, 0, MemoryMarshal.AsBytes(cases.AsSpan()));
            cl.ZeroBuffer(outb);
            ReadOnlySpan<ImageId> read = [map];
            cl.ReadImages(read);
            cl.SetPipeline(pipe);
            cl.BindSet(0, new BindSet(ubo[..nu], ssbo[..ns], sampled[..nt], default));
            cl.Dispatch(n);
            var got = new float[n * FillOut];
            return vk.Submit(cl) && vk.ReadBack(outb, MemoryMarshal.AsBytes(got.AsSpan())) ? got : null;
        }
        finally
        {
            vk.Destroy(pb);
            vk.Destroy(loose);
            vk.Destroy(inb);
            vk.Destroy(outb);
        }
    }
}
