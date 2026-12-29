using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using CX.Alloy.Db;
using CX.Framework;

namespace CX.Alloy;

/// <summary>
/// <c>shadow.dynlog</c>: one cx.log line naming what darkens a placed lamp's baked light, whenever that changes. A lamp one of
/// whose moving casters takes half or more of its baked light off a surface behind it takes the line, naming every caster of
/// its page that takes a quarter or more: each object with its model, where it stands and how much it darkens, and its parts
/// by texture and by how they cast (drawn, hidden from the camera, faded by the game, or a shadow-only mesh).
/// </summary>
// #487: a creature's shadow on a baked surface (a wall, a floor, a desk) is the mover debt: the lamp's moving-caster page read
// under the share of the surface's baked light that lamp gave it. Issues Log #487's desk took a near-black third of a shadow
// from a caster no census named; an estimate that falls short still names its caster.
// The darkening is an estimate on the CPU, at a surface half a metre behind the caster facing the lamp: the lamp's light there
// over all the static light that surface faces plus the area's ambient and sun, through the bake's own curve, times one less
// shadow.floor (what a baked shadow keeps). A look every DynLogEvery frames costs a scan of the frame's moving casters and of
// the static lights per object and lamp, a few microseconds; the line itself is built only when a lamp's set changed.
public sealed unsafe partial class CasterPass
{
    /// <summary>The share of a lamp's light one of its moving casters has to take off a surface behind it for the lamp to take a
    /// line, and the share past which the line names a caster: half the first, so an estimate that falls short of the shadow
    /// it stands for still names its caster.</summary>
    internal const float DynLogDarken = 0.5f, DynLogList = 0.25f;
    /// <summary>Frames between two looks: a change is named within this many frames (67 ms at 120 fps).</summary>
    private const int DynLogEvery = 8;
    /// <summary>Seconds between two lines about one lamp, lines a minute at most, and lines one look writes at most.</summary>
    internal const int DynLogLampSeconds = 10, DynLogPerMinute = 30, DynLogPerLook = 2;
    /// <summary>Objects one look keeps; past it the rest are counted as dropped.</summary>
    private const int DynLogObjects = 64;
    /// <summary>Metres behind a caster's sphere, along the lamp's ray, the surface the estimate stands at.</summary>
    internal const float DynLogBehind = 0.5f;
    /// <summary>Textures one line names per object and reason before it says how many more.</summary>
    private const int DynLogTextures = 8;

    private sealed class DynLogState
    {
        /// <summary>Per cube slot: the light the last line was about, the hash of the set it named (0 = none or empty), and the
        /// timestamp before which the slot takes no further line.</summary>
        public readonly IntPtr[] Light = new IntPtr[MaxCubes];
        public readonly ulong[] Named = new ulong[MaxCubes];
        public readonly int[] NamedCount = new int[MaxCubes];
        public readonly long[] Quiet = new long[MaxCubes];
        /// <summary>One look's objects: the SceneDb index, the parts, a bit per reason its parts cast for, the box round their
        /// spheres, and the darkening under the lamp being looked at.</summary>
        public readonly int[] Obj = new int[DynLogObjects], Parts = new int[DynLogObjects], Why = new int[DynLogObjects];
        public readonly Vector3[] Lo = new Vector3[DynLogObjects], Hi = new Vector3[DynLogObjects];
        public readonly float[] Darken = new float[DynLogObjects];
        public int N, Dropped;
        /// <summary>Per moving caster of the look (its place in the frame's list): its object's place above, -1 for none, and
        /// how it casts. Grown as the list grows.</summary>
        public int[] QObj = new int[1024];
        public byte[] QWhy = new byte[1024];
        /// <summary>The look's static lights: position and reach squared, and luminance.</summary>
        public Vector4[] Static = new Vector4[512];
        public float[] StaticLum = new float[512];
        public int StaticN;
        /// <summary>The minute's bucket: lines it may still write, refilled to <see cref="DynLogPerMinute"/> a minute, and when.</summary>
        public double Tokens = DynLogPerMinute;
        public long TokensAt;
        /// <summary>Since boot: lines written, changes held back by a limit.</summary>
        public long Lines, Held;
    }

