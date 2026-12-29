using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace CX.Framework;

/// <summary>Hands back what a load leaves behind once it goes quiet, and bounds heap growth in play. With
/// <see cref="General.BgGc"/> on, every collection asked for in play runs beside the game, a background gen2 under play's
/// own latency, and compaction waits for a hold or a menu; off, v0.19.0's two tiers, that collection first and a blocking
/// compaction at the hard ceiling. glibc's <c>malloc_trim</c> on Linux; Windows' heap has no such call.</summary>
internal static class MemorySettle
{
    private const long MiB = 1L << 20;
    /// <summary>Managed bytes allocated since the last compaction that make one worth its pause.</summary>
    private const long BurstBytes = 256 * MiB;
    /// <summary>A period allocating less than this is not loading anything.</summary>
    private const long QuietBytes = 32 * MiB;
    /// <summary>New free bytes in malloc that make a quiet-period trim worth its pause.</summary>
    private const long SlackBytes = 128 * MiB;
    private const int PeriodSeconds = 10;
    /// <summary>Managed growth since the last collection that collects mid-load, the bound on a load's garbage: a load
    /// stalls frames, so this is watched off the frame.</summary>
    private const long LoadGrowthBytes = 768 * MiB;
    /// <summary>Tier 1 in-play managed growth past <c>softFloor</c> that triggers a non-blocking background Gen2 GC. In
    /// background mode the bound of a load too: two short pauses rather than one long one, so it can come sooner.</summary>
    private const long SoftGrowthBytes = 256 * MiB;
    /// <summary>Tier 2 in-play hard ceiling past <c>hardFloor</c> that falls back to a blocking compaction.
    /// Matches <see cref="LoadGrowthBytes"/> so rapid post-load asset streaming gives Tier 1 non-blocking background
    /// Gen2 GC runway to finish before resorting to a stop-the-world compaction.</summary>
    private const long InPlayCeilingBytes = 768 * MiB;
    /// <summary>Minimum managed growth past <c>softFloor</c> before host memory pressure triggers a Tier 1 GC, and
    /// minimum managed growth paired with an RSS drop to classify swap-out pressure.</summary>
    private const long PressureGrowthBytes = 64 * MiB;
    /// <summary>Tighter Tier 2 hard ceiling used while host memory pressure is active.</summary>
    private const long PressureCeilingBytes = 640 * MiB;
    /// <summary>Linux <c>/proc/meminfo</c> <c>MemAvailable</c> below this counts as host memory pressure.</summary>
    private const long LowAvailableBytes = 1536 * MiB;
    /// <summary>Linux <c>/proc/pressure/memory</c> <c>some</c> stall delta (µs) per sample window that signals pressure.</summary>
    private const long PsiStallUs = 10_000;
    /// <summary>Process RSS drop from peak (while managed footprint grows and total held does not shrink) signalling swap-out.</summary>
    private const long RssShrinkBytes = 128 * MiB;
    /// <summary>New glibc free slack that triggers an off-frame trim during active play without pressure.</summary>
    private const long WatchSlackBytes = 256 * MiB;
    /// <summary>New glibc free slack that triggers an off-frame trim while host memory pressure is active.</summary>
    private const long PressureSlackBytes = 64 * MiB;
    private const int WatchMs = 250;
    /// <summary>Short poll interval while waiting for <see cref="Frame"/> to acknowledge <see cref="SettleState.RelaxLatency"/>
    /// so Tier 1 background Gen2 GC starts within one frame (~16-20 ms) instead of idling a full <see cref="WatchMs"/>.</summary>
    private const int SoftHandshakeMs = 20;
    private const int PressureSampleSeconds = 1;
    /// <summary>Max time to hold <see cref="SettleState.RelaxLatency"/> waiting for a background Gen2 GC to finish.</summary>
    private const int SoftTimeoutSeconds = 10;
    /// <summary>Minimum seconds between pressure-triggered Tier 1 background Gen2 collections.</summary>
    private const int SoftCooldownSeconds = 15;
    /// <summary>Minimum seconds between watcher-initiated glibc <c>malloc_trim</c> calls.</summary>
    private const int TrimCooldownSeconds = 15;

    /// <summary>What a period's end asks for.</summary>
    internal readonly record struct Verdict(bool Compact, bool Trim);

    /// <summary>What the watcher should do during active gameplay (<c>!CanCompact</c>).</summary>
    internal enum InPlayAction : byte
    {
        /// <summary>Managed heap growth is within bounds.</summary>
        None,
        /// <summary>Tier 1: run a non-blocking background Gen2 GC (off background mode, with latency relaxed to Interactive).</summary>
        SoftBgGc,
        /// <summary>Tier 2: managed growth exceeded the hard ceiling; run a blocking Gen2 + LOH compaction.</summary>
        HardCompact,
    }

    /// <summary>The moment a settle runs at. <see cref="Play"/> is no quiet moment (in play, or with
    /// <see cref="General.SettleQuiet"/> off); <see cref="Bound"/> is the growth bound taking a held one.</summary>
    internal enum At { Play, FocusLost, LoadScreen, Menu, Bound, Count }

    /// <summary>Host and process memory signals sampled for <see cref="HasMemoryPressure"/>.</summary>
    internal readonly record struct PressureSample(
        long MemAvailableBytes,
        long PsiSomeDeltaUs,
        long MemoryLoadBytes,
        long HighMemoryLoadThresholdBytes,
        long RssBytes,
        long RssPeakBytes,
        long ManagedFootprintBytes,
        long ManagedAtRssPeakBytes,
        long TotalHeldBytes,
        long TotalHeldAtRssPeakBytes);

    /// <summary>The books between periods: allocation totals at the last compaction and period end, malloc's free
    /// bytes at the last trim, the thread-safe handshake flags between <see cref="Frame"/> and <see cref="Watch"/>, the
    /// collection mode, and the settle held for a quiet moment.</summary>
    internal sealed class SettleState
    {
        public long Next, SettledAt, PeriodAt, TrimmedSlack;
        public Thread? Watcher;
        /// <summary>Whether a blocking collection may run now (the frame's word, for the watcher), a trim the watcher owes, off
        /// the render thread, and the load caches the frame owes letting go of after a collection of the watcher's.</summary>
        public volatile bool CanCompact = true, TrimPending, DropCachesPending;
        /// <summary>Set by <see cref="Watch"/> to ask <see cref="Frame"/> for temporary <see cref="GCLatencyMode.Interactive"/>.</summary>
        public volatile bool RelaxLatency;
        /// <summary>Set by <see cref="Frame"/> once <see cref="GCSettings.LatencyMode"/> is <see cref="GCLatencyMode.Interactive"/>.</summary>
        public volatile bool LatencyRelaxed = true;
        /// <summary>The latency the frame last put in force (<see cref="LatencyTarget"/>).</summary>
        public bool LatencyInit;
        public GCLatencyMode Latency = GCLatencyMode.Interactive;
        /// <summary>The knob value the frame last applied: 1 on, 0 off, -1 not yet.</summary>
        public int Asked = -1;
        /// <summary>The mode in force: 1 background, 0 v0.19.0's own. Background only when the runtime took the latency.</summary>
        public volatile int Mode;
        /// <summary>Set by the frame's settle in background mode and taken by the watcher, which runs the collection.</summary>
        public volatile bool SettleAsked;
        /// <summary>The settle held for a quiet moment (main thread only), whether one is held (for the
        /// watcher), and the moment the next asked settle runs at. Each hold's generation, and the
        /// generation of the hold the growth bound's last collection took, so a collection outliving its hold takes no other.</summary>
        public Verdict Held;
        public volatile bool Holding;
        public volatile int HoldGen, BoundGen;
        public volatile int AskedAt;
        /// <summary>The collection that took a held settle compacted, so no compaction is owed for it.</summary>
        public volatile bool BoundCompacted;
        /// <summary>Settles run so far, by the moment they ran at (<see cref="At"/>).</summary>
        public readonly int[] Ran = new int[(int)At.Count];
        /// <summary>Background mode: a collection that ran beside the game owes the compaction, which runs at the next frame
        /// the game is held (<see cref="CanCompact"/>). Main thread only.</summary>
        public bool CompactOwed;
        /// <summary>A collection asked for here is running, or ended since the frame last looked.</summary>
        public volatile bool Collecting;
        public int Collected;
    }

