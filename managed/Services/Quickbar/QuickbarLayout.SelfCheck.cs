using CX.Framework;

namespace CX.Services.Quickbar;

internal sealed partial class QuickbarLayout
{
    /// <summary>Off-device: the bar's size and slot rects stacked and side by side, the slot and grip hit-test, which set
    /// each strip shows (the plain one taking an unshown held set), the button gaps, and the keys' parse, bind, read-back, match, labels and refusals.
    /// Oracle: hand-written literals for the geometry (worked by hand from the design px) and the vanilla F1..F12 sets.</summary>
    public static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);

        var l = new QuickbarLayout();
        l.Layout(1f, 1, false);
        check.Expect(l.W == 587.5f && l.H == 52.5f, $"one set at Size 1 is 587.5x52.5, 1.25x the design px ({l.W}x{l.H})");
        l.Layout(2f, 3, false);
        check.Expect(l.W == 1175f && l.H == 295f, $"three stacked at Size 2 is 1175x295 ({l.W}x{l.H})");
        l.Layout(1f, 3, true);
        check.Expect(l.W == 1742.5f && l.H == 52.5f, $"three side by side at Size 1 is 1742.5x52.5 ({l.W}x{l.H})");
        l.Layout(1f, 2, false, grip: false);
        check.Expect(l.W == 575f && !l.GripAt(1f, 1f), $"locked: no grip, 12.5 px narrower ({l.W})");

        l.Layout(1f, 3, false);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(0, out float x0, out float y0, out float x1, out float y1);
        check.Expect(x0 == 116.25f && y0 == 203.75f && x1 == 161.25f && y1 == 248.75f, $"stacked slot 0 sits past the grip ({x0},{y0})-({x1},{y1})");
        l.SlotRect(35, out x0, out y0, out _, out _);
        check.Expect(x0 == 638.75f && y0 == 298.75f, $"stacked slot 35 ({x0},{y0})");
        check.Expect(l.ButtonOf(0, 0) == 24 && l.ButtonOf(35, 0) == 11 && l.ButtonOf(17, 1) == 17, "stacked: top strip Ctrl, bottom plain, held ignored");

        check.Expect(l.SlotAt(118f, 206f, 0) == 24, "top row of three is Ctrl's set: button 24");
        check.Expect(l.SlotAt(118f, 301f, 0) == 0, "bottom row is the plain set: button 0");
        check.Expect(l.SlotAt(355.5f, 253.5f, 0) == 17, "middle row col 5 is Shift's button 17");
        check.Expect(l.SlotAt(162f, 210f, 0) == 24, "the gap after a slot still lands on it");
        check.Expect(l.SlotAt(105f, 210f, 0) == 24 && l.GripAt(105f, 210f), "the grip lands on the row's first button, and is the grip");
        check.Expect(!l.GripAt(99f, 210f) && l.SlotAt(99f, 210f, 0) == -1, "left of the bar hits nothing");

        l.Layout(1f, 3, true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(12, out x0, out y0, out _, out _);
        check.Expect(x0 == 693.75f && y0 == 203.75f, $"side by side: slot 12 opens the second strip ({x0},{y0})");
        l.SlotRect(35, out x0, out _, out _, out _);
        check.Expect(x0 == 1793.75f, $"side by side slot 35 ({x0})");
        check.Expect(l.SlotAt(700f, 210f, 0) == 12 && l.SlotAt(688f, 210f, 0) == 11, "side by side: Shift's first button, and the strip gap lands on plain's last");

        l.Layout(1f, 1, false);
        l.X = 100f; l.Y = 200f;
        check.Expect(l.SlotAt(118f, 206f, 1) == 12 && l.SlotAt(118f, 206f, 2) == 24 && l.SlotAt(118f, 206f, 0) == 0, "one set shows the held set, as vanilla");
        l.Layout(1f, 2, false);
        check.Expect(l.ButtonOf(0, 2) == 12 && l.ButtonOf(12, 1) == 0, "two stacked: Shift above plain, Shift held changes nothing");
        check.Expect(l.ButtonOf(12, 2) == 24 && l.ButtonOf(0, 2) == 12, "two stacked: Ctrl held turns the plain row into Ctrl's, as vanilla's one row");
        l.Layout(1f, 2, false, gapX: 6f, gapY: 10f);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(13, out x0, out y0, out _, out _);
        check.Expect(l.W == 642.5f && l.H == 110f && x0 == 168.75f && y0 == 261.25f, $"6 px across, 10 down: 642.5x110, slot 13 at ({x0},{y0})");
        check.Expect(l.SlotAt(118f, 252f, 0) == 12 && l.SlotAt(118f, 258f, 0) == 0, "a wide row gap splits at its middle");

        for (int strips = 1; strips <= 3; strips++)
        {
            l.Layout(3f, strips, sideBySide: true, maxW: 1912f, maxH: 1072f);
            check.Expect(l.W <= 1912.01f && l.H <= 1072.01f, $"3x side-by-side {strips} strip(s) fits 1080p cap ({l.W}x{l.H})");
        }

        l.Layout(1f, 1, false, cellWidth: 2f);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(0, out x0, out y0, out x1, out y1);
        check.Expect(l.W == 1127.5f && l.H == 52.5f && x0 == 116.25f && x1 == 206.25f && y0 == 203.75f && y1 == 248.75f,
                     $"2x wide slots match vanilla 2:1 proportions ({l.W}x{l.H}, slot 0 ({x0},{y0})-({x1},{y1}))");
        check.Expect(l.SlotAt(200f, 220f, 0) == 0 && l.SlotAt(215f, 220f, 0) == 1,
                     $"2x wide slot hit-test uses widened step ({l.SlotAt(200f, 220f, 0)}, {l.SlotAt(215f, 220f, 0)})");
        l.Layout(3f, 3, sideBySide: true, maxW: 1912f, maxH: 1072f, cellWidth: 2f);
        check.Expect(l.W <= 1912.01f && l.H <= 1072.01f, $"3x side-by-side 2x-wide fits 1080p cap ({l.W}x{l.H})");

        // The CapsLock set's row under three sets side by side, locked, at Size 1: 3 x 454 + 2 x 8 + 2 x 3 design px is 1384,
        // so 1730 x 52.5; the row adds 36 + 3, so 48.75, and starts at the middle set: 3 + 454 + 8 = 465, so 581.25 from the left.
        l.Layout(1f, 3, true, grip: false, caps: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(36, out x0, out y0, out x1, out y1);
        check.Expect(l.W == 1730f && l.H == 52.5f && l.FullH == 101.25f && l.Count == 48 && l.AllStrips == 4, $"the CapsLock set's row: {l.W}x{l.H}, {l.FullH} with it, {l.Count} slots");
        check.Expect(x0 == 681.25f && y0 == 252.5f && y1 == 297.5f, $"its first cell is under the middle set's ({x0},{y0})-({x1},{y1})");
        l.RowRect(QuickbarLayout.CapsSet, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 677.5f && y0 == 252.5f && x1 == 1252.5f && y1 == 301.25f, $"its frame ({x0},{y0})-({x1},{y1})");
        check.Expect(l.RowsRect(out float all0, out float allTop, out float all1, out float allEnd) && (all0, allTop, all1, allEnd) == (x0, y0, x1, y1), "and all that hangs there");
        check.Expect(l.ButtonOf(36, 0) == 36 && l.ButtonOf(47, 2) == 47 && l.SetOfStrip(3, 1) == 3, "its slots are buttons 36..47 whatever is held");
        check.Expect(l.ButtonOf(0, 3) == 0 && l.ButtonOf(12, 3) == 12 && l.SetOfStrip(0, 3) == 0, "CapsLock held changes no other strip");
        check.Expect(l.SlotAt(700f, 270f, 0) == 36 && l.SlotAt(1240f, 270f, 3) == 47 && l.SlotAt(300f, 270f, 0) == -1 && !l.Contains(300f, 270f), "and the pointer finds it there and nothing beside it");
        // Beside it, under the Ctrl set's last button: its twelfth column starts at 3 + 2 x 462 + 11 x 38 = 1345 design px, 1681.25 from the left.
        check.Expect(l.CornerCell(out x0, out y0, out x1, out y1) && x0 == 1781.25f && x1 == 1826.25f && y0 == 252.5f && y1 == 297.5f, $"the free place under the last button ({x0},{y0})-({x1},{y1})");
        check.Expect(!l.Contains(1800f, 270f), "which is no part of the bar");
        l.Layout(1f, 2, true, grip: false, caps: true);
        l.RowRect(QuickbarLayout.CapsSet, out _, out _, out float rowEnd, out _);
        check.Expect(l.CornerCell(out x0, out _, out _, out _) && x0 > rowEnd, $"beside two sets the row leaves it free as well ({x0} past {rowEnd})");
        foreach ((int strips, bool side, bool caps, bool alt) in new[] { (1, true, true, false), (1, false, true, true), (3, false, true, false), (3, true, false, false), (2, true, true, true), (1, true, false, true) })
        {
            l.Layout(1f, strips, side, caps: caps, alt: alt);
            check.Expect(!l.CornerCell(out _, out _, out _, out _), $"none with {strips} set(s), side by side {side}, CapsLock's row {caps}, Alt's {alt}");
        }
        l.Layout(1f, 1, false, caps: true);
        check.Expect(l.Count == 24 && l.ButtonOf(0, 3) == 0 && l.ButtonOf(0, 2) == 24 && l.ButtonOf(12, 2) == 36, "under one set: Ctrl still turns the one row, CapsLock has its own");
        l.Layout(1f, 1, false);
        check.Expect(!l.Caps && !l.Alt && l.Count == 12 && l.FullH == l.H && !l.RowsRect(out _, out _, out _, out _), "off, the row is gone");
        AltRow(check, l);
        CtrlCapsRow(check, l);
        TurnedRows(check);
        LooseRows(check);

        var keys = new QuickbarKeys();
        static int Fake(string n) => n switch { "F1" => 1001, "F2" => 1002, "F12" => 1012, "1" => 49, "q" => 113, "Keypad +" => 1100, "-" => 45, _ => 0 };
        int bad = keys.Parse(0, "F1 F2 - - - - - - - - - F12", Fake);
        bad += keys.Parse(1, "Shift+F1 1 q", Fake);
        bad += keys.Parse(2, "Ctrl+F1 Ctrl+Shift+F2 Bogus Alt+", Fake);
        check.Expect(bad == 2, $"Bogus and a bare 'Alt+' are refused ({bad})");
        int minus = KeyNames.Code("-");
        check.Expect(minus > 0 && !QuickbarKeys.Holds("1 - 3", minus, KeyNames.Code) && QuickbarKeys.Holds("1 Minus 3", minus, KeyNames.Code),
                     "a row's '-' is an empty button, not the minus key, which 'Minus' binds");
        check.Expect(keys.Match(1001, 0) == 0 && keys.Match(1012, 0) == 11, "plain F1 / F12 are buttons 0 / 11");
        check.Expect(keys.Match(1001, QuickbarKeys.Shift) == 12 && keys.Match(1001, QuickbarKeys.Ctrl) == 24, "Shift+F1 is 12, Ctrl+F1 is 24");
        check.Expect(keys.Match(1002, QuickbarKeys.Ctrl | QuickbarKeys.Shift) == 25, "Ctrl+Shift+F2 is 25");
        check.Expect(keys.Match(1002, QuickbarKeys.Ctrl) == -1 && keys.Match(1002, QuickbarKeys.Alt) == -1, "a modifier is matched exactly");
        check.Expect(keys.Match(49, 0) == 13 && keys.Match(113, 0) == 14, "row 2 binds 1 and q to 13 and 14");
        check.Expect(keys.Wants(1012) && keys.Wants(49) && !keys.Wants(1003), "Wants answers the base key of any binding");
        check.Expect(keys.Label(12) == "S-F1" && keys.Label(25) == "CS-F2" && keys.Label(13) == "1" && keys.Label(14) == "Q" && keys.Label(2) == "",
                     $"labels ({keys.Label(12)} {keys.Label(25)} {keys.Label(13)} {keys.Label(14)} '{keys.Label(2)}')");
        keys.Parse(0, "", Fake);
        check.Expect(keys.Match(1001, 0) == -1 && keys.Match(1001, QuickbarKeys.Shift) == 12, "an empty row unbinds only that row");
        keys.Bind(30, 1001, QuickbarKeys.Shift, "Keypad 1");
        check.Expect(keys.Match(1001, QuickbarKeys.Shift) == 30 && keys.Label(12) == "" && keys.Label(30) == "S-KP1", $"a bind takes the chord off its old button ({keys.Label(30)})");
        check.Expect(keys.Row(2) == "Ctrl+F1 Ctrl+Shift+F2 - - - - Shift+Keypad_1 - - - - -", $"the Ctrl row reads back ({keys.Row(2)})");

        bad = keys.Parse(QuickbarLayout.CapsSet, "Caps+F1 capslock+q Caps+Shift+F2 Caps+", Fake);
        check.Expect(bad == 1 && keys.Match(1001, QuickbarKeys.Caps) == 36 && keys.Match(113, QuickbarKeys.Caps) == 37 && keys.Match(1002, QuickbarKeys.Caps | QuickbarKeys.Shift) == 38,
                     $"the CapsLock set's row binds 36..38, and a bare 'Caps+' is refused ({bad})");
        check.Expect(keys.Match(1001, QuickbarKeys.Caps | QuickbarKeys.Ctrl) == -1 && keys.Match(1001, QuickbarKeys.Ctrl) == 24, "CapsLock is matched exactly too, and Ctrl+F1 stays Ctrl's");
        check.Expect(keys.Label(36) == "CL-F1" && keys.Label(38) == "CLS-F2" && keys.Row(QuickbarLayout.CapsSet) == "Caps+F1 Caps+q Caps+Shift+F2 - - - - - - - - -",
                     $"its labels and row ({keys.Label(36)} {keys.Label(38)}; {keys.Row(QuickbarLayout.CapsSet)})");

        bad = keys.Parse(QuickbarLayout.AltSet, "Alt+F1 Ctrl+Alt+F2 Alt+", Fake);
        check.Expect(bad == 1 && keys.Match(1001, QuickbarKeys.Alt) == 48 && keys.Match(1002, QuickbarKeys.Alt | QuickbarKeys.Ctrl) == 49 && keys.Match(1001, QuickbarKeys.Caps) == 36,
                     $"the Alt set's row binds 48 and 49, and CapsLock+F1 stays CapsLock's ({bad})");
        check.Expect(keys.Label(48) == "A-F1" && keys.Row(QuickbarLayout.AltSet) == "Alt+F1 Ctrl+Alt+F2 - - - - - - - - - -", $"its label and row ({keys.Label(48)}; {keys.Row(QuickbarLayout.AltSet)})");
        check.Expect(keys.WithAlt(1001) && keys.WithAlt(1002) && !keys.WithAlt(1012), "F1 and F2 are bound with Alt, F2 with Ctrl beside it; F12, bound alone, is not");
        check.Expect(QuickbarLayout.Called(0) == "quickbar slot 1" && QuickbarLayout.Called(35) == "quickbar slot 36" && QuickbarLayout.Called(36) == "CapsLock set slot 1" && QuickbarLayout.Called(59) == "Alt bar slot 12"
                     && QuickbarLayout.Called(60) == "Ctrl+Caps bar slot 1" && QuickbarLayout.Called(71) == "Ctrl+Caps bar slot 12", "what a line of text calls them");
        bad = keys.Parse(QuickbarLayout.CtrlCapsSet, "Ctrl+Caps+F1 CapsLock+Ctrl+q Ctrl+Shift+F2", Fake);
        check.Expect(bad == 0 && keys.Match(1001, QuickbarKeys.Ctrl | QuickbarKeys.Caps) == 60 && keys.Match(113, QuickbarKeys.Caps | QuickbarKeys.Ctrl) == 61 && keys.Match(1002, QuickbarKeys.Ctrl | QuickbarKeys.Shift) == 25
                     && keys.Match(1001, QuickbarKeys.Caps) == 36 && keys.Match(1001, QuickbarKeys.Ctrl) == 24 && keys.Match(1001, QuickbarKeys.Alt) == 48,
                     $"the Ctrl+Caps set's row binds 60 and 61, whichever key is named first, and a chord the Ctrl set's row names stays that one's ({bad})");
        check.Expect(keys.Label(60) == "CLC-F1" && keys.Row(QuickbarLayout.CtrlCapsSet) == "Caps+Ctrl+F1 Caps+Ctrl+q Ctrl+Shift+F2 - - - - - - - - -", $"its label and row ({keys.Label(60)}; {keys.Row(QuickbarLayout.CtrlCapsSet)})");

        check.Expect(keys.Parse(0, "Keypad_+ Minus", Fake) == 0 && keys.Match(1100, 0) == 0 && keys.Match(45, 0) == 1, "Keypad_+ keeps its plus, Minus is the - key");
        check.Expect(keys.Row(0) == "Keypad_+ Minus - - - - - - - - - -", $"and both read back ({keys.Row(0)})");

        // Loose bar helpers (independent sets, z-order, default stack, hit/slot/overlap, bind banner).
        check.Expect(RustHost.QuickbarLooseBarSet(0, 1, 0) == 0 && RustHost.QuickbarLooseBarSet(0, 1, 2) == 2,
                     "loose 1 bar follows held modifier");
        check.Expect(RustHost.QuickbarLooseBarSet(0, 2, 2) == 2 && RustHost.QuickbarLooseBarSet(1, 2, 2) == 1
                     && RustHost.QuickbarLooseBarSet(0, 2, 1) == 0,
                     "loose 2 bars: bar 0 takes unshown Ctrl while bar 1 stays Shift");
        check.Expect(RustHost.QuickbarLooseBarSet(0, 3, 2) == 0 && RustHost.QuickbarLooseBarSet(1, 3, 2) == 1
                     && RustHost.QuickbarLooseBarSet(2, 3, 0) == 2,
                     "loose 3 bars each show their fixed set");

        RustHost.QuickbarLooseOrderRaise(0, 1, 2, 0, out int oa, out int ob, out int oc);
        check.Expect(oa == 1 && ob == 2 && oc == 0, $"raising bar 0 moves it to top ({oa},{ob},{oc})");
        RustHost.QuickbarLooseOrderRaise(1, 2, 0, 2, out oa, out ob, out oc);
        check.Expect(oa == 1 && ob == 0 && oc == 2, $"raising middle bar 2 moves it to top ({oa},{ob},{oc})");

        RustHost.QuickbarLooseDefaultPos(0, false, 1920f, 1080f, 587.5f, 52.5f, 2f, 1.25f, out float d0x, out float d0y);
        RustHost.QuickbarLooseDefaultPos(1, false, 1920f, 1080f, 587.5f, 52.5f, 2f, 1.25f, out float d1x, out float d1y);
        RustHost.QuickbarLooseDefaultPos(2, false, 1920f, 1080f, 587.5f, 52.5f, 2f, 1.25f, out float d2x, out float d2y);
        check.Expect(d0x == 666.25f && d0y == 1027.5f && d1x == 666.25f && d1y == 972.5f && d2x == 666.25f && d2y == 917.5f,
                     $"loose default stack ({d0x},{d0y}) ({d1x},{d1y}) ({d2x},{d2y})");

        RustHost.QuickbarLooseDefaultPos(0, true, 1920f, 1080f, 52.5f, 587.5f, 2f, 1.25f, out float v0x, out float v0y);
        RustHost.QuickbarLooseDefaultPos(1, true, 1920f, 1080f, 52.5f, 587.5f, 2f, 1.25f, out float v1x, out float v1y);
        RustHost.QuickbarLooseDefaultPos(2, true, 1920f, 1080f, 52.5f, 587.5f, 2f, 1.25f, out float v2x, out float v2y);
        check.Expect(v0x == 1867.5f && v0y == 246.25f && v1x == 1812.5f && v1y == 246.25f && v2x == 1757.5f && v2y == 246.25f,
                     $"loose vertical default right-edge stack ({v0x},{v0y}) ({v1x},{v1y}) ({v2x},{v2y})");

        var vb = new QuickbarLayout();
        vb.Layout(1f, 1, false, vertical: true);
        vb.X = 100f; vb.Y = 200f;
        vb.SlotRect(0, out x0, out y0, out x1, out y1);
        check.Expect(vb.Vertical && vb.W == 52.5f && vb.H == 587.5f && x0 == 103.75f && y0 == 216.25f && x1 == 148.75f && y1 == 261.25f,
                     $"vertical bar at Size 1 is 52.5x587.5, slot 0 below top grip ({vb.W}x{vb.H}, {x0},{y0}-{x1},{y1})");
        vb.SlotRect(11, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 103.75f && y0 == 738.75f && x1 == 148.75f && y1 == 783.75f,
                     $"vertical slot 11 sits at bottom ({x0},{y0})-({x1},{y1})");
        check.Expect(vb.GripAt(120f, 205f) && !vb.GripAt(120f, 220f), "vertical grip is along the top edge");
        check.Expect(vb.SlotAt(120f, 205f, 0) == 0 && vb.SlotAt(120f, 230f, 0) == 0
                     && vb.SlotAt(120f, 750f, 1) == 23 && vb.SlotAt(120f, 262f, 0) == 0 && vb.SlotAt(120f, 263f, 0) == 1,
                     "vertical hit-test runs top-to-bottom, top grip -> 0, gap splits at middle");
        vb.Layout(1f, 1, false, grip: false, vertical: true);
        check.Expect(vb.W == 52.5f && vb.H == 575f && !vb.GripAt(10f, 5f), $"locked vertical bar drops top grip ({vb.W}x{vb.H})");
        vb.Layout(1f, 1, false, cellWidth: 2f, vertical: true);
        check.Expect(vb.W == 97.5f && vb.H == 587.5f, $"2x wide vertical bar widens width only ({vb.W}x{vb.H})");
        vb.Layout(3f, 1, false, maxH: 1072f, vertical: true);
        check.Expect(vb.H <= 1072.01f, $"3x vertical bar fits 1080p height cap ({vb.W}x{vb.H})");

        // Multi-strip vertical stacked (columns left-to-right: Ctrl, Shift, Plain; full-width top grip).
        var vs = new QuickbarLayout();
        vs.Layout(1f, 3, false, vertical: true);
        vs.X = 100f; vs.Y = 200f;
        vs.SlotRect(0, out x0, out y0, out x1, out y1);
        check.Expect(vs.Vertical && vs.W == 147.5f && vs.H == 587.5f && x0 == 103.75f && y0 == 216.25f && x1 == 148.75f && y1 == 261.25f,
                     $"vertical 3-column stacked is 147.5x587.5 ({vs.W}x{vs.H}, {x0},{y0}-{x1},{y1})");
        vs.SlotRect(12, out x0, out y0, out _, out _);
        check.Expect(x0 == 151.25f && y0 == 216.25f, $"vertical stacked slot 12 opens middle column ({x0},{y0})");
        vs.SlotRect(35, out x0, out y0, out x1, out y1);
        check.Expect(x0 == 198.75f && y0 == 738.75f && x1 == 243.75f && y1 == 783.75f, $"vertical stacked slot 35 sits bottom-right ({x0},{y0})-({x1},{y1})");
        check.Expect(vs.GripAt(170f, 205f) && vs.GripAt(240f, 205f) && vs.SlotAt(170f, 205f, 0) == 12,
                     "vertical stacked top grip spans all columns and lands on the column's first button");
        check.Expect(vs.SlotAt(120f, 230f, 0) == 24 && vs.SlotAt(170f, 230f, 0) == 12 && vs.SlotAt(220f, 230f, 0) == 0
                     && vs.SlotAt(149.5f, 230f, 0) == 24 && vs.SlotAt(150.5f, 230f, 0) == 12,
                     "vertical stacked maps left=Ctrl, mid=Shift, right=Plain and splits column gaps");
        vs.Layout(1f, 3, false, grip: false, vertical: true);
        check.Expect(vs.W == 147.5f && vs.H == 575f, $"locked vertical 3-column stacked drops top grip ({vs.W}x{vs.H})");
        vs.Layout(1f, 2, false, vertical: true);
        vs.X = 100f; vs.Y = 200f;
        check.Expect(vs.SlotAt(120f, 230f, 2) == 12 && vs.SlotAt(170f, 230f, 2) == 24,
                     "vertical 2-column stacked: Ctrl held turns Plain column into Ctrl");

        // Multi-strip vertical side-by-side (strips end-to-end top-to-bottom: Plain, Shift, Ctrl).
        var ve = new QuickbarLayout();
        ve.Layout(1f, 3, true, vertical: true);
        ve.X = 100f; ve.Y = 200f;
        ve.SlotRect(12, out x0, out y0, out _, out _);
        check.Expect(ve.Vertical && ve.SideBySide && ve.W == 52.5f && ve.H == 1742.5f && x0 == 103.75f && y0 == 793.75f,
                     $"vertical 3-strip side-by-side is 52.5x1742.5, slot 12 at ({x0},{y0})");
        check.Expect(ve.SlotAt(120f, 788f, 0) == 11 && ve.SlotAt(120f, 800f, 0) == 12,
                     "vertical side-by-side splits strip gap between Plain's last and Shift's first");
        for (int strips = 1; strips <= 3; strips++)
        {
            ve.Layout(3f, strips, sideBySide: true, maxW: 1912f, maxH: 1072f, vertical: true);
            check.Expect(ve.W <= 1912.01f && ve.H <= 1072.01f, $"3x vertical side-by-side {strips} strip(s) fits 1080p cap ({ve.W}x{ve.H})");
            ve.Layout(3f, strips, sideBySide: true, maxW: 1912f, maxH: 1072f, cellWidth: 2f, vertical: true);
            check.Expect(ve.W <= 1912.01f && ve.H <= 1072.01f, $"3x vertical side-by-side 2x-wide {strips} strip(s) fits 1080p cap ({ve.W}x{ve.H})");
        }

        var lb = new QuickbarLayout();
        lb.Layout(1f, 1, false);
        RustQuickbarLayoutState b0 = lb.ToRust(); b0.X = 100f; b0.Y = 300f;
        RustQuickbarLayoutState b1 = b0; b1.Y = 200f;
        RustQuickbarLayoutState b2 = b0; b2.Y = 100f;
        System.ReadOnlySpan<RustQuickbarLayoutState> looseBars = stackalloc[] { b0, b1, b2 };
        System.ReadOnlySpan<int> ord = stackalloc[] { 0, 1, 2 };
        check.Expect(RustHost.QuickbarLooseHitBar(looseBars, ord, 3, 120f, 220f) == 1
                     && RustHost.QuickbarLooseHitBar(looseBars, ord, 2, 120f, 120f) == -1,
                     "loose hit-bar respects visible bar count");
        check.Expect(RustHost.QuickbarLooseSlotAt(looseBars, ord, 3, 120f, 320f, 0) == 0
                     && RustHost.QuickbarLooseSlotAt(looseBars, ord, 3, 120f, 220f, 0) == 12
                     && RustHost.QuickbarLooseSlotAt(looseBars, ord, 3, 120f, 120f, 0) == 24
                     && RustHost.QuickbarLooseSlotAt(looseBars, ord, 2, 120f, 320f, 2) == 24
                     && RustHost.QuickbarLooseSlotAt(looseBars, ord, 2, 120f, 220f, 2) == 12,
                     "loose slot-at maps Plain/Shift/Ctrl and held overflow");

        var vl = new QuickbarLayout();
        vl.Layout(1f, 1, false, vertical: true);
        vl.X = 1000f; vl.Y = 100f;
        RustQuickbarLayoutState mv = vl.ToRust();
        System.ReadOnlySpan<RustQuickbarLayoutState> mixedBars = stackalloc[] { b0, mv, b2 };
        check.Expect(RustHost.QuickbarLooseHitBar(mixedBars, ord, 2, 120f, 320f) == 0
                     && RustHost.QuickbarLooseHitBar(mixedBars, ord, 2, 1020f, 650f) == 1
                     && RustHost.QuickbarLooseSlotAt(mixedBars, ord, 2, 120f, 320f, 0) == 0
                     && RustHost.QuickbarLooseSlotAt(mixedBars, ord, 2, 1020f, 120f, 0) == 12
                     && RustHost.QuickbarLooseSlotAt(mixedBars, ord, 2, 1020f, 650f, 0) == 23,
                     "mixed horizontal and vertical loose bars resolve hits and slots independently");

        System.ReadOnlySpan<RustQuickbarLayoutState> overlapBars = stackalloc[] { b0, b0, b2 };
        System.ReadOnlySpan<int> ordRaised = stackalloc[] { 1, 2, 0 };
        check.Expect(RustHost.QuickbarLooseHitBar(overlapBars, ord, 3, 120f, 320f) == 1
                     && RustHost.QuickbarLooseHitBar(overlapBars, ordRaised, 3, 120f, 320f) == 0,
                     "overlapping loose bars hit topmost order");
        check.Expect(RustHost.QuickbarLooseOverlapsRect(looseBars, 2, 90f, 190f, 110f, 210f)
                     && !RustHost.QuickbarLooseOverlapsRect(looseBars, 2, 90f, 90f, 110f, 110f)
                     && RustHost.QuickbarLooseOverlapsRect(looseBars, 3, 90f, 90f, 110f, 110f),
                     "loose overlap check ignores hidden bars");

        RustHost.QuickbarBindBannerPos(500f, 400f, 200f, 50f, 300f, 30f, 4f, 1280f, 720f, out float bx, out float by);
        check.Expect(bx == 450f && by == 366f, $"bind banner above ({bx},{by})");
        RustHost.QuickbarBindBannerPos(500f, 10f, 200f, 50f, 300f, 30f, 4f, 1280f, 720f, out bx, out by);
        check.Expect(bx == 450f && by == 64f, $"bind banner below near top edge ({bx},{by})");

        log.Info(check.Ok ? "QuickbarLayout.SelfCheck: passed" : "QuickbarLayout.SelfCheck: FAILED");
    }

    /// <summary>The Alt set's row beside the CapsLock set's, on the bar worked out above: 1730 x 52.5 at (100, 200), the plain set's first
    /// cell at 3 design px, so 103.75, and the frames' height 48.75.</summary>
    private static void AltRow(Checker check, QuickbarLayout l)
    {
        l.Layout(1f, 3, true, grip: false, caps: true, alt: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(48, out float x0, out float y0, out _, out float y1);
        check.Expect(x0 == 103.75f && y0 == 252.5f && y1 == 297.5f && l.Count == 60 && l.AllStrips == 5 && l.FullH == 101.25f, $"the Alt set's row, on a line with the other: its first cell ({x0},{y0}..{y1}), {l.Count} slots, {l.FullH} high");
        l.SlotRect(36, out x0, out y0, out _, out _);
        check.Expect(x0 == 681.25f && y0 == 252.5f, $"CapsLock's stays under the middle set ({x0},{y0})");
        check.Expect((l.SetOfStrip(3, 0), l.SetOfStrip(4, 2), l.StripOf(QuickbarLayout.CapsSet), l.StripOf(QuickbarLayout.AltSet)) == (3, 4, 3, 4)
                     && l.ButtonOf(36, 1) == 36 && l.ButtonOf(48, 1) == 48 && l.ButtonOf(59, 4) == 59 && l.ButtonOf(0, 4) == 0, "its slots are buttons 48..59, whatever is held, and Alt held changes no other strip");
        check.Expect(l.SlotAt(110f, 270f, 0) == 48 && l.SlotAt(676f, 270f, 0) == 59 && l.SlotAt(678f, 270f, 0) == 36 && l.SlotAt(1500f, 270f, 0) == -1, "the pointer finds it there, with no gap before CapsLock's, and the world under the last set");
        check.Expect(l.RowsRect(out x0, out y0, out float x1, out y1) && (x0, y0, x1, y1) == (100f, 252.5f, 1252.5f, 301.25f), $"one frame holds both ({x0},{y0})-({x1},{y1})");
        check.Expect(l.CornerCell(out x0, out _, out x1, out _) && x0 == 1781.25f && x1 == 1826.25f, "and the place under the last button stays free");

        l.Layout(1f, 3, true, grip: false, alt: true);
        l.X = 100f; l.Y = 200f;
        check.Expect(l.AllStrips == 4 && l.SetOfStrip(3, 0) == 4 && l.StripOf(QuickbarLayout.AltSet) == 3 && l.ButtonOf(36, 0) == 48 && l.SlotAt(110f, 270f, 0) == 48 && l.SlotAt(700f, 270f, 0) == -1,
                     "alone it is the strip after the bar's, its slots still buttons 48..59");
        check.Expect(l.RowsRect(out x0, out _, out x1, out _) && x0 == 100f && x1 == 675f && l.CornerCell(out _, out _, out _, out _), $"its frame ends with it ({x0}..{x1})");

        l.Layout(1f, 1, false, grip: false, caps: true, alt: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(12, out x0, out y0, out _, out _);
        l.SlotRect(24, out float ax, out float ay, out _, out _);
        check.Expect(x0 == ax && y0 == 252.5f && ay == 301.25f && l.FullH == 150f && l.ButtonOf(12, 0) == 36 && l.ButtonOf(24, 0) == 48, $"under one set one below the other, CapsLock's first ({y0}, {ay}; {l.FullH} high)");
        check.Expect(l.RowsRect(out x0, out y0, out x1, out y1) && (x0, y0, x1, y1) == (100f, 252.5f, 675f, 350f), $"in one frame ({x0},{y0})-({x1},{y1})");
    }

    /// <summary>The Ctrl+Caps set's row under the last set, on the same bar: its first cell at 3 + 2 x 462 = 927 design px, so 1258.75, and its
    /// frame from 1255 to the bar's end, 1830. Over the last button, 1.5 design px off the bar, there is a place as big as it.</summary>
    private static void CtrlCapsRow(Checker check, QuickbarLayout l)
    {
        l.Layout(1f, 3, true, grip: false, caps: true, alt: true, ctrlCaps: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(60, out float x0, out float y0, out _, out float y1);
        check.Expect(x0 == 1258.75f && y0 == 252.5f && y1 == 297.5f && l.Count == 72 && l.AllStrips == 6 && l.FullH == 101.25f, $"the Ctrl+Caps set's row, on a line with the others: its first cell ({x0},{y0}..{y1}), {l.Count} slots, {l.FullH} high");
        check.Expect((l.SetOfStrip(3, 0), l.SetOfStrip(4, 0), l.SetOfStrip(5, 2), l.StripOf(QuickbarLayout.CapsSet), l.StripOf(QuickbarLayout.AltSet), l.StripOf(QuickbarLayout.CtrlCapsSet)) == (3, 4, 5, 3, 4, 5)
                     && l.ButtonOf(60, 1) == 60 && l.ButtonOf(71, 5) == 71 && l.ButtonOf(0, 5) == 0 && l.ButtonOf(12, 5) == 12, "its slots are buttons 60..71, whatever is held, and holding both keys changes no other strip");
        check.Expect(l.SlotAt(1254f, 270f, 0) == 47 && l.SlotAt(1256f, 270f, 0) == 60 && l.SlotAt(1829f, 270f, 0) == 71 && l.SlotAt(1831f, 270f, 0) == -1, "the pointer finds it from CapsLock's to the bar's end");
        check.Expect(l.RowsRect(out x0, out y0, out float x1, out y1) && (x0, y0, x1, y1) == (100f, 252.5f, 1830f, 301.25f), $"one frame holds all three ({x0},{y0})-({x1},{y1})");
        check.Expect(!l.CornerCell(out _, out _, out _, out _) && l.OverCell(out x0, out y0, out x1, out y1) && (x0, y0, x1, y1) == (1781.25f, 153.125f, 1826.25f, 198.125f),
                     $"the place under the last button is taken, and the one over it is free ({x0},{y0})-({x1},{y1})");
        l.Y = 46f;
        check.Expect(!l.OverCell(out _, out _, out _, out _), "but not where the screen ends first");

        l.Layout(1f, 3, true, grip: false, ctrlCaps: true);
        l.X = 100f; l.Y = 200f;
        check.Expect(l.AllStrips == 4 && l.SetOfStrip(3, 0) == 5 && l.StripOf(QuickbarLayout.CtrlCapsSet) == 3 && l.ButtonOf(36, 0) == 60 && l.SlotAt(1300f, 270f, 0) == 60 && l.SlotAt(700f, 270f, 0) == -1,
                     "alone it is the strip after the bar's, its slots still buttons 60..71");
        l.Layout(1f, 3, true, grip: false, alt: true, ctrlCaps: true);
        l.X = 100f; l.Y = 200f;
        check.Expect(l.RowsRect(out x0, out _, out x1, out _) && x0 == 100f && x1 == 1830f && l.SlotAt(700f, 270f, 0) == 59 && l.SlotAt(1200f, 270f, 0) == 60, $"with the Alt set's alone, one frame, and a drop between them is for the nearer ({x0}..{x1})");

        l.Layout(1f, 2, true, grip: false, caps: true, alt: true, ctrlCaps: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(48, out x0, out y0, out _, out _);
        check.Expect(x0 == 681.25f && y0 == 301.25f && l.FullH == 150f, $"under two sets the third row hangs below the second ({x0},{y0}; {l.FullH} high)");
        l.Layout(1f, 1, false, grip: false, caps: true, alt: true, ctrlCaps: true);
        l.X = 100f; l.Y = 200f;
        l.SlotRect(36, out x0, out y0, out _, out _);
        check.Expect(x0 == 103.75f && y0 == 350f && l.FullH == 198.75f && l.ButtonOf(36, 0) == 60 && !l.OverCell(out _, out _, out _, out _), $"under one set it is the last of three ({x0},{y0}; {l.FullH} high)");
        l.Layout(1f, 3, true, grip: false, caps: true);
        check.Expect(!l.OverCell(out _, out _, out _, out _), "without the row nothing stands over the bar");
    }

    /// <summary>On a vertical bar at (100, 200), locked, at Size 1, the rows are columns at its right: a run of twelve is 460 design px, so 575,
    /// and a column 36 + 3, so 48.75; three sets end to end are 1384, so 1730, the middle one's first cell at 465, so 581.25.</summary>
    private static void TurnedRows(Checker check)
    {
        var l = new QuickbarLayout();
        l.Layout(1f, 1, false, grip: false, vertical: true, caps: true, alt: true);
        l.X = 100f; l.Y = 200f;
        check.Expect(l.W == 52.5f && l.H == 575f && l.FullW == 150f && l.FullH == 575f && l.Count == 36, $"one set down: {l.W}x{l.H}, {l.FullW}x{l.FullH} with the columns, {l.Count} slots");
        l.SlotRect(12, out float x0, out float y0, out _, out _);
        l.SlotRect(24, out float ax, out float ay, out _, out _);
        check.Expect(x0 == 152.5f && ax == 201.25f && y0 == 203.75f && ay == 203.75f, $"CapsLock's column first ({x0},{y0}), then the Alt set's ({ax},{ay})");
        check.Expect(l.SlotAt(160f, 230f, 0) == 36 && l.SlotAt(210f, 770f, 2) == 59 && l.SlotAt(120f, 230f, 3) == 0 && l.SlotAt(251f, 230f, 0) == -1, "the pointer finds them there, whatever is held");
        check.Expect(l.RowsRect(out x0, out y0, out float x1, out float y1) && (x0, y0, x1, y1) == (152.5f, 200f, 250f, 775f) && !l.CornerCell(out _, out _, out _, out _), $"one frame holds both ({x0},{y0})-({x1},{y1}), and there is no free corner");

        l.Layout(1f, 3, true, grip: false, vertical: true, caps: true, alt: true);
        l.SlotRect(36, out x0, out y0, out _, out _);
        l.SlotRect(48, out ax, out ay, out _, out _);
        check.Expect(l.W == 52.5f && l.H == 1730f && l.FullW == 101.25f && l.FullH == 1730f, $"three sets down: {l.W}x{l.H}, {l.FullW}x{l.FullH} with the columns");
        check.Expect(x0 == 152.5f && y0 == 781.25f && ax == 152.5f && ay == 203.75f && !l.CornerCell(out _, out _, out _, out _), $"on one line, CapsLock's beside the middle set ({x0},{y0}), the Alt set's beside the plain one ({ax},{ay})");
        l.Layout(3f, 3, true, grip: false, maxW: 200f, maxH: 1072f, cellWidth: 2f, vertical: true, caps: true, alt: true);
        check.Expect(l.FullW <= 200.01f && l.FullH <= 1072.01f, $"and the caps count them ({l.FullW}x{l.FullH})");
    }

    /// <summary>Loose bars, the plain one at (100, 300) with both rows under it, from y 352.5 and 401.25 to 450; Shift's at (100, 200).</summary>
    private static void LooseRows(Checker check)
    {
        var l = new QuickbarLayout();
        l.Layout(1f, 1, false, caps: true, alt: true);
        RustQuickbarLayoutState plain = l.ToRust(); plain.X = 100f; plain.Y = 300f;
        l.Layout(1f, 1, false);
        RustQuickbarLayoutState shift = l.ToRust(); shift.X = 100f; shift.Y = 200f;
        System.ReadOnlySpan<RustQuickbarLayoutState> bars = stackalloc[] { plain, shift, shift };
        System.ReadOnlySpan<int> order = stackalloc[] { 0, 1, 2 };
        check.Expect(RustHost.QuickbarLooseSlotAt(bars, order, 2, 120f, 360f, 0) == 36 && RustHost.QuickbarLooseSlotAt(bars, order, 2, 120f, 410f, 2) == 48
                     && RustHost.QuickbarLooseSlotAt(bars, order, 2, 120f, 320f, 2) == 24 && RustHost.QuickbarLooseSlotAt(bars, order, 2, 120f, 220f, 0) == 12, "the plain bar's rows are its own, and hold what they hold whatever is held");
        check.Expect(RustHost.QuickbarLooseHitBar(bars, order, 2, 120f, 440f) == 0 && RustHost.QuickbarLooseHitBar(bars, order, 2, 120f, 455f) == -1
                     && RustHost.QuickbarLooseOverlapsRect(bars, 2, 200f, 430f, 210f, 440f) && !RustHost.QuickbarLooseOverlapsRect(bars, 2, 200f, 455f, 210f, 460f), "and end with them");
    }
}
