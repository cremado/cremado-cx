using CX.Framework;
using CX.Services.Chat.Core;
using CX.Services.Chat.Core.Model;
using CX.Services.Chat.Render;
using CX.Ui;
using static CX.Services.Chat.ChatExamplesKit;

namespace CX.Services.Chat;

/// <summary>Approved examples E12, E17, E22-E25, E33, E35 and E36 of where typing goes, click-through windows and the
/// window list, kept as regressions, a tab drop refused by a click-through window, and a window's gear holding no other window's click-through
/// (the window list reaches those). Oracle: window rects and channel bits written by hand.</summary>
internal static class ChatWindowRegressions
{
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "ChatWindowRegressions.SelfCheck");
        var atlas = Atlas();
        LoneTab(check, atlas);
        foreach (bool bar in new[] { false, true }) TellToLoneTab(check, atlas, bar);
        LineKeepsItsWay(check);
        ChannelWordAlone(check);
        OldPortrait(check);

        // Given the typing bar is open in Main
        // When the player clicks a tab in a second window that can send on Party
        // Then the typing bar moves to that window and the line goes out on Party
        {
            var layout = new ChatLayout(Window(0, 0));
            var second = layout.AddWindow(new ChatWindow(500, 0, 400, 300, new[] { new Tab("Talk", 0x001), new Tab("Party", 0x040) }))!;
            layout.FocusedIndex = layout.TypingWindow();
            check.Expect(layout.FocusedIndex == 0, "E12 the bar is open in Main first");
            float tabX = 500f + second.TabW * 1.5f, tabY = 2f;
            int hit = ChatService.FocusAt(layout, tabX, tabY);
            if (hit >= 0) layout.Windows[hit].MouseDown(tabX, tabY);
            second.MouseUp(tabX, tabY);
            check.Expect(layout.Focused == second && second.SendChannel == Channel.Party,
                         $"E12 a click on the Party tab of a second window moves typing there on Party (window {layout.FocusedIndex}, {second.SendChannel})");
        }

        // Given a click-through chat window whose tab shows combat messages
        // When a combat message arrives
        // Then it shows in the window and fades on the window's own timings
        {
            var win = new ChatWindow(0, 0, 400, 300, new[] { new Tab("Combat", 0xffffffff) }) { ClickThrough = true, HoldSec = 5f, FadeSec = 2f };
            win.Toggles &= ~(ChatToggle.Timestamp | ChatToggle.Portrait);
            var store = new ChatStore();
            store.Append(new ChatLine(1u, "", 0, "", new[] { new ColorRun("pq", 1, 1, 1) }, System.DateTime.UtcNow, "pq"));
            var f = Build(win, atlas, false, store: store);
            check.Expect(Quads(f).FindAll(q => Letter(q) is 'p' or 'q').Count == 2 && f.BodyEnd > f.BodyStart,
                         "E17 a click-through window still draws its new message in the fading body");
            check.Expect(f.HoldSec == 5.0 && f.FadeSec == 2.0 && f.AnimEnabled, "E17 the frame fades on the window's own 5 s hold and 2 s fade");
        }

        // Given the player opens the Main window's gear
        // When they read the window's options
        // Then there is no Click-through option for Main
        {
            var main = Window(0, 0);
            var layout = new ChatLayout(main);
            layout.AddWindow(Window(500, 0));
            var s = new SettingsWindow();
            s.OpenAt(main, 1280, 800, 20f, PanelFace(), PanelFace(), 0, layout.Windows);
            check.Expect(s.Rows.Find(r => r.Act == SetAct.ClickThrough) == null,
                         "E22 Main's gear offers no Click-through for Main");
            s.Reset();
        }

        // Given a chat window that is not click-through, with Auto-hide header ticked
        // When the player moves the pointer over it
        // Then its tab bar shows
        {
            var layout = new ChatLayout(Window(0, 0));
            var win = layout.AddWindow(Window(500, 0))!;
            win.AutoHideHeader = true;
            check.Expect(layout.WindowAt(700, 150) == 1, "E23 the pointer over an ordinary window is over that window");
            check.Expect(TabBar(Build(win, atlas, false, hover: true), 500, 0), "E23 hovering draws its tab bar");
            win.ContentH = 2000f; win.ViewH = 270f;
            System.DateTime before = win.LastScroll;
            check.Expect(ChatService.Wheel(layout, 700, 150, 1, _ => 20f, out float moved) == 1 && moved == 60f && win.LastScroll > before,
                         "the wheel over an ordinary window scrolls it 3 lines of 20 px and resets its fade clock");
        }

        // Given a click-through chat window
        // When the player copies it
        // Then the copy is not click-through, so it can be moved and placed
        {
            var src = Window(0, 0);
            src.ClickThrough = true;
            var copy = Window(30, 30);
            copy.CopySettingsFrom(src);
            check.Expect(!copy.ClickThrough && copy.TakesPointer(100, 100), "E24 a copy of a click-through window takes the pointer");
        }

        {
            var layout = new ChatLayout(Window(0, 0));
            var second = layout.AddWindow(Window(500, 0))!;
            layout.AddWindow(Window(500, 400));
            var s = new SettingsWindow();
            s.OpenAt(second, 1280, 800, 20f, PanelFace(), PanelFace(), 1, layout.Windows);
            check.Expect(s.Rows.FindAll(r => r.Act == SetAct.ClickThrough).Count == 1,
                         "a second window's gear holds only its own Click-through, not the other windows'");
            s.Reset();
        }

        // Given Main's only tab shows Combat and a second window clicked last can send on Talk
        // When the player presses Enter
        // Then the typing bar opens in the second window
        {
            var layout = new ChatLayout(new ChatWindow(0, 0, 400, 300, new[] { new Tab("COMBAT", 0x080) }));
            layout.AddWindow(new ChatWindow(500, 0, 400, 300, new[] { new Tab("TALK", 0x001) }));
            layout.FocusedIndex = 1;
            check.Expect(layout.TypingWindow() == 1, $"E25 Main unable to send: Enter opens in the second window (got {layout.TypingWindow()})");
        }

        // Given Main is the only chat window
        // When the player opens Main's gear
        // Then the panel shows no window list
        {
            var main = Window(0, 0);
            var s = new SettingsWindow();
            s.OpenAt(main, 1280, 800, 20f, PanelFace(), PanelFace(), 0, new[] { main });
            check.Expect(s.Panel.HeaderChoices.Length == 0, "E33 a lone Main has no window list");
            s.Reset();
        }

        {
            var win = Window(500, 0);
            int ordinary = win.TabBarDropIndex(510, 10);
            win.ClickThrough = true;
            check.Expect(ordinary == 0 && win.TabBarDropIndex(510, 10) == -1, "a tab dropped on a click-through window's hidden tab bar does not land there");
        }

        // Given the typing bar open in Main and Main's settings panel open
        // When the player picks Window 2 in the window list
        // Then the typing bar closes and the next setting the player changes goes to Window 2
        {
            var main = Window(0, 0);
            var layout = new ChatLayout(main);
            var second = layout.AddWindow(Window(500, 0))!;
            var s = new SettingsWindow();
            s.OpenAt(main, 1280, 800, 20f, PanelFace(), PanelFace(), 0, layout.Windows);
            PickWindow(s, main, 1);
            bool followed = ChatService.FollowPick(layout, s);
            var lockRow = s.Rows.Find(r => r.Act == SetAct.LockWin);
            if (lockRow != null) PressRow(s, layout.Focused, lockRow);
            s.Reset();
            check.Expect(followed && layout.Focused == second && second.Locked && !main.Locked,
                         "E35 a pick focuses Window 2 and the next setting goes to it (the bar closing is the shell's, on the hand check)");
        }

        // Given two chat windows
        // When the player opens Main's gear
        // Then there is no Window 2 click-through row; Window 2's Click-through is only on Window 2's own page
        {
            var main = Window(0, 0);
            var layout = new ChatLayout(main);
            var second = layout.AddWindow(Window(500, 0))!;
            var s = new SettingsWindow();
            s.OpenAt(main, 1280, 800, 20f, PanelFace(), PanelFace(), 0, layout.Windows);
            bool onMain = s.Rows.Exists(r => r.Act == SetAct.ClickThrough);
            s.Reset();
            s.OpenAt(second, 1280, 800, 20f, PanelFace(), PanelFace(), 1, layout.Windows);
            bool onOwn = s.Rows.Exists(r => r.Act == SetAct.ClickThrough);
            s.Reset();
            check.Expect(!onMain && onOwn, "E36 Main's gear has no click-through row; Window 2's own page has it");
        }

        // Given the gear panel open and no field being edited
        // When the player presses a key other than Esc
        // Then chat leaves it to the game
        {
            var gear = new SettingsWindow();
            gear.OpenAt(Window(0, 0), 1280, 800);
            check.Expect(gear.Open && !ChatService.TakesKey((uint)'a', false, gear),
                "with the gear panel open and no field edited, a letter key falls through to the game");
        }

        // Given a chat window under NUI with its channel list open, and the chatbox's two surfaces
        // When the frame asks each surface for its band
        // Then the surface under NUI moves into the popup band and the surface over NUI stays where it is
        {
            bool inGame = GameGate.InGame;
            ChatLayout? was = ChatService.UseLayout(null);
            try
            {
                UiHost.Alone(() =>
                {
                    var m = new ChatWindow(100f, 500f, 400f, 300f, new[] { new Tab("Local", 0x00D) }) { FooterVisible = true };
                    m.ClampSendChannel();
                    m.MouseDown(105f, 777f);
                    ChatService.UseLayout(new ChatLayout(m));
                    GameGate.InGame = true;
                    (CX.Ui.Window below, CX.Ui.Window above) = ChatService.NewSurfaces();
                    check.Expect(m.ChannelListOpen && below.Band == UiLayer.Popup && above.Band == UiLayer.AboveNui,
                        $"a list open under NUI lifts only the chatbox's under-NUI surface: below {below.Band}, above {above.Band}");
                });
            }
            finally { ChatService.UseLayout(was); GameGate.InGame = inGame; }
        }

        // Given a chat window typing with its channel list open
        // When chat stops typing some other way than Esc on the list, such as a click away
        // Then the list closes with it, so the window leaves the popup band
        {
            bool inGame = GameGate.InGame, typing = ChatService.IsTyping;
            ChatLayout? was = ChatService.UseLayout(null);
            try
            {
                UiHost.Alone(() =>
                {
                    var m = new ChatWindow(100f, 500f, 400f, 300f, new[] { new Tab("Local", 0x00D) }) { FooterVisible = true };
                    m.ClampSendChannel();
                    m.MouseDown(105f, 777f);
                    ChatService.UseLayout(new ChatLayout(m));
                    GameGate.InGame = true;
                    CX.Ui.Window below = ChatService.NewSurfaces().Below;
                    ChatService.IsTyping = true;
                    bool opened = m.ChannelListOpen;
                    ChatService.CloseChat(false);
                    check.Expect(opened && !m.ChannelListOpen && below.Band == UiLayer.BelowNui,
                        $"closing chat closes its channel list: opened {opened}, open {m.ChannelListOpen}, band {below.Band}");
                });
            }
            finally { ChatService.UseLayout(was); GameGate.InGame = inGame; ChatService.IsTyping = typing; }
        }

        // Tell tabs never persist across launches, and Tell tabs/windows saved by an older cx.cfg are dropped on load.
        {
            var main = new ChatWindow(60, 40, 520, 300, new[] { new Tab("All", 0xffffffff), new Tab("T:Alice", 0x002) { PinnedName = "Alice" } });
            var layout = new ChatLayout(main);
            layout.AddWindow(new ChatWindow(90, 70, 520, 300, new[] { new Tab("T:Bob", 0x002) { PinnedName = "Bob" } }));
            layout.AddWindow(new ChatWindow(120, 100, 520, 300, new[] { new Tab("Party", 0x040), new Tab("T:Carol", 0x002) { PinnedName = "Carol" } }));
            ChatConfig saved = ChatService.BuildConfig(layout);
            var pairs = saved.Pairs();
            check.Expect(saved.Windows.Count == 2, $"saving drops a solo Tell window (got {saved.Windows.Count} windows)");
            check.Expect(saved.Windows[0].Tabs.Count == 1 && saved.Windows[0].Tabs[0].Label == "All", "saving excludes Tell tabs from Main");
            check.Expect(saved.Windows[1].Tabs.Count == 1 && saved.Windows[1].Tabs[0].Label == "Party", "saving excludes Tell tabs from other windows");
            check.Expect(pairs.TrueForAll(kv => !kv.Key.EndsWith(".pin") && !kv.Key.EndsWith(".kept")), "saving writes no pin or kept keys");

            var legacyPairs = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
            ConfigFile.ForEachPair(
                "w0.x=60\nw0.y=40\nw0.w=520\nw0.h=300\nw0.t0.label=All\nw0.t0.mask=ffffffff\nw0.t1.label=T:Alice\nw0.t1.mask=00000002\nw0.t1.pin=Alice\nw0.t1.kept=1\n"
                + "w1.x=90\nw1.y=70\nw1.w=520\nw1.h=300\nw1.t0.label=T:Bob\nw1.t0.mask=00000002\nw1.t0.pin=Bob\nw1.t0.kept=1\n"
                + "w2.x=120\nw2.y=100\nw2.w=520\nw2.h=300\nw2.t0.label=Party\nw2.t0.mask=00000040\n",
                (k, v) => legacyPairs.Add(new(k, v)));
            var loaded = new ChatLayout(new ChatWindow(60, 40, 520, 300, new[] { new Tab("All", 0xffffffff) }));
            ChatService.ApplyConfig(loaded, ChatConfig.From(legacyPairs));
            check.Expect(loaded.Count == 2, $"loading an older cx.cfg drops a previously-kept Tell window (got {loaded.Count} windows)");
            check.Expect(loaded.Main.Tabs.Count == 1 && loaded.Main.Tabs[0].Label == "All", "loading an older cx.cfg drops a previously-kept Tell tab from Main");
            check.Expect(loaded.Windows[1].Tabs.Count == 1 && loaded.Windows[1].Tabs[0].Label == "Party", "loading preserves real windows past a dropped Tell window");
        }

        // Tab dispatch: mutually exclusive modes (off / complete names / cycle chat channel) and Alt/Ctrl chord guard.
        {
            string[] roster = { "Aelar Galanodel", "Aeris", "Borin" };
            var win = new ChatWindow(0, 0, 400, 300, new[] { new Tab("All", 0xffffffff) });
            var edit = new EditBuffer();
            var comp = new NameCompleter();

            // TabChannel mode: Tab cycles Talk -> Shout -> Whisper (Shift+Tab steps back) on empty line AND mid-word,
            // never completing names.
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabChannel, () => roster) == TabOutcome.CycledChannel
                && win.SendChannel == Channel.Shout, "TabChannel: Tab on empty line cycles Talk -> Shout");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabChannel, () => roster) == TabOutcome.CycledChannel
                && win.SendChannel == Channel.Whisper, "TabChannel: second Tab cycles Shout -> Whisper");
            check.Expect(ChatService.HandleTab(win, edit, comp, true, CX.Engine.SdlKeymod.Shift, ChatKnobs.TabChannel, () => roster) == TabOutcome.CycledChannel
                && win.SendChannel == Channel.Shout, "TabChannel: Shift+Tab steps back Whisper -> Shout");
            win.SendChannel = Channel.Talk;
            edit.Load("*nods to Ae");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabChannel, () => roster) == TabOutcome.CycledChannel
                && win.SendChannel == Channel.Shout && edit.Text == "*nods to Ae" && !comp.Active,
                "TabChannel: Tab mid-word cycles channel instead of completing a name");
            win.SendChannel = Channel.Talk;

            // Alt+Tab and Ctrl+Tab never cycle channel or complete names.
            check.Expect(ChatService.HandleTab(win, edit, comp, false, CX.Engine.SdlKeymod.LAlt, ChatKnobs.TabChannel, () => roster) == TabOutcome.None
                && win.SendChannel == Channel.Talk, "Alt+Tab leaves chat channel untouched");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, CX.Engine.SdlKeymod.Ctrl, ChatKnobs.TabChannel, () => roster) == TabOutcome.None
                && win.SendChannel == Channel.Talk, "Ctrl+Tab leaves chat channel untouched");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, CX.Engine.SdlKeymod.LAlt, ChatKnobs.TabComplete, () => roster) == TabOutcome.None
                && edit.Text == "*nods to Ae", "Alt+Tab does not trigger name completion");

            // TabComplete mode: completes and steps names; empty line or failed match NEVER switches channel.
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabComplete, () => roster) == TabOutcome.Completed
                && edit.Text == "*nods to Aelar Galanodel" && win.SendChannel == Channel.Talk,
                "TabComplete: Tab on partial word completes name without changing channel");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabComplete, () => roster) == TabOutcome.Completed
                && edit.Text == "*nods to Aeris" && win.SendChannel == Channel.Talk,
                "TabComplete: repeated Tab steps active name completion");
            comp.Reset();
            edit.Clear();
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabComplete, () => roster) == TabOutcome.None
                && win.SendChannel == Channel.Talk, "TabComplete: Tab on empty line does not cycle channel");
            edit.Load("*nods to Xyz");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabComplete, () => roster) == TabOutcome.None
                && win.SendChannel == Channel.Talk && edit.Text == "*nods to Xyz",
                "TabComplete: failed match leaves channel untouched");

            // TabOff mode: Tab does nothing regardless of line contents.
            edit.Load("*nods to Ae");
            check.Expect(ChatService.HandleTab(win, edit, comp, false, 0, ChatKnobs.TabOff, () => roster) == TabOutcome.None
                && win.SendChannel == Channel.Talk && edit.Text == "*nods to Ae",
                "TabOff: Tab neither completes names nor cycles channel");

            // Retired chat.complete migrates cleanly into chat.tab (0 -> off, explicit chat.tab wins).
            string? oldComplete = Settings.Retired("chat.complete"), oldTab = Settings.Raw("chat.tab");
            try
            {
                Settings.Forget("chat.complete"); Settings.Forget("chat.tab");
                Settings.Read("chat.complete=0\n");
                check.Expect(KnobGroup.Find("chat.complete") == null && Settings.Raw("chat.complete") == null
                    && Settings.Raw("chat.tab") == "0",
                    "retired chat.complete=0 migrates to chat.tab=0 and is dropped from live settings");

                Settings.Forget("chat.complete"); Settings.Forget("chat.tab");
                Settings.Read("chat.complete=0\nchat.tab=2\n");
                check.Expect(Settings.Raw("chat.tab") == "2", "an explicit chat.tab=2 overrides retired chat.complete=0");
            }
            finally
            {
                Settings.Forget("chat.complete"); Settings.Forget("chat.tab");
                if (oldComplete != null) Settings.Read($"chat.complete={oldComplete}\n");
                if (oldTab != null) Settings.Read($"chat.tab={oldTab}\n");
            }
        }

        // Unfocused / hidden-HUD guards: chat must refuse to open while unfocused or when HUD is hidden,
        // close immediately on focus loss, and never let Tab cycle Talk -> Shout while invisible/unfocused.
        {
            bool prevInGame = GameGate.InGame, prevFade = GameGate.ScreenFade, prevTyping = ChatService.IsTyping;
            bool prevFocused = UiInputService.SetAppFocusedForCheck(true);
            int prevTabMode = ChatKnobs.Tab.V;
            bool prevDrafts = ChatKnobs.Drafts.V;
            ChatLayout? prevLayout = ChatService.UseLayout(null);
            try
            {
                ChatKnobs.Tab.SetTransient(ChatKnobs.TabChannel);
                var win = new ChatWindow(60, 40, 520, 300, new[] { new Tab("All", 0xffffffff) });
                win.SendChannel = Channel.Talk;
                ChatService.UseLayout(new ChatLayout(win));
                GameGate.ScreenFade = false;

                // 1. Unfocused window refuses Open().
                GameGate.InGame = true;
                UiInputService.SetAppFocusedForCheck(false);
                ChatService.IsTyping = false;
                ChatService.Open();
                check.Expect(!ChatService.IsTyping, "Open() refused while app window is unfocused");

                // 2. Hidden HUD (!GameGate.InGame) refuses Open().
                UiInputService.SetAppFocusedForCheck(true);
                GameGate.InGame = false;
                ChatService.Open();
                check.Expect(!ChatService.IsTyping, "Open() refused while HUD is hidden (!GameGate.InGame)");

                // 3. Focus loss (SDL_WINDOWEVENT_FOCUS_LOST / MINIMIZED / HIDDEN) closes active typing immediately.
                UiHost.Alone(() =>
                {
                    _ = ChatService.NewSurfaces();
                    GameGate.InGame = true;
                    UiInputService.SetAppFocusedForCheck(true);
                    ChatService.Open();
                    bool opened = ChatService.IsTyping;
                    UiInputService.OnWindowEvent(UiInputService.SdlWindowFocusLost);
                    check.Expect(opened && !ChatService.IsTyping,
                        $"SDL_WINDOWEVENT_FOCUS_LOST closes active chat typing bar: opened={opened} typing={ChatService.IsTyping}");

                    // 4. Hidden HUD while typing: Tab closes chat instead of cycling Talk -> Shout.
                    ChatService.Open();
                    bool opened2 = ChatService.IsTyping;
                    GameGate.InGame = false;
                    bool taken = UiHost.DispatchKey(0x09, 0); // SDLK_TAB
                    check.Expect(opened2 && !taken && !ChatService.IsTyping && win.SendChannel == Channel.Talk,
                        $"Tab while HUD is hidden closes chat without cycling channel: opened={opened2} taken={taken} typing={ChatService.IsTyping} ch={win.SendChannel}");

                    // 5. Unfocused while typing: Tab closes chat instead of cycling Talk -> Shout.
                    GameGate.InGame = true;
                    UiInputService.SetAppFocusedForCheck(true);
                    ChatService.Open();
                    bool opened3 = ChatService.IsTyping;
                    UiInputService.SetAppFocusedForCheck(false);
                    bool takenUnfocused = UiHost.DispatchKey(0x09, 0); // SDLK_TAB
                    check.Expect(opened3 && !takenUnfocused && !ChatService.IsTyping && win.SendChannel == Channel.Talk,
                        $"Tab while window is unfocused closes chat without cycling channel: opened={opened3} taken={takenUnfocused} typing={ChatService.IsTyping} ch={win.SendChannel}");

                    // 5b (fork). A fade to black in the middle of a line: the next letter is the
                    // line's, not a key of the game's, and the line closes once nothing was typed for two seconds.
                    UiInputService.SetAppFocusedForCheck(true);
                    ChatService.Open();
                    bool opened4 = ChatService.IsTyping;
                    GameGate.ScreenFade = true;
                    bool takenMid = UiHost.DispatchKey(0x61, 0); // SDLK_a
                    string? mid = ChatService.UnusableTypingReason(win);
                    check.Expect(opened4 && takenMid && ChatService.IsTyping && mid == null,
                        $"a letter typed as the screen fades goes to the line: opened={opened4} taken={takenMid} typing={ChatService.IsTyping} ({mid ?? "stays open"})");
                    check.Expect(!UiHost.DispatchMouseButton(true, 1, 100, 100), "a press on the chat under a fade is taken by the line's window");
                    ChatService.AgeTypingForCheck(ChatService.MidLineMs);
                    bool takenLate = UiHost.DispatchKey(0x61, 0); // SDLK_a
                    check.Expect(!takenLate && ChatService.UnusableTypingReason(win) != null, $"a covered line left alone for two seconds stays open: taken={takenLate}");
                    GameGate.ScreenFade = false;
                    ChatService.CloseChat(false);

                    // 5c (fork). A server window lies over the box as Enter is pressed: the line opens, its box over the server's window and
                    // the letters its own, it stays there however long the typist thinks, and it goes back under as the line closes.
                    ChatService.CoveredForCheck = true;
                    try
                    {
                        ChatService.Open();
                        bool opened5 = ChatService.IsTyping, lifted = win.OnTop && !win.AboveNui;
                        bool taken5 = UiHost.DispatchKey(0x61, 0); // SDLK_a
                        ChatService.AgeTypingForCheck(ChatService.MidLineMs);
                        ChatService.LiftTyping();   // the next frame's
                        string? thinking = ChatService.UnusableTypingReason(win);
                        ChatService.CloseChat(false);
                        check.Expect(opened5 && lifted && taken5 && thinking == null && !win.OnTop,
                            $"a line opens on top of the server window that covers it: opened={opened5} lifted={lifted} taken={taken5} ({thinking ?? "stays open"}) after={win.OnTop}");
                        ChatService.CoveredForCheck = false;
                        ChatService.Open();
                        bool under = !win.OnTop;
                        ChatService.CoveredForCheck = true;
                        ChatService.LiftTyping();
                        check.Expect(under && win.OnTop && ChatService.IsTyping, $"a server window that comes while a line is open lifts it: under={under} over={win.OnTop} typing={ChatService.IsTyping}");
                        ChatService.CloseChat(false);
                    }
                    finally { ChatService.CoveredForCheck = null; }

                    // 6. With drafts off, a line the lost focus cut off comes back, once, the next time typing opens on its
                    // tab; a line opened for a command leaves it waiting; Esc keeps nothing.
                    ChatKnobs.Drafts.SetTransient(false);
                    UiInputService.SetAppFocusedForCheck(true);
                    ChatService.Open();
                    ChatService.Edit.Load("*counts the");
                    UiInputService.OnWindowEvent(UiInputService.SdlWindowFocusLost);
                    string closed = ChatService.Edit.Text;
                    ChatService.Open(draft: false);
                    string command = ChatService.Edit.Text;
                    ChatService.CloseChat(false);
                    ChatService.Open();
                    string back = ChatService.Edit.Text;
                    ChatService.CloseChat(false);   // what Esc does
                    ChatService.Open();
                    string afterEsc = ChatService.Edit.Text;
                    ChatService.CloseChat(false);
                    check.Expect(closed == "" && command == "" && back == "*counts the" && afterEsc == "",
                        $"drafts off: a line cut off by a lost focus comes back once, Esc drops it: closed '{closed}' command '{command}' back '{back}' after Esc '{afterEsc}'");
                });
            }
            finally
            {
                ChatKnobs.Drafts.SetTransient(prevDrafts);
                ChatService.IsTyping = prevTyping;
                GameGate.InGame = prevInGame;
                GameGate.ScreenFade = prevFade;
                UiInputService.SetAppFocusedForCheck(prevFocused);
                ChatKnobs.Tab.SetTransient(prevTabMode);
                ChatService.UseLayout(prevLayout);
            }
        }

        // Submitting a vanilla ## console line intercepts before Send/AfterSubmit: leaves a non-sticky
        // send channel untouched, clears the edit line, and keeps the command in history for Up-arrow recall.
        {
            bool prevTyping = ChatService.IsTyping;
            ChatLayout? prevLayout = ChatService.UseLayout(null);
            var prevHistory = ChatService.Edit.History;
            string prevText = ChatService.Edit.Text;
            try
            {
                var win = new ChatWindow(60, 40, 520, 300, new[] { new Tab("All", 0xffffffff) });
                win.Active.StickyChannel = Channel.Talk;
                win.SendChannel = Channel.Shout;
                ChatService.UseLayout(new ChatLayout(win));
                ChatService.IsTyping = true;
                ChatService.Edit.Load("##DebugMode 1");
                ChatService.CloseChat(true);
                var hist = ChatService.Edit.History;
                check.Expect(!ChatService.IsTyping && ChatService.Edit.Text == "" && win.SendChannel == Channel.Shout
                             && hist.Count > 0 && hist[^1] == "##DebugMode 1",
                    $"## submit leaves non-sticky Shout channel untouched and records history: typing={ChatService.IsTyping} ch={win.SendChannel}");
            }
            finally
            {
                ChatService.IsTyping = prevTyping;
                ChatService.UseLayout(prevLayout);
                ChatService.Edit.LoadHistory(prevHistory);
                ChatService.Edit.Load(prevText);
            }
        }

        if (check.Ok) log.Info("ChatWindowRegressions.SelfCheck: passed");
    }

    /// <summary>A window with one tab has no tab row: the text starts at its top, its gear sits on a backdrop over the text,
    /// the 28 px strip at its top moves it, and a tell window shows its name beside the gear. Oracle: a 400 x 300 window at 500,500 with an
    /// 8 px scrollbar gutter, the 22 px gear 3 px clear of it and of the frame's 3 px top edge.</summary>
    private static void LoneTab(Checker check, GlyphAtlas atlas)
    {
        // Given a window whose only tab is called "ana", with the pointer over it
        // When it draws
        // Then no tab and no name are drawn, the text has the whole window, and the gear is on its backdrop
        ChatWindow win = Lone(new Tab("ana", uint.MaxValue));
        RenderFrame f = Build(win, atlas, false, hover: true);
        check.Expect(win.HeaderShown && !TabBar(f, 500, 500) && Typed(f).Count == 0, "a lone tab is not drawn");
        win.BodyRect(out _, out float by, out _, out float bh, win.HeaderShown);
        check.Expect(by == 503f && bh == 294f, $"with one tab the text has the whole window inside the frame's 3 px edge ({by},{bh})");
        check.Expect(ChatWindow.FrameEdgeAt(true, 1f) == 3f && ChatWindow.FrameEdgeAt(true, 1.4f) == 3f && ChatWindow.FrameEdgeAt(true, 2f) == 6f
                     && ChatWindow.FrameEdgeAt(false, 2f) == 3f, "the native frame's edge grows with the game's GUI scale as its art does, the flat one never");
        check.Expect(f.By == 503f && f.By + f.Bh == 797f, $"scrolled lines are cut inside the frame, top and bottom ({f.By}..{f.By + f.Bh})");
        static bool Backdrop(RenderFrame f) => Quads(f).Exists(q => !q.Glyph && q.X0 == 867f && q.X1 == 889f && q.Y0 == 506f && q.Y1 == 528f);
        check.Expect(Backdrop(f) && !Backdrop(Build(win, atlas, false)), "the gear's backdrop shows only under the pointer");
        check.Expect(win.OverGear(878, 514) && !win.OverGear(895, 514) && !win.OverGear(878, 530) && !win.OverGear(860, 514),
                     "the gear is its backdrop, clear of the scrollbar");
        win.FooterVisible = win.InputOnTop = true;
        check.Expect(!win.OverGear(878, 514) && win.OverGear(878, 542), "with the typing bar on top the gear sits under it");
        win.FooterVisible = win.InputOnTop = false;

        // When the player presses the top strip, moves 3 px and lets go, then presses and drags 40 px
        // Then the click leaves the window alone and the drag moves it, unless it is locked; the text under the strip is the game's
        WindowSnap.Inject(System.Array.Empty<NuiSnapRect>());
        try
        {
            void Drag(int dx, int y = 515) { win.MouseDown(700, y); win.MouseMove(700 + dx, y); win.MouseUp(700 + dx, y); }
            Drag(3);
            check.Expect(win.X == 500f, "a click on the top strip does not nudge the window");
            bool taken = win.MouseDown(700, 650) | win.MouseUp(700, 650);
            Drag(40, 650);
            check.Expect(!taken && win.X == 500f, "a press on the text is the game's, and a drag of it moves nothing");
            win.Locked = true; Drag(40);
            check.Expect(win.X == 500f, "a locked window's top strip does not move it");
            win.Locked = false; Drag(40);
            check.Expect(win.X > 500f && win.Y == 500f && win.W == 400f, $"a drag of the top strip moves the window ({win.X},{win.Y})");
            win.X = 500f; win.Y = 500f;
        }
        finally { WindowSnap.EndInject(); }

        // While a tab is dragged from another window
        // Then the strip it can be dropped on shows, and takes it
        win.ShowDropRow = true;
        check.Expect(Quads(Build(win, atlas, false, hover: true)).Exists(q => q.X0 == 500f && q.X1 == 900f && q.Y0 == 500f && q.Y1 == 528f)
                     && win.TabBarDropIndex(510, 510) >= 0, "a one-tab window shows where a dragged tab can land");
        win.ShowDropRow = false;

        // Given a second tab
        // When the window draws, then loses it again
        // Then both tabs draw, then none
        win.AddTab(new Tab("bob", 0x001));
        check.Expect(TabBar(Build(win, atlas, false, hover: true), 500, 500), "a second tab brings the tabs back");
        win.RemoveTab(1);
        check.Expect(!TabBar(Build(win, atlas, false, hover: true), 500, 500), "back to one tab, none is drawn");

        // Given a window whose only tab is a tell to ana
        // When it draws
        // Then her name is there as plain text, left of the gear on the same backdrop
        f = Build(Lone(new Tab("T:ana", 0x002) { PinnedName = "ana" }), atlas, false, hover: true);
        check.Expect(!TabBar(f, 500, 500) && Typed(f).Count == 3 && Typed(f).TrueForAll(q => q.X0 >= 700f && q.X1 <= 867f && q.Y0 >= 506f && q.Y1 <= 528f),
                     $"a tell window says who it is with ({Typed(f).Count} letters, want 3)");
    }

    /// <summary>A tell that opens a tab in a one-tab window is never missed: the tabs come back, over an auto-hidden
    /// header too, and the new one flashes until it is clicked. With and without the grab bar.</summary>
    private static void TellToLoneTab(Checker check, GlyphAtlas atlas, bool bar)
    {
        bool savedBar = ChatKnobs.StretchTop.V;
        var roster = new TellTarget.FakeRoster { Local = 1u };
        roster.Add(42u, player: "ana", character: "Ana");
        ChatWindow win = Lone(new Tab("Party", 0x040));
        win.AutoHideHeader = true;
        var layout = new ChatLayout(win);
        ChatLayout? wasLayout = ChatService.UseLayout(layout);
        IPlayerResolver? wasRoster = ChatService.UsePlayerResolver(roster);
        try
        {
            ChatKnobs.StretchTop.V = bar;
            float top = bar ? 512f : 500f;
            string at = bar ? "with the grab bar" : "without the grab bar";
            void Arrive(TellAutoOpen mode)
            {
                var line = new ChatLine(0x002, "ana", 42u, "", System.Array.Empty<ColorRun>(), System.DateTime.UtcNow, "psst");
                ChatService.RouteIncomingTell(line, mode);
                TellRouter.MarkUnread(layout.Windows, line, TellRouter.IsIncoming(line, 1u));
            }

            // Given a window with one Party tab, its header hidden while the pointer is away
            // When ana sends a tell and tells open a tab
            // Then the header and both tabs show, and hers flashes
            Build(win, atlas, false);
            check.Expect(!win.HeaderShown, $"precondition: the header hides, {at}");
            Arrive(TellAutoOpen.NewTab);
            RenderFrame f = Build(win, atlas, false);
            check.Expect(win.Tabs.Count == 2 && win.Tabs[1].Unread && win.HeaderShown && TabBar(f, 500, top),
                         $"a tell to a one-tab window brings both tabs up, {at}");
            var blink = Quads(f.Verts.AsSpan(f.BlinkStart * VertexBatch.Floats, (f.BlinkEnd - f.BlinkStart) * VertexBatch.Floats));
            check.Expect(blink.Exists(q => q.X0 == 620f && q.X1 == 740f && q.Y0 == top && q.Y1 == top + 27f), $"the tell's tab flashes, {at}");

            // When the player clicks it, then closes it with its cross
            // Then it shows and stops flashing, and the one tab left is not drawn
            win.MouseDown(680, top + 10f); win.MouseUp(680, top + 10f);
            check.Expect(win.ActiveTab == 1 && !win.Tabs[1].Unread, $"a click opens the tell and stops the flash, {at}");
            win.MouseDown(735, top + 10f); win.MouseUp(735, top + 10f);
            check.Expect(win.Tabs.Count == 1 && !TabBar(Build(win, atlas, false, hover: true), 500, top), $"closing it leaves the lone tab undrawn, {at}");

            // When a tell flashes behind the lone tab again and that tab goes instead
            // Then the tell is what the window shows, and it counts as seen
            Arrive(TellAutoOpen.NewTab);
            check.Expect(win.Tabs[1].Unread && win.RemoveTab(0) && win.Active.PinnedName == "ana" && !win.Active.Unread,
                         $"a flashing tell left as the only tab shows and stops flashing, {at}");
            win.InsertTab(new Tab("Party", 0x040), 0);
            win.RemoveTab(1);

            // When tells open a window instead
            // Then hers shows the tell itself, so nothing needs to flash, and a later tell lands there too
            Arrive(TellAutoOpen.NewWindow);
            Arrive(TellAutoOpen.NewWindow);
            check.Expect(layout.Count == 2 && layout.Windows[1].Active.PinnedName == "ana" && !layout.Windows[1].Active.Unread && win.Tabs.Count == 1,
                         $"a tell window shows its tells on its only tab, {at}");
        }
        finally
        {
            ChatKnobs.StretchTop.V = savedBar;
            ChatService.UseLayout(wasLayout);
            ChatService.UsePlayerResolver(wasRoster);
        }
    }

    /// <summary>A line cut off half-typed, or parked as a draft, comes back on the channel it was typed on, whatever was
    /// selected meanwhile; a cut-off one never outlives its session. Through the chat's own open, close and focus loss.</summary>
    private static void LineKeepsItsWay(Checker check)
    {
        ChatWindow win = Lone(new Tab("All", 0xffffffff));
        var layout = new ChatLayout(win);
        var roster = new TellTarget.FakeRoster();
        roster.Add(42u, player: "moll_acct", character: "Moll");
        Live(layout, roster, () =>
        {
            void Type(Channel on, string line) { win.SendChannel = on; ChatService.Open(); ChatService.Edit.Load(line); }
            void Cut(Channel on, string line) { Type(on, line); UiInputService.OnWindowEvent(UiInputService.SdlWindowFocusLost); }
            string Reopened() { ChatService.Open(); string line = ChatService.Edit.Text; ChatService.CloseChat(false); return line; }

            // Given half a whisper cut off by a lost focus, with drafts off
            // When Shout is selected before typing opens again, or a new session starts
            // Then it comes back as a whisper with Shout still selected, and after the new session not at all
            ChatKnobs.Drafts.SetTransient(false);
            Cut(Channel.Whisper, "*leans in");
            string same = Reopened();
            Cut(Channel.Whisper, "*leans in");
            win.SendChannel = Channel.Shout;
            string louder = Reopened();
            Channel selected = win.SendChannel;
            check.Expect(same == "*leans in" && louder == "/w *leans in" && selected == Channel.Shout,
                         $"a cut-off whisper comes back as a whisper: '{same}', with Shout selected '{louder}' on {selected}");
            Cut(Channel.Whisper, "*leans in");
            ChatService.ResetLayoutForSession(layout);
            string next = Reopened();
            check.Expect(next == "" && win.SendChannel == Channel.Talk, $"a new session drops a cut-off line: '{next}' on {win.SendChannel}");

            // Given half a tell to Moll cut off
            // When she logs out and another Moll logs in
            // Then the line is addressed to the first by her account, which reaches nobody
            Cut(Channel.Talk, "/t \"Moll\" meet me");
            roster.Remove(42u);
            roster.Add(43u, player: "other_acct", character: "Moll");
            string tell = Reopened();
            check.Expect(tell == "/tp \"moll_acct\" meet me", $"a cut-off tell never goes to a namesake: '{tell}'");

            // Given half a whisper parked by Esc, with drafts on
            // When a new session starts, on Talk
            // Then the draft comes back as a whisper
            ChatKnobs.Drafts.SetTransient(true);
            Type(Channel.Whisper, "*leans in");
            ChatService.CloseChat(false);
            ChatService.ResetLayoutForSession(layout);
            string draft = Reopened();
            check.Expect(draft == "/w *leans in" && win.SendChannel == Channel.Talk, $"a draft keeps its channel over a new session: '{draft}' with {win.SendChannel} selected");
        });
    }

    /// <summary>A channel word with only spaces after it picks its channel and sends nothing: a send on a channel that does not
    /// stay selected, as none but Talk does here, would leave the window on Talk.</summary>
    private static void ChannelWordAlone(Checker check)
    {
        static void Submit(string line) { ChatService.Open(draft: false); ChatService.Edit.Load(line); ChatService.CloseChat(true); }

        // Given a tab that shows every channel
        // When the player sends /dm and a space, then the bare /dm
        // Then the first only selects DM, and the second goes out
        ChatWindow all = Lone(new Tab("All", 0xffffffff));
        Live(new ChatLayout(all), null, () =>
        {
            int lines = ChatService.LineCount;
            Submit("/dm ");
            check.Expect(all.SendChannel == Channel.DM && ChatService.LineCount == lines, $"/dm and a space select DM and send nothing: {all.SendChannel}");
            Submit("/dm");
            check.Expect(all.SendChannel == Channel.Talk, $"a bare /dm goes out: {all.SendChannel}");
        });

        // Given a tab that shows Talk and Whisper only, on Whisper
        // When the player sends /dm and a space
        // Then it stays on Whisper instead of falling to Talk, and chat says why
        ChatWindow near = Lone(new Tab("Near", 0x009));
        Live(new ChatLayout(near), null, () =>
        {
            near.SendChannel = Channel.Whisper;
            int lines = ChatService.LineCount;
            Submit("/dm ");
            check.Expect(near.SendChannel == Channel.Whisper && ChatService.LineCount == lines + 1, $"a tab that shows no DM keeps its channel: {near.SendChannel}, {ChatService.LineCount - lines} line(s) said");
        });
    }

    /// <summary>A click on the portrait of an old line, on a server that shows a code for every account: a tell by the
    /// character's name while its sender alone bears it, by their code once a second player does, and only a word in chat
    /// once the sender is gone, though one player still bears the name.</summary>
    private static void OldPortrait(Checker check)
    {
        var roster = new TellTarget.FakeRoster { Local = 1u };
        roster.Add(1u, player: "Co17Up0", character: "Me");
        roster.Add(42u, player: "vZJ2G8o", character: "Moll");
        ChatWindow win = Lone(new Tab("All", 0xffffffff));
        Live(new ChatLayout(win), roster, () =>
        {
            string Click()
            {
                win.PortraitHits = new[] { new PortraitHit(510f, 600f, 20f, 31f, 42u, "vZJ2G8o", Ts: System.DateTime.UtcNow, Account: "vZJ2G8o", Character: "Moll") };
                ChatService.OnMouseButton(true, UiInputService.SdlButtonLeft, 515, 610);
                string prompt = ChatService.IsTyping ? ChatService.Edit.Text : "no prompt";
                if (ChatService.IsTyping) ChatService.CloseChat(false);
                return prompt;
            }
            int lines = ChatService.LineCount;
            string alone = Click();
            roster.Add(57u, player: "ZYdwfxn", character: "Moll");
            string shared = Click();
            check.Expect(alone == "/t \"Moll\" " && shared == "/tp \"vZJ2G8o\" " && ChatService.LineCount == lines,
                         $"a line's sender is told by name while they alone bear it, then by code: '{alone}', '{shared}'");
            roster.Remove(42u);
            string gone = Click();
            check.Expect(gone == "no prompt" && ChatService.LineCount == lines + 1,
                         $"once they log out no tell starts, not even to the one Moll left, and chat says so: '{gone}', {ChatService.LineCount - lines} line(s) said");
        });
    }

    /// <summary>Run <paramref name="body"/> with the chat live on <paramref name="layout"/> and <paramref name="roster"/>, in a
    /// module and in focus, then put back what it was on; the lines it said go with it.</summary>
    private static void Live(ChatLayout layout, IPlayerResolver? roster, System.Action body)
    {
        bool inGame = GameGate.InGame, inModule = GameGate.InModule, fade = GameGate.ScreenFade, typing = ChatService.IsTyping, drafts = ChatKnobs.Drafts.V;
        var history = ChatService.Edit.History;
        string text = ChatService.Edit.Text;
        bool focused = UiInputService.SetAppFocusedForCheck(true);
        ChatLayout? wasLayout = ChatService.UseLayout(layout);
        IPlayerResolver? wasRoster = ChatService.UsePlayerResolver(roster);
        try
        {
            GameGate.InGame = GameGate.InModule = true;
            GameGate.ScreenFade = ChatService.IsTyping = false;
            UiHost.Alone(() => { _ = ChatService.NewSurfaces(); body(); });
        }
        finally
        {
            ChatService.DropLines();
            ChatKnobs.Drafts.SetTransient(drafts);
            ChatService.IsTyping = typing;
            GameGate.InGame = inGame; GameGate.InModule = inModule; GameGate.ScreenFade = fade;
            UiInputService.SetAppFocusedForCheck(focused);
            ChatService.UseLayout(wasLayout);
            ChatService.UsePlayerResolver(wasRoster);
            ChatService.Edit.LoadHistory(history);
            ChatService.Edit.Load(text);
        }
    }

    private static ChatWindow Lone(Tab tab) => new(500, 500, 400, 300, new[] { tab });
}
