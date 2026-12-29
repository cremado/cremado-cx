using System;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>The CX quickbar's geometry, engine-free: a grip at the left, then <see cref="Strips"/> runs of
/// <see cref="Slots"/> buttons, one per set shown, stacked (the bottom the plain set, then Shift, then Ctrl) or side by
/// side (plain, Shift, Ctrl from the left), and under them the rows of CX's own sets: CapsLock's under the middle
/// (<see cref="Caps"/>), Alt's under the plain set (<see cref="Alt"/>), Ctrl+Shift's under the Ctrl set (<see cref="CtrlShift"/>).
/// <see cref="Vertical"/> turns it: the grip on top, runs down, and those rows as columns at its right. Screen px, y down; <see cref="X"/>/<see cref="Y"/> is the top-left corner.</summary>
internal sealed partial class QuickbarLayout
{
    /// <summary>Buttons per set and the engine's three sets (plain, Shift, Ctrl).</summary>
    public const int Slots = 12, Sets = 3;
    /// <summary>CX's own sets after the engine's three, CapsLock's, Alt's and Ctrl+Shift's; and how many that makes.</summary>
    public const int CapsSet = Sets, AltSet = Sets + 1, CtrlShiftSet = Sets + 2, AllSets = Sets + 3;
    /// <summary>Design px: a button, the default gap between two, between two side-by-side sets, the frame, the grip's width.</summary>
    public const float CellPx = 36f, GapPx = 2f, StripGapPx = 8f, PadPx = 3f, GripPx = 10f;
    /// <summary>Design px between the bar and what stands over its last button (<see cref="OverCell"/>).</summary>
    public const float OverPx = 1.5f;
    /// <summary>Scale at a Size of 1: the design px above read small beside the game's own HUD.</summary>
    public const float BaseScale = 1.25f;

    public float X, Y, W, H, S = BaseScale;
    public int Strips { get; private set; } = 1;
    public bool SideBySide { get; private set; }
    public bool Vertical { get; private set; }
    /// <summary>Design px of the grip as laid out: <see cref="GripPx"/>, or 0 while the position is locked.</summary>
    public float Grip { get; private set; } = GripPx;
    /// <summary>Design px between two buttons across and between two rows, and a button's design width.</summary>
    public float GapX { get; private set; } = GapPx;
    public float GapY { get; private set; } = GapPx;
    public float CellWPx { get; private set; } = CellPx;

    /// <summary>The CapsLock set's row hangs under the bar, centred on its slots, the Alt set's under the plain set's, the Ctrl+Shift
    /// set's under the Ctrl set's. <see cref="W"/> and <see cref="H"/> stay the bar's own; <see cref="FullW"/> and <see cref="FullH"/> count the rows.</summary>
    public bool Caps { get; private set; }
    public bool Alt { get; private set; }
    public bool CtrlShift { get; private set; }

    public float Cell => CellPx * S;
    public float CellW => CellWPx * S;
    /// <summary>The rows hang beside each other, under sets side by side; under one run of twelve, one below the other.</summary>
    public bool RowsBeside => SideBySide && Strips > 1;
    /// <summary>The rows there are, and how many of them hang one below the other: under two sets a third has no place beside the others.</summary>
    private int Rows => (Caps ? 1 : 0) + (Alt ? 1 : 0) + (CtrlShift ? 1 : 0);
    private int RowsDown => !RowsBeside ? Rows : Rows == 3 && Strips == 2 ? 2 : Math.Min(Rows, 1);
    /// <summary>The bar's height with the rows, for each one below another one cell more and the frame's inset; and its width
    /// with them, which only a vertical bar's add to.</summary>
    public float FullH => Vertical ? H : H + RowsDown * (CellPx + PadPx) * S;
    public float FullW => Vertical ? W + RowsDown * (CellWPx + PadPx) * S : W;
    /// <summary>Strips drawn: the sets shown, then the CapsLock set's, the Alt set's and the Ctrl+Shift set's.</summary>
    public int AllStrips => Strips + Rows;
    /// <summary>Slots drawn: every strip's twelve.</summary>
    public int Count => AllStrips * Slots;

