using System;
using System.Diagnostics;
using System.Numerics;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>The area wetness map -- one world-XY texture per area, fitted to the area's own tile grid, updated
/// entirely on the GPU and read per fragment by the lit splice and the grass blade. Two compute passes:
/// <c>scatter</c>, per cover BAKE, latches the top-down first static hit's world Z and its height above the
/// basin's low point (a real depression field), and <c>integrate</c>, per cadence, soaks, dries and drains.</summary>
internal static unsafe partial class Weather
{
    /// <summary>Texels a side, ceiling. RGBA32F: the height channel is a world Z and the relief is compared
    /// at centimetres, which fp16 cannot hold at both ends of an area. 512^2 x 16 B = 4 MB.
    /// ponytail: a bigger area gets fewer texels per metre rather than more memory; the upgrade is a
    /// sparse tile atlas keyed on the tiles the player has visited.</summary>
    private const int MapSizeMax = 512;
    private const int MapSizeMin = 64;
    /// <summary>Slack on the scatter dispatch rect: the cover fit re-latches only past a quarter of its
    /// extent (<c>CasterPass.CoverSlack</c>), so the window can sit that far off the focus.</summary>
    private const float MapRectSlack = 1.35f;

    internal static Knob<bool> Map = null!;
    internal static Knob<float> MapRes = null!, PuddleDepth = null!, Basin = null!, FilmRough = null!, WetDark = null!;
    internal static Knob<int> MapCadence = null!;
    internal static Knob<bool> FilmLights = null!;

    private static float _mapTpm;
    private static IntPtr _mapArea;
    private static bool _mapClear, _mapArrive;
    private static long _mapTicks;
    private static int _mapFrame, _mapTicksDone, _mapScatters;

    private static void DeclareMapKnobs()
    {
        G.Section("");
        Map = G.Toggle("map", "Wetness map", true, Tier.ChatOnly,
                       help: "Wetness, and the puddles that pool in real low ground, are kept in an area-sized map updated on the GPU: rain soaks where it reaches, dries where it stops, and puddles fill basins and shrink from their shorelines. Off falls back to the older per-fragment estimate, which pools nothing in real hollows.").AllowServer();
        MapRes = G.Slider("mapres", "Map detail", 1f, 4f, 0.5f, 3f, "texels/m", Tier.ChatOnly,
                          help: "Texels per metre the map is fitted at. A large area is capped, so it gets fewer.")
                  .Ladder(Quality.Weather, 1.5f, 2f, 3f, 4f).AllowServer();
        MapCadence = G.Slider("mapcadence", "Map update interval", 1, 16, 1, 4, tier: Tier.ChatOnly,
                              help: "Frames between map updates. The soak and drain are integrated by wall clock, so this changes the cost and not the rates.")
                      .Ladder(Quality.Weather, 8, 6, 4, 2).AllowServer();
        Basin = G.Slider("basin", "Basin size", 0.5f, 4f, 0.1f, 1.5f, "m", Tier.ChatOnly,
                         help: "How far out the map looks for the low point a puddle fills toward. Small = many shallow pools, large = fewer broader ones.").AllowServer();
        PuddleDepth = G.Slider("puddledepth", "Puddle depth", 0.005f, 0.12f, 0.005f, 0.03f, "m", Tier.ChatOnly,
                               help: "How deep standing water gets in a full basin. Deeper water floods further up its banks.").AllowServer();
        FilmRough = G.Slider("filmrough", "Water film gloss", 0.1f, 0.4f, 0.01f, 0.22f, tier: Tier.ChatOnly,
                             help: "Roughness of the water film over the glossiest wet ground: low is a mirror, high a matte sheen. Duller ground takes a rougher film, and dark ground a sheen whatever this says. Perceptual, so the low end is still a real lobe and not a needle.").AllowServer();
        FilmLights = G.Toggle("filmlights", "Film highlights", true, Tier.ChatOnly,
                              help: "A water film mirrors the baked static lights around it, each fading out at its own reach. Off = the film takes moving lights only.")
                      .Ladder(Quality.Weather, false, true, true, true).AllowServer();
        WetDark = G.Slider("wetdark", "Wet darkening", 0f, 2f, 0.05f, 1f, tier: Tier.ChatOnly,
                           help: "How far a porous surface darkens and saturates when it soaks -- the albedo is raised to a power, so stone deepens and polished stone barely moves.").AllowServer();
    }

