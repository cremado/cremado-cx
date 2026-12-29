using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// post.dlssskypx through NVIDIA DLSS (S9): a synthetic sky stage that sizes its stars by dFdx as sky300q_stars does, on a dome the
/// game's own sky pass draws as a DLSS frame draws it. The mechanism is gated before DLSS; what each DLSS model rebuilds from it
/// is said, never a bar.
/// </summary>
// Required (P52b): at Balanced, Performance and Ultra Performance's render sizes every jitter phase is drawn and read back,
// and each sample is binned into the display pixel its jittered position falls in (the drizzle): the light DLSS is handed,
// before any model rebuilds it. Its stars' median width at half peak must be Balanced's within SkTol at the other two modes,
// and the field's at the display (4x4 samples a pixel, on the CPU) at Balanced; P51's program at Ultra Performance must miss
// by SkMiss or more. Informational (SkInfo, no check): the post-DLSS widths under the auto models (K, M, L) with the fix and
// with P51's program, K pinned at Performance and Ultra Performance, and a sweep of post.dlssskypx at those two modes. With
// the folder of a player's own sky stage in HostEnv.GoldSkyStage (the harness's CX_GOLD_SKYSTAGE), that stage runs too, said, never a bar.
// Which program draws is the setting's alone: above 0 the DLSS frames' own (uSkyPx), at 0 P51's, the plain one every other
// frame draws. PostChain.SkyPixel picks it and VkSky feeds it, off NGX's sizes as Dlss.Standing lays them.
internal static partial class GpuGolden
{
    /// <summary>The stage's resref, answered from the golden's own copy.</summary>
    private const string SkGoldRef = "cx_goldsky";

    /// <summary>sky300q_stars' sizing, transcribed (the repo cannot carry the file): its cell map, a star a quarter cell clear
    /// of its cell's edges, and its offset taken into screen pixels through the inverse of the screen Jacobian of the cell
    /// coordinate, so the gaussian's sigma is in pixels. An integer hash, so the CPU field places every star where the GPU
    /// does.</summary>
    private const string SkGoldStage = """
        // the P52 golden's sky stage: one star a cell, its size in screen pixels through dFdx and dFdy, as sky300q_stars
        uniform float uGoldGain;
        vec2 gStar(vec2 c)
        {
            uvec2 u = uvec2(ivec2(c) + ivec2(4096));
            uint v = u.x * 1664525u + u.y * 1013904223u;
            v ^= v >> 16u; v *= 2246822519u; v ^= v >> 13u; v *= 3266489917u; v ^= v >> 16u;
            return vec2(float(v & 65535u), float(v >> 16u)) / 65536.0;
        }
        void main()
        {
            vec3 rd = normalize(vPosWorld - cameraPosition);
            vec2 sc = rd.xy / (1.0 + rd.z * 0.5) * 100.0;
            vec2 dpx = dFdx(sc), dpy = dFdy(sc);
            float det = dpx.x * dpy.y - dpx.y * dpy.x;
            vec2 cf = floor(sc);
            float s = 0.0;
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                {
                    vec2 c = cf + vec2(float(i), float(j));
                    vec2 d = sc - (c + 0.25 + 0.5 * gStar(c));
                    vec2 p = vec2(dpy.y * d.x - dpy.x * d.y, dpx.x * d.y - dpx.y * d.x) / det;
                    s += exp(-dot(p, p) / (2.0 * 0.992 * 0.992));
                }
            gl_FragColor = vec4(vec3(uGoldGain * min(s, 1.0)), 1.0);
        }
        """;

    /// <summary>The half field's tangents: a cell some 40 display pixels across, so about 500 stars in the frame.</summary>
    private const float SkTanX = 0.222f, SkTanY = SkTanX * DlDh / DlDw;
    private static readonly Vector2 SkTan = new(SkTanX, SkTanY);

    /// <summary>The stage's gain, its material's parameter: a star's peak 0.8 in display space, 0.61 in light, clear of the clip.</summary>
    private const float SkGain = 0.8f;
    private static readonly string SkGoldMtr = FormattableString.Invariant($"parameter float uGoldGain {SkGain}\n");

