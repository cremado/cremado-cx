using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// <c>shadow.headskin</c>: the shipped lamp filters (<c>cx_localshadow</c>'s live one and the deferred record's) and the sun
/// receiver on this device, built as today and with the head rule, over a head with a nose, ears and hair above a body and the
/// ground, its depth in a lamp's cube and a sun cascade worked out on the CPU, then over a head that only walls shade, then
/// (P60b) over heads on movers near a lamp, in the carrier's band and the dyn page's (GpuGolden.HeadSkin.Bands.cs).
/// </summary>
internal static partial class GpuGolden
{
    /// <summary>The fixture's maps: the lamp cube's face and the sun cascade's side, texels; the cascade's half-size, metres.</summary>
    private const int HsCube = 512, HsSun = 512;
    private const float HsSunReach = 2f;

    /// <summary>The lamp's near and far planes, as a slot's cube is baked with them.</summary>
    private const float HsNear = 0.3f, HsFar = 8f;

    /// <summary>Floats a case reads (position, normal, the head term, on a mover) and answers (the hard lamp tap, the live soft
    /// filter, the record's filter, the sun).</summary>
    private const int HsIn = 8, HsOut = 4;

    /// <summary>The scene, z up: the head's centre and skull, the lamp, and the direction to the sun.</summary>
    private static readonly Vector3 HsHead = new(0f, 0f, 1.7f), HsLamp = new(0.3f, 0.4f, 3.0f);
    private static readonly Vector3 HsSunDir = Vector3.Normalize(new Vector3(0.4f, 0.5f, 0.77f));
    private const float HsSkull = 0.1f;

    /// <summary>A blocker of the fixture: a sphere.</summary>
    private readonly record struct HsBall(Vector3 C, float R);

    /// <summary>The head and the body: skull, nose, two ears, a fringe over the brow, a side lock, a bun, a topknot a hand's
    /// breadth over the brow, and the torso.</summary>
    private static HsBall[] HsBody() =>
    [
        new(HsHead, HsSkull), new(HsHead + new Vector3(0f, 0.1f, -0.01f), 0.025f),
        new(HsHead + new Vector3(0.1f, 0f, 0f), 0.025f), new(HsHead + new Vector3(-0.1f, 0f, 0f), 0.025f),
        new(HsHead + new Vector3(0.03f, 0.085f, 0.06f), 0.022f), new(HsHead + new Vector3(0.09f, 0.03f, -0.06f), 0.025f),
        new(HsHead + new Vector3(0f, -0.07f, 0.09f), 0.05f),
        // the lamp's own part: the parts above sit within 3 cm of the skin, inside the lamp tap's 2 cm world bias (times one
        // plus the slope) and its texel of normal offset, so today's lamp never shaded the face off them (the fixture's first
        // run: 0 face points). This knot's shadow falls 8 to 16 cm down the lamp's ray onto about 135 face points: past
        // the bias today, inside shadow.headskin's 0.25 m with the rule (worked on the CPU: 7.9 cm spare today, 11.9 cm
        // with the rule; the sun's far side of it at most 0.16 m off)
        new(HsHead + new Vector3(0.06f, 0.1f, 0.18f), 0.04f),
        new(new Vector3(0f, 0f, 1.3f), 0.24f),
    ];

    /// <summary>Two walls, 0.6 m from the head toward the lamp and toward the sun: farther than the rule reaches.</summary>
    private static HsBall[] HsWalls() =>
        [new(HsHead + 0.6f * Vector3.Normalize(HsLamp - HsHead), 0.12f), new(HsHead + 0.6f * HsSunDir, 0.12f)];

