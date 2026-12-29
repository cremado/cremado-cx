using System;
using System.Collections.Generic;
using CX.Framework;

namespace CX.Services.Chat.Core;

/// <summary>The players whose speech the chatbox hides (<c>chat.ignore</c>), one entry per item. A portrait's menu writes
/// <c>Character (account)</c>, which hides that account under any character, or where the server hides accounts the
/// character or the code alone (<see cref="HiddenAccounts.IgnoreBy"/>). A bare name, typed in the settings menu too, hides
/// a character or an account of that name. Immutable; names compare case-blind.</summary>
public sealed class IgnoreList
{
    /// <summary>The speech an ignore hides: Talk, Tell, Shout, Whisper and Party. A DM-channel line always shows.</summary>
    public const uint SpeechMask = 0x001 | 0x002 | 0x004 | 0x008 | 0x040;   // not-an-offset: chat channel flags

    public static readonly IgnoreList Empty = new(Array.Empty<Entry>());

    /// <summary>One item: as written, its two names (<see cref="Split"/>), and whether its account is only a hidden one's
    /// code (<see cref="IsCode"/>), so its character stands in for good.</summary>
    private readonly record struct Entry(string Full, string Character, string Account, bool Coded);

    private readonly Entry[] _entries;

    private IgnoreList(Entry[] entries) => _entries = entries;

    /// <summary>How many items the list holds.</summary>
    public int Count => _entries.Length;

    /// <summary>True when anyone is ignored; an empty list costs a view nothing.</summary>
    public bool Any => _entries.Length > 0;