    /// <summary>Frames a post-DLSS run draws at least, its jitter's phases twice over if more.</summary>
    private const int SkFrames = 96;

    /// <summary>The bar before DLSS: a mode's median star width within this share of Balanced's, Balanced's within it of
    /// the display field's. Eight steps of the width measure (0.125 % a step here); the 4090 puts the modes 0.3 % apart at
    /// most (12-22, on the build before this one).</summary>
    private const float SkTol = 0.01f;

    /// <summary>The control's least miss: P51's program at Ultra Performance, +68 % on the 4090 (3 / 1.72 the sigma).</summary>
    private const float SkMiss = 0.5f;

    /// <summary>The modes S9 compares, Balanced first: its look is the one the others must keep.</summary>
    private static readonly string[] SkModes = [Dlss.ModeBalanced, Dlss.ModePerformance, Dlss.ModeUltra];

    /// <summary>The post.dlssskypx values the informational sweep runs at Performance and Ultra Performance, beside the default.</summary>
    private static readonly float[] SkSweep = [1f, 1.25f, 1.5f, 2f];

    /// <summary>Room for one frame's list: the draw records whole, the engine's blocks and the stage's terms.</summary>
    private const int SkListBytes = 1 << 21;

    /// <summary>One run: its render size, the star widths found, their median, and the display pixels no sample reached.</summary>
    private readonly record struct SkRun(int Rw, int Rh, List<float> Widths, float Median, int Empty);

    /// <summary>S9 inside the DLSS goldens' NGX session, after S8; false only when a required step was refused (failed).</summary>
    private static bool DlSkyPixelSequence(VkBackend vk, Checker check, ExtenderLog log)
    {
        static string? Stage(string name) => name == SkGoldRef ? SkGoldStage : null;
        static bool Takes(VkProgramText t, string term) => t.Loose.Exists(l => l.Name == term);
        // the stage's gain is its own uniform, which the sky's hosting turns into a material parameter's lane: unfed, every star
        // draws black
        VkProgramText px = HostedFixture.Sky("", SkGoldRef, false, Stage, log, px: true), plain = HostedFixture.Sky("", SkGoldRef, false, Stage, log);
        bool hosted = px.Error == null && plain.Error == null && Takes(px, "uSkyPx") && !Takes(plain, "uSkyPx")
                      && Takes(px, "cxSkyP0") && Takes(plain, "cxSkyP0");
        check.Expect(hosted, "S9: the stage is hosted in the sky wrapper, its gain a material parameter, the DLSS frames' program measuring "
                             + $"in the sky's pixel, the plain one not ({px.Error ?? plain.Error ?? "both translate"})");
        if (!hosted) return false;
        bool ran = false;
        string why = "";
        bool staged = HostedFixture.Over(Stage, () => AlloyRenderer.VkSkyFixture(vk, SkGoldRef, SkGoldMtr, SkTan,
                                                                                 () => ran = SkGates(vk, check, log), out why));
        check.Expect(staged, $"S9: the golden's dome was staged ({why})");
        if (staged && ran) SkRealStage(vk, log);
        return staged && ran;
    }

