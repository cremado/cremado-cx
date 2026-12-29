using CX.Engine;
using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Alloy.Db;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary><b>The full stage of a database slot</b>, for whoever the settled share left to it: resolve this part's textures and draw arguments
/// here, and say what only C# knows of it; <see cref="StageTable.Write"/> then writes its persistent record, its two spheres and its
/// batch row. No part, material or VDO pointer is walked and no texture is polled -- a texture is a <see cref="TexId"/> and geometry an arena range of three draw integers.</summary>
public sealed unsafe partial class AlloyRenderer
{
    private const int RecWhyCount = 13;
    /// <summary>The bits of <see cref="StageTable.Todo.Why"/>, in order.</summary>
    private static readonly string[] RecWhyName = { "model", "prev", "dissolve", "alpha", "amb", "dif", "emi", "slots", "feat", "stale", "reveal", "wet", "names" };
    /// <summary>Per-period counts of the record fields that differed when a DB record was rewritten (one record
    /// can count under several), and one sample of a non-moving rewrite. Diagnostic for the per-frame churn.</summary>
    private static readonly long[] _recWhy = new long[RecWhyCount];
    private static int _recWhySampled;
    /// <summary>DB cast-admission flips this period, on and off.</summary>
    private static long _dbCastOn, _dbCastOff;
    private static string _recWhySample = "";

    /// <summary>Counts why Rust wrote the parts of one share, and keeps the period's first sample.</summary>
    private static void NoteRecWhy(ReadOnlySpan<StageTable.Todo> done, in StageTable.Wrote did)
    {
        foreach (ref readonly StageTable.Todo t in done)
            for (int b = 0; b < RecWhyCount; b++) if ((t.Why & (1u << b)) != 0) System.Threading.Interlocked.Increment(ref _recWhy[b]);
        if (did.SampleWhy == 0 || System.Threading.Interlocked.Exchange(ref _recWhySampled, 1) != 0) return;
        DbId o = SceneDb.PartObj[did.Sample];
        ref readonly StageTable.Glimpse r = ref did.Before, f = ref did.After;
        _recWhySample = $" sample part={did.Sample} obj={o.Index} flags={SceneDb.ObjFlags[o.Index]} why=0x{did.SampleWhy:x}"
                      + $" alpha {r.Alpha:G6}->{f.Alpha:G6} amb ({r.Ambient.X:G6},{r.Ambient.Y:G6},{r.Ambient.Z:G6})->({f.Ambient.X:G6},{f.Ambient.Y:G6},{f.Ambient.Z:G6})"
                      + $" dif ({r.Diffuse:G6})->({f.Diffuse:G6}) emi ({r.Emissive:G6})->({f.Emissive:G6}) slots {r.Slots}->{f.Slots}";
    }

    /// <summary>The period's rewrite reasons and sample, then reset.</summary>
    internal static string RecWhyStats(int frames)
    {
        float fr = MathF.Max(frames, 1);
        var sb = new System.Text.StringBuilder(" [why/frame:");
        for (int b = 0; b < RecWhyCount; b++)
        {
            long n = System.Threading.Interlocked.Exchange(ref _recWhy[b], 0);
            if (n != 0) sb.Append(' ').Append(RecWhyName[b]).Append('=').Append((n / fr).ToString("F1"));
        }
        sb.Append("] cast admission flips on ").Append(System.Threading.Interlocked.Exchange(ref _dbCastOn, 0))
          .Append(" off ").Append(System.Threading.Interlocked.Exchange(ref _dbCastOff, 0)).Append(_recWhySample);
        _recWhySample = ""; _recWhySampled = 0;
        return sb.ToString();
    }

    /// <summary>Per-slot registration bitmap and lock-free worker queue for <see cref="TexRegistry.AddDependent"/>:
    /// prevents stage workers from deferring visible parts on every frame while their textures stream.</summary>
    private sealed class StageDepState
    {
        public const int Cap = 8192;
        public readonly byte[] RegMask = new byte[MaxOwned];
        public readonly uint[] TexVal = new uint[Cap];
        public readonly int[] Part = new int[Cap];
        public int Count;
    }

    private static readonly StageDepState _stageDep = new();

    private static void ClearStageDepMask(int slot)
    {
        if ((uint)slot < (uint)_stageDep.RegMask.Length) _stageDep.RegMask[slot] = 0;
    }

    private static bool QueueStageDep(TexId id, int part)
    {
        int idx = System.Threading.Interlocked.Increment(ref _stageDep.Count) - 1;
        if ((uint)idx >= (uint)_stageDep.TexVal.Length) return false;
        _stageDep.TexVal[idx] = id.Value;
        _stageDep.Part[idx] = part;
        return true;
    }

    private static void DrainStageDeps()
    {
        StageDepState d = _stageDep;
        int n = Math.Min(d.Count, d.TexVal.Length);
        d.Count = 0;
        for (int k = 0; k < n; k++)
            TexRegistry.AddDependent(new TexId(d.TexVal[k]), d.Part[k]);
    }

    /// <summary>Is <paramref name="diffuse"/>, on a part of <paramref name="recipe"/> with nothing drawable yet, still on its
    /// way? Then the part sits out rather than draw the white texel (<see cref="DiffuseWaits"/>). Any thread.</summary>
    internal static bool DiffuseOnItsWay(int recipe, TexId diffuse)
    {
        string material = DrawRecipe.Mesh(recipe) is { } m ? MtrDef.NameOf(m) : "";
        TexState state = TexRegistry.StateOf(diffuse);
        bool waits = DiffuseWaits(diffuse.IsNull, state, material);
        // a material no read is coming for (its queue was full when it was asked) is asked here, so every wait ends
        if (waits && state == TexState.Failed && !OverrideReset.Asking(material)) OverrideReset.Missing(material);
        return waits;
    }

    /// <summary>A recorded table of upstream's is held to (<see cref="UpstreamRulesForCheck"/>): a part draws the white texel while its picture
    /// is on its way, and nobody is told apart for fading as a whole or for being a creature's (<see cref="FoliageOitEligible"/>).</summary>
    private sealed class RecordedState { public bool On; }
    private static readonly RecordedState _recorded = new();

    /// <summary>What the stage and the fold are told of our own choosing.</summary>
    private static StageTable.Rule StageRules
        => (Shadows.FadeCast.V ? StageTable.Rule.FadeCasts : 0) | (_recorded.On ? StageTable.Rule.NoneFaded : 0);

    /// <summary>The sit-out verdict on its terms: a diffuse is named (<paramref name="none"/> false) and either still loading, or
    /// failed under a material name whose <c>.mtr</c> has not answered or is to be asked again. No diffuse, or a failed one with
    /// nothing left to ask, draws the engine's white: <c>AurTextureGetTID</c> answers 0 for its null texture too.</summary>
    internal static bool DiffuseWaits(bool none, TexState state, string material)
        => !none && (state == TexState.Loading
                     || state == TexState.Failed && material.Length > 0 && (MtrDef.Pending(material) || OverrideReset.Asking(material)));

