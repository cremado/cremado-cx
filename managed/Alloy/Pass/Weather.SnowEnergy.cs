using System;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy;

/// <summary><c>weather.snowenergy</c>: by day, sunlit snow takes no more light than its direct term. The lit stage
/// (<c>cx_ownlit_light</c>) takes the skin-light leak and the snow wrap's lit-side share back out of the sun's diffuse on
/// snow, by the strength worked out here; at 0 it skips the block, which is upstream's shader to the bit.</summary>
internal static unsafe partial class Weather
{
    /// <summary>How far past the terminator stock's softened N.L reaches (<c>CX_SOFTEN</c>, cx_lightfrag).</summary>
    private const float SnowSoften = 0.25f;

    /// <summary><c>uSnowEnergy</c> for this frame's lit binds: the knob times the daylight weight; 0 on a captured frame and
    /// with the weather off, frames whose snow cover is 0 anyway.</summary>
    internal static float SnowEnergyNow(bool capturing)
        => !capturing && !_off && Enabled.V
            ? SnowEnergyAt(SnowEnergy.V, FrameInputs.Night, FrameInputs.Interior, FrameInputs.HasAreaDiffuse,
                           FrameInputs.AreaDiffuse, Lighting.DayLow.V, Lighting.DayHigh.V)
            : 0f;

    /// <summary>The knob times the daylight weight, the smoothstep of the area sun's linear luminance over
    /// <c>light.daylow</c>..<c>dayhigh</c> (the ramp lamps dim by). 0 on the night palette, indoors and before a sun is
    /// read, so moonlit snow is v0.14.0's however bright the moon.</summary>
    internal static float SnowEnergyAt(float knob, bool night, bool interior, bool hasSun, Vector3 sun, float lo, float hi)
    {
        if (knob <= 0f || night || interior || !hasSun) return 0f;
        float lum = 0.2126f * sun.X + 0.7152f * sun.Y + 0.0722f * sun.Z;
        float t = Math.Clamp((lum - lo) / MathF.Max(hi - lo, 1e-3f), 0f, 1f);
        return knob * t * t * (3f - 2f * t);
    }

    /// <summary>The sun's diffuse on a snowed face per unit of its colour, as the lit stage sums it at dirOcc 1 with no normal
    /// map: the softened direct term, the leak (<paramref name="sssW"/>, <paramref name="sssK"/>), P11's take-back at strength
    /// <paramref name="t"/> and cx_wx_litprobe's wrap (normalized by 1 + wrap, eased by half the raw N.L, at three quarters of
    /// the wrap), the last two times the cover.</summary>
    internal static float SnowSunAt(float ndl, float vis, float cover, float t, float sssW, float sssK, float wrap)
    {
        float direct = SnowSoftNdl(ndl) * vis;
        float sss = MathF.Max(ndl + sssW, 0f) * sssK * vis;
        float scat = MathF.Max(ndl + wrap, 0f) / (1f + wrap) * (1f - 0.5f * Math.Clamp(ndl, 0f, 1f)) * (wrap * 0.75f) * vis;
        return direct + sss - (sss + MathF.Min(scat, direct)) * (t * cover) + scat * cover;
    }

    /// <summary><c>CxWrap(ndl, 0)</c> on a fragment with no normal map: stock's softened N.L, 0 from -0.25.</summary>
    private static float SnowSoftNdl(float ndl)
    {
        if (ndl <= -SnowSoften) return 0f;
        float x = Math.Clamp((ndl / (1f + SnowSoften) + SnowSoften / (1f + SnowSoften)) * 0.5f, 0f, 1f);
        return MathF.Min(x * x * (3f - 2f * x) * 2f, 1f);
    }

