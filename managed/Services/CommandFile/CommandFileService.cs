using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using CX.Framework;

namespace CX.Services;

/// <summary>CX knob sets from a file, with no keystroke: a background thread takes <c>cx_cmd.txt</c> beside cx.cfg once no
/// writer holds it (renamed, then opened alone and deleted on close, so no line runs twice) and queues its lines; the game
/// thread runs each after the present. Only number and on/off sets and reads in the render groups, and two log-only
/// diagnostics, run; nothing reaches chat or the server. Results: cx_cmd.out, cx.log.</summary>
public sealed partial class CommandFileService : IExtenderService
{
    /// <summary>The command file, the name it is taken under, and the results file, beside cx.cfg.</summary>
    internal const string CmdName = "cx_cmd.txt", TakenName = "cx_cmd.taken", OutName = "cx_cmd.out";
    /// <summary>Where a command file left from before the session or written while the channel was off is set aside.</summary>
    internal const string StaleName = "cx_cmd.stale", TakenStaleName = "cx_cmd.taken.stale";
    /// <summary>Milliseconds between polls of the command file.</summary>
    private const int PollMs = 250;
    /// <summary>The most lines one file runs, the longest line taken, and the most bytes read of one file.</summary>
    internal const int MaxLines = 256, MaxChars = 512, MaxBytes = 64 * 1024;

    /// <summary>One line taken from the file: its id (the given one, or <c>line N</c>), the command as written, and why it
    /// was refused before it reached the game thread (null: it may run).</summary>
    internal readonly record struct CommandLine(string Id, string Text, string? Refusal);

    /// <summary>The files' paths, fixed at Initialize from the folder cx.cfg was read from.</summary>
    private sealed record FilePaths(string Cmd, string Taken, string Out, string Stale, string TakenStale);

    /// <summary>The take across polls: this session renamed the command file and has not read it yet, and the last try
    /// found a writer still holding it.</summary>
    internal sealed class TakeState
    {
        public bool Own, Held;
    }

    /// <summary>The channel's session: the lines waiting for the game thread, the result lines waiting for the watcher, the
    /// take, the files, why the channel stands down, and what the watcher last said.</summary>
    private sealed class CommandFileState
    {
        public readonly ConcurrentQueue<CommandLine> Pending = new();
        public readonly ConcurrentQueue<string> Results = new();
        public readonly TakeState Take = new();
        public ExtenderLog? Log;
        public FilePaths? Paths;
        /// <summary>Why the channel runs nothing this session (a self-check failed), or null.</summary>
        public volatile string? Refused;
        /// <summary>The watcher last saw the channel off: the next poll with it on sets aside what was there.</summary>
        public bool WasOff;
        /// <summary>Files last written before this moment are set aside unrun before the next take; null when none is due.</summary>
        public DateTime? StaleBefore;
        public string? LastNote, LastFail;
    }

    private static readonly CommandFileState _s = new();

    public void Initialize(ExtenderLog log, HookService hooks)
    {
        CommandFileState s = _s;
        s.Log = log;
        FrameRegistry.Global.Register(FramePhase.PostPresent, 50, Drain, "CommandFile.drain", log);
        if (!EngineLink.InClient()) return;
        string? dir = Path.GetDirectoryName(Settings.Path);
        if (string.IsNullOrEmpty(dir)) dir = Path.GetDirectoryName(EngineLink.ConfigPath(Settings.FileName)) ?? ".";
        s.Paths = new FilePaths(Path.Combine(dir, CmdName), Path.Combine(dir, TakenName), Path.Combine(dir, OutName),
                                Path.Combine(dir, StaleName), Path.Combine(dir, TakenStaleName));
        s.StaleBefore = DateTime.UtcNow;
        s.WasOff = !General.CmdFile.V;
        new Thread(Watch) { IsBackground = true, Name = "cx-cmdfile", Priority = ThreadPriority.BelowNormal }.Start();
        log.Info($"CommandFile: watching {s.Paths.Cmd} (general.cmdfile {(General.CmdFile.V ? "on" : "off")}"
                 + (s.Refused != null ? $", STANDING DOWN: {s.Refused}" : "") + $"); results to {OutName}");
    }