    /// <summary>The mechanism alone, over the staged dome: each mode's render before DLSS at post.dlssskypx's default, and P51's
    /// program at Ultra Performance; then the informational runs. False when a step was refused (failed).</summary>
    private static bool SkGates(VkBackend vk, Checker check, ExtenderLog log)
    {
        Action<string> fail = what => check.Expect(false, what);
        List<float> ow = SkStarWidths(SkOracle(PostChain.SkyPixelDefault), DlDw, DlDh);
        float om = SkMedian(ow);
        SkRun? bal = SkDrizzle(vk, log, Dlss.ModeBalanced, PostChain.SkyPixelDefault, "the golden stage", fail);
        SkRun? perf = SkDrizzle(vk, log, Dlss.ModePerformance, PostChain.SkyPixelDefault, "the golden stage", fail);
        SkRun? ultra = SkDrizzle(vk, log, Dlss.ModeUltra, PostChain.SkyPixelDefault, "the golden stage", fail);
        SkRun? before = SkDrizzle(vk, log, Dlss.ModeUltra, PostChain.SkyPixelOff, "P51's program", fail);
        if (bal is not { } b || perf is not { } p || ultra is not { } u || before is not { } c) return false;
        float rp = p.Median / b.Median - 1f, ru = u.Median / b.Median - 1f, rc = c.Median / b.Median - 1f, ro = b.Median / om - 1f;
        log.Always(FormattableString.Invariant($"GpuGolden.Dlss: S9 sky pixel ran -- before DLSS, every jitter phase binned at the display; star width at half peak, ")
                 + FormattableString.Invariant($"median of {b.Widths.Count}/{p.Widths.Count}/{u.Widths.Count} stars: Balanced {b.Rw}x{b.Rh} {b.Median:F3} px, Performance ")
                 + FormattableString.Invariant($"{p.Rw}x{p.Rh} {p.Median:F3} ({rp:+0.00%;-0.00%}), Ultra Performance {u.Rw}x{u.Rh} {u.Median:F3} ({ru:+0.00%;-0.00%}); ")
                 + FormattableString.Invariant($"the field at the display {om:F3} ({ow.Count} stars, Balanced {ro:+0.00%;-0.00%} from it); P51's program at Ultra ")
                 + FormattableString.Invariant($"Performance {c.Median:F3} ({rc:+0.0%;-0.0%}); bar {SkTol:P0}, control at least {SkMiss:P0}"));
        int least = ow.Count * 8 / 10;
        check.Expect(ow.Count > 0 && b.Widths.Count >= least && p.Widths.Count >= least && u.Widths.Count >= least,
                     $"S9: every mode's render carries the stars ({b.Widths.Count}, {p.Widths.Count}, {u.Widths.Count} of the field's {ow.Count})");
        check.Expect(b.Empty == 0 && p.Empty == 0 && u.Empty == 0 && c.Empty == 0,
                     $"S9: every display pixel took a sample at every mode ({b.Empty}, {p.Empty}, {u.Empty}, {c.Empty} empty)");
        check.Expect(MathF.Abs(rp) <= SkTol && MathF.Abs(ru) <= SkTol,
                     FormattableString.Invariant($"S9: before DLSS, Performance and Ultra Performance draw Balanced's stars ({rp:+0.00%;-0.00%}, {ru:+0.00%;-0.00%}, bar {SkTol:P0})"));
        check.Expect(MathF.Abs(ro) <= SkTol,
                     FormattableString.Invariant($"S9: before DLSS, Balanced draws the display field's stars ({ro:+0.00%;-0.00%}, bar {SkTol:P0})"));
        check.Expect(rc >= SkMiss,
                     FormattableString.Invariant($"S9: the control, P51's program at Ultra Performance, misses by {SkMiss:P0} or more ({rc:+0.0%;-0.0%})"));
        SkInfo(vk, log);
        return true;
    }

