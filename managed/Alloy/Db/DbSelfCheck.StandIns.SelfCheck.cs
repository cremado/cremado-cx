using CX.Alloy.Mdl;
using CX.Framework;

namespace CX.Alloy.Db;

/// <summary>P60c: no white stand-ins. A part whose bitmap names a material reaches that material's texture when the engine
/// holds the file resident, when its queued read never came, and when the file was answered absent and landed later; a
/// part whose diffuse is still on its way sits out. Oracle: hand-written <c>.mtr</c> texts, and the same part built from a
/// material read the ordinary way, compared bit for bit (<see cref="DrawRecipe.TermsForCheck"/>).</summary>
internal static partial class DbSelfCheck
{
    /// <summary>The fixture's names: a snow bush whose bitmap is a material naming a cut-out texture, and a wall whose
    /// material names a texture with no file at all.</summary>
    private const string SiBush = "cx_si_bush", SiBushTex = "cx_si_bush_d", SiWall = "cx_si_wall", SiWallTex = "cx_si_wall_d";
    private const string SiBushMtr = "texture0 cx_si_bush_d\n";
    private const string SiWallMtr = "texture0 cx_si_wall_d\ntwosided 1\n";

    internal static bool StandInsSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "DbSelfCheck.StandIns.SelfCheck");
        string[] counts = StandInFlows(check);
        log.Info(check.Ok ? $"DbSelfCheck.StandIns.SelfCheck: passed (a bitmap naming a material reaches its texture when the engine "
                          + $"holds the .mtr resident, when its read never came and when it landed after an absent answer: {string.Join(", ", counts)}; "
                          + "a diffuse on its way sits out, and only a texture nothing can supply draws the engine's white)"
                          : "DbSelfCheck.StandIns.SelfCheck: FAILED");
        return check.Ok;
    }

    /// <summary>The flows <see cref="StandInsSelfCheck"/> and the device golden run, each part against the same part built from
    /// a material read the ordinary way; answers what each flow did, for the passing line.</summary>
    internal static string[] StandInFlows(Checker check)
    {
        ExtenderLog? savedTreeLog = PartTree.Log, savedArenaLog = MeshArena.Log;
        TreeHooks savedHooks = TreeHooks.Save();
        PartTree.Log = null;
        MeshArena.Log = null;
        try
        {
            string reference = SiReference();
            return [ResidentMaterialResolves(check, reference), DroppedReadIsAsked(check, reference), AbsentThenLanded(check), WaitVerdicts(check)];
        }
        finally
        {
            PartTree.Log = savedTreeLog;
            Drain();
            PartTree.ResetForCheck();
            MeshArena.ResetForCheck();
            MeshArena.Log = savedArenaLog;
            savedHooks.Restore();
        }
    }

    /// <summary>A bush placed with its <c>.mtr</c> read the ordinary way: the draw terms every other path must reach.</summary>
    private static string SiReference()
    {
        using var files = new StandInFiles();
        files.Put(SiBush, StandInFiles.Mtr, SiBushMtr);
        ModelDef model = SiModel("cx_si_refmdl", SiBush);
        MtrFeed.Warm(model);
        int p = Place(model);
        string terms = p >= 0 ? DrawRecipe.TermsForCheck(SceneDb.PartRecipe[p]) : "(no part)";
        ForgetFixture(model);
        return terms;
    }

    /// <summary>A one-quad placeable model whose bitmap names <paramref name="bitmap"/>.</summary>
    private static ModelDef SiModel(string name, string bitmap)
    {
        Reset();
        return Model(name, new[] { -1, 0 }, new[] { NodeKind.Dummy, NodeKind.TriMesh }, new MeshDef?[] { null, Quad(bitmap) });
    }

    /// <summary>E1: a non-static placeable is created while the engine holds its bitmap's <c>.mtr</c> resident. The container
    /// read refuses the file and the engine's own read answers, so the bush draws its material's cut-out texture, bit for bit
    /// as the reference does; before, the refusal stood as "no such file" and the bush drew its bitmap: white, uncut.</summary>
    private static string ResidentMaterialResolves(Checker check, string reference)
    {
        using var files = new StandInFiles();
        files.Put(SiBush, StandInFiles.Mtr, SiBushMtr);
        files.Resident(SiBush, StandInFiles.Mtr, true);
        ModelDef model = SiModel("cx_si_residentmdl", SiBush);
        MtrFeed.Warm(model);
        int p = Place(model);
        string terms = p >= 0 ? DrawRecipe.TermsForCheck(SceneDb.PartRecipe[p]) : "(no part)";
        check.Expect(files.EngineReads(SiBush) >= 1 && Draws(p) == SiBushTex,
                     $"E1: the bush whose .mtr the engine holds resident draws {Draws(p)}, not its material's {SiBushTex} "
                   + $"(the engine's own read answered {files.EngineReads(SiBush)} time(s))");
        check.Expect(terms == reference, $"E1: the bush read through the engine's own read differs from one read the ordinary way: {terms} against {reference}");
        ForgetFixture(model);
        return $"resident {Draws(p)}";
    }

    /// <summary>E2: the bush is placed before its material is read, and the queued read never comes (the queue was full).
    /// Its bitmap fails as a texture, the failure asks the name as a material at the next tick, and the bush moves to the
    /// material's texture, bit for bit as the reference, with no pump of the queue.</summary>
    private static string DroppedReadIsAsked(Checker check, string reference)
    {
        using var files = new StandInFiles();
        files.Put(SiBush, StandInFiles.Mtr, SiBushMtr);
        ModelDef model = SiModel("cx_si_droppedmdl", SiBush);
        int p = Place(model);
        int r = p >= 0 ? SceneDb.PartRecipe[p] : -1;
        bool waits = r >= 0 && AlloyRenderer.DiffuseOnItsWay(r, DrawRecipe.Tex(r, 0));
        check.Expect(Draws(p) == SiBush && waits,
                     $"E2: the bush built before its .mtr was read does not draw its bitmap while it sits out ({Draws(p)}, sits out {waits})");
        TexRegistry.Tick();
        TexRegistry.Tick();
        string terms = r >= 0 ? DrawRecipe.TermsForCheck(r) : "(no recipe)";
        check.Expect(Draws(p) == SiBushTex && terms == reference,
                     $"E2: the bush whose material read never came draws {Draws(p)} two ticks after its bitmap failed, not {SiBushTex} as the reference");
        ForgetFixture(model);
        return $"dropped {Draws(p)}";
    }

    /// <summary>E3: the wall's <c>.mtr</c> is answered absent (its file came later, as content arriving after the first read
    /// does), so its bitmap fails as a texture; the failure asks the name again, finds the file, and the wall moves to the
    /// material's texture. A texture nothing can supply is final: the failed name with no material draws the engine's white.</summary>
    private static string AbsentThenLanded(Checker check)
    {
        using var files = new StandInFiles();
        ModelDef model = SiModel("cx_si_wallmdl", SiWall);
        MtrFeed.Warm(model);
        int p = Place(model);
        int r = p >= 0 ? SceneDb.PartRecipe[p] : -1;
        check.Expect(Draws(p) == SiWall && !MtrDef.Pending(SiWall), $"E3: the wall with no .mtr yet does not draw its bitmap, answered ({Draws(p)})");
        files.Put(SiWall, StandInFiles.Mtr, SiWallMtr);
        TexRegistry.Tick();
        TexRegistry.Tick();
        check.Expect(Draws(p) == SiWallTex && r >= 0 && (DrawRecipe.Flags(r) & RecipeFlag.TwoSided) != 0,
                     $"E3: the wall whose .mtr landed after an absent answer draws {Draws(p)}, not {SiWallTex} with its material's terms");
        // ...and its texture fails too (no file of that name at all): nothing is left to ask, so it is final
        bool waits = r >= 0 && AlloyRenderer.DiffuseOnItsWay(r, DrawRecipe.Tex(r, 0));
        TexRegistry.Tick();
        bool stillWaits = r >= 0 && AlloyRenderer.DiffuseOnItsWay(r, DrawRecipe.Tex(r, 0));
        check.Expect(!stillWaits && Draws(p) == SiWallTex,
                     $"E3: a texture no file supplies, under a name with no material, still sits out a tick after it was asked ({waits}, then {stillWaits})");
        ForgetFixture(model);
        return $"absent then landed {Draws(p)}";
    }

    /// <summary>E4: the sit-out verdict on its terms. A diffuse loading sits out; no diffuse, a resident one, and a failed one
    /// with no material name or an answered one draw; a failed one whose material has not answered, or is to be asked, sits out.</summary>
    private static string WaitVerdicts(Checker check)
    {
        using var files = new StandInFiles();
        const string Unasked = "cx_si_unasked";
        bool loading = AlloyRenderer.DiffuseWaits(false, TexState.Loading, ""), none = AlloyRenderer.DiffuseWaits(true, TexState.Loading, Unasked);
        bool resident = AlloyRenderer.DiffuseWaits(false, TexState.Resident, Unasked), nameless = AlloyRenderer.DiffuseWaits(false, TexState.Failed, "");
        bool pending = AlloyRenderer.DiffuseWaits(false, TexState.Failed, Unasked);
        MtrFeed.Reask(Unasked);
        bool answered = AlloyRenderer.DiffuseWaits(false, TexState.Failed, Unasked);
        OverrideReset.Missing(Unasked);
        bool asking = AlloyRenderer.DiffuseWaits(false, TexState.Failed, Unasked);
        TexRegistry.Tick();
        bool asked = AlloyRenderer.DiffuseWaits(false, TexState.Failed, Unasked);
        check.Expect(loading && !none && !resident && !nameless && pending && !answered && asking && !asked,
                     $"E4: sit-out verdicts loading {loading}, no diffuse {none}, resident {resident}, failed with no material name {nameless}, "
                   + $"material not answered {pending}, answered absent {answered}, to be asked {asking}, asked {asked}");
        return "verdicts 8 of 8";
    }
}
