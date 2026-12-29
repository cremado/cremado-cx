using System;
using System.Runtime.InteropServices;
using CX.Framework;
using CX.Graphics.Rhi;
using CX.Rhi;

namespace CX.Alloy;

/// <summary>No white stand-ins, on the device: a cut-out sheet through the owned upload, read back with its cut intact, then the
/// placeables whose bitmap names a material the engine holds resident, whose material read never came, or whose material landed
/// late, each against the same part read the ordinary way. Oracles: the sheet's hand-counted holes and leaf colour, the
/// hand-written materials, and the ordinary part's terms.</summary>
internal static partial class GpuGolden
{
    private static void StandInGoldenSelfCheck(VkBackend vk, Checker check, ExtenderLog log)
    {
        var own = new Checker(log, "GpuGolden.StandIn.SelfCheck");

        // Given a cut-out card sheet: leaf texels in diagonal stripes, every other texel a hole (alpha 0)
        // When it comes through the owned upload a resolved diffuse takes
        // Then level 0 reads back with every hole a hole and every leaf texel its own colour: the part keeps its cut
        byte[] sheet = CutSheet(onlyLeaf: false);
        int levels = MipLevels(CutSide, CutSide);
        int holes = SiHoles(sheet), keptHoles = -1, wrongLeaf = -1;
        byte[]? back = SiLevel0(vk, own, log, sheet, levels);
        if (back != null) SiCompare(sheet, back, out keptHoles, out wrongLeaf);
        own.Expect(back != null && holes > 0 && keptHoles == holes && wrongLeaf == 0,
                   $"stand-ins: the cut-out sheet through the owned upload kept {keptHoles} of its {holes} holes and changed {wrongLeaf} leaf texel(s)");

        // Given a non-static placeable whose bitmap names a material the engine holds resident, one whose material read never
        // came, and one whose material landed after an absent answer
        // When each is built and ticked
        // Then each reaches its material's texture, bit for bit as the part read the ordinary way, and sits out while it waits
        string[] flows = Db.DbSelfCheck.StandInFlows(own);

        check.Ok &= own.Ok;
        if (own.Ok)
            log.Info($"GpuGolden: no white stand-ins HELD -- a {CutSide}x{CutSide} cut-out sheet through the owned upload keeps all "
                   + $"{holes} holes and every leaf texel; {string.Join(", ", flows)}: each part reaches its material's texture bit for bit "
                   + "as one read the ordinary way, and a diffuse on its way sits out rather than draw the white texel");
    }

    /// <summary>Texels of <paramref name="sheet"/> the engine's 0.2 discard drops.</summary>
    private static int SiHoles(ReadOnlySpan<byte> sheet)
    {
        int n = 0;
        foreach (Rgba8 p in MemoryMarshal.Cast<byte, Rgba8>(sheet)) if (p.A <= CutHole) n++;
        return n;
    }

    /// <summary>Holes still holes at the same texels, and kept texels that are not the sheet's own colour and alpha.</summary>
    private static void SiCompare(ReadOnlySpan<byte> sheet, ReadOnlySpan<byte> back, out int keptHoles, out int wrongLeaf)
    {
        ReadOnlySpan<Rgba8> a = MemoryMarshal.Cast<byte, Rgba8>(sheet), b = MemoryMarshal.Cast<byte, Rgba8>(back);
        keptHoles = 0; wrongLeaf = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].A <= CutHole) { if (b[i].A <= CutHole) keptHoles++; }
            else if (b[i].R != a[i].R || b[i].G != a[i].G || b[i].B != a[i].B || b[i].A != a[i].A) wrongLeaf++;
        }
    }

    /// <summary>Level 0 of an RGBA8 texture the owned upload filled with <paramref name="sheet"/>, read back through the device;
    /// null when a resource, the fill or the read was refused (which <paramref name="check"/> says).</summary>
    private static byte[]? SiLevel0(VkBackend vk, Checker check, ExtenderLog log, byte[] sheet, int levels)
    {
        ImageId img = vk.CreateImage(new ImageDesc(ImageKind.Tex2D, Format.Rgba8, CutSide, CutSide, 1, levels, 1, 1,
            ImageUse.Sampled | ImageUse.CopyDst | ImageUse.CopySrc, "golden stand-in sheet"));
        BufferId rb = vk.CreateBuffer(new BufferDesc(CutSide * CutSide * 4, BufferUse.CopyDst | BufferUse.CopySrc,
                                                    MemoryKind.Device, "golden stand-in sheet read"));
        try
        {
            check.Expect(!img.IsNull && !rb.IsNull, "stand-ins: the sheet's texture or its readback was refused (logged above)");
            if (img.IsNull || rb.IsNull) return null;
            bool filled = OwnedTextures.MirrorRasterChain(vk, 0, img, sheet, CutSide, CutSide, levels);
            check.Expect(filled, "stand-ins: the owned upload declined the cut-out sheet -- its levels never reached the device");
            if (!filled) return null;
            var cl = new CommandList("golden stand-in sheet", 1 << 10, log);
            cl.CopyImageToBuffer(new CopyToBufferCmd(img, new ImageRegion(0, 0, 0, 0), CutSide, CutSide, rb, 0));
            var got = new byte[CutSide * CutSide * 4];
            if (vk.Submit(cl) && vk.ReadBack(rb, got)) return got;
            check.Expect(false, "stand-ins: the sheet's readback was refused");
            return null;
        }
        finally { vk.Destroy(rb); vk.Destroy(img); }
    }
}
