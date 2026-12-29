using System;
using System.Globalization;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy.Db;

// Fork (Issues Log #410). A material opts in with `parameter int kiltCloak 0` in its .mtr and `uniform int kiltCloak;` in its
// stage, and then reads:
//   -1 (Bare) where CX draws it on a body that wears no cloak: the material's own content row;
//   the cloak's model number (p??_cloak_NNN; 1 when the name gives none) where the body wears one: a row of the object's
//   own (OwnRow);
//   its own .mtr value, 0, wherever CX is not the one drawing it (a client without CX, the engine's skinmesh path under
//   alloy.ownskin=0) or alloy.kiltcloak is off.
// The answer is worked out from the attach graph where a part stages and a row fills; the attach and death edges (Attached,
// ObjectDied) only mark the objects that must ask again. A cloak and a robe are each a gob of their own, attached to the body or
// to a piece grafted on it, so "the body" is a composition: the record at the top of the piece owners, and every piece under it.
// #471b: an edge can go unheard, and then a kilt keeps the answer of its last ask (12-26: another player's kilt drew -1, no push,
// over cloak 153's fur collar in two areas, with no line in cx.log). So the edges are no longer the only askers: Audit walks
// the kilts twice a second and asks again any whose row disagrees with the body it is on now, and a cloak the rider lists do not
// reach is still read off the cloak list (FromCloakList). Each repair says what it found in cx.log.
/// <summary>Tells a kilt's content stage whether its wearer has a cloak on: <see cref="Bare"/> for none, else the cloak's model
/// number, which reaches the stage in a content row of the object's own (<see cref="OwnRow"/>). Engine-free: the self-check
/// drives it on hand-built objects.</summary>
internal static class CloakWatch
{
    /// <summary>The uniform a material opts in with, spelled exactly as its <c>.mtr</c> line and its stage declare it
    /// (the engine binds a parameter to the uniform its name spells, case for case).</summary>
    internal const string Param = "kiltCloak";

    /// <summary>No value from CX: the lane keeps what the material and the server state.</summary>
    internal const int None = int.MinValue;

    /// <summary>CX draws it, and the body wears no cloak.</summary>
    internal const int Bare = -1;

    /// <summary>Riders one walk reads off one object before it gives up. A body carries a handful (head, cloak, robe,
    /// what it wields, its effects); a list this long is corrupt.</summary>
    private const int RiderWalkCap = 256;

    private static bool On => Renderer.KiltCloak.Boot;

    /// <summary>The value the content row of object <paramref name="obj"/> (a <see cref="DbId.Value"/>; 0 for the
    /// material's own row) carries in a <see cref="Param"/> lane.</summary>
    internal static int ValueFor(uint obj) => On ? Compute(obj) : None;

    /// <summary>What a kilt's row is filled with beside its material: the values the server set on object <paramref name="obj"/>
    /// (0: the material's own row), and CX's answers over them. <paramref name="chest"/>: the material declares
    /// <see cref="ChestWatch.Param"/> too. The switch off adds nothing.</summary>
    internal static IReadOnlyList<Seam.MaterialParams.ContentOverride>? Over(
        IReadOnlyList<Seam.MaterialParams.ContentOverride>? set, uint obj, bool chest)
        => WithAnswers(set, ValueFor(obj), chest ? ChestWatch.ValueFor(obj) : ChestWatch.None);

    /// <summary><paramref name="set"/> with CX's answers behind it. The fill (<c>cx_core::alloy::db::content_rows</c>) takes the
    /// last value that names a parameter, and only for a parameter the <c>.mtr</c> declares, so neither the server nor a
    /// material that did not opt in has a say.</summary>
    internal static IReadOnlyList<Seam.MaterialParams.ContentOverride>? WithAnswers(
        IReadOnlyList<Seam.MaterialParams.ContentOverride>? set, int cloak, int chest)
    {
        if (cloak == None && chest == ChestWatch.None) return set;
        var all = new List<Seam.MaterialParams.ContentOverride>((set?.Count ?? 0) + 2);
        if (set != null) all.AddRange(set);
        if (cloak != None) all.Add(new("", Param, cloak.ToString(CultureInfo.InvariantCulture)));
        if (chest != ChestWatch.None) all.Add(new("", ChestWatch.Param, chest.ToString(CultureInfo.InvariantCulture)));
        return all;
    }

    /// <summary><see cref="ValueFor"/> with the switch on.</summary>
    internal static int Compute(uint obj)
    {
        if (obj == 0) return Bare;
        DbId id = new(obj);
        if (!SceneDb.Objects.Valid(id)) return Bare;
        int n = FindCloak(id, 0);
        if (n <= 0)
        {
            SayMissed(id, -1);   // fork #471: an own row (the server's values hold one) that reads -1
            n = Bare;
        }
        NoteFilled(obj, n);   // fork #471b: what the object's own row now carries, for the audit
        return n;
    }

    /// <summary>Does a part of <paramref name="obj"/> on recipe <paramref name="recipe"/> need a content row of its own?
    /// Only on a material that declares <see cref="Param"/>, on a body that wears a cloak: every bare body shares the
    /// material's row, which reads <see cref="Bare"/>.</summary>
    internal static bool OwnRow(int recipe, DbId obj)
    {
        if (!On || obj.IsNull || DrawRecipe.Mtr(recipe) is not { DeclaresCloak: true } || !SceneDb.Objects.Valid(obj))
            return false;
        NoteKilt(obj);   // fork #471b: the audit asks it again if no edge does
        if (FindCloak(obj, 0) > 0) return true;
        SayMissed(obj, recipe);   // fork #471: the material's row reads -1
        return false;
    }

