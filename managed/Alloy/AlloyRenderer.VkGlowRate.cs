using System;
using System.Numerics;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>The glow layer's stock programs at a coarse fragment shading rate: at <c>alloy.glowrate</c> N they shade once
/// per NxN block while coverage, depth and the add stay per pixel, and their material samples take <c>uLodBias - log2 N</c>,
/// which scales the block's derivatives back to one pixel's, so a texture keeps the mip it had.</summary>
// Fork (#512). The additive class draws into the glow layer through the lamp walk, and a light shaft is a stack of lit
// sheets (Haze's psp_c09: 191 faces, 550 m2 of additive planes in a 2.5 x 10 x 5 m box, about 18 layers a pixel), so every
// layer walks the froxel's lamps again. A content pair's program keeps every pixel: its own stage may lean on per-pixel terms.
// The rate is a pipeline's fixed state, and the world pass's pipelines are Rust's (cx_alloy::world::pipe_state, for a bind
// flagged WorldFlagCoarse); VkTryPipeline describes the same ones for the prewarm. A device that draws no pipeline rate shades
// every pixel, whatever the knob asks, and the glow pass says so.
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>What the glow pass last said about its rate, so a change is said once.</summary>
    private sealed class VkGlowRateState { public int Said = -1; }

    private static readonly VkGlowRateState _vkGlowRate = new();

    /// <summary>The rate <c>alloy.glowrate</c> asks, as the device draws it: 4, 2 or 1.</summary>
    internal static int VkGlowRateNow => VkGlowRateOf(Renderer.GlowRate.V, _vkc.Dev?.CoarseShading ?? 1);

    /// <summary>The rate knob value <paramref name="knob"/> gives on a device whose largest pipeline rate is
    /// <paramref name="device"/>: never past either, always 1, 2 or 4.</summary>
    internal static int VkGlowRateOf(int knob, int device) => VkBackend.FragmentRate(knob, device);

    /// <summary>Does a program shade coarse at the glow layer's rate? The two stock glow-layer programs alone.</summary>
    internal static bool VkGlowTakes(ProgId id, int feat) => feat == 0 && (id == ProgId.LitGlow || id == ProgId.FullbrightGlow);

    /// <summary>The rate program <paramref name="p"/> draws into the glow layer at: <see cref="VkGlowRateNow"/> for a stock
    /// glow program, 1 for every other.</summary>
    private static int VkGlowRate(VkProg p) => VkGlowTakes(p.Id, p.Feat) ? VkGlowRateNow : 1;

    /// <summary>The material LOD bias a fragment shading at <paramref name="rate"/> takes for the frame's
    /// <paramref name="bias"/>: the stage scales its derivatives by <c>exp2(uLodBias)</c>, and a block's are
    /// <paramref name="rate"/> pixels' worth, so <c>log2 rate</c> comes off. <paramref name="bias"/> itself at 1.</summary>
    internal static float VkGlowBias(float bias, int rate) => rate >= 4 ? bias - 2f : rate >= 2 ? bias - 1f : bias;

    /// <summary><see cref="VkStageLoose"/> for a program shading at <paramref name="rate"/>: the pass's shared terms with the
    /// bias such a fragment takes (<see cref="VkGlowBias"/>), put back for the programs after it.</summary>
    private static int VkStageCoarse(VkProg p, int rate, in Matrix4x4 vp, int* viewport, float near, float far)
    {
        VkTermsState t = VkSharedTerms(p.Lit, viewport, near, far, again: !_vkWorld.Collecting);
        float bias = t.Feat.LodBias;
        t.Feat.LodBias = VkGlowBias(bias, rate);
        int at = VkStageLoose(p, in vp, viewport, near, far);
        t.Feat.LodBias = bias;
        return at;
    }

    /// <summary>The glow pass's rate in cx.log, once per change: what it shades at, the knob, and the device's largest.</summary>
    private static void VkGlowRateSay(ExtenderLog log, int draws)
    {
        int rate = VkGlowRateNow, knob = Renderer.GlowRate.V, device = _vkc.Dev?.CoarseShading ?? 1;
        int key = rate * 100 + VkGlowRateOf(knob, 4) * 10 + device;
        if (_vkGlowRate.Said == key) return;
        _vkGlowRate.Said = key;
        log.Always(rate > 1
            ? $"AlloyRenderer: [glowrate] the glow layer's stock sheets shade once per {rate}x{rate} pixels (alloy.glowrate {knob}, "
              + $"the device up to {device}x{device}); edges, depth and the add stay per pixel, and their material samples take a "
              + $"bias of -{(rate >= 4 ? 2 : 1)} so they keep their detail; {draws} additive draw(s) this frame"
            : $"AlloyRenderer: [glowrate] the glow layer shades every pixel (alloy.glowrate {knob}, the device up to {device}x{device}); "
              + $"{draws} additive draw(s) this frame");
    }

    /// <summary>The glow layer's rate, off-device. Oracle: tables written by hand -- the knob's declaration, the rate per
    /// knob and device, which programs take it, and the bias per rate.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void GlowRateSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyRenderer.GlowRateSelfCheck");
        Knob<int> k = Renderer.GlowRate;
        check.Expect(k.Key == "alloy.glowrate" && k.Default == 4 && k.Tier == Tier.ChatOnly && k.Effect == Effect.Live
                     && k.Values.Length == 3 && k.Values[0] == 1 && k.Values[1] == 2 && k.Values[2] == 4,
                     "alloy.glowrate is a live chat-only dropdown of 1, 2 and 4, at 4");

        // the rate per knob and device's largest: never past either, always a power of two, 1 below 2
        ReadOnlySpan<(int Knob, int Device, int Rate)> rates =
            [(1, 4, 1), (2, 4, 2), (4, 4, 4), (4, 2, 2), (4, 1, 1), (2, 1, 1), (2, 2, 2), (3, 4, 2), (0, 4, 1), (8, 4, 4)];
        foreach (var r in rates)
            check.Expect(VkGlowRateOf(r.Knob, r.Device) == r.Rate, $"knob {r.Knob} on a device of {r.Device} shades at {r.Rate}");

        // the stock glow programs alone shade coarse
        check.Expect(VkGlowTakes(ProgId.LitGlow, 0) && VkGlowTakes(ProgId.FullbrightGlow, 0),
                     "the stock lit and unlit glow programs take the rate");
        check.Expect(!VkGlowTakes(ProgId.Lit, 0) && !VkGlowTakes(ProgId.LitBlended, 0)
                     && !VkGlowTakes(ProgId.Fullbright, 0) && !VkGlowTakes(ProgId.LitDeferred, 0),
                     "no program outside the glow layer takes it");
        check.Expect(!VkGlowTakes(ProgId.LitGlow, 7), "a content pair's program keeps every pixel");

        // the bias: today's at 1 (bit for bit), log2 of the rate off it above; a block's derivative times exp2 of it is a pixel's
        check.Expect(VkGlowBias(-1f, 1) == -1f && VkGlowBias(-0.75f, 1) == -0.75f && VkGlowBias(0f, 1) == 0f,
                     "at 1 the material bias is the frame's own");
        check.Expect(VkGlowBias(-1f, 2) == -2f && VkGlowBias(-1f, 4) == -3f && VkGlowBias(0f, 4) == -2f,
                     "at 2 and 4 the bias drops by 1 and 2");
        check.Expect(4f * MathF.Pow(2f, VkGlowBias(-1f, 4)) == 0.5f && 2f * MathF.Pow(2f, VkGlowBias(-1f, 2)) == 0.5f,
                     "a 4x4 or 2x2 block's derivative takes the 0.5 a pixel's takes at the frame's -1");
        log.Info(check.Ok ? "AlloyRenderer.GlowRateSelfCheck: passed" : "AlloyRenderer.GlowRateSelfCheck: FAILED");
    }
}
