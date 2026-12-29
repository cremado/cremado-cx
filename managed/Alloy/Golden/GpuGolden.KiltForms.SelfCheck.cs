using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using CX.Alloy.Db;
using CX.Alloy.Mdl;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>The robes the kilt golden draws and where their files lie, read from the one file <see cref="HostEnv.GoldKiltSet"/>
/// names: a new body, stage or table is a file away, and nothing here knows one by name.</summary>
// One setting a line, '#' a comment. "dev <folder>": the robes with their materials, stages and tables, read over
// "stock <folder>", the game's own shaders. "serve <resref>": a CX library the client serves from the dev folder. "robe <resref>":
// a model whose skinned meshes name a material with a shader pair of its own. "cloak <n>", "chest <n>": the numbers the two
// signals are tried at beside -1 and 0.
internal sealed class KiltSet
{
    internal const string EnvName = "CX_GOLD_KILTSET";
    internal readonly List<string> Served = [], Robes = [];
    internal string Dev = "", Stock = "";
    internal int Cloak = 155, Chest = 1;

    /// <summary>The set <paramref name="path"/> holds, or null with <paramref name="why"/>.</summary>
    internal static KiltSet? Load(string path, out string why)
    {
        var s = new KiltSet();
        if (!File.Exists(path)) { why = $"{EnvName} names a file that is not there: {path}"; return null; }
        foreach (string raw in File.ReadLines(path))
        {
            string line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            int cut = line.IndexOfAny([' ', '\t']);
            (string key, string rest) = cut < 0 ? (line, "") : (line[..cut], line[cut..].Trim());
            if (s.Take(key, rest)) continue;
            why = $"{path}: a line the set cannot read: \"{line}\"";
            return null;
        }
        why = !Directory.Exists(s.Dev) ? $"{path}: no dev folder \"{s.Dev}\""
            : !Directory.Exists(s.Stock) ? $"{path}: no stock folder \"{s.Stock}\""
            : s.Robes.Count == 0 ? $"{path}: no robe" : "";
        return why.Length == 0 ? s : null;
    }