    internal RustQuickbarLayoutState ToRust() => new()
    {
        X = X, Y = Y, W = W, H = H, S = S, Grip = Grip, GapX = GapX, GapY = GapY, CellW = CellWPx,
        Strips = Strips, SideBySide = SideBySide ? (byte)1 : (byte)0, Vertical = Vertical ? (byte)1 : (byte)0,
        Extra = (byte)((Caps ? 1 : 0) | (Alt ? 2 : 0) | (CtrlShift ? 4 : 0)),
    };

    /// <summary>Size the bar for Size <paramref name="s"/>, <paramref name="strips"/> sets shown (clamped 1..3), their
    /// arrangement, whether it has a grip (none while locked), spacing, cell width ratio, optional viewport caps, which count the
    /// rows, orientation, and which rows of CX's own sets hang on it.</summary>
    public void Layout(float s, int strips, bool sideBySide, bool grip = true, float gapX = GapPx, float gapY = GapPx,
                       float maxW = 0f, float maxH = 0f, float cellWidth = 1f, bool vertical = false, bool caps = false, bool alt = false,
                       bool ctrlShift = false)
    {
        Caps = caps; Alt = alt; CtrlShift = ctrlShift;
        RustQuickbarLayoutState st = ToRust();
        RustHost.QuickbarLayoutCompute(ref st, s, strips, sideBySide, grip, gapX, gapY, cellWidth, maxW, maxH, vertical);
        W = st.W; H = st.H; S = st.S; Grip = st.Grip; GapX = st.GapX; GapY = st.GapY; CellWPx = st.CellW;
        Strips = st.Strips; SideBySide = st.SideBySide != 0; Vertical = st.Vertical != 0;
    }

    /// <summary>The set strip <paramref name="k"/> shows while <paramref name="held"/> is the modifier set held: each strip
    /// its fixed set, except that the plain strip shows a held set no strip shows, as vanilla's one row does. CX's own sets
    /// have a strip each, so holding one changes no other.</summary>
    public int SetOfStrip(int k, int held) => k >= Strips ? RowSet(k) : RustHost.QuickbarSetOfStrip(k, Strips, SideBySide, EngineSet(held));

    /// <summary>The set of strip <paramref name="k"/> past the bar's own: CapsLock's, Alt's, then Ctrl+Shift's.</summary>
    private int RowSet(int k)
    {
        int left = k - Strips;
        if (Caps && left-- == 0) return CapsSet;
        return Alt && left == 0 ? AltSet : CtrlShiftSet;
    }

    /// <summary>The strip that shows <paramref name="set"/>, one of CX's own that is shown.</summary>
    public int StripOf(int set) => Strips + (set > CapsSet && Caps ? 1 : 0) + (set > AltSet && Alt ? 1 : 0);

    /// <summary>The held set as the bar's own strips see it: CX's own are none of theirs.</summary>
    internal static int EngineSet(int held) => held < Sets ? held : 0;

    /// <summary>Engine button index of set <paramref name="set"/>, column <paramref name="col"/>.</summary>
    public static int Button(int set, int col) => set * Slots + col;

    /// <summary>Button <paramref name="b"/> as a line of text names it: the game's by its number, 1 to 36, one of CX's own by its set and 1 to 12.</summary>
    public static string Called(int b) => (b / Slots) switch
    {
        CapsSet => $"CapsLock set slot {b % Slots + 1}",
        AltSet => $"Alt bar slot {b % Slots + 1}",
        CtrlShiftSet => $"Ctrl+Shift bar slot {b % Slots + 1}",
        _ => $"quickbar slot {b + 1}",
    };

    /// <summary>The button drawn in slot <paramref name="i"/> (0..<see cref="Count"/>-1).</summary>
    public int ButtonOf(int i, int held) => i >= Strips * Slots ? Button(RowSet(i / Slots), i % Slots)
                                                               : RustHost.QuickbarButtonOf(i, Strips, SideBySide, EngineSet(held));

    public void SlotRect(int i, out float x0, out float y0, out float x1, out float y1)
        => RustHost.QuickbarSlotRect(ToRust(), i, out x0, out y0, out x1, out y1);

    /// <summary>The button (0..35, the CapsLock set's 36..47, the Alt set's 48..59, the Ctrl+Shift set's 60..71) nearest the point, or -1 off the bar: a drop on
    /// the frame, a gap (split at its middle) or the grip still lands on a button, as the stock bar's background takes it, rather
    /// than on the ground.</summary>
    public int SlotAt(float px, float py, int held) => RustHost.QuickbarSlotAt(ToRust(), px, py, EngineSet(held));

