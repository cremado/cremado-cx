using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>Footsteps on snow, soft terrain surfaces (terrain snow, sand, dirt, mud), and <c>CxFootprints</c>-forced
/// materials, plus splashes off rain-wet ground. Prints go into one world-tiling RGBA32F texture the CPU stamps into
/// with packed tile/kind tags and foot world height; splashes ride the rain-splash draw, gated on the GPU by the area
/// wetness map. ponytail: hook and draw share these arrays with no fence -- double-buffer if a render thread ever starts.</summary>
internal static unsafe partial class Weather
{
    /// <summary>Surface kind packed into <see cref="TrackTexel.Tag"/> (bits 20..22); matches <c>CX_TRACK_*</c> in <c>cx_wx_track.glsl</c>.</summary>
    internal enum PrintKind : byte
    {
        WeatherSnow = 0,
        Snow = 1,
        Sand = 2,
        Dirt = 3,
        Mud = 4,
        None = 255,
    }

    /// <summary>Texels across the track texture, and the metres it repeats over: 1.25 cm a texel. Pinned to
    /// <c>cx_wx_track</c>'s CX_TRACK_SIZE / CX_TRACK_PERIOD_M (<see cref="TrackSelfCheck"/>).</summary>
    internal const int TrackSize = 1024;
    internal const float TrackPeriodM = 12.8f;
    /// <summary>Bit-packing constants for <see cref="TrackTexel.Tag"/>, pinned to <c>cx_wx_track.glsl</c>.</summary>
    internal const int TrackTileBias = 512, TrackTileMask = 1023, TrackKindShift = 20, TrackKindMask = 7;
    /// <summary>Vertical tolerance (metres) between a fragment and a stamped foot height; pinned to <c>CX_TRACK_Z_TOL</c>.</summary>
    internal const float TrackZTol = 0.75f;
    /// <summary>Past the 0..15 budget, beside the other weather tiles (Weather.Shelter's units 23..25).</summary>
    internal const uint TrackUnit = 27;
    /// <summary>The sole, in metres along the heading: a toe lobe ahead of the foot's centre and a heel lobe
    /// behind it, each an ellipse (half-length along, half-width across).</summary>
    private const float ToeAt = 0.05f, ToeLen = 0.085f, ToeWide = 0.05f, HeelAt = -0.07f, HeelLen = 0.05f, HeelWide = 0.04f;
    /// <summary>Where the planted foot sits off the creature's centre: to one side, alternating per creature, and
    /// ahead, since a footfall is the leading foot coming down.</summary>
    private const float FootSide = 0.1f, FootAhead = 0.15f;
    /// <summary>Snow cover under which there is nothing to press a print into.</summary>
    private const float TrackMinSnow = 0.05f;
    /// <summary>Wetness under which a footfall throws nothing (the GPU's own per-point gate is finer).</summary>
    private const float FootMinWet = 0.05f;
    /// <summary>Footfalls the splash draw carries at once; CX_FOOT_MAX in <c>cx_wx_sphead</c>.</summary>
    internal const int FootMax = 16;
    /// <summary>Crowns one footfall throws; CX_FOOT_CROWNS in <c>cx_wx_spmain</c>.</summary>
    internal const int FootCrowns = 4;
    /// <summary>One foot crown's life and the spread of its births, seconds; CX_FOOT_LIFE / CX_FOOT_STAGGER.</summary>
    private const float FootLifeSec = 0.3f, FootStaggerSec = 0.06f;

    internal static Knob<bool> Tracks = null!;
    /// <summary>Whether the press range and the print read follow the camera's zoom (<see cref="TrackReachAt"/>).</summary>
    internal static readonly Knob<bool> TrackZoom;
    internal static Knob<float> TrackFill = null!, FootSplash = null!;

    private static TrackTexel[]? _track;
    /// <summary>Stamped texel rows not yet uploaded, in unwrapped texel coordinates; lo &gt; hi = none.</summary>
    private static int _trackLo = int.MaxValue, _trackHi = int.MinValue;
    /// <summary>The field's rows (0..<see cref="TrackSize"/>-1) a print touched since the last device copy, a bit a row: the
    /// copy sends those alone (16 KB a row), where a span from lo to hi holds every row between two walkers.</summary>
    private static readonly ulong[] _trackRows = new ulong[TrackSize / 64];
    /// <summary><see cref="TakeTrackRuns"/>'s reusable list: (first row, rows) per run.</summary>
    private static readonly List<(int Y, int N)> _trackRuns = new();
    private static long _trackEpoch = Stopwatch.GetTimestamp();
    /// <summary>Which foot each recent creature put down last and when, direct-mapped by id: a bucket that
    /// changes hands restarts its parity rather than sharing it.</summary>
    private struct PrintBound
    {
        public float MinX, MinY, MaxX, MaxY, FirstAt, LastAt;
    }

    private sealed class FootSideState
    {
        public const int BoundCap = 64;
        public readonly uint[] Id = new uint[SideBuckets];
        public readonly float[] At = new float[SideBuckets];
        public readonly PrintBound[] Bounds = new PrintBound[BoundCap];
        public ulong Bits;
        public float LastPrint = float.NegativeInfinity;
        public int BoundHead, BoundCount;

        /// <summary>Merges a newly stamped footprint AABB into the time-bucketed active-bounds ring with zero allocations.</summary>
        public void RecordBound(float minX, float minY, float maxX, float maxY, float now, float fill)
        {
            LastPrint = float.IsFinite(LastPrint) ? MathF.Max(LastPrint, now) : now;
            while (BoundCount > 0)
            {
                ref readonly PrintBound head = ref Bounds[BoundHead];
                if (now < head.LastAt || now - head.LastAt < fill) break;
                BoundHead = (BoundHead + 1) % BoundCap;
                BoundCount--;
            }
            float span = MathF.Max(fill * (1f / 48f), 0.25f);
            if (BoundCount > 0)
            {
                int tailIdx = (BoundHead + BoundCount - 1) % BoundCap;
                ref PrintBound tail = ref Bounds[tailIdx];
                if (now >= tail.FirstAt && now - tail.FirstAt < span)
                {
                    tail.MinX = MathF.Min(tail.MinX, minX);
                    tail.MinY = MathF.Min(tail.MinY, minY);
                    tail.MaxX = MathF.Max(tail.MaxX, maxX);
                    tail.MaxY = MathF.Max(tail.MaxY, maxY);
                    if (now > tail.LastAt) tail.LastAt = now;
                    return;
                }
            }
            if (BoundCount == BoundCap)
            {
                int nextHead = (BoundHead + 1) % BoundCap;
                ref readonly PrintBound old = ref Bounds[BoundHead];
                ref PrintBound dst = ref Bounds[nextHead];
                dst.MinX = MathF.Min(dst.MinX, old.MinX);
                dst.MinY = MathF.Min(dst.MinY, old.MinY);
                dst.MaxX = MathF.Max(dst.MaxX, old.MaxX);
                dst.MaxY = MathF.Max(dst.MaxY, old.MaxY);
                dst.FirstAt = MathF.Min(dst.FirstAt, old.FirstAt);
                dst.LastAt = MathF.Max(dst.LastAt, old.LastAt);
                BoundHead = nextHead;
                BoundCount--;
            }
            int slot = (BoundHead + BoundCount) % BoundCap;
            Bounds[slot] = new PrintBound
            {
                MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY,
                FirstAt = now, LastAt = now,
            };
            BoundCount++;
        }

        /// <summary>Clears recorded footfalls and print bounds in place without allocating on the weather hook path.</summary>
        public void Reset()
        {
            Array.Clear(Id);
            Array.Clear(At);
            Bits = 0;
            LastPrint = float.NegativeInfinity;
            BoundHead = 0;
            BoundCount = 0;
        }
    }
    private static FootSideState _side = new();
    private const int SideBuckets = 64;
    /// <summary>Seconds under which a creature's second footstep is the same footfall: the stock walk and run carry
    /// each <c>snd_footstep</c> event twice at one time, and a sprint steps every ~0.25 s.</summary>
    private const float SameStepSec = 0.12f;
    /// <summary>Metres from the camera's follow target a print may land: past it, it could only take a texel from
    /// a print nearer the player.</summary>
    private const float TrackRangeM = 24f;
    /// <summary>Upstream's fixed view depth (metres) past which the stage reads no print, and the fade under it
    /// for prints pressed into the surface itself: the read with <see cref="TrackZoom"/> off, its floor on.</summary>
    internal const float TrackFarM = 34f, TrackFadeM = 8f;
    /// <summary>Metres the read reaches past the farthest print the press range takes: a print's own reach and the
    /// spline's taps, with room to spare.</summary>
    private const float TrackFarPadM = 1f;
    /// <summary>The largest tangent of the half view angle the reach is worked at: past it a 45-degree tilt would
    /// see to the horizon.</summary>
    private const float TrackTanMax = 0.9f;
    /// <summary>xyz where a wet foot came down, w when (<see cref="TrackNow"/>'s clock); a ring.</summary>
    private static readonly Vector4[] _foot = new Vector4[FootMax];
    private static readonly Vector4[] _footLive = new Vector4[FootMax];
    private static int _footNext, _prints, _footSplashes;