    private static readonly SettleState _state = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct MallInfo2 { public nuint Arena, Ordblks, Smblks, Hblks, Hblkhd, Usmblks, Fsmblks, Uordblks, Fordblks, Keepcost; }
    [DllImport("libc.so.6", EntryPoint = "mallinfo2")] private static extern MallInfo2 MallInfo();
    [DllImport("libc.so.6", EntryPoint = "malloc_trim")] private static extern int MallocTrim(nuint pad);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit;
        public ulong TotalVirtual, AvailableVirtual, Extended;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>malloc's own figures: bytes in use, bytes it holds, and free bytes among them; zeros off glibc.</summary>
    internal static void Malloc(out long used, out long held, out long free)
    {
        used = held = free = 0;
        if (!OperatingSystem.IsLinux()) return;
        MallInfo2 m = MallInfo();
        used = (long)(m.Uordblks + m.Hblkhd);
        held = (long)(m.Arena + m.Hblkhd);
        free = (long)m.Fordblks;
    }

    /// <summary>One period's end: <paramref name="allocated"/> is the managed total so far, <paramref name="slack"/> the
    /// free bytes malloc holds. Nothing runs while the period is still allocating, so a load is not interrupted.</summary>
    internal static Verdict Step(SettleState s, long allocated, long slack)
    {
        long period = allocated - s.PeriodAt;
        s.PeriodAt = allocated;
        s.TrimmedSlack = Math.Min(s.TrimmedSlack, slack);
        if (period >= QuietBytes) return default;
        bool compact = allocated - s.SettledAt >= BurstBytes;
        bool trim = compact || slack - s.TrimmedSlack >= SlackBytes;
        if (compact) s.SettledAt = allocated;
        if (trim) s.TrimmedSlack = slack;
        return new Verdict(compact, trim);
    }

    /// <summary>Pure: desired GC latency mode for <see cref="Frame"/> — Interactive when compaction is allowed or
    /// the watcher requested a background Gen2 window, SustainedLowLatency during steady active play.</summary>
    internal static GCLatencyMode LatencyTarget(bool canCompact, bool relaxLatency)
        => (canCompact || relaxLatency) ? GCLatencyMode.Interactive : GCLatencyMode.SustainedLowLatency;

    /// <summary>The per-present check, from the main thread: a few field compares and a timestamp compare until a period
    /// ends. <paramref name="dropCaches"/> lets go of what a load kept for itself, just before a collection;
    /// <paramref name="canCompact"/> false (active gameplay) holds latency at SustainedLowLatency, and a blocking
    /// collection waits for a hold or a menu (<see cref="General.SettleQuiet"/> on: for any quiet moment).</summary>
    internal static void Frame(long now, ExtenderLog? log, Action dropCaches, bool canCompact = true)
    {
        SettleState s = _state;
        s.CanCompact = canCompact;
        if (s.Watcher == null) { s.Watcher = new Thread(() => Watch(log)) { IsBackground = true, Name = "cx-memwatch" }; s.Watcher.Start(); }
        int asked = General.BgGc.V ? 1 : 0;
        if (s.Asked != asked) Apply(s, asked == 1, log);
        Latency(s, canCompact);
        if (s.DropCachesPending)
        {
            s.DropCachesPending = false;
            dropCaches();
        }
        bool quiet = General.SettleQuiet.V, holds = HoldRule(quiet, s.Mode == 1);
        // P57 (DESIGN_hitch F3): a held settle runs at the first quiet moment, or goes with the growth bound's collection
        if (s.Holding && Unhold(s, holds, MomentNow(quiet, canCompact), out Verdict held) is At at)
        {
            if (at != At.Bound) Settle(s, held, at, log, dropCaches);
            else
            {
                s.Ran[(int)At.Bound]++;
                dropCaches();   // the bound's collection took the garbage; what the caches held goes with the next one
                if (held.Trim) s.TrimPending = true;
                // a collection beside the game did not compact: that is owed to the next hold
                if (s.Mode == 1 && !s.BoundCompacted) s.CompactOwed = true;
                log?.Info("MemorySettle: the held settle went with the growth bound's collection, in play" + Tally(s));
            }
        }
        if (OwedRuns(s.Mode == 1, s.CompactOwed, canCompact, s.Holding)) CompactOwedNow(s, MomentNow(quiet, canCompact), log, dropCaches);
        if (now < s.Next) return;
        s.Next = now + PeriodSeconds * Stopwatch.Frequency;
        Malloc(out _, out _, out long slack);
        Verdict v = Step(s, GC.GetTotalAllocatedBytes(), slack);
        if (!v.Compact && !v.Trim) return;
        At moment = MomentNow(quiet, canCompact);
        if (Holds(holds, v, moment))
        {
            Hold(s, v);
            return;
        }
        Settle(s, v, moment, log, dropCaches);
    }

    /// <summary>The latency of this frame (<see cref="LatencyTarget"/>), whatever the collection mode: a set only when it
    /// changes. The main thread alone writes <see cref="GCSettings.LatencyMode"/>; <see cref="Watch"/> asks through
    /// <see cref="SettleState.RelaxLatency"/> and waits for <see cref="SettleState.LatencyRelaxed"/>.</summary>
    private static void Latency(SettleState s, bool canCompact)
    {
        GCLatencyMode want = LatencyTarget(canCompact, s.RelaxLatency);
        if (!s.LatencyInit || s.Latency != want)
        {
            s.LatencyInit = true;
            try
            {
                if (GCSettings.LatencyMode != want) GCSettings.LatencyMode = want;
                s.Latency = GCSettings.LatencyMode;
            }
            catch (Exception) { s.Latency = want; }
        }
        s.LatencyRelaxed = s.Latency == GCLatencyMode.Interactive;
    }

    /// <summary>The frame holds <paramref name="v"/> for a quiet moment, under a new hold generation: a growth-bound
    /// collection that started before it cannot take it. Main thread.</summary>
    internal static void Hold(SettleState s, Verdict v)
    {
        s.Held = new Verdict(true, v.Trim || s.Held.Trim);
        s.HoldGen++;
        s.Holding = true;
    }

    /// <summary>The frame's look at a held settle: where it goes this frame (<see cref="Release"/>), the bound counting
    /// only when its collection took this very hold; the hold cleared when it goes, null while it stays. Main thread.</summary>
    internal static At? Unhold(SettleState s, bool knob, At moment, out Verdict held)
    {
        held = s.Held;
        if (!s.Holding || Release(knob, s.BoundGen == s.HoldGen, moment) is not At at) return null;
        s.Held = default;
        s.Holding = false;
        return at;
    }

