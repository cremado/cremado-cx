using System;
using CX.Framework;
using CX.Ui;

namespace CX.Services.Quickbar;

// Slot colour groups on the CX bar: every three buttons of a set framed in one of four colours, the same four in
// every set, so a key is found by where it sits; a black break in each gap between two sets shown at once; and the
// sets the keys do not fire now dimmed (Shift's, Ctrl's, CapsLock's, Alt's and Ctrl+Caps's until that key is held). All off by default;
// off draws nothing.
public sealed unsafe partial class QuickbarService
{
    /// <summary>Buttons one colour group spans.</summary>
    internal const int GroupSlots = 3;
    /// <summary>The break's colour, RGBA.</summary>
    private const uint SetBreakRgba = 0x080808ffu;  // not-an-offset: a colour
    /// <summary>Design px, x the bar's scale: a frame's inset from its slot's edge and its line; a break's inset from
    /// the slots either side of it.</summary>
    private const float GroupInsetPx = 1f, GroupLinePx = 1.75f, BreakInsetPx = 1.25f;

    /// <summary>The colour group (0..3) of drawn slot <paramref name="i"/>: its column in its set, in threes.</summary>
    internal static int GroupOf(int i) => i % QuickbarLayout.Slots / GroupSlots;

    /// <summary>The group frame inside slot rect (x0, y0)-(x1, y1) at scale <paramref name="s"/>: its outer rect
    /// (a, b)-(c, d) and line <paramref name="t"/>, whole px. False when the slot is too small to hold it.</summary>
    internal static bool GroupFrame(float x0, float y0, float x1, float y1, float s,
                                    out float a, out float b, out float c, out float d, out float t)
    {
        float inset = MathF.Round(GroupInsetPx * s);
        t = MathF.Max(2f, MathF.Round(GroupLinePx * s));
        a = MathF.Round(x0) + inset; b = MathF.Round(y0) + inset;
        c = MathF.Round(x1) - inset; d = MathF.Round(y1) - inset;
        return c - a > 3f * t && d - b > 3f * t;
    }

    /// <summary>Slot <paramref name="i"/>'s group frame, first in its share of the over batch: above the icons, under
    /// the slot's outline, badge, count, label and hover wash. Nothing when <paramref name="on"/> is false.</summary>
    internal static void DrawGroupFrame(VertexBatch over, bool on, int i, float x0, float y0, float x1, float y1, float s)
    {
        if (!on || !GroupFrame(x0, y0, x1, y1, s, out float a, out float b, out float c, out float d, out float t)) return;
        uint rgba = QuickbarKnobs.GroupCols[GroupOf(i)].V;
        FillRgba(over, a, b, c, b + t, rgba);
        FillRgba(over, a, d - t, c, d, rgba);
        FillRgba(over, a, b + t, a + t, d - t, rgba);
        FillRgba(over, c - t, b + t, c, d - t, rgba);
    }

    /// <summary>A rect's corners with x and y changed about when the bar is a vertical one: what is worked out below for sets one after
    /// another from left to right then holds for sets from the top down, and back.</summary>
    private static void Turn(QuickbarLayout l, ref float x0, ref float y0, ref float x1, ref float y1)
    {
        if (l.Vertical) (x0, y0, x1, y1) = (y0, x0, y1, x1);
    }

    /// <summary>Slot <paramref name="i"/>'s rect, x along the bar and y across it.</summary>
    private static void SlotAlong(QuickbarLayout l, int i, out float x0, out float y0, out float x1, out float y1)
    {
        l.SlotRect(i, out x0, out y0, out x1, out y1);
        Turn(l, ref x0, ref y0, ref x1, ref y1);
    }

    /// <summary>The frame of the row of one of CX's own sets, x along the bar and y across it.</summary>
    private static void RowAlong(QuickbarLayout l, int set, out float x0, out float y0, out float x1, out float y1)
    {
        l.RowRect(set, out x0, out y0, out x1, out y1);
        Turn(l, ref x0, ref y0, ref x1, ref y1);
    }

    /// <summary>The bar's own two edges along its length: top and bottom, or a vertical one's left and right.</summary>
    private static (float Near, float Far) Edges(QuickbarLayout l) => l.Vertical ? (l.X, l.X + l.W) : (l.Y, l.Y + l.H);

