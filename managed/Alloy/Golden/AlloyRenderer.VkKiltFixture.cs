using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

public sealed unsafe partial class AlloyRenderer
{
    /// <summary>A texel of the scene colour, as the target holds it.</summary>
    internal readonly record struct KiltTexel(Half R, Half G, Half B, Half A);

    /// <summary>One frame of the kilt golden: each pass's picture and the draws it drew.</summary>
    internal sealed class KiltFrame(int pixels)
    {
        /// <summary>The scene depth as the prepass left it.</summary>
        public readonly float[] Depth = new float[pixels];
        /// <summary>The colour after the G-buffer pass through the pair's own sun, and after the one through none.</summary>
        public readonly KiltTexel[] Gbuf = new KiltTexel[pixels], NoSun = new KiltTexel[pixels];
        /// <summary>The faded copies blended over black with nothing else there, and the depth they laid.</summary>
        public readonly KiltTexel[] Blend = new KiltTexel[pixels];
        public readonly float[] BlendDepth = new float[pixels];
        /// <summary>The shadow view, <see cref="CasterPass.KiltCast.Side"/> on a side.</summary>
        public readonly float[] Cast = new float[CasterPass.KiltCast.Side * CasterPass.KiltCast.Side];
        public int Prepassed;
        public long DrewGbuf, DrewNoSun, DrewBlend, DrewCast;
    }

    /// <summary>The kilt golden's scene: every robe of a <see cref="KiltSet"/> at rest, seen from the front and from the back in
    /// cells of its own, with a faded copy in the same place, drawn by the frame's own passes. What it changes of the renderer is
    /// back when it goes.</summary>
    // The meshes, materials, stages and tables are the player's own files, so the vertex stages do what they do in play: a sheet of any other
    // make would leave them at their first test, the search for the vertex's own face. The pose is the rest pose, whose palette is
    // the identity: a bone's matrix carries it from there.
    internal sealed class KiltStage : IDisposable
    {
        /// <summary>A cell in pixels, and how many go into a metre.</summary>
        internal const int CellW = 80, CellH = 104;
        private const float PixelsPerMetre = 64f;

        /// <summary>Sides a robe is seen from.</summary>
        internal const int Views = 2;

        /// <summary>The faded copies' alpha: what the game hides a character at.</summary>
        internal const float Fade = 0.5f;

        /// <summary>The forms a frame draws a kilt through.</summary>
        internal static readonly ContentVariant[] Forms =
            [ContentVariant.Depth, ContentVariant.Deferred, ContentVariant.DeferredNoSun, ContentVariant.Forward, ContentVariant.CasterLayer];

        private const float EyeAt = 30f, Near = 0.5f, Far = 100f;
        private const int FirstSlot = 1400, SkinnedFmt = (int)MeshArena.Fmt.Skinned;

        private sealed class Part(KiltRobe robe, int feat)
        {
            public readonly KiltRobe Robe = robe;
            public readonly int Feat = feat;
            public readonly List<int> Ranges = [];
            public int First, Row = -1;
            public uint Table;
        }

        private readonly VkBackend _dev;
        private readonly ExtenderLog _say;
        private readonly UniformPins _pins = new();
        private readonly List<Part> _parts = [];
        private readonly List<uint> _textures = [];
        private CasterPass.KiltCast? _cast;
        private Matrix4x4 _vp;
        private BufferId _read;
        private byte[] _bytes = [];
        private int _draws, _placed, _bones = -1;
        private bool _arena;

        internal int Parts => _parts.Count;
        internal int Cols { get; private set; }
        internal int Rows { get; private set; }
        internal int W => Cols * CellW;
        internal int H => Rows * CellH;
        internal string Name(int part) => _parts[part].Robe.Mtr.ShaderVs;

        /// <summary>Does part <paramref name="part"/>'s stage take the signal <paramref name="lane"/>?</summary>
        internal bool Takes(int part, string lane) => Array.Exists(ContentPrograms.Params(_parts[part].Feat), p => p.Name == lane);

        private KiltStage(VkBackend vk, ExtenderLog log) => (_dev, _say) = (vk, log);

