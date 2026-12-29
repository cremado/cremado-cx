using System;
using System.Numerics;
using CX.Engine;
using CX.Framework;

namespace CX.Alloy;

public sealed unsafe partial class CasterPass
{
    /// <summary><c>shadow.dynsoft</c> and <c>shadow.dynlog</c> off-device. Oracles:
    /// the hot ray test's pad worked by hand for the box and the soft read; the pass block's word off the knob; the shipped
    /// receiver and debt texts carrying the reads this golden-free check cannot run; the line's light estimate, hash and
    /// limits by hand, and a line built over a made-up look. The GPU golden (dyn soft) holds the reads themselves.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void DynLampSelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "CasterPass.DynLampSelfCheck");
        DynSoftByHand(check);
        int lines = DynLogByHand(check);
        log.Info(check.Ok
            ? $"CasterPass.DynLampSelfCheck: passed (the hot pad of the soft mover read, its pass-block word and shader text; "
            + $"the dynlog estimate, hash and limits, {lines} lines by hand)"
            : "CasterPass.DynLampSelfCheck: FAILED");
    }

    /// <summary><c>shadow.dynsoft</c>: the pad, the pass block's word, the texts.</summary>
    private static void DynSoftByHand(Checker check)
    {
        // the pad by hand: 0.05 m and twice 4.9143 texels of a 1/size face at distance d, plus twice shadow.soft's texels past the
        // box's 1.4143 diagonal while the knob is on
        check.Expect(HotPadSoft(false, 4f) == 0f && MathF.Abs(HotPadSoft(true, 4f) - 2.5857f) < 1e-5f && HotPadSoft(true, 0f) == 0f
                     && HotPadSoft(true, 1f) == 0f && HotPadSoft(true, 16f) > HotPadSoft(true, 4f),
                     "dynsoft: the soft read reaches shadow.soft less the box's 1.4143 texels further (2.5857 at 4), never less, and 0 off");
        bool was = Shadows.DynSoft.V;
        var pb = default(PassBlock);
        try
        {
            Shadows.DynSoft.V = true;
            AlloyRenderer.PassBlockForCheck(&pb);
            float on = pb.MoverSoft, padOn = HotPad(5f);
            Shadows.DynSoft.V = false;
            AlloyRenderer.PassBlockForCheck(&pb);
            check.Expect(on == 1f && pb.MoverSoft == 0f, $"dynsoft: the pass block's uMoverSoft reads {on} on and {pb.MoverSoft} off, want 1 and 0");
            float want = 10f / _cubeDynSize * HotPadSoft(true, AlloyLights.ShadowSoft);
            check.Expect(MathF.Abs(padOn - HotPad(5f) - want) < 1e-5f, $"dynsoft: the hot pad 5 m out reads {padOn} on and {HotPad(5f)} off, want {want} more");
        }
        finally { Shadows.DynSoft.V = was; }
        check.Expect(Shadows.DynSoft.Default, "dynsoft: the knob defaults on");
        string lib = AlloyLights.LocalShadowLib, debt = ShaderSource.Get("cx_moverdebt.glsl");
        check.Expect(lib.Contains("if (uMoverSoft > 0.5 && uLocalPcss.x > 0.0 && uLocalSoft.x > 0.0 && taps > 0)")
                     && lib.Contains("float rd = CxPenumbra(uLocalDynShadowRaw, pg - 1.0, d, su, sv, m, md, near, far, t, N, slope, full);")
                     && lib.Contains("return CxLocalDynSoft(vd, d, su, sv, N, slope, pg, m, m, near, far, t * rd, 0.0, rot, taps);"),
                     "dynsoft: CxMoverVisQ's soft read searches its page and takes #476's disc at the estimate");
        check.Expect(lib.Contains("if (dyn && uMoverSoft > 0.5)")
                     && lib.Contains("tap = dfull || rd <= 0.0;")
                     && lib.Contains("if (!tap) vd = CxLocalDynSoft(vd, d, u1, v1, N, slope, pg, m, cm, dnear, far, rw, viewDepth, rot, taps);")
                     && lib.Contains("if (vd <= 0.0 && uMoverSoft <= 0.5) return mix(1.0, 0.0, uLocalFade[slot]);"),
                     "dynsoft: the record's searched lane sizes the page's disc by the page's own search, its other lane by the still disc's radius");
        // the live filter, and the record's lanes past the first, which keep the moving casters v0.17.3 drew there
        string pick = ShaderSource.Get("cx_shpick.glsl");
        check.Expect(lib.Contains("ddisc = rd > 0.0 && !(uLocalSoft.z > 0.0 && rw < viewDepth * uLocalSoft.z);")
                     && pick.Contains(": movers ? CxLocalShadowFast(ks.y, worldPos, N, kn.y, onMover, viewDepth, rot, false, 2)")
                     && pick.Contains(": movers ? CxLocalShadowFast(ks.z, worldPos, N, kn.z, onMover, viewDepth, rot, false, 0)")
                     && pick.Contains(": movers ? CxLocalShadowFast(ks.w, worldPos, N, kn.w, onMover, viewDepth, rot, false, 0)"),
                     "dynsoft: the live filter floors its page's disc at a texel, and the record's weaker lanes keep the moving casters");
        check.Expect(lib.Contains("float cxMoverRot = -1.0;")
                     && debt.Contains("cxMoverRot = fract((float((hq.x & 1) + 2 * (hq.y & 1)) + 0.5) * 0.25 + uLocalPcss.y);"),
                     "dynsoft: the debt turns its soft read's disc by four rotations over 2x2 of its texels; every other stage dithers");
        check.Expect(ShaderSource.Get("cx_pass.glsl").Contains("    float uMoverSoft; "), "dynsoft: the pass block declares uMoverSoft");
    }

    /// <summary><c>shadow.dynlog</c>: the estimate, the hash and the limits by hand, then two lines over a made-up look.</summary>
    private static int DynLogByHand(Checker check)
    {
        var at = new Vector2(0.029f, 3446.4f);
        Vector3 lamp = new(0f, 0f, 1.5f), caster = new(0f, 1f, 1f);
        float r2 = 100f * 100f;
        // the curve: (1 - f2) / (at.x + at.y f2), f2 = d^2 / R^2; at the light 1 / at.x, past the reach 0
        check.Expect(MathF.Abs(DynLogWeight(lamp, r2, 1f, lamp, at) - 1f / at.X) < 1e-3f && DynLogWeight(lamp, r2, 1f, lamp + new Vector3(0f, 101f, 0f), at) == 0f,
                     "dynlog: the bake's curve at the light and past its reach");
        ReadOnlySpan<Vector4> alone = [new Vector4(lamp, r2)];
        ReadOnlySpan<float> one = [1f];
        float d1 = DynLogDarkenAt(lamp, r2, 1f, caster, 0.3f, alone, one, 0f, 0.1f, at);
        // a second lamp as bright, beside the first: the surface behind the caster faces it, so the share halves (nearly:
        // it stands a little farther); one behind that surface lights none of it
        Vector3 beside = lamp + new Vector3(0.2f, 0f, 0f), behind = new(0f, 4f, 1f);
        ReadOnlySpan<Vector4> two = [new Vector4(lamp, r2), new Vector4(beside, r2)], back = [new Vector4(lamp, r2), new Vector4(behind, r2)];
        ReadOnlySpan<float> ones = [1f, 1f];
        float d2 = DynLogDarkenAt(lamp, r2, 1f, caster, 0.3f, two, ones, 0f, 0.1f, at);
        float d3 = DynLogDarkenAt(lamp, r2, 1f, caster, 0.3f, back, ones, 0f, 0.1f, at);
        float d4 = DynLogDarkenAt(lamp, r2, 1f, lamp + new Vector3(0.1f, 0f, 0f), 0.3f, alone, one, 0f, 0.1f, at);
        check.Expect(MathF.Abs(d1 - 0.9f) < 1e-5f && d2 > 0.43f && d2 < 0.46f && MathF.Abs(d3 - 0.9f) < 1e-5f && MathF.Abs(d4 - 0.9f) < 1e-5f,
                     $"dynlog: a lone lamp darkens 0.9 at floor 0.1 ({d1}), beside an equal one about half that ({d2}), one behind the surface "
                     + $"changes nothing ({d3}), a lamp inside the caster all of it ({d4})");
        ulong h1 = DynLogMix(542, 39, 1) + DynLogMix(32, 21, 3), h2 = DynLogMix(32, 21, 3) + DynLogMix(542, 39, 1);
        check.Expect(h1 == h2 && DynLogMix(542, 39, 1) != DynLogMix(542, 38, 1) && DynLogMix(542, 39, 1) != DynLogMix(542, 39, 3),
                     "dynlog: a set's hash is the same in any order and moves with a part or a reason");
        // the limits: a lamp's quiet, the look's ceiling, the minute's bucket
        var s = new DynLogState();
        long f = 1000, t0 = 5000;
        bool first = DynLogAllow(s, 0, t0, f, 0), again = DynLogAllow(s, 0, t0, f, 1), other = DynLogAllow(s, 1, t0, f, 1);
        bool third = DynLogAllow(s, 2, t0, f, DynLogPerLook), later = DynLogAllow(s, 0, t0 + DynLogLampSeconds * f, f, 0);
        int burst = 0;
        for (int j = 3; j < 3 + 2 * DynLogPerMinute; j++) if (DynLogAllow(s, j % MaxCubes, t0 + DynLogLampSeconds * f, f, 0)) burst++;
        // the bucket: 30, less the two lines at t0, refilled by the ten seconds to 30, less the line at t0 + 10 s
        check.Expect(first && !again && other && !third && later && burst == DynLogPerMinute - 1,
                     $"dynlog: the limits ({first}, {again}, {other}, {third}, {later}; {burst} of a burst, want {DynLogPerMinute - 1})");
        return DynLogLinesByHand(check);
    }

    /// <summary>Two lines over a made-up look: an object of three parts (two drawn, one shadow-only) darkening 81%, and the
    /// empty line after it. The frame's mover list is borrowed for the parts and put back.</summary>
    private static int DynLogLinesByHand(Checker check)
    {
        var s = new DynLogState();
        int n0 = _dMoverCount;
        Span<int> idx = stackalloc int[3], slot = stackalloc int[3];
        for (int q = 0; q < 3; q++) { idx[q] = _dMoverIdx[q]; slot[q] = _liveSlot[q]; }
        string line, empty;
        try
        {
            _dMoverCount = 3;
            for (int q = 0; q < 3; q++)
            {
                _dMoverIdx[q] = q; _liveSlot[q] = MaxCasters - 1 - q;
                s.QObj[q] = 0; s.QWhy[q] = (byte)(q == 2 ? AlloyRenderer.CastWhyRender0 : AlloyRenderer.CastWhyDrawn);
            }
            s.N = 1; s.Obj[0] = 7; s.Parts[0] = 3; s.Why[0] = (1 << AlloyRenderer.CastWhyDrawn) | (1 << AlloyRenderer.CastWhyRender0);
            s.Lo[0] = new Vector3(57.1f, 38.4f, 0f); s.Hi[0] = new Vector3(58.1f, 39.4f, 0.81f); s.Darken[0] = 0.81f;
            line = DynLogLine(s, 0, new Vector3(58.32f, 37.93f, 1.41f), 100f, 1, 0.1f);
            s.NamedCount[0] = 1;
            empty = DynLogLine(s, 0, new Vector3(58.32f, 37.93f, 1.41f), 100f, 0, 0.1f);
        }
        finally
        {
            _dMoverCount = n0;
            for (int q = 0; q < 3; q++) { _dMoverIdx[q] = idx[q]; _liveSlot[q] = slot[q]; }
        }
        check.Expect(line.StartsWith("CasterPass: [dynlog] the lamp at (58.32, 37.93, 1.41), radius 100.0, cube slot 0", StringComparison.Ordinal)
                     && line.Contains("1 moving caster(s) take half or more of its baked light") && line.Contains("shadow.floor 0.10")
                     && line.Contains("; obj 7 '") && line.Contains("up to 81%, 3 part(s): 2 drawn [") && line.Contains(" 1 shadow-only (render 0) ["),
                     $"dynlog: the line over a made-up look reads: {line}");
        check.Expect(empty.Contains("no moving caster takes half of its baked light off a surface behind it now (the last line named 1)"),
                     $"dynlog: the empty line reads: {empty}");
        return 2;
    }
}
