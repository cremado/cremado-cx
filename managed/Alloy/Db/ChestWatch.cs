using System;
using System.Collections.Generic;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy.Db;

// Fork (Issues Log #513). A material opts in with `parameter int kiltChest 0` in its .mtr and `uniform int kiltChest;` in its
// stage, and then reads:
//   the chest's place on KiltChestTable (the sweep's thick list for the body, counted from 1 in ascending chest numbers) where
//   the body's chest model is on it, in a content row of the object's own (a body that wears a cloak: CloakWatch.OwnRow);
//   0 for any other chest, for no chest, for a chest of another body than the kilt's own (its stage holds no grid for it), and
//   in the material's own row (a body with no cloak);
//   its own .mtr value, 0, wherever CX is not the one drawing it, or alloy.kiltcloak is off (the one switch for both signals).
// A thick chest stands out past the bare chest along robe 223's front run, so the strap Haze shaped for the bare chest floats off
// it, and under a cloak the push sank the rows under the mantle into it and left the rows below standing alone (12-27,
// chest 109 under cloak 235: a lone strap panel 5 cm off the vest). The stage holds one grid of that chest's surface per place,
// in the list's order, and lays the strap's front run on it. A chest is a piece grafted on the body (Gob::Append, model
// p??N_chestNNN); a kilt is a robe riding the body or a piece of it, so the chest is looked for in the robe's own composition,
// then in the one it rides. A chest swapped under a cloak makes the whole body ask again (CloakWatch.PieceLinked), and
// CloakWatch.Audit asks again any kilt whose row holds another answer than its chest's now.
/// <summary>Tells a kilt's content stage which of its body's thick chests its wearer has on, as its place on
/// <see cref="KiltChestTable"/>, the way <see cref="CloakWatch"/> tells it the cloak; 0 for any other. Engine-free: the
/// self-check drives it on hand-built objects.</summary>
internal static class ChestWatch
{
    /// <summary>The uniform a material opts in with, spelled exactly as its <c>.mtr</c> line and its stage declare it.</summary>
    internal const string Param = "kiltChest";

    /// <summary>No value from CX: the lane keeps what the material and the server state.</summary>
    internal const int None = int.MinValue;

    /// <summary>Any chest off the list, a chest of another body, or none. A chest on the list reads its place, 1 and up.</summary>
    internal const int Thin = 0;

    private static bool On => Renderer.KiltCloak.Boot;

    /// <summary>Each object's own row's last fill, and the chest models already named in cx.log; one owner.</summary>
    private sealed class ChestState
    {
        internal readonly object Sync = new();
        internal readonly Dictionary<uint, int> Filled = new();
        internal readonly HashSet<string> Said = new(StringComparer.OrdinalIgnoreCase);
        internal long Repairs;
        /// <summary>The self-check's hand-built objects say nothing in cx.log.</summary>
        internal bool Quiet;
    }

    private static readonly ChestState _st = new();

    /// <summary>Entries the fill list keeps before it starts over (the next fills fill it again).</summary>
    private const int ListCap = 8192;

    /// <summary>Distinct chest models one session names in cx.log.</summary>
    private const int SayCap = 32;

    /// <summary>The value the content row of object <paramref name="obj"/> (a <see cref="DbId.Value"/>; 0 for the
    /// material's own row) carries in a <see cref="Param"/> lane.</summary>
    internal static int ValueFor(uint obj) => On ? Compute(obj) : None;

    /// <summary><see cref="ValueFor"/> with the switch on: 0 for the material's own row, else the place of the chest the
    /// object's body wears on the thick list (0 off it), noted for the audit.</summary>
    internal static int Compute(uint obj)
    {
        if (obj == 0) return Thin;
        DbId id = new(obj);
        if (!SceneDb.Objects.Valid(id)) return Thin;
        int v = Current(id, out string? chest);
        lock (_st.Sync)
        {
            if (_st.Filled.Count >= ListCap) _st.Filled.Clear();
            _st.Filled[obj] = v;
        }
        if (v >= 1 && chest != null) SayThick(id, chest, v);
        return v;
    }

    /// <summary>The place on the thick list of the chest the body of <paramref name="obj"/> wears now (0: off it, none,
    /// or another body's chest than the kilt's own), and that chest's model name.</summary>
    internal static int Current(DbId obj, out string? chest)
    {
        chest = FindChest(obj);
        if (chest == null || !ParseChest(chest, out string body, out int number)) return Thin;
        // the stage is the kilt's own body's (kilt410_pmh0 for pmh0_robe223): its grids are that body's chests only
        string? own = BodyOf(CloakWatch.NameOf(obj.Index));
        if (own != null && own != body) return Thin;
        return KiltChestTable.IndexOf(body, number);
    }

