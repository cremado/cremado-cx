using System;
using System.Numerics;
using System.Text;
using CX.Alloy.Db;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The sky pixel golden's fixture (S9): one dome under a hosted fragment stage, staged as the scene's first dome is, each
/// frame of it recorded through <see cref="VkRecordSky"/>. Which program draws it, the pixel it is measured in and the pass are
/// then the shipped ones, as the settings stand.</summary>
public sealed unsafe partial class AlloyRenderer
{
    private const ulong SkyFixtureContent = 0x736b_7966_6978_0000UL;   // not-an-offset: "skyfix" -- a content key

    /// <summary>The fixture camera's planes.</summary>
    private const float SkyFixtureNear = 0.1f, SkyFixtureFar = 100f;

    /// <summary>The fixture camera, at the origin: 50 degrees up and turned half over, so a frame's right is world -x.</summary>
    internal static readonly Vector3 SkyFixtureLook = new(0f, 0.642788f, 0.766044f), SkyFixtureUp = new(0f, 0.766044f, -0.642788f);

    /// <summary>The dome's one triangle, both ways round: the sky pass culls the one whose back is to the camera.</summary>
    private static readonly ushort[] SkyFixtureIdx = [0, 1, 2, 0, 2, 1];

    /// <summary><paramref name="frames"/> while the dome is staged under the resource chain's fragment stage <paramref name="stage"/>,
    /// fed <paramref name="mtr"/>'s parameters, for a camera whose half field's tangents are <paramref name="tan"/>. False, with
    /// <paramref name="why"/>, when a step was refused; everything it touches is back when it returns.</summary>
    internal static bool VkSkyFixture(VkBackend vk, string stage, string mtr, Vector2 tan, Action frames, out string why)
    {
        why = "";
        if (_capturing) { why = "a capture is running"; return false; }
        if (!MeshArena.ResetForCheck()) { why = "the arena holds live meshes"; return false; }
        int slot = RustHost.P19SceneSkyRecordSlot(_recOwnCap, 0);
        if (slot < 0) { why = "the sky has no draw record"; return false; }
        int range = 0;
        using var pins = new UniformPins();
        try
        {
            range = MeshArena.AcquireRaw(SkyFixtureContent, MeshArena.Fmt.Static, 3, SkyFixtureTriangle(tan), SkyFixtureIdx, SkyFixtureIdx.Length,
                                         null, 0, null, 0, new Vector3(-4f), new Vector3(4f));
            if (range <= 0) { why = "the arena refused the dome"; return false; }
            MeshArena.VkPumpForCheck(vk);
            MeshArena.FakeResidentForCheck(MeshArena.Fmt.Static);
            if (!MeshArena.Draw(range, 0, out int baseVertex, out nint off, out int count, out _)) { why = "the dome did not publish"; return false; }
            uint prog = SkyStage.Program("", stage);
            if (prog == 0) { why = $"{stage} is not in the resource chain"; return false; }

            // the fog's horizon band is laid over the dome after the stage: off, so a frame holds the stage's own light alone
            pins.Hold(Fog.Enabled.V, Fog.Enabled.SetTransient, false);
            pins.Hold(VolumetricFog.Enabled.V, VolumetricFog.Enabled.SetTransient, false);
            // the camera stands at the origin under both names a stage may read it by: the inverse view's, off the eye, and
            // cameraPosition, off the engine's runtime block, which reads zero with none there
            pins.Hold(_eyePos, static v => _eyePos = v, Vector3.Zero);
            pins.Hold((nint)_runtime, static v => _runtime = (byte*)v, 0);
            // night, for a stage that asks where the sun is (uFogSun): under the horizon
            pins.Hold(FrameInputs.AreaDiffuseDir, static v => FrameInputs.AreaDiffuseDir = v, new Vector3(0.3f, 0.2f, -0.933f));
            // the lists as StageDbSky leaves them for one dome of an opaque role: its record in the block above the owned slots
            CullSrcRec src = default;
            CullPass.Pack(ref src, count, off, baseVertex, slot, 0, 0);
            var white = new DrawRecordBlock
            {
                Model = Matrix4x4.Identity, Prev = Matrix4x4.Identity, Cos = 1f, Sin = 0f, Alpha = 1f,
                AmbR = 1f, AmbG = 1f, AmbB = 1f, DifR = 1f, DifG = 1f, DifB = 1f,
                FeatY = -1f, FeatZ = -1f, FeatW = DrawRecordBlock.EncodeFeatW(dangly: false, uvSets: false),
            };
            pins.Hold((_drawN, _skyFirst, _skyN), static v => (_drawN, _skyFirst, _skyN) = v, (1, 0, 1));
            pins.Hold((_dSlot[0], _dSrc[0]), static v => (_dSlot[0], _dSrc[0]) = v, (slot, src));
            pins.Hold((_dData[slot], _dTexH[slot]), v => (_dData[slot], _dTexH[slot]) = v, (white, default(TexHandles)));
            pins.Hold((_skFmt[0], _skProg[0], _skSrc[0], _skDst[0], _skAlpha[0], _skTint[0]),
                      static v => (_skFmt[0], _skProg[0], _skSrc[0], _skDst[0], _skAlpha[0], _skTint[0]) = v,
                      ((int)MeshArena.Fmt.Static, prog, DbSky.BlendSrcAlpha, DbSky.BlendZero, 1f, Vector3.One));
            pins.Hold((_skTexMask[0], _skTex[0], _skMtr[0], _skObj[0]), static v => (_skTexMask[0], _skTex[0], _skMtr[0], _skObj[0]) = v,
                      (0, default(SkyTexUnits), MtrDef.Parse(Encoding.ASCII.GetBytes(mtr), "golden sky"), 0u));
            frames();
            return true;
        }
        finally
        {
            vk.WaitSubmitted();
            VkDropSkyHosted(vk);
            SkyStage.DropPrograms();
            if (range > 0) MeshArena.Release(range);
            MeshArena.FrameEdgeForCheck();
            MeshArena.VkForgetForCheck();
            MeshArena.ResetForCheck();
            _vkc.DirtyAll = true;
        }
    }

