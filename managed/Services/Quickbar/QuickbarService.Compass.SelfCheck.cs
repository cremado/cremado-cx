using System;
using CX.Framework;
using CX.Ui;

namespace CX.Services.Quickbar;

public sealed unsafe partial class QuickbarService
{
    /// <summary>Off-device: the compass's box fills its place to the pixel and paints nothing outside it, and it has no place, nor draws,
    /// without the CapsLock set. Oracle: the place's own numbers, worked by hand in <see cref="QuickbarLayout.SelfCheck"/>.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void CompassSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "QuickbarService.Compass.SelfCheck");
        var face = new GlyphAtlas { LineHeight = 20f, Ascent = 15f };
        var b = new VertexBatch(0f, 0f);
        for (int k = 0; k < 24; k++)
        {
            b.Reset(0f, 0f);
            float heading = k * MathF.Tau / 24f;
            DrawCompassBox(b, face, face, face, 3732.3f, 1973.05f, 3833.04f, 2057f, 2.332f, heading, SquareCompass.WindOf(heading));
            Bounds(b.AsSpan(), out float x0, out float y0, out float x1, out float y1);
            check.Expect(x0 == 3732f && y0 == 1973f && x1 == 3833f && y1 == 2057f, $"the box is its place in whole pixels at {k * 15} degrees: ({x0},{y0})-({x1},{y1})");
        }

        // As big as a button is seen: with the slot colours on, its frame, round(1 x 2.332) = 2 px inside the slot's edge.
        float a = 3732.3f, t = 1973.05f, c = 3833.04f, d = 2057f;
        AsButton(false, 2.332f, ref a, ref t, ref c, ref d);
        check.Expect(a == 3732.3f && t == 1973.05f && c == 3833.04f && d == 2057f, "the colours off: the slot's own rect");
        AsButton(true, 2.332f, ref a, ref t, ref c, ref d);
        check.Expect(a == 3734f && t == 1975f && c == 3831f && d == 2055f, $"the colours on: the rect of a slot's frame, 97 x 80: ({a},{t})-({c},{d})");

        CompassPointer(check);

        QuickbarBarState was = _cx;
        bool up = _compass.Up;
        try
        {
            _cx = new QuickbarBarState { Armed = true };
            _cx.Layout.Layout(1f, 3, true, grip: false, caps: true);
            _compass.Up = true;
            var none = new VertexBatch(0f, 0f);
            DrawCompass(none);
            check.Expect(!CompassPlace(out _, out _, out _, out _) && none.VertexCount == 0, "without the CapsLock set on the bar it has no place and draws nothing");
        }
        finally { _cx = was; _compass.Up = up; }
        if (check.Ok) log.Info("QuickbarService.Compass.SelfCheck: passed");
    }

    /// <summary>The box is the bar's window under the pointer, and no slot of it: an item let go there is for neither a button nor the ground.</summary>
    private static void CompassPointer(Checker check)
    {
        QuickbarBarState was = _cx;
        (bool up, float left, float top, bool over, bool inGame) = (_compass.Up, _compass.Left, _compass.Top, _compass.Over, GameGate.InGame);
        (bool enabled, bool replace, bool hidden) = (QuickbarKnobs.Enabled.V, QuickbarKnobs.Replace.V, QuickbarKnobs.Hidden.V);
        try
        {
            _cx = new QuickbarBarState { Armed = true };
            _cx.Layout.Layout(1f, 3, true, grip: false, caps: true);
            _cx.Layout.X = 100f; _cx.Layout.Y = 200f;   // to (1830, 301.25); the place under its last button is (1781.25, 252.5)-(1826.25, 297.5)
            GameGate.InGame = true;
            QuickbarKnobs.Enabled.Set(true); QuickbarKnobs.Replace.Set(true); QuickbarKnobs.Hidden.Set(false);
            (_compass.Up, _compass.Left, _compass.Over) = (true, 1782f, false);
            UiHost.Alone(() =>
            {
                _cx.Window = NewWindow();
                check.Expect(UiHost.HitTest(1800, 270) == _cx.Window && SlotAt(1800, 270, nuiCovers: false) == -1 && OnCompass(1800, 270), "the box is the bar's window, and no slot");
                check.Expect(OnCompass(1782, 253) && OnCompass(1829, 253) && OnCompass(1782, 301) && OnCompass(1829, 301) && SlotAt(1829, 301, nuiCovers: false) == -1, "so is the gap round it, out to the bar's right edge and its bottom");
                check.Expect(UiHost.HitTest(1829, 301) == _cx.Window && UiHost.HitTest(1830, 270) == null && UiHost.HitTest(1800, 302) == null && UiHost.HitTest(1781, 270) == null, "past the bar's edges is the world, and so is what lies left of the box");
                check.Expect(!OnCompass(1800, 240) && SlotAt(1800, 240, nuiCovers: false) == 35, "over it is the bar's last button");
                _compass.Up = false;
                check.Expect(UiHost.HitTest(1800, 270) == null && !OnCompass(1800, 270), "with the box gone its place is the world again");

                // With the Ctrl+Shift set's row there it stands over the last button, (1781.25, 153.125)-(1826.25, 198.125).
                _cx.Layout.Layout(1f, 3, true, grip: false, caps: true, alt: true, ctrlShift: true);
                (_compass.Up, _compass.Top, _compass.Over) = (true, 154f, true);
                check.Expect(OnCompass(1800, 170) && OnCompass(1782, 154) && OnCompass(1829, 199) && UiHost.HitTest(1800, 170) == _cx.Window && SlotAt(1800, 170, nuiCovers: false) == -1, "over the bar the box, and the gap down to the bar, are the bar's window and no slot");
                check.Expect(!OnCompass(1800, 153) && !OnCompass(1781, 170) && !OnCompass(1830, 170) && UiHost.HitTest(1800, 150) == null && UiHost.HitTest(1700, 170) == null, "round it is the world");
                check.Expect(!OnCompass(1800, 220) && SlotAt(1800, 220, nuiCovers: false) == 35 && !OnCompass(1800, 270) && SlotAt(1800, 270, nuiCovers: false) == 71, "under it are the last buttons of the bar and of the row");
            });
        }
        finally
        {
            _cx = was;
            (_compass.Up, _compass.Left, _compass.Top, _compass.Over) = (up, left, top, over);
            GameGate.InGame = inGame;
            QuickbarKnobs.Enabled.Set(enabled); QuickbarKnobs.Replace.Set(replace); QuickbarKnobs.Hidden.Set(hidden);
        }
    }

    private static void Bounds(ReadOnlySpan<float> v, out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = float.MaxValue; x1 = y1 = float.MinValue;
        for (int i = 0; i + 1 < v.Length; i += VertexBatch.Floats)
        {
            x0 = MathF.Min(x0, v[i]); x1 = MathF.Max(x1, v[i]);
            y0 = MathF.Min(y0, v[i + 1]); y1 = MathF.Max(y1, v[i + 1]);
        }
    }
}
