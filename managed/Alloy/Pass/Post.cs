using CX.Framework;

namespace CX.Alloy;

/// <summary>The <c>post</c> group: the storage <see cref="PostChain"/>, <see cref="PostStack"/> and
/// <see cref="ToonStage"/> read. No master -- the resolve IS the Alloy frame; <c>hdr</c> is the Renderer group's.
/// There is no auto exposure: <c>exposure</c> is one fixed linear gain on the resolved frame BEFORE the tonemap, because adaptation re-grades an area away from its builder's lighting.</summary>
internal static class Post
{
    internal static readonly KnobGroup G;
    internal static readonly Knob<float> Scale, Exposure, Bloom, Threshold, Knee,
                                         AcesMix, TmKnee, Dither, TaaBlend, TaaSharp, ToonBands, ToonInk, ToonEdge;
    internal static readonly Knob<string> Aa;
    internal static readonly Knob<bool> Taau, HalfRes, Stack, FbPost, ClearViz, SkyRaw, FrameGen;
    /// <summary>NVIDIA DLSS's mode (its render size) and the model preset pinned for every mode.</summary>
    internal static readonly Knob<string> DlssMode, DlssPreset;
    /// <summary>NVIDIA's extra texture LOD bias under DLSS, on top of <c>log2(render / display)</c> (Guide 3.5).</summary>
    internal static readonly Knob<float> DlssMip;
    /// <summary>Under DLSS, the hosted sky's own pixel in display pixels: the unit a content sky sizes its stars, the moon's
    /// edge and its finest cloud detail in (<see cref="PostChain.SkyPixel"/>). 0 is the render pixel, as before.</summary>
    internal static readonly Knob<float> DlssSkyPx;
    /// <summary>DLSS measures the exposure itself instead of reading <see cref="Exposure"/> (Guide 3.10).</summary>
    internal static readonly Knob<bool> DlssAutoExp;
    /// <summary>NGX's device extensions enabled at boot on an NVIDIA GPU, so DLSS can start later; off opens the device
    /// without them (and DLSS refuses) should an overlay or capture layer mind them. Read at device creation.</summary>
    internal static readonly Knob<bool> DlssExt;
    /// <summary>DLSS frames only: a moving unlit see-through part writes its motion where it covers half the pixel
    /// (<see cref="AlloyRenderer.MoverCut"/>).</summary>
    internal static readonly Knob<bool> DlssFxMv;
    /// <summary>DLSS frames only: the sky's motion is the dome's it is drawn on, around the player, and not the far plane's
    /// (<see cref="MotionVectors.Record"/>).</summary>
    internal static readonly Knob<bool> DlssSkyMv;
    /// <summary>Gamma and vibrance ride the resolve where their stock stages lead the stack; off keeps their own passes.</summary>
    internal static readonly Knob<bool> Fold;
    internal static readonly Knob<int> Smaa, Tonemap, Viz, FrameGenView;
    /// <summary>Anisotropic samples a linear mipmapped texture's sampler asks for; clamped to the device's
    /// ceiling at sampler creation. Samplers are minted with the texture, so this is read as <c>Boot</c>.</summary>
    internal static readonly Knob<int> Aniso;
    /// <summary><see cref="Aa"/>'s values: the anti-aliaser that draws. TAA is none of them: it draws only where FSR cannot.
    /// DLSS refused falls back to FSR 3.1.</summary>
    internal const string AaFsr = "fsr", AaDlss = "dlss", AaSmaa = "smaa", AaOff = "off";

