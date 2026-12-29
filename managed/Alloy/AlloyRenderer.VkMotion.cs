using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// The mover sweep on Vulkan: every record whose model or pose moved this frame drawn again into the velocity target after the
/// camera field, against the frame's depth (an opaque one nearer-or-equal, a cutout EQUAL so its holes keep the
/// camera field), with its current and previous clip positions -- a posed skin
/// through both frames' palettes, a dangly part through its pre-solve positions -- as GL's sweep draws them.
/// </summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>Depth compare buckets for mover velocity MDI batching: opaque (<see cref="WorldDepth.NearerOrEqual"/>)
    /// and coverage-matched (<see cref="CompareOp.Equal"/>).</summary>
    internal const int MoverDepthKinds = 2;
    /// <summary>Total <c>(arenaFormat, depthCompare)</c> MDI buckets for non-dangly movers.</summary>
    internal const int MoverBucketCount = MeshArena.Formats * MoverDepthKinds;
    /// <summary>Per-call indirect draw count ceiling safely below every Vulkan device's <c>maxDrawIndirectCount</c>.</summary>
    private const int MaxMoverIndirectChunk = 65535;

    /// <summary>The sweep's program, snapshot/indirect buffers, and reused CPU staging arrays on one device.</summary>
    private sealed class VkMvState
    {
        public VkBackend? Dev;
        public VkProg? Prog;
        public bool Tried, Live;
        /// <summary><c>post.dlssfxmv</c>'s: the same sweep, cut at half the pixel, and what stands behind under it.</summary>
        public VkProg? Cut;
        public bool CutTried, CutLive, NoFrontSaid;
        public BufferId Dangly, Slots, Cmds;
        public long DanglyCap, SlotCap, CmdCap;
        public int[] StageSlot = [], StageDangly = [], OrderSlots = [];
        public byte[] StageBucket = [];
        public MoverDrawCommand[] StageCmd = [], OrderCmds = [];
    }

    private static VkMvState _vkMv = new();

    /// <summary>One indexed indirect draw as the device reads it from the mover command buffer: Vulkan's
    /// <c>VkDrawIndexedIndirectCommand</c>, five words with the vertex offset signed.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MoverDrawCommand
    {
        public uint IndexCount;
        public uint InstanceCount;
        public uint FirstIndex;
        public int VertexOffset;
        public uint FirstInstance;
    }

    /// <summary>Bucket index for arena format <paramref name="fmt"/> and depth compare <paramref name="test"/>.</summary>
    internal static int MoverBucket(int fmt, CompareOp test)
        => (fmt << 1) | (test == CompareOp.Equal ? 1 : 0);

    /// <summary>Depth compare for depth bucket index <paramref name="depthKind"/> (0 = nearer-or-equal, 1 = equal).</summary>
    internal static CompareOp MoverDepthFromBucket(int depthKind)
        => depthKind == 1 ? CompareOp.Equal : WorldDepth.NearerOrEqual;

    /// <summary>Build one <see cref="MoverDrawCommand"/> for a mover draw.</summary>
    internal static MoverDrawCommand MoverIndirectCommand(int count, int firstIndex, int baseVertex)
        => new()
        {
            IndexCount = (uint)count,
            InstanceCount = 1u,
            FirstIndex = (uint)firstIndex,
            VertexOffset = baseVertex,
            FirstInstance = 0u,
        };

    /// <summary>Stable counting-scatter of <paramref name="count"/> staged non-dangly movers into contiguous
    /// <c>(format, depthTest)</c> bucket runs, writing per-bucket starts into <paramref name="bucketStart"/> and
    /// returning the total scattered count.</summary>
    internal static int ScatterMoverBuckets(int count, ReadOnlySpan<int> srcSlots, ReadOnlySpan<byte> srcBuckets,
                                            ReadOnlySpan<MoverDrawCommand> srcCmds,
                                            ReadOnlySpan<int> bucketCount, Span<int> bucketStart,
                                            Span<int> dstSlots, Span<MoverDrawCommand> dstCmds)
    {
        Span<int> cursor = stackalloc int[MoverBucketCount];
        int total = 0;
        for (int b = 0; b < MoverBucketCount; b++)
        {
            bucketStart[b] = cursor[b] = total;
            total += bucketCount[b];
        }
        for (int m = 0; m < count; m++)
        {
            int dst = cursor[srcBuckets[m]]++;
            dstSlots[dst] = srcSlots[m];
            dstCmds[dst] = srcCmds[m];
        }
        return total;
    }

    /// <summary>Drop the compiled mover velocity programs on <paramref name="vk"/> while preserving snapshot buffers.</summary>
    private static void VkMvDropPrograms(VkBackend vk)
    {
        VkMvState s = _vkMv;
        if (s.Dev != vk) return;
        VkProgFree(vk, s.Prog); s.Prog = null;
        VkProgFree(vk, s.Cut); s.Cut = null;
        s.Tried = s.CutTried = false;
    }

    /// <summary>The movers into <paramref name="vel"/>, after the camera field painted it, recorded by the Rust world pass
    /// (<see cref="VkWorldFlush"/>) from the sweep's own commands. Non-dangly movers batch into one indirect run per
    /// <c>(format, depthTest)</c> bucket under one bind; the others follow as one-command runs, a dangly part's bind carrying its
    /// snapshot offsets. <paramref name="cam"/>: the camera stage's block, on a frame DLSS rebuilds alone (<c>post.dlssfxmv</c>).</summary>
    internal static void VkMoverMotion(VkBackend vk, CommandList cl, ImageId vel, int w, int h, Matrix4x4* vp,
                                       in Matrix4x4 prevVp, ExtenderLog log, MotionCamBlock* cam = null)
    {
        VkMvState s = VkMvOwner(vk);
        int n = _mvN;
        if (n == 0 || _capturing || !VkMvEnsure(vk, s, log)) return;
        VkColourState c = _vkc;
        VkProg p = s.Prog!;
        VkMvEnsureStageCap(s, n);

        Span<int> bucketCount = stackalloc int[MoverBucketCount];
        bool cullRan = CullPassVk.Ran;
        bool frustumCull = _passFrustumOk;
        bool anyDangly = _mvDangly;
        int batchedN = 0, danglyN = 0, cutN = 0;
        // post.dlssfxmv: on a frame DLSS rebuilds, the see-through parts MoverCut names go on their own beside the dangly ones, and
        // read what stands behind them: the blended class's front depth, and whose surface it is where that pass named it
        VkOitState o = _vkOit;
        VkProg? cut = cam != null && Post.DlssFxMv.V && VkMvBehindReady(vk, s, w, h, log) && VkMvCutEnsure(vk, s, log) ? s.Cut : null;
        int behindN = o.FrontNamed ? 2 : 1;
        ReadOnlySpan<ImageId> behind = [o.FrontDepth, _vkIds.Tex];
        ReadOnlySpan<ImageBinding> behindOwn = [new(BindMotionFront, o.FrontDepth), new(BindMotionIds, _vkIds.Tex)];

        for (int k = 0; k < n; k++)
        {
            int d = _mvDraw[k].Draw, i = _dSlot[d];
            if (!DbSlot(i)) continue;
            if (frustumCull && !SphereInPass(i)) continue;
            int f = DbVaoKey(i);
            if ((uint)f >= MeshArena.Formats) continue;
            if (MeshArena.VkVbo((MeshArena.Fmt)f).IsNull) continue;
            bool cuts = cut != null && DrawCuts(d);
            if (cuts || (anyDangly && DanglyPrevNow(i)))
            {
                cutN += cuts ? 1 : 0;
                if (danglyN >= s.StageDangly.Length) VkMvEnsureDanglyCap(s, danglyN + 1);
                s.StageDangly[danglyN++] = k;
                continue;
            }
            int count, first, baseVtx;
            if (cullRan)
                CullPassVk.ResolveDrawLod(in _dSrc[d], in _dSph[i], in _dBox[i], out count, out first, out baseVtx);
            else (count, first, baseVtx) = _dSrc[d].Whole;
            if (count <= 0) continue;
            int bucket = MoverBucket(f, _mvDraw[k].Test);
            s.StageSlot[batchedN] = i;
            s.StageBucket[batchedN] = (byte)bucket;
            s.StageCmd[batchedN] = MoverIndirectCommand(count, first, baseVtx);
            bucketCount[bucket]++;
            batchedN++;
        }
        if (batchedN == 0 && danglyN == 0) return;

        if (!HeldBuffer.Doubled(vk, ref s.Dangly, ref s.DanglyCap, Math.Max((long)_dpUsed * sizeof(float), 64),
                                BufferUse.Storage, MemoryKind.Upload, "vk dangly prev"))
            return;
        if (danglyN > 0 && _dpUsed > 0)
            cl.UpdateBuffer(s.Dangly, 0, MemoryMarshal.AsBytes(_dpStage.Span[.._dpUsed]));
        // the dangly parts' commands follow the buckets', so one command buffer holds every draw
        int most = batchedN + danglyN;
        if (!HeldBuffer.Doubled(vk, ref s.Slots, ref s.SlotCap, Math.Max((long)most * sizeof(int), 1024),
                                BufferUse.Storage, MemoryKind.Upload, "vk mover slots"))
            return;
        if (!HeldBuffer.Doubled(vk, ref s.Cmds, ref s.CmdCap, Math.Max((long)most * sizeof(MoverDrawCommand), 4096),
                                BufferUse.Indirect, MemoryKind.Upload, "vk mover indirect"))
            return;
        Span<int> bucketStart = stackalloc int[MoverBucketCount];
        int total = batchedN > 0
            ? ScatterMoverBuckets(batchedN, s.StageSlot, s.StageBucket, s.StageCmd, bucketCount, bucketStart, s.OrderSlots, s.OrderCmds)
            : 0;

        ReadOnlySpan<BufferBinding> own = [new(BindBonesPrev, VkPrevBones), new(BindDanglyPrev, s.Dangly)];
        int arena0 = c.ArenaUsed;
        VkWorldBegin(WorldKindMover);
        var push = new VkBatchPush { AlphaCut = -1f };
        var raster = new RasterState(CullMode.None);
        int mdiCalls = 0;
        if (batchedN > 0)
        {
            int loose = VkMvStageLoose(p, vp, in prevVp, w, h, 0, 0);
            if (loose < 0 || !VkWorldOwnBind(p, loose, own)) { VkWorldAbandon(arena0); return; }
            for (int f = 0; f < MeshArena.Formats; f++)
                for (int di = 0; di < MoverDepthKinds; di++)
                {
                    CompareOp test = MoverDepthFromBucket(di);
                    int bk = MoverBucket(f, test);
                    for (int off = 0; off < bucketCount[bk]; off += MaxMoverIndirectChunk)
                    {
                        VkWorldRun(f, bucketStart[bk] + off, Math.Min(bucketCount[bk] - off, MaxMoverIndirectChunk), s.Slots,
                                   new DepthState(true, false, test), raster, VkTargets.Velocity, in push);
                        mdiCalls++;
                    }
                }
        }

        VkProg? bound = null;
        int boundDangly = -1;
        for (int dk = 0; dk < danglyN; dk++)
        {
            int k = s.StageDangly[dk];
            int d = _mvDraw[k].Draw, i = _dSlot[d];
            int count, first, baseVtx;
            if (cullRan)
                CullPassVk.ResolveDrawLod(in _dSrc[d], in _dSph[i], in _dBox[i], out count, out first, out baseVtx);
            else (count, first, baseVtx) = _dSrc[d].Whole;
            if (count <= 0) continue;
            VkProg by = cut != null && DrawCuts(d) ? cut : p;
            // cut parts that do not dangle share one bind while they follow each other
            int dangly = anyDangly && DanglyPrevNow(i) ? i : -1;
            if (by != bound || dangly != boundDangly)
            {
                (bound, boundDangly) = (by, dangly);
                int loose = VkMvStageLoose(by, vp, in prevVp, w, h, dangly < 0 ? 0 : _oDpBase[i], dangly < 0 ? 0 : _oDpN[i],
                                           by == cut ? cam : null, o.FrontNamed);
                if (loose < 0 || !VkWorldOwnBind(by, loose, own, sampledOwn: by == cut ? behindOwn[..behindN] : default))
                {
                    VkWorldAbandon(arena0);
                    return;
                }
            }
            s.OrderSlots[total] = i;
            s.OrderCmds[total] = MoverIndirectCommand(count, first, baseVtx);
            VkWorldRun(DbVaoKey(i), total++, 1, s.Slots, new DepthState(true, false, _mvDraw[k].Test), raster,
                       VkTargets.Velocity, in push);
        }
        if (total == 0) { VkWorldAbandon(arena0); return; }

        cl.UpdateBuffer(s.Slots, 0, MemoryMarshal.AsBytes(s.OrderSlots.AsSpan(0, total)));
        cl.UpdateBuffer(s.Cmds, 0, MemoryMarshal.AsBytes(s.OrderCmds.AsSpan(0, total)));
        // handed over here, for the cut program's bind may follow the pass's first draw, where no barrier can go: the vis-IDs are still an
        // attachment, the front depth is in the read layout its own pass left it in
        if (cutN > 0) cl.ReadImages(behind[..behindN]);
        ReadOnlySpan<ColorAttachment> colors = [new(vel, 0, 0, LoadOp.Load, StoreOp.Store, default)];
        // the sweep tests the scene depth and writes none of it, so the snapshot stays good
        if (!VkWorldFlush(cl, c, arena0, colors, new DepthAttachment(c.Depth, 0, 0, LoadOp.Load, StoreOp.Store, WorldDepth.Clear),
                          w, h, indirect: true, phase: 0, writesDepth: false, commands: s.Cmds))
            return;
        int drawn = _vkWorld.DrawnDraws;
        _mvDrawn += drawn;
        if (!s.Live && drawn > 0)
        {
            s.Live = true;
            log.Always($"AlloyRenderer: the Vulkan mover velocities are LIVE -- {drawn} moving record(s) over the camera field ({mdiCalls} indirect, {danglyN - cutN} dangly)");
        }
        // every run drew, so the cut ones did too
        if (!s.CutLive && cutN > 0 && drawn == total)
        {
            s.CutLive = true;
            log.Always($"AlloyRenderer: DLSS effect movers are LIVE -- {cutN} moving see-through part(s) write their own motion where they cover half the pixel, and that of what stands behind them elsewhere (post.dlssfxmv)");
        }
    }

    /// <summary>The sweep's block for the binds after it, <paramref name="danglyBase"/> and <paramref name="danglyCount"/> the
    /// part's place in the pre-solve positions. <paramref name="cam"/> and <paramref name="named"/>, whether the vis-IDs name what
    /// stands behind, are the cut program's. Negative when the arena is full.</summary>
    private static int VkMvStageLoose(VkProg p, Matrix4x4* vp, in Matrix4x4 prevVp, int w, int h, int danglyBase, int danglyCount,
                                      MotionCamBlock* cam = null, bool named = false)
    {
        var t = new RustAlloyMoverTerms
        {
            Vp = *vp, PrevVp = prevVp, Jitter = new(PostChain.JitterX, PostChain.JitterY), Size = new(w, h),
            DanglyBase = danglyBase, DanglyCount = danglyCount,
        };
        if (cam != null)
            (t.LodBias, t.IdsOn, t.InvVp, t.Reproj, t.SkyDome, t.SkyStep)
                = (PostChain.LodBias, named ? 1 : 0, cam->InvVp, cam->Reproj, cam->SkyDome, cam->SkyStep);
        return VkEffect(p, t);
    }

    /// <summary>Is one of this frame's movers a part <see cref="MoverCut"/> names?</summary>
    private static bool VkMvAnyCuts()
    {
        for (int k = 0; k < _mvN; k++)
            if (DrawCuts(_mvDraw[k].Draw)) return true;
        return false;
    }

    /// <summary>Will this frame's sweep ask whose surface stands behind a faint part (<c>post.dlssfxmv</c>)? Only on a frame DLSS is to
    /// rebuild, with such a part moving: on any other the front depth pass (<see cref="VkOitFrontDepth"/>) is as it was.</summary>
    private static bool VkMvAsksBehind() => Dlss.On && Post.DlssFxMv.V && !_capturing && VkMvAnyCuts();

    /// <summary>Does the blended class's front depth say what stands behind a faint part this frame? It does not under
    /// <c>alloy.oit</c> 0, nor when its pair was refused: those parts then go through the other program, said once.</summary>
    private static bool VkMvBehindReady(VkBackend vk, VkMvState s, int w, int h, ExtenderLog log)
    {
        VkOitState o = _vkOit;
        if (o.Dev == vk && o.FrontDepthSeq == _frameSeq && (o.W, o.H) == (w, h)) return true;
        if (!s.NoFrontSaid && VkMvAnyCuts())
        {
            s.NoFrontSaid = true;
            log.Always("AlloyRenderer: post.dlssfxmv sits out a frame -- see-through effects laid no front depth (alloy.oit 0, or its pair refused), so nothing says what stands behind a faint one: it hands DLSS its own motion from a fifth of the pixel, as without the setting");
        }
        return false;
    }

    private static void VkMvEnsureStageCap(VkMvState s, int need)
    {
        if (s.StageSlot.Length >= need) return;
        int cap = Math.Max(256, Math.Max(need, s.StageSlot.Length * 2));
        s.StageSlot = new int[cap];
        s.StageBucket = new byte[cap];
        s.StageCmd = new MoverDrawCommand[cap];
        s.OrderSlots = new int[cap];
        s.OrderCmds = new MoverDrawCommand[cap];
    }

    private static void VkMvEnsureDanglyCap(VkMvState s, int need)
    {
        if (s.StageDangly.Length >= need) return;
        int cap = Math.Max(64, Math.Max(need, s.StageDangly.Length * 2));
        Array.Resize(ref s.StageDangly, cap);
    }

    /// <summary>The sweep's state on <paramref name="vk"/>, replaced whole when the device is another.</summary>
    private static VkMvState VkMvOwner(VkBackend vk)
    {
        VkMvState s = _vkMv;
        if (s.Dev != vk) _vkMv = s = new VkMvState { Dev = vk };
        return s;
    }

    /// <summary>The sweep's program, made once per device; a refusal leaves movers on camera-only vectors, said once.</summary>
    private static bool VkMvEnsure(VkBackend vk, VkMvState s, ExtenderLog log)
    {
        if (s.Tried) return s.Prog != null;
        s.Tried = true;
        s.Prog = VkGet(vk, ProgId.Motion);
        if (s.Prog == null) log.Always("AlloyRenderer: the Vulkan mover velocity program was REFUSED (logged above) -- movers keep camera-only vectors");
        return s.Prog != null;
    }

    /// <summary><c>post.dlssfxmv</c>'s program, made once per device; refused, said once, its parts go through the other as on
    /// any other frame.</summary>
    private static bool VkMvCutEnsure(VkBackend vk, VkMvState s, ExtenderLog log)
    {
        if (s.CutTried) return s.Cut != null;
        s.CutTried = true;
        s.Cut = VkGet(vk, ProgId.MotionFeat);
        if (s.Cut == null) log.Always("AlloyRenderer: the DLSS effect mover program was REFUSED (logged above) -- post.dlssfxmv is off for this device: a faint moving effect hands DLSS its own motion");
        return s.Cut != null;
    }
}