        /// <summary>The robes of <paramref name="set"/> placed, their pairs named and not read yet; null (with
        /// <paramref name="why"/>) when a file or the device would not have it.</summary>
        internal static KiltStage? Open(VkBackend vk, KiltSet set, ExtenderLog log, out string why)
        {
            var st = new KiltStage(vk, log);
            try { why = st.Make(set); }
            catch (Exception x) when (x is System.IO.IOException or UnauthorizedAccessException) { why = x.Message; }
            if (why.Length == 0) return st;
            st.Dispose();
            return null;
        }

        private string Make(KiltSet set)
        {
            if (_capturing) return "a capture is running";
            foreach (string name in set.Robes)
            {
                if (set.Robe(name, out string why) is not { } robe) return why;
                _parts.Add(new Part(robe, ContentPrograms.Register(robe.Mtr)));
                ContentPrograms.Want(_parts[^1].Feat);
            }
            int cells = Parts * Views;
            Cols = Math.Max(4, (int)MathF.Ceiling(MathF.Sqrt(cells * (float)CellH / CellW)));
            Rows = (cells + Cols - 1) / Cols;
            if (!VkFixtureEnsure(_dev, W, H, _say) || !MeshArena.ResetForCheck()) return "the colour pass or the arena refused";
            _arena = true;
            foreach (Part p in _parts)
            {
                p.First = _draws;
                foreach (NodeDef n in p.Robe.Meshes)
                {
                    int range = MeshArena.Acquire(n.Mesh!, n.Skin);
                    if (range <= 0) return $"the arena refused {p.Robe.Name}'s {n.Name}";
                    p.Ranges.Add(range);
                    if (MeshArena.PubFormat(range) != MeshArena.Fmt.Skinned) return $"{p.Robe.Name}'s {n.Name} is not a plain skinned mesh";
                }
                _draws += Views * p.Ranges.Count;
            }
            MeshArena.VkPumpForCheck(_dev);
            MeshArena.FakeResidentForCheck(MeshArena.Fmt.Skinned);
            Hold();
            return Bones() ?? Draws() ?? "";
        }

        /// <summary>The renderer's state as a frame over this scene would leave it, held until the stage goes.</summary>
        private void Hold()
        {
            VkColourState s = _vkc;
            VkDeferredState def = _vkdef;
            Matrix4x4 view = Matrix4x4.CreateLookAt(new Vector3(0f, -EyeAt, 0f), Vector3.Zero, Vector3.UnitZ);
            float half = H * 0.5f / PixelsPerMetre, up = 2f * MathF.Atan(half / EyeAt) * 180f / MathF.PI;
            Matrix4x4 proj = WorldDepth.Fold(AlloyCamera.Perspective(up, (float)W / H, Near, Far));
            _vp = view * proj;
            _pins.Hold(_log, static v => _log = v, _say);
            _pins.Hold((_projMtx, _eyePos), static v => (_projMtx, _eyePos) = v, (proj, new Vector3(0f, -EyeAt, 0f)));
            _pins.Hold(_engineU.CurView, static v => _engineU.CurView = v, view);
            foreach (Knob<bool> k in (Knob<bool>[])[Renderer.Prepass, Renderer.PrepassFeat, Renderer.PrepassKey, Renderer.DepthEqual,
                                                    Renderer.IdTarget, Renderer.AsyncPairs, Post.ClearViz])
                _pins.Hold(k.V, k.SetTransient, true);
            _pins.Hold(Renderer.A2c.V, Renderer.A2c.SetTransient, 0);
            _pins.Hold((s.GbufWritten, s.GbufSet, s.G3Written, s.MoverDebt), v => (s.GbufWritten, s.GbufSet, s.G3Written, s.MoverDebt) = v,
                       (true, VkTargets.ColourDry, false, false));
            _pins.Hold((def.SunActive, def.SunGbufActive, def.NoSoftGbufActive), v => (def.SunActive, def.SunGbufActive, def.NoSoftGbufActive) = v,
                       (false, false, false));
            int n = Parts;
            _pins.Hold((_gCutoutStart, _gA2cStart, _gOpaqueEnd, _gBlendEnd, _gWaterEnd, _gAddEnd),
                       static v => (_gCutoutStart, _gA2cStart, _gOpaqueEnd, _gBlendEnd, _gWaterEnd, _gAddEnd) = v, (n, n, n, 2 * n, 2 * n, 2 * n));
            _pins.Hold((_drawN, _recOwnCap), static v => (_drawN, _recOwnCap) = v, (2 * _draws, Math.Max(_recOwnCap, FirstSlot + 2 * _draws)));
            _pins.Hold((_skinning, _boneSlots), static v => (_skinning, _boneSlots) = v, (true, _boneSlots));
            Batch[] batches = _batch.AsSpan(0, 2 * n).ToArray();
            bool[] prepassed = _gPrepassed[..(2 * n)];
            int[] slots = _dSlot.AsSpan(0, 2 * _draws).ToArray();
            CullSrcRec[] sources = _dSrc.AsSpan(0, 2 * _draws).ToArray();
            _pins.Hold(batches, static v => v.CopyTo(_batch.AsSpan()), batches);
            _pins.Hold(prepassed, static v => v.CopyTo(_gPrepassed, 0), prepassed);
            _pins.Hold(slots, static v => v.CopyTo(_dSlot.AsSpan()), slots);
            _pins.Hold(sources, static v => v.CopyTo(_dSrc.AsSpan()), sources);
        }