    private static void DeclareTrackKnobs(out Knob<bool> zoom)
    {
        G.Section("Footsteps");
        Tracks = G.Toggle("tracks", "Footprints", true, Tier.Advanced,
                          help: "Presses footprints into snow, sand, dirt, and mud where creatures walk, which gradually fade over time.").AllowServer();
        FootSplash = G.Slider("footsplash", "Footstep splashes", 0f, 1f, 0.05f, 0.8f, tier: Tier.Advanced,
                              help: "Kicks up water splashes when creatures step through rain-wet ground or puddles. 0 turns splashes off.").AllowServer();
        G.Section("");
        TrackFill = G.Slider("trackfill", "Footprint refill time", 10f, 1800f, 10f, 240f, "s", Tier.ChatOnly,
                             help: "Seconds a footprint takes to fade or fill back in.").AllowServer();
        // our fork (#495): zoomed far out, steps in the snow left no print. A camera can zoom out to 34.46 m
        zoom = G.Toggle("trackzoom", "Footprints at every zoom", true, Tier.ChatOnly,
                        help: "Footprints are pressed and drawn wherever the camera shows them: the press range and the "
                            + "print read follow the camera's distance from your character. Off = v0.17.3's fixed reach: "
                            + "prints read to 34 m of view depth and pressed within 24 m of you, so zoomed far out the "
                            + "snow around your character stays unmarked. Live.").AllowServer();
    }

    /// <summary>Seconds since the area edge: the clock prints and foot splashes are stamped in.</summary>
    private static float TrackNow => HeldInputs.S.TrackNow > 0f ? HeldInputs.S.TrackNow : (float)((Stopwatch.GetTimestamp() - _trackEpoch) / (double)Stopwatch.Frequency);

    /// <summary>Per-row <c>surfacemat.2da</c> footprint classification cache, keyed by the live <c>C2DA*</c> pointer
    /// so custom module tables are honoured with zero per-footstep allocations.</summary>
    private sealed class SurfaceMatCacheState
    {
        public const int Cap = 64;
        public IntPtr Table, ColLabel, ColName, ColSound;
        public readonly byte[] Known = new byte[Cap];
        public readonly PrintKind[] Kind = new PrintKind[Cap];

        public void Reset(IntPtr table)
        {
            Table = table;
            Array.Clear(Known);
        }
    }
    private static readonly SurfaceMatCacheState _surfCache = new();

    /// <summary>Classify a <c>surfacemat.2da</c> row from its <c>Label</c>, <c>Name</c> and <c>Sound</c> text.</summary>
    internal static PrintKind ClassifySurfaceText(ReadOnlySpan<char> label, ReadOnlySpan<char> name, ReadOnlySpan<char> sound)
        => (PrintKind)RustHost.P18EnvTrackClassifySurfaceText(label, name, sound);

    /// <summary>Stock <c>surfacemat.2da</c> fallback used only when the live 2DA table is unreachable.</summary>
    private static PrintKind StockSurfacePrintKind(int surface)
        => (PrintKind)RustHost.P18EnvTrackStockSurfaceKind(surface);

    /// <summary>Footprint kind for <c>surfacemat.2da</c> row <paramref name="surface"/>, read from the live table when
    /// reachable (cached per row, zero allocation) so custom <c>surfacemat.2da</c> layouts never conflict.</summary>
    internal static PrintKind SurfacePrintKind(int surface)
    {
        if (surface < 0) return PrintKind.None;
        IntPtr tables = _wetArmed ? StepTables() : IntPtr.Zero;
        IntPtr surf2da = tables == IntPtr.Zero || EngineLayout.TwoDimSurfaceMat == 0 ? IntPtr.Zero : new CTwoDimArrays(tables).SurfaceMat;
        if (surf2da == IntPtr.Zero) return StockSurfacePrintKind(surface);
        if (_surfCache.Table != surf2da) _surfCache.Reset(surf2da);
        if ((uint)surface < SurfaceMatCacheState.Cap && _surfCache.Known[surface] != 0)
            return _surfCache.Kind[surface];
        Span<char> lblBuf = stackalloc char[64], nameBuf = stackalloc char[64], sndBuf = stackalloc char[16];
        int nLbl = ReadCellChars(surf2da, surface, _surfCache.ColLabel, lblBuf);
        int nName = ReadCellChars(surf2da, surface, _surfCache.ColName, nameBuf);
        int nSnd = ReadCellChars(surf2da, surface, _surfCache.ColSound, sndBuf);
        PrintKind kind = ClassifySurfaceText(lblBuf[..nLbl], nameBuf[..nName], sndBuf[..nSnd]);
        if ((uint)surface < SurfaceMatCacheState.Cap)
        {
            _surfCache.Kind[surface] = kind;
            _surfCache.Known[surface] = 1;
        }
        return kind;
    }

    /// <summary>Resolve which footprint kind (if any) a footfall stamps, combining material <c>CxFootprints</c>
    /// overrides, lying weather snow, and soft <c>surfacemat.2da</c> terrain surfaces.</summary>
    internal static PrintKind ResolvePrintKind(bool open, int surface, FootprintMode mtrOverride)
    {
        if (mtrOverride == FootprintMode.Off) return PrintKind.None;
        bool weatherSnow = !_off && Enabled.V && open && _snow > TrackMinSnow && SnowStrength.V > 0f;
        PrintKind surfKind = SurfacePrintKind(surface);
        return (PrintKind)RustHost.P18EnvTrackResolvePrintKind(weatherSnow, (byte)surfKind, (byte)mtrOverride);
    }

    /// <summary>Walkmesh surface row directly under <paramref name="footPos"/>, or <paramref name="fallback"/> when no
    /// live area is attached (self-checks).</summary>
    private static int SurfaceAt(IntPtr areaPtr, Vector3 footPos, int fallback)
    {
        if (areaPtr == IntPtr.Zero || !_wetArmed) return fallback;
        Vec3 v = new() { X = footPos.X, Y = footPos.Y, Z = footPos.Z };
        return EngineFn.AreaGetSurfaceMaterial(areaPtr, VectorArg.Of(&v));
    }

    /// <summary>A foot coming down at a creature at <paramref name="p"/> facing <paramref name="facing"/>: a print on
    /// lying snow, soft ground, or a <c>CxFootprints</c>-forced material, and a splash while rain-wet under open sky.
    /// Split from the engine read so self-checks can drive it directly.</summary>
    private static void FootDown(Vector3 p, Vector2 facing, uint id, float now, bool open, in PrintShape shape,
                                 int surface = -1, IntPtr areaPtr = default)
    {
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return;
        Vector2 h = Heading(facing);
        if (!Footfall(id, now, out bool right)) return;
        Vector2 at = new Vector2(p.X, p.Y) + h * FootAhead + new Vector2(h.Y, -h.X) * (right ? FootSide : -FootSide);
        Vector3 footPos = new(at, p.Z);
        int surf = SurfaceAt(areaPtr, footPos, surface);
        PrintKind kind = ResolvePrintKind(open, surf, AlloyRenderer.FootprintOverrideAt(footPos));
        bool weatherOn = !_off && Enabled.V;
        if (weatherOn && kind != PrintKind.None && PressInto(at, p.Z, h, now, in shape, kind)) _prints++;
        if (kind == PrintKind.Dirt || kind == PrintKind.Sand) ThrowDust(footPos, h, kind, open, shape.Reach / HumanSole.Reach);
        if (weatherOn && open) ThrowSplash(footPos, now);
    }

    /// <summary>The unit heading <paramref name="facing"/> points along; +y when it points nowhere.</summary>
    private static Vector2 Heading(Vector2 facing) => facing.LengthSquared() > 1e-6f ? Vector2.Normalize(facing) : Vector2.UnitY;