    /// <summary>The game thread's share, once a frame after the present: every queued line run or refused, its result queued
    /// for the watcher. A frame with nothing queued pays one queue test.</summary>
    private static void Drain()
    {
        CommandFileState s = _s;
        if (s.Pending.IsEmpty) return;
        string? off = s.Refused != null ? $"the command file stands down this session: {s.Refused}"
                    : General.CmdFile.V ? null : "general.cmdfile was turned off before this line ran";
        IReadOnlyList<KnobGroup> groups = KnobGroup.All;
        while (s.Pending.TryDequeue(out CommandLine c))
        {
            (bool ok, string text) = off is { } why ? (false, why)
                                   : Run(in c, groups, General.Commands.V, AllowedNames, Diagnostics, s.Log);
            Report(s, c.Id, c.Text, ok ? "ok" : "refused", text);
        }
    }

    /// <summary>One result: a line for the results file, and a <c>[cmd]</c> line in cx.log.</summary>
    private static void Report(CommandFileState s, string id, string command, string verdict, string text)
    {
        string flat = Flat(text);
        s.Results.Enqueue($"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}\t{Flat(id)}\t{Flat(command)}\t{verdict}\t{flat}");
        s.Log?.Info($"[cmd] file {id}: {command} -> {(verdict == "ok" ? "" : verdict.ToUpperInvariant() + ": ")}"
                    + (flat.Length > 240 ? flat[..240] : flat));
    }

    /// <summary>One line of the file, its tabs read as spaces. Blank and <c>#</c> lines are skipped (false). A first word
    /// followed by a command is its id (letters, digits and <c>_ . -</c>, at most 32, a closing colon dropped), else the id
    /// is <c>line N</c>; a line that is not then a command starting with a slash comes back with its refusal set.</summary>
    internal static bool Parse(string raw, int lineNo, out CommandLine line)
    {
        line = default;
        string s = raw.Replace('\t', ' ').Trim();
        if (s.Length == 0 || s[0] == '#') return false;
        string id = "line " + lineNo, text = s;
        int sp = s.IndexOf(' ');
        if (s[0] != '/' && sp > 0 && s[(sp + 1)..].TrimStart().StartsWith('/'))
        {
            string tok = s[..sp];
            if (tok.EndsWith(':')) tok = tok[..^1];
            if (!IdOk(tok)) { line = new CommandLine(id, Clip(s), "the id may hold only letters, digits, _ . - (at most 32)"); return true; }
            id = tok;
            text = s[(sp + 1)..].TrimStart();
        }
        if (text.Length > MaxChars) { line = new CommandLine(id, Clip(text), $"longer than {MaxChars} characters"); return true; }
        if (text.Length < 2 || text[0] != '/') { line = new CommandLine(id, Clip(text), "not a command: a command starts with /"); return true; }
        line = new CommandLine(id, text, null);
        return true;
    }

    /// <summary>Whether <paramref name="id"/> is a usable id: 1 to 32 letters, digits, <c>_</c>, <c>.</c> or <c>-</c>.</summary>
    private static bool IdOk(string id)
    {
        if (id.Length == 0 || id.Length > 32) return false;
        foreach (char ch in id) if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-')) return false;
        return true;
    }