    /// <summary><see cref="SceneDb.PieceLink"/>'s edge, after the write. A grafted piece can be what joins a kilt to its
    /// cloak (a robe riding the piece, or a cloak riding it) with no attach edge between them, so what came in with the
    /// piece asks again, and the whole composition does when a cloak came in with it. Game thread.</summary>
    internal static void PieceLinked(DbId parent, DbId piece)
    {
        // fork #471: a kilt that asked before the graft kept -1 (no push) with its cloak on
        if (!On || !SceneDb.Objects.Valid(parent) || !SceneDb.Objects.Valid(piece)) return;
        MarkBody(ReaskFrom(parent, piece), 0, 0);
    }

    /// <summary>Where <see cref="PieceLinked"/> starts asking again: the top of the composition when a cloak rides the
    /// piece or anything under it, else the piece.</summary>
    private static DbId ReaskFrom(DbId parent, DbId piece) => OnBody(piece, 0, 0) != 0 ? Root(parent) : piece;

    /// <summary>Records one miss walk visits before it gives up: a creature is a few dozen, so this bounds a corrupt
    /// graph, not a real one.</summary>
    private const int MissWalkCap = 512;

    // fork #471: the log line's gate, one for the session (its lock makes it safe from the GUI's reads too)
    private static readonly MissGate _missGate = new();

    /// <summary>A kilt object that reads <see cref="Bare"/>: when its creature carries a cloak where
    /// <see cref="FindCloak"/> does not look, one cx.log line names both and the records the walk went from, as often
    /// as <see cref="MissGate"/> lets it. <paramref name="recipe"/> is the part's recipe, -1 for an own row's fill.</summary>
    private static void SayMissed(DbId obj, int recipe)
    {
        if (Missed(obj, out DbId top) is not { } cloak
            || !_missGate.Due(obj.Value, Environment.TickCount64, out long held)) return;
        DbId root = Root(obj), ride = SceneDb.ObjAttachTo[obj.Index];
        string row = recipe >= 0 ? $"{DrawRecipe.Mtr(recipe)?.Name}, the material's row" : "its own row";
        string rideName = SceneDb.Objects.Valid(ride) ? $"o={ride.Index} '{NameOf(ride.Index)}'" : "none";
        Seam.Facade.Log?.Always($"CloakWatch: o={obj.Index} '{NameOf(obj.Index)}' ({row}) reads no cloak (kiltCloak -1, no "
            + $"push), yet the creature it is on (o={top.Index} '{NameOf(top.Index)}') carries '{cloak}' where the walk does "
            + $"not look: it went from the composition root o={root.Index} '{NameOf(root.Index)}' and the ride {rideName}"
            + (held > 0 ? $"; {held} more such miss(es) held back since the last line" : "") + ". Fork #471.");
    }

    /// <summary>The cloak <paramref name="obj"/>'s creature carries where <see cref="FindCloak"/> does not look (a
    /// rider's rider, a piece's own name), or null when there is none or <see cref="FindCloak"/> finds one. The creature
    /// (<paramref name="top"/>): up the rides and piece owners, the highest record the game calls one, else the top.</summary>
    private static string? Missed(DbId obj, out DbId top)
    {
        top = obj;
        if (!SceneDb.Objects.Valid(obj) || FindCloak(obj, 0) > 0) return null;
        DbId at = obj, creature = (SceneDb.ObjFlags[obj.Index] & ObjFlag.Creature) != 0 ? obj : default;
        for (int d = 0; d < 4 * SceneDb.PieceDepthCap; d++)
        {
            DbId up = SceneDb.ObjAttachTo[at.Index];
            DbId next = SceneDb.Objects.Valid(up) ? up : SceneDb.PieceOwner(at);
            if (!SceneDb.Objects.Valid(next)) break;
            at = next;
            if ((SceneDb.ObjFlags[at.Index] & ObjFlag.Creature) != 0) creature = at;
        }
        top = creature.IsNull ? at : creature;
        int left = MissWalkCap;
        return AnyCloak(top, 0, ref left);
    }

    /// <summary>Any cloak's model name under <paramref name="m"/>: its riders, theirs, and its pieces, bounded in depth
    /// and in the records visited (<paramref name="left"/>).</summary>
    private static string? AnyCloak(DbId m, int depth, ref int left)
    {
        if (!SceneDb.Objects.Valid(m) || depth > 2 * SceneDb.PieceDepthCap || --left < 0) return null;
        int steps = 0;
        for (int k = SceneDb.FirstRider(m.Index); k != 0 && steps < RiderWalkCap; k = SceneDb.NextRider(k - 1), steps++)
        {
            int o = k - 1;
            if (!SceneDb.Objects.LiveAt(o) || SceneDb.ObjAttachTo[o].Value != m.Value) continue;
            string? nm = NameOf(o);
            if (CloakNumber(nm) != 0) return nm;
            if (AnyCloak(SceneDb.Objects.IdAt(o), depth + 1, ref left) is { } deeper) return deeper;
        }
        foreach (DbId c in SceneDb.Pieces(m))
        {
            string? nm = NameOf(c.Index);
            if (CloakNumber(nm) != 0) return nm;
            if (AnyCloak(c, depth + 1, ref left) is { } deeper) return deeper;
        }
        return null;
    }