    /// <summary>Whether creature <paramref name="id"/>'s step at <paramref name="now"/> is a new footfall, and which
    /// side it comes down on: a second event inside <see cref="SameStepSec"/> is the same one.</summary>
    private static bool Footfall(uint id, float now, out bool right)
    {
        int bit = RustHost.P18EnvFootSideBucket(id);
        FootSideState fs = _side;
        right = false;
        if (fs.Id[bit] != id) { fs.Id[bit] = id; fs.Bits &= ~(1UL << bit); }
        else if (now - fs.At[bit] < SameStepSec) return false;
        fs.At[bit] = now;
        fs.Bits ^= 1UL << bit;
        right = ((fs.Bits >> bit) & 1) != 0;
        return true;
    }

    /// <summary>Presses <paramref name="shape"/> of <paramref name="kind"/> at <paramref name="at"/> and height
    /// <paramref name="footZ"/> while tracks are enabled and the spot is in range of the camera's follow target.</summary>
    private static bool PressInto(Vector2 at, float footZ, Vector2 h, float now, in PrintShape shape, PrintKind kind)
    {
        Vector2 focus = FrameInputs.HasFocus ? new Vector2(FrameInputs.Focus.X, FrameInputs.Focus.Y) : at;
        // the range follows the camera's zoom (TrackReachAt); upstream's 24 m with weather.trackzoom off
        if (_track == null || !Tracks.V || kind == PrintKind.None || Vector2.Distance(at, focus) >= TrackReach().Range) return false;
        float fill = MathF.Max(TrackFill.V, 1e-3f);
        // this print's own rows, so two walkers far apart send two short runs, not the span between them
        int lo = int.MaxValue, hi = int.MinValue;
        Print(_track, at, h, now, 1f / fill, focus, ref lo, ref hi, in shape, footZ, kind);
        TrackTouched(lo, hi);
        float pad = shape.Reach + 0.10f;
        _side.RecordBound(at.X - pad, at.Y - pad, at.X + pad, at.Y + pad, now, fill);
        return true;
    }

    /// <summary>Presses a rasterized ground-contact depth grid spanning unwrapped texels <c>[gx0..gx0+w)</c> by
    /// <c>[gy0..gy0+h)</c> at height <paramref name="footZ"/> into the track field while tracks are enabled and
    /// <paramref name="at"/> is in range of the camera's follow target.</summary>
    private static bool PressRaster(int gx0, int gy0, int w, int h, ReadOnlySpan<float> grid,
                                    Vector2 at, float footZ, float now, PrintKind kind)
    {
        Vector2 focus = FrameInputs.HasFocus ? new Vector2(FrameInputs.Focus.X, FrameInputs.Focus.Y) : at;
        if (_track == null || !Tracks.V || kind == PrintKind.None || w <= 0 || h <= 0 || Vector2.Distance(at, focus) >= TrackReach().Range)
            return false;
        const float tpm = TrackSize / TrackPeriodM;
        float rate = 1f / MathF.Max(TrackFill.V, 1e-3f);
        bool stamped = false;
        int lo = int.MaxValue, hi = int.MinValue;
        for (int ry = 0; ry < h; ry++)
        {
            int gy = gy0 + ry;
            int row = ry * w;
            for (int rx = 0; rx < w; rx++)
            {
                float d = grid[row + rx];
                if (d <= 0.01f) continue;
                stamped |= StampTexel(_track, gx0 + rx, gy, d, now, rate, focus, ref lo, ref hi, footZ, kind);
            }
        }
        if (!stamped) return false;
        StampHaloBox(_track, gx0, gy0, gx0 + w - 1, gy0 + h - 1, now, ref lo, ref hi);
        TrackTouched(lo, hi);
        const float pad = 0.10f;
        _side.RecordBound(gx0 / tpm - pad, gy0 / tpm - pad, (gx0 + w) / tpm + pad, (gy0 + h) / tpm + pad,
                          now, MathF.Max(TrackFill.V, 1e-3f));
        return true;
    }

    /// <summary>One print's unwrapped rows (none when <paramref name="hi"/> &lt; <paramref name="lo"/>), owed to the device copy.</summary>
    private static void TrackTouched(int lo, int hi)
    {
        if (hi < lo) return;
        _trackLo = Math.Min(_trackLo, lo);
        _trackHi = Math.Max(_trackHi, hi);
        MarkTrackRows(_trackRows, lo, hi);
    }

    /// <summary>The press range round the follow target and the view depth the stage reads prints to, for an eye
    /// <paramref name="eye"/> metres from it, a half view angle of tangent <paramref name="tanHalf"/> and a frame
    /// <paramref name="aspect"/> wide: v0.17.3's 24 m and 34 m when off or unknown, else at least those.</summary>
    internal static (float Range, float Far) TrackReachAt(bool on, float eye, float tanHalf, float aspect)
    {
        if (!on || !(eye > 0f) || !(tanHalf > 0f) || !(aspect > 0f) || !float.IsFinite(eye + tanHalf + aspect))
            return (TrackRangeM, TrackFarM);
        // The ground a 45-degree tilt shows ends at the frame's far corners, eye * t * sqrt(a^2 + 2) / (1 - t) from the
        // target (a steeper tilt shows less); every print within that range sits within eye + range of the eye.
        float t = MathF.Min(tanHalf, TrackTanMax);
        float range = MathF.Max(TrackRangeM, eye * t * MathF.Sqrt(aspect * aspect + 2f) / (1f - t));
        return (range, MathF.Max(TrackFarM, eye + range + TrackFarPadM));
    }

    /// <summary><see cref="TrackReachAt"/> for this frame's world camera and what it follows.</summary>
    private static (float Range, float Far) TrackReach()
    {
        float p11 = FrameInputs.HasPerspective ? FrameInputs.SceneCamP11 : 0f;
        return TrackReachAt(TrackZoom.V, TrackEyeM(), p11 > 0f ? 1f / p11 : 0f, FrameInputs.CamAspect);
    }

    /// <summary>Metres from the world camera's eye to the player, the zoom the reach is worked at: to the focus the
    /// press range is measured from, else (shadows off) to what the camera follows; 0 while neither is known.</summary>
    private static float TrackEyeM()
    {
        if (!FrameInputs.HasCamera) return 0f;
        if (FrameInputs.HasFocus) return Vector3.Distance(FrameInputs.CameraPos, FrameInputs.Focus);
        Db.DbId cam = SceneInputs.DbWorldCamera;
        Db.DbId follow = Db.SceneDb.Cameras.Valid(cam) ? Db.SceneDb.CamFollow[cam.Index] : default;
        return Db.SceneDb.Objects.Valid(follow) ? Vector3.Distance(FrameInputs.CameraPos, Db.SceneDb.ObjPos[follow.Index]) : 0f;
    }

    /// <summary>Throws a footfall's splash at <paramref name="at"/> while the ground shows wet.</summary>
    private static void ThrowSplash(Vector3 at, float now)
    {
        if (FootSplash.V <= 0f || WetShown <= FootMinWet) return;
        _foot[_footNext] = new Vector4(at, now);
        _footNext = RustHost.P18EnvFootRingNext(_footNext);
    }

    /// <summary>A print's outline: a toe lobe and a heel lobe, each an ellipse centred <c>At</c> metres along the
    /// heading, <c>Len</c> long and <c>Wide</c> across (half-sizes). A pad is both lobes on one centre.</summary>
    internal readonly record struct PrintShape(float ToeAt, float ToeLen, float ToeWide, float HeelAt, float HeelLen, float HeelWide)
    {
        /// <summary>Metres from the centre past which no lobe reaches.</summary>
        public float Reach => MathF.Max(MathF.Max(ToeAt + ToeLen, HeelLen - HeelAt), MathF.Max(ToeWide, HeelWide));
        /// <summary>A pad <paramref name="len"/> long and <paramref name="wide"/> across (half-sizes), on the foot's centre.</summary>
        public static PrintShape Pad(float len, float wide) => new(0f, len, wide, 0f, len, wide);
        /// <summary>This shape <paramref name="k"/> times its size, about the same centre.</summary>
        public PrintShape Scaled(float k) => new(ToeAt * k, ToeLen * k, ToeWide * k, HeelAt * k, HeelLen * k, HeelWide * k);
    }

    /// <summary>A human sole, toe and heel: the stamp a creature with no foot geometry presses.</summary>
    private static readonly PrintShape HumanSole = new(ToeAt, ToeLen, ToeWide, HeelAt, HeelLen, HeelWide);
    /// <summary>A medium creature's hoof mark: a short pad a little longer than it is wide.</summary>
    private static readonly PrintShape HoofMark = PrintShape.Pad(0.06f, 0.05f);
    /// <summary>A medium creature's round pad, the stamp of a footstep type that is neither hoof nor normal.</summary>
    private static readonly PrintShape RoundPadMark = PrintShape.Pad(0.09f, 0.09f);
    /// <summary>footstepsounds.2da rows whose stand-in stamp is a sole, and those whose stamp is a hoof mark.</summary>
    private const int FootNormal = 0, FootHoof = 4, FootHorse = 17;
    /// <summary>A stamp's scale per appearance.2da SIZECATEGORY, tiny (1) to huge (5); an unread size (0) is medium.</summary>
    private static ReadOnlySpan<float> SizeScale => [1f, 0.6f, 0.8f, 1f, 1.25f, 1.5f];

