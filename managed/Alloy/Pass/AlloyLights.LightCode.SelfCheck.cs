using System;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Headless check of a light record's w, packed and read back off-device: the cube slot, the static bit, the
/// bake-set index and the carried bit.</summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>Hand-worked codes for each field and for all of them at once, then every slot, static, set and carried
    /// case packed and read back. Oracle: the literals below, worked by hand from the layout (slot, +256 static,
    /// +512 x (set + 1), +2^23 carried), and each case's own fields for the round trip.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void LightCodeSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyLights.LightCodeSelfCheck");
        check.Expect(PackCode(new LightCode(-1, false, -1, false)) == -1f && PackCode(new LightCode(-2, false, -1, false)) == -2f,
                     "a dynamic light's w is its slot alone: -1 with no cube, -2 the ambient class");
        check.Expect(PackCode(new LightCode(5, false, -1, true)) == 8388613f && PackCode(new LightCode(-1, false, -1, true)) == 8388607f
                     && PackCode(new LightCode(-2, false, -1, true)) == 8388606f,
                     "the carried bit adds 2^23 over a dynamic slot, a negative one too: slot 5 is 8388613, -1 is 8388607, -2 is 8388606");
        check.Expect(PackCode(new LightCode(7, true, -1, false)) == 263f && PackCode(new LightCode(-1, true, 0, false)) == 767f,
                     "a static light adds 256 and its set index plus one times 512: slot 7 with no set is 263, slot -1 in set 0 is 767");
        check.Expect(PackCode(new LightCode(3, true, 2, true)) == 8390403f && PackCode(new LightCode(63, true, LightSetMax, true)) == 12582719f,
                     "every field at once: slot 3 in set 2, carried, is 8390403; slot 63 at the highest set index, carried, is 12582719");
        check.Expect(UnpackCode(8388607f) == new LightCode(-1, false, -1, true) && UnpackCode(8388606f) == new LightCode(-2, false, -1, true)
                     && UnpackCode(8390403f) == new LightCode(3, true, 2, true) && UnpackCode(12582719f) == new LightCode(63, true, LightSetMax, true)
                     && UnpackCode(767f) == new LightCode(-1, true, 0, false) && UnpackCode(-1f) == new LightCode(-1, false, -1, false),
                     "the hand-worked codes read back to their fields: a carried w just under 2^23 (slot -1 or -2) is still carried");
        check.Expect(UnpackCode(PackCode(new LightCode(63, true, LightSetMax + 1, false))) == new LightCode(63, true, -1, false),
                     "a set index past LightSetMax rides as no set entry, its slot and static bit kept");
        ReadOnlySpan<int> slots = [-2, -1, 0, 1, 63, 127], sets = [-1, 0, 1, 1000, LightSetMax];
        int bad = 0, cases = 0;
        foreach (int slot in slots)
            foreach (int set in sets)
                for (int k = 0; k < 4; k++)
                {
                    bool isStatic = (k & 1) != 0;
                    var c = new LightCode(slot, isStatic, isStatic ? set : -1, (k & 2) != 0);
                    cases++;
                    if (UnpackCode(PackCode(c)) != c) bad++;
                }
        check.Expect(cases == 120 && bad == 0, $"every slot, static, set and carried case reads back as it was packed ({bad} of {cases} did not)");
        log.Info(check.Ok ? "AlloyLights.LightCodeSelfCheck: passed" : "AlloyLights.LightCodeSelfCheck: FAILED");
    }
}
