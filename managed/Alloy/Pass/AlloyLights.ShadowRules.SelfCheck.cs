using System;
using System.Numerics;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>What casts a shadow and from where, held as pure rules beside the light suite: the mesh flags, the push that
/// keeps a head's own hair and hat off its face, the head names, and which lights cast.</summary>
internal static unsafe partial class AlloyLights
{
    /// <summary>The caster rules, each worked by hand below. Called by <see cref="SelfCheck"/>.</summary>
    private static void ShadowRulesSelfCheck(Checker check, string litFs)
    {
        // what casts: shadow.meshflags (mode, cast-only, shadow 0, tile, head) and shadow.stocklight, as pure rules
        const int mfOff = Shadows.MeshFlagsOff, mfHidden = Shadows.MeshFlagsHidden, mfHeads = Shadows.MeshFlagsHeads, mfAll = Shadows.MeshFlagsAll;
        check.Expect(AlloyRenderer.MeshRule(mfOff, false, true, false, true) == 1 && AlloyRenderer.MeshRule(mfOff, true, false, false, false) == 0
                     && AlloyRenderer.MeshRule(mfHidden, false, true, false, true) == 1 && AlloyRenderer.MeshRule(mfHidden, false, true, true, false) == 1
                     && AlloyRenderer.MeshRule(mfHidden, true, false, false, false) == 1 && AlloyRenderer.MeshRule(mfHidden, true, false, true, false) == 0
                     && AlloyRenderer.MeshRule(mfHeads, false, true, false, false) == 1 && AlloyRenderer.MeshRule(mfHeads, false, true, false, true) == 0
                     && AlloyRenderer.MeshRule(mfHeads, false, true, true, false) == 1 && AlloyRenderer.MeshRule(mfHeads, true, false, false, false) == 1
                     && AlloyRenderer.MeshRule(mfHeads, true, false, true, false) == 0 && AlloyRenderer.MeshRule(mfHeads, false, false, false, true) == 1
                     && AlloyRenderer.MeshRule(mfAll, false, true, false, false) == 0 && AlloyRenderer.MeshRule(mfAll, false, true, true, false) == -1
                     && AlloyRenderer.MeshRule(mfAll, true, false, false, false) == 1 && AlloyRenderer.MeshRule(mfAll, false, false, true, false) == 1
                     && Shadows.MeshFlags.Default == mfHidden,
                     "meshflags off casts every drawn part and no hidden one; hidden (the default) adds the hidden ones and drops nothing; "
                     + "heads drops shadow 0 on a creature's head alone; all drops it everywhere, a tile part by its diffuse; a hidden mesh "
                     + "never casts on a tile");
        // ...and shadow.headself: the record's occ.w, pushed in every layered caster stage along the view's light (the sun's
        // travel, or out along a point light's ray), the clip lines themselves untouched
        const string push = "if (d.occ.w > 0.0)\n        gl_Position += CxCastPush(uViewTbl[vi], (d.model * (bb >= 0 ? CxSkinMat(bb) * vec4(aPos, 1.0) "
                            + ": vec4(aPos, 1.0))).xyz, d.occ.w);";
        check.Expect(CasterPass.CastLayerVs.Contains(push) && ShaderSource.Get("cx_castlaymask_v.glsl").Contains(push)
                     && AlloyRenderer.OwnedLitVs.Contains("if (d.occ.w > 0.0) gl_Position += CxCastPush(uViewTbl[vi], world.xyz, d.occ.w);")
                     && CasterGather.ViewTblDecl.Contains("vec3 u = v.c.y != 0.0 ? w - v.a.xyz : v.b.xyz;")
                     && CasterGather.ViewTblDecl.Contains("push = z < v.d.z ? 0.0 : min(push, len * (v.a.w / max(z, 1e-6) - 1.0));")
                     && CasterGather.ViewTblDecl.Contains("return v.vp * vec4(u * (max(push, 0.0) / len), 0.0);")
                     && CasterGather.ViewNearAt() == 30 * sizeof(float)
                     && Shadows.HeadSelf.Default == Shadows.HeadSelfDefault && Shadows.HeadSelf.Min == 0f,
                     "headself pushes a head's shadow 0 mesh away from the light in the layered caster stages, 0 = no push");
        // P16 (#416): occ.w's lanes -- a head's shadow 0 mesh takes headself, a part hung on a head hook that is no head takes
        // hatself, any other creature part the creature lane (never pushed, read by the lit stage), and nothing else a lane
        const float cl = AlloyRenderer.CreatureLane;
        check.Expect(AlloyRenderer.OccLane(true, true, false, 0.08f, 0.3f) == 0.08f && AlloyRenderer.OccLane(true, false, true, 0.08f, 0.3f) == 0.3f
                     && AlloyRenderer.OccLane(true, false, false, 0.08f, 0.3f) == cl && AlloyRenderer.OccLane(true, true, false, 0f, 0.3f) == cl
                     && AlloyRenderer.OccLane(true, false, true, 0.08f, 0f) == cl && AlloyRenderer.OccLane(false, true, true, 0.08f, 0.3f) == 0f
                     && Shadows.HatSelf.Default == Shadows.HatSelfDefault && Shadows.HatSelf.Min == 0f,
                     "occ.w: headself on a head's shadow 0 mesh, hatself on what hangs on a head, the creature lane on the rest of a creature");
        check.Expect(AlloyRenderer.HeadHook("head_g") && AlloyRenderer.HeadHook("head") && AlloyRenderer.HeadHook("HEAD_G")
                     && !AlloyRenderer.HeadHook("torso_g") && !AlloyRenderer.HeadHook("pmd0") && !AlloyRenderer.HeadHook(null),
                     "a hat hangs on a head hook (head_g, head), never on the torso or the root");
        // ...and the lit stage marks a creature's own surface before its one sun lookup (P15's fitted bias reads the mark);
        // the lookup's head only, since upstream's gate (sunGate) took the place of sunNdl in its arguments
        int markAt = litFs.IndexOf("cxSunOnCreature = d.occ.w != 0.0 ? 1.0 : 0.0;", StringComparison.Ordinal);
        check.Expect(markAt >= 0 && litFs.IndexOf("float sunVis = (slots & CX_SLOT_NOSHADOW) != 0 ? 1.0 : CxSunShadow(vWorld, N, ",
                                                    StringComparison.Ordinal) > markAt,
                     "the lit stage sets cxSunOnCreature from the record before the sun visibility");
        // ...never across a lamp cube's planes: a vertex the near plane clips stays clipped (what the light skips up close,
        // its bearer's head among it), and one by the far plane stops on it
        check.Expect(CasterPass.CastPushAt(0.08f, 0.9f, 0.9f, 1f, 10f) == 0f && CasterPass.CastPushAt(0.08f, 2f, 2.2f, 1f, 10f) == 0.08f
                     && MathF.Abs(CasterPass.CastPushAt(0.08f, 9.95f, 9.95f, 1f, 10f) - 0.05f) < 1e-4f
                     && CasterPass.CastPushAt(0.08f, 11f, 11f, 1f, 10f) == 0f,
                     "a point light's face pushes no vertex inside its near plane, and none past its far one");
        check.Expect(CX.Alloy.Db.DrawRecipe.HeadName("pmd0_head021") && CX.Alloy.Db.DrawRecipe.HeadName("PFH0_Head005")
                     && CX.Alloy.Db.DrawRecipe.HeadName("pfe2_head010") && !CX.Alloy.Db.DrawRecipe.HeadName("pmh0_chest001")
                     && !CX.Alloy.Db.DrawRecipe.HeadName("pmh0_head") && !CX.Alloy.Db.DrawRecipe.HeadName("plc_head01")
                     && !CX.Alloy.Db.DrawRecipe.HeadName("c_dwarf") && !CX.Alloy.Db.DrawRecipe.HeadName(null),
                     "a part-based head's resref is p, a gender and a race letter, the phenotype, _head and a number");
        // ...and the guard: a head keeps its shadow 0 only while a caster of its own is left (meshes as render, shadow, cube side)
        static CX.Alloy.Mdl.ModelDef Head(string name, params (bool Render, bool Shadow, float Side)[] ms)
        {
            var nodes = new CX.Alloy.Mdl.NodeDef[ms.Length];
            for (int k = 0; k < nodes.Length; k++)
                nodes[k] = new CX.Alloy.Mdl.NodeDef { Index = k, Kind = CX.Alloy.Mdl.NodeKind.TriMesh, Mesh = new CX.Alloy.Mdl.MeshDef
                    { Render = ms[k].Render, Shadow = ms[k].Shadow, Indices = new uint[] { 0, 1, 2 },
                      Positions = new[] { Vector3.Zero, new Vector3(ms[k].Side) } } };
            return new CX.Alloy.Mdl.ModelDef { Name = name, Nodes = nodes };
        }
        check.Expect(CX.Alloy.Db.DrawRecipe.HeadModel(Head("pmd0_head021", (true, true, 0.2f), (true, false, 0.25f)))
                     && CX.Alloy.Db.DrawRecipe.HeadModel(Head("pfh0_head005", (true, false, 0.25f), (false, true, 0.2f)))
                     && !CX.Alloy.Db.DrawRecipe.HeadModel(Head("pmd0_head021", (true, false, 0.25f), (true, false, 0.2f)))
                     && !CX.Alloy.Db.DrawRecipe.HeadModel(Head("pmd0_head021", (true, false, 0.25f), (false, false, 0.2f)))
                     && !CX.Alloy.Db.DrawRecipe.HeadModel(Head("pmo0_head198", (true, false, 0.46f), (true, true, 0.03f)))
                     && !CX.Alloy.Db.DrawRecipe.HeadModel(Head("pfh0_head005", (true, false, 0.25f), (false, true, 0.03f)))
                     && !CX.Alloy.Db.DrawRecipe.HeadModel(Head("plc_well01", (true, true, 0.2f), (true, false, 0.25f))),
                     "a head honours shadow 0 only while it keeps a shadow 1 mesh of a skull's size, drawn or a hidden core; one left "
                     + "with nothing, or with only eyes, a strap or a speck of a core, is no head to the rule and casts every drawn part");
        check.Expect(CX.Alloy.Db.DbLights.LightCastsAt(true, true, true, false, true) && CX.Alloy.Db.DbLights.LightCastsAt(false, true, true, true, true)
                     && !CX.Alloy.Db.DbLights.LightCastsAt(false, true, false, true, true) && !CX.Alloy.Db.DbLights.LightCastsAt(false, false, true, true, true)
                     && !CX.Alloy.Db.DbLights.LightCastsAt(false, true, true, true, false) && CX.Alloy.Db.DbLights.LightCastsAt(true, false, false, false, false),
                     "a light casts by its node's own flag, or by SetShadows' live one on a dynamic node under stocklight; the live flag never takes one away");
    }
}
