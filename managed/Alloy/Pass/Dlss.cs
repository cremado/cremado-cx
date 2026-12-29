using System;
using System.Diagnostics;
using System.Numerics;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// NVIDIA DLSS Super Resolution on the Vulkan frame, a live alternative to FSR 3.1: <c>post.aa</c> picks it, the world renders
/// at NGX's optimal size for <c>post.dlssmode</c>, DLSS rebuilds it at the display size where FSR would, and everything after
/// the upscale is unchanged. A refusal hands the frame to FSR 3.1 at <c>post.scale</c>: for the session when NGX itself is
/// off, until the next <c>post.aa</c> or DLSS setting change when only a feature, an image or an evaluate failed.
/// </summary>
internal static partial class Dlss
{
    /// <summary>What DLSS holds across frames: the refusal and whether it is for good, a pending history reset, the
    /// full-window size NGX was last asked about with its answer (or that it has none for it), the last evaluate's time and
    /// camera, and what was said.</summary>
    [SessionState]
    private sealed class DlssState
    {
        public string? Refused;
        /// <summary><see cref="Refused"/> holds for the session (NGX itself, or the velocity pass, is off); otherwise the next
        /// <c>post.aa</c> or DLSS setting change tries again.</summary>
        public bool Lasting;
        public bool Reset = true;
        /// <summary>The area the last evaluate drew (<see cref="AreaClock.Epoch"/>); 0 before the first.</summary>
        public ulong Epoch;
        /// <summary>The camera of the last DLSS frame: eye and unit view direction, once there is one.</summary>
        public Vector3 Eye, Fwd;
        public bool HasCamera;
        public int Dw, Dh, Mode = -1, Rw, Rh;
        /// <summary>NGX offers no render size for the window's size in this mode: FSR draws at this size, no refusal.</summary>
        public bool Unsized;
        public (int, int, int) UnsizedSaid = (-1, -1, -1);
        public long LastEval;
        public (int, int, int, int) Said;
    }

    private static DlssState _s = new();

    /// <summary><c>post.dlssmode</c>'s values, NVIDIA's mode names.</summary>
    internal const string ModeQuality = "quality", ModeBalanced = "balanced", ModePerformance = "performance", ModeUltra = "ultra",
                          ModeDlaa = "dlaa";

    /// <summary><c>post.dlsspreset</c>'s values: <see cref="PresetAuto"/> pins NVIDIA's documented model per mode, K, J, L and M
    /// pin that model for every mode, and <see cref="PresetDefault"/> leaves the choice to NVIDIA's runtime.</summary>
    internal const string PresetAuto = "auto", PresetK = "k", PresetJ = "j", PresetL = "l", PresetM = "m", PresetDefault = "default";

    /// <summary>NGX's data folder in the user directory: it must be writable (Guide 3.19).</summary>
    internal const string DataFolder = "cx_ngx";

    /// <summary>The create flags (NVSDK_NGX_DLSS_Feature_Flags): linear HDR colour, render-size motion without the jitter
    /// in it, reversed depth, and DLSS's own exposure only when <c>post.dlssautoexp</c> asks.</summary>
    internal const int FlagIsHdr = 1, FlagMvLowRes = 2, FlagMvJittered = 4, FlagDepthInverted = 8, FlagAutoExposure = 64;

    /// <summary>The smallest output DLSS is asked about (Guide 5.3: at least 64x32, or creation may fail).</summary>
    internal const int MinOutputW = 64, MinOutputH = 32;

    /// <summary>The jitter sequence's floor: the guide asks for 16 phases at least and prefers 32 or more (Guide 2.2).</summary>
    internal const int MinPhases = 32;

    /// <summary>Milliseconds between two evaluates past which the next starts DLSS's history over: an alt-tab, a load hitch
    /// or a stall, where a teleport may have landed unseen (Guide 3.13).</summary>
    internal const double GapResetMs = 250;

