using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace CX.Framework;

/// <summary>The main thread held on the cores Windows ranks fastest (<c>general.fastcores</c>): of the top efficiency
/// class, the cores with the top scheduling class, every logical processor of each. Applied from the frame on the main
/// thread, so the switch is live; off gives the thread back the process's whole mask.</summary>
public static unsafe class MainThreadCores
{
    [DllImport("kernel32.dll")] private static extern int GetSystemCpuSetInformation(byte* info, uint length, uint* returned, IntPtr process, uint flags);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern nuint SetThreadAffinityMask(IntPtr thread, nuint mask);
    [DllImport("kernel32.dll")] private static extern int GetProcessAffinityMask(IntPtr process, nuint* processMask, nuint* systemMask);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessorNumber();

    /// <summary>One logical processor as Windows' CPU set list gives it: its group, its index in the group, its core,
    /// and the two ranks Windows schedules by.</summary>
    internal readonly record struct Cpu(int Group, int Index, int Core, int Efficiency, int Scheduling);

    /// <summary>What the frame last asked for (-1 before the first frame, then 0 free or 1 held) and whether a hold
    /// is actually on the thread.</summary>
    private sealed class HoldState
    {
        public int Applied = -1;
        public bool Held;
    }

    private static readonly HoldState _s = new();

    /// <summary>Once a frame, on the main thread: hold or free it as the switch reads now. A refusal is said once and not
    /// tried again until the switch moves; a switch that boots off touches nothing. Nothing escapes into the present.</summary>
    internal static void Frame(ExtenderLog? log)
    {
        int want = General.FastCores.V ? 1 : 0;
        if (want == _s.Applied) return;
        bool boot = _s.Applied < 0;
        _s.Applied = want;
        if (boot && want == 0) return;
        try { Apply(want == 1, log); }
        catch (Exception e) { log?.Info($"MainThreadCores: {e.GetType().Name} from Windows, nothing changed"); }
    }

    private static void Apply(bool hold, ExtenderLog? log)
    {
        if (!OperatingSystem.IsWindows()) { log?.Info("MainThreadCores: Windows only, general.pin is the switch elsewhere"); return; }
        if (!hold && !_s.Held) return;
        nuint proc, sys;
        if (GetProcessAffinityMask(GetCurrentProcess(), &proc, &sys) == 0)
        {
            log?.Info("MainThreadCores: Windows refused the process's core mask, nothing changed");
            return;
        }
        uint was = GetCurrentProcessorNumber();
        if (!hold)
        {
            _s.Held = SetThreadAffinityMask(GetCurrentThread(), proc) == 0;
            log?.Info(_s.Held ? "MainThreadCores: Windows refused to free the main thread"
                              : $"MainThreadCores: main thread free on every core of the process again (was on CPU {was})");
            return;
        }
        ulong m = Pick(Read()) & (ulong)proc;
        if (m == 0)
        {
            log?.Info("MainThreadCores: no top-ranked core inside the process's mask, nothing held");
            return;
        }
        _s.Held = SetThreadAffinityMask(GetCurrentThread(), (nuint)m) != 0;
        log?.Info(_s.Held ? $"MainThreadCores: main thread held on CPUs {List(m)}, the cores Windows ranks fastest (was on CPU {was})"
                          : "MainThreadCores: Windows refused to hold the main thread");
    }

    /// <summary>Every logical processor in Windows' CPU set list; empty when it refuses.</summary>
    private static Cpu[] Read()
    {
        uint need = 0;
        GetSystemCpuSetInformation(null, 0, &need, IntPtr.Zero, 0);
        if (need == 0 || need > 1u << 20) return [];
        byte[] buf = new byte[need];
        fixed (byte* b = buf)
            if (GetSystemCpuSetInformation(b, need, &need, IntPtr.Zero, 0) == 0) return [];
        return Parse(buf.AsSpan(0, (int)Math.Min(need, (uint)buf.Length)));
    }