    /// <summary>The part's eight material handles onto its record, the only way a lit stage reaches its textures: an
    /// empty diffuse draws the white stand-in. <paramref name="slots"/> loses each map with no handle, which draws
    /// unbound. <paramref name="moved"/> says that the record has to be sent. False when a worker met what only the main thread may do: register an arrival on overflow, or mint the stand-in.</summary>
    private static bool DbStageHandles(int i, int part, int recipe, int tid, bool main, ref int slots, ref bool settled, out bool moved, bool registerDeps = true)
    {
        ref TexHandles hh = ref _dTexH[i];
        // a worker that gives the part up leaves the row as it was: the main thread, which does it again, then sees what moved
        TexHandles had = hh;
        moved = false;
        byte regMask = _stageDep.RegMask[i];
        for (int s = 0; s < TexHandles.MaterialSlots; s++)
        {
            TexId id = DbTexOf(part, recipe, s);
            ulong h = TexRegistry.Handle(id);
            // 0 on the diffuse draws the white stand-in, 0 on a map slot draws it unbound; either way the
            // record is told when the real one lands, which replaces a per-frame re-resolve of every slot.
            // ...and a slot still LOADING with a handle is drawing its preview: the full chain is on its way.
            if (!id.IsNull && (h == 0 || TexRegistry.StateOf(id) == TexState.Loading))
            {
                if (!TexRegistry.Final(id))
                {
                    settled = false;
                    byte bit = (byte)(1 << s);
                    if (registerDeps && (regMask & bit) == 0)
                    {
                        if (main)
                        {
                            TexRegistry.AddDependent(id, part);
                            regMask |= bit;
                        }
                        else if (QueueStageDep(id, part))
                        {
                            regMask |= bit;
                        }
                        else
                        {
                            _stageDep.RegMask[i] = regMask;
                            hh = had;
                            return false;
                        }
                    }
                }
            }
            if (s == 0 && h == 0)
            {
                h = Handle(tid, main);
                if (h == 0 && !main && Renderer.OnVulkan && tid != 0 && (!OwnedTextures.Armed || OwnedTextures.IsOwned(tid)))
                    h = VkTextures.HandleOf((uint)tid);
                if (h == 0 && !main) { _stageDep.RegMask[i] = regMask; return false; }   // the first slot: nothing of the row has moved
                if (h == 0) settled = false;
            }
            // stock's texture{N}Bound is enabled AND bound: a map with no handle (failed, loading) is unbound, not a 0 texel
            if (h == 0) slots &= ~DrawRecipe.MaskBitOf(s, (int)DrawRecipe.FeatF(recipe, 0));
            if (hh[s] != (uint)h) { hh[s] = (uint)h; moved = true; }
        }
        if (registerDeps) _stageDep.RegMask[i] = regMask;
        // only a moved handle dirties the table, and its slot goes on the list: a static part is on no other
        if (moved) _texHDirty = true;
        if (main && !_oCastOnly[i])   // diagnostics of what draws: shared statics, main only
        {
            TileTexProbe(part, recipe, hh[0]);
            DbBlackProbe(part, recipe, hh[0]);
        }
        return true;
    }

    /// <summary>The diffuse handle staging leaves on a record of <paramref name="part"/>, off a scratch slot put back
    /// after. A worker's stage, so no diagnostic runs and nothing registers.</summary>
    internal static uint SelfCheckStagedDiffuse(int part)
    {
        const int Slot = 0;
        TexHandles saved = _dTexH[Slot];
        bool texDirty = _texHDirty;
        _dTexH[Slot] = default;
        int slots = 0;
        bool settled = true;
        uint h = DbStageHandles(Slot, part, SceneDb.PartRecipe[part], 0, false, ref slots, ref settled, out _, registerDeps: false) ? _dTexH[Slot][0] : 0;
        _dTexH[Slot] = saved;
        _texHDirty = texDirty;
        return h;
    }