    /// <summary>Oracles: off the head (the body, the ground, the face read as no head) every answer is today's bit for bit; on
    /// the head every lamp and sun answer is 1 exactly, where today's leaves the face in its own nose's, ears' and hair's
    /// shadow; with walls alone, a head point in a wall's full shadow stays at 0 and a lit one at 1.</summary>
    private static unsafe void HeadSkinSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        VkProgramText today = RustHost.GlslCompute(HsText(false), RustHost.ProgUnits(RustHost.ProgUnitsWorld));
        VkProgramText rule = RustHost.GlslCompute(HsText(true), RustHost.ProgUnits(RustHost.ProgUnitsWorld));
        check.Expect(today.Error == null && rule.Error == null, $"head skin: a receiver stage did not translate ({today.Error}{rule.Error})");
        if (today.Error != null || rule.Error != null) return;
        PipelineId pToday = vk.CreateCompute(today.Cs, "golden head skin, today");
        PipelineId pRule = vk.CreateCompute(rule.Cs, "golden head skin, the rule");
        ImageId cubeA = default, cubeB = default, sunA = default, sunB = default;
        SamplerId cmp = default, raw = default;
        try
        {
            HsBall[] body = HsBody(), walls = HsWalls();
            cubeA = HsCubeMap(vk, body, "golden head skin cube"); cubeB = HsCubeMap(vk, walls, "golden head skin cube, walls");
            sunA = HsSunMap(vk, body, "golden head skin sun"); sunB = HsSunMap(vk, walls, "golden head skin sun, walls");
            cmp = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp, GlDepth.NearerOrEqual));
            raw = vk.CreateSampler(new SamplerDesc(Filter.Linear, Filter.Linear, MipMode.None, Wrap.Clamp));
            check.Expect(!pToday.IsNull && !pRule.IsNull && !cubeA.IsNull && !cubeB.IsNull && !sunA.IsNull && !sunB.IsNull && !cmp.IsNull && !raw.IsNull,
                         "head skin: a stage, a map or a sampler was refused (logged above)");
            if (pToday.IsNull || pRule.IsNull || cubeA.IsNull || cubeB.IsNull || sunA.IsNull || sunB.IsNull || cmp.IsNull || raw.IsNull) return;
            byte[] pass = HsPass();
            float[] cases = HsCases(out int face, out int off);
            float[]? a0 = HsRun(vk, log, pToday, today.Opaques, pass, cubeA, sunA, cmp, raw, cases);
            float[]? a1 = HsRun(vk, log, pRule, rule.Opaques, pass, cubeA, sunA, cmp, raw, cases);
            float[]? b0 = HsRun(vk, log, pToday, today.Opaques, pass, cubeB, sunB, cmp, raw, cases);
            float[]? b1 = HsRun(vk, log, pRule, rule.Opaques, pass, cubeB, sunB, cmp, raw, cases);
            check.Expect(a0 != null && a1 != null && b0 != null && b1 != null, "head skin: a dispatch or a readback was refused");
            if (a0 == null || a1 == null || b0 == null || b1 == null) return;
            bool held = HsJudge(check, log, cases, face, off, a0, a1, b0, b1);
            // P60b (the P60 review's b1): heads near a lamp, in the carrier's band and the dyn page's band
            bool bands = HsBands(vk, check, log, pToday, today.Opaques, pRule, rule.Opaques, sunB, cmp, raw);
            if (held && bands)
                log.Info(FormattableString.Invariant($"GpuGolden: head skin HELD -- with the rule at {Shadows.HeadSkinDefault} m the head's face takes none of its own nose's, ears' or hair's ")
                         + "shadow from the lamp (live and deferred filters) or the sun, every answer off the head is today's bit for bit (the body and the ground keep the "
                         + "head's shadow), a wall farther off still shades the head as before, and near a lamp, in the carrier's band and the dyn page's band, "
                         + "a wall's and another creature's shadow on the face are today's bit for bit");
        }
        finally
        {
            vk.Destroy(pToday);
            vk.Destroy(pRule);
            vk.Destroy(cubeA); vk.Destroy(cubeB); vk.Destroy(sunA); vk.Destroy(sunB);
            vk.Destroy(cmp); vk.Destroy(raw);
        }
    }

    /// <summary>The verdicts over the four runs: the body scene today (<paramref name="a0"/>) and with the rule
    /// (<paramref name="a1"/>), the walls today (<paramref name="b0"/>) and with the rule (<paramref name="b1"/>). The first
    /// <paramref name="face"/> cases are the face read as a head, the next <paramref name="off"/> the same points as no head.</summary>
    private static bool HsJudge(Checker check, ExtenderLog log, float[] cases, int face, int off, float[] a0, float[] a1, float[] b0, float[] b1)
    {
        int n = cases.Length / HsIn, moved = 0, dark = 0, ownLamp = 0, ownSun = 0, castLamp = 0, castSun = 0, umbra = 0, wallMoved = 0;
        float worstEdge = 0f;
        for (int k = 0; k < n; k++)
        {
            int o = k * HsOut, ci = k * HsIn;
            bool head = cases[ci + 6] > 0f;
            for (int c = 0; c < HsOut; c++)
            {
                if (!head && BitConverter.SingleToInt32Bits(a0[o + c]) != BitConverter.SingleToInt32Bits(a1[o + c])) moved++;
                if (head && a1[o + c] != 1f) dark++;
                if (!head) continue;
                // walls alone: a head point in a wall's full shadow stays dark, a lit one lit; a penumbra point is reported
                if (b0[o + c] == 0f) { umbra++; if (b1[o + c] != 0f) wallMoved++; }
                else if (b0[o + c] == 1f) { if (b1[o + c] != 1f) wallMoved++; }
                else worstEdge = MathF.Max(worstEdge, MathF.Abs(b1[o + c] - b0[o + c]));
            }
            if (k >= face && k < face + off) { if (a0[o] < 1f) ownLamp++; if (a0[o + 3] < 1f) ownSun++; }
            if (k >= face + off) { if (a0[o] < 1f) castLamp++; if (a0[o + 3] < 1f) castSun++; }
        }
        log.Info(FormattableString.Invariant($"GpuGolden: head skin ran -- a head with a nose, ears and hair over a body and the ground, its depth in a {HsCube}-texel lamp cube ")
                 + FormattableString.Invariant($"and a {HsSun}-texel sun cascade, at {Shadows.HeadSkinDefault} m: {face} face points read as the head, {off} as no head, {n - face - off} ")
                 + FormattableString.Invariant($"body and ground points; today {ownLamp} face points sit in their own head's lamp shadow and {ownSun} in its sun shadow, and the ")
                 + FormattableString.Invariant($"head and body shade {castLamp} body or ground points from the lamp and {castSun} from the sun; with the rule {dark} head answers are not 1, ")
                 + FormattableString.Invariant($"{moved} answers off the head moved; with walls alone {umbra} head answers in a full shadow, {wallMoved} moved, a penumbra moved at most {worstEdge:E2}"));
        check.Expect(ownLamp >= 16 && ownSun >= 16, $"head skin: the fixture is vacuous ({ownLamp} face points in the head's own lamp shadow, {ownSun} in its sun shadow today)");
        check.Expect(castLamp >= 16 && castSun >= 16, $"head skin: the fixture is vacuous ({castLamp} body or ground points in the lamp's shadow, {castSun} in the sun's)");
        check.Expect(umbra >= 16, $"head skin: the walls fixture is vacuous ({umbra} head answers in a wall's full shadow)");
        check.Expect(dark == 0, $"head skin: {dark} answer(s) on the head are not fully lit: its own parts still shade it");
        check.Expect(moved == 0, $"head skin: {moved} answer(s) off the head (the body, the ground, the face read as no head) differ from today's");
        check.Expect(wallMoved == 0, $"head skin: {wallMoved} head answer(s) a wall fully shades or fully lights moved: the rule reaches past the head");
        return ownLamp >= 16 && ownSun >= 16 && castLamp >= 16 && castSun >= 16 && umbra >= 16 && dark == 0 && moved == 0 && wallMoved == 0;
    }

    /// <summary>The receiver stage over the shipped libraries, with the head rule compiled in or as today. The four loose terms
    /// the libraries declare are made constants (one cube, no media, no bake disc), so the stage binds no loose block.</summary>
    private static string HsText(bool rule)
        => ShaderSource.Expand(Version + (rule ? "#define CX_HEADSKIN 1\n" : "") + "layout(local_size_x = 1) in;\n" + CaseBlocks(HsIn, HsOut)
            + "#include \"cx_localshadow.glsl\"\n#include \"cx_sunshadow.glsl\"\n" + """
            void main()
            {
                uint i = gl_WorkGroupID.x, b = i * uint(CX_GOLD_IN);
                vec3 p = vec3(uIn[b], uIn[b + 1u], uIn[b + 2u]);
                vec3 n = vec3(uIn[b + 3u], uIn[b + 4u], uIn[b + 5u]);
            #ifdef CX_HEADSKIN
                cxHeadSkin = uIn[b + 6u];
            #endif
                float mover = uIn[b + 7u];
                float ndl = dot(n, normalize(uLocalLight[0].xyz - p)), sun = dot(n, uAreaDir);
                uint o = i * uint(CX_GOLD_OUT);
                uOut[o] = CxLocalShadowQ(0, p, n, ndl, mover, 1.0, false);
                uOut[o + 1u] = CxLocalShadowQ(0, p, n, ndl, mover, 1.0, true);
                uOut[o + 2u] = CxLocalShadowFast(0, p, n, ndl, mover, 1.0, 0.0, false);
                uOut[o + 3u] = CxSunShadow(p, n, sun, sun);
            }
            """, "golden head skin")
           .Replace("uniform int uLocalCubes;", "const int uLocalCubes = 1;")
           .Replace("uniform float uLocalSoftWorld;", "const float uLocalSoftWorld = 0.0;")
           .Replace("uniform float uLocalMedia;", "const float uLocalMedia = 0.0;")
           .Replace("uniform float uSunMedia;", "const float uSunMedia = 0.0;");

    /// <summary>The cases: the face (skull points facing the lamp and the sun, the front half) as the head, the same points as
    /// no head, then the torso's top and the ground under both lights. <paramref name="face"/> and <paramref name="off"/> count
    /// the first two runs.</summary>
    private static float[] HsCases(out int face, out int off)
    {
        var pts = new List<(Vector3 P, Vector3 N)>();
        Vector3 toLamp = Vector3.Normalize(HsLamp - HsHead);
        for (int el = 0; el < 30; el++)
            for (int az = 0; az < 40; az++)
            {
                float e = -1.2f + 2.4f * (el + 0.5f) / 30f, a = MathF.PI * (az + 0.5f) / 40f;
                var u = new Vector3(MathF.Cos(e) * MathF.Cos(a), MathF.Cos(e) * MathF.Sin(a), MathF.Sin(e));
                if (Vector3.Dot(u, toLamp) > 0.25f && Vector3.Dot(u, HsSunDir) > 0.25f) pts.Add((HsHead + HsSkull * u, u));
            }
        face = off = pts.Count;
        var c = new List<float>(pts.Count * 4 * HsIn);
        foreach ((Vector3 p, Vector3 n) in pts) HsCase(c, p, n, Shadows.HeadSkinDefault);
        foreach ((Vector3 p, Vector3 n) in pts) HsCase(c, p, n, 0f);
        for (int el = 0; el < 12; el++)
            for (int az = 0; az < 24; az++)
            {
                float e = 1.5f * (el + 0.5f) / 12f, a = 2f * MathF.PI * az / 24f;
                var u = new Vector3(MathF.Cos(e) * MathF.Cos(a), MathF.Cos(e) * MathF.Sin(a), MathF.Sin(e));
                HsCase(c, new Vector3(0f, 0f, 1.3f) + 0.24f * u, u, 0f);
            }
        for (int y = 0; y < 48; y++)
            for (int x = 0; x < 48; x++)
                HsCase(c, new Vector3(-1.6f + 3.2f * (x + 0.5f) / 48f, -1.6f + 3.2f * (y + 0.5f) / 48f, 0f), Vector3.UnitZ, 0f);
        return c.ToArray();
    }

    private static void HsCase(List<float> c, Vector3 p, Vector3 n, float skin, float mover = 0f)
    {
        c.Add(p.X); c.Add(p.Y); c.Add(p.Z); c.Add(n.X); c.Add(n.Y); c.Add(n.Z); c.Add(skin); c.Add(mover);
    }

    /// <summary>The pass block as every pass fills one, then the fixture's lamp on cube slot 0 and its one sun cascade.</summary>
    private static unsafe byte[] HsPass()
    {
        var pb = default(PassBlock);
        AlloyRenderer.PassBlockForCheck(&pb);
        pb.Light[0] = new CubeCaster(HsLamp, HsFar);
        pb.DynPage[0].Value = 0f;
        pb.Fade[0].Value = 1f;
        pb.LocalPlane = new Vector2(HsNear, 1f / HsCube);
        pb.LocalSoft = new Vector4(4f, 0.5f, 0f, 1f);
        pb.LocalPcss = new Vector4(0f, 0f, 8f, 0f);
        pb.Dir = HsSunDir;
        pb.SunVp[0] = HsSunVp();
        for (int i = 1; i < 4; i++) { pb.SunVp[i] = default; pb.SunTexel[i] = 0f; pb.SunBias[i] = 0f; pb.SunRadius[i] = 0f; pb.SunDyn[i] = 0f; }
        pb.SunTexel[0] = 2f * HsSunReach / HsSun;
        pb.SunBias[0] = 0.0002f;
        pb.SunRadius[0] = 0f;
        pb.SunDyn[0] = 0f;
        pb.SunFocus = Vector3.Zero;
        pb.SunCascades = 1;
        pb.SunPenum = 0f;
        pb.SunDynBias = 0f;
        pb.SunKeep = 0f;
        var bytes = new byte[AlloyRenderer.PassBytes];
        MemoryMarshal.Write(bytes, in pb);
        return bytes;
    }

    /// <summary>The sun cascade's view-projection: from 60 m along the sun, a <see cref="HsSunReach"/> half-size square, a 10 m slab.</summary>
    private static Matrix4x4 HsSunVp()
        => Matrix4x4.CreateLookAt(HsSunDir * 60f, Vector3.Zero, Vector3.UnitZ)
           * Matrix4x4.CreateOrthographic(2f * HsSunReach, 2f * HsSunReach, 55f, 65f);

    /// <summary>The nearest of <paramref name="balls"/> along the ray from <paramref name="o"/> down unit <paramref name="u"/>;
    /// infinity for none.</summary>
    private static float HsHit(ReadOnlySpan<HsBall> balls, Vector3 o, Vector3 u)
    {
        float best = float.PositiveInfinity;
        foreach (HsBall s in balls)
        {
            Vector3 w = o - s.C;
            float b = Vector3.Dot(w, u), c = w.LengthSquared() - s.R * s.R, disc = b * b - c;
            if (disc < 0f) continue;
            float t = -b - MathF.Sqrt(disc);
            if (t > 0f && t < best) best = t;
        }
        return best;
    }

    /// <summary>The lamp's cube, its six faces in the order and orientation the sampler picks them by: at each texel the
    /// window depth of the nearest blocker along the texel's ray, far where none. Null id when refused.</summary>
    private static ImageId HsCubeMap(VkBackend vk, HsBall[] balls, string label) => HsCubeMap(vk, balls, label, HsLamp, HsCube);

    /// <summary>P60b: the same cube for a lamp at <paramref name="lamp"/>, <paramref name="side"/> texels a face (a dyn page's
    /// side, say).</summary>
    private static ImageId HsCubeMap(VkBackend vk, HsBall[] balls, string label, Vector3 lamp, int side)
    {
        // one cube: a cube array's layer count is its cubes, six faces each
        ImageId img = vk.CreateImage(new ImageDesc(ImageKind.CubeArray, Format.D32F, side, side, 1, 1, 1, 1, ImageUse.Sampled | ImageUse.CopyDst, label));
        if (img.IsNull) return img;
        var depth = new float[side * side];
        for (int f = 0; f < 6; f++)
        {
            for (int j = 0; j < side; j++)
            {
                Span<float> row = depth.AsSpan(j * side, side);
                for (int i = 0; i < side; i++)
                {
                    float sc = 2f * (i + 0.5f) / side - 1f, tc = 2f * (j + 0.5f) / side - 1f;
                    Vector3 r = f switch
                    {
                        0 => new Vector3(1f, -tc, -sc), 1 => new Vector3(-1f, -tc, sc), 2 => new Vector3(sc, 1f, tc),
                        3 => new Vector3(sc, -1f, -tc), 4 => new Vector3(sc, -tc, 1f), _ => new Vector3(-sc, -tc, -1f),
                    };
                    float t = HsHit(balls, lamp, Vector3.Normalize(r)), m = t / r.Length();
                    row[i] = float.IsFinite(m) && m > HsNear ? HsFar / (HsFar - HsNear) * (1f - HsNear / m) : 1f;
                }
            }
            if (!vk.Upload(img, 0, f, MemoryMarshal.AsBytes(depth.AsSpan()))) { vk.Destroy(img); return default; }
        }
        return img;
    }

    /// <summary>The sun's one cascade: at each texel the depth the receiver's own reference would read for the nearest
    /// blocker along the sun, the open sky where none. Null id when refused.</summary>
    private static ImageId HsSunMap(VkBackend vk, HsBall[] balls, string label)
    {
        ImageId img = vk.CreateImage(new ImageDesc(ImageKind.Tex2DArray, Format.D32F, HsSun, HsSun, 1, 1, 1, 1, ImageUse.Sampled | ImageUse.CopyDst, label));
        if (img.IsNull) return img;
        Matrix4x4 vp = HsSunVp();
        if (!Matrix4x4.Invert(vp, out Matrix4x4 inv)) { vk.Destroy(img); return default; }
        var depth = new float[HsSun * HsSun];
        for (int j = 0; j < HsSun; j++)
        {
            Span<float> row = depth.AsSpan(j * HsSun, HsSun);
            for (int i = 0; i < HsSun; i++)
            {
                float x = 2f * (i + 0.5f) / HsSun - 1f, y = 2f * (j + 0.5f) / HsSun - 1f;
                Vector4 a = Vector4.Transform(new Vector4(x, y, 0f, 1f), inv), b = Vector4.Transform(new Vector4(x, y, 0.5f, 1f), inv);
                Vector3 o = new Vector3(a.X, a.Y, a.Z) / a.W, u = Vector3.Normalize(new Vector3(b.X, b.Y, b.Z) / b.W - o);
                float t = HsHit(balls, o, u);
                Vector4 h = float.IsFinite(t) ? Vector4.Transform(new Vector4(o + t * u, 1f), vp) : default;
                row[i] = float.IsFinite(t) ? h.Z / h.W * 0.5f + 0.5f : 1f;
            }
        }
        if (vk.Upload(img, 0, 0, MemoryMarshal.AsBytes(depth.AsSpan()))) return img;
        vk.Destroy(img);
        return default;
    }

    /// <summary>One dispatch of a receiver stage over <paramref name="cases"/>: the pass block, the cube on the four lamp
    /// samplers (compare and raw; P60b: <paramref name="dyn"/>, when given, on the dyn page's two), the cascade on the two sun
    /// ones. <see cref="HsOut"/> floats a case, or null when refused.</summary>
    private static float[]? HsRun(VkBackend vk, ExtenderLog log, PipelineId pipe, List<VkOpaque> opaques, byte[] pass, ImageId cube,
                                  ImageId sun, SamplerId cmp, SamplerId raw, float[] cases, ImageId dyn = default)
    {
        int n = cases.Length / HsIn;
        BufferId pb = vk.CreateBuffer(new BufferDesc(pass.Length, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden head skin pass"));
        BufferId loose = vk.CreateBuffer(new BufferDesc(256, BufferUse.Uniform | BufferUse.CopyDst, MemoryKind.Device, "golden head skin loose"));
        BufferId inb = vk.CreateBuffer(new BufferDesc(cases.Length * sizeof(float), BufferUse.Storage | BufferUse.CopyDst, MemoryKind.Device, "golden head skin cases"));
        BufferId outb = vk.CreateBuffer(new BufferDesc(n * HsOut * sizeof(float), BufferUse.Storage | BufferUse.CopySrc, MemoryKind.Device, "golden head skin answers"));
        try
        {
            if (pb.IsNull || loose.IsNull || inb.IsNull || outb.IsNull) return null;
            Span<BufferBinding> ubo = stackalloc BufferBinding[4];
            Span<BufferBinding> ssbo = stackalloc BufferBinding[2];
            Span<ImageBinding> sampled = stackalloc ImageBinding[8];
            int nu = 0, ns = 0, nt = 0;
            foreach (VkOpaque o in opaques)
            {
                if (o.Set != 0) continue;
                // any block past the pass block (a library's loose terms the fixture did not make constants) reads zeros
                if (o.Kind == VkBindKind.UniformBlock && nu < ubo.Length) ubo[nu++] = new BufferBinding(o.Binding, o.Binding == UboSlots.Pass ? pb : loose);
                else if (o.Kind == VkBindKind.StorageBlock && ns < ssbo.Length)
                    ssbo[ns++] = new BufferBinding(o.Binding, o.Binding == SsboSlots.GoldenIn ? inb : outb);
                else if (o.Kind == VkBindKind.Sampled && nt < sampled.Length)
                {
                    bool lamp = o.Name.StartsWith("uLocal", StringComparison.Ordinal);
                    ImageId img = !lamp ? sun : !dyn.IsNull && o.Name.StartsWith("uLocalDyn", StringComparison.Ordinal) ? dyn : cube;
                    sampled[nt++] = new ImageBinding(o.Binding, img, o.Name.EndsWith("Raw", StringComparison.Ordinal) ? raw : cmp);
                }
                else { log.Always($"GpuGolden: head skin's stage declares {o.Name} ({o.Kind}), which the fixture binds nothing to"); return null; }
            }
            var cl = new CommandList("golden head skin", 1 << 16, log);
            cl.UpdateBuffer(pb, 0, pass);
            cl.UpdateBuffer(loose, 0, new byte[256]);
            cl.UpdateBuffer(inb, 0, MemoryMarshal.AsBytes(cases.AsSpan()));
            cl.ZeroBuffer(outb);
            ImageId[] read = dyn.IsNull ? [cube, sun] : [cube, sun, dyn];
            cl.ReadImages(read);
            cl.SetPipeline(pipe);
            cl.BindSet(0, new BindSet(ubo[..nu], ssbo[..ns], sampled[..nt], default));
            cl.Dispatch(n);
            var got = new float[n * HsOut];
            return vk.Submit(cl) && vk.ReadBack(outb, MemoryMarshal.AsBytes(got.AsSpan())) ? got : null;
        }
        finally
        {
            vk.Destroy(pb);
            vk.Destroy(loose);
            vk.Destroy(inb);
            vk.Destroy(outb);
        }
    }
}
