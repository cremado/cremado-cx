using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CX.Framework;

/// <summary>CX's frame cap, <c>general.fpscap</c>: after each present the main thread is held to the next point of an
/// absolute 1/N s grid -- a high-resolution waitable timer for the bulk, a short spin for the rest -- so frames start on
/// the grid and each present lands its frame's work after a point. 0 = off, one knob read a frame. Load screens run free.</summary>
public static unsafe class FramePacer
{
    [DllImport("kernel32.dll")] private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll")] private static extern int SetWaitableTimer(IntPtr timer, long* due, int period, IntPtr completion, IntPtr arg, int resume);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("libc.so.6", EntryPoint = "clock_nanosleep")] private static extern int ClockNanosleep(int clock, int flags, long* request, long* remain);

    private const uint HighResolution = 0x2;     // not-an-offset: CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
    private const uint TimerAccess = 0x1F0003;   // not-an-offset: TIMER_ALL_ACCESS
    private const uint Signaled = 0;             // WAIT_OBJECT_0
    private const int ClockMonotonic = 1;
    /// <summary>The cap's range in force: a set under 24 paces at 24, one over 1000 at 1000.</summary>
    private const int MinFps = 24, MaxFps = 1000;
    /// <summary>A frame more than 1/16 of a period past its point starts a new grid: keeping the old one would let the
    /// next frame go early, a short frame shown right after a long one.</summary>
    private const long GridSlack = 16;
    /// <summary>The spin that ends a wait, in microseconds: after the high-resolution timer, and after a plain one,
    /// whose wake is only as fine as the system timer.</summary>
    private const int SpinUs = 300, CoarseSpinUs = 2000;
    /// <summary>Slack on the timer wait's own timeout: a timer that never fires costs one frame, then is dropped.</summary>
    private const uint GuardMs = 20;
    private const int SpinStep = 8, ReportSeconds = 10;
    private const long HundredNsPerSecond = 10_000_000, NsPerSecond = 1_000_000_000;

    /// <summary>The pacer's books: the cap in force, its grid, the timer (opened once, kept for the session), and the
    /// counters of the period the next report covers.</summary>
    private sealed class PaceState
    {
        public int Cap = -1;
        public long Period, Deadline, Spin, ReportAt;
        public IntPtr Timer;
        public bool Opened, HighRes, Broken, Dropped;
        public long Frames, Held, HeldTicks, Late, LateMax, Resyncs, Overshoot, OvershootMax, Loading;
    }

    private static readonly PaceState _s = new();

    /// <summary>The end of a present, on the game thread. Nothing escapes into the present: a throw stands the cap down
    /// for the session and says so once.</summary>
    internal static void Frame(ExtenderLog? log)
    {
        PaceState s = _s;
        int cap = General.FpsCap.V;
        if ((cap <= 0 && s.Cap <= 0) || s.Broken) return;
        try { Step(s, cap, log); }
        catch (Exception e)
        {
            s.Broken = true;
            log?.Info($"FramePacer: {e.GetType().Name} -- general.fpscap stands down until the next launch");
        }
    }

    private static void Step(PaceState s, int cap, ExtenderLog? log)
    {
        long now = Stopwatch.GetTimestamp();
        if (cap != s.Cap) Arm(s, cap, now, log);
        if (s.Period == 0) return;
        if (CX.Ui.LoadScreen.PanelUp) { s.Deadline = 0; s.Loading++; return; }
        long due = s.Deadline;
        long next = Advance(due, now, s.Period, out long release);
        s.Frames++;
        if (due > 0 && now > due)
        {
            s.LateMax = Math.Max(s.LateMax, now - due);
            if (next - now == s.Period) s.Resyncs++;
            else s.Late++;
        }
        if (release > now)
        {
            Hold(s, release);
            long woke = Stopwatch.GetTimestamp();
            FrameZones.Add(FrameZones.Zone.Pace, now);
            s.Held++; s.HeldTicks += woke - now;
            s.Overshoot += woke - release; s.OvershootMax = Math.Max(s.OvershootMax, woke - release);
        }
        if (s.Dropped)
        {
            s.Dropped = false;
            log?.Info("FramePacer: the waitable timer refused or never fired -- every wait spins from here, exact but a core busy while it holds");
        }
        s.Deadline = next;
        if (now >= s.ReportAt) Report(s, log, now);
    }