    /// <summary>One database part resolved: everything that touches only this slot's arrays, so it is order-free where
    /// the batch walk is not. <c>Staged</c> for one that Rust is to write with <paramref name="todo"/>,
    /// <c>Skipped</c> (this pass draws nothing for it) or <c>Deferred</c>: off the main thread, a path that mints a GL object, logs, allocates or touches a shared collection leaves the part to that
    /// thread, which runs it again (ADR 0022). A settled slot (<paramref name="wasSettled"/>) comes here to be audited.</summary>
    private static byte StageDbPart(int k, int i, bool lightingOn, bool wasSettled, ref StageCounters c, bool main, ref LookFacts look,
                                    out StageTable.Todo todo)
    {
        todo = default;
        int part = _oDbPart[i], recipe = _oDbRecipe[i];
        if (StaleAuditArmed(i)) _saEnter[i] = _frameSeq;
        if (part < 0 || recipe < 0) return Skipped;
        int cls = _passCls[k];
        if (cls == (int)AlloyClass.Water && !_waterArmed) return Skipped;
        bool lit = _oLit[i];
        if (lit && !lightingOn) { Inc(ref Counters._skipNoLight); return Skipped; }
        // PltColors' dirty range is unsynchronised, so mutating or clearing a slot's PLT rows stays on the main
        // thread. When a worker verifies the slot already carries the exact target rows and flags (the steady state
        // for moving/animating creatures), it stages the whole part in parallel without deferring.
        TexId diffuse = DbTexOf(part, recipe, 0);
        bool isPlt = TexRegistry.KindOf(diffuse) == TexKind.Plt;
        bool readsPlt = !isPlt && ContentPrograms.ReadsPlt((int)_oFeat[i * 4]);
        if (!main && (isPlt ? PltColors.NeedsStage(i, SceneDb.PartObj[part], part)
                      : readsPlt ? PltColors.NeedsStage(i, SceneDb.PartObj[part], part, rowsOnly: true)
                      : PltColors.Flagged(i)))
            return Deferred;
        StageCounters snap = c;

        // ---- geometry: three integers off the arena, and the VAO its format shares ----
        // CX-50: the BASE run, always. The level this frame draws is the batch row's -- picked off the cull
        // sphere, which only this slot's own record block below makes current, and applied by the batch walk
        // (ArenaLevelRuns) on the main thread. A shadow view picks its own level per caster in the gather.
        if (!MeshArena.Draw(DrawRecipe.Range(recipe), 0, out int baseVertex,
                            out nint off, out int idxCount, out int level) || idxCount <= 0)
        { _dbNoRange++; Inc(ref Counters._skipRange); return Skipped; }
        _cOff[i] = off; _cBase[i] = baseVertex; _cIdx[i] = idxCount;
        // CX-120: the first few DB draws, once. "296 draws kept and 0 samples shaded" can only be answered by
        // the actual arguments and the actual placement, and a counter cannot carry them.
        if (_dbDumped < 6)
        {
            _dbDumped++;
            Matrix4x4 w0 = SceneDb.PartWorld[part];
            MeshArena.Bounds(DrawRecipe.Range(recipe), out Vector3 bmin, out Vector3 bmax, out _, out float brad);
            _log?.Info($"AlloyRenderer: [db] draw {_dbDumped} part={part} recipe={recipe} "
                       + $"range={DrawRecipe.Range(recipe)} count={idxCount} off={(long)off} base={baseVertex} "
                       + $"lvl={level} cls={_oCls[i]} lit={_oLit[i]} "
                       + $"pos=({w0.M41:F2},{w0.M42:F2},{w0.M43:F2}) "
                       + $"m11={w0.M11:F3} m22={w0.M22:F3} m33={w0.M33:F3} "
                       + $"meshbox=({bmin.X:F2},{bmin.Y:F2},{bmin.Z:F2})..({bmax.X:F2},{bmax.Y:F2},{bmax.Z:F2}) r={brad:F2} "
                       + $"eye=({_eyePos.X:F2},{_eyePos.Y:F2},{_eyePos.Z:F2})");
        }

        // ---- textures: a handle per slot, no re-fetch and no poll ----
        int slots = _oSlots[i];
        // CX-188: and on a frame no texture moved, not even that. Every answer the block below derives comes
        // from two places -- the registry's per-slot arrays (name, handle, kind, env bit, validity), which
        // only change under TexRegistry.TableSerial, and this part's own override column, which only changes
        // under a Dirty.Texture fold (DbTexDirty). A slot stamped with the current serial therefore holds
        // exactly what the block would recompute, so it is served from _recTid/_dTexH instead. Measured
        // before: 8 DbTexOf + 8 Handle + 8 TryResident per part per frame, 12,7k parts, nothing changing. A settled part that
        // is audited is asked again all the same, every eighth of its turns: an answer that is another now is a write nobody told of.
        StageTable.Fact facts = wasSettled ? StageTable.Fact.Settled : 0;
        if (_recTexStamp[i] != _stageTexSerial || wasSettled && (_frameSeq + i) / StageTable.AuditEvery % TexAuditTurns == 0)
        {
            // a worker may not move the class or the wash, so a slot that has another now (an env map named since the seat, a glow) waits for main
            bool pulls = WashPulls(_oWash[i]), decal = _oDecal[i] != 0;
            if (!main && (DbClsOf(part, recipe, pulls, decal) != _oCls[i] || DbWashOf(part, recipe, pulls, _oCls[i], decal) != _oWash[i])) { c = snap; return Deferred; }
            bool env = DbEnvMapped(part, diffuse);
            if (env != ((slots & EnvSlot) != 0))
            {
                // #328: the bit rides _oSlots, which the caster pass reads as EnvAlpha -- its record rewrite is
                // tracked in Restated (without clearing RecGen so static slots do not re-stamp motion) and the
                // casters re-bake, as the engine path does. A recycled slot is why the clearing half exists.
                slots = env ? (slots | EnvSlot) : (slots & ~EnvSlot);
                _oSlots[i] = slots;
                facts |= StageTable.Fact.Restated;
                CasterGen++;
                if (env) _dbEnv++;
            }
            // main only: the route is shared, and a slot that is or was a PLT never stages on a worker (refused above)
            byte slotCls = main ? DbClsOf(part, recipe, WashPulls(_oWash[i]), _oDecal[i] != 0) : _oCls[i];
            if (slotCls != _oCls[i]) { _oCls[i] = slotCls; facts |= StageTable.Fact.Restated; if (!IsMover(i)) InvalidateStaticOrder(); DbSetGen++; }
            // ...and the split mode with it, both for a palette body and a flat wash whose diffuse reclassified to blended
            byte slotWash = main ? DbWashOf(part, recipe, WashPulls(_oWash[i]), _oCls[i], _oDecal[i] != 0) : _oWash[i];
            if (slotWash != _oWash[i]) { _oWash[i] = slotWash; facts |= StageTable.Fact.Restated; if (!IsMover(i)) InvalidateStaticOrder(); DbSetGen++; }
            // the owned name, not the registry id: `tid` is the batch sort key AND what the bind path binds
            TexRegistry.TryDrawable(diffuse, out uint diffuseName, out _);
            int tid = (int)diffuseName;
            // CX-188: is this resolve FINAL -- can its answer change without a TableSerial bump? Only a
            // final resolve is memoised; one still waiting on an arrival is re-asked next frame, which keeps
            // the arrival window live and leaves the skip to the steady state.
            // A resolve that is final the OTHER way counts too, or it re-resolves for ever: a part with no
            // diffuse at all (`bitmap null`) and one whose load FAILED both draw the white texel, and neither
            // can improve -- Fail bumps the serial once and the slot then answers the same for the session.
            // That is a real population, not a corner (junk material names on placeables: "2", NullTex,
            // Standardmaterial), and leaving it unsettled put every one of
            // them back on the per-frame re-resolve the skip exists to end.
            bool settled = (diffuseName != 0 && TexRegistry.StateOf(diffuse) != TexState.Loading) || TexRegistry.Final(diffuse);
            // No diffuse (`bitmap null`) or one still in flight draws on the white texel, as the engine does
            // (OwnedTextures.WhiteTid): handle 0 and GL name 0 sample transparent/opaque BLACK, which hid a door's sam.
            if (tid == 0)
            {
                // P60c: never white while a real texture is coming -- the load in flight, or a name a material may still
                // turn into another texture. The part sits out its frames and is asked again every frame until it draws. No
                // diffuse, or a failed one nothing can change, keeps the engine's own white. A hidden caster is not seen, and casts solid.
                if (!_recorded.On && !_oCastOnly[i] && DiffuseOnItsWay(recipe, diffuse)) { c = snap; Inc(ref Counters._skipTex); return Skipped; }
                if (!main && OwnedTextures.WhiteName == 0) { c = snap; return Deferred; }
                tid = main ? OwnedTextures.WhiteTid() : OwnedTextures.WhiteName;
            }
            if (!DbStageHandles(i, part, recipe, tid, main, ref slots, ref settled, out bool renamed)) { c = snap; return Deferred; }
            if (renamed) facts |= StageTable.Fact.Renamed;
            // CX-188: the record's own texture memos, written beside the resolve that produced them (they used to
            // sit at the tail of the function, which is the same point in the frame -- nothing between reads them).
            // The batch audit compares row.Tid against _recTid[i], and leaving it unwritten made every DB draw
            // report a "diffuse tid" mismatch -- 3333 of them, a false alarm that looked exactly like the real
            // texture fault it was sitting next to.
            _recTid[i] = tid;
            _recSlotMask[i] = slots;
            for (int s = 0; s < MapSlots; s++)
            {
                TexRegistry.TryDrawable(DbTexOf(part, recipe, s + 1), out uint mapName, out _);
                _recTidS[i * MapSlots + s] = (int)mapName;
            }
            // cleared only here and in NameCasterTextures, after all three things a retire invalidates: the handle row, the tid, the map tids
            _gate[i].TexStale = false;
            // The memo's own invalidation edges, both named on _recTexStamp: a registry write (TableSerial) and
            // this part's override column (DbTexDirty, from the Dirty.Texture fold). A resolve that did not
            // settle stamps 0, i.e. "ask again".
            _recTexStamp[i] = settled ? _stageTexSerial : 0;
        }
        // The PLT resolve is per INSTANCE: the atlas is one RG8 upload shared by every creature wearing it,
        // and the ten palette rows that colour it live on the part (a per-part scheme) or its object's record. Staged per draw slot here;
        // cleared when this slot's diffuse is not a PLT, so a slot that stops being one stops resolving.
        // Off the main thread we already proved above that the slot's PLT words and flags match, so no write is needed.
        if (main)
        {
            if (isPlt) PltColors.Stage(i, SceneDb.PartObj[part], part);
            // ...and for a content pair that reads the engine's PLTscheme feed the rows go up off an ORDINARY diffuse
            // too: its stage reads the wearer's scheme while its diffuse may carry palette intensity rather than a
            // composite. The flag says "rows, not a resolve", so nothing starts resolving.
            else if (readsPlt)
                PltColors.Stage(i, SceneDb.PartObj[part], part, rowsOnly: true);
            else PltColors.Clear(i);
        }
        if (StaleAuditArmed(i)) _saPltAt[i] = _frameSeq;

        // ---- what Rust cannot see of it ----
        DbId obj = SceneDb.PartObj[part];
        if (!SceneDb.Objects.Valid(obj))
        {
            _dbOrphan++;
            todo = new() { Rank = k, Facts = facts | StageTable.Fact.NotDrawn };
            return Skipped;
        }
        if (cls > (int)AlloyClass.Blended && Dissolves(i, _oTri[i], ref c)) facts |= StageTable.Fact.Dissolves;
        if (cls == (int)AlloyClass.Blended && lit && DbUntextured(i)) facts |= StageTable.Fact.Bare;
        if (DbDecalGround(i)) facts |= StageTable.Fact.Ground;
        if (TileHlod.IsProxySlot(i)) facts |= StageTable.Fact.Proxy;
        // the half of the record that stays is written from nothing, and says what kind of receiver the part is
        if ((_gate[i].RecGen != _recEpoch || _gate[i].RecEnroll != _gate[i].EnrollGen)
            && ((SceneDb.PartModel[part]?.Classification ?? 0) & HitTest.ClassEffect) != 0)
            facts |= StageTable.Fact.Effect;
        int feat = (int)_oFeat[i * 4];
        bool posed = _oBone[i] >= 0;
        // R1-19: a DB part CASTS. The admission is the engine path's own rule -- a part that writes depth, or
        // a blended one that is not posed (it casts at its record alpha through the masked stage's dither).
        // R1-33 honoured ObjFlag.NoShadow (AurDisableShadowing) AND the mesh's own `shadow 0`. CX-120
        // withdraws the mesh flag, measured. `shadow 0` is the engine's STENCIL-VOLUME class and the
        // tileset's TERRAIN carries it, so reading it as a verdict about Alloy's depth maps left the GROUND
        // out of the cascades: 227 casters in this area where the engine's own caster set has 3138. A ground with no depth of its
        // own in the map has nothing to win the comparison at its own texels, so every trunk, rock and bank
        // beside it shadowed it instead -- a FALSE 1,5..3,4u gap over whole tiles, which is the stepped slab
        // that lay across the forest path.
        // What settled it was the receiver's own lookup, run on the CPU over a ground grid around the player
        // against a readback of the very texels the shader samples: with the flag read, the cells around the
        // player reported 1,6..2,7u of occlusion where a ground that casts reads -0,03u (its own surface);
        // with it withdrawn the two grids agree cell for cell over 9x9 at 6u, every real cliff gap (3..17u)
        // included.
        // The OBJECT flag stays: AurDisableShadowing is an explicit per-object opt-out, not a statement
        // about which shadow system is running.
        if (posed && _oCls[i] == (byte)AlloyClass.Blended && CasterContentFeature(i, blended: true) != 0) facts |= StageTable.Fact.Casts;
        // shadow.meshflags and weather.coverall's views, the same as the fold asks them, so a part off the frustum and one in view cast alike
        facts |= ShadowFacts(i, part, recipe, out float lane, out byte castView, ref c);
        SetCastView(i, castView);
        todo = new()
        {
            Rank = k, Facts = facts | look.Of(cls, lit, feat), Feat = ShaderFeatures.WithPose(feat, posed),
            Slack = posed && (DrawRecipe.Flags(recipe) & RecipeFlag.Dangly) != 0 ? DbAnim.DanglyCasterSlack(part) : 0f, Lane = lane,
        };
        return Staged;
    }

