using System;
using CX.Framework;
using CX.Services.Chat.Core;
using CX.Ui;

namespace CX.Services.Chat;

/// <summary>Where a chat window takes a left press and where the press goes through to the game: the rule
/// <see cref="ChatWindow.TakesPress(float, float)"/>, the press it gates, the window a press over two windows reaches,
/// and the same answer through the chatbox's surfaces, as the input pump and the cursor read them.</summary>
internal static class ChatPressSelfCheck
{
    /// <summary>A one-tab window of 400 x 300 at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private static ChatWindow Win(float x, float y) => new(x, y, 400f, 300f, new[] { new Tab("All", 0xffffffff) });

    /// <summary>Oracle, by hand at UI scale 1 for a one-tab window at 100,100: its top strip y 100-128, body y 103-397,
    /// gear y 106-128 (131-153 under a typing strip on top) and x 467-489 (457-479 in the native look), scrollbar x 492-500
    /// (482) down to one grip above the body's end, grip 486-500 by 386-400, typing strip y 372-400, a portrait at 110,300.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void Run(ExtenderLog log)
    {
        var check = new Checker(log, "ChatPress.SelfCheck");
        float scale = Metrics.Scale;
        bool stretch = ChatKnobs.StretchTop.V;
        Metrics.Scale = 1f;
        ChatKnobs.StretchTop.V = false;
        try { Rule(check); Tabbed(check); TwoWindows(check); NoteRows(check); }
        finally { Metrics.Scale = scale; ChatKnobs.StretchTop.V = stretch; }
        log.Info(check.Ok ? "ChatPress.SelfCheck: passed" : "ChatPress.SelfCheck: FAILED");
    }

    private static void Rule(Checker check)
    {
        var now = new DateTime(2026, 12, 3, 9, 54, 24, DateTimeKind.Utc);
        ChatWindow w = Win(100f, 100f);
        check.Expect(!w.TakesPress(300f, 250f, now) && !w.MouseDown(300f, 250f), "a press on the empty body is the game's");
        check.Expect(!w.MouseUp(300f, 110f), "...and so is its release, even over the top strip");
        check.Expect(w.TakesPress(300f, 110f, now) && w.MouseDown(300f, 110f) && w.MouseUp(300f, 250f),
            "the top strip takes a press, and its release wherever it lands");
        check.Expect(w.TakesPress(470f, 110f, now), "the gear in it takes a press");
        check.Expect(w.TakesPress(497f, 395f, now) && !w.TakesPress(480f, 395f, now), "the grip takes a press, the body beside it does not");
        check.Expect(!w.TakesPress(497f, 200f, now), "with nothing to scroll no scrollbar draws, so its gutter is the game's");
        w.ViewH = 272f; w.ContentH = 816f;
        check.Expect(w.TakesPress(497f, 200f, now) && w.MouseDown(497f, 200f) && w.MouseUp(497f, 200f),
            "an overflowing window's scrollbar track takes a press, and its release");
        check.Expect(!w.TakesPress(470f, 200f, now), "...and the body left of the track does not");
        w.ViewH = 0f; w.ContentH = 0f;

        w.PortraitHits = new[] { new PortraitHit(110f, 300f, 20f, 31f, 7u, "ana", Ts: now) };
        check.Expect(w.TakesPress(115f, 310f, now) && w.PortraitAt(115f, 310f, now, out PortraitHit hit) == 0 && hit.Speaker == "ana",
            "a portrait still showing takes a press");
        check.Expect(!w.TakesPress(115f, 310f, now.AddSeconds(67)), "...but not once it has faded out, 67 s on");
        w.Active.ScrollPx = 40f;
        check.Expect(w.TakesPress(115f, 310f, now.AddSeconds(67)), "...unless the window is scrolled back, where every line shows");
        w.Active.ScrollPx = 0f;
        w.PortraitHits = new[] { new PortraitHit(110f, 95f, 20f, 31f, 7u, "ana", Ts: now) };
        check.Expect(w.PortraitAt(115f, 101f, now, out _) == -1 && w.PortraitAt(115f, 105f, now, out _) == 0,
            "a portrait counts only inside the body, from y 103, where its draw is clipped");
        w.PortraitHits = new[] { new PortraitHit(110f, 300f, 60f, 20f, 7u, "ana", TipOnly: true, Ts: now) };
        check.Expect(!w.TakesPress(115f, 310f, now) && w.PortraitAt(115f, 310f, now, out _) == -1 && w.PortraitAt(115f, 310f, now, out _, tips: true) == 0,
            "a name in a line with no portrait is there to hover, never to press");
        w.PortraitHits = Array.Empty<PortraitHit>();

        // Fork: a note's row, 20 px high at y 200 and as wide as the text, clipped and faded as a portrait is.
        HeldLines held = Held("hidden");
        w.NoteHits = new[] { new NoteHit(106f, 200f, 370f, 20f, now, held) };
        check.Expect(w.NoteAt(300f, 210f, now) == held && w.NoteAt(300f, 225f, now) == null && !w.TakesPress(300f, 210f, now),
            "a note's row is there for the right button, and a left press on it is still the game's");
        check.Expect(w.NoteAt(300f, 210f, now.AddSeconds(67)) == null, "...but not once it has faded out");
        w.Active.ScrollPx = 40f;
        check.Expect(w.NoteAt(300f, 210f, now.AddSeconds(67)) == held, "...unless the window is scrolled back");
        w.Active.ScrollPx = 0f;
        w.ClickThrough = true;
        check.Expect(w.NoteAt(300f, 210f, now) == null, "...and never in a click-through window");
        w.ClickThrough = false;
        w.NoteHits = Array.Empty<NoteHit>();

        w.FooterVisible = true;
        check.Expect(w.TakesPress(300f, 385f, now) && !w.TakesPress(300f, 250f, now), "typing, the strip takes a press and the body above it does not");
        w.ChannelListOpen = true;
        check.Expect(w.TakesPress(300f, 250f, now), "with the channel list open the frame takes the press that closes it");
        w.ChannelListOpen = false;
        w.InputOnTop = true;
        check.Expect(w.TakesPress(475f, 140f, now) && !w.TakesPress(440f, 140f, now), "typing on top, the gear under the strip takes a press, the text beside it does not");
        w.InputOnTop = false; w.FooterVisible = false;

        w.Locked = true;
        check.Expect(!w.TakesPress(497f, 395f, now) && w.TakesPress(300f, 110f, now),
            "a locked window draws no grip, so its corner is the game's; its top strip still takes a press");
        w.Locked = false;
        w.ClickThrough = true;
        check.Expect(!w.TakesPress(300f, 110f, now) && !w.TakesPress(497f, 395f, now), "a click-through window takes no press anywhere");
    }

