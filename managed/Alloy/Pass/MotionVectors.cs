using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The <c>CxMotionCam</c> block as the camera stage reads it; Rust fills it
/// (<c>cx_alloy::motion::MotionBlock</c>), so this struct is the GLSL's pin and the ABI check's size.</summary>
internal struct MotionCamBlock
{
    public Matrix4x4 Reproj;
    public Vector2 Size, Jitter;
    public Matrix4x4 InvVp, PrevVp;
    public Vector4 SkyDome, SkyStep;

    /// <summary>The GLSL against this struct: a member moved in either file reads the size as the jitter.</summary>
    internal static void Pin(Checker check)
    {
        var b = default(MotionCamBlock);
        Std140.Pin(check, ShaderSource.Get("cx_motioncam_f.glsl"), "CxMotionCam", UboSlots.MotionCam, Unsafe.SizeOf<MotionCamBlock>(),
        [
            ("uReproj", Std140.At(ref b, ref b.Reproj)), ("uSize", Std140.At(ref b, ref b.Size)),
            ("uJitter", Std140.At(ref b, ref b.Jitter)), ("uInvVP", Std140.At(ref b, ref b.InvVp)), ("uPrevVP", Std140.At(ref b, ref b.PrevVp)),
            ("uSkyDome", Std140.At(ref b, ref b.SkyDome)), ("uSkyStep", Std140.At(ref b, ref b.SkyStep)),
        ]);
    }
}

/// <summary>
/// The shim over the Rust velocity pass (<c>rust/cx_alloy/src/motion</c>): the camera velocity and the camera history
/// every velocity pass reprojects through. Once per frame the previous frame's unjittered view-projection is handed
/// out and this frame's queued, so a pixel whose model matrix did not move is exact and the mover, grass, weather and
/// particle sweeps correct the rest. Convention: <c>prev - cur</c>, in RENDER pixels, y-up, UNJITTERED, so a still
/// camera under TAA paints exactly zero. Rust owns the target, the block, the pipeline, the history and the recording;
/// this class compiles the stage, makes room, splices the camera stage and draws the sweeps after it.
/// </summary>
internal static unsafe partial class MotionVectors
{
    /// <summary><c>cx_alloy::motion::SLOT_CAMERA</c>.</summary>
    internal const byte SlotCamera = 0;

    /// <summary>A record's rounds, as <c>SsaoPassVk</c>'s: a program load, the evictions, the last try, the record.</summary>
    private const int MaxRounds = 72;

    /// <summary>The <c>[alloy]</c> stats line's mover term is the sweep's (C#); the pass term is Rust's.</summary>
    private const string Idle = "motion idle";

    /// <summary>What the last record published, copied once per record: TAA, FSR, the glow resolve, the highlight
    /// and the grass sweep read it several times a frame, and a field read costs no FFI call and no lock.</summary>
    private sealed class MotionViewState
    {
        /// <summary>The frame <see cref="Vel"/> holds; -1 before the first.</summary>
        public int Seq = -1;
        public ImageId Vel;
        /// <summary>The field's previous clock the record took (<c>MotionOut.field_clock</c>).</summary>
        public int FieldClock;
        /// <summary>The device the pass stood down on, 0 for none: a new device gets its own try, as Rust's state.</summary>
        public nint FailedOn;
    }

    private static readonly MotionViewState _view = new();

    /// <summary>The world clock of the frame this frame's field is reprojected against: what the grass sweep evaluates
    /// the analytic sway at to put last frame's blade back. Taken once per frame by the velocity record.</summary>
    internal static int FieldPrevClock => _view.FieldClock;

    /// <summary>World edge or camera cut: drop the previous camera so the next frame paints zero motion.</summary>
    internal static void Revoke() => RustHost.cxrs_alloy_motion_revoke();

    /// <summary>Adopt this frame's clean view-projection as the next frame's history, once per frame.</summary>
    internal static void RollHistory() => RustHost.cxrs_alloy_motion_roll(AreaClock.Epoch);