    /// <summary>When a kilt that reads no cloak earns its cx.log line: once per kilt object every <see cref="GapMs"/>,
    /// and at most <see cref="PerMinute"/> lines a minute in all; the misses it holds back are counted into the next
    /// line.</summary>
    internal sealed class MissGate   // fork #513: ChestWatch's repair line goes through the audit's gate too
    {
        /// <summary>The quiet time between two lines about one kilt object.</summary>
        internal const long GapMs = 30_000;

        /// <summary>Lines one minute may carry, all objects together: a crowd loading in costs a handful.</summary>
        internal const int PerMinute = 10;

        /// <summary>Objects kept before the table starts over: a bound, far above the kilts one scene holds.</summary>
        private const int MaxKept = 256;

        private readonly object _sync = new();
        private readonly Dictionary<uint, long> _last = new();
        private long _windowAt = long.MinValue, _held;
        private int _inWindow;

        /// <summary>Whether a miss of object <paramref name="obj"/> at <paramref name="nowMs"/> is said; true takes the
        /// slot and hands back the misses held back since the last line said.</summary>
        internal bool Due(uint obj, long nowMs, out long held)
        {
            lock (_sync)
            {
                held = 0;
                if (_windowAt == long.MinValue || nowMs - _windowAt >= 60_000) { _windowAt = nowMs; _inWindow = 0; }
                if (_inWindow >= PerMinute || (_last.TryGetValue(obj, out long at) && nowMs - at < GapMs))
                {
                    _held++;
                    return false;
                }
                if (_last.Count >= MaxKept) _last.Clear();
                _last[obj] = nowMs;
                _inWindow++;
                held = _held;
                _held = 0;
                return true;
            }
        }
    }

