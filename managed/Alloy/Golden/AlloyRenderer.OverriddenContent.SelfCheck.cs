using System;
using System.Collections.Generic;
using System.Text;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

public sealed unsafe partial class AlloyRenderer
{
    /// <summary>A player's own copy of a CX library that does not compile, in the three kinds of program nothing else stands in
    /// for: a content pair, a hosted sky and the lightmap bake. Oracle: the shipped libraries compile, so each program is there
    /// and its loss is counted once. Turns red when one of them is given up with the override.</summary>
    internal static void OverriddenContentSelfCheck(VkBackend vk, Checker check)
    {
        const string Vs = "cx_sc_overrid_vs", Fs = "cx_sc_overrid_fs", Sky = "cx_sc_overrid_sk";
        // the fog reaches every pair, its mix the sky's stage too, and the lamps' shadow filter the bake
        static string? Chain(string n) => n switch
        {
            Vs => ContentStage.Stock.Vs,
            Fs => ContentStage.FixtureText("cx_fixcutpre"),
            Sky => "void main() { gl_FragColor = vec4(0.25, 0.5, 0.75, 1.0); }\n",
            "cx_fog" or "cx_fogmix" or "cx_localshadow" => ShaderSource.Raw(n + ".glsl") + "\nfloat cxBroken = cxNoSuchName;\n",
            _ => ContentStage.FixtureText(n),
        };
        var lost = new List<string>();
        (ExtenderLog? log, VkColourState colour, Action<string>? noted) = (_log, _vkc, OnPassShaderFallback);
        try
        {
            _log = new ExtenderLog();
            _vkc = new VkColourState { Dev = vk };
            OnPassShaderFallback = lost.Add;
            (bool pair, bool sky, bool bake) = HostedFixture.Over(Chain, () =>
            {
                int feat = ContentPrograms.Register(Db.MtrDef.Parse(Encoding.ASCII.GetBytes($"customshadervs {Vs}\ncustomshaderfs {Fs}\n"), "selfcheck"));
                ContentPrograms.Want(feat);
                ContentPrograms.EnsureWanted();
                VkProg? p = null;
                bool compiling = ContentPrograms.AskReady(feat);
                for (int i = 0; p == null && compiling && i < 6000; i++)
                {
                    p = VkContent(feat, ContentVariant.Forward, out compiling);
                    if (compiling) BlockingWait.Sleep(10, "a self-check, before any frame");
                }
                VkProgFree(vk, p);
                return (p != null, MadeOverridden(vk, SlotPrograms.Sky(vk, SkyStage.Names("", Sky, false, false), "")?.Got),
                        MadeOverridden(vk, SlotPrograms.Get(vk, (uint)ProgEffect.LightmapBake)));
            });
            check.Expect(pair, "a content pair with a broken library override in it runs on the shipped library");
            check.Expect(sky, "a hosted sky with a broken library override in it is drawn on the shipped library");
            check.Expect(bake, "the lightmap bake with a broken library override in it builds from the shipped library");
            string counted = string.Join(", ", lost), want = $"content pair {Vs}/{Fs}, sky /{Sky}, lightmap bake";
            check.Expect(counted == want, $"each override lost is counted once, under its program's name ({counted})");
            RustHost.BridgeLog?.Info(pair && sky && bake && counted == want
                ? "GpuGolden: override fallback HELD -- a content pair, a hosted sky and the lightmap bake each built from the shipped library in a broken one's place"
                : "GpuGolden: override fallback FAILED");
        }
        finally { (_log, _vkc, OnPassShaderFallback) = (log, colour, noted); }
    }

    /// <summary>Is <paramref name="got"/> a program? It is freed.</summary>
    private static bool MadeOverridden(VkBackend vk, ProgGot? got)
    {
        if (got is not { Made: true } g) return false;
        RustHost.ProgFree(vk.Handle, g.Handle);
        return true;
    }
}
