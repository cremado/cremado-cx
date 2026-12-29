using System;
using System.Numerics;
using CX.Alloy.Mdl;

namespace CX.Alloy.Db;

/// <summary><see cref="FocusLighting"/>'s period numbers: the asks, the asks naming an object and how often its own lights
/// were left out, the lights counted, those stock's walk refused and those past their own radius inside the drawn reach,
/// and where each answer fell against the game's two darkness thresholds. Replaced whole by the period line.</summary>
internal sealed class FocusLightingState
{
    internal int Asks, Named, LeftOut, Counted, Refused, Trimmed, Dark, Lit, Between;
    internal float Last;
}

/// <summary>The area darkness test's stock rules (<c>light.darktest</c>) for <see cref="SceneFeed.LightingAt"/>'s sum over
/// the drawn rig: <c>LightManager::GetEmitterLighting</c> @0x4c1970 counts a light only within its own radius, and only a
/// light <c>SetupLightsForThisPositionAndRadius</c> @0x4c1df0 takes for a dynamic object. Counting lamps past their own
/// radius keeps darkvision off (<c>CNWCArea::GetIsDark</c> @0x705930).</summary>
internal static class FocusLighting
{
    // Not ported, on purpose: stock walks only the 32 lights PrioritizeLights ranks first (the nearest, so the ones that
    // reach the player), fades each in and out over about a second (the light's fade weight), answers from the last
    // render for the last asker, and adds the toolset headlight when CAurInternal::m_nHeadLightEnabled is set. Here every
    // admitted light counts in full, at once, for the object that asks.

    /// <summary><c>CNWCArea::GetIsDark</c>'s two thresholds on the answer's length, 0.35 and 0.5 times 1.732: dark at or
    /// below the first, lit at or above the second, and between them the area keeps its last verdict.</summary>
    internal const double DarkAtOrBelow = 0.35f * 1.732, LitAtOrAbove = 0.5 * 1.732;

    private static FocusLightingState _probe = new();

    /// <summary>Stock's two rules for rig light <paramref name="id"/>: true when stock's walk takes it, and its own radius
    /// (not the drawn reach, which carries the multiplier, the radius multiplier and the overbright boost) into
    /// <paramref name="radius"/>. A rig id that names no live record is taken at its drawn reach.</summary>
    internal static bool StockReach(IntPtr id, ref float radius)
    {
        long v = (long)id;
        bool known, marked = false;
        float own, multiplier;
        Vector3 colour;
        LightDef? def;
        if (v >= 1 && v <= SceneDb.MaxParts)
            known = DbInputs.PartLightTerms((int)(v - 1), out own, out colour, out multiplier, out def);
        else if (v > SceneDb.MaxParts && v - SceneDb.MaxParts - 1L < int.MaxValue)
        {
            int lit = (int)(v - SceneDb.MaxParts - 1L);
            known = DbInputs.LitTerms(lit, out own, out colour, out multiplier, out def);
            // a record can say so itself: one marked dynamic, or a tile's main light (Scene::SetTileLights @0x45edf0)
            marked = known && (SceneDb.LitDynamic[lit] || (!SceneDb.LitTile[lit].IsNull && SceneDb.LitMainSlot[lit] is 0 or 1));
        }
        else return true;
        if (!known) return true;
        radius = own;
        return Admits(colour, multiplier, def, marked);
    }

    /// <summary>Does stock's walk take this light? <c>SetupLightsForThisPositionAndRadius</c> @0x4c1df0 wants a colour, a
    /// multiplier above 0 and a light marked isdynamic or affectdynamic (on unless its file says otherwise, <see cref="LightDef"/>);
    /// <paramref name="marked"/> is a record that says so itself.</summary>
    private static bool Admits(Vector3 colour, float multiplier, LightDef? def, bool marked)
        => colour != Vector3.Zero && multiplier > 0f && (marked || def == null || def.Dynamic || def.AffectDynamic);

    /// <summary>One answer of <see cref="SceneFeed.LightingAt"/> for the period line: its light counts and its verdict.</summary>
    internal static void Note(Vector3 c, bool named, int leftOut, int counted, int refused, int trimmed)
    {
        FocusLightingState p = _probe;
        p.Asks++;
        if (named) p.Named++;
        p.LeftOut += leftOut;
        p.Counted += counted;
        p.Refused += refused;
        p.Trimmed += trimmed;
        double m = c.Length();
        if (m <= DarkAtOrBelow) p.Dark++;
        else if (m >= LitAtOrAbove) p.Lit++;
        else p.Between++;
        p.Last = (float)m;
    }

    /// <summary>The darkness test's clause for the <c>[dbanim]</c> period line, empty when the game asked nothing; the
    /// counts start again after each line.</summary>
    internal static string Period()
    {
        FocusLightingState p = _probe;
        if (p.Asks == 0) return "";
        _probe = new FocusLightingState();
        return $" | darkness test ({(Lighting.DarkTest.V ? "stock rules" : "plain sum, light.darktest 0")}): {p.Asks} ask(s), "
             + $"{p.Named} naming an object, its own light(s) left out {p.LeftOut} time(s); {p.Counted} light(s) counted, "
             + $"{p.Refused} in reach refused by stock's walk, {p.Trimmed} past their own radius inside the drawn reach; answers "
             + $"{p.Dark} dark / {p.Lit} lit / {p.Between} between (dark at or below {DarkAtOrBelow:F2}, lit from "
             + $"{LitAtOrAbove:F3}), last {p.Last:F2}";
    }
}
