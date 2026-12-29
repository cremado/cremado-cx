using System;
using System.Numerics;
using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Alloy.Db;

/// <summary>Focus-lighting checks for <see cref="SceneFeed.LightingAt"/> (<c>Scene::GetLightingValueAtFocus</c>
/// @0x562aa0 + <c>LightManager::GetEmitterLighting</c> @0x5c1970). Oracle: hand-computed values from the
/// engine's linear attenuation, display-space directional sum, channel clamp to 1, and <c>CNWCArea::GetIsDark</c>
/// @0x805930 hysteresis thresholds (0.6062 dark / 0.8660 bright).</summary>
internal static class SceneFeedLightingSelfCheck
{
    private const float DarkThreshold = 0.6062f;
    private const float BrightThreshold = 0.8660f;
    private const float SunReach = 10000f;

    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "SceneFeed.Lighting.SelfCheck");
        int fadeWas = Lighting.Fadeout.V;
        bool darkWas = Lighting.DarkTest.V;
        bool ambWas = FrameInputs.HasAreaAmbient, difWas = FrameInputs.HasAreaDiffuse;
        Vector3 ambColWas = FrameInputs.AreaAmbient, difColWas = FrameInputs.AreaDiffuse;
        uint sceneWas = FrameInputs.LightScene;

        DbId world = default, otherWorld = default, gui = default;
        DbId sunObj = default, fxObj = default, composedObj = default, torchObj = default;
        DbId ambLit = default, difLit = default;
        DbId fxPart = default, composedPart = default, torchPart = default;
        DbId lampObj = default, plainObj = default, lampPart = default, plainPart = default, mainTile = default, mainLit = default;

        try
        {
            // light.darktest's stock rules on (its default): every case below but 5b's plain sum reads the same either way
            Lighting.DarkTest.V = true;
            Lighting.Fadeout.V = 0;
            SceneInputs.Revoke();
            DbInputs.Reset();

            world = SceneDb.Scenes.Alloc();
            otherWorld = SceneDb.Scenes.Alloc();
            gui = SceneDb.Scenes.Alloc();
            SceneDb.SceneIsWorld[world.Index] = true;
            SceneDb.SceneIsWorld[otherWorld.Index] = true;
            SceneDb.SceneIsWorld[gui.Index] = false;
            SceneDb.SceneAmbient[world.Index] = Vector3.Zero;
            SceneDb.SceneAmbient[otherWorld.Index] = Vector3.Zero;
            SceneDb.SceneAmbient[gui.Index] = Vector3.One;

            var focus = new Vector3(10f, 20f, 0f);
            SceneDb.SceneFocus[world.Index] = focus;

            // Area directional pair (ambient + diffuse), carried on a scene object as in a real area.
            sunObj = AllocObj(world, Vector3.Zero);
            ambLit = AllocDirLight(sunObj, new Vector3(0.10f, 0.10f, 0.15f), ambientOnly: true);
            difLit = AllocDirLight(sunObj, new Vector3(0.15f, 0.15f, 0.20f), ambientOnly: false);

            var noArea = new FrameHoist { RadiusMult = 1f };
            DbLights.Walk(world, in noArea);

            // 1. Dark area, darkvision OFF (exclude = null): must evaluate at SceneFocus with display-space
            // area ambient + diffuse (0.25, 0.25, 0.35), magnitude ~0.4975 <= 0.6062 -> dark.
            Vector3 darkOff = SceneFeed.LightingAt(world, default);
            var expectedDark = new Vector3(0.25f, 0.25f, 0.35f);
            check.Expect(Near(darkOff, expectedDark, 1e-3f),
                         $"dark area with null exclude sums display-space area pair ({darkOff}, expected {expectedDark})");
            check.Expect(darkOff.Length() <= DarkThreshold,
                         $"dark area magnitude {darkOff.Length():F4} triggers darkvision (<= {DarkThreshold})");

            // 2. Darkvision ON: TDN's fx_light_clr (0.2, 0.7, 0.5), radius 20, standing right at focus.
            // Without exclusion its magnitude is ~1.351 >= 0.8660 (bright -> strobe loop). With exclusion,
            // LightingAt(world, fxObj) must ignore fxObj's light and stay at (0.25, 0.25, 0.35).
            fxObj = AllocObj(world, focus);
            fxPart = AllocPartLight(fxObj, focus, new Vector3(0.2f, 0.7f, 0.5f), radius: 20f, ambientOnly: true);
            DbLights.Walk(world, in noArea);

            Vector3 darkOnExcluded = SceneFeed.LightingAt(world, fxObj);
            check.Expect(Near(darkOnExcluded, expectedDark, 1e-3f) && darkOnExcluded.Length() <= DarkThreshold,
                         $"excluding fx_light_clr keeps focus dark ({darkOnExcluded}, |c|={darkOnExcluded.Length():F4})");

            Vector3 darkOnUnexcluded = SceneFeed.LightingAt(world, default);
            check.Expect(Near(darkOnUnexcluded, new Vector3(0.45f, 0.95f, 0.85f), 1e-3f)
                         && darkOnUnexcluded.Length() >= BrightThreshold,
                         $"unexcluded fx_light_clr is live in the rig ({darkOnUnexcluded}, |c|={darkOnUnexcluded.Length():F4})");

            // 3. Sampling uses SceneFocus, NOT exclude's ObjPos, and clamps channels to 1.0.
            // Place a campfire (1.0, 0.8, 0.4), radius 12, 2 units from focus -> atten = 10/12 = 5/6.
            // Expected before clamp: (0.25 + 0.8333, 0.25 + 0.6667, 0.35 + 0.3333) = (1.0833, 0.9167, 0.6833)
            // -> clamped to (1.0, 0.9167, 0.6833), |c| = 1.519 >= 0.8660 (bright -> darkvision turns off).
            SceneDb.ObjPos[fxObj.Index] = new Vector3(500f, 500f, 0f);
            torchObj = AllocObj(world, focus + new Vector3(2f, 0f, 0f));
            torchPart = AllocPartLight(torchObj, focus + new Vector3(2f, 0f, 0f), new Vector3(1f, 0.8f, 0.4f), radius: 12f, ambientOnly: false);
            DbLights.Walk(world, in noArea);

            Vector3 nearTorch = SceneFeed.LightingAt(world, fxObj);
            var expectedTorch = new Vector3(1f, 0.25f + 0.8f * (10f / 12f), 0.35f + 0.4f * (10f / 12f));
            check.Expect(Near(nearTorch, expectedTorch, 1e-3f) && nearTorch.Length() >= BrightThreshold,
                         $"nearby torch at SceneFocus lights past bright threshold and clamps to 1 ({nearTorch}, expected {expectedTorch})");

            // 4. Composed child of exclude IS excluded; a separate attached gob is NOT excluded.
            composedObj = AllocObj(world, focus);
            SceneDb.ObjAttachTo[composedObj.Index] = fxObj;
            SceneDb.ObjSeamFlags[composedObj.Index] |= (uint)SeamFlag.Composed;
            composedPart = AllocPartLight(composedObj, focus, new Vector3(0.6f, 0.6f, 0.6f), radius: 15f, ambientOnly: false);

            // Hide the campfire so only the composed sub-object light is active alongside fxObj.
            SceneDb.ObjVisible[torchObj.Index] = false;
            DbLights.Walk(world, in noArea);
            Vector3 composedExcluded = SceneFeed.LightingAt(world, fxObj);
            check.Expect(Near(composedExcluded, expectedDark, 1e-3f),
                         $"composed sub-object light of exclude is also excluded ({composedExcluded})");

            SceneDb.ObjSeamFlags[composedObj.Index] &= ~(uint)SeamFlag.Composed;
            Vector3 nonComposedIncluded = SceneFeed.LightingAt(world, fxObj);
            check.Expect(Near(nonComposedIncluded, new Vector3(0.85f, 0.85f, 0.95f), 1e-3f),
                         $"separate attached gob light is not excluded ({nonComposedIncluded})");

            // 4b. A Lit-table light (tile/placeable light record) owned by exclude is also excluded.
            DbId litOwned = SceneDb.Lights.Alloc();
            try
            {
                int lk = litOwned.Index;
                SceneDb.LitObj[lk] = fxObj;
                SceneDb.LitPart[lk] = -1;
                SceneDb.LitPos[lk] = focus;
                SceneDb.LitColour[lk] = new Vector3(0.5f, 0.5f, 0.5f);
                SceneDb.LitRange[lk] = 10f;
                SceneDb.LitMultiplier[lk] = 1f;
                SceneDb.LitAmbientOnly[lk] = false;
                SceneDb.LitDynamic[lk] = true;
                SceneDb.LitShadow[lk] = false;
                SceneDb.LitTile[lk] = default;
                SceneDb.ObjVisible[composedObj.Index] = false;
                DbLights.Walk(world, in noArea);
                Vector3 litExcl = SceneFeed.LightingAt(world, fxObj);
                check.Expect(Near(litExcl, expectedDark, 1e-3f),
                             $"Lit-table light owned by exclude is excluded ({litExcl})");
            }
            finally
            {
                SceneDb.Lights.Free(litOwned);
                SceneDb.Lights.TakeDirty();
            }

            // 5. Post-departure fadeout ghost must not keep focus lit after a lamp goes out.
            SceneDb.ObjVisible[composedObj.Index] = false;
            SceneDb.ObjVisible[fxObj.Index] = false;
            SceneDb.ObjVisible[torchObj.Index] = true;
            Lighting.Fadeout.V = 3;
            SceneInputs.Revoke();
            DbLights.Walk(world, in noArea);
            SceneDb.ObjVisible[torchObj.Index] = false;
            DbLights.Walk(world, in noArea);
            check.Expect(FrameInputs.LightCount == 1 && FrameInputs.LiveLightCount == 0,
                         $"departed torch has 1 fade ghost and 0 live lights (total={FrameInputs.LightCount}, live={FrameInputs.LiveLightCount})");
            Vector3 ghostIgnored = SceneFeed.LightingAt(world, default);
            check.Expect(Near(ghostIgnored, expectedDark, 1e-3f),
                         $"post-departure fade ghost does not illuminate focus ({ghostIgnored})");

            // 5b. light.darktest's two stock rules over the same rig. A lamp of radius 5 and multiplier 2, drawn to 10, stands
            // 7 m off: past its OWN radius it adds nothing. A light marked neither isdynamic nor affectdynamic, 2 m off at
            // radius 8, is not in stock's walk. A tile's main light, unmarked too, is: 0.1 x (1 - 5/10) = 0.05. So
            // (0.30, 0.30, 0.40), |c| 0.583, dark. The plain sum (knob off) adds 0.5 x 0.3 and 0.4 x 0.75: (0.75, 0.75, 0.85),
            // |c| 1.359, lit -- the area that kept darkvision off.
            Lighting.Fadeout.V = 0;
            SceneInputs.Revoke();
            lampObj = AllocObj(world, focus + new Vector3(7f, 0f, 0f));
            lampPart = AllocPartLight(lampObj, focus + new Vector3(7f, 0f, 0f), new Vector3(0.5f), radius: 5f, ambientOnly: false,
                                      multiplier: 2f);
            plainObj = AllocObj(world, focus + new Vector3(2f, 0f, 0f));
            plainPart = AllocPartLight(plainObj, focus + new Vector3(2f, 0f, 0f), new Vector3(0.4f), radius: 8f, ambientOnly: false,
                                       dynamic: false);
            mainTile = SceneDb.Tiles.Alloc();
            mainLit = SceneDb.Lights.Alloc();
            int ml = mainLit.Index;
            SceneDb.LitObj[ml] = sunObj;
            SceneDb.LitPart[ml] = -1;
            SceneDb.LitPos[ml] = focus + new Vector3(0f, 5f, 0f);
            SceneDb.LitColour[ml] = new Vector3(0.1f);
            SceneDb.LitRange[ml] = 10f;
            SceneDb.LitMultiplier[ml] = 1f;
            SceneDb.LitAmbientOnly[ml] = false;
            SceneDb.LitDynamic[ml] = false;
            SceneDb.LitShadow[ml] = false;
            SceneDb.LitTile[ml] = mainTile;
            SceneDb.LitMainSlot[ml] = 0;
            SceneDb.LitDef[ml] = new LightDef { Dynamic = false, AffectDynamic = false };
            DbLights.Walk(world, in noArea);
            Vector3 stockRules = SceneFeed.LightingAt(world, default);
            check.Expect(Near(stockRules, new Vector3(0.30f, 0.30f, 0.40f), 1e-3f) && stockRules.Length() <= DarkThreshold,
                         $"stock rules: the lamp past its own radius and the unmarked light count nothing, the tile's main light "
                         + $"does, so the focus reads dark ({stockRules}, |c|={stockRules.Length():F4})");
            Lighting.DarkTest.V = false;
            Vector3 plainSum = SceneFeed.LightingAt(world, default);
            Lighting.DarkTest.V = true;
            check.Expect(Near(plainSum, new Vector3(0.75f, 0.75f, 0.85f), 1e-3f) && plainSum.Length() >= BrightThreshold,
                         $"light.darktest off sums every light at its drawn reach, so the same focus reads lit ({plainSum}, "
                         + $"|c|={plainSum.Length():F4})");
            // out of the rig again before the daylight case
            SceneDb.ObjVisible[lampObj.Index] = false;
            SceneDb.ObjVisible[plainObj.Index] = false;
            FreeLit(mainLit);
            mainLit = default;
            SceneDb.Lights.TakeDirty();

            // 6. Bright daylight with null exclude: must return bright (>= 0.8660) so darkvision stays OFF.
            Lighting.Fadeout.V = 0;
            SceneInputs.Revoke();
            SceneDb.LitColour[ambLit.Index] = new Vector3(0.35f, 0.35f, 0.35f);
            SceneDb.LitColour[difLit.Index] = new Vector3(0.50f, 0.50f, 0.45f);
            SceneDb.Lights.Mark(ambLit.Index, Dirty.Material);
            SceneDb.Lights.Mark(difLit.Index, Dirty.Material);
            DbLights.Walk(world, in noArea);
            Vector3 daylight = SceneFeed.LightingAt(world, default);
            check.Expect(Near(daylight, new Vector3(0.85f, 0.85f, 0.80f), 1e-3f) && daylight.Length() >= BrightThreshold,
                         $"daylight with null exclude reports bright ({daylight}, |c|={daylight.Length():F4})");

            // 7. GUI scene returns SceneAmbient without leaking world lights; another world scene does not
            // inherit the previous world scene's light rig before its own walk.
            Vector3 guiLit = SceneFeed.LightingAt(gui, default);
            check.Expect(Near(guiLit, Vector3.One, 1e-4f), $"non-world GUI scene uses SceneAmbient ({guiLit})");
            Vector3 staleWorld = SceneFeed.LightingAt(otherWorld, default);
            check.Expect(Near(staleWorld, Vector3.Zero, 1e-4f), $"unwalked world scene does not inherit another scene's rig ({staleWorld})");
        }
        finally
        {
            FreePartLight(fxPart);
            FreePartLight(composedPart);
            FreePartLight(torchPart);
            FreePartLight(lampPart);
            FreePartLight(plainPart);
            FreeLit(mainLit);
            if (!mainTile.IsNull) SceneDb.Tiles.Free(mainTile);
            if (!ambLit.IsNull) SceneDb.Lights.Free(ambLit);
            if (!difLit.IsNull) SceneDb.Lights.Free(difLit);
            if (!plainObj.IsNull) SceneDb.Objects.Free(plainObj);
            if (!lampObj.IsNull) SceneDb.Objects.Free(lampObj);
            if (!torchObj.IsNull) SceneDb.Objects.Free(torchObj);
            if (!composedObj.IsNull) SceneDb.Objects.Free(composedObj);
            if (!fxObj.IsNull) SceneDb.Objects.Free(fxObj);
            if (!sunObj.IsNull) SceneDb.Objects.Free(sunObj);
            if (!gui.IsNull) { SceneDb.SceneIsWorld[gui.Index] = false; SceneDb.Scenes.Free(gui); }
            if (!otherWorld.IsNull) { SceneDb.SceneIsWorld[otherWorld.Index] = false; SceneDb.Scenes.Free(otherWorld); }
            if (!world.IsNull) { SceneDb.SceneIsWorld[world.Index] = false; SceneDb.Scenes.Free(world); }
            SceneDb.Parts.TakeDirty(); SceneDb.Lights.TakeDirty(); SceneDb.Objects.TakeDirty(); SceneDb.Scenes.TakeDirty();
            DbInputs.Reset();
            SceneInputs.Revoke();
            Lighting.Fadeout.V = fadeWas;
            Lighting.DarkTest.V = darkWas;
            FrameInputs.BeginAreaLights(0);
            FrameInputs.ResetLocalLights(0);
            FrameInputs.HasAreaAmbient = ambWas;
            FrameInputs.HasAreaDiffuse = difWas;
            FrameInputs.AreaAmbient = ambColWas;
            FrameInputs.AreaDiffuse = difColWas;
            FrameInputs.LightScene = sceneWas;
        }

        log.Info(check.Ok ? "SceneFeed.Lighting.SelfCheck: passed" : "SceneFeed.Lighting.SelfCheck: FAILED -- see above");
        return check.Ok;
    }

    private static DbId AllocObj(DbId scene, Vector3 pos)
    {
        DbId o = SceneDb.Objects.Alloc();
        DbFeed.InitObject(o.Index);
        SceneDb.ObjScene[o.Index] = scene;
        SceneDb.ObjVisible[o.Index] = true;
        SceneDb.ObjPos[o.Index] = pos;
        return o;
    }

    private static DbId AllocDirLight(DbId obj, Vector3 colour, bool ambientOnly)
    {
        DbId id = SceneDb.Lights.Alloc();
        int k = id.Index;
        SceneDb.LitObj[k] = obj;
        SceneDb.LitPart[k] = -1;
        SceneDb.LitPos[k] = new Vector3(0f, 0f, SunReach);
        SceneDb.LitColour[k] = colour;
        SceneDb.LitRange[k] = SunReach;
        SceneDb.LitMultiplier[k] = 1f;
        SceneDb.LitAmbientOnly[k] = ambientOnly;
        SceneDb.LitDynamic[k] = true;
        SceneDb.LitShadow[k] = false;
        SceneDb.LitTile[k] = default;
        return id;
    }

    /// <summary>A light part on <paramref name="obj"/>; <paramref name="dynamic"/> false marks it neither isdynamic nor
    /// affectdynamic, the light stock's walk leaves out (5b).</summary>
    private static DbId AllocPartLight(DbId obj, Vector3 pos, Vector3 colour, float radius, bool ambientOnly, float multiplier = 1f,
                                       bool dynamic = true)
    {
        var m = new ModelDef { Name = "cx_focuslightcheck", ContentHash = 0xF0C05 };
        var root = new NodeDef { Name = "root", Index = 0, Kind = NodeKind.Dummy };
        var light = new NodeDef
        {
            Name = "lamp",
            Index = 1,
            Parent = 0,
            Kind = NodeKind.Light,
            Light = new LightDef { Dynamic = dynamic, AffectDynamic = dynamic, Shadow = false, AmbientOnly = ambientOnly },
            Controllers = new[]
            {
                new ControllerTrack { Type = Ctl.LightColor, Columns = 3, Times = new[] { 0f }, Values = new[] { colour.X, colour.Y, colour.Z } },
                new ControllerTrack { Type = Ctl.LightRadius, Columns = 1, Times = new[] { 0f }, Values = new[] { radius } },
                new ControllerTrack { Type = Ctl.LightMultiplier, Columns = 1, Times = new[] { 0f }, Values = new[] { multiplier } },
            },
        };
        m.Nodes = new[] { root, light };
        m.NodeByName["root"] = 0; m.NodeByName["lamp"] = 1;

        DbId h = SceneDb.Parts.Alloc();
        int p = h.Index;
        DbFeed.InitPart(p);
        SceneDb.PartObj[p] = obj;
        SceneDb.PartModel[p] = m;
        SceneDb.PartNode[p] = 1;
        SceneDb.PartEnabled[p] = true;
        SceneDb.PartWorld[p] = Matrix4x4.CreateTranslation(pos);
        DbInputs.PartCreated(p);
        return h;
    }

    private static void FreePartLight(DbId h)
    {
        if (h.IsNull) return;
        DbInputs.PartDestroyed(h.Index);
        SceneDb.Parts.Free(h);
    }

    /// <summary>A light record put back as it was found: no object, tile or file, and no main slot.</summary>
    private static void FreeLit(DbId id)
    {
        if (id.IsNull || !SceneDb.Lights.Valid(id)) return;
        int k = id.Index;
        SceneDb.LitObj[k] = default;
        SceneDb.LitTile[k] = default;
        SceneDb.LitDef[k] = null;
        SceneDb.LitMainSlot[k] = -1;
        SceneDb.Lights.Free(id);
    }

    private static bool Near(Vector3 a, Vector3 b, float eps)
        => MathF.Abs(a.X - b.X) <= eps && MathF.Abs(a.Y - b.Y) <= eps && MathF.Abs(a.Z - b.Z) <= eps;
}
