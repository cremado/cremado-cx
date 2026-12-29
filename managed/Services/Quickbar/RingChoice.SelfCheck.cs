using System;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Off-device: a ring's slot is kept with the ring, for one character, and moves with its button. Oracle: the lines
/// and keys written here, against <c>quickbar.finger.*</c> as <c>cx.cfg</c> would hold it.</summary>
internal static class RingChoiceCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "RingChoice.SelfCheck");
        var gold = new ItemMark(52, "Gold ring", 0xa, 0xb, 1, 2);
        var jade = gold with { Name = "Jade ring", Look = 0xc };

        check.Expect(RingChoice.Write(2, gold) == "f=2;b=52;n=Gold%20ring;k=a;r=b;x=1;y=2", $"a choice's line ({RingChoice.Write(2, gold)})");
        check.Expect(RingChoice.Read(RingChoice.Write(1, gold), out ItemMark back) == 1 && back == gold, "it reads back as written");
        foreach (string? junk in new[] { null, "", "f=2", "f=3;b=52;n=Gold", "f=;n=Gold", "n=Gold" })
            check.Expect(RingChoice.Read(junk, out _) == 0, $"'{junk}' chooses nothing: no slot, or no ring");

        const string who = "cx-selfcheck", other = "cx-selfcheck2";
        string Key(string name, int b) => $"{QuickbarKnobs.Fingers.Prefix}.{name}.b{b}";
        try
        {
            // Given a character with no choices, When button 1 is given slot 2 for the gold ring, Then cx.cfg holds that line
            RingChoice.Load(who);
            RingChoice.Set(0, 2, gold);
            check.Expect(QuickbarKnobs.Fingers.Get(Key(who, 1)) == RingChoice.Write(2, gold), "a choice is kept under the character and the button");

            // When it changes places with button 48 of the CapsLock set, which holds the jade ring's, Then both follow
            RingChoice.Set(47, 1, jade);
            RingChoice.Swap(0, 47);
            check.Expect(QuickbarKnobs.Fingers.Get(Key(who, 48)) == RingChoice.Write(2, gold) && QuickbarKnobs.Fingers.Get(Key(who, 1)) == RingChoice.Write(1, jade),
                         "two buttons changing places take their choices along");

            // When another character plays, Then they have none, and coming back finds the first one's again
            RingChoice.Load(other);
            RingChoice.Clear(47);
            RingChoice.Load(who);
            RingChoice.Swap(47, 5);
            check.Expect(QuickbarKnobs.Fingers.Get(Key(who, 6)) == RingChoice.Write(2, gold) && QuickbarKnobs.Fingers.Get(Key(who, 48)) == null,
                         "a character's choices are read back from cx.cfg, and a moved one leaves its old button");

            // When a ring goes on the last button of the Alt set, Then it is kept like any other
            RingChoice.Set(59, 1, jade);
            check.Expect(QuickbarKnobs.Fingers.Get(Key(who, 60)) == RingChoice.Write(1, jade), "the Alt set's buttons are 49 to 60");

            // When something that is no ring is put there, Then the choice is gone from cx.cfg too
            RingChoice.Clear(5); RingChoice.Clear(0);
            check.Expect(QuickbarKnobs.Fingers.Get(Key(who, 6)) == null && QuickbarKnobs.Fingers.Get(Key(who, 1)) == null, "a cleared choice leaves no line");
            check.Expect(RingChoice.Of(5, 1) == 0, "and the button asks for no slot");
        }
        finally
        {
            RingChoice.Load(who);
            for (int b = 0; b < QuickbarNative.AllButtons; b++) RingChoice.Clear(b);
            RingChoice.Load("");
        }
        if (check.Ok) log.Info("RingChoice.SelfCheck: passed");
    }
}