    /// <summary>R4: the film is live, so the cluster build may rank reflection candidates and the lit stage
    /// may walk them. 0 = the build and the stage run exactly as they do on a dry frame.</summary>
    internal static bool Film => Enabled.V && !_off && _wet > 0f && FilmLights.V;

    /// <summary>The map is allocated, has been touched by rain, belongs to the current area and is fit to read.</summary>
    internal static bool MapLive => MapHeld && _vks.MapWetted && _mapArea == FrameInputs.AreaPtr
                                    && !_mapClear && Map.V && !_off;

    /// <summary>The metres a point may stand under the latched surface and still count as open to the sky.
    /// The cover edge knob feathers it, so a lip reads the same way the shelter test does.</summary>
    private static float MapShelterM => MathF.Max(0.25f + CoverSoft.V * 0.25f, 0.1f);

    /// <summary>Per lit / grass program bind: the map's fit and its look terms, and the map itself on its
    /// unit. A zero texels-per-metre is "no map" to every consumer, which falls back to its own read.</summary>
    internal static void MapTerms(bool capturing, out Vector4 xf, out Vector4 p)
    {
        bool on = MapLive && !capturing && Enabled.V;
        float ox = -_vks.MapPad, oy = -_vks.MapPad;
        xf = new Vector4(ox, oy, on ? _mapTpm : 0f, WetStrength.V);
        p = new Vector4(PuddleDepth.V, MathF.Max(PuddleEdge.V * PuddleDepth.V, 1e-4f), MapShelterM, Puddles.V);
    }

    /// <summary>The area edge: the map belongs to the area it was latched in.</summary>
    private static void MapReset() { _mapClear = true; _mapArrive = true; _mapTicks = 0; }

    /// <summary>Context loss: the map texture went with the context, so nothing is latched to an area any more.</summary>
    private static void MapLost() { _mapArea = IntPtr.Zero; _mapClear = true; _mapTicks = 0; }

    /// <summary>The map's square fit over an area's XY extent: the requested detail, capped both ways, and
    /// the texels per metre that actually results. 0 = no area extent yet, so no map.</summary>
    internal static int MapFit(Vector2 extent, float texelsPerMetre, out float tpm)
    {
        RustP18MapFitOut fit = RustHost.P18EnvMapFit(extent, texelsPerMetre);
        tpm = fit.Tpm;
        return fit.Size;
    }

    /// <summary>The three reads every consumer of the map makes; composed into the lit stage (through
    /// <c>cx_wx_lib</c>) and into the grass blade.</summary>
    internal static string MapLib => ShaderSource.Get("cx_wx_map.glsl");