    /// <summary>The staged dome at <paramref name="mode"/>'s render size with post.dlssskypx at <paramref name="skyPx"/>, each of its
    /// jitter phases drawn once and read back, every sample binned into the display pixel its jittered position falls in: what
    /// DLSS is handed, averaged where it lands. Null when a step was refused (said through <paramref name="fail"/>).</summary>
    private static SkRun? SkDrizzle(VkBackend vk, ExtenderLog log, string mode, float skyPx, string what, Action<string> fail)
    {
        string name = Dlss.ModeName(mode);
        if (!vk.DlssOptimal(DlDw, DlDh, Dlss.NgxMode(mode), out int rw, out int rh, out string none))
        {
            fail($"S9: NGX gives {name} a render size at {DlDw}x{DlDh} ({none})");
            return null;
        }
        BufferId rb = vk.CreateBuffer(new BufferDesc(rw * rh * 8, BufferUse.CopyDst | BufferUse.CopySrc, MemoryKind.Device, "golden sky drizzle read"));
        try
        {
            if (rb.IsNull) { fail($"S9: {what} at {name}: its readback was refused (logged above)"); return null; }
            int phases = Dlss.PhaseCount(rw, DlDw);
            var sum = new float[DlDw * DlDh];
            var count = new int[DlDw * DlDh];
            var cl = new CommandList("golden sky drizzle", SkListBytes, log);
            string? bad = Dlss.Standing(mode, rw, rh, DlDw, DlDh, skyPx, () =>
            {
                for (int n = 0; n < phases; n++)
                {
                    PostChain.Jitter(n, rw, rh, phases, out float jx, out float jy);
                    cl.Reset();
                    ImageId color = AlloyRenderer.VkSkyFixtureFrame(vk, cl, rw, rh, SkTan, jx, jy, log);
                    if (color.IsNull || !vk.Submit(cl)) return $"phase {n}'s draw or submit was refused (logged above)";
                    if (PostRead(vk, log, color, rw, rh, 8, rb) is not { } got) return $"phase {n}'s readback was refused";
                    SkBin(MemoryMarshal.Cast<byte, DlRgba16>(got), rw, rh, jx, jy, sum, count);
                }
                return null;
            });
            if (bad != null) { fail($"S9: {what} at {name}: {bad}"); return null; }
            var img = new float[DlDw * DlDh];
            int empty = 0;
            for (int y = 0; y < DlDh; y++)
            {
                Span<float> row = img.AsSpan(y * DlDw, DlDw);
                ReadOnlySpan<float> s = sum.AsSpan(y * DlDw, DlDw);
                ReadOnlySpan<int> c = count.AsSpan(y * DlDw, DlDw);
                for (int x = 0; x < DlDw; x++)
                {
                    if (c[x] == 0) { empty++; continue; }
                    row[x] = s[x] / c[x];
                }
            }
            List<float> widths = SkStarWidths(img, DlDw, DlDh);
            return new SkRun(rw, rh, widths, SkMedian(widths), empty);
        }
        finally { vk.Destroy(rb); }
    }

    /// <summary>One phase's render, <paramref name="rw"/> x <paramref name="rh"/> at NDC jitter (<paramref name="jx"/>,
    /// <paramref name="jy"/>), added into the display grid: render pixel (a, b) shows the field at display
    /// <c>(a + 0.5 - jitter in render pixels) * display / render</c> on each axis, row 0 at NDC -1 (an off-screen image).</summary>
    private static void SkBin(ReadOnlySpan<DlRgba16> h, int rw, int rh, float jx, float jy, float[] sum, int[] count)
    {
        float ox = 0.5f - jx * rw * 0.5f, oy = 0.5f - jy * rh * 0.5f;
        float sx = (float)DlDw / rw, sy = (float)DlDh / rh;
        for (int b = 0; b < rh; b++)
        {
            int iy = Math.Clamp((int)MathF.Floor((b + oy) * sy), 0, DlDh - 1);
            Span<float> s = sum.AsSpan(iy * DlDw, DlDw);
            Span<int> c = count.AsSpan(iy * DlDw, DlDw);
            ReadOnlySpan<DlRgba16> src = h.Slice(b * rw, rw);
            for (int a = 0; a < rw; a++)
            {
                int ix = Math.Clamp((int)MathF.Floor((a + ox) * sx), 0, DlDw - 1);
                s[ix] += (float)src[a].R;
                c[ix]++;
            }
        }
    }