    /// <summary>The number a cloak model's name carries: <c>pmd0_cloak_224</c> is 224 (case-blind, as resrefs are). A
    /// cloak whose name gives no number, or 0, is 1; anything that is not a cloak is 0.</summary>
    internal static int CloakNumber(string? model)
    {
        if (string.IsNullOrEmpty(model)) return 0;
        int at = model.IndexOf("_cloak_", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return 0;
        int n = 0, digits = 0;
        for (int i = at + 7; i < model.Length && digits < 7 && char.IsAsciiDigit(model[i]); i++, digits++)
            n = n * 10 + (model[i] - '0');
        return n > 0 ? n : 1;
    }

    internal static string? NameOf(int o) => SceneDb.ObjSeamModelName[o] ?? SceneDb.ObjModel[o]?.Name;   // fork #513: ChestWatch reads names the same way

    /// <summary>The cloak worn by the body <paramref name="obj"/> belongs to, 0 for none: its own composition first (a
    /// body, or a piece grafted on one), then the composition it rides (a robe). <paramref name="skip"/> is a cloak on
    /// its way out, already counted gone.</summary>
    internal static int FindCloak(DbId obj, uint skip)
    {
        DbId root = Root(obj);
        int n = OnBody(root, skip, 0);
        if (n != 0) return n;
        DbId up = SceneDb.ObjAttachTo[obj.Index];
        DbId upRoot = SceneDb.Objects.Valid(up) ? Root(up) : default;
        if (!upRoot.IsNull && (n = OnBody(upRoot, skip, 0)) != 0) return n;
        // fork #471b: the rider lists are the quick way, not the only one: a cloak riding the body is on it
        return FromCloakList(obj, root, upRoot, skip);
    }

    /// <summary>The record at the top of <paramref name="obj"/>'s composition, up the piece owners.</summary>
    internal static DbId Root(DbId obj)   // fork #513: ChestWatch walks the same composition
    {
        for (int d = 0; d < SceneDb.PieceDepthCap; d++)
        {
            DbId owner = SceneDb.PieceOwner(obj);
            if (owner.IsNull) break;
            obj = owner;
        }
        return obj;
    }

    /// <summary>A cloak riding <paramref name="m"/> or any piece under it.</summary>
    private static int OnBody(DbId m, uint skip, int depth)
    {
        int n = OnRiders(m, skip);
        if (n != 0 || depth >= SceneDb.PieceDepthCap) return n;
        foreach (DbId c in SceneDb.Pieces(m))
            if ((n = OnBody(c, skip, depth + 1)) != 0) return n;
        return 0;
    }

    private static int OnRiders(DbId m, uint skip)
    {
        int steps = 0;
        for (int k = SceneDb.FirstRider(m.Index); k != 0 && steps < RiderWalkCap; k = SceneDb.NextRider(k - 1), steps++)
        {
            int o = k - 1;
            if (!SceneDb.Objects.LiveAt(o) || SceneDb.ObjAttachTo[o].Value != m.Value) continue;
            if (skip != 0 && SceneDb.Objects.IdAt(o).Value == skip) continue;
            int n = CloakNumber(NameOf(o));
            if (n != 0) return n;
        }
        return 0;
    }

    /// <summary><see cref="SceneDb.SetAttachTo"/>'s edge, after the write: <paramref name="child"/> left
    /// <paramref name="was"/> for <paramref name="now"/> (either may be null). A cloak re-asks the kilts of the bodies
    /// it left and joined; anything else joining a body re-asks its own (a robe put on over a cloak). Game thread.</summary>
    internal static void Attached(int child, DbId was, DbId now)
    {
        bool cloak = CloakNumber(NameOf(child)) != 0;
        // fork #471b: the cloak list, kept whatever the switch says (a cloak put on while it is off is still worn)
        if (cloak && SceneDb.Objects.LiveAt(child)) NoteCloak(SceneDb.Objects.IdAt(child).Value, SceneDb.Objects.Valid(now));
        if (!On || was.Value == now.Value) return;
        if (cloak)
        {
            if (SceneDb.Objects.Valid(was)) MarkBody(Root(was), 0, 0);
            if (SceneDb.Objects.Valid(now)) MarkBody(Root(now), 0, 0);
            return;
        }
        if (SceneDb.Objects.Valid(now) && SceneDb.Objects.LiveAt(child)) Mark(SceneDb.Objects.IdAt(child), 0);
    }

    /// <summary>The record is going (<c>TexSeam.ObjectDied</c>, while its model name and its ride still read): its own
    /// rows go back, and a cloak's death re-asks the body it hung on, with the cloak counted gone. Game thread.</summary>
    internal static void ObjectDied(DbId obj)
    {
        if (!SceneDb.Objects.Valid(obj)) return;
        Forget(obj.Value);   // fork #471b: out of the kilt and cloak lists, with its last answer
        if (!On) return;
        ContentTable.FreeObject(obj.Value);
        if (CloakNumber(NameOf(obj.Index)) == 0) return;
        DbId up = SceneDb.ObjAttachTo[obj.Index];
        if (SceneDb.Objects.Valid(up)) MarkBody(Root(up), obj.Value, 0);
    }

    /// <summary>Every object of the composition under <paramref name="m"/>, and everything riding one that is not a
    /// cloak itself, asks again.</summary>
    private static void MarkBody(DbId m, uint skip, int depth)
    {
        Mark(m, skip);
        int steps = 0;
        for (int k = SceneDb.FirstRider(m.Index); k != 0 && steps < RiderWalkCap; k = SceneDb.NextRider(k - 1), steps++)
        {
            int o = k - 1;
            if (!SceneDb.Objects.LiveAt(o) || SceneDb.ObjAttachTo[o].Value != m.Value || CloakNumber(NameOf(o)) != 0) continue;
            Mark(SceneDb.Objects.IdAt(o), skip);
        }
        if (depth >= SceneDb.PieceDepthCap) return;
        foreach (DbId c in SceneDb.Pieces(m)) MarkBody(c, skip, depth + 1);
    }

    /// <summary>One object whose kilt parts must ask again: with no cloak on its body its row goes back (unless the
    /// server's own values hold it), with one its row fills again; its parts re-stage either way, which is where a
    /// part picks its row (<see cref="DrawRecipe.ContentRowFor(int, DbId)"/>). The server's
    /// <c>SetMaterialParam</c> edge does the same two steps.</summary>
    private static void Mark(DbId obj, uint skip)
    {
        if (!Declares(obj)) return;
        if (FindCloak(obj, skip) == 0 && !Seam.MaterialParams.HasContent(obj)) ContentTable.FreeObject(obj.Value);
        else ContentTable.TouchObject(obj.Value);
        Seam.MaterialParams.TouchParts(obj);
    }

    /// <summary>Does a seated part of <paramref name="obj"/> draw a material that declares <see cref="Param"/>? A part
    /// not seated yet picks its row when it seats, from the graph as it is then.</summary>
    private static bool Declares(DbId obj)
    {
        int first = SceneDb.ObjPartFirst[obj.Index], count = SceneDb.ObjPartCount[obj.Index];
        for (int p = first; p < first + count; p++)
        {
            int r = SceneDb.PartRecipe[p];
            if (r >= 0 && DrawRecipe.Mtr(r) is { DeclaresCloak: true }) return true;
        }
        return false;
    }

    // ---- fork #471b: the kilts and cloaks CX has seen, and the audit that asks a kilt again when no edge did ----

    /// <summary>How often <see cref="Audit"/> walks the kilts it knows. Twice a second is well inside the time a player
    /// takes to look at one, and a pass is a few dozen objects.</summary>
    internal const long AuditMs = 500;

    /// <summary>Kilts one pass looks at, at most; a crowd is a few dozen.</summary>
    private const int AuditCap = 512;

    /// <summary>Entries a list keeps before it starts over (the next asks, attaches and fills fill it again).</summary>
    private const int ListCap = 8192;

    /// <summary>What a pass found about one kilt object.</summary>
    internal enum AuditVerdict
    {
        /// <summary>Its row agrees with the body it is on.</summary>
        Agree,
        /// <summary>Its body wears a cloak and it draws the material's row (-1, no push): the 12-26 case.</summary>
        MaterialRowUnderCloak,
        /// <summary>It has a row of its own, last filled with another answer than the body's now.</summary>
        StaleValue,
        /// <summary>It kept a row of its own with no cloak on its body and no server values.</summary>
        OwnRowNoCloak,
    }

    /// <summary>The lists and counts, one owner (a reset replaces it). Its lock also covers reads from a row fill.</summary>
    private sealed class AuditState
    {
        internal readonly object Sync = new();
        /// <summary>Objects a part on a declaring material asked from (<see cref="OwnRow"/>).</summary>
        internal readonly HashSet<uint> Kilts = new();
        /// <summary>Cloak objects the attach edge saw riding something (<see cref="Attached"/>).</summary>
        internal readonly HashSet<uint> Cloaks = new();
        /// <summary>Each object's own row's last fill (<see cref="Compute"/>'s answer).</summary>
        internal readonly Dictionary<uint, int> Filled = new();
        internal readonly List<uint> Pass = new();
        internal long LastPassMs = long.MinValue;
        internal long Repairs, ListReads;
        /// <summary>The self-check's hand-built objects say nothing in cx.log.</summary>
        internal bool Quiet;
    }

    private static readonly AuditState _audit = new();

    // fork #471b: the repair lines' gate, apart from the miss line's
    private static readonly MissGate _repairGate = new();

    private static void NoteKilt(DbId obj)
    {
        lock (_audit.Sync)
        {
            if (_audit.Kilts.Count >= ListCap) _audit.Kilts.Clear();
            _audit.Kilts.Add(obj.Value);
        }
    }

    private static void NoteCloak(uint cloak, bool riding)
    {
        lock (_audit.Sync)
        {
            if (!riding) { _audit.Cloaks.Remove(cloak); return; }
            if (_audit.Cloaks.Count >= ListCap) _audit.Cloaks.Clear();
            _audit.Cloaks.Add(cloak);
        }
    }

    private static void NoteFilled(uint obj, int value)
    {
        int? was;
        bool quiet;
        lock (_audit.Sync)
        {
            if (_audit.Filled.Count >= ListCap) _audit.Filled.Clear();
            was = _audit.Filled.TryGetValue(obj, out int w) ? w : null;
            _audit.Filled[obj] = value;
            quiet = _audit.Quiet;
        }
        if (!quiet && FillSays(was, value)) SayFilled(new DbId(obj), was, value);
    }

    /// <summary>Does a fill earn its cx.log line: the object's first fill, or one that changes its answer.</summary>
    internal static bool FillSays(int? was, int now) => was != now;

    // fork #471c: the fill line's gate, apart from the miss and repair lines'
    private static readonly MissGate _fillGate = new();

    // fork #471c
    /// <summary>One cx.log line naming the kiltCloak a kilt object's own row now carries, when it first fills
    /// or its answer changes, as often as <see cref="MissGate"/> lets it (12-24 to 12-27: three reports of a
    /// strap over another player's fur were read as "CX gave -1" when it had given 235, which no line said).</summary>
    private static void SayFilled(DbId obj, int? was, int now)
    {
        if (!_fillGate.Due(obj.Value, Environment.TickCount64, out long held)) return;
        Seam.Facade.Log?.Always($"CloakWatch: o={obj.Index} '{NameOf(obj.Index)}' fills kiltCloak {now}"
            + (now > 0 ? $" (its body wears cloak {now})" : " (no cloak found)")
            + (was is int w ? $", was {w}" : ", its first fill")
            + (held > 0 ? $"; {held} line(s) held back" : "") + ". Fork #471c.");
    }

    private static void Forget(uint obj)
    {
        lock (_audit.Sync)
        {
            _audit.Kilts.Remove(obj);
            _audit.Cloaks.Remove(obj);
            _audit.Filled.Remove(obj);
        }
        ChestWatch.Forget(obj);   // fork #513: its chest fill goes with it
    }

    /// <summary>A cloak riding the composition <paramref name="root"/> or <paramref name="upRoot"/> (a rider of the record
    /// or of a piece under it, as <see cref="OnBody"/> counts them) that the rider walk did not reach, read off the
    /// cloaks the attach edge saw, each checked where it rides now. 0 for none.</summary>
    private static int FromCloakList(DbId asker, DbId root, DbId upRoot, uint skip)
    {
        int found = 0, at = -1;
        lock (_audit.Sync)
        {
            if (_audit.Cloaks.Count == 0) return 0;
            List<uint>? gone = null;
            foreach (uint c in _audit.Cloaks)
            {
                DbId id = new(c);
                if (!SceneDb.Objects.Valid(id)) { (gone ??= new()).Add(c); continue; }
                if (c == skip) continue;
                int n = CloakNumber(NameOf(id.Index));
                if (n == 0) { (gone ??= new()).Add(c); continue; }
                DbId ride = SceneDb.ObjAttachTo[id.Index];
                if (!SceneDb.Objects.Valid(ride)) continue;
                uint rr = Root(ride).Value;
                if (rr != root.Value && (upRoot.IsNull || rr != upRoot.Value)) continue;
                found = n;
                at = id.Index;
                break;
            }
            if (gone != null) foreach (uint c in gone) _audit.Cloaks.Remove(c);
            if (found != 0) _audit.ListReads++;
        }
        if (found != 0) SayListRead(asker, at);
        return found;
    }

    /// <summary>One cx.log line when a kilt's cloak came off the cloak list because the rider walk missed it.</summary>
    private static void SayListRead(DbId asker, int cloak)
    {
        if (_audit.Quiet || !_repairGate.Due(asker.Value, Environment.TickCount64, out long held)) return;
        DbId ride = SceneDb.ObjAttachTo[cloak];
        long reads;
        lock (_audit.Sync) reads = _audit.ListReads;
        Seam.Facade.Log?.Always($"CloakWatch: o={asker.Index} '{NameOf(asker.Index)}' reads '{NameOf(cloak)}' (o={cloak}) off the "
            + $"cloak list: the rider walk from o={ride.Index} '{NameOf(ride.Index)}', which the cloak rides, does not reach it "
            + $"({reads} such read(s) this session" + (held > 0 ? $", {held} line(s) held back" : "") + "). Fork #471b.");
    }

    /// <summary>The audit's call on one kilt object, from what it has and what its body wears now. Pure, so the
    /// self-check can work every case by hand. <paramref name="cloak"/>: <see cref="FindCloak"/>'s answer (0 none);
    /// <paramref name="filled"/>: its own row's last fill, null when none was seen; <paramref name="room"/>: the
    /// content table can make a row (a full one leaves a kilt on the material's row on purpose).</summary>
    internal static AuditVerdict Judge(int cloak, bool ownRow, int? filled, bool serverRow, bool room)
    {
        if (cloak > 0)
        {
            if (!ownRow) return room ? AuditVerdict.MaterialRowUnderCloak : AuditVerdict.Agree;
            return filled is int f && f != cloak ? AuditVerdict.StaleValue : AuditVerdict.Agree;
        }
        if (!ownRow) return AuditVerdict.Agree;
        if (!serverRow) return AuditVerdict.OwnRowNoCloak;
        return filled is int g && g != Bare ? AuditVerdict.StaleValue : AuditVerdict.Agree;
    }

    // fork #471b
    /// <summary>Once a frame from <see cref="DbFeed.TakeFrame"/> (game thread), a pass every
    /// <see cref="AuditMs"/>: every kilt CX knows whose row disagrees with the body it is on now asks again the way an
    /// edge would have it (<see cref="Mark"/>), and cx.log names what was wrong. The edges stay the quick way; this is
    /// what makes an edge that never came cost half a second instead of the kilt's whole stay.</summary>
    internal static void Audit(long nowMs)
    {
        if (!On) return;
        List<uint> pass = _audit.Pass;
        lock (_audit.Sync)
        {
            if (_audit.Kilts.Count == 0) return;
            if (_audit.LastPassMs != long.MinValue && nowMs - _audit.LastPassMs < AuditMs) return;
            _audit.LastPassMs = nowMs;
            pass.Clear();
            foreach (uint k in _audit.Kilts)
            {
                if (pass.Count >= AuditCap) break;
                pass.Add(k);
            }
        }
        foreach (uint k in pass)
        {
            DbId obj = new(k);
            if (!SceneDb.Objects.Valid(obj)) { Forget(k); continue; }
            (bool seated, bool any, bool every) = OwnRows(obj);
            if (!seated) continue;   // its parts pick their rows when they seat
            int n = FindCloak(obj, 0);
            bool server = Seam.MaterialParams.HasContent(obj);
            int? filled;
            lock (_audit.Sync) filled = _audit.Filled.TryGetValue(k, out int f) ? f : null;
            // under a cloak every kilt part must hold the object's row; with none, any part still holding one is stale
            AuditVerdict v = Judge(n, n > 0 ? every : any, filled, server, ContentTable.HasRoom);
            if (v == AuditVerdict.Agree)
            {
                // fork #513: under a cloak the own row also carries the chest's class; a chest swapped under the robe
                // asks no edge of the kilt, so the row fills again here when its chest answer is out of date
                if (n > 0 && every && ChestWatch.Stale(obj, out int cf, out int cn, out string? chest))
                {
                    ChestWatch.SayRepair(obj, cf, cn, chest, _repairGate, nowMs);
                    Mark(obj, 0);
                }
                continue;
            }
            long repairs;
            lock (_audit.Sync) repairs = ++_audit.Repairs;
            SayRepair(obj, v, n, filled, repairs, nowMs);
            Mark(obj, 0);
        }
    }

    /// <summary>Of <paramref name="obj"/>'s parts SEATED on a declaring material (the world draws only those; a GUI
    /// draw asks its row at every draw): whether there is one, and whether any and every one has a content row of the
    /// object's own.</summary>
    private static (bool Seated, bool Any, bool Every) OwnRows(DbId obj)
    {
        int first = SceneDb.ObjPartFirst[obj.Index], count = SceneDb.ObjPartCount[obj.Index];
        bool seated = false, any = false, every = true;
        for (int p = first; p < first + count; p++)
        {
            int r = SceneDb.PartRecipe[p];
            if (r < 0 || SceneDb.PartSlot[p] < 0 || DrawRecipe.Mtr(r) is not { DeclaresCloak: true }
                || !ShaderFeatures.IsContent((int)DrawRecipe.FeatF(r, 0))) continue;   // a stage that did not build reads no row
            seated = true;
            if (ContentTable.TryObjectRow(r, obj.Value) >= 0) any = true; else every = false;
        }
        return (seated, any, seated && every);
    }

    private static void SayRepair(DbId obj, AuditVerdict v, int cloak, int? filled, long repairs, long nowMs)
    {
        if (_audit.Quiet || !_repairGate.Due(obj.Value, nowMs, out long held)) return;
        string wears = cloak > 0 ? $"its body wears cloak {cloak}" : "its body wears no cloak";
        string what = v switch
        {
            AuditVerdict.MaterialRowUnderCloak => $"drew the material's row (kiltCloak -1, no push) though {wears}: no edge asked it again after the cloak came on, so it asks now",
            AuditVerdict.StaleValue => $"drew kiltCloak {filled?.ToString() ?? "?"} though {wears}: its row fills again",
            _ => $"kept a row of its own (kiltCloak {filled?.ToString() ?? "?"}) though {wears}: it goes back to the material's row",
        };
        Seam.Facade.Log?.Always($"CloakWatch: o={obj.Index} '{NameOf(obj.Index)}' {what} ({repairs} repair(s) this session"
            + (held > 0 ? $", {held} line(s) held back" : "") + "). Fork #471b.");
    }

    /// <summary>Off-device. Oracle: hand-built objects (a body, a piece grafted on it, a robe riding the piece, a cloak
    /// riding the body, a second body) and a hand-written <c>.mtr</c>, with every value worked out by hand; the miss
    /// line's gate against hand-written times.</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);

        check.Expect(CloakNumber("pmd0_cloak_224") == 224 && CloakNumber("PMH2_CLOAK_007") == 7,
            "a cloak's number was not read off its model name, case-blind");
        check.Expect(CloakNumber("pfa0_cloak_") == 1 && CloakNumber("pfa0_cloak_000") == 1,
            "a cloak whose name gives no number, or 0, did not read 1");
        check.Expect(CloakNumber("pmd0_robe223") == 0 && CloakNumber(null) == 0 && CloakNumber("cloak_012") == 0,
            "a model that is not a cloak read as one");

        // the stage's view: only a lane the .mtr declares takes the value, and CX's value wins over the .mtr's
        MtrDef kilt = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes(
            "customshadervs vs_kilt\ncustomshaderfs fs_kilt\nparameter int kiltCloak 0\nparameter float fPush 0.5\n"), "kilt410_pmd0");
        MtrDef plain = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes(
            "customshadervs vs_kilt\ncustomshaderfs fs_kilt\nparameter float fPush 0.5\n"), "other_mat");
        MtrDef cased = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes(
            "customshadervs vs_kilt\ncustomshaderfs fs_kilt\nparameter int KILTCLOAK 0\n"), "cased_mat");
        check.Expect(kilt.DeclaresCloak && !plain.DeclaresCloak && !cased.DeclaresCloak,
            "a material's kiltCloak line was missed, or one was seen where the exact name is not stated");
        ContentStage.Param[] ps = [new(Param, ContentStage.ParamKind.Int, 0), new("fPush", ContentStage.ParamKind.Float, 1)];
        var cp = new Vector4[2];
        var on = new ContentTable.PoolEntry[1];
        ContentRows.Fill(on, cp, kilt, ps, WithAnswers(null, 224, ChestWatch.None));
        check.Expect(cp[0].X == 224f && cp[1].X == 0.5f && (on[0][0] & 3u) == 3u,
            "a cloaked body's number did not reach the kilt's lane, or it moved another lane");
        ContentRows.Fill(on, cp, kilt, ps, WithAnswers([new("", "KILTCLOAK", "7")], Bare, ChestWatch.None));
        check.Expect(cp[0].X == -1f, "a body with no cloak, drawn by CX, did not read -1 over a value the server set");
        ContentRows.Fill(on, cp, kilt, ps, WithAnswers(null, None, ChestWatch.None));
        check.Expect(cp[0].X == 0f && (on[0][0] & 1u) == 1u, "with no value from CX the lane did not keep the .mtr's own");
        ContentRows.Fill(on, cp, plain, ps, WithAnswers(null, 224, ChestWatch.None));
        check.Expect((on[0][0] & 1u) == 0, "a material without the line took the value anyway");

        // fork #471b: the audit's calls, every case by hand
        check.Expect(Judge(224, false, null, false, true) == AuditVerdict.MaterialRowUnderCloak
                     && Judge(224, false, null, false, false) == AuditVerdict.Agree,
            "a kilt on the material's row under a cloak was not asked again, or was asked again with the table full");
        check.Expect(Judge(224, true, Bare, false, true) == AuditVerdict.StaleValue && Judge(224, true, 153, true, true) == AuditVerdict.StaleValue
                     && Judge(224, true, 224, false, true) == AuditVerdict.Agree && Judge(224, true, null, false, true) == AuditVerdict.Agree,
            "an own row filled with another answer than its cloak's was not filled again, or a right one was");
        check.Expect(Judge(0, true, 224, false, true) == AuditVerdict.OwnRowNoCloak && Judge(0, true, 224, true, true) == AuditVerdict.StaleValue
                     && Judge(0, true, Bare, true, true) == AuditVerdict.Agree && Judge(0, false, null, false, true) == AuditVerdict.Agree
                     && Judge(0, false, 224, false, true) == AuditVerdict.Agree,
            "a row kept with no cloak on the body was not let go (or a server's row was), or a bare kilt was asked again");

        // the attach graph
        DbId body = SceneDb.Objects.Alloc(), piece = SceneDb.Objects.Alloc(), robe = SceneDb.Objects.Alloc(),
             cloak = SceneDb.Objects.Alloc(), other = SceneDb.Objects.Alloc();
        DbId[] all = [body, piece, robe, cloak, other];
        _audit.Quiet = true;
        bool made = true;
        foreach (DbId o in all) made &= !o.IsNull;
        check.Expect(made, "the object table would not allocate");
        if (made)
        {
            string?[] names = ["pmd0_body", "pmd0_chest001", "pmd0_robe223", "pmd0_cloak_224", "pmh0_body"];
            for (int i = 0; i < all.Length; i++)
            {
                int x = all[i].Index;
                SceneDb.PieceForget(x);
                SceneDb.ObjPartFirst[x] = 0;
                SceneDb.ObjPartCount[x] = 0;
                SceneDb.SetAttachTo(x, default);
                SceneDb.ObjSeamModelName[x] = names[i];
            }
            check.Expect(SceneDb.PieceLink(body, piece), "the composition would not link");
            // fork #471: a graft that brings no cloak has only what came in with it ask again
            check.Expect(ReaskFrom(body, piece).Value == piece.Value,
                "a piece that brought no cloak had more than itself ask again");
            SceneDb.SetAttachTo(robe.Index, piece);
            check.Expect(Compute(robe.Value) == Bare && Compute(body.Value) == Bare && Compute(0) == Bare,
                "a body with no cloak, or the material's own row, did not read -1");
            SceneDb.SetAttachTo(cloak.Index, body);
            check.Expect(Compute(robe.Value) == 224, "a robe riding a piece of a body that wears cloak 224 did not read 224");
            check.Expect(Compute(piece.Value) == 224 && Compute(body.Value) == 224,
                "the body, or a piece grafted on it, did not see the cloak it wears");
            check.Expect(FindCloak(robe, cloak.Value) == 0, "a cloak on its way out was still counted");
            check.Expect(Compute(other.Value) == Bare, "another body read this one's cloak");
            SceneDb.SetAttachTo(cloak.Index, other);
            check.Expect(Compute(robe.Value) == Bare && Compute(other.Value) == 224, "a cloak that moved did not take its answer along");
            SceneDb.SetAttachTo(cloak.Index, default);
            check.Expect(Compute(robe.Value) == Bare && Compute(other.Value) == Bare, "a cloak taken off still answered");
            SceneDb.SetAttachTo(robe.Index, body);
            SceneDb.SetAttachTo(cloak.Index, piece);
            check.Expect(Compute(robe.Value) == 224, "a cloak hung on a piece of the body was missed by a robe on the body");
            // fork #471b: a cloak whose ride the rider lists no longer reach is still read, off the cloak list; never one on
            // its way out, never another body's
            SceneDb.LinkRider(cloak.Index, default);
            check.Expect(Compute(robe.Value) == 224 && Compute(body.Value) == 224,
                "a cloak the rider walk does not reach was not read off the cloak list");
            check.Expect(FindCloak(robe, cloak.Value) == 0 && Compute(other.Value) == Bare,
                "the cloak list counted a cloak on its way out, or another body's cloak");
            SceneDb.LinkRider(cloak.Index, piece);
            // fork #471: a graft that brings a cloak has the whole composition ask again
            check.Expect(ReaskFrom(body, piece).Value == body.Value,
                "a piece that brought a cloak did not have the whole body ask again");
            // fork #471's log line: a cloak where FindCloak does not look (on the robe) is named for the body; never for a
            // kilt that sees its cloak, or for a body with none
            SceneDb.SetAttachTo(cloak.Index, robe);
            check.Expect(FindCloak(body, 0) == 0 && Missed(body, out DbId top) == "pmd0_cloak_224" && top.Value == body.Value,
                "a cloak riding the robe, where the walk does not look, was not named for the body");
            check.Expect(Missed(robe, out _) == null && Missed(other, out _) == null,
                "a kilt that sees its cloak, or a body with none, was named as missing one");

            foreach (DbId o in all) SceneDb.SetAttachTo(o.Index, default);
            foreach (DbId o in all)
            {
                SceneDb.PieceForget(o.Index);
                SceneDb.ObjSeamModelName[o.Index] = null;
            }
        }
        foreach (DbId o in all)
            if (!o.IsNull) { Forget(o.Value); SceneDb.Objects.Free(o); }
        _audit.Quiet = false;
        SceneDb.Objects.TakeDirty();

        // fork #471: the miss line's gate, against hand-written times (its own instances: the session's is untouched)
        var gate = new MissGate();
        check.Expect(gate.Due(7, 0, out long h0) && h0 == 0, "a kilt object's first miss was not said");
        check.Expect(!gate.Due(7, MissGate.GapMs - 1, out _), "one object's second miss inside the gap was said");
        check.Expect(gate.Due(7, MissGate.GapMs, out long h1) && h1 == 1,
            "a miss after the gap was held, or its line did not count the one held back");
        check.Expect(gate.Due(8, MissGate.GapMs, out long h2) && h2 == 0, "another object's miss waited on the first one's");
        var burst = new MissGate();
        int said = 0;
        for (uint o = 1; o <= MissGate.PerMinute + 2; o++)
            if (burst.Due(o, o, out _)) said++;
        check.Expect(said == MissGate.PerMinute && burst.Due(99, 60_001, out long h3) && h3 == 2,
            "a burst of misses went past a minute's lines, or the next minute's line did not count the ones held back");
        // fork #471c: the fill line: a first fill and a changed answer are said, the same answer again is not
        check.Expect(FillSays(null, 235) && FillSays(null, Bare) && FillSays(Bare, 235) && FillSays(235, 153)
                     && !FillSays(235, 235) && !FillSays(Bare, Bare),
            "a kilt's first fill or a changed kiltCloak went unsaid, or the same answer again was said");

        log.Info(check.Ok ? "CloakWatch.SelfCheck: passed" : "CloakWatch.SelfCheck: FAILED");
        return check.Ok;
    }
}
