using System;
using System.Collections.Generic;
using System.Globalization;
using CX.Framework;

namespace CX.Services;

public sealed partial class CommandFileService
{
    /// <summary>What a line may do: be refused, read a group's rows or one knob, set a knob, or press a diagnostic.</summary>
    internal enum Act : byte { Refuse, ReadGroup, ReadKnob, Set, Press }

    /// <summary>Why a line was refused, so the self-checks can tell one refusal from another.</summary>
    internal enum Why : byte { None, Gate, NotAGroup, NotAllowed, Reset, UnknownKnob, Button, Link, Type, Restart, Key, Cap, ServerKey, Ladder }

    /// <summary>One line's verdict: what it does or why not, the group and knob it names, the value a set takes, and the
    /// refusal's text.</summary>
    internal readonly record struct Decision(Act Act, Why Why, KnobGroup? Group, Knob? Knob, string Value, string Refusal);

    /// <summary>The only groups the file may touch, each with why its knobs stay inside CX's renderer. Every other group
    /// (the interface, chat, input, camera, server and general ones) is refused whole.</summary>
    internal static readonly (string Group, string Reason)[] AllowedGroups =
    [
        ("alloy", "the renderer's own switches, budgets and cuts; alloy.gui and any knob that re-sends capabilities are refused apart"),
        ("shadow", "shadow maps, casters and their cuts: what the frame draws, nothing it sends"),
        ("light", "light brightness, reach and the light lists the frame shades with"),
        ("post", "render scale, exposure, bloom and the other image stages after the scene"),
        ("anim", "procedural animation of what is drawn (foot placement, sway, the pose cuts); no input, no packet"),
        ("emitsim", "the particle simulation the frame draws"),
        ("fog", "the fog's colour, density and height, and the cull of fully fogged parts and grass from the draw lists (the CPU "
              + "picks never read it); its master is a member of the quality ladder, not its driver"),
    ];

    /// <summary>The names of <see cref="AllowedGroups"/>, for the lookups.</summary>
    internal static readonly string[] AllowedNames = NamesOf(AllowedGroups);

    /// <summary>Knobs whose change re-sends CX's capabilities to the server even where their own change actions do not show
    /// it (the call is hooked from elsewhere). A knob whose change actions hold <see cref="Capabilities.Refresh"/> is
    /// refused too, named here or not.</summary>
    internal static readonly string[] ServerKeys = ["alloy.gui"];

    /// <summary>Knobs in an allowed group whose change still reaches past the renderer some other way (the game's own
    /// tests, sounds, files), each with why; a switch that turns such a knob's effect on or off is named too. Every
    /// restart-only knob is refused as well (it is kept in cx.cfg and acts only at the next launch), and so is a knob that
    /// drives a ladder (its set moves other knobs with it).</summary>
    internal static readonly (string Key, string Reason)[] RefusedKeys =
    [
        ("light.darktest", "drives the game's darkness test and darkvision"),
        ("anim.footsteps", "plays sounds"),
        ("anim.record", "writes files"),
        ("anim.enabled", "switches the procedural animations, and with them the footstep sounds and the leg recorder"),
        ("anim.stride", "switches the footstep sounds, which play only where it plants a foot"),
        ("alloy.clicklog", "writes clicks.log, which is kept across launches"),
    ];

    /// <summary>Knobs the file may set only up to a ceiling: render scale past 1 costs more than the frame was built for.</summary>
    internal static readonly (string Key, float Max)[] Caps = [("post.scale", 1f)];

    /// <summary>The only buttons the file presses: each writes lines to cx.log and changes no pixel, the constants and the movers
    /// dumps.</summary>
    internal static readonly string[] Diagnostics = ["alloy.consts", "shadow.movers"];

    /// <summary>The capability re-send, as a knob's change would hold it.</summary>
    private static readonly Action RefreshCall = Capabilities.Refresh;