    /// <summary>P11's lit-stage lines in their order, the knob's range, and the arithmetic against values worked by
    /// hand for level snow under a high sun (N.L 0.95, light.sss 0.25, weather.snowwrap 0.4) and for the
    /// daylight weight.</summary>
    private static void SnowEnergySelfCheck(Checker check, string lit)
    {
        // the leak P11 takes back, the diffuse it edits, its gate and lines, and the wrap it mirrors (upstream's normalized
        // wrap, eased by the raw N.L), in that order
        int leak = lit.IndexOf("vec3 sunSss = uAreaDiffuse * (CxSunFill(sunVis) * max(dot(N, uAreaDir) + uSss.x, 0.0) * uSss.y);", StringComparison.Ordinal);
        int formed = lit.IndexOf("vec3 diffuse = (sun + sunSss + point) * dirOcc;", StringComparison.Ordinal);
        int gate = lit.IndexOf("if (uSnowEnergy > 0.0 && wxSnow > 0.0)", StringComparison.Ordinal);
        int take = lit.IndexOf("diffuse -= (sunSss * dirOcc + min(wxScat, sun * dirOcc)) * (uSnowEnergy * wxSnow);", StringComparison.Ordinal);
        int wrapAt = lit.IndexOf("float wxWrap = max(dot(N, uAreaDir) + uSnowLight.x, 0.0) / (1.0 + uSnowLight.x);", StringComparison.Ordinal);
        int wrap = lit.IndexOf("diffuse += uAreaDiffuse * CxSunFill(sunVis) * (wxWrap * (1.0 - sunRaw * 0.5)) * (uSnowLight.x * 0.75 * wxSnow);", StringComparison.Ordinal);
        check.Expect(leak >= 0 && leak < formed && formed < gate && gate < take && take < wrapAt && wrapAt < wrap
                     && lit.Contains("vec3 wxScat = uAreaDiffuse * (CxSunFill(sunVis) * (max(dot(N, uAreaDir) + uSnowLight.x, 0.0) / (1.0 + uSnowLight.x) * (1.0 - sunRaw * 0.5)) * (uSnowLight.x * 0.75));")
                     && lit.Contains("uniform float uSnowEnergy;"),
          $"P11: the snow take-back edits the formed diffuse ahead of the cx_wx_litprobe wrap it mirrors (leak {leak}, diffuse {formed}, gate {gate}, take {take}, wrap {wrapAt}, {wrap})");
        check.Expect(SnowEnergy.Default == 1f && SnowEnergy.Min == 0f && SnowEnergy.Max == 1f,
          $"P11: weather.snowenergy ships at the fix ({SnowEnergy.Default:F2}) and reaches v0.14.0 at 0 ({SnowEnergy.Min:F2})");

        float k = AlloyLights.SssK(0.25f);
        float v0 = SnowSunAt(0.95f, 1f, 1f, 0f, 0.25f, k, 0.4f), half = SnowSunAt(0.95f, 1f, 1f, 0.5f, 0.25f, k, 0.4f);
        float v1 = SnowSunAt(0.95f, 1f, 1f, 1f, 0.25f, k, 0.4f);
        check.Expect(MathF.Abs(v0 - 1.9535f) < 2e-3f && MathF.Abs(half - 1.4468f) < 2e-3f && MathF.Abs(v1 - 0.9400f) < 2e-3f,
          $"P11: level snow in full sun takes {v0:F3} of the sun at 0 (direct 0.940, leak 0.862, wrap 0.152), {half:F3} at 0.5, its direct {v1:F3} at 1");
        float edge = SnowSunAt(0f, 1f, 1f, 1f, 0.25f, k, 0.4f), back = SnowSunAt(-0.2f, 1f, 1f, 1f, 0.25f, k, 0.4f);
        check.Expect(MathF.Abs(edge - 0.0857f) < 1e-3f && MathF.Abs(back - 0.0429f) < 1e-3f,
          $"P11: past the terminator the wrap still shows where it beats the direct term ({edge:F3} at N.L 0, {back:F3} at -0.2)");
        float shade = SnowSunAt(0.95f, 0f, 1f, 1f, 0.25f, k, 0.4f), bare = SnowSunAt(0.95f, 1f, 0f, 1f, 0.25f, k, 0.4f);
        check.Expect(shade == 0f && MathF.Abs(bare - 1.8017f) < 2e-3f,
          $"P11: a shadowed face takes nothing back ({shade:F3}) and uncovered ground keeps the leak as any surface does ({bare:F3})");

        Vector3 sun = new(1f, 0.548f, 0.374f), moon = new(0.06f, 0.07f, 0.12f), dusk = new(0.35f);
        float day = SnowEnergyAt(1f, false, false, true, sun, 0.1f, 0.6f), mid = SnowEnergyAt(1f, false, false, true, dusk, 0.1f, 0.6f);
        float dialled = SnowEnergyAt(0.5f, false, false, true, sun, 0.1f, 0.6f);
        check.Expect(MathF.Abs(day - 1f) < 1e-5f && MathF.Abs(dialled - 0.5f) < 1e-5f && MathF.Abs(mid - 0.5f) < 1e-3f,
          $"P11: the strength is the knob under a full sun ({day:F2}, {dialled:F2} at 0.5) and half of it at half daylight ({mid:F3})");
        check.Expect(SnowEnergyAt(1f, true, false, true, sun, 0.1f, 0.6f) == 0f && SnowEnergyAt(1f, false, false, true, moon, 0.1f, 0.6f) == 0f
                     && SnowEnergyAt(1f, false, true, true, sun, 0.1f, 0.6f) == 0f && SnowEnergyAt(1f, false, false, false, sun, 0.1f, 0.6f) == 0f
                     && SnowEnergyAt(0f, false, false, true, sun, 0.1f, 0.6f) == 0f,
          "P11: no strength on the night palette, under a moon below light.daylow, indoors, before a sun is read, or at 0");
    }
}
