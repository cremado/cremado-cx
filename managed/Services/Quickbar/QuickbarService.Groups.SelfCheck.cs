using System;
using CX.Framework;
using CX.Ui;

namespace CX.Services.Quickbar;

public sealed unsafe partial class QuickbarService
{
    /// <summary>Off-device: the colour group of all 36 slots, the colours' and switches' defaults, nothing drawn with a
    /// switch off, the set Shift and Ctrl fire, and the frame, break and dim rects on bars laid out by hand. Oracle:
    /// hand-written literals (the default colours; rects worked from the design px at Size 1, s 1.25). Sets no knob.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void GroupsSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "QuickbarService.Groups.SelfCheck");

        int[] want = { 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3 };
        for (int i = 0; i < want.Length; i++)
            check.Expect(GroupOf(i) == want[i], $"slot {i} (set {i / 12}, column {i % 12 + 1}) is group {want[i]}: got {GroupOf(i)}");

        uint[] cols = { 0x3c5274ffu, 0x3e6042ffu, 0x7c6032ffu, 0x5e4672ffu };  // not-an-offset: colours (slate, moss, bronze, plum)
        check.Expect(QuickbarKnobs.GroupCols.Length == cols.Length, $"four group colours: {QuickbarKnobs.GroupCols.Length}");
        for (int g = 0; g < cols.Length && g < QuickbarKnobs.GroupCols.Length; g++)
            check.Expect(QuickbarKnobs.GroupCols[g].Default == cols[g], $"group {g + 1}'s colour defaults to {cols[g]:x8}: {QuickbarKnobs.GroupCols[g].Default:x8}");
        check.Expect(!QuickbarKnobs.Groups.Default && !QuickbarKnobs.SetBreak.Default && !QuickbarKnobs.HeldSet.Default,
                     "all three switches default off, so the bar draws as before");
        check.Expect(MathF.Abs(QuickbarKnobs.Dim.Default - 0.3f) < 1e-6f, $"the dim strength defaults to 0.3: {QuickbarKnobs.Dim.Default}");

        var one = new VertexBatch(0f, 0f);
        one.Rect(0f, 0f, 1f, 1f, 0f, 0f, 0f, 1f);
        int perRect = one.VertexCount;

        // Given a bar of three sets side by side at Size 1, at (100, 200.2)
        var l = new QuickbarLayout();
        l.Layout(1f, 3, true);
        l.X = 100f; l.Y = 200.2f;

        // When both switches are off, Then not one vertex is added for any slot or gap
        var off = new VertexBatch(0f, 0f);
        for (int i = 0; i < l.Count; i++)
        {
            l.SlotRect(i, out float sx0, out float sy0, out float sx1, out float sy1);
            DrawGroupFrame(off, false, i, sx0, sy0, sx1, sy1, l.S);
        }
        DrawSetBreaks(off, false, l);
        for (int held = 0; held < 3; held++) DrawHeldDim(off, false, l, held, 0.3f);
        check.Expect(off.VertexCount == 0, $"off draws nothing: {off.VertexCount} vertices");

        // When the colours are on, Then a slot gets one frame of four bars, 1 px in from its edge, 2 px thick
        l.SlotRect(0, out float x0, out float y0, out float x1, out float y1);
        check.Expect(GroupFrame(x0, y0, x1, y1, l.S, out float a, out float b, out float c, out float d, out float t)
                     && a == 117f && b == 205f && c == 160f && d == 248f && t == 2f,
                     $"slot 0's frame is (117,205)-(160,248), line 2: ({a},{b})-({c},{d}), line {t}");
        var on = new VertexBatch(0f, 0f);
        DrawGroupFrame(on, true, 0, x0, y0, x1, y1, l.S);
        check.Expect(on.VertexCount == 4 * perRect, $"a frame is four bars: {on.VertexCount} vertices, want {4 * perRect}");

        // When the break is on, Then each of the two gaps gets one black bar, inside the gap, the bar's full height
        var brk = new VertexBatch(0f, 0f);
        DrawSetBreaks(brk, true, l);
        check.Expect(brk.VertexCount == 2 * perRect, $"three sets: two breaks, {brk.VertexCount} vertices, want {2 * perRect}");
        SetBreakRect(l, 0, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 685f && x1 == 692f && y0 == 200f && y1 == 253f, $"the first break fills the gap 683.75..693.75 bar-high: ({x0},{y0})-({x1},{y1})");
        SetBreakRect(l, 1, out x0, out _, out x1, out _);
        check.Expect(x0 == 1263f && x1 == 1270f, $"the second break fills the gap 1261.25..1271.25: {x0}..{x1}");

