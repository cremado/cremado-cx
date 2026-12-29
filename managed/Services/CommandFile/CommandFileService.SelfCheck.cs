using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using CX.Alloy;
using CX.Framework;
using CX.Services.Anim;

namespace CX.Services;

public sealed partial class CommandFileService
{
    /// <summary>The command file off-device. Oracles, all by hand: the parse; a taken file's lines (the 256-line and 64 KB
    /// caps, an unterminated last line); the rules carried out on a throwaway group; and the take on a temporary folder (run
    /// once, a writer holding the file with or without delete sharing waited out, a file from before set aside unrun). A
    /// failure, or a take that could not be checked, stands the channel down for the session.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "CommandFileService.SelfCheck");
        ParseByHand(check);
        LinesByHand(check);
        RulesByHand(check);
        bool took = TakeByHand(check);
        if (!check.Ok) StandDown(log, "CommandFileService.SelfCheck: FAILED", "its self-check failed");
        else if (!took) StandDown(log, "CommandFileService.SelfCheck: the take went unchecked", "its take could not be checked");
        else log.Info("CommandFileService.SelfCheck: passed (parse, line caps, rules, take, held writers, set-aside)");
    }

    /// <summary>The live allow list, after every service has declared its groups and hooked its knobs. By hand: one knob per
    /// render group sets, a key per excluded group is refused, the darkness test is refused by name, post.scale sets at 1 and
    /// not above, every named, server-list and capped key is declared and every named key refused. Then the walk: every knob
    /// outside the groups, typed, a button, named, re-sending, restart-only or driving a ladder is refused. Nothing runs.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void AllowSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "CommandFileService.AllowSelfCheck");
        bool touched = Renderer.Cull.V > 0 | Shadows.Floor.V > 0f | Lighting.Gain.V > 0f | Post.Exposure.V > 0f
                       | AnimKnobs.Distance.V > 0f | EmitterSim.Enabled.V | Fog.Sky.V > 0f;
        IReadOnlyList<KnobGroup> groups = KnobGroup.All;
        foreach (string accept in new[] { "/alloy cull 2", "/shadow floor 0.35", "/light gain 1.2", "/post exposure 1",
                                          "/anim distance 30", "/emitsim enabled 1", "/fog sky 0.5", "/fog cull 0" })
            Allow(check, groups, accept, Act.Set, Why.None);
        foreach (string refuse in new[] { "/general commands 0", "/general cmdfile 0", "/inventory enabled 0", "/fps enabled 1",
                                          "/about updates 1", "/snippets list x", "/quickbar enabled 0", "/tabtarget enabled 0",
                                          "/hotkeys enabled 0", "/nui enabled 0", "/free speed 2", "/chase drive 0",
                                          "/topdown drive 0", "/driving drive 0", "/ui font 12", "/policy", "/settings",
                                          "/crashplease", "/newwin" })
            Allow(check, groups, refuse, Act.Refuse, Why.NotAllowed);
        Allow(check, groups, "/alloy gui 0", Act.Refuse, Why.ServerKey);
        Allow(check, groups, "/light darktest 0", Act.Refuse, Why.Key);
        Allow(check, groups, "/post scale 1.5", Act.Refuse, Why.Cap);
        Allow(check, groups, "/post scale 9", Act.Refuse, Why.Cap);
        Allow(check, groups, "/post scale 1", Act.Set, Why.None);
        Allow(check, groups, "/post scale 0.9", Act.Set, Why.None);
        foreach (string key in ServerKeys) check.Expect(KnobGroup.Find(key) != null, $"the server key {key} names a declared knob");
        foreach ((string key, _) in RefusedKeys)
        {
            Knob? rk = KnobGroup.Find(key);
            check.Expect(rk != null && Decide($"/{rk.Group.Name} {rk.Name} 1", groups, true, AllowedNames, Diagnostics).Act == Act.Refuse,
                         $"the refused key {key} is declared and refused");
        }
        foreach ((string key, _) in Caps) check.Expect(KnobGroup.Find(key) is Knob<float> or Knob<int>, $"the capped key {key} names a number knob");
        Allow(check, groups, "/alloy reset", Act.Refuse, Why.Reset);
        Allow(check, groups, "/alloy framedump", Act.Refuse, Why.Button);
        Allow(check, groups, "/alloy consts", Act.Press, Why.None);
        Allow(check, groups, "/shadow movers", Act.Press, Why.None);
        Allow(check, groups, "/alloy", Act.ReadGroup, Why.None);
        Allow(check, groups, "/fog", Act.ReadGroup, Why.None);
        Allow(check, groups, "/alloy cull", Act.ReadKnob, Why.None);
        foreach (string name in AllowedNames)
        {
            bool declared = false;
            foreach (KnobGroup g in groups) declared |= g.Name == name;
            check.Expect(declared, $"the render group {name} is declared");
        }
        foreach (string key in Diagnostics) check.Expect(KnobGroup.Find(key) is KnobButton, $"the diagnostic {key} names a declared button");
        check.Expect(Array.IndexOf(AllowedNames, General.G.Name) < 0, "the general group is not one the file may set");
        int outside = 0, typed = 0, buttons = 0, refresh = 0, restart = 0, named = 0, ladders = 0, settable = 0;
        foreach (KnobGroup g in groups)
            foreach (Knob k in g.Knobs)
            {
                if (k.Tier == Tier.Hidden) continue;
                Decision d = Decide($"/{g.Name} {k.Name} 1", groups, true, AllowedNames, Diagnostics);
                bool refused = d.Act == Act.Refuse;
                if (Array.IndexOf(AllowedNames, g.Name) < 0) { outside++; check.Expect(refused, $"{k.Key} is outside the render groups and refused (got {d.Act})"); continue; }
                if (ReasonFor(k.Key) != null) { named++; check.Expect(refused, $"{k.Key} is named in the refused keys and is refused (got {d.Act})"); continue; }
                if (k is KnobButton)
                {
                    if (Array.IndexOf(Diagnostics, k.Key) >= 0) continue;
                    buttons++;
                    check.Expect(refused, $"the button {k.Key} is refused (got {d.Act})");
                    continue;
                }
                if (k is KnobLink) continue;
                if (!NumberOrSwitch(k)) { typed++; check.Expect(refused, $"{k.Key} takes text, a list or a colour and is refused (got {d.Act})"); continue; }
                if (CallsRefresh(k.Changed)) { refresh++; check.Expect(refused, $"{k.Key} re-sends capabilities and is refused (got {d.Act})"); continue; }
                if (k.Effect == Effect.Restart) { restart++; check.Expect(refused, $"{k.Key} acts only at the next launch and is refused (got {d.Act})"); continue; }
                if (k.Members != null) { ladders++; check.Expect(refused, $"{k.Key} drives a ladder and is refused (got {d.Act})"); continue; }
                if (d.Act == Act.Set) settable++;
            }
        check.Expect(outside > 0 && settable > 0, $"the walk met knobs on both sides of the list ({outside} outside, {settable} settable)");
        check.Expect(restart > 0, $"the walk met the restart-only knobs ({restart})");
        string ceilings = string.Join(", ", Array.ConvertAll(Caps, c => $"{c.Key} up to {c.Max.ToString(CultureInfo.InvariantCulture)}"));
        if (!check.Ok) StandDown(log, "CommandFileService.AllowSelfCheck: FAILED", "its allow-list check failed");
        else log.Info($"CommandFileService.AllowSelfCheck: passed ({settable} knobs settable in {AllowedNames.Length} render groups; "
                      + $"refused {outside} outside them, {named} named, {typed} text or colour, {buttons} buttons, {refresh} capability, "
                      + $"{restart} restart-only, {ladders} ladder; {Diagnostics.Length} "
                      + $"diagnostics; capped: {ceilings}; {(touched ? "on" : "off")})");
    }

    /// <summary>One live line decided as the oracle says.</summary>
    private static void Allow(Checker check, IReadOnlyList<KnobGroup> groups, string text, Act act, Why why)
    {
        Decision d = Decide(text, groups, true, AllowedNames, Diagnostics);
        check.Expect(d.Act == act && d.Why == why, $"{text} decides {act} {why} (got {d.Act} {d.Why}: {d.Refusal})");
    }

    /// <summary>The channel runs nothing for the rest of the session, and says why.</summary>
    private static void StandDown(ExtenderLog log, string line, string why)
    {
        _s.Refused = why;
        log.Always(line + ": the command file runs nothing this session");
    }

    /// <summary>Oracle, by hand: a bare command takes its line number as id, <c>t17</c> and <c>t18:</c> are ids, a tab reads
    /// as a space, blank and <c>#</c> lines are skipped, and plain text, a bad id and an overlong line are refused.</summary>
    private static void ParseByHand(Checker check)
    {
        bool bare = Parse("  /alloy visbitmap 0 ", 3, out CommandLine a);
        check.Expect(bare && a.Id == "line 3" && a.Text == "/alloy visbitmap 0" && a.Refusal == null,
                     $"a bare command is taken as written, id 'line 3' (got '{a.Id}' '{a.Text}' {a.Refusal})");
        bool idd = Parse("t17 /shadow foldvec 1", 1, out CommandLine b);
        check.Expect(idd && b.Id == "t17" && b.Text == "/shadow foldvec 1" && b.Refusal == null, $"an id comes first (got '{b.Id}' '{b.Text}')");
        bool colon = Parse("t18:\t/alloy\tcull 0", 1, out CommandLine c);
        check.Expect(colon && c.Id == "t18" && c.Text == "/alloy cull 0", $"a colon and tabs (got '{c.Id}' '{c.Text}')");
        check.Expect(!Parse("   ", 1, out _) && !Parse("# a note", 1, out _), "blank and # lines are skipped");
        bool plain = Parse("hello there", 2, out CommandLine d);
        check.Expect(plain && d.Refusal != null && d.Id == "line 2" && d.Text == "hello there",
                     $"plain text is refused whole (got '{d.Id}' '{d.Text}' {d.Refusal})");
        bool badId = Parse("bad$id /alloy x", 1, out CommandLine e);
        check.Expect(badId && e.Refusal != null && e.Refusal.Contains("id"), $"an id with other characters is refused (got {e.Refusal})");
        bool longLine = Parse("/alloy " + new string('x', 600), 1, out CommandLine f);
        check.Expect(longLine && f.Refusal != null && f.Refusal.Contains("longer"), $"an overlong line is refused (got {f.Refusal})");
    }

    /// <summary>Oracle, by hand: 300 lines give 256 commands and one refusal naming the other 44; 5,000 characters cut by the
    /// byte cap give 256, a refusal naming the other 8 (the cut one among them) and the byte refusal; a last line with no
    /// break is refused, a CRLF one is not; a file of notes gives nothing; UTF-16 reads as text.</summary>
    private static void LinesByHand(Checker check)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 300; i++) sb.Append("/alloy visbitmap 0\n");
        List<CommandLine> many = LinesOf(sb.ToString(), false);
        check.Expect(many.Count == 257 && many[255].Refusal == null && many[256].Refusal != null && many[256].Text.StartsWith("44 "),
                     $"300 lines: 256 run and one refusal for 44 (got {many.Count}, last '{many[^1].Text}')");
        List<CommandLine> cut = LinesOf(sb.ToString(0, 5000), true);
        check.Expect(cut.Count == 258 && cut[^1].Refusal != null && cut[^1].Refusal!.Contains("64 KB") && cut[^2].Text.StartsWith("8 "),
                     $"a cut file: 256, the line refusal and the byte refusal (got {cut.Count}, '{cut[^2].Text}')");
        List<CommandLine> tail = LinesOf("g /alloy 7\r\nh /alloy 8", false);
        check.Expect(tail.Count == 2 && tail[0].Refusal == null && tail[0].Text == "/alloy 7" && tail[1].Refusal != null
                     && tail[1].Refusal!.Contains("line break"), "a CRLF line runs; a last line with no break is refused");
        check.Expect(LinesOf("\n# only a note\n\n", false).Count == 0 && LinesOf("", false).Count == 0, "notes and nothing give no line");
        byte[] wide = [0xFF, 0xFE, (byte)'/', 0, (byte)'a', 0, (byte)'\n', 0];
        check.Expect(Decode(wide) == "/a\n" && Decode([0xEF, 0xBB, 0xBF, (byte)'/', (byte)'b']) == "/b", "UTF-16 and a UTF-8 mark decode");
    }

    /// <summary>Oracle, by hand, on a throwaway group allowed by name: a set runs and says what it was; a bad value, a reset and
    /// a text set run nothing; reads report; the button presses only from the given diagnostics; a link, a re-sending knob, a
    /// restart-only knob and a ladder's driver are refused (its member stays put); other groups and a closed gate refuse all;
    /// a server-list knob in a group of its own is refused though its change actions hold no re-send.</summary>
    private static void RulesByHand(Checker check)
    {
        int pinged = 0;
        var g = new KnobGroup("cxcmdfiletest", "Test", "Test", null, null, true, Effect.Live, null, null, "", register: false);
        Knob<bool> gold = g.Toggle("gold", "gold", true, help: "x");
        Knob<string> note = g.Text("note", "note", "a", help: "x");
        Knob<bool> cap = g.Toggle("cap", "cap", true, help: "x", changed: Capabilities.Refresh);
        g.Toggle("boom", "boom", true, help: "x", changed: () => throw new InvalidOperationException("test"));
        g.Button("ping", "ping", () => pinged++, help: "x");
        g.Link("site", "site", "https://example.invalid/");
        Knob<bool> later = g.Toggle("later", "later", true, Tier.User, Effect.Restart, help: "x");
        Knob<int> level = g.Dropdown("level", "level", new[] { 1, 2 }, 1, help: "x");
        Knob<int> rung = g.Slider("rung", "rung", 0, 8, 1, 4, help: "x").Ladder(level, 3, 6);
        KnobGroup[] groups = [g];
        string[] mine = ["cxcmdfiletest"], ping = ["cxcmdfiletest.ping"];
        (bool set, string said) = Run(new CommandLine("t1", "/cxcmdfiletest gold 0", null), groups, true, mine, ping, null);
        check.Expect(set && !gold.V && said.Contains("(was 1)"), $"a set runs and says the old value (got {set} '{said}')");
        (bool bad, _) = Run(new CommandLine("t2", "/cxcmdfiletest gold banana", null), groups, true, mine, ping, null);
        (bool reset, _) = Run(new CommandLine("t3", "/cxcmdfiletest reset", null), groups, true, mine, ping, null);
        (bool text, _) = Run(new CommandLine("t3b", "/cxcmdfiletest note b", null), groups, true, mine, ping, null);
        check.Expect(!bad && !reset && !text && !gold.V && note.V == "a", "a bad value, a reset and a text set run nothing");
        (bool read, string rows) = Run(new CommandLine("t4", "/cxcmdfiletest", null), groups, true, mine, ping, null);
        (bool one, string knob) = Run(new CommandLine("t5", "/cxcmdfiletest gold", null), groups, true, mine, ping, null);
        check.Expect(read && rows.Contains("gold 0") && one && knob.Contains("default 1") && !gold.V, $"reads report (got '{rows}' '{knob}')");
        (bool pressed, _) = Run(new CommandLine("t6", "/cxcmdfiletest ping", null), groups, true, mine, ping, null);
        (bool stray, _) = Run(new CommandLine("t7", "/cxcmdfiletest ping", null), groups, true, mine, Diagnostics, null);
        check.Expect(pressed && !stray && pinged == 1, $"a button presses only from the given list (pressed {pinged})");
        check.Expect(CallsRefresh(cap.Changed) && !CallsRefresh(gold.Changed), "the capability re-send is seen among a knob's calls");
        check.Expect(Decide("/cxcmdfiletest cap 0", groups, true, mine, ping).Why == Why.ServerKey && cap.V, "a knob that re-sends capabilities is refused");
        check.Expect(Decide("/cxcmdfiletest site", groups, true, mine, ping).Why == Why.Link, "a link row is refused");
        check.Expect(Decide("/cxcmdfiletest gold 1", groups, true, AllowedNames, ping).Why == Why.NotAllowed
                     && Decide("/hotkeys bind", groups, true, mine, ping).Why == Why.NotAllowed, "a group off the list is refused by name");
        check.Expect(Decide("/cxcmdfiletest gold 1", groups, false, mine, ping).Why == Why.Gate && !gold.V, "a closed gate refuses every line");
        (bool threw, string why) = Run(new CommandLine("t8", "/cxcmdfiletest boom 0", null), groups, true, mine, ping, null);
        (bool early, string told) = Run(new CommandLine("t9", "/cxcmdfiletest gold 1", "refused at parse"), groups, true, mine, ping, null);
        check.Expect(!threw && why.Contains("threw") && !early && told == "refused at parse" && !gold.V,
                     $"a throwing knob and a parse refusal come back refused (got '{why}' '{told}')");
        (bool restarted, string held) = Run(new CommandLine("t10", "/cxcmdfiletest later 0", null), groups, true, mine, ping, null);
        check.Expect(!restarted && later.V && Decide("/cxcmdfiletest later 0", groups, true, mine, ping).Why == Why.Restart,
                     $"a restart-only knob is refused and keeps its value (got '{held}')");
        int rungWas = rung.V;
        (bool laddered, string moved) = Run(new CommandLine("t11", "/cxcmdfiletest level 2", null), groups, true, mine, ping, null);
        check.Expect(!laddered && level.V == 1 && rung.V == rungWas && Decide("/cxcmdfiletest level 2", groups, true, mine, ping).Why == Why.Ladder
                     && Decide("/cxcmdfiletest rung 5", groups, true, mine, ping).Act == Act.Set,
                     $"a ladder's driver is refused and its member stays put; the member alone sets (got '{moved}')");
        string listed = ServerKeys[0];
        int dot = listed.IndexOf('.');
        var srv = new KnobGroup(listed[..dot], "Test", "Test", null, null, true, Effect.Live, null, null, "", register: false);
        Knob<bool> bare = srv.Toggle(listed[(dot + 1)..], "x", true, help: "x");
        check.Expect(!CallsRefresh(bare.Changed) && Decide($"/{srv.Name} {bare.Name} 0", [srv], true, [srv.Name], ping).Why == Why.ServerKey,
                     $"{listed}, named on the server list, is refused though its own change actions hold no re-send");
    }

    /// <summary>Oracle, by hand, on a temporary folder: a file taken whole and gone, a second take finding nothing, a big one
    /// read to the cap; a writer sharing delete waited out and one not sharing it left in place, each read whole once it
    /// closes; a foreign taken file left alone; a file from before the moment set aside unrun. False after a skip.</summary>
    private static bool TakeByHand(Checker check)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cx-cmdfile-check-{Environment.ProcessId}");
        try
        {
            Directory.CreateDirectory(dir);
            string cmd = Path.Combine(dir, CmdName), taken = Path.Combine(dir, TakenName), stale = Path.Combine(dir, StaleName);
            var t = new TakeState();
            File.WriteAllText(cmd, "a /alloy 1\nb /alloy 2\n");
            string? first = Take(cmd, taken, t, out bool cut, out _);
            check.Expect(first == "a /alloy 1\nb /alloy 2\n" && !cut && !t.Own && !File.Exists(cmd) && !File.Exists(taken),
                         $"a file is taken whole and is gone ('{first}')");
            check.Expect(Take(cmd, taken, t, out _, out _) == null, "a second take finds nothing: no line runs twice");
            var big = new StringBuilder();
            while (big.Length < 70_000) big.Append("/alloy visbitmap 0\n");
            File.WriteAllText(cmd, big.ToString());
            string? capped = Take(cmd, taken, t, out bool over, out _);
            check.Expect(capped != null && over && capped.Length == 65536 && !File.Exists(taken), $"a file past 64 KB is read to the cap ({capped?.Length})");

            string? during, after;
            using (var w = new FileStream(cmd, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                w.Write("c /alloy 3"u8);
                w.Flush();
                during = Take(cmd, taken, t, out _, out _);
                check.Expect(during == null && t.Own && t.Held && File.Exists(taken), "a writer sharing delete: renamed, then waited out");
                w.Write("\n"u8);
            }
            after = Take(cmd, taken, t, out _, out _);
            check.Expect(after == "c /alloy 3\n" && !t.Own && !File.Exists(taken), $"...and read whole once it closes ('{after}')");

            using (var w = new FileStream(cmd, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                w.Write("d /alloy 4\n"u8);
                w.Flush();
                during = Take(cmd, taken, t, out _, out _);
                check.Expect(during == null && !t.Own && File.Exists(cmd), "a writer not sharing delete: left in place");
            }
            after = Take(cmd, taken, t, out _, out _);
            check.Expect(after == "d /alloy 4\n" && !File.Exists(cmd), $"...and taken once it closes ('{after}')");

            File.WriteAllText(taken, "x /alloy 0\n");
            File.WriteAllText(cmd, "y /alloy 0\n");
            string? foreign = Take(cmd, taken, t, out _, out string? said);
            check.Expect(foreign == null && said != null && File.Exists(taken) && File.Exists(cmd), "a taken file not this session's is left alone");
            File.Delete(taken);
            File.SetLastWriteTimeUtc(cmd, DateTime.UtcNow.AddMinutes(-5));
            DateTime before = DateTime.UtcNow.AddMinutes(-1);
            bool moved = SetAside(cmd, stale, before, false, out string? old);
            check.Expect(moved && old == "y /alloy 0\n" && !File.Exists(cmd) && File.Exists(stale), "a file from before is set aside unrun");
            File.WriteAllText(cmd, "z /alloy 0\n");
            bool kept = SetAside(cmd, stale, before, false, out string? none);
            check.Expect(kept && none == null && File.Exists(cmd), "a file written after the moment is left for the take");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            check.Skip($"the temporary folder could not be used ({e.Message})");
            return false;
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
