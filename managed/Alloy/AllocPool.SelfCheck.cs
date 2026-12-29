using System;
using System.Text;
using CX.Alloy.Db;
using CX.Framework;

namespace CX.Alloy;

/// <summary>The buffer reuse behind <c>alloy.allocpool</c>, checked off-device: the seat census.</summary>
internal static class AllocPoolChecks
{
    /// <summary>The seat census's grouping into one reused state, off-device. Oracle, by hand: a first census whose holders
    /// read models a, b, c, a tile, b, d, b, d, a tile and an unnamed one lists b (3, last object 7), (tile) (2, 9), d (2, 8),
    /// a (1, 1), c (1, 3) and the unnamed (1, 11), ties in first-seen order; a second on the same state lists only its own z
    /// (2, 2) and y (1, 1). A failure leaves every census on fresh tables for the session; nothing else stands down.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SeatCensusSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AllocPoolChecks.SeatCensusSelfCheck");
        var s = new SeatCensusState();
        var flags = new ObjFlag[12];
        flags[5] = ObjFlag.Tile;
        flags[9] = ObjFlag.Tile;
        DbFeed.GroupSeatsByModel(s, [0, 2, 1, 5, 1, 1, 1, 1, 1, 1, 0, 1], 12, flags,
                                 [null, "a", "b", "c", "b", "x", "d", "b", "d", null, "e", null]);
        check.Expect(Listed(s, ["b", "(tile)", "d", "a", "c", ""], [3, 2, 2, 1, 1, 1], [7, 9, 8, 1, 3, 11]),
                     $"the first census lists b, (tile), d, a, c and the unnamed model with their counts and last objects (got {Described(s)})");
        DbFeed.GroupSeatsByModel(s, [1, 1, 1], 3, new ObjFlag[3], ["z", "y", "z"]);
        check.Expect(Listed(s, ["z", "y"], [2, 1], [2, 1]),
                     $"...and the second, on the same state, lists only its own z and y (got {Described(s)})");
        if (!check.Ok) DbFeed.RefuseCensusPool("the boot check failed");
        log.Info(check.Ok ? "AllocPoolChecks.SeatCensusSelfCheck: passed"
                          : "AllocPoolChecks.SeatCensusSelfCheck: FAILED -- every seat census takes fresh tables for the session");
    }

    /// <summary>Does the grouped list hold exactly these models, in this order, with these counts and last objects?</summary>
    private static bool Listed(SeatCensusState s, string[] keys, int[] counts, int[] last)
    {
        bool ok = s.Models.Count == keys.Length;
        for (int k = 0; k < keys.Length && ok; k++)
            ok = s.Models[k].Key == keys[k] && s.Models[k].Value.n == counts[k] && s.Models[k].Value.o == last[k];
        return ok;
    }

    /// <summary>The grouped list as text, for a failure line.</summary>
    private static string Described(SeatCensusState s)
    {
        var sb = new StringBuilder();
        foreach (var m in s.Models) sb.Append($" '{m.Key}' x{m.Value.n} last {m.Value.o};");
        return sb.ToString();
    }
}
