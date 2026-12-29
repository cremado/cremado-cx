using System;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// NVIDIA DLSS's sequences on the device (S1 to S9) and the frame path around its evaluate, judged only on what is right or
/// wrong: each correct run beats its wrong-convention control by 2x, output stays finite with its mean held, a reset clears
/// the old scene, the resolve writes alpha 1, and state bound before the evaluate is bound after it. A skip here is a
/// failure to the install harness, which also needs the run line naming the GPU and the runtime NGX loaded.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The sequences' frame counts: still and panning runs, the square, the cut, the changing quad and the fade.</summary>
    private const int DlStill = 32, DlPanFrames = 48, DlSquareFrames = 32, DlCutAt = 16, DlQuadFrames = 16, DlFadeFrames = 12;

    /// <summary>A correct run must beat its control by this factor, and every output hold the scene's mean this closely.</summary>
    private const float DlMargin = 2f, DlMeanHeld = 0.03f, DlTrailMargin = 1.25f;

    /// <summary>S3b's margin: a tenth less trail. The 4090's first run, 12-05: 1.23 % against 1.54 %, a fifth less, not the
    /// design's half: half the pixel is the still scene, and DLSS's own rectification already holds the zeroed trail low.</summary>
    private const float DlHalfTrailMargin = 1.1f;

    /// <summary>NGX's own memory once every feature is released, freed at its shutdown: 7,342,080 bytes on the 4090 with
    /// 310.9.16. A feature holds 46 MiB or more at the golden's sizes, so more than this is a feature never released.</summary>
    private const ulong DlNgxResidue = 16UL << 20;

    /// <summary>DLSS on this device, every sequence, under a name of its own; a failure fails the GPU goldens too.</summary>
    private static void DlssSelfCheck(VkBackend vk, Checker suite, ExtenderLog log)
    {
        var check = new Checker(log, "GpuGolden.Dlss.SelfCheck");
        float bloom = Post.Bloom.V;
        bool autoExp = Post.DlssAutoExp.V;
        bool ran = true;
        try
        {
            Post.Bloom.V = 0f;
            Post.DlssAutoExp.V = Post.DlssAutoExp.Default;   // the sequences run as DLSS ships; S6 tries both exposures
            ran = DlssRuns(vk, check, log);
        }
        catch (Exception e) { check.Expect(false, $"the DLSS goldens threw: {e.GetType().Name}: {e.Message}"); }
        finally { Post.Bloom.V = bloom; Post.DlssAutoExp.V = autoExp; }
        if (!check.Ok) suite.Ok = false;
        if (ran) log.Info(check.Ok ? "GpuGolden.Dlss.SelfCheck: passed" : "GpuGolden.Dlss.SelfCheck: FAILED");
        ExtenderLog.Flush();
    }

    /// <summary>The rig, then every sequence in order, NGX shut down through the quit path at the end, and the run line when
    /// all held. False only when DLSS cannot run here (a skip).</summary>
    private static bool DlssRuns(VkBackend vk, Checker check, ExtenderLog log)
    {
        string data = EngineLink.ConfigPath(Dlss.DataFolder);
        if (vk.DlssPrepare(data) is string no) { check.Skip($"DLSS cannot run on this device: {no}"); return false; }
        DlRig? r = null, r8 = null;
        try
        {
            if (!vk.DlssOptimal(DlDw, DlDh, DlMode, out int rw, out int rh, out string none))
            {
                check.Expect(false, $"NGX gives Balanced a render size at {DlDw}x{DlDh} ({none})");
                return true;
            }
            log.Info($"GpuGolden.Dlss: Balanced at {DlDw}x{DlDh} renders {rw}x{rh}");
            r = DlMakeRig(vk, rw, rh, DlDw, DlDh, "golden dlss");
            if (!DlRigReady(vk, check, log, r)) return true;
            string? fsrWhy = FsrReadyHeld(vk, rw, rh, DlDw, DlDh);
            check.Expect(fsrWhy == null, $"FSR 3.1, the reference and DLSS's fallback, is ready at the same sizes ({fsrWhy})");
            if (fsrWhy != null) return true;
            bool all = DlConventionProbe(vk, check, log, r) && DlStillSequence(vk, check, log, r) && DlPanSequence(vk, check, log, r)
                    && DlSquareSequence(vk, check, log, r) && DlHalfSquareSequence(vk, check, log, r)
                    && DlQuadSequence(vk, check, log, r) && DlCutSequence(vk, check, log, r) && DlDarkSequence(vk, check, log, r)
                    && DlFadeSequence(vk, check, log, r) && DlResolvePath(vk, check, log, r) && DlSwitchSequence(vk, check, log, r)
                    && DlFramePath(vk, check, log, r) && DlNewSizeSequence(vk, check, log, out r8)
                    && DlSkyPixelSequence(vk, check, log);
            if (!all && check.Ok) check.Expect(false, "a sequence was refused before it could be judged (logged above)");
            // a refused evaluate draws the colour stretched and refuses nothing, so a sequence above may have judged that picture
            string? evaluate = vk.DlssEvalFailure;
            check.Expect(evaluate == null, $"NGX refused no evaluate ({evaluate})");
        }
        finally
        {
            if (r != null) DlFreeRig(vk, r);
            if (r8 != null) DlFreeRig(vk, r8);
            PostStack.SkyCoverForget(vk);
            vk.DlssQuit();
        }
        (bool inited, bool live, int pending, ulong held) = vk.DlssDown;
        check.Expect(!inited && !live && pending == 0 && held <= DlNgxResidue,
            $"the quit path released every feature and shut NGX down (initialised {inited}, a feature live {live}, {pending} waiting, "
          + $"{(held == ulong.MaxValue ? "never reached the shutdown" : held + " bytes NGX still held")})");
        check.Expect(vk.DlssPrepare(data) != null, "after the quit path NGX does not come back on this device");
        (string path, string version) = vk.DlssRuntimeLoaded;
        check.Expect(path.Length > 0, "NGX named the DLSS runtime it loaded (its snippet line)");
        // "S1..S8" is the name the install harness matches; S9, run after S8 so S8 makes its feature again at another size,
        // says its own line
        if (check.Ok)
            log.Always($"GpuGolden.Dlss: ran S1..S8 on '{VkBackend.DeviceName}' with nvngx_dlss {(version.Length > 0 ? version : "?")} from {path}");
        return true;
    }

    /// <summary>The probe ahead of the sequences: the shipped signs must beat the next best by this share.</summary>
    private const float DlProbeLead = 0.1f;

    /// <summary>Every sign of the jitter and the motion as DLSS and FSR are told them, on S1's still and S2's panning frames,
    /// each run's error against the supersampled scene logged. A gate for DLSS: the signs <see cref="Dlss.Command"/> ships,
    /// jitter (+,+) on the still and jitter + with motion (+,+) on the pan, must each be lowest by 10 %. FSR's best is logged.</summary>
    private static bool DlConventionProbe(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        float vx = 1.7f * r.Dw / r.Rw, vy = 0.6f * r.Dh / r.Rh;
        float[] still = DlTruth(r, DlPan(0, 0f, 0f)), pan = DlTruth(r, DlPan(DlPanFrames - 1, vx, vy));
        (float, float)[] jitters = [(1f, 1f), (-1f, 1f), (1f, -1f), (-1f, -1f)];
        foreach (bool fsr in new[] { false, true })
        {
            string who = fsr ? "FSR" : "DLSS";
            var stillMae = new float[jitters.Length];
            var panMae = new float[2 * jitters.Length];
            var s = new System.Text.StringBuilder();
            for (int i = 0; i < jitters.Length; i++)
            {
                (float jx, float jy) = jitters[i];
                float[]? got = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, DlStill, new DlFeed(JitterXSign: jx, JitterYSign: jy, Fsr: fsr));
                if (got == null) { check.Expect(false, $"probe: a {who} still run was refused (logged above)"); return false; }
                stillMae[i] = DlMae(r, got, still);
                s.Append(FormattableString.Invariant($" jitter ({jx:+0;-0},{jy:+0;-0}) {stillMae[i]:F4};"));
            }
            log.Info($"GpuGolden.Dlss: probe {who} still:{s}");
            s.Clear();
            for (int i = 0; i < panMae.Length; i++)
            {
                float j = i < jitters.Length ? 1f : -1f;
                (float mx, float my) = jitters[i % jitters.Length];
                float[]? got = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed(JitterXSign: j, JitterYSign: j, MvX: mx, MvY: my, Fsr: fsr));
                if (got == null) { check.Expect(false, $"probe: a {who} pan run was refused (logged above)"); return false; }
                panMae[i] = DlMae(r, got, pan);
                s.Append(FormattableString.Invariant($" jitter {j:+0;-0} motion ({mx:+0;-0},{my:+0;-0}) {panMae[i]:F4};"));
            }
            log.Info($"GpuGolden.Dlss: probe {who} pan:{s}");
            (int bs, float leadS) = DlBest(stillMae);
            (int bp, float leadP) = DlBest(panMae);
            log.Info(FormattableString.Invariant($"GpuGolden.Dlss: probe {who} best: still at jitter {DlSigns(jitters[bs])} ({leadS * 100f:F0} % ahead), pan at jitter {(bp < jitters.Length ? "+" : "-")} motion {DlSigns(jitters[bp % jitters.Length])} ({leadP * 100f:F0} % ahead)"));
            if (fsr) continue;
            check.Expect(bs == 0 && leadS >= DlProbeLead, FormattableString.Invariant($"probe: DLSS's still is best at the shipped jitter (+,+) by 10 % (best at {DlSigns(jitters[bs])}, {leadS * 100f:F0} % ahead)"));
            check.Expect(bp == 0 && leadP >= DlProbeLead, FormattableString.Invariant($"probe: DLSS's pan is best at the shipped jitter + and motion (+,+) by 10 % (best at jitter {(bp < jitters.Length ? "+" : "-")} motion {DlSigns(jitters[bp % jitters.Length])}, {leadP * 100f:F0} % ahead)"));
        }
        return true;
    }

    /// <summary>The lowest error's index and how far the next lowest trails it, as a share of the lowest.</summary>
    private static (int Best, float Lead) DlBest(float[] mae)
    {
        int best = 0;
        for (int i = 1; i < mae.Length; i++) if (mae[i] < mae[best]) best = i;
        float next = float.MaxValue;
        for (int i = 0; i < mae.Length; i++) if (i != best) next = MathF.Min(next, mae[i]);
        return (best, next / MathF.Max(mae[best], 1e-9f) - 1f);
    }

    /// <summary>A sign pair as the probe lines write it.</summary>
    private static string DlSigns((float X, float Y) s) => $"({(s.X > 0 ? "+" : "-")},{(s.Y > 0 ? "+" : "-")})";

    /// <summary>A rig's images: the render-size inputs, the display-size outputs and resolve images, and a readback buffer.</summary>
    private static DlRig DlMakeRig(VkBackend vk, int rw, int rh, int dw, int dh, string label) => new()
    {
        Rw = rw, Rh = rh, Dw = dw, Dh = dh,
        Color = PostImage(vk, Format.Rgba16F, rw, rh, ImageUse.Sampled | ImageUse.CopyDst | ImageUse.CopySrc, label + " colour"),
        Depth = PostImage(vk, Format.R32F, rw, rh, ImageUse.Sampled | ImageUse.CopyDst, label + " depth"),
        Vel = PostImage(vk, Format.Rg16F, rw, rh, ImageUse.Sampled | ImageUse.CopyDst, label + " velocity"),
        Exposure = PostImage(vk, Format.R32F, 1, 1, ImageUse.Sampled | ImageUse.CopyDst, label + " exposure"),
        Out = PostImage(vk, Format.Rgba16F, dw, dh, ImageUse.Sampled | ImageUse.Storage | ImageUse.CopySrc | ImageUse.CopyDst | ImageUse.ColorTarget, label + " output"),
        Out2 = PostImage(vk, Format.Rgba16F, dw, dh, ImageUse.Sampled | ImageUse.Storage | ImageUse.CopySrc | ImageUse.CopyDst, label + " output 2"),
        Fsr = PostImage(vk, Format.Rgba16F, dw, dh, ImageUse.Sampled | ImageUse.Storage | ImageUse.CopySrc, label + " fsr"),
        DepthD = PostImage(vk, Format.R32F, dw, dh, ImageUse.Sampled | ImageUse.CopyDst, label + " display depth"),
        Into = PostImage(vk, Format.Rgba8, dw, dh, ImageUse.ColorTarget | ImageUse.CopySrc, label + " resolve"),
        Rb = vk.CreateBuffer(new BufferDesc(dw * dh * 8, BufferUse.CopyDst | BufferUse.CopySrc, MemoryKind.Device, label + " read")),
    };

    private static void DlFreeRig(VkBackend vk, DlRig r)
    {
        vk.Destroy(r.Rb); vk.Destroy(r.Into); vk.Destroy(r.DepthD); vk.Destroy(r.Fsr); vk.Destroy(r.Out2); vk.Destroy(r.Out);
        vk.Destroy(r.Exposure); vk.Destroy(r.Vel); vk.Destroy(r.Depth); vk.Destroy(r.Color);
    }

    /// <summary>The rig filled (exposure 1, the display depth at the scene's) with Alloy's fixture at its size, and the
    /// Balanced preset K feature made for it; false when a step was refused (failed).</summary>
    private static bool DlRigReady(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        var d = new float[r.Dw * r.Dh];
        Array.Fill(d, DlBack);
        bool made = r.Made && DlExposure(vk, r, 1f) && vk.Upload(r.DepthD, 0, 0, MemoryMarshal.AsBytes(d.AsSpan()))
                 && AlloyRenderer.VkFixtureEnsure(vk, r.Dw, r.Dh, log);
        check.Expect(made, $"the {r.Dw}x{r.Dh} rig's images were made and filled (logged above)");
        if (!made) return false;
        string? why = DlReadyHeld(vk, r, Dlss.Flags);
        check.Expect(why == null, $"DLSS made its Balanced feature, preset K, for {r.Rw}x{r.Rh} into {r.Dw}x{r.Dh} ({why})");
        return why == null;
    }

    /// <summary>The 1x1 exposure the tone map's gain fills, as the frame uploads it.</summary>
    private static bool DlExposure(VkBackend vk, DlRig r, float e) => vk.Upload(r.Exposure, 0, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<float>(in e)));

    /// <summary>S1, a still scene over 32 jittered frames: telling DLSS the jitter's x or y the wrong way round must at least
    /// double the error against the supersampled scene; finite, mean held. The edge's width and FSR are recorded.</summary>
    private static bool DlStillSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        float[] truth = DlTruth(r, DlPan(0, 0f, 0f));
        float[]? ok = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, DlStill, new DlFeed());
        float[]? flipY = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, DlStill, new DlFeed(JitterYSign: -1f));
        float[]? flipX = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, DlStill, new DlFeed(JitterXSign: -1f));
        float[]? fsr = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, DlStill, new DlFeed(Fsr: true));
        check.Expect(ok != null && flipY != null && flipX != null && fsr != null, "S1: the still runs were refused (logged above)");
        if (ok == null || flipY == null || flipX == null || fsr == null) return false;
        float e = DlMae(r, ok, truth), ey = DlMae(r, flipY, truth), ex = DlMae(r, flipX, truth);
        (float w, float s) = DlEdge(r, ok, truth);
        (float wf, _) = DlEdge(r, fsr, truth);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S1 still MAE {e:F4} (jitter y flipped {ey:F4}, x flipped {ex:F4}; FSR {DlMae(r, fsr, truth):F4}); edge 10-90 % {w:F2} px, 50 % crossing off by {s:F2} px (FSR {wf:F2} px); mean off by {DlDrift(r, ok, truth) * 100.0:F2} %"));
        check.Expect(DlFinite(ok) && DlDrift(r, ok, truth) <= DlMeanHeld, "S1: the output is finite and holds the scene's mean within 3 %");
        check.Expect(ey >= DlMargin * e, FormattableString.Invariant($"S1: the jitter's y told the wrong way round at least doubles the error ({ey:F4} against {e:F4})"));
        check.Expect(ex >= DlMargin * e, FormattableString.Invariant($"S1: the jitter's x told the wrong way round at least doubles the error ({ex:F4} against {e:F4})"));
        return true;
    }

    /// <summary>S2, a pan of 1.7 by 0.6 render pixels a frame: the motion as Alloy writes it must beat the motion with its y
    /// flipped, with its x flipped and doubled, each by 2x; finite, mean held.</summary>
    private static bool DlPanSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        float vx = 1.7f * r.Dw / r.Rw, vy = 0.6f * r.Dh / r.Rh;
        float[] truth = DlTruth(r, DlPan(DlPanFrames - 1, vx, vy));
        float[]? ok = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed());
        float[]? flipY = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed(MvY: -1f));
        float[]? flipX = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed(MvX: -1f));
        float[]? twice = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed(MvX: 2f, MvY: 2f));
        float[]? fsr = DlRun(vk, log, r, n => DlPan(n, vx, vy), 0, DlPanFrames, new DlFeed(Fsr: true));
        check.Expect(ok != null && flipY != null && flipX != null && twice != null && fsr != null, "S2: the pan runs were refused (logged above)");
        if (ok == null || flipY == null || flipX == null || twice == null || fsr == null) return false;
        float e = DlMae(r, ok, truth), ey = DlMae(r, flipY, truth), ex = DlMae(r, flipX, truth), e2 = DlMae(r, twice, truth);
        (_, float s) = DlEdge(r, ok, truth, (DlPanFrames - 1) * vx);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S2 pan MAE {e:F4} (motion y flipped {ey:F4}, x flipped {ex:F4}, doubled {e2:F4}; FSR {DlMae(r, fsr, truth):F4}); edge off by {s:F2} px; mean off by {DlDrift(r, ok, truth) * 100.0:F2} %"));
        check.Expect(DlFinite(ok) && DlDrift(r, ok, truth) <= DlMeanHeld, "S2: the output is finite and holds the scene's mean within 3 %");
        check.Expect(ey >= DlMargin * e, FormattableString.Invariant($"S2: the motion's y flipped at least doubles the error ({ey:F4} against {e:F4})"));
        check.Expect(ex >= DlMargin * e, FormattableString.Invariant($"S2: the motion's x flipped at least doubles the error ({ex:F4} against {e:F4})"));
        check.Expect(e2 >= DlMargin * e, FormattableString.Invariant($"S2: the motion doubled at least doubles the error ({e2:F4} against {e:F4})"));
        return true;
    }

    /// <summary>S3, a bright square crossing the still scene at 6 pixels a frame with its own motion: its trail must be at most
    /// 4/5 of the trail it leaves with its motion zeroed (the 4090's first run, 12-05: 0.72 % against 1.03 %; DLSS's own
    /// rectification already keeps the zeroed trail low, and vectors told wrong leave about as much or more); finite, mean held.</summary>
    private static bool DlSquareSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        const float Bright = 4f;
        float[] truth = DlTruth(r, DlSquare(DlSquareFrames - 1, Bright));
        float[]? ok = DlRun(vk, log, r, n => DlSquare(n, Bright), 0, DlSquareFrames, new DlFeed());
        float[]? zero = DlRun(vk, log, r, n => DlSquare(n, Bright), 0, DlSquareFrames, new DlFeed(ZeroMotion: true));
        check.Expect(ok != null && zero != null, "S3: the square runs were refused (logged above)");
        if (ok == null || zero == null) return false;
        float t = DlTrail(r, ok, truth, DlSquareFrames - 1, Bright), tz = DlTrail(r, zero, truth, DlSquareFrames - 1, Bright);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S3 trail {t * 100f:F2} % of the square's energy (motion zeroed {tz * 100f:F2} %)"));
        check.Expect(DlFinite(ok) && DlDrift(r, ok, truth) <= DlMeanHeld, "S3: the output is finite and holds the scene's mean within 3 %");
        check.Expect(tz >= DlTrailMargin * t, FormattableString.Invariant($"S3: the square's own motion cuts its trail by at least a fifth ({t * 100f:F2} % against {tz * 100f:F2} %)"));
        return true;
    }

    /// <summary>S3b, the premise of a blended part's own motion: S3's square at half alpha over the still scene with its own depth:
    /// its own motion must leave less trail than camera-only motion (zeroed, the camera still), by a tenth; the design's
    /// hope of half is logged. FSR's two trails are information (this rig hands FSR no reactive mask).</summary>
    private static bool DlHalfSquareSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        const float Bright = 4f, Level = 0.5f * Bright + 0.25f;
        float[] truth = DlTruth(r, DlHalfSquare(DlSquareFrames - 1, Bright));
        float[]? ok = DlRun(vk, log, r, n => DlHalfSquare(n, Bright), 0, DlSquareFrames, new DlFeed());
        float[]? zero = DlRun(vk, log, r, n => DlHalfSquare(n, Bright), 0, DlSquareFrames, new DlFeed(ZeroMotion: true));
        float[]? fsr = DlRun(vk, log, r, n => DlHalfSquare(n, Bright), 0, DlSquareFrames, new DlFeed(Fsr: true));
        float[]? fsrZero = DlRun(vk, log, r, n => DlHalfSquare(n, Bright), 0, DlSquareFrames, new DlFeed(ZeroMotion: true, Fsr: true));
        check.Expect(ok != null && zero != null && fsr != null && fsrZero != null, "S3b: the half-alpha square runs were refused (logged above)");
        if (ok == null || zero == null || fsr == null || fsrZero == null) return false;
        float t = DlTrail(r, ok, truth, DlSquareFrames - 1, Level), tz = DlTrail(r, zero, truth, DlSquareFrames - 1, Level);
        float tf = DlTrail(r, fsr, truth, DlSquareFrames - 1, Level), tfz = DlTrail(r, fsrZero, truth, DlSquareFrames - 1, Level);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S3b half-alpha square trail {t * 100f:F2} % of its energy (camera-only motion {tz * 100f:F2} %, ")
               + FormattableString.Invariant($"{(tz >= 2f * t ? "at most half" : "more than half")} of it); FSR {tf * 100f:F2} % against {tfz * 100f:F2} % (no reactive mask in this rig)"));
        check.Expect(DlFinite(ok) && DlDrift(r, ok, truth) <= DlMeanHeld, "S3b: the output is finite and holds the scene's mean within 3 %");
        check.Expect(tz >= DlHalfTrailMargin * t, FormattableString.Invariant($"S3b: the half-alpha square's own motion cuts its trail by at least a tenth ({t * 100f:F2} % against {tz * 100f:F2} %)"));
        return true;
    }

    /// <summary>S3's square at half alpha over the still scene, its depth its own: half its value plus half the scene's.</summary>
    private static DlFrame DlHalfSquare(int n, float value)
        => (x, y) =>
        {
            float sx = 300f + 6f * n, back = DlScene(x, y, 1);
            bool inSquare = x >= sx && x < sx + 40f && y >= 300f && y < 340f;
            return inSquare ? (0.5f * value + 0.5f * back, DlNear, -6f, 0f) : (back, DlBack, 0f, 0f);
        };

    /// <summary>S4, a quad whose content changes every frame and carries no motion (a particle-like effect): how much of the
    /// current frame DLSS shows there is recorded, not judged; it is DLSS's own history policy.</summary>
    private static bool DlQuadSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        DlFrame Quad(int n) => (x, y) => x >= 600f && x < 660f && y >= 200f && y < 260f ? (DlNoise(x / 3f, y / 3f, 100 + n), DlBack, 0f, 0f) : (DlScene(x, y, 1), DlBack, 0f, 0f);
        float[]? got = DlRun(vk, log, r, Quad, 0, DlQuadFrames, new DlFeed());
        check.Expect(got != null, "S4: the quad run was refused (logged above)");
        if (got == null) return false;
        float[] now = DlTruth(r, Quad(DlQuadFrames - 1)), before = DlTruth(r, Quad(DlQuadFrames - 2));
        float w = 1f - DlShare(r, got, now, before, 600, 200, 660, 260);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S4 the changing quad shows {w * 100f:F0} % of the current frame (recorded, not judged)"));
        check.Expect(DlFinite(got), "S4: the output is finite everywhere");
        return true;
    }

    /// <summary>S5, scene A for 16 frames then scene B with the reset: under 1 % of A is left; without the reset the control
    /// must keep at least twice as much (and a measurable 1 %). Finite, B's mean held.</summary>
    private static bool DlCutSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        DlFrame A(int n) => DlPan(n, 0f, 0f, 1);
        DlFrame B(int n) => DlPan(n, 0f, 0f, 2);
        float[] ta = DlTruth(r, A(0)), tb = DlTruth(r, B(0));
        // the cut frame carries on scene A's history, on the same feature
        float[]? cut = DlRun(vk, log, r, A, 0, DlCutAt, new DlFeed()) is null ? null : DlRun(vk, log, r, B, DlCutAt, DlCutAt + 1, new DlFeed(ResetAt: DlCutAt), fresh: false);
        float[]? keep = DlRun(vk, log, r, A, 0, DlCutAt, new DlFeed()) is null ? null : DlRun(vk, log, r, B, DlCutAt, DlCutAt + 1, new DlFeed(ResetAt: -1), fresh: false);
        check.Expect(cut != null && keep != null, "S5: the cut runs were refused (logged above)");
        if (cut == null || keep == null) return false;
        float left = DlShare(r, cut, tb, ta), leftNo = DlShare(r, keep, tb, ta);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S5 at the cut {left * 100f:F2} % of scene A is left (no reset: {leftNo * 100f:F2} %)"));
        check.Expect(DlFinite(cut) && DlDrift(r, cut, tb) <= DlMeanHeld, "S5: the output is finite and holds scene B's mean within 3 %");
        check.Expect(left < 0.01f, FormattableString.Invariant($"S5: a reset leaves under 1 % of the old scene ({left * 100f:F2} %)"));
        check.Expect(leftNo >= MathF.Max(DlMargin * left, 0.01f), FormattableString.Invariant($"S5: without the reset at least twice as much is left ({leftNo * 100f:F2} % against {left * 100f:F2} %)"));
        return true;
    }

    /// <summary>S6, the night case: S2's pan along x at 1/200 brightness carrying a ramp of 0.001 to 0.02 linear, and S3's square
    /// at that brightness, with the exposure texture and with DLSS's auto-exposure. The ramp is judged after CX's resolve by
    /// its levels and largest step; the better mode is the default <c>post.dlssautoexp</c> should ship (auto on a tie), and
    /// it must stay finite with the mean held.</summary>
    private static bool DlDarkSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        const float Gain = 0.005f, Square = 0.02f;
        float vx = 1.7f * r.Dw / r.Rw, shift = (DlStill - 1) * vx;
        DlFrame Dark(int n) => DlPan(n, vx, 0f, 1, Gain, ramp: true);
        float[] truth = DlTruth(r, Dark(DlStill - 1)), truthSq = DlTruth(r, DlSquare(DlSquareFrames - 1, Square, Gain));
        byte[]? te = DlUpload(vk, r.Out2, truth) ? DlEncoded(vk, log, r, r.Out2) : null;
        check.Expect(te != null, "S6: the scene's own ramp went through the resolve (logged above)");
        if (te == null) return false;
        (int tl, int ts) = DlRampLevels(r, te, shift);
        double want = DlMean(r, truth);
        var score = new double[2];
        var held = new bool[2];
        for (int auto = 0; auto < 2; auto++)
        {
            string name = auto == 1 ? "auto-exposure" : "exposure texture";
            Post.DlssAutoExp.V = auto == 1;
            if (DlReadyHeld(vk, r, Dlss.Flags) is string why) { check.Expect(false, $"S6: the {name} feature ({why})"); return false; }
            float[]? sq = DlRun(vk, log, r, n => DlSquare(n, Square, Gain), 0, DlSquareFrames, new DlFeed());
            float[]? still = DlRun(vk, log, r, Dark, 0, DlStill, new DlFeed());
            byte[]? enc = still == null ? null : DlEncoded(vk, log, r, r.Out);
            check.Expect(still != null && sq != null && enc != null, $"S6: the {name} runs were refused (logged above)");
            if (still == null || sq == null || enc == null) return false;
            double drift = DlDrift(r, still, truth);
            float rel = DlMae(r, still, truth) / (float)Math.Max(want, 1e-9), trail = DlTrail(r, sq, truthSq, DlSquareFrames - 1, Square, 0.5f * Gain);
            (int levels, int step) = DlRampLevels(r, enc, shift);
            held[auto] = DlFinite(still) && DlFinite(sq) && drift <= DlMeanHeld;
            score[auto] = rel + trail + Math.Abs(levels - tl) / (double)Math.Max(tl, 1) + Math.Max(step - ts, 0) / (double)Math.Max(ts, 1);
            log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S6 {name}: mean off by {drift * 100.0:F1} %, MAE {rel * 100f:F1} % of the mean, square trail {trail * 100f:F2} %, ramp {levels} levels (scene {tl}) with a largest step of {step} (scene {ts})"));
        }
        bool autoWins = score[1] <= score[0] * 1.05;
        log.Always(FormattableString.Invariant($"GpuGolden.Dlss: S6 verdict -- post.dlssautoexp should default {(autoWins ? "on" : "off")} (score {score[1]:F4} with auto-exposure, {score[0]:F4} with the texture; lower is better, auto wins a tie within 5 %)"));
        check.Expect(held[autoWins ? 1 : 0], "S6: the exposure mode chosen stays finite and holds the scene's mean within 3 %");
        check.Expect(autoWins == Post.DlssAutoExp.Default, $"S6: post.dlssautoexp ships {(Post.DlssAutoExp.Default ? "on" : "off")}, as the verdict says");
        Post.DlssAutoExp.V = Post.DlssAutoExp.Default;
        string? back = DlReadyHeld(vk, r, Dlss.Flags);
        check.Expect(back == null, $"S6: the shipped exposure mode's feature was made again ({back})");
        return back == null;
    }

    /// <summary>S7, a square fading to black over 12 frames with no motion: what is left two frames after the fade ends is
    /// recorded, not judged.</summary>
    private static bool DlFadeSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        DlFrame Fade(int n) => (x, y) =>
        {
            float c = DlScene(x, y, 1);
            bool inside = x >= 200f && x < 400f && y >= 150f && y < 350f;
            return (inside ? c * MathF.Max(0f, 1f - n / (float)DlFadeFrames) : c, DlBack, 0f, 0f);
        };
        float[]? got = DlRun(vk, log, r, Fade, 0, DlFadeFrames + 3, new DlFeed());
        check.Expect(got != null, "S7: the fade run was refused (logged above)");
        if (got == null) return false;
        float[] start = DlTruth(r, Fade(0));
        double left = 0, was = 0;
        for (int y = 160; y < 340; y++)
            for (int x = 210; x < 390; x++) { left += got[y * r.Dw + x]; was += start[y * r.Dw + x]; }
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S7 two frames after the fade {left / Math.Max(was, 1e-9) * 100.0:F1} % of the square's light is left (recorded, not judged)"));
        check.Expect(DlFinite(got), "S7: the output is finite everywhere");
        return true;
    }

    /// <summary>The evaluate's output as the frame takes it on: the sky coverage built from the same depth and velocity, then
    /// the resolve. DLSS's resolved image writes alpha 255 everywhere and holds FSR's mean within 3 % on the same frames.</summary>
    private static bool DlResolvePath(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        byte[]? dl = DlResolvedRun(vk, log, r, false), fs = DlResolvedRun(vk, log, r, true);
        check.Expect(dl != null && fs != null, "resolve path: a run through the sky coverage and the resolve was refused (logged above)");
        if (dl == null || fs == null) return false;
        double md = 0, mf = 0;
        int opaque = 0;
        for (int i = 0; i < dl.Length; i += 4) { md += dl[i]; mf += fs[i]; if (dl[i + 3] == 255) opaque++; }
        int px = dl.Length / 4;
        double drift = Math.Abs(md / Math.Max(mf, 1.0) - 1.0);
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: resolve path -- DLSS's resolved mean {md / px:F2} against FSR's {mf / px:F2} (off by {drift * 100.0:F2} %), {px - opaque} pixels without alpha 255"));
        check.Expect(opaque == px, $"resolve path: DLSS's frame resolves with alpha 255 everywhere ({px - opaque} pixels do not)");
        check.Expect(drift <= DlMeanHeld, FormattableString.Invariant($"resolve path: DLSS's resolved frame holds FSR's mean within 3 % ({drift * 100.0:F2} %)"));
        return true;
    }

    /// <summary>The still scene's 32 frames through DLSS (or FSR), the sky coverage and the resolve in one list a frame, as the
    /// frame records them; the last resolve read back, or null when refused (logged).</summary>
    private static byte[]? DlResolvedRun(VkBackend vk, ExtenderLog log, DlRig r, bool fsr)
    {
        int phases = Dlss.PhaseCount(r.Rw, r.Dw);
        byte[]? got = null;
        for (int n = 0; n < DlStill; n++)
        {
            PostChain.Jitter(n, r.Rw, r.Rh, phases, out float jx, out float jy);
            if (!DlDraw(vk, r, DlPan(n, 0f, 0f), jx * r.Rw / 2f, jy * r.Rh / 2f)) return null;
            var cl = new CommandList("golden dlss resolve", 1 << 14, log);
            PostChainVk.BeginFrame();
            if (fsr) cl.Upscale(Fsr.Command(r.Color, r.Depth, r.Vel, r.Exposure, r.Fsr, r.Rw, r.Rh, jx, jy, 16.6f, 0.1f, 100f, 1f, n == 0));
            else cl.Dlss(Dlss.Command(r.Color, r.Depth, r.Vel, r.Exposure, r.Out, r.Rw, r.Rh, jx, jy, 16.6f, n == 0));
            PostChainVk.SkyInput cover = PostStack.FsrSkyVk(vk, cl, r.Depth, r.Vel, r.Rw, r.Rh, r.Dw, r.Dh, n == 0, log);
            got = DlEncoded(vk, log, r, fsr ? r.Fsr : r.Out, cover, cl, alphaOne: !fsr);
            if (got == null) return null;
        }
        return got;
    }

    /// <summary>The live switch as a player makes it: 8 frames of DLSS, 8 of FSR, then DLSS again with the reset a resume
    /// takes, both contexts alive throughout. The resumed output is finite and holds the scene's mean within 3 %.</summary>
    private static bool DlSwitchSequence(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        float[] truth = DlTruth(r, DlPan(0, 0f, 0f));
        bool ran = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, 8, new DlFeed()) != null
                && DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 8, 16, new DlFeed(Fsr: true, ResetAt: 8)) != null;
        float[]? back = ran ? DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 16, 24, new DlFeed(ResetAt: 16), fresh: false) : null;
        check.Expect(back != null, "switch: a run of the DLSS, FSR, DLSS switch was refused (logged above)");
        if (back == null) return false;
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: switch -- DLSS resumed after FSR: MAE {DlMae(r, back, truth):F4}, mean off by {DlDrift(r, back, truth) * 100.0:F2} %"));
        check.Expect(DlFinite(back) && DlDrift(r, back, truth) <= DlMeanHeld, "switch: DLSS resumed after FSR is finite and holds the scene's mean within 3 %");
        return true;
    }

    /// <summary>The frame path's dispatch stage (2x + 1 per element) through its door, called in place; the golden-shader
    /// gate's census reaches it here with no device or rig.</summary>
    private static PipelineId DlMemoStage(VkBackend vk)
        => GoldCompute(vk, Version + "layout(local_size_x = 1) in;\n" + CaseBlocks(1, 1)
            + "void main() { uint i = gl_WorkGroupID.x; uOut[i * uint(CX_GOLD_OUT)] = uIn[i * uint(CX_GOLD_IN)] * 2.0 + 1.0; }\n", "golden dlss memo");

    /// <summary>The frame path around the evaluate, in one list: a compute dispatch and the resolve's draw, then the evaluate
    /// (NGX binds its own state), then the same dispatch and draw again. Both halves agree bit for bit with the oracle
    /// (2x + 1 per element) and with each other, and the resolve of DLSS's output writes alpha 255 everywhere.</summary>
    private static unsafe bool DlFramePath(VkBackend vk, Checker check, ExtenderLog log, DlRig r)
    {
        const int N = 256;
        string? ready = DlReadyHeld(vk, r, Dlss.Flags);
        check.Expect(ready == null, $"frame path: the feature is ready ({ready})");
        if (ready != null) return false;
        PipelineId pipe = DlMemoStage(vk);
        BufferId inb = vk.CreateBuffer(new BufferDesc(N * 4, BufferUse.Storage | BufferUse.CopyDst, MemoryKind.Device, "golden dlss memo in"));
        BufferId oa = vk.CreateBuffer(new BufferDesc(N * 4, BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device, "golden dlss memo a"));
        BufferId ob = vk.CreateBuffer(new BufferDesc(N * 4, BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device, "golden dlss memo b"));
        ImageId ib = PostImage(vk, Format.Rgba8, r.Dw, r.Dh, ImageUse.ColorTarget | ImageUse.CopySrc, "golden dlss path b");
        try
        {
            bool made = !pipe.IsNull && !inb.IsNull && !oa.IsNull && !ob.IsNull && !ib.IsNull;
            check.Expect(made, "frame path: the pipeline, buffers and image were made (logged above)");
            if (!made) return false;
            var input = new float[N];
            for (int i = 0; i < N; i++) input[i] = i * 0.25f - 7f;
            int* full = stackalloc int[4] { 0, 0, r.Dw, r.Dh };
            var sky = new PostChainVk.SkyInput(r.DepthD);
            var cl = new CommandList("golden dlss path", 1 << 16, log);
            PostChainVk.BeginFrame();
            cl.UpdateBuffer(inb, 0, MemoryMarshal.AsBytes(input.AsSpan()));
            cl.ZeroBuffer(oa);
            cl.ZeroBuffer(ob);
            Span<BufferBinding> sa = [new BufferBinding(SsboSlots.GoldenIn, inb), new BufferBinding(SsboSlots.GoldenOut, oa)];
            Span<BufferBinding> sb = [new BufferBinding(SsboSlots.GoldenIn, inb), new BufferBinding(SsboSlots.GoldenOut, ob)];
            cl.SetPipeline(pipe);
            cl.BindSet(0, new BindSet(default, sa, default, default));
            cl.Dispatch(N);
            bool drew = PostChainVk.Record(vk, cl, r.Out, sky, PostChainVk.GlowInput.None, r.Into, false, full, full, default, log, alphaOne: true);
            PostChain.Jitter(0, r.Rw, r.Rh, Dlss.PhaseCount(r.Rw, r.Dw), out float jx, out float jy);
            cl.Dlss(Dlss.Command(r.Color, r.Depth, r.Vel, r.Exposure, r.Out2, r.Rw, r.Rh, jx, jy, 16.6f, false));
            cl.SetPipeline(pipe);
            cl.BindSet(0, new BindSet(default, sb, default, default));
            cl.Dispatch(N);
            drew &= PostChainVk.Record(vk, cl, r.Out, sky, PostChainVk.GlowInput.None, ib, false, full, full, default, log, alphaOne: true);
            bool submitted = drew && vk.Submit(cl);
            check.Expect(submitted, "frame path: the list recorded and ran (logged above)");
            if (!submitted) return false;
            var a = new float[N];
            var b = new float[N];
            byte[]? pa = PostRead(vk, log, r.Into, r.Dw, r.Dh, 4, r.Rb), pb = PostRead(vk, log, ib, r.Dw, r.Dh, 4, r.Rb);
            bool read = vk.ReadBack(oa, MemoryMarshal.AsBytes(a.AsSpan())) && vk.ReadBack(ob, MemoryMarshal.AsBytes(b.AsSpan())) && pa != null && pb != null;
            check.Expect(read, "frame path: the readbacks were refused");
            if (!read) return false;
            int wrong = 0, differ = 0, alpha = 0;
            for (int i = 0; i < N; i++) if (a[i] != input[i] * 2f + 1f || b[i] != input[i] * 2f + 1f) wrong++;
            for (int i = 0; i < pa!.Length; i++)
            {
                if (pa[i] != pb![i]) differ++;
                if ((i & 3) == 3 && (pa[i] != 255 || pb[i] != 255)) alpha++;
            }
            log.Info($"GpuGolden.Dlss: frame path -- {wrong} of {N} dispatch values wrong, {differ} resolved bytes differ across the evaluate, {alpha} pixels without alpha 255");
            check.Expect(wrong == 0, $"frame path: the dispatch after the evaluate ran CX's own pipeline and set, as before it ({wrong} of {N} wrong)");
            check.Expect(differ == 0, $"frame path: the resolve's draw after the evaluate matches the one before it ({differ} bytes differ)");
            check.Expect(alpha == 0, $"frame path: the resolve of DLSS's output writes alpha 255 everywhere ({alpha} pixels do not)");
            return true;
        }
        finally
        {
            vk.Destroy(ib); vk.Destroy(ob); vk.Destroy(oa); vk.Destroy(inb); vk.Destroy(pipe);
        }
    }

    /// <summary>S8, the feature made again at another size through the settle, its first frame with the reset: finite, with the
    /// scene's mean held within 3 %. The rig it made comes back for the caller to free.</summary>
    private static bool DlNewSizeSequence(VkBackend vk, Checker check, ExtenderLog log, out DlRig? made)
    {
        const int Dw = 1024, Dh = 576;
        made = null;
        if (!vk.DlssOptimal(Dw, Dh, DlMode, out int rw, out int rh, out string none)) { check.Expect(false, $"S8: NGX gives {Dw}x{Dh} a size ({none})"); return false; }
        DlRig r = DlMakeRig(vk, rw, rh, Dw, Dh, "golden dlss s8");
        made = r;
        if (!DlRigReady(vk, check, log, r)) return false;
        float[]? got = DlRun(vk, log, r, n => DlPan(n, 0f, 0f), 0, 1, new DlFeed(), fresh: false);
        check.Expect(got != null, "S8: the first frame was refused (logged above)");
        if (got == null) return false;
        float[] truth = DlTruth(r, DlPan(0, 0f, 0f));
        log.Info(FormattableString.Invariant($"GpuGolden.Dlss: S8 {rw}x{rh} into {Dw}x{Dh}, first frame's mean off by {DlDrift(r, got, truth) * 100.0:F1} %"));
        check.Expect(DlFinite(got) && DlDrift(r, got, truth) <= DlMeanHeld, "S8: the re-made feature's first frame is finite and holds the mean within 3 %");
        return true;
    }
}