    /// <summary>What the casters take of slot <paramref name="i"/>'s part by the fork's shadow rules, for the pass and for the fold ahead of it:
    /// whether its model's flags and the views let it cast (<see cref="ViewsAdmit"/>), whether it is there to cast alone, whether it is a
    /// head (P60, <see cref="HeadSkinEmi"/>), the lane that closes its record (<paramref name="lane"/>, <see cref="OccLane"/>) and the
    /// views it leaves out (<paramref name="view"/>, <see cref="_castView"/>).</summary>
    private static StageTable.Fact ShadowFacts(int i, int part, int recipe, out float lane, out byte view, ref StageCounters c)
    {
        RecipeFlag rf = DrawRecipe.Flags(recipe);
        int o = SceneDb.PartObj[part].Index;
        bool creature = CreatureObj(i) >= 0;
        bool head = creature && DrawRecipe.HeadName(SceneDb.PartModel[part]?.Name);
        lane = OccLane(creature, head && (rf & RecipeFlag.NoShadow) != 0, creature && !head && HeadHook(SceneDb.ObjAttachNode[o]),
                       Shadows.HeadSelf.V, Shadows.HatSelf.V);
        view = 0;
        StageTable.Fact facts = head ? StageTable.Fact.Head : 0;
        if ((rf & RecipeFlag.CastOnly) != 0) facts |= StageTable.Fact.CastOnly;
        if ((SceneDb.ObjFlags[o] & (ObjFlag.NoShadow | ObjFlag.Sky)) == 0 && !ViewsAdmit(i, part, recipe, creature, out view, ref c))
            facts |= StageTable.Fact.Mute;
        return facts;
    }

    /// <summary>Does slot <paramref name="i"/>'s part cast by its model's own shadow flags (<see cref="MeshMayCast"/>), or for the cover alone
    /// (<c>weather.coverall</c>)? A tile is its model's classification OR the placement <c>TileBuild</c> flagged: a sub-model or a loosely
    /// classified tile MDL is still tile ground. A part only one of the two rules admits leaves out the other's <paramref name="view"/>
    /// (<see cref="CastAdmits"/>); a creature's or a skinned part is never listed for the cover alone.</summary>
    private static bool ViewsAdmit(int i, int part, int recipe, bool creature, out byte view, ref StageCounters c)
    {
        bool tile = DrawRecipe.TileModel(SceneDb.PartModel[part]) || (SceneDb.ObjFlags[SceneDb.PartObj[part].Index] & ObjFlag.Tile) != 0;
        bool meshCasts = MeshMayCast(i, recipe, DbTexOf(part, recipe, 0), part, tile, creature, ref c);
        return CastAdmits(true, meshCasts, (DrawRecipe.Flags(recipe) & RecipeFlag.CastOnly) != 0,
                          !meshCasts && (_oBone[i] >= 0 || creature), Weather.CoverAll.V, out view);
    }

    /// <summary>The model's own shadow flags under <c>shadow.meshflags</c> (<see cref="MeshRule"/>). Past off, a hidden
    /// <c>render 0</c> mesh casts (not on a tile); past hidden, a mesh marked <c>shadow 0</c> casts nothing on a creature's head
    /// that keeps a caster (heads, <see cref="DrawRecipe.HeadModel"/>) or anywhere (all), where a tile part follows it only when
    /// its diffuse is known to make it a card (<see cref="TileCard"/>): tile ground carries the flag for the stock shadow volumes.</summary>
    private static bool MeshMayCast(int i, int recipe, TexId diffuse, int part, bool tile, bool creature, ref StageCounters c)
    {
        _castGuess[i] = false;
        RecipeFlag rf = DrawRecipe.Flags(recipe);
        int mode = Shadows.MeshFlags.V;
        bool shadow0 = (rf & RecipeFlag.NoShadow) != 0;
        // the head test reads the model's name and nodes: asked only where its answer is the one that counts
        bool head = mode == Shadows.MeshFlagsHeads && shadow0 && !tile && creature && DrawRecipe.HeadModel(SceneDb.PartModel[part]);
        int rule = MeshRule(mode, (rf & RecipeFlag.CastOnly) != 0, shadow0, tile, head);
        if (rule >= 0) return rule != 0;
        TexCoverage cov = TexRegistry.Coverage(diffuse);
        float holes = TexRegistry.Holes(diffuse);
        // still loading: cast until it lands, then re-stage seen or not (DbCastGuessesLanded); a worker writes only
        // its own slot, so the open flag reaches _castGuesses through the counters' fold
        if ((cov == TexCoverage.Unknown || holes < 0f) && TexRegistry.StateOf(diffuse) == TexState.Loading)
        {
            _castGuess[i] = true;
            c.CastGuessed = true;
            return true;
        }
        return !TileCard(_oCls[i], cov, holes, (_oSlots[i] & EnvSlot) != 0);
    }