    /// <summary>The list <paramref name="items"/> spells; blank items are skipped.</summary>
    public static IgnoreList From(IReadOnlyList<string> items)
    {
        var e = new List<Entry>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            string full = items[i].Trim();
            if (full.Length == 0) continue;
            (string ch, string acct) = Split(full);
            e.Add(new Entry(full, ch, acct, IsCode(acct) && NamesOnePlayer(ch)));
        }
        return e.Count == 0 ? Empty : new IgnoreList(e.ToArray());
    }

    /// <summary><c>Character (account)</c> split at its last <c>" ("</c>; anything else is a bare name with no account.</summary>
    internal static (string Character, string Account) Split(string item)
    {
        int open = item.LastIndexOf(" (", StringComparison.Ordinal);
        if (open <= 0 || item[^1] != ')') return (item, "");
        string ch = item[..open].Trim(), acct = item[(open + 2)..^1].Trim();
        return ch.Length == 0 || acct.Length == 0 ? (item, "") : (ch, acct);
    }

    /// <summary>The item a portrait's menu writes for a speaker: <c>Character (account)</c>, or the one name known.</summary>
    public static string ItemFor(string character, string account)
        => account.Length == 0 ? character : character.Length == 0 ? account : character + " (" + account + ")";

    /// <summary>The account an ignore can be filed under: <paramref name="account"/>, or "" on a server that hides them,
    /// which the local player's own (<paramref name="own"/>) gives away. Such a server shows seven random letters and
    /// digits in an account's place (NWNX Rename), new at each restart if not sooner: an ignore filed under them ends there.</summary>
    public static string LastingAccount(string account, string own) => CodeShaped(account) && CodeShaped(own) ? "" : account;

    /// <summary>The length of the code that stands in for a hidden account.</summary>
    private const int CodeLength = 7;

    private static bool CodeShaped(string s)
    {
        if (s.Length != CodeLength) return false;
        foreach (char c in s) if (!char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    /// <summary><see cref="CodeShaped"/> and no word: a digit, or a capital past the first letter. A name the player wrote
    /// a note into, <c>Bob (ignored)</c>, is no character on a hidden account.</summary>
    private static bool IsCode(string s)
    {
        if (!CodeShaped(s)) return false;
        for (int i = 0; i < s.Length; i++) if (char.IsAsciiDigit(s[i]) || (i > 0 && char.IsAsciiLetterUpper(s[i]))) return true;
        return false;
    }

    /// <summary>The names a server gives any player it hides from the viewer: an ignore by one would hide them all.</summary>
    private static readonly string[] Masks = { "Unknown", "Unseen Presence", "Hooded Figure" };

    /// <summary>Whether <paramref name="character"/> says who a player is: no name the server gives to whoever it hides
    /// (<see cref="Masks"/>, or one it colours).</summary>
    public static bool NamesOnePlayer(string character)
    {
        if (character.Length == 0 || character.Contains("<c", StringComparison.Ordinal)) return false;
        foreach (string mask in Masks) if (Same(character, mask)) return false;
        return true;
    }

    /// <summary>Whether a speaker with these names is ignored. An item with an account takes the speaker by that account
    /// when the speaker's is known, else by its character, which also stands in once the account was only a code; a bare
    /// name takes either name; an item's whole text always takes a character of that exact name.</summary>
    public bool Matches(string account, string character)
    {
        for (int i = 0; i < _entries.Length; i++)
        {
            Entry e = _entries[i];
            if (Same(character, e.Full)) return true;
            if (e.Account.Length == 0) { if (Same(account, e.Full)) return true; continue; }
            if (account.Length > 0 ? Same(account, e.Account) : Same(character, e.Character)) return true;
            if (e.Coded && CodeShaped(account) && Same(character, e.Character)) return true;
        }
        return false;
    }

    /// <summary>Whether a view hides <paramref name="line"/> (<see cref="HidesSpeech"/> on the names it kept).</summary>
    public bool Hides(ChatLine line) => HidesSpeech(line.Channel, line.AccountName, line.SpeakerName);

    /// <summary>Whether ingest drops such a line for good: hidden speech from an account a portrait's item names
    /// exactly. A looser match (a bare name, a character standing in) is kept and only hidden, so lifting it shows it.</summary>
    public bool DropsSpeech(uint channel, string account)
    {
        if ((channel & SpeechMask) == 0 || (channel & InboundChannel.Dm) != 0 || account.Length == 0) return false;
        for (int i = 0; i < _entries.Length; i++)
            if (Same(account, _entries[i].Account)) return true;
        return false;
    }

    /// <summary>Whether a line filed under <paramref name="channel"/> from a speaker with these names is hidden: speech,
    /// nothing the engine flags DM (the DM channel, a DM's talk, whisper or tell), from an ignored speaker.</summary>
    public bool HidesSpeech(uint channel, string account, string character)
        => (channel & SpeechMask) != 0 && (channel & InboundChannel.Dm) == 0
           && (account.Length > 0 || character.Length > 0) && Matches(account, character);

    /// <summary>The server chat minors whose lines the engine flags DM, which always show: a speech bubble on one
    /// shows too, as its line does. A DM's shout is a shout.</summary>
    public static bool DmMinor(int minor)
        => minor is InboundChannel.DmChannel or InboundChannel.DmChannelFromDm or InboundChannel.TalkFromDm
                 or InboundChannel.WhisperFromDm or InboundChannel.TellFromDm;

    private static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Off-device proof against hand-written names: the item form, who a list takes and who it leaves, the
    /// channels it hides, the cfg round trip, and a store view hiding then showing again on an unignore.</summary>
    public static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);
        check.Expect(Split("Bob (acc1)") == ("Bob", "acc1"), "an item splits into its character and account");
        check.Expect(Split("Bob") == ("Bob", ""), "a bare name has no account");
        check.Expect(Split("Al (b) (c)") == ("Al (b)", "c"), "the account is the last bracket");
        check.Expect(Split("Bob ()") == ("Bob ()", "") && Split("(acc)") == ("(acc)", ""), "an empty half leaves the item bare");
        check.Expect(ItemFor("Bob", "acc1") == "Bob (acc1)" && ItemFor("Bob", "") == "Bob" && ItemFor("", "acc1") == "acc1",
                     "a portrait writes Character (account), or the one name it has");

        IgnoreList list = From(new[] { "Bob (acc1)", "  ", "Zed", "Kay (the Brave)" });
        check.Expect(list.Count == 3 && list.Any && !Empty.Any, "blank items are skipped");
        check.Expect(list.Matches("acc1", "Bob") && list.Matches("ACC1", "Rerolled"), "the account is hidden under any character");
        check.Expect(!list.Matches("acc2", "Bob"), "another account's Bob still speaks");
        check.Expect(list.Matches("", "bob"), "with no account known, the character name stands in");
        check.Expect(list.Matches("x", "Zed") && list.Matches("Zed", "Other"), "a bare name takes a character or an account");
        check.Expect(!list.Matches("", "Zedd") && !list.Matches("", ""), "a near name, or no name, is not ignored");
        check.Expect(list.Matches("acc9", "Kay (the Brave)"), "a typed name with brackets still takes that exact character");
        check.Expect(!list.Matches("acc9", "Kay") && list.Matches("", "Kay") && list.Matches("the Brave", "Other"),
                     "and also reads as Kay on account the Brave: another account's Kay speaks, a Kay no account is known for does not");

        // A server that hides accounts: codes and names as one shows them, across logins.
        check.Expect(LastingAccount("vZJ2G8o", "Co17Up0") == "" && LastingAccount("ignored", "Co17Up0") == "",
                     "a code in an account's place is no account, whatever its letters");
        check.Expect(LastingAccount("Velvok", "Co17Up0") == "Velvok" && LastingAccount("vZJ2G8o", "Tester One") == "vZJ2G8o",
                     "an account shown there is one, and so is any on a server that shows yours");
        IgnoreList byName = From(new[] { ItemFor("Moll (ignored)", LastingAccount("vZJ2G8o", "Co17Up0")) });
        check.Expect(byName.Matches("vZJ2G8o", "Moll (ignored)") && byName.Matches("ZYdwfxn", "Moll (ignored)"),
                     "a player ignored there stays ignored after a login gives them a new code");
        check.Expect(!byName.Matches("ZYdwfxn", "Moll") && !byName.Matches("vZJ2G8o", "Other"), "and nobody under another name is");
        IgnoreList coded = From(new[] { "Moll (vZJ2G8o)", "Unknown (8JDwtGz)" });
        check.Expect(coded.Matches("ZYdwfxn", "Moll") && coded.Matches("vZJ2G8o", "Other") && !coded.Matches("Velvok", "Moll"),
                     "an item filed under a code takes its character after that login, but not one on an account that shows");
        check.Expect(coded.Matches("8JDwtGz", "Unknown") && !coded.Matches("ZYdwfxn", "Unknown"), "but never everyone under a hidden player's name");
        check.Expect(NamesOnePlayer("Moll") && !NamesOnePlayer("unknown") && !NamesOnePlayer("Hooded Figure") && !NamesOnePlayer("<cabc>Unseen Presence</c>") && !NamesOnePlayer(""),
                     "a name the server gives to whoever it hides does not say who it is");

        uint[] hidden = { 0x001, 0x002, 0x004, 0x008, 0x040 };
        uint[] shown = { 0x010, 0x020, 0x080, 0x400, 0x402 };
        foreach (uint ch in hidden) check.Expect(list.Hides(Line(ch, "Bob", "acc1")), $"channel 0x{ch:x} from an ignored player is hidden");
        foreach (uint ch in shown) check.Expect(!list.Hides(Line(ch, "Bob", "acc1")), $"channel 0x{ch:x} shows whoever sent it");
        check.Expect(!list.Hides(Line(0x001, "", "")), "a line with no speaker (an NPC, the server) always shows");
        check.Expect(list.HidesSpeech(0x004, "acc1", ""), "a shout with no portrait (another area) is hidden by its account alone");
        check.Expect(list.DropsSpeech(0x004, "ACC1") && !list.DropsSpeech(0x004, "acc2"),
                     "ingest drops speech from an account a portrait ignored, by that account only");
        check.Expect(!list.DropsSpeech(0x001, "Zed") && !list.DropsSpeech(0x001, ""),
                     "a bare name or an unknown account is never dropped: the line is kept and hidden, so lifting it shows it");
        check.Expect(!list.DropsSpeech(0x400, "acc1") && !list.DropsSpeech(0x080, "acc1"), "a DM line or a non-speech line is never dropped");
        var keptShout = new ChatLine(0x004, "", 7u, "", Array.Empty<ColorRun>(), DateTime.UtcNow, "", default, "", "", "Zed");
        check.Expect(list.Hides(keptShout), "a kept shout with no portrait is hidden by its speaker's character");
        check.Expect(DmMinor(0x0e) && DmMinor(0x1e) && DmMinor(0x11) && DmMinor(0x13) && DmMinor(0x14),
                     "a bubble on the DM channel, or a DM's talk, whisper or tell, always shows");
        check.Expect(!DmMinor(0x01) && !DmMinor(0x02) && !DmMinor(0x12) && !DmMinor(-1),
                     "talk, a shout, a DM's shout and a bubble from no chat line are not DM lines");

        string item = ItemFor("Zé", "Zé Ninguém");
        IgnoreList trip = From(TextList.Parse(new TextList(new[] { item, "A|B" }).Format()));
        check.Expect(trip.Matches("Zé Ninguém", "Other") && trip.Matches("", "A|B"), "accents, brackets and | survive cx.cfg");

        var store = new ChatStore();
        store.Append(Line(0x001, "Bob", "acc1", "bob talks"));
        store.Append(Line(0x001, "Ann", "acc2", "ann talks"));
        store.Append(Line(0x400, "Bob", "acc1", "bob on the dm channel"));
        var buf = new ChatLine[8];
        int v0 = store.Version;
        check.Expect(store.View(0xffffffff, null, buf) == 3, "an empty list hides nothing");
        store.SetIgnore(From(new[] { "Bob (acc1)" }));
        int n = store.View(0xffffffff, null, buf);
        check.Expect(store.Version != v0, "an ignore change moves the store version, so every window re-lays its lines");
        check.Expect(n == 2 && buf[0].RawText == "bob on the dm channel" && buf[1].RawText == "ann talks",
                     "the view drops the ignored player's speech and keeps the rest in order");
        check.Expect(store.Hides(Line(0x002, "Bob", "acc1")) && !store.Hides(Line(0x002, "Ann", "acc2")), "the store answers per line");
        int v1 = store.Version;
        store.SetIgnore(Empty);
        check.Expect(store.Version != v1 && store.View(0xffffffff, null, buf) == 3, "an unignore shows the kept lines again");

        log.Info(check.Ok ? "IgnoreList.SelfCheck: passed" : "IgnoreList.SelfCheck: FAILED");
    }

    private static ChatLine Line(uint channel, string character, string account, string raw = "") =>
        new(channel, account, 7u, "", Array.Empty<ColorRun>(), DateTime.UtcNow, raw, default, "", account, character);
}