    /// <summary>A camera jump that starts DLSS's history over (design 5.3): the eye moving more than this many metres, or the
    /// view turning more than this many degrees, in one frame (a cut to a cutscene camera, a teleport inside the area).</summary>
    internal const float JumpMetres = 2.5f, JumpDegrees = 30f;

    /// <summary>DLSS draws the world this frame: <c>post.aa</c> picks it, nothing refused it, and NGX offers a render size
    /// for the window's size in this mode.</summary>
    internal static bool On => Post.Aa.V == Post.AaDlss && _s.Refused == null && !_s.Unsized;

    /// <summary>The session's refusal, or null.</summary>
    internal static string? Refusal => _s.Refused;

    /// <summary>NVSDK_NGX_PerfQuality_Value for a <c>post.dlssmode</c> value.</summary>
    internal static int NgxMode(string mode) => mode switch
    {
        ModePerformance => 0, ModeQuality => 2, ModeUltra => 3, ModeDlaa => 5, _ => 1,
    };

    /// <summary>A mode's name as NVIDIA's settings show it.</summary>
    internal static string ModeName(string mode) => mode switch
    {
        ModeQuality => "Quality", ModePerformance => "Performance", ModeUltra => "Ultra Performance", ModeDlaa => "DLAA", _ => "Balanced",
    };

    /// <summary>The model <paramref name="preset"/> pins in <paramref name="mode"/>: auto is NVIDIA's documented choice, K for
    /// DLAA, Quality and Balanced, M for Performance, L for Ultra Performance (Guide 3.12).</summary>
    internal static string PresetIn(string mode, string preset) => preset != PresetAuto ? preset
        : mode switch { ModePerformance => PresetM, ModeUltra => PresetL, _ => PresetK };

    /// <summary>NVSDK_NGX_DLSS_Hint_Render_Preset for a pinned model: K, J, L, M, or 0 for the runtime's own.</summary>
    internal static uint NgxPreset(string preset) => preset switch
    {
        PresetJ => 10, PresetL => 12, PresetM => 13, PresetDefault => 0, _ => 11,
    };

    /// <summary>The model as a log line names it; constants, so the frame that asks allocates nothing.</summary>
    internal static string PresetName(string preset) => preset switch
    {
        PresetJ => "J", PresetL => "L", PresetM => "M", PresetDefault => "default", _ => "K",
    };

    /// <summary>The model auto pinned, as the ready line names it.</summary>
    private static string AutoName(string preset) => preset switch { PresetL => "L (auto)", PresetM => "M (auto)", _ => "K (auto)" };

    /// <summary>The create flags this frame asks for.</summary>
    internal static int Flags => FlagIsHdr | FlagMvLowRes | FlagDepthInverted | (Post.DlssAutoExp.V ? FlagAutoExposure : 0);

    /// <summary>At the top of a frame, before it sizes itself: with DLSS picked, NGX comes up once and gives the render size
    /// for this full-window <paramref name="dw"/> x <paramref name="dh"/> view in <c>post.dlssmode</c>, cached. Only loading,
    /// initialising, capabilities and extensions refuse DLSS for good; a size NGX does not offer hands that size to FSR.</summary>
    internal static void Prepare(int dw, int dh, ExtenderLog? log)
    {
        if (Post.Aa.V != Post.AaDlss || _s.Refused != null || log == null) return;
        if (!Renderer.OnVulkan || AlloyDevice.Vulkan(log) is not VkBackend vk) { Refuse("Alloy is not drawing on Vulkan", log); return; }
        if (vk.DlssEvalFailure is string failed) { Refuse(failed, log, lasting: false); return; }
        vk.DlssDrainLog();
        if (dw < MinOutputW || dh < MinOutputH || vk.FrameSize != (dw, dh)) return;
        int mode = NgxMode(Post.DlssMode.V);
        if (_s.Dw == dw && _s.Dh == dh && _s.Mode == mode) return;
        if (vk.DlssPrepare(EngineLink.ConfigPath(DataFolder)) is string no) { Refuse(no, log); return; }
        bool sized = vk.DlssOptimal(dw, dh, mode, out int rw, out int rh, out string none);
        (_s.Dw, _s.Dh, _s.Mode, _s.Rw, _s.Rh, _s.Unsized) = (dw, dh, mode, sized ? rw : 0, sized ? rh : 0, !sized);
        if (!sized && _s.UnsizedSaid != (dw, dh, mode))
        {
            _s.UnsizedSaid = (dw, dh, mode);
            log.Always($"PostStack: DLSS {ModeName(Post.DlssMode.V)} has no render size at {dw}x{dh} ({none}) -- FSR 3.1 draws at this size; DLSS stays picked");
        }
    }

