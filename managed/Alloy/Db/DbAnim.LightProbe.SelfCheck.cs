using System;
using System.Numerics;
using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Alloy.Db;

/// <summary>The light effect's run and the light probe, over a synthetic light-only model. Part of the suite whose one
/// entry point is <c>DbAnim.SelfCheck.cs</c>'s <c>SelfCheck</c>.</summary>
public static unsafe partial class DbAnim
{
    /// <summary>The flags <c>CNWCVisualEffectOnObject::ApplyLightSource</c> @0x816290 plays a light effect with.</summary>
    private const int LightEffectFlags = RunFlags.FadeOut | RunFlags.NoFadeIn;

    /// <summary>A light effect as <c>fx_light_clr</c> is built: a dummy root over two lights, and "dark_vision", 0.3 s
    /// long, keying the first light's colour to 0.3 grey and its radius from 0 to 60.</summary>
    private static ModelDef LightEffect()
    {
        var m = new ModelDef { Name = "cx_selfcheck_lamp", AnimScale = 1f, BMin = new Vector3(-1f), BMax = new Vector3(1f) };
        m.Nodes = new[]
        {
            new NodeDef { Name = "root", Index = 0, Parent = -1, Children = new[] { 1 }, Kind = NodeKind.Dummy },
            new NodeDef { Name = "lamp", Index = 1, Parent = 0, Children = new[] { 2 }, Kind = NodeKind.Light,
                          Light = new LightDef() },
            new NodeDef { Name = "spark", Index = 2, Parent = 1, Children = Array.Empty<int>(), Kind = NodeKind.Light,
                          Light = new LightDef() },
        };
        for (int i = 0; i < m.Nodes.Length; i++) m.NodeByName[m.Nodes[i].Name] = i;
        var colour = new ControllerTrack
        {
            Type = Ctl.LightColor, Columns = 3, Times = new[] { 0.3f }, Values = new[] { 0.3f, 0.3f, 0.3f },
        };
        var radius = new ControllerTrack
        {
            Type = Ctl.LightRadius, Columns = 1, Times = new[] { 0f, 0.3f }, Values = new[] { 0f, 60f },
        };
        m.Anims = new[]
        {
            new AnimDef
            {
                Name = "dark_vision", Length = 0.3f, TransTime = 0f, AnimRoot = "root",
                Nodes = new[]
                {
                    new AnimNode { Name = "root", Parent = -1 },
                    new AnimNode { Name = "lamp", Parent = 0, Controllers = new[] { colour, radius } },
                    new AnimNode { Name = "spark", Parent = 1 },
                },
            },
        };
        return m;
    }

    /// <summary>The light effect played the way the game plays it, stepped 0.1 s. Oracle, by hand from the keys: radius
    /// 20, 40, 60 after three steps, 60 posed again and held once the run leaves the queue, 60 held by a re-play every
    /// step; one 0.009 s step before the model is destroyed leaves 60 x 0.009 / 0.3 = 1.8, which the probe counts once.</summary>
    private static void LightEffectRuns(Checker check)
    {
        LightProbeState was = _lightProbe;
        _lightProbe = new LightProbeState { Quiet = true };
        DbId scene = SceneDb.Scenes.Alloc();
        check.Expect(!scene.IsNull, "a fixture scene is free for the light effect runs");
        if (scene.IsNull) { _lightProbe = was; return; }
        try
        {
            LightOnlyScan(check, scene);
            PlayedOnce(check, scene);
            ReplayedEveryStep(check, scene);
            DestroyedMidRun(check, scene);
            RecycledSlot(check, scene);
        }
        catch (Exception e) { check.Expect(false, $"the light effect runs threw: {e.GetType().Name}: {e.Message}"); }
        finally
        {
            _lightProbe = was;
            SceneDb.Scenes.Free(scene);
        }
    }

    /// <summary>Only lights over dummies make a light-only object. Oracle: the model's own node kinds.</summary>
    private static void LightOnlyScan(Checker check, DbId scene)
    {
        DbId lamp = LightSubject(LightEffect(), scene, out _);
        check.Expect(!lamp.IsNull && _lightOnly[lamp.Index], "a dummy over two lights is a light-only model");
        if (!lamp.IsNull) Drop(lamp);
        ModelDef chain = Chain();
        DbId bare = LightSubject(chain, scene, out _);
        check.Expect(!bare.IsNull && !_lightOnly[bare.Index], "three dummies with no light are not");
        if (!bare.IsNull) Drop(bare);
        ModelDef mixed = LightEffect();
        mixed.Nodes[2].Kind = NodeKind.TriMesh;
        DbId drawn = LightSubject(mixed, scene, out _);
        check.Expect(!drawn.IsNull && !_lightOnly[drawn.Index], "a light beside a mesh is not");
        if (!drawn.IsNull) Drop(drawn);
    }