    static Post()
    {
        G = KnobGroup.Declare("post", "Graphics", "Post-Processing", order: 610, title: "Anti-aliasing & image", alloyOnly: true);
        G.Status = PostChain.Describe;
        G.PanelStatus = PostChain.PanelLine;

        G.Section("Anti-aliasing & scaling");
        Aa = G.Dropdown("aa", "Anti-aliasing", new[] { AaFsr, AaDlss, AaSmaa, AaOff }, AaFsr, new[] { "FSR 3.1", "NVIDIA DLSS", "SMAA", "Off" },
                        help: "Smooths jagged edges. FSR 3.1 blends multiple frames and supports render scaling; NVIDIA DLSS does the same "
                            + "with NVIDIA's model at the size its mode sets (NVIDIA RTX cards; anywhere else FSR 3.1 draws); SMAA "
                            + "smooths each frame cleanly; Off disables smoothing.",
                        changed: OnAa)
             .AllowServer();
        Scale = G.Slider("scale", "Render scale", 0.25f, 2f, 0.05f, 0.9f,
                         help: "3D resolution relative to your screen. Below 1 boosts frame rate using FSR 3.1 upscaling; above 1 sharpens the image. Menus stay full resolution.")
                 .Ladder(Quality.Preset, 0.65f, 0.75f, 0.9f, 0.9f).AllowServer();
        Scale.ShowIf = static () => Aa.V == AaFsr;
        DlssMode = G.Dropdown("dlssmode", "DLSS mode", new[] { Dlss.ModeQuality, Dlss.ModeBalanced, Dlss.ModePerformance, Dlss.ModeUltra, Dlss.ModeDlaa },
                              Dlss.ModeBalanced, new[] { "Quality", "Balanced", "Performance", "Ultra Performance", "DLAA" },
                              help: "The size of the 3D frame DLSS rebuilds from, per side of your screen: Quality 67 %, Balanced 58 %, "
                                  + "Performance 50 %, Ultra Performance 33 %. DLAA renders at full size and only smooths. Smaller is "
                                  + "faster and softer.",
                              changed: CX.Alloy.Dlss.Retry);
        DlssMode.ShowIf = static () => Aa.V == AaDlss;
        Smaa = G.Dropdown("smaa", "SMAA quality", new[] { 1, 2, 3 }, 2, new[] { "medium", "high", "ultra" },
                          help: "How carefully SMAA smooths jagged edges. Higher looks cleaner on long edges at a small GPU cost.").AllowServer();
        Smaa.ShowIf = static () => Aa.V == AaSmaa;
        Aniso = G.Dropdown("aniso", "Anisotropic filtering", new[] { 1, 2, 4, 8, 16 }, 16,
                           new[] { "off", "2x", "4x", "8x", "16x" }, effect: Effect.Restart,
                           help: "Keeps floor and wall textures crisp when viewed at sharp angles. Higher looks sharper in the distance. Requires a restart.");
        TaaSharp = G.Slider("taasharp", "Temporal sharpening", 0f, 1f, 0.05f, 0.3f, tier: Tier.Advanced,
                            help: "Restores fine texture crispness softened by FSR 3.1 or temporal anti-aliasing. 0 disables extra sharpening.").AllowServer();
        FrameGen = G.Toggle("framegen", "Frame generation", false,
                            help: "Adds a generated frame between every two real ones, for smoother motion.");
        FrameGenView = G.Slider("framegenview", "framegenview", 0, 2, 1, 0, tier: Tier.ChatOnly);
        G.Section("Color & bloom");
        Exposure = G.Slider("exposure", "Exposure", 0.25f, 4f, 0.05f, 1f,
                            help: "Adjusts overall image brightness before tone mapping. 1 keeps the area's natural brightness.").AllowServer();
        Tonemap = G.Dropdown("tonemap", "Tone mapping", new[] { PostChain.TonemapShoulder, PostChain.TonemapAces, PostChain.TonemapNeutral },
                             PostChain.TonemapAces,
                             help: "Controls how bright highlights compress to screen colors: ACES gives rich contrast, Shoulder stays close to classic, Neutral keeps colors balanced.",
                             format: v => v switch { PostChain.TonemapShoulder => "shoulder", PostChain.TonemapNeutral => "neutral", _ => "aces" })
                  .AllowServer();
        Bloom = G.Slider("bloom", "Bloom", 0f, 0.5f, 0.01f, 0.06f,
                         help: "Adds a soft glow around bright lights and spells. Higher increases glow strength; 0 turns bloom off.")
                .AllowServer();
        Threshold = G.Slider("threshold", "Bloom threshold", 0f, 4f, 0.05f, 1f, tier: Tier.Advanced,
                             help: "Minimum brightness a surface or light must reach before it blooms. Higher limits glow to only the brightest lights.").AllowServer();
        Knee = G.Slider("knee", "Bloom transition", 0f, 1f, 0.05f, 0.5f, tier: Tier.Advanced,
                        help: "How smoothly bloom fades in around the threshold. Higher gives a gentler transition; 0 makes a sharp cutoff.").AllowServer();
        G.Section("");
        AcesMix = G.Slider("acesmix", "ACES mix", 0f, 1f, 0.05f, 0.5f, tier: Tier.ChatOnly, help: "Only affects ACES tone mapping.").AllowServer();
        TmKnee = G.Slider("tmknee", "Shoulder knee", 0f, 1f, 0.05f, 0.8f, tier: Tier.ChatOnly, help: "Only affects shoulder and ACES tone mapping.")
                 .AllowServer();
        Dither = G.Slider("dither", "Output dither", 0f, 2f, 0.1f, 1f, tier: Tier.ChatOnly).AllowServer();
        // Never 0 (a frozen history would never converge) and never above 0.5 (the raw jitter, "an earthquake").
        TaaBlend = G.Slider("taablend", "TAA history weight", 0.02f, 0.5f, 0.01f, 0.1f, tier: Tier.ChatOnly).AllowServer();
        Taau = G.Toggle("taau", "Temporal upsampling", true, Tier.ChatOnly, help: "With render scale below 1.",
                        changed: TaaStage.Reset).AllowServer();
        // Never a ladder rung: it only looks clean under TAA/temporal accumulation, and a feature must look right with TAA off.
        HalfRes = G.Toggle("halfres", "Half-resolution ambient occlusion", true, Tier.ChatOnly,
                           help: "Ambient occlusion is computed at a quarter of the pixels and upsampled bilaterally into full-resolution temporal history.").AllowServer();
        Stack = G.Toggle("stack", "Game post-effects", true, Tier.ChatOnly,
                         help: "The stock framebuffer effects (gamma, sharpen, vibrance, SMAA, toon…) on the Alloy frame.").AllowServer();
        FbPost = G.Toggle("fbpost", "Hosted content post", true, Tier.ChatOnly).AllowServer();
        ToonBands = G.Slider("toonbands", "Toon bands", 1f, 32f, 1f, 1f, tier: Tier.ChatOnly,
                             help: "With the game's Toon option; 1 = no posterise.").AllowServer();
        ToonInk = G.Slider("toonink", "Toon ink", 0f, 1f, 0.05f, 1f, tier: Tier.ChatOnly).AllowServer();
        ToonEdge = G.Slider("toonedge", "Toon edge", 1f, 8f, 0.5f, 1f, tier: Tier.ChatOnly).AllowServer();
        DlssPreset = G.Dropdown("dlsspreset", "DLSS model",
                                new[] { Dlss.PresetAuto, Dlss.PresetK, Dlss.PresetJ, Dlss.PresetL, Dlss.PresetM, Dlss.PresetDefault },
                                Dlss.PresetAuto, tier: Tier.ChatOnly,
                                help: "NVIDIA's model, pinned. auto pins NVIDIA's own choice per mode: K for DLAA, Quality and Balanced, M "
                                    + "for Performance, L for Ultra Performance. K, J, L or M pins that one for every mode (J ghosts a "
                                    + "little less and flickers a little more than K; L and M cost more and measure the exposure "
                                    + "themselves); default lets NVIDIA's runtime choose.",
                                changed: CX.Alloy.Dlss.Retry);
        DlssMip = G.Slider("dlssmip", "DLSS texture bias", -1f, 0f, 0.05f, 0f, tier: Tier.ChatOnly,
                           help: "Extra texture sharpening under DLSS, on top of the bias FSR uses at the same scale. 0 is FSR's rule; "
                               + "-1 is NVIDIA's suggestion, sharper and more prone to shimmer in motion.");
        DlssAutoExp = G.Toggle("dlssautoexp", "DLSS auto-exposure", true, Tier.ChatOnly,
                               help: "DLSS measures each frame's exposure itself instead of reading the exposure the tone map uses "
                                   + "(CX's exposure never follows the scene). Off reads post.exposure's fixed gain.",
                               changed: CX.Alloy.Dlss.Retry);
        DlssExt = G.Toggle("dlssext", "NGX device extensions", true, Tier.ChatOnly, Effect.Restart,
                           help: "Enables the Vulkan extensions NGX needs, so DLSS can start later: one on the instance and, on an NVIDIA "
                               + "GPU, four on the device. Off opens Vulkan without them, as before DLSS, and DLSS stays off; for an overlay "
                               + "that minds them. Takes effect at the next launch.");
        DlssFxMv = G.Toggle("dlssfxmv", "DLSS effect movers", true, Tier.ChatOnly,
                            help: "Under DLSS, a moving see-through effect (an aura, a shell, a ghostly wing) tells DLSS its own motion "
                                + "where it covers at least half the pixel; where it covers less, the pixel keeps the background's, so a "
                                + "faint effect does not drag the world behind it along. Off: its own from a fifth of the pixel, as FSR "
                                + "is told.");
        DlssSkyMv = G.Toggle("dlssskymv", "DLSS sky motion", true, Tier.ChatOnly,
                             help: "Under DLSS, the sky moves as the dome it is, parked around your character, not as a point on the "
                                 + "far plane, so silhouettes against the sky keep no halo while you walk, turn or zoom. Off: as before.");
        DlssSkyPx = G.Slider("dlssskypx", "DLSS sky pixel", PostChain.SkyPixelOff, 3f, 0.01f, PostChain.SkyPixelDefault, tier: Tier.ChatOnly,
                             help: "Under DLSS, the size of the sky's own pixel, in screen pixels: the unit a content sky draws its "
                                 + "stars, the moon's edge, Selune's Tears and its finest cloud detail in. 1.72 keeps the size DLSS "
                                 + "Balanced drew, at Performance and Ultra Performance too; 1 draws them as a native 4K frame does "
                                 + "(between 0 and 1 counts as 1). 0 is off: the sky exactly as before, so the smaller modes enlarge "
                                 + "them. Quality and DLAA keep their own, finer pixel. Above 0 the sky's own textures (the moon) also "
                                 + "take the DLSS texture bias every CX surface takes, so its surface sharpens a little at every mode "
                                 + "(post.dlssmip adds to it, at DLAA too). FSR and TAA frames are never touched.");
        Fold = G.Toggle("fold", "Fold gamma and vibrance", true, Tier.ChatOnly,
                        help: "Gamma and vibrance run inside the resolve instead of as two full-screen passes, where their stages "
                            + "are the stock ones and nothing runs between them and the resolve; a viz view keeps the passes. "
                            + "Off: the two passes.");
        Viz = G.Slider("viz", "viz", 0, PostChain.VizMotion, 1, 0, tier: Tier.ChatOnly);
        ClearViz = G.Toggle("clearviz", "clearviz", false, Tier.ChatOnly);
        SkyRaw = G.Toggle("skyraw", "skyraw", true, Tier.ChatOnly).AllowServer();
    }

    /// <summary>A new anti-aliaser starts its history over.</summary>
    private static void OnAa()
    {
        CX.Alloy.Fsr.Revoke();
        CX.Alloy.Dlss.Retry();
        TaaStage.Reset();
    }
}
