using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using CX.Framework;

namespace CX.Alloy;

public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The wait for a content pair, off-device: which standings of a pair keep its parts out, that the wait ends by
    /// itself and says so once, and that no two asks share a clock. Oracle: the rule's rows and the clock's times, by hand. That the
    /// passes ask it is held by the kilt golden, which builds pairs on a device.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void PairWaitSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyRenderer.PairWaitSelfCheck");
        Knob<bool> k = Renderer.AsyncPairs;
        check.Expect(k.Key == "alloy.asyncpairs" && k.Default && k.Tier == Tier.ChatOnly && k.Effect == Effect.Live,
                     "alloy.asyncpairs is a live chat-only switch, on");
        PairWaitRows(check);
        PairWaitClock(check);
        PairWaitGap(check);
        PairWaitFull(check);
        PairWaitBake(check);
        PairWaitAsks(check);
        log.Info(check.Ok ? "AlloyRenderer.PairWaitSelfCheck: passed" : "AlloyRenderer.PairWaitSelfCheck: FAILED");
    }

    // Given a pair as the renderer finds it: not read yet, read and running with what its stages do, plain, or failed
    // When something its parts draw through is still being built, and when nothing is
    // Then a pair nobody has read keeps its parts out, one that moves, cuts or depths them itself does while it is built, and no other
    private static void PairWaitRows(Checker check)
    {
        object had = ContentPrograms.TakeForCheck();
        try
        {
            int feat = ContentPrograms.Register(Db.MtrDef.Parse(Encoding.ASCII.GetBytes("customshadervs cx_sc_wait_v\ncustomshaderfs cx_sc_wait_f\n"), "selfcheck"));
            void Row(string what, bool whileBuilding, bool whenNot)
            {
                bool settled = ContentPrograms.Settled(feat), own = ContentPrograms.OwnDepth(feat);
                check.Expect(PairWaits(settled, own, building: true) == whileBuilding && PairWaits(settled, own, building: false) == whenNot,
                             $"{what}: its parts {(whileBuilding ? "wait" : "draw plain")} while something of it is built and {(whenNot ? "wait" : "draw")} when nothing is");
            }
            check.Expect(ContentPrograms.Known(feat) && !ContentPrograms.Known(feat + 1) && !ContentPrograms.Known((int)ShaderFeature.None),
                         "a registered pair is known, and no other feature");
            Row("a pair nobody has read", true, true);
            ContentPrograms.SelfCheckSettle(feat, vsStock: false, cuts: false, setsAlpha: false);
            Row("a kilt, whose vertex half places it", true, false);
            ContentPrograms.SelfCheckSettle(feat, vsStock: true, cuts: true, setsAlpha: true);
            Row("hair, whose fragment half cuts its strands", true, false);
            ContentPrograms.SelfCheckSettle(feat, vsStock: true, cuts: false, setsAlpha: false, writesDepth: true);
            Row("a pair that writes its own depth", true, false);
            ContentPrograms.SelfCheckSettle(feat, vsStock: true, cuts: false, setsAlpha: false);
            Row("a pair that only shades", false, false);
            ContentPrograms.SelfCheckSettle(feat, vsStock: false, cuts: true, setsAlpha: false, plain: true);
            Row("a pair that adds nothing to stock", false, false);
            ContentPrograms.SelfCheckSettle(feat, vsStock: false, cuts: true, setsAlpha: false, failed: true);
            Row("a pair that was refused", false, false);
        }
        finally { ContentPrograms.PutBackForCheck(had); }
    }

    // Given a wait that begins at one time
    // When it is asked for again a second before a minute, at a minute and after
    // Then it holds until then, ends there, is said once and never starts again; another ask has a clock of its own
    private static void PairWaitClock(Checker check)
    {
        var w = new PairWaitState();
        long second = Stopwatch.Frequency, start = 1000 * second;
        check.Expect(CasterClock(w, 7, start, out bool over) && !over, "the first ask waits");
        check.Expect(CasterClock(w, 7, start + 59 * second, out over) && !over, "after 59 seconds it still waits");
        check.Expect(CasterClock(w, 8, start + 59 * second, out over) && !over, "another ask begins there");
        check.Expect(!CasterClock(w, 7, start + 60 * second, out over) && over, "at a minute the first ends, and says so");
        check.Expect(!CasterClock(w, 7, start + 61 * second, out over) && !over, "after that it is over, said once");
        check.Expect(CasterClock(w, 8, start + 61 * second, out over) && !over, "while the other still waits");
    }

    /// <summary>A caster's ask: its wait runs on between two of them.</summary>
    private static bool CasterClock(PairWaitState w, long ask, long now, out bool over) => PairClock(w, ask, now, out over, caster: true);

    // Given a part seen for a moment and again four minutes later, a caster that asks as seldom, and a part in view all along
    // When each asks again
    // Then the first waits anew, the caster's wait has run out, and the last one's ends at its minute and never begins again
    private static void PairWaitGap(Checker check)
    {
        var w = new PairWaitState();
        long second = Stopwatch.Frequency, start = 1000 * second;
        PairClock(w, 7, start, out _);
        check.Expect(PairClock(w, 7, start + 248 * second, out bool over) && !over, "a part back in view after four minutes draws plain at once");
        check.Expect(CasterClock(w, 9, start, out _) && !CasterClock(w, 9, start + 248 * second, out over) && over, "a caster's wait stood still between two bakes");
        bool waited = true;
        for (int half = 0; half < 120; half++) waited &= PairClock(w, 8, start + half * second / 2, out over) && !over;
        check.Expect(waited, "a part in view all along draws plain before its minute");
        check.Expect(!PairClock(w, 8, start + 60 * second, out over) && over, "a part in view all along still waits at its minute");
        check.Expect(!PairClock(w, 8, start + 200 * second, out over) && !over, "a wait that ran out begins again");
    }

    // Given a table full of waits, all under way, and the same table when one of them is over and when all are
    // When a part asks that is not in it
    // Then it draws plain while there is no room, and waits when there is; a wait under way keeps its time
    private static void PairWaitFull(Checker check)
    {
        var w = new PairWaitState();
        long second = Stopwatch.Frequency, start = 1000 * second;
        CasterClock(w, 1, start, out _);
        for (long ask = 2; w.Since.Count < MaxPairWaits; ask++) CasterClock(w, ask, start + 30 * second, out _);
        check.Expect(!CasterClock(w, 0, start + 31 * second, out bool over) && !over && w.Since.Count == MaxPairWaits, "a part past a table full of waits under way draws plain");
        check.Expect(CasterClock(w, 0, start + 60 * second, out over) && !over && w.Since.Count == MaxPairWaits, "it waits once one of them is over");
        check.Expect(CasterClock(w, 2, start + 89 * second, out over) && !CasterClock(w, 2, start + 90 * second, out over) && over, "making room took a wait's time away");
        check.Expect(CasterClock(w, -1, start + 100 * second, out over) && !over && w.Since.Count == 2, "a full table does not let go of the waits that are over");
    }

    // Given a wait nobody asks for again, and one an ask finds over just after the bake looked
    // When the bake looks round each one's end
    // Then it is told of each, once
    private static void PairWaitBake(Checker check)
    {
        var w = new PairWaitState();
        long second = Stopwatch.Frequency, start = 1000 * second;
        CasterClock(w, 7, start, out _);
        check.Expect(!PairRanOut(w, start, start + 59 * second), "the bake is told of a wait under way");
        check.Expect(PairRanOut(w, start + 59 * second, start + 60 * second), "the bake is not told of a wait that ran out with nobody asking");
        check.Expect(!PairRanOut(w, start + 60 * second, start + 61 * second), "the bake is told of it twice");
        CasterClock(w, 8, start + 100 * second, out _);
        check.Expect(!PairRanOut(w, start + 61 * second, start + 159 * second), "the bake is told of a second wait under way");
        check.Expect(!CasterClock(w, 8, start + 160 * second, out bool over) && over, "the ask at its minute does not end it");
        check.Expect(PairRanOut(w, start + 160 * second, start + 161 * second), "the bake is not told of a wait that an ask ended after its look");
        check.Expect(!PairRanOut(w, start + 161 * second, start + 162 * second), "the bake is told of the second one twice");
    }

    // Given asks that differ in one thing alone, each at the largest it can be, and the same ask of the pair's next build
    // When each is given its key
    // Then no two share one, so no two share a clock
    private static void PairWaitAsks(Checker check)
    {
        const int Feat = ShaderFeatures.FeatureCount - 1, Fmt = Db.MeshArena.Formats - 1, Blend = 1 + 7 * 8 + 7;
        var keys = new HashSet<long>();
        int asked = 0;
        void Ask(int feat, int epoch, ContentVariant v, int fmt, int into, int blend) { keys.Add(PairAsk(feat, epoch, v, fmt, into, blend)); asked++; }
        foreach (int feat in (int[])[(int)ShaderFeature.Content0, Feat])
            foreach (int epoch in (int[])[1, 2, 0xFFFFFFF])
                foreach (ContentVariant v in System.Enum.GetValues<ContentVariant>())
                    foreach (int fmt in (int[])[0, Fmt])
                        foreach (int into in (int[])[0, (int)VkTargets.Falls, PairIntoCaster, PairIntoCasterClamped, PairIntoRead])
                            foreach (int blend in (int[])[0, 1, Blend])
                                Ask(feat, epoch, v, fmt, into, blend);
        check.Expect(keys.Count == asked, $"{asked} asks have {keys.Count} clocks");
        check.Expect((int)VkTargets.Falls < PairIntoCaster, "a target set has taken the number of a caster's wait");
    }
}