    private static string[] NamesOf((string Group, string Reason)[] groups)
    {
        var names = new string[groups.Length];
        for (int i = 0; i < groups.Length; i++) names[i] = groups[i].Group;
        return names;
    }

    /// <summary>Decide <paramref name="text"/>, running nothing: a set of a number or on/off knob, or a read, in one of the
    /// <paramref name="allowed"/> groups, or a press of one of <paramref name="diagnostics"/>; everything else is refused,
    /// as is every line while <paramref name="gateOpen"/> is false (<c>general.commands</c> off).</summary>
    internal static Decision Decide(string text, IReadOnlyList<KnobGroup> groups, bool gateOpen, string[] allowed, string[] diagnostics)
    {
        string line = text.Trim().ToLowerInvariant();
        if (!gateOpen) return Refuse(Why.Gate, "chat commands are off (general.commands 0), so the file runs nothing either");
        int sp = line.IndexOf(' ');
        string name = sp < 0 ? line : line[..sp], args = sp < 0 ? "" : line[(sp + 1)..].Trim();
        if (name.Length < 2 || name[0] != '/') return Refuse(Why.NotAGroup, "not a command: a command starts with /");
        string gname = name[1..];
        if (Array.IndexOf(allowed, gname) < 0)
            return Refuse(Why.NotAllowed, $"the file sets only the render groups ({string.Join(", ", allowed)}); {name} is not one");
        KnobGroup? g = null;
        foreach (KnobGroup x in groups) if (x.Name == gname) { g = x; break; }
        if (g == null) return Refuse(Why.NotAGroup, $"{name} is not declared in this session");
        if (args.Length == 0) return new Decision(Act.ReadGroup, Why.None, g, null, "", "");
        string[] a = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (a[0] == "reset") return Refuse(Why.Reset, $"a reset sets every {g.Name} knob at once; the file sets them one at a time");
        Knob? k = g.Get(a[0]);
        if (k == null || k.Tier == Tier.Hidden) return Refuse(Why.UnknownKnob, $"[{g.Name}] has no knob \"{a[0]}\"");
        if (k is KnobButton)
            return Array.IndexOf(diagnostics, k.Key) >= 0 ? new Decision(Act.Press, Why.None, g, k, "", "")
                 : Refuse(Why.Button, $"{k.Key} is a button, and the file presses only {string.Join(", ", diagnostics)}");
        if (k is KnobLink) return Refuse(Why.Link, $"{k.Key} is a link row, not a setting");
        if (a.Length < 2) return new Decision(Act.ReadKnob, Why.None, g, k, "", "");
        if (!NumberOrSwitch(k)) return Refuse(Why.Type, $"{k.Key} takes text, a list or a colour; the file sets numbers and on/off only");
        if (ReachesServer(k)) return Refuse(Why.ServerKey, $"changing {k.Key} re-sends CX's capabilities to the server, so the file leaves it alone");
        if (k.Effect == Effect.Restart)
            return Refuse(Why.Restart, $"{k.Key} acts only at the next launch and is kept in cx.cfg, so the file leaves it alone");
        string? because = ReasonFor(k.Key);
        if (because != null) return Refuse(Why.Key, $"{k.Key} {because}, so the file leaves it alone");
        if (k.Members != null) return Refuse(Why.Ladder, $"{k.Key} moves other knobs with it; the file sets them one at a time");
        if (Over(k, a[1], out float max))
            return Refuse(Why.Cap, $"{k.Key} above {max.ToString(CultureInfo.InvariantCulture)} costs more than the frame was built for; "
                                 + $"the file sets it up to {max.ToString(CultureInfo.InvariantCulture)} only");
        return new Decision(Act.Set, Why.None, g, k, a[1], "");
    }

    /// <summary>Why <paramref name="key"/> is in <see cref="RefusedKeys"/>, or null when it is not.</summary>
    internal static string? ReasonFor(string key)
    {
        foreach ((string k, string reason) in RefusedKeys) if (k == key) return reason;
        return null;
    }