    private static readonly DynLogState _dynLog = new();

    /// <summary>The look, every <see cref="DynLogEvery"/> frames: the frame's moving casters by object, then each published
    /// moving-caster page of a placed lamp in the bake's set, its darkening set against the one it last named.</summary>
    private static void DynLogFrame()
    {
        if (_frameSeq % DynLogEvery != 0) return;
        DynLogState s = _dynLog;
        bool any = false;
        for (int j = 0; j < _cubeLights && !any; j++) any = CubeDynPage[j] > 0.5f && CubeLightId[j] != IntPtr.Zero;
        if (!any) return;
        DynLogObjectsOf(s);
        DynLogStatics(s);
        Vector2 at = AlloyLights.Atten.X > 0f ? AlloyLights.Atten : Vector2.One;
        float floor = AlloyLights.ShadowFloor, other = DynLogOther();
        long now = Stopwatch.GetTimestamp();
        int written = 0;
        for (int j = 0; j < _cubeLights; j++)
        {
            IntPtr id = CubeLightId[j];
            if (id == IntPtr.Zero || CubeDynPage[j] < 0.5f) continue;
            if (s.Light[j] != id) { s.Light[j] = id; s.Named[j] = 0; s.NamedCount[j] = 0; s.Quiet[j] = 0; }
            int a = AreaLightOf(id);
            if (a < 0 || !FrameInputs.AreaLightStatic[a] || FrameInputs.AreaLightCarried[a]) continue;
            Vector4 pr = FrameInputs.AreaLightPosRange[a];
            var lamp = new Vector3(pr.X, pr.Y, pr.Z);
            float lum = DynLogLum(FrameInputs.AreaLightColor[a]);
            float reach = CubeLight[j].Reach;   // the far plane the page's faces draw their casters out to
            ulong hash = 0;
            int count = 0;
            for (int o = 0; o < s.N; o++)
            {
                s.Darken[o] = 0f;
                if (!(s.Lo[o].X <= s.Hi[o].X)) continue;
                Vector3 c = (s.Lo[o] + s.Hi[o]) * 0.5f;
                float r = (s.Hi[o] - s.Lo[o]).Length() * 0.5f;
                if (Vector3.Distance(c, lamp) > reach + r) continue;
                float dk = DynLogDarkenAt(lamp, pr.W * pr.W, lum, c, r, s.Static.AsSpan(0, s.StaticN), s.StaticLum.AsSpan(0, s.StaticN),
                                          other, floor, at);
                s.Darken[o] = dk;
                if (dk < DynLogList) continue;
                hash += DynLogMix(s.Obj[o], s.Parts[o], s.Why[o]);
                if (dk >= DynLogDarken) count++;
            }
            // a lamp none of whose casters reaches the gate names nobody: its set reads empty
            hash = count > 0 ? hash | 1UL : 0UL;
            if (hash == s.Named[j]) continue;
            if (!DynLogAllow(s, j, now, Stopwatch.Frequency, written)) { s.Held++; continue; }
            _log?.Info(DynLogLine(s, j, lamp, pr.W, count, floor));
            s.Named[j] = hash; s.NamedCount[j] = count;
            written++;
            s.Lines++;
        }
    }

    /// <summary>The index of light <paramref name="id"/> in this walk's area lights, -1 for none. A scan: a few hundred
    /// compares a lamp, and only on a look.</summary>
    private static int AreaLightOf(IntPtr id)
    {
        if (id == IntPtr.Zero) return -1;
        for (int k = 0; k < FrameInputs.LightCount; k++) if (FrameInputs.AreaLightId[k] == id) return k;
        return -1;
    }