    private bool Take(string key, string rest)
    {
        if (rest.Length == 0) return false;
        switch (key)
        {
            case "dev": Dev = rest; return true;
            case "stock": Stock = rest; return true;
            case "serve": Served.Add(rest); return true;
            case "robe": Robes.Add(rest); return true;
            case "cloak": return int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out Cloak);
            case "chest": return int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out Chest);
            default: return false;
        }
    }

    /// <summary>The chain's answer for shader <paramref name="name"/>: the dev folder's, else the game's. CX's own names are
    /// answered only where the set says that the client serves them.</summary>
    internal string? Text(string name)
    {
        if (name.StartsWith("cx_", StringComparison.OrdinalIgnoreCase) && !Served.Contains(name, StringComparer.OrdinalIgnoreCase)) return null;
        foreach (string folder in (ReadOnlySpan<string>)[Dev, Stock])
        {
            string file = Path.Combine(folder, name + ".shd");
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        return null;
    }

    /// <summary>Robe <paramref name="name"/> as its files give it, or null with <paramref name="why"/>: the skinned meshes of the
    /// first material that names a pair of its own, and the table that material binds at slot 6.</summary>
    internal KiltRobe? Robe(string name, out string why)
    {
        string file = Path.Combine(Dev, name + ".mdl");
        if (!File.Exists(file)) { why = $"there is no model {file}"; return null; }
        if (MdlParser.Parse(File.ReadAllBytes(file), name, out string? error) is not { } model) { why = $"{file}: {error}"; return null; }
        KiltRobe? robe = null;
        foreach (NodeDef n in model.Nodes)
        {
            if (n is not { Mesh: { } mesh, Skin: not null } || mesh.Positions.Length == 0) continue;
            string material = MtrDef.NameOf(mesh);
            if (robe == null && Pair(material) is { } own) robe = new KiltRobe(name, own);
            if (robe == null || !material.Equals(robe.Mtr.Name, StringComparison.OrdinalIgnoreCase)) continue;
            robe.Meshes.Add(n);
            foreach (Vector3 p in mesh.Positions) (robe.Min, robe.Max) = (Vector3.Min(robe.Min, p), Vector3.Max(robe.Max, p));
        }
        why = robe == null ? $"{file}: no skinned mesh names a material with a shader pair of its own" : "";
        return robe != null && Table(robe, out why) ? robe : null;
    }

    private MtrDef? Pair(string material)
    {
        string file = Path.Combine(Dev, material + ".mtr");
        if (material.Length == 0 || !File.Exists(file)) return null;
        MtrDef m = MtrDef.Parse(File.ReadAllBytes(file), material);
        return m.ShaderVs.Length != 0 && m.ShaderFs.Length != 0 ? m : null;
    }

    /// <summary>The 32-bit TGA at the material's slot 6 as the client would load it, <c>alloy.bcn</c> on and its <c>.txi</c> read.
    /// True with no table for a material that names none there.</summary>
    // 12-29: the golden read the file itself, and passed while the client stored the same file as blocks: no number of it
    // survives that, the stage finds no table, and the plaid hangs through every cloak. The stage tells which way up the rows are.
    private unsafe bool Table(KiltRobe robe, out string why)
    {
        string name = robe.Mtr.Textures[6] ?? "";
        why = "";
        if (name.Length == 0 || name.Equals("null", StringComparison.OrdinalIgnoreCase)) return true;
        string file = Path.Combine(Dev, name + ".tga"), txi = Path.Combine(Dev, name + ".txi");
        if (!File.Exists(file)) { why = $"there is no table {file}"; return false; }
        TexDecode.Ask ask = TexDecode.Ask.Tga | TexDecode.Ask.OwnTga | TexDecode.Ask.Mip | TexDecode.Ask.Cut | TexDecode.Ask.Encode;
        if (File.Exists(txi) && TexTxi.Read(File.ReadAllText(txi)).Said.Data) ask |= TexDecode.Ask.Data;
        if (!TexDecode.Run(File.ReadAllBytes(file), name, ask, 1, 1, out TexDecode.Picture p)) { why = $"{file}: {p.Why}"; return false; }
        try
        {
            int n = p.W * p.H;
            if (p.Has(TexDecode.Is.Compressed) || p.Channels != sizeof(uint) || p.PxLen < (long)n * sizeof(uint))
            {
                why = $"{file} is loaded as {(p.Has(TexDecode.Is.Compressed) ? "blocks" : $"{p.Channels} channel(s)")}, its numbers gone: {name}.txi must say \"data 1\"";
                return false;
            }
            robe.Table = new ReadOnlySpan<uint>(p.Px, n).ToArray();
            (robe.TableW, robe.TableH) = (p.W, p.H);
            return true;
        }
        finally { TexDecode.Free(p.Px, p.PxLen); }
    }
}

/// <summary>A robe of a <see cref="KiltSet"/>: its material, the meshes in it with the box they fill at rest, and the texels of
/// the table its vertex stage reads at slot 6 (none when the material names none).</summary>
internal sealed class KiltRobe(string name, MtrDef mtr)
{
    internal readonly string Name = name;
    internal readonly MtrDef Mtr = mtr;
    internal readonly List<NodeDef> Meshes = [];
    internal Vector3 Min = new(float.MaxValue), Max = new(float.MinValue);
    internal uint[] Table = [];
    internal int TableW, TableH;
}