    /// <summary>The frame of the row of <paramref name="set"/>, one of CX's own: its cells and the inset round them, from the edge of
    /// the bar it hangs on.</summary>
    public void RowRect(int set, out float x0, out float y0, out float x1, out float y1)
        => RustHost.QuickbarExtraRect(ToRust(), set, out x0, out y0, out x1, out y1);

    /// <summary>All that hangs on the bar, one rect: the rows lie side by side or one below the other with nothing between
    /// them. False without a row.</summary>
    public bool RowsRect(out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = x1 = y1 = 0f;
        for (int k = Strips; k < AllStrips; k++)
        {
            RowRect(RowSet(k), out float rx0, out float ry0, out float rx1, out float ry1);
            (x0, y0, x1, y1) = k == Strips ? (rx0, ry0, rx1, ry1) : (MathF.Min(x0, rx0), MathF.Min(y0, ry0), MathF.Max(x1, rx1), MathF.Max(y1, ry1));
        }
        return Rows > 0;
    }

    /// <summary>The place under the bar's last button, beside the rows: that button's width, a row's height. False when they leave
    /// none free there: under one run of twelve, or two under two; where the Ctrl+Shift set's is; and beside a vertical bar.</summary>
    public bool CornerCell(out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = x1 = y1 = 0f;
        if (Vertical || Rows == 0 || !RowsBeside || CtrlShift || Caps && Alt && Strips == 2) return false;
        SlotRect(Strips * Slots - 1, out x0, out _, out x1, out _);
        SlotRect(Strips * Slots, out _, out y0, out _, out y1);
        return true;
    }

    /// <summary>The place over the bar's last button, as big as that is, for what stood under it until the Ctrl+Shift set's row took that place.
    /// False while the row is not there, and where the screen ends first.</summary>
    public bool OverCell(out float x0, out float y0, out float x1, out float y1)
    {
        x0 = y0 = x1 = y1 = 0f;
        if (Vertical || !CtrlShift || !RowsBeside) return false;
        SlotRect(Strips * Slots - 1, out x0, out _, out x1, out _);
        y1 = Y - OverPx * S;
        y0 = y1 - Cell;
        return y0 >= 0f;
    }

    public bool Contains(float px, float py) => RustHost.QuickbarContains(ToRust(), px, py);

    /// <summary>The move grip: the strip left of the first column.</summary>
    public bool GripAt(float px, float py) => RustHost.QuickbarGripAt(ToRust(), px, py);
}

/// <summary>The bar's key bindings, one chord per button: a set's row is twelve space-separated chords
/// (<c>F1</c>, <c>Shift+F1</c>, <c>Ctrl+Alt+q</c>, <c>Caps+F1</c>, <c>Keypad_1</c>: <c>_</c> for a space in an SDL key name),
/// <c>-</c> for none. Engine-free: the key-name lookup is passed in.</summary>
internal sealed class QuickbarKeys
{
    /// <summary>Modifier bits of a chord. <see cref="Caps"/>: CapsLock held, not capitals on.</summary>
    public const int Ctrl = 1, Shift = 2, Alt = 4, Caps = 8;
    private const int Buttons = QuickbarLayout.Slots * QuickbarLayout.AllSets;

    private readonly int[] _key = new int[Buttons], _mods = new int[Buttons];
    private readonly string[] _name = new string[Buttons], _label = new string[Buttons];

    public QuickbarKeys() { Array.Fill(_name, ""); Array.Fill(_label, ""); }

    /// <summary>Bind set <paramref name="set"/>'s twelve buttons from <paramref name="text"/>; returns the chords refused
    /// (an unknown key name, a modifier with no key). A refused or missing chord leaves its button unbound.</summary>
    public int Parse(int set, string text, Func<string, int> keyOf)
    {
        string[] tok = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int bad = 0;
        for (int col = 0; col < QuickbarLayout.Slots; col++)
        {
            int b = QuickbarLayout.Button(set, col);
            Clear(b);
            if (col >= tok.Length || tok[col] == "-") continue;
            if (!Chord(tok[col], keyOf, out int key, out int mods, out string name)) { bad++; continue; }
            Set(b, key, mods, name);
        }
        return bad;
    }