    /// <summary>R2/R3/R4: the map's fit arithmetic, the reflection-list gate and the shader wiring the three
    /// depend on. Called from <see cref="SelfCheck"/> with the composed lit stage in hand.</summary>
    private static void MapSelfCheck(Checker check, string lit)
    {
        // a 16x16-tile area (160 m) at the shipped 3 texels/m fits exactly, under the cap
        int s = MapFit(new Vector2(160f, 160f), 3f, out float tpm);
        check.Expect(s == 480 && MathF.Abs(tpm - 3f) < 1e-4f, "the map fits a 160 m area at the detail asked for");
        // ...a 32x32-tile one is capped, and the texels per metre falls out of the cap, never the knob
        s = MapFit(new Vector2(320f, 320f), 4f, out tpm);
        check.Expect(s == MapSizeMax && MathF.Abs(tpm - MapSizeMax / 320f) < 1e-4f,
          "a large area is capped and reports the detail it actually got");
        // a non-square area fits its LONGER side, so the whole area is covered
        s = MapFit(new Vector2(80f, 200f), 2f, out tpm);
        check.Expect(s == 400 && MathF.Abs(tpm - 2f) < 1e-4f, "the fit spans the longer side of a non-square area");
        check.Expect(MapFit(default, 3f, out _) == 0 && MapFit(new Vector2(4f, 4f), 0.5f, out _) == MapSizeMin,
          "no area extent means no map, and a tiny area still gets the floor");

        bool en = Enabled.V; float w = _wet; bool fl = FilmLights.V;
        Enabled.V = true; _wet = 0f; FilmLights.V = true;
        check.Expect(!Film, "a dry frame walks no film highlights");
        _wet = 0.5f;
        check.Expect(Film, "a wet frame walks them");
        FilmLights.V = false;
        check.Expect(!Film, "film highlights off walks none");
        Enabled.V = en; _wet = w; FilmLights.V = fl;

        check.Expect(lit.IndexOf("vec4 CxWetMap(", StringComparison.Ordinal) < lit.IndexOf("vec4 wxM = CxWetMap(vWorld.xy);", StringComparison.Ordinal)
          && lit.Contains("CxWetShelter(wxM, vWorld.z)") && lit.Contains("CxWetDepth(wxM)"),
          "the lit splice reads the area wetness map through the library composed above it");
        check.Expect(lit.Contains("albedo = CxWetSoak(albedo, uWeatherLook.x * (wxPoro * wxWet + wxFilm));")
          && lit.Contains("albedo = CxWetSoak(albedo, uWeatherLook.x * wxPoro * wxSoak);")
          && lit.Contains("float wxSoak = max(wxWet, wxStandSoak);")
          && !lit.Contains("rough = mix(rough, 0.03, wxPuddle)")
          && lit.Contains("rough * mix(0.6, CX_WX_PORO_ROUGH, wxPoro)")
          && !lit.Contains("0.25 * wxWet") && !lit.Contains("spec = max(spec,"),
          "damp ground keeps a dielectric F0 and porous ground keeps its roughness");
        check.Expect(lit.Contains("const float CX_WX_MICRO_AMP = 2.0;") && lit.Contains("float wxMicro = CxWxMicro(uWxMapP.x, uWxMapP.w, n1, wxFine, wxPoro);")
          && lit.Contains("smoothstep(CX_WX_FILM_FAR_M.x, CX_WX_FILM_FAR_M.y, vDepth)")
          && lit.IndexOf("wxPoro = CxWxPoroOf(", StringComparison.Ordinal) < lit.IndexOf("float wxMicro", StringComparison.Ordinal),
          "the micro-relief outruns a full basin, and porosity is known before the film forms");
        check.Expect(lit.IndexOf("wxFilmRough = wxLook.y;", StringComparison.Ordinal)
            < lit.IndexOf("if (wxFilm >= cxCoat) cxCoatRough = wxFilmRough;", StringComparison.Ordinal)
          && lit.Contains("cxCoat = max(cxCoat, wxFilm);"),
          "standing water reaches the lighting as the material's clear coat");
        check.Expect(lit.Contains("wxFilmRough = CxWeatherRippleRough(wxFilmRough, wxRing, wxAmp, uCoverLayer.w);"),
          "the rain rings roughen the film and not the bed under it");
        check.Expect(lit.IndexOf("vec3 CxFilmStatics(", StringComparison.Ordinal) < lit.IndexOf("specLight += CxFilmStatics(", StringComparison.Ordinal)
          && lit.Contains("if (wxFilm > 0.0 && baked && cxCoat > 0.0 && uCapture != 2 && !CxGlossy(rough))")
          && lit.Contains("| (wxFilm > 0.0 && baked && cxCoat > 0.0 && !CxGlossy(rough) ? CX_GB_FILM : 0u)"),
          "the film's static highlights are gated on the film");
        string build = ShaderStages.Source(AlloyLights.ShdClusterCs);
        check.Expect(build.Contains("uClCount[id * 3u] = n | (live << 16u);") && build.Contains("uClCount[id * 3u + 1u] = liveCand << 16u | volRest << 8u | volCand;")
          && build.Contains("uClCount[id * 3u + 2u] = coldCand | (kept << 16u);"),
          "the cluster build writes all three header words");
        check.Expect(ShaderSource.Get("cx_wx_int_c.glsl").Contains("if (m.z <= CX_WX_UNVISITED) return;")
          && ShaderSource.Get("cx_wx_scat_c.glsl").Contains("uniform sampler2D uCoverDepth;"),
          "the two map compute stages integrate only latched texels and latch off the cover depth");
        check.Expect(GrassField.EmbeddedFs.Contains("vec4 gWx = CxWetMap(vWorld.xy);")
          && !GrassField.EmbeddedFs.Contains("albedo *= 1.0 - uLook.w * uLook.z;"),
          "the grass blade reads the same map instead of its own hard-coded copy");
    }

