using System;
using CX.Framework;

namespace CX.Alloy;

public sealed unsafe partial class AlloyRenderer
{
    /// <summary>What the passes do with a faded batch (<see cref="Batch.Faded"/>), off-device: the push word's bit against the
    /// lit stage's own text, the slot it rides, and the front-depth floor against the game's half. Oracle: that text, the push
    /// block's member order, and coverages worked by hand.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void FadedBatchSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyRenderer.FadedBatchSelfCheck");
        check.Expect(ShaderSource.Get("cx_ownlit_head.glsl").Contains($"const int CX_BLEND_GHOST = {BlendGhost};", StringComparison.Ordinal),
                     "cx_ownlit_head names the faded bit as the host does");
        check.Expect(ShaderSource.Get("cx_ownlit_tail.glsl").Contains("if ((uOitGob & CX_BLEND_GHOST) != 0) cxOutA = min(coverage, d.rot.w);", StringComparison.Ordinal),
                     "a faded content part's kept texels take the fade itself in the lit tail");
        VkBatchPush push = default;
        int slot = Array.IndexOf(ProgramChecks.PushNames, "uOitGob");
        check.Expect(slot >= 0 && StructPlace.At(&push, &push.OitGob) == slot * sizeof(int),
                     $"VkBatchPush.OitGob sits where the push block declares uOitGob (member {slot})");
        // Given a character hiding, which the game draws at half alpha
        // When its texels are tested for the front depth the accumulation decays from
        // Then its whole texels lay it, which the usual floor of a half turned away, and its soft fringe does not
        const float half = 0.5f;
        check.Expect(1f * half <= OitFrontDepthCut && 1f * half > FadedFrontDepthCut && 0.85f * half > FadedFrontDepthCut && 0.6f * half <= FadedFrontDepthCut,
                     $"a hiding character's whole texels anchor the front depth ({half} against {FadedFrontDepthCut}, {OitFrontDepthCut} unfaded)");
        log.Info(check.Ok ? "AlloyRenderer.FadedBatchSelfCheck: passed" : "AlloyRenderer.FadedBatchSelfCheck: FAILED");
    }
}