    /// <summary>The stand-in stamp of a creature whose body gives no feet: chosen by its footstep type, sized by its
    /// size category.</summary>
    private static PrintShape Stamp(in StepFacts s)
    {
        int type = s.OwnType != -1 ? s.OwnType : s.AppearanceType;
        float k = SizeScale[Math.Clamp(s.Size, 0, SizeScale.Length - 1)];
        PrintShape shape = type switch { FootNormal => HumanSole, FootHoof or FootHorse => HoofMark, _ => RoundPadMark };
        return shape.Scaled(k);
    }

    /// <summary><paramref name="shape"/>'s depth, 0..1, at <paramref name="rel"/> metres from the foot's centre along heading
    /// <paramref name="h"/> (unit): toe and heel lobes smoothly joined across the arch, beveled over the outer 60%.</summary>
    internal static float PrintDepth(Vector2 rel, Vector2 h, in PrintShape shape)
        => RustHost.P18EnvTrackPrintDepth(rel, h, new RustP18PrintShape
        {
            ToeAt = shape.ToeAt, ToeLen = shape.ToeLen, ToeWide = shape.ToeWide,
            HeelAt = shape.HeelAt, HeelLen = shape.HeelLen, HeelWide = shape.HeelWide,
        });

    /// <summary>Pack tile repeat (<paramref name="tx"/>, <paramref name="ty"/>) and <paramref name="kind"/> into one
    /// exact float32 tag matching <c>cx_wx_track.glsl</c>.</summary>
    internal static float PackTag(int tx, int ty, PrintKind kind)
        => RustHost.P18EnvTrackPackTagF32(tx, ty, (byte)kind);

    /// <summary>Unpack <see cref="TrackTexel.Tag"/> back into tile repeat and surface kind.</summary>
    internal static void UnpackTag(float tagFloat, out int tx, out int ty, out PrintKind kind)
    {
        RustP18TrackTagUnpacked u = RustHost.P18EnvTrackUnpackTagF32(tagFloat);
        tx = u.Tx;
        ty = u.Ty;
        kind = (PrintKind)u.Kind;
    }

    /// <summary>Stamp one print of <paramref name="shape"/> into <paramref name="t"/>. A texel of the same tile repeat
    /// and height layer takes it where it is at least as deep as what the texel still shows; one holding another repeat
    /// or height layer takes it only when that print has faded or lies farther from <paramref name="focus"/>, so a step
    /// one period away never erases the trail at the player's feet. The rows touched widen <paramref name="lo"/>..<paramref name="hi"/>.</summary>
    internal static void Print(TrackTexel[] t, Vector2 at, Vector2 h, float now, float rate, Vector2 focus, ref int lo, ref int hi,
                               in PrintShape shape, float footZ = 0f, PrintKind kind = PrintKind.WeatherSnow)
    {
        int pLo = int.MaxValue, pHi = int.MinValue;
        RustHost.P18EnvTrackPrintShape(
            MemoryMarshal.Cast<TrackTexel, RustP18TrackTexel>(t.AsSpan()),
            at, h, now, rate, focus,
            new RustP18PrintShape
            {
                ToeAt = shape.ToeAt, ToeLen = shape.ToeLen, ToeWide = shape.ToeWide,
                HeelAt = shape.HeelAt, HeelLen = shape.HeelLen, HeelWide = shape.HeelWide,
            },
            footZ, (byte)kind, ref pLo, ref pHi);
        if (pLo > pHi) return;
        const float tpm = TrackSize / TrackPeriodM;
        float cxF = MathF.Floor(at.X * tpm);
        if (float.IsFinite(cxF) && MathF.Abs(cxF) <= 5e5f)
        {
            int cx = (int)cxF;
            int r = (int)MathF.Min(MathF.Ceiling(shape.Reach * tpm) + 1f, 256f);
            StampHaloBox(t, cx - r, pLo, cx + r, pHi, now, ref pLo, ref pHi);
        }
        if (pLo < lo) lo = pLo;
        if (pHi > hi) hi = pHi;
    }

