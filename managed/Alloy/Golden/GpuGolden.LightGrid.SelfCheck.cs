using System;
using System.Numerics;
using CX.Framework;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>
/// The light grid's froxel build (<c>cx_alloy::light_grid</c>) under the deferred walk. Oracles: the rig's own
/// build of the same stage, dispatched by hand as the C# pass recorded it, for the same frame; the deferred
/// walk's recorded frames, golden data, for the grid's table alone; and, for what a froxel's list leaves out, the
/// frame of the lights it must keep.
/// </summary>
internal static partial class GpuGolden
{
    private static void LightGridSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        // Given a stone wall lit by 40 overlapping lamps of mixed colours and reach, 8 of them casting shadows
        // When the light grid builds the froxel table the walk reads
        // Then every pixel matches the frame the hand-recorded build gives
        float[]? own = DwFrame(vk, check, log, DwWall(), "light grid: the wall over the rig's own build");
        DeferredRigScene wall = DwWall();
        wall.RustGrid = true;
        float[]? grid = DwFrame(vk, check, log, wall, "light grid: the wall over the grid's build");
        if (own != null && grid != null) LgSame(check, log, own, grid);

        // Given the table the grid kept from that frame
        // When the next frame builds over it
        // Then the walk still draws the recorded wall
        DeferredRigScene again = DwWall();
        again.RustGrid = true;
        DwMatch(vk, check, log, "wall", again, "E3 stone wall under 40 lamps, over the table the light grid kept");

        // Given 130 lamps all reaching one patch of floor
        // When the light grid builds the table
        // Then no lamp that the recording lights there goes dark
        DeferredRigScene crowd = DwCrowd();
        crowd.RustGrid = true;
        DwMatch(vk, check, log, "crowd", crowd, "E7 130 lamps on one patch, the light grid's table", brighter: true);

        LightGridLeavesOut(vk, check, log);
        AlloyRenderer.RigGridRelease(vk);
    }

    /// <summary>What a froxel's list leaves out. Ours: under a cap its N are lamps, the light volume's lights beside them;
    /// with no cap, a list more lights reach than it holds keeps the strongest there.</summary>
    private static void LightGridLeavesOut(VkBackend vk, Checker check, ExtenderLog log)
    {
        // Given a cap of N lights a froxel, fewer lamps than N, and beside them stronger lights the light volume holds
        // When the walk leaves the volume's lights out
        // Then it lights the wall with every lamp, as it does where there are no others
        int cap = Math.Min(AlloyLights.SortCap, AlloyLights.ClusterCap / 2), lamps = cap * 3 / 4, steady = cap - 2;
        DeferredRigScene alone = LgLamps(lamps, 0), beside = LgLamps(lamps, steady);
        alone.BinCap = beside.BinCap = cap;
        beside.Volume = steady;
        if (DwFrame(vk, check, log, alone, "light grid: capped, the lamps alone") is { } alonePx
            && DwFrame(vk, check, log, beside, "light grid: capped, the lamps beside the volume's lights") is { } besidePx)
            LgSame(check, log, alonePx, besidePx, "light grid, capped, the volume's lights left out", "the lamps alone");

        // Given the same lights
        // When a pass that reads no volume walks the capped list
        // Then the volume's lights are in it as well
        DeferredRigScene every = LgLamps(lamps, steady), taken = LgLamps(lamps, steady);
        taken.BinCap = cap;
        taken.Volume = steady;
        taken.WalkVolume = true;
        if (DwFrame(vk, check, log, every, "light grid: every light, no cap") is { } everyPx
            && DwFrame(vk, check, log, taken, "light grid: capped, the volume's lights walked") is { } takenPx)
            LgSame(check, log, everyPx, takenPx, "light grid, capped, the volume's lights walked", "every light with no cap");

        // Given no cap, more faint lamps at one place than a froxel's list holds, and bright ones after them in the order
        // When a pass walks that list
        // Then the bright ones all light the wall: only faint ones are left out
        int bright = Math.Min(20, AlloyLights.ClusterCap / 2);
        DeferredRigScene brightAlone = LgLamps(0, bright), over = LgLamps(AlloyLights.ClusterCap + 26, bright);
        over.FromTable = true;
        if (DwFrame(vk, check, log, brightAlone, "light grid: the bright lamps alone") is { } brightPx
            && DwFrame(vk, check, log, over, "light grid: a list more lamps reach than it holds") is { } overPx)
            LgSame(check, log, brightPx, overPx, "light grid, a list past its end", "the bright lamps alone", channel: 0);
    }

    /// <summary>A stone wall under <paramref name="faint"/> green lamps and then <paramref name="bright"/> red ones, all at one
    /// place: a red one is over four times as strong, and only it lights the red channel.</summary>
    private static DeferredRigScene LgLamps(int faint, int bright)
    {
        DeferredRigScene sc = DwCamera(new Vector3(0f, 1.5f, 6f), new Vector3(0f, 1.5f, 0f));
        sc.Plain = true;
        DwSurfaces(sc, [new(new Vector3(0f, 0f, 2.5f), Vector3.UnitZ, (_, _) => DwStone)]);
        sc.Lights = new float[(faint + bright) * DeferredRigScene.LightFloats];
        for (int i = 0; i < faint + bright; i++)
            WriteRigLight(sc.Lights, i, new Vector3(0f, 1.5f, 4f), 12f, i < faint ? new Vector3(0f, 0.1f, 0f) : new Vector3(0.9f, 0f, 0f), -1f);
        return sc;
    }

    /// <summary>Every colour channel (or <paramref name="channel"/> alone) of <paramref name="grid"/> within the deferred walk
    /// goldens' bound of <paramref name="own"/>: the lists' order is the atomics', so the sums may round apart.</summary>
    private static void LgSame(Checker check, ExtenderLog log, float[] own, float[] grid, string what = "light grid",
                               string oracle = "the frame the hand-recorded build gives", int channel = -1)
    {
        int bad = 0, lit = 0;
        float worst = 0f;
        for (int i = 0; i < own.Length; i++)
        {
            if ((i & 3) == 3 || channel >= 0 && (i & 3) != channel) continue;
            if (own[i] > DwAbs) lit++;
            float tol = DwRel * MathF.Max(MathF.Abs(own[i]), MathF.Abs(grid[i])) + DwAbs;
            if (MathF.Abs(own[i] - grid[i]) <= tol) continue;
            bad++;
            worst = MathF.Max(worst, MathF.Abs(own[i] - grid[i]));
        }
        log.Info($"GpuGolden: {what}, {bad} channel(s) off {oracle}, worst {worst:G4}, {lit} lit");
        check.Expect(lit > own.Length / 8, $"{what}: the wall is lit ({lit} channel(s)), so the comparison means something");
        check.Expect(bad == 0, $"{what}: {bad} channel(s) off {oracle}, worst {worst:G4}");
    }
}
