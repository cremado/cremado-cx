using System;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy;

/// <summary>The layers laid over the frame after a temporal upscaler rebuilt it, or after TAA resolved it: the hover
/// highlight's mask, the vanilla highlight glow, the late precipitation and the additive glow layer. That frame is
/// unjittered, so each layer draws through the unjittered camera, or is read back with this frame's jitter undone.</summary>
internal static class PostLayers
{
    /// <summary>This frame's jitter into <paramref name="proj"/>: an NDC offset is a shear of clip x/y by w, and in this
    /// row-vector convention w = z*M34, so the offset lands in M31/M32 scaled by M34. The frame's one jittered camera.</summary>
    internal static void Jitter(ref Matrix4x4 proj, float jx, float jy)
    {
        proj.M31 += jx * proj.M34;
        proj.M32 += jy * proj.M34;
    }

    /// <summary><paramref name="proj"/> as this frame jittered it, with the jitter taken back out: the camera a layer drawn
    /// over the rebuilt frame takes.</summary>
    internal static Matrix4x4 Unjittered(Matrix4x4 proj)
    {
        proj.M31 -= PostChain.JitterX * proj.M34;
        proj.M32 -= PostChain.JitterY * proj.M34;
        return proj;
    }

    /// <summary>Off-device: over the jitter sequence, the late precipitation's camera and the read-backs of the jittered layers
    /// put a world point where the unjittered camera puts it, and the shader lines that read a layer back read it there.
    /// Oracle: the unjittered camera's own point; the lines written out. The frame's jitter is restored after.</summary>
    internal static bool SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "PostLayers.SelfCheck");
        float wasX = PostChain.JitterX, wasY = PostChain.JitterY;
        try
        {
            Matrix4x4 view = Matrix4x4.CreateLookAt(new Vector3(3f, 4f, 5f), Vector3.Zero, Vector3.UnitY);
            Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.5f, 200f);
            var world = new Vector4(0.7f, -0.3f, 1.2f, 1f);
            Vector2 clean = Uv(world, view * proj);
            float moved = 0f, drops = 0f, glow = 0f, layer = 0f;
            for (int f = 0; f < PostChain.JitterCount; f++)
            {
                // a 160x90 target: the jitter moves the point by up to half a pixel there, a few thousandths of the view
                PostChain.Jitter(f, 160, 90, PostChain.JitterCount, out float jx, out float jy);
                (PostChain.JitterX, PostChain.JitterY) = (jx, jy);
                Matrix4x4 jp = proj;
                Jitter(ref jp, jx, jy);
                Vector2 seen = Uv(world, view * jp);
                moved = MathF.Max(moved, Vector2.Distance(seen, clean));
                drops = MathF.Max(drops, Vector2.Distance(Uv(world, view * AlloyRenderer.VkWxLateCamera(jp)), clean));
                // a raw layer as the resolve takes it, and a jittered layer or depth as its own resolve reads it (uUnjitter)
                glow = MathF.Max(glow, Vector2.Distance(clean + PostChainVk.GlowInput.Shifted(default).Uv, seen));
                layer = MathF.Max(layer, Vector2.Distance(clean + PostChain.JitterUv, seen));
            }
            check.Expect(moved > 1e-3f, FormattableString.Invariant($"the walk moves the jittered point ({moved:E2} uv), so a layer that kept the jitter shows"));
            check.Expect(drops < 1e-5f, FormattableString.Invariant($"the late precipitation's camera puts the point where the unjittered camera does (off by {drops:E2} uv)"));
            check.Expect(glow < 1e-5f, FormattableString.Invariant($"a raw glow layer, read back shifted by the frame's jitter, lands on the unjittered point (off by {glow:E2} uv)"));
            check.Expect(PostChainVk.GlowInput.Resolved(default).Uv == Vector2.Zero, "...and one resolved over frames is read in place");
            check.Expect(layer < 1e-5f, FormattableString.Invariant($"the highlight mask, the glow layer and their depth are read back on the unjittered point (off by {layer:E2} uv)"));
            Lines(check);
            if (check.Ok)
                log.Info($"PostLayers.SelfCheck: pinned -- the late precipitation's camera unjittered and 2 read-backs at the jitter over {PostChain.JitterCount} phases, 3 shader lines held");
        }
        finally { (PostChain.JitterX, PostChain.JitterY) = (wasX, wasY); }
        log.Info(check.Ok ? "PostLayers.SelfCheck: passed" : "PostLayers.SelfCheck: FAILED");
        return check.Ok;
    }

    /// <summary>The shader lines that read a jittered layer back: the highlight and glow resolve at uUnjitter, the frame's
    /// resolve at uGlowUv, and the vanilla glow its depth and occluder mask at uUnjitter.</summary>
    private static void Lines(Checker check)
    {
        check.Expect(ShaderSource.Get("cx_hiliteres_f.glsl").Contains("vec2 uv = vUV + uUnjitter;", StringComparison.Ordinal),
                     "cx_hiliteres_f reads its layer at the jitter");
        check.Expect(PostChain.ResolveFs.Contains("textureLod(uGlow, vUV + uGlowUv, 0.0)", StringComparison.Ordinal),
                     "cx_resolve_f reads the glow layer at uGlowUv");
        check.Expect(ShaderSource.Get("cx_gobglow_f.glsl").Contains("* uViewRect.zw + uUnjitter;", StringComparison.Ordinal),
                     "cx_gobglow_f reads its depth and its occluder mask at the jitter");
    }

    /// <summary>Where <paramref name="vp"/> puts the world point <paramref name="p"/>, in a target's uv.</summary>
    private static Vector2 Uv(Vector4 p, in Matrix4x4 vp)
    {
        Vector4 c = Vector4.Transform(p, vp);
        return new Vector2(c.X / c.W * 0.5f + 0.5f, c.Y / c.W * 0.5f + 0.5f);
    }
}
