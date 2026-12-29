using System.Collections.Generic;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Off-device: however often, however fast and in whatever order uses are asked for and come up, a button of the CapsLock
/// set ends up with the number there is, or empty when there is none, and soon after the last is gone. Oracle: a double of
/// the server that keeps the real number and tells of it only as the game's does (<c>AIActionItemCastSpell</c> @0xa82580: a
/// property's new count while some are left, nothing about the last one; nothing at all of a healing kit).</summary>
internal static class UseTrackCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "UseTrack.SelfCheck");
        EndsRight(check);
        Patience(check);
        if (check.Ok) log.Info("UseTrack.SelfCheck: passed");
    }

    private const int TickMs = 100, LookTakes = 400, Never = -1;
    private const long T0 = 1_000_000;

    /// <summary>One stack: what the server has, and what the button shows of it.</summary>
    private struct Stack
    {
        public int Real, Shown;
        public bool OnButton;
        public long GoneAt, OffAt;
        public int Looks;
    }

    /// <summary>Press <paramref name="presses"/> times, <paramref name="apart"/> ms from one another, each use coming up
    /// <paramref name="delay"/> ms after its press; <paramref name="tells"/>: the server tells of a use that leaves some;
    /// <paramref name="alone"/>: nothing else is on the item's page, so a look at it once it is gone brings nothing, however often it
    /// asks; <paramref name="deaf"/>: the first time it asks it gets no answer, whatever there is.</summary>
    private static Stack Play(int count, int presses, int apart, int delay, bool tells, bool alone, bool deaf = false)
    {
        var s = new Stack { Real = count, Shown = count, OnButton = true };
        var track = new UseTrack();
        var due = new Queue<long>();
        long lookEnds = 0;
        bool again = false;
        for (long now = T0; now < T0 + 120_000; now += TickMs)
        {
            for (int k = 0; k < presses; k++)
                if (now == T0 + (long)k * apart && s.OnButton)
                {
                    track.Used(now);
                    if (delay != Never) due.Enqueue(now + delay);
                }
            int before = s.Shown;
            while (due.Count > 0 && due.Peek() <= now)
            {
                due.Dequeue();
                if (s.Real == 0 || --s.Real > 0 && !tells) continue;
                if (s.Real > 0) s.Shown = s.Real;
                else s.GoneAt = now;
            }
            if (!s.OnButton) continue;
            bool heard = !deaf || again || s.Looks > 1;
            if (lookEnds != 0 && now >= lookEnds && s.Real > 0 && heard) s.Shown = s.Real;   // its page came, and it with it
            if (s.Shown < before) track.Answered(before - s.Shown, now);
            if (lookEnds != 0)
            {
                if (now < lookEnds) continue;
                bool came = heard && (s.Real > 0 || !alone);
                if (!came && !again) { (again, lookEnds) = (true, now + LookTakes); continue; }   // asked once more before nothing means something
                (again, lookEnds) = (false, 0);
                if (!track.Owes) continue;
                if (came && s.Real > 0) track.Looked();
                else (s.OnButton, s.OffAt) = (false, now);
            }
            else if (track.Due(s.Shown, tells, now)) (lookEnds, s.Looks) = (now + LookTakes, s.Looks + 1);
        }
        return s;
    }

    private static void EndsRight(Checker check)
    {
        int wrong = 0, slow = 0, many = 0, played = 0;
        string first = "";
        foreach (bool tells in new[] { true, false })
            foreach (bool alone in new[] { true, false })
                foreach (int delay in new[] { 300, 1_500, 5_900, Never })
                    foreach (int apart in new[] { 100, 700, 3_000, 9_000 })
                        for (int count = 1; count <= 5; count++)
                            for (int presses = 1; presses <= count + 1; presses++)
                            {
                                Stack s = Play(count, presses, apart, delay, tells, alone, deaf: (count + presses) % 2 == 0);
                                played++;
                                bool right = s.OnButton == s.Real > 0 && (!s.OnButton || s.Shown == s.Real);
                                if (!right && wrong++ == 0)
                                    first = $"{count} of them, {presses} uses {apart} ms apart coming up after {delay} ms, tells {tells}, alone {alone}: {s.Real} left, {s.Shown} shown, on the button {s.OnButton}";
                                if (delay is 300 or 1_500 && s.Real == 0 && s.OffAt - s.GoneAt > 5_000) slow++;
                                if (s.Looks > 7 * (presses + 1)) many++;
                            }
        check.Expect(wrong == 0, $"the button ends up right ({wrong} of {played} times not; {first})");
        check.Expect(slow == 0, $"and is empty within five seconds of the last being used ({slow} times later)");
        check.Expect(many == 0, $"without asking the server again and again ({many} times it did)");
    }

    /// <summary>A potion of many costs the server no question: it tells by itself.</summary>
    private static void Patience(Checker check)
    {
        Stack told = Play(count: 5, presses: 3, apart: 3_000, delay: 2_900, tells: true, alone: false);
        check.Expect(told.Looks == 0 && told.Shown == 2, $"three of five potions drunk need no look ({told.Looks} looks, {told.Shown} shown)");
        Stack kit = Play(count: 5, presses: 1, apart: 0, delay: 1_500, tells: false, alone: false);
        check.Expect(kit.Looks is 1 or 2 && kit.Shown == 4, $"a healing kit needs one or two ({kit.Looks} looks, {kit.Shown} shown)");
        Stack lag = Play(count: 1, presses: 1, apart: 0, delay: Never, tells: true, alone: false, deaf: true);
        check.Expect(lag.OnButton && lag.Shown == 1, "one question without an answer takes no item off its button");
    }
}
