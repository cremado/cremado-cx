using System;
using System.Collections.Generic;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Off-device: a button of the CapsLock set shows how many there are, wherever they are kept. Oracle: a double that keeps the
/// real number and hands the client what the server's messages would (an item's own uses to the player who has it, and to nobody for one
/// in a closed bag, <c>CNWSItem::UpdateUsedActiveProperties</c> @0xb429d0; a line as a use comes up; everything to a look).</summary>
internal static class TallyCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "Tally.SelfCheck");
        Counts(check);
        Doubts(check);
        Stacks(check);
        Lives(check, "potions in a bag", inBag: true, kit: false, lines: true, mostMs: 6_000);
        Lives(check, "potions in a bag that no line names", inBag: true, kit: false, lines: false, mostMs: 14_000);
        Lives(check, "potions in the backpack", inBag: false, kit: false, lines: true, mostMs: 6_000);
        Lives(check, "healing kits, of which the server says nothing", inBag: false, kit: true, lines: false, mostMs: 14_000);
        if (check.Ok) log.Info("Tally.SelfCheck: passed");
    }

    private const long T0 = 1_000_000;

    private static QuickbarNative.Supply Potions(int stack, int uses) => new(stack, stack, uses, Told: true, Single: true);
    private static QuickbarNative.Supply Kits(int stack) => new(stack, stack, 0, Told: false, Single: false);
    private static QuickbarNative.Supply Wand(int uses) => new(uses, 1, uses, Told: true, Single: false);

    private static void Counts(Checker check)
    {
        var t = new Tally();
        t.Used(T0);
        check.Expect(!t.Uses.Owes, "what was never counted owes nothing");
        t.Take(Potions(3, 3), here: true, T0);
        t.Take(Potions(3, 3), here: false, T0 + 100);
        check.Expect(t.Left == 3 && !t.Spent && !t.Due(inBag: true, T0 + 60_000), "three, and nothing to ask");
        t.Used(T0 + 1_000); t.Used(T0 + 1_100);
        check.Expect(!t.Spent, "two of three asked for");
        t.Used(T0 + 1_200);
        check.Expect(t.Spent && t.Due(inBag: true, T0 + 9_000), "and the last one: it may be used up, and a look says so");
        check.Expect(t.Take(Potions(1, 1), here: false, T0 + 9_100) && t.Uses.Owed == 1 && t.Left == 1, "two of them have come up");

        var w = new Tally();
        w.Take(Wand(5), here: true, T0);
        w.Used(T0 + 1_000);
        w.Take(Wand(5), here: true, T0 + 1_100); w.Take(Wand(5), here: true, T0 + 65_000);
        check.Expect(w.Uses.Owes, "of a wand's charges not even the open bag tells");
        w.Take(Wand(4), here: true, T0 + 65_500);
        check.Expect(!w.Uses.Owes && w.Left == 4, "a look does");
        // On the screen the server tells of a stack as it changes: what was asked for long ago, and is no fewer, never came to be.
        var o = new Tally();
        o.Take(Potions(8, 8), here: false, T0);
        o.Used(T0 + 1_000);
        o.Take(Potions(8, 8), here: true, T0 + 2_000);
        bool owes = o.Uses.Owes;
        o.Take(Potions(8, 8), here: true, T0 + 55_000);   // a key pressed over and over puts a minute of uses in line
        owes &= o.Uses.Owes;
        o.Take(Potions(8, 8), here: true, T0 + 62_000);
        check.Expect(owes && !o.Uses.Owes, "a use that nothing came of is forgotten, but not too soon");

        // A line says that one was drunk, and the number is lowered for it: right or not, the look after it settles the use, or leaves it owed.
        foreach (int really in new[] { 5, 4, 3 })
        {
            var g = new Tally();
            g.Take(Potions(5, 5), here: false, T0);
            g.Used(T0); g.Used(T0 + 100);
            g.Guess(Potions(4, 5), T0 + 2_000);
            g.Take(Potions(4, 5), here: false, T0 + 2_100);
            bool waits = g.Left == 4 && g.Uses.Owed == 2 && g.Awaits && g.Due(inBag: true, T0 + 3_000);
            g.Take(Potions(really, really), here: true, T0 + 3_100);
            check.Expect(waits && g.Uses.Owed == really - 3 && g.Left == really, $"five, two asked for and one gone by the line; the look shows {really} ({g.Uses.Owed} owed)");
        }
        var last = new Tally();
        last.Take(Potions(2, 2), here: false, T0);
        last.Used(T0);
        last.Guess(Potions(1, 2), T0 + 1_000);
        check.Expect(!last.Spent && !last.Awaits, "one of two used and counted: the other is not spent");
        last.Used(T0 + 1_100);
        check.Expect(last.Spent && last.Awaits, "until it is asked for as well");

        var none = new Tally();
        none.Take(new QuickbarNative.Supply(-1, 1, 0, false, false), here: false, T0);
        none.Used(T0);
        check.Expect(!none.Uses.Owes && !none.Spent, "what does not run out is not counted");
        check.Expect(!none.Due(inBag: false, T0 + 4_900) && none.Due(inBag: false, T0 + 5_000), "but when nothing tells of its use for five seconds, a look says whether it is there");
        none.Looked(inBag: false, T0 + 5_300);
        check.Expect(!none.Due(inBag: false, T0 + 9_900), "once");
        none.Used(T0 + 10_000);
        none.WasThere();
        check.Expect(!none.Due(inBag: false, T0 + 60_000), "and after a line there is nothing to look for");
        none.Doubt(T0 + 70_000);
        none.Used(T0 + 70_400);
        none.WasThere();
        check.Expect(!none.Due(inBag: false, T0 + 70_900) && none.Due(inBag: false, T0 + 71_000), "unless one of its name was lost: a use asked for after that, and a line that may be another item's, put no look off");
        none.Used(T0 + 80_000);
        none.Take(new QuickbarNative.Supply(-1, 1, 0, false, false), here: true, T0 + 81_000);
        none.Take(new QuickbarNative.Supply(-1, 1, 0, false, false), here: false, T0 + 81_100);
        check.Expect(!none.Due(inBag: false, T0 + 99_000), "nor is there anything to look for once it was on the screen");
    }

    /// <summary>More of them, or fewer, and nobody tells the client how many: one look, when the rest of a handful has come.</summary>
    private static void Doubts(Checker check)
    {
        foreach (bool inBag in new[] { false, true })
        {
            var t = new Tally();
            t.Take(Potions(10, 10), here: false, T0);
            check.Expect(!t.Due(inBag, T0 + 60_000), "nothing asked and nothing heard: no look");
            t.Doubt(T0); t.Doubt(T0 + 800);
            check.Expect(!t.Due(inBag, T0 + 1_700) && t.Due(inBag, T0 + 1_800), "two lines, and one look a second after the last");
            t.Doubt(T0 + 2_000);
            t.Looked(inBag, T0 + 2_200);
            check.Expect(t.Due(inBag, T0 + 3_000), "a line that comes during the look asks for another");
            t.Looked(inBag, T0 + 3_400);
            check.Expect(!t.Due(inBag, T0 + 60_000), "and then all is well");
            t.Used(T0 + 100_000);
            for (int k = 0; k < 10; k++) t.Looked(inBag, T0 + 100_500 + k * 90);
            check.Expect(t.Uses.Owes, "looks made for such lines are none of those a use has to come up in");
        }

        // Its page or bag is on the screen: what comes is right by itself, and there is nothing to look for.
        var p = new Tally();
        p.Take(Potions(10, 10), here: false, T0);
        p.Doubt(T0);
        p.Take(Potions(20, 20), here: true, T0 + 500);
        check.Expect(p.Due(inBag: false, T0 + 1_000), "not before what the line was about has come");
        p.Take(Potions(20, 20), here: true, T0 + 1_100);
        check.Expect(!p.Due(inBag: false, T0 + 60_000) && p.Left == 20, "its page turned up: it knows");
    }

    private static void Stacks(Checker check)
    {
        var t = new Tally();
        check.Expect(t.Correction(Potions(10, 3)) == 0, "what was never counted is not put right");
        t.Take(Potions(10, 10), here: false, T0);
        t.Used(T0);
        check.Expect(t.Correction(Potions(10, 9)) == 9, "one drunk from the backpack: the server's nine is the stack's size");
        check.Expect(t.Take(Potions(9, 9), here: false, T0 + 500) && !t.Uses.Owes, "and the use is answered");
        t.Take(Potions(14, 9), here: false, T0 + 1_000);
        check.Expect(t.Correction(Potions(14, 9)) == 0 && t.Correction(Potions(14, 13)) == 13, "five more on the stack: its size is right until the next one is drunk");
        // Ten in a bag, one drunk and five more dropped on them while it is closed: opened, the server's uses are from before those five.
        var b = new Tally();
        b.Take(Potions(10, 10), here: true, T0);
        check.Expect(b.Correction(Potions(14, 9)) == 0, "a stack that changed with its uses is right as it came");
    }

    /// <summary>A stack used now and then, each use coming up within a round or never, with more put on it at times. What the set does
    /// about it is done here: one less at the line of a use in a closed bag, a look whenever one is due. The number is never wrong for
    /// longer than <paramref name="mostMs"/>, and once nothing goes on it is right and nobody asks any more.</summary>
    private static void Lives(Checker check, string what, bool inBag, bool kit, bool lines, long mostMs)
    {
        const int slowest = 6_000, lives = 300, busyMs = 200_000, restMs = 70_000;
        long worst = 0, late = 0;
        int looks = 0, events = 0, restless = 0, ghosts = 0;
        string first = "";
        for (int seed = 0; seed < lives; seed++)
        {
            var dice = new Random(seed);
            var t = new Tally();
            var coming = new Queue<long>();
            int real = 5 + dice.Next(15), stack = real, uses = real;   // the last two as the client has them
            long next = 0, answer = 0, wrongAt = 0;
            void Count(bool here, long now)
            {
                QuickbarNative.Supply s = kit ? Kits(stack) : Potions(stack, uses);
                if (t.Correction(s) is > 0 and int size) s = Potions(stack = size, uses);
                t.Take(s, here, now);
            }
            Count(true, T0 - 100);
            for (long now = T0; now < T0 + busyMs + restMs; now += 100)
            {
                bool busy = now < T0 + busyMs;
                if (coming.Count > 0 && coming.Peek() <= now)
                {
                    coming.Dequeue();
                    events++;
                    if (--real == 0)   // the last one: a line empties the button, or a look does, which finds nothing where one was owed
                    {
                        if (!lines && !t.Uses.Owes) ghosts++;
                        break;
                    }
                    if (lines) { if (inBag) stack--; t.Doubt(now); }
                    if (!inBag && !kit) uses = real;
                }
                if (busy && dice.Next(200) == 0) { real += 5; events++; t.Doubt(now); }
                if (busy && dice.Next(50) == 0 && real > coming.Count)
                {
                    t.Used(now);
                    if (dice.Next(8) != 0) coming.Enqueue(next = Math.Max(next, now + 300 + dice.Next(slowest - 300)));   // in the order they were asked for; or stopped before it came up
                }
                Count(false, now);
                if (answer != 0 && now >= answer)
                {
                    (stack, uses, answer) = (real, real, 0);
                    Count(true, now);
                    t.Looked(inBag, now);
                    Count(false, now);
                }
                else if (answer == 0 && t.Due(inBag, now)) (looks, answer) = (looks + 1, now + 100 * (3 + dice.Next(4)));

                if (stack == real) wrongAt = 0;
                else if (wrongAt == 0) wrongAt = now;
                if (wrongAt != 0 && now - wrongAt > worst) (worst, first) = (now - wrongAt, $"life {seed} at {(now - T0) / 100}: {stack} for {real}");
                if (!busy) late = Math.Max(late, stack == real ? 0 : now - (T0 + busyMs));
            }
            if (real > 0 && (stack != real || t.Uses.Owes || t.Due(inBag, T0 + busyMs + restMs))) restless++;
        }
        check.Expect(worst <= mostMs, $"{what}: the number was wrong for {worst} ms at most ({first})");
        check.Expect(restless == 0 && ghosts == 0, $"{what}: at rest it is right and nobody asks ({restless} of {lives} times not; {ghosts} used up and not looked for)");
        check.Expect(looks > events / 4 && looks < events * 6, $"{what}: {looks} looks for {events} events");
    }
}