    /// <summary>May slot <paramref name="slot"/> write a line at <paramref name="now"/> (Stopwatch ticks at
    /// <paramref name="freq"/> a second), its look having written <paramref name="written"/>? Its lamp's quiet time over, a
    /// line left in the minute's bucket and the look's own ceiling not reached; a yes spends the line and starts the quiet.</summary>
    private static bool DynLogAllow(DynLogState s, int slot, long now, long freq, int written)
    {
        if (written >= DynLogPerLook || now < s.Quiet[slot]) return false;
        if (s.TokensAt == 0) s.TokensAt = now;
        s.Tokens = Math.Min(DynLogPerMinute, s.Tokens + (now - s.TokensAt) * (double)DynLogPerMinute / (60.0 * freq));
        s.TokensAt = now;
        if (s.Tokens < 1.0) return false;
        s.Tokens -= 1.0;
        s.Quiet[slot] = now + DynLogLampSeconds * freq;
        return true;
    }

    /// <summary>The frame's moving casters grouped by object, each with how it casts.</summary>
    private static void DynLogObjectsOf(DynLogState s)
    {
        s.N = 0; s.Dropped = 0;
        if (s.QObj.Length < _dMoverCount)
        {
            int grow = Math.Max(_dMoverCount, s.QObj.Length * 2);
            s.QObj = new int[grow]; s.QWhy = new byte[grow];
        }
        for (int q = 0; q < _dMoverCount; q++)
        {
            int m = _dMoverIdx[q], slot = _liveSlot[m];
            int obj = _liveObj[m] >= 0 ? _liveObj[m] : AlloyRenderer.SlotObj(slot);
            s.QWhy[q] = (byte)AlloyRenderer.SlotCastWhy(slot);
            int k = -1;
            for (int i = 0; i < s.N && k < 0; i++) if (s.Obj[i] == obj) k = i;
            if (k < 0)
            {
                if (s.N == DynLogObjects) { s.Dropped++; s.QObj[q] = -1; continue; }
                k = s.N++;
                s.Obj[k] = obj; s.Parts[k] = 0; s.Why[k] = 0;
                s.Lo[k] = new Vector3(float.MaxValue); s.Hi[k] = new Vector3(float.MinValue);
            }
            s.QObj[q] = k;
            s.Parts[k]++;
            s.Why[k] |= 1 << s.QWhy[q];
            float r = _liveR[m];
            // an unknown bound is published as an infinite sphere: it says nothing of where the part stands
            if (!(r > 0f) || r >= 1e6f) continue;
            var c = new Vector3(_liveCx[m], _liveCy[m], _liveCz[m]);
            s.Lo[k] = Vector3.Min(s.Lo[k], c - new Vector3(r));
            s.Hi[k] = Vector3.Max(s.Hi[k], c + new Vector3(r));
        }
    }

    /// <summary>The walk's static lights (the bake's set), as the estimate reads them.</summary>
    private static void DynLogStatics(DynLogState s)
    {
        s.StaticN = 0;
        for (int k = 0; k < FrameInputs.LightCount && s.StaticN < s.Static.Length; k++)
        {
            if (!FrameInputs.AreaLightStatic[k]) continue;
            Vector4 pr = FrameInputs.AreaLightPosRange[k];
            s.Static[s.StaticN] = new Vector4(pr.X, pr.Y, pr.Z, pr.W * pr.W);
            s.StaticLum[s.StaticN++] = DynLogLum(FrameInputs.AreaLightColor[k]);
        }
    }

    /// <summary>The light a baked surface takes besides the lamps: the area's ambient and its sun or moon, as the pass block
    /// carries them, as luminance.</summary>
    private static float DynLogOther()
    {
        Vector3 amb = FrameInputs.HasAreaAmbient ? FrameInputs.AreaAmbient * AlloyLights.AmbientScale : Vector3.Zero;
        Vector3 dif = FrameInputs.HasAreaDiffuse ? FrameInputs.AreaDiffuse * AlloyLights.SunScale : Vector3.Zero;
        return MathF.Max(0f, 0.2126f * (amb.X + dif.X) + 0.7152f * (amb.Y + dif.Y) + 0.0722f * (amb.Z + dif.Z));
    }

