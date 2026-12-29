using System.Collections.Generic;
using System.Diagnostics;
using CX.Framework;

namespace CX.Alloy;

/// <summary>A part whose material's own stages place it or cut it waits for them instead of drawing the stock ones meanwhile
/// (<c>alloy.asyncpairs</c>): no colour, no depth and no shadow until what a pass needs of the pair is built, or refused, or
/// <see cref="PairWaitSeconds"/> have gone by. A part its pair only shades draws plain, as upstream has it.</summary>
// Fork: P30's rule, on the background builds of v0.17.3 and now of v0.19.0. By the stock stages a kilt stands as its model was
// exported, over the cloak its vertex half tucks it under, and a hair card is solid where its own cut leaves strands. Upstream
// draws such a part plain for as long as the worker takes, which on the first start of a new build is seconds. The live line let
// an opaque part cast its plain shadow meanwhile; here the shadow waits too.
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The longest a part waits for one program or pipeline. A refusal the device tries again (no memory) answers as a
    /// build under way does, so only this ends that wait: the part draws plain then, until its pair is ready.</summary>
    internal const int PairWaitSeconds = 60;

    /// <summary>A part nobody asked about for this long was out of sight: its wait starts over when it is asked about again. A shadow
    /// map asks once for each time it is made, so a caster's wait runs on.</summary>
    internal const int PairGapSeconds = 1;

    /// <summary>Waits held at once. A full table lets go of those that are over; full of waits under way, it takes no more, and a
    /// part past them draws plain.</summary>
    internal const int MaxPairWaits = 1024;

    /// <summary>What a wait is for where that is no <see cref="VkTargets"/>: the layered caster's two pipelines, and the reading of
    /// the pair itself.</summary>
    internal const int PairIntoCaster = 29, PairIntoCasterClamped = 30, PairIntoRead = 31;

    /// <summary>The waits there are.</summary>
    internal sealed class PairWaitState
    {
        /// <summary>When the wait for each program or pipeline began, by <see cref="PairAsk"/>, 0 once an ask found it over, and when it
        /// was last asked about.</summary>
        public readonly Dictionary<long, (long From, long Asked)> Since = new();
        /// <summary>An ask found its wait over, and no bake has looked since.</summary>
        public bool Over;
    }

    private static readonly PairWaitState _pairWaits = new();

    /// <summary>Does a part wait for a pair that stands so? While the pair is not read yet, so nobody knows what its stages do, or
    /// while something it draws through is <paramref name="building"/> and its depth may be its own.</summary>
    internal static bool PairWaits(bool settled, bool ownDepth, bool building) => !settled || building && ownDepth;

    /// <summary>One ask of pair <paramref name="feat"/> in its build <paramref name="epoch"/>: the <paramref name="v"/> program for
    /// arena format <paramref name="fmt"/> into <paramref name="into"/> under blend key <paramref name="blend"/>.</summary>
    internal static long PairAsk(int feat, int epoch, ContentVariant v, int fmt, int into, int blend)
        => (long)((ulong)((uint)epoch & 0xFFFFFFF) << 35 | (ulong)(uint)feat << 18 | (ulong)((uint)fmt & 7) << 15 | (ulong)v << 12
                  | (ulong)((uint)into & 31) << 7 | (uint)blend & 127);

    private static long PairWaitLimit => PairWaitSeconds * Stopwatch.Frequency;

    /// <summary>Is the wait for <paramref name="ask"/> in <paramref name="w"/> within its limit at <paramref name="now"/>? The first
    /// ask starts its clock, and so does one after <see cref="PairGapSeconds"/> without any, but for a <paramref name="caster"/>.
    /// <paramref name="over"/> is set the one time it is found to have run out.</summary>
    internal static bool PairClock(PairWaitState w, long ask, long now, out bool over, bool caster = false)
    {
        over = false;
        Dictionary<long, (long From, long Asked)> since = w.Since;
        if (!since.TryGetValue(ask, out (long From, long Asked) at))
        {
            if (since.Count >= MaxPairWaits)
                foreach ((long old, (long began, _)) in since)
                    if (began == 0 || now - began >= PairWaitLimit) since.Remove(old);
            if (since.Count >= MaxPairWaits) return false;
            at = (now, now);
        }
        if (at.From == 0) return false;
        if (!caster && now - at.Asked >= PairGapSeconds * Stopwatch.Frequency) at.From = now;
        bool waits = now - at.From < PairWaitLimit;
        since[ask] = (waits ? at.From : 0, now);
        if (!waits) over = w.Over = true;
        return waits;
    }

    /// <summary>Does a lit draw of pair <paramref name="feat"/> sit out, its <paramref name="v"/> program for format
    /// <paramref name="fmt"/> into <paramref name="into"/> still <paramref name="building"/>? Never under a loading hold, which hides
    /// the world, nor in a capture, which draws every pair plain.</summary>
    private static bool PairSitsOut(int feat, ContentVariant v, int fmt, int into, int blend, bool building)
    {
        if (!Renderer.AsyncPairs.V || _capturing || _vkc.Dev is not { UnderHold: false } || !ContentPrograms.Known(feat)) return false;
        bool settled = ContentPrograms.Settled(feat);
        if (!PairWaits(settled, ContentPrograms.OwnDepth(feat), building)) return false;
        int epoch = ContentPrograms.Epoch(feat);
        long ask = settled ? PairAsk(feat, epoch, v, fmt, into, blend) : PairAsk(feat, epoch, ContentVariant.Forward, 0, PairIntoRead, 0);
        bool waits = PairClock(_pairWaits, ask, Stopwatch.GetTimestamp(), out bool over, into is PairIntoCaster or PairIntoCasterClamped);
        if (over)
            _log?.Always($"AlloyRenderer: Vulkan content {feat} {v} is not built after {PairWaitSeconds} s -- its parts draw plain "
                       + "until it is, instead of sitting out (alloy.asyncpairs)");
        return waits;
    }

    /// <summary><see cref="PairSitsOut"/> of batch <paramref name="g"/>, which would draw as its pair's <paramref name="v"/> into
    /// <paramref name="targets"/>. False for a batch of no pair, and for an unlit one, which never draws through its pair.</summary>
    private static bool VkPairSitsOut(int g, ContentVariant v, VkTargets targets, int blendKey, bool building)
        => _batch[g].Lit && ShaderFeatures.IsContent(_batch[g].Feat)
           && PairSitsOut(_batch[g].Feat, v, _batch[g].Vao & ~DbArenaVaoBit, (int)targets, blendKey, building);

    /// <summary>Does batch <paramref name="g"/> sit a depth or mask pass out because its pair is not read yet? It would lay the
    /// stock shape there, which the pair may move or cut.</summary>
    internal static bool VkPairUnread(int g)
        => _batch[g].Lit && ShaderFeatures.IsContent(_batch[g].Feat) && !ContentPrograms.Settled(_batch[g].Feat)
           && VkPairSitsOut(g, ContentVariant.Depth, VkTargets.Prepass, 0, building: false);

    /// <summary>Does own-depth batch <paramref name="g"/> sit the G-buffer pass out? The prepass asks with that pass's own ask,
    /// program and pipeline both, and lays none of its depth then: a hole would stand where the part is.</summary>
    private static bool VkPairColourWaits(int g)
    {
        int feat = _batch[g].Feat;
        if (!ShaderFeatures.OutOfPrepass(feat)) return false;
        ContentVariant v = ContentPrograms.HasDeferred(feat) ? ContentVariant.Deferred : ContentVariant.Forward;
        VkTargets into = _vkc.GbufSet;
        bool building = false;
        return VkPairProgram(feat, v, g, into, 0, _vkc.Dev!.UnderHold, ref building) == null && VkPairSitsOut(g, v, into, 0, building);
    }

    /// <summary>Does a caster of pair <paramref name="feat"/> sit the shadow maps out while its layered twin, or that twin's
    /// pipeline for format <paramref name="fmt"/>, is on its way?</summary>
    internal static bool VkCasterSitsOut(int feat, int fmt, bool clamp)
        => PairSitsOut(feat, ContentVariant.CasterLayer, fmt, clamp ? PairIntoCasterClamped : PairIntoCaster, 0, building: true);

    /// <summary>Has a wait run out since <paramref name="seen"/>, which moves on to now? A shadow map kept without a part that
    /// waited is baked again then.</summary>
    internal static bool VkPairWaitRanOut(ref long seen)
    {
        long was = seen;
        seen = Stopwatch.GetTimestamp();
        return PairRanOut(_pairWaits, was, seen);
    }

    /// <summary>Did a wait of <paramref name="w"/> run out between <paramref name="was"/> and <paramref name="now"/> with nobody asking,
    /// or has an ask found one over since the last look? Told once.</summary>
    internal static bool PairRanOut(PairWaitState w, long was, long now)
    {
        bool over = w.Over;
        w.Over = false;
        foreach ((long since, _) in w.Since.Values) over |= since != 0 && now - since >= PairWaitLimit && was - since < PairWaitLimit;
        return over;
    }
}