    /// <summary>Marks a 1-texel sentinel halo (<c>Depth = -1</c>) around every texel stamped at <paramref name="now"/>
    /// inside <c>[x0..x1] x [y0..y1]</c>, only into untouched (<c>Depth == 0</c>) neighbors so real depth is never
    /// overwritten. Lets <c>CxTrack</c> early-out after one center fetch with zero 3x3 B-spline edge clipping.</summary>
    private static void StampHaloBox(TrackTexel[] t, int x0, int y0, int x1, int y1, float now, ref int lo, ref int hi)
    {
        const int mask = TrackSize - 1;
        for (int gy = y0; gy <= y1; gy++)
        {
            int ly = gy & mask;
            int row = ly * TrackSize;
            for (int gx = x0; gx <= x1; gx++)
            {
                int lx = gx & mask;
                ref readonly TrackTexel e = ref t[row + lx];
                if (!(e.Depth > 0f) || e.Stamp != now) continue;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ngy = gy + dy;
                    int nrow = ((ly + dy) & mask) * TrackSize;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        ref TrackTexel n = ref t[nrow + ((lx + dx) & mask)];
                        if (n.Depth == 0f)
                        {
                            n.Depth = -1f;
                            if (ngy < lo) lo = ngy;
                            if (ngy > hi) hi = ngy;
                        }
                    }
                }
            }
        }
    }

    /// <summary>Stamps one unwrapped texel (<paramref name="gx"/>, <paramref name="gy"/>) at depth <paramref name="d"/>,
    /// honouring tile-repeat, height-layer, and focus-distance ownership. Returns true when the texel was written.</summary>
    private static bool StampTexel(TrackTexel[] t, int gx, int gy, float d, float now, float rate, Vector2 focus,
                                   ref int lo, ref int hi, float footZ, PrintKind kind)
        => RustHost.P18EnvTrackStampTexel(
            MemoryMarshal.Cast<TrackTexel, RustP18TrackTexel>(t.AsSpan()),
            gx, gy, d, now, rate, focus, footZ, (byte)kind, ref lo, ref hi);

    /// <summary>What texel <paramref name="e"/> shows to a point in tile (<paramref name="tx"/>, <paramref name="ty"/>)
    /// at height <paramref name="worldZ"/>: <c>CxTrackTexel</c>'s read, on the CPU.</summary>
    private static float TexelShows(in TrackTexel e, int tx, int ty, float worldZ, float now, float rate)
        => RustHost.P18EnvTrackTexelShows(
            new RustP18TrackTexel { Depth = e.Depth, Stamp = e.Stamp, Tag = e.Tag, FootZ = e.FootZ },
            tx, ty, worldZ, now, rate);

    private static int FloorDiv(int g) => RustHost.P18EnvTrackFloorDiv(g);

    /// <summary>Marks unwrapped texel rows <paramref name="lo"/>..<paramref name="hi"/> (one print's) in <paramref name="rows"/>,
    /// folded into the field's own rows as <see cref="TrackRowSpans"/> wraps them.</summary>
    internal static void MarkTrackRows(ulong[] rows, int lo, int hi)
    {
        TrackRowSpans(lo, hi, false, TrackSize, out int y0, out int h0, out int y1, out int h1);
        for (int r = y0; r < y0 + h0; r++) rows[r >> 6] |= 1UL << (r & 63);
        for (int r = y1; r < y1 + h1; r++) rows[r >> 6] |= 1UL << (r & 63);
    }

    /// <summary><paramref name="rows"/>' marked rows as runs, lowest first, into <paramref name="runs"/>; the marks are cleared.</summary>
    internal static void TakeTrackRuns(ulong[] rows, List<(int Y, int N)> runs)
    {
        runs.Clear();
        int start = -1;
        for (int r = 0; r <= TrackSize; r++)
        {
            bool on = r < TrackSize && (rows[r >> 6] & (1UL << (r & 63))) != 0;
            if (on && start < 0) start = r;
            else if (!on && start >= 0) { runs.Add((start, r - start)); start = -1; }
        }
        Array.Clear(rows);
    }

    /// <summary>Single 2D-to-1D texel lookup inside the repeating <see cref="TrackSize"/>² track field.</summary>
    private static ref TrackTexel TexelAt(TrackTexel[] t, int gx, int gy, int tx, int ty)
        => ref t[(gy - ty * TrackSize) * TrackSize + gx - tx * TrackSize];

    /// <summary>The print depth a point shows, nearest texel: the self-check's read of what the stage will see.</summary>
    private static float TrackAt(TrackTexel[] t, Vector2 p, float now, float rate, float worldZ = 0f)
    {
        const float tpm = TrackSize / TrackPeriodM;
        int gx = (int)MathF.Floor(p.X * tpm), gy = (int)MathF.Floor(p.Y * tpm), tx = FloorDiv(gx), ty = FloorDiv(gy);
        return TexelShows(in TexelAt(t, gx, gy, tx, ty), tx, ty, worldZ, now, rate);
    }

    /// <summary>The print kind stored at <paramref name="p"/> (nearest texel), or <see cref="PrintKind.None"/> when nothing shows there.</summary>
    private static PrintKind TrackKindAt(TrackTexel[] t, Vector2 p, float now, float rate, float worldZ = 0f)
    {
        const float tpm = TrackSize / TrackPeriodM;
        int gx = (int)MathF.Floor(p.X * tpm), gy = (int)MathF.Floor(p.Y * tpm), tx = FloorDiv(gx), ty = FloorDiv(gy);
        ref TrackTexel e = ref TexelAt(t, gx, gy, tx, ty);
        if (TexelShows(in e, tx, ty, worldZ, now, rate) <= 0f) return PrintKind.None;
        UnpackTag(e.Tag, out _, out _, out PrintKind kind);
        return kind;
    }

    /// <summary>Per lit bind: the print field is allocated once tracks are active, never inside the footstep hook.
    /// Nothing stamped reads as no print through <c>uWxRun.w</c>.</summary>
    private static void BindTracks()
    {
        if (_track == null && Tracks.V && !_off && Enabled.V) _track = new TrackTexel[TrackSize * TrackSize];
    }

    /// <summary><c>uWxRun.zw</c>: the stamp clock now, and the refill rate (0 = no live prints to read).</summary>
    private static Vector2 TrackUniform(bool on) => TrackUniformAt(on, TrackNow);

    private static Vector2 TrackUniformAt(bool on, float now)
    {
        float fill = MathF.Max(TrackFill.V, 1e-3f);
        return on && Tracks.V && _track != null && float.IsFinite(_side.LastPrint) && now >= _side.LastPrint && now - _side.LastPrint < fill
            ? new(now, 1f / fill) : default;
    }

    /// <summary><c>uTrackBounds</c>: world-XY AABB enclosing all active footprints, or an inverted empty box
    /// (<c>min &gt; max</c>) when none are active so distant snow fragments skip the 4 track texel fetches.</summary>
    private static Vector4 TrackBoundsUniform(bool on) => TrackBoundsUniformAt(on, TrackNow);

    private static Vector4 TrackBoundsUniformAt(bool on, float now)
    {
        float fill = MathF.Max(TrackFill.V, 1e-3f);
        FootSideState fs = _side;
        if (!on || !Tracks.V || _track == null || !float.IsFinite(fs.LastPrint) || now < fs.LastPrint || fs.BoundCount == 0
            || now - fs.LastPrint >= fill)
            return new(1f, 1f, -1f, -1f);
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i < fs.BoundCount; i++)
        {
            ref readonly PrintBound b = ref fs.Bounds[(fs.BoundHead + i) % FootSideState.BoundCap];
            if (now < b.FirstAt || now - b.LastAt >= fill) continue;
            minX = MathF.Min(minX, b.MinX);
            minY = MathF.Min(minY, b.MinY);
            maxX = MathF.Max(maxX, b.MaxX);
            maxY = MathF.Max(maxY, b.MaxY);
        }
        return float.IsFinite(minX) ? new(minX, minY, maxX, maxY) : new(1f, 1f, -1f, -1f);
    }

    /// <summary>The footfalls still throwing water, compacted into <see cref="_footLive"/> with w = their age.</summary>
    private static int FootLive(float now)
        => RustHost.P18EnvTrackFootLive(_foot, now, FootSplash.V > 0f, _footLive);

    /// <summary>The area edge: its prints and its splashes stay behind, and the clock restarts.</summary>
    private static void TrackReset()
    {
        if (_track != null) Array.Clear(_track);
        _vks.TrackAll = true; _trackLo = int.MaxValue; _trackHi = int.MinValue; Array.Clear(_trackRows);
        _trackEpoch = Stopwatch.GetTimestamp();
        _side.Reset();
        Array.Fill(_foot, new Vector4(0f, 0f, 0f, float.NegativeInfinity));
    }

    private static string TrackStats()
    {
        (float range, float far) = TrackReach();
        return $", {_prints} prints, {_footSplashes} foot splashes{WetStepStats()}, prints pressed within {range:F0} m and read to {far:F0} m";
    }

    /// <summary>The library the lit splice reads the prints through.</summary>
    internal static string TrackLib => ShaderSource.Get("cx_wx_track.glsl");

    /// <summary>A print is shaped like a sole and lies along the heading; it is read back only in its own tile
    /// repeat and fades out over the refill time; consecutive steps alternate feet, a doubled event counting as
    /// one; a dry or snowless footfall leaves nothing; and the GLSL sizes are the C# ones.</summary>
    private static void TrackSelfCheck(Checker check)
    {
        Vector2 h = Vector2.UnitX, side = new(0f, -1f);
        check.Expect(PrintDepth(new Vector2(ToeAt, 0f), h, in HumanSole) > 0.99f && PrintDepth(new Vector2(HeelAt, 0f), h, in HumanSole) > 0.99f
          && PrintDepth(side * 0.08f, h, in HumanSole) == 0f && PrintDepth(h * 0.12f, h, in HumanSole) > 0f,
          "a print is a sole: deep at toe and heel, longer along the heading than across it");
        float arch = 1f;
        for (float a = HeelAt; a <= ToeAt; a += 0.001f) arch = MathF.Min(arch, PrintDepth(h * a, h, in HumanSole));
        check.Expect(arch > 0.1f, $"a sole is one print: its arch between heel and toe is pressed ({arch:F3} at its shallowest)");
        check.Expect(Stamp(new StepFacts(default, h, 1, true, FootNormal, FootHoof, 3, false, default)) == HumanSole,
          "a creature's own footstep type picks its stamp over its appearance's");
        check.Expect(Stamp(new StepFacts(default, h, 1, true, -1, FootHoof, 3, false, default)) == HoofMark
          && Stamp(new StepFacts(default, h, 1, true, -1, FootHorse, 3, false, default)) == HoofMark,
          "a medium hoof or horse type stamps the hoof mark, not the round pad");
        check.Expect(Stamp(new StepFacts(default, h, 1, true, -1, FootNormal, 3, false, default)) == HumanSole,
          "a medium normal walker stamps today's sole at its own size");
        var t = new TrackTexel[TrackSize * TrackSize];
        int lo = int.MaxValue, hi = int.MinValue;
        Vector2 at = new(5.03f, 7.01f);
        Print(t, at, h, 10f, 0.01f, at, ref lo, ref hi, in HumanSole);
        check.Expect(TrackAt(t, at + h * ToeAt, 10f, 0.01f) > 0.8f && TrackAt(t, at + new Vector2(TrackPeriodM, 0f), 10f, 0.01f) == 0f,
          "a print reads back where it was pressed and not one tile period away");
        check.Expect(TrackAt(t, at + h * ToeAt, 60f, 0.01f) is > 0.3f and < 0.6f && TrackAt(t, at + h * ToeAt, 111f, 0.01f) == 0f,
          "a print fills back in over the refill time");
        check.Expect(lo <= (int)MathF.Floor(at.Y * TrackSize / TrackPeriodM) && hi >= lo && hi - lo < 16,
          $"only the print's own rows are marked for upload ({lo}..{hi})");
        int haloCount = 0;
        const float checkTpm = TrackSize / TrackPeriodM;
        int atGx = (int)MathF.Floor(at.X * checkTpm), atGy = (int)MathF.Floor(at.Y * checkTpm);
        for (int dy = -12; dy <= 12; dy++)
            for (int dx = -16; dx <= 16; dx++)
            {
                TrackTexel txel = t[((atGy + dy) & (TrackSize - 1)) * TrackSize + ((atGx + dx) & (TrackSize - 1))];
                if (txel.Depth == -1f) haloCount++;
            }
        check.Expect(haloCount > 0 && TrackAt(t, at + side * 0.08f, 10f, 0.01f) == 0f,
          $"a stamped print rings itself with a -1 sentinel halo ({haloCount} texels) that still reads 0 depth");
        Print(t, new Vector2(0.02f, 0.02f), h, 10f, 0.01f, new Vector2(0.02f, 0.02f), ref lo, ref hi, in HumanSole);
        check.Expect(TrackAt(t, new Vector2(-0.04f, 0.02f), 10f, 0.01f) > 0.5f,
          "a print straddling the tile edge lands on both sides of it");
        int lo2 = int.MaxValue, hi2 = int.MinValue;
        Print(t, at + new Vector2(TrackPeriodM, 0f), h, 11f, 0.01f, at, ref lo2, ref hi2, in HumanSole);
        check.Expect(TrackAt(t, at + h * ToeAt, 11f, 0.01f) > 0.8f && hi2 < lo2,
          "a step one period away does not take the texels of a live print nearer the player");
        Print(t, at + new Vector2(TrackPeriodM, 0f), h, 11f, 0.01f, at + new Vector2(TrackPeriodM, 0f), ref lo2, ref hi2, in HumanSole);
        check.Expect(TrackAt(t, at + new Vector2(TrackPeriodM, 0f) + h * ToeAt, 11f, 0.01f) > 0.8f,
          "...but does once the player stands nearer it");
        // Fork (#478): only the rows a print touched go to the device, as runs of texture rows, lowest first; a print
        // across the field's wrap is two runs, the marks clear once taken, and a span as tall as the field is all of it.
        var rowMarks = new ulong[TrackSize / 64];
        var rowRuns = new List<(int Y, int N)>();
        MarkTrackRows(rowMarks, 10, 20);
        MarkTrackRows(rowMarks, 500, 505);
        MarkTrackRows(rowMarks, TrackSize - 3, TrackSize + 2);
        TakeTrackRuns(rowMarks, rowRuns);
        check.Expect(rowRuns.Count == 4 && rowRuns[0] == (0, 3) && rowRuns[1] == (10, 11) && rowRuns[2] == (500, 6)
                     && rowRuns[3] == (TrackSize - 3, 3) && Array.TrueForAll(rowMarks, w => w == 0UL),
          $"a print's rows go up as runs, wrapped at the field's edge and cleared once taken ({string.Join(", ", rowRuns)})");
        MarkTrackRows(rowMarks, -7, TrackSize - 8);
        TakeTrackRuns(rowMarks, rowRuns);
        check.Expect(rowRuns.Count == 1 && rowRuns[0] == (0, TrackSize), $"a span as tall as the field sends all of it ({string.Join(", ", rowRuns)})");
        check.Expect(TrackLib.Contains($"const int CX_TRACK_SIZE = {TrackSize};") && GlslConst(TrackLib, "CX_TRACK_PERIOD_M") == TrackPeriodM
          && TrackLib.Contains($"const int CX_TRACK_TILE_BIAS = {TrackTileBias};")
          && TrackLib.Contains($"const int CX_TRACK_TILE_MASK = {TrackTileMask};")
          && TrackLib.Contains($"const int CX_TRACK_KIND_SHIFT = {TrackKindShift};")
          && GlslConst(TrackLib, "CX_TRACK_Z_TOL") == TrackZTol
          && TrackLib.Contains($"layout(binding = {TrackUnit}) uniform sampler2D uWxTrack;"),
          "the stage reads the track texture at the size, period, tag packing, z tolerance and unit it is stamped at");

        // Packed tag round-trip through float32 across signed tiles and every PrintKind
        bool tagOk = true;
        foreach (int tx in (int[])[-128, -1, 0, 1, 255])
            foreach (int ty in (int[])[-128, -1, 0, 1, 255])
                foreach (PrintKind k in (PrintKind[])[PrintKind.WeatherSnow, PrintKind.Snow, PrintKind.Sand, PrintKind.Dirt, PrintKind.Mud])
                {
                    UnpackTag(PackTag(tx, ty, k), out int ux, out int uy, out PrintKind uk);
                    tagOk &= ux == tx && uy == ty && uk == k;
                }
        check.Expect(tagOk, "packed tile and print-kind tags round-trip cleanly through float32");

        // Vertical Z isolation: prints at ground level never bleed onto a roof or deck above/below
        var tz = new TrackTexel[TrackSize * TrackSize];
        int zlo = int.MaxValue, zhi = int.MinValue;
        Print(tz, at, h, 10f, 0.01f, at, ref zlo, ref zhi, in HumanSole, footZ: 0f, kind: PrintKind.Sand);
        check.Expect(TrackAt(tz, at + h * ToeAt, 10f, 0.01f, worldZ: 0.2f) > 0.8f
          && TrackKindAt(tz, at + h * ToeAt, 10f, 0.01f, worldZ: 0.2f) == PrintKind.Sand
          && TrackAt(tz, at + h * ToeAt, 10f, 0.01f, worldZ: 3.0f) == 0f
          && TrackAt(tz, at + h * ToeAt, 10f, 0.01f, worldZ: -3.0f) == 0f,
          "a print reads back near its foot height and never bleeds onto a roof or floor above or below");

        // Dynamic surfacemat.2da classification (stock and custom rows)
        check.Expect(ClassifySurfaceText("Snow", "Snow", "SW") == PrintKind.Snow
          && ClassifySurfaceText("DeepSnow", "****", "SW") == PrintKind.Snow
          && ClassifySurfaceText("GlacierSnow", "****", "ST") == PrintKind.Snow
          && ClassifySurfaceText("Sand", "Sand", "SD") == PrintKind.Sand
          && ClassifySurfaceText("WetSand", "****", "WT") == PrintKind.Sand
          && ClassifySurfaceText("Mud", "****", "WT") == PrintKind.Mud
          && ClassifySurfaceText("MuddyRoad", "****", "DT") == PrintKind.Mud
          && ClassifySurfaceText("Dirt", "Dirt", "DT") == PrintKind.Dirt
          && ClassifySurfaceText("Stone", "Stone", "ST") == PrintKind.None
          && ClassifySurfaceText("Grass", "Grass", "GR") == PrintKind.None
          && ClassifySurfaceText("Ice", "Stone", "ST") == PrintKind.None
          && ClassifySurfaceText("Water", "Water", "WT") == PrintKind.None,
          "surfacemat classification recognises stock and custom snow, sand, mud and dirt without colliding with hard/water rows");
        check.Expect((DrySurfaces & (1UL << 6)) == 0 && (DrySurfaces & (1UL << 11)) == 0 && (DrySurfaces & (1UL << 17)) == 0
          && (DrySurfaces & (1UL << 19)) == 0 && (DrySurfaces & (1UL << 9)) == 0 && (DrySurfaces & (1UL << 1)) != 0 && (DrySurfaces & (1UL << 4)) != 0,
          "a wet step replaces only dry-sounding ground: never water, puddles, deep water, snow or carpet");
        string v = SplashVs;
        check.Expect(v.Contains($"const int CX_FOOT_MAX = {FootMax};") && v.Contains($"const int CX_FOOT_CROWNS = {FootCrowns};")
          && GlslConst(v, "CX_FOOT_LIFE") == FootLifeSec && GlslConst(v, "CX_FOOT_STAGGER") == FootStaggerSec,
          "the foot crowns live as long in the stage as the CPU keeps them");

        TrackTexel[]? track = _track; float snow = _snow, wet = _wet; bool en = Enabled.V; FootSideState sides = _side;
        Vector4[] foot = (Vector4[])_foot.Clone(); int next = _footNext, prints = _prints;
        // the player's cx.cfg is live here: pin every knob the path reads to its declared default
        bool tr = Tracks.V; float fill = TrackFill.V, fs = FootSplash.V, ws = WetStrength.V, ss = SnowStrength.V;
        Tracks.V = true; TrackFill.V = TrackFill.Default; FootSplash.V = FootSplash.Default; WetStrength.V = 1f; SnowStrength.V = 1f;
        _track = null; Enabled.V = true; _side = new FootSideState(); _snow = 0f; _wet = 0f; Array.Fill(_foot, new Vector4(0f, 0f, 0f, float.NegativeInfinity));
        _track = new TrackTexel[TrackSize * TrackSize];
        check.Expect(TrackUniformAt(true, 1f) == default && TrackBoundsUniformAt(true, 1f).X > TrackBoundsUniformAt(true, 1f).Z,
          "with no prints stamped, the print uniform and bounds stay inactive so the stage skips CxTrack");
        FootDown(new Vector3(20f, 20f, 0f), h, 7, 0.5f, true, in HumanSole);
        check.Expect(TrackAt(_track, new Vector2(20f + FootAhead + ToeAt, 20f - FootSide), 1f, 0.01f) == 0f
          && TrackAt(_track, new Vector2(20f + FootAhead + ToeAt, 20f + FootSide), 1f, 0.01f) == 0f && FootLive(0.6f) == 0,
          "a footfall on dry, bare ground leaves no print and throws no water");
        _snow = 1f;
        FootDown(new Vector3(20f, 20f, 0f), h, 7, 1f, true, in HumanSole);
        Vector4 tbLive = TrackBoundsUniformAt(true, 1.5f);
        Vector4 tbExpired = TrackBoundsUniformAt(true, 1f + TrackFill.Default);
        check.Expect(TrackUniformAt(true, 1.5f).Y > 0f && TrackUniformAt(true, 1f + TrackFill.Default) == default
          && tbLive.X < 20f + FootAhead + ToeAt && tbLive.Z > 20f + FootAhead + ToeAt
          && tbExpired.X > tbExpired.Z,
          "after a print stamps, the print uniform and enclosing AABB activate until it finishes refilling");
        // Tight active bounds: once an earlier print bucket expires, uTrackBounds shrinks to the newer live print alone.
        FootDown(new Vector3(36f, 36f, 0f), h, 8, 100f, true, in HumanSole);
        Vector4 tbBoth = TrackBoundsUniformAt(true, 150f);
        Vector4 tbTight = TrackBoundsUniformAt(true, 1f + TrackFill.Default + 1f);
        check.Expect(tbBoth.X < 21f && tbBoth.Z > 36f && tbTight.X > 35f && tbTight.Z > 36f && tbTight.Y > 35f,
          $"uTrackBounds shrinks around active prints once older buckets refill (both={tbBoth}, tight={tbTight})");
        _track = new TrackTexel[TrackSize * TrackSize];
        _side = new FootSideState();
        FootDown(new Vector3(20f, 20f, 0f), h, 7, 1f, true, in HumanSole);
        Vector2 first = Vector2.Zero;
        for (float y = -0.2f; y <= 0.2f; y += 0.025f)
            if (_track != null && TrackAt(_track, new Vector2(20f + FootAhead + ToeAt, 20f + y), 1f, 0.01f) > 0.5f) first = new Vector2(0f, y);
        FootDown(new Vector3(20f, 22f, 0f), h, 7, 1.5f, true, in HumanSole);
        Vector2 second = Vector2.Zero;
        for (float y = -0.2f; y <= 0.2f; y += 0.025f)
            if (_track != null && TrackAt(_track, new Vector2(20f + FootAhead + ToeAt, 22f + y), 1.5f, 0.01f) > 0.5f) second = new Vector2(0f, y);
        check.Expect(first.Y * second.Y < 0f, $"one creature's steps alternate feet (offsets {first.Y:F3} then {second.Y:F3})");
        FootDown(new Vector3(24f, 20f, 0f), h, 7, 2.5f, true, in HumanSole);
        FootDown(new Vector3(24f, 20f, 0f), h, 7, 2.5f, true, in HumanSole);
        FootDown(new Vector3(24f, 22f, 0f), h, 7, 3f, true, in HumanSole);
        int doubledSides = 0;
        float doubled = 0f, after = 0f;
        for (float y = -0.2f; y <= 0.2f; y += 0.025f)
        {
            if (_track == null) break;
            if (TrackAt(_track, new Vector2(24f + FootAhead + ToeAt, 20f + y), 3f, 0.01f) > 0.5f)
            {
                if (doubled == 0f || MathF.Sign(y) != MathF.Sign(doubled)) doubledSides++;
                doubled = y;
            }
            if (TrackAt(_track, new Vector2(24f + FootAhead + ToeAt, 22f + y), 3f, 0.01f) > 0.5f) after = y;
        }
        check.Expect(doubledSides == 1 && doubled * after < 0f,
          $"a footstep event the animation carries twice is one footfall: one foot down ({doubledSides} sides), and the next step on the other ({doubled:F3} then {after:F3})");
        _snow = 0f; _wet = 1f;
        FootDown(new Vector3(20f, 20f, 0f), h, 7, 4f, false, in HumanSole);
        check.Expect(FootLive(4.1f) == 0, "a wet footfall under shelter throws nothing");
        FootDown(new Vector3(20f, 20f, 0f), h, 7, 5f, true, in HumanSole);
        int live = FootLive(5.1f), gone = FootLive(5f + FootLifeSec + FootStaggerSec + 0.01f);
        check.Expect(live == 1 && gone == 0, $"a wet footfall throws one splash for its life and then none ({live}, {gone})");

        // Soft terrain surfaces (sand, dirt, mud, terrain snow) leave prints without weather snow and even under cover/indoors
        _snow = 0f; _wet = 0f;
        _track = new TrackTexel[TrackSize * TrackSize];
        _side = new FootSideState();
        FootDown(new Vector3(10f, 10f, 0f), h, 31, 6f, false, in HumanSole, surface: 20);
        FootDown(new Vector3(12f, 10f, 0f), h, 32, 6f, false, in HumanSole, surface: 1);
        FootDown(new Vector3(14f, 10f, 0f), h, 33, 6f, false, in HumanSole, surface: 13);
        FootDown(new Vector3(16f, 10f, 0f), h, 34, 6f, false, in HumanSole, surface: 19);
        FootDown(new Vector3(18f, 10f, 0f), h, 35, 6f, false, in HumanSole, surface: 4);
        check.Expect(TrackKindAt(_track, new Vector2(10f + FootAhead + ToeAt, 10f - FootSide), 6f, 0.01f) == PrintKind.Sand
          && TrackKindAt(_track, new Vector2(12f + FootAhead + ToeAt, 10f - FootSide), 6f, 0.01f) == PrintKind.Dirt
          && TrackKindAt(_track, new Vector2(14f + FootAhead + ToeAt, 10f - FootSide), 6f, 0.01f) == PrintKind.Mud
          && TrackKindAt(_track, new Vector2(16f + FootAhead + ToeAt, 10f - FootSide), 6f, 0.01f) == PrintKind.Snow
          && TrackAt(_track, new Vector2(18f + FootAhead + ToeAt, 10f - FootSide), 6f, 0.01f) == 0f,
          "sand, dirt, mud and terrain snow stamp their own print kind with no weather snow (even sheltered), while stone stays clear");

        // ResolvePrintKind precedence across CxFootprints MTR overrides, weather snow, and soft surfaces
        _snow = 1f;
        check.Expect(ResolvePrintKind(true, 4, FootprintMode.Off) == PrintKind.None
          && ResolvePrintKind(true, 20, FootprintMode.Off) == PrintKind.None
          && ResolvePrintKind(true, 4, FootprintMode.Auto) == PrintKind.WeatherSnow
          && ResolvePrintKind(true, 19, FootprintMode.Auto) == PrintKind.Snow
          && ResolvePrintKind(false, 4, FootprintMode.On) == PrintKind.Sand
          && ResolvePrintKind(false, 4, FootprintMode.Snow) == PrintKind.Snow
          && ResolvePrintKind(false, 4, FootprintMode.Dirt) == PrintKind.Dirt
          && ResolvePrintKind(false, 4, FootprintMode.Mud) == PrintKind.Mud,
          "ResolvePrintKind honours CxFootprints off/on/typed overrides, terrain snow over weather snow, and stone fallback");

        // TrackRowSpans: maps unwrapped dirty row ranges (including negative rows and seam wraps) into 0..TrackSize upload spans
        TrackRowSpans(10, 5, false, TrackSize, out int ey0, out int eh0, out int ey1, out int eh1);
        TrackRowSpans(10, 25, false, TrackSize, out int iy0, out int ih0, out int iy1, out int ih1);
        TrackRowSpans(-10, -2, false, TrackSize, out int ny0, out int nh0, out int ny1, out int nh1);
        TrackRowSpans(-5, 4, false, TrackSize, out int wy0, out int wh0, out int wy1, out int wh1);
        TrackRowSpans(TrackSize - 4, TrackSize + 6, false, TrackSize, out int sy0, out int sh0, out int sy1, out int sh1);
        TrackRowSpans(10, 20, true, TrackSize, out int ay0, out int ah0, out int ay1, out int ah1);
        TrackRowSpans(0, TrackSize + 10, false, TrackSize, out int fy0, out int fh0, out int fy1, out int fh1);
        check.Expect(eh0 == 0 && eh1 == 0
          && iy0 == 10 && ih0 == 16 && ih1 == 0
          && ny0 == TrackSize - 10 && nh0 == 9 && nh1 == 0
          && wy0 == TrackSize - 5 && wh0 == 5 && wy1 == 0 && wh1 == 5
          && sy0 == TrackSize - 4 && sh0 == 4 && sy1 == 0 && sh1 == 7
          && ay0 == 0 && ah0 == TrackSize && ah1 == 0
          && fy0 == 0 && fh0 == TrackSize && fh1 == 0,
          "TrackRowSpans wraps empty, interior, negative, seam-crossing and full-field dirty ranges accurately");

        _track = track; _snow = snow; _wet = wet; Enabled.V = en; _side = sides; _footNext = next; _prints = prints;
        Array.Copy(foot, _foot, FootMax);
        Tracks.V = tr; TrackFill.V = fill; FootSplash.V = fs; WetStrength.V = ws; SnowStrength.V = ss;
    }

    /// <summary>Footprints at every zoom (weather.trackzoom). Oracles: v0.17.3's numbers (24 m, 34 m, the 26..34 m
    /// fade), a settings.tml camera reach and rays cast from the frame's edges onto flat ground.</summary>
    private static void TrackReachSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "Weather.TrackReachSelfCheck");
        float t = MathF.Tan(22.5f * MathF.PI / 180f), a = 16f / 9f;   // the engine's 45-degree view angle on a 16:9 frame
        const float HisZoomM = 34.46f;                               // a settings.tml camera.limits.max-dist (stock 25)
        check.Expect(TrackZoom.Default && TrackZoom.Tier == Tier.ChatOnly, "weather.trackzoom is a chat knob, on by default");
        check.Expect(TrackReachAt(false, HisZoomM, t, a) == (24f, 34f) && TrackReachAt(true, 0f, t, a) == (24f, 34f)
                     && TrackReachAt(true, float.NaN, t, a) == (24f, 34f) && TrackReachAt(true, HisZoomM, 0f, a) == (24f, 34f),
            "off, or with no camera known, prints are pressed within v0.17.3's 24 m and read to its 34 m");
        check.Expect(TrackReachAt(true, 5f, t, a) == (24f, 34f), "zoomed in close, the reach is v0.17.3's");
        (float oldRange, float oldFar) = TrackReachAt(false, HisZoomM, t, a);
        check.Expect(oldFar < HisZoomM && oldRange < FarthestGround(HisZoomM, 64f, t, a).Dist,
            "off, at his full zoom-out his own feet lie past the read and walkers at the frame's edge past the press range (the report)");
        (float range, float far) = TrackReachAt(true, HisZoomM, t, a);
        foreach (float tilt in (float[])[45f, 64f, 90f])
        {
            (float dist, float depth) = FarthestGround(HisZoomM, tilt, t, a);
            check.Expect(dist <= range + 0.01f && depth < far - TrackFadeM && HisZoomM < far - TrackFadeM,
                FormattableString.Invariant($"at his full zoom-out tilted {tilt:F0} deg, the ground the frame shows ({dist:F1} m off, {depth:F1} m deep) is pressed (range {range:F1} m) and read whole (to {far:F1} m)"));
        }

        // the stage: both print kinds read to CxTrackFar (uTrackFar, 34 m until the host fills it), the surface ones fading over 8 m
        string lit = LitSplice;
        int reads = 0;
        for (int at = lit.IndexOf("vDepth < CxTrackFar()", StringComparison.Ordinal); at >= 0;
             at = lit.IndexOf("vDepth < CxTrackFar()", at + 1, StringComparison.Ordinal)) reads++;
        check.Expect(reads == 2 && !lit.Contains("vDepth < 34.0", StringComparison.Ordinal)
                     && lit.Contains("smoothstep(CxTrackFar(), CxTrackFar() - CX_TRACK_FADE_M, vDepth)", StringComparison.Ordinal)
                     && GlslConst(TrackLib, "CX_TRACK_FAR_M") == TrackFarM && GlslConst(TrackLib, "CX_TRACK_FADE_M") == TrackFadeM
                     && TrackLib.Contains("float CxTrackFar() { return uTrackFar > 0.0 ? uTrackFar : CX_TRACK_FAR_M; }", StringComparison.Ordinal)
                     && TrackFarM - TrackFadeM == 26f
                     && ShaderStages.Source(AlloyRenderer.ShdLitFs).Contains("uniform float uTrackFar;", StringComparison.Ordinal),
            $"the lit stage reads snow and surface prints to uTrackFar and fades the surface ones from 26 m to 34 m when off ({reads} reads)");

        // the live path: a walker 36 m off at the frame's edge, the camera fully zoomed out at a 64-degree tilt
        TrackTexel[]? track = _track; FootSideState sides = _side; bool tr = Tracks.V, zoom = TrackZoom.V; float fill = TrackFill.V;
        bool hasCam = FrameInputs.HasCamera, hasFocus = FrameInputs.HasFocus, persp = FrameInputs.HasPerspective;
        Vector3 camPos = FrameInputs.CameraPos, focus = FrameInputs.Focus;
        float p11 = FrameInputs.SceneCamP11, aspect = FrameInputs.CamAspect;
        int lo = _trackLo, hi = _trackHi;
        ulong[] rows = (ulong[])_trackRows.Clone();
        try
        {
            _track = new TrackTexel[TrackSize * TrackSize]; _side = new FootSideState();
            Tracks.V = true; TrackFill.V = TrackFill.Default;
            Vector3 player = new(100f, 100f, 0f);
            float tilt = 64f * MathF.PI / 180f;
            FrameInputs.HasCamera = true; FrameInputs.HasFocus = true; FrameInputs.HasPerspective = true;
            FrameInputs.Focus = player;
            FrameInputs.CameraPos = player + new Vector3(0f, -HisZoomM * MathF.Cos(tilt), HisZoomM * MathF.Sin(tilt));
            FrameInputs.SceneCamP11 = 1f / t; FrameInputs.CamAspect = a;
            Vector2 walker = new(130f, 120f);
            TrackZoom.V = false;
            bool pressedOff = PressInto(walker, 0f, Vector2.UnitX, 1f, in HumanSole, PrintKind.WeatherSnow);
            TrackZoom.V = true;
            bool pressedOn = PressInto(walker, 0f, Vector2.UnitX, 1f, in HumanSole, PrintKind.WeatherSnow);
            check.Expect(!pressedOff && pressedOn && TrackAt(_track, walker + Vector2.UnitX * ToeAt, 1f, 0.01f) > 0.8f,
                $"a walker 36 m off at the frame's edge presses a print at his full zoom-out, and none with the knob off ({pressedOn}, {pressedOff})");
        }
        finally
        {
            _track = track; _side = sides; Tracks.V = tr; TrackZoom.V = zoom; TrackFill.V = fill;
            FrameInputs.HasCamera = hasCam; FrameInputs.HasFocus = hasFocus; FrameInputs.HasPerspective = persp;
            FrameInputs.CameraPos = camPos; FrameInputs.Focus = focus; FrameInputs.SceneCamP11 = p11; FrameInputs.CamAspect = aspect;
            _trackLo = lo; _trackHi = hi; Array.Copy(rows, _trackRows, rows.Length);
        }
        log.Info(check.Ok ? "Weather.TrackReachSelfCheck: passed" : "Weather.TrackReachSelfCheck: FAILED");

        // the farthest flat ground the frame shows from a camera eye metres off the target at tilt degrees down, and
        // the deepest of it: every edge ray (and a grid inside) cast onto the ground through the target
        static (float Dist, float Depth) FarthestGround(float eyeM, float tiltDeg, float tanHalf, float wide)
        {
            float tl = tiltDeg * MathF.PI / 180f;
            Vector3 fwd = new(0f, MathF.Cos(tl), -MathF.Sin(tl)), up = new(0f, MathF.Sin(tl), MathF.Cos(tl));
            Vector3 eye = -fwd * eyeM;
            float most = 0f, deepest = 0f;
            for (int i = 0; i <= 8; i++)
            for (int j = 0; j <= 8; j++)
            {
                Vector3 ray = fwd + Vector3.UnitX * ((i / 4f - 1f) * wide * tanHalf) + up * ((j / 4f - 1f) * tanHalf);
                if (ray.Z >= -1e-4f) continue;
                float s = -eye.Z / ray.Z;   // the ray's forward part is 1, so s is also the point's view depth
                Vector3 g = eye + ray * s;
                most = MathF.Max(most, new Vector2(g.X, g.Y).Length());
                deepest = MathF.Max(deepest, s);
            }
            return (most, deepest);
        }
    }
}
