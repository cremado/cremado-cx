using System;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// NVIDIA DLSS on the device, against an analytic scene: band-limited noise and a slanted edge, drawn on the CPU at NGX's
/// Balanced render size for a 1280x688 output (a 4K window's aspect) with Alloy's jitter and velocity conventions. Oracle: the same
/// scene supersampled 4x4 per display pixel. Each sequence's correct run must beat its wrong-convention control by 2x;
/// FSR on the same frames is logged beside it as information, never a bar.
/// </summary>
internal static partial class GpuGolden
{
    private const int DlDw = 1280, DlDh = 688, DlBorder = 24, DlSuper = 4, DlMode = 1;
    private const uint DlPresetK = 11;
    private const float DlBack = 0.25f, DlNear = 0.6f;

    /// <summary>The edge chart: a band where a step from 0.08 to 0.92 runs 5 degrees off the vertical through (1040, 344).</summary>
    private const int DlEdgeX0 = 880, DlEdgeX1 = 1200, DlEdgeY0 = 80, DlEdgeY1 = 608;
    private const float DlEdgeLo = 0.08f, DlEdgeHi = 0.92f, DlEdgeCx = 1040f, DlEdgeCy = 344f, DlEdgeTan = 0.0874887f;

    /// <summary>The dark ramp the exposure sequence grades: 0.001 to 0.02 linear across x 100..1180, rows 624..660.</summary>
    private const int DlRampX0 = 100, DlRampX1 = 1180, DlRampY0 = 624, DlRampY1 = 660;

    /// <summary>One DLSS rig: the render and display sizes, the images an evaluate reads and writes, a display-size depth and
    /// an 8-bit image for CX's resolve, and a readback buffer.</summary>
    private sealed class DlRig
    {
        public int Rw, Rh, Dw, Dh;
        public ImageId Color, Depth, Vel, Exposure, Out, Out2, Fsr, DepthD, Into;
        public BufferId Rb;

        public bool Made => !Color.IsNull && !Depth.IsNull && !Vel.IsNull && !Exposure.IsNull && !Out.IsNull && !Out2.IsNull
                            && !Fsr.IsNull && !DepthD.IsNull && !Into.IsNull && !Rb.IsNull;
    }

    /// <summary>One Rgba16F texel, as the rig's colour target and the upscalers' outputs hold it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DlRgba16(Half R, Half G, Half B, Half A)
    {
        /// <summary>Grey <paramref name="v"/> in the three colour channels, alpha one.</summary>
        public static DlRgba16 Grey(Half v) => new(v, v, v, (Half)1f);
    }

    /// <summary>One Rg16F texel of the rig's render-pixel motion.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DlMotion16(Half X, Half Y);

    /// <summary>A frame of the scene: its colour and depth at a display point, and its motion there in display pixels
    /// (where the point was last frame, minus where it is now).</summary>
    private delegate (float C, float D, float Mx, float My) DlFrame(float x, float y);

    /// <summary>A hashed lattice value in 0..1.</summary>
    private static float DlHash(int x, int y, int seed)
    {
        uint h = unchecked((uint)(x * 374761393 + y * 668265263 + seed * 1442695041));
        h = unchecked((h ^ (h >> 13)) * 1274126177u);
        h ^= h >> 16;
        return (h % 16777216u) / 16777216f;
    }

