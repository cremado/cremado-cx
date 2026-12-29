using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Services.Chat.Core;
using CX.Ui;

namespace CX.Services.Chat;

/// <summary>Ignoring a player (<c>chat.ignore</c>): the list every view and the speech-bubble hook read, and the menu a
/// right press on a chat portrait opens (Send tell, Ignore). The CX settings menu shows the list and removes from it.</summary>
public sealed unsafe partial class ChatService
{
    /// <summary>The live list, the portrait menu and the popup window it draws in.</summary>
    private sealed class IgnoreState
    {
        public IgnoreList List = IgnoreList.Empty;
        public readonly ContextMenu Menu = new();
        public Window? MenuWin;
        /// <summary>A right press the chat took: its release is the chat's too, never the world's.</summary>
        public bool RightTaken;
        public long Faults;
        /// <summary>Lines from ignored players not shown this session (dropped or hidden).</summary>
        public long Dropped;
        /// <summary>When a line not shown earns a note in its place (<c>chat.ignorenote</c>). Ingest thread only.</summary>
        public readonly IgnoreNoteGate Notes = new();
    }

    /// <summary>The engine's player id for a line no player speaks (NO_PLAYER_ID): what a note line carries.</summary>
    private const uint NoSpeaker = 0xfffffffe;   // not-an-offset: an engine player id

    private static readonly IgnoreState _ign = new();

    /// <summary>A portrait menu row's tag: what it does, for the speaker of which line, from which window. Who that is gets
    /// looked up again when the row is picked: players come and go under an open menu.</summary>
    private sealed record SpeakerPick(SpeakerMenu.Act Act, int WinIndex, PortraitHit Line);

    /// <summary>Read the list cx.cfg bound, follow every change of the knob, hand the bubble hook its check, and
    /// register the menu's popup window (above every panel, the whole screen while open, like the map's).</summary>
    private static void InitIgnore(ExtenderLog log)
    {
        ApplyIgnore();
        ChatKnobs.Ignore.Changed = ApplyIgnore;
        RustHost.NameplateIgnoreCheck((nuint)(delegate* unmanaged[Cdecl]<uint, int, byte>)&OnRustIgnoredSpeaker);
        _ign.MenuWin = new Window(0, 0, 0, 0)
        {
            Layer = UiLayer.Popup,
            Focusable = false,
            CapturesPointer = true,
            DropUnderGui = Native.ModalPanelUp,
            DrawContent = DrawSpeakerMenu,
            OnMouseButton = (down, btn, x, y) => !Native.ModalPanelUp() && _ign.Menu.MouseButton(down, btn, x, y),
            OnMouseMotion = (x, y) => !Native.ModalPanelUp() && _ign.Menu.MouseMove(x, y),
            OnMouseWheel = dy => !Native.ModalPanelUp() && _ign.Menu.MouseWheel(dy),
            OnKey = (k, m) => !Native.ModalPanelUp() && !UiHost.HotkeyHolds(k, m) && _ign.Menu.Key(k, m),
            YieldToChord = CloseSpeakerMenu,
            HitTestOverride = (px, py) => _ign.Menu.Open && !Native.ModalPanelUp(),
        };
        log.Info($"ChatService: ignore armed ({_ign.List.Count} ignored; a right press on a chat portrait opens Send tell / Ignore)");
    }

    /// <summary>Put <c>chat.ignore</c> into ingest, the views and the bubble hook: at boot and on every change, from the
    /// settings menu, a portrait's Ignore or <c>/chat ignore</c>. Kept lines are hidden as they are shown, so a removal
    /// brings them back. Never names anyone in cx.log.</summary>
    private static void ApplyIgnore()
    {
        IgnoreList list = IgnoreList.From(ChatKnobs.Ignore.V);
        _ign.List = list;
        _store.SetIgnore(list);
        RustHost.NameplateIgnoreAny(list.Any);
        DirtyAll();               // every window, focused or not, re-lays its lines...
        _ingest.Pending = true;   // ...at the next draw
        _log?.Info($"[chat] ignore list: {list.Count} ignored");
    }

