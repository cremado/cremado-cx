using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>The kilt golden's shadow view: one layer of a shadow map, its casters a content pair's batches over the colour
/// frame's own records, staged and recorded as a bake stages and records them.</summary>
public sealed unsafe partial class CasterPass
{
    /// <summary>A batch of the view: its content pair, and its commands among the view's.</summary>
    internal readonly record struct KiltCaster(int Feat, int Start, int Len);

    /// <summary>One indirect command, as the gather writes it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct KiltCommand(uint Indices, uint Instances, uint First, uint Vertex, uint Record);

    /// <summary>The view and what it draws from. The bake's own state is in its place for one recording at a time.</summary>
    internal sealed class KiltCast : IDisposable
    {
        /// <summary>The map's side, in texels.</summary>
        internal const int Side = 512;

        private readonly VkBackend _dev;
        private readonly KiltCaster[] _casters;
        private readonly CasterVkState _mine;
        private BufferId _cmds, _counts, _views;

        /// <summary>The map, a one-layer depth array cleared to 1.</summary>
        internal ImageId Depth { get; private set; }

        private KiltCast(VkBackend vk, KiltCaster[] casters)
        {
            (_dev, _casters) = (vk, casters);
            _mine = new CasterVkState { Dev = vk };
        }

        /// <summary>The view through <paramref name="vp"/> of <paramref name="commands"/>, or null when the device refused a part of
        /// it (logged).</summary>
        internal static KiltCast? Open(VkBackend vk, ExtenderLog log, in Matrix4x4 vp, KiltCaster[] casters, KiltCommand[] commands)
        {
            var c = new KiltCast(vk, casters);
            CasterVkState was = _vk;
            _vk = c._mine;
            bool made;
            try { made = VkMakePrograms(vk, log); }
            finally { _vk = was; }
            var view = new LayeredFixtureView { Vp = vp };
            uint[] counts = Array.ConvertAll(casters, static k => (uint)k.Len);
            c._cmds = LayeredFixtureBuffer(vk, MemoryMarshal.AsBytes(commands.AsSpan()), BufferUse.Storage | BufferUse.Indirect, "golden kilt cast commands");
            c._counts = LayeredFixtureBuffer(vk, MemoryMarshal.AsBytes(counts.AsSpan()), BufferUse.Storage | BufferUse.Indirect, "golden kilt cast counts");
            c._views = LayeredFixtureBuffer(vk, MemoryMarshal.AsBytes(new ReadOnlySpan<LayeredFixtureView>(in view)), BufferUse.Storage, "golden kilt cast view");
            c.Depth = vk.CreateImage(new ImageDesc(ImageKind.Tex2DArray, Format.D32F, Side, Side, 1, 1, 1, 1,
                                                   ImageUse.DepthTarget | ImageUse.Sampled | ImageUse.CopySrc | ImageUse.CopyDst, "golden kilt cast depth"));
            if (made && !c._cmds.IsNull && !c._counts.IsNull && !c._views.IsNull && !c.Depth.IsNull) return c;
            c.Dispose();
            return null;
        }

        /// <summary>The view into <paramref name="cl"/>, after the frame's uploads and outside any pass, by the rule of a map the
        /// frame shades by; <paramref name="drew"/> counts the batches that drew. False when Rust refused a step.</summary>
        internal bool Record(CommandList cl, out long drew)
        {
            drew = 0;
            int n = _casters.Length;
            (CasterVkState state, int groups, long calls, long skipped, bool anew) = (_vk, _gGroups, _mdiCalls, _mdiSkipped, _invalidate);
            int[] vao = _gVao[..n], start = _gStart[..n], len = _gLen[..n], dyn = _gDynN[..n], content = _gContent[..n];
            byte[] stage = _gStage[..n];
            CasterCut[] cut = _gCut[..n];
            _vk = _mine;
            try
            {
                for (int g = 0; g < n; g++)
                {
                    (_gContent[g], _gStart[g], _gLen[g]) = (_casters[g].Feat, _casters[g].Start, _casters[g].Len);
                    (_gVao[g], _gDynN[g]) = (AlloyRenderer.DbVaoBase + (int)MeshArena.Fmt.Skinned, 0);
                    (_gStage[g], _gCut[g]) = ((byte)StageContent, CasterCut.Opaque);
                }
                _gGroups = n;
                VkPollCasterLinks(_mine);
                _mine.PendingContent.Clear();
                Span<int> layer = [0];
                if (!VkClearLayers(cl, Depth, layer) || !VkCutBlocks(cl)) return false;
                VkPrepareContentCasters(_dev, cl);
                AlloyRenderer.VkRustCasterBinds(out _mine.FrameBinds);
                if (VkRustCast(_dev, _mine.Plain!) == 0 || VkRustCast(_dev, _mine.Mask!) == 0) return false;
                if (!VkRecordChunk(_dev, cl, Depth, Side, 1, 1 << CasterGather.SetStatic, false, _cmds, _counts, _views, waits: true)) return false;
                drew = _mdiCalls - calls;
                return true;
            }
            finally
            {
                (_vk, _gGroups, _mdiCalls, _mdiSkipped, _invalidate) = (state, groups, calls, skipped, anew);
                vao.CopyTo(_gVao, 0); start.CopyTo(_gStart, 0); len.CopyTo(_gLen, 0); dyn.CopyTo(_gDynN, 0); content.CopyTo(_gContent, 0);
                stage.CopyTo(_gStage, 0); cut.CopyTo(_gCut, 0);
            }
        }

        /// <summary>Has every batch its own pair's pipeline?</summary>
        internal bool Linked()
        {
            foreach (KiltCaster k in _casters)
                if (!_mine.ContentPipes.TryGetValue(k.Feat, out ContentPipeSet? set) || !set.Pipes.TryGetValue((int)MeshArena.Fmt.Skinned, out PipelineId id) || id.IsNull)
                    return false;
            return true;
        }

        public void Dispose()
        {
            _dev.WaitSubmitted();
            _dev.Destroy(_cmds); _dev.Destroy(_counts); _dev.Destroy(_views); _dev.Destroy(Depth); _dev.Destroy(_mine.Cuts);
            VkFreeContentPipes(_dev, _mine);
            VkCastFree(_dev, ref _mine.Plain);
            VkCastFree(_dev, ref _mine.Mask);
        }
    }
}
