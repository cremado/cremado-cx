using CX.Alloy.Db;
using CX.Alloy.Mdl;
using System;
using System.Collections.Generic;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy;

// #477. Every wash is drawn nearer the eye by the same WorldDepth.EyePull, which is what lets it beat the surface under it;
// but two sheets lying on ONE surface -- the dirt and snow sheets builders stack on a tile's ground -- stay exactly level with
// each other, and the depth test settles each pixel between them on rounding. The jitter DLSS moves the camera by every frame
// moves that rounding, so under a still camera whole sheets swapped which drew on top every few frames (Coffinswode, by the
// cooking fire).
// Each wash slot whose sphere overlaps another's takes a LIFT level (0 .. WashLiftMax): the smallest none of its overlapping
// neighbours earlier in a fixed order holds, the order being the lower sheet first, then the object, then the slot. A slot
// draws at EyePull times 1 + level * WashLiftStep; one level is a quarter of the pull, 32 depth steps or more where the pull is
// 128, far past what rounding moves, and a hair's width (0.06 mm at 15 m) where a sheet that physically lies higher wins by its
// height as before. The level is a batch key term, since one multidraw pushes one pull: Rust's stage packs it into the row's
// blend word (stage/write.rs, LIFT_SHIFT) and the cut hands it back on the batch (Batch.Lift).
// v2 (12-14, the same spot still flickered): v1 handed levels only to washes on tiles and static objects,
// over their cull spheres, so the sheets that flicker there never took one. Haze's ground patches are placeables the engine does
// not mark static (the caster census: zlc_fky_a34 flags=None), and the patch materials name the decal ladder's vertex half
// (vsdecalbias0-3, #236), a content pair whose vertex half may move, so its cull sphere is the never-cull one. A wash now takes a
// level wherever it stays where it was placed (WashStays), over its GEOMETRIC bound (WashLiftEnrolls), and the walk runs every
// WashLiftRecheck builds as well as when the still set changed, so a sheet whose sphere lands after that is placed soon.
/// <summary><b>A fixed winner where washes lie on one another</b> (<c>alloy.washtie</c>): sheets that overlap are pulled toward the
/// eye by different amounts, or the depth test picks between them on rounding and they swap from frame to frame. Off, every wash
/// has the one pull, as upstream draws them.</summary>
public sealed unsafe partial class AlloyRenderer
{
    /// <summary>The share of <see cref="WorldDepth.EyePull"/> one lift level adds.</summary>
    internal const float WashLiftStep = 0.25f;

    /// <summary>The highest lift level: 16 levels, so 16 sheets over one spot can all draw apart. A seventeenth shares the
    /// top level with one of them.</summary>
    internal const int WashLiftMax = 15;

    /// <summary>Each slot's lift level, built by <see cref="WashLiftsTick"/>. Rust's stage reads it where the slot is a wash
    /// (<see cref="StageTable.Columns.WashLift"/>).</summary>
    internal static readonly byte[] _oWashLift = StageTable.Pinned<byte>(MaxOwned);

    /// <summary>The walk runs at least once in this many builds, whether the still set changed or not, so a wash whose sphere was
    /// written after it enrolled, or a placeable's wash that moved, is placed within a few frames. A walk that finds the same
    /// shape costs no sort and no re-cut.</summary>
    internal const int WashLiftRecheck = 16;

    /// <summary>What the levels were last built for: the still set's generation (<see cref="OrderTable.StillKeys"/>;
    /// <see cref="int.MinValue"/> = no levels are out), the shape of the wash set, so a bump that moved no wash costs one walk of
    /// the slots and no sort, and the builds since.</summary>
    private sealed class WashLiftState { public int Gen = int.MinValue, Calls; public ulong Shape; }
    private static readonly WashLiftState _washLift = new();
    private static readonly WashLiftScratch _wl = new();