        // When the highlight is on, Then the set the keys fire now stays lit and the other two dim: the plain set with
        // nothing held, the middle (Shift) set with Shift held, the right (Ctrl) set with Ctrl held
        check.Expect(StripInUse(l, 0, 0) && !StripInUse(l, 1, 0) && !StripInUse(l, 2, 0), "nothing held: the plain set is in use");
        check.Expect(!StripInUse(l, 0, 1) && StripInUse(l, 1, 1) && !StripInUse(l, 2, 1), "Shift held: the middle set is in use");
        check.Expect(!StripInUse(l, 0, 2) && !StripInUse(l, 1, 2) && StripInUse(l, 2, 2), "Ctrl held: the right set is in use");
        for (int held = 0; held < 3; held++)
        {
            var dim = new VertexBatch(0f, 0f);
            DrawHeldDim(dim, true, l, held, 0.3f);
            check.Expect(dim.VertexCount == 2 * perRect, $"held set {held}: two sets dim, {dim.VertexCount} vertices, want {2 * perRect}");
        }

        // Given a chat or text box taking the typing, When Shift or Ctrl is held, Then the highlight stays on the plain set
        check.Expect(HeldForDim(1, true) == 0 && HeldForDim(2, true) == 0 && HeldForDim(0, true) == 0,
                     "typing: Shift or Ctrl held keeps the plain set lit");
        check.Expect(HeldForDim(0, false) == 0 && HeldForDim(1, false) == 1 && HeldForDim(2, false) == 2,
                     "not typing: the highlight follows the key held");

        // When the strength is 0.45 with nothing held, Then the first wash is the Shift set's, black, at alpha 0.45
        // (a vertex is x, y, u, v, r, g, b, a)
        var tone = new VertexBatch(0f, 0f);
        DrawHeldDim(tone, true, l, 0, 0.45f);
        ReadOnlySpan<float> v = tone.AsSpan();
        check.Expect(v.Length >= VertexBatch.Floats && v[0] == 693f && v[1] == 201f && v[4] == 0f && v[5] == 0f && v[6] == 0f
                     && MathF.Abs(v[7] - 0.45f) < 1e-6f,
                     $"the Shift set's wash starts at (693,201), black at alpha 0.45: ({(v.Length > 7 ? $"{v[0]},{v[1]}; {v[4]},{v[5]},{v[6]},{v[7]}" : "no vertex")})");
        StripRect(l, 0, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 115f && x1 == 685f && y0 == 201f && y1 == 252f, $"the plain set's wash (115,201)-(685,252), up to the break: ({x0},{y0})-({x1},{y1})");
        StripRect(l, 2, out x0, out _, out x1, out _);
        check.Expect(x0 == 1270f && x1 == 1840f, $"the Ctrl set's wash from the second break's end: {x0}..{x1}");

        // Given the CapsLock set's row under them, When the break is on, Then the two breaks go on down its edges, from the
        // frame (690..1265) to 1.5625 px off its slots (693.75..1261.25), the row's height (252.7..301.45)
        l.Layout(1f, 3, true, caps: true);
        l.X = 100f; l.Y = 200.2f;
        var hung = new VertexBatch(0f, 0f);
        DrawSetBreaks(hung, true, l);
        check.Expect(hung.VertexCount == 4 * perRect, $"three sets and the CapsLock row: four breaks, {hung.VertexCount} vertices, want {4 * perRect}");
        RowBreakRect(l, 0, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 690f && x1 == 692f && y0 == 253f && y1 == 301f, $"the row's left break (690,253)-(692,301): ({x0},{y0})-({x1},{y1})");
        RowBreakRect(l, 1, out x0, out _, out x1, out _);
        check.Expect(x0 == 1263f && x1 == 1265f, $"its right break 1263..1265: {x0}..{x1}");