    /// <summary>Played once, stepped past its end: the ramp, its last key posed once more, then the run leaves and the
    /// light holds 60.</summary>
    private static void PlayedOnce(Checker check, DbId scene)
    {
        DbId obj = LightSubject(LightEffect(), scene, out int first);
        check.Expect(!obj.IsNull, "a light effect object could be made");
        if (obj.IsNull) return;
        int lamp = first + 1;
        check.Expect(PlayAnimation(obj, "dark_vision", 1f, LightEffectFlags, 0f) == 1, "the light effect plays");
        float r1 = StepLamp(obj, lamp), r2 = StepLamp(obj, lamp), r3 = StepLamp(obj, lamp);
        check.Expect(MathF.Abs(r1 - 20f) < 1e-2f && MathF.Abs(r2 - 40f) < 1e-2f && MathF.Abs(r3 - 60f) < 1e-2f,
                     $"the radius ramps 20, 40, 60 over three 0.1 s steps (got {r1:F3}, {r2:F3}, {r3:F3})");
        float r4 = StepLamp(obj, lamp);
        check.Expect(r4 == 60f && _runN[obj.Index] == 1, $"past its end the run poses its last key once more ({r4:F3})");
        float r5 = StepLamp(obj, lamp);
        check.Expect(_runN[obj.Index] == 0 && r5 == 60f, $"then it leaves the queue and the light keeps 60 ({r5:F3})");
        check.Expect(_lightProbe.Fresh == 1 && _lightProbe.Finished == 1 && _lightProbe.Destroyed == 0,
                     "the probe counts one fresh play and one finished run");
        Drop(obj);
    }

    /// <summary>Re-played before every step, as a game that asks for the light each update would: the run keeps its
    /// time, so the radius still reaches 60 and holds it. Destroyed after six advances, it is an ordinary destruction.</summary>
    private static void ReplayedEveryStep(Checker check, DbId scene)
    {
        DbId obj = LightSubject(LightEffect(), scene, out int first);
        check.Expect(!obj.IsNull, "a second light effect object could be made");
        if (obj.IsNull) return;
        int lamp = first + 1;
        int before = _lightProbe.Replayed;
        float third = 0f, last = 0f;
        for (int k = 0; k < 6; k++)
        {
            PlayAnimation(obj, "dark_vision", 1f, LightEffectFlags, 0f);
            last = StepLamp(obj, lamp);
            if (k == 2) third = last;
        }
        check.Expect(MathF.Abs(third - 60f) < 1e-2f && last == 60f && _runN[obj.Index] == 1,
                     $"a run re-played every step reaches 60 on the third and holds it (got {third:F3}, then {last:F3})");
        check.Expect(_lightProbe.Replayed - before == 5, "the probe counts five re-plays over the one run");
        int destroyed = _lightProbe.Destroyed, unmade = _lightProbe.Unmade;
        Drop(obj);
        check.Expect(_lightProbe.Destroyed - destroyed == 1 && _lightProbe.Unmade == unmade,
                     "destroyed six advances in, the run counts as destroyed but not as made and unmade every frame");
    }

    /// <summary>A model the game makes and unmakes every frame: one 0.009 s step, then destroyed with its run queued.</summary>
    private static void DestroyedMidRun(Checker check, DbId scene)
    {
        DbId obj = LightSubject(LightEffect(), scene, out int first);
        check.Expect(!obj.IsNull, "a third light effect object could be made");
        if (obj.IsNull) return;
        int lamp = first + 1;
        PlayAnimation(obj, "dark_vision", 1f, LightEffectFlags, 0f);
        Advance(obj, 0.009f, _runN[obj.Index]);
        float r = LitRadius1(lamp, -1f);
        int destroyed = _lightProbe.Destroyed, unmade = _lightProbe.Unmade;
        Drop(obj);
        check.Expect(MathF.Abs(r - 1.8f) < 1e-2f, $"one 0.009 s step of the ramp is radius 1.8 ({r:F3})");
        check.Expect(_lightProbe.Destroyed - destroyed == 1 && _lightProbe.Unmade - unmade == 1 && _lightProbe.FewestSteps == 1,
                     $"the probe counts the run made and unmade, one queue advance old (fewest {_lightProbe.FewestSteps})");
    }

    /// <summary>The slot a dropped lamp frees, taken straight back by <see cref="Subject"/>, which takes the tree before it
    /// seats the parts: the dead lamp's range still sits in the slot's columns, and none of it is live, so the chain is no
    /// light-only object and its run dies without reaching the probe.</summary>
    private static void RecycledSlot(Checker check, DbId scene)
    {
        DbId lamp = LightSubject(LightEffect(), scene, out _);
        if (lamp.IsNull) return;
        int slot = lamp.Index;
        Drop(lamp);
        DbId chain = Subject(Chain(), scene, out _);
        check.Expect(!chain.IsNull && chain.Index == slot && !_lightOnly[chain.Index],
                     "a recycled slot still naming a dead lamp's range is no light-only object");
        if (chain.IsNull) return;
        int destroyed = _lightProbe.Destroyed;
        PlayAnimation(chain, "wave", 1f, 0, 0f);
        Drop(chain);
        check.Expect(_lightProbe.Destroyed == destroyed, "...so its run dies without a word to the probe");
    }

    /// <summary>One <see cref="Subject"/> with its tree facts taken again once the parts are seated, as the seam's order
    /// (the tree first, then <see cref="ObjectCreated"/>) takes them, and the light columns cleared of a past tenant.</summary>
    private static DbId LightSubject(ModelDef m, DbId scene, out int first)
    {
        DbId obj = Subject(m, scene, out first);
        if (obj.IsNull) return obj;
        ScanTree(obj.Index);
        for (int k = 0; k < 3; k++) SceneDb.PartLitAnim[first + k] = 0;
        return obj;
    }

    /// <summary>One 0.1 s advance of <paramref name="obj"/>'s queue, then the radius column of part <paramref name="lamp"/>
    /// (-1 while no animation has written it).</summary>
    private static float StepLamp(DbId obj, int lamp)
    {
        Advance(obj, 0.1f, _runN[obj.Index]);
        return LitRadius1(lamp, -1f);
    }
}