        /// <summary>One palette at rest for every draw; the reason when there is no room for it.</summary>
        private string? Bones()
        {
            _bones = PoseTable.Take(FirstSlot);
            Span<BonePalette> rest = _bones < 0 ? default : PoseTable.Solve(_bones);
            if (rest.IsEmpty) return "there is no slot for a bone palette";
            MemoryMarshal.Cast<BonePalette, Matrix4x4>(rest).Fill(Matrix4x4.Identity);
            PoseTable.Seed(_bones, 0, BoneCount);
            PoseTable.Pose(PoseTable.Turn.Over);
            _boneSlots = PoseTable.Top;
            _vkc.BoneSeedAllFrames = 2;
            return null;
        }

        /// <summary>The batches, an opaque one a robe and after those a faded one each, their draws and records, the shadow view of
        /// the opaque ones and the readback; the reason when one was refused.</summary>
        private string? Draws()
        {
            uint plaid = Texture(2, 2, [0xff3c28c8, 0xff1ea0f0, 0xff783cc8, 0xff282850], "golden kilt plaid");
            var casters = new CasterPass.KiltCaster[Parts];
            var commands = new CasterPass.KiltCommand[_draws];
            for (int k = 0; k < Parts; k++)
            {
                Part p = _parts[k];
                p.Table = p.Robe.Table.Length == 0 ? 0 : Texture(p.Robe.TableW, p.Robe.TableH, p.Robe.Table, $"golden kilt table {p.Robe.Name}");
                if (plaid == 0 || p.Table == 0 && p.Robe.Table.Length != 0) return $"a texture of {p.Robe.Name} was refused";
                Vector3 room = (p.Robe.Max - p.Robe.Min) * PixelsPerMetre, mid = (p.Robe.Max + p.Robe.Min) * 0.5f;
                if (MathF.Max(room.X, room.Y) > CellW - 8 || room.Z > CellH - 8) return $"{p.Robe.Name} is larger than its cell ({room} pixels)";
                int len = Views * p.Ranges.Count;
                _batch[k] = new Batch
                {
                    Start = p.First, Len = len, Vao = SkinnedFmt, Feat = p.Feat, Cls = (byte)AlloyClass.Opaque, Lit = true, NoCull = true,
                    Src = Issue.AuroraSrcAlpha, Dst = Issue.AuroraOneMinusSrcAlpha,
                };
                _batch[Parts + k] = _batch[k] with { Start = _draws + p.First, Cls = (byte)AlloyClass.Blended, Faded = true };
                casters[k] = new CasterPass.KiltCaster(p.Feat, p.First, len);
                for (int i = 0; i < len; i++)
                {
                    int view = i / p.Ranges.Count, cell = k * Views + view, d = p.First + i;
                    if (!MeshArena.Draw(p.Ranges[i % p.Ranges.Count], 0, out int baseVertex, out nint off, out int count, out _))
                        return $"a mesh of {p.Robe.Name} did not publish";
                    var at = new Vector3((cell % Cols + 0.5f - Cols * 0.5f) * CellW, 0f, (Rows * 0.5f - cell / Cols - 0.5f) * CellH) / PixelsPerMetre;
                    // a robe faces +y and the eye stands at -y: the first view turns it round
                    Matrix4x4 model = Matrix4x4.CreateTranslation(-mid) * Matrix4x4.CreateRotationZ(view == 0 ? MathF.PI : 0f) * Matrix4x4.CreateTranslation(at);
                    var src = new CullSrcRec { IndexCount = (uint)count, FirstIndex = (uint)(off / sizeof(ushort)), BaseVertex = (uint)baseVertex };
                    commands[d] = new CasterPass.KiltCommand(src.IndexCount, 1, src.FirstIndex, src.BaseVertex, (uint)(FirstSlot + d));
                    if (!Place(d, p, in model, in src, plaid, 1f) || !Place(_draws + d, p, in model, in src, plaid, Fade)) return "a record's slot is taken";
                }
            }
            Matrix4x4 sun = Matrix4x4.CreateLookAt(new Vector3(0f, -EyeAt, 0f), Vector3.Zero, Vector3.UnitZ);
            float x = W * 0.5f / PixelsPerMetre, z = H * 0.5f / PixelsPerMetre;
            Matrix4x4 sunVp = sun * AlloyCamera.Ortho(-x, x, -z, z, 1f, 2f * EyeAt);
            _cast = CasterPass.KiltCast.Open(_dev, _say, in sunVp, casters, commands);
            var f = new KiltFrame(W * H);
            _bytes = new byte[Bytes(f.Depth) + Bytes(f.Gbuf) + Bytes(f.NoSun) + Bytes(f.Blend) + Bytes(f.BlendDepth) + Bytes(f.Cast)];
            _read = _dev.CreateBuffer(new BufferDesc(_bytes.Length, BufferUse.CopyDst, MemoryKind.Readback, "golden kilt readback"));
            return _cast == null || _read.IsNull ? "the shadow view or the readback was refused" : null;

            static int Bytes<T>(T[] a) where T : unmanaged => a.Length * sizeof(T);
        }

