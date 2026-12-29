using CX.Alloy.Mdl;

namespace CX.Alloy.Db;

/// <summary>What happened to a run on a light-only object, the light probe's case key. <see cref="Unmade"/> is a run
/// destroyed with its object after at most one queue advance: the sign of a light the game makes and unmakes every frame.</summary>
internal enum LightRunCase : byte { Fresh, Replayed, Finished, Evicted, EndOnly, Stopped, Destroyed, Unmade }

/// <summary>The light probe's period counts and its said-once table. The table lives for the session, so one case is
/// said once; the counts start again after each period line. A self-check's state is <see cref="Quiet"/>.</summary>
internal sealed class LightProbeState
{
    /// <summary>Distinct (animation, case) pairs said in full; past this they are only counted.</summary>
    internal const int MaxSaid = 24;
    internal readonly AnimDef?[] SaidAnim = new AnimDef?[MaxSaid];
    internal readonly LightRunCase[] SaidCase = new LightRunCase[MaxSaid];
    internal int SaidN;
    internal int Fresh, Replayed, Finished, Evicted, EndOnly, Stopped, Destroyed, Unmade;
    /// <summary>The fewest queue advances an object destroyed mid-run had taken this period.</summary>
    internal int FewestSteps = int.MaxValue;
    internal bool Quiet;
}

/// <summary>The light probe: every run on a light-only model (lights and dummies, nothing drawn) as it is played,
/// re-played or ends, and why it ended. A light effect plays once and keeps its last key, so a light-only object
/// destroyed mid-run every frame is one the game unmakes and remakes, as it does darkvision whenever the area
/// darkness test counts the light's own records (<see cref="FocusLighting"/>).</summary>
public static unsafe partial class DbAnim
{
    private static LightProbeState _lightProbe = new();

    /// <summary>The object's parts are lights and dummies with at least one light: a light effect's model.</summary>
    private static readonly bool[] _lightOnly = new bool[SceneDb.MaxObjects];

    /// <summary>Queue advances a light-only object has made since its tree was taken.</summary>
    private static readonly int[] _lightSteps = new int[SceneDb.MaxObjects];

    /// <summary>Re-derive <see cref="_lightOnly"/> over object <paramref name="i"/>'s part range and restart its step
    /// count. Called wherever the tree facts are taken, never per frame. A part that is not live, or not this object's (a
    /// range taken before the parts are seated is a dead tenant's), counts as no light.</summary>
    private static void NoteLightOnly(int i)
    {
        bool light = false, other = false;
        int first = SceneDb.ObjPartFirst[i], n = SceneDb.ObjPartCount[i];
        for (int k = 0; k < n && !other; k++)
        {
            int p = first + k;
            if ((uint)p >= (uint)SceneDb.MaxParts || !SceneDb.Parts.LiveAt(p) || SceneDb.PartObj[p].Index != i)
            {
                other = true;
                break;
            }
            ModelDef? m = SceneDb.PartModel[p];
            int node = SceneDb.PartNode[p];
            if (m == null || (uint)node >= (uint)m.Nodes.Length) continue;
            NodeKind kind = m.Nodes[node].Kind;
            if (kind == NodeKind.Light) light = true;
            else if (kind != NodeKind.Dummy) other = true;
        }
        _lightOnly[i] = light && !other;
        _lightSteps[i] = 0;
    }

    /// <summary>A play that seated run <paramref name="s"/> of <paramref name="anim"/>: a fresh run, or one that took over
    /// its own earlier run at <paramref name="wasTime"/>.</summary>
    private static void ProbePlay(int i, AnimDef anim, int s, bool replay, float wasTime)
    {
        LightProbeState p = _lightProbe;
        if (replay) p.Replayed++; else p.Fresh++;
        LightRunCase why = replay ? LightRunCase.Replayed : LightRunCase.Fresh;
        if (!First(p, anim, why)) return;
        string was = replay ? $"over its own run at {wasTime:F3} s of {anim.Length:F3} s, which keeps its time"
                            : "with no earlier run of it on the object";
        _log?.Always($"DbAnim: [light probe] light-only model \"{SceneDb.ObjModel[i]?.Name ?? "-"}\" played \"{anim.Name}\" "
                   + $"at rate {_rRate[s]:F2}, flags 0x{_rFlags[s]:x}, {was}. Said once per animation and case; "
                   + "counted on [dbanim] under light-only runs.");
    }