    /// <summary>The share of its own reflectance a fully soaked surface keeps -- <c>CX_WX_SOAK_FLOOR</c> in
    /// <c>cx_wx_soak</c>, here so the self-check pins the two together.</summary>
    internal const float SoakFloor = 0.45f;
    /// <summary>A leaf takes this share of the exponent stone does -- <c>CX_WX_LEAF_SOAK</c>.</summary>
    internal const float LeafSoak = 0.5f;

    /// <summary>R5: <c>cx_wx_soak</c>'s <c>CxWetSoak</c>, transcribed -- the factor a soak of
    /// <paramref name="k"/> extra exponent leaves of an albedo of luminance <paramref name="lum"/>. Never
    /// under <see cref="SoakFloor"/>, which is the whole point: the bare power it replaced ran a blade's
    /// 0.05 albedo to 0.0025 at the top of the darkening knob, which is black.</summary>
    internal static float SoakFactor(float lum, float k) => RustHost.P18EnvMapSoakFactor(lum, k);

    /// <summary>R5: the bounded soak and the reimagined shelter edge -- the maths in C#, the wiring in the
    /// stages that read them.</summary>
    private static void SurfaceLookSelfCheck(Checker check, string lit)
    {
        string soak = ShaderSource.Get("cx_wx_soak.glsl"), edge = ShaderSource.Get("cx_wx_edge.glsl");
        check.Expect(soak.Contains($"const float CX_WX_SOAK_FLOOR = {SoakFloor.ToString(System.Globalization.CultureInfo.InvariantCulture)};")
          && soak.Contains($"const float CX_WX_LEAF_SOAK = {LeafSoak.ToString(System.Globalization.CultureInfo.InvariantCulture)};")
          && soak.Contains("float kMax = log2(CX_WX_SOAK_FLOOR) / log2(lum);")
          && soak.Contains("return pow(a, vec3(1.0 + min(k, kMax)));"),
          "the soak library caps the EXPONENT per fragment, at the floor this suite transcribes");
        // dry is untouched, bit for bit, at every luminance
        bool dry = true, floored = true, monotone = true;
        for (int i = 1; i < 100; i++)
        {
            float lum = i * 0.01f;
            dry &= SoakFactor(lum, 0f) == 1f;
            float prev = 1f;
            // the knobs' own ceiling: wetdark 2 x porosity 1 x wetness 1, and every step under it
            for (int j = 1; j <= 20; j++)
            {
                float f = SoakFactor(lum, j * 0.1f);
                floored &= f >= SoakFloor - 1e-4f && f <= 1f + 1e-6f;
                monotone &= f <= prev + 1e-6f;
                prev = f;
            }
        }
        check.Expect(dry, "a dry fragment takes the albedo it always had, at every luminance");
        check.Expect(floored, $"no wetness, porosity or darkening setting takes a surface under {SoakFloor:F2} of its own albedo");
        check.Expect(monotone, "...and a higher darkening setting is never BRIGHTER than a lower one");
        // the reported bug: a dark blade at the top of the darkening knob. Before the cap this was 0.0025.
        check.Expect(SoakFactor(0.05f, WetDark.Max * LeafSoak) >= SoakFloor - 1e-4f
          && !GrassField.EmbeddedBladeFs.Contains("albedo *= 1.0 - uLook.w * uLook.z;"),
          "the procedural blade's linear scale is gone -- it went NEGATIVE past darkening 1 at full wetness");
        check.Expect(GrassField.EmbeddedFs.Contains("albedo = CxWetSoak(albedo, uLook.w * gWet * CX_WX_LEAF_SOAK);")
          && GrassField.EmbeddedBladeFs.Contains("albedo = CxWetSoak(albedo, uLook.w * bWet * CX_WX_LEAF_SOAK);")
          && lit.Contains("albedo = CxWetSoak(albedo, uWeatherLook.x * (wxPoro * wxWet + wxFilm));"),
          "both grass stages and the film take the bounded soak, and foliage takes a leaf's share of it");

        // the shelter edge: the cover map's own resolution, filtered in WORLD space, with the area map's
        // coarse test demoted to the out-of-window fallback it is
        check.Expect(edge.Contains("float CxWetOpen(vec3 worldPos, vec3 N, float fallback)")
          && edge.Contains("CX_WX_VOGEL")
          && edge.Contains("open += texture(uSunShadow, vec4(uv + rot * CX_WX_VOGEL[i], uCoverLayer.x, ref));")
          && edge.Contains("float a0 = CxWxEdgeAngle(worldPos.xy);")
          && !edge.Contains("floor(worldPos.xy * CX_WX_EDGE_CELL)")
          && edge.Contains("return CxWetOpenShape(open, worldPos.xy, uWxEdge.z);")
          && edge.Contains("return clamp(smoothstep(0.15, 0.85, open + n * breakup * 4.0 * open * (1.0 - open)), 0.0, 1.0);"),
          "the shelter test is a world-rotated disk of hardware compares on the cover layer, thresholded through a breakup");
        string shel = ShaderSource.Get("cx_wx_shel_c.glsl");
        string snowBlur = ShaderSource.Get("cx_wx_snowblur_c.glsl");
        int snowSampleAt = edge.IndexOf("vec4 CxSnowFieldSample(", StringComparison.Ordinal);
        int snowOpenAt = edge.IndexOf("float CxSnowOpen(", StringComparison.Ordinal);
        string snowSampleBody = snowSampleAt >= 0 && snowOpenAt > snowSampleAt ? edge[snowSampleAt..snowOpenAt] : "";
        check.Expect(shel.Contains("open = CxWetOpenShape(open / float(CX_WX_SHEL_TAPS), p.xy, uEdge.z);")
          && shel.Contains("CxCoverPcf(")
          && shel.Contains("float href = d - uHollow * (1.0 + 5.0 * pileWidthM * rr);")
          && edge.Contains("const float CX_WX_TOP_UP = 0.75;")
          && edge.Contains("float ground = smoothstep(0.15, 0.55, N.z);")
          && edge.Contains("CxWxTop(worldPos, uv) ? textureLod(uWxShelter, uv, 0.0).yzw : vec3(0.0)")
          && edge.Contains("if (N.z >= CX_WX_TOP_UP && CxWxTop(worldPos, uv)) return textureLod(uWxShelter, uv, 0.0).x;")
          && edge.Contains("float CxSnowFieldEval(")
          && snowSampleBody.Length > 0
          && !snowSampleBody.Contains("CxWxTop(")
          && !snowSampleBody.Contains("uWxShelter")
          && snowSampleBody.Contains("if (ref <= q00.w - softZ) return vec4(1.0, 0.0, 0.0, 0.0);")
          && snowBlur.Contains("float CxSnowOpenCeiling(")
          && edge.Contains("float CxSnowOpen(")
          && edge.Contains($"layout(binding = {ShelterUnit}) uniform sampler2D uWxShelter;"),
          "the shelter cache serves rain while snow and wall drift read solely from the bimodal snow field (never uWxShelter/CxWxTop)");
        check.Expect(lit.Contains("wxShelFb = wxMapped ? CxWetShelter(wxM, vWorld.z) : 1.0;")
          && lit.Contains("CxSnowFieldSample(vWorld, Ng, wxShelFb, uOit == 0, uSnowLook.z > 0.0 && up > 0.72)")
          && lit.Contains("wxWetExp = CxWetOpenFast(vWorld, Ng, wxShelFb);")
          && !ShaderSource.Get("cx_wx_litsplice.glsl").Contains("CxWeatherExposure(")
          && !ShaderSource.Get("cx_wx_litsplice.glsl").Contains("CxWxDriftFast(")
          && GrassField.EmbeddedFs.Contains("float gOpen = CxWetOpenFast(vWorld, vec3(0.0, 0.0, 1.0), gMapped ? CxWetShelter(gWx, vWorld.z) : 1.0);")
          && GrassField.EmbeddedBladeFs.Contains("CxWetOpenFast(vWorld, vec3(0.0, 0.0, 1.0), bMapped ? CxWetShelter(bWx, vWorld.z) : 1.0)")
          && GrassField.EmbeddedFs.Contains("CxSnowOpen(vWorld, vec3(0.0, 0.0, 1.0), 1.0, uCoverEsmP.z > 0.5)")
          && GrassField.EmbeddedBladeFs.Contains("CxSnowOpen(vWorld, vec3(0.0, 0.0, 1.0), 1.0, uCoverEsmP.z > 0.5)"),
          "wetting and snowing draw shelter consistently across lit and grass stages, with the area map only as fallback past the cover window");
        check.Expect(lit.Contains("wxWet = max(wxWet, wxBand * wxWetAmt * wxWetExp * uWxRun.x);")
          && lit.Contains("vec4 wxFoot = CxWetMap(vWorld.xy + Ng.xy * CX_WX_FOOT_M);")
          && lit.Contains("* smoothstep(-CX_WX_SHORE * uWxMapP.x, 0.0, wxD) * uWxRun.y;")
          && lit.Contains("N = normalize(mix(N, Ng, wxLook.z));") && !lit.Contains("mix(N, vec3(0.0, 0.0, 1.0), wxFilm)"),
          "the run-off band reads the ground beside the wall, the shoreline has a rim, and the film flattens toward the GEOMETRIC normal");
        // the kernel's fit: the knob is the feather in metres, and a zeroed one still filters
        check.Expect(MathF.Abs(MathF.Max(1f * EdgeKernelShare, EdgeKernelMinM) - 0.4f) < 1e-5f
          && MathF.Max(0f * EdgeKernelShare, EdgeKernelMinM) == EdgeKernelMinM
          && EdgeTaps.Max == EdgeTapsMax && edge.Contains($"const int CX_WX_EDGE_TAPS = {EdgeTapsMax};"),
          "the kernel radius follows the cover-edge knob, floors at a cover texel, and the tap knob cannot outrun the loop");
    }

