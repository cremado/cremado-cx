using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CX.Graphics;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// The one door every stage a golden composes goes through (P57b, the P57 review's a1). On a device it is the device's own
/// compile, unchanged; under a census it records the text as the device would compile it, with the line that composed it,
/// and hands back nothing, so the build chain's golden-shader gate compiles every golden's text with the build's shaderc.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>One stage text a golden composed, as the device's compile takes it, and the file and line of its door.</summary>
    internal readonly record struct GoldStage(string Label, ShaderStage Kind, string Text, string File, int Line);

    /// <summary>A census: the stage texts the goldens composed while it stood open.</summary>
    internal sealed class GoldCensusState
    {
        internal readonly List<GoldStage> Stages = [];
    }

    /// <summary>The open census, or null. Only the gate's host opens one; a game, a run-demo and the harness never do.</summary>
    internal static GoldCensusState? Census;

    /// <summary>The handle a door gives under a census: not null, so a golden goes on to its next stage, and never a
    /// device's (the census has none).</summary>
    private const uint CensusHandle = uint.MaxValue;

    /// <summary>A golden's compute stage over <paramref name="text"/>: the device's pipeline, or under a census the text
    /// recorded and the census's handle.</summary>
    internal static PipelineId GoldCompute(VkBackend vk, string text, string label,
                                           [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (Census is not { } c) return vk.CreateCompute(text, label);
        c.Stages.Add(new GoldStage(label, ShaderStage.Compute, VkBackend.Translate(text), file, line));
        return new PipelineId(CensusHandle);
    }

    /// <summary>A golden's pipeline let go: the device's destroy, nothing under a census. Where a golden goes on past a
    /// stage's cases (<see cref="RunCases"/> answers zeros under a census) to its next stage.</summary>
    internal static void GoldDestroy(VkBackend vk, PipelineId pipe)
    {
        if (Census == null) vk.Destroy(pipe);
    }

    /// <summary>A golden's graphics stage over GLSL text: the device's module, or under a census the text recorded and
    /// the census's handle.</summary>
    internal static ShaderId GoldShader(VkBackend vk, in ShaderDesc d, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (Census is not { } c) return vk.CreateShader(d);
        c.Stages.Add(new GoldStage(d.Label, d.Stage, VkBackend.Translate(d.Source), file, line));
        return new ShaderId(CensusHandle);
    }

    /// <summary>A golden's stage compiled to SPIR-V on the CPU (<see cref="VulkanToolchain.Compile"/>), or under a census
    /// the text recorded and nothing.</summary>
    internal static byte[]? GoldSpirv(string text, string label, ShaderStage kind, out string error,
                                      [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (Census is not { } c) return VulkanToolchain.Compile(text, label, kind, out error);
        c.Stages.Add(new GoldStage(label, kind, text, file, line));
        error = "recorded by the golden census";
        return null;
    }
}