    /// <summary>Oracle: two tabs at 100,100 give a tab row at y 100-128, its gear at x 472-500, the body from y 128; with
    /// <c>chat.stretchtop</c> a 12 px bar comes over the row, which then ends at y 140.</summary>
    private static void Tabbed(Checker check)
    {
        var now = new DateTime(2026, 12, 3, 9, 54, 24, DateTimeKind.Utc);
        var w = new ChatWindow(100f, 100f, 400f, 300f, new[] { new Tab("All", 0xffffffff), new Tab("Talk", 0x001) });
        check.Expect(w.TakesPress(300f, 110f, now) && w.TakesPress(490f, 110f, now) && !w.TakesPress(300f, 135f, now),
            "the tab row takes a press, its gear too, the body under it does not");
        w.PortraitHits = new[] { new PortraitHit(110f, 110f, 20f, 31f, 7u, "ana", Ts: now) };
        check.Expect(w.PortraitAt(115f, 112f, now, out _) == -1 && w.PortraitAt(115f, 135f, now, out _) == 0,
            "a portrait counts only below the tab row's 128");
        w.PortraitHits = Array.Empty<PortraitHit>();
        ChatKnobs.StretchTop.V = true;
        check.Expect(w.TakesPress(300f, 105f, now) && w.TakesPress(300f, 135f, now) && !w.TakesPress(300f, 145f, now),
            "with the grab bar the bar and the row under it take a press, the body does not");
        ChatKnobs.StretchTop.V = false;
    }

    /// <summary>A note's lines, one of <paramref name="said"/> each.</summary>
    private static HeldLines Held(params string[] said)
    {
        var held = new HeldLines();
        foreach (string s in said) held.Add(Talk(s), stored: false);
        return held;
    }

    private static ChatLine Talk(string text, HeldLines? held = null)
        => new(0x001, "", 7u, "", ColorRunParser.Parse(text, engine: false), DateTime.UtcNow, text, held: held);   // not-an-offset: the Talk flag

