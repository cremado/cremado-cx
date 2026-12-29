using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>
/// P60b (the P60 review's b1): <c>shadow.headskin</c> near a lamp. Four heads on movers under one lamp, two in the carrier's
/// band (1 to 1.25 m) and two in the dyn page's (3 to 3.25 m), each with a wall in the lamp's cube or another creature in its
/// dyn page between it and the lamp; every lamp answer on their faces must be today's bit for bit.
/// </summary>
// Why bit for bit: the rule now moves the compare depth alone, every gate, ray, bias and disc reading today's distance, and
// the maps hold only the walls and the creatures, each far more than the rule's reach in front of the faces, so every compare
// comes out as today's. The heads are in no map. P60's rule pulled the gates' distance too, and would light the band-1 face
// under its wall (the carrier's skip) and drop the band-2 face's creature shadow (the dyn page's band).
internal static partial class GpuGolden
{
    /// <summary>The lamp the band heads stand under, and the dyn page's side (half the static cube's, as a frame bakes it).</summary>
    private static readonly Vector3 HsBandLamp = new(0f, 0f, 4.6f);
    private const int HsDyn = 256;

    /// <summary>One band head: its centre, whether its blocker is a creature (the dyn page) or a wall (the cube), the blocker's
    /// distance from the head toward the lamp, its offset across that line, its radius, and the band it stands in (1 or 2).</summary>
    private readonly record struct HsBandHead(Vector3 C, bool Creature, float Toward, float Across, float R, int Band);

    /// <summary>The four heads: band 1 with a wall and with a creature, band 2 with a wall and with a creature. Each blocker's
    /// near side is half a metre or more in front of its face: twice the rule's reach, past the bias.</summary>
    private static readonly HsBandHead[] HsBandHeads =
    [
        new(new Vector3(0.45f, 0f, 3.35f), false, 0.75f, 0.08f, 0.1f, 1), new(new Vector3(-0.45f, 0f, 3.35f), true, 0.75f, 0.08f, 0.1f, 1),
        new(new Vector3(0f, 0.6f, 1.35f), false, 1f, 0.08f, 0.12f, 2), new(new Vector3(0f, -0.6f, 1.35f), true, 1f, 0.08f, 0.12f, 2),
    ];

    /// <summary>A head's blocker: on the line from the head to the lamp, <see cref="HsBandHead.Toward"/> from the head and
    /// <see cref="HsBandHead.Across"/> off the line, so its shadow edge crosses the face.</summary>
    private static HsBall HsBandBlocker(in HsBandHead h)
    {
        Vector3 dir = Vector3.Normalize(HsBandLamp - h.C), across = Vector3.Normalize(Vector3.Cross(dir, Vector3.UnitY));
        return new HsBall(h.C + h.Toward * dir + h.Across * across, h.R);
    }

    /// <summary>The bands, run today and with the rule over the same maps: true when every lamp answer on the faces matched,
    /// each head held 32 band points, and the band-1 wall and the band-2 creature each shaded at least 16 of them today.</summary>
    private static bool HsBands(VkBackend vk, Checker check, ExtenderLog log, PipelineId pToday, List<VkOpaque> todayOps, PipelineId pRule,
                                List<VkOpaque> ruleOps, ImageId sun, SamplerId cmp, SamplerId raw)
    {
        var walls = new List<HsBall>();
        var creatures = new List<HsBall>();
        foreach (HsBandHead h in HsBandHeads) (h.Creature ? creatures : walls).Add(HsBandBlocker(h));
        ImageId cube = default, dyn = default;
        try
        {
            cube = HsCubeMap(vk, walls.ToArray(), "golden head skin cube, band walls", HsBandLamp, HsCube);
            dyn = HsCubeMap(vk, creatures.ToArray(), "golden head skin dyn page, band creatures", HsBandLamp, HsDyn);
            check.Expect(!cube.IsNull && !dyn.IsNull, "head skin bands: a map was refused (logged above)");
            if (cube.IsNull || dyn.IsNull) return false;
            float[] cases = HsBandCases(out int[] head, out int skipped);
            byte[] pass = HsBandPass();
            float[]? t = HsRun(vk, log, pToday, todayOps, pass, cube, sun, cmp, raw, cases, dyn);
            float[]? r = HsRun(vk, log, pRule, ruleOps, pass, cube, sun, cmp, raw, cases, dyn);
            check.Expect(t != null && r != null, "head skin bands: a dispatch or a readback was refused");
            if (t == null || r == null) return false;
            return HsBandsJudge(check, log, head, skipped, t, r);
        }
        finally
        {
            vk.Destroy(cube);
            vk.Destroy(dyn);
        }
    }