    /// <summary>The working columns of one build, grown on demand and kept: a build runs only when the static set changes.</summary>
    private sealed class WashLiftScratch
    {
        public int[] Slot = new int[64];
        public Vector4[] Sph = new Vector4[64];
        public long[] Tie = new long[64];
        public byte[] Level = new byte[64];
        public int[] ByX = new int[64], ByL = new int[64], Rank = new int[64], At = new int[64];
        public float[] KeyX = new float[64];
        public int[] Deg = new int[65];
        public int[] Pairs = new int[256];
        public int[] Adj = new int[256];
        public readonly LayerOrder Order;

        public WashLiftScratch() => Order = new LayerOrder(this);

        public void Ensure(int n)
        {
            if (n <= Slot.Length) return;
            int cap = Math.Max(n, Slot.Length * 2);
            Array.Resize(ref Slot, cap); Array.Resize(ref Sph, cap); Array.Resize(ref Tie, cap); Array.Resize(ref Level, cap);
            ByX = new int[cap]; ByL = new int[cap]; Rank = new int[cap]; At = new int[cap]; KeyX = new float[cap];
            Deg = new int[cap + 1];
        }
    }

    /// <summary>The fixed order levels are handed out in: the lower sheet first, then the tie (object, then slot).</summary>
    private sealed class LayerOrder : IComparer<int>
    {
        private readonly WashLiftScratch _w;
        public LayerOrder(WashLiftScratch w) => _w = w;
        public int Compare(int a, int b)
        {
            int c = _w.Sph[a].Z.CompareTo(_w.Sph[b].Z);
            return c != 0 ? c : _w.Tie[a].CompareTo(_w.Tie[b]);
        }
    }

    /// <summary>The pull batch <paramref name="g"/> pushes, given the pass's <paramref name="pull"/> (<see cref="WorldDepth.Pull"/>):
    /// raised by the lift level its draws share (<see cref="BatchTable.Batch.Lift"/>).</summary>
    internal static float WashPull(int g, float pull) => WashPullAt(_batch[g].Lift, pull);

    /// <summary><paramref name="pull"/> at lift <paramref name="level"/>.</summary>
    internal static float WashPullAt(int level, float pull) => pull * (1f + WashLiftStep * level);

    /// <summary>Gives slot <paramref name="i"/> its level. Its record says nothing of it, so the row is staged again as for a texture that
    /// landed: the memo's stamp goes, and no motion is told. Whether it had another.</summary>
    private static bool SetWashLift(int i, byte level)
    {
        if (_oWashLift[i] == level) return false;
        _oWashLift[i] = level;
        _recTexStamp[i] = 0;
        return true;
    }

    /// <summary>What was kept of a pass was cut under the old levels: every pass is staged and cut anew.</summary>
    private static void WashLiftsMoved()
    {
        DbSetGen++;
        InvalidateStaticOrder();
    }

    /// <summary><c>alloy.washtie</c> went off: every wash is at the one pull again.</summary>
    private static void WashLiftsDrop()
    {
        bool changed = false;
        for (int i = 0; i < _ownCount; i++) changed |= SetWashLift(i, 0);
        (_washLift.Gen, _washLift.Calls, _washLift.Shape) = (int.MinValue, 0, 0);
        if (changed) WashLiftsMoved();
    }