    /// <summary>The velocity pass did not build on <paramref name="vk"/>: TAA and FSR sit the session out.</summary>
    internal static bool FailedOn(VkBackend vk) => _view.FailedOn != 0 && _view.FailedOn == vk.Handle;

    /// <summary>This frame's velocity, render size, with the movers in it; null on a frame nothing painted one.</summary>
    internal static ImageId Velocity => _view.Seq == AlloyRenderer.FrameSeq ? _view.Vel : default;

    /// <summary>Drop the pipeline on <paramref name="vk"/> (a shader reload) and lift a stand-down.</summary>
    internal static void DropPrograms(VkBackend vk)
    {
        RustHost.cxrs_alloy_programs_drop(vk.Handle, RustHost.PassMotion);
        _view.FailedOn = 0;
    }

    /// <summary>The camera velocity, painted off the finished depth into the render-size velocity target, with the
    /// movers, the grass and the precipitation over it: what TAA, FSR and DLSS reproject through. A camera that will not
    /// invert paints zero motion for the frame. <paramref name="dlss"/>: a frame DLSS rebuilds (<c>post.dlssskymv</c>,
    /// <c>post.dlssfxmv</c>). False when the pass did not build or its target was refused.</summary>
    internal static bool Record(VkBackend vk, CommandList cl, int* viewport, Matrix4x4* vp, Matrix4x4* vpClean, ImageId depth,
                                ExtenderLog log, bool dlss = false)
    {
        var f = new RustAlloyMotionFrame
        {
            Epoch = AreaClock.Epoch,
            Seq = AlloyRenderer.FrameSeq,
            Depth = depth.Value,
            W = viewport[2], H = viewport[3],
            Clock = AlloyRenderer.TimeOfDay,
            Jitter = new Vector2(PostChain.JitterX, PostChain.JitterY),
            Vp = *vp, VpClean = *vpClean,
            Dome = AlloyRenderer.SkyDome,
            SkyOnDome = dlss && Post.DlssSkyMv.V ? (byte)1 : (byte)0,
        };
        RustAlloyMotionOut o;
        int evictions = 0;
        bool lastTry = false;
        for (int round = 0; round < MaxRounds; round++)
        {
            f.LastTry = lastTry ? (byte)1 : (byte)0;
            switch (RustHost.cxrs_alloy_motion_record(vk.Handle, &f, &o))
            {
                case RustHost.PassRecorded:
                    (_view.Seq, _view.Vel, _view.FieldClock, _view.FailedOn) = (f.Seq, new ImageId(o.Vel), o.FieldClock, 0);
                    cl.BeginLabel("velocity"u8);
                    cl.AppendRust(o.Bytes);
                    VkBindTally.Count(VkBindBy.Post, o.Binds);
                    if (o.Cleared == 0)
                    {
                        ImageId vel = _view.Vel;
                        int w = f.W, h = f.H;
                        AlloyRenderer.VkMoverMotion(vk, cl, vel, w, h, vp, o.Prev, log, dlss ? &o.Cam : null);
                        AlloyRenderer.VkGrassMotion(vk, cl, vel, w, h, vp, o.Prev);
                        AlloyRenderer.VkWeatherMotion(vk, cl, vel, w, h, vp, o.Prev, log);
                        AlloyRenderer.VkParticleMotion(vk, cl, vel, w, h, o.Prev, log);
                    }
                    cl.EndLabel();
                    return true;
                case RustHost.PassNeedPrograms:
                    LoadPrograms(vk, o.Need);
                    break;
                case RustHost.PassNeedRoom:
                    if (!vk.MakeRoom((long)f.W * f.H * 4, ref evictions, ref lastTry)) return false;
                    break;
                case RustHost.PassFailed:
                    if (RustHost.cxrs_alloy_motion_failed() != 0) _view.FailedOn = vk.Handle;
                    return false;
                default:
                    return false;
            }
        }
        return false;
    }