    /// <summary>The luminance under which the area gives a film no sky to mirror (<c>CX_WX_SKY_MIN</c>), and the engine's
    /// grey env level it mirrors then (<c>CX_ENV_GREY_LIN</c>): here so the self-check pins the stages to them.</summary>
    internal const float SkyMin = 1e-4f, EnvGreyLin = 0.4098f;

    /// <summary>The share of its dry albedo a grey bed of luminance <paramref name="lum"/> keeps under a film. With
    /// <paramref name="layer"/> it soaks once at the larger of the damp and the standing water as it lies (before the film's
    /// look); without, the stage's one combined soak of the damp and the film's coat weight <paramref name="coat"/>.</summary>
    internal static float FilmBedFactor(float lum, float dark, float poro, float wet, float film, float coat, bool layer)
        => layer ? SoakFactor(lum, dark * poro * MathF.Max(wet, film)) : SoakFactor(lum, dark * (poro * wet + coat));

    /// <summary><c>cx_wx_lib</c>'s <c>CxWxSkyTint</c>, transcribed: the fog's target along a ray of rise <paramref name="rz"/>
    /// while the area fogs, else the sky dome, and the engine's grey where neither has a colour.</summary>
    internal static Vector3 FilmSkyTint(bool fogOn, Vector3 fog, Vector3 sky, float skyMix, float rz)
    {
        float t = Math.Clamp((rz + 0.35f) / 0.35f, 0f, 1f);
        Vector3 c = fogOn ? Vector3.Lerp(fog, sky, skyMix * t * t * (3f - 2f * t)) : sky;
        return Vector3.Dot(c, new Vector3(0.2126f, 0.7152f, 0.0722f)) > SkyMin ? c : new Vector3(EnvGreyLin);
    }

