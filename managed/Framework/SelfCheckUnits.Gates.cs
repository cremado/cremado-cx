using System.Diagnostics;
using System.Globalization;
using System.Text;
using CX.Alloy;
using CX.Alloy.Db;
using CX.Services;

namespace CX.Framework;

/// <summary>The fork's feature gates: boot checks whose failure refuses one of our features for the session. Upstream runs
/// suites only under CX_SELFCHECK=1; these run at every boot, as before it, so a broken feature is refused in play too.
/// Upstream's suites and every golden stay behind the switch, under which these run with the rest.</summary>
public static partial class SelfCheckUnits
{
    /// <summary>A gate: its suite's class and method (so its unit name is the one <see cref="Discover"/> gives), phase, body.</summary>
    internal readonly record struct Gate(Type Owner, string Method, SuitePhase Phase, Action<ExtenderLog> Run)
    {
        /// <summary>The unit name <see cref="Discover"/> gives the same suite.</summary>
        public string Name => Owner.FullName!.Replace('+', '.') + "." + Method;
    }

    private const SuitePhase Before = SuitePhase.BeforeServices, After = SuitePhase.AfterServices;

    /// <summary>Every gate, in unit-name order, each line naming the switch its failure refuses. A new boot check that refuses
    /// a feature on a failure needs a line here, or it runs only under CX_SELFCHECK=1.</summary>
    // Left out: upstream's suites, every golden (GpuGolden), and checks that refuse nothing.
    internal static readonly Gate[] Gates =
    [
        new(typeof(AllocPoolChecks), nameof(AllocPoolChecks.SeatCensusSelfCheck), Before, AllocPoolChecks.SeatCensusSelfCheck),     // alloy.allocpool
        new(typeof(AlloyLights), nameof(AlloyLights.NightFillSelfCheck), Before, AlloyLights.NightFillSelfCheck),                   // shadow.nightfill
        new(typeof(DbAnim), nameof(DbAnim.PieceBindSelfCheck), Before, DbAnim.PieceBindSelfCheck),                                  // anim.piecebind
        new(typeof(CommandFileService), nameof(CommandFileService.SelfCheck), Before, CommandFileService.SelfCheck),                // general.cmdfile
        new(typeof(CommandFileService), nameof(CommandFileService.AllowSelfCheck), After, CommandFileService.AllowSelfCheck),       // general.cmdfile
    ];

    /// <summary>The gates of <paramref name="phase"/> on a launch that runs no suite (a player's): each isolated as a suite is,
    /// a throw logged as its failure, and one line with what each cost. Under CX_SELFCHECK=1 the whole suite runs them.</summary>
    public static void RunGates(SuitePhase phase, ExtenderLog log)
    {
        if (SelfCheckGuard.Enabled) return;
        CultureInfo users = CultureInfo.CurrentCulture;
        var costs = new StringBuilder();
        long t0 = Stopwatch.GetTimestamp();
        int n = 0;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;   // as RunAll runs a suite: in no language
        try
        {
            foreach (Gate g in Gates)
            {
                if (g.Phase != phase) continue;
                long g0 = Stopwatch.GetTimestamp();
                // a throw is a failure the suite could not act on: its feature stays as it was, and the boot goes on
                try { SelfCheckGuard.Isolate(g.Name, log, () => g.Run(log)); }
                catch (Exception e) { log.Always($"{g.Name}: FAILED -- the boot check threw {e.GetType().Name}: {e.Message}"); }
                costs.Append(n++ == 0 ? "" : ", ").Append(g.Owner.Name).Append('.').Append(g.Method).Append(' ').Append(Ms(Stopwatch.GetTimestamp() - g0));
            }
        }
        finally { CultureInfo.CurrentCulture = users; }
        log.Info($"host: {n} feature gate(s) ran at {phase} in {Ms(Stopwatch.GetTimestamp() - t0)} ms, each refusing its feature for the "
                 + $"session on a failure (CX_SELFCHECK=1 runs every suite); ms each: {costs}");
    }

    private static string Ms(long ticks) => (ticks * 1000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>The gates against the suites they name. Oracle: the suites' own attributes, through <see cref="Discover"/>:
    /// each gate a registered suite of its own phase, none listed twice.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void GatesSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "SelfCheckUnits.GatesSelfCheck");
        HashSet<string> before = Discover(Before).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        HashSet<string> after = Discover(After).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Gate g in Gates)
        {
            check.Expect(seen.Add(g.Name), $"{g.Name} is listed twice");
            check.Expect((g.Phase == Before ? before : after).Contains(g.Name),
                         $"{g.Name} is not a registered {g.Phase} suite: its attribute dropped, or its phase moved");
        }
        log.Info(check.Ok ? $"SelfCheckUnits.GatesSelfCheck: passed ({Gates.Length} feature gates, each a registered suite of its own phase, none twice)"
                          : "SelfCheckUnits.GatesSelfCheck: FAILED -- a feature gate is not the suite it names");
    }
}