    /// <summary>Said, never a bar: under each mode's auto model, the stars DLSS rebuilds with the fix and with P51's program;
    /// K pinned at Performance and Ultra Performance; post.dlssskypx swept there. The data a later default is read off.</summary>
    private static void SkInfo(VkBackend vk, ExtenderLog log)
    {
        Action<string> said = what => log.Always($"GpuGolden.Dlss: S9 info -- {what}, so that run is left out (informational)");
        try
        {
            var auto = new List<string>();
            float bal = float.NaN;
            foreach (string mode in SkModes)
            {
                SkRun? f = SkModeRun(vk, log, mode, Dlss.PresetAuto, PostChain.SkyPixelDefault, "the golden stage", said);
                SkRun? o = SkModeRun(vk, log, mode, Dlss.PresetAuto, PostChain.SkyPixelOff, "P51's program", said);
                if (f is not { } a || o is not { } q) continue;
                if (mode == Dlss.ModeBalanced) bal = a.Median;
                auto.Add(FormattableString.Invariant($"{Dlss.ModeName(mode)} ({Dlss.PresetIn(mode, Dlss.PresetAuto).ToUpperInvariant()}) {a.Median:F3} px ")
                       + FormattableString.Invariant($"({a.Median / bal - 1f:+0.0%;-0.0%} from Balanced's), P51's program {q.Median:F3} ({q.Median / a.Median - 1f:+0.0%;-0.0%} on the fix)"));
            }
            log.Always("GpuGolden.Dlss: S9 info, after DLSS under the auto models (informational) -- star width at half peak, median: " + string.Join("; ", auto));
            foreach (string mode in SkModes.AsSpan(1))
            {
                var sweep = new List<string>();
                if (SkModeRun(vk, log, mode, Dlss.PresetK, PostChain.SkyPixelDefault, "the golden stage, K pinned", said) is { } kp)
                    sweep.Add(FormattableString.Invariant($"K pinned at {PostChain.SkyPixelDefault:F2} {kp.Median:F3} px ({kp.Median / bal - 1f:+0.0%;-0.0%})"));
                foreach (float v in SkSweep)
                    if (SkModeRun(vk, log, mode, Dlss.PresetAuto, v, "the golden stage, swept", said) is { } sw)
                        sweep.Add(FormattableString.Invariant($"{v:F2} {sw.Median:F3} ({sw.Median / bal - 1f:+0.0%;-0.0%})"));
                log.Always($"GpuGolden.Dlss: S9 info, {Dlss.ModeName(mode)} (informational) -- post.dlssskypx under the auto model, star width "
                         + "at half peak against Balanced's at the default: " + string.Join("; ", sweep));
            }
        }
        catch (Exception e) { said($"the informational runs threw {e.GetType().Name}: {e.Message}"); }
    }