    /// <summary><c>weather.puddlelayer</c>: a film keeps its bed at one soak and mirrors a sky that is never black, in C#
    /// against hand-written oracles, and the lit stage carries both. Advisory, like the rest of this suite.</summary>
    private static void PuddleLayerSelfCheck(Checker check, string lit)
    {
        // a dark stock bed like the reported leaf litter, luminance 0.17 (porosity 0.91 and a film weight of 0.39 by
        // CxWxPoroOf and CxWxFilmLook), under a full film at the shipped darkening: v0.14.0's two soaks kept a fifth of its dry
        // albedo, the stage's one combined soak stops at the floor, and the layer keeps what the soaked ground round it keeps,
        // which on a lighter bed (luminance 0.5) is more than the combined soak leaves
        float was = FilmBedFactor(0.17f, 1f, 0.91f, 1f, 1f, 0.39f, false), now = FilmBedFactor(0.17f, 1f, 0.91f, 1f, 1f, 0.39f, true);
        float wasMid = FilmBedFactor(0.5f, 1f, 0.91f, 1f, 1f, 0.39f, false), nowMid = FilmBedFactor(0.5f, 1f, 0.91f, 1f, 1f, 0.39f, true);
        check.Expect(MathF.Abs(was - SoakFloor) < 1e-4f && MathF.Abs(now - SoakFactor(0.17f, 0.91f)) < 1e-6f
          && MathF.Abs(nowMid - SoakFactor(0.5f, 0.91f)) < 1e-6f && nowMid > wasMid + 0.05f,
          $"a film's bed soaks once, as the wet ground round it does ({now:F3} and {nowMid:F3} of its albedo, the combined soak {was:F3} and {wasMid:F3})");
        bool floored = true, same = true, soaked = true;
        for (int i = 1; i < 100; i++)
        {
            float lum = i * 0.01f;
            for (int j = 0; j <= 4; j++)
            {
                float f = FilmBedFactor(lum, WetDark.Max, 1f, j * 0.25f, 1f, 1f, true);
                floored &= f >= SoakFloor - 1e-4f;
                same &= MathF.Abs(f - FilmBedFactor(lum, WetDark.Max, 1f, 1f, 0f, 0f, true)) < 1e-6f;
            }
            soaked &= FilmBedFactor(lum, 1f, 1f, 0f, 1f, 1f, true) < 1f;
        }
        check.Expect(floored && same && soaked,
          "...never under the soak floor, the fully wet bed whatever the damp, and still soaked where the damp has dried round standing water");
        static bool Close(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 1e-4f;
        Vector3 fog = new(0.1f), sky = new(0.2f, 0.3f, 0.6f), grey = new(EnvGreyLin);
        check.Expect(Close(FilmSkyTint(true, fog, sky, 0.75f, 1f), new Vector3(0.175f, 0.25f, 0.475f))
          && Close(FilmSkyTint(true, fog, default, 0f, 1f), fog) && Close(FilmSkyTint(false, fog, sky, 0.75f, 1f), sky)
          && Close(FilmSkyTint(false, fog, default, 0.75f, 1f), grey) && Close(FilmSkyTint(true, default, default, 0f, 1f), grey),
          "with no probe a film mirrors the fog's sky overhead, the dome where the area does not fog, and the engine's grey where neither gives a colour");
        string lib = ShaderSource.Get("cx_wx_lib.glsl");
        check.Expect(lib.Contains("vec3 sky = uFogParams.x != 0.0 ? mix(uFogColor.rgb, uFogSkyColor, uFogSky.x * smoothstep(-0.35, 0.0, R.z)) : uFogSkyColor;")
          && lib.Contains("return dot(sky, CX_WX_SOAK_LUMA) > CX_WX_SKY_MIN ? sky : CX_ENV_GREY_LIN;")
          && GlslConst(lib, "CX_WX_SKY_MIN") == SkyMin
          && lit.Contains($"const vec3 CX_ENV_GREY_LIN = vec3({EnvGreyLin.ToString(System.Globalization.CultureInfo.InvariantCulture)});"),
          "the stage's sky fallback is the one this suite transcribes");
        // ...and the Vulkan reflections' resolve rebuilds that sky off SceneFog.FilmSky's two ends, at every rise
        static Vector3 Along(Vector3 h, Vector3 z, float rz)
        {
            float t = Math.Clamp((rz + 0.35f) / 0.35f, 0f, 1f);
            Vector3 c = Vector3.Lerp(h, z, t * t * (3f - 2f * t));
            return Vector3.Dot(c, new Vector3(0.2126f, 0.7152f, 0.0722f)) > SkyMin ? c : new Vector3(EnvGreyLin);
        }
        bool ends = true;
        foreach (float rz in new[] { -1f, -0.2f, 0f, 0.6f })
            ends &= Close(Along(fog, Vector3.Lerp(fog, sky, 0.75f), rz), FilmSkyTint(true, fog, sky, 0.75f, rz))
                    && Close(Along(default, sky, rz), FilmSkyTint(true, default, sky, 1f, rz))
                    && Close(Along(sky, sky, rz), FilmSkyTint(false, fog, sky, 0.75f, rz));
        string res = ShaderSource.Get("cx_ssrres_f.glsl"), rec = ShaderSource.Get("cx_reflrec.glsl");
        check.Expect(ends && res.Contains("vec3 sky = mix(uWxSky, uWxSkyUp, smoothstep(-0.35, 0.0, R.z));")
          && res.Contains("return Luma(sky) > CX_SSR_SKY_MIN ? sky : CX_SSR_SKY_GREY;") && GlslConst(res, "CX_SSR_SKY_MIN") == SkyMin
          && res.Contains($"const vec3 CX_SSR_SKY_GREY = vec3({EnvGreyLin.ToString(System.Globalization.CultureInfo.InvariantCulture)});")
          && res.Contains(": CxSsrFilmSky(R) * max(CxRecSky(uRecN, uRecW, px), 0.0);")
          && rec.Contains("oReflN = vec4(CxOctEncode(N), sky ? rough + CX_SSR_SKY : rough, 1.0 / gl_FragCoord.w);")
          && rec.Contains("oReflW = sky ? vec4(max(w.r, max(w.g, w.b)), cxReflSky, 0.0, 0.0) : vec4(w, 0.0);")
          && rec.Contains("rough = sky ? r.z - CX_SSR_SKY : r.z;") && rec.Contains("if (sky) w = vec3(w.r);")
          && rec.Contains("float cxReflSky = -1.0;") && GlslConst(rec, "CX_SSR_SKY") > 1f,
          "the reflections' resolve takes a film's mirrored sky back out where the screen answers, as it does a probe, off a record "
          + "flag past every roughness");
        // ...at the light it took: the lit stage hands the record that light times the sky's own weight, and the tail puts it
        // per unit of the record's weight before the fog, dissolve and silhouette scale both alike
        int lightAt = lit.IndexOf("cxReflSky = max(dot(ambient + diffuse, CX_WX_SOAK_LUMA), 0.0) * wxSkyK;", StringComparison.Ordinal);
        int perAt = lit.IndexOf("cxReflSky /= max(max(max(reflW.r, max(reflW.g, reflW.b)) * ((1.0 - envMix) * reflShade), reflFilm.r), 1e-6);",
                                StringComparison.Ordinal);
        int filmAt = lit.IndexOf("reflFilm = vec3(min(", StringComparison.Ordinal), outAt = lit.IndexOf("CxReflOut(N, mix(rough", StringComparison.Ordinal);
        check.Expect(lightAt >= 0 && filmAt > lightAt && perAt > filmAt && outAt > perAt
          && lit.Contains("vec3 wxSkyW = CxWxSkyTint(reflect(-V, N)) * wxSkyK;"),
          "the record carries the light the film's sky took, per unit of its own weight, set before the record is written");
        int coatAt = lit.IndexOf("specLight += (ambient + diffuse) * cw;", StringComparison.Ordinal);
        int skyAt = lit.IndexOf("specLight += (ambient + diffuse) * wxSkyW;", StringComparison.Ordinal);
        int tailAt = lit.IndexOf("wxTransmit = 1.0 - max(", StringComparison.Ordinal);
        int standAt = lit.IndexOf("float wxStandSoak = wxFilm;", StringComparison.Ordinal);
        int lookAt = lit.IndexOf("wxFilm = wxLook.x;", StringComparison.Ordinal);
        check.Expect(lit.Contains("bool wxLayer = uSnowPom.w > 0.5;")
          && standAt >= 0 && standAt < lookAt && lit.Contains("float wxSoak = max(wxWet, wxStandSoak);")
          && lit.Contains("if (uSnowPom.w > 0.5 && wxFilm > 0.0 && cxCoat > 0.0 && uCapture != 1 && uProbeMips <= 0.0)")
          && coatAt >= 0 && coatAt < skyAt && skyAt < tailAt && lit.Contains("gCoatProbe += wxSkyW;"),
          "under the layer the film soaks its bed once, and mirrors the sky after the coat's own term, coupled for the deferred lamps");
    }

    private static string MapStats() => !Map.V ? ", map off" : _vks.MapFailed ? ", map UNAVAILABLE"
        : MapLive ? $", map {_vks.MapSize}^2 @{_mapTpm:F2}/m ({_mapTicksDone} ticks / {_mapScatters} latches)" : ", map idle";
}