        private uint Texture(int w, int h, ReadOnlySpan<uint> texels, string label)
        {
            uint name = VkTextures.NewName();
            _textures.Add(name);
            ImageId img = VkTextures.Create(_dev, name, Format.Rgba8, w, h, 1, false, new SamplerDesc(Filter.Nearest, Filter.Nearest, MipMode.None, Wrap.Repeat), label);
            return !img.IsNull && _dev.Upload(img, 0, 0, MemoryMarshal.AsBytes(texels)) ? name : 0;
        }

        /// <summary>Draw <paramref name="d"/> with a record of its own, no content row yet; false when its slot is taken.</summary>
        private bool Place(int d, Part p, in Matrix4x4 model, in CullSrcRec src, uint plaid, float alpha)
        {
            int slot = FirstSlot + d;
            if (!PlaceFixture(slot, 0, d, model)) return false;
            _placed = Math.Max(_placed, d + 1);
            _dSlot[d] = slot;
            _dSrc[d] = src;
            _dData[slot] = new DrawRecordBlock
            {
                Model = model, Prev = model, Cos = 1f, Alpha = alpha, AmbR = 1f, AmbG = 1f, AmbB = 1f, DifR = 1f, DifG = 1f, DifB = 1f,
                Slots = p.Table != 0 ? SlotSix : 0f, PbrX = 0.6f,
                FeatX = p.Feat, FeatY = _bones * BoneCount, FeatZ = -1f, FeatW = DrawRecordBlock.EncodeFeatW(false, false),
            };
            _dTexH[slot] = default;
            _dTexH[slot][0] = plaid;
            _dTexH[slot][6] = p.Table;
            return true;
        }

        /// <summary>The record's slot-mask bit of texture slot 6 (<c>CX_SLOT_FLOW</c>).</summary>
        private const float SlotSix = 1 << 5;

        /// <summary>The pairs read off the set's folders, as a frame reads those its batches asked for; the reason when one is not a
        /// pair that places its own vertices and has a G-buffer form.</summary>
        internal string Read(KiltSet set)
        {
            HostedFixture.Over(set.Text, static () => { ContentPrograms.EnsureWanted(); return true; });
            for (int k = 0; k < Parts; k++)
            {
                int feat = _parts[k].Feat;
                if (!ContentPrograms.Settled(feat) || ContentPrograms.IsPlain(feat) || !ContentPrograms.OwnDepth(feat) || !ContentPrograms.HasDeferred(feat))
                    return $"{Name(k)} was not read as a pair that places its own vertices (logged above)";
            }
            return "";
        }

        /// <summary>Asks for every form of every pair: how many a worker has still to build.</summary>
        internal int Building()
        {
            int left = 0;
            foreach (Part p in _parts)
                foreach (ContentVariant v in Forms)
                {
                    VkContent(p.Feat, v, out bool compiling);
                    if (compiling) left++;
                }
            return left;
        }