    /// <summary>One light channel as CxLightLinear and then abs leave it: on the sRGB curve above 0, its size otherwise.</summary>
    private static float LinearOf(float c) => c > 0f ? MathF.Pow(c, AlloyLights.SrgbGamma) : MathF.Abs(c);

    /// <summary>A light colour's luminance as the shader takes it (CxLightLinear, then abs).</summary>
    internal static float DynLogLum(Vector3 rgb) => 0.2126f * LinearOf(rgb.X) + 0.7152f * LinearOf(rgb.Y) + 0.0722f * LinearOf(rgb.Z);

    /// <summary>A light at <paramref name="l"/>, reach squared <paramref name="r2"/> and luminance <paramref name="lum"/>, at
    /// point <paramref name="p"/>: the bake's own curve (<c>LightmapBake.PickLights</c>), <c>(1 - f2) / (at.x + at.y f2)</c> on
    /// <c>f2 = d^2 / R^2</c>, 0 past the reach.</summary>
    internal static float DynLogWeight(Vector3 l, float r2, float lum, Vector3 p, Vector2 at)
    {
        float f2 = MathF.Min((l - p).LengthSquared() / MathF.Max(r2, 1e-6f), 1f);
        return (1f - f2) / MathF.Max(at.X + at.Y * f2, 1e-6f) * lum;
    }

    /// <summary>The share of its baked light a caster of sphere (<paramref name="c"/>, <paramref name="r"/>) takes off the
    /// surface <see cref="DynLogBehind"/> behind it, facing the lamp at <paramref name="lamp"/>: the lamp's light there over
    /// the static lights' that surface faces (<paramref name="lights"/>: xyz and reach squared; the lamp among them) plus
    /// <paramref name="other"/>, times one less <paramref name="floor"/>. A lamp inside the sphere takes it all.</summary>
    internal static float DynLogDarkenAt(Vector3 lamp, float lampR2, float lampLum, Vector3 c, float r, ReadOnlySpan<Vector4> lights,
                                         ReadOnlySpan<float> lums, float other, float floor, Vector2 at)
    {
        Vector3 dir = c - lamp;
        float dl = dir.Length();
        if (dl <= r) return 1f - floor;
        dir /= dl;
        Vector3 p = c + dir * (r + DynLogBehind);
        float own = DynLogWeight(lamp, lampR2, lampLum, p, at);
        if (!(own > 0f)) return 0f;
        float sum = MathF.Max(other, 0f);
        bool self = false;
        for (int k = 0; k < lights.Length; k++)
        {
            var lk = new Vector3(lights[k].X, lights[k].Y, lights[k].Z);
            if (lk == lamp) { self = true; sum += own; continue; }
            Vector3 toL = lk - p;
            float d = toL.Length();
            float facing = d > 1e-5f ? -Vector3.Dot(dir, toL) / d : 0f;
            if (facing > 0f) sum += DynLogWeight(lk, lights[k].W, lums[k], p, at) * facing;
        }
        if (!self) sum += own;
        return (1f - floor) * own / MathF.Max(sum, 1e-8f);
    }

