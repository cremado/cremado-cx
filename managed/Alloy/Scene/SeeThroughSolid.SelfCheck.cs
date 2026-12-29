using System;
using CX.Framework;

namespace CX.Alloy;

internal static unsafe partial class SeeThroughSolid
{
    /// <summary>The see-through takeover's step, off-device. Oracle: hand-written alphas -- the game's half 0.5, its fade
    /// of 0.5 a second, frames of 1/120 s, and what each case must draw as, spelled out by hand.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "SeeThroughSolid.SelfCheck");
        const float F = 1f / 120f;
        static bool Near(float a, float b) => MathF.Abs(a - b) <= 1e-4f;

        var t = new Track { In = 0.5f };
        check.Expect(Near(Step(ref t, 0.5f, true, false, 1f, F), 1f) && t.Half,
                     "a creature the game holds at the half draws solid");

        t = new Track { In = 1f };
        check.Expect(Near(Step(ref t, 0.5f, true, false, 1f, 30f), 1f),
                     "a whole creature the game drops to the half stays solid, with no frame at half");

        t = new Track { In = 1f };
        check.Expect(Near(Step(ref t, 0.9958f, true, false, 1f, F), 1f) && t.Half,
                     "a creature fading in whose alpha falls is heading for the half, and stays solid on the way");

        t = new Track { In = 0.5f, Half = true };
        check.Expect(Near(Step(ref t, 0.75f, true, false, 1f, F), 1f), "leaving the half for whole stays solid");
        check.Expect(Near(Step(ref t, 1f, false, false, 1f, F), 1f) && !t.Half, "whole again, the record forgets the half");

        t = new Track { In = 0.5f, Half = true };
        check.Expect(Near(Step(ref t, 0.25f, true, true, 1f, F), 0.5f),
                     "a fade out from the half runs from solid: the game's 0.25 draws as 0.5");

        t = new Track { In = 0.5042f };
        check.Expect(Near(Step(ref t, 0.5f, true, true, 0.5042f, F), 0.5f) && !t.Half,
                     "a fade out that passes the half is the game's own");

        t = new Track { In = 0.2f };
        check.Expect(Near(Step(ref t, 0.2042f, true, false, 0.2f, F), 0.2042f) && !t.Half,
                     "a fade in below the half is the game's own");

        t = new Track { In = 0.4958f };
        float drawn = Step(ref t, 0.5f, true, false, 0.4958f, F);
        bool halfAfterOneFrame = Near(drawn, 0.5f);
        for (int k = 0; k < 60; k++) drawn = Step(ref t, 0.5f, true, false, drawn, F);
        check.Expect(halfAfterOneFrame && Near(drawn, 0.75f),
                     $"a fade in that lands on the half goes on at the game's rate: half a second on draws 0.75, drew {drawn}");
        for (int k = 0; k < 120; k++) drawn = Step(ref t, 0.5f, true, false, drawn, F);
        check.Expect(Near(drawn, 1f), $"and it ends solid, never past it, drew {drawn}");

        t = new Track { In = 0.5f, Half = true };
        check.Expect(Near(Step(ref t, 0.5f, false, false, 1f, F), 0.5f) && !t.Half,
                     "a creature that is not ours (the player's own, or the switch on) draws as the game sends");
        log.Info(check.Ok ? "SeeThroughSolid.SelfCheck: passed" : "SeeThroughSolid.SelfCheck: FAILED");
    }
}