    /// <summary>Does <paramref name="value"/> pass <paramref name="k"/>'s ceiling in <see cref="Caps"/>, read the way the
    /// knob itself would read it (a slider clamps to its range first)? A value the knob cannot read is not over: the set
    /// then fails on its own and changes nothing. A capped knob that is not a number knob always counts as over.</summary>
    internal static bool Over(Knob k, string value, out float max)
    {
        foreach ((string key, float m) in Caps)
        {
            if (key != k.Key) continue;
            max = m;
            if (k is Knob<float> f) return f.TryParse(value, out float v) && !(v <= m);
            if (k is Knob<int> n) return n.TryParse(value, out int iv) && !(iv <= m);
            return true;
        }
        max = 0f;
        return false;
    }

    private static Decision Refuse(Why why, string text) => new(Act.Refuse, why, null, null, "", text);

    /// <summary>Is <paramref name="k"/> an on/off or a number knob (a toggle, a slider, a number dropdown)?</summary>
    internal static bool NumberOrSwitch(Knob k) => k is Knob<bool> or Knob<int> or Knob<float>;

    /// <summary>Does a change of <paramref name="k"/> reach the server: named in <see cref="ServerKeys"/>, or holding
    /// <see cref="Capabilities.Refresh"/> among its change actions?</summary>
    internal static bool ReachesServer(Knob k) => Array.IndexOf(ServerKeys, k.Key) >= 0 || CallsRefresh(k.Changed);

    /// <summary>Is <see cref="Capabilities.Refresh"/> one of <paramref name="a"/>'s calls?</summary>
    internal static bool CallsRefresh(Action? a)
    {
        if (a == null) return false;
        foreach (Delegate d in a.GetInvocationList())
            if (d.Equals(RefreshCall)) return true;
        return false;
    }

    /// <summary>Carry out a verdict: whether it ran, and the reply (what chat would echo) or the refusal.</summary>
    internal static (bool Ok, string Text) Execute(in Decision d)
    {
        KnobGroup? g = d.Group;
        Knob? k = d.Knob;
        switch (d.Act)
        {
            case Act.ReadGroup when g != null:
                return (true, $"[{g.Name}] {g.Report()}");
            case Act.ReadKnob when g != null && k != null:
                return (true, $"[{g.Name}] {k.Name} {k.Format()} (default {k.FormatDefault()}), takes {k.RangeText()}");
            case Act.Press when g != null && k is KnobButton b:
                b.Press();
                return (true, $"[{g.Name}] {k.Name}: its lines go to cx.log");
            case Act.Set when g != null && k != null:
            {
                string was = k.Format();
                if (!k.Parse(d.Value)) return (false, $"[{g.Name}] {k.Name}: \"{d.Value}\" is not {k.RangeText()}");
                return (true, $"[{g.Name}] {k.Name} {k.Format()} (was {was})");
            }
            default:
                return (false, d.Refusal.Length > 0 ? d.Refusal : "refused");
        }
    }

    /// <summary>Decide and carry out one line. A set or press is written to cx.log before it runs, so a crash names the
    /// line it followed; a handler that throws comes back refused.</summary>
    internal static (bool Ok, string Text) Run(in CommandLine c, IReadOnlyList<KnobGroup> groups, bool gateOpen, string[] allowed,
                                               string[] diagnostics, ExtenderLog? log)
    {
        if (c.Refusal != null) return (false, c.Refusal);
        Decision d = Decide(c.Text, groups, gateOpen, allowed, diagnostics);
        if (d.Act is Act.Set or Act.Press) log?.AlwaysNow($"CommandFile: running {c.Id}: {c.Text}");
        try { return Execute(in d); }
        catch (Exception e) { return (false, $"{c.Text} threw {e.GetType().Name}: {e.Message}"); }
    }
}