    /// <summary>Whether a set's row <paramref name="text"/> binds key <paramref name="code"/> in any chord, whatever its
    /// modifiers.</summary>
    public static bool Holds(string text, int code, Func<string, int> keyOf)
    {
        foreach (string tok in (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (tok != "-" && Chord(tok, keyOf, out int key, out _, out _) && key == code) return true;
        return false;
    }

    /// <summary>Bind button <paramref name="b"/> to the chord, taking it off any other button that had it.</summary>
    public void Bind(int b, int key, int mods, string name)
    {
        for (int o = Match(key, mods); o >= 0; o = Match(key, mods)) Clear(o);
        Set(b, key, mods, name);
    }

    public void Clear(int b) { _key[b] = 0; _mods[b] = 0; _name[b] = ""; _label[b] = ""; }

    /// <summary>Set <paramref name="set"/>'s twelve chords as <see cref="Parse"/> reads them back.</summary>
    public string Row(int set)
    {
        var parts = new string[QuickbarLayout.Slots];
        for (int col = 0; col < parts.Length; col++)
        {
            int b = QuickbarLayout.Button(set, col);
            parts[col] = _key[b] == 0 ? "-"
                : ((_mods[b] & Caps) != 0 ? "Caps+" : "") + ((_mods[b] & Ctrl) != 0 ? "Ctrl+" : "") + ((_mods[b] & Shift) != 0 ? "Shift+" : "") + ((_mods[b] & Alt) != 0 ? "Alt+" : "") + (_name[b] == "-" ? "Minus" : _name[b].Replace(' ', '_'));
        }
        return string.Join(' ', parts);
    }

    private void Set(int b, int key, int mods, string name)
    {
        _key[b] = key; _mods[b] = mods; _name[b] = name;
        _label[b] = (mods == 0 ? "" : ((mods & Caps) != 0 ? "CL" : "") + ((mods & Ctrl) != 0 ? "C" : "") + ((mods & Shift) != 0 ? "S" : "") + ((mods & Alt) != 0 ? "A" : "") + "-")
                    + name.Replace("Keypad ", "KP").ToUpperInvariant();
    }

    /// <summary>A chord token: <c>Ctrl+</c>/<c>Shift+</c>/<c>Alt+</c>/<c>Caps+</c> prefixes, then the key name (so <c>Keypad_+</c>
    /// keeps its plus), <c>_</c> for a space and <c>Minus</c> for the <c>-</c> key, which alone means "none".</summary>
    private static bool Chord(string tok, Func<string, int> keyOf, out int key, out int mods, out string name)
    {
        key = 0; mods = 0;
        for (bool more = true; more;)
        {
            more = false;
            foreach ((string p, int m) in Prefixes)
                if (tok.Length > p.Length && tok.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { mods |= m; tok = tok[p.Length..]; more = true; }
        }
        name = tok == "Minus" ? "-" : tok.Replace('_', ' ');
        if (name.Length == 0 || name.EndsWith('+') && name.Length > 1 && name[^2] != ' ') return false;
        key = keyOf(name);
        return key != 0;
    }

    private static readonly (string, int)[] Prefixes = { ("ctrl+", Ctrl), ("control+", Ctrl), ("shift+", Shift), ("alt+", Alt), ("caps+", Caps), ("capslock+", Caps) };

    /// <summary>The button bound to exactly this chord, or -1.</summary>
    public int Match(int key, int mods)
    {
        for (int b = 0; b < Buttons; b++) if (_key[b] == key && _mods[b] == mods && key != 0) return b;
        return -1;
    }

    /// <summary>Is <paramref name="key"/> bound with Alt held, alone or with others.</summary>
    public bool WithAlt(int key)
    {
        for (int b = 0; b < Buttons; b++) if (_key[b] == key && (_mods[b] & Alt) != 0) return true;
        return false;
    }

    /// <summary>Is <paramref name="key"/> the key of any binding, whatever its modifiers.</summary>
    public bool Wants(int key)
    {
        for (int b = 0; b < Buttons; b++) if (_key[b] == key && key != 0) return true;
        return false;
    }

    /// <summary>The short corner label of button <paramref name="b"/>'s chord ("" unbound).</summary>
    public string Label(int b) => (uint)b < Buttons ? _label[b] : "";
}