    /// <summary>The render size of a <paramref name="dw"/> x <paramref name="dh"/> view under DLSS: NGX's own for the full
    /// window it was asked about (passed exactly, Guide 3.2.2), that ratio rounded for any other view, 1:1 before NGX answered.</summary>
    internal static (int W, int H) Extent(int dw, int dh)
    {
        DlssState s = _s;
        if (s.Dw == dw && s.Dh == dh && s.Mode == NgxMode(Post.DlssMode.V) && s.Rw > 0) return (s.Rw, s.Rh);
        float rx = s.Dw > 0 && s.Rw > 0 ? (float)s.Rw / s.Dw : 1f, ry = s.Dh > 0 && s.Rh > 0 ? (float)s.Rh / s.Dh : 1f;
        return (Math.Max((int)MathF.Round(dw * rx), 1), Math.Max((int)MathF.Round(dh * ry), 1));
    }

    /// <summary>The jitter sequence length for a <paramref name="rw"/>-wide frame on a <paramref name="dw"/>-wide display:
    /// NVIDIA's <c>ceil(8 x (dw / rw)^2)</c> (Guide 3.7.1.1), never under <see cref="MinPhases"/> (Guide 2.2).</summary>
    internal static int PhaseCount(int rw, int dw)
    {
        double r = dw / (double)Math.Max(rw, 1);
        return Math.Max((int)Math.Ceiling(8.0 * r * r - 1e-6), MinPhases);
    }

    /// <summary>The texture LOD bias under DLSS: FSR's own rule at DLSS's scale, <c>min(log2(render / display), 0)</c>, so DLSS
    /// changes only the scale, plus <c>post.dlssmip</c> (0 by default, -1 is NVIDIA's suggestion, Guide 3.5); 0 before NGX answered.</summary>
    internal static float LodBias(int rw, int dw) => rw <= 0 || dw <= 0 ? 0f : MathF.Min(MathF.Log2((float)rw / dw), 0f) + Post.DlssMip.V;

    /// <summary>The full-window render size and display NGX last answered for, zeros before it did or with no size offered.</summary>
    internal static (int Rw, int Rh, int Dw, int Dh) Known => _s.Rw > 0 ? (_s.Rw, _s.Rh, _s.Dw, _s.Dh) : (0, 0, 0, 0);

    /// <summary>Stand DLSS down: <paramref name="why"/>, the real cause, said once on cx.log and on the panel, and FSR 3.1 at
    /// <c>post.scale</c> draws from this frame on (TAA if FSR is refused too). <paramref name="lasting"/> holds it for the
    /// session; otherwise (a feature or an image refused, a failed evaluate) the next <c>post.aa</c> or DLSS setting change retries.</summary>
    internal static void Refuse(string why, ExtenderLog log, bool lasting = true)
    {
        if (_s.Refused != null) return;
        (_s.Refused, _s.Lasting) = (why, lasting);
        string fsr = Fsr.PanelLine().Length > 0 ? "FSR 3.1 is refused too, so TAA draws" : "FSR 3.1 draws";
        log.Always(lasting ? $"PostStack: DLSS is OFF for the session -- {why}. {fsr}."
                           : $"PostStack: DLSS stopped -- {why}. {fsr} until post.aa or a DLSS setting changes, which tries again.");
        Fsr.Revoke();
        TaaStage.Reset();
    }

