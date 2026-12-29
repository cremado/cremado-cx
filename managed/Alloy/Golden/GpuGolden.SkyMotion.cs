using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// post.dlssskymv through the shipped velocity pass itself: a frame at one camera, the history rolled, a frame at the next, over
/// sky on the left and a wall at 10 m on the right, seven moves under domes of 80 m, 200 m and the CX sky engine's at infinity.
/// Oracles: the CPU's reprojection of the dome (<see cref="MotionVectors.SkyTruth"/>); the far-plane arm, what FSR's and TAA's
/// frames draw, against its CPU twin on sky and wall; and the two arms bit for bit off the sky.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The fixture's size, a whole number of the readback's 8x8 groups.</summary>
    private const int SmW = 1024, SmH = 512;

    /// <summary>The fixture's camera: its planes and its vertical field of view.</summary>
    private const float SmNear = 0.1f, SmFar = 80f, SmFov = MathF.PI / 3f;

    /// <summary>Rounds a record may ask for its program or for room before the golden gives up on it.</summary>
    private const int SmRounds = 8;

    /// <summary>How far a vector may sit off its oracle past the target's own half step, in render pixels: Rust inverts and folds the
    /// camera in single precision, so its last bits are its own.</summary>
    private const float SmTol = 0.005f;

    /// <summary>What every run of the pass shares: the depth it reads, the stage that packs its target, and the buffer that
    /// takes the texels. <see cref="Epoch"/> is a fresh area per run, so each starts with no history.</summary>
    private sealed class SmRig
    {
        public ImageId Depth;
        public PipelineId Pack;
        public BufferId Out;
        public ulong Epoch = ulong.MaxValue;
    }

    /// <summary>The text of the stage that packs a velocity target <paramref name="w"/> wide, its texels as they stand, two halves a word.</summary>
    private static string VelocityPack(int w) => Version + "layout(local_size_x = 8, local_size_y = 8) in;\n"
        + "layout(binding = 0) uniform sampler2D uVel;\n"
        + $"layout(std430, binding = {SsboSlots.GoldenOut}) writeonly buffer CxGoldenOut {{ uint uOut[]; }};\n"
        + $"void main() {{ ivec2 p = ivec2(gl_GlobalInvocationID.xy); uOut[p.y * {w} + p.x] = packHalf2x16(texelFetch(uVel, p, 0).rg); }}\n";

    /// <summary>That stage at this fixture's size, through the door the golden-shader census reads.</summary>
    private static PipelineId SmPackStage(VkBackend vk) => GoldCompute(vk, VelocityPack(SmW), "golden sky motion readback");

    /// <summary>The sky arm against the CPU's reprojection and against the far-plane arm, case by case, the wall against that
    /// arm's CPU twin, and the frames that keep the far-plane arm whatever dome is parked.</summary>
    private static void SkyMotionSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        var size = new Vector2(SmW, SmH);
        Matrix4x4 proj = MotionVectors.ReversedProjection(SmFov, size.X / size.Y, SmNear, SmFar, Vector2.Zero);
        // the wall at 10 m in front, as the reversed projection writes its depth
        float wall = (-10f * proj.M33 + proj.M43) / 10f;
        var depth = new float[SmW * SmH];
        for (int i = 0; i < depth.Length; i++) depth[i] = i % SmW < SmW / 2 ? 0f : wall;
        var r = new SmRig
        {
            Depth = PostImage(vk, Format.R32F, SmW, SmH, ImageUse.Sampled | ImageUse.CopyDst, "golden sky motion depth"),
            Pack = SmPackStage(vk),
            Out = vk.CreateBuffer(new BufferDesc(SmW * SmH * 4, BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device, "golden sky motion read")),
        };
        try
        {
            bool made = !r.Depth.IsNull && !r.Pack.IsNull && !r.Out.IsNull && vk.Upload(r.Depth, 0, 0, MemoryMarshal.AsBytes(depth.AsSpan()));
            check.Expect(made, "G3: the sky motion fixture was made and filled (logged above)");
            if (made) SmCases(vk, check, log, r, wall, size);
        }
        finally
        {
            RustHost.cxrs_alloy_motion_revoke();
            vk.Destroy(r.Out); vk.Destroy(r.Pack); vk.Destroy(r.Depth);
        }
    }

    /// <summary>The camera <paramref name="dist"/> behind the player at <paramref name="f"/>, looking at them.</summary>
    private static MotionVectors.SkyCam SmBehind(Vector3 f, float dist, float yaw, float pitch)
        => new(f + new Vector3(-MathF.Sin(yaw) * MathF.Cos(pitch), -MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(pitch)) * dist, f, f);

    /// <summary>Every case of <see cref="SkyMotionSelfCheck"/> on <paramref name="r"/>.</summary>
    private static void SmCases(VkBackend vk, Checker check, ExtenderLog log, SmRig r, float wall, Vector2 size)
    {
        static float Deg(float d) => d * MathF.PI / 180f;
        Vector3 focus = new(10f, 30f, 0f), walk = new(0.05f, 0.03f, 0f);
        MotionVectors.SkyCam c0 = SmBehind(focus, 10f, 0f, Deg(35f));
        (string What, MotionVectors.SkyCam Now, Vector2 Jitter)[] cases =
        [
            ("walk", new MotionVectors.SkyCam(c0.Eye + walk, c0.Look + walk, c0.Focus + walk), Vector2.Zero),
            ("orbit 0.75 deg", SmBehind(focus, 10f, Deg(0.75f), Deg(35f)), Vector2.Zero),
            ("zoom 0.15 m", SmBehind(focus, 9.85f, 0f, Deg(35f)), Vector2.Zero),
            ("tilt 0.5 deg", SmBehind(focus, 10f, 0f, Deg(35.5f)), Vector2.Zero),
            ("orbit while walking", SmBehind(focus + walk, 10f, Deg(0.5f), Deg(35f)), Vector2.Zero),
            ("turn in place", new MotionVectors.SkyCam(c0.Eye, c0.Eye + Vector3.Transform(c0.Look - c0.Eye,
                              Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Deg(0.5f))), c0.Focus), Vector2.Zero),
            ("jitter alone", c0, new Vector2(0.0004f, -0.0003f)),
        ];
        Matrix4x4 prev = MotionVectors.SkyCamVp(c0, SmFov, size, SmNear, SmFar, Vector2.Zero);
        // which way the image's rows run against NDC y: the far-plane arm against its own CPU twin decides, on the tilt, whose
        // vectors change down the rows
        Matrix4x4.Invert(MotionVectors.SkyCamVp(cases[3].Now, SmFov, size, SmNear, SmFar, Vector2.Zero), out Matrix4x4 invTilt);
        Half[]? tilt = SmRun(vk, log, r, c0, cases[3].Now, Vector2.Zero, 80f, sky: false);
        check.Expect(tilt != null, "G3: the calibration frames drew (logged above)");
        if (tilt == null) return;
        bool up = SmRowsUp(tilt, invTilt, prev, Vector2.Zero, size);
        var said = new StringBuilder();
        int wallDiffer = 0, near = 0, far = 0;
        float domeAll = 0f;
        foreach (float radius in (ReadOnlySpan<float>)[80f, 200f, AlloyRenderer.SkyDomeFar])
            foreach (var (what, now, jitter) in cases)
            {
                Matrix4x4.Invert(MotionVectors.SkyCamVp(now, SmFov, size, SmNear, SmFar, jitter), out Matrix4x4 inv);
                Half[]? a = SmRun(vk, log, r, c0, now, jitter, radius, sky: false);
                Half[]? b = SmRun(vk, log, r, c0, now, jitter, radius, sky: true);
                check.Expect(a != null && b != null, $"G3: the frames for {what} drew (logged above)");
                if (a == null || b == null) return;
                float domeWorst = 0f, stockWorst = 0f, stockTwin = 0f, moved = 0f, wallTwin = 0f, wallMoved = 0f;
                for (int y = 1; y < SmH; y += 3)
                    for (int x = 0; x < SmW; x += 3)
                    {
                        Vector2 ndc = SmNdc(x, y, up), stock = SmAt(a, x, y), dome = SmAt(b, x, y);
                        if (x >= SmW / 2)
                        {
                            wallDiffer += SmSame(a, b, x, y) ? 0 : 1;
                            // off the sky, the far-plane arm against its CPU twin: the two arms' agreement means nothing over a
                            // field written all zero, which this fails
                            Vector2 twin = MotionVectors.CameraVecCpu(ndc, wall, inv, prev, jitter, size, sky: false);
                            wallTwin = MathF.Max(wallTwin, Vector2.Distance(stock, twin));
                            wallMoved = MathF.Max(wallMoved, twin.Length());
                            continue;
                        }
                        Vector2 truth = MotionVectors.SkyTruth(ndc, jitter, now, c0, radius, SmFov, size);
                        domeWorst = MathF.Max(domeWorst, Vector2.Distance(dome, truth));
                        stockWorst = MathF.Max(stockWorst, Vector2.Distance(stock, truth));
                        stockTwin = MathF.Max(stockTwin, Vector2.Distance(stock, MotionVectors.CameraVecCpu(ndc, 0f, inv, prev, jitter, size, sky: false)));
                        moved = MathF.Max(moved, truth.Length());
                    }
                if (radius < AlloyRenderer.SkyDomeFar) near++; else far++;
                domeAll = MathF.Max(domeAll, domeWorst);
                // the velocity target holds halves, stored toward zero on this device: a vector is only ever within one half step
                // of the truth at its size, whichever arm wrote it, so that step and the float maths' own SmTol are the noise
                // floor of both bars
                float hs = SmHalfStep(moved), hw = SmHalfStep(wallMoved);
                check.Expect(domeWorst < hs + SmTol && domeWorst <= stockWorst + hs + SmTol,
                    FormattableString.Invariant($"G3: {what} under a {radius:F0} m dome: the sky arm {domeWorst:G3} px off the CPU's reprojection, the far plane {stockWorst:G3} px (the sky moves up to {moved:F2} px, the target's half step there {hs:G3})"));
                check.Expect(stockTwin < SmHalfStep(moved + stockWorst) + SmTol && wallTwin < hw + SmTol,
                    FormattableString.Invariant($"G3: {what} under a {radius:F0} m dome: the far-plane arm is {stockTwin:G3} px off its CPU twin on the sky and {wallTwin:G3} px on the wall (which moves up to {wallMoved:F2} px)"));
                said.Append(FormattableString.Invariant($"{what} at {radius:F0} m {domeWorst:G2}/{stockWorst:G2}; "));
            }
        check.Expect(wallDiffer == 0, $"G3: off the sky the two arms write the same bits, not {wallDiffer} pixels apart");
        log.Info(FormattableString.Invariant($"GpuGolden: sky motion ran -- {near} cases under 80 m and 200 m domes and {far} under one at infinity, the sky arm at most {domeAll:G3} px off the CPU's reprojection; ")
               + $"sky arm/far plane worst px: {said}{wallDiffer} wall pixels differ between them; rows run {(up ? "up" : "down")}");
        SmNoDome(vk, check, log, r, c0, cases[1].Now, prev, up, size);
    }

    /// <summary>The frames whose sky keeps the far plane, under an orbit: no dome parked though the sky arm was asked for (an
    /// interior, a refused sky), and a dome parked on a frame FSR or TAA rebuilds. Both write the plain frame's very bits,
    /// and that field is live and its CPU twin's.</summary>
    private static void SmNoDome(VkBackend vk, Checker check, ExtenderLog log, SmRig r, in MotionVectors.SkyCam was, in MotionVectors.SkyCam now,
                                 in Matrix4x4 prev, bool up, Vector2 size)
    {
        Half[]? plain = SmRun(vk, log, r, was, now, Vector2.Zero, 0f, sky: false);
        Half[]? none = SmRun(vk, log, r, was, now, Vector2.Zero, 0f, sky: true);
        Half[]? fsr = SmRun(vk, log, r, was, now, Vector2.Zero, 80f, sky: false);
        check.Expect(plain != null && none != null && fsr != null, "G3: the frames without the sky arm drew (logged above)");
        if (plain == null || none == null || fsr == null) return;
        int noneDiffer = 0, fsrDiffer = 0;
        for (int y = 0; y < SmH; y++)
            for (int x = 0; x < SmW; x++)
            {
                noneDiffer += SmSame(plain, none, x, y) ? 0 : 1;
                fsrDiffer += SmSame(plain, fsr, x, y) ? 0 : 1;
            }
        Matrix4x4.Invert(MotionVectors.SkyCamVp(now, SmFov, size, SmNear, SmFar, Vector2.Zero), out Matrix4x4 inv);
        float off = 0f, moved = 0f;
        for (int y = 1; y < SmH; y += 3)
            for (int x = 0; x < SmW / 2; x += 3)
            {
                Vector2 twin = MotionVectors.CameraVecCpu(SmNdc(x, y, up), 0f, inv, prev, Vector2.Zero, size, sky: false);
                off = MathF.Max(off, Vector2.Distance(SmAt(plain, x, y), twin));
                moved = MathF.Max(moved, twin.Length());
            }
        log.Info(FormattableString.Invariant($"GpuGolden: sky motion without its arm -- no dome: {noneDiffer} pixels differ, a dome FSR's frame ignores: {fsrDiffer}; the field moves up to {moved:F2} px, {off:G3} px off its CPU twin"));
        check.Expect(noneDiffer == 0, $"G3: with no dome parked a DLSS frame writes the far plane's very bits ({noneDiffer} pixels differ)");
        check.Expect(fsrDiffer == 0, $"G3: a frame FSR or TAA rebuilds writes the far plane's very bits under any dome ({fsrDiffer} pixels differ)");
        check.Expect(off < SmHalfStep(moved) + SmTol && moved > 1f,
                     FormattableString.Invariant($"G3: the field those match is {off:G3} px off its CPU twin and moves (up to {moved:F2} px), so the bit-for-bit matches are over a live field"));
    }

    /// <summary>A half float's step at magnitude <paramref name="m"/>: what the Rg16F target can be off by, whoever wrote it.</summary>
    private static float SmHalfStep(float m) => m < 6.103515625e-05f ? 5.9604645e-08f : MathF.Pow(2f, MathF.Floor(MathF.Log2(m)) - 10f);

    /// <summary>Pixel (x, y)'s NDC, rows running up the NDC (<paramref name="up"/>) or down it.</summary>
    private static Vector2 SmNdc(int x, int y, bool up)
        => new((x + 0.5f) / SmW * 2f - 1f, up ? (y + 0.5f) / SmH * 2f - 1f : 1f - (y + 0.5f) / SmH * 2f);

    /// <summary>Pixel (x, y)'s vector in <paramref name="f"/>.</summary>
    private static Vector2 SmAt(Half[] f, int x, int y)
    {
        int i = (y * SmW + x) * 2;
        return new((float)f[i], (float)f[i + 1]);
    }

    /// <summary>Do <paramref name="a"/> and <paramref name="b"/> hold the same bits at pixel (x, y)?</summary>
    private static bool SmSame(Half[] a, Half[] b, int x, int y)
    {
        int i = (y * SmW + x) * 2;
        return BitConverter.HalfToUInt16Bits(a[i]) == BitConverter.HalfToUInt16Bits(b[i])
            && BitConverter.HalfToUInt16Bits(a[i + 1]) == BitConverter.HalfToUInt16Bits(b[i + 1]);
    }

    /// <summary>Do the image's rows run up the NDC? Whichever way puts the far-plane arm closer to its own CPU twin over the sky.</summary>
    private static bool SmRowsUp(Half[] stock, in Matrix4x4 inv, in Matrix4x4 prev, Vector2 jitter, Vector2 size)
    {
        float upErr = 0f, downErr = 0f;
        for (int y = 2; y < SmH; y += 31)
            for (int x = 2; x < SmW / 2; x += 37)
            {
                Vector2 got = SmAt(stock, x, y);
                upErr += Vector2.Distance(got, MotionVectors.CameraVecCpu(SmNdc(x, y, true), 0f, inv, prev, jitter, size, sky: false));
                downErr += Vector2.Distance(got, MotionVectors.CameraVecCpu(SmNdc(x, y, false), 0f, inv, prev, jitter, size, sky: false));
            }
        return upErr <= downErr;
    }

    /// <summary>The field of a frame at <paramref name="now"/> under <paramref name="jitter"/>, after one at <paramref name="was"/>, each
    /// with a dome of <paramref name="radius"/> parked on its player (0 for none); <paramref name="sky"/> asks for the dome's
    /// motion, as a DLSS frame does. Null when a step was refused (logged).</summary>
    private static Half[]? SmRun(VkBackend vk, ExtenderLog log, SmRig r, in MotionVectors.SkyCam was, in MotionVectors.SkyCam now,
                                 Vector2 jitter, float radius, bool sky)
    {
        ulong epoch = r.Epoch--;
        if (SmFrame(vk, log, r, epoch, 1, was, Vector2.Zero, radius, sky, read: false).IsNull) return null;
        RustHost.cxrs_alloy_motion_roll(epoch);
        if (SmFrame(vk, log, r, epoch, 2, now, jitter, radius, sky, read: true).IsNull) return null;
        var bytes = new byte[SmW * SmH * 4];
        return vk.ReadBack(r.Out, bytes) ? MemoryMarshal.Cast<byte, Half>(bytes).ToArray() : null;
    }

    /// <summary>One frame <paramref name="seq"/> of area <paramref name="epoch"/> through the pass, its program handed over as it
    /// asks, submitted, and with <paramref name="read"/> its target packed into the rig's buffer. The target; null when refused.</summary>
    private static unsafe ImageId SmFrame(VkBackend vk, ExtenderLog log, SmRig r, ulong epoch, int seq, in MotionVectors.SkyCam cam,
                                          Vector2 jitter, float radius, bool sky, bool read)
    {
        var size = new Vector2(SmW, SmH);
        var f = new RustAlloyMotionFrame
        {
            Epoch = epoch, Seq = seq, Depth = r.Depth.Value, W = SmW, H = SmH, Jitter = jitter,
            Vp = MotionVectors.SkyCamVp(cam, SmFov, size, SmNear, SmFar, jitter),
            VpClean = MotionVectors.SkyCamVp(cam, SmFov, size, SmNear, SmFar, Vector2.Zero),
            Dome = new Vector4(cam.Focus, radius), SkyOnDome = sky ? (byte)1 : (byte)0,
        };
        RustAlloyMotionOut o = default;
        for (int round = 0; round < SmRounds; round++)
        {
            byte got = RustHost.cxrs_alloy_motion_record(vk.Handle, &f, &o);
            if (got == RustHost.PassRecorded) break;
            if (got != RustHost.PassNeedPrograms) return default;
            SlotPrograms.Dispatch(vk, RustHost.PassMotion, MotionVectors.SlotCamera);
            vk.WakeLinkerIfQueued();
        }
        if (o.Status != RustHost.PassRecorded) return default;
        var vel = new ImageId(o.Vel);
        var cl = new CommandList("golden sky motion", 1 << 12, log);
        cl.AppendRust(o.Bytes);
        if (read)
        {
            cl.ReadImages([vel]);
            Span<BufferBinding> into = [new BufferBinding(SsboSlots.GoldenOut, r.Out)];
            Span<ImageBinding> from = [new ImageBinding(0, vel)];
            cl.SetPipeline(r.Pack);
            cl.BindSet(0, new BindSet(default, into, from, default));
            cl.Dispatch(SmW / 8, SmH / 8);
        }
        return vk.Submit(cl) ? vel : default;
    }
}
