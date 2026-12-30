using System;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Ui;

namespace CX.Services.Quickbar;

public sealed unsafe partial class QuickbarService
{
    /// <summary>Off-device: the CapsLock set is off until asked for and then costs its keys nothing; the bar's hit-test finds
    /// its row, which drops no doubled shadow; and the key's two events are the bytes Win32 reads. Oracle: rects worked from
    /// the design px at Size 1 (s 1.25), and Win32's own INPUT layout.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void CapsSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "QuickbarService.Caps.SelfCheck");
        check.Expect(!QuickbarKnobs.Caps.Default && !QuickbarKnobs.Alt.Default && !QuickbarKnobs.CtrlCaps.Default && !QuickbarKnobs.RingSlot.Default, "the CapsLock set, the Alt set, the Ctrl+Caps set and the ring slots are off until the player turns them on");
        CapsKeys(check);
        AltKeys(check);
        CtrlCapsKeys(check);
        CapsRow(check);
        CapsShadow(check);

        check.Expect(sizeof(CapsLockKey.KeyInput) == 40, $"a keyboard INPUT is 40 bytes: {sizeof(CapsLockKey.KeyInput)}");   // not-an-offset: sizeof(INPUT), 64-bit
        Span<CapsLockKey.KeyInput> keys = stackalloc CapsLockKey.KeyInput[2];
        CapsLockKey.Events(keys);
        Span<byte> raw = MemoryMarshal.AsBytes(keys);
        // type at 0, then wVk, wScan, dwFlags at 8, 10 and 12: VK_CAPITAL (0x14), scan code 0x3a, KEYEVENTF_KEYUP (2) on the second only
        check.Expect(raw[0] == 1 && raw[8] == 0x14 && raw[10] == 0x3a && raw[12] == 0 && raw[40] == 1 && raw[48] == 0x14 && raw[50] == 0x3a && raw[52] == 2,   // not-an-offset: INPUT's bytes
                     "CapsLock goes down, then up");
        if (check.Ok) log.Info("QuickbarService.Caps.SelfCheck: passed");
    }

    /// <summary>Off the client only one-character key names read, so the row binds f and g.</summary>
    private static void CapsKeys(Checker check)
    {
        Knob<string> plain = QuickbarKnobs.Keys[0], row = QuickbarKnobs.Keys[QuickbarLayout.CapsSet];
        (string plainWas, string rowWas, bool was) = (plain.V, row.V, QuickbarKnobs.Caps.V);
        try
        {
            plain.Set("f");
            row.Set("Caps+f CapsLock+Shift+g");
            QuickbarKnobs.Caps.Set(false); KeysChanged();
            check.Expect(_cx.Keys.Match('f', QuickbarKeys.Caps) == -1 && _cx.Keys.Match('f', 0) == 0 && !_cx.Keys.Wants('g'), "off, the set binds nothing and f is the plain set's");
            QuickbarKnobs.Caps.Set(true); KeysChanged();
            check.Expect(_cx.Keys.Match('f', QuickbarKeys.Caps) == 36 && _cx.Keys.Match('g', QuickbarKeys.Caps | QuickbarKeys.Shift) == 37 && _cx.Keys.Match('f', 0) == 0,
                         "on, CapsLock+f is its first button, CapsLock+Shift+g its second, and f is still the plain set's");
            check.Expect(_cx.Keys.Row(QuickbarLayout.CapsSet) == "Caps+f Caps+Shift+g - - - - - - - - - -", $"its row reads back ({_cx.Keys.Row(QuickbarLayout.CapsSet)})");
        }
        finally
        {
            plain.Set(plainWas); row.Set(rowWas); QuickbarKnobs.Caps.Set(was);
            KeysChanged();
        }
    }

    /// <summary>The Alt set's keys are its own only while it is on, and the bar lights it only for the left Alt key.</summary>
    private static void AltKeys(Checker check)
    {
        Knob<string> plain = QuickbarKnobs.Keys[0], row = QuickbarKnobs.Keys[QuickbarLayout.AltSet];
        (string plainWas, string rowWas, bool was) = (plain.V, row.V, QuickbarKnobs.Alt.V);
        try
        {
            plain.Set("f");
            row.Set("Alt+f Ctrl+Alt+g");
            QuickbarKnobs.Alt.Set(false); KeysChanged();
            check.Expect(_cx.Keys.Match('f', QuickbarKeys.Alt) == -1 && _cx.Keys.Match('f', 0) == 0 && !_cx.Keys.Wants('g'), "off, the Alt set binds nothing");
            QuickbarKnobs.Alt.Set(true); KeysChanged();
            check.Expect(_cx.Keys.Match('f', QuickbarKeys.Alt) == 48 && _cx.Keys.Match('g', QuickbarKeys.Alt | QuickbarKeys.Ctrl) == 49 && _cx.Keys.Match('f', 0) == 0,
                         "on, Alt+f is its first button, Ctrl+Alt+g its second, and f is still the plain set's");
        }
        finally
        {
            plain.Set(plainWas); row.Set(rowWas); QuickbarKnobs.Alt.Set(was);
            KeysChanged();
        }
        check.Expect(QuickbarKnobs.DefaultKeys.Length == QuickbarLayout.AllSets && QuickbarKnobs.DefaultKeys[QuickbarLayout.AltSet].Split(' ').Length == QuickbarLayout.Slots, "it has twelve keys from the start");
        // KMOD_LALT 0x100, KMOD_RALT 0x200, KMOD_LCTRL 0x40, KMOD_LSHIFT 1; AltGr is LCTRL and RALT together
        check.Expect(HeldSet(0x100, alt: true) == 4 && HeldSet(0x100, alt: false) == 0 && HeldSet(0x200, alt: true) == 0 && HeldSet(0x240, alt: true) == 2,   // not-an-offset: SDL's modifier bits
                     "Alt held lights it while it is on the bar; the right one, AltGr, never does");
        check.Expect(HeldSet(0x101, alt: true) == 1 && HeldSet(0x140, alt: true) == 2, "Shift and Ctrl go before Alt");   // not-an-offset: SDL's modifier bits
        check.Expect(NoCloseOnAltF4[^1] == 0 && NoCloseOnAltF4.Length == 31, $"SDL's name for the Alt+F4 switch, 30 letters and its end ({NoCloseOnAltF4.Length})");
    }

    /// <summary>The Ctrl+Caps set's keys are its own only while it is on, the bar lights it only for the two keys together, and CapsLock serves it
    /// with its own set off too.</summary>
    private static void CtrlCapsKeys(Checker check)
    {
        Knob<string> ctrl = QuickbarKnobs.Keys[2], caps = QuickbarKnobs.Keys[QuickbarLayout.CapsSet], row = QuickbarKnobs.Keys[QuickbarLayout.CtrlCapsSet];
        (string ctrlWas, string capsWas, string rowWas, bool capsOn, bool was) = (ctrl.V, caps.V, row.V, QuickbarKnobs.Caps.V, QuickbarKnobs.CtrlCaps.V);
        const int Both = QuickbarKeys.Ctrl | QuickbarKeys.Caps;
        try
        {
            ctrl.Set("Ctrl+f"); caps.Set("Caps+f");
            row.Set("Ctrl+Caps+f CapsLock+Ctrl+g");
            QuickbarKnobs.Caps.Set(true); QuickbarKnobs.CtrlCaps.Set(false); KeysChanged();
            check.Expect(_cx.Keys.Match('f', Both) == -1 && _cx.Keys.Match('f', QuickbarKeys.Ctrl) == 24 && _cx.Keys.Match('f', QuickbarKeys.Caps) == 36 && !_cx.Keys.Wants('g'), "off, the Ctrl+Caps set binds nothing");
            QuickbarKnobs.CtrlCaps.Set(true); KeysChanged();
            check.Expect(_cx.Keys.Match('f', Both) == 60 && _cx.Keys.Match('g', Both) == 61 && _cx.Keys.Match('f', QuickbarKeys.Ctrl) == 24 && _cx.Keys.Match('f', QuickbarKeys.Caps) == 36,
                         "on, Ctrl+CapsLock+f is its first button, CapsLock+Ctrl+g its second, and with either key alone f is still that key's own set's");
            QuickbarKnobs.Caps.Set(false); KeysChanged();
            check.Expect(_cx.Keys.Match('f', Both) == 60 && _cx.Keys.Match('f', QuickbarKeys.Caps) == -1, "it is there without the CapsLock set");
        }
        finally
        {
            ctrl.Set(ctrlWas); caps.Set(capsWas); row.Set(rowWas); QuickbarKnobs.Caps.Set(capsOn); QuickbarKnobs.CtrlCaps.Set(was);
            KeysChanged();
        }
        // a bind writes every row anew, and a row that reads otherwise than its first keys would stay in cx.cfg for good
        var first = new QuickbarKeys();
        static int Nth(string name) => name.Length > 1 && name[0] == 'F' && int.TryParse(name.AsSpan(1), out int k) ? 1000 + k : 0;
        for (int set = 0; set < QuickbarLayout.AllSets; set++)
            check.Expect(first.Parse(set, QuickbarKnobs.DefaultKeys[set], Nth) == 0 && first.Row(set) == QuickbarKnobs.DefaultKeys[set]
                         && QuickbarKnobs.DefaultKeys[set].Split(' ').Length == QuickbarLayout.Slots, $"set {set} has twelve keys from the start, which read back as they are written ({first.Row(set)})");
        check.Expect(first.Match(1001, Both) == 60 && first.Match(1012, Both) == 71 && first.Match(1001, QuickbarKeys.Ctrl | QuickbarKeys.Shift) == -1, "Ctrl+CapsLock+F1 to F12 are its own, and Ctrl+Shift+F1 is nobody's");
        // KMOD_LSHIFT 1, KMOD_LCTRL 0x40, KMOD_RCTRL 0x80, KMOD_LALT 0x100, KMOD_CAPS 0x2000, which is capitals on
        check.Expect(HeldSet(0x40, alt: true, caps: true, ctrlCaps: true) == 5 && HeldSet(0x80, alt: false, caps: true, ctrlCaps: true) == 5 && HeldSet(0x2140, alt: true, caps: true, ctrlCaps: true) == 5,   // not-an-offset: SDL's modifier bits
                     "Ctrl, either one, and CapsLock held light it while it is on the bar");
        check.Expect(HeldSet(0x40, alt: true, caps: true) == 3 && HeldSet(0, alt: true, caps: true, ctrlCaps: true) == 3 && HeldSet(1, alt: true, caps: true, ctrlCaps: true) == 3,
                     "off, or without Ctrl, CapsLock is its own set's");
        check.Expect(HeldSet(0x40, alt: true, ctrlCaps: true) == 2 && HeldSet(0x2040, alt: true, ctrlCaps: true) == 2 && HeldSet(0x41, alt: true, ctrlCaps: true) == 1 && HeldSet(0x100, alt: true, ctrlCaps: true) == 4 && HeldSet(0, alt: true, ctrlCaps: true) == 0,   // not-an-offset: SDL's modifier bits
                     "Ctrl alone is the Ctrl set's, capitals on or off, and Shift goes before Ctrl as ever");
        check.Expect(CapsMode(false, false, true) == CapsPlain && CapsMode(true, false, false) == CapsHeld && CapsMode(false, true, false) == CapsHeld && CapsMode(false, true, true) == CapsBinds,
                     "CapsLock is a modifier for either of the two rows it fires, and the plain key with neither");
    }

    /// <summary>Three sets side by side at (100, 200), locked: the row's cells are the middle set's columns, from y 252.5.</summary>
    private static void CapsRow(Checker check)
    {
        QuickbarBarState was = _cx;
        bool inGame = GameGate.InGame;
        bool enabled = QuickbarKnobs.Enabled.V, replace = QuickbarKnobs.Replace.V, hidden = QuickbarKnobs.Hidden.V;
        try
        {
            _cx = new QuickbarBarState { Armed = true };
            _cx.Layout.Layout(1f, 3, true, grip: false, caps: true);
            _cx.Layout.X = 100f; _cx.Layout.Y = 200f;
            GameGate.InGame = true;
            QuickbarKnobs.Enabled.Set(true); QuickbarKnobs.Replace.Set(true); QuickbarKnobs.Hidden.Set(false);
            UiHost.Alone(() =>
            {
                _cx.Window = NewWindow();
                check.Expect(SlotAt(700, 270, nuiCovers: false) == 36 && SlotAt(1240, 270, nuiCovers: false) == 47, "the row's ends are buttons 36 and 47");
                check.Expect(SlotAt(700, 220, nuiCovers: false) == 12, "above it is the middle set's first");
                check.Expect(SlotAt(300, 270, nuiCovers: false) == -1 && !OverBar(300, 270), "beside it is the world, not the bar");
                check.Expect(SlotShown(36, out float x0, out float y0, out float y1) == _cx.Layout && x0 == 681.25f && y0 == 252.5f && y1 == 297.5f, $"button 36 is drawn at (681.25, 252.5..297.5): ({x0}, {y0}..{y1})");
                _cx.Layout.Layout(1f, 3, true, grip: false, caps: true, alt: true);
                check.Expect(SlotAt(110, 270, nuiCovers: false) == 48 && SlotAt(676, 270, nuiCovers: false) == 59 && SlotAt(700, 270, nuiCovers: false) == 36, "the Alt set's row is buttons 48 to 59, up to the other");
                check.Expect(SlotShown(48, out x0, out y0, out y1) == _cx.Layout && x0 == 103.75f && y0 == 252.5f && y1 == 297.5f, $"button 48 is drawn at (103.75, 252.5..297.5): ({x0}, {y0}..{y1})");
                _cx.Layout.Layout(1f, 3, true, grip: false, caps: true, alt: true, ctrlCaps: true);
                check.Expect(SlotAt(1256, 270, nuiCovers: false) == 60 && SlotAt(1829, 270, nuiCovers: false) == 71 && SlotAt(1254, 270, nuiCovers: false) == 47 && SlotAt(1800, 220, nuiCovers: false) == 35, "the Ctrl+Caps set's row is buttons 60 to 71, under the last set");
                check.Expect(SlotShown(60, out x0, out y0, out y1) == _cx.Layout && x0 == 1258.75f && y0 == 252.5f && y1 == 297.5f, $"button 60 is drawn at (1258.75, 252.5..297.5): ({x0}, {y0}..{y1})");
                LooseRows(check);
            });
        }
        finally
        {
            _cx = was;
            GameGate.InGame = inGame;
            QuickbarKnobs.Enabled.Set(enabled); QuickbarKnobs.Replace.Set(replace); QuickbarKnobs.Hidden.Set(hidden);
        }
    }

    /// <summary>Loose bars, Plain at (100, 200) and Shift at (100, 500), locked: both rows hang on the plain one, one below the other, from y 252.5
    /// and 301.25.</summary>
    private static void LooseRows(Checker check)
    {
        (_cx.LooseMode, _cx.LooseCount) = (true, 2);
        _cx.Loose[0].Layout(1f, 1, false, grip: false, caps: true, alt: true);
        _cx.Loose[1].Layout(1f, 1, false, grip: false);
        (_cx.Loose[0].X, _cx.Loose[0].Y, _cx.Loose[1].X, _cx.Loose[1].Y) = (100f, 200f, 100f, 500f);
        check.Expect(SlotAt(110, 270, nuiCovers: false) == 36 && SlotAt(110, 320, nuiCovers: false) == 48 && SlotAt(110, 400, nuiCovers: false) == -1, "loose, the plain bar has both rows and no more");
        for (int held = 0; held < QuickbarLayout.AllSets; held++)
        {
            _cx.Held = held;
            int plain = held == 2 ? 24 : 0;   // Ctrl has no bar of its own here, so the plain one shows it
            check.Expect(SlotAt(110, 220, nuiCovers: false) == plain && SlotAtAnyBar(110, 220, held) == plain && SlotAt(110, 520, nuiCovers: false) == 12 && SlotAtAnyBar(110, 270, held) == 36,
                         $"held set {held}: the plain bar's first button is {plain}, Shift's bar and the rows are what they were");
        }
        _cx.Held = 0;
        check.Expect(SlotShown(48, out float x0, out float y0, out _) == _cx.Loose[0] && x0 == 103.75f && y0 == 301.25f, $"button 48 is drawn on the plain bar at (103.75, 301.25): ({x0}, {y0})");
        check.Expect(SlotShown(12, out x0, out y0, out _) == _cx.Loose[1] && x0 == 103.75f && y0 == 503.75f && SlotShown(24, out _, out _, out _) == null, $"button 12 on Shift's at (103.75, 503.75), and Ctrl's on none: ({x0}, {y0})");
    }

    private static void CapsShadow(Checker check)
    {
        var l = new QuickbarLayout();
        l.Layout(1f, 3, true, grip: false);
        l.X = 100f; l.Y = 200f;
        var plain = new VertexBatch(0f, 0f);
        PanelChrome.DropShadow(plain, l.X, l.Y, l.X + l.W, l.Y + l.H, 1f);
        var same = new VertexBatch(0f, 0f);
        DrawBarShadow(same, l, 1f);
        check.Expect(same.AsSpan().SequenceEqual(plain.AsSpan()), "without the row the bar's shadow is what it was");

        // CapsLock's row is (677.5, 252.5)-(1252.5, 301.25); with the Alt set's the two are one from the bar's left edge, 100.
        // A vertical bar's is all that with x and y changed about.
        // The Ctrl+Caps set's row goes on to the bar's right end, 1830, where the shadow is the rows' own from the bar's side on.
        foreach ((bool alt, bool turned, bool last) in new[] { (false, false, false), (true, false, false), (false, true, false), (true, true, false), (true, false, true), (true, true, true) })
        {
            (float left, float right) = (alt ? 100f : 677.5f, last ? 1830f : 1252.5f);
            l.Layout(1f, 3, true, grip: false, vertical: turned, caps: true, alt: alt, ctrlCaps: last);
            (l.X, l.Y) = turned ? (200f, 100f) : (100f, 200f);
            var cut = new VertexBatch(0f, 0f);
            DrawBarShadow(cut, l, 1f);
            ReadOnlySpan<float> v = cut.AsSpan();
            bool clear = v.Length > 0, ends = false;
            for (int i = 0; i + 1 < v.Length; i += VertexBatch.Floats)
            {
                (float x, float y) = turned ? (v[i + 1], v[i]) : (v[i], v[i + 1]);
                if (y >= 252.5f && y < 301f && x > left + 0.1f && x < right - 0.1f) clear = false;
                ends |= y == 252.5f && x == right;
            }
            check.Expect(clear && (ends || last), $"the bar's shadow on the rows' side starts again past them and none falls on them (the Alt set's {alt}, the Ctrl+Caps set's {last}, vertical {turned})");
        }
    }
}