        // With the Alt set's row beside it, whose slots end at 116.25 + 567.5 = 683.75, the first of them is one break for both, as wide as
        // the one above it: 685.3125 to 692.1875. With that row alone it ends with the frame, at 687.5
        l.Layout(1f, 3, true, caps: true, alt: true);
        var two = new VertexBatch(0f, 0f);
        DrawSetBreaks(two, true, l);
        RowBreakRect(l, 0, out x0, out y0, out x1, out y1);
        SetBreakRect(l, 0, out float over0, out _, out float over1, out _);
        check.Expect(two.VertexCount == 4 * perRect && x0 == 685f && x1 == 692f && y0 == 253f && y1 == 301f && over0 == x0 && over1 == x1, $"both rows: the break above goes on between them (685,253)-(692,301): ({x0},{y0})-({x1},{y1}) under {over0}..{over1}");
        RowBreakRect(l, 1, out x0, out _, out x1, out _);
        check.Expect(x0 == 1263f && x1 == 1265f, $"and the last stays where it was: {x0}..{x1}");
        l.Layout(1f, 3, true, alt: true);
        RowBreakRect(l, 0, out x0, out _, out x1, out _);
        check.Expect(RowBreaks(l) == 1 && x0 == 685f && x1 == 688f, $"the Alt set's row alone: one break along its right edge, 685..688: {x0}..{x1}");
        for (int held = 0; held < 5; held++)
        {
            l.Layout(1f, 3, true, caps: true, alt: true);
            var dims = new VertexBatch(0f, 0f);
            DrawHeldDim(dims, true, l, held, 0.3f);
            check.Expect(dims.VertexCount == 4 * perRect && StripInUse(l, 4, held) == (held == 4) && StripInUse(l, 3, held) == (held == 3) && StripInUse(l, 0, held) == (held == 0),
                         $"held set {held} of five: the other four dim, {dims.VertexCount} vertices, want {4 * perRect}");
        }
        // With the Ctrl+Shift set's row as well, whose slots are 1271.25 to 1838.75, the second break above goes on down too: 1262.8125 to 1269.6875.
        // Alone it has one along its left edge, from its frame at 1267.5; with the Alt set's and nothing between, each keeps its own.
        l.Layout(1f, 3, true, caps: true, alt: true, ctrlShift: true);
        RowBreakRect(l, 0, out x0, out _, out x1, out _);
        RowBreakRect(l, 1, out float cx0, out y0, out float cx1, out y1);
        SetBreakRect(l, 1, out over0, out _, out over1, out _);
        check.Expect(RowBreaks(l) == 2 && x0 == 685f && x1 == 692f && cx0 == 1263f && cx1 == 1270f && y0 == 253f && y1 == 301f && over0 == cx0 && over1 == cx1, $"all three rows: both breaks above go on, {x0}..{x1} and {cx0}..{cx1} under {over0}..{over1}");
        for (int held = 0; held < 6; held++)
        {
            var dims = new VertexBatch(0f, 0f);
            DrawHeldDim(dims, true, l, held, 0.3f);
            check.Expect(dims.VertexCount == 5 * perRect && StripInUse(l, 5, held) == (held == 5) && StripInUse(l, 2, held) == (held == 2), $"held set {held} of six: the other five dim, {dims.VertexCount} vertices, want {5 * perRect}");
        }
        StripRect(l, 5, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 1270f && x1 == 1840f && y0 == 253f && y1 == 300f, $"the Ctrl+Shift row's wash (1270,253)-(1840,300): ({x0},{y0})-({x1},{y1})");
        l.Layout(1f, 3, true, ctrlShift: true);
        RowBreakRect(l, 0, out x0, out _, out x1, out _);
        check.Expect(RowBreaks(l) == 1 && x0 == 1268f && x1 == 1270f, $"that row alone: one break along its left edge, 1268..1270: {x0}..{x1}");
        l.Layout(1f, 3, true, alt: true, ctrlShift: true);
        RowBreakRect(l, 0, out x0, out _, out x1, out _);
        RowBreakRect(l, 1, out cx0, out _, out cx1, out _);
        check.Expect(RowBreaks(l) == 2 && x0 == 685f && x1 == 688f && cx0 == 1268f && cx1 == 1270f, $"with the Alt set's: 685..688 and 1268..1270: {x0}..{x1} and {cx0}..{cx1}");
        l.Layout(1f, 3, true, caps: true, ctrlShift: true);
        RowBreakRect(l, 0, out x0, out _, out x1, out _);
        RowBreakRect(l, 1, out cx0, out _, out cx1, out _);
        check.Expect(RowBreaks(l) == 2 && x0 == 690f && x1 == 692f && cx0 == 1263f && cx1 == 1270f, $"with the CapsLock set's: 690..692 and 1263..1270: {x0}..{x1} and {cx0}..{cx1}");
        l.Layout(1f, 2, true, caps: true, alt: true, ctrlShift: true);
        check.Expect(RowBreaks(l) == 3, $"under two sets: one between the first two, a band over the third and one along its left edge ({RowBreaks(l)})");
        l.Layout(1f, 3, true, caps: true, alt: true);
        StripRect(l, 4, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 115f && x1 == 685f && y0 == 253f && y1 == 300f, $"the Alt row's wash (115,253)-(685,300): ({x0},{y0})-({x1},{y1})");
        l.Layout(1f, 3, true, caps: true);

