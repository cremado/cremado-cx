using System;
using CX.Framework;

namespace CX.Alloy;

public sealed unsafe partial class CasterPass
{
    /// <summary><c>shadow.dynfloor</c> off-device: a lift that leaves dynfloor of the lamp under a mover while the bake's own
    /// still shadow keeps the floor, exactly 0 where dynfloor is 0, equal to the floor or under it; the pass block's word off
    /// the knobs; the shipped debt and walk texts cutting what they owe by it.</summary>
    // #487c. Oracles: the keeps worked by hand (a lamp's baked channel share is all of its light but the floor, cx_bake_f; a
    // moving caster's full debt takes that share back, cx_lightfrag CxMoverOwe); the shaders skip the multiply at 0; the lines
    // stand after the floor's and the bake's text never reads the lift. The goldens run with a self-filled block, a lift of 0.
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void DynFloorSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "CasterPass.DynFloorSelfCheck");
        DynFloorByHand(check);
        DynFloorBlock(check);
        DynFloorTexts(check);
        log.Info(check.Ok
            ? "CasterPass.DynFloorSelfCheck: passed (a moving caster's shadow keeps 0.5 and 0.35 of the lamp at floor 0.1, the still "
            + "shadow 0.1; dynfloor 0, at the floor and under it give a lift of exactly 0 and the shaders skip it; the pass-block "
            + "word; the debt's and the walk's lines after the floor's, the bake untouched)"
            : "CasterPass.DynFloorSelfCheck: FAILED");
    }

    /// <summary>What a pixel of a baked receiver keeps of one lamp: <paramref name="still"/> 1 lit by the bake, 0 in the bake's
    /// own shadow (which keeps <paramref name="floor"/>); <paramref name="mover"/> 1 under a moving caster's full debt. The
    /// bake: lit = unsh * mix(floor, 1, sh), channel share = lit - floor * unsh (cx_bake_f, gi 0); the debt takes share * vis'
    /// back, cut by the lift (cx_lightfrag's end of walk, cx_moverdebt's return). Float arithmetic as the shaders do it.</summary>
    private static float DynFloorKeep(float floor, float lift, float still, float mover)
    {
        float unsh = 1f, lit = unsh * (floor + (1f - floor) * still);
        float share = lit - floor * unsh;
        float owe = share * mover;
        if (lift != 0f) owe *= 1f - lift;
        return lit - owe;
    }

    private static void DynFloorByHand(Checker check)
    {
        // as played: floor 0.1, floorscale 0 (the ambient's luminance then plays no part)
        float lift50 = AlloyLights.MoverLiftAt(0.1f, 0.5f, 0.2f, 0f), lift35 = AlloyLights.MoverLiftAt(0.1f, 0.35f, 0.2f, 0f);
        check.Expect(MathF.Abs(lift50 - (1f - 0.5f / 0.9f)) < 1e-6f && MathF.Abs(lift35 - (1f - 0.65f / 0.9f)) < 1e-6f,
                     $"dynfloor: the lift at floor 0.1 reads {lift50:F6} for 0.5 and {lift35:F6} for 0.35, want 1 - 0.5/0.9 and 1 - 0.65/0.9");
        float k50 = DynFloorKeep(0.1f, lift50, 1f, 1f), k35 = DynFloorKeep(0.1f, lift35, 1f, 1f);
        float still = DynFloorKeep(0.1f, lift50, 0f, 0f), stillMover = DynFloorKeep(0.1f, lift50, 0f, 1f);
        float todayMover = DynFloorKeep(0.1f, 0f, 1f, 1f), lit = DynFloorKeep(0.1f, lift50, 1f, 0f);
        check.Expect(MathF.Abs(k50 - 0.5f) < 1e-5f && MathF.Abs(k35 - 0.35f) < 1e-5f,
                     $"dynfloor: a moving caster's full shadow keeps {k50:F5} and {k35:F5} of the lamp, want 0.5 and 0.35");
        check.Expect(MathF.Abs(still - 0.1f) < 1e-6f && MathF.Abs(stillMover - 0.1f) < 1e-6f && MathF.Abs(todayMover - 0.1f) < 1e-6f
                     && MathF.Abs(lit - 1f) < 1e-6f,
                     $"dynfloor: the bake's still shadow keeps {still:F5} ({stillMover:F5} with a mover in it), today's mover {todayMover:F5}, "
                     + $"a lit pixel {lit:F5}; want 0.1, 0.1, 0.1 and 1");
        // a half shadow (a soft edge's middle) keeps the straight blend
        float half = DynFloorKeep(0.1f, lift50, 1f, 0.5f);
        check.Expect(MathF.Abs(half - 0.75f) < 1e-5f, $"dynfloor: half a mover's shadow keeps {half:F5}, want 0.75");
        // the identity: 0, at the floor, under it, NaN-free at the ends -- a lift of exactly 0, which every reader skips
        foreach ((float f, float d) in (ReadOnlySpan<(float, float)>)[(0.1f, 0f), (0.1f, 0.1f), (0.1f, 0.05f), (0.35f, 0.35f), (0.35f, 0.2f), (1f, 1f), (0f, 0f)])
        {
            float l = AlloyLights.MoverLiftAt(f, d, 0.2f, 1f);
            check.Expect(l == 0f && BitConverter.SingleToInt32Bits(l) == 0, $"dynfloor: floor {f} with dynfloor {d} lifts {l}, want exactly 0");
            float a = DynFloorKeep(f, l, 1f, 1f), b = DynFloorKeep(f, 0f, 1f, 1f);
            check.Expect(BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b), $"dynfloor: floor {f} with dynfloor {d} keeps {a}, today {b}");
        }
        // the floor's own ambient scale (floorscale 1, a night ambient of luminance 0.25: both floors halve) still leaves dynfloor's
        float fs = AlloyLights.FloorAt(0.1f, 0.25f, 1f), ds = AlloyLights.FloorAt(0.5f, 0.25f, 1f), ls = AlloyLights.MoverLiftAt(0.1f, 0.5f, 0.25f, 1f);
        float kScaled = DynFloorKeep(fs, ls, 1f, 1f);
        check.Expect(MathF.Abs(fs - 0.05f) < 1e-6f && MathF.Abs(kScaled - ds) < 1e-5f,
                     $"dynfloor: under floorscale 1 at ambient 0.25 the floor is {fs:F4} and a mover keeps {kScaled:F5}, want 0.05 and {ds:F5}");
        // past 1 the knob clamps; a floor of 1 owes no debt, so no lift
        check.Expect(AlloyLights.MoverLiftAt(0.1f, 1f, 0.2f, 0f) == 1f && AlloyLights.MoverLiftAt(0.1f, 1.5f, 0.2f, 0f) == 1f,
                     "dynfloor: dynfloor 1 lifts the whole debt and never past it");
        check.Expect(MathF.Abs(Shadows.DynFloor.Default - 0.5f) < 1e-6f, $"dynfloor: the knob defaults to {Shadows.DynFloor.Default}, want 0.5");
    }

    /// <summary>The pass block's word off the knobs, and today's 0 at or below the floor.</summary>
    private static void DynFloorBlock(Checker check)
    {
        float dyn = Shadows.DynFloor.V, floor = Shadows.Floor.V;
        var pb = default(PassBlock);
        try
        {
            Shadows.Floor.V = 0.1f;
            Shadows.DynFloor.V = 0.5f;
            AlloyRenderer.PassBlockForCheck(&pb);
            float on = pb.MoverLift, want = AlloyLights.MoverLift;
            Shadows.DynFloor.V = 0f;
            AlloyRenderer.PassBlockForCheck(&pb);
            float off = pb.MoverLift;
            Shadows.DynFloor.V = 0.1f;
            AlloyRenderer.PassBlockForCheck(&pb);
            float at = pb.MoverLift;
            check.Expect(on > 0.4f && on == want && off == 0f && at == 0f,
                         $"dynfloor: the pass block's uMoverLift reads {on} at 0.5 (want {want}), {off} at 0 and {at} at the floor (want 0)");
        }
        finally { Shadows.DynFloor.V = dyn; Shadows.Floor.V = floor; }
        check.Expect(AlloyRenderer.PbMoverLift == AlloyRenderer.PbMoverSoft + 4 && AlloyRenderer.PbMoverLift + 4 <= AlloyRenderer.PassBytes,
                     "dynfloor: uMoverLift sits right after uMoverSoft, inside the pass block");
    }

    /// <summary>The shipped texts: the two readers cut what they owe by the lift right after the floor's line, guarded by 0;
    /// the block declares it after uMoverSoft; the bake never reads it.</summary>
    private static void DynFloorTexts(Checker check)
    {
        const string floorLine = "lmSub.x *= 1.0 - uLocalFloor;", liftLine = "if (uMoverLift != 0.0) lmSub.xy *= 1.0 - uMoverLift;";
        // the texts come with their includes expanded (the debt's carries the walk's own pair first): every floor line has
        // its lift line right after it, and no CxMoverOwe call follows the last one
        foreach ((string name, int want) in (ReadOnlySpan<(string, int)>)[("cx_lightfrag.glsl", 1), ("cx_moverdebt.glsl", 2)])
        {
            string t = ShaderSource.Get(name);
            int pairs = 0, floors = 0, last = -1;
            for (int f = t.IndexOf(floorLine, StringComparison.Ordinal); f >= 0; f = t.IndexOf(floorLine, f + 1, StringComparison.Ordinal))
            {
                floors++;
                int l = t.IndexOf(liftLine, f, StringComparison.Ordinal), next = t.IndexOf(floorLine, f + 1, StringComparison.Ordinal);
                if (l > f && l - f < 400 && (next < 0 || l < next)) { pairs++; last = l; }
            }
            int lifts = 0;
            for (int l = t.IndexOf(liftLine, StringComparison.Ordinal); l >= 0; l = t.IndexOf(liftLine, l + 1, StringComparison.Ordinal)) lifts++;
            check.Expect(floors == want && pairs == want && lifts == want && last > 0 && t.IndexOf("CxMoverOwe(", last, StringComparison.Ordinal) < 0,
                         $"dynfloor: {name} cuts its debt by the lift right after each floor line ({pairs} of {floors}, {lifts} lift lines, want {want}) "
                         + "and after every CxMoverOwe");
        }
        string pass = ShaderSource.Get("cx_pass.glsl");
        int soft = pass.IndexOf("    float uMoverSoft; ", StringComparison.Ordinal), lift = pass.IndexOf("    float uMoverLift; ", StringComparison.Ordinal);
        check.Expect(soft > 0 && lift > soft && pass.IndexOf('\n', soft) + 1 == lift,
                     "dynfloor: the pass block declares uMoverLift on the line after uMoverSoft");
        // the bake's own body (after its includes, from its mover share's line on) never reads the lift, and its self-filled
        // block leaves it 0: the still shadows and the channel shares keep the floor
        string bake = ShaderSource.Get("cx_bake_f.glsl");
        int main = bake.LastIndexOf("void main()", StringComparison.Ordinal);
        int share = bake.IndexOf("float mover = gi > 0.0 ? directLum : (lum - uLocalFloor * dot(unsh, vec3(0.2126, 0.7152, 0.0722)));", StringComparison.Ordinal);
        check.Expect(main > 0 && share > main && bake.IndexOf("uMoverLift", main, StringComparison.Ordinal) < 0,
                     "dynfloor: the bake's mover share keeps the floor and its main never reads uMoverLift");
    }
}