    /// <summary>The break between strip <paramref name="k"/> and the next, whole px, at least 2 thick. Side by side:
    /// the gap between the two strips, the bar's full height. Stacked: the gap between the two rows, across the slots.</summary>
    internal static void SetBreakRect(QuickbarLayout l, int k, out float x0, out float y0, out float x1, out float y1)
    {
        const int n = QuickbarLayout.Slots;
        SlotAlong(l, k * n, out float fx0, out float fy0, out _, out float fy1);
        SlotAlong(l, k * n + n - 1, out _, out _, out float lx1, out _);
        SlotAlong(l, (k + 1) * n, out float nx0, out float ny0, out _, out float ny1);
        if (l.SideBySide)
        {
            float inset = BreakInsetPx * l.S;
            (float near, float far) = Edges(l);
            x0 = MathF.Round(lx1 + inset); x1 = MathF.Round(nx0 - inset);
            y0 = MathF.Round(near); y1 = MathF.Round(far);
            if (x1 - x0 < 2f) { float m = MathF.Round((lx1 + nx0) / 2f); x0 = m - 1f; x1 = m + 1f; }
        }
        else
        {
            x0 = MathF.Round(fx0); x1 = MathF.Round(lx1);
            float top = fy1 <= ny0 ? fy1 : ny1, bottom = fy1 <= ny0 ? ny0 : fy0;
            y0 = MathF.Round(top); y1 = MathF.Round(bottom);
            if (y1 - y0 < 2f) { float m = MathF.Round((top + bottom) / 2f); y0 = m - 1f; y1 = m + 1f; }
        }
        Turn(l, ref x0, ref y0, ref x1, ref y1);
    }

    /// <summary>A black break in every gap between two sets shown at once, into the under batch: over the bar's frame
    /// art, under everything a slot draws. Nothing when <paramref name="on"/> is false or one set shows.</summary>
    internal static void DrawSetBreaks(VertexBatch under, bool on, QuickbarLayout l)
    {
        if (!on) return;
        for (int k = 0; k + 1 < l.Strips; k++)
        {
            SetBreakRect(l, k, out float x0, out float y0, out float x1, out float y1);
            FillRgba(under, x0, y0, x1, y1, SetBreakRgba);
        }
        Span<RowBreak> breaks = stackalloc RowBreak[MostRowBreaks];
        foreach (RowBreak b in breaks[..RowBreaksOf(l, breaks)])
        {
            (float x0, float y0, float x1, float y1) = (b.From, b.Near, b.To, b.Far);
            Turn(l, ref x0, ref y0, ref x1, ref y1);
            FillRgba(under, x0, y0, x1, y1, SetBreakRgba);
        }
    }

    /// <summary>A break by a row of CX's own sets, whole px, along the bar and across it.</summary>
    private readonly record struct RowBreak(float From, float Near, float To, float Far);

    /// <summary>More than there ever are: two by each of three rows, and a band over each.</summary>
    private const int MostRowBreaks = 9;

    /// <summary>The breaks of the rows of CX's own sets. Under sets side by side the breaks above go on down, one for two rows that hang beside
    /// each other, one along each edge of a row where nothing does, none at an end of the bar's own; and a band parts a row that has no
    /// place beside the others from what is above it, as it does every row under one run of twelve.</summary>
    internal static int RowBreaks(QuickbarLayout l)
    {
        Span<RowBreak> breaks = stackalloc RowBreak[MostRowBreaks];
        return RowBreaksOf(l, breaks);
    }

    /// <summary>Break <paramref name="k"/> of <see cref="RowBreaks"/>.</summary>
    internal static void RowBreakRect(QuickbarLayout l, int k, out float x0, out float y0, out float x1, out float y1)
    {
        Span<RowBreak> breaks = stackalloc RowBreak[MostRowBreaks];
        RowBreaksOf(l, breaks);
        (x0, y0, x1, y1) = (breaks[k].From, breaks[k].Near, breaks[k].To, breaks[k].Far);
        Turn(l, ref x0, ref y0, ref x1, ref y1);
    }

