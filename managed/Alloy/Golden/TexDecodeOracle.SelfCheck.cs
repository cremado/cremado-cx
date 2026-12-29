using System;
using System.Collections.Generic;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>What the texture decode makes of files made here -- every format, kind and lie a header can tell -- held byte for
/// byte to a table recorded once (<c>Fixtures/TexDecodeOracle.tsv</c>, whose head says how to read a row).</summary>
internal static class TexDecodeOracle
{
    /// <summary>The table against the decode as it runs now. Oracle: the recorded rows, which nothing here writes back.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "TexDecodeOracle.SelfCheck");
        if (Native.Sym(SymbolMap.AppManager) != IntPtr.Zero) { check.Skip("on-device: which kinds of TGA are Alloy's to decode is the session's setting"); return; }
        // Fork: the table holds v0.19.0's rule for relief maps. With alloy.wholemaps on they go up whole, which TexRegistry.SelfCheck holds.
        bool whole = Renderer.WholeMaps.Boot;
        List<string> rows;
        try { Renderer.WholeMaps.Boot = false; rows = TexRegistry.LeavesNothing(check, TexRegistry.DecodeRows); }
        finally { Renderer.WholeMaps.Boot = whole; }
        TexOracle.Compare(check, rows, "golden/TexDecodeOracle", "tex-decode-oracle", null);
        log.Info(check.Ok ? $"TexDecodeOracle.SelfCheck: passed ({rows.Count} rows)" : "TexDecodeOracle.SelfCheck: FAILED");
    }
}