        /// <summary>The forms that did not come of a build that is over, by stage; empty when none is missing.</summary>
        internal string Missing()
        {
            var gone = new List<string>();
            for (int k = 0; k < Parts; k++)
                foreach (ContentVariant v in Forms)
                    if (VkContent(_parts[k].Feat, v) == null) gone.Add($"{Name(k)} {v}");
            return string.Join(", ", gone);
        }

        /// <summary>Has a worker still to build what part <paramref name="part"/> draws the G-buffer through?</summary>
        internal bool StillBuilds(int part) => !ContentPrograms.Compiled(_parts[part].Feat, ContentVariant.Deferred);

        /// <summary>Lets parts wait for their pairs, or not, every wait's clock started anew.</summary>
        internal void Waits(bool on)
        {
            Renderer.AsyncPairs.SetTransient(on);
            WaitsAnew();
        }

        private static void WaitsAnew() { _pairWaits.Since.Clear(); _pairWaits.Over = false; }

        /// <summary>The two signals as CX puts them in a material's row; false when the table is full.</summary>
        internal bool Signals(int cloak, int chest)
        {
            for (int k = 0; k < Parts; k++)
            {
                Part p = _parts[k];
                if (p.Row < 0) p.Row = ContentTable.Alloc(Owner(k));
                if (p.Row < 0) return false;
                ContentTable.FillRow(p.Row, p.Robe.Mtr, ContentPrograms.Params(p.Feat), CloakWatch.WithAnswers(null, cloak, chest));
                for (int d = p.First, end = d + Views * p.Ranges.Count; d < end; d++)
                    _dData[FirstSlot + d].FeatZ = _dData[FirstSlot + _draws + d].FeatZ = p.Row;
            }
            return true;
        }

        /// <summary>Whose content row part <paramref name="part"/>'s is: no recipe's, so a frame leaves its lanes alone.</summary>
        private static int Owner(int part) => int.MaxValue - 3 - part;

        /// <summary>Did every pass draw every robe in <paramref name="f"/>? The stock stages blend no faded copy of a pair that
        /// places its own vertices, so <paramref name="plain"/> asks for none.</summary>
        internal bool DrewAll(KiltFrame f, bool plain = false)
            => f.Prepassed == Parts && f.DrewGbuf == _draws && f.DrewNoSun == _draws && f.DrewCast == Parts && f.DrewBlend == (plain ? 0 : _draws)
               && (plain || Linked());

        /// <summary>Has every form the pipeline its pass draws through? A form without one is drawn by the stock stages.</summary>
        private bool Linked()
        {
            const int blend = 1 + Issue.AuroraSrcAlpha * 8 + Issue.AuroraOneMinusSrcAlpha;
            foreach (Part p in _parts)
                if (!Has(p, ContentVariant.Depth, VkTargets.Prepass, 0) || !Has(p, ContentVariant.Deferred, VkTargets.ColourDry, 0)
                    || !Has(p, ContentVariant.DeferredNoSun, VkTargets.ColourDry, 0) || !Has(p, ContentVariant.Forward, VkTargets.Forward, blend))
                    return false;
            return _cast!.Linked();

            static bool Has(Part p, ContentVariant v, VkTargets into, int blend)
                => VkContent(p.Feat, v) is { } made && VkTryPipeline(made, SkinnedFmt, into, blend, out _, asyncOnly: true);
        }