    /// <summary>A cap set: its period, a grid that starts at the next frame, the timer on first use, and one line saying
    /// what is in force.</summary>
    private static void Arm(PaceState s, int cap, long now, ExtenderLog? log)
    {
        s.Cap = cap;
        s.Period = PeriodTicks(cap, Stopwatch.Frequency);
        s.Deadline = 0;
        Clear(s, now);
        if (s.Period == 0) { log?.Info("FramePacer: general.fpscap 0 -- off, the engine alone paces the frame"); return; }
        if (!s.Opened) Open(s);
        s.Spin = SpinTicks(s.HighRes || !OperatingSystem.IsWindows() ? SpinUs : CoarseSpinUs, Stopwatch.Frequency);
        double f = Stopwatch.Frequency;
        log?.Info($"FramePacer: general.fpscap {cap} -- frames held to {f / s.Period:F2} fps ({s.Period * 1000 / f:F3} ms) "
                + $"by {TimerName(s)} and a {s.Spin * 1e6 / f:F0} us spin. The game's own frame limiter "
                + "(settings.tml [graphics.framelimiter]) should be off or set above this, or the two fight");
    }

    /// <summary>The wait's timer, once: Windows' high-resolution waitable timer, else a plain one; Linux sleeps on
    /// clock_nanosleep and keeps none.</summary>
    private static void Open(PaceState s)
    {
        s.Opened = true;
        if (!OperatingSystem.IsWindows()) return;
        s.Timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, TimerAccess);
        s.HighRes = s.Timer != IntPtr.Zero;
        if (!s.HighRes) s.Timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 0, TimerAccess);
    }

    /// <summary>Block until <paramref name="until"/>: the timer up to the spin margin, then a spin on the clock. A timer
    /// that refuses leaves the whole wait to the spin, which is exact and costs a core.</summary>
    private static void Hold(PaceState s, long until)
    {
        long ahead = until - s.Spin - Stopwatch.GetTimestamp();
        if (ahead > 0) Block(s, ahead);
        while (Stopwatch.GetTimestamp() < until) Thread.SpinWait(SpinStep);
    }

    /// <summary>Sleep about <paramref name="ticks"/> clock ticks. A Windows timer that refuses or never fires is dropped
    /// for the session, and the spin after this takes the whole wait from then on.</summary>
    private static void Block(PaceState s, long ticks)
    {
        long f = Stopwatch.Frequency;
        if (!OperatingSystem.IsWindows())
        {
            long ns = ticks * NsPerSecond / f;
            long* ts = stackalloc long[2];
            ts[0] = ns / NsPerSecond; ts[1] = ns % NsPerSecond;
            ClockNanosleep(ClockMonotonic, 0, ts, null);
            return;
        }
        if (s.Timer == IntPtr.Zero) return;
        long due = RelativeDue(ticks, f);
        if (SetWaitableTimer(s.Timer, &due, 0, IntPtr.Zero, IntPtr.Zero, 0) != 0
            && WaitForSingleObject(s.Timer, (uint)(ticks * 1000 / f) + GuardMs) == Signaled) return;
        s.Timer = IntPtr.Zero;
        s.HighRes = false;
        s.Dropped = true;
    }

    /// <summary>The period line, every <see cref="ReportSeconds"/> while the cap is on: frames held and for how long, the
    /// late ones and how many of them started a new grid, and how far past its point a frame woke.</summary>
    private static void Report(PaceState s, ExtenderLog? log, long now)
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        long held = Math.Max(s.Held, 1);
        log?.Info($"FramePacer: [pace] {s.Period * ms:F3} ms: {s.Frames} frames, held {s.Held} avg {s.HeldTicks * ms / held:F2} ms, "
                + $"late {s.Late + s.Resyncs} (max {s.LateMax * ms:F2} ms, {s.Resyncs} of them started a new grid), woke past "
                + $"the point avg {s.Overshoot * ms / held:F3} ms max {s.OvershootMax * ms:F3} ms, load-screen frames {s.Loading}");
        Clear(s, now);
    }

    private static void Clear(PaceState s, long now)
    {
        s.ReportAt = now + ReportSeconds * Stopwatch.Frequency;
        s.Frames = s.Held = s.HeldTicks = s.Late = s.LateMax = s.Resyncs = s.Overshoot = s.OvershootMax = s.Loading = 0;
    }

    private static string TimerName(PaceState s) => !OperatingSystem.IsWindows() ? "clock_nanosleep"
        : s.Timer == IntPtr.Zero ? "no timer" : s.HighRes ? "a high-resolution waitable timer" : "a plain waitable timer";

    /// <summary>Clock ticks a frame at <paramref name="fps"/>: 0 (off) for 0 or less, the cap's range applied.</summary>
    internal static long PeriodTicks(int fps, long frequency) => fps <= 0 ? 0 : frequency / Math.Clamp(fps, MinFps, MaxFps);

    /// <summary>A waitable timer's due time for a wait of <paramref name="ticks"/>: 100 ns units, negative = relative.</summary>
    internal static long RelativeDue(long ticks, long frequency) => ticks <= 0 ? 0 : -(ticks * HundredNsPerSecond / frequency);

    /// <summary>Clock ticks in <paramref name="us"/> microseconds.</summary>
    internal static long SpinTicks(int us, long frequency) => frequency * us / 1_000_000;

    /// <summary>One frame at the pacer, due at grid point <paramref name="deadline"/> (0 = no grid yet); returns the next
    /// point, and <paramref name="release"/> is when this frame goes. Early waits for its point; up to 1/16 of a period
    /// late goes now and keeps the grid; later, a point over a period ahead, or the first frame starts a grid from now,
    /// so the frame after a slow one is never let go early to catch up.</summary>
    internal static long Advance(long deadline, long now, long period, out long release)
    {
        release = now;
        if (period <= 0) return 0;
        if (deadline <= 0 || now - deadline > period / GridSlack || deadline - now > period) return now + period;
        if (deadline > now) release = deadline;
        return deadline + period;
    }

    /// <summary>Off-device: the period and its range, the timer's due time, the spin margin, and the grid -- an early
    /// frame waits, one a little late keeps the grid, a later one, a stall or the first frame starts a new one, and in a
    /// long run of uneven frames none goes less than a period after the last. Oracle: hand arithmetic on literals.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "FramePacer.SelfCheck");
        check.Expect(PeriodTicks(120, 10_000_000) == 83_333, "120 fps on a 10 MHz clock is not 83333 ticks a frame");
        check.Expect(PeriodTicks(0, 10_000_000) == 0 && PeriodTicks(-3, 10_000_000) == 0, "a cap of 0 or less did not read as off");
        check.Expect(PeriodTicks(5, 10_000_000) == 416_666, "a cap under 24 did not pace at 24");
        check.Expect(PeriodTicks(5000, 1_000_000_000) == 1_000_000, "a cap over 1000 did not pace at 1000");
        check.Expect(RelativeDue(83_333, 10_000_000) == -83_333 && RelativeDue(8_333_300, 1_000_000_000) == -83_333,
                     "the timer's due time is not the wait in 100 ns units, negative for relative");
        check.Expect(SpinTicks(300, 10_000_000) == 3_000 && SpinTicks(300, 1_000_000_000) == 300_000,
                     "300 us is not 3000 ticks at 10 MHz and 300000 at 1 GHz");
        long next = Advance(0, 1000, 100, out long release);
        check.Expect(next == 1100 && release == 1000, "the first frame did not start a grid at once");
        next = Advance(1100, 1040, 100, out release);
        check.Expect(next == 1200 && release == 1100, "an early frame did not wait for its grid point");
        next = Advance(1200, 1206, 100, out release);
        check.Expect(next == 1300 && release == 1206, "a frame 6 ticks late on a 100-tick period (100/16) did not keep the grid");
        next = Advance(1200, 1207, 100, out release);
        check.Expect(next == 1307 && release == 1207, "a frame 7 ticks late on a 100-tick period kept the grid, so the next would go early");
        next = Advance(1200, 1250, 100, out release);
        check.Expect(next == 1350 && release == 1250, "a frame half a period late kept the grid, so the next would go early");
        next = Advance(1300, 1450, 100, out release);
        check.Expect(next == 1550 && release == 1450, "a frame more than a period late kept the old grid");
        next = Advance(5000, 1000, 100, out release);
        check.Expect(next == 1100 && release == 1000, "a grid point more than a period ahead was waited for");
        next = Advance(1300, 1250, 0, out release);
        check.Expect(next == 0 && release == 1250, "a zero period held a frame");
        long now = 0, due = 0, last = 0, gap = long.MaxValue;
        int held = 0;
        for (int i = 0; i < 400; i++)
        {
            long prev = last;
            due = Advance(due, now, 100, out last);
            if (last > now) held++;
            if (i > 0) gap = Math.Min(gap, last - prev);
            now = last + (i % 4 == 1 ? 150 : 20);
        }
        check.Expect(last == 44_900 && held == 299 && gap == 100,
                     $"400 frames of 20/150/20/20 ticks drifted or let one go under a period after the last (last at {last}, {held} held, shortest gap {gap})");
        long afterStall = Advance(1000, 5000, 100, out long stalled);
        next = Advance(afterStall, 5020, 100, out release);
        check.Expect(stalled == 5000 && afterStall == 5100 && release == 5100 && next == 5200,
                     "a 40-period stall was followed by catch-up frames instead of a new grid");
        log.Info(check.Ok ? "FramePacer.SelfCheck: passed" : "FramePacer.SelfCheck: FAILED");
    }
}
