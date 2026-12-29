using System;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Headless check of <c>light.carrycap</c>'s soft ceiling: the GLSL <c>CxCarryCeil</c>, mirrored here and pinned
/// to the shipped text, so the shape this check proves is the one that ships.</summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>The shipped <c>CxCarryCeil</c>, character for character: the check fails on a library that differs.</summary>
    private const string CarryCeilGlsl = "float CxCarryCeil(float att, float cap)\n{\n    float k = cap * 0.5;\n"
                                       + "    return cap <= 0.0 || att <= k ? att : k + k * (1.0 - exp(-(att - k) / k));\n}";

    /// <summary>The C# twin of <c>CxCarryCeil</c>: <paramref name="att"/> unchanged up to half the cap, then easing toward
    /// the cap and never reaching it. A cap of 0 or less is no ceiling.</summary>
    internal static float CarryCeil(float att, float cap)
    {
        float k = cap * 0.5f;
        return cap <= 0f || att <= k ? att : k + k * (1f - MathF.Exp(-(att - k) / k));
    }

    /// <summary>The ceiling's promises over a grid of curve values (0 to 40, past the engine's peak of about 34.5) and
    /// caps. Oracle: cap 1.5 at att 1.5 is 0.75 + 0.75 x (1 - 1/e) = 1.2241, worked by hand; the rest is the shape's own
    /// definition: the identity up to k = cap / 2, value and slope continuous at k, never falling, under the cap.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void CarryCapSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyLights.CarryCapSelfCheck");
        check.Expect(FragmentLib.Contains(CarryCeilGlsl), "cx_lightfrag's CxCarryCeil is the text this check mirrors");
        check.Expect(ShaderStages.Source(ShdClusterCs).Contains(CarryCeilGlsl),
            "cx_lightbuild's CxCarryCeil is the same text: the build's floor takes a carried light's ceiling as the walk does");
        float worked = CarryCeil(1.5f, 1.5f), peak = CarryCeil(34.5f, 1.5f);
        check.Expect(MathF.Abs(worked - 1.2241f) < 1e-4f, $"cap 1.5 at att 1.5 is 1.2241 (got {worked:F5})");
        check.Expect(peak <= 1.5f && peak > 1.4999f, $"the engine's peak, att 34.5, lands just under cap 1.5 (got {peak:F6})");
        ReadOnlySpan<float> caps = [0.1f, 0.5f, 1f, 1.5f, 3f, 10f];
        int moved = 0, fell = 0, over = 0, reached = 0, capped0 = 0, joint = 0;
        foreach (float cap in caps)
        {
            float k = cap * 0.5f, prev = 0f;
            for (int i = 0; i <= 4000; i++)
            {
                float att = i * 0.01f, y = CarryCeil(att, cap);
                if (att <= k && y != att) moved++;
                if (y < prev) fell++;
                if (y > cap) over++;
                if (att <= 6f * cap && y >= cap) reached++;   // a float tells the gap from the cap this far out
                if (CarryCeil(att, 0f) != att || CarryCeil(att, -1f) != att) capped0++;
                prev = y;
            }
            float h = k * 1e-3f, at = CarryCeil(k, cap), below = (at - CarryCeil(k - h, cap)) / h, above = (CarryCeil(k + h, cap) - at) / h;
            if (at != k || MathF.Abs(below - 1f) > 0.01f || MathF.Abs(above - 1f) > 0.01f) joint++;
            if (CarryCeil(1e30f, cap) > cap || CarryCeil(float.PositiveInfinity, cap) > cap) over++;
        }
        check.Expect(moved == 0, $"below half the cap the curve is unchanged ({moved} values moved)");
        check.Expect(joint == 0, $"at half the cap the value and the slope carry straight on ({joint} caps kinked)");
        check.Expect(fell == 0, $"a brighter curve never comes out dimmer ({fell} steps fell)");
        check.Expect(over == 0 && reached == 0, $"the ceiling never passes the cap ({over}) and stays under it ({reached} reached it)");
        check.Expect(capped0 == 0, $"a cap of 0 leaves every value as it was ({capped0} changed)");
        log.Info(check.Ok ? "AlloyLights.CarryCapSelfCheck: passed" : "AlloyLights.CarryCapSelfCheck: FAILED");
    }
}