    /// <summary>The watcher's collection starts: the generation of the hold it may take with it, 0 for none (a settle's
    /// own collection takes none).</summary>
    internal static int BoundStarts(SettleState s, bool settle)
    {
        int gen = s.HoldGen;
        return !settle && s.Holding ? gen : 0;
    }

    /// <summary>The watcher's collection ended, <paramref name="compacted"/> or beside the game: the hold of generation
    /// <paramref name="gen"/> went with it (0: none). A hold the frame let go meanwhile, or one held after it started, has
    /// another generation and is not taken.</summary>
    internal static void BoundEnds(SettleState s, int gen, bool compacted)
    {
        if (gen == 0) return;
        s.BoundCompacted = compacted;
        s.BoundGen = gen;
    }

    /// <summary>The settle itself, at <paramref name="at"/>: in background mode in play the watcher runs the collection
    /// beside the game and logs what it cost, owing the compaction to the next hold; held, or in blocking mode, the
    /// compaction runs here. A trim goes to the watcher, off the render thread; a trim alone has no moment.</summary>
    private static void Settle(SettleState s, Verdict v, At at, ExtenderLog? log, Action dropCaches)
    {
        if (v.Trim) s.TrimPending = true;
        if (!v.Compact) return;
        s.Ran[(int)at]++;
        dropCaches();
        // background mode keeps its collection beside the game in play, and where the game is held (the bake's
        // loading-screen hold, or no module: canCompact) compacts as upstream does
        if (!SettleCompacts(s.Mode == 1, s.CanCompact))
        {
            s.CompactOwed = true;
            s.AskedAt = (int)at;
            s.SettleAsked = true;   // the watcher runs it beside the game and logs what it cost
            return;
        }
        s.CompactOwed = false;
        long t0 = Stopwatch.GetTimestamp(), before = Environment.WorkingSet;
        CompactHere(s);
        log?.Info($"MemorySettle: compacted at {Name(at)}, rss {before / MiB} -> {Environment.WorkingSet / MiB} MiB in {(Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency} ms"
                  + Tally(s));
    }

    /// <summary>Pure: whether a settle's collection compacts on the frame: always in blocking mode, and in background mode
    /// only where the game is held (<see cref="SettleState.CanCompact"/>); otherwise it runs beside the game and owes the compaction.</summary>
    internal static bool SettleCompacts(bool background, bool canCompact) => !background || canCompact;

    /// <summary>Pure: whether an owed compaction runs this frame: background mode, the game held, and no settle held for a
    /// quiet moment (that one compacts as it goes).</summary>
    internal static bool OwedRuns(bool background, bool owed, bool canCompact, bool holding) => background && owed && canCompact && !holding;

    /// <summary>Background mode, the game held: the compaction a collection beside the game owed (the load's caches dropped
    /// first, a trim queued after). Main thread.</summary>
    private static void CompactOwedNow(SettleState s, At at, ExtenderLog? log, Action dropCaches)
    {
        s.CompactOwed = false;
        long t0 = Stopwatch.GetTimestamp(), before = Environment.WorkingSet;
        dropCaches();
        CompactHere(s);
        s.TrimPending = true;
        log?.Info($"MemorySettle: compacted at {Name(at)} (owed since a collection beside the game), rss {before / MiB} -> "
                  + $"{Environment.WorkingSet / MiB} MiB in {(Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency} ms" + Tally(s));
    }

    /// <summary>The compaction on the calling thread, marked for <see cref="TakeCollected"/>.</summary>
    private static void CompactHere(SettleState s)
    {
        s.Collecting = true;
        Compact();
        Ended(s);
    }

    /// <summary>A collection asked for here ended: the frame that looks next carries it.</summary>
    private static void Ended(SettleState s)
    {
        s.Collecting = false;
        Volatile.Write(ref s.Collected, 1);
    }

    /// <summary>The settle line's word for a moment.</summary>
    private static string Name(At at) => at switch
    {
        At.FocusLost => "focus-lost", At.LoadScreen => "loadscreen", At.Menu => "menu", At.Bound => "bound", _ => "play",
    };

    /// <summary>The settles run so far, by moment: in play the bound count stays 0 on a normal session.</summary>
    private static string Tally(SettleState s)
        => $" (settles at focus-lost {s.Ran[(int)At.FocusLost]}, loadscreen {s.Ran[(int)At.LoadScreen]}, menu {s.Ran[(int)At.Menu]}, "
           + $"bound {s.Ran[(int)At.Bound]}, play {s.Ran[(int)At.Play]})";

    /// <summary>Pure: the moment it is. The window having lost the focus first, then the engine's loading screen, then a
    /// menu (no module, or the in-game Options panel); otherwise play.</summary>
    internal static At MomentOf(bool focusLost, bool loadScreen, bool inModule, bool options)
        => focusLost ? At.FocusLost : loadScreen ? At.LoadScreen : !inModule || options ? At.Menu : At.Play;

    /// <summary>Pure: the moment as the hold sees it. With <see cref="General.SettleQuiet"/> on, every quiet moment, the
    /// bake's loading-screen hold (<paramref name="canCompact"/> in a module) a loading screen; off, upstream's own:
    /// <paramref name="canCompact"/> alone, a loading screen in a module and a menu outside one.</summary>
    internal static At MomentFor(bool quiet, bool canCompact, bool focusLost, bool loadScreen, bool inModule, bool options)
        => quiet ? MomentOf(focusLost, loadScreen || canCompact && inModule, inModule, options)
                 : canCompact ? (inModule ? At.LoadScreen : At.Menu) : At.Play;

    private static At MomentNow(bool quiet, bool canCompact)
        => MomentFor(quiet, canCompact, FrameZones.FocusLost, CX.Ui.LoadScreen.PanelUp, GameGate.InModule, GameGate.OptionsOpen);

    /// <summary>Pure: whether a collection asked in play waits at all. With <see cref="General.SettleQuiet"/> on, always; off,
    /// a blocking one still does (upstream keeps its compaction for a hold or menu), a background one runs at once.</summary>
    internal static bool HoldRule(bool quiet, bool background) => quiet || !background;

    /// <summary>Pure: whether the frame holds the settle a period asked for: with the knob on, a collection (a trim alone
    /// runs), in play.</summary>
    internal static bool Holds(bool knob, Verdict v, At moment) => knob && v.Compact && moment == At.Play;

    /// <summary>Pure: where a held settle goes this frame: with the growth bound's collection when that ran, at a quiet
    /// moment when there is one, at once when the knob went off; null while it stays held.</summary>
    internal static At? Release(bool knob, bool boundTook, At moment)
        => boundTook ? At.Bound : moment != At.Play ? moment : !knob ? At.Play : null;

    /// <summary>Whether a collection asked for here is running or ended since the last call, for the
    /// spike ledger's settle flag. Called once a frame, by the frame boundary.</summary>
    internal static bool TakeCollected() => _state.Collecting | Interlocked.Exchange(ref _state.Collected, 0) != 0;