    // P60 (Issues Log #454): a head shades none of itself. The mark rides emi.w: the slot mask has no bit left.
    /// <summary>A lit record's <c>emi.w</c> class as Rust writes it (<c>stage/write.rs</c>, <c>write_stable</c>): 1 a tile,
    /// <see cref="HeadSkinEmi"/> a creature's part-based head part (its skin and the meshes it marks shadow 0 alike,
    /// <paramref name="head"/>), -1 any other creature part or an effect, 0 an object. Set whatever <c>shadow.headskin</c> reads.</summary>
    internal static float EmiClass(bool tile, bool creature, bool fx, bool head)
        => tile ? 1f : creature && head ? HeadSkinEmi : fx || creature ? -1f : 0f;

    // P16 (Issues Log #416): what hangs on a creature's head casts from beyond its wearer's face.
    /// <summary>A record's occ.w (<c>shadow.headself</c>, <c>shadow.hatself</c>), which the layered caster stages push by and the lit stage
    /// reads nonzero as "on a creature": <paramref name="headPush"/> for a creature head's <c>shadow 0</c> mesh, <paramref name="hatPush"/>
    /// for a part worn on a creature's head that is no head itself (<see cref="HeadHook"/>), <see cref="CreatureLane"/> for any
    /// other creature part, and 0 off a creature. A push of 0 falls through to the lane.</summary>
    internal static float OccLane(bool creature, bool headShadow0, bool worn, float headPush, float hatPush)
        => !creature ? 0f : headShadow0 && headPush > 0f ? headPush : worn && hatPush > 0f ? hatPush : CreatureLane;

    /// <summary>Is <paramref name="node"/> one of a creature's head hooks (<c>head_g</c>, <c>head</c>, a head effect hook)? A hat
    /// or helmet hangs there; so does the part-based head itself, which <see cref="ShadowFacts"/> tells apart by its resref.</summary>
    internal static bool HeadHook(string? node) => node != null && node.StartsWith("head", StringComparison.OrdinalIgnoreCase);

    // P15 (Issues Log #416): the creature marker in occ.w.
    /// <summary>The occ.w a creature part carries when it takes no head push: negative, so no layered caster pushes it, and
    /// nonzero, so the lit stage gives its own surface the moving-caster layer's fitted sun bias (<c>shadow.biasfit</c>).</summary>
    internal const float CreatureLane = -1f;

    /// <summary><c>shadow.meshflags</c> where no texture decides: 1 casts, 0 does not, -1 = the tile part's diffuse decides
    /// (all only). <paramref name="head"/> is a creature's part-based head that keeps a caster; off is v0.14.0's every drawn
    /// part, hidden adds the hidden casters and drops nothing.</summary>
    internal static int MeshRule(int mode, bool castOnly, bool shadow0, bool tile, bool head)
        => mode == Shadows.MeshFlagsOff || (tile && castOnly) ? (castOnly ? 0 : 1)
         : !shadow0 || mode == Shadows.MeshFlagsHidden ? 1
         : mode == Shadows.MeshFlagsHeads ? (head && !tile ? 0 : 1)
         : tile ? -1 : 0;

    /// <summary>Does a tile part's diffuse make it a card or foliage, which follows its <c>shadow 0</c>, rather than ground?
    /// Drawn see-through, its alpha coverage (not an env map's reflectivity), and at least <see cref="TileCardHoles"/> of
    /// its texels cut. An answer still unknown (coverage, or the hole share of a format the scan skips) is ground.</summary>
    internal static bool TileCard(byte cls, TexCoverage cov, float holes, bool envMapped)
        => cls != (byte)AlloyClass.Opaque && (cov is TexCoverage.Cutout or TexCoverage.Blended) && !envMapped
           && holes >= TileCardHoles;

    /// <summary>The share of texels the 0.2 cutout drops from which a tile part reads as a card, not ground with stray
    /// alpha. Not <c>shadow.maskholes</c>: that gate picks mask or slab for casting and keeps leaf cards solid.</summary>
    internal const float TileCardHoles = 0.05f;

    /// <summary>The slot's part is there for its shadow alone (<see cref="RecipeFlag.CastOnly"/>). The fold writes its record and says whether it
    /// casts; a pass routes it only while that record does not stand (<c>route.rs</c>, <c>only_casts</c>), and draws it never.</summary>
    internal static readonly bool[] _oCastOnly = StageTable.Pinned<bool>(MaxOwned);

    /// <summary>Per slot: <see cref="MeshMayCast"/> let a tile part cast on a diffuse still loading, so the slot has to
    /// re-stage once it lands, seen or not; an off-screen card would otherwise keep casting into the maps and the bake.</summary>
    private static readonly bool[] _castGuess = new bool[MaxOwned];
    private sealed class CastGuessState { public int Pending; public int Serial = -1; }
    private static readonly CastGuessState _castGuesses = new();

    /// <summary>Some tile part still casts on a guess: the lightmap bake waits, so a page is never cached on one.</summary>
    internal static bool CastGuessesOpen => System.Threading.Volatile.Read(ref _castGuesses.Pending) != 0;

    /// <summary>How many slots cast on a guess right now, for the bake's log lines. Cold: a walk of the slot table.</summary>
    internal static int CastGuessCount()
    {
        int n = 0;
        for (int i = 0; i < _ownCount; i++) if (_castGuess[i]) n++;
        return n;
    }

    /// <summary>A stage said that some tile part casts on a guess (<see cref="StageCounters.CastGuessed"/>).</summary>
    private static void NoteCastGuess() => System.Threading.Volatile.Write(ref _castGuesses.Pending, 1);

    /// <summary>Re-stage every slot whose cast admission was a guess on a texture that has since landed or failed,
    /// through the gate a retired texture name takes (<see cref="NoteTexStalePending"/>), so off-screen parts go too. From the
    /// feed beside the reclassify, once per texture-table edge while any guess is open.</summary>
    internal static void DbCastGuessesLanded()
    {
        CastGuessState s = _castGuesses;
        int serial = TexRegistry.TableSerial;
        if (System.Threading.Volatile.Read(ref s.Pending) == 0 || serial == s.Serial) return;
        s.Serial = serial;
        System.Threading.Interlocked.Exchange(ref s.Pending, 0);
        bool marked = false;
        for (int i = 0; i < _ownCount; i++)
        {
            if (!_castGuess[i]) continue;
            int part = _oDbPart[i], recipe = _oDbRecipe[i];
            if (part >= 0 && recipe >= 0 && TexRegistry.StateOf(DbTexOf(part, recipe, 0)) == TexState.Loading)
            {
                NoteCastGuess();
                continue;
            }
            _castGuess[i] = false;
            // the mark and the memo together, as a retired name's: one without the other never clears
            _gate[i].TexStale = true; _recTexStamp[i] = 0;
            marked = true;
        }
        if (marked) NoteTexStalePending();
    }