    /// <summary>A line chat does not show, dropped or hidden: counted (cx.log says so for the first and every 50th, by
    /// channel only) and, with <c>chat.ignorenote</c>, marked by a note of its own on its channel when
    /// <see cref="IgnoreNoteGate"/> says one is due. The note names nobody and says nothing of the line, which it holds for a right
    /// press to show (<see cref="ToggleNote"/>). <paramref name="stored"/>: the store keeps the line too, hidden. Ingest thread.</summary>
    private static void NoteIgnoredLine(ChatLine line, string speaker, bool stored)
    {
        uint channel = line.Channel;
        long n = ++_ign.Dropped;
        if (n == 1 || n % 50 == 0) _log?.Info($"[chat] ignore: line #{n} from an ignored player not shown (ch=0x{channel:x})");
        if (!ChatKnobs.IgnoreNote.V) return;
        HeldLines held = _ign.Notes.Hold(speaker, channel, Environment.TickCount64, out bool due);
        held.Add(line, stored);
        if (!due)
        {
            if (held.Shown) { _store.Grown(); DirtyAll(); _ingest.Pending = true; }   // it joins the ones on screen
            return;
        }
        string text = IgnoreNoteGate.Text(channel, FilterChannel.Label(channel));
        _store.Append(new ChatLine(channel, "", NoSpeaker, "", ColorRunParser.Parse(text, engine: false), DateTime.UtcNow, text, GameNow(), held: held));
    }

    /// <summary>The window, by index, whose note row a right press at the point is for, or -1.</summary>
    // Fork, with ToggleNote
    private static int NoteWindowAt(int x, int y)
    {
        int i = _layout?.WindowAt(x, y) ?? -1;
        return i >= 0 && _layout!.Windows[i].NoteAt(x, y, DateTime.UtcNow) != null ? i : -1;
    }

    /// <summary>Show what an ignored player said in the place of the note that stands for it, or put the note back. The window counts as
    /// just scrolled, so a line said a while ago shows as long as a fresh one. cx.log gets the count alone.</summary>
    private static void ToggleNote(ChatWindow win, HeldLines held)
    {
        _store.Toggle(held);
        win.LastScroll = DateTime.UtcNow;
        DirtyAll();
        Rebuild();
        _log?.Info($"[chat] ignore: a note was {(held.Shown ? "opened" : "folded away")} ({held.Count} line(s))");
    }

    /// <summary>The speech-bubble hook asks this for each spoken line while anyone is ignored: whether the speaking
    /// object is an ignored player's creature. A line the engine flags DM shows, so its bubble does too.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static byte OnRustIgnoredSpeaker(uint objectId, int minor)
    {
        try
        {
            if (IgnoreList.DmMinor(minor)) return 0;
            IgnoreList list = _ign.List;
            if (!list.Any || _playerResolver is not { } roster) return 0;
            (string? character, string? account) = roster.OfCreature(objectId);
            return list.Matches(account ?? "", character ?? "") ? (byte)1 : (byte)0;
        }
        // An escaped exception aborts the client: show the bubble rather than lose the game, and say so once.
        catch (Exception e)
        {
            if (_ign.Faults++ == 0) _log?.Info($"[chat] ignore bubble check fault (swallowed): {e}");
            return 0;
        }
    }

    /// <summary>A right press on a portrait still showing in a chat window opens its speaker's menu, one on a note's row shows what the
    /// ignored player said or folds it away, and its release is the chat's too. Anywhere else the right button stays the game's. True
    /// when the chat takes it.</summary>
    private static bool RightPress(bool down, int x, int y)
    {
        if (!down)
        {
            bool taken = _ign.RightTaken;
            _ign.RightTaken = false;
            return taken;
        }
        _ign.RightTaken = false;
        if (_layout == null || _settings.Open) return false;
        int wi = _layout.PressAt(x, y);
        ChatWindow[] wins = _layout.Windows;
        if ((uint)wi < (uint)wins.Length && wins[wi].PortraitAt(x, y, DateTime.UtcNow, out PortraitHit h) >= 0)
        {
            _ign.RightTaken = true;
            OpenSpeakerMenu(wi, h, x, y);
            return true;
        }
        wi = NoteWindowAt(x, y);
        if ((uint)wi >= (uint)wins.Length || wins[wi].NoteAt(x, y, DateTime.UtcNow) is not { } held) return false;
        _ign.RightTaken = true;
        ToggleNote(wins[wi], held);
        return true;
    }