    // Fork. Given a window with a line, a note that stands for two more, and a line after it, drawn as in play
    // When the note's row is pressed, the frame drawn again, and one of the two lines pressed
    // Then the note has the one row to press; then its two lines do, the newer on the note's own row and the older above it; and the note is back
    private static void NoteRows(Checker check)
    {
        UiCategory.Declare();   // a window frame reads the UI rows, and the UI groups declare in their own order first
        var store = new ChatStore();
        var win = new ChatWindow(0f, 0f, 400f, 300f, new[] { new Tab("All", uint.MaxValue) });
        store.Append(Talk("before"));
        store.Append(Talk("note", Held("one", "two")));
        store.Append(Talk("after"));
        NoteHit[] Drawn() { ChatExamplesKit.Build(win, ChatExamplesKit.Atlas(), false, store: store); return win.NoteHits; }
        HeldLines? Press(NoteHit row) => win.NoteAt(row.X + 20f, row.Y + row.H * 0.5f, DateTime.UtcNow);

        NoteHit[] shut = Drawn();
        float shutH = win.ContentH;
        bool one = shut.Length == 1 && Press(shut[0]) is { } note && !note.Shown;
        if (one) store.Toggle(Press(shut[0])!);
        NoteHit[] open = Drawn();
        bool two = open.Length == 2 && open[0].Y == shut[0].Y && open[1].Y < open[0].Y && win.ContentH > shutH && Press(open[1]) == Press(open[0]);
        if (two) store.Toggle(Press(open[1])!);
        NoteHit[] again = Drawn();
        check.Expect(one && two && again.Length == 1 && again[0].Y == shut[0].Y && win.ContentH == shutH,
            $"a note opens on its own row and folds away again: rows {shut.Length}, {open.Length}, {again.Length}; heights {shutH}, then back at {win.ContentH}");
        store.Clear();
        check.Expect(Drawn().Length == 0, "with no note on screen there is no row to press");
    }

    private static void TwoWindows(Checker check)
    {
        ChatWindow main = new(0f, 0f, 400f, 300f, new[] { new Tab("All", 0xffffffff) });
        var layout = new ChatLayout(main);
        ChatWindow top = layout.AddWindow(Win(200f, 100f))!;
        main.ViewH = 272f; main.ContentH = 816f;
        layout.FocusedIndex = 1;
        check.Expect(layout.PressAt(396f, 200f) == -1 && layout.WindowAt(396f, 200f) == 1,
            "Main's scrollbar under the focused window's empty body gets no press, the game does; the wheel there is that window's");
        check.Expect(layout.PressAt(300f, 110f) == 1 && layout.PressAt(100f, 10f) == 0,
            "the focused window's top strip takes the press, and Main's does where nothing covers it");
        layout.FocusedIndex = 0;
        check.Expect(layout.PressAt(396f, 200f) == 0, "with Main focused, on top, its scrollbar there takes the press");
        layout.FocusedIndex = 1;
        top.ClickThrough = true;
        check.Expect(layout.PressAt(396f, 200f) == 0, "a click-through window on top hides nothing: Main's scrollbar under it takes the press");
    }

    /// <summary>Oracle: the 100,100 window's top strip at y 110 and its empty body at 300,250, by hand at UI scale 1; the
    /// game's cursor shows wherever <see cref="UiHost.HitTest"/> finds no window, and an unclaimed press is the game's.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void Surfaces(ExtenderLog log)
    {
        var check = new Checker(log, "ChatPress.Surfaces.SelfCheck");
        float scale = Metrics.Scale;
        bool inGame = GameGate.InGame, typing = ChatService.IsTyping;
        ChatLayout? was = ChatService.UseLayout(new ChatLayout(Win(100f, 100f)));
        try
        {
            Metrics.Scale = 1f;
            GameGate.InGame = true;
            ChatService.IsTyping = false;
            UiHost.Alone(() =>
            {
                Window below = ChatService.NewSurfaces().Below;
                bool overBody = UiHost.HitTest(300, 250) != null;
                var press = UiInputService.RoutePress(UiInputService.SdlButtonLeft, 300, 250, new UiInputService.PointerUnder(false, false, false));
                bool releaseTaken = UiHost.DispatchMouseButton(false, UiInputService.SdlButtonLeft, 300, 250);
                check.Expect(!overBody && press == UiInputService.PointerOutcome.Unclaimed && !releaseTaken,
                    $"a chat window's empty body shows the game's cursor and leaves the press and its release to the game: over UI {overBody}, press {press}, release taken {releaseTaken}");
                check.Expect(UiHost.HitTest(300, 110) == below, "its top strip is chat UI, under the plain pointer");
            });
            UiHost.Alone(() => UnderAWindow(check));
            UiHost.Alone(() => NotePress(check));
        }
        finally { Metrics.Scale = scale; GameGate.InGame = inGame; ChatService.IsTyping = typing; ChatService.UseLayout(was); }
        log.Info(check.Ok ? "ChatPress.Surfaces.SelfCheck: passed" : "ChatPress.Surfaces.SelfCheck: FAILED");
    }