    /// <summary>What the content programs say of a class, light and feature, kept for the next part with the same: a share meets few.</summary>
    private struct LookFacts
    {
        private int _cls, _feat;
        private bool _lit, _known;
        private StageTable.Fact _facts;

        internal StageTable.Fact Of(int cls, bool lit, int feat)
        {
            if (_known && _cls == cls && _lit == lit && _feat == feat) return _facts;
            (_cls, _lit, _feat, _known) = (cls, lit, feat, true);
            bool blendedHost = Issue.BlendedAlphaHost(lit, feat), ownDepth = ContentPrograms.OwnDepth(feat), moves = ContentPrograms.MayMove(feat);
            bool joins = MoverJoins(cls, ShaderFeatures.OutOfPrepass(feat) || (blendedHost && ownDepth), moves,
                                    Issue.HostedBody(lit, feat) || Issue.ForwardOnlyHost(lit, feat) || blendedHost,
                                    _blendDepth && _prepassFeat && !ownDepth);
            return _facts = (moves ? StageTable.Fact.Deforms : 0) | (joins ? StageTable.Fact.Joins : 0)
                          | (ContentPrograms.Cuts(feat) ? StageTable.Fact.Cuts : 0)
                          | (ContentPrograms.DropsFade(feat) ? StageTable.Fact.Unfaded : 0);
        }
    }

    /// <summary>Takes what a share wrote off its pieces of the pass's lists, on the game thread and in the order of the shares: records
    /// and bounds to send, casters that changed. The counts go to the period.</summary>
    private static void TakeWritten(int w, ref StageCounters c)
    {
        ref StageTable.Wrote did = ref _stageDispatch.Wrote[w];
        int from = _stageDispatch.Shares[w].From, at = 2 * from, n = _stageDispatch.Written[w];
        if (n == 0) return;
        _stageDispatch.Written[w] = 0;
        foreach (int slot in _dirtyOf.AsSpan(at, did.Dirty)) MarkRecordDirty(slot, ref c);
        foreach (int one in _touchedOf.AsSpan(at, did.Touched))
        {
            int slot = one >> StageTable.Touch.Shift;
            NoteCasterTouched(slot);
            if ((one & StageTable.Touch.StillBox) != 0)
            {
                _staticBox.Gen++;
                if (BatchTable.Keeps(slot)) _staticBox.BatchGen++;
            }
            if ((one & StageTable.Touch.Flipped) != 0) NoteCastFlip(slot, (one & StageTable.Touch.Casts) != 0, ref c);
        }
        foreach (int slot in _boundsOf.AsSpan(at, did.Bounds)) MarkSphereDirty(slot);
        c.RecStable += did.Stable; c.OwnDissolve += did.Dissolve; c.CastChanged |= did.Fades != 0;
        BoxGen += did.Boxes;
        _dbCastOn += did.CastsOn; _dbCastOff += did.CastsOff; _dbRecModel += did.Moved; _dbRecOther += did.Other;
        RecTile += did.Tiles; RecObject += did.Objects; RecCreature += did.Creatures;
        ReadOnlySpan<StageTable.Todo> done = _todo.AsSpan(from, n);
        if (StaleAuditOn) NoteRecWhy(done, in did);
        if (did.Misses > 0)
            foreach (ref readonly StageTable.Todo t in done)
                if ((t.Why & StageTable.Missed) != 0) NoteSettledMiss(_pass[t.Rank], _bRow[t.Rank].Item, (int)(t.Why & ~StageTable.Missed));
        for (int d = 0; d < n && _dbRecDump < 2; d++) DumpRecord(done[d].Rank);
    }

    /// <summary>One TILE record and one OBJECT record, in full, once each. Tiles render near-black while
    /// objects light normally through the same shader, so the answer is whichever record lane differs --
    /// and no counter carries a lane.</summary>
    private static void DumpRecord(int k)
    {
        if (_pkVerdict[k] != Staged) return;
        int i = _pass[k], part = _oDbPart[i];
        bool isTile = !_bRow[k].HasGob;
        if (isTile == _dbDumpedTile && _dbRecDump != 0) return;
        _dbDumpedTile = isTile;
        _dbRecDump++;
        ref DrawRecordBlock r = ref _dData[i];
        _log?.Info($"AlloyRenderer: [db] {(isTile ? "TILE" : "OBJ ")} part={part} lit={_oLit[i]} "
                   + $"amb=({r.AmbR:F3},{r.AmbG:F3},{r.AmbB:F3},{r.AmbW:F3}) "
                   + $"dif=({r.DifR:F3},{r.DifG:F3},{r.DifB:F3},{r.DifW:F3}) "
                   + $"emi=({r.EmiR:F3},{r.EmiG:F3},{r.EmiB:F3},w={r.EmiW:F1}) "
                   + $"slots={_recSlotMask[i]} feat=({r.FeatX:F1},{r.FeatY:F1},{r.FeatZ:F1},{r.FeatW:F1}) "
                   + $"alpha={r.Alpha:F3} dissolve={r.Dissolve:F3} hidden={r.Ext.Ext2.W:F3} "
                   + $"pbr=({r.PbrR:F2},{r.PbrG:F2},{r.PbrB:F2}) texH0={DrawRecipe.TexHandle(_oDbRecipe[i], 0) != 0} "
                   + $"lmrect={LightmapBake.HasRecordForSelfCheck(i)}");
    }

    private const int SettledMissLines = 8;
    /// <summary>Of how many audits of a settled part one asks its textures too, which cost as much as the rest of it.</summary>
    private const int TexAuditTurns = 8;

    /// <summary>The settled audit's lifetime count of writers it caught.</summary>
    private sealed class SettledMisses { public long Misses; }
    private static readonly SettledMisses _settledAt = new();

    /// <summary>Root object carrying shared submersion wetness for <paramref name="o"/> (creature body for
    /// attached armour/head/cloak/weapon riders, or <paramref name="o"/> itself for standalone objects).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WetRootObj(int o)
    {
        DbId root = SceneDb.ObjRunRoot[o];
        return SceneDb.Objects.Valid(root) ? root.Index : o;
    }

    /// <summary>A settled slot's audit rewrote its record, so a writer skipped its mark: named, because the
    /// skip would have drawn the old record for as long as the slot's audit turn took to come round.</summary>
    private static void NoteSettledMiss(int i, int part, int why)
    {
        long n = System.Threading.Interlocked.Increment(ref _settledAt.Misses);
        if (n <= SettledMissLines) _log?.Info($"AlloyRenderer: [settled] MISS slot {i} part {part}: the record changed with no mark (why 0x{why:x})");
    }

    /// <summary>How many [db tiletex] lines the probe prints before it is done.</summary>
    private const int TileTexLines = 4;
    private static int _tileTexProbed;
    private static int _tileStages;
    private static float _tileMaxR;
    private static int _tileMaxPart = -1, _tileMaxRecipe = -1;
    private static Vector3 _tileMaxLo, _tileMaxHi, _tileMaxWc;
    private static float _tileMaxD, _tileMaxRad;
    private static bool _saidTileMax;

