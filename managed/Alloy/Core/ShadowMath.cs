using System;
using System.Numerics;
using System.Runtime.InteropServices;
using CX.Framework;

namespace CX.Alloy;

/// <summary>
/// Pure light-space matrix math for the shadow-map pipeline. No engine or GL deps -- exercised headless by
/// <see cref="SelfCheck"/>. Built with System.Numerics (row-vector, row-major, RH); NWN's world is Z-up, and
/// the GL-facing layout and handedness reconciliation happens where these feed a shader.
/// </summary>
public static partial class ShadowMath
{
    /// <summary>
    /// Light view-projection for a directional light along unit <paramref name="lightDir"/>, fitted to the
    /// sphere (<paramref name="center"/>, <paramref name="radius"/>). <paramref name="upstreamMargin"/>
    /// extends the frustum TOWARD the light, so a caster between light and sphere clears the near plane.
    /// </summary>
    /// <param name="upX">the caller's <see cref="LatchUpX"/> verdict; null picks by the bare threshold.</param>
    public static Matrix4x4 DirectionalLightViewProj(Vector3 lightDir, Vector3 center, float radius, float upstreamMargin, int mapSize = 0,
                                                     bool? upX = null)
        => RustHost.P19TailsShadowDirectionalVp(lightDir, center, radius, upstreamMargin, mapSize, upX);

    /// <summary>
    /// Half-extent of sun cascade <paramref name="i"/> of <paramref name="count"/>, out to
    /// <paramref name="maxDist"/> world units. The cascades are CONCENTRIC on the shadow focus, not fitted to
    /// camera-frustum corners: a fit that does not depend on camera orientation cannot re-shape as the camera
    /// orbits, which is what keeps the texel snap locked to the world. Radii halve inward.
    /// </summary>
    public static float CascadeRadius(int i, int count, float maxDist)
        => RustHost.P19TailsShadowCascadeRadius(i, count, maxDist);

    // P13 (Issues Log #416): cascade 0's zoom ladder. Only cascade 0 moves within the zoom; cascade 1 takes the fixed
    // cascade 0's extent while zoomed, and every cascade past it keeps its own.
    /// <summary>The smallest half-extent cascade 0 shrinks to (a face at the focus stays inside the cascade, clear of its
    /// fade band, at any shadow distance), and how far past a held rung the want must go before cascade 0 steps out.</summary>
    public const float ZoomFitMin = 2.75f, ZoomFitHold = 0.15f;

    /// <summary>Rung <paramref name="step"/> of cascade 0's zoom ladder: step 0 is the fixed cascade 0 <paramref name="r0"/>
    /// bit for bit; step 1 is half of it, and each step past that a further sqrt(2) smaller.</summary>
    public static float ZoomFitRung(float r0, int step) => step <= 0 ? r0 : r0 * MathF.Pow(2f, -0.5f * (step + 1));

    /// <summary>The rung for a camera <paramref name="depth"/> from the focus: the finest covering <paramref name="k"/> times
    /// it (at least <see cref="ZoomFitMin"/>), taken at once; a held <paramref name="latched"/> rung steps out only once the
    /// want passes it by <see cref="ZoomFitHold"/>. 0 (the fixed fit) for a k or depth that is not positive.</summary>
    public static int ZoomFitStep(float r0, float depth, float k, int latched)
    {
        if (!(k > 0f) || !(depth > 0f)) return 0;
        float want = MathF.Max(ZoomFitMin, k * depth);
        int maxStep = 0;
        while (maxStep < 16 && ZoomFitRung(r0, maxStep + 1) >= ZoomFitMin) maxStep++;
        int ideal = 0;
        while (ideal < maxStep && ZoomFitRung(r0, ideal + 1) >= want) ideal++;
        if (latched <= 0 || latched > maxStep || ideal >= latched) return ideal;         // finer, or the same, at once
        return ZoomFitRung(r0, latched) * (1f + ZoomFitHold) < want ? ideal : latched;   // out only past the hold
    }

    /// <summary>Cascade <paramref name="i"/>'s half-extent with cascade 0 at <paramref name="r0"/>: cascade 1 takes the fixed
    /// cascade 0's extent and the rest keep their own. <see cref="CascadeRadius"/> bit for bit where <paramref name="r0"/>
    /// is not under the fixed cascade 0, or with fewer than three cascades (there the next cascade out is the last).</summary>
    public static float CascadeRadiusZoomed(int i, int count, float maxDist, float r0)
    {
        float r0Fixed = CascadeRadius(0, count, maxDist);
        if (count < 3 || !(r0 > 0f) || !(r0 < r0Fixed)) return CascadeRadius(i, count, maxDist);
        return i <= 0 ? r0 : i == 1 ? r0Fixed : CascadeRadius(i, count, maxDist);
    }

