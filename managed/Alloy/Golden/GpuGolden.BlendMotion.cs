using System;
using System.Numerics;
using System.Text;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// G1, <c>post.dlssfxmv</c> on the device: a player who walks in faint wings with the camera behind him, drawn by the frame's own passes.
/// The wings stand over the open sky, a still wall, his own body, which turns as it walks, and a denser layer that moves by itself.
/// Oracle: each pixel's ray against the quads, written out here, and the last camera's view of where that very point stood.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The fixture's size, a whole number of the readback's 8x8 groups.</summary>
    private const int BmW = 256, BmH = 128;

    /// <summary>The wings' diffuse, one texel a band: whole, 70 %, 35 % and 10 % opaque.</summary>
    private static readonly byte[] BmBands = [255, 179, 89, 26];

    /// <summary>The wings, 10 m wide: where the left edge stands, its fade, and whether it is lit. The faded one has a band just under
    /// half; the lit one keeps the 0.2 on every frame.</summary>
    private static readonly (float X, float Fade, bool Lit)[] BmWings = [(-18f, 1f, false), (-5f, 0.7f, false), (8f, 1f, true)];

    /// <summary>The scene's parts in the order they are staged: the wall, the body and the layer, then the wings; and the sky, no part.</summary>
    private const int BmSky = -1, BmWall = 0, BmBody = 1, BmLayer = 2, BmFirstWing = 3;

    /// <summary>What a pixel of the field holds: a wing's own motion, that of what stands behind a faint one, or that of what no wing
    /// covers from 0.2 on.</summary>
    private enum BmKind : byte { Own, OverSky, OverWall, OverBody, OverLayer, Open }

    private const int BmKinds = (int)BmKind.Open + 1;

    /// <summary>The runs. Only the first is the player's frame; the last two lack what the cut reads.</summary>
    private static readonly AlloyRenderer.BlendMotionRun[] BmRuns =
    [
        new("DLSS's frame", Dlss: true, Knob: true, Ids: true, Front: true, Dome: true),
        new("FSR's frame", Dlss: false, Knob: true, Ids: true, Front: true, Dome: false),
        new("DLSS's frame with post.dlssfxmv off", Dlss: true, Knob: false, Ids: true, Front: true, Dome: false),
        new("DLSS's frame without vis-IDs", Dlss: true, Knob: true, Ids: false, Front: true, Dome: false),
        new("DLSS's frame with no front depth", Dlss: true, Knob: true, Ids: true, Front: false, Dome: false),
    ];

    private static PipelineId BmPackStage(VkBackend vk) => GoldCompute(vk, VelocityPack(BmW), "golden blend motion readback");

    /// <summary>Under half a pixel a moving see-through part leaves it the motion of what stands behind, on a frame DLSS rebuilds and only
    /// there: the camera's for the sky and the wall, its own for the body and for the layer.</summary>
    private static void BlendMotionSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        var px = new Rgba8[BmBands.Length];
        for (int k = 0; k < px.Length; k++) px[k] = new Rgba8(255, 255, 255, BmBands[k]);
        uint tex = VkTextures.NewName();
        ImageId img = VkTextures.Create(vk, tex, Format.Rgba8, BmBands.Length, 1, 1, false,
                                        new SamplerDesc(Filter.Nearest, Filter.Nearest, MipMode.None, Wrap.Clamp), "golden blend motion bands");
        PipelineId pack = BmPackStage(vk);
        BufferId read = vk.CreateBuffer(new BufferDesc((long)BmW * BmH * sizeof(uint), BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device, "golden blend motion read"));
        try
        {
            bool made = !img.IsNull && !pack.IsNull && !read.IsNull && vk.Upload(img, 0, 0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(px.AsSpan()));
            check.Expect(made, "G1: the wings' texture and the readback were made (logged above)");
            if (made) BmRun(vk, check, log, BmScene(tex), pack, read);
        }
        finally { vk.Destroy(read); vk.Destroy(pack); VkTextures.Forget(tex); }
    }

    /// <summary>The scene. The player takes a step of a metre and the camera takes it with him, turning a little, while his wings and the
    /// layer beat against it: behind a faint wing every wrong answer lies a pixel and more from the right one.</summary>
    private static AlloyRenderer.BlendMotionScene BmScene(uint tex)
    {
        var size = new Vector2(BmW, BmH);
        Vector3 walk = new(0.9f, 0.35f, 0.25f), eye = new(0f, 0f, 10f), focus = new(0f, 3.6f, -2f);
        var jitter = new Vector2(0.0031f, -0.0047f);
        Matrix4x4 Camera(Vector3 at, Vector3 look, Vector2 by) => Matrix4x4.CreateLookAt(at, look, Vector3.UnitY)
            * MotionVectors.ReversedProjection(MathF.PI / 2f, size.X / size.Y, AlloyRenderer.BlendMotionNear, AlloyRenderer.BlendMotionFar, by);
        // a quad's lower left corner and its size
        static Matrix4x4 At(float x, float y, float z, float w, float h) => Matrix4x4.CreateScale(w, h, 1f) * Matrix4x4.CreateTranslation(x, y, z);
        // the same turned about its middle, a step back
        static Matrix4x4 Was(in Matrix4x4 now, Matrix4x4 turn, Vector3 step)
        {
            Vector3 mid = Vector3.Transform(new Vector3(0.5f, 0.5f, 0f), now);
            return now * Matrix4x4.CreateTranslation(-mid) * turn * Matrix4x4.CreateTranslation(mid - step);
        }
        static float Deg(float d) => d * MathF.PI / 180f;
        var parts = new AlloyRenderer.BlendMotionPart[BmFirstWing + BmWings.Length];
        Matrix4x4 wall = At(-40f, -20f, -6f, 80f, 28f), body = At(-26f, 1.8f, -2f, 52f, 3.6f), layer = At(-24f, -5.5f, -1f, 48f, 3.3f);
        parts[BmWall] = new(wall, wall, 1f, AlloyClass.Opaque, Lit: true, 0);
        parts[BmBody] = new(body, Was(body, Matrix4x4.CreateRotationZ(Deg(-2f)), walk + new Vector3(0.1f, -0.2f, 0.05f)), 1f, AlloyClass.Opaque, Lit: true, 0);
        parts[BmLayer] = new(layer, Was(layer, Matrix4x4.CreateRotationX(Deg(4f)), walk - new Vector3(0.4f, 0.1f, 0.1f)), 0.7f, AlloyClass.Blended, Lit: false, 0);
        for (int k = 0; k < BmWings.Length; k++)
        {
            Matrix4x4 wing = At(BmWings[k].X, -8f, 0f, 10f, 16f);
            parts[BmFirstWing + k] = new(wing, Was(wing, Matrix4x4.CreateRotationY(Deg(3f)), walk - new Vector3(0.3f, -0.25f, -0.1f)),
                                         BmWings[k].Fade, AlloyClass.Blended, BmWings[k].Lit, tex);
        }
        return new AlloyRenderer.BlendMotionScene(parts, Camera(eye, Vector3.Zero, jitter), Camera(eye, Vector3.Zero, Vector2.Zero),
                                                  Camera(eye - walk, new Vector3(0.15f, -0.1f, 0f) - walk, Vector2.Zero), jitter, focus, focus - walk, 80f);
    }

    private static void BmRun(VkBackend vk, Checker check, ExtenderLog log, AlloyRenderer.BlendMotionScene scene, PipelineId pack, BufferId read)
    {
        AlloyRenderer.BlendMotionTexel[][]? got = AlloyRenderer.VkBlendMotionFixture(vk, log, BmW, BmH, scene, BmRuns, pack, read, out string why);
        check.Expect(got != null, $"G1: the blend motion fixture ran ({why})");
        if (got == null) return;
        // which way the image's rows run against NDC y: FSR's frame, whose every pixel the cut leaves alone, decides
        bool up = BmJudge(scene, BmRuns[1], got[1], up: true).AllOff <= BmJudge(scene, BmRuns[1], got[1], up: false).AllOff;
        var said = new StringBuilder();
        for (int r = 0; r < BmRuns.Length; r++)
        {
            AlloyRenderer.BlendMotionRun run = BmRuns[r];
            BmTally t = BmJudge(scene, run, got[r], up);
            check.Expect(t.N[(int)BmKind.Own] > 0 && t.Off[(int)BmKind.Own] == 0,
                $"G1: on {run.Name} an unlit wing writes its own motion from {(BmCuts(run) ? "half" : "0.2")} of the pixel on, the lit one from 0.2 ({t.Say(BmKind.Own)})");
            check.Expect(t.N[(int)BmKind.Open] > 0 && t.Off[(int)BmKind.Open] == 0, $"G1: on {run.Name} what no wing covers from 0.2 on moves as it did ({t.Say(BmKind.Open)})");
            for (BmKind k = BmKind.OverSky; k <= BmKind.OverLayer; k++)
                check.Expect(BmCuts(run) ? t.N[(int)k] > 0 && t.Off[(int)k] == 0 : t.N[(int)k] == 0,
                    $"G1: on {run.Name} a wing under half the pixel leaves it the motion of what stands behind, {k} ({t.Say(k)})");
            if (r == 0)
            {
                check.Expect(t.Apart > 0.5f, FormattableString.Invariant($"G1: over every surface the motion a still point has at the wing's distance, and the wing's own, lie well off the right one ({t.Apart:F2} px at least)"));
                said.Append(FormattableString.Invariant($"{t.N[(int)BmKind.Own]} pixels its own; behind a faint wing {t.N[(int)BmKind.OverSky]} the sky's, {t.N[(int)BmKind.OverWall]} the wall's, "))
                    .Append(FormattableString.Invariant($"{t.N[(int)BmKind.OverBody]} the walking body's, {t.N[(int)BmKind.OverLayer]} the layer's, at most {t.Worst:G3} px off, the wing's own distance at least {t.Apart:F2} px"));
            }
        }
        bool same = got[1].AsSpan().SequenceEqual(got[2]), aside = got[4].AsSpan().SequenceEqual(got[2]);
        check.Expect(same && !got[0].AsSpan().SequenceEqual(got[1]), "G1: with post.dlssfxmv off DLSS is handed FSR's vectors bit for bit, and with it on it is not");
        check.Expect(aside, "G1: with no front depth the setting stands aside, the bits of the frame with it off");
        log.Info($"GpuGolden: blend motion ran -- a walk with the camera behind: {said}; FSR's and the knob off the same bits: {same}, and with no front depth: {aside}");
    }

    /// <summary>Does <paramref name="run"/> cut the unlit wings at half: a frame DLSS rebuilds, the setting on, what stands behind known?</summary>
    private static bool BmCuts(AlloyRenderer.BlendMotionRun run) => run is { Dlss: true, Knob: true, Front: true };

    /// <summary>What the pixels of a run hold: how many of each <see cref="BmKind"/>, how many of them are off, the worst of those that are not;
    /// and behind faint wings, how near the closest wrong answer comes.</summary>
    private sealed class BmTally
    {
        public readonly int[] N = new int[BmKinds], Off = new int[BmKinds];
        public float Worst, Apart = float.MaxValue;
        public int AllOff;

        public string Say(BmKind k) => $"{Off[(int)k]} of {N[(int)k]} pixels do not";
    }

    /// <summary>Every pixel a pixel and a half clear of the edges of all it could meet, against what it must hold in <paramref name="run"/>.</summary>
    private static BmTally BmJudge(AlloyRenderer.BlendMotionScene scene, AlloyRenderer.BlendMotionRun run, AlloyRenderer.BlendMotionTexel[] v, bool up)
    {
        var t = new BmTally();
        var size = new Vector2(BmW, BmH);
        AlloyRenderer.BlendMotionPart[] parts = scene.Parts;
        Matrix4x4.Invert(scene.Vp, out Matrix4x4 inv);
        var local = new Matrix4x4[parts.Length];
        for (int k = 0; k < parts.Length; k++) Matrix4x4.Invert(parts[k].Model, out local[k]);
        for (int i = 0; i < v.Length; i++)
        {
            Vector2 at = new(i % BmW + 0.5f, i / BmW + 0.5f), ndc = Ndc(at);
            BmSeen s = Look(ndc);
            if (Look(Ndc(at + new Vector2(-1.5f, -1.5f))).Key != s.Key || Look(Ndc(at + new Vector2(1.5f, -1.5f))).Key != s.Key
                || Look(Ndc(at + new Vector2(-1.5f, 1.5f))).Key != s.Key || Look(Ndc(at + new Vector2(1.5f, 1.5f))).Key != s.Key) continue;
            float cover = s.Wing < 0 ? 0f : BmBands[s.Band] / 255f * parts[s.Wing].Fade;
            bool own = cover >= (s.Wing >= 0 && BmCuts(run) && !parts[s.Wing].Lit ? 0.5f : 0.2f), faint = !own && cover >= 0.2f;
            BmKind kind = own ? BmKind.Own : !faint ? BmKind.Open
                        : s.Behind switch { BmSky => BmKind.OverSky, BmWall => BmKind.OverWall, BmBody => BmKind.OverBody, _ => BmKind.OverLayer };
            // a mover nobody named moves as a still point there does
            Vector2 want = own ? Step(s.Wing, s.WingUv, moved: true)
                         : s.Behind == BmSky ? MotionVectors.CameraVecCpu(ndc, 0f, inv, scene.PrevVp, scene.Jitter, size, sky: run is { Dlss: true, Dome: true },
                                                                         new Vector4(scene.Focus, scene.Radius), scene.Focus - scene.FocusWas)
                         : Step(s.Behind, s.BehindUv, moved: !faint || run.Ids);
            float off = Vector2.Distance(new Vector2((float)v[i].X, (float)v[i].Y), want);
            t.N[(int)kind]++;
            // what the halves of the target can be off by, and the float maths of either side
            if (off < SmHalfStep(want.Length()) + SmTol) t.Worst = MathF.Max(t.Worst, off);
            else { t.Off[(int)kind]++; t.AllOff++; }
            if (faint)
                t.Apart = MathF.Min(t.Apart, MathF.Min(Vector2.Distance(want, Step(s.Wing, s.WingUv, moved: false)), Vector2.Distance(want, Step(s.Wing, s.WingUv, moved: true))));

            // where the last camera saw the point of part `part` at `uv`, less where this one sees it, the jitter out
            Vector2 Step(int part, Vector2 uv, bool moved)
            {
                Vector4 p = Vector4.Transform(Vector4.Transform(new Vector4(uv, 0f, 1f), moved ? parts[part].Prev : parts[part].Model), scene.PrevVp);
                return (new Vector2(p.X, p.Y) / p.W - (ndc - scene.Jitter)) * 0.5f * size;
            }
        }
        return t;

        Vector2 Ndc(Vector2 px) => new(px.X / BmW * 2f - 1f, up ? px.Y / BmH * 2f - 1f : 1f - px.Y / BmH * 2f);

        // the first wing the ray meets, and the first of the others, which stand nearest first from the layer back
        BmSeen Look(Vector2 ndc)
        {
            Vector4 a = Vector4.Transform(new Vector4(ndc, 1f, 1f), inv), b = Vector4.Transform(new Vector4(ndc, 0f, 1f), inv);
            Vector3 near = new Vector3(a.X, a.Y, a.Z) / a.W, far = new Vector3(b.X, b.Y, b.Z) / b.W;
            var s = new BmSeen { Wing = -1, Behind = BmSky };
            for (int k = BmFirstWing; k < parts.Length && s.Wing < 0; k++)
                if (Hit(k, out Vector2 uv)) (s.Wing, s.WingUv, s.Band) = (k, uv, Math.Min((int)(uv.X * BmBands.Length), BmBands.Length - 1));
            for (int k = BmLayer; k >= BmWall && s.Behind == BmSky; k--)
                if (Hit(k, out Vector2 uv)) (s.Behind, s.BehindUv) = (k, uv);
            return s;

            bool Hit(int k, out Vector2 uv)
            {
                Vector3 p = Vector3.Transform(near, local[k]), q = Vector3.Transform(far, local[k]), m = Vector3.Lerp(p, q, p.Z / (p.Z - q.Z));
                uv = new Vector2(m.X, m.Y);
                return uv is { X: >= 0f and <= 1f, Y: >= 0f and <= 1f };
            }
        }
    }

    /// <summary>What a pixel's ray meets: the wing and the band of it, the nearest of what stands behind the wings, and where on each.</summary>
    private struct BmSeen
    {
        public int Wing, Band, Behind;
        public Vector2 WingUv, BehindUv;
        public readonly (int, int, int) Key => (Wing, Band, Behind);
    }
}