        /// <summary>The scene through a frame's passes, in a frame's order: the shadow view, the depth prepass, the G-buffer pass
        /// with the sun in it and again without, and the pass that blends the faded copies, over a cleared depth. Null when a
        /// recording was refused.</summary>
        internal KiltFrame? Draw()
        {
            VkColourState s = _vkc;
            var f = new KiltFrame(W * H);
            var cl = new CommandList("golden kilt frame", 1 << 20, _say);
            if (!VkFixtureFrame(_dev, cl)) return null;
            s.Drawn = s.Skipped = 0;
            s.Snapshot.BeginFrame();
            if (!_cast!.Record(cl, out f.DrewCast)) return null;
            VkHandOverStandIns(cl);
            long at = 0;
            int* viewport = stackalloc int[4] { 0, 0, W, H };
            VkIdBegin(_dev, W, H, _say);
            if (!VkPrepass(cl, s, in _vp, viewport, Near, Far, false, CullPassVk.PhasePrepass)) return null;
            foreach (bool on in _gPrepassed.AsSpan(0, Parts)) f.Prepassed += on ? 1 : 0;
            VkCopyDepth(cl, s);
            Copy(s.Depth, W, H, sizeof(float));
            long had = s.Drawn;
            foreach (bool sunless in (ReadOnlySpan<bool>)[false, true])
            {
                _vkdef.SunGbufActive = sunless;
                if (!VkGbufPass(_dev, cl, s, in _vp, viewport, Near, Far, false, VkTargets.ColourDry, gbuf: true, wantG3: false, refl: false, keep: true, out _))
                    return null;
                Copy(s.Hdr, W, H, sizeof(KiltTexel));
                (sunless ? ref f.DrewNoSun : ref f.DrewGbuf) = s.Drawn - had;
                had = s.Drawn;
            }
            _vkdef.SunGbufActive = false;
            int arena0 = s.ArenaUsed;
            var b = new VkBound { Tex = -1 };
            VkWorldBegin(WorldKindBlended);
            VkRange faded = VkHostedRange(new VkRange(false, true, false, true, VkTargets.Forward, false, VkDecalSkip));
            if (!VkIssue(ref b, Parts, 2 * Parts, faded, in _vp, viewport, Near, Far, false)) { VkWorldAbandon(arena0); return null; }
            ReadOnlySpan<ColorAttachment> colour = [new(s.Hdr, 0, 0, LoadOp.Clear, StoreOp.Store, Vector4.UnitW)];
            var depth = new DepthAttachment(s.Depth, 0, 0, LoadOp.Clear, StoreOp.Store, WorldDepth.Clear);
            if (!VkWorldFlush(cl, s, arena0, colour, in depth, W, H, false, CullPassVk.PhaseColour)) return null;
            f.DrewBlend = s.Drawn - had;
            Copy(s.Hdr, W, H, sizeof(KiltTexel));
            Copy(s.Depth, W, H, sizeof(float));
            Copy(_cast.Depth, CasterPass.KiltCast.Side, CasterPass.KiltCast.Side, sizeof(float));
            if (!_dev.Submit(cl) || !_dev.ReadBack(_read, _bytes)) return null;
            Into(Into(Into(Into(Into(Into(_bytes, f.Depth), f.Gbuf), f.NoSun), f.Blend), f.BlendDepth), f.Cast);
            return f;

            void Copy(ImageId from, int w, int h, int texel)
            {
                cl.CopyImageToBuffer(new CopyToBufferCmd(from, new ImageRegion(0, 0, 0, 0), w, h, _read, at));
                at += (long)w * h * texel;
            }
            static ReadOnlySpan<byte> Into<T>(ReadOnlySpan<byte> from, T[] to) where T : unmanaged
            {
                Span<byte> into = MemoryMarshal.AsBytes(to.AsSpan());
                from[..into.Length].CopyTo(into);
                return from[into.Length..];
            }
        }

        public void Dispose()
        {
            VkColourState s = _vkc;
            _vkWorld.Collecting = false;
            _dev.WaitSubmitted();
            _cast?.Dispose();
            _dev.Destroy(_read);
            for (int d = 0; d < _placed; d++)
            {
                ClearFixture(FirstSlot + d);
                _dTexH[FirstSlot + d] = default;
            }
            for (int k = 0; k < Parts; k++)
            {
                Part p = _parts[k];
                foreach (ContentVariant v in Forms)
                {
                    int key = VkContentKey(p.Feat, v);
                    if (s.Content.Remove(key, out VkProg? made)) VkProgFree(_dev, made);
                    s.ContentFailed.Remove(key);
                }
                if (p.Row >= 0) ContentTable.Free(p.Row, Owner(k));
                foreach (int range in p.Ranges) MeshArena.Release(range);
            }
            foreach (uint t in _textures) VkTextures.Forget(t);
            if (_bones >= 0) PoseTable.Give(_bones);
            if (_arena)
            {
                MeshArena.FrameEdgeForCheck();
                MeshArena.VkForgetForCheck();
                MeshArena.ResetForCheck();
            }
            _pins.Dispose();
            WaitsAnew();
            s.DirtyAll = true;
            s.BoneSeedAllFrames = 2;
        }
    }
}
