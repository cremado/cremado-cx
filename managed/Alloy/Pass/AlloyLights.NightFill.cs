using System;

namespace CX.Alloy;

/// <summary>
/// <c>shadow.nightfill</c>: under the moon a sun shadow gives back a share of the moon's DIFFUSE light it takes. The share
/// rides the pass block beside the keep (<c>uSceneEnv</c>'s word, read by <c>CxSunFill</c>), and only the diffuse terms
/// spend it; every highlight keeps the shadow's own visibility. The sun, interiors and lamps read a share of 0.
/// </summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>The fill's state: why the boot check refused it, if it did; the fill is then 0 for the session.</summary>
    private sealed class NightFillState
    {
        public string? Refused;
    }

    private static readonly NightFillState _nightFill = new();

    /// <summary><c>shadow.nightfill</c> as this frame takes it: 0 once the boot check refused it.</summary>
    private static float NightFillLive => _nightFill.Refused == null ? Shadows.NightFill.V : 0f;

    /// <summary>The share the pass block carries to <c>CxSunFill</c> this frame (<see cref="FillShareAt"/> of the live flags).</summary>
    internal static float SunShadowFill => FillShareAt(FrameInputs.Night, FrameInputs.Interior, NightFillLive);

    /// <summary>The fill's share with the moon up outdoors (<paramref name="night"/>, not <paramref name="interior"/>):
    /// <paramref name="fill"/> clamped to 1; exactly 0 under the sun, indoors, and for a fill of 0, below or not a number.</summary>
    internal static float FillShareAt(bool night, bool interior, float fill)
        => night && !interior && fill > 0f ? MathF.Min(fill, 1f) : 0f;

    /// <summary><c>CxSunFill</c>'s arithmetic as GLSL spells it: <paramref name="vis"/> with <paramref name="share"/> of
    /// the rest given back, <c>vis + share (1 - vis)</c>; <paramref name="vis"/> itself at a share of 0.</summary>
    internal static float FillMix(float vis, float share) => share > 0f ? vis + share * (1f - vis) : vis;
}