        // When the highlight is on, Then the row dims with the others until CapsLock is held, and then they dim and it does not
        check.Expect(StripInUse(l, 3, 3) && !StripInUse(l, 0, 3) && !StripInUse(l, 1, 3) && !StripInUse(l, 2, 3), "CapsLock held: its row is in use, and only it");
        for (int held = 0; held < 4; held++)
        {
            check.Expect(held == 3 || !StripInUse(l, 3, held), $"set {held} held: the CapsLock row is not in use");
            var dim = new VertexBatch(0f, 0f);
            DrawHeldDim(dim, true, l, held, 0.3f);
            check.Expect(dim.VertexCount == 3 * perRect, $"held set {held} of four: three dim, {dim.VertexCount} vertices, want {3 * perRect}");
        }
        StripRect(l, 3, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 693f && x1 == 1262f && y0 == 253f && y1 == 300f, $"the row's wash (693,253)-(1262,300): ({x0},{y0})-({x1},{y1})");

        // Given one set and the row, When the break is on, Then one band parts them, over the bar's bottom inset
        l.Layout(1f, 1, true, caps: true);
        l.X = 100f; l.Y = 200.2f;
        var band = new VertexBatch(0f, 0f);
        DrawSetBreaks(band, true, l);
        RowBreakRect(l, 0, out x0, out y0, out x1, out y1);
        check.Expect(band.VertexCount == perRect && x0 == 116f && x1 == 684f && y0 == 249f && y1 == 253f, $"one set and the row: the band (116,249)-(684,253): ({x0},{y0})-({x1},{y1})");
        l.Layout(1f, 1, true, caps: true, alt: true);
        RowBreakRect(l, 1, out x0, out y0, out x1, out y1);
        check.Expect(RowBreaks(l) == 2 && x0 == 116f && x1 == 684f && y0 == 298f && y1 == 301f, $"and with the Alt set's below it one more, over that (116,298)-(684,301): ({x0},{y0})-({x1},{y1})");

        // Given one set, When the break is on, Then there is no gap and nothing is drawn
        l.Layout(1f, 1, true);
        var single = new VertexBatch(0f, 0f);
        DrawSetBreaks(single, true, l);
        check.Expect(single.VertexCount == 0, $"one set: no break, {single.VertexCount} vertices");

        // Given two sets stacked at (100.2, 200.2), When the break is on, Then a band fills the row gap across the slots
        l.Layout(1f, 2, false);
        l.X = 100.2f; l.Y = 200.2f;
        SetBreakRect(l, 0, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 116f && x1 == 684f && y0 == 249f && y1 == 251f, $"stacked: the band (116,249)-(684,251): ({x0},{y0})-({x1},{y1})");
        check.Expect(StripInUse(l, 1, 2) && !StripInUse(l, 0, 2), "two stacked, Ctrl held: the bottom row, now Ctrl's, is in use; Shift's above dims");
        check.Expect(StripInUse(l, 1, 0) && !StripInUse(l, 0, 0), "two stacked, nothing held: the bottom (plain) row is in use; Shift's above dims");
        StripRect(l, 1, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 115f && x1 == 685f && y0 == 250f && y1 == 297f, $"stacked: the bottom row's wash (115,250)-(685,297): ({x0},{y0})-({x1},{y1})");

        TurnedGroups(check);
        LooseDims(check, perRect);

