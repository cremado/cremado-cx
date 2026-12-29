using System;
using CX.Engine;
using CX.Framework;
using CX.Services.Map;
using CX.Ui;
using static CX.Ui.PanelChrome;

namespace CX.Services.Quickbar;

// The square compass (quickbar.compassbox): the rows of CX's own sets lift the bar over the corner the game's compass turns in, and
// leave the place under the bar's last button free. CX draws a compass of its own there, a box the size of a button, and the
// game's hangs off the screen meanwhile; when the Ctrl+Shift set's row takes that place, the box stands over the button instead.
// It is up only while the game has a compass: one the server takes away takes this with it.
// Without such a row, or with no free place beside it, the game's compass stands where it always did.
public sealed unsafe partial class QuickbarService
{
    private sealed class QuickbarCompassState
    {
        /// <summary>The box is up this frame; the game's compass hangs off the screen.</summary>
        public bool Up, Aside;
        /// <summary>Its left edge, while it is up; and whether it stands over the bar's last button, and its top edge there.</summary>
        public float Left, Top;
        public bool Over;
        /// <summary>Where the camera looks, radians clockwise from north, and the wind last named for it.</summary>
        public float Heading;
        public int Wind = -1;
        /// <summary>The faces held: the letters', and the bold one of north and of the word, whose size is its own.</summary>
        public string Face = "", Bold = "";
        public float LetterPx, WordPx;
        public GlyphAtlas? Letter, North, Word;
        public int AtlasEpoch = -1;
    }

    private static readonly QuickbarCompassState _compass = new();

    /// <summary>The game's own place for its compass's view, GUI px (<c>CGuiCompassPanel::Reposition</c>, Linux @0x673780, Windows
    /// rva 0x6fa4b0): this wide and high, flush with the screen's right edge, so far from its bottom.</summary>
    private const int CompassViewW = 80, CompassViewH = 75, CompassViewY = 56;
    /// <summary>Where the view hangs while the box is up: wholly off the screen, where nothing is drawn or clicked.</summary>
    private const int CompassAwayX = -9999;
    /// <summary>Design px, x the bar's scale: the letters' and the word's faces, how far the letters' ring stays inside the box, the
    /// box's line and its corners, a dot's radius, the mark's half width and height.</summary>
    private const float CompassLetterPx = 10.6f, CompassWordPx = 14.2f, CompassInsetX = 6.4f, CompassInsetY = 6.6f,
                        CompassLine = 0.85f, CompassCorner = 2.1f, CompassDot = 0.9f, CompassMarkW = 2.6f, CompassMarkH = 3.2f;
    private const uint CompassFill = 0x1c1c1c, CompassRim = 0x8a8a8a, CompassInk = 0xaaaaaa, CompassHi = 0xffffff, CompassDots = 0x787878;  // not-an-offset: a colour
    private const int CompassBoldWeight = 700, CompassDotSides = 12, CompassCornerSides = 24;
    private const string CompassFaceOwner = "quickbar.compass";
    /// <summary>What stands for a face's cap height, x its ascent, until its N is known.</summary>
    private const float CapsOfAscent = 0.72f;

    /// <summary>The box's place on the bar as laid out: what is seen of a button there. False when it is not wanted or the bar
    /// leaves none, as a vertical one and loose ones do.</summary>
    private static bool CompassPlace(out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = x1 = y1 = 0f;
        if (!QuickbarKnobs.CompassBox.V || !QuickbarKnobs.Compass.V || !CxShowing || !CapsShown && !AltShown && !CtrlShiftShown || _cx.LooseMode || _cx.Layout.W <= 0f
            || !_cx.Layout.CornerCell(out x0, out y0, out x1, out y1) && !_cx.Layout.OverCell(out x0, out y0, out x1, out y1)) return false;
        AsButton(QuickbarKnobs.Groups.V, _cx.Layout.S, ref x0, ref y0, ref x1, ref y1);
        return true;
    }

    /// <summary>A slot's rect to what is seen of its button, so that the box is as big as those beside it: its group's frame, or with
    /// the colours off all of it.</summary>
    internal static void AsButton(bool groups, float s, ref float x0, ref float y0, ref float x1, ref float y1)
    {
        if (groups && GroupFrame(x0, y0, x1, y1, s, out float a, out float b, out float c, out float d, out _)) (x0, y0, x1, y1) = (a, b, c, d);
    }

    /// <summary>Once an in-game frame: whether the box is up, where the camera looks, and the game's compass aside or back.</summary>
    private static void CompassTick(int guiW)
    {
        CGuiInGame gui = LiveGuiInGame();
        IntPtr panel = gui.IsNull ? IntPtr.Zero : gui.Compass;   // none while the server has the compass switched off
        bool place = CompassPlace(out float x0, out float y0, out float x1, out float y1);
        _compass.Up = place && panel != IntPtr.Zero && EngineFn.GuiViewportSetViewport != null;
        (_compass.Left, _compass.Top, _compass.Over) = (x0, y0, y1 <= _cx.Layout.Y);
        PutGameCompass(panel, _compass.Up, guiW);
        bool shared = HudShare.On;
        if (_compass.Up || shared) _compass.Heading = MapNative.CameraHeading();
        if (!_compass.Up) _compass.Wind = -1;
        if (shared) HudShare.Write(up: true, SquareCompass.Degrees(_compass.Heading), _compass.Up, x0, y0, x1, y1);
    }