    /// <summary>The breaks from the bar's start on, line by line: from a row's own frame, or the last slot of the row beside it, to the inset a
    /// break keeps from a slot; or the band over a row, across its slots. Returns how many.</summary>
    private static int RowBreaksOf(QuickbarLayout l, Span<RowBreak> breaks)
    {
        const int n = QuickbarLayout.Slots;
        int rows = l.AllStrips - l.Strips, count = 0;
        if (rows == 0) return 0;
        Span<(float First, float Last, float Top, int Strip)> at = stackalloc (float, float, float, int)[QuickbarLayout.AllSets - QuickbarLayout.Sets];
        for (int k = 0; k < rows; k++)
        {
            int strip = l.Strips + k;
            SlotAlong(l, strip * n, out float first, out float top, out _, out _);
            SlotAlong(l, strip * n + n - 1, out _, out _, out float last, out _);
            int to = k;   // in the order they hang: line by line, along the bar
            for (; to > 0 && (at[to - 1].Top > top + 0.5f || MathF.Abs(at[to - 1].Top - top) <= 0.5f && at[to - 1].First > first); to--) at[to] = at[to - 1];
            at[to] = (first, last, top, strip);
        }
        SlotAlong(l, 0, out float start, out _, out _, out _);
        SlotAlong(l, l.Strips * n - 1, out _, out _, out float end, out _);
        float inset = BreakInsetPx * l.S, pad = QuickbarLayout.PadPx * l.S, near = (QuickbarLayout.StripGapPx + 0.5f) * l.S;
        for (int k = 0; k < rows; k++)
        {
            (float first, float last, float top, int strip) = at[k];
            if (!l.RowsBeside || top > at[0].Top + 0.5f)
            {
                float edge = MathF.Round(top);
                breaks[count++] = new RowBreak(MathF.Round(first), MathF.Min(edge - 2f, MathF.Round(top - pad)), MathF.Round(last), edge);
            }
            if (!l.RowsBeside) continue;
            RowAlong(l, l.SetOfStrip(strip, 0), out _, out float y0, out _, out float y1);
            (y0, y1) = (MathF.Round(y0), MathF.Round(y1));
            bool OnLine(int o, Span<(float First, float Last, float Top, int Strip)> all) => o >= 0 && o < rows && MathF.Abs(all[o].Top - top) <= 0.5f;
            bool joined = OnLine(k - 1, at) && first - at[k - 1].Last <= near, joins = OnLine(k + 1, at) && at[k + 1].First - last <= near;
            if (joined || first > start + 0.5f)
            {
                float x0 = MathF.Round(joined ? at[k - 1].Last + inset : first - pad);
                breaks[count++] = new RowBreak(x0, y0, MathF.Max(x0 + 1f, MathF.Round(first - inset)), y1);
            }
            if (!joins && last < end - 0.5f)
            {
                float x1 = MathF.Round(last + pad);
                breaks[count++] = new RowBreak(MathF.Min(x1 - 1f, MathF.Round(last + inset)), y0, x1, y1);
            }
        }
        return count;
    }

    /// <summary>Strip <paramref name="k"/> shows the set <paramref name="held"/> fires: the one its keys reach now. <paramref name="loose"/>
    /// is the loose bar it is on, -1 for the combined one.</summary>
    internal static bool StripInUse(QuickbarLayout l, int k, int held, int loose = -1) => l.SetOfStrip(k, loose < 0 ? held : LooseSet(loose, held)) == held;

    /// <summary>The set the highlight follows: the held one, or the plain set while a text box takes the typing, so a
    /// Shift for a capital letter in chat does not move it.</summary>
    internal static int HeldForDim(int held, bool typing) => typing ? 0 : held;

    /// <summary>A text box takes the typing: a CX window owns the keyboard (its chat), the engine is in keyboard mode
    /// (its own edit boxes), or a server NUI edit field has the focus.</summary>
    private static bool Typing() => UiHost.AnyKeyboardOwner || RustHost.UiKeyboardModeActive() || RustHost.UiNuiEditFocused();

    /// <summary>Strip <paramref name="k"/>'s area, whole px: its slots and a frame inset round them; side by side, the
    /// bar's height less 1 px at each edge; one of CX's own sets, its row down to 1 px off the edge.</summary>
    internal static void StripRect(QuickbarLayout l, int k, out float x0, out float y0, out float x1, out float y1)
    {
        const int n = QuickbarLayout.Slots;
        SlotAlong(l, k * n, out float fx0, out float fy0, out _, out float fy1);
        SlotAlong(l, k * n + n - 1, out _, out _, out float lx1, out _);
        float inset = MathF.Round(GroupInsetPx * l.S);
        x0 = MathF.Round(fx0) - inset; x1 = MathF.Round(lx1) + inset;
        if (k >= l.Strips) { RowAlong(l, l.SetOfStrip(k, 0), out _, out y0, out _, out y1); y0 = MathF.Round(y0); y1 = MathF.Round(y1) - 1f; }
        else if (l.SideBySide) { (float near, float far) = Edges(l); y0 = MathF.Round(near) + 1f; y1 = MathF.Round(far) - 1f; }
        else { y0 = MathF.Round(fy0) - inset; y1 = MathF.Round(fy1) + inset; }
        Turn(l, ref x0, ref y0, ref x1, ref y1);
    }

    /// <summary>A black wash of <paramref name="alpha"/> over every set the keys do not fire now (<paramref name="held"/>:
    /// 0 none, 1 Shift, 2 Ctrl, 3 CapsLock, 4 Alt, 5 Ctrl and CapsLock), so the held sets dim until their key is held; last in the over batch, so icons
    /// and labels dim with it. Nothing when off or one set shows; <paramref name="loose"/> as for <see cref="StripInUse"/>.</summary>
    internal static void DrawHeldDim(VertexBatch over, bool on, QuickbarLayout l, int held, float alpha, int loose = -1)
    {
        if (!on || (loose < 0 ? l.AllStrips : _cx.LooseCount + _cx.Loose[0].AllStrips - 1) < 2) return;
        for (int k = 0; k < l.AllStrips; k++)
        {
            if (StripInUse(l, k, held, loose)) continue;
            StripRect(l, k, out float x0, out float y0, out float x1, out float y1);
            PanelChrome.Fill(over, x0, y0, x1, y1, 0u, alpha);
        }
    }
}