    /// <summary>Why a TILE record carries the white stand-in while the census says its recipe resolved.
    /// Prints the whole chain once the records have settled: the recipe's diffuse id, the registry's state
    /// for it, whether a handle exists, the per-part override, and how many times this population has been
    /// staged at all -- a record that is staged ONCE and never again cannot pick up a late arrival.</summary>
    private static void TileTexProbe(int part, int recipe, uint h0)
    {
        // Both one-shots have printed: there is nothing left to measure, and this runs per part per frame
        // for the rest of the session (review #5).
        if (_saidTileMax && _tileTexProbed >= TileTexLines) return;
        DbId po = SceneDb.PartObj[part];
        if (!SceneDb.Objects.Valid(po)) return;
        bool isTile = (SceneDb.ObjFlags[po.Index] & ObjFlag.Tile) != 0;
        if (isTile) _tileStages++;
        // The pale wedge is geometry and it is BIG: track the widest tile surface staged and name it once,
        // with everything needed to find it in the content.
        // Rank by PROJECTED size, not world radius: every tile is ~7u across, so world radius names nothing.
        // What covers a third of the frame is a surface that is large AND close.
        if (!_saidTileMax
            && MeshArena.Bounds(DrawRecipe.Range(recipe), out Vector3 blo, out Vector3 bhi, out Vector3 bc, out float brad))
        {
            Vector3 wc = Vector3.Transform(bc, SceneDb.PartWorld[part]);
            float d = (wc - _eyePos).Length();
            float screen = d > 0.01f ? brad / d : brad;
            if (screen > _tileMaxR)
            {
                _tileMaxR = screen;
                _tileMaxPart = part; _tileMaxRecipe = recipe;
                _tileMaxLo = blo; _tileMaxHi = bhi;
                _tileMaxWc = wc; _tileMaxD = d; _tileMaxRad = brad;
            }
        }
        if (_dbPasses < 600) { _tileMaxR = 0f; _tileMaxPart = -1; }
        if (_dbPasses >= 600 && !_saidTileMax && _tileMaxPart >= 0)
        {
            _saidTileMax = true;
            CX.Alloy.Mdl.MeshDef? bm = DrawRecipe.Mesh(_tileMaxRecipe);
            DbId bo = SceneDb.PartObj[_tileMaxPart];
            _log?.Info($"AlloyRenderer: [db tilemax] the widest DRAWN surface: part={_tileMaxPart} "
                       + $"model='{SceneDb.PartModel[_tileMaxPart]?.Name}' node={SceneDb.PartNode[_tileMaxPart]} "
                       + $"flags={(SceneDb.Objects.Valid(SceneDb.PartObj[_tileMaxPart]) ? SceneDb.ObjFlags[SceneDb.PartObj[_tileMaxPart].Index] : ObjFlag.None)} "
                       + $"kind={SceneDb.PartKindOf[_tileMaxPart]} cls={_oCls[SceneDb.PartSlot[_tileMaxPart] >= 0 ? SceneDb.PartSlot[_tileMaxPart] : 0]} "
                       + $"screenR={_tileMaxR:F3} worldR={_tileMaxRad:F1} dist={_tileMaxD:F1} "
                       + $"centre=({_tileMaxWc.X:F1},{_tileMaxWc.Y:F1},{_tileMaxWc.Z:F1}) lo=({_tileMaxLo.X:F1},{_tileMaxLo.Y:F1},{_tileMaxLo.Z:F1}) "
                       + $"hi=({_tileMaxHi.X:F1},{_tileMaxHi.Y:F1},{_tileMaxHi.Z:F1}) "
                       + $"objWorld.t=({(SceneDb.Objects.Valid(bo) ? SceneDb.ObjWorld[bo.Index].Translation : default)}) "
                       + $"| tex0='{(bm != null ? bm.Textures[0] : "?")}' verts={(bm != null ? bm.Positions.Length : 0)} "
                       + $"handle={(TexRegistry.Handle(DbTexOf(_tileMaxPart, _tileMaxRecipe, 0)) != 0 ? "yes" : "NO")}");
        }
        if (!isTile || _tileTexProbed >= TileTexLines || _dbPasses < 600) return;
        _tileTexProbed++;
        TexId id = DbTexOf(part, recipe, 0);
        CX.Alloy.Mdl.MeshDef? m = DrawRecipe.Mesh(recipe);
        _log?.Info($"AlloyRenderer: [db tiletex] part={part} recipe={recipe} tileStages={_tileStages} "
                   + $"| recipeTex0={DrawRecipe.Tex(recipe, 0).Value} override={SceneDb.PartTexId[part * 4]} "
                   + $"used={id.Value} state={TexRegistry.StateOf(id)} handle={(TexRegistry.Handle(id) != 0 ? "yes" : "NO")} "
                   + $"h0={(h0 != 0 ? "yes" : "NO")} resident={TexRegistry.TryResident(id, out uint nm, out _)} glname={nm} "
                   + $"| mesh tex0='{(m != null ? m.Textures[0] : "?")}' lm={(m != null && m.Lightmapped)} "
                   + $"| cov={TexRegistry.Coverage(id)} cls={(AlloyClass)DrawRecipe.Cls(recipe)} "
                   + $"lit={_oLit[SceneDb.PartSlot[part] >= 0 ? SceneDb.PartSlot[part] : 0]} "
                   + $"alpha={SceneDb.PartAlpha[part]:F2} fade={SceneDb.PartFade[part]:F2} "
                   + $"count={_cIdx[SceneDb.PartSlot[part] >= 0 ? SceneDb.PartSlot[part] : 0]}");
    }

    /// <summary>Does this DB slot's part declare no diffuse at all (<c>bitmap null</c>)?</summary>
    internal static bool DbUntextured(int slot)
    {
        int part = _oDbPart[slot];
        return DbTexOf(part, SceneDb.PartRecipe[part], 0).IsNull;
    }

    /// <summary>The texture this part draws in <paramref name="slot"/> -- <see cref="SceneDb.PartTex"/>, the
    /// one selection the sampler and <c>.txi</c> paths resolve too.</summary>
    private static TexId DbTexOf(int part, int recipe, int slot) => SceneDb.PartTex(part, recipe, slot);

    /// <summary>Is this part environment-mapped? The engine's own routing condition,
    /// <c>Material::HasEnvMap(material) || GobHasEnvMap(gob)</c>: the INSTANCE was given one
    /// (<see cref="SceneDb.PartEnvMapped"/>) or the DIFFUSE declares one in its <c>.txi</c>
    /// (<c>envmaptexture</c>, <c>Material::ParseField</c> @0x5c5850).</summary>
    internal static bool DbEnvMapped(int part, TexId diffuse)
        => SceneDb.PartEnvMapped(part) || TexRegistry.EnvMapped(diffuse);

