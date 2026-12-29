using System.Numerics;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>The weather side of the rain occlusion map -- the dials, the "is one wanted" gate the shadow
/// bracket reads, and the two consumers' uploads: the precipitation vertex stage (a covered instance is not
/// drawn) and the lit stage, where exposure is what wets and snows a surface. One matrix, one layer index,
/// one freshness gate; the map itself is <see cref="CasterPass.CoverVp"/>'s layer of the sun array.</summary>
internal static unsafe partial class Weather
{
    internal const int VizMax = 6;
    internal static Knob<bool> Cover = null!, WaterRoof = null!;
    internal static Knob<float> CoverRange = null!, CoverSoft = null!;

    private static void DeclareCoverKnobs()
    {
        G.Section("Rain & snow");
        Cover = G.Toggle("cover", "Roof shelter", true, Tier.Advanced,
                         help: "Blocks rain, snow, wetness, and snow buildup under roofs, awnings, and doorways. Turn off to allow rain everywhere.").AllowServer();
        G.Section("");
        WaterRoof = G.Toggle("waterroof", "Water sheds snow", true, Tier.ChatOnly,
                             help: "Water surfaces count as a roof: nothing wets or snows the bed beneath them.").AllowServer();
        CoverSoft = G.Slider("coversoft", "Cover edge", 0f, 4f, 0.05f, 1f, "m", Tier.ChatOnly,
                             help: "How far a roof's shelter feathers at its edge: wind and splash make no hard line.").AllowServer();
        CoverRange = G.Slider("coverrange", "Cover range", 16f, 128f, 4f, 60f, "m", Tier.ChatOnly,
                              help: "Half-width of the cover map around the player. Resolution is the sun shadow map's (one allocation).").AllowServer();
    }

    private static void InstallCover(ExtenderLog log)
        => log.Info("Weather: cover map rides the sun array's spare layer; /weather viz 2 paints exposure on the world");

    /// <summary>The shadow bracket bakes a cover map while there is weather to shelter from, and holds it while
    /// anything is still soaked: the wet/snowed ground keeps its sheltered patches dry and the drips their
    /// edges after the stop edge.</summary>
    internal static bool CoverWanted => !_off && Enabled.V && Cover.V
        && ((CurrentKind != Kind.None && Density > 0f) || _wet > 0f || _snow > 0f);

    private static string CoverStats() => Cover.V ? $", {CasterPass.CoverStats()}" : "";

    /// <summary><c>weather.coverall</c>: the cover's admission is v0.14.0's whatever the shadows' mesh rule says, and each
    /// view set takes its own share of the one caster list. The rules against hand-written truth tables, and both dispatches.</summary>
    private static void CoverAllSelfCheck(Checker check)
    {
        // a plain part, a roof marked shadow 0 under shadow.meshflags, a hidden cast-only mesh, a part its object opts out
        bool plain = AlloyRenderer.CastAdmits(true, true, false, false, true, out byte vPlain);
        bool roof = AlloyRenderer.CastAdmits(true, false, false, false, true, out byte vRoof);
        bool proxy = AlloyRenderer.CastAdmits(true, true, true, false, true, out byte vProxy);
        bool optOut = AlloyRenderer.CastAdmits(false, false, false, false, true, out byte vOut);
        check.Expect(plain && vPlain == 0 && roof && vRoof == CasterGather.ViewNoShadow
          && proxy && vProxy == CasterGather.ViewNoCover && !optOut && vOut == 0,
          "under weather.coverall a roof marked shadow 0 is listed for the cover alone, a hidden cast-only mesh for the shadows alone");
        bool roofOff = AlloyRenderer.CastAdmits(true, false, false, false, false, out byte vRoofOff);
        bool proxyOff = AlloyRenderer.CastAdmits(true, true, true, false, false, out byte vProxyOff);
        check.Expect(!roofOff && vRoofOff == 0 && proxyOff && vProxyOff == 0,
          "...and with it off the list is the shadows' alone, every view bit clear");
        // a creature's part (always dynamic): the cover's still half never draws it, so it is never listed for the cover alone
        bool hair = AlloyRenderer.CastAdmits(true, false, false, true, true, out byte vHair);
        bool body = AlloyRenderer.CastAdmits(true, true, false, true, true, out byte vBody);
        bool modes = true;
        for (int m = Shadows.MeshFlagsOff; m <= Shadows.MeshFlagsAll; m++)
        {
            bool roofCasts = AlloyRenderer.MeshRule(m, false, true, false, false) == 1;
            bool hairCasts = AlloyRenderer.MeshRule(m, false, true, false, true) == 1;
            modes &= AlloyRenderer.CastAdmits(true, roofCasts, false, false, true, out byte rv) && (rv & CasterGather.ViewNoCover) == 0
                     && AlloyRenderer.CastAdmits(true, hairCasts, false, true, true, out _) == hairCasts;
        }
        check.Expect(!hair && vHair == 0 && body && vBody == 0 && modes,
          "...a creature's part the shadows refuse is not listed, and at every shadow.meshflags value the cover keeps a roof marked shadow 0");
        static bool Sets(uint w, bool all, bool still, bool moving, bool cover)
            => CasterGather.SetAdmits(w, CasterGather.SetAll) == all && CasterGather.SetAdmits(w, CasterGather.SetStatic) == still
               && CasterGather.SetAdmits(w, CasterGather.SetDynamic) == moving && CasterGather.SetAdmits(w, CasterGather.SetCover) == cover;
        check.Expect(Sets(CasterGather.SetWord(false, 0), true, true, false, true) && Sets(CasterGather.SetWord(true, 0), true, false, true, false)
          && Sets(CasterGather.SetWord(false, vRoof), false, false, false, true) && Sets(CasterGather.SetWord(false, vProxy), true, true, false, false),
          "the cover view takes the still set and the roof, and no shadow view takes the roof");
        check.Expect(CasterGather.GatherCs.Contains("if ((uSet == 1 || uSet == 3) && (sw & 1u) != 0u) return;")
          && CasterGather.GatherCs.Contains("if ((sw & (uSet == 3 ? 4u : 2u)) != 0u) return;")
          && CasterGather.LayerCs.Contains("if ((set == 1 || set == 3) && (sw & 1u) != 0u) return;")
          && CasterGather.LayerCs.Contains("if ((sw & (set == 3 ? 4u : 2u)) != 0u) return;"),
          "both dispatches filter on the bits the staging packs, as SetAdmits reads them");
    }
}