    // P15 (Issues Log #416): the sun's depth bias against its cascade's texel.
    /// <summary>The texel <c>shadow.csmbias</c>'s default was set on: cascade 0 of the default setup (120 m over four
    /// cascades, a 15 m half-extent over 2048 px), 15/1024 m.</summary>
    public const float SunBiasTexelRef = 15f / 1024f;

    /// <summary>A creature's sun bias against moving casters, in metres, on a cascade of <paramref name="texel"/> metres:
    /// <paramref name="bias"/> where the texel is <see cref="SunBiasTexelRef"/> or coarser, the same share of a texel where
    /// it is finer (a close-up or 4096 px cascade keeps the bias's acne margin and loses its gap), and
    /// <paramref name="bias"/> bit for bit when <paramref name="fit"/> is off.</summary>
    public static float SunBiasFit(float bias, float texel, bool fit)
        => fit && texel > 0f && texel < SunBiasTexelRef ? bias * (texel / SunBiasTexelRef) : bias;

    /// <summary>The same rule as the receiver applies it, one cap in DEVICE units for every cascade: <paramref name="bias"/>
    /// over <see cref="SunBiasTexelRef"/> of a <paramref name="mapSize"/>-texel cascade, since a cascade's depth range over
    /// its texel is the map size. min(that cascade's flat device bias, this) is <see cref="SunBiasFit"/> over its range.
    /// 0, which the receiver reads as no cap, when <paramref name="fit"/> is off or nothing is set.</summary>
    public static float SunBiasDynCap(float bias, int mapSize, bool fit)
        => fit && bias > 0f && mapSize > 0 ? bias / (mapSize * SunBiasTexelRef) : 0f;

    /// <summary>The sun's penumbra scale -- shadow-map TEXELS of penumbra radius per unit of STORED depth
    /// between receiver and blocker, for a sun of angular diameter <paramref name="angleDeg"/> over a
    /// <paramref name="mapSize"/>-texel cascade. One number for every cascade, since a cascade's depth range
    /// over its texel is always the map size. 0 for a non-positive input: the receiver reads that as no search.</summary>
    public static float SunPenumbraScale(float angleDeg, int mapSize)
        => RustHost.P19TailsShadowSunPenumbraScale(angleDeg, mapSize);

    /// <summary>
    /// One face of a point light's depth cube: a 90&deg; perspective from <paramref name="lightPos"/> along
    /// face <paramref name="face"/> (0..5 = +X,-X,+Y,-Y,+Z,-Z), fitted to [<paramref name="near"/>,
    /// <paramref name="far"/>]. The standard GL cube-map face basis, so the face round-trips with a
    /// <c>samplerCube</c> sampled by <c>fragWorld - lightPos</c>. RH lookAt * D3D [0,1] * GL clip-z remap.
    /// </summary>
    public static Matrix4x4 PointLightFaceViewProj(Vector3 lightPos, int face, float near, float far)
        => RustHost.P19TailsShadowPointFaceVp(lightPos, face, near, far);

    /// <summary>Inverse of the point-light face projection's stored depth: a device depth <paramref name="sd"/>
    /// -&gt; the view-space distance along that face's major axis (<c>sd=0</c> near, <c>sd=1</c> far). The
    /// receiver compares with the SAME formula against <c>max(|dx|,|dy|,|dz|)</c> of
    /// <c>fragWorld-lightPos</c>: raw device depth is nearly all ~1.0 and compares badly.</summary>
    public static float LinearizeFaceDepth(float sd, float near, float far)
        => RustHost.P19TailsShadowLinearizeFaceDepth(sd, near, far);

    /// <summary>Look direction of cube face <paramref name="face"/> -- the caster cull's "is this in front of
    /// the face" axis. Exposed rather than duplicated at the call site: a face axis that disagreed with the
    /// matrix it culls for would drop exactly the casters that face actually sees.</summary>
    public static Vector3 CubeFaceForward(int face)
        => RustHost.P19TailsShadowCubeFaceFwd(face);

    /// <summary>Radius slack every caller of <see cref="SphereInCameraFrustum"/> applies: covers the
    /// mirrored reflection-subframe camera and one frame of camera-turn latency without re-introducing pop.
    /// One constant on purpose -- the light cull and the cube-bake cull must give the same answer to "is this
    /// light visible", or a light one keeps is starved by the other.</summary>
    public const float FrustumCullSlack = 1.25f;

    /// <summary>Sphere-vs-camera-frustum visibility (conservative: the per-plane tests never cull a visible
    /// sphere, and may keep a corner-outside one). The camera basis is built from a LOOK-AT point (the chase
    /// camera has no roll; world is Z-up), deliberately NOT from the captured view quaternion.
    /// <paramref name="fovy"/> is degrees as SetPerspective delivers it; a degenerate look-at keeps it.</summary>
    public static bool SphereInCameraFrustum(Vector3 p, float r, Vector3 camPos, Vector3 lookAt,
                                             float fovy, float aspect, float near, float far)
        => RustHost.P19TailsShadowSphereInFrustum(p, r, camPos, lookAt, fovy, aspect, near, far);

