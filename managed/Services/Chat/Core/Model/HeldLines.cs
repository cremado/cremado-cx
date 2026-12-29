using System;
using CX.Framework;

namespace CX.Services.Chat.Core;

/// <summary>What a note of <c>chat.ignorenote</c> stands for: the lines one ignored player said on one channel and chat did not show,
/// from the note's own up to their next note. A right press on the note puts them in its place, and another puts the note back
/// (<see cref="ChatStore.Toggle"/>).</summary>
// Fork
public sealed class HeldLines
{
    /// <summary>Lines one note holds; past it the oldest go.</summary>
    public const int Max = 64;

    /// <summary>A line not shown, and whether the store keeps it too, hidden, so that lifting the ignore shows it at its own place.</summary>
    internal readonly record struct Entry(ChatLine Line, bool Stored);

    private volatile Entry[] _lines = Array.Empty<Entry>();   // oldest first; swapped whole, so the draw reads while ingest adds
    private volatile bool _shown;

    /// <summary>The lines stand in the note's place now. <see cref="ChatStore.Toggle"/> sets it.</summary>
    public bool Shown { get => _shown; internal set => _shown = value; }

    /// <summary>The lines held, oldest first.</summary>
    internal Entry[] Lines => _lines;

    public int Count => _lines.Length;

    /// <summary>Hold one line more. Ingest thread only.</summary>
    internal void Add(ChatLine line, bool stored)
    {
        Entry[] old = _lines;
        int from = old.Length >= Max ? old.Length - Max + 1 : 0;
        var next = new Entry[old.Length - from + 1];
        Array.Copy(old, from, next, 0, old.Length - from);
        next[^1] = new Entry(line, stored);
        _lines = next;
    }

    /// <summary>Off-device proof against a hand-written conversation: a note, its lines in its place, the note again; a line that comes
    /// while they show; a line the store keeps too, before and after the ignore is lifted; the room a view needs; the bound.</summary>
    internal static void SelfCheck(Checker check)
    {
        static ChatLine Said(string raw, string who = "", HeldLines? held = null)
            => new(0x001, who, 7u, "", Array.Empty<ColorRun>(), DateTime.UtcNow, raw, default, "", who, who, held);   // not-an-offset: the Talk flag
        static string Seen(ChatStore s, ChatLine[] buf, int skip = 0)
            => string.Join(" ", Array.ConvertAll(buf[..s.View(0xffffffff, null, buf, skip)], l => l.RawText));

        // Ann talks, an ignored player says two things, Ann answers. Views run newest first.
        var store = new ChatStore();
        var buf = new ChatLine[16];
        var held = new HeldLines();
        ChatLine first = Said("one", "Bob"), second = Said("two", "Bob"), note = Said("note", held: held), before = Said("before", "Ann");
        store.Append(before);
        held.Add(first, stored: false);
        store.Append(note);
        held.Add(second, stored: false);
        store.Append(Said("after", "Ann"));
        check.Expect(Seen(store, buf) == "after note before" && store.Room == 3, "a note stands where the lines would have been");
        check.Expect(store.NoteOf(note) == held && store.NoteOf(first) == null && store.NoteOf(before) == null, "the note's row is the one to press");
        int v = store.Version;
        store.Toggle(held);
        check.Expect(held.Shown && store.Version != v && Seen(store, buf) == "after two one before", $"pressed, what they said stands in its place: {Seen(store, buf)}");
        check.Expect(store.Room == 5 && Seen(store, buf, skip: 2) == "one before", "the lines count for the room a view needs, and for the scroll");
        check.Expect(store.NoteOf(first) == held && store.NoteOf(second) == held && store.NoteOf(before) == null, "each of them folds the note again");
        v = store.Version;
        held.Add(Said("three", "Bob"), stored: false);
        store.Grown();
        check.Expect(store.Version != v && Seen(store, buf) == "after three two one before", "a line that comes while they show joins them");
        store.Toggle(held);
        check.Expect(!held.Shown && Seen(store, buf) == "after note before" && store.Room == 3, "pressed again, the note is back");

        // A line the store keeps, hidden: once in the note's place while the ignore holds, once at its own when it is lifted.
        var kept = new ChatStore();
        kept.SetIgnore(IgnoreList.From(new[] { "Bob" }));
        var by = new HeldLines();
        ChatLine line = Said("one", "Bob");
        kept.Append(line);
        by.Add(line, stored: true);
        kept.Append(Said("note", held: by));
        kept.Toggle(by);
        check.Expect(Seen(kept, buf) == "one" && kept.NoteOf(line) == by, "a kept line shows once, in the note's place");
        kept.SetIgnore(null);
        check.Expect(Seen(kept, buf) == "note one" && kept.NoteOf(line) == null, "the ignore lifted, it is back at its own place and the note with it");
        kept.Clear();
        check.Expect(kept.Room == 0 && Seen(kept, buf) == "", "a session's end leaves nothing open");

        var full = new HeldLines();
        for (int i = 0; i < Max + 5; i++) full.Add(Said("n" + i), stored: false);
        check.Expect(full.Count == Max && full.Lines[0].Line.RawText == "n5" && full.Lines[^1].Line.RawText == "n" + (Max + 4),
            "past the bound the oldest go");
    }
}