    /// <summary>The body a part's model name gives (<c>PMH0_ROBE223</c> gives <c>pmh0</c>, lower case): its first four
    /// characters when they name a body (p, f or m, a letter, a digit) and an underscore follows; null for a name with no
    /// such prefix (a body record's own name, another kind of part).</summary>
    internal static string? BodyOf(string? model)
        => model is { Length: > 5 } && model[4] == '_' && (model[0] is 'p' or 'P') && (model[1] is 'f' or 'F' or 'm' or 'M')
           && char.IsAsciiLetter(model[2]) && char.IsAsciiDigit(model[3])
            ? model[..4].ToLowerInvariant() : null;

    /// <summary>The chest model's name, as the game named the piece: <c>pmh0_chest109</c> gives body <c>pmh0</c> (lower
    /// case) and number 109. Anything else, a number of 0 or a prefix that is not four characters, is no chest.</summary>
    internal static bool ParseChest(string? model, out string body, out int number)
    {
        body = "";
        number = 0;
        if (string.IsNullOrEmpty(model)) return false;
        int at = model.IndexOf("_chest", StringComparison.OrdinalIgnoreCase);
        if (at != 4) return false;
        int n = 0, digits = 0;
        for (int i = at + 6; i < model.Length; i++)
        {
            if (!char.IsAsciiDigit(model[i]) || digits >= 5) return false;
            n = n * 10 + (model[i] - '0');
            digits++;
        }
        if (digits == 0 || n <= 0) return false;
        body = model[..4].ToLowerInvariant();
        number = n;
        return true;
    }

    /// <summary>Is the piece <paramref name="piece"/> a body's chest?</summary>
    internal static bool IsChestPiece(DbId piece)
        => SceneDb.Objects.Valid(piece) && ParseChest(CloakWatch.NameOf(piece.Index), out _, out _);

    /// <summary>The chest worn by the body <paramref name="obj"/> belongs to, null for none: its own composition first
    /// (a body, or a piece grafted on one), then the composition it rides (a robe).</summary>
    internal static string? FindChest(DbId obj)
    {
        DbId root = CloakWatch.Root(obj);
        string? c = InComposition(root, 0);
        if (c != null) return c;
        DbId up = SceneDb.ObjAttachTo[obj.Index];
        return SceneDb.Objects.Valid(up) ? InComposition(CloakWatch.Root(up), 0) : null;
    }