    /// <summary>The staged dome under DLSS in <paramref name="mode"/> on <paramref name="preset"/>'s model (auto: the one NVIDIA
    /// documents for the mode) with post.dlssskypx at <paramref name="skyPx"/>: <see cref="SkFrames"/> frames or more of a still
    /// sky, then the output's star widths. Null when a step was refused, said through <paramref name="fail"/>.</summary>
    private static SkRun? SkModeRun(VkBackend vk, ExtenderLog log, string mode, string preset, float skyPx, string what, Action<string> fail)
    {
        int code = Dlss.NgxMode(mode);
        string model = Dlss.PresetIn(mode, preset), name = Dlss.ModeName(mode);
        if (!vk.DlssOptimal(DlDw, DlDh, code, out int rw, out int rh, out string none))
        {
            fail($"S9: NGX gives {name} no render size at {DlDw}x{DlDh} ({none})");
            return null;
        }
        ImageId depth = PostImage(vk, Format.R32F, rw, rh, ImageUse.Sampled | ImageUse.CopyDst, "golden sky pixel depth");
        ImageId vel = PostImage(vk, Format.Rg16F, rw, rh, ImageUse.Sampled | ImageUse.CopyDst, "golden sky pixel velocity");
        ImageId exposure = PostImage(vk, Format.R32F, 1, 1, ImageUse.Sampled | ImageUse.CopyDst, "golden sky pixel exposure");
        ImageId output = PostImage(vk, Format.Rgba16F, DlDw, DlDh, ImageUse.Sampled | ImageUse.Storage | ImageUse.CopySrc | ImageUse.CopyDst,
                                   "golden sky pixel output");
        BufferId rb = vk.CreateBuffer(new BufferDesc(DlDw * DlDh * 8, BufferUse.CopyDst | BufferUse.CopySrc, MemoryKind.Device, "golden sky pixel read"));
        try
        {
            float one = 1f;
            // the sky sits at the far plane (reversed depth 0) and holds still: no motion
            bool made = !depth.IsNull && !vel.IsNull && !exposure.IsNull && !output.IsNull && !rb.IsNull
                        && vk.Upload(depth, 0, 0, MemoryMarshal.AsBytes(new float[rw * rh].AsSpan()))
                        && vk.Upload(vel, 0, 0, MemoryMarshal.AsBytes(new DlMotion16[rw * rh].AsSpan()))
                        && vk.Upload(exposure, 0, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<float>(in one)));
            if (!made) { fail($"S9: {what} at {name}: its images were refused (logged above)"); return null; }
            vk.DlssDrop();
            string? why = vk.DlssReady(code, Dlss.NgxPreset(model), Dlss.Flags, rw, rh, DlDw, DlDh, name, model.ToUpperInvariant());
            for (int f = 0; f < FsrSettleFrames && why == VkBackend.Settling; f++)
                why = vk.DlssReady(code, Dlss.NgxPreset(model), Dlss.Flags, rw, rh, DlDw, DlDh, name, model.ToUpperInvariant());
            if (why != null) { fail($"S9: DLSS did not make its {name} feature, model {model.ToUpperInvariant()}, for {rw}x{rh} ({why})"); return null; }
            int phases = Dlss.PhaseCount(rw, DlDw);
            int frames = Math.Max(SkFrames, 2 * phases);
            var cl = new CommandList("golden sky pixel", SkListBytes, log);
            string? bad = Dlss.Standing(mode, rw, rh, DlDw, DlDh, skyPx, () =>
            {
                for (int n = 0; n < frames; n++)
                {
                    PostChain.Jitter(n, rw, rh, phases, out float jx, out float jy);
                    cl.Reset();
                    ImageId color = AlloyRenderer.VkSkyFixtureFrame(vk, cl, rw, rh, SkTan, jx, jy, log);
                    if (color.IsNull) return "a frame's uploads or sky draw were refused (logged above)";
                    cl.Dlss(Dlss.Command(color, depth, vel, exposure, output, rw, rh, jx, jy, 16.6f, n == 0));
                    if (!vk.Submit(cl)) return "a frame's submit was refused";
                }
                // an evaluate NGX refuses draws the colour stretched and is heard of only here
                return vk.DlssEvalFailure;
            });
            if (bad != null) { vk.DlssRearm(); fail($"S9: {what} at {name}: {bad}"); return null; }
            byte[]? got = PostRead(vk, log, output, DlDw, DlDh, 8, rb);
            if (got == null) { fail($"S9: {what} at {name}: the output's readback was refused"); return null; }
            ReadOnlySpan<DlRgba16> h = MemoryMarshal.Cast<byte, DlRgba16>(got);
            var img = new float[DlDw * DlDh];
            for (int i = 0; i < img.Length; i++) img[i] = (float)h[i].R;
            if (!DlFinite(img)) { fail($"S9: {what} at {name}: an output value is not finite"); return null; }
            List<float> widths = SkStarWidths(img, DlDw, DlDh);
            return new SkRun(rw, rh, widths, SkMedian(widths), 0);
        }
        finally
        {
            vk.DlssDrop();
            vk.Destroy(rb); vk.Destroy(output); vk.Destroy(exposure); vk.Destroy(vel); vk.Destroy(depth);
        }
    }

    /// <summary>The field the golden stage draws, on the CPU at the display, 4x4 samples a pixel, its derivatives a display
    /// pixel apart times <paramref name="skyPx"/>: the size every DLSS mode should rebuild. Light, as the wrapper encodes.</summary>
    private static float[] SkOracle(float skyPx)
    {
        var o = new float[DlDw * DlDh];
        float g = AlloyLights.SrgbGamma;
        for (int y = 0; y < DlDh; y++)
            for (int x = 0; x < DlDw; x++)
            {
                Span<float> row = o.AsSpan(y * DlDw, DlDw);
                float sum = 0f;
                for (int b = 0; b < DlSuper; b++)
                    for (int a = 0; a < DlSuper; a++)
                    {
                        float sx = x + (a + 0.5f) / DlSuper, sy = y + (b + 0.5f) / DlSuper;
                        Vector2 c0 = SkCell(sx, sy), cx = SkCell(sx + 1f, sy), cy = SkCell(sx, sy + 1f);
                        Vector2 dpx = (cx - c0) * skyPx, dpy = (cy - c0) * skyPx;
                        float det = dpx.X * dpy.Y - dpx.Y * dpy.X, s = 0f;
                        float fx = MathF.Floor(c0.X), fy = MathF.Floor(c0.Y);
                        for (int j = -1; j <= 1; j++)
                            for (int i = -1; i <= 1; i++)
                            {
                                Vector2 c = new(fx + i, fy + j);
                                Vector2 d = c0 - (c + new Vector2(0.25f) + 0.5f * SkStar(c));
                                Vector2 p = new Vector2(dpy.Y * d.X - dpy.X * d.Y, dpx.X * d.Y - dpx.Y * d.X) / det;
                                s += MathF.Exp(-Vector2.Dot(p, p) / (2f * 0.992f * 0.992f));
                            }
                        sum += MathF.Pow(SkGain * MathF.Min(s, 1f), g);
                    }
                row[x] = sum / (DlSuper * DlSuper);
            }
        return o;
    }

    /// <summary>The cell coordinate the stage sees at display point (<paramref name="x"/>, <paramref name="y"/>), unjittered, through
    /// the fixture's camera.</summary>
    private static Vector2 SkCell(float x, float y)
    {
        Vector2 q = new Vector2(x / DlDw * 2f - 1f, y / DlDh * 2f - 1f) * SkTan;
        Vector3 r = Vector3.Normalize(AlloyRenderer.SkyFixtureLook - q.X * Vector3.UnitX + q.Y * AlloyRenderer.SkyFixtureUp);
        return new Vector2(r.X, r.Y) / (1f + r.Z * 0.5f) * 100f;
    }

    /// <summary>The stage's hash, the same integers.</summary>
    private static Vector2 SkStar(Vector2 c)
    {
        uint ux = unchecked((uint)((int)c.X + 4096)), uy = unchecked((uint)((int)c.Y + 4096));
        uint v = unchecked(ux * 1664525u + uy * 1013904223u);
        v ^= v >> 16; v = unchecked(v * 2246822519u); v ^= v >> 13; v = unchecked(v * 3266489917u); v ^= v >> 16;
        return new Vector2(v & 65535u, v >> 16) / 65536f;
    }

    /// <summary>Every star in <paramref name="img"/> (light, <paramref name="w"/> x <paramref name="h"/>): a pixel 0.05 or
    /// more above the darkest of its 9x9 window, the brightest of its 7x7 neighbourhood, eight pixels clear of the border;
    /// and its width at half its height over that darkest: the area above it, bilinear at 8x8 samples a pixel over the
    /// 8-pixel square centred on it, taken as a circle's diameter, in pixels.</summary>
    private static List<float> SkStarWidths(float[] img, int w, int h)
    {
        var widths = new List<float>();
        const int Sub = 8;
        for (int y = 8; y < h - 8; y++)
            for (int x = 8; x < w - 8; x++)
            {
                float v = SkRow(img, w, y)[x];
                bool top = true;
                for (int j = -3; j <= 3 && top; j++)
                {
                    ReadOnlySpan<float> row = SkRow(img, w, y + j);
                    for (int i = -3; i <= 3 && top; i++)
                    {
                        float n = row[x + i];
                        top = n < v || n == v && (j > 0 || j == 0 && i >= 0);
                    }
                }
                if (!top) continue;
                float lo = float.MaxValue;
                for (int j = -4; j <= 4; j++)
                {
                    ReadOnlySpan<float> row = SkRow(img, w, y + j);
                    for (int i = -4; i <= 4; i++) lo = MathF.Min(lo, row[x + i]);
                }
                if (v - lo < 0.05f) continue;
                float half = lo + 0.5f * (v - lo);
                int above = 0;
                for (int b = 0; b < 8 * Sub; b++)
                    for (int a = 0; a < 8 * Sub; a++)
                        if (SkBilinear(img, w, x + 0.5f - 4f + (a + 0.5f) / Sub, y + 0.5f - 4f + (b + 0.5f) / Sub) >= half) above++;
                widths.Add(2f * MathF.Sqrt(above / (float)(Sub * Sub) / MathF.PI));
            }
        return widths;
    }

    /// <summary><paramref name="img"/> at a point between pixel centres (a pixel's centre at its index plus a half), bilinear.</summary>
    private static float SkBilinear(float[] img, int w, float x, float y)
    {
        float fx = x - 0.5f, fy = y - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        ReadOnlySpan<float> r0 = SkRow(img, w, y0), r1 = SkRow(img, w, y0 + 1);
        float a = r0[x0], b = r0[x0 + 1], c = r1[x0], d = r1[x0 + 1];
        return (a + (b - a) * tx) * (1f - ty) + (c + (d - c) * tx) * ty;
    }

    /// <summary>Row <paramref name="y"/> of <paramref name="img"/>, <paramref name="w"/> pixels wide.</summary>
    private static ReadOnlySpan<float> SkRow(float[] img, int w, int y) => img.AsSpan(y * w, w);

    private static float SkMedian(List<float> v)
    {
        if (v.Count == 0) return float.NaN;
        var s = new List<float>(v);
        s.Sort();
        return s.Count % 2 == 1 ? s[s.Count / 2] : 0.5f * (s[s.Count / 2 - 1] + s[s.Count / 2]);
    }

    /// <summary>A player's own stage, when <see cref="HostEnv.GoldSkyStage"/> names the folder its files are in (the repo cannot
    /// carry them): hosted as the game hosts it, at night, under DLSS at the three modes, each one's star widths against
    /// Balanced. Said, never a bar.</summary>
    private static void SkRealStage(VkBackend vk, ExtenderLog log)
    {
        // night: hour 0 between dawn 6 and dusk 18, the hours as constants ahead of the stage, which the splice's own #undef
        // pair keeps to it. Never a bar: its stars vary in brightness and the brightest clip, and its clouds and moon read
        // engine textures the golden stands in for.
        string? dir = HostEnv.GoldSkyStage;
        const string His = "sky_001_main_fs";
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, His + ".shd")))
        {
            log.Info($"GpuGolden.Dlss: S9 his stage not run -- CX_GOLD_SKYSTAGE names no folder with {His}.shd");
            return;
        }
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string f in Directory.EnumerateFiles(dir, "*.shd"))
        {
            string name = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
            if (name.Length > ShaderResource.ResRefBytes || name.StartsWith(ShaderResource.CxPrefix, StringComparison.Ordinal)) continue;
            string text = File.ReadAllText(f).Replace("\r\n", "\n");
            if (name == His) text = "#define moduleHour 0\n#define moduleDawnHour 6\n#define moduleDuskHour 18\n" + text;
            texts[name] = text;
        }
        Action<string> said = what => log.Always($"GpuGolden.Dlss: S9 his stage -- {what} (informational)");
        var runs = new List<SkRun>();
        string why = "";
        bool staged = HostedFixture.Over(name => texts.GetValueOrDefault(name), () => AlloyRenderer.VkSkyFixture(vk, His, "", SkTan, () =>
        {
            foreach (string mode in SkModes)
                if (SkModeRun(vk, log, mode, Dlss.PresetAuto, PostChain.SkyPixelDefault, "his stage", said) is { } r) runs.Add(r);
        }, out why));
        if (!staged) { log.Always($"GpuGolden.Dlss: S9 his stage could not be hosted ({why})"); return; }
        if (runs.Count < SkModes.Length) { log.Always("GpuGolden.Dlss: S9 his stage did not run at every mode (logged above)"); return; }
        float b = runs[0].Median;
        log.Always(FormattableString.Invariant($"GpuGolden.Dlss: S9 his stage ran -- star width at half peak, median of {runs[0].Widths.Count}/{runs[1].Widths.Count}/{runs[2].Widths.Count} ")
                 + FormattableString.Invariant($"stars: Balanced {b:F3} px, Performance {runs[1].Median:F3} ({runs[1].Median / b - 1f:+0.0%;-0.0%}), Ultra Performance ")
                 + FormattableString.Invariant($"{runs[2].Median:F3} ({runs[2].Median / b - 1f:+0.0%;-0.0%})"));
    }
}
