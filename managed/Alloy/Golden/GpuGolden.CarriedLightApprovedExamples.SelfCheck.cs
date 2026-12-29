using System;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// The carried-light golden (approved-spec, E1-E3): the shipped <c>CxPointLight</c> and <c>CxCarryCeil</c> with
/// light.carrycap at 1.5, one light placed and the same light carried. Oracle: a 5 m light under the curve (0.5, 10),
/// at 5 cm, 2.5 m and 6 m, with the values the examples give worked by hand.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The distances from the light the cases shade at, in metres.</summary>
    private static readonly float[] CarryAt = [0.05f, 2.5f, 6f];

    private static void CarriedLightApprovedSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        string lf = ShaderSource.Get("cx_lightfrag.glsl");
        string point = Function(lf, "bool CxPointLight("), cut = Function(lf, "float CxReachCut(");
        string wrap = Function(lf, "float CxWrap("), linear = RustHost.ShdTokens(Function(lf, "vec3 CxLightLinear("));
        string ceil = Function(lf, "float CxCarryCeil(");
        bool have = point.Length > 0 && cut.Length > 0 && wrap.Length > 0 && linear.Length > 0 && ceil.Length > 0;
        check.Expect(have, "carried light: cx_lightfrag declares CxPointLight, CxReachCut, CxWrap, CxLightLinear and CxCarryCeil");
        if (!have) return;
        PipelineId pipe = GoldCompute(vk, Version + "layout(local_size_x = 1) in;\n" + CaseBlocks(1, 4) + """
            const vec3 uFalloff = vec3(1.0, 0.0, 1.0);
            const vec2 uAtten = vec2(0.5, 10.0);
            const vec2 uHot = vec2(0.0);
            const vec2 uCarry = vec2(1.5, 0.0);
            const float uReach = 0.0, uLightFloor = 0.0, uWrap = 0.0, uWrapN = 0.0, uDayDim = 1.0, cxLod = 1.0;
            float CxSurfFade(vec3 L) { return 1.0; }
            bool cxFragNormal = false;
            """ + Declaration(lf, "CX_SOFTEN") + linear + cut + wrap + ceil + point + """
            void main()
            {
                uint o = gl_WorkGroupID.x * uint(CX_GOLD_OUT);
                vec3 p = vec3(uIn[gl_WorkGroupID.x * uint(CX_GOLD_IN)], 0.0, 0.0);
                vec4 pr = vec4(0.0, 0.0, 0.0, 5.0);
                vec3 c, L; float att, f2, ndlRaw, ndl;
                bool placed = CxPointLight(pr, vec3(1.0), p, vec3(-1.0, 0.0, 0.0), false, c, L, att, f2, ndlRaw, ndl);
                uOut[o] = att; uOut[o + 1u] = placed ? 1.0 : 0.0;
                bool carried = CxPointLight(pr, vec3(1.0), p, vec3(-1.0, 0.0, 0.0), true, c, L, att, f2, ndlRaw, ndl);
                uOut[o + 2u] = att; uOut[o + 3u] = carried ? 1.0 : 0.0;
            }
            """, "golden carried light");
        float[]? got = pipe.IsNull ? null : RunCases(vk, log, pipe, CarryAt.Length, CarryAt, CarryAt.Length * 4, "golden carried light");
        vk.Destroy(pipe);
        check.Expect(got != null, "carried light: the stage was refused (logged above)");
        if (got == null) return;
        log.Info(FormattableString.Invariant(
            $"GpuGolden: carried light, placed/carried att {got[0]:F4}/{got[2]:F4} at 5 cm, {got[4]:F4}/{got[6]:F4} at 2.5 m, {got[8]:F4}/{got[10]:F4} at 6 m"));

        // Given a 5 m light under the curve (0.5, 10) and light.carrycap 1.5
        // When it is placed, and when it is carried, and shaded 5 cm from its centre
        // Then the placed light keeps the engine's peak, 2.00 near enough, and the carried one sits under the cap at
        // 0.75 + 0.75 (1 - e^-1.661) = 1.358, the C# twin's value for the same curve
        float twin = AlloyLights.CarryCeil(got[0], 1.5f);
        check.Expect(MathF.Abs(got[0] - 1.9958f) < 2e-3f && MathF.Abs(got[2] - 1.3576f) < 2e-3f && MathF.Abs(got[2] - twin) < 1e-4f,
            $"carried light E1: at 5 cm placed {got[0]:F4} (2.00), carried {got[2]:F4} (1.358, the twin says {twin:F4})");

        // Given the same two lights shaded 2.5 m out, where the curve is 0.25, under half the cap
        // Then the carried light is exactly the placed one: the outer pool keeps the engine's curve
        check.Expect(MathF.Abs(got[4] - 0.25f) < 1e-3f && got[6] == got[4] && got[5] == 1f && got[7] == 1f,
            $"carried light E2: at 2.5 m placed {got[4]:F4} and carried {got[6]:F4} must be one value, 0.25");

        // Given the same two lights shaded 6 m out, past the 5 m radius
        // Then neither lights anything, carried or not
        check.Expect(got[9] == 0f && got[11] == 0f && got[8] == 0f && got[10] == 0f,
            $"carried light E3: at 6 m both are out of reach (placed {got[9]}, carried {got[11]})");
    }
}
