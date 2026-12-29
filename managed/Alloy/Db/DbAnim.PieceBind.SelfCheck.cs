using System;
using System.Numerics;
using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Alloy.Db;

public static unsafe partial class DbAnim
{
    /// <summary>The remembered piece bindings, off-device. Oracle: inverse maps worked by hand from the fixture's names (a
    /// leg grafted under "knee" pairs its shin, foot and toe with the animation's nodes 3, 4 and 5, never the "shin" under
    /// "hip"), through a move of the anchor, a second animation and back, and the leg's posed parts against its tracks'
    /// single keys. A failure leaves the long way on for the session.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void PieceBindSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "DbAnim.PieceBindSelfCheck");
        AnimCutsState s = _cuts;
        bool was = s.Pieces;
        s.Pieces = true;
        try { PieceBindByHand(check); }
        finally
        {
            s.Pieces = was;
            s.PieceLookups = s.PieceHits = s.PieceAudits = s.PieceMisses = 0;
            TakeComposedPieces();
        }
        if (!check.Ok) s.PiecesRefused = "the boot check failed";
        log.Info(check.Ok ? "DbAnim.PieceBindSelfCheck: passed"
                          : "DbAnim.PieceBindSelfCheck: FAILED -- grafted pieces match their bindings the long way (anim.piecebind has no effect)");
    }

    /// <summary>The shape the body and its animation share, as (name, parent): root, hip, knee, then shin, foot and toe
    /// down the knee, then a second "shin" under the hip. The body binds whole, so its binding says nothing.</summary>
    private static readonly (string Name, int Parent)[] PieceShape =
        [("root", -1), ("hip", 0), ("knee", 1), ("shin", 2), ("foot", 3), ("toe", 4), ("shin", 1)];

    /// <summary>A body of <see cref="PieceShape"/>'s seven nodes, each 1 m above its parent.</summary>
    private static ModelDef PieceBody()
    {
        var m = new ModelDef { Name = "cx_selfcheck_piecebody", AnimScale = 1f, BMin = new Vector3(-1f), BMax = new Vector3(1f) };
        m.Nodes = new NodeDef[PieceShape.Length];
        for (int i = 0; i < PieceShape.Length; i++)
        {
            int kids = 0;
            for (int j = 0; j < PieceShape.Length; j++) if (PieceShape[j].Parent == i) kids++;
            var children = new int[kids];
            for (int j = 0, k = 0; j < PieceShape.Length; j++) if (PieceShape[j].Parent == i) children[k++] = j;
            m.Nodes[i] = new NodeDef { Name = PieceShape[i].Name, Index = i, Parent = PieceShape[i].Parent, Children = children,
                                       Kind = NodeKind.Dummy, Position = i == 0 ? Vector3.Zero : new Vector3(0f, 0f, 1f) };
            m.NodeByName.TryAdd(PieceShape[i].Name, i);
        }
        return m;
    }

    /// <summary>A leg piece: shin, foot under it, toe under the foot.</summary>
    private static ModelDef PieceLeg()
    {
        var m = new ModelDef { Name = "cx_selfcheck_pieceleg", AnimScale = 1f, BMin = new Vector3(-1f), BMax = new Vector3(1f) };
        m.Nodes = new[]
        {
            new NodeDef { Name = "shin", Index = 0, Parent = -1, Children = new[] { 1 }, Kind = NodeKind.Dummy },
            new NodeDef { Name = "foot", Index = 1, Parent = 0, Children = new[] { 2 }, Kind = NodeKind.Dummy, Position = new Vector3(0f, 0f, 1f) },
            new NodeDef { Name = "toe", Index = 2, Parent = 1, Children = Array.Empty<int>(), Kind = NodeKind.Dummy, Position = new Vector3(0f, 0f, 1f) },
        };
        for (int i = 0; i < m.Nodes.Length; i++) m.NodeByName[m.Nodes[i].Name] = i;
        return m;
    }

    /// <summary>The body's animation, node for node <see cref="PieceShape"/>: the knee's shin (3) turns by a single key,
    /// its foot (4) steps by one, the hip's shin (6) is a decoy that steps far away.</summary>
    private static AnimDef PieceAnim(string name)
    {
        var nodes = new AnimNode[PieceShape.Length];
        for (int i = 0; i < nodes.Length; i++) nodes[i] = new AnimNode { Name = PieceShape[i].Name, Parent = PieceShape[i].Parent };
        nodes[3].Controllers = new[] { new ControllerTrack { Type = Ctl.Orientation, Columns = 4, Times = new[] { 0f }, Values = new[] { 0f, 0f, 0.6f, 0.8f } } };
        nodes[4].Controllers = new[] { new ControllerTrack { Type = Ctl.Position, Columns = 3, Times = new[] { 0f }, Values = new[] { 0.25f, 0f, -0.5f } } };
        nodes[6].Controllers = new[] { new ControllerTrack { Type = Ctl.Position, Columns = 3, Times = new[] { 0f }, Values = new[] { 9f, 9f, 9f } } };
        return new AnimDef { Name = name, Length = 1f, TransTime = 0.25f, AnimRoot = "root", Nodes = nodes };
    }

    /// <summary>An inverse map holds exactly <paramref name="want"/>.</summary>
    private static bool MapIs(int[]? got, params int[] want) => got != null && got.AsSpan().SequenceEqual(want);

    /// <summary>Oracle, by hand (see <see cref="PieceBindSelfCheck"/>): the body's inverse is node for node; under the knee
    /// the leg maps to walk's 3, 4, 5 and under the hip to 6 alone, in walk and in run, remembered both ways; on a part of
    /// another model to nothing; and posed under the knee it takes the knee's shin turn and foot step.</summary>
    private static void PieceBindByHand(Checker check)
    {
        AnimCutsState s = _cuts;
        ModelDef body = PieceBody(), leg = PieceLeg();
        AnimDef walk = PieceAnim("walk"), run = PieceAnim("run");
        body.Anims = new[] { walk, run };
        DbId scene = SceneDb.Scenes.Alloc();
        DbId b = Subject(body, scene, out int first);
        DbId piece = Subject(leg, scene, out int legFirst);
        check.Expect(SceneDb.PieceLink(b, piece), "the leg would not link onto the body");
        int ci = piece.Index;
        SceneDb.SetAttachPart(ci, first + 2);
        ModelCache.AnimBinding wb = ModelCache.Bind(body, walk), rb = ModelCache.Bind(body, run);
        int[] wInv = Inverse(wb), rInv = Inverse(rb);
        check.Expect(MapIs(wInv, 0, 1, 2, 3, 4, 5, 6) && ReferenceEquals(wb.NodeInverse, wInv),
                     "the body binds whole, node for node, and its inverse is kept on the binding");

        int[]? knee = PieceInverse(body, wb, wInv, walk, ci, leg);
        check.Expect(MapIs(knee, 3, 4, 5), $"under the knee the leg's shin, foot and toe pair with walk's 3, 4, 5 (got {Show(knee)})");
        long hits = s.PieceHits;
        int[]? again = PieceInverse(body, wb, wInv, walk, ci, leg);
        check.Expect(ReferenceEquals(again, knee) && s.PieceHits == hits + 1, "the second lookup answers from memory");

        SceneDb.SetAttachPart(ci, first + 1);
        int[]? hip = PieceInverse(body, wb, wInv, walk, ci, leg);
        check.Expect(MapIs(hip, 6, -1, -1), $"moved under the hip, the leg's root pairs with the hip's own shin, 6 (got {Show(hip)})");
        SceneDb.SetAttachPart(ci, first + 2);
        hits = s.PieceHits;
        int[]? back = PieceInverse(body, wb, wInv, walk, ci, leg);
        check.Expect(ReferenceEquals(back, knee) && s.PieceHits == hits + 1, "back under the knee, the second way still answers");

        int[]? running = PieceInverse(body, rb, rInv, run, ci, leg);
        check.Expect(MapIs(running, 3, 4, 5) && !ReferenceEquals(running, knee), "under the knee in run, the leg maps to run's 3, 4, 5");
        hits = s.PieceHits;
        long lookups = s.PieceLookups;
        bool alternate = ReferenceEquals(PieceInverse(body, wb, wInv, walk, ci, leg), knee)
                      && ReferenceEquals(PieceInverse(body, rb, rInv, run, ci, leg), running);
        check.Expect(alternate && s.PieceHits - hits == 2 && s.PieceLookups - lookups == 2,
                     "a crossfade between walk and run answers both from memory");

        SceneDb.SetAttachPart(ci, legFirst);
        check.Expect(PieceInverse(body, wb, wInv, walk, ci, leg) == null, "an anchor on another model's part takes no track");

        SceneDb.SetAttachPart(ci, first + 2);
        PoseComposition(body, wb, wInv, walk, b, 0f, 1f, 1f);
        Quaternion shin = SceneDb.PartRot[legFirst];
        check.Expect(shin.X == 0f && shin.Y == 0f && shin.Z == 0.6f && shin.W == 0.8f,
                     $"the leg's shin takes the knee's shin turn (got {shin})");
        check.Expect(SceneDb.PartPos[legFirst + 1] == new Vector3(0.25f, 0f, -0.5f),
                     $"...and its foot the foot's step, not the decoy's (got {SceneDb.PartPos[legFirst + 1]})");

        SceneDb.PieceDropAll(b);
        Drop(piece);
        Drop(b);
        SceneDb.Scenes.Free(scene);
        SceneDb.Objects.TakeDirty();
        SceneDb.Parts.TakeDirty();
        _dirtyUpTo = 0;
    }

    private static string Show(int[]? map) => map == null ? "null" : string.Join(", ", map);
}