    /// <summary>One object's term in a set's hash: its index, its part count and its reasons. Summed, so the order the
    /// frame lists them in does not matter.</summary>
    internal static ulong DynLogMix(int obj, int parts, int why)
    {
        ulong x = ((ulong)(uint)obj << 24) ^ ((ulong)(uint)parts << 4) ^ (uint)why;
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    /// <summary>The words a reason is named by.</summary>
    internal static string DynLogWhyName(int why) => why switch
    {
        AlloyRenderer.CastWhyHidden => "hidden from the camera by its fade or keyhole",
        AlloyRenderer.CastWhyFaded => "faded by the game",
        AlloyRenderer.CastWhyRender0 => "shadow-only (render 0)",
        _ => "drawn",
    };

    /// <summary>The line about slot <paramref name="slot"/>'s lamp at <paramref name="lamp"/>, reach <paramref name="range"/>,
    /// over the look's objects whose darkening under it is at least <see cref="DynLogDarken"/>. Cold: it allocates.</summary>
    private static string DynLogLine(DynLogState s, int slot, Vector3 lamp, float range, int count, float floor)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(512);
        sb.Append(ci, $"CasterPass: [dynlog] the lamp at ({lamp.X:F2}, {lamp.Y:F2}, {lamp.Z:F2}), radius {range:F1}, cube slot {slot}, ");
        sb.Append(ci, $"moving-caster page {(int)CubeDynPage[slot] - 1}: ");
        if (count == 0)
        {
            sb.Append(ci, $"no moving caster takes half of its baked light off a surface behind it now (the last line named {s.NamedCount[slot]})");
            return sb.ToString();
        }
        var order = new List<int>(count);
        for (int o = 0; o < s.N; o++) if (s.Darken[o] >= DynLogList) order.Add(o);
        order.Sort((x, y) => s.Darken[y].CompareTo(s.Darken[x]));
        sb.Append(ci, $"{count} moving caster(s) take half or more of its baked light off a surface {DynLogBehind:F1} m behind them, ")
          .Append(ci, $"{order.Count} a quarter or more, named below (estimated through the bake's curve, shadow.floor {floor:F2}; ")
          .Append(ci, $"{s.N} objects moving this frame");
        if (s.Dropped > 0) sb.Append(ci, $", {s.Dropped} parts past the {DynLogObjects}-object table");
        sb.Append(')');
        var tex = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int o in order)
        {
            int obj = s.Obj[o];
            Vector3 c = (s.Lo[o] + s.Hi[o]) * 0.5f;
            string model = obj >= 0 ? SceneDb.ObjSeamModelName[obj] ?? "" : "";
            Vector3 at = obj >= 0 ? SceneDb.ObjPos[obj] : c;
            sb.Append(ci, $"; obj {obj} '{model}' at ({at.X:F1}, {at.Y:F1}, {at.Z:F1}), its parts' box ({s.Lo[o].X:F2}, {s.Lo[o].Y:F2}, {s.Lo[o].Z:F2})")
              .Append(ci, $"..({s.Hi[o].X:F2}, {s.Hi[o].Y:F2}, {s.Hi[o].Z:F2}), up to {s.Darken[o] * 100f:F0}%, {s.Parts[o]} part(s):");
            for (int why = AlloyRenderer.CastWhyDrawn; why <= AlloyRenderer.CastWhyRender0; why++)
            {
                if ((s.Why[o] & (1 << why)) == 0) continue;
                tex.Clear();
                int parts = 0;
                for (int q = 0; q < _dMoverCount; q++)
                {
                    if (s.QObj[q] != o || s.QWhy[q] != why) continue;
                    parts++;
                    tex.Add(AlloyRenderer.SlotTexNameDb(_liveSlot[_dMoverIdx[q]]));
                }
                sb.Append(ci, $" {parts} {DynLogWhyName(why)} [");
                int shown = 0;
                foreach (string t in tex)
                {
                    if (shown == DynLogTextures) break;
                    sb.Append(shown++ == 0 ? "" : ", ").Append(t);
                }
                if (tex.Count > shown) sb.Append(ci, $", {tex.Count - shown} more");
                sb.Append(']');
            }
        }
        return sb.ToString();
    }

    /// <summary>The period line's clause: lines written and changes held back by a limit since boot.</summary>
    private static string DynLogReadout() => Shadows.DynLog.V
        ? $", dynlog {_dynLog.Lines} line(s), {_dynLog.Held} change(s) held by its limits"
        : ", dynlog off";
}
