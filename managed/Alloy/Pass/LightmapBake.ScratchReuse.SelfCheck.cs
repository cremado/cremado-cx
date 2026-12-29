using System;
using System.IO;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

internal static unsafe partial class LightmapBake
{
    /// <summary><c>lightmap.scratchkeep</c>: the fixture baked into a fresh scratch, then again, with a cache of its own so
    /// every rect draws, into the scratch the first bake kept, its last page's planes and blocks still in it. Oracles: the
    /// first bake's stable page bytes, byte for byte; the same scratch images after both; and the kept blocks not all zero
    /// before the second, so it did start on another page's leftovers.</summary>
    internal static void ScratchReuseGolden(VkBackend vk, Checker check, ExtenderLog log)
    {
        vk.DeviceLocalBytes(out long usage, out long budget, out _, out _);
        if (budget - usage < 1024 * GoldMiB) { check.Skip($"the scratch reuse golden needs 1024 MiB free; the device has {(budget - usage) / GoldMiB} MiB"); return; }
        int cube0 = CasterPass.CubeFaceSize, dyn0 = CasterPass.CubeDynFaceSize;
        Guarded(vk, log, cube0, dyn0, () => ScratchReuse(vk, check, log));
    }

    /// <summary>The two bakes of <see cref="ScratchReuseGolden"/>, each with a fresh cache folder of its own; the guard frees
    /// the scratch both leave.</summary>
    private static void ScratchReuse(VkBackend vk, Checker check, ExtenderLog log)
    {
        string a = GoldDir(), b = GoldDir();
        try
        {
            byte[]? fresh = FixtureBake(vk, log, a, out int hitsA, out _, keep: true);
            // a fixture bake ends by reading the state it put back off Rust, which holds the scratch it kept
            ImageId planeA = _vkb.View.ScrA, blkA = _vkb.View.BlkA;
            int cols = _vkb.Cols;
            check.Expect(fresh != null && _vkb.Scratched && !planeA.IsNull && !blkA.IsNull, "scratch reuse: the first bake did not run or kept no scratch");
            if (fresh == null || !_vkb.Scratched) return;
            long leftovers = NonZeroWords(vk, log, blkA, cols / Block, PageSize / Block);
            byte[]? reused = FixtureBake(vk, log, b, out int hitsB, out _, keep: true);
            bool same = reused != null && fresh.AsSpan().SequenceEqual(reused);
            bool held = _vkb.View.ScrA.Value == planeA.Value && _vkb.View.BlkA.Value == blkA.Value && _vkb.Cols == cols;
            log.Info($"GpuGolden: lightmap scratch reuse ran -- the fixture's {fresh.Length} stable page bytes baked into a fresh scratch and "
                   + $"again into the kept one ({leftovers} non-zero block words left in it from the last page): "
                   + $"{(reused == null ? "the second bake did not run" : same ? "identical" : "DIFFERENT")}, "
                   + $"{(held ? "the same scratch after both" : "ANOTHER scratch after the second")}, cache hits {hitsA} and {hitsB}");
            check.Expect(leftovers > 0, "scratch reuse: the kept scratch's blocks were all zero, so nothing was left to read");
            check.Expect(hitsA == 0 && hitsB == 0, $"scratch reuse: a cache answered ({hitsA}, {hitsB}), so a rect was not drawn");
            check.Expect(held, "scratch reuse: the second bake made a scratch instead of keeping the first's");
            check.Expect(same, "scratch reuse: the pages baked into the kept scratch differ from the fresh scratch's");
            if (same && leftovers > 0 && held && hitsA == 0 && hitsB == 0)
                log.Info("GpuGolden: lightmap scratch reuse IDENTICAL -- a page baked into a kept scratch holding the last page's leftovers "
                       + "is the page a fresh scratch bakes, byte for byte, and no scratch was made for it");
        }
        finally
        {
            Directory.Delete(a, true);
            Directory.Delete(b, true);
        }
    }

    /// <summary>The 32-bit words of block image <paramref name="blk"/> (<paramref name="w"/> by <paramref name="h"/> RGBA32UI)
    /// that are not zero, read back on <paramref name="vk"/>; -1 when a step was refused.</summary>
    private static long NonZeroWords(VkBackend vk, ExtenderLog log, ImageId blk, int w, int h)
    {
        long bytes = (long)w * h * 16;
        BufferId buf = vk.CreateBuffer(new BufferDesc(bytes, BufferUse.CopyDst | BufferUse.CopySrc, MemoryKind.Device, "golden lightmap blocks read"));
        try
        {
            if (buf.IsNull || blk.IsNull) return -1;
            var cl = new CommandList("golden lightmap blocks read", 1 << 12, log);
            cl.CopyImageToBuffer(new CopyToBufferCmd(blk, new ImageRegion(0, 0, 0, 0), w, h, buf, 0));
            var got = new uint[bytes / 4];
            if (!vk.Submit(cl) || !vk.ReadBack(buf, System.Runtime.InteropServices.MemoryMarshal.AsBytes(got.AsSpan()))) return -1;
            long n = 0;
            foreach (uint u in got) if (u != 0) n++;
            return n;
        }
        finally { vk.Destroy(buf); }
    }
}