    /// <summary>The slot's WORLD box, which is what the area index files on. The recipe's box is model space
    /// (that is what lets one range serve every instance), so it goes through the part's matrix here -- the
    /// engine path read a box <c>ComputePartBBox</c> had already filled in world space at tile spawn.</summary>
    internal static void DbWriteWorldBox(int i, int recipe, in Matrix4x4 m)
    {
        Box b = DrawRecipe.ModelBox(recipe);
        ref Box held = ref _oBox[i];
        bool finite = float.IsFinite(b.Min.X) && float.IsFinite(b.Min.Y) && float.IsFinite(b.Min.Z)
                   && float.IsFinite(b.Max.X) && float.IsFinite(b.Max.Y) && float.IsFinite(b.Max.Z)
                   && float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13)
                   && float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23)
                   && float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33)
                   && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43);
        Vector3 lo, hi;
        bool validModelBox;
        if (!finite)
        {
            lo = held.Min; hi = held.Max; validModelBox = false;
        }
        else
        {
            validModelBox = b.Min.X <= b.Max.X && b.Min.Y <= b.Max.Y && b.Min.Z <= b.Max.Z && b.Min != b.Max;
            // Arvo's O(1) row-major AABB transform, matching cx_core::alloy::renderer_scene::world_box_transform_and_diff.
            float ax0 = m.M11 * b.Min.X, bx0 = m.M11 * b.Max.X;
            float ay0 = m.M21 * b.Min.Y, by0 = m.M21 * b.Max.Y;
            float az0 = m.M31 * b.Min.Z, bz0 = m.M31 * b.Max.Z;
            float loX = m.M41 + MathF.Min(ax0, bx0) + MathF.Min(ay0, by0) + MathF.Min(az0, bz0);
            float hiX = m.M41 + MathF.Max(ax0, bx0) + MathF.Max(ay0, by0) + MathF.Max(az0, bz0);

            float ax1 = m.M12 * b.Min.X, bx1 = m.M12 * b.Max.X;
            float ay1 = m.M22 * b.Min.Y, by1 = m.M22 * b.Max.Y;
            float az1 = m.M32 * b.Min.Z, bz1 = m.M32 * b.Max.Z;
            float loY = m.M42 + MathF.Min(ax1, bx1) + MathF.Min(ay1, by1) + MathF.Min(az1, bz1);
            float hiY = m.M42 + MathF.Max(ax1, bx1) + MathF.Max(ay1, by1) + MathF.Max(az1, bz1);

            float ax2 = m.M13 * b.Min.X, bx2 = m.M13 * b.Max.X;
            float ay2 = m.M23 * b.Min.Y, by2 = m.M23 * b.Max.Y;
            float az2 = m.M33 * b.Min.Z, bz2 = m.M33 * b.Max.Z;
            float loZ = m.M43 + MathF.Min(ax2, bx2) + MathF.Min(ay2, by2) + MathF.Min(az2, bz2);
            float hiZ = m.M43 + MathF.Max(ax2, bx2) + MathF.Max(ay2, by2) + MathF.Max(az2, bz2);

            lo = new Vector3(loX, loY, loZ);
            hi = new Vector3(hiX, hiY, hiZ);
            if (held.Min != lo || held.Max != hi)
            {
                if (StaticBoxMoved(i, in held, in lo, in hi))
                {
                    _staticBox.Gen++;
                    if (BatchTable.Keeps(i)) _staticBox.BatchGen++;
                }
                held.Min = lo; held.Max = hi;
                BoxGen++;
            }
        }
        ref CullBox cb = ref _dBox[i];
        Vector4 wantMin = validModelBox ? new Vector4(lo, cb.Min.W) : new Vector4(1f, 0f, 0f, cb.Min.W);
        Vector4 wantMax = validModelBox ? new Vector4(hi, cb.Max.W) : new Vector4(-1f, 0f, 0f, cb.Max.W);
        if (cb.Min != wantMin || cb.Max != wantMax)
        {
            cb.Min = wantMin; cb.Max = wantMax;
            MarkSphereDirty(i);
        }
    }

    private const float StaticBoxEps = 0.01f;

    private static bool StaticBoxMoved(int i, in Box prev, in Vector3 lo, in Vector3 hi)
    {
        int part = _oDbPart[i];
        if ((uint)part >= SceneDb.MaxParts) return false;
        DbId obj = SceneDb.PartObj[part];
        if (!SceneDb.Objects.Valid(obj) || (SceneDb.ObjFlags[obj.Index] & (ObjFlag.Tile | ObjFlag.Static)) == 0)
            return false;
        if (FluidWater.HasAnyBob && FluidWater.IsObjectBobbing(WetRootObj(obj.Index)))
            return false;
        return MathF.Abs(prev.Min.X - lo.X) > StaticBoxEps || MathF.Abs(prev.Min.Y - lo.Y) > StaticBoxEps
            || MathF.Abs(prev.Min.Z - lo.Z) > StaticBoxEps || MathF.Abs(prev.Max.X - hi.X) > StaticBoxEps
            || MathF.Abs(prev.Max.Y - hi.Y) > StaticBoxEps || MathF.Abs(prev.Max.Z - hi.Z) > StaticBoxEps;
    }

    private sealed class StaticBoxGenState { public int Gen, BatchGen; }
    private static readonly StaticBoxGenState _staticBox = new();

    /// <summary>Bumped when a tile or static part's <see cref="_oBox"/> moves past <see cref="StaticBoxEps"/>;
    /// what <c>DbKeyhole</c> reads instead of <see cref="BoxGen"/> so moving creatures do not re-sweep static
    /// keyhole columns every frame.</summary>
    internal static int StaticBoxGen { get => _staticBox.Gen; set => _staticBox.Gen = value; }

    /// <summary><see cref="StaticBoxGen"/> for the batch cache alone: only a box of a slot it HOLDS counts. A tile's
    /// animated parts (a swaying mast, a flag) move theirs every few frames and are routed live, so counting them
    /// threw the whole area's batches away each time.</summary>
    private static int StaticBatchGen => _staticBox.BatchGen;

    /// <summary>The static draw set changed under its readers by something other than a part's own move.</summary>
    internal static void StaticSetChanged() { _staticBox.Gen++; _staticBox.BatchGen++; }

    /// <summary>Bumped wherever a slot's <see cref="_oBox"/> actually CHANGES -- which is
    /// <see cref="DbWriteWorldBox"/> and nothing else -- so a reader whose answer is a function of those boxes
    /// (<c>DbKeyhole.Write</c>'s dissolve verdict) re-derives only when this moves. Not interlocked on purpose:
    /// the staging walk runs on worker threads and this is only ever COMPARED, never counted.</summary>
    internal static int BoxGen;

    /// <summary>This slot's batch VAO key -- the arena SECTION its range lives in, so the static and skinned
    /// formats cut apart and nothing else does. Taken from the RANGE, not the recipe's skin flag: the arena
    /// decides the section, and a key from a second opinion binds the batch to the wrong buffers when they
    /// disagree.</summary>
    private static int DbVaoKey(int i)
        => (int)MeshArena.FormatOf(DrawRecipe.Range(_oDbRecipe[i]));

    /// <summary>Chart offers left this frame. An area's whole tile set would otherwise be read off the arena
    /// in one pass -- each offer takes the arena lock and allocates the job's arrays -- so the enrolment is
    /// dripped over frames.</summary>
    internal static int _dbOfferBudget;
    /// <summary>Offers one frame may make. Small: the charter's own queue is the real throttle and a miss
    /// costs the next frame nothing.</summary>
    private const int DbOffersPerFrame = 8;
    /// <summary>Called once per world pass, before any part stages.</summary>
    internal static void DbChartFrame() => _dbOfferBudget = DbOffersPerFrame;
    /// <summary>DB slots staged whose object had already been freed -- a feed bug, counted rather than drawn
    /// against object 0.</summary>
    internal static int _dbOrphan;
    /// <summary>Records the DB stage has turned the env-map bit on for, for the <c>[db]</c> census.</summary>
    internal static int _dbEnv;
    private static int _dbDumped;
    private static int _dbRecDump;
    private static bool _dbDumpedTile;
}