    /// <summary>The camera frustum as six inward-facing planes from the same roll-free basis
    /// <see cref="SphereInCameraFrustum"/> builds, each pushed OUT by <paramref name="slack"/> world units.
    /// Order: near, far, left, right, bottom, top. A degenerate forward keeps everything.</summary>
    internal static void ReceiverPlanes(Vector3 camPos, Vector3 camFwd, float fovy, float aspect, float near,
                                      float far, float slack, Span<CullPlane> planes)
        => RustHost.P19TailsShadowReceiverPlanes(
            camPos, camFwd, fovy, aspect, near, far, slack, MemoryMarshal.Cast<CullPlane, float>(planes));

    /// <summary>Can a caster's shadow reach the receiver frustum? The C# twin of the gather dispatch's test,
    /// term for term: the shadow volume is bounded by the convex hull of two spheres -- the caster's own and
    /// the extrusion's end -- and that hull misses the frustum only if BOTH spheres sit wholly outside ONE
    /// plane. Conservative: a caster this rejects casts on no visible pixel; one it keeps may still not.</summary>
    internal static bool ShadowReaches(ReadOnlySpan<CullPlane> planes, Vector3 p0, float r0, Vector3 p1, float r1)
        => RustHost.P19TailsShadowReaches(MemoryMarshal.Cast<CullPlane, float>(planes), p0, r0, p1, r1);

    /// <summary>The sun extrusion -- the caster swept along the light to the fit's far extent
    /// (<paramref name="along"/> from <paramref name="focus"/>), radius unchanged.</summary>
    internal static bool SunShadowReaches(ReadOnlySpan<CullPlane> planes, Vector3 c, float r, Vector3 dir, Vector3 focus, float along)
        => RustHost.P19TailsShadowSunReaches(MemoryMarshal.Cast<CullPlane, float>(planes), c, r, dir, focus, along);

    /// <summary>The local-light extrusion -- the tangent cone from the light through the caster, out
    /// to the light's reach. The cone is wider than the caster at the caster's own depth
    /// (<c>dist * tan(a) &gt; r</c>), so both end radii are inflated by <c>dist / (dist - r)</c>; a light
    /// inside the caster keeps it.</summary>
    internal static bool CubeShadowReaches(ReadOnlySpan<CullPlane> planes, Vector3 c, float r, Vector3 light, float reach)
        => RustHost.P19TailsShadowCubeReaches(MemoryMarshal.Cast<CullPlane, float>(planes), c, r, light, reach);

    /// <summary>A ground-ish focus point for the shadow map: march from the camera along its forward until it
    /// has descended <paramref name="dist"/> world units, so the map centres on the visible ground rather
    /// than on the elevated camera position. Camera forward is the view-space -Z axis rotated into world by
    /// the camera quaternion (SetViewTransform treats it as camera-&gt;world); <paramref name="dist"/>&lt;=0 = off.</summary>
    public static Vector3 CameraGroundFocus(Vector3 camPos, Quaternion camRot, float dist)
        => RustHost.P19TailsShadowCameraGroundFocus(camPos, camRot, dist);

    /// <summary>View-space forward (into the screen) = -Z (OpenGL). Rotated by the camera quaternion it gives
    /// the world direction the camera looks along.</summary>
    private static readonly Vector3 ViewForward = new(0f, 0f, -1f);

    /// <summary>World point -> light NDC (x,y in [-1,1] across the map; z the stored depth). For sampling/tests.</summary>
    public static Vector3 WorldToLightNdc(Matrix4x4 lightViewProj, Vector3 world)
        => RustHost.P19TailsShadowWorldToNdc(in lightViewProj, world);

    private static Vector3 Normalize(Vector3 v) => RustHost.P19TailsShadowNormalizeDir(v);

    /// <summary>An up vector not parallel to the light, so LookAt doesn't degenerate. Prefers world up (+Z,
    /// NWN Z-up); falls back to +X when the light is near-vertical.</summary>
    private static Vector3 PerpendicularUp(Vector3 dir) => RustHost.P19TailsShadowPerpUp(dir);

    /// <summary>Hysteresis on the +Z/+X up switch, one latch per light. The switch turns the basis 90 degrees,
    /// which moves the texel snap grid and re-keys every bake, so a light hovering at the threshold (near-vertical
    /// rain under a gusting wind, the sun at zenith) must not flip on every frame it crosses it.</summary>
    public static bool LatchUpX(ref bool upX, Vector3 lightDir)
    {
        upX = RustHost.P19TailsShadowLatchUpX(upX, lightDir);
        return upX;
    }
}
