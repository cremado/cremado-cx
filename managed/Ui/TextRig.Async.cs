using System.Globalization;
using CX.Framework;

namespace CX.Ui;

/// <summary><c>ui.atlasasync</c>: the settings panel's faces asked off the frame, through the same
/// <see cref="Faces(string, float, float, string)"/> other windows run on the pool (one append, or one re-bake for the
/// pair), and ahead of the first open once the sheet has settled; the open waits for them instead of baking on the frame.</summary>
public static unsafe partial class TextRig
{
    /// <summary>The off-frame asks' state, under <see cref="_bakeLock"/> but for <see cref="Presented"/>: the faces a job asks
    /// now, the faces <see cref="OffFrameOwner"/> holds, the set the last refused ask was for and the sheet epoch it was
    /// refused at, the epoch the prewarm watches and since when, and the session's counts.</summary>
    private sealed class AsyncState
    {
        public float[]? Busy, Held, RefusedFor;
        public int RefusedEpoch = -1, EpochSeen = -1;
        public long EpochSince;
        public volatile bool Presented;
        public int OnFrame, Asked, Ahead;
    }

    private static readonly AsyncState _async = new();

    /// <summary>The holder of the faces asked off the frame: the set it asked last stays held until it asks another, so the
    /// faces stay on the sheet between the ask and the open that takes its own hold.</summary>
    private const string OffFrameOwner = "atlasasync";

    /// <summary>Seconds the sheet must stand unchanged before the prewarm asks ahead: the faces windows ask for at login
    /// settle first.</summary>
    private const int PrewarmQuietSeconds = 5;

    /// <summary>An off-frame ask is running.</summary>
    public static bool FacesBusy => _async.Busy != null;

    /// <summary>Whether every default-typeface face at <paramref name="pxs"/> is on the sheet. Hot, alloc-free.</summary>
    public static bool FacesBaked(ReadOnlySpan<float> pxs)
    {
        AtlasSheet? sheet = _sheet;
        if (sheet == null || _defaultName == null) return false;
        string typeface = FontRegistry.Effective(_defaultName);   // the name the faces are asked and kept under
        foreach (float px in pxs) if (!sheet.TryFace(typeface, px, out _)) return false;
        return true;
    }

    /// <summary>Counts and names <paramref name="what"/> made on the frame: on a thread not the pool's once frames are
    /// presented. Under <see cref="_bakeLock"/>.</summary>
    private static void NoteOnFrame(string what)
    {
        if (_async.Presented && !Thread.CurrentThread.IsThreadPoolThread)
            _log?.Info($"TextRig: {what} on the frame ({++_async.OnFrame} this session)");
    }

    /// <summary>Pure: whether the faces at <paramref name="pxs"/> were refused at the live sheet <paramref name="epoch"/>; a
    /// refused set is asked again only once the sheet has moved on, or for other faces.</summary>
    internal static bool Refused(float[]? refusedFor, int refusedEpoch, ReadOnlySpan<float> pxs, int epoch)
        => refusedFor != null && refusedEpoch == epoch && refusedFor.AsSpan().SequenceEqual(pxs);

    /// <summary>Pure: whether the prewarm asks now: the knob on, no ask running, the faces not in, and the sheet unchanged
    /// for <see cref="PrewarmQuietSeconds"/> since <paramref name="since"/>.</summary>
    internal static bool PrewarmDue(bool knob, bool busy, bool baked, long since, long now, long freq)
        => knob && !busy && !baked && now - since >= PrewarmQuietSeconds * freq;

    /// <summary>Cold, any thread: ask the default typeface's faces at <paramref name="pxs"/> (the panel's two) off the frame,
    /// once. False when <c>ui.atlasasync</c> is off or the same faces were refused at this sheet (the caller bakes as
    /// before); true when they are in or on their way.</summary>
    public static bool BakeFacesOffFrame(float[] pxs) => Ask(pxs, ahead: false);