    /// <summary>Hands out the levels anew when the still set has changed since the last time. Called at the head of every batch
    /// build, ahead of the route: the spheres it reads are the ones the last staging wrote, so a slot that enrolled this frame is placed
    /// on the next.</summary>
    private static void WashLiftsTick()
    {
        WashLiftState st = _washLift;
        if (!Renderer.WashTie.V)
        {
            if (st.Gen != int.MinValue) WashLiftsDrop();
            return;
        }
        // a bump, or the recheck's turn
        if (OrderTable.StillKeys == st.Gen && ++st.Calls < WashLiftRecheck) return;
        st.Calls = 0;
        WashLiftScratch w = _wl;
        int n = 0;
        bool changed = false;
        ulong shape = 14695981039346656037ul;
        for (int i = 0; i < _ownCount; i++)
        {
            if (!WashLiftEnrolls(i, out Vector4 s))
            {
                changed |= SetWashLift(i, 0);
                continue;
            }
            w.Ensure(n + 1);
            w.Slot[n] = i;
            w.Sph[n] = s;
            w.Tie[n] = ((_oDbPart[i] >= 0 ? (long)SceneDb.PartObj[_oDbPart[i]].Index + 1 : 0L) << 20) | (uint)i;
            shape = (shape ^ (uint)i) * 1099511628211ul;
            shape = (shape ^ BitConverter.SingleToUInt32Bits(s.X)) * 1099511628211ul;
            shape = (shape ^ BitConverter.SingleToUInt32Bits(s.Y)) * 1099511628211ul;
            shape = (shape ^ BitConverter.SingleToUInt32Bits(s.Z)) * 1099511628211ul;
            shape = (shape ^ BitConverter.SingleToUInt32Bits(s.W)) * 1099511628211ul;
            n++;
        }
        if (shape != st.Shape || changed)
        {
            st.Shape = shape;
            WashLiftsOf(w, n);
            for (int k = 0; k < n; k++) changed |= SetWashLift(w.Slot[k], w.Level[k]);
        }
        if (changed) WashLiftsMoved();
        // read behind our own bump, which is no change of the set
        st.Gen = OrderTable.StillKeys;
    }

    /// <summary>Does slot <paramref name="i"/> take a lift level, and over which sphere (<paramref name="sph"/>: centre, radius)?
    /// A wash that stays where it was placed (<see cref="WashStays"/>), over its GEOMETRIC bound, <see cref="_dCastSph"/>, finite even
    /// where the cull never culls the draw: a content pair whose vertex half may move, as the decal ladder's, has the never-cull sphere
    /// in <see cref="_dSph"/>. A slot with no finite geometric bound falls back on its cull sphere.</summary>
    internal static bool WashLiftEnrolls(int i, out Vector4 sph)
    {
        sph = default;
        if (_oTri[i] == IntPtr.Zero || !WashPulls(_oWash[i]) || !WashStays(i)) return false;
        Sphere s = _dCastSph[i];
        if (!WashSphereOk(in s))
        {
            s = _dSph[i];
            if (!WashSphereOk(in s)) return false;
        }
        sph = new Vector4(s.Center, s.Radius);
        return true;
    }

    /// <summary>A sphere a level can be handed out over: finite, a radius above 0 and short of the never-cull one.</summary>
    private static bool WashSphereOk(in Sphere s)
        => s.Radius > 0f && !Uncullable(s.Radius)
           && float.IsFinite(s.Center.X) && float.IsFinite(s.Center.Y) && float.IsFinite(s.Center.Z);

    /// <summary>Does slot <paramref name="i"/>'s wash stay where it was placed, so the level it takes holds? A tile's or a
    /// static object's, and any other object's that is no creature's part (up the attachment chain), no VFX and no GUI or sky
    /// model: Haze's ground patches are placeables the engine does not mark static. A creature's parts walk and a VFX comes and
    /// goes, and their levels would churn the cut, so they keep the one pull; so does a mover with no object to ask.</summary>
    internal static bool WashStays(int i)
    {
        if (!IsMover(i)) return true;
        int part = _oDbPart[i];
        if ((uint)part >= (uint)SceneDb.MaxParts) return false;
        DbId obj = SceneDb.PartObj[part];
        if (!SceneDb.Objects.Valid(obj)) return false;
        if ((SceneDb.ObjFlags[obj.Index] & (ObjFlag.Creature | ObjFlag.Gui | ObjFlag.Sky)) != 0 || CreaturePart(i)) return false;
        return ((SceneDb.PartModel[part]?.Classification ?? 0) & HitTest.ClassEffect) == 0;
    }