/// <summary>When a line chat does not show earns a note in its place (<c>chat.ignorenote</c>): once per speaker and
/// channel every <see cref="GapMs"/>, so a burst reads as one note and a spammer cannot flood the window with them.</summary>
public sealed class IgnoreNoteGate
{
    /// <summary>The quiet time between two notes for one speaker on one channel.</summary>
    public const long GapMs = 20_000;

    /// <summary>Speakers kept before the table starts over: a bound, far above the players a server holds.</summary>
    private const int MaxKept = 256;

    private readonly Dictionary<(string Speaker, uint Channel), (long At, HeldLines Held)> _last = new();

    /// <summary>The note's words, after the channel's own tag when it has one; Talk has none, as on a spoken line.</summary>
    public const string Words = "An ignored player said something.";

    /// <summary>Whether a line from <paramref name="speaker"/> on <paramref name="channel"/> at <paramref name="nowMs"/> earns
    /// a note; true takes the slot. Names compare case-blind. Ingest thread only.</summary>
    public bool Due(string speaker, uint channel, long nowMs)
    {
        Hold(speaker, channel, nowMs, out bool due);
        return due;
    }

    /// <summary><see cref="Due"/> in <paramref name="due"/>, and what holds the line: the speaker's last note on the channel, or, when one
    /// is due, the note to come.</summary>
    // Fork
    public HeldLines Hold(string speaker, uint channel, long nowMs, out bool due)
    {
        var key = (speaker.ToUpperInvariant(), channel);
        due = !_last.TryGetValue(key, out (long At, HeldLines Held) last) || nowMs - last.At >= GapMs;
        if (!due) return last.Held;
        if (_last.Count >= MaxKept) _last.Clear();
        var held = new HeldLines();
        _last[key] = (nowMs, held);
        return held;
    }