    /// <summary>Value noise in 0..1 with a quintic blend, so it is smooth to the second derivative: band-limited content.</summary>
    private static float DlNoise(float x, float y, int seed)
    {
        int xi = (int)MathF.Floor(x), yi = (int)MathF.Floor(y);
        float fx = x - xi, fy = y - yi;
        float u = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f), v = fy * fy * fy * (fy * (fy * 6f - 15f) + 10f);
        float a = DlHash(xi, yi, seed), b = DlHash(xi + 1, yi, seed), c = DlHash(xi, yi + 1, seed), d = DlHash(xi + 1, yi + 1, seed);
        return (a + (b - a) * u) * (1f - v) + (c + (d - c) * u) * v;
    }

    /// <summary>The still scene at a display point: two octaves of noise (11 and 4.5 pixel lattices) and the edge chart.</summary>
    private static float DlScene(float x, float y, int seed)
    {
        if (x >= DlEdgeX0 && x < DlEdgeX1 && y >= DlEdgeY0 && y < DlEdgeY1)
            return (x - DlEdgeCx) - (y - DlEdgeCy) * DlEdgeTan < 0f ? DlEdgeLo : DlEdgeHi;
        float n = 0.65f * DlNoise(x / 11f, y / 11f, seed) + 0.35f * DlNoise(x / 4.5f, y / 4.5f, seed + 7);
        return 0.12f + 0.76f * n;
    }

    /// <summary>The dark ramp's value at a scene point, -1 outside its band.</summary>
    private static float DlRamp(float x, float y)
        => x >= DlRampX0 && x < DlRampX1 && y >= DlRampY0 && y < DlRampY1 ? 0.001f + 0.019f * (x - DlRampX0) / (DlRampX1 - DlRampX0) : -1f;

    /// <summary>A panning frame: the still scene (and the dark ramp, when asked) shifted by <paramref name="n"/> x
    /// (<paramref name="vx"/>, <paramref name="vy"/>) display pixels, so every point was (vx, vy) further on last frame; the
    /// scene scaled by <paramref name="gain"/>.</summary>
    private static DlFrame DlPan(int n, float vx, float vy, int seed = 1, float gain = 1f, bool ramp = false)
        => (x, y) =>
        {
            float r = ramp ? DlRamp(x + n * vx, y + n * vy) : -1f;
            float c = r >= 0f ? r : DlScene(x + n * vx, y + n * vy, seed) * gain;
            return (c, DlBack, vx, vy);
        };

    /// <summary>A bright square (<paramref name="value"/>, 40 pixels) moving 6 display pixels a frame to the right over the still
    /// scene, nearer than it; only the square moves. <paramref name="gain"/> scales the background.</summary>
    private static DlFrame DlSquare(int n, float value, float gain = 1f)
        => (x, y) =>
        {
            float sx = 300f + 6f * n;
            bool inSquare = x >= sx && x < sx + 40f && y >= 300f && y < 340f;
            return inSquare ? (value, DlNear, -6f, 0f) : (DlScene(x, y, 1) * gain, DlBack, 0f, 0f);
        };

    /// <summary>The colour, depth and render-pixel motion of <paramref name="f"/> drawn at the rig's render size under a jitter of
    /// (<paramref name="jxPx"/>, <paramref name="jyPx"/>) render pixels, as Alloy's projection draws it; uploaded. False when refused.</summary>
    private static bool DlDraw(VkBackend vk, DlRig r, DlFrame f, float jxPx, float jyPx, float mvScaleX = 1f, float mvScaleY = 1f,
                               bool zeroMotion = false)
    {
        var c = new DlRgba16[r.Rw * r.Rh];
        var d = new float[r.Rw * r.Rh];
        var v = new DlMotion16[r.Rw * r.Rh];
        float sx = (float)r.Dw / r.Rw, sy = (float)r.Dh / r.Rh;
        for (int j = 0; j < r.Rh; j++)
            for (int i = 0; i < r.Rw; i++)
            {
                (float col, float z, float mx, float my) = f((i + 0.5f - jxPx) * sx, (j + 0.5f - jyPx) * sy);
                int p = j * r.Rw + i;
                c[p] = DlRgba16.Grey((Half)col);
                d[p] = z;
                v[p] = zeroMotion ? default : new DlMotion16((Half)(mx / sx * mvScaleX), (Half)(my / sy * mvScaleY));
            }
        return vk.Upload(r.Color, 0, 0, MemoryMarshal.AsBytes(c.AsSpan())) && vk.Upload(r.Depth, 0, 0, MemoryMarshal.AsBytes(d.AsSpan()))
            && vk.Upload(r.Vel, 0, 0, MemoryMarshal.AsBytes(v.AsSpan()));
    }

    /// <summary><paramref name="f"/> supersampled 4x4 per display pixel: the oracle.</summary>
    private static float[] DlTruth(DlRig r, DlFrame f)
    {
        var t = new float[r.Dw * r.Dh];
        for (int y = 0; y < r.Dh; y++)
            for (int x = 0; x < r.Dw; x++)
            {
                float sum = 0f;
                for (int b = 0; b < DlSuper; b++)
                    for (int a = 0; a < DlSuper; a++) sum += f(x + (a + 0.5f) / DlSuper, y + (b + 0.5f) / DlSuper).C;
                t[y * r.Dw + x] = sum / (DlSuper * DlSuper);
            }
        return t;
    }

    /// <summary>How one run's frames are fed: the jitter's sign per axis as DLSS is told it, the motion's scale per axis, the
    /// motion zeroed, a reset at <see cref="ResetAt"/>, and FSR instead of DLSS. A class on purpose: <c>new DlFeed()</c> on a
    /// record struct is all zeros (no jitter, no motion), never these defaults.</summary>
    private sealed record DlFeed(float JitterYSign = 1f, float MvX = 1f, float MvY = 1f, bool ZeroMotion = false,
                                 int ResetAt = 0, bool Fsr = false, float JitterXSign = 1f);

    /// <summary>Unmeasured frames a fresh DLSS feature runs at the shipped signs before a measured run.</summary>
    private const int DlWarm = 16;

    /// <summary>Frames <paramref name="from"/>..<paramref name="to"/> (exclusive) of <paramref name="frame"/> through DLSS (or FSR),
    /// each evaluate built by the frame's own <see cref="Dlss.Command"/> (exposure as <c>post.dlssautoexp</c> stands); the last
    /// output's red channel read back, or null when refused (logged). A <paramref name="fresh"/> DLSS run gets a new feature and
    /// <see cref="DlWarm"/> unmeasured frames first, so its result never depends on the order the runs go in.</summary>
    private static float[]? DlRun(VkBackend vk, ExtenderLog log, DlRig r, Func<int, DlFrame> frame, int from, int to, DlFeed feed,
                                  bool fresh = true)
    {
        int phases = Dlss.PhaseCount(r.Rw, r.Dw);
        if (!feed.Fsr && fresh)
        {
            vk.DlssDrop();
            if (DlReadyHeld(vk, r, Dlss.Flags) != null) return null;
            for (int n = from; n < from + DlWarm; n++)
                if (!DlFrameOnce(vk, log, r, frame, n, phases, new DlFeed(ResetAt: from))) return null;
        }
        for (int n = from; n < to; n++)
            if (!DlFrameOnce(vk, log, r, frame, n, phases, feed)) return null;
        byte[]? got = PostRead(vk, log, feed.Fsr ? r.Fsr : r.Out, r.Dw, r.Dh, 8, r.Rb);
        if (got == null) return null;
        ReadOnlySpan<DlRgba16> h = MemoryMarshal.Cast<byte, DlRgba16>(got);
        var g = new float[r.Dw * r.Dh];
        for (int i = 0; i < g.Length; i++) g[i] = (float)h[i].R;
        return g;
    }

    /// <summary>Frame <paramref name="n"/> of <paramref name="frame"/> drawn, upscaled as <paramref name="feed"/> says and
    /// submitted; false when refused (logged).</summary>
    private static bool DlFrameOnce(VkBackend vk, ExtenderLog log, DlRig r, Func<int, DlFrame> frame, int n, int phases, DlFeed feed)
    {
        PostChain.Jitter(n, r.Rw, r.Rh, phases, out float jx, out float jy);
        if (!DlDraw(vk, r, frame(n), jx * r.Rw / 2f, jy * r.Rh / 2f, feed.MvX, feed.MvY, feed.ZeroMotion)) return false;
        var cl = new CommandList("golden dlss", 1 << 10, log);
        bool reset = n == feed.ResetAt;
        float tx = jx * feed.JitterXSign, ty = jy * feed.JitterYSign;
        if (feed.Fsr)
            cl.Upscale(Fsr.Command(r.Color, r.Depth, r.Vel, r.Exposure, r.Fsr, r.Rw, r.Rh, tx, ty, 16.6f, 0.1f, 100f, 1f, reset));
        else
            cl.Dlss(Dlss.Command(r.Color, r.Depth, r.Vel, r.Exposure, r.Out, r.Rw, r.Rh, tx, ty, 16.6f, reset));
        return vk.Submit(cl);
    }

    /// <summary>The feature asked for until a new size has held, as the game's frames ask it.</summary>
    private static string? DlReadyHeld(VkBackend vk, DlRig r, int flags)
    {
        string? why = vk.DlssReady(DlMode, DlPresetK, flags, r.Rw, r.Rh, r.Dw, r.Dh, "Balanced", "K");
        for (int f = 0; f < FsrSettleFrames && why == VkBackend.Settling; f++) why = vk.DlssReady(DlMode, DlPresetK, flags, r.Rw, r.Rh, r.Dw, r.Dh, "Balanced", "K");
        return why;
    }

    /// <summary><paramref name="hdr"/> through CX's resolve (tonemap and encode, no dither) into the rig's 8-bit image and
    /// read back; null when refused (logged).</summary>
    private static unsafe byte[]? DlEncoded(VkBackend vk, ExtenderLog log, DlRig r, ImageId hdr, PostChainVk.SkyInput sky = default,
                                           CommandList? into = null, bool alphaOne = false)
    {
        int* full = stackalloc int[4] { 0, 0, r.Dw, r.Dh };
        CommandList cl = into ?? new CommandList("golden dlss encode", 1 << 14, log);
        if (into == null) PostChainVk.BeginFrame();
        PostChainVk.SkyInput s = sky.Image.IsNull ? new PostChainVk.SkyInput(r.DepthD) : sky;
        return PostChainVk.Record(vk, cl, hdr, s, PostChainVk.GlowInput.None, r.Into, false, full, full, default, log, alphaOne: alphaOne) && vk.Submit(cl)
            ? PostRead(vk, log, r.Into, r.Dw, r.Dh, 4, r.Rb) : null;
    }

    /// <summary><paramref name="t"/> as grey Rgba16F into <paramref name="img"/>; false when refused.</summary>
    private static bool DlUpload(VkBackend vk, ImageId img, float[] t)
    {
        var h = new DlRgba16[t.Length];
        for (int i = 0; i < t.Length; i++) h[i] = DlRgba16.Grey((Half)t[i]);
        return vk.Upload(img, 0, 0, MemoryMarshal.AsBytes(h.AsSpan()));
    }

    /// <summary>Mean absolute error over the interior, a border of <see cref="DlBorder"/> left out.</summary>
    private static float DlMae(DlRig r, float[] a, float[] t)
    {
        double e = 0;
        int n = 0;
        for (int y = DlBorder; y < r.Dh - DlBorder; y++)
            for (int x = DlBorder; x < r.Dw - DlBorder; x++) { e += Math.Abs(a[y * r.Dw + x] - t[y * r.Dw + x]); n++; }
        return (float)(e / Math.Max(n, 1));
    }

    /// <summary>Every value finite.</summary>
    private static bool DlFinite(float[] a)
    {
        foreach (float v in a) if (!float.IsFinite(v)) return false;
        return true;
    }

    /// <summary>The mean over the interior.</summary>
    private static double DlMean(DlRig r, float[] a)
    {
        double s = 0;
        int n = 0;
        for (int y = DlBorder; y < r.Dh - DlBorder; y++)
            for (int x = DlBorder; x < r.Dw - DlBorder; x++) { s += a[y * r.Dw + x]; n++; }
        return s / Math.Max(n, 1);
    }

    /// <summary>How far <paramref name="a"/>'s interior mean drifts from <paramref name="t"/>'s, as a share of it.</summary>
    private static double DlDrift(DlRig r, float[] a, float[] t) => Math.Abs(DlMean(r, a) / Math.Max(DlMean(r, t), 1e-12) - 1.0);

    /// <summary>The edge chart's crossings along the rows 120..568 (every 4th): the mean 10-90 % width, and the mean distance
    /// of the 50 % crossing from <paramref name="t"/>'s, both in display pixels; NaN where no row crossed.</summary>
    private static (float Width, float Shift) DlEdge(DlRig r, float[] a, float[] t, float shift = 0f)
    {
        double w = 0, s = 0;
        int n = 0;
        float lo = DlEdgeLo, hi = DlEdgeHi;
        for (int y = 120; y < 568; y += 4)
        {
            float c10 = Crossing(a, y, lo + 0.1f * (hi - lo)), c90 = Crossing(a, y, lo + 0.9f * (hi - lo));
            float c50 = Crossing(a, y, 0.5f * (lo + hi)), t50 = Crossing(t, y, 0.5f * (lo + hi));
            if (float.IsNaN(c10) || float.IsNaN(c90) || float.IsNaN(c50) || float.IsNaN(t50)) continue;
            w += c90 - c10; s += Math.Abs(c50 - t50); n++;
        }
        return n == 0 ? (float.NaN, float.NaN) : ((float)(w / n), (float)(s / n));

        float Crossing(float[] img, int y, float level)
        {
            int x0 = (int)(DlEdgeCx + (y - DlEdgeCy) * DlEdgeTan - shift) - 60;
            for (int x = Math.Max(x0, DlEdgeX0 + 2); x < Math.Min(x0 + 120, DlEdgeX1 - 2); x++)
            {
                float p = img[y * r.Dw + x], q = img[y * r.Dw + x + 1];
                if (p < level && q >= level) return x + 0.5f + (level - p) / Math.Max(q - p, 1e-6f);
            }
            return float.NaN;
        }
    }

    /// <summary>The share of <paramref name="a"/> that is <paramref name="old"/> rather than <paramref name="now"/>: the projection
    /// of the output's departure from <paramref name="now"/> onto (old - now). 0 is none of the old frame, 1 all of it.</summary>
    private static float DlShare(DlRig r, float[] a, float[] now, float[] old, int x0 = DlBorder, int y0 = DlBorder, int x1 = -1, int y1 = -1)
    {
        if (x1 < 0) x1 = r.Dw - DlBorder;
        if (y1 < 0) y1 = r.Dh - DlBorder;
        double num = 0, den = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = y * r.Dw + x;
                double d = old[i] - now[i];
                num += (a[i] - now[i]) * d; den += d * d;
            }
        return (float)(num / Math.Max(den, 1e-12));
    }

    /// <summary>The trail a square leaves: the error behind it (the 120 pixels it crossed in the last 20 frames), as a share of
    /// the square's own energy over the <paramref name="back"/> level around it.</summary>
    private static float DlTrail(DlRig r, float[] a, float[] t, int n, float value, float back = 0.5f)
    {
        float sx = 300f + 6f * n;
        double e = 0;
        for (int y = 300; y < 340; y++)
            for (int x = (int)sx - 120; x < (int)sx; x++) e += Math.Abs(a[y * r.Dw + x] - t[y * r.Dw + x]);
        return (float)(e / (40.0 * 40.0 * Math.Max(Math.Abs(value - back), 1e-6)));
    }

    /// <summary>The dark ramp in an 8-bit resolve of the frame (moved <paramref name="shift"/> display pixels left by then):
    /// its distinct levels and its largest step between neighbours, along the ramp's middle row.</summary>
    private static (int Levels, int Step) DlRampLevels(DlRig r, byte[] rgba, float shift)
    {
        int y = (DlRampY0 + DlRampY1) / 2, levels = 0, step = 0, last = -1;
        int x0 = Math.Max((int)MathF.Ceiling(DlRampX0 - shift) + 4, DlBorder), x1 = Math.Min((int)(DlRampX1 - shift) - 4, r.Dw - DlBorder);
        var seen = new bool[256];
        ReadOnlySpan<Rgba8> px = MemoryMarshal.Cast<byte, Rgba8>(rgba);
        for (int x = x0; x < x1; x++)
        {
            int q = px[y * r.Dw + x].R;
            if (!seen[q]) { seen[q] = true; levels++; }
            if (last >= 0) step = Math.Max(step, Math.Abs(q - last));
            last = q;
        }
        return (levels, step);
    }
}
