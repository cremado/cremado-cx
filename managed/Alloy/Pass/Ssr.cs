using CX.Framework;

namespace CX.Alloy;

/// <summary>
/// What the screen-space reflection's stages share: the period line's clause and the stages' contract check. The pass
/// itself is <c>AlloyRenderer.VkSsr</c> over <c>cx_alloy::ssr</c>, whose <c>cx_core</c> decisions hold the ray budget.
/// </summary>
internal static class Ssr
{
    /// <summary>The period line's clause: whether the reflections are asked for at all.</summary>
    internal static string Stats(int frames) => $"ssr {(Lighting.Ssr.V ? "on" : "off")}";

    /// <summary>Off-device: every <c>light.ssrdetail</c> choice is a block shift the pass has a ray budget for -- full, half
    /// or quarter, <c>cx_core::alloy::pass::ssr::STEPS</c>'s three rungs (oracle: the knob's own declaration), and the trace samples no colour, probe or mirror (oracle: the trace's GLSL text).</summary>
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);
        string trace = ShaderSource.Get("cx_ssrtrace_f.glsl");
        check.Expect(Array.TrueForAll(Lighting.SsrDetail.Values, v => v is >= 0 and <= 2), "every light.ssrdetail choice has its ray budget");
        check.Expect(!trace.Contains(" uColor;") && !trace.Contains("samplerCube uProbe;") && !trace.Contains(" uPlanar;"),
          "the trace fetches no colour, probe or mirror: it writes the hit and its pdf alone");
        // weather.puddlelayer's sky flag (cx_ssrrec): the trace's own record reader takes a film that mirrored the sky as
        // CxRecRead does, and the dry scan's literal (cx_core::alloy::shader::stages) is the flag's value
        string dry = SlotPrograms.Text(RustHost.PassSsr, RustHost.SsrSlotDry, new ProgAt(8)).Cs;
        check.Expect(trace.Contains("float rz = sky ? r.z - CX_SSR_SKY : r.z;") && trace.Contains("if (!(r.w > 0.0) || !(rz < uSsr.x)) return false;")
                     && trace.Contains("if (sky) cw = vec3(cw.r);") && ShaderSource.Get("cx_ssrrec.glsl").Contains("const float CX_SSR_SKY = 2.0;")
                     && dry.Contains("bool sky = r.z >= 2.0;"),
          "the trace reads a film's sky record past the flag, its weight grey, and the dry scan's 2.0 is that flag");
        log.Info(check.Ok ? "Ssr.SelfCheck: passed" : "Ssr.SelfCheck: FAILED");
    }
}