    /// <summary>The levels of <paramref name="n"/> sheets (<c>w.Sph</c> = centre and radius, <c>w.Tie</c> = the order past
    /// height) into <c>w.Level</c>. Overlap is the spheres', found by a sweep along x; each sheet then takes, in the fixed
    /// order, the smallest level none of its earlier neighbours holds, so any two that overlap draw apart.</summary>
    private static void WashLiftsOf(WashLiftScratch w, int n)
    {
        if (n <= 0) return;
        w.Ensure(n);
        float maxR = 0f;
        for (int k = 0; k < n; k++)
        {
            w.ByX[k] = k; w.KeyX[k] = w.Sph[k].X; w.ByL[k] = k;
            if (w.Sph[k].W > maxR) maxR = w.Sph[k].W;
        }
        Array.Sort(w.KeyX, w.ByX, 0, n);
        int pairs = 0;
        for (int p = 0; p < n; p++)
        {
            int a = w.ByX[p];
            Vector4 sa = w.Sph[a];
            float reach = sa.W + maxR;
            for (int q = p + 1; q < n; q++)
            {
                int b = w.ByX[q];
                Vector4 sb = w.Sph[b];
                if (sb.X - sa.X > reach) break;
                float rr = sa.W + sb.W;
                float dx = sb.X - sa.X, dy = sb.Y - sa.Y, dz = sb.Z - sa.Z;
                if (dx * dx + dy * dy + dz * dz >= rr * rr) continue;
                if (2 * pairs + 2 > w.Pairs.Length) Array.Resize(ref w.Pairs, w.Pairs.Length * 2);
                w.Pairs[2 * pairs] = a; w.Pairs[2 * pairs + 1] = b;
                pairs++;
            }
        }
        // the neighbours, as one list per sheet
        Array.Clear(w.Deg, 0, n + 1);
        for (int e = 0; e < pairs; e++) { w.Deg[w.Pairs[2 * e] + 1]++; w.Deg[w.Pairs[2 * e + 1] + 1]++; }
        for (int k = 0; k < n; k++) w.Deg[k + 1] += w.Deg[k];
        if (w.Adj.Length < 2 * pairs) w.Adj = new int[Math.Max(2 * pairs, w.Adj.Length * 2)];
        for (int k = 0; k < n; k++) w.At[k] = w.Deg[k];
        for (int e = 0; e < pairs; e++)
        {
            int a = w.Pairs[2 * e], b = w.Pairs[2 * e + 1];
            w.Adj[w.At[a]++] = b;
            w.Adj[w.At[b]++] = a;
        }
        Array.Sort(w.ByL, 0, n, w.Order);
        for (int r = 0; r < n; r++) w.Rank[w.ByL[r]] = r;
        for (int r = 0; r < n; r++)
        {
            int a = w.ByL[r];
            uint held = 0;
            for (int e = w.Deg[a]; e < w.Deg[a + 1]; e++)
            {
                int b = w.Adj[e];
                if (w.Rank[b] < r) held |= 1u << w.Level[b];
            }
            int lv = System.Numerics.BitOperations.TrailingZeroCount(~held);
            w.Level[a] = (byte)Math.Min(lv, WashLiftMax);
        }
    }