    /// <summary>The verdict: the three lamp answers (hard tap, live soft filter, record filter) of every face point, today's
    /// (<paramref name="t"/>) against the rule's (<paramref name="r"/>) bit for bit, and the points and shaded points per head.</summary>
    private static bool HsBandsJudge(Checker check, ExtenderLog log, int[] head, int skipped, float[] t, float[] r)
    {
        int n = head.Length, moved = 0;
        Span<int> points = stackalloc int[4], shaded = stackalloc int[4];
        for (int k = 0; k < n; k++)
        {
            int o = k * HsOut;
            points[head[k]]++;
            bool dark = false;
            for (int c = 0; c < 3; c++)
            {
                if (BitConverter.SingleToInt32Bits(t[o + c]) != BitConverter.SingleToInt32Bits(r[o + c])) moved++;
                dark |= t[o + c] < 1f;
            }
            if (dark) shaded[head[k]]++;
        }
        log.Info(FormattableString.Invariant($"GpuGolden: head skin near a lamp ran -- four heads on movers, at {Shadows.HeadSkinDefault} m: band 1 (the carrier's, ")
                 + $"1 to 1.25 m) with a wall {points[0]} face points, {shaded[0]} shaded today, with a creature {points[1]}, {shaded[1]}; band 2 (the dyn page's, "
                 + $"3 to 3.25 m) with a wall {points[2]}, {shaded[2]}, with a creature {points[3]}, {shaded[3]}; {moved} lamp answers differ from today's; "
                 + $"{skipped} lamp-facing points left out, nearer a band's edge than the margins allow");
        bool full = points[0] >= 32 && points[1] >= 32 && points[2] >= 32 && points[3] >= 32;
        bool teeth = shaded[0] >= 16 && shaded[3] >= 16;
        check.Expect(full && teeth, $"head skin bands: the fixture is vacuous ({points[0]}, {points[1]}, {points[2]}, {points[3]} face points in the bands, want 32 "
                                    + $"each; {shaded[0]} band-1 points under the wall and {shaded[3]} band-2 points under the creature shaded today, want 16 each)");
        check.Expect(moved == 0, $"head skin bands: {moved} lamp answer(s) on a face near the lamp differ from today's: the rule reaches a gate");
        bool held = full && teeth && moved == 0;
        if (held)
            log.Info($"GpuGolden: head skin near a lamp HELD -- heads on movers in the carrier's band (1 to 1.25 m) and the dyn page's (3 to 3.25 m), "
                     + "under a wall in the lamp's cube and another creature in its dyn page: every lamp answer on the faces (the hard tap, the live "
                     + $"filter, the record's filter) is today's bit for bit, {shaded[0] + shaded[3]} of them in the shadow P60's rule lost");
        return held;
    }

    /// <summary>The face points of the four heads facing the lamp, on movers, with the rule's term: each today in its band and
    /// P60's pulled distance out of it, by a margin (<paramref name="skipped"/> counts the lamp-facing points left out).
    /// <paramref name="head"/> names each case's head.</summary>
    private static float[] HsBandCases(out int[] head, out int skipped)
    {
        var c = new List<float>();
        var who = new List<int>();
        skipped = 0;
        for (int hi = 0; hi < HsBandHeads.Length; hi++)
        {
            HsBandHead h = HsBandHeads[hi];
            Vector3 toLamp = Vector3.Normalize(HsBandLamp - h.C);
            for (int el = 0; el < 24; el++)
                for (int az = 0; az < 48; az++)
                {
                    float e = -1.5f + 3f * (el + 0.5f) / 24f, a = 2f * MathF.PI * (az + 0.5f) / 48f;
                    var u = new Vector3(MathF.Cos(e) * MathF.Cos(a), MathF.Cos(e) * MathF.Sin(a), MathF.Sin(e));
                    if (Vector3.Dot(u, toLamp) <= 0.25f) continue;
                    Vector3 p = h.C + HsSkull * u, d = p - HsBandLamp;
                    float m = MathF.Max(MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Y)), MathF.Abs(d.Z));
                    float pulled = m * AlloyLights.HeadSkinKeep(d, Shadows.HeadSkinDefault);
                    // band 1: the carrier's skip reads the distance before the bias; band 2: the dyn band reads it after the bias,
                    // which takes up to 0.12 m off at this range, so today's point keeps that margin over 3 m
                    bool inBand = h.Band == 1 ? m >= 1.02f && m <= 1.24f && pulled <= 0.98f : m >= 3.13f && m <= 3.24f && pulled <= 2.98f;
                    if (!inBand) { skipped++; continue; }
                    HsCase(c, p, u, Shadows.HeadSkinDefault, 1f);
                    who.Add(hi);
                }
        }
        head = who.ToArray();
        return c.ToArray();
    }

    /// <summary>The bands' pass block: the lamp on cube slot 0 with its dyn page (page 1), the carrier's band at 1 m (the
    /// defaults' shadow.near times light.radius), the blocker search on, the sun as the first fixture has it.</summary>
    private static unsafe byte[] HsBandPass()
    {
        byte[] bytes = HsPass();
        var pb = MemoryMarshal.Read<PassBlock>(bytes);
        pb.Light[0] = new CubeCaster(HsBandLamp, HsFar);
        pb.DynPage[0].Value = 1f;
        pb.LocalSoft = new Vector4(4f, 1f, 0f, 1f);
        pb.LocalPcss = new Vector4(0.05f, 0f, 8f, 0f);
        MemoryMarshal.Write(bytes, in pb);
        return bytes;
    }
}