    /// <summary>The point is on the box or in the gap round it, which is the bar's as by any button: from the box's left edge to the bar's
    /// right, and from the sets over it down to the bar's bottom, or, over the bar, from its own top down to that. Whatever may lie over it.</summary>
    private static bool OnCompass(float x, float y)
    {
        QuickbarLayout l = _cx.Layout;
        if (!_compass.Up || x < _compass.Left || x >= l.X + l.W) return false;
        return _compass.Over ? y >= _compass.Top && y < l.Y : y >= l.Y + l.H && y < l.Y + l.FullH;
    }

    /// <summary>SDL point (<paramref name="x"/>, <paramref name="y"/>) is on the compass, and nothing is over it there: the engine is handed its own
    /// (<see cref="QuickbarNative"/>), so that a click and the tooltip are the game's and an item let go there stays where it was.</summary>
    internal static bool OverCompass(int x, int y)
        => OnCompass(x, y) && CxShowing && _cx.Window is { } w && !w.CoveredByNui(UiInputService.NuiCovers(x, y)) && !Native.ModalPanelUp() && UiHost.HitTest(x, y) == w;

    /// <summary>The heading for a HUD outside the game: asked for, or no more.</summary>
    internal static void CompassShareChanged() => HudShare.Set(QuickbarKnobs.CompassShare.V, _log);

    /// <summary>Out of the game, behind a menu or with the HUD off: no box, and whoever reads the share is told.</summary>
    private static void CompassSleep()
    {
        _compass.Up = false;
        if (HudShare.On) HudShare.Down();
    }

    /// <summary>The game's compass off the screen, every frame, because the game puts the view back whenever the panel comes up
    /// again; or, once, back in the game's own place.</summary>
    private static void PutGameCompass(IntPtr panel, bool aside, int guiW)
    {
        if (panel == IntPtr.Zero) { _compass.Aside = false; return; }
        if (!aside && !_compass.Aside || EngineFn.GuiViewportSetViewport == null) return;
        EngineFn.GuiViewportSetViewport(new CGuiCompassPanel(panel).Viewport.Ptr, aside ? CompassAwayX : guiW - CompassViewW,
                                        CompassViewY, CompassViewW, CompassViewH);
        _compass.Aside = aside;
    }

    /// <summary>The settings ask for the box. Between two modules it is not up and its faces stay held: one let go and asked for again
    /// while the sheet still has it would be missing from the next bake.</summary>
    private static bool CompassWanted
        => QuickbarKnobs.CompassBox.V && QuickbarKnobs.Compass.V && CxActive && QuickbarKnobs.OwnSets
           && QuickbarKnobs.Rows.V > 1 && QuickbarKnobs.Arrange.V == QuickbarKnobs.SideBySide && !QuickbarKnobs.IsVertical;

    /// <summary>Hold the compass's faces while the box is wanted, let them go when it is not. Cold, with the bar's layout.</summary>
    private static void HoldCompassFaces()
    {
        bool want = CompassWanted;
        string typeface = QuickbarKnobs.CompassTypeface.V;
        string face = want ? FontRegistry.UiFace(typeface) : "", bold = want ? FontRegistry.UiFace(typeface, CompassBoldWeight) : "";
        float letter = want ? FacePx(CompassLetterPx, _cx.Layout.S) : 0f, word = want ? FacePx(CompassWordPx, _cx.Layout.S) : 0f;
        if (face == _compass.Face && bold == _compass.Bold && letter == _compass.LetterPx && word == _compass.WordPx) return;
        (string faceWas, string boldWas, float letterWas, float wordWas) = (_compass.Face, _compass.Bold, _compass.LetterPx, _compass.WordPx);
        (_compass.Face, _compass.Bold, _compass.LetterPx, _compass.WordPx, _compass.AtlasEpoch) = (face, bold, letter, word, -1);
        if (letterWas > 0f)
        {
            if (faceWas != face || letterWas != letter) TextRig.ReleaseFace(faceWas, letterWas, CompassFaceOwner);
            if (boldWas != bold || letterWas != letter) TextRig.ReleaseFace(boldWas, letterWas, CompassFaceOwner);
            if (boldWas != bold || wordWas != word) TextRig.ReleaseFace(boldWas, wordWas, CompassFaceOwner);
        }
        if (!want) return;
        TextRig.BeginBatch();   // one bake for the three
        TextRig.Faces(bold, letter, word, CompassFaceOwner);
        TextRig.Hold(face, letter, CompassFaceOwner);
        TextRig.EndBatch();
    }

