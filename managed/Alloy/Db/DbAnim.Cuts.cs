using System;
using CX.Alloy.Mdl;
using CX.Services.Anim;

namespace CX.Alloy.Db;

/// <summary>The animation step's exact CPU cut, the remembered piece bindings: its mode, latched once per animate entry,
/// its refusal (a failed boot check or live audit, standing for the session), the live audit's counts and the period's
/// work counts.</summary>
internal sealed class AnimCutsState
{
    public bool Pieces;
    public string? PiecesRefused;
    public long PieceLookups, PieceHits, PieceAudits, PieceMisses;
    /// <summary>Per grafted piece object, the two piece bindings it last used (most recent first), or null.</summary>
    public readonly PieceBindWays?[] PieceWays = new PieceBindWays?[SceneDb.MaxObjects];
}

/// <summary>One piece object's two remembered bindings: for a (base binding, anchor node, piece model), the animation
/// node the piece's root pairs with, the binding under it and that binding's inverse map (null: the piece takes no
/// track). Two, so a crossfade between two animations keeps both.</summary>
internal sealed class PieceBindWays
{
    public ModelCache.AnimBinding? Base0, Base1;
    public ModelDef? Piece0, Piece1;
    public int Node0, Node1, Under0, Under1;
    public int[]? Inv0, Inv1;
    /// <summary>Way-0 hits in a row since way 1 last served; at <see cref="Linger"/> way 1 is let go.</summary>
    public int Since1;
    /// <summary>Way-0 hits in a row after which way 1 (a crossfade's other animation, now over) is forgotten, so its
    /// binding and model are not kept alive by a piece that no longer uses them.</summary>
    public const int Linger = 256;

    /// <summary>Forget both, so a retired object holds no model.</summary>
    public void Clear()
    {
        Base0 = Base1 = null; Piece0 = Piece1 = null; Inv0 = Inv1 = null; Since1 = 0;
    }

    /// <summary>A way-0 hit: count it, and let way 1 go once it has not served for <see cref="Linger"/> hits.</summary>
    public void HitFirst()
    {
        if (Base1 == null || ++Since1 < Linger) return;
        Base1 = null; Piece1 = null; Inv1 = null; Since1 = 0;
    }
}

public static unsafe partial class DbAnim
{
    /// <summary>The cut's mode, refusal and counts.</summary>
    private static readonly AnimCutsState _cuts = new();
    /// <summary>The live audit re-runs the path the cut replaces on one hit in this many (a power of two).</summary>
    private const int CutAuditEvery = 64;

    /// <summary>Latch the cut's mode for this animate entry: its knob, unless the boot check or the live audit refused it.</summary>
    private static void CutsBegin()
    {
        AnimCutsState s = _cuts;
        s.Pieces = AnimKnobs.PieceBind.V && s.PiecesRefused == null;
    }

    // ================= the remembered piece bindings =================

