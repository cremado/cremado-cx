using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// <c>shadow.dynsoft</c>: the shipped lamp filters on this device over a creature's shadow on a wall: a lamp at table height, a
/// 0.3 m blocker 1.1 m out in its moving-caster page and nothing in its still cube, the wall 2.3 m out. Read along a line
/// across the shadow's side edge, today (uMoverSoft 0) and with the knob (1): the mover debt's read (<c>CxMoverVisQ</c>, soft)
/// and the deferred record's searched lane (<c>CxLocalShadowFast</c>), each averaged over the four rotations the passes interleave.
/// </summary>
// Issues Log #487's desk front; the page is 256 texels a face, as the live pool draws it.
// Oracles, the edge's place worked on the CPU by a ray from the lamp past the blocker: today both reads go from 10% to 90% lit
// within 3.5 of the page's texels (the box one texel wide; the record's one hardware tap), and with the knob within no less
// than 4.5 (the page's own search, at shadow.soft's 4-texel ceiling here); the 50% point stays within 1.5 texels of today's,
// the umbra 8 texels in stays dark and the light 8 texels out stays lit; the centre tap is today's bit for bit, and the
// unsearched lane takes a disc at the still one's radius (2 of the page's texels here), at least a texel wider than its tap.
internal static partial class GpuGolden
{
    /// <summary>The lamp, the blocker (its centre and radius) and the wall's distance along +Y.</summary>
    private static readonly Vector3 DsLamp = new(0f, 0f, 1.4f), DsBall = new(0f, 1.1f, 1.2f);
    private const float DsBallR = 0.3f, DsWall = 2.3f;
    /// <summary>The line across the edge: x from <see cref="DsX0"/> by <see cref="DsStep"/>, <see cref="DsN"/> points, at the
    /// height the blocker's shadow centre falls to.</summary>
    private const float DsX0 = 0.3f, DsStep = 0.005f;
    private const int DsN = 141;

    /// <summary>A case as the stage reads it: a point on the wall and the wall's normal.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DsCase(Vector3 P, Vector3 N);

    /// <summary>A case's answers: the debt's soft read and its centre tap, the record's searched lane and its unsearched one.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DsAnswer
    {
        public float Debt, DebtTap, Rec, RecFlat;
    }

    /// <summary>Answer <paramref name="lane"/> of <paramref name="a"/>, in <see cref="DsAnswer"/>'s order.</summary>
    private static float DsLane(in DsAnswer a, int lane) => lane switch { 0 => a.Debt, 1 => a.DebtTap, 2 => a.Rec, _ => a.RecFlat };