    private static string? InComposition(DbId m, int depth)
    {
        string? nm = CloakWatch.NameOf(m.Index);
        if (ParseChest(nm, out _, out _)) return nm;
        if (depth >= SceneDb.PieceDepthCap) return null;
        foreach (DbId c in SceneDb.Pieces(m))
        {
            string? found = InComposition(c, depth + 1);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>Does the object's own row hold another answer than its chest's now? False when no fill was seen.</summary>
    internal static bool Stale(DbId obj, out int filled, out int now, out string? chest)
    {
        now = Current(obj, out chest);
        lock (_st.Sync)
        {
            if (!_st.Filled.TryGetValue(obj.Value, out filled)) { filled = None; return false; }
        }
        return filled != now;
    }

    /// <summary>The object is going: out of the fill list.</summary>
    internal static void Forget(uint obj)
    {
        lock (_st.Sync) _st.Filled.Remove(obj);
    }

    /// <summary>One cx.log line the first time a session meets each thick chest model on a kilt's body.</summary>
    private static void SayThick(DbId obj, string chest, int place)
    {
        lock (_st.Sync)
        {
            if (_st.Quiet || _st.Said.Count >= SayCap || !_st.Said.Add(chest)) return;
        }
        string body = ParseChest(chest, out string b, out _) ? b : "?";
        int i = Array.IndexOf(KiltChestTable.Names.ToArray(), body);
        Seam.Facade.Log?.Always($"ChestWatch: o={obj.Index} '{CloakWatch.NameOf(obj.Index)}' rides a body wearing '{chest}', "
            + $"place {place} of {KiltChestTable.CountOf(i)} on {body}'s thick list: kiltChest {place}, so the strap's front "
            + "run lies on that chest's vest grid. Fork #513.");
    }

    /// <summary>The audit's line when a kilt's row is filled again for a chest that changed.</summary>
    internal static void SayRepair(DbId obj, int filled, int now, string? chest, CloakWatch.MissGate gate, long nowMs)
    {
        long repairs;
        lock (_st.Sync)
        {
            if (_st.Quiet) return;
            repairs = ++_st.Repairs;
        }
        if (!gate.Due(obj.Value, nowMs, out long held)) return;
        Seam.Facade.Log?.Always($"ChestWatch: o={obj.Index} '{CloakWatch.NameOf(obj.Index)}' drew kiltChest {filled} though its body "
            + $"wears '{chest ?? "no chest"}' (kiltChest {now}): its row fills again ({repairs} repair(s) this session"
            + (held > 0 ? $", {held} line(s) held back" : "") + "). Fork #513.");
    }

    /// <summary>Off-device. Oracle: hand-written chest and part names, the generated table against the sweep's own facts
    /// (the bare chest never on it, chest 109 on pmh0's, each place giving back its chest), a hand-written
    /// <c>.mtr</c> with both kilt lanes, and hand-built objects (a body, its chest piece, a robe riding the body or the
    /// chest, a cloak, a second body, a robe of another body).</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);

        check.Expect(ParseChest("pmh0_chest109", out string b0, out int n0) && b0 == "pmh0" && n0 == 109
                     && ParseChest("PMH2_CHEST001", out string b1, out int n1) && b1 == "pmh2" && n1 == 1,
            "a chest model's body and number were not read off its name, case-blind");
        check.Expect(!ParseChest("pmh0_chest", out _, out _) && !ParseChest("pmh0_chest000", out _, out _)
                     && !ParseChest("pmh0_robe223", out _, out _) && !ParseChest(null, out _, out _)
                     && !ParseChest("cloak_chest012", out _, out _) && !ParseChest("pmh0_chest10a", out _, out _),
            "a name that is no chest (no number, 0, another part, another prefix, trailing letters) read as one");
        check.Expect(BodyOf("PMH0_ROBE223") == "pmh0" && BodyOf("pmd2_robe223") == "pmd2" && BodyOf("pmh0") == null
                     && BodyOf("pmh0_") == null && BodyOf(null) == null && BodyOf("robe_223") == null,
            "a part's body was not read off its model name, or one was read off a name with no prefix");

        // the table: generated from the sweep (k513_cxtable.py); the facts it must hold whatever the sweep finds
        int names = 0, listed = 0;
        bool bare = false, order = true;
        for (int i = 0; i < KiltChestTable.Names.Length; i++)
        {
            string nm = KiltChestTable.Names[i];
            names++;
            int n = KiltChestTable.CountOf(i);
            listed += n;
            bare |= KiltChestTable.IsThick(nm, 1) || KiltChestTable.IndexOf(nm, 1) != 0;
            int prev = 0;
            for (int p = 1; p <= n; p++)
            {
                int c = KiltChestTable.ChestAt(nm, p);
                order &= c > prev && KiltChestTable.IndexOf(nm, c) == p && KiltChestTable.IsThick(nm, c);
                prev = c;
            }
            order &= KiltChestTable.ChestAt(nm, 0) == 0 && KiltChestTable.ChestAt(nm, n + 1) == 0;
        }
        check.Expect(names == 24 && listed == KiltChestTable.Total, "the table does not cover the 24 kilt names, or its count drifted");
        check.Expect(!bare, "a bare chest (001) is on the thick list");
        check.Expect(order, "a body's list is not in ascending chest numbers, or a place does not give back its chest");
        int zen = KiltChestTable.IndexOf("pmh0", 109);
        check.Expect(zen >= 1 && KiltChestTable.ChestAt("pmh0", zen) == 109 && KiltChestTable.IndexOf("pmh0", 1) == 0
                     && KiltChestTable.IndexOf("pmh0", 0) == 0 && KiltChestTable.IndexOf("xxx0", 109) == 0
                     && KiltChestTable.IndexOf("pmh0", 70000) == 0,
            "chest 109 has no place on pmh0's list, or a bare chest, a 0, an unknown body or a number past the table has one");

        // the stage's view: only a lane the .mtr declares takes the value, and CX's value wins over the .mtr's
        MtrDef kilt = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes(
            "customshadervs vs_kilt\ncustomshaderfs fs_kilt\nparameter int kiltCloak 0\nparameter int kiltChest 0\n"), "kilt410_pmh0");
        MtrDef old = MtrDef.Parse(System.Text.Encoding.ASCII.GetBytes(
            "customshadervs vs_kilt\ncustomshaderfs fs_kilt\nparameter int kiltCloak 0\n"), "kilt410_pmd0");
        check.Expect(kilt.DeclaresCloak && kilt.DeclaresChest && old.DeclaresCloak && !old.DeclaresChest,
            "a material's kiltChest line was missed, or one was seen in a file with none");
        ContentStage.Param[] ps = [new(CloakWatch.Param, ContentStage.ParamKind.Int, 0), new(Param, ContentStage.ParamKind.Int, 1)];
        var cp = new Vector4[2];
        var on = new ContentTable.PoolEntry[1];
        ContentRows.Fill(on, cp, kilt, ps, CloakWatch.WithAnswers(null, 235, zen));
        check.Expect(cp[0].X == 235f && cp[1].X == zen && (on[0][0] & 3u) == 3u,
            "a cloaked body's thick chest did not reach the kilt's chest lane as its place, or it moved the cloak lane");
        ContentRows.Fill(on, cp, kilt, ps, CloakWatch.WithAnswers(null, 235, Thin));
        check.Expect(cp[0].X == 235f && cp[1].X == 0f, "a thin chest did not read 0");
        ContentRows.Fill(on, cp, kilt, ps, CloakWatch.WithAnswers(null, 235, None));
        check.Expect(cp[1].X == 0f && (on[0][0] & 2u) == 2u, "with no value from CX the chest lane did not keep the .mtr's own");
        ContentRows.Fill(on, cp, old, ps, CloakWatch.WithAnswers(null, 235, zen));
        check.Expect(cp[0].X == 235f && (on[0][0] & 2u) == 0, "a material without the chest line took the value anyway");

        // the attach graph
        DbId body = SceneDb.Objects.Alloc(), chest = SceneDb.Objects.Alloc(), robe = SceneDb.Objects.Alloc(),
             cloak = SceneDb.Objects.Alloc(), other = SceneDb.Objects.Alloc();
        DbId[] all = [body, chest, robe, cloak, other];
        lock (_st.Sync) _st.Quiet = true;
        bool made = true;
        foreach (DbId o in all) made &= !o.IsNull;
        check.Expect(made, "the object table would not allocate");
        if (made)
        {
            string?[] nms = ["pmh0", "PMH0_CHEST109", "PMH0_ROBE223", "PMH0_cloak_235", "pmh0"];
            for (int i = 0; i < all.Length; i++)
            {
                int x = all[i].Index;
                SceneDb.PieceForget(x);
                SceneDb.ObjPartFirst[x] = 0;
                SceneDb.ObjPartCount[x] = 0;
                SceneDb.SetAttachTo(x, default);
                SceneDb.ObjSeamModelName[x] = nms[i];
            }
            check.Expect(SceneDb.PieceLink(body, chest), "the composition would not link");
            SceneDb.SetAttachTo(robe.Index, body);
            SceneDb.SetAttachTo(cloak.Index, body);
            check.Expect(Compute(robe.Value) == zen && Compute(body.Value) == zen && Compute(0) == Thin,
                "a robe on a body wearing chest 109 did not read that chest's place, or the material's own row did not read 0");
            check.Expect(Compute(other.Value) == Thin, "another body read this one's chest");
            SceneDb.SetAttachTo(robe.Index, chest);
            check.Expect(Compute(robe.Value) == zen, "a robe riding the chest piece missed the chest");
            SceneDb.ObjSeamModelName[robe.Index] = "PMD0_ROBE223";
            check.Expect(Compute(robe.Value) == Thin, "a kilt of another body read this body's chest place (its stage has no grid for it)");
            SceneDb.ObjSeamModelName[robe.Index] = "PMH0_ROBE223";
            check.Expect(Compute(robe.Value) == zen, "the kilt did not read its chest's place again under its own name");
            SceneDb.ObjSeamModelName[chest.Index] = "PMH0_CHEST001";
            check.Expect(Stale(robe, out int f, out int now, out _) && f == zen && now == Thin,
                "a chest swapped for a thin one left the robe's thick fill unseen");
            check.Expect(Compute(robe.Value) == Thin && !Stale(robe, out _, out _, out _),
                "a robe on a body wearing the bare chest did not read 0, or stayed stale after its fill");
            SceneDb.ObjSeamModelName[chest.Index] = "PMH0_CHEST109";
            SceneDb.SetAttachTo(robe.Index, body);
            SceneDb.PieceUnlink(body, chest);
            check.Expect(Compute(robe.Value) == Thin, "a body whose chest came off still read a place");
            check.Expect(Stale(robe, out _, out _, out _) == false, "a fill that agrees with the body read as stale");

            foreach (DbId o in all) SceneDb.SetAttachTo(o.Index, default);
            foreach (DbId o in all)
            {
                SceneDb.PieceForget(o.Index);
                SceneDb.ObjSeamModelName[o.Index] = null;
            }
        }
        foreach (DbId o in all)
            if (!o.IsNull) { Forget(o.Value); SceneDb.Objects.Free(o); }
        lock (_st.Sync) _st.Quiet = false;
        SceneDb.Objects.TakeDirty();

        log.Info(check.Ok ? "ChestWatch.SelfCheck: passed" : "ChestWatch.SelfCheck: FAILED");
        return check.Ok;
    }
}
