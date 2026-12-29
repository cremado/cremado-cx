using System;
using System.Runtime.InteropServices;

namespace CX.Framework;

internal static unsafe class HudShareCheck
{
    /// <summary>Off-device: one reading laid out as a reader outside the game expects it, byte by byte, and its count even once it is
    /// whole. Oracle: the offsets the HUD's own reader is written with.</summary>
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "HudShare.SelfCheck");
        check.Expect(sizeof(HudShare.Block) == 64, $"the block is 64 bytes ({sizeof(HudShare.Block)})");   // not-an-offset: a size
        HudShare.Block b = default;
        HudShare.Put(&b, HudShare.FlagUp | HudShare.FlagCompass, 123.5f, (10, 20, 111, 104), 5_000_000_000L, 4242);
        ReadOnlySpan<byte> raw = new(&b, sizeof(HudShare.Block));
        static uint U(ReadOnlySpan<byte> r, int at) => MemoryMarshal.Read<uint>(r[at..]);
        check.Expect(raw[0] == 'C' && raw[1] == 'X' && raw[2] == 'H' && raw[3] == 'D' && U(raw, 4) == 1 && U(raw, 8) == 4242, "it begins CXHD, version 1, the game's process");
        check.Expect(U(raw, 12) == 2 && MemoryMarshal.Read<long>(raw[16..]) == 5_000_000_000L && MemoryMarshal.Read<float>(raw[24..]) == 123.5f && U(raw, 28) == 3,
                     "then its count, the time, the heading and the two flags");
        check.Expect(U(raw, 32) == 10 && U(raw, 36) == 20 && U(raw, 40) == 111 && U(raw, 44) == 104 && raw[48..].IndexOfAnyExcept((byte)0) < 0, "then the compass's box, and nothing after it");   // not-an-offset: the reader's own
        b.Seq = 7;   // a game that died while writing
        HudShare.Put(&b, 0, 1f, default, 1, 1);
        check.Expect((b.Seq & 1) == 0 && b.Seq > 7 && b.Flags == 0 && b.X1 == 0, $"a count left odd comes out even again ({b.Seq})");
        if (check.Ok) log.Info("HudShare.SelfCheck: passed");
    }
}