    /// <summary>The note for a line on <paramref name="channel"/>, given that channel's name (<paramref name="tag"/>, or "").</summary>
    public static string Text(uint channel, string tag)
        => (channel & 0x001) != 0 || tag.Length == 0 ? Words : "[" + tag + "] " + Words;   // not-an-offset: the Talk flag

    /// <summary>Off-device proof against hand-written times: the gap per speaker and channel, case-blind names, the bound,
    /// and the text with and without a tag.</summary>
    public static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "IgnoreNoteGate.SelfCheck");
        var gate = new IgnoreNoteGate();
        check.Expect(gate.Due("Bob", 0x001, 0), "the first line from a speaker earns a note");
        check.Expect(!gate.Due("BOB", 0x001, 19_999), "more from them inside 20 s, in any case, earns none");
        check.Expect(gate.Due("Bob", 0x004, 5_000), "another channel keeps its own note");
        check.Expect(gate.Due("Ann", 0x001, 6_000), "another speaker keeps their own note");
        check.Expect(gate.Due("bob", 0x001, 20_000), "20 s after the last note the next line earns one again");
        var hold = new IgnoreNoteGate();
        HeldLines a = hold.Hold("Bob", 0x001, 0, out bool d0), b = hold.Hold("BOB", 0x001, 19_999, out bool d1), c = hold.Hold("Bob", 0x001, 20_000, out bool d2);
        check.Expect(d0 && !d1 && d2 && ReferenceEquals(a, b) && !ReferenceEquals(a, c) && !ReferenceEquals(c, hold.Hold("Bob", 0x004, 20_001, out _)),
                     "a note holds what its speaker says there up to the next note, and that one starts afresh");
        HeldLines.SelfCheck(check);
        var full = new IgnoreNoteGate();
        for (int i = 0; i < 300; i++) full.Due("p" + i, 0x001, 0);   // p256 finds 256 kept: the table starts over there
        check.Expect(full.Due("p0", 0x001, 1) && !full.Due("p299", 0x001, 1),
                     "past the bound the table starts over rather than growing: a speaker from before it is new again, one after it is still held");
        check.Expect(Text(0x001, "Talk") == "An ignored player said something.", "a talk line's note has no tag");
        check.Expect(Text(0x004, "Shout") == "[Shout] An ignored player said something." && Text(0x002, "") == Words,
                     "another channel's note carries its tag, and no tag when the name is unknown");
        log.Info(check.Ok ? "IgnoreNoteGate.SelfCheck: passed" : "IgnoreNoteGate.SelfCheck: FAILED");
    }
}