    /// <summary>Cold, from the frame host's tick: once the sheet has settled, ask the faces ahead, so the first open finds
    /// them in. Asks once per sheet and face set: faces in, or refused there, are not asked again.</summary>
    public static void PrewarmFaces(float[] pxs, long now)
    {
        AsyncState s = _async;
        int epoch = _atlasEpoch;
        if (s.EpochSeen != epoch) { s.EpochSeen = epoch; s.EpochSince = now; return; }
        if (PrewarmDue(UiKnobs.AtlasAsync.V, s.Busy != null, FacesBaked(pxs), s.EpochSince, now, System.Diagnostics.Stopwatch.Frequency))
            Ask(pxs, ahead: true);
    }

    /// <summary>The ask itself: <paramref name="pxs"/> to the pool unless the knob is off, the sheet or the default face is
    /// missing, or the same faces were refused at this sheet. Never waits on the lock: a bake holding it counts as "on its
    /// way", and the caller's tick asks again.</summary>
    private static bool Ask(float[] pxs, bool ahead)
    {
        AsyncState s = _async;
        string? name = _defaultName;
        if (!UiKnobs.AtlasAsync.V || _sheet == null || _log == null || name == null) return false;
        if (Refused(s.RefusedFor, s.RefusedEpoch, pxs, _atlasEpoch)) return false;
        if (!Monitor.TryEnter(_bakeLock)) return true;
        try
        {
            if (s.Busy != null) return true;
            s.Busy = pxs;
        }
        finally { Monitor.Exit(_bakeLock); }
        ThreadPool.QueueUserWorkItem(FacesJob, (FontRegistry.Effective(name), pxs, ahead), preferLocal: false);
        return true;
    }