    /// <summary>The speaker's menu: the rows <see cref="SpeakerMenu"/> gives, at least one for any portrait. cx.log says
    /// what a press offered, naming nobody.</summary>
    private static void OpenSpeakerMenu(int winIndex, PortraitHit h, int x, int y)
    {
        Speaker who = Speaker.Of(h, _playerResolver);
        List<SpeakerMenu.Row> rows = SpeakerMenu.For(who, _playerResolver);
        var items = new CascadeItem[rows.Count];
        for (int i = 0; i < items.Length; i++)
            items[i] = new CascadeItem(rows[i].Label, disabled: rows[i].Act == SpeakerMenu.Act.None, tag: new SpeakerPick(rows[i].Act, winIndex, h));
        bool open = _ign.Menu.OpenAt(items, x, y, TextRig.ViewportW, TextRig.ViewportH, OnSpeakerPick, onClosed: OnSpeakerMenuClosed);
        _log?.Info($"[chat] portrait menu: {(open ? "open" : "NOT open, no font")} (offers {string.Join("+", rows.ConvertAll(r => r.Act))}, " +
                   $"self={who.Self} dm={who.Dm} on={who.Id != null} " +
                   $"accounts={(who.Account.Length == 0 ? "unknown" : HiddenAccounts.Hides(who.Account, _playerResolver) ? "hidden" : "shown")})");
        if (!open || _ign.MenuWin == null) return;
        _ign.MenuWin.SuppressChords = true;
        UiHost.BringToFront(_ign.MenuWin);
    }

    private static void OnSpeakerPick(object? tag)
    {
        if (tag is not SpeakerPick p || _layout == null) return;
        if (p.Act == SpeakerMenu.Act.None) return;
        Speaker who = Speaker.Of(p.Line, _playerResolver);
        if (p.Act == SpeakerMenu.Act.Ignore) { Ignore(who); return; }
        if (SaidLost(who)) return;
        if ((uint)p.WinIndex < (uint)_layout.Count) _layout.FocusedIndex = p.WinIndex;
        StartTellTo(who.Player ?? who.Character, who.Id, nameIsPlayer: who.Player != null);
    }

    /// <summary>Say in chat that a tell started from a portrait has nobody to go to (<see cref="HiddenAccounts.Lost"/>).
    /// False, and nothing said, for a speaker a tell still reaches.</summary>
    private static bool SaidLost(Speaker who)
    {
        if (!HiddenAccounts.Lost(who.Player, who.Id, _playerResolver)) return false;
        EchoLocal(SpeakerMenu.LoggedOut + ", so no tell was started.");
        return true;
    }

    /// <summary>Add a speaker to <c>chat.ignore</c> under what takes only them (<see cref="HiddenAccounts.IgnoreBy"/>), once:
    /// one whose lines the list already takes is left as it is. Chat says how long it holds and where to undo it, or that
    /// nobody was ignored.</summary>
    private static void Ignore(Speaker who)
    {
        (string item, bool forNow) = HiddenAccounts.IgnoreBy(who.Character, who.Account, _playerResolver);
        if (item.Length == 0) { EchoLocal(SpeakerMenu.LoggedOut + ", so nobody was ignored."); return; }
        TextList cur = ChatKnobs.Ignore.V;
        if (!IgnoreList.From(cur).Matches(who.Account, who.Character))
            ChatKnobs.Ignore.Set(cur.Add(item));   // Changed runs ApplyIgnore
        string name = who.Character.Length > 0 ? who.Shown : who.Account;
        EchoLocal(forNow
            ? $"Ignoring {name} for now: their chat and the speech over their head are hidden until the server gives them a new code. To undo, open the CX settings menu: Chat, Ignored players, {item}."
            : $"Ignoring {name}: their chat and the speech over their head are hidden. To undo, open the CX settings menu: Chat, Ignored players.");
    }

    private static void DrawSpeakerMenu()
    {
        if (!_ign.Menu.Open) return;
        if (!GameGate.InGame) { CloseSpeakerMenu(); return; }
        _ign.Menu.Draw(_log, TextRig.ViewportW, TextRig.ViewportH);
    }

    private static void OnSpeakerMenuClosed()
    {
        if (_ign.MenuWin != null) _ign.MenuWin.SuppressChords = false;
    }

    private static void CloseSpeakerMenu()
    {
        if (_ign.Menu.Open) _ign.Menu.Close();
        if (_ign.MenuWin != null) _ign.MenuWin.SuppressChords = false;
    }

    /// <summary>The session edge: the menu closes, its skin re-arms for the next module's art.</summary>
    private static void ResetSpeakerMenu()
    {
        CloseSpeakerMenu();
        _ign.Menu.Rearm();
        _ign.RightTaken = false;
    }
}