    /// <summary>Take the mode the knob asks for. Background only where the runtime can run a gen2 beside the game, which
    /// SustainedLowLatency taking shows (a build without concurrent GC refuses it); off, v0.19.0's own two tiers. The
    /// frame's <see cref="Latency"/> then puts its own latency back.</summary>
    private static void Apply(SettleState s, bool on, ExtenderLog? log)
    {
        s.Asked = on ? 1 : 0;
        GCLatencyMode took = GCSettings.LatencyMode;
        if (on)
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            took = GCSettings.LatencyMode;
        }
        s.Mode = on && took == GCLatencyMode.SustainedLowLatency ? 1 : 0;
        s.LatencyInit = false;
        log?.Info($"MemorySettle: {(s.Mode == 1 ? "background collections in play, compaction where the game is held" : "a background collection first, a blocking one at the ceiling")}, "
                  + $"GC latency {took}" + (on && s.Mode == 0 ? " (background asked for, but this build has no concurrent GC)" : ""));
    }

    private static void Compact()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>Pure: the managed heap has grown far enough past <paramref name="floor"/> to collect mid-load.</summary>
    internal static bool LoadDue(long floor, long now) => now - floor >= LoadGrowthBytes;

    /// <summary>Pure: updated Tier 2 hard-ceiling baseline after a Tier 1 soft background Gen2 attempt.
    /// When the background Gen2 GC actually completed (<paramref name="softFinished"/>), <paramref name="after"/>
    /// reflects the true surviving live working set (e.g. newly loaded area models/meshes), so advancing
    /// <paramref name="hardFloor"/> prevents a spurious blocking compaction freeze 250 ms later; when it timed out,
    /// <paramref name="hardFloor"/> stays pinned so Tier 2 compaction remains the backstop.</summary>
    internal static long NextHardFloor(long hardFloor, long after, bool softFinished)
        => softFinished ? after : Math.Min(hardFloor, after);

    /// <summary>Pure: classifies in-play managed growth and host memory pressure into no action, a Tier 1
    /// non-blocking background Gen2 GC, or a Tier 2 hard-ceiling compaction.</summary>
    internal static InPlayAction InPlayVerdict(
        long softFloor, long hardFloor, long now,
        bool pressure, bool softInFlight, bool softOnCooldown)
    {
        long hardLimit = pressure ? PressureCeilingBytes : InPlayCeilingBytes;
        if (now - hardFloor >= hardLimit) return InPlayAction.HardCompact;
        if (softInFlight) return InPlayAction.None;
        long softGrowth = now - softFloor;
        if (softGrowth >= SoftGrowthBytes) return InPlayAction.SoftBgGc;
        if (pressure && !softOnCooldown && softGrowth >= PressureGrowthBytes) return InPlayAction.SoftBgGc;
        return InPlayAction.None;
    }

    /// <summary>Pure: background mode's verdict (<see cref="General.BgGc"/>): <see cref="InPlayVerdict"/>, but a game in play is
    /// never stopped for the ceiling alone. It takes the soft rules instead, and a blocking compaction only where the game
    /// is held (<paramref name="canCompact"/>) or the PC is running out of memory (<paramref name="pressure"/>).</summary>
    internal static InPlayAction BackgroundVerdict(
        long softFloor, long hardFloor, long now, bool canCompact,
        bool pressure, bool softInFlight, bool softOnCooldown)
        => InPlayVerdict(softFloor, canCompact || pressure ? hardFloor : now, now, pressure, softInFlight, softOnCooldown);

    /// <summary>Pure: evaluates whether host or process telemetry indicates active memory pressure or swap-out.</summary>
    internal static bool HasMemoryPressure(in PressureSample p, out string reason)
    {
        if (p.MemAvailableBytes >= 0 && p.MemAvailableBytes < LowAvailableBytes)
        {
            reason = $"avail {p.MemAvailableBytes / MiB} MiB";
            return true;
        }
        if (p.PsiSomeDeltaUs >= PsiStallUs)
        {
            reason = $"psi mem {p.PsiSomeDeltaUs / 1000} ms";
            return true;
        }
        if (p.HighMemoryLoadThresholdBytes > 0 && p.MemoryLoadBytes >= p.HighMemoryLoadThresholdBytes)
        {
            reason = $"memload {p.MemoryLoadBytes / MiB}/{p.HighMemoryLoadThresholdBytes / MiB} MiB";
            return true;
        }
        if (p.RssBytes > 0 && p.RssPeakBytes > 0
            && p.RssPeakBytes - p.RssBytes >= RssShrinkBytes
            && p.ManagedFootprintBytes - p.ManagedAtRssPeakBytes >= PressureGrowthBytes
            && p.TotalHeldBytes >= p.TotalHeldAtRssPeakBytes)
        {
            reason = $"rss -{(p.RssPeakBytes - p.RssBytes) / MiB} MiB";
            return true;
        }
        reason = "";
        return false;
    }

    /// <summary>Pure: glibc malloc free slack has grown enough past <paramref name="trimmedSlack"/> to trim off-frame.</summary>
    internal static bool WatchTrimDue(long trimmedSlack, long slack, bool pressure, bool onCooldown)
    {
        if (onCooldown) return false;
        long threshold = pressure ? PressureSlackBytes : WatchSlackBytes;
        return slack - trimmedSlack >= threshold;
    }

    /// <summary>Pure: parses <c>MemAvailable</c> in bytes from <c>/proc/meminfo</c> text, or -1 if absent.</summary>
    internal static long ParseMemAvailableBytes(ReadOnlySpan<char> text)
    {
        const string Prefix = "MemAvailable:";
        while (!text.IsEmpty)
        {
            int nl = text.IndexOf('\n');
            ReadOnlySpan<char> line = nl < 0 ? text : text[..nl];
            text = nl < 0 ? ReadOnlySpan<char>.Empty : text[(nl + 1)..];
            if (!line.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            ReadOnlySpan<char> rest = line[Prefix.Length..].Trim();
            int sp = rest.IndexOf(' ');
            if (sp >= 0) rest = rest[..sp];
            return long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out long kib) && kib >= 0
                ? kib * 1024L
                : -1L;
        }
        return -1L;
    }

    /// <summary>Pure: parses cumulative <c>some ... total=</c> microseconds from <c>/proc/pressure/memory</c>, or -1 if absent.</summary>
    internal static long ParsePsiSomeTotalUs(ReadOnlySpan<char> text)
    {
        const string Some = "some ";
        const string Total = "total=";
        while (!text.IsEmpty)
        {
            int nl = text.IndexOf('\n');
            ReadOnlySpan<char> line = nl < 0 ? text : text[..nl];
            text = nl < 0 ? ReadOnlySpan<char>.Empty : text[(nl + 1)..];
            if (!line.StartsWith(Some, StringComparison.Ordinal)) continue;
            int k = line.IndexOf(Total, StringComparison.Ordinal);
            if (k < 0) return -1L;
            ReadOnlySpan<char> rest = line[(k + Total.Length)..].Trim();
            int sp = rest.IndexOf(' ');
            if (sp >= 0) rest = rest[..sp];
            return long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0
                ? us
                : -1L;
        }
        return -1L;
    }

    private static long ReadMemAvailableBytes()
    {
        if (OperatingSystem.IsWindows())
        {
            MemoryStatus status = new() { Size = (uint)Unsafe.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref status) == 0) return -1L;
            return (long)Math.Min(Math.Min(status.AvailablePhysical, status.AvailableCommit), (ulong)long.MaxValue);
        }
        if (!OperatingSystem.IsLinux()) return -1L;
        try
        {
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal)) continue;
                return ParseMemAvailableBytes(line);
            }
        }
        catch { }
        return -1L;
    }

    private static long ReadPsiSomeTotalUs()
    {
        if (!OperatingSystem.IsLinux()) return -1L;
        try { return ParsePsiSomeTotalUs(File.ReadAllText("/proc/pressure/memory")); }
        catch { return -1L; }
    }

    private static void RunMallocTrim(
        ExtenderLog? log, string why,
        ref long trimmedSlack, ref long lastTrimTick, long tickNow, out long postRss)
    {
        postRss = -1;
        if (!OperatingSystem.IsLinux()) return;
        long t0 = Stopwatch.GetTimestamp(), before = Environment.WorkingSet;
        MallocTrim(0);
        postRss = Environment.WorkingSet;
        Malloc(out _, out _, out long slackAfter);
        trimmedSlack = slackAfter;
        lastTrimTick = tickNow;
        log?.Info($"MemorySettle: trimmed ({why}), rss {before / MiB} -> {postRss / MiB} MiB in {(Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency} ms");
    }

    private static void ResetRssPeak(
        long rss, ref long rssPeak, ref long managedAtRssPeak, ref long totalHeldAtRssPeak)
    {
        long managed = Math.Max(GC.GetTotalMemory(false), GC.GetGCMemoryInfo().TotalCommittedBytes);
        Malloc(out _, out long mallocHeld, out _);
        rssPeak = rss;
        managedAtRssPeak = managed;
        totalHeldAtRssPeak = managed + mallocHeld;
    }

    /// <summary>Off-thread watcher: glibc trims, mid-load collections, a settle's collection in background mode, and the
    /// two-tier in-play defense (Tier 1 non-blocking background Gen2 GC; Tier 2 blocking compaction at the hard ceiling,
    /// which background mode keeps for a held game and for memory pressure) so gameplay never accumulates multi-gigabyte
    /// managed bloat into an OS swap storm.</summary>
    private static void Watch(ExtenderLog? log)
    {
        Affinity.ClearThis();
        SettleState s = _state;
        long freq = Stopwatch.Frequency;
        long hardFloor = GC.GetTotalMemory(false);
        long softFloor = hardFloor;
        long rssPeak = 0, managedAtRssPeak = 0, totalHeldAtRssPeak = 0;
        ResetRssPeak(Environment.WorkingSet, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
        Malloc(out _, out _, out long watchTrimmedSlack);

        bool wasCan = true;
        long lastSampleTick = 0, lastTrimTick = 0, prevPsiUs = -1;
        bool hasPressure = false;
        string pressureReason = "";

        bool softActive = false, softRequested = false, softSettle = false;
        long softStartTick = 0, softBeforeBytes = 0, softBgIdx = 0, softFullIdx = 0, lastSoftDoneTick = 0;
        int softTook = 0;
        TimeSpan softPaused = default;
        string softReason = "";

        for (;;)
        {
            int sleepMs = softActive && !softRequested ? SoftHandshakeMs : WatchMs;
            BlockingWait.Sleep(sleepMs, "between looks at the managed heap's growth");
            long tickNow = Stopwatch.GetTimestamp();
            if (s.TrimPending)
            {
                s.TrimPending = false;
                RunMallocTrim(log, "queued", ref watchTrimmedSlack, ref lastTrimTick, tickNow, out long postRss);
                if (postRss > 0) ResetRssPeak(postRss, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
            }

            long now = GC.GetTotalMemory(false);
            bool can = s.CanCompact, bg = s.Mode == 1;
            if (can && !bg)
            {
                if (softActive)
                {
                    softActive = false;
                    softRequested = false;
                    s.RelaxLatency = false;
                    Ended(s);
                }
                wasCan = true;
                hasPressure = false;
                prevPsiUs = -1;
                if (!LoadDue(hardFloor, now))
                {
                    hardFloor = Math.Min(hardFloor, now);
                    softFloor = Math.Min(softFloor, now);
                    continue;
                }
                int took = BoundStarts(s, settle: false);
                long t0 = Stopwatch.GetTimestamp();
                CompactHere(s);
                BoundEnds(s, took, compacted: true);
                long after = GC.GetTotalMemory(false);
                hardFloor = softFloor = after;
                s.DropCachesPending = true;
                ResetRssPeak(Environment.WorkingSet, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
                log?.Info($"MemorySettle: mid-load collection{Took(took)}, managed {now / MiB} -> {after / MiB} MiB in {(Stopwatch.GetTimestamp() - t0) * 1000 / freq} ms");
                continue;
            }

            if (wasCan != can)
            {
                wasCan = can;
                hasPressure = false;
                prevPsiUs = -1;
                lastSampleTick = 0;
                ResetRssPeak(Environment.WorkingSet, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
            }

            if (lastSampleTick == 0 || tickNow - lastSampleTick >= PressureSampleSeconds * freq)
            {
                lastSampleTick = tickNow;
                GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
                long managedFootprint = Math.Max(now, gcInfo.TotalCommittedBytes);
                long rss = Environment.WorkingSet;
                Malloc(out _, out long mallocHeld, out long mallocFree);
                long totalHeld = managedFootprint + mallocHeld;
                if (rss >= rssPeak || totalHeld < totalHeldAtRssPeak)
                {
                    rssPeak = rss;
                    managedAtRssPeak = managedFootprint;
                    totalHeldAtRssPeak = totalHeld;
                }

                long memAvail = ReadMemAvailableBytes();
                long curPsiUs = ReadPsiSomeTotalUs();
                long psiDeltaUs = 0;
                if (curPsiUs >= 0)
                {
                    if (prevPsiUs >= 0) psiDeltaUs = Math.Max(0, curPsiUs - prevPsiUs);
                    prevPsiUs = curPsiUs;
                }

                var sample = new PressureSample(
                    memAvail, psiDeltaUs, gcInfo.MemoryLoadBytes, gcInfo.HighMemoryLoadThresholdBytes,
                    rss, rssPeak, managedFootprint, managedAtRssPeak, totalHeld, totalHeldAtRssPeak);
                hasPressure = HasMemoryPressure(in sample, out pressureReason);

                watchTrimmedSlack = Math.Min(watchTrimmedSlack, mallocFree);
                bool trimOnCooldown = lastTrimTick != 0 && tickNow - lastTrimTick < TrimCooldownSeconds * freq;
                if (OperatingSystem.IsLinux() && WatchTrimDue(watchTrimmedSlack, mallocFree, hasPressure, trimOnCooldown))
                {
                    RunMallocTrim(log, hasPressure ? $"pressure: {pressureReason}" : "slack",
                        ref watchTrimmedSlack, ref lastTrimTick, tickNow, out long postRss);
                    if (postRss > 0) ResetRssPeak(postRss, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
                }
            }

            if (softActive)
            {
                // GCMemoryInfo.Index for Background/FullBlocking advances when the collection completes (unlike
                // GC.CollectionCount(2), which increments at collection start).
                long curBgIdx = GC.GetGCMemoryInfo(GCKind.Background).Index;
                long curFullIdx = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
                bool finished = curBgIdx != softBgIdx || curFullIdx != softFullIdx;
                // background mode asks under the latency in force (play's own SustainedLowLatency lets a background gen2
                // run and keeps the runtime from choosing a blocking one); off, once the frame has relaxed it
                if (!finished && !softRequested && (bg || s.LatencyRelaxed))
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
                    softRequested = true;
                    curBgIdx = GC.GetGCMemoryInfo(GCKind.Background).Index;
                    curFullIdx = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
                    finished = curBgIdx != softBgIdx || curFullIdx != softFullIdx;
                }

                bool timedOut = tickNow - softStartTick >= SoftTimeoutSeconds * freq;
                if (finished || timedOut)
                {
                    s.RelaxLatency = false;
                    softActive = false;
                    softRequested = false;
                    lastSoftDoneTick = tickNow;
                    long after = GC.GetTotalMemory(false);
                    softFloor = after;
                    hardFloor = NextHardFloor(hardFloor, after, finished);
                    if (finished) s.DropCachesPending = true;
                    ResetRssPeak(Environment.WorkingSet, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
                    Ended(s);
                    if (finished) BoundEnds(s, softTook, compacted: false);
                    long elapsedMs = (tickNow - softStartTick) * 1000 / freq;
                    double paused = (GC.GetTotalPauseDuration() - softPaused).TotalMilliseconds;
                    string how = !finished ? ", timeout" : curBgIdx == softBgIdx ? ", blocking" : "";
                    log?.Info($"MemorySettle: soft bg-gc ({softReason}{how}{Took(softTook)}), managed {softBeforeBytes / MiB} -> {after / MiB} MiB in {elapsedMs} ms, the game paused {paused:F1} ms"
                              + (softSettle ? Tally(s) : ""));
                    now = after;
                }
            }

            bool softOnCooldown = lastSoftDoneTick != 0 && tickNow - lastSoftDoneTick < SoftCooldownSeconds * freq;
            // the frame that found the game held ran the compaction an asked settle owes, so there is nothing left to ask for
            if (can) s.SettleAsked = false;
            bool settle = bg && !softActive && s.SettleAsked;
            InPlayAction action = bg
                ? BackgroundVerdict(softFloor, hardFloor, now, can, hasPressure, softActive, softOnCooldown)
                : InPlayVerdict(softFloor, hardFloor, now, hasPressure, softActive, softOnCooldown);
            if (settle && action == InPlayAction.None) action = InPlayAction.SoftBgGc;
            if (action == InPlayAction.HardCompact)
            {
                s.RelaxLatency = false;
                softActive = false;
                softRequested = false;
                int took = BoundStarts(s, settle);
                s.SettleAsked = false;
                long t0 = Stopwatch.GetTimestamp();
                CompactHere(s);
                BoundEnds(s, took, compacted: true);
                long after = GC.GetTotalMemory(false);
                hardFloor = softFloor = after;
                s.DropCachesPending = true;
                long doneTick = Stopwatch.GetTimestamp();
                lastSoftDoneTick = doneTick;
                if (OperatingSystem.IsLinux())
                    RunMallocTrim(log, "ceiling", ref watchTrimmedSlack, ref lastTrimTick, doneTick, out _);
                ResetRssPeak(Environment.WorkingSet, ref rssPeak, ref managedAtRssPeak, ref totalHeldAtRssPeak);
                log?.Info($"MemorySettle: {(can ? "mid-load" : "ceiling")} collection{Took(took)}{(hasPressure ? $" ({pressureReason})" : "")}, managed {now / MiB} -> {after / MiB} MiB in {(doneTick - t0) * 1000 / freq} ms");
            }
            else if (action == InPlayAction.SoftBgGc)
            {
                softActive = true;
                softRequested = false;
                softStartTick = tickNow;
                softBeforeBytes = now;
                softBgIdx = GC.GetGCMemoryInfo(GCKind.Background).Index;
                softFullIdx = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
                softPaused = GC.GetTotalPauseDuration();
                softSettle = settle;
                // P57 (DESIGN_hitch F3): the bound collecting while a settle is held takes that settle's garbage with it, and
                // that hold alone, by its generation; off background mode the held compaction stays the frame's to run
                softTook = bg ? BoundStarts(s, settle) : 0;
                softReason = settle ? "settle at " + Name((At)s.AskedAt)
                    : now - softFloor >= SoftGrowthBytes ? $"growth +{(now - softFloor) / MiB} MiB"
                    : $"pressure: {pressureReason}, +{(now - softFloor) / MiB} MiB";
                s.SettleAsked = false;
                s.Collecting = true;
                if (!bg) s.RelaxLatency = true;
            }
            else if (!softActive)
            {
                hardFloor = Math.Min(hardFloor, now);
                softFloor = Math.Min(softFloor, now);
            }
            else
            {
                hardFloor = Math.Min(hardFloor, now);
            }
        }
    }

    /// <summary>The collection line's word for a held settle it takes with it.</summary>
    private static string Took(int gen) => gen != 0 ? ", a settle held" : "";

    /// <summary>Off-device: period settle, mid-load growth, two-tier in-play verdicts, pressure detection, trim
    /// thresholds, latency target, and Linux <c>/proc</c> parsers. Oracle: hand-written MiB/µs totals.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "MemorySettle.SelfCheck");
        var s = new SettleState();
        Verdict At(long allocated, long slack) => Step(s, allocated * MiB, slack * MiB);
        check.Expect(At(2000, 0) == default, "a period still loading was interrupted");
        check.Expect(At(2003, 0) == new Verdict(true, true), "a load that went quiet was not settled");
        check.Expect(At(2006, 0) == default, "an idle period settled again");
        check.Expect(At(2009, 300) == new Verdict(false, true), "native memory freed with no managed load was not trimmed");
        check.Expect(At(2012, 300) == default, "free bytes mallinfo still counts after a trim trimmed again");
        check.Expect(At(2015, 100) == default, "malloc reusing its free bytes asked for a trim");
        check.Expect(At(2018, 240) == new Verdict(false, true), "free bytes returning after reuse were not trimmed");
        check.Expect(!LoadDue(1000 * MiB, 1767 * MiB), "767 MiB of growth collected mid-load");
        check.Expect(LoadDue(1000 * MiB, 1768 * MiB), "768 MiB of growth did not collect mid-load");
        check.Expect(!LoadDue(1000 * MiB, 900 * MiB), "a shrinking heap collected mid-load");

        // LatencyTarget: Frame stays SustainedLowLatency during play unless Watch asked for a soft-GC window.
        check.Expect(LatencyTarget(canCompact: true, relaxLatency: false) == GCLatencyMode.Interactive, "menu/hold should use Interactive");
        check.Expect(LatencyTarget(canCompact: false, relaxLatency: false) == GCLatencyMode.SustainedLowLatency, "active play should use SustainedLowLatency");
        check.Expect(LatencyTarget(canCompact: false, relaxLatency: true) == GCLatencyMode.Interactive, "active play with RelaxLatency should use Interactive");
        check.Expect(LatencyTarget(canCompact: true, relaxLatency: true) == GCLatencyMode.Interactive, "menu/hold with RelaxLatency should use Interactive");

        // InPlayVerdict: Tier 1 soft background GC, pressure early trigger, and Tier 2 hard ceiling fallback.
        long f = 2000 * MiB;
        check.Expect(InPlayVerdict(f, f, f + 255 * MiB, pressure: false, softInFlight: false, softOnCooldown: false) == InPlayAction.None,
            "255 MiB growth without pressure triggered soft GC early");
        check.Expect(InPlayVerdict(f, f, f + 256 * MiB, pressure: false, softInFlight: false, softOnCooldown: false) == InPlayAction.SoftBgGc,
            "256 MiB growth did not trigger Tier 1 soft background GC");
        check.Expect(InPlayVerdict(f, f, f + 300 * MiB, pressure: false, softInFlight: true, softOnCooldown: false) == InPlayAction.None,
            "in-flight soft GC triggered a duplicate soft GC");
        check.Expect(InPlayVerdict(f + 300 * MiB, f, f + 767 * MiB, pressure: false, softInFlight: false, softOnCooldown: false) == InPlayAction.SoftBgGc,
            "767 MiB growth past hardFloor should prefer soft bg-gc before hard ceiling");
        check.Expect(InPlayVerdict(f + 768 * MiB, f, f + 768 * MiB, pressure: false, softInFlight: true, softOnCooldown: true) == InPlayAction.HardCompact,
            "768 MiB growth past hardFloor did not trigger Tier 2 hard compact (even with soft GC in flight)");
        check.Expect(InPlayVerdict(f, f, f - 100 * MiB, pressure: true, softInFlight: false, softOnCooldown: false) == InPlayAction.None,
            "a shrinking heap triggered an in-play GC");

        // Under host memory pressure: soft trigger lowers to 64 MiB (with cooldown) and hard ceiling tightens to 640 MiB.
        check.Expect(InPlayVerdict(f, f, f + 63 * MiB, pressure: true, softInFlight: false, softOnCooldown: false) == InPlayAction.None,
            "63 MiB growth under pressure triggered soft GC below minimum growth");
        check.Expect(InPlayVerdict(f, f, f + 64 * MiB, pressure: true, softInFlight: false, softOnCooldown: false) == InPlayAction.SoftBgGc,
            "64 MiB growth under pressure did not trigger Tier 1 soft background GC");
        check.Expect(InPlayVerdict(f, f, f + 64 * MiB, pressure: true, softInFlight: false, softOnCooldown: true) == InPlayAction.None,
            "pressure soft GC ignored cooldown");
        check.Expect(InPlayVerdict(f, f, f + 256 * MiB, pressure: true, softInFlight: false, softOnCooldown: true) == InPlayAction.SoftBgGc,
            "256 MiB soft growth did not override pressure cooldown");
        check.Expect(InPlayVerdict(f + 600 * MiB, f, f + 639 * MiB, pressure: true, softInFlight: false, softOnCooldown: false) == InPlayAction.None,
            "639 MiB growth under pressure triggered hard compact early");
        check.Expect(InPlayVerdict(f + 640 * MiB, f, f + 640 * MiB, pressure: true, softInFlight: false, softOnCooldown: false) == InPlayAction.HardCompact,
            "640 MiB growth under pressure did not trigger Tier 2 hard compact");

        // HasMemoryPressure: MemAvailable, PSI stall, .NET high memory load, and RSS-shrink swap-out signature.
        var healthy = new PressureSample(
            MemAvailableBytes: 4096 * MiB, PsiSomeDeltaUs: 0,
            MemoryLoadBytes: 8000 * MiB, HighMemoryLoadThresholdBytes: 14000 * MiB,
            RssBytes: 3000 * MiB, RssPeakBytes: 3000 * MiB,
            ManagedFootprintBytes: 2000 * MiB, ManagedAtRssPeakBytes: 2000 * MiB,
            TotalHeldBytes: 3500 * MiB, TotalHeldAtRssPeakBytes: 3500 * MiB);
        check.Expect(!HasMemoryPressure(in healthy, out _), "healthy host was flagged as under memory pressure");
        check.Expect(!HasMemoryPressure(healthy with { MemAvailableBytes = -1 }, out _), "missing /proc/meminfo (Windows) flagged pressure");
        check.Expect(!HasMemoryPressure(healthy with { MemAvailableBytes = 1536 * MiB }, out _), "1536 MiB MemAvailable flagged pressure");
        check.Expect(HasMemoryPressure(healthy with { MemAvailableBytes = 1535 * MiB }, out _), "1535 MiB MemAvailable missed low-RAM pressure");
        check.Expect(!HasMemoryPressure(healthy with { PsiSomeDeltaUs = 9_999 }, out _), "sub-threshold PSI delta flagged pressure");
        check.Expect(HasMemoryPressure(healthy with { PsiSomeDeltaUs = 10_000 }, out _), "10 ms PSI memory stall missed pressure");
        check.Expect(HasMemoryPressure(healthy with { MemoryLoadBytes = 14000 * MiB }, out _), "GC HighMemoryLoadThreshold missed pressure");
        check.Expect(!HasMemoryPressure(healthy with { HighMemoryLoadThresholdBytes = 0, MemoryLoadBytes = 14000 * MiB }, out _),
            "zero HighMemoryLoadThreshold flagged pressure");
        var swapOut = healthy with
        {
            RssBytes = 2872 * MiB, RssPeakBytes = 3000 * MiB,
            ManagedFootprintBytes = 2064 * MiB, ManagedAtRssPeakBytes = 2000 * MiB,
            TotalHeldBytes = 3564 * MiB, TotalHeldAtRssPeakBytes = 3500 * MiB,
        };
        check.Expect(HasMemoryPressure(in swapOut, out _), "RSS shrink with growing managed footprint missed swap-out pressure");
        check.Expect(!HasMemoryPressure(swapOut with { TotalHeldBytes = 3400 * MiB }, out _),
            "legitimate native release (totalHeld dropped) falsely flagged swap-out pressure");
        check.Expect(!HasMemoryPressure(swapOut with { ManagedFootprintBytes = 2032 * MiB }, out _),
            "RSS shrink without enough managed growth falsely flagged swap-out pressure");

        // WatchTrimDue: off-frame glibc trim thresholds and cooldown.
        check.Expect(!WatchTrimDue(100 * MiB, 355 * MiB, pressure: false, onCooldown: false), "255 MiB slack trimmed without pressure");
        check.Expect(WatchTrimDue(100 * MiB, 356 * MiB, pressure: false, onCooldown: false), "256 MiB slack did not trim without pressure");
        check.Expect(!WatchTrimDue(100 * MiB, 500 * MiB, pressure: false, onCooldown: true), "trim ignored cooldown");
        check.Expect(!WatchTrimDue(100 * MiB, 163 * MiB, pressure: true, onCooldown: false), "63 MiB slack trimmed under pressure");
        check.Expect(WatchTrimDue(100 * MiB, 164 * MiB, pressure: true, onCooldown: false), "64 MiB slack did not trim under pressure");

        // Linux /proc parsers (pure, cross-platform).
        const string meminfo = "MemTotal:       32768000 kB\nMemFree:          512000 kB\nMemAvailable:    1500000 kB\n";
        check.Expect(ParseMemAvailableBytes(meminfo) == 1500000L * 1024L, "ParseMemAvailableBytes misread /proc/meminfo");
        check.Expect(ParseMemAvailableBytes("MemTotal: 1000 kB\n") == -1L, "ParseMemAvailableBytes did not return -1 when absent");
        const string psi = "some avg10=1.23 avg60=0.45 avg300=0.12 total=987654\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=100\n";
        check.Expect(ParsePsiSomeTotalUs(psi) == 987654L, "ParsePsiSomeTotalUs misread /proc/pressure/memory");
        check.Expect(ParsePsiSomeTotalUs("full avg10=0.00 total=100\n") == -1L, "ParsePsiSomeTotalUs did not return -1 without some line");

        // NextHardFloor: a completed background Gen2 GC establishes the new live-set baseline; a timeout keeps hardFloor pinned.
        check.Expect(NextHardFloor(1000 * MiB, 1455 * MiB, softFinished: true) == 1455 * MiB,
            "completed soft bg-gc did not advance hardFloor to surviving live set");
        check.Expect(NextHardFloor(1000 * MiB, 1455 * MiB, softFinished: false) == 1000 * MiB,
            "timed-out soft bg-gc must not advance hardFloor past old baseline");
        check.Expect(NextHardFloor(1455 * MiB, 1200 * MiB, softFinished: false) == 1200 * MiB,
            "timed-out soft bg-gc with shrinking heap should lower hardFloor");

        // background mode (general.bggc): the same soft rules, but in play the ceiling alone never blocks; it does where
        // the game is held and under memory pressure
        check.Expect(BackgroundVerdict(f, f, f + 255 * MiB, false, false, false, false) == InPlayAction.None
                     && BackgroundVerdict(f, f, f + 256 * MiB, false, false, false, false) == InPlayAction.SoftBgGc
                     && BackgroundVerdict(f, f, f + 256 * MiB, true, false, false, false) == InPlayAction.SoftBgGc,
            "background mode did not collect beside the game at 256 MiB of growth, in play or held");
        check.Expect(BackgroundVerdict(f, f, f + 2000 * MiB, false, false, false, true) == InPlayAction.SoftBgGc
                     && BackgroundVerdict(f, f, f + 2000 * MiB, false, false, true, false) == InPlayAction.None,
            "background mode blocked a game in play for the ceiling alone, or started a second collection beside the first");
        check.Expect(BackgroundVerdict(f, f, f + 768 * MiB, true, false, true, false) == InPlayAction.HardCompact
                     && BackgroundVerdict(f, f, f + 640 * MiB, false, true, false, false) == InPlayAction.HardCompact
                     && BackgroundVerdict(f, f, f + 639 * MiB, false, true, false, false) == InPlayAction.SoftBgGc,
            "background mode did not compact past the ceiling where the game is held or the PC is short of memory");
        // it compacts at a settle where the game is held, the compaction it left in play owed to the next hold; blocking
        // mode compacts at its settle wherever the hold rule lets that run
        check.Expect(!SettleCompacts(true, false) && SettleCompacts(true, true) && SettleCompacts(false, false) && SettleCompacts(false, true),
                     "a settle in background mode compacted in play, or one did not compact where it must");
        check.Expect(OwedRuns(true, true, true, false) && !OwedRuns(true, true, false, false) && !OwedRuns(true, false, true, false)
                     && !OwedRuns(false, true, true, false) && !OwedRuns(true, true, true, true),
                     "an owed compaction ran in play, unowed, in blocking mode or under a held settle, or did not run where the game is held");

        log.Info(check.Ok ? "MemorySettle.SelfCheck: passed" : "MemorySettle.SelfCheck: FAILED");
    }

    /// <summary>Off-device. Oracle: the design's three quiet moments, by hand. With the knob off only a
    /// blocking collection is held, for upstream's hold; on, a collection asked in play waits for a quiet moment or the growth
    /// bound, and nothing else.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SettleQuietSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "MemorySettle.SettleQuietSelfCheck");
        Verdict collect = new(true, true), collectOnly = new(true, false), trim = new(false, true);
        check.Expect(MomentOf(false, false, true, false) == At.Play, "a frame in play read as a quiet moment");
        check.Expect(MomentOf(true, true, true, false) == At.FocusLost && MomentOf(false, true, true, false) == At.LoadScreen,
                     "focus lost or the loading screen not read as quiet moments");
        check.Expect(MomentOf(false, false, false, false) == At.Menu && MomentOf(false, false, true, true) == At.Menu,
                     "a menu (no module, or the Options panel) not read as a quiet moment");
        check.Expect(!Holds(false, collect, At.Play) && Release(false, false, At.Play) == At.Play,
                     "with general.settlequiet off a settle in play was held");
        check.Expect(Holds(true, collect, At.Play) && Holds(true, collectOnly, At.Play), "a collection asked in play was not held");
        check.Expect(!Holds(true, trim, At.Play), "a trim alone was held");
        foreach (At q in new[] { At.FocusLost, At.LoadScreen, At.Menu })
            check.Expect(!Holds(true, collect, q) && Release(true, false, q) == q, $"a settle at {Name(q)} was held, or a held one did not run there");
        check.Expect(Release(true, false, At.Play) == null, "a held settle ran in play");
        check.Expect(Release(true, true, At.Play) == At.Bound && Release(true, true, At.Menu) == At.Bound,
                     "the growth bound's collection did not take the held settle");
        // upstream's own hold (the bake's loading-screen hold, or no module) is a quiet moment either way; with the knob off
        // it is the only one, and only a blocking collection waits for it
        check.Expect(MomentFor(true, true, false, false, true, false) == At.LoadScreen && MomentFor(true, false, true, false, true, false) == At.FocusLost,
                     "with general.settlequiet on the bake's hold or a focus loss not read as a quiet moment");
        check.Expect(MomentFor(false, false, true, true, true, true) == At.Play && MomentFor(false, true, false, false, true, false) == At.LoadScreen
                     && MomentFor(false, true, false, false, false, false) == At.Menu,
                     "with general.settlequiet off a moment other than upstream's hold or menu read as quiet");
        check.Expect(HoldRule(true, true) && HoldRule(false, false) && !HoldRule(false, true),
                     "with general.settlequiet off a blocking collection did not wait for a hold or menu, or a background one did");
        HoldStepsByHand(check);
        log.Info(check.Ok
            ? "MemorySettle.SettleQuietSelfCheck: passed (a settle asked in play waits for focus-lost, loadscreen or menu, or "
              + "goes with the growth bound; general.settlequiet off holds only a blocking one, for upstream's hold; through the "
              + "frame's and the watcher's own hold "
              + "steps, a collection takes the hold that stood when it started and no later one)"
            : "MemorySettle.SettleQuietSelfCheck: FAILED -- general.settlequiet may hold a collection where it must not");
    }

    /// <summary>The hold state the frame and the watcher share, through the steps
    /// <see cref="Frame"/> and the watcher take. Oracle: the review's interleaving and its fix, by hand.</summary>
    private static void HoldStepsByHand(Checker check)
    {
        Verdict collect = new(true, true);
        var s = new SettleState();
        // Given a settle held in play, and the growth bound's collection starting while it is
        // When the held settle runs at focus-lost before that collection ends, and a later settle is held in play
        // Then the later settle stays held: the collection that outlived the first hold does not take it
        Hold(s, collect);
        int first = BoundStarts(s, settle: false);
        check.Expect(first != 0 && Unhold(s, true, At.Play, out _) == null && s.Holding, "a held settle ran in play before any collection");
        check.Expect(Unhold(s, true, At.FocusLost, out Verdict ran) == At.FocusLost && ran.Compact && !s.Holding,
                     "the held settle did not run at focus-lost");
        BoundEnds(s, first, compacted: false);
        Hold(s, collect);
        check.Expect(Unhold(s, true, At.Play, out _) == null && s.Holding,
                     "a collection that ended after its hold had run took the next hold with it (the P57 review's c3)");
        // Given that later settle held, When a collection starts and ends while it is, Then it goes with that collection
        check.Expect(BoundStarts(s, settle: true) == 0, "a settle's own collection took the held settle");
        BoundEnds(s, BoundStarts(s, settle: false), compacted: false);
        check.Expect(Unhold(s, true, At.Play, out _) == At.Bound && !s.Holding, "the growth bound's collection during a hold did not take it");
        check.Expect(BoundStarts(s, settle: false) == 0, "a collection with nothing held took a hold");
        // Given a settle held when general.settlequiet goes off, Then it runs at once
        Hold(s, collect);
        check.Expect(Unhold(s, false, At.Play, out _) == At.Play && !s.Holding, "with general.settlequiet off a held settle stayed held");
    }
}