    /// <summary>A DLSS setting or <c>post.aa</c> changed: the history starts over, and a refusal that was not for good is
    /// forgotten, so DLSS tries again from the next frame. An evaluate refused at the last present, which no frame has read yet,
    /// is forgotten too: kept, it would stop DLSS the moment it is picked again.</summary>
    internal static void Retry()
    {
        _s.Reset = true;
        if (_s.Lasting) return;
        _s.Refused = null;
        AlloyDevice.VulkanMade?.DlssRearm();
    }

    /// <summary>This DLSS frame's camera: a jump past <see cref="JumpMetres"/> or <see cref="JumpDegrees"/> since the last
    /// one starts the history over. DLSS only; FSR keeps its own resets.</summary>
    internal static void NoteCamera(Vector3 eye, in Matrix4x4 vpClean)
    {
        if (!Forward(vpClean, out Vector3 fwd)) return;
        DlssState s = _s;
        if (s.HasCamera && Jumped(s.Eye, s.Fwd, eye, fwd)) s.Reset = true;
        (s.Eye, s.Fwd, s.HasCamera) = (eye, fwd, true);
    }

    /// <summary>Has the camera jumped between two frames? Pure, for the self-check.</summary>
    internal static bool Jumped(Vector3 eye0, Vector3 fwd0, Vector3 eye1, Vector3 fwd1)
        => Vector3.DistanceSquared(eye0, eye1) > JumpMetres * JumpMetres
           || Vector3.Dot(fwd0, fwd1) < MathF.Cos(JumpDegrees * MathF.PI / 180f);

    /// <summary>The unit direction of the view's centre ray in world space, off the clean view-projection: two points on it,
    /// unprojected at depths every depth convention keeps finite. False for a matrix that will not invert.</summary>
    private static bool Forward(in Matrix4x4 vp, out Vector3 fwd)
    {
        fwd = default;
        if (!Matrix4x4.Invert(vp, out Matrix4x4 inv)) return false;
        Vector4 a = Vector4.Transform(new Vector4(0f, 0f, 0.25f, 1f), inv), b = Vector4.Transform(new Vector4(0f, 0f, 0.75f, 1f), inv);
        if (MathF.Abs(a.W) < 1e-12f || MathF.Abs(b.W) < 1e-12f) return false;
        Vector3 d = new Vector3(b.X, b.Y, b.Z) / b.W - new Vector3(a.X, a.Y, a.Z) / a.W;
        float len = d.Length();
        if (!float.IsFinite(len) || len < 1e-9f) return false;
        fwd = d / len;
        return true;
    }

    /// <summary>The <c>post</c> panel's DLSS line while DLSS is picked: what it draws, or why FSR draws. Empty otherwise.</summary>
    internal static string PanelLine()
    {
        if (Post.Aa.V != Post.AaDlss) return "";
        string fsr = Fsr.PanelLine().Length > 0 ? "TAA" : "FSR 3.1";
        if (_s.Refused != null)
            return _s.Lasting ? $"DLSS is off for this session: {_s.Refused}; {fsr} draws."
                              : $"DLSS stopped: {_s.Refused}; {fsr} draws. Change Anti-aliasing or a DLSS setting to retry.";
        if (_s.Unsized) return $"DLSS {ModeName(Post.DlssMode.V)} has no render size at {_s.Dw}x{_s.Dh}; {fsr} draws at this size.";
        string preset = PresetName(PresetIn(Post.DlssMode.V, Post.DlssPreset.V));
        return _s.Dw > 0 ? $"NVIDIA DLSS {ModeName(Post.DlssMode.V)}, preset {preset}, {_s.Rw}x{_s.Rh} into {_s.Dw}x{_s.Dh}."
                         : "NVIDIA DLSS is picked; it starts at the next world frame.";
    }

    /// <summary>The cx.log line naming an upscale from <paramref name="rw"/> x <paramref name="rh"/> to <paramref name="dw"/> x
    /// <paramref name="dh"/>.</summary>
    internal static string Line(int rw, int rh, int dw, int dh)
        => $"PostStack: NVIDIA DLSS upscales the world from {rw}x{rh} to {dw}x{dh} ({ModeName(Post.DlssMode.V)}, preset "
         + $"{PresetName(PresetIn(Post.DlssMode.V, Post.DlssPreset.V))})";