    // Fork. Given a note's row at y 200-220 in the chat window at 100,100, which stands for a line an ignored player said
    // When the player presses the right button on it twice, then beside it, then the left button on it
    // Then the first press shows the line and the second folds it away, each with its release the chat's, and the other two are the game's
    private static void NotePress(Checker check)
    {
        ChatService.NewSurfaces();
        ChatWindow win = ChatService.MainWindow!;
        HeldLines held = Held("hidden");
        bool Pressed(byte button, int y)
        {
            win.NoteHits = new[] { new NoteHit(106f, 200f, 370f, 20f, DateTime.UtcNow, held) };   // a press that draws anew takes the row with it
            bool down = UiHost.DispatchMouseButton(true, button, 300, y), up = UiHost.DispatchMouseButton(false, button, 300, y);
            return down && up;
        }
        bool first = Pressed(UiInputService.SdlButtonRight, 210), shown = held.Shown;
        bool second = Pressed(UiInputService.SdlButtonRight, 210), folded = !held.Shown;
        bool beside = Pressed(UiInputService.SdlButtonRight, 250), left = Pressed(UiInputService.SdlButtonLeft, 210);
        check.Expect(first && shown && second && folded && !beside && !left && !held.Shown,
            $"a right press on a note shows what was said and another hides it: first {first} shown {shown}, second {second} folded {folded}, beside {beside}, left {left}");
        win.NoteHits = Array.Empty<NoteHit>();
    }

    // Given a CX window at 250-450 by 90-190 lying over the chat window at 100,100, both drawn under NUI, as an examine window is with
    // examine.abovenui off
    // When the player presses and rolls the wheel on it, then presses the chat's top strip beside it, then puts the chat above NUI and presses
    // where they overlap
    // Then the window takes the first press and the notch, and the chat the other two presses
    private static void UnderAWindow(Checker check)
    {
        var free = new UiInputService.PointerUnder(false, false, false);
        var layout = new ChatLayout(Win(100f, 100f));
        ChatLayout? was = ChatService.UseLayout(layout);
        try
        {
            (Window below, Window above) = ChatService.NewSurfaces();
            bool on = true;
            var over = new Window(250f, 90f, 200f, 100f)
            {
                Layer = UiLayer.BelowNui,
                DrawContent = static () => { },
                OnMouseButton = static (_, _, x, y) => x is >= 250 and < 450 && y is >= 90 and < 190,
                OnMouseWheel = _ => on,
            };
            UiHost.BringToFront(over);
            Window? Pressed(int x, int y)
            {
                UiHost.DispatchMouseMotion(x, y);
                bool taken = UiInputService.RoutePress(UiInputService.SdlButtonLeft, x, y, free) == UiInputService.PointerOutcome.Taken;
                Window? by = taken ? UiHost.LastTaker : null;
                UiHost.DispatchMouseButton(false, UiInputService.SdlButtonLeft, x, y);
                return by;
            }
            Window? press = Pressed(300, 110);
            bool rolled = UiInputService.RouteWheel(1, 300, 110, free) == UiInputService.PointerOutcome.Taken && UiHost.LastTaker == over;
            check.Expect(press == over && rolled, $"a window lying over the chat keeps its press ({Name(press)}) and its wheel notch ({rolled})");
            on = false;
            press = Pressed(200, 110);
            check.Expect(press == below, $"the chat's strip beside it answers for itself ({Name(press)})");
            layout.Windows[0].AboveNui = true;
            press = Pressed(300, 110);
            check.Expect(press == above, $"a chat window set above NUI takes the press where the two overlap ({Name(press)})");
            string Name(Window? w) => w == null ? "nobody" : w == over ? "the window" : w == below ? "chat below" : w == above ? "chat above" : "another";
        }
        finally { ChatService.UseLayout(was); }
    }
}