    /// <summary>The CPU set records in <paramref name="b"/>: each one's size leads it, type 0 is a processor, and its
    /// group, index, core and ranks sit at 12, 14, 15, 18 and 20. A size that cannot be a record ends the walk.</summary>
    internal static Cpu[] Parse(ReadOnlySpan<byte> b)
    {
        var list = new List<Cpu>();
        int off = 0;
        while (b.Length - off >= 24)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(b[off..]);
            if (size < 24 || size > b.Length - off) break;
            if (BinaryPrimitives.ReadInt32LittleEndian(b[(off + 4)..]) == 0)
                list.Add(new Cpu(BinaryPrimitives.ReadUInt16LittleEndian(b[(off + 12)..]), b[off + 14], b[off + 15], b[off + 18], b[off + 20]));
            off += size;
        }
        return list.ToArray();
    }

    /// <summary>The fastest cores' mask: the top efficiency class, within it the cores any processor of which has the top
    /// scheduling class, then every logical processor of those cores. 0 when the list is empty or spans more than one
    /// processor group.</summary>
    internal static ulong Pick(ReadOnlySpan<Cpu> cpus)
    {
        int eff = -1, sched = -1;
        foreach (Cpu c in cpus)
        {
            if (c.Group != 0 || (uint)c.Index >= 64 || (uint)c.Core >= 256) return 0;
            eff = Math.Max(eff, c.Efficiency);
        }
        foreach (Cpu c in cpus) if (c.Efficiency == eff) sched = Math.Max(sched, c.Scheduling);
        Span<bool> top = stackalloc bool[256];
        foreach (Cpu c in cpus) if (c.Efficiency == eff && c.Scheduling == sched) top[c.Core] = true;
        ulong m = 0;
        foreach (Cpu c in cpus) if (top[c.Core]) m |= 1UL << c.Index;
        return m;
    }

    /// <summary>A mask as the log names it: "8, 9, 10, 11".</summary>
    internal static string List(ulong m)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 64; i++)
            if ((m >> i & 1) != 0) sb.Append(sb.Length == 0 ? "" : ", ").Append(i);
        return sb.ToString();
    }

    /// <summary>Off-device: which cores the hold picks, and how the CPU set walk reads its records. Oracle: a 13900K's
    /// list as Windows gives it (favoured cores 8 and 10, processors 8 to 11), and hand-made lists and records.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "MainThreadCores.SelfCheck");
        var hybrid = new Cpu[32];
        for (int i = 0; i < 16; i++) hybrid[i] = new Cpu(0, i, i & ~1, 1, i is >= 8 and <= 11 ? 2 : 1);
        for (int i = 16; i < 32; i++) hybrid[i] = new Cpu(0, i, i, 0, 0);
        check.Expect(Pick(hybrid) == 0xF00UL, "a 13900K's favoured cores were not processors 8 to 11");
        var oneSided = (Cpu[])hybrid.Clone();
        oneSided[9] = oneSided[9] with { Scheduling = 1 };
        oneSided[11] = oneSided[11] with { Scheduling = 1 };
        check.Expect(Pick(oneSided) == 0xF00UL, "a top-ranked core's other processor was left out");
        var flat = (Cpu[])hybrid.Clone();
        for (int i = 0; i < 16; i++) flat[i] = flat[i] with { Scheduling = 1 };
        check.Expect(Pick(flat) == 0xFFFFUL, "with no favoured core, every performance core was not picked");
        var plain = new Cpu[8];
        for (int i = 0; i < 8; i++) plain[i] = new Cpu(0, i, i, 0, 0);
        check.Expect(Pick(plain) == 0xFFUL, "a processor with one kind of core did not pick them all");
        check.Expect(Pick([]) == 0UL, "an empty list picked a core");
        var grouped = (Cpu[])plain.Clone();
        grouped[7] = new Cpu(1, 0, 0, 0, 0);
        check.Expect(Pick(grouped) == 0UL, "a second processor group was not left alone");
        check.Expect(List(0xF00UL) == "8, 9, 10, 11", "the log's processor list misread a mask");
        var rec = new byte[96];
        void Put(int at, int size, int type, int lp, int core, int eff, int sched)
        {
            BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(at), size);
            BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(at + 4), type);
            rec[at + 14] = (byte)lp; rec[at + 15] = (byte)core; rec[at + 18] = (byte)eff; rec[at + 20] = (byte)sched;
        }
        Put(0, 32, 0, 10, 10, 1, 2);
        Put(32, 32, 1, 3, 3, 0, 0);
        Put(64, 8, 0, 4, 4, 0, 0);
        Cpu[] parsed = Parse(rec);
        check.Expect(parsed.Length == 1 && parsed[0] == new Cpu(0, 10, 10, 1, 2),
                     "the CPU set walk misread a record, kept another type, or walked past a broken size");
        log.Info(check.Ok ? "MainThreadCores.SelfCheck: passed" : "MainThreadCores.SelfCheck: FAILED");
    }
}