    /// <summary>One <paramref name="w"/> x <paramref name="h"/> frame of the staged dome over a cleared scene, the camera jittered by
    /// (<paramref name="jx"/>, <paramref name="jy"/>) NDC, recorded into <paramref name="cl"/>. The scene colour it drew into, or
    /// the null id when a step was refused or the dome sat out (logged).</summary>
    internal static ImageId VkSkyFixtureFrame(VkBackend vk, CommandList cl, int w, int h, Vector2 tan, float jx, float jy, ExtenderLog log)
    {
        if (!VkFixtureEnsure(vk, w, h, log) || _vkc.Hdr.IsNull || _vkc.Depth.IsNull || !VkFixtureFrame(vk, cl)) return default;
        VkColourState s = _vkc;
        ReadOnlySpan<ColorAttachment> scene = [new(s.Hdr, 0, 0, LoadOp.Clear, StoreOp.Store, default)];
        cl.BeginRenderPass(new RenderPassDesc(scene, new DepthAttachment(s.Depth, 0, 0, LoadOp.Clear, StoreOp.Store, WorldDepth.Clear)));
        cl.EndRenderPass();
        s.Snapshot.Wrote();
        Matrix4x4 proj = Matrix4x4.CreatePerspective(2f * SkyFixtureNear * tan.X, 2f * SkyFixtureNear * tan.Y, SkyFixtureNear, SkyFixtureFar);
        PostLayers.Jitter(ref proj, jx, jy);
        Matrix4x4 vp = Matrix4x4.CreateLookAt(Vector3.Zero, SkyFixtureLook, SkyFixtureUp) * WorldDepth.Fold(proj);
        int* viewport = stackalloc int[4] { 0, 0, w, h };
        long drawn = Counters._draws;
        return VkRecordSky(vk, cl, s, in vp, viewport, SkyFixtureNear, SkyFixtureFar, log) && Counters._draws > drawn ? s.Hdr : default;
    }

    /// <summary>The dome in the static arena's layout: a triangle on the plane a metre ahead of the camera, half a field past the
    /// frame on the two sides its right angle is on and further on the third.</summary>
    private static float[] SkyFixtureTriangle(Vector2 tan)
    {
        ReadOnlySpan<Vector2> corners = [new(-1.5f, -1.5f), new(4.5f, -1.5f), new(-1.5f, 4.5f)];
        var v = new float[corners.Length * WorldFixtureStride];
        for (int i = 0; i < corners.Length; i++)
        {
            Vector2 q = corners[i] * tan;
            Span<float> o = v.AsSpan(i * WorldFixtureStride, WorldFixtureStride);
            (SkyFixtureLook - q.X * Vector3.UnitX + q.Y * SkyFixtureUp).CopyTo(o);
            (-SkyFixtureLook).CopyTo(o[3..]);
            o[11] = BitConverter.UInt32BitsToSingle(MeshArena.PaintDefault);
        }
        return v;
    }
}