    /// <summary>The pool's half: <see cref="Faces(string, float, float, string)"/> for the pair, held by
    /// <see cref="OffFrameOwner"/> (the set it held before let go), and the outcome said once. Never throws.</summary>
    private static void FacesJob((string Typeface, float[] Pxs, bool Ahead) job)
    {
        (string typeface, float[] pxs, bool ahead) = job;
        AsyncState s = _async;
        string sizes = string.Join("/", Array.ConvertAll(pxs, p => p.ToString("0.#", CultureInfo.InvariantCulture)));
        try
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Faces(typeface, pxs[0], pxs[^1], OffFrameOwner);
            long ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000 / System.Diagnostics.Stopwatch.Frequency;
            if (FacesBaked(pxs))
            {
                int asked, aheadN;
                lock (_bakeLock)
                {
                    if (s.Held != null)
                        foreach (float px in s.Held) if (Array.IndexOf(pxs, px) < 0) ReleaseFace(typeface, px, OffFrameOwner);
                    s.Held = pxs;
                    if (ahead) s.Ahead++; else s.Asked++;
                    asked = s.Asked; aheadN = s.Ahead;
                }
                _log?.Info($"TextRig: the settings panel's faces ({sizes} px) {(ahead ? "asked ahead" : "asked for an open")} off the frame in {ms} ms ({asked} for opens, {aheadN} ahead this session)");
                return;
            }
            lock (_bakeLock) { s.RefusedFor = pxs; s.RefusedEpoch = _atlasEpoch; }
            _log?.Info($"TextRig: the settings panel's faces ({sizes} px) were refused off the frame; the panel bakes them on the frame, as before");
        }
        catch (Exception e)
        {
            lock (_bakeLock) { s.RefusedFor = pxs; s.RefusedEpoch = _atlasEpoch; }
            _log?.Info($"TextRig: the off-frame ask for the settings panel's faces ({sizes} px) failed ({e.GetType().Name}: {e.Message}); the panel bakes them on the frame, as before");
        }
        finally
        {
            lock (_bakeLock) s.Busy = null;
        }
    }

    /// <summary>The faces at <paramref name="body"/> and <paramref name="small"/> held for
    /// <paramref name="owner"/>, and its sizes in <paramref name="release"/> let go, under one try of the atlas lock, for a caller
    /// that must never wait on a bake another thread holds it for: false, with nothing changed, while one does; else true and
    /// the faces of one sheet with its <paramref name="epoch"/> (<see cref="FacePair(float, float, string, out GlyphAtlas?, out GlyphAtlas?, out int)"/>), baked here if missing.</summary>
    public static bool TryFaces(float body, float small, ReadOnlySpan<float> release, string owner, out GlyphAtlas? bodyFace,
                                out GlyphAtlas? smallFace, out int epoch)
    {
        bodyFace = smallFace = null;
        epoch = _atlasEpoch;
        if (!Monitor.TryEnter(_bakeLock)) return false;
        try
        {
            foreach (float px in release) ReleaseFace(px, owner);
            FacePair(body, small, owner, out bodyFace, out smallFace, out epoch);
        }
        finally { Monitor.Exit(_bakeLock); }
        return true;
    }

    /// <summary>Off-device. Oracles, by hand: a refused set is asked again only at another sheet or for
    /// other faces; the prewarm asks only with the knob on, no ask running, the faces out and the sheet quiet five seconds;
    /// and the panel's face ask never waits on a bake holding the atlas lock.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void AtlasAsyncSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "TextRig.AtlasAsyncSelfCheck");
        float[] pair = [20f, 16f];
        check.Expect(Refused(pair, 7, [20f, 16f], 7) && !Refused(pair, 7, [20f, 16f], 8) && !Refused(pair, 7, [22f, 16f], 7)
                     && !Refused(null, 7, [20f, 16f], 7),
                     "a refused set was asked again at the same sheet, or another sheet or set was held as refused");
        const long f = 1000;
        check.Expect(PrewarmDue(true, false, false, 0, 5 * f, f) && !PrewarmDue(true, false, false, 0, 5 * f - 1, f)
                     && !PrewarmDue(false, false, false, 0, 9 * f, f) && !PrewarmDue(true, true, false, 0, 9 * f, f)
                     && !PrewarmDue(true, false, true, 0, 9 * f, f),
                     "the prewarm asked with the knob off, an ask running, the faces in, or the sheet quiet under five seconds");
        const string failed = "TextRig.AtlasAsyncSelfCheck: FAILED -- ui.atlasasync may ask the panel's faces when it must not, or the panel may wait on a bake";
        // P57c (the P57b fix review's c1): a lock the check could not take in time is a counted skip that claims no pass, never
        // a crash and never a failure of the clauses above
        bool? waitsNever = FaceWaitsNever();
        if (waitsNever == null)
        {
            check.Skip("its never-wait clause: a bake held the atlas lock past the check's five seconds, so no pass is claimed");
            if (!check.Ok) log.Info(failed);
            return;
        }
        check.Expect(waitsNever.Value, "a face asked through TryFaces waited on a bake another thread held the atlas lock for");
        log.Info(check.Ok
            ? "TextRig.AtlasAsyncSelfCheck: passed (a refused set is asked again only at another sheet or for other faces; the "
              + "prewarm asks only with the knob on, no ask running, the faces out and the sheet quiet five seconds; the panel's "
              + "face ask never waits on a bake holding the atlas lock)"
            : failed);
    }

    /// <summary>Another thread holds the atlas lock, as a bake does: <see cref="TryFaces"/> answers at once with no face.
    /// Oracle: the lock's owner, by hand; a two-second bound stands for "at once". Null (skipped) when the owner could not
    /// take the lock in five seconds. The events are let go only once the owner has ended, so a late owner never meets a
    /// disposed event, and nothing the owner does can escape its thread.</summary>
    private static bool? FaceWaitsNever()
    {
        var held = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var owner = new Thread(() =>
        {
            try { lock (_bakeLock) { held.Set(); release.Wait(5000); } }
            catch (Exception) { }
        }) { IsBackground = true, Name = "atlas lock check" };
        owner.Start();
        bool? result = null;
        if (held.Wait(5000))
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool asked = TryFaces(16f, 16f, ReadOnlySpan<float>.Empty, OffFrameOwner, out GlyphAtlas? face, out _, out _);
            long ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000 / System.Diagnostics.Stopwatch.Frequency;
            result = !asked && face == null && ms < 2000;
        }
        release.Set();
        if (result != null && owner.Join(5000)) { held.Dispose(); release.Dispose(); }
        return result;
    }
}