    /// <summary>The camera stage into its slot. Embedded only: the stage is no <c>.shd</c> override point. Cold: once per
    /// device and reload.</summary>
    private static void LoadPrograms(VkBackend vk, byte need)
    {
        if ((need & (1 << SlotCamera)) == 0) return;
        SlotPrograms.Dispatch(vk, RustHost.PassMotion, SlotCamera);
        vk.WakeLinkerIfQueued();
    }

    internal static string Stats(int frames)
    {
        Span<byte> buf = stackalloc byte[256];
        nuint n;
        fixed (byte* p = buf) n = RustHost.cxrs_alloy_motion_stats(frames, p, (nuint)buf.Length);
        string s = Encoding.UTF8.GetString(buf[..(int)Math.Min(n, (nuint)buf.Length)]);
        return s == Idle ? s : s + AlloyRenderer.MoverStats(frames);
    }

    /// <summary>Depth to NDC (default depth range, so z = 2d-1), through the inverse of this frame's
    /// view-projection and forward through the previous one. The world point stays homogeneous -- the
    /// previous clip w absorbs whatever w the inverse left -- and one divide gives the previous NDC.</summary>
    internal static string CameraFs => ShaderSource.Get("cx_motioncam_f.glsl");

    /// <summary>The camera stage's vector at NDC <paramref name="ndc"/> and depth <paramref name="d"/>, on the CPU and in its own order, through
    /// the matrices as uploaded (GLSL's <c>m * v</c> is <see cref="Vector4.Transform(Vector4, Matrix4x4)"/>). <paramref name="sky"/> takes
    /// the dome arm for a depth-0 pixel: <paramref name="dome"/> is its centre and radius (0 = none), <paramref name="step"/> how far the
    /// centre moved since last frame. Off the dome everything goes through the one folded reprojection, <c>inv * prev</c>.</summary>
    internal static Vector2 CameraVecCpu(Vector2 ndc, float d, in Matrix4x4 inv, in Matrix4x4 prev, Vector2 jitter, Vector2 size, bool sky,
                                         Vector4 dome = default, Vector3 step = default)
    {
        Vector2 v;
        if (sky && d <= 0f && dome.W > 0f && SkyDomeCpu(ndc, inv, prev, jitter, size, dome, step, out v)) { }
        else
        {
            Vector4 p = Vector4.Transform(new Vector4(ndc, d, 1f), inv * prev);
            if (MathF.Abs(p.W) < 1e-6f) return Vector2.Zero;
            v = (new Vector2(p.X, p.Y) / p.W - (ndc - jitter)) * 0.5f * size;
        }
        if (float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsInfinity(v.X) || float.IsInfinity(v.Y)) return Vector2.Zero;
        return Vector2.Clamp(v, -size, size);
    }

    /// <summary>The stage's dome arm on the CPU: false where it falls through to the far-plane point (a ray that misses the
    /// sphere); true with <paramref name="v"/> (0 for a point behind last frame's camera) otherwise.</summary>
    private static bool SkyDomeCpu(Vector2 ndc, in Matrix4x4 inv, in Matrix4x4 prev, Vector2 jitter, Vector2 size, Vector4 dome, Vector3 step,
                                   out Vector2 v)
    {
        v = Vector2.Zero;
        Vector4 a = Vector4.Transform(new Vector4(ndc, 1f, 1f), inv), b = Vector4.Transform(new Vector4(ndc, 0f, 1f), inv);
        Vector4 e = Vector4.Transform(new Vector4(0f, 0f, 1f, 0f), inv);
        Vector3 eye = new Vector3(e.X, e.Y, e.Z) / e.W, dir = new Vector3(b.X, b.Y, b.Z) / b.W - new Vector3(a.X, a.Y, a.Z) / a.W;
        Vector3 oc = eye - new Vector3(dome.X, dome.Y, dome.Z);
        float qa = Vector3.Dot(dir, dir), qb = Vector3.Dot(oc, dir), qc = Vector3.Dot(oc, oc) - dome.W * dome.W, disc = qb * qb - qa * qc;
        float q = -(qb + (qb >= 0f ? MathF.Sqrt(MathF.Max(disc, 0f)) : -MathF.Sqrt(MathF.Max(disc, 0f))));
        float t = qb >= 0f ? qc / q : q / qa;
        if (!(disc >= 0f && q != 0f && t > 0f)) return false;
        Vector4 p = Vector4.Transform(new Vector4(eye + t * dir - step, 1f), prev);
        if (!(p.W > 1e-6f)) return true;
        v = (new Vector2(p.X, p.Y) / p.W - (ndc - jitter)) * 0.5f * size;
        return true;
    }