    /// <summary>Run <paramref name="s"/> is about to leave object <paramref name="i"/>'s queue, for the reason
    /// <paramref name="why"/>. Read before the slot is closed up.</summary>
    private static void ProbeEnd(int i, int s, LightRunCase why)
    {
        AnimDef? anim = _rAnim[s];
        if (anim == null) return;
        LightProbeState p = _lightProbe;
        switch (why)
        {
            case LightRunCase.Finished: p.Finished++; break;
            case LightRunCase.Evicted: p.Evicted++; break;
            case LightRunCase.EndOnly: p.EndOnly++; break;
            case LightRunCase.Stopped: p.Stopped++; break;
            default:
                p.Destroyed++;
                if (_lightSteps[i] < p.FewestSteps) p.FewestSteps = _lightSteps[i];
                why = LightRunCase.Destroyed;
                if (_lightSteps[i] <= 1) { p.Unmade++; why = LightRunCase.Unmade; }
                break;
        }
        if (!First(p, anim, why)) return;
        string how = why switch
        {
            LightRunCase.Finished => "finished and left the queue; the light keeps the values it last posed",
            LightRunCase.Evicted => "was evicted by a newer run",
            LightRunCase.EndOnly => "was ended by an end-only play",
            LightRunCase.Stopped => "was stopped by a play of no animation",
            LightRunCase.Unmade => $"was destroyed with the object {_lightSteps[i]} queue advance(s) after its tree was "
                                 + "taken. A light effect plays once and holds its last key, so one made and unmade every "
                                 + "frame never grows past its first frame",
            _ => $"was destroyed with the object, {_lightSteps[i]} queue advance(s) after its tree was taken",
        };
        _log?.Always($"DbAnim: [light probe] light-only model \"{SceneDb.ObjModel[i]?.Name ?? "-"}\": \"{anim.Name}\" "
                   + $"at {_rTime[s]:F3} s of {anim.Length:F3} s (rate {_rRate[s]:F2}, flags 0x{_rFlags[s]:x}) {how}. "
                   + "Said once per animation and case; counted on [dbanim] under light-only runs.");
    }

    /// <summary>Every run still in object <paramref name="i"/>'s queue is going at once (the object is destroyed, or a
    /// play of no animation clears it).</summary>
    private static void ProbeQueueGone(int i, LightRunCase why)
    {
        if (_block[i] < 0) return;
        int n = _runN[i];
        for (int k = 0; k < n && k < MaxRuns; k++) ProbeEnd(i, Slot(i, k), why);
    }

    /// <summary>Is this the first time <paramref name="anim"/> met <paramref name="why"/>? Claims a row of the said-once
    /// table when there is one; a quiet state, or a full table, says nothing more.</summary>
    private static bool First(LightProbeState p, AnimDef anim, LightRunCase why)
    {
        if (p.Quiet) return false;
        for (int k = 0; k < p.SaidN; k++)
            if (ReferenceEquals(p.SaidAnim[k], anim) && p.SaidCase[k] == why) return false;
        if (p.SaidN >= LightProbeState.MaxSaid) return false;
        p.SaidAnim[p.SaidN] = anim;
        p.SaidCase[p.SaidN++] = why;
        return true;
    }

    /// <summary>The light probe's clause for the period line, empty when no light-only run moved. The counts start
    /// again after it; the said-once table does not.</summary>
    private static string LightProbePeriod()
    {
        LightProbeState p = _lightProbe;
        int all = p.Fresh + p.Replayed + p.Finished + p.Evicted + p.EndOnly + p.Stopped + p.Destroyed;
        if (all == 0) return "";
        string s = $" | light-only runs: {p.Fresh} fresh, {p.Replayed} re-played, {p.Finished} finished, "
                 + $"{p.Evicted} evicted, {p.EndOnly} ended by an end-only play, {p.Stopped} stopped, "
                 + $"{p.Destroyed} destroyed mid-run"
                 + (p.Destroyed > 0 ? $" ({p.Unmade} after at most one queue advance, fewest {p.FewestSteps} lived)" : "");
        p.Fresh = p.Replayed = p.Finished = p.Evicted = p.EndOnly = p.Stopped = p.Destroyed = p.Unmade = 0;
        p.FewestSteps = int.MaxValue;
        return s;
    }
}
