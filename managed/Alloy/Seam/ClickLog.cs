using System.Runtime.CompilerServices;
using CX.Alloy.Db;
using CX.Engine;
using CX.Framework;
using CX.Ui;

namespace CX.Alloy.Seam;

/// <summary><c>alloy.clicklog</c>: one <c>[click]</c> line per left or right press in play on the world or a CX window
/// (one NUI or a stock panel takes is not logged) -- what CX's world pick answered at its pixel, or the window -- and one
/// for a release a CX window took after its press went to the game. Every line also goes to <see cref="KeptName"/>,
/// which outlives cx.log's parts.</summary>
internal static unsafe partial class ClickLog
{
    /// <summary>The line budgets: lines in any one second, then lines in a session for world presses and for what CX
    /// windows took, apart so a busy chat never silences the world presses.</summary>
    internal const int PerSecond = 4, WorldPerSession = 10000, TakenPerSession = 2000;
    /// <summary>The file beside cx.log every line also goes to, and the size past which a launch moves it aside.</summary>
    internal const string KeptName = "clicks.log";
    private const long KeptCap = 8_000_000;
    /// <summary>The budget's window, and how long an armed press waits for its world pick, in milliseconds.</summary>
    private const long WindowMs = 1000, PatienceMs = 1000;
    /// <summary>How far, in pixels, a pick may sit from its press and still be that press's own.</summary>
    private const int Slop = 2;
    /// <summary>SDL's left and right buttons, the two that click the world.</summary>
    private const byte Left = 1, Right = 3;
    /// <summary>The engine object types <c>GetGameobjectHit</c> answers that a line names.</summary>
    private const int TypeGround = 2, TypeCreature = 5, TypeItem = 6, TypePlaceable = 9, TypeDoor = 10;

    /// <summary>One budget's counts: its session cap, lines said, presses dropped since the last line, and the ring of
    /// recent line times.</summary>
    internal sealed class Budget(int perSession)
    {
        public readonly int PerSession = perSession;
        public int Said, Dropped, Next;
        public readonly long[] Recent = new long[PerSecond];
    }

    /// <summary>The armed press (button 0 for none) and the world picks elsewhere while it waits, the cursor-update depth,
    /// the buttons whose press went to the game, the two budgets and the kept file.</summary>
    internal sealed class ClickState
    {
        public int Btn, X, Y, Cursor, Hover, ToGame, Elsewhere, ElseX, ElseY;
        public long At;
        public readonly Budget World = new(WorldPerSession), Taken = new(TakenPerSession);
        public readonly KeptLog Kept = new(KeptName, KeptCap);
    }

    private static readonly ClickState _s = new();

    /// <summary>The engine's per-frame cursor update starts (true) or ends (false); every pick inside it is the hover's.
    /// The Rust cursor hook brackets its own calls (<see cref="RustHost.UiCursorUpdateDepth"/>); this is for a C# one.</summary>
    internal static void Hover(bool on) => _s.Hover += on ? 1 : -1;

    /// <summary>A left or right press no CX window, NUI window or stock panel claimed, on its way to the engine: armed
    /// for its world pick, with the cursor the player saw. A press still waiting is said to have had none.</summary>
    internal static void Arm(byte btn, int x, int y)
    {
        if (!Wanted(btn)) return;
        long now = Clock.System.NowMs;
        if (Volatile.Read(ref _s.Btn) != 0) Unanswered(now, "no world pick at the press before the next press");
        _s.X = x;
        _s.Y = y;
        _s.At = now;
        _s.Elsewhere = 0;
        _s.Cursor = CX.Services.Camera.AimAssist.CursorId();
        Volatile.Write(ref _s.Btn, btn);
    }

    /// <summary>A left or right press no CX window took, so the game has it (a NUI window, a stock panel or the world):
    /// its release is then the game's to see.</summary>
    internal static void ToGame(byte btn)
    {
        if (Wanted(btn)) _s.ToGame |= 1 << btn;
    }

    /// <summary>A left or right press a CX window took, which no world pick will answer: its line names the window.</summary>
    internal static void Taken(byte btn, int x, int y, Window? by)
    {
        if (!Wanted(btn)) return;
        _s.ToGame &= ~(1 << btn);
        if (!Admit(_s.Taken, Clock.System.NowMs)) return;
        Say(_s.Taken, Line(btn, x, y, "taken by " + Describe(by), float.NaN, CX.Services.Camera.AimAssist.CursorId()));
    }

    /// <summary>A release a CX window took, said only when its press went to the game, which then saw the button go down
    /// and never come up. A release whose press a CX window took is that window's own pair.</summary>
    internal static void ReleaseTaken(byte btn, int x, int y, Window? by)
    {
        if (!Released(_s, btn) || !Wanted(btn) || !Admit(_s.Taken, Clock.System.NowMs)) return;
        Say(_s.Taken, Line(btn, x, y, "release taken by " + Describe(by) + " after its press went to the game", float.NaN,
                           CX.Services.Camera.AimAssist.CursorId()));
    }

