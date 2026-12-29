using System;
using System.Diagnostics;
using System.Numerics;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// NVIDIA DLSS's off-device checks, every boot: who draws, the sizes, jitter and flags NGX is given, its extension lists and
/// the reset triggers. Oracles: NVIDIA's header values, the probe's NGX answer on this PC (Balanced at 3838x2062 renders
/// 2226x1196), and numbers worked by hand beside each check. Every check only logs: nothing here can stop the boot.
/// </summary>
internal static partial class Dlss
{
    /// <summary>The probe's NGX answer: Balanced at 3838x2062 renders at 2226x1196.</summary>
    private const int ProbeDw = 3838, ProbeDh = 2062, ProbeRw = 2226, ProbeRh = 1196;

    /// <summary>Off-device: the checks above, with every knob and state they move put back.</summary>
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "Dlss.SelfCheck");
        string aa = Post.Aa.V, mode = Post.DlssMode.V, preset = Post.DlssPreset.V;
        float scale = Post.Scale.V, mip = Post.DlssMip.V;
        bool autoExp = Post.DlssAutoExp.V;
        DlssState keep = _s;
        try
        {
            Post.DlssMode.V = ModeBalanced; Post.DlssPreset.V = PresetAuto; Post.DlssMip.V = 0f; Post.DlssAutoExp.V = false;
            DefaultsCheck(check);
            GatesCheck(check);
            SizesCheck(check);
            SkyPixelCheck(check);
            TermsCheck(check);
            PlanCheck(check);
            ResetsCheck(check);
            RetryCheck(check);
            JumpCheck(check);
        }
        catch (Exception e) { check.Expect(false, $"the checks threw: {e.Message}"); }
        finally
        {
            _s = keep;
            Post.Aa.V = aa; Post.DlssMode.V = mode; Post.DlssPreset.V = preset; Post.Scale.V = scale; Post.DlssMip.V = mip;
            Post.DlssAutoExp.V = autoExp;
        }
        log.Info(check.Ok ? "Dlss.SelfCheck: passed" : "Dlss.SelfCheck: FAILED");
    }

    /// <summary><paramref name="run"/> as a DLSS frame of these sizes finds the settings: DLSS picked in <paramref name="mode"/>,
    /// NGX's answer standing as <paramref name="rw"/> x <paramref name="rh"/> into <paramref name="dw"/> x <paramref name="dh"/>, and
    /// post.dlssskypx at <paramref name="skyPx"/>. All of it is back when it returns. For the GPU goldens.</summary>
    internal static T Standing<T>(string mode, int rw, int rh, int dw, int dh, float skyPx, Func<T> run)
    {
        (string aa, string was, float px) = (Post.Aa.V, Post.DlssMode.V, Post.DlssSkyPx.V);
        DlssState keep = _s;
        try
        {
            Post.Aa.V = Post.AaDlss; Post.DlssMode.V = mode; Post.DlssSkyPx.V = skyPx;
            Fixture(dw, dh, mode, rw, rh);
            return run();
        }
        finally
        {
            Post.Aa.V = aa; Post.DlssMode.V = was; Post.DlssSkyPx.V = px;
            _s = keep;
        }
    }

    /// <summary>FSR 3.1 stays the default; DLSS's own knobs default to NVIDIA's choices and FSR's bias rule.</summary>
    private static void DefaultsCheck(Checker check)
    {
        check.Expect(Post.Aa.Default == "fsr" && Post.Aa.TryParse("dlss", out string v) && v == "dlss",
            "post.aa defaults to FSR 3.1 and takes dlss");
        check.Expect(Post.DlssMode.Default == "balanced" && Post.DlssPreset.Default == "auto" && Post.DlssMip.Default == 0f
                     && Post.DlssAutoExp.Default && Post.DlssExt.Default,
            "DLSS defaults: Balanced, NVIDIA's model per mode, FSR's mip rule, DLSS's own exposure (GpuGolden.Dlss S6), the extensions on");
        check.Expect(Post.DlssMip.Min == -1f && Post.DlssMip.Max == 0f, "post.dlssmip spans -1 to 0, NVIDIA's range");
        // only a DLSS frame's camera stage gets the dome (cx_alloy::motion's tests; GpuGolden.SkyMotion draws both arms)
        check.Expect(Post.DlssSkyMv.Default && Post.Fold.Default, "DLSS's sky moves on its dome, and the fold draws, by default");
    }

    /// <summary>Who draws: DLSS on, DLSS refused (FSR at post.scale), no size at this window (FSR, no refusal), and the
    /// other choices.</summary>
    private static void GatesCheck(Checker check)
    {
        Post.Aa.V = Post.AaDlss; Post.Scale.V = 0.7f;
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
        check.Expect(On && !Fsr.Picked && !Fsr.On && !PostChain.TaaOn, "D1: DLSS picked and ready, DLSS draws, not FSR and not TAA");
        check.Expect(PostChain.Upscaling && PostChain.Jittered, "D1: ...as an upscaler, so the projection jitters");
        check.Expect(!Post.Scale.ShowIf!() && Post.DlssMode.ShowIf!(), "D1: the panel shows the DLSS mode, not the render scale");
        string panel = PanelLine();
        check.Expect(panel == "NVIDIA DLSS Balanced, preset K, 2226x1196 into 3838x2062.", $"D1: the panel says what draws (got \"{panel}\")");

        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh, "the self-check stands DLSS down");
        check.Expect(!On && Fsr.Picked && Fsr.On && !PostChain.TaaOn, "D2: DLSS refused, FSR 3.1 draws instead, and TAA does not");
        (int w, int h) = PostChain.RenderExtent(ProbeDw, ProbeDh);
        // 0.7 x 3838 = 2686.6 and 0.7 x 2062 = 1443.4, as the FSR context's "up to 2687x1443"
        check.Expect(w == 2687 && h == 1443, $"D2: ...at post.scale 0.7, 2687x1443 (got {w}x{h})");
        check.Expect(MathF.Abs(PostChain.LodBias + 0.5146f) < 0.001f, $"D2: ...with FSR's mip bias log2(0.7) = -0.515 (got {PostChain.LodBias:F4})");
        panel = PanelLine();
        check.Expect(panel.StartsWith("DLSS is off for this session: the self-check stands DLSS down; FSR 3.1 draws", StringComparison.Ordinal),
            $"D2: the panel says why DLSS is off and that FSR draws (got \"{panel}\")");

        Fixture(ProbeDw, ProbeDh, ModeUltra, 0, 0);
        Post.DlssMode.V = ModeUltra;
        check.Expect(!On && Refusal == null && Fsr.On, "D3: a mode NGX offers no size for at this window: FSR draws, and DLSS is not refused");
        panel = PanelLine();
        check.Expect(panel.Contains("has no render size at 3838x2062", StringComparison.Ordinal), $"D3: ...and the panel says so (got \"{panel}\")");
        Post.DlssMode.V = ModeBalanced;

        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
        Post.Aa.V = Post.AaFsr;
        check.Expect(!On && Fsr.On && PanelLine().Length == 0, "D3: FSR 3.1 picked, DLSS is not on and says nothing");
        Post.Aa.V = Post.AaSmaa;
        check.Expect(!On && !Fsr.On && !PostChain.Upscaling, "D3: SMAA picked, no upscaler draws");
    }

    /// <summary>The render size, the jitter sequence and the mip bias under DLSS.</summary>
    private static void SizesCheck(Checker check)
    {
        Post.Aa.V = Post.AaDlss;
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
        (int w, int h) = PostChain.RenderExtent(ProbeDw, ProbeDh);
        check.Expect(w == 2226 && h == 1196, $"D4: Balanced at 3838x2062 renders NGX's 2226x1196, passed exactly (got {w}x{h})");
        (w, h) = Extent(1000, 500);
        // 1000 x 2226 / 3838 = 579.99 and 500 x 1196 / 2062 = 290.01
        check.Expect(w == 580 && h == 290, $"D4: a smaller view takes the same ratio, 580x290 for 1000x500 (got {w}x{h})");
        int phases = PostChain.JitterPhases(ProbeDw);
        // 8 x (3838 / 2226)^2 = 23.78, rounded up to 24, then the guide's floor of 32
        check.Expect(phases == 32, $"D5: the jitter repeats after 32 frames at Balanced (got {phases})");
        check.Expect(PhaseCount(1279, 3838) == 73 && PhaseCount(3838, 3838) == 32,
            $"D5: ...73 at Ultra Performance, 8 x (3838 / 1279)^2 = 72.04 rounded up, and the floor of 32 for DLAA (got {PhaseCount(1279, 3838)}, {PhaseCount(3838, 3838)})");
        // log2(2226 / 3838) = -0.78588: FSR's rule at DLSS's scale
        check.Expect(MathF.Abs(PostChain.LodBias + 0.7859f) < 0.001f, $"D6: textures sample with FSR's rule at DLSS's scale, -0.786 at Balanced (got {PostChain.LodBias:F4})");
        Post.DlssMip.V = -1f;
        check.Expect(MathF.Abs(PostChain.LodBias + 1.7859f) < 0.001f, $"D6: ...and NVIDIA's -1.786 with post.dlssmip -1 (got {PostChain.LodBias:F4})");
        Post.DlssMip.V = 0f;
        check.Expect(LodBias(3838, 3838) == 0f, $"D6: DLAA renders at full size and biases nothing (got {LodBias(3838, 3838)})");
        Fixture(0, 0, ModeBalanced, 0, 0);
        (w, h) = PostChain.RenderExtent(ProbeDw, ProbeDh);
        check.Expect(w == 3838 && h == 2062 && PostChain.LodBias == 0f, $"D7: before NGX answered the frame renders 1:1, no bias (got {w}x{h}, {PostChain.LodBias:F3})");
    }

    /// <summary>post.dlssskypx: the hosted sky's pixel per mode at 3838x2062, worked by hand from NGX's sizes there.
    /// z is the frame's texture bias. Exactly (1, 1, 0) under FSR, TAA, SMAA and off, at 0, at DLAA with no extra bias,
    /// and before NGX answered.</summary>
    private static void SkyPixelCheck(Checker check)
    {
        // NGX's sizes at 3838x2062: Quality 2559x1375, Balanced 2226x1196, Performance 1919x1031, Ultra Performance 1279x687,
        // DLAA 3838x2062. At the default 1.72: Balanced 1.72 x 2226 / 3838 = 0.99758 and 1.72 x 1196 / 2062 = 0.99763,
        // Performance 0.86 on both axes, Ultra 0.57319 and 0.57306, Quality and DLAA clamped at 1; at 1, Ultra 0.33325 and 0.33317.
        float px = Post.DlssSkyPx.V;
        try
        {
            check.Expect(Post.DlssSkyPx.Default == 1.72f && Post.DlssSkyPx.Min == 0f && Post.DlssSkyPx.Max == 3f,
                "D10: post.dlssskypx spans 0 to 3 and defaults to 1.72, DLSS Balanced's render pixel in display pixels");
            Post.DlssSkyPx.V = 1.72f;
            Post.Aa.V = Post.AaDlss;
            Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
            Vector3 b = PostChain.SkyPixel;
            check.Expect(Near(b.X, 0.99758f) && Near(b.Y, 0.99763f) && b.Z == PostChain.LodBias && MathF.Abs(b.Z + 0.78590f) < 1e-4f,
                $"D10: Balanced keeps its look, 0.99758 x 0.99763 render pixels, with DLSS's texture bias log2(2226 / 3838) = -0.786 (got {b})");
            var k = (Rw: 1919, Rh: 1031, Dw: ProbeDw, Dh: ProbeDh);
            Vector3 perf = PostChain.SkyPixelFor(1.72f, k, -1f);
            Vector3 ultra = PostChain.SkyPixelFor(1.72f, (1279, 687, ProbeDw, ProbeDh), -1.585f);
            Vector3 native = PostChain.SkyPixelFor(1f, (1279, 687, ProbeDw, ProbeDh), -1.585f);
            Vector3 quality = PostChain.SkyPixelFor(1.72f, (2559, 1375, ProbeDw, ProbeDh), -0.585f);
            check.Expect(Near(perf.X, 0.86f) && Near(perf.Y, 0.86f) && perf.Z == -1f, $"D10: Performance takes 0.86 render pixels on both axes (got {perf})");
            check.Expect(Near(ultra.X, 0.57319f) && Near(ultra.Y, 0.57306f) && ultra.Z == -1.585f,
                $"D10: Ultra Performance takes 0.57319 x 0.57306, Balanced's look (got {ultra})");
            check.Expect(Near(native.X, 0.33325f) && Near(native.Y, 0.33317f), $"D10: at 1 Ultra Performance draws native 4K's size (got {native})");
            check.Expect(quality.X == 1f && quality.Y == 1f && quality.Z == -0.585f, $"D10: Quality never enlarges past its render pixel (got {quality})");
            Fixture(ProbeDw, ProbeDh, ModeDlaa, ProbeDw, ProbeDh);
            check.Expect(PostChain.SkyPixel == PostChain.SkyPixelNone, $"D10: DLAA with no extra bias hands the sky (1, 1, 0) (got {PostChain.SkyPixel})");
            Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
            Post.DlssSkyPx.V = PostChain.SkyPixelOff;
            check.Expect(PostChain.SkyPixel == PostChain.SkyPixelNone
                         && PostChain.SkyPixelFor(0f, k, -1f) == PostChain.SkyPixelNone
                         && PostChain.SkyPixelFor(0f, (1279, 687, ProbeDw, ProbeDh), -1.585f) == PostChain.SkyPixelNone,
                         "D10: 0 is off: Balanced, Performance and Ultra Performance hand the sky (1, 1, 0), the plain program, unbiased");
            check.Expect(PostChain.SkyPixelFor(0.5f, (1279, 687, ProbeDw, ProbeDh), -1.585f) == native
                         && PostChain.SkyPixelFor(0.01f, k, -1f) == PostChain.SkyPixelFor(1f, k, -1f),
                         "D10: a sky pixel finer than a display pixel counts as one (c7)");
            Post.DlssSkyPx.V = 1.72f;
            foreach (string aa in (ReadOnlySpan<string>)[Post.AaFsr, Post.AaSmaa, Post.AaOff])
            {
                Post.Aa.V = aa;
                check.Expect(PostChain.SkyPixel == PostChain.SkyPixelNone, $"D10: {aa} frames hand the sky exactly (1, 1, 0) (got {PostChain.SkyPixel})");
            }
            Post.Aa.V = Post.AaFsr;
            Post.Scale.V = 1.5f;
            check.Expect(PostChain.SkyPixel == PostChain.SkyPixelNone, "D10: FSR picked above scale 1, where TAA draws, hands the sky (1, 1, 0)");
            Post.Scale.V = 0.7f;
            Post.Aa.V = Post.AaDlss;
            Fixture(0, 0, ModeBalanced, 0, 0);
            check.Expect(PostChain.SkyPixel == PostChain.SkyPixelNone, "D10: before NGX answered, (1, 1, 0)");
        }
        finally { Post.DlssSkyPx.V = px; }

        static bool Near(float a, float b) => MathF.Abs(a - b) < 2e-5f;
    }

    /// <summary>What an evaluate and a feature are given: jitter, motion scale, exposure, flags, modes and models.</summary>
    private static void TermsCheck(Checker check)
    {
        var img = new ImageId(1);
        var exposure = new ImageId(2);
        DlssCmd c = Command(img, img, img, exposure, img, ProbeRw, ProbeRh, 1f / ProbeRw, -1f / ProbeRh, 16.7f, true);
        check.Expect(MathF.Abs(c.JitterX - 0.5f) < 1e-5f && MathF.Abs(c.JitterY + 0.5f) < 1e-5f,
            $"D8: an NDC offset of one render pixel's width maps to 0.5 px, FSR's number, with no flip (got {c.JitterX}, {c.JitterY})");
        check.Expect(c.MvScaleX == 1f && c.MvScaleY == 1f && c.RenderW == 2226 && c.RenderH == 1196 && c.Reset,
            "D8: motion at scale 1 in render pixels, the render size passed exactly, the reset carried");
        check.Expect(c.Exposure == exposure, "D9: the exposure texture goes to DLSS");
        check.Expect(Flags == 11, $"D9: create flags IsHDR | MVLowRes | DepthInverted = 1 + 2 + 8, never MVJittered (got {Flags})");
        Post.DlssAutoExp.V = true;
        c = Command(img, img, img, exposure, img, ProbeRw, ProbeRh, 0f, 0f, 16.7f, false);
        check.Expect(c.Exposure.IsNull && Flags == 75, $"D9: post.dlssautoexp sends no exposure texture and adds AutoExposure, 64 (got {Flags})");
        Post.DlssAutoExp.V = false;
        // NVSDK_NGX_PerfQuality_Value: MaxPerf 0, Balanced 1, MaxQuality 2, UltraPerformance 3, UltraQuality 4, DLAA 5
        check.Expect(NgxMode("performance") == 0 && NgxMode("balanced") == 1 && NgxMode("quality") == 2 && NgxMode("ultra") == 3
                     && NgxMode("dlaa") == 5, "D10: each mode is NVIDIA's PerfQuality value");
        // NVSDK_NGX_DLSS_Hint_Render_Preset: J 10, K 11, L 12, M 13, Default 0
        check.Expect(NgxPreset("k") == 11 && NgxPreset("j") == 10 && NgxPreset("l") == 12 && NgxPreset("m") == 13 && NgxPreset("default") == 0,
            "D10: each model is NVIDIA's hint value");
        check.Expect(PresetIn("balanced", "auto") == "k" && PresetIn("quality", "auto") == "k" && PresetIn("dlaa", "auto") == "k"
                     && PresetIn("performance", "auto") == "m" && PresetIn("ultra", "auto") == "l" && PresetIn("performance", "k") == "k",
            "D10: auto pins NVIDIA's documented model per mode (K, K, K, M, L); a named model pins itself everywhere");
    }

    /// <summary>What NGX asks against what the device was made with. Which devices take its extensions is Rust's rule, tested
    /// there (<c>cx_vk::device::open::ngx_why</c>).</summary>
    private static void PlanCheck(Checker check)
    {
        string[] on = ["VK_KHR_swapchain", "VK_NVX_binary_import", "VK_NVX_image_view_handle"];
        check.Expect(VkBackend.MissingExt("VK_NVX_binary_import\nVK_NVX_image_view_handle\n", on) == null, "D12: NGX asking for what was enabled passes");
        check.Expect(VkBackend.MissingExt("VK_NVX_binary_import\nVK_KHR_push_descriptor", on) == "VK_KHR_push_descriptor",
            "D12: NGX asking for one more names it");
        check.Expect(VkBackend.NgxOk(1) && !VkBackend.NgxOk(0xBAD00011) && VkBackend.NgxName(0xBAD0000C).Contains("OutOfDate", StringComparison.Ordinal),
            "D13: NGX results read as NVIDIA's header names them (1 succeeds, 0xBAD0000C is FAIL_OutOfDate)");
    }

    /// <summary>The triggers that start DLSS's history over each reach <see cref="TakeReset"/>.</summary>
    private static void ResetsCheck(Checker check)
    {
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
        _s.LastEval = Stopwatch.GetTimestamp();
        check.Expect(!TakeReset(), "D14: a settled history evaluated a moment ago takes no reset");
        AlloyRenderer.CameraCut();
        check.Expect(TakeReset() && !TakeReset(), "D14: a camera cut resets DLSS once");
        PassRegistry.Global.Find("dlss")?.Revoke?.Invoke();
        check.Expect(TakeReset(), "D14: the world edge (the pass registry's revoke) resets DLSS");
        // 300 ms ago, past the 250 ms gap
        _s.LastEval = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 3 / 10;
        check.Expect(TakeReset(), "D14: an evaluate 300 ms after the last one starts the history over");
        _s.Reset = false;
        PassRegistry.Global.Find("dlss")?.ContextLost?.Invoke();
        check.Expect(_s.Refused == null && _s.Dw == 0 && TakeReset(), "D14: context loss forgets NGX's answers and resets");
    }

    /// <summary>A refusal that is not for good (a feature, an image or an evaluate) waits for a setting change, says so, and
    /// a change brings DLSS back; one for good (NGX itself) survives the change.</summary>
    private static void RetryCheck(Checker check)
    {
        Post.Aa.V = Post.AaDlss;
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh, "creating its feature returned FAIL_OutOfGPUMemory", lasting: false);
        string panel = PanelLine();
        check.Expect(!On && Fsr.On && panel.StartsWith("DLSS stopped: creating its feature returned FAIL_OutOfGPUMemory; FSR 3.1 draws.", StringComparison.Ordinal),
            $"D15: a feature NGX could not make stops DLSS, FSR draws, and the panel names the cause (got \"{panel}\")");
        Retry();
        check.Expect(On && Refusal == null && TakeReset(), "D15: a DLSS setting or post.aa change brings DLSS back, history reset");
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh, "NGX says DLSS SR cannot run here");
        Retry();
        check.Expect(!On && Refusal == "NGX says DLSS SR cannot run here", "D15: a refusal for good survives a setting change");
    }

    /// <summary>The camera-jump reset (design 5.3): over 2.5 m or 30 degrees in one frame starts DLSS's history over, a step
    /// under either does not. Worked by hand: 2.4 and 2.6 m along x, the view turned 29 and 31 degrees about y.</summary>
    private static void JumpCheck(Checker check)
    {
        Vector3 fwd = new(0f, 0f, -1f);
        Vector3 Turned(float deg) => new(-MathF.Sin(deg * MathF.PI / 180f), 0f, -MathF.Cos(deg * MathF.PI / 180f));
        check.Expect(!Jumped(Vector3.Zero, fwd, new Vector3(2.4f, 0f, 0f), fwd) && Jumped(Vector3.Zero, fwd, new Vector3(2.6f, 0f, 0f), fwd),
            "D16: the eye moving 2.6 m in a frame is a jump, 2.4 m is not");
        check.Expect(!Jumped(Vector3.Zero, fwd, Vector3.Zero, Turned(29f)) && Jumped(Vector3.Zero, fwd, Vector3.Zero, Turned(31f)),
            "D16: the view turning 31 degrees in a frame is a jump, 29 is not");
        Fixture(ProbeDw, ProbeDh, ModeBalanced, ProbeRw, ProbeRh);
        _s.LastEval = Stopwatch.GetTimestamp();
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1.86f, 0.1f, 100f);
        Matrix4x4 VpAt(Vector3 eye, Vector3 ahead) => Matrix4x4.CreateLookAt(eye, eye + ahead, Vector3.UnitY) * proj;
        NoteCamera(Vector3.Zero, VpAt(Vector3.Zero, fwd));
        NoteCamera(new Vector3(1f, 0f, 0f), VpAt(new Vector3(1f, 0f, 0f), Turned(10f)));
        check.Expect(!TakeReset(), "D16: a 1 m step and a 10 degree turn through the camera's matrices keep DLSS's history");
        NoteCamera(new Vector3(1f, 0f, 0f), VpAt(new Vector3(1f, 0f, 0f), Turned(50f)));
        check.Expect(TakeReset(), "D16: a 40 degree turn through the camera's matrices starts DLSS's history over");
        NoteCamera(new Vector3(5f, 0f, 0f), VpAt(new Vector3(5f, 0f, 0f), Turned(50f)));
        check.Expect(TakeReset(), "D16: a 4 m jump through the camera's matrices starts DLSS's history over");
    }
}