    /// <summary>The compass's faces out of the sheet as it is now; the bar's own until they are in it.</summary>
    private static bool CompassFaces()
    {
        if (_compass.Letter != null && _compass.AtlasEpoch == TextRig.AtlasEpoch) return true;
        GlyphAtlas? bar = _cx.Text;
        if (bar == null) return false;
        _compass.AtlasEpoch = TextRig.AtlasEpoch;
        _compass.Letter = TextRig.BakedFace(_compass.Face, _compass.LetterPx) ?? bar;
        _compass.North = TextRig.BakedFace(_compass.Bold, _compass.LetterPx) ?? _compass.Letter;
        _compass.Word = TextRig.BakedFace(_compass.Bold, _compass.WordPx) ?? _compass.North;
        return true;
    }

    /// <summary>The box, last in the over batch: nothing while it is not up.</summary>
    private static void DrawCompass(VertexBatch over)
    {
        if (!_compass.Up || !CompassPlace(out float x0, out float y0, out float x1, out float y1) || !CompassFaces()) return;
        _compass.Wind = SquareCompass.WindOf(_compass.Heading, _compass.Wind);
        float halo = over.Outline;
        over.Outline = 0f;   // on plain ground the letters need none
        DrawCompassBox(over, _compass.Letter!, _compass.North!, _compass.Word!, x0, y0, x1, y1, _cx.Layout.S, _compass.Heading, _compass.Wind);
        over.Outline = halo;
    }

    internal static void DrawCompassBox(VertexBatch b, GlyphAtlas letter, GlyphAtlas north, GlyphAtlas word, float x0, float y0, float x1, float y1,
                                        float s, float heading, int wind)
    {
        x0 = MathF.Round(x0); y0 = MathF.Round(y0); x1 = MathF.Round(x1); y1 = MathF.Round(y1);
        float line = MathF.Max(1f, MathF.Round(CompassLine * s)), corner = MathF.Round(CompassCorner * s);
        Rounded(b, x0, y0, x1, y1, corner, CompassRim);
        Rounded(b, x0 + line, y0 + line, x1 - line, y1 - line, MathF.Max(0f, corner - line), CompassFill);
        float cx = (x0 + x1) / 2f, cy = (y0 + y1) / 2f;
        float ringW = MathF.Max(1f, (x1 - x0) / 2f - CompassInsetX * s), ringH = MathF.Max(1f, (y1 - y0) / 2f - CompassInsetY * s);
        var dot = C(CompassDots);
        for (int i = 0; i < SquareCompass.Marks; i++)
        {
            SquareCompass.Mark(i, heading, ringW, ringH, out float x, out float y);
            if ((i & 1) != 0) b.Disc(cx + x, cy + y, CompassDot * s, CompassDotSides, dot.r, dot.g, dot.b, dot.a);
            else if (i == 0) Capitals(b, north, SquareCompass.Winds[0], cx + x, cy + y, CompassHi);
            else Capitals(b, letter, SquareCompass.Winds[i], cx + x, cy + y, CompassInk);
        }
        Capitals(b, word, SquareCompass.Winds[wind & (SquareCompass.Marks - 1)], cx, cy, CompassHi);
        var hi = C(CompassHi);
        float mark = CompassMarkW * s, top = y0 + line / 2f;
        b.Tri(cx - mark, top, cx + mark, top, cx, top + CompassMarkH * s, hi.r, hi.g, hi.b, hi.a);
    }

    /// <summary><paramref name="text"/>, all capitals, with their middle on the point.</summary>
    private static void Capitals(VertexBatch b, GlyphAtlas face, string text, float cx, float cy, uint rgb)
    {
        float caps = face.TryGet('N', out Glyph n) && n.YOff < 0 ? -n.YOff : face.Ascent * CapsOfAscent;
        UiText.Draw(b, face, text, cx - UiText.Measure(face, text) / 2f, cy + caps / 2f, rgb, float.PositiveInfinity);
    }

    /// <summary>A filled rect with round corners.</summary>
    private static void Rounded(VertexBatch b, float x0, float y0, float x1, float y1, float r, uint rgb)
    {
        r = MathF.Min(r, MathF.Min(x1 - x0, y1 - y0) / 2f);
        if (r < 1f) { Fill(b, x0, y0, x1, y1, rgb); return; }
        Fill(b, x0 + r, y0, x1 - r, y1, rgb);
        Fill(b, x0, y0 + r, x0 + r, y1 - r, rgb);
        Fill(b, x1 - r, y0 + r, x1, y1 - r, rgb);
        var c = C(rgb);
        for (int k = 0; k < 4; k++)
            b.Disc((k & 1) == 0 ? x0 + r : x1 - r, k < 2 ? y0 + r : y1 - r, r, CompassCornerSides, c.r, c.g, c.b, c.a);
    }
}