    /// <summary>A grafted piece's inverse map under <paramref name="baseBind"/>, from the piece object's two remembered
    /// bindings: a pure function of (base binding, anchor node, piece model), so a hit answers what
    /// <see cref="PieceInverseFull"/> would. Every <see cref="CutAuditEvery"/>-th hit is redone the long way and compared.</summary>
    private static int[]? PieceInverse(ModelDef model, ModelCache.AnimBinding baseBind, int[] baseInv, AnimDef anim, int ci,
                                       ModelDef cm)
    {
        int anchor = SceneDb.ObjAttachPart[ci];
        if ((uint)anchor >= (uint)SceneDb.MaxParts || !ReferenceEquals(SceneDb.PartModel[anchor], model)) return null;
        int node = SceneDb.PartNode[anchor];
        AnimCutsState s = _cuts;
        s.PieceLookups++;
        PieceBindWays w = s.PieceWays[ci] ??= new PieceBindWays();
        if (ReferenceEquals(w.Base0, baseBind) && w.Node0 == node && ReferenceEquals(w.Piece0, cm))
        {
            w.HitFirst();
            if ((++s.PieceHits & (CutAuditEvery - 1)) == 0) return PieceAudit(w, model, baseInv, anim, ci, cm);
            return w.Inv0;
        }
        if (ReferenceEquals(w.Base1, baseBind) && w.Node1 == node && ReferenceEquals(w.Piece1, cm))
        {
            w.Since1 = 0;
            (w.Base0, w.Base1) = (w.Base1, w.Base0);
            (w.Node0, w.Node1) = (w.Node1, w.Node0);
            (w.Piece0, w.Piece1) = (w.Piece1, w.Piece0);
            (w.Under0, w.Under1) = (w.Under1, w.Under0);
            (w.Inv0, w.Inv1) = (w.Inv1, w.Inv0);
            if ((++s.PieceHits & (CutAuditEvery - 1)) == 0) return PieceAudit(w, model, baseInv, anim, ci, cm);
            return w.Inv0;
        }
        w.Base1 = w.Base0; w.Node1 = w.Node0; w.Piece1 = w.Piece0; w.Under1 = w.Under0; w.Inv1 = w.Inv0; w.Since1 = 0;
        int under = AnchorChild(model, baseInv, anim, anchor, cm);
        int[]? inv = null;
        if (under >= 0)
        {
            ModelCache.AnimBinding bind = ModelCache.BindUnder(cm, anim, under);
            if (bind.Bound != 0) inv = Inverse(bind);
        }
        w.Base0 = baseBind; w.Node0 = node; w.Piece0 = cm; w.Under0 = under; w.Inv0 = inv;
        return inv;
    }

    /// <summary>The live audit of a remembered piece binding (way 0): the long way's anchor child and inverse map,
    /// compared with what was remembered. A difference answers the long way's map, is counted and said, and hands
    /// the rest of the session to the long way.</summary>
    private static int[]? PieceAudit(PieceBindWays w, ModelDef model, int[] baseInv, AnimDef anim, int ci, ModelDef cm)
    {
        AnimCutsState s = _cuts;
        s.PieceAudits++;
        int under = AnchorChild(model, baseInv, anim, SceneDb.ObjAttachPart[ci], cm);
        int[]? want = PieceInverseFull(model, baseInv, anim, ci, cm);
        if (under == w.Under0 && SameMap(want, w.Inv0)) return w.Inv0;
        s.PieceMisses++;
        s.PiecesRefused = "the live audit saw a piece binding differ";
        s.Pieces = false;
        _log?.Info($"DbAnim: piece binding audit MISMATCH on \"{cm.Name}\" under \"{anim.Name}\": remembered root pairing "
                 + $"{w.Under0} ({w.Inv0?.Length ?? -1} nodes mapped), the long way {under} ({want?.Length ?? -1}); "
                 + "the long way runs for the rest of the session");
        return want;
    }

    /// <summary>Two inverse maps hold the same entries (or are both null).</summary>
    private static bool SameMap(int[]? a, int[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        return a.AsSpan().SequenceEqual(b);
    }

    /// <summary>A retired object's remembered piece bindings let go of their models.</summary>
    private static void PieceBindForget(int i) => _cuts.PieceWays[i]?.Clear();

    // ================= the period line =================

    /// <summary>The cut's mode for the period line: on, off by its knob, or refused (and why).</summary>
    private static string CutMode(bool knob, string? refused, string key)
        => refused != null ? $"refused ({refused})" : knob ? "on" : $"off (/anim {key} 0)";

    /// <summary>The cut's clause on the <c>[dbanim]</c> line: its mode, the lookups it answered per frame and its live
    /// audit (which must read 0 mismatched). Cold; resets the period's counts.</summary>
    private static string CutsPeriod(int frames)
    {
        AnimCutsState s = _cuts;
        float k = 1f / Math.Max(frames, 1);
        string r = $" | cuts: piece bindings {CutMode(AnimKnobs.PieceBind.V, s.PiecesRefused, "piecebind")}, "
                 + $"{s.PieceHits * k:F0} of {s.PieceLookups * k:F0} lookups per frame remembered, "
                 + $"piece audit {s.PieceAudits} of {s.PieceHits}, {s.PieceMisses} mismatched (must be 0)";
        s.PieceLookups = s.PieceHits = s.PieceAudits = s.PieceMisses = 0;
        return r;
    }
}