/// <summary>
/// The kilt golden: the kilt robes, off the player's own files, through every form a frame draws them in. While a pair builds, its parts are in
/// no pass; with <c>alloy.asyncpairs</c> off they draw plain. Once it is built, the G-buffer forms, with a sun and without, cover
/// the pixels the depth twin laid and no others, the faded copies lie at the same depth and are seen through, and the shadow view
/// has every robe. Then the two signals, at -1, 0 and a number each, move the picture in each form.
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The longest the golden waits: for the pairs' programs, a worker's one after another, and then for the pipelines.</summary>
    private const int KiltBuildSeconds = 900, KiltLinkSeconds = 600;

    /// <summary>A pass may differ from the depth twin on one pixel in this many: two programs' edges, never a hole.</summary>
    private const int KiltSlack = 1000;

    private static void KiltFormsSelfCheck(VkBackend vk, Checker suite, ExtenderLog log)
    {
        if (Census != null) return;   // it compiles no stage of its own
        string? path = HostEnv.GoldKiltSet;
        if (string.IsNullOrWhiteSpace(path)) { log.Info($"GpuGolden: kilt forms not run -- {KiltSet.EnvName} names no kilt set"); return; }
        var check = new Checker(log, "GpuGolden.SelfCheck");
        string said = KiltForms(vk, path, check, log);
        if (!check.Ok) suite.Ok = false;
        log.Info(check.Ok ? $"GpuGolden: kilt forms HELD -- {said}" : "GpuGolden: kilt forms FAILED");
    }

    private static string KiltForms(VkBackend vk, string path, Checker check, ExtenderLog log)
    {
        KiltSet? set = KiltSet.Load(path, out string why);
        using AlloyRenderer.KiltStage? st = set == null ? null : AlloyRenderer.KiltStage.Open(vk, set, log, out why);
        check.Expect(st != null, $"kilt forms: {why}");
        if (set == null || st == null) return "";

        // Given pairs nobody has read yet, then pairs a worker still builds
        // When a frame draws their robes with the rule off, and with it on
        // Then they draw plain, or not at all
        st.Waits(false);
        AlloyRenderer.KiltFrame? plain = KiltUntil(st, f => st.DrewAll(f, plain: true), KiltLinkSeconds);
        check.Expect(plain != null, "kilt forms: with alloy.asyncpairs off, a robe whose pair is not read yet was not drawn plain by every pass");
        st.Waits(true);
        AlloyRenderer.KiltFrame? unread = st.Draw();
        check.Expect(unread is { Prepassed: 0, DrewGbuf: 0, DrewNoSun: 0, DrewBlend: 0 } && Array.TrueForAll(unread.Depth, d => d == WorldDepth.Clear),
                     "kilt forms: a robe whose pair is not read yet was drawn");
        if (st.Read(set) is { Length: > 0 } unfit) { check.Expect(false, $"kilt forms: {unfit}"); return ""; }
        long from = Stopwatch.GetTimestamp();
        int held = KiltWaiting(st, check);

        // Given every form built
        while (st.Building() is > 0 and var left)
        {
            if (Stopwatch.GetElapsedTime(from).TotalSeconds > KiltBuildSeconds) { check.Expect(false, $"kilt forms: {left} forms are not built after {KiltBuildSeconds} s"); return ""; }
            BlockingWait.Sleep(50, "a self-check, before any frame");
        }
        double built = Stopwatch.GetElapsedTime(from).TotalSeconds;
        string missing = st.Missing();
        check.Expect(missing.Length == 0, $"kilt forms: these were refused (logged above): {missing}");
        if (missing.Length != 0 || !st.Signals(-1, 0)) return "";
        if (KiltUntil(st, f => st.DrewAll(f), KiltLinkSeconds) == null)
        {
            check.Expect(false, $"kilt forms: not every pass draws every robe through its own pair after {KiltLinkSeconds} s");
            return "";
        }

        // When a frame draws them at each value of the two signals
        (int Cloak, int Chest)[] cases = [(-1, 0), (0, 0), (set.Cloak, 0), (set.Cloak, -1), (set.Cloak, set.Chest)];
        var f = new AlloyRenderer.KiltFrame[cases.Length];
        string places = "";
        for (int c = 0; c < cases.Length; c++)
        {
            string at = $"kiltCloak {cases[c].Cloak}, kiltChest {cases[c].Chest}";
            if (!st.Signals(cases[c].Cloak, cases[c].Chest) || st.Draw() is not { } got) { check.Expect(false, $"kilt forms, {at}: the frame was refused (logged above)"); return ""; }
            check.Expect(st.DrewAll(got), $"kilt forms, {at}: a pass sat a robe out");
            f[c] = got;
            // Then every pass has every robe where the depth twin has it
            places += (c == 0 ? "" : "; ") + $"{at}: {KiltPlaces(st, got, check, at)}";
        }
        log.Info($"GpuGolden: kilt forms, {st.Parts} robes in {st.W}x{st.H} -- {places}");

        // And each signal moves the picture as its stage says: a chest of -1 is no chest, as 0 is
        int bare = KiltMoved(st, CloakWatch.Param, f[0], f[1]), worn = KiltMoved(st, CloakWatch.Param, f[1], f[2]), vest = KiltMoved(st, ChestWatch.Param, f[2], f[4]);
        int bareCast = KiltApart(f[0].Cast, f[1].Cast), vestCast = KiltApart(f[2].Cast, f[4].Cast);
        string moves = $"kiltCloak -1 to 0 moves {bare} of {st.Parts} robes and {bareCast} shadow texels, 0 to {set.Cloak} {worn} robes; "
                     + $"kiltChest 0 to {set.Chest} moves {vest} robes and {vestCast} shadow texels, -1 is 0";
        log.Info($"GpuGolden: kilt forms, {moves}");
        check.Expect(bare > 0 && worn > 0 && bareCast > 0, $"kilt forms: kiltCloak does not reach every form ({moves})");
        check.Expect(vest > 0 && vestCast > 0, $"kilt forms: kiltChest does not reach every form ({moves})");
        // the depths alone: the G-buffer forms are held to the depth twin above, and their colours are no part of a place
        check.Expect(KiltApart(f[2].Depth, f[3].Depth) == 0 && KiltApart(f[2].BlendDepth, f[3].BlendDepth) == 0 && KiltApart(f[2].Cast, f[3].Cast) == 0,
                     "kilt forms: kiltChest -1 does not place every robe as kiltChest 0 does");
        return string.Create(CultureInfo.InvariantCulture,
            $"{st.Parts} robes, {st.Parts * AlloyRenderer.KiltStage.Forms.Length} forms built in {built:F0} s, {held} robes kept out of every pass while their pair was built; "
            + $"depth twin, both G-buffer forms, blended form and shadow twin agree at every value of the two signals; {moves}");
    }

    /// <summary>Two frames while a worker builds the pairs, by the rule and then without it: how many robes were still waiting
    /// when the first was over, each of which is in none of its passes.</summary>
    private static int KiltWaiting(AlloyRenderer.KiltStage st, Checker check)
    {
        int held = 0;
        AlloyRenderer.KiltFrame? f = st.Draw();
        check.Expect(f != null, "kilt forms: the frame beside the build was refused (logged above)");
        if (f == null) return 0;
        (int[] depth, int[] blend) = (KiltCount(st, f.Depth, KiltLaid), KiltCount(st, f.BlendDepth, KiltLaid));
        (int[] gbuf, int[] noSun) = (KiltCount(st, f.Gbuf, KiltDrawn), KiltCount(st, f.NoSun, KiltDrawn));
        for (int k = 0; k < st.Parts; k++)
        {
            if (!st.StillBuilds(k)) continue;
            held++;
            check.Expect(depth[k] + gbuf[k] + noSun[k] + blend[k] == 0,
                         $"kilt forms: {st.Name(k)} was drawn while its pair was being built (depth {depth[k]}, G-buffer {gbuf[k]} and {noSun[k]}, blended {blend[k]} pixels)");
        }
        check.Expect(held > 0, "kilt forms: every pair was built before the first frame beside the build, so the wait was not seen");
        check.Expect(f.DrewCast <= st.Parts - held, $"kilt forms: {f.DrewCast} robes cast while {held} of {st.Parts} pairs were being built");

        st.Waits(false);
        AlloyRenderer.KiltFrame? plain = st.Draw();
        st.Waits(true);
        if (plain == null) { check.Expect(false, "kilt forms: the plain frame beside the build was refused (logged above)"); return held; }
        gbuf = KiltCount(st, plain.Gbuf, KiltDrawn);
        for (int k = 0; k < st.Parts; k++)
            check.Expect(!st.StillBuilds(k) || gbuf[k] > 0, $"kilt forms: with alloy.asyncpairs off, {st.Name(k)} was not drawn plain while its pair was being built");
        return held;
    }

    /// <summary>Frames until one is as <paramref name="done"/> asks, each with the waits' clocks started anew: the limit on a wait
    /// is not what these look for. Null after <paramref name="seconds"/>, or when a frame was refused.</summary>
    private static AlloyRenderer.KiltFrame? KiltUntil(AlloyRenderer.KiltStage st, Func<AlloyRenderer.KiltFrame, bool> done, int seconds)
    {
        long from = Stopwatch.GetTimestamp();
        while (true)
        {
            st.Waits(Renderer.AsyncPairs.V);
            if (st.Draw() is not { } f) return null;
            if (done(f)) return f;
            if (Stopwatch.GetElapsedTime(from).TotalSeconds > seconds) return null;
            BlockingWait.Sleep(20, "a self-check, before any frame");
        }
    }

    /// <summary>Holds each pass's picture to the depth twin's, robe by robe, and says the counts.</summary>
    private static string KiltPlaces(AlloyRenderer.KiltStage st, AlloyRenderer.KiltFrame f, Checker check, string at)
    {
        int laid = 0, gbuf = 0, noSun = 0, blend = 0, solid = 0;
        for (int i = 0; i < f.Depth.Length; i++)
        {
            bool there = KiltLaid(f.Depth[i]);
            if (there) laid++;
            if (KiltDrawn(f.Gbuf[i]) != there) gbuf++;
            if (KiltDrawn(f.NoSun[i]) != there) noSun++;
            if (f.BlendDepth[i] != f.Depth[i]) blend++;
            if (KiltLaid(f.BlendDepth[i]) && !KiltFaded(f.Blend[i])) solid++;
        }
        int most = laid / KiltSlack, cast = KiltCast(st, f.Cast);
        int[] each = KiltCount(st, f.Depth, KiltLaid);
        for (int k = 0; k < st.Parts; k++) check.Expect(each[k] > 100, $"kilt forms, {at}: {st.Name(k)} covers {each[k]} pixels of its cells");
        string said = $"{laid} pixels, the G-buffer {gbuf} and {noSun} apart, the blended {blend}, {cast} of {st.Parts * AlloyRenderer.KiltStage.Views} views cast";
        check.Expect(gbuf <= most && noSun <= most, $"kilt forms, {at}: the G-buffer does not cover what the depth twin laid ({said})");
        check.Expect(blend <= most, $"kilt forms, {at}: the blended form does not lie where the depth twin does ({said})");
        check.Expect(solid <= most, $"kilt forms, {at}: {solid} pixels of the faded robes are not half seen through ({said})");
        check.Expect(cast == st.Parts * AlloyRenderer.KiltStage.Views, $"kilt forms, {at}: a robe casts nothing ({said})");
        return said;
    }

    private static readonly AlloyRenderer.KiltTexel KiltUndrawn = new((Half)1f, (Half)0f, (Half)1f, (Half)1f);

    private static bool KiltLaid(float depth) => depth != WorldDepth.Clear;

    /// <summary>Did the G-buffer pass draw this pixel? Its clear is magenta here (<c>post.clearviz</c>).</summary>
    private static bool KiltDrawn(AlloyRenderer.KiltTexel t) => t != KiltUndrawn;

    /// <summary>Is this what layers at <see cref="AlloyRenderer.KiltStage.Fade"/> leave of a cleared alpha of 1? The first leaves
    /// a² + (1 - a), and each one over it goes nearer to a.</summary>
    private static bool KiltFaded(AlloyRenderer.KiltTexel t)
    {
        const float a = AlloyRenderer.KiltStage.Fade, slack = 0.02f;
        return (float)t.A > a - slack && (float)t.A < a * a + (1f - a) + slack;
    }

    /// <summary>The pixels of each robe's cells that are as <paramref name="counts"/> asks.</summary>
    private static int[] KiltCount<T>(AlloyRenderer.KiltStage st, T[] pixels, Func<T, bool> counts)
    {
        var n = new int[st.Cols * st.Rows];
        for (int i = 0; i < pixels.Length; i++)
            if (counts(pixels[i])) n[KiltCell(st, i, st.W, st.H)]++;
        return [.. Enumerable.Range(0, st.Parts).Select(k => n.AsSpan(k * AlloyRenderer.KiltStage.Views, AlloyRenderer.KiltStage.Views).ToArray().Sum())];
    }

    /// <summary>The cell pixel <paramref name="i"/> of a picture <paramref name="w"/> x <paramref name="h"/> lies in.</summary>
    private static int KiltCell(AlloyRenderer.KiltStage st, int i, int w, int h)
    {
        (int y, int x) = Math.DivRem(i, w);
        return y * st.Rows / h * st.Cols + x * st.Cols / w;
    }

    /// <summary>The cells something casts in, whichever way up the shadow view lies.</summary>
    private static int KiltCast(AlloyRenderer.KiltStage st, float[] depths)
    {
        const int side = CasterPass.KiltCast.Side;
        var seen = new HashSet<int>();
        for (int i = 0; i < depths.Length; i++)
            if (depths[i] < 1f) seen.Add(KiltCell(st, i, side, side));
        return seen.Count;
    }

    /// <summary>The robes whose stage takes <paramref name="lane"/> and whose depth moved between the two frames.</summary>
    private static int KiltMoved(AlloyRenderer.KiltStage st, string lane, AlloyRenderer.KiltFrame a, AlloyRenderer.KiltFrame b)
    {
        int[] moved = KiltCount<bool>(st, [.. a.Depth.Zip(b.Depth, (x, y) => x != y)], m => m);
        return Enumerable.Range(0, st.Parts).Count(k => moved[k] > 0 && st.Takes(k, lane));
    }

    private static int KiltApart<T>(T[] a, T[] b) where T : struct, IEquatable<T>
    {
        int n = 0;
        for (int i = 0; i < a.Length; i++) if (!a[i].Equals(b[i])) n++;
        return n;
    }
}