    /// <summary>A reversed-depth perspective with a finite far plane, as CX's view draws through (NDC z 1 at
    /// <paramref name="near"/>, 0 at <paramref name="far"/>), sheared by <paramref name="jitter"/> in NDC.</summary>
    internal static Matrix4x4 ReversedProjection(float fovY, float aspect, float near, float far, Vector2 jitter)
    {
        float ys = 1f / MathF.Tan(fovY * 0.5f), xs = ys / aspect;
        (float a, float b) = WorldDepth.Decode(near, far);
        return new Matrix4x4(xs, 0f, 0f, 0f, 0f, ys, 0f, 0f, -jitter.X, -jitter.Y, b, -1f, 0f, 0f, a, 0f);
    }

    /// <summary>The convention as a LIBRARY, for the stages that correct the field while they draw their own
    /// class -- grass and particles. One text, so a late writer cannot disagree with the two stages above.</summary>
    internal static string MotionOut => ShaderSource.Get("cx_motionout.glsl");

    /// <summary>Off-device: the stage text carries its convention and its bounds, and the shared structs match
    /// Rust's. The history's literal sequences are Rust's tests (<c>cx_alloy::motion::tests</c>).</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);
        check.Expect(CameraFs.Contains("prev.xy / prev.w - (ndc.xy - uJitter)"), "motion is previous minus current (FSR2's convention), the current unjittered");
        check.Expect(AlloyRenderer.MotionFs.Contains("vPrev.xy / vPrev.w - (vCur.xy / vCur.w - uJitter)") && AlloyRenderer.MotionVs.Contains(AlloyRenderer.ClipExpr)
          && AlloyRenderer.MotionVs.Contains("invariant gl_Position;") && AlloyRenderer.MotionVs.Contains("uPrevVP * d.prev * vec4(p, 1.0)"),
          "the mover sweep (#392) shares the convention, and its clip position is the prepass's exact text");
        check.Expect(AlloyRenderer.MotionVs.Contains("if (bb >= 0) gl_Position = uVP * d.model * pos;")
          && AlloyRenderer.MotionVs.Contains($"binding = {AlloyRenderer.BindBonesPrev})")
          && AlloyRenderer.MotionVs.Contains("uPrevVP * d.prev * (CxPrevSkinMat(bb) * vec4(aPos, 1.0))"),
          "a skinned mover (CX-26) takes the prepass's skinned clip text and last frame's palette");
        check.Expect(AlloyRenderer.MotionVs.Contains($"binding = {AlloyRenderer.BindDanglyPrev})")
          && AlloyRenderer.MotionVs.Contains("int k = gl_VertexID - gl_BaseVertex;") && AlloyRenderer.MotionVs.Contains("k < uDangly.y"),
          "a dangly mover (CX-26) reads its own vertex's pre-solve position, bounded by the snapshot");
        check.Expect(RustHost.P17AcRecordSafe(AlloyRenderer.MotionVs, "CxDraw", AlloyRenderer.DrawFloats),
          "the mover stage's CxDraw declaration does not add up to the record stride C# stages");
        check.Expect(CameraFs.Contains("abs(prev.w) < 1e-6") && CameraFs.Contains("isnan(v)") && CameraFs.Contains("clamp(v, -uSize, uSize)"),
          "no NaN and no unbounded value leaves the stage");
        check.Expect(CameraFs.Contains("vec4(vUV * 2.0 - 1.0, d, 1.0)"), "the reversed depth is the folded projection's NDC z");
        check.Expect(MotionOut.Contains("(prev.xy / prev.w - (cur.xy / cur.w - uJitter)) * 0.5 * uSize")
          && MotionOut.Contains("isnan(v)") && MotionOut.Contains("clamp(v, -uSize, uSize)"),
          "the library the late writers share carries the two fullscreen stages' convention and their bounds");
        check.Expect((int)PassId.GrassOwned < (int)PassId.PostProcess && (int)PassId.ParticlesOwned < (int)PassId.PostProcess,
          "grass and particles draw before the one site that corrects the field, so the sweep there sees this frame's own");
        check.Expect(RustHost.cxrs_alloy_motion_abi_size(0) == (nuint)sizeof(RustAlloyMotionFrame)
          && RustHost.cxrs_alloy_motion_abi_size(1) == (nuint)sizeof(RustAlloyMotionOut)
          && RustHost.cxrs_alloy_motion_abi_size(2) == (nuint)Unsafe.SizeOf<MotionCamBlock>(),
          "the frame, the answer and the block are the size Rust reads and writes");
        SkyDomeCheck(check);
        var d = new System.Collections.Generic.List<float>();
        for (int i = 0; i < 120; i++) d.Add(87f);
        for (int i = 0; i < 4; i++) d.Add(300f);
        for (int i = 0; i < 8; i++) d.Add(5f);
        float r = AlloyRenderer.SkyDomeRadius(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(d));
        check.Expect(r == 87f && AlloyRenderer.SkyDomeRadius([]) == 0f,
          FormattableString.Invariant($"the dome's radius is its vertices' median distance from where it is parked: {r:F1} m, not the sun card's 300 or the ring's 5"));
        log.Info(check.Ok ? "MotionVectors.SelfCheck: passed" : "MotionVectors.SelfCheck: FAILED");
        return check.Ok;
    }

    /// <summary>One camera of the dome cases: where the eye is, where it looks, and the player the dome is parked on.</summary>
    internal readonly record struct SkyCam(Vector3 Eye, Vector3 Look, Vector3 Focus);

    /// <summary>The CPU's own reprojection of a sky pixel (post.dlssskymv's oracle), in double and off the cameras' own terms
    /// (no matrix is inverted): the pixel's ray through the clean NDC <c>ndc - jitter</c> leaves the sphere of radius
    /// <paramref name="radius"/> around this frame's player; last frame that point of the dome sat one player step back, and
    /// last frame's camera saw it at its own NDC. Render pixels, prev minus current, as the stages write it.</summary>
    internal static Vector2 SkyTruth(Vector2 ndc, Vector2 jitter, in SkyCam now, in SkyCam was, double radius, double fovY, Vector2 size)
    {
        double ty = Math.Tan(fovY * 0.5), tx = ty * size.X / size.Y;
        static (double, double, double) D(Vector3 v) => (v.X, v.Y, v.Z);
        static (double, double, double) Sub((double, double, double) a, (double, double, double) b) => (a.Item1 - b.Item1, a.Item2 - b.Item2, a.Item3 - b.Item3);
        static double Dot((double, double, double) a, (double, double, double) b) => a.Item1 * b.Item1 + a.Item2 * b.Item2 + a.Item3 * b.Item3;
        static (double, double, double) Cross((double, double, double) a, (double, double, double) b)
            => (a.Item2 * b.Item3 - a.Item3 * b.Item2, a.Item3 * b.Item1 - a.Item1 * b.Item3, a.Item1 * b.Item2 - a.Item2 * b.Item1);
        static (double, double, double) Unit((double, double, double) a) { double l = Math.Sqrt(Dot(a, a)); return (a.Item1 / l, a.Item2 / l, a.Item3 / l); }
        static ((double, double, double) F, (double, double, double) R, (double, double, double) U) Basis(in SkyCam c)
        {
            var f = Unit(Sub(D(c.Look), D(c.Eye)));
            var r = Unit(Cross(f, (0.0, 0.0, 1.0)));
            return (f, r, Cross(r, f));
        }
        var (f1, r1, u1) = Basis(now);
        double cx = ndc.X - jitter.X, cy = ndc.Y - jitter.Y;
        var dir = (f1.Item1 + cx * tx * r1.Item1 + cy * ty * u1.Item1, f1.Item2 + cx * tx * r1.Item2 + cy * ty * u1.Item2,
                   f1.Item3 + cx * tx * r1.Item3 + cy * ty * u1.Item3);
        var oc = Sub(D(now.Eye), D(now.Focus));
        double a = Dot(dir, dir), b = Dot(oc, dir), c = Dot(oc, oc) - radius * radius;
        double t = (-b + Math.Sqrt(b * b - a * c)) / a;
        var step = Sub(D(now.Focus), D(was.Focus));
        var x = (now.Eye.X + t * dir.Item1 - step.Item1, now.Eye.Y + t * dir.Item2 - step.Item2, now.Eye.Z + t * dir.Item3 - step.Item3);
        var (f0, r0, u0) = Basis(was);
        var rel = Sub(x, D(was.Eye));
        double z = Dot(rel, f0);
        double px = Dot(rel, r0) / z / tx, py = Dot(rel, u0) / z / ty;
        return new Vector2((float)((px - cx) * 0.5 * size.X), (float)((py - cy) * 0.5 * size.Y));
    }

    /// <summary>A camera's view-projection as the frame builds it: look-at, z up, the reversed projection sheared by the jitter.</summary>
    internal static Matrix4x4 SkyCamVp(in SkyCam c, float fovY, Vector2 size, float near, float far, Vector2 jitter)
        => Matrix4x4.CreateLookAt(c.Eye, c.Look, Vector3.UnitZ) * ReversedProjection(fovY, size.X / size.Y, near, far, jitter);

    /// <summary>The sky arm (post.dlssskymv) on the CPU through the stage's own arithmetic against <see cref="SkyTruth"/>, the
    /// eye 10 m behind the player, seven camera moves under domes of 80 m and 200 m and the CX sky engine's, at infinity: within
    /// 0.01 px everywhere, never worse than the far-plane arm (beyond 0.005 px of float noise where that is exact too); with no
    /// dome staged, and off the sky, that arm's very vector.</summary>
    private static void SkyDomeCheck(Checker check)
    {
        var size = new Vector2(2226f, 1196f);
        const float Near = 0.1f, Far = 80f, Fov = MathF.PI / 3f;
        check.Expect(CameraFs.Contains("if (d <= 0.0 && uSkyDome.w > 0.0)") && CameraFs.Contains("vec4 p = uPrevVP * vec4(eye + t * dir - uSkyStep.xyz, 1.0);")
                  && CameraFs.Contains("(p.xy / p.w - (ndc.xy - uJitter)) * 0.5 * uSize"),
          "the sky arm (post.dlssskymv) is gated by the dome's radius alone, the jitter taken out as for any point");
        Vector3 focus = new(10f, 30f, 0f);
        static float Deg(float d) => d * MathF.PI / 180f;
        static SkyCam Behind(Vector3 f, float dist, float yaw, float pitch)
            => new(f + new Vector3(-MathF.Sin(yaw) * MathF.Cos(pitch), -MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(pitch)) * dist, f, f);
        SkyCam c0 = Behind(focus, 10f, 0f, Deg(35f));
        Vector3 walk = new(0.05f, 0.03f, 0f);
        (string What, SkyCam Now, Vector2 Jitter)[] cases =
        [
            ("a walk", new SkyCam(c0.Eye + walk, c0.Look + walk, c0.Focus + walk), Vector2.Zero),
            ("an orbit of 0.75 degrees", Behind(focus, 10f, Deg(0.75f), Deg(35f)), Vector2.Zero),
            ("a zoom of 0.15 m", Behind(focus, 9.85f, 0f, Deg(35f)), Vector2.Zero),
            ("a tilt of 0.5 degrees", Behind(focus, 10f, 0f, Deg(35.5f)), Vector2.Zero),
            ("an orbit while walking", Behind(focus + walk, 10f, Deg(0.5f), Deg(35f)), Vector2.Zero),
            ("a turn in place", new SkyCam(c0.Eye, c0.Eye + Vector3.Transform(c0.Look - c0.Eye, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Deg(0.5f))), c0.Focus),
             Vector2.Zero),
            ("the jitter alone", c0, new Vector2(0.0004f, -0.0003f)),
        ];
        Matrix4x4 prev = SkyCamVp(c0, Fov, size, Near, Far, Vector2.Zero);
        foreach (float radius in (ReadOnlySpan<float>)[80f, 200f, AlloyRenderer.SkyDomeFar])
            foreach (var (what, now, jitter) in cases)
            {
                Matrix4x4.Invert(SkyCamVp(now, Fov, size, Near, Far, jitter), out Matrix4x4 inv);
                var dome = new Vector4(now.Focus, radius);
                Vector3 step = now.Focus - c0.Focus;
                float worst = 0f, stockWorst = 0f, moved = 0f;
                for (int gy = 0; gy < 7; gy++)
                    for (int gx = 0; gx < 9; gx++)
                    {
                        var ndc = new Vector2(-0.9f + gx * 0.225f, -0.9f + gy * 0.3f) + jitter;
                        Vector2 truth = SkyTruth(ndc, jitter, now, c0, radius, Fov, size);
                        Vector2 arm = CameraVecCpu(ndc, 0f, inv, prev, jitter, size, sky: true, dome, step);
                        Vector2 stock = CameraVecCpu(ndc, 0f, inv, prev, jitter, size, sky: false);
                        worst = MathF.Max(worst, Vector2.Distance(arm, truth));
                        stockWorst = MathF.Max(stockWorst, Vector2.Distance(stock, truth));
                        moved = MathF.Max(moved, truth.Length());
                    }
                check.Expect(worst < 0.01f && (worst <= stockWorst || worst < 0.005f),
                  FormattableString.Invariant($"{what} under a {radius:F0} m dome: the sky arm is {worst:G3} px off the CPU's reprojection (the sky moves up to {moved:F2} px), the stock arm {stockWorst:G3} px"));
            }
        // no dome staged (an interior, a refused sky): the stock arm's very vector; and a pixel off the sky likewise
        SkyCam orbit = Behind(focus, 10f, Deg(0.75f), Deg(35f));
        Matrix4x4.Invert(SkyCamVp(orbit, Fov, size, Near, Far, Vector2.Zero), out Matrix4x4 invO);
        var at = new Vector2(0.3f, 0.4f);
        Vector2 none = CameraVecCpu(at, 0f, invO, prev, Vector2.Zero, size, sky: true, default, default);
        Vector2 noneStock = CameraVecCpu(at, 0f, invO, prev, Vector2.Zero, size, sky: false);
        Vector2 off = CameraVecCpu(at, 0.37f, invO, prev, Vector2.Zero, size, sky: true, new Vector4(focus, 80f), default);
        Vector2 offStock = CameraVecCpu(at, 0.37f, invO, prev, Vector2.Zero, size, sky: false);
        check.Expect(none.X.Equals(noneStock.X) && none.Y.Equals(noneStock.Y) && none.Length() > 0f && off.X.Equals(offStock.X) && off.Y.Equals(offStock.Y),
          "with no dome staged, and off the sky, the arm is the stock arm's very vector");
    }
}