        if (check.Ok) log.Info("QuickbarService.Groups.SelfCheck: passed");
    }

    /// <summary>With square slots and the same gap either way a vertical bar is the horizontal one with x and y changed about, so each
    /// break and each wash is the one worked out above, turned.</summary>
    private static void TurnedGroups(Checker check)
    {
        var flat = new QuickbarLayout();
        var tall = new QuickbarLayout();
        foreach ((int strips, bool side, bool caps, bool alt, bool last) in new[] { (3, true, true, true, false), (3, true, true, false, false), (3, true, false, true, false), (2, true, true, true, false), (3, false, true, true, false), (1, true, true, true, false),
                 (2, false, false, false, false), (3, true, true, true, true), (3, true, false, false, true), (3, true, false, true, true), (2, true, true, true, true), (1, true, true, true, true) })
        {
            flat.Layout(1f, strips, side, caps: caps, alt: alt, ctrlShift: last);
            tall.Layout(1f, strips, side, vertical: true, caps: caps, alt: alt, ctrlShift: last);
            (flat.X, flat.Y, tall.X, tall.Y) = (100.2f, 200.2f, 200.2f, 100.2f);
            int same = 0, all = 0;
            void Turned(bool ok) { all++; if (ok) same++; }
            for (int k = 0; k + 1 < strips; k++)
            {
                SetBreakRect(flat, k, out float x0, out float y0, out float x1, out float y1);
                SetBreakRect(tall, k, out float tx0, out float ty0, out float tx1, out float ty1);
                Turned((tx0, ty0, tx1, ty1) == (y0, x0, y1, x1));
            }
            for (int k = 0; k < RowBreaks(flat); k++)
            {
                RowBreakRect(flat, k, out float x0, out float y0, out float x1, out float y1);
                RowBreakRect(tall, k, out float tx0, out float ty0, out float tx1, out float ty1);
                Turned((tx0, ty0, tx1, ty1) == (y0, x0, y1, x1));
            }
            for (int k = 0; k < flat.AllStrips; k++)
            {
                StripRect(flat, k, out float x0, out float y0, out float x1, out float y1);
                StripRect(tall, k, out float tx0, out float ty0, out float tx1, out float ty1);
                Turned((tx0, ty0, tx1, ty1) == (y0, x0, y1, x1));
            }
            check.Expect(same == all && RowBreaks(tall) == RowBreaks(flat) && tall.AllStrips == flat.AllStrips,
                         $"vertical, {strips} set(s), side by side {side}, CapsLock's row {caps}, Alt's {alt}, Ctrl+Shift's {last}: {same} of {all} rects are the horizontal bar's turned");
        }
    }

    /// <summary>Loose, each bar shows its own set and the plain one the rows of CX's own; all but the one in use dim.</summary>
    private static void LooseDims(Checker check, int perRect)
    {
        QuickbarBarState was = _cx;
        try
        {
            _cx = new QuickbarBarState { LooseMode = true, LooseCount = 3 };
            for (int k = 0; k < QuickbarLayout.Sets; k++) _cx.Loose[k].Layout(1f, 1, false, caps: k == 0, alt: k == 0, ctrlShift: k == 0);
            int Dimmed(int held)
            {
                var dim = new VertexBatch(0f, 0f);
                for (int k = 0; k < _cx.LooseCount; k++) DrawHeldDim(dim, true, _cx.Loose[k], held, 0.3f, k);
                return dim.VertexCount / perRect;
            }
            for (int held = 0; held < QuickbarLayout.AllSets; held++)
                check.Expect(Dimmed(held) == 5 && StripInUse(_cx.Loose[0], 3, held, 0) == (held == 5) && StripInUse(_cx.Loose[0], 0, held, 0) == (held == 0) && StripInUse(_cx.Loose[1], 0, held, 1) == (held == 1)
                             && StripInUse(_cx.Loose[2], 0, held, 2) == (held == 2) && StripInUse(_cx.Loose[0], 1, held, 0) == (held == 3) && StripInUse(_cx.Loose[0], 2, held, 0) == (held == 4),
                             $"loose, held set {held} of six: the other five dim ({Dimmed(held)})");
            _cx.LooseCount = 1;
            _cx.Loose[0].Layout(1f, 1, false);
            check.Expect(Dimmed(0) == 0 && Dimmed(2) == 0, "one loose bar alone never dims");
        }
        finally { _cx = was; }
    }
}