    private static void DynSoftSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        VkProgramText text = RustHost.GlslCompute(DsText(), RustHost.ProgUnits(RustHost.ProgUnitsWorld));
        check.Expect(text.Error == null, $"dyn soft: the receiver stage did not translate ({text.Error})");
        if (text.Error != null) return;
        PipelineId pipe = vk.CreateCompute(text.Cs, "golden dyn soft");
        ImageId cube = default, dyn = default;
        SamplerId cmp = default, raw = default;
        try
        {
            cube = HsCubeMap(vk, [], "golden dyn soft still cube", DsLamp, HsCube);
            dyn = HsCubeMap(vk, [new HsBall(DsBall, DsBallR)], "golden dyn soft moving page", DsLamp, HsDyn);
            cmp = CasterPass.VkShadowSamplerForCheck(vk);
            raw = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp));
            check.Expect(!pipe.IsNull && !cube.IsNull && !dyn.IsNull && !cmp.IsNull && !raw.IsNull,
                         "dyn soft: the stage, a map or a sampler was refused (logged above)");
            if (pipe.IsNull || cube.IsNull || dyn.IsNull || cmp.IsNull || raw.IsNull) return;
            DsCase[] cases = DsCases();
            DsAnswer[]? today = DsRun(vk, log, pipe, text.Opaques, DsPass(0f), cube, dyn, cmp, raw, cases);
            DsAnswer[]? soft = DsRun(vk, log, pipe, text.Opaques, DsPass(1f), cube, dyn, cmp, raw, cases);
            check.Expect(today != null && soft != null, "dyn soft: a dispatch or a readback was refused");
            if (today == null || soft == null) return;
            DsJudge(check, log, cases, today, soft, DsEdge(cases));
        }
        finally
        {
            vk.Destroy(pipe);
            vk.Destroy(cube); vk.Destroy(dyn);
            vk.Destroy(cmp); vk.Destroy(raw);
        }
    }

    /// <summary>The receiver stage over the shipped library: both reads of each case, the soft ones averaged over the four
    /// rotations the deferred passes interleave (the debt's through <c>cxMoverRot</c>, as its pass sets it per texel).</summary>
    private static string DsText()
        => ShaderSource.Expand(Version + "layout(local_size_x = 1) in;\n" + CaseBlocks(6, 4) + "#include \"cx_localshadow.glsl\"\n" + """
            void main()
            {
                uint i = gl_WorkGroupID.x, b = i * uint(CX_GOLD_IN);
                vec3 p = vec3(uIn[b], uIn[b + 1u], uIn[b + 2u]);
                vec3 n = vec3(uIn[b + 3u], uIn[b + 4u], uIn[b + 5u]);
                float ndl = dot(n, normalize(uLocalLight[0].xyz - p));
                float debt = 0.0, rec = 0.0;
                for (int k = 0; k < 4; k++)
                {
                    float rot = (float(k) + 0.5) * 0.25;
                    cxMoverRot = rot;
                    debt += CxMoverVisQ(0, p, n, ndl, true);
                    rec += CxLocalShadowFast(0, p, n, ndl, 0.0, 1.0, rot, true);
                }
                uint o = i * uint(CX_GOLD_OUT);
                uOut[o] = debt * 0.25;
                uOut[o + 1u] = CxMoverVisQ(0, p, n, ndl, false);
                uOut[o + 2u] = rec * 0.25;
                uOut[o + 3u] = CxLocalShadowFast(0, p, n, ndl, 0.0, 1.0, 0.125, false);
            }
            """, "golden dyn soft")
           .Replace("uniform int uLocalCubes;", "const int uLocalCubes = 1;")
           .Replace("uniform float uLocalSoftWorld;", "const float uLocalSoftWorld = 0.0;")
           .Replace("uniform float uLocalMedia;", "const float uLocalMedia = 0.0;");

    /// <summary>The cases: <see cref="DsN"/> points on the wall facing the lamp, along x at the height the shadow's centre falls
    /// to, from inside the shadow out into the light.</summary>
    private static DsCase[] DsCases()
    {
        Vector3 axis = Vector3.Normalize(DsBall - DsLamp);
        float z = DsLamp.Z + axis.Z * (DsWall - DsLamp.Y) / axis.Y;
        var c = new DsCase[DsN];
        for (int k = 0; k < DsN; k++) c[k] = new DsCase(new Vector3(DsX0 + DsStep * k, DsWall, z), -Vector3.UnitY);
        return c;
    }

    /// <summary>Where the edge stands on the line, by a ray from the lamp past the blocker: the first case the ray reaches.</summary>
    private static float DsEdge(DsCase[] cases)
    {
        ReadOnlySpan<HsBall> ball = [new HsBall(DsBall, DsBallR)];
        foreach (DsCase c in cases)
        {
            Vector3 u = c.P - DsLamp;
            float len = u.Length();
            if (HsHit(ball, DsLamp, u / len) >= len) return c.P.X;
        }
        return float.NaN;
    }

    /// <summary>The fixture's pass block: the lamp on cube slot 0 with its page (page 1) at full strength, the faces' near and
    /// far as <see cref="HsCubeMap"/> bakes them, the live defaults' softness (shadow.soft 4, source radius 1 m, 8 disc taps, 8
    /// search taps) and no disc stand-down, and <c>uMoverSoft</c> at <paramref name="moverSoft"/>.</summary>
    private static unsafe byte[] DsPass(float moverSoft)
    {
        byte[] bytes = HsPass();
        var pb = MemoryMarshal.Read<PassBlock>(bytes);
        pb.Light[0] = new CubeCaster(DsLamp, HsFar);
        pb.DynPage[0].Value = 1f;
        pb.Fade[0].Value = 1f;
        pb.LocalPlane = new Vector2(HsNear, 1f / HsCube);
        pb.LocalSoft = new Vector4(4f, 1f, 0f, 2f);
        pb.LocalPcss = new Vector4(1f, 0f, 8f, 0f);
        pb.SearchTaps = 8f;
        pb.MoverSoft = moverSoft;
        MemoryMarshal.Write(bytes, in pb);
        return bytes;
    }

    /// <summary>The page's texel at the wall, metres: a face spans twice its major-axis distance.</summary>
    private static float DsTexel => 2f * DsWall / HsDyn;

    /// <summary>Where answer <paramref name="lane"/> first reaches <paramref name="level"/> along the line, interpolated
    /// between cases; NaN where it never does.</summary>
    private static float DsCross(DsAnswer[] a, int lane, float level)
    {
        for (int k = 1; k < a.Length; k++)
        {
            float v0 = DsLane(a[k - 1], lane), v1 = DsLane(a[k], lane);
            if (v0 < level && v1 >= level)
                return DsX0 + DsStep * (k - 1 + (level - v0) / MathF.Max(v1 - v0, 1e-6f));
        }
        return float.NaN;
    }

    /// <summary>The width, in the page's texels, over which answer <paramref name="lane"/> goes from 10% to 90% lit: from the
    /// last case at or under 0.1 to the first at or over 0.9 past it.</summary>
    private static float DsWidth(DsAnswer[] a, int lane)
    {
        int lo = -1, hi = -1;
        for (int k = 0; k < a.Length; k++) if (DsLane(a[k], lane) <= 0.1f) lo = k;
        for (int k = Math.Max(lo, 0); k < a.Length && hi < 0; k++) if (DsLane(a[k], lane) >= 0.9f) hi = k;
        return lo < 0 || hi < 0 ? float.NaN : (hi - lo) * DsStep / DsTexel;
    }

    private static void DsJudge(Checker check, ExtenderLog log, DsCase[] cases, DsAnswer[] today, DsAnswer[] soft, float edge)
    {
        float t = DsTexel;
        float w0 = DsWidth(today, 0), w1 = DsWidth(soft, 0), r0 = DsWidth(today, 2), r1 = DsWidth(soft, 2);
        float f0 = DsWidth(today, 3), f1 = DsWidth(soft, 3);
        float c0 = DsCross(today, 0, 0.5f), c1 = DsCross(soft, 0, 0.5f), d0 = DsCross(today, 2, 0.5f), d1 = DsCross(soft, 2, 0.5f);
        int umbraLit = 0, lightDark = 0, umbra = 0, light = 0, moved = 0;
        for (int k = 0; k < cases.Length; k++)
        {
            float x = cases[k].P.X;
            bool deep = x <= edge - 8f * t, open = x >= edge + 8f * t;
            foreach (float v in (ReadOnlySpan<float>)[soft[k].Debt, soft[k].Rec])
            {
                if (deep) { umbra++; if (v > 0.02f) umbraLit++; }
                if (open) { light++; if (v < 0.98f) lightDark++; }
            }
            if (BitConverter.SingleToInt32Bits(today[k].DebtTap) != BitConverter.SingleToInt32Bits(soft[k].DebtTap)) moved++;
        }
        log.Info(FormattableString.Invariant($"GpuGolden: dyn soft ran -- a 0.3 m blocker 1.1 m from a lamp, its shadow on a wall 2.3 m out (the page's texel ")
                 + FormattableString.Invariant($"{t * 100f:F2} cm there), the edge by a ray at x {edge:F3}: the debt's read 10-90% over {w0:F1} texels today, {w1:F1} with ")
                 + FormattableString.Invariant($"the knob, 50% at {c0:F3} and {c1:F3}; the record's searched lane over {r0:F1} and {r1:F1}, 50% at {d0:F3} and {d1:F3}; ")
                 + FormattableString.Invariant($"its unsearched lane over {f0:F1} and {f1:F1}; ")
                 + $"{umbraLit} of {umbra} umbra answers not dark and {lightDark} of {light} lit ones not lit with the knob; {moved} centre-tap answers moved");
        bool fixture = float.IsFinite(edge) && umbra >= 20 && light >= 20 && float.IsFinite(c0) && MathF.Abs(c0 - edge) <= 2f * t;
        check.Expect(fixture, FormattableString.Invariant($"dyn soft: the fixture is off (edge {edge}, {umbra} umbra and {light} lit answers, today's 50% at {c0})"));
        check.Expect(w0 <= 3.5f && r0 <= 3.5f,
                     FormattableString.Invariant($"dyn soft: today's reads are not the hard ones #487 drew (debt {w0:F1}, record {r0:F1} texels; want 3.5 or under)"));
        check.Expect(w1 >= 4.5f && r1 >= 4.5f,
                     FormattableString.Invariant($"dyn soft: with the knob the edge goes from 10% to 90% lit over {w1:F1} (debt) and {r1:F1} (record) texels, want 4.5 or more"));
        check.Expect(MathF.Abs(c1 - c0) <= 1.5f * t && MathF.Abs(d1 - d0) <= 1.5f * t,
                     FormattableString.Invariant($"dyn soft: the knob moved the edge's 50% point by {(c1 - c0) / t:F2} (debt) and {(d1 - d0) / t:F2} (record) texels, want 1.5 at most"));
        check.Expect(umbraLit == 0 && lightDark == 0, $"dyn soft: with the knob {umbraLit} umbra answers lit up and {lightDark} lit ones darkened");
        check.Expect(moved == 0, $"dyn soft: {moved} answers of the centre tap differ from today's");
        check.Expect(f1 >= f0 + 1f, FormattableString.Invariant($"dyn soft: the unsearched lane's edge is {f0:F1} texels wide today and {f1:F1} with the knob, want a texel more"));
        if (fixture && w0 <= 3.5f && r0 <= 3.5f && w1 >= 4.5f && r1 >= 4.5f && MathF.Abs(c1 - c0) <= 1.5f * t && MathF.Abs(d1 - d0) <= 1.5f * t
            && umbraLit == 0 && lightDark == 0 && moved == 0 && f1 >= f0 + 1f)
            log.Info(FormattableString.Invariant($"GpuGolden: dyn soft SOFT -- a creature's lamp shadow on a baked wall (the mover debt's read) goes from 10% to ")
                     + FormattableString.Invariant($"90% lit over {w1:F1} of the moving page's texels with the knob, against {w0:F1} today, and over {r1:F1} against ")
                     + FormattableString.Invariant($"{r0:F1} in the deferred record's searched lane; the edge stays where it was, the umbra dark, the light lit, the ")
                     + FormattableString.Invariant($"centre tap today's bit for bit, and the unsearched lane's edge {f1:F1} texels wide against {f0:F1}"));
    }

    /// <summary>One dispatch of the stage over <paramref name="cases"/>: the pass block, the still cube and the moving page on
    /// their compare and raw samplers. An answer a case, or null when refused.</summary>
    private static DsAnswer[]? DsRun(VkBackend vk, ExtenderLog log, PipelineId pipe, List<VkOpaque> opaques, byte[] pass, ImageId cube,
                                    ImageId dyn, SamplerId cmp, SamplerId raw, DsCase[] cases)
    {
        int n = cases.Length;
        ReadOnlySpan<byte> input = MemoryMarshal.AsBytes(cases.AsSpan());
        BufferId pb = vk.CreateBuffer(new BufferDesc(pass.Length, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden dyn soft pass"));
        BufferId loose = vk.CreateBuffer(new BufferDesc(256, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden dyn soft loose"));
        BufferId inb = vk.CreateBuffer(new BufferDesc(input.Length, BufferUse.Storage | BufferUse.CopyDst, MemoryKind.Device, "golden dyn soft cases"));
        BufferId outb = vk.CreateBuffer(new BufferDesc(n * Marshal.SizeOf<DsAnswer>(), BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device,
                                                       "golden dyn soft answers"));
        try
        {
            if (pb.IsNull || loose.IsNull || inb.IsNull || outb.IsNull) return null;
            Span<BufferBinding> ubo = stackalloc BufferBinding[4];
            Span<BufferBinding> ssbo = stackalloc BufferBinding[2];
            Span<ImageBinding> sampled = stackalloc ImageBinding[8];
            int nu = 0, ns = 0, nt = 0;
            foreach (VkOpaque o in opaques)
            {
                if (o.Set != 0) continue;
                if (o.Kind == VkBindKind.UniformBlock && nu < ubo.Length) ubo[nu++] = new BufferBinding(o.Binding, o.Binding == UboSlots.Pass ? pb : loose);
                else if (o.Kind == VkBindKind.StorageBlock && ns < ssbo.Length)
                    ssbo[ns++] = new BufferBinding(o.Binding, o.Binding == SsboSlots.GoldenIn ? inb : outb);
                else if (o.Kind == VkBindKind.Sampled && nt < sampled.Length && o.Name.StartsWith("uLocal", StringComparison.Ordinal))
                {
                    ImageId img = o.Name.StartsWith("uLocalDyn", StringComparison.Ordinal) ? dyn : cube;
                    sampled[nt++] = new ImageBinding(o.Binding, img, o.Name.EndsWith("Raw", StringComparison.Ordinal) ? raw : cmp);
                }
                else { log.Always($"GpuGolden: dyn soft's stage declares {o.Name} ({o.Kind}), which the fixture binds nothing to"); return null; }
            }
            var cl = new CommandList("golden dyn soft", 1 << 16, log);
            cl.UpdateBuffer(pb, 0, pass);
            cl.UpdateBuffer(loose, 0, new byte[256]);
            cl.UpdateBuffer(inb, 0, input);
            cl.ZeroBuffer(outb);
            cl.ReadImages([cube, dyn]);
            cl.SetPipeline(pipe);
            cl.BindSet(0, new BindSet(ubo[..nu], ssbo[..ns], sampled[..nt], default));
            cl.Dispatch(n);
            var got = new DsAnswer[n];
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
