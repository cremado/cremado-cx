using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Engine;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The blend motion golden's fixture (<c>post.dlssfxmv</c>): quads staged as the route stages such parts and drawn by the frame's
/// own passes, a frame after one from another camera -- the prepass with its vis-IDs, the blended class's front depth and the depth
/// it lays, then the velocity pass whole.</summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>One quad: the unit square under its model now and a frame ago, two places for a mover; its fade, its class, whether it is
    /// lit; and its diffuse, whose alpha is its coverage. 0 is none: then its fade alone is.</summary>
    internal readonly record struct BlendMotionPart(Matrix4x4 Model, Matrix4x4 Prev, float Fade, AlloyClass Cls, bool Lit, uint Tex)
    {
        internal bool Moves => Model != Prev;
    }

    /// <summary>The scene: its quads, the opaque ones first; this frame's camera with its jitter and without, and the last frame's; and the
    /// sky's dome of <see cref="Radius"/> metres, parked on the player's place in either.</summary>
    internal sealed record BlendMotionScene(BlendMotionPart[] Parts, Matrix4x4 Vp, Matrix4x4 VpClean, Matrix4x4 PrevVp, Vector2 Jitter,
                                            Vector3 Focus, Vector3 FocusWas, float Radius);

    /// <summary>One run: a frame DLSS rebuilds or not, <c>post.dlssfxmv</c>, and whether the frame has its vis-IDs, the blended class's front
    /// depth and a sky's dome.</summary>
    internal readonly record struct BlendMotionRun(string Name, bool Dlss, bool Knob, bool Ids, bool Front, bool Dome);

    /// <summary>One velocity texel, as the readback stage packs the target's two halves.</summary>
    internal readonly record struct BlendMotionTexel(Half X, Half Y);

    /// <summary>The first owned slot the fixture takes, one a part, clear of the other fixtures'; and the frame number it counts from, far
    /// past any the game reaches, so nothing it stamps is ever taken for a frame's.</summary>
    private const int BlendMotionSlot = 1300, BlendMotionSeq = 1 << 30;

    /// <summary>The planes of the scene's cameras.</summary>
    internal const float BlendMotionNear = 0.5f, BlendMotionFar = 100f;

    private const ulong BlendMotionContent = 0x626c_656e_646d_0000UL;   // not-an-offset: "blendm" -- a content key

    /// <summary>The velocity target after each of <paramref name="runs"/> of <paramref name="scene"/>, packed into
    /// <paramref name="read"/> by <paramref name="pack"/>. Null, with <paramref name="why"/>, when a step was refused; everything it
    /// touches is back when it returns.</summary>
    internal static BlendMotionTexel[][]? VkBlendMotionFixture(VkBackend vk, ExtenderLog log, int w, int h, BlendMotionScene scene,
                                                               ReadOnlySpan<BlendMotionRun> runs, PipelineId pack, BufferId read, out string why)
    {
        why = "";
        if (_capturing) { why = "a capture is running"; return null; }
        if (!VkFixtureEnsure(vk, w, h, log) || !MeshArena.ResetForCheck()) { why = "the colour pass or the arena refused"; return null; }
        BlendMotionPart[] parts = scene.Parts;
        int range = 0, recipe = -1, placed = 0;
        using var pins = new UniformPins();
        try
        {
            range = MeshArena.AcquireRaw(BlendMotionContent, MeshArena.Fmt.Static, 4, WorldFixtureQuad(), WorldFixtureIdx, WorldFixtureIdx.Length,
                                         null, 0, null, 0, Vector3.Zero, new Vector3(1f, 1f, 0f));
            if (range <= 0) { why = "the arena refused the quad"; return null; }
            MeshArena.VkPumpForCheck(vk);
            MeshArena.FakeResidentForCheck(MeshArena.Fmt.Static);
            if (!MeshArena.Draw(range, 0, out int baseVertex, out nint off, out int count, out _)) { why = "the quad did not publish"; return null; }
            // a recipe drawing the quad, so the movers read as the database's slots the sweep takes
            recipe = DrawRecipe.FlagsForCheck(default);
            if (recipe < 0) { why = "the recipe table is full"; return null; }
            DrawRecipe.RangeForCheck(recipe, range);
            VkMvState sweep = VkMvOwner(vk);
            // a device another golden opened and closed since the sweep was last drawn took its registered programs along, and batches of
            // a program nobody knows sit out: made again
            VkMvDropPrograms(vk);
            if (!VkMvEnsure(vk, sweep, log) || !VkMvCutEnsure(vk, sweep, log)) { why = "a sweep's program was refused"; return null; }

            BlendMotionHold(pins, scene, sweep);
            for (int d = 0; d < parts.Length; d++)
            {
                BlendMotionPart p = parts[d];
                int i = BlendMotionSlot + d;
                if (!PlaceFixture(i, 0, d, p.Model)) { why = $"slot {i} is taken"; return null; }
                placed++;
                _dData[i] = new DrawRecordBlock
                {
                    Model = p.Model, Prev = p.Prev, Cos = 1f, Alpha = p.Fade, DifR = 1f, DifG = 1f, DifB = 1f,
                    // an env-mapped record's diffuse alpha is no coverage: one with no diffuse is laid and swept by its fade alone
                    Slots = p.Tex == 0 ? EnvSlot : 0, FeatY = -1f, FeatZ = -1f, FeatW = DrawRecordBlock.EncodeFeatW(dangly: false, uvSets: false),
                };
                _dTexH[i] = default;
                _dTexH[i][0] = p.Tex;
                int at = d;
                pins.Hold((_dSlot[at], _dSrc[at]), v => (_dSlot[at], _dSrc[at]) = v,
                          (i, new CullSrcRec { IndexCount = (uint)count, FirstIndex = (uint)(off / sizeof(ushort)), BaseVertex = (uint)baseVertex, Slot = (uint)i, Batch = (uint)at }));
                pins.Hold(_batch[at], v => _batch[at] = v, new Batch
                {
                    Start = d, Len = 1, Vao = (int)MeshArena.Fmt.Static, Cls = (byte)p.Cls, Lit = p.Lit, NoCull = true,
                    Src = Issue.AuroraSrcAlpha, Dst = Issue.AuroraOneMinusSrcAlpha,
                });
                if (!p.Moves) continue;
                int m = _mvN++;
                pins.Hold(_mvDraw[m], v => _mvDraw[m] = v,
                          new MoverDraw { Draw = d, Test = p.Cls == AlloyClass.Opaque ? WorldDepth.NearerOrEqual : CompareOp.Equal });
            }
            var got = new BlendMotionTexel[runs.Length][];
            for (int r = 0; r < runs.Length; r++)
            {
                got[r] = new BlendMotionTexel[w * h];
                // twice, so the second sees built pipelines
                for (int pass = 0; pass < 2; pass++)
                    if (!BlendMotionFrame(vk, log, w, h, scene, runs[r], recipe, pack, read, got[r])) { why = $"recording {runs[r].Name} was refused (logged above)"; return null; }
            }
            return got;
        }
        finally
        {
            _vkWorld.Collecting = false;
            vk.WaitSubmitted();
            MotionVectors.Revoke();
            for (int d = 0; d < placed; d++) { ClearFixture(BlendMotionSlot + d); _dTexH[BlendMotionSlot + d] = default; }
            if (recipe >= 0) { DrawRecipe.RangeForCheck(recipe, -1); DrawRecipe.ReleaseForCheck(recipe); }
            if (range > 0) MeshArena.Release(range);
            MeshArena.FrameEdgeForCheck();
            MeshArena.VkForgetForCheck();
            MeshArena.ResetForCheck();
            _vkc.DirtyAll = true;
        }
    }

    /// <summary>The settings, the counts and the frame state a frame over <paramref name="scene"/> would have, held until
    /// <paramref name="pins"/> goes.</summary>
    private static void BlendMotionHold(UniformPins pins, BlendMotionScene scene, VkMvState sweep)
    {
        int n = scene.Parts.Length, opaque = Array.FindIndex(scene.Parts, static p => p.Cls != AlloyClass.Opaque);
        foreach (Knob<bool> k in (Knob<bool>[])[Renderer.Prepass, Renderer.PrepassFeat, Renderer.PrepassKey, Renderer.IdTarget, Renderer.BlendDepth,
                                                Post.DlssFxMv, Post.DlssSkyMv])
            pins.Hold(k.V, k.SetTransient, true);
        pins.Hold(Renderer.Oit.V, Renderer.Oit.SetTransient, 1);
        pins.Hold(_recOwnCap, static v => _recOwnCap = v, Math.Max(_recOwnCap, BlendMotionSlot + n));
        pins.Hold((_drawN, _gCutoutStart, _gA2cStart, _gOpaqueEnd, _gBlendEnd, _gWaterEnd, _gAddEnd),
                  static v => (_drawN, _gCutoutStart, _gA2cStart, _gOpaqueEnd, _gBlendEnd, _gWaterEnd, _gAddEnd) = v, (n, opaque, opaque, opaque, n, n, n));
        bool[] prepassed = _gPrepassed[..n];
        pins.Hold(prepassed, static v => v.CopyTo(_gPrepassed, 0), prepassed);
        pins.Hold((_mvN, _mvDangly, _passFrustumOk), static v => (_mvN, _mvDangly, _passFrustumOk) = v, (0, false, false));
        pins.Hold(_frameSeq, static v => _frameSeq = v, BlendMotionSeq);
        pins.Hold((PostChain.JitterX, PostChain.JitterY), static v => (PostChain.JitterX, PostChain.JitterY) = v, (scene.Jitter.X, scene.Jitter.Y));
        pins.Hold((_skyDome.Centre, _skyDome.R, _skyDome.Seq), static v => (_skyDome.Centre, _skyDome.R, _skyDome.Seq) = v, (default, 0f, -1));
        // the run with no front depth is no news of the player's
        pins.Hold(sweep.NoFrontSaid, v => sweep.NoFrontSaid = v, true);
    }

    /// <summary>The frame of <paramref name="run"/> into <paramref name="got"/>, after one from where the camera stood: the history the
    /// velocity pass reprojects through is that frame's own.</summary>
    private static bool BlendMotionFrame(VkBackend vk, ExtenderLog log, int w, int h, BlendMotionScene scene, BlendMotionRun run, int recipe,
                                         PipelineId pack, BufferId read, BlendMotionTexel[] got)
    {
        VkColourState s = _vkc;
        int* viewport = stackalloc int[4] { 0, 0, w, h };
        const float near = BlendMotionNear, far = BlendMotionFar;
        Matrix4x4 vp = scene.Vp, clean = scene.VpClean, was = scene.PrevVp;
        Post.DlssFxMv.SetTransient(run.Knob);
        Renderer.IdTarget.SetTransient(run.Ids);
        float radius = run.Dome ? scene.Radius : 0f;

        // the frame before: nothing of it moves, and only its camera and its dome are kept
        MotionVectors.Revoke();
        int movers = _mvN;
        (_frameSeq, _mvN) = (_frameSeq + 1, 0);
        (_skyDome.Centre, _skyDome.R, _skyDome.Seq) = (scene.FocusWas, radius, _frameSeq);
        var before = new CommandList("golden blend motion, the frame before", 1 << 16, log);
        bool rolled = VkFixtureFrame(vk, before) && MotionVectors.Record(vk, before, viewport, &was, &was, s.Depth, log, run.Dlss) && vk.Submit(before);
        _mvN = movers;
        if (!rolled) return false;
        MotionVectors.RollHistory();

        _frameSeq++;
        (_skyDome.Centre, _skyDome.R, _skyDome.Seq) = (scene.Focus, radius, _frameSeq);
        var cl = new CommandList("golden blend motion", 1 << 18, log);
        if (!VkFixtureFrame(vk, cl)) return false;
        s.Snapshot.BeginFrame();
        VkHandOverStandIns(cl);
        VkIdBegin(vk, w, h, log);
        if (!VkPrepass(cl, s, in vp, viewport, near, far, false, CullPassVk.PhasePrepass) || !VkOitArm(vk, w, h)) return false;
        if (run.Front) VkOitFrontDepth(cl, s, w, h, in vp, viewport, near, far, false, names: run.Dlss && run.Knob);
        int arena0 = s.ArenaUsed;
        var b = new VkBound { Tex = -1 };
        VkWorldBegin(WorldKindBlended);
        if (!VkBlendDepth(ref b, in vp, viewport, near, far, false)) { VkWorldAbandon(arena0); return false; }
        ReadOnlySpan<ColorAttachment> colour = [new(s.Hdr, 0, 0, LoadOp.Clear, StoreOp.Store, default)];
        var depth = new DepthAttachment(s.Depth, 0, 0, LoadOp.Load, StoreOp.Store, WorldDepth.Clear);
        if (!VkWorldFlush(cl, s, arena0, colour, in depth, w, h, false, CullPassVk.PhaseColour)) return false;

        for (int m = 0; m < _mvN; m++) SeatTable.NameForCheck(_dSlot[_mvDraw[m].Draw], 0, recipe);
        bool drew = MotionVectors.Record(vk, cl, viewport, &vp, &clean, s.Depth, log, run.Dlss);
        for (int m = 0; m < _mvN; m++) SeatTable.NameForCheck(_dSlot[_mvDraw[m].Draw], -1, -1);
        if (!drew) return false;
        ImageId vel = MotionVectors.Velocity;
        cl.ReadImages([vel]);
        cl.SetPipeline(pack);
        cl.BindSet(0, new BindSet(default, [new BufferBinding(SsboSlots.GoldenOut, read)], [new ImageBinding(0, vel)], default));
        cl.Dispatch(w / 8, h / 8);
        return vk.Submit(cl) && vk.ReadBack(read, MemoryMarshal.AsBytes(got.AsSpan()));
    }
}