    /// <summary>A release on its way to the engine: it closes its button's press.</summary>
    internal static void Release(byte btn) => Released(_s, btn);

    /// <summary>Button <paramref name="btn"/> came up: whether its press had gone to the game, which the release closes.
    /// Pure over <paramref name="s"/>, so a check runs it on its own state.</summary>
    internal static bool Released(ClickState s, int btn)
    {
        int bit = 1 << btn;
        bool toGame = (s.ToGame & bit) != 0;
        s.ToGame &= ~bit;
        return toGame;
    }

    /// <summary>Camera slot 13's pick, offered to the armed press: its own when it is a world pick outside the cursor
    /// update at the press's pixel. Every hover and panel pick comes through here, so it is one field read until a press.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Answer(DbId cam, DbId scene, int px, int py, HitKind kind, DbId hit, int part, nint info)
    {
        if (Volatile.Read(ref _s.Btn) == 0 || _s.Hover > 0 || RustHost.UiCursorUpdateDepth() > 0) return;
        Answered(cam, scene, px, py, kind, hit, part, info);
    }

    /// <summary>The armed press's line from its own pick: what it hit, the box-pick margin the cast used and the cursor
    /// at the press, then the object's id and model (and the record the ray hit, when the pick answered for another),
    /// the pick's pixel and its delay. A world pick elsewhere is counted.</summary>
    private static void Answered(DbId cam, DbId scene, int px, int py, HitKind kind, DbId hit, int part, nint info)
    {
        if (DbCamera.ViewAngleOf(cam) <= 0f || !SceneDb.Scenes.Valid(scene) || !SceneDb.SceneIsWorld[scene.Index]) return;
        long now = Clock.System.NowMs;
        if (now - _s.At > PatienceMs)
        {
            Unanswered(now, FormattableString.Invariant($"no world pick at the press within {PatienceMs} ms"));
            return;
        }
        SeamFrame.Viewport(out _, out float vy, out _, out float vh);
        if (!AtPress(px, py, _s.X, _s.Y, (int)MathF.Round(vy + vh)))
        {
            _s.Elsewhere++;
            _s.ElseX = px;
            _s.ElseY = py;
            return;
        }
        int btn = _s.Btn;
        Volatile.Write(ref _s.Btn, 0);
        if (!Renderer.ClickLog.V || !Admit(_s.World, now)) return;
        float margin = info == 0 ? float.NaN : new CHitInfo(info).BoxOnly != 0 ? SeamHit.BoxMargin.X : 0f;
        string what = What(kind, hit, part, info, out string tail);
        Say(_s.World, Line(btn, _s.X, _s.Y, what, margin, _s.Cursor)
            + FormattableString.Invariant($";{tail} pick ({px},{py}) +{now - _s.At} ms"));
    }

    /// <summary>Is a pick at (<paramref name="px"/>,<paramref name="py"/>) the press's at (<paramref name="x"/>,<paramref name="y"/>)?
    /// The same column within <see cref="Slop"/>, and the same row counted from the top or, as GL counts, up from the
    /// bottom of a frame <paramref name="height"/> rows tall. Pure, so a check runs it on literals.</summary>
    internal static bool AtPress(int px, int py, int x, int y, int height)
        => Math.Abs(px - x) <= Slop && (Math.Abs(py - y) <= Slop || Math.Abs(py - (height - y)) <= Slop);

    /// <summary>The armed press had no world pick of its own: said once, with the last world pick elsewhere, and disarmed.</summary>
    private static void Unanswered(long now, string why)
    {
        int btn = _s.Btn;
        Volatile.Write(ref _s.Btn, 0);
        if (btn == 0 || !Renderer.ClickLog.V || !Admit(_s.World, now)) return;
        if (_s.Elsewhere > 0)
            why += FormattableString.Invariant($"; {_s.Elsewhere} world pick(s) elsewhere, the last at ({_s.ElseX},{_s.ElseY})");
        Say(_s.World, Line(btn, _s.X, _s.Y, why, float.NaN, _s.Cursor));
    }