    /// <summary>Say the upscale once per size.</summary>
    internal static void Note(int rw, int rh, int dw, int dh, ExtenderLog log)
    {
        if (_s.Said == (rw, rh, dw, dh)) return;
        _s.Said = (rw, rh, dw, dh);
        log.Always(Line(rw, rh, dw, dh));
    }

    /// <summary>True once in each area and once after a camera cut, a new anti-aliaser or a DLSS knob change, or when the last
    /// evaluate is more than <see cref="GapResetMs"/> old: the next evaluate starts DLSS's history over.</summary>
    internal static bool TakeReset()
    {
        long now = Stopwatch.GetTimestamp();
        bool gap = _s.LastEval != 0 && (now - _s.LastEval) * 1000.0 / Stopwatch.Frequency > GapResetMs;
        bool r = _s.Reset || gap || _s.Epoch != AreaClock.Epoch;
        _s.Reset = false;
        _s.LastEval = now;
        _s.Epoch = AreaClock.Epoch;
        return r;
    }

    /// <summary>World edge, a camera cut, or a DLSS knob change: the next evaluate starts DLSS's history over.</summary>
    internal static void Revoke() => _s.Reset = true;

    /// <summary>Context loss: the session's refusal, history and NGX's answers start over with the new device.</summary>
    internal static void Forget() => _s = new DlssState();

    /// <summary>One evaluate in NGX's terms from Alloy's, the numbers FSR gets: a jitter of j NDC is the image's shift, j x size
    /// / 2 render pixels with no flip (Guide 3.7.3), and the velocity target (render pixels, <c>prev - cur</c>) is DLSS's motion
    /// at scale 1 (Guide 3.6.1, 3.6.3). Measured on the 4090 by GpuGolden.Dlss's probe, which gates them. The exposure image
    /// goes only when DLSS does not measure its own.</summary>
    internal static DlssCmd Command(ImageId color, ImageId depth, ImageId motion, ImageId exposure, ImageId output,
                                    int rw, int rh, float jitterNdcX, float jitterNdcY, float frameMs, bool reset)
        => new(color, depth, motion, Post.DlssAutoExp.V ? default : exposure, output, jitterNdcX * rw * 0.5f, jitterNdcY * rh * 0.5f,
               1f, 1f, rw, rh, frameMs, reset);

    /// <summary>Is DLSS ready for this frame's <paramref name="rw"/> x <paramref name="rh"/> into <paramref name="dw"/> x
    /// <paramref name="dh"/> with the knobs as they stand? Null when it is; <see cref="VkBackend.Settling"/> or a refusal reason otherwise.</summary>
    internal static string? Ready(VkBackend vk, int rw, int rh, int dw, int dh)
    {
        string mode = Post.DlssMode.V, preset = PresetIn(mode, Post.DlssPreset.V);
        return vk.DlssReady(NgxMode(mode), NgxPreset(preset), Flags, rw, rh, dw, dh, ModeName(mode),
                            Post.DlssPreset.V == PresetAuto ? AutoName(preset) : PresetName(preset));
    }

    /// <summary>A fixture standing in for NGX's answer, for the self-checks: <paramref name="dw"/> x <paramref name="dh"/> in
    /// <paramref name="mode"/> renders at <paramref name="rw"/> x <paramref name="rh"/> (0 for no size). Returns what it replaced.</summary>
    private static DlssState Fixture(int dw, int dh, string mode, int rw, int rh, string? refused = null, bool lasting = true)
    {
        DlssState keep = _s;
        _s = new DlssState { Dw = dw, Dh = dh, Mode = NgxMode(mode), Rw = rw, Rh = rh, Unsized = dw > 0 && rw == 0, Refused = refused,
                             Lasting = refused != null && lasting, Reset = false, Epoch = AreaClock.Epoch };
        return keep;
    }
}