    /// <summary>The lines of a taken file, in order: at most <see cref="MaxLines"/> commands, then one refusal for the rest.
    /// A last line with no line break may be cut short and is refused, as is one the byte cap cut (<paramref name="cut"/>),
    /// with one more refusal for the bytes past the cap.</summary>
    internal static List<CommandLine> LinesOf(string text, bool cut)
    {
        var list = new List<CommandLine>();
        int start = 0, lineNo = 0, over = 0;
        while (start < text.Length)
        {
            int nl = text.IndexOf('\n', start);
            string raw = nl >= 0 ? text[start..nl] : text[start..];
            start = nl >= 0 ? nl + 1 : text.Length;
            lineNo++;
            if (!Parse(raw, lineNo, out CommandLine c)) continue;
            if (nl < 0) c = c with { Refusal = cut ? $"cut short by the {MaxBytes / 1024} KB a file may hold" : "no line break at its end, so it may be cut short" };
            if (list.Count >= MaxLines) { over++; continue; }
            list.Add(c);
        }
        if (over > 0) list.Add(new CommandLine("cap", $"{over} more line(s)", $"past the {MaxLines} lines one file may run"));
        if (cut) list.Add(new CommandLine("cap", "the rest of the file", $"past the {MaxBytes / 1024} KB a file may hold, so not read"));
        return list;
    }

    /// <summary>A line cut to 80 characters for a refusal's echo.</summary>
    private static string Clip(string s) => s.Length > 80 ? s[..80] + "..." : s;