    /// <summary>Off-device: the levels a fixture of sheets takes, that the order of the input does not move them, the cap,
    /// and that a level clears rounding. Oracle: the levels worked out by hand for each fixture.</summary>
    internal static void WashLiftSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "AlloyRenderer.WashLiftSelfCheck");
        // A and B overlap on one plane; C lies apart; D overlaps both, a little higher
        var w = new WashLiftScratch();
        void Put(int k, float x, float y, float z, float r, long tie) { w.Ensure(k + 1); w.Sph[k] = new Vector4(x, y, z, r); w.Tie[k] = tie; }
        Put(0, 0f, 0f, 0f, 2f, 1);
        Put(1, 1f, 0f, 0f, 2f, 2);
        Put(2, 10f, 0f, 0f, 1f, 3);
        Put(3, 0.5f, 0f, 0.5f, 1f, 4);
        WashLiftsOf(w, 4);
        check.Expect(w.Level[0] == 0 && w.Level[1] == 1 && w.Level[2] == 0 && w.Level[3] == 2,
                     $"A and B overlapping take 0 and 1, C apart takes 0, D over both takes 2 (got {w.Level[0]} {w.Level[1]} {w.Level[2]} {w.Level[3]})");
        // the same four handed in reversed keep their levels: the order is the sheets', not the input's
        var r = new WashLiftScratch();
        void PutR(int k, int from) { r.Ensure(k + 1); r.Sph[k] = w.Sph[from]; r.Tie[k] = w.Tie[from]; }
        PutR(0, 3); PutR(1, 2); PutR(2, 1); PutR(3, 0);
        WashLiftsOf(r, 4);
        check.Expect(r.Level[3] == w.Level[0] && r.Level[2] == w.Level[1] && r.Level[1] == w.Level[2] && r.Level[0] == w.Level[3],
                     "the levels follow the sheets, whatever order the slots come in");
        // spheres that only touch do not overlap
        var t = new WashLiftScratch();
        t.Ensure(2);
        t.Sph[0] = new Vector4(0f, 0f, 0f, 1f); t.Tie[0] = 1;
        t.Sph[1] = new Vector4(2f, 0f, 0f, 1f); t.Tie[1] = 2;
        WashLiftsOf(t, 2);
        check.Expect(t.Level[0] == 0 && t.Level[1] == 0, "two sheets whose spheres only touch both keep level 0");
        // twenty on one spot: the first sixteen draw apart, the rest share the top level
        var s = new WashLiftScratch();
        s.Ensure(20);
        for (int k = 0; k < 20; k++) { s.Sph[k] = new Vector4(0.01f * k, 0f, 0f, 1f); s.Tie[k] = k; }
        WashLiftsOf(s, 20);
        bool apart = true;
        for (int k = 0; k < 16; k++) apart &= s.Level[k] == k;
        bool capped = true;
        for (int k = 16; k < 20; k++) capped &= s.Level[k] == WashLiftMax;
        check.Expect(apart && capped, "sixteen stacked sheets take levels 0..15 and the rest share level 15");
        // a level is a quarter of the pull: 32 depth steps where the pull is 128, and the top level stays under five pulls
        check.Expect(WashLiftStep * 128f >= 32f && 1f + WashLiftStep * WashLiftMax < 5f,
                     "one lift level clears 32 depth steps and the highest stays under five times the eye pull");
        check.Expect(WashPullAt(0, 128f) == 128f && WashPullAt(1, 128f) == 160f && WashPullAt(WashLiftMax, 128f) == 608f,
                     "a batch pushes the pull its level makes of it: 128, 160 a level up, 608 at the top");
        WashLiftSlotChecks(check);
        log.Info(check.Ok ? "AlloyRenderer.WashLiftSelfCheck: passed" : "AlloyRenderer.WashLiftSelfCheck: FAILED");
    }

    /// <summary>Off-device: which slots take a level, over which sphere. Scratch slot 0 on a fresh object and part, everything restored.
    /// Oracle: the spot that still flickered on 12-14 -- a ground patch on a placeable the engine does not mark static (flags None),
    /// drawn by a content pair whose cull sphere is the never-cull one -- takes a level over its geometric bound; a creature's wash,
    /// worn or its own, a VFX's and a blended body do not.</summary>
    private static void WashLiftSlotChecks(Checker check)
    {
        const int i = 0;
        DbId obj = SceneDb.Objects.Alloc(), wearer = SceneDb.Objects.Alloc(), part = SceneDb.Parts.Alloc();
        check.Expect(!obj.IsNull && !wearer.IsNull && !part.IsNull, "the wash-lift slot check found no free object or part");
        if (!obj.IsNull && !wearer.IsNull && !part.IsNull)
        {
            int wasPart = _oDbPart[i], wasRecipe = _oDbRecipe[i], wasStamp = _recTexStamp[i];
            IntPtr wasTri = _oTri[i];
            byte wasWash = _oWash[i], wasLift = _oWashLift[i];
            Sphere wasSph = _dSph[i], wasCast = _dCastSph[i];
            ObjFlag wasFlags = SceneDb.ObjFlags[obj.Index], wasWearer = SceneDb.ObjFlags[wearer.Index];
            DbId wasAttach = SceneDb.ObjAttachTo[obj.Index], wasPartObj = SceneDb.PartObj[part.Index];
            ModelDef? wasModel = SceneDb.PartModel[part.Index];
            try
            {
                SceneDb.PartObj[part.Index] = obj;
                SceneDb.PartModel[part.Index] = null;
                SeatTable.NameForCheck(i, part.Index, -1);
                _oTri[i] = (IntPtr)1; _oWash[i] = WashSplit;
                _dSph[i] = new Sphere { Center = Vector3.Zero, Radius = NeverCull };
                _dCastSph[i] = new Sphere { Center = new Vector3(3f, 4f, 0.1f), Radius = 5f };
                SceneDb.ObjFlags[obj.Index] = ObjFlag.None;
                check.Expect(WashLiftEnrolls(i, out Vector4 s) && s == new Vector4(3f, 4f, 0.1f, 5f),
                             "a ground patch on a non-static placeable, under the never-cull sphere, takes a level over its geometric bound");
                SceneDb.ObjFlags[obj.Index] = ObjFlag.Static;
                check.Expect(WashLiftEnrolls(i, out _), "a static object's wash takes a level");
                SceneDb.ObjFlags[obj.Index] = ObjFlag.Creature;
                check.Expect(!WashLiftEnrolls(i, out _), "a creature's own wash keeps the one pull");
                SceneDb.ObjFlags[obj.Index] = ObjFlag.None;
                SceneDb.ObjFlags[wearer.Index] = ObjFlag.Creature;
                SceneDb.ObjAttachTo[obj.Index] = wearer;
                check.Expect(!WashLiftEnrolls(i, out _), "a wash worn by a creature keeps the one pull");
                SceneDb.ObjAttachTo[obj.Index] = wasAttach;
                SceneDb.PartModel[part.Index] = new ModelDef { Name = "cxtest_washfx", Classification = HitTest.ClassEffect };
                check.Expect(!WashLiftEnrolls(i, out _), "a VFX's wash keeps the one pull");
                SceneDb.PartModel[part.Index] = null;
                _oWash[i] = WashBody;
                check.Expect(!WashLiftEnrolls(i, out _), "a blended body is no wash and takes no level");
                _oWash[i] = WashSplit;
                _dCastSph[i] = default;
                _dSph[i] = new Sphere { Center = new Vector3(1f, 2f, 3f), Radius = 2f };
                check.Expect(WashLiftEnrolls(i, out Vector4 f) && f == new Vector4(1f, 2f, 3f, 2f),
                             "a slot with no geometric bound falls back on its cull sphere");
                _dSph[i] = new Sphere { Center = Vector3.Zero, Radius = NeverCull };
                check.Expect(!WashLiftEnrolls(i, out _), "a slot with neither bound finite takes no level");
                (_oWashLift[i], _recTexStamp[i]) = (0, 7);
                check.Expect(!SetWashLift(i, 0) && _recTexStamp[i] == 7, "a level a slot already has stages nothing again");
                check.Expect(SetWashLift(i, 3) && _oWashLift[i] == 3 && _recTexStamp[i] == 0, "another level has the slot staged again, its motion left alone");
            }
            finally
            {
                SeatTable.NameForCheck(i, wasPart, wasRecipe);
                _oTri[i] = wasTri; _oWash[i] = wasWash;
                (_oWashLift[i], _recTexStamp[i]) = (wasLift, wasStamp);
                _dSph[i] = wasSph; _dCastSph[i] = wasCast;
                SceneDb.ObjFlags[obj.Index] = wasFlags; SceneDb.ObjFlags[wearer.Index] = wasWearer;
                SceneDb.ObjAttachTo[obj.Index] = wasAttach; SceneDb.PartObj[part.Index] = wasPartObj;
                SceneDb.PartModel[part.Index] = wasModel;
            }
        }
        if (!obj.IsNull) SceneDb.Objects.Free(obj);
        if (!wearer.IsNull) SceneDb.Objects.Free(wearer);
        if (!part.IsNull) SceneDb.Parts.Free(part);
    }
}
