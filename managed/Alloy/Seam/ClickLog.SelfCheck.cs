using CX.Framework;

namespace CX.Alloy.Seam;

internal static unsafe partial class ClickLog
{
    /// <summary>The line's shape, its budgets, the press-pixel match and the release rule, off-device. Oracle: hand-written
    /// literals -- the line as the brief spells it, the engine's type numbers, four lines a second, a 768-row frame where
    /// SDL row 455 is GL row 313, and a hand clock in milliseconds.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "ClickLog.SelfCheck");
        check.Expect(Line(1, 812, 455, "object \"Goblin\" (creature)", 0.43f, 7)
                     == "[click] btn 1 at (812,455): object \"Goblin\" (creature), margin 0.43 m, cursor 7",
                     "a world press reads: button, press pixel, what was hit and its kind, margin, cursor");
        check.Expect(Line(3, 5, 6, "taken by the CX window Radial (10,20 300x300)", float.NaN, 0)
                     == "[click] btn 3 at (5,6): taken by the CX window Radial (10,20 300x300), cursor -",
                     "a press a CX window took has no margin, and an unreadable cursor reads -");
        check.Expect(ClassOf(5) == "creature" && ClassOf(9) == "placeable" && ClassOf(10) == "door" && ClassOf(2) == "ground",
                     "GetGameobjectHit's types 5, 9, 10 and 2 read creature, placeable, door and ground");

        var s = new Budget(2000);
        int written = 0;
        for (long t = 0; t < 5; t++) if (Admit(s, t)) written++;
        check.Expect(written == 4 && s.Dropped == 1,
                     $"five presses inside one second wrote {written} line(s) and dropped {s.Dropped}, want 4 and 1");
        check.Expect(!Admit(s, 999) && Admit(s, 1000), "a fifth line waits until a full second after the first");
        s.Said = 1999;
        check.Expect(Admit(s, 100000) && !Admit(s, 200000), "the 2,000th line is the budget's last");

        var st = new ClickState();
        st.Taken.Said = TakenPerSession;
        check.Expect(!Admit(st.Taken, 0) && Admit(st.World, 0), "a spent window budget leaves the world presses their own");

        check.Expect(AtPress(812, 313, 812, 455, 768) && AtPress(812, 312, 812, 455, 768) && AtPress(813, 455, 812, 455, 768),
                     "a pick at the press's column and its row counted up from the bottom, or down from the top, is the press's");
        check.Expect(!AtPress(700, 313, 812, 455, 768) && !AtPress(812, 100, 812, 455, 768),
                     "a pick in another column, or another row both ways, is not the press's");

        st.ToGame = 1 << Left;
        check.Expect(Released(st, Left) && st.ToGame == 0 && !Released(st, Left),
                     "a release closes its press that went to the game, once; a second release finds none");
        check.Expect(!Released(st, Right), "a release whose press a CX window took is that window's own");
        log.Info(check.Ok ? "ClickLog.SelfCheck: passed" : "ClickLog.SelfCheck: FAILED");
    }
}