    /// <summary>What a pick hit, as a line names it: an object's name and the engine type a click reads off the hit
    /// (<c>GetGameobjectHit</c>), a static record by its model, the ground plane, or nothing. An object's id and model,
    /// and the record the ray hit when the pick answered for another, go to <paramref name="tail"/>, else empty.</summary>
    private static string What(HitKind kind, DbId hit, int part, nint info, out string tail)
    {
        tail = "";
        if (kind == HitKind.None) return "none (nothing hit)";
        string model = SceneDb.Objects.Valid(hit) ? SceneDb.ObjModel[hit.Index]?.Name ?? "-" : "-";
        if (kind != HitKind.Object) return model == "-" ? "the ground plane" : $"static \"{model}\"";
        nint obj = 0;
        int type = info != 0 && EngineFn.GetGameobjectHit != null ? EngineFn.GetGameobjectHit(info, &obj) : 0;
        uint oid = obj == 0 ? 0u : new CNWCObject(obj).Id;
        string name = oid == 0 ? "" : Native.ObjectName(oid);
        tail = FormattableString.Invariant($" oid 0x{oid:x}, model {model},") + Via(hit, part);
        return $"object \"{(name.Length == 0 ? model : name)}\" ({ClassOf(type)})";
    }

    /// <summary>The record the ray hit, as <c> via MODEL,</c>, when the pick answered for another (a rider for the
    /// creature it rides, a grafted piece for its body); empty when it answered for the record it hit.</summary>
    private static string Via(DbId hit, int part)
    {
        if ((uint)part >= (uint)SceneDb.MaxParts || !SceneDb.Parts.LiveAt(part)) return "";
        DbId by = SceneDb.PartObj[part];
        if (by.Value == hit.Value || !SceneDb.Objects.Valid(by)) return "";
        return " via " + (SceneDb.ObjModel[by.Index]?.Name ?? "-") + ",";
    }

    /// <summary>An engine object type as a line names it.</summary>
    internal static string ClassOf(int type) => type switch
    {
        TypeCreature => "creature",
        TypePlaceable => "placeable",
        TypeDoor => "door",
        TypeItem => "item",
        TypeGround => "ground",
        0 => "no game object",
        _ => FormattableString.Invariant($"type {type}"),
    };

    /// <summary>One press's line, <c>[click] btn N at (x,y): what, margin M m, cursor C</c>. A NaN
    /// <paramref name="margin"/> leaves the margin out; a <paramref name="cursor"/> of 0, unreadable, reads <c>-</c>.</summary>
    internal static string Line(int btn, int x, int y, string what, float margin, int cursor)
    {
        string m = float.IsNaN(margin) ? "" : FormattableString.Invariant($", margin {margin:F2} m");
        string c = cursor == 0 ? "-" : FormattableString.Invariant($"{cursor}");
        return FormattableString.Invariant($"[click] btn {btn} at ({x},{y}): {what}{m}, cursor {c}");
    }

    /// <summary>Whether one more line fits at <paramref name="now"/> ms: fewer than <see cref="PerSecond"/> in the second
    /// before it and fewer than its session cap in all. A line that fits is counted, and one a full second refuses is
    /// counted as dropped; pure over <paramref name="s"/>, so a check runs it on its own clock.</summary>
    internal static bool Admit(Budget s, long now)
    {
        if (s.Said >= s.PerSession) return false;
        if (s.Said >= PerSecond && now - s.Recent[s.Next] < WindowMs)
        {
            s.Dropped++;
            return false;
        }
        s.Recent[s.Next] = now;
        s.Next = (s.Next + 1) % PerSecond;
        s.Said++;
        return true;
    }

    /// <summary>Write an admitted line to cx.log and the kept file, with the presses its budget dropped since its last
    /// line and, on the budget's last line, word that its kind goes quiet.</summary>
    private static void Say(Budget b, string line)
    {
        if (b.Dropped > 0) line += FormattableString.Invariant($" [{b.Dropped} press(es) before this one not logged]");
        b.Dropped = 0;
        if (b.Said == b.PerSession) line += " [the session's last line of this kind]";
        KnobGroup.Log?.Info(line);
        if (_s.Kept.Write(line) is { } why) KnobGroup.Log?.Info($"[click] {KeptName}: {why}; click lines go to cx.log only now");
    }

    /// <summary>Logging is on, Alloy answers the world picks, the player is in play, and the button is left or right.</summary>
    private static bool Wanted(byte btn) => (btn is Left or Right) && Renderer.ClickLog.V && Renderer.On && GameGate.InGame;

    /// <summary>A CX window as a line names it: the type declaring its press handler, then its rect.</summary>
    private static string Describe(Window? w)
        => w == null ? "a CX window" : FormattableString.Invariant($"the CX window {Owner(w)} ({w.X:F0},{w.Y:F0} {w.W:F0}x{w.H:F0})");

    /// <summary>The type declaring a window's press handler, past any compiler-made closure type; <c>window</c> when it
    /// has none or reflection cannot say. A window carries no name of its own.</summary>
    private static string Owner(Window w)
    {
        try
        {
            Type? t = w.OnMouseButton?.Method.DeclaringType;
            while (t is { DeclaringType: not null } && t.Name.StartsWith('<')) t = t.DeclaringType;
            return t?.Name ?? "window";
        }
        catch (Exception) { return "window"; }
    }
}