    /// <summary>Text on one line: line breaks and tabs become " | " and spaces, so the results file stays one record a line.</summary>
    private static string Flat(string s) => s.Replace("\r\n", " | ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');

    /// <summary>The watcher: every poll, the queued results appended to the results file, then, with the channel on, what
    /// was left from before set aside and the command file taken. Each step's new failure is logged, and polling goes on.</summary>
    private static void Watch()
    {
        Affinity.ClearThis();
        CommandFileState s = _s;
        FilePaths p = s.Paths!;
        while (true)
        {
            BlockingWait.Sleep(PollMs, "the command file's poll: a background thread, nothing waits on it");
            try { if (!s.Results.IsEmpty) WriteResults(s, p.Out); }
            catch (Exception e) { Fail(s, "the results file", e); }
            try { PollTake(s, p); }
            catch (Exception e) { Fail(s, "the command file", e); }
        }
    }

    /// <summary>One poll's take: nothing while the channel is off; after it comes on (and at the session's start), first set
    /// aside unrun what was left from before; then the command file taken and its lines queued.</summary>
    private static void PollTake(CommandFileState s, FilePaths p)
    {
        if (!General.CmdFile.V || s.Refused != null) { s.WasOff = true; return; }
        if (s.WasOff) { s.WasOff = false; s.StaleBefore = DateTime.UtcNow; }
        if (s.StaleBefore is DateTime before)
        {
            if (!StalePass(s, p, before)) return;
            s.StaleBefore = null;
        }
        string? text = Take(p.Cmd, p.Taken, s.Take, out bool cut, out string? note);
        if (note != null) Note(s, note);
        if (text == null) return;
        s.LastNote = null;
        List<CommandLine> lines = LinesOf(text, cut);
        if (lines.Count == 0) Report(s, "-", "", "refused", "the taken file held no command line");
        foreach (CommandLine c in lines) s.Pending.Enqueue(c);
    }

    /// <summary>Set aside, unrun, what was there before <paramref name="before"/>: any taken file (a crash's, or this
    /// session's from before the channel went off) and a command file last written by then. False while a writer holds one:
    /// nothing is taken until both are dealt with.</summary>
    private static bool StalePass(CommandFileState s, FilePaths p, DateTime before)
    {
        if (!SetAside(p.Taken, p.TakenStale, before, true, out string? taken))
        {
            Note(s, $"{TakenName} is held and cannot be set aside yet; nothing is taken until it is");
            return false;
        }
        s.Take.Own = false;
        s.Take.Held = false;
        ReportStale(s, taken, TakenStaleName, "a taken file left unrun from before");
        if (!SetAside(p.Cmd, p.Stale, before, false, out string? cmd))
        {
            Note(s, $"{CmdName} from before is held and cannot be set aside yet; nothing is taken until it is");
            return false;
        }
        ReportStale(s, cmd, StaleName, "written before the game started or while general.cmdfile was off");
        return true;
    }

    /// <summary>Move <paramref name="path"/> to <paramref name="to"/>, unrun, when it was last written by
    /// <paramref name="before"/> (whenever, with <paramref name="any"/>): <paramref name="text"/> is what it held, null when
    /// nothing moved. False when a writer holds it.</summary>
    internal static bool SetAside(string path, string to, DateTime before, bool any, out string? text)
    {
        text = null;
        if (!File.Exists(path) || (!any && File.GetLastWriteTimeUtc(path) > before)) return true;
        try { File.Move(path, to, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        try { text = File.ReadAllText(to); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = ""; }
        return true;
    }

    /// <summary>A set-aside file's lines as stale results, so whoever waits on the results file hears of them.</summary>
    private static void ReportStale(CommandFileState s, string? text, string name, string why)
    {
        if (text == null) return;
        List<CommandLine> lines = LinesOf(text, false);
        s.Log?.Always($"CommandFile: set aside {name} unrun, {lines.Count} line(s): {why}");
        foreach (CommandLine c in lines) Report(s, c.Id, c.Text, "stale", $"set aside as {name}, never run: {why}");
    }

    /// <summary>Take the command file whole, once nobody holds it: renamed to <paramref name="taken"/> (a writer without
    /// delete sharing makes that fail), then opened alone and deleted on close (a writer with it makes that fail; the taken
    /// file waits for the next poll). Null when nothing was read; <paramref name="note"/> says why, when that matters.</summary>
    internal static string? Take(string cmd, string taken, TakeState t, out bool cut, out string? note)
    {
        cut = false;
        note = null;
        if (!t.Own)
        {
            if (File.Exists(taken)) { note = $"a {TakenName} this session did not take is in the folder; it is left alone"; return null; }
            if (!File.Exists(cmd)) return null;
            try { File.Move(cmd, taken); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            t.Own = true;
        }
        try
        {
            using var fs = new FileStream(taken, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
            byte[] buf = new byte[MaxBytes + 1];
            int n = 0, r;
            while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
            cut = n > MaxBytes;
            t.Own = false;
            t.Held = false;
            return Decode(buf.AsSpan(0, cut ? MaxBytes : n));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            t.Own = false;
            t.Held = false;
            note = "the taken command file went before it was read; none of its lines ran";
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!t.Held) note = $"a writer still holds the command file ({e.Message}); it runs once they close it";
            t.Held = true;
            return null;
        }
    }

    /// <summary>A file's bytes as text: UTF-8, or UTF-16 where a byte-order mark says so.</summary>
    internal static string Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b[3..]);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b[2..]);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b[2..]);
        return Encoding.UTF8.GetString(b);
    }

    /// <summary>Say <paramref name="note"/> in cx.log unless it is what the watcher said last.</summary>
    private static void Note(CommandFileState s, string note)
    {
        if (note == s.LastNote) return;
        s.LastNote = note;
        s.Log?.Always("CommandFile: " + note);
    }

    /// <summary>A step of the poll threw: said once per distinct failure, and the watcher polls on.</summary>
    private static void Fail(CommandFileState s, string what, Exception e)
    {
        string msg = $"{what}: {e.GetType().Name} ({e.Message})";
        if (msg == s.LastFail) return;
        s.LastFail = msg;
        s.Log?.Always($"CommandFile: {msg}; polling on");
    }

    /// <summary>Append every queued result line to <paramref name="path"/>, shared so a reader can follow it.</summary>
    private static void WriteResults(CommandFileState s, string path)
    {
        using var w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                                       new UTF8Encoding(false)) { NewLine = "\n" };
        while (s.Results.TryDequeue(out string? line)) w.WriteLine(line);
    }
}
