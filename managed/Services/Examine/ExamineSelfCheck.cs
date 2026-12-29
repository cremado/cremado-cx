using CX.Framework;
using CX.Ui;

namespace CX.Services.Examine;

/// <summary>Off-device proof of the examine windows' text: what is shown is what the server sent, a selection copies
/// exactly that, and two items are marked where they differ. Oracle: strings written out by hand.</summary>
internal static class ExamineSelfCheck
{
    internal static void Run(ExtenderLog log)
    {
        var check = new Checker(log, "Examine.SelfCheck");
        var atlas = new GlyphAtlas { LineHeight = 20, Ascent = 15 };
        for (char c = ' '; c < 127; c++) atlas.SetTestGlyph(c, 10f);

        string token = "<c" + (char)255 + (char)1 + (char)1 + ">";
        const string body = "A blade.  Two spaces, and a red word.";
        ExamineDoc doc = Item("Long Sword +1", 7, [body.Replace("red", token + "red</c>", StringComparison.Ordinal), "", "Weight: 4.0 lbs"],
                              ["Damage Bonus: Fire 1d6", "Attack Bonus: +1"]);
        check.Expect(doc.AllText() == "Long Sword +1\n" + body + "\n\nWeight: 4.0 lbs\nDamage Bonus: Fire 1d6\nAttack Bonus: +1",
            "every line is there as sent, blank ones and double spaces too, without colour tokens");
        int red = doc.AllText().IndexOf("red", StringComparison.Ordinal);
        check.Expect(doc.Colours[red] >> 16 == 255 && doc.Colours[red + 3] == ExamineDoc.ThemeColour && doc.Colours[0] == ExamineDoc.ThemeColour,
            "a token colours its own text and nothing after it");
        check.Expect(doc.Text(red, red + 3) == "red" && doc.Text(5, 2) == "" && doc.Text(-4, 4) == "Long", "a range copies its runes, clamped");

        // Around a 40 x 40 picture, with an 8 px gap: lines that start above 44 are at 52, those under it have the whole 400.
        doc.Layout(atlas, atlas, 400f, 40f, 40f, 1f);
        bool inside = true, beside = true;
        foreach (ExamineDoc.Line l in doc.Lines)
        {
            inside &= l.X + (l.End - l.Start) * 10f <= 400f;
            if (l.Row <= 1) beside &= l.X == (l.Y < 44f ? 52f : 0f);
        }
        check.Expect(inside && beside && doc.Lines[1].Row == 1 && doc.Lines[2] is { Row: 1, X: 0f, Y: 44f },
            "the name and the first paragraph wrap around the picture, and every line ends inside the width");
        ExamineDoc.Line fire = LineOf(doc, "Damage Bonus:"), attack = LineOf(doc, "Attack Bonus:"), one = LineOf(doc, "+1");
        check.Expect(fire.X == 8f && attack.X == 8f && one.X == LineOf(doc, "Fire 1d6").X && one.Y == attack.Y && one.X == 8f + 130f + 12f,
            "a table has the names in one column and the values in the next");
        check.Expect(doc.Cards.Count == 2 && doc.Cards[0].Y >= 64f && doc.Cards[1].H == 2 * 26f && doc.ContentH == doc.Cards[1].Y + doc.Cards[1].H,
            "statistics and properties are a table each, under the picture");
        var edges = new List<float>();
        check.Expect(doc.IndexAt(atlas, atlas, 0f, -1f, edges) == 0 && doc.IndexAt(atlas, atlas, 999f, 9999f, edges) == doc.Runes.Count,
            "past the text is its start or its end");
        check.Expect(doc.IndexAt(atlas, atlas, attack.X + 21f, attack.Y + 1f, edges) == attack.Start + 2
                     && doc.IndexAt(atlas, atlas, one.X + 11f, one.Y + 1f, edges) == one.Start + 1, "a point picks the nearest gap in its column");
        check.Expect(doc.Text(attack.Start, one.End) == "Attack Bonus: +1", "a selection over both columns copies the line as sent");
        doc.Layout(atlas, atlas, 120f, 0f, 0f, 1f);
        check.Expect(LineOf(doc, "Damage Bonus:").End == 0, "a name wider than half the table runs into its value");
        check.Expect(doc.WordAt(red + 1) == (red, red + 3) && doc.RowRange(red) == (doc.Rows[1].Start, doc.Rows[1].End), "a double-click takes the word, a triple the line");

        ExamineDoc other = Item("Long Sword +3", 8, ["A better blade.", "Weight: 4.0 lbs"], ["Damage Bonus: Fire 2d6", "Attack Bonus: +3", "Keen"]);
        doc.CompareTo(other);
        other.CompareTo(doc);
        check.Expect(Note(doc, "Weight: 4.0 lbs") == "" && Note(doc, body) == "", "equal lines and the description carry no mark");
        check.Expect(Note(doc, "Attack Bonus: +1") == "-2" && Note(other, "Attack Bonus: +3") == "+2", "a number says by how much, mirrored on the two sides");
        check.Expect(Note(doc, "Damage Bonus: Fire 1d6") == "vs 2d6", "a line without one number shows what the other holds");
        check.Expect(Note(other, "Keen") == "only here", "a property only one has says so");
        doc.ClearMarks();
        check.Expect(!doc.Marked && Note(doc, "Attack Bonus: +1") == "", "closing the other window takes the marks off");
        check.Expect(ExamineDoc.Delta(new RustExamineMark { Delta = -15, Decimals = 1, Percent = 1 }) == "-1.5%", "a delta keeps its decimals and percent");

        ExamineDoc spell = new(RustHost.ExamineSpell, 0, "Bless", "", [], false), feat = new(RustHost.ExamineFeat, 0, "Bless", "", [], false);
        check.Expect(ExamineService.Subject(spell) != ExamineService.Subject(feat) && ExamineService.Subject(doc) != ExamineService.Subject(other),
            "a spell, a feat and each object are subjects of their own");
        check.Expect(ExamineService.Subject(Item("", GuiPanels.AnyTarget, [], ["Keen"])) != ExamineService.Subject(Item("", GuiPanels.AnyTarget, [], ["Haste"])),
            "two items the client was never sent are two subjects");

        // Every window is offered every press and wheel notch, wherever they are.
        var win = new ExamineWindow(0, static () => true);
        win.Show(doc, 1, 1);
        (win.Win.X, win.Win.Y, win.Win.W, win.Win.H) = (100f, 100f, 200f, 200f);
        bool outside = false, over = true;
        foreach (int button in stackalloc[] { 1, 2, 3 })
        {
            outside |= win.Down(button, 50f, 150f, 1, 0) || win.Down(button, 150f, 350f, 1, 0);
            if (button != 1) over &= win.Down(button, 150f, 150f, 1, 0);
        }
        check.Expect(!outside && !win.Wheel(1, 50f, 150f), "a press or a wheel notch outside the window is left to the world");
        check.Expect(over && win.Wheel(1, 150f, 150f), "one over the window is the window's");
        win.Close(sound: false);

        // An edge or a corner drags the window to another size. It keeps that size at any scale, on the screen and readable.
        UiHost.Alone(() =>
        {
            WindowSnap.Inject(null, (1920f, 1080f));
            try
            {
                var sized = new ExamineWindow(0, static () => true);
                int moves = 0, sizes = 0;
                sized.Placed = (_, resized) => { if (resized) sizes++; else moves++; };
                sized.Frame.Snap = false;
                sized.Show(doc, 1, 1);
                void Scale(float to) => sized.Fit(atlas, atlas, to, (0f, 0f), 1920f, 1080f);
                void Drag(float x, float y, float dx, float dy)
                {
                    _ = sized.Down(1, x, y, 1, 0);
                    _ = sized.Move(x + dx, y + dy);
                    _ = sized.Up(x + dx, y + dy, out _, out _);
                }
                Window r = sized.Win;
                Scale(2f);
                check.Expect((r.W, r.H) == (856f, 892f), $"a window is the stock panel's size until it is resized ({r.W} x {r.H})");
                (r.X, r.Y) = (100f, 60f);
                Drag(r.X + r.W - 4f, r.Y + r.H - 4f, 100f, -100f);
                check.Expect((r.X, r.Y, r.W, r.H) == (100f, 60f, 956f, 792f) && sized.Size == (478f, 396f) && (moves, sizes) == (0, 1),
                    $"the corner sizes both ways and says so once ({r.X},{r.Y} {r.W} x {r.H}, {sized.Size}, {moves}/{sizes})");
                Scale(2f);
                check.Expect((r.W, r.H) == (956f, 792f), "the next frame leaves the size alone");
                Scale(1f);
                check.Expect((r.X, r.Y, r.W, r.H) == (50f, 30f, 478f, 396f), $"half the scale is half the window ({r.X},{r.Y} {r.W} x {r.H})");
                Drag(r.X + 2f, r.Y + 200f, -500f, 0f);
                check.Expect((r.X, r.W) == (0f, 528f), $"the left edge stops at the screen's ({r.X}, {r.W})");
                Drag(r.X + r.W - 2f, r.Y + 200f, 5000f, 0f);
                check.Expect((r.X, r.W) == (0f, 1920f), $"and so does the right one ({r.X}, {r.W})");
                Drag(r.X + r.W - 2f, r.Y + r.H - 2f, -5000f, -5000f);
                var (minW, minH) = sized.Frame.MinSize!();
                check.Expect((r.W, r.H) == (minW, minH) && minW == 240f && minH > 100f, $"the smallest still shows a title and lines of text ({r.W} x {r.H})");
                int was = sizes;
                (float W, float H) kept = sized.Size;
                _ = sized.Down(1, r.X + r.W - 2f, r.Y + r.H * 0.5f, 1, 0);
                bool held = sized.Frame.Resizing;
                _ = sized.Up(r.X + r.W - 2f, r.Y + r.H * 0.5f, out _, out _);
                check.Expect(held && !sized.Frame.Active && sizes == was && sized.Size == kept, "a click on an edge is no resize");
                _ = sized.Down(1, r.X + r.W - 2f, r.Y + r.H * 0.5f, 1, 0);
                _ = sized.Move(r.X + r.W + 58f, r.Y + r.H * 0.5f);
                sized.PointerLost();
                check.Expect(!sized.Frame.Active && sizes == was + 1 && sized.Size == (kept.W + 60f, kept.H),
                    $"a resize the pointer leaves keeps the size it had reached ({sized.Size})");
                kept = sized.Size;
                Drag(r.X + 40f, r.Y + 12f, 30f, 30f);
                check.Expect(moves == 1 && (r.X, r.Y) == (30f, 60f) && sized.Size == kept && (r.W, r.H) == kept,
                    $"the title still moves the window and leaves its size ({r.X},{r.Y} {r.W} x {r.H})");
                was = moves;
                _ = sized.Down(1, r.X + 40f, r.Y + 12f, 1, 0);
                _ = sized.Up(r.X + 40f, r.Y + 12f, out _, out _);
                check.Expect(moves == was && !sized.Frame.Active, $"a click on the title saves nothing ({moves} of {was})");
                // The cross answers down to the last row of the title bar, and the text starts under it.
                float unit = sized.Frame.ZoneScale!(), bar = r.Y + sized.Frame.TitlePx * unit, cross = r.X + r.W - 10f * unit;
                bool Closes(float y)
                {
                    _ = sized.Down(1, cross, y, 1, 0);
                    _ = sized.Up(cross, y, out bool close, out _);
                    return close;
                }
                bool middle = Closes((r.Y + bar) * 0.5f), last = Closes(bar - 1f), under = Closes(bar + 1f);
                check.Expect(middle && last && !under && !sized.Frame.Active, $"the cross answers to the foot of the title bar ({middle}, {last}, {under})");
                // Nine presses of 2026-12-29, as shares of the window: each fell where the game's own panel has its Close button.
                sized.Size = (ExamineWindow.StockW, ExamineWindow.StockH);
                Scale(unit);
                bool ShutsAt(float acrossW, float downH)
                {
                    float x = r.X + r.W * acrossW, y = r.Y + r.H * downH;
                    _ = sized.Down(1, x, y, 1, 0);
                    _ = sized.Up(x, y, out bool close, out _);
                    return close;
                }
                int hits = 0;
                foreach ((float across, float down) in new[] { (0.609f, 0.906f), (0.583f, 0.947f), (0.821f, 0.953f), (0.827f, 0.909f), (0.906f, 0.941f),
                                                               (0.746f, 0.955f), (0.812f, 0.958f), (0.818f, 0.968f), (0.894f, 0.961f) })
                    if (ShutsAt(across, down)) hits++;
                check.Expect(hits == 9 && !ShutsAt(0.3f, 0.95f) && !ShutsAt(0.8f, 0.86f), $"the Close button at the foot answers where the game's own did ({hits} of 9)");
                _ = sized.Down(1, r.X + r.W - 3f * unit, r.Y + r.H - 3f * unit, 1, 0);
                check.Expect(sized.Frame.GrabEdges == (RustHost.FrameEdgeRight | RustHost.FrameEdgeBottom), "the corner beside it still resizes");
                sized.PointerLost();
                bool foot = ExamineKnobs.CloseButton.V;
                try
                {
                    ExamineKnobs.CloseButton.SetTransient(false);
                    check.Expect(!ShutsAt(0.8f, 0.95f), "with the button off its place is the window's");
                }
                finally { ExamineKnobs.CloseButton.SetTransient(foot); }
                sized.Close(sound: false);
            }
            finally { WindowSnap.EndInject(); }
        });

        // The server has the item panel disabled, and examines an item for the player itself.
        using (var engine = new FakeDisabledPanels())
            UiHost.Alone(() =>
            {
                var shown = new ExamineWindow(0, static () => true);
                engine.Disable(GuiPanel.ExamineItem);
                shown.Show(Item("Rope", 7, ["Fifty feet."], []), 1, 1);
                UiHost.SyncPanelBlocks();
                check.Expect(shown.Open && !shown.Win.PanelBlocked, "what the server sends over its own disable is shown");
                engine.Enable(GuiPanel.ExamineItem);
                shown.Show(Item("Rope", 7, ["Fifty feet."], []), 1, 2);
                engine.Disable(GuiPanel.ExamineItem);
                UiHost.SyncPanelBlocks();
                check.Expect(shown.Win.PanelBlocked, "a disable that comes after the text takes the window away");
                shown.Close(sound: false);
            });
        log.Info(check.Ok ? "Examine.SelfCheck: passed" : "Examine.SelfCheck: FAILED");
    }

    private static ExamineDoc Item(string name, uint oid, string[] text, string[] properties)
    {
        var rows = new List<ExamineDoc.Source>();
        foreach (string s in text) rows.Add(new(s, s.StartsWith("Weight", StringComparison.Ordinal) ? RustHost.ExamineStat : RustHost.ExamineBody, ""));
        foreach (string s in properties) rows.Add(new(s, RustHost.ExamineProperty, ""));
        return new ExamineDoc(RustHost.ExamineItem, oid, name, "", rows, false);
    }

    /// <summary>The laid-out line that reads exactly <paramref name="text"/>, or an empty one.</summary>
    private static ExamineDoc.Line LineOf(ExamineDoc d, string text) => d.Lines.Find(l => d.Text(l.Start, l.End) == text);

    private static string Note(ExamineDoc d, string line) => d.Rows.Find(r => r.Plain == line)?.Note ?? "(no such line)";
}
