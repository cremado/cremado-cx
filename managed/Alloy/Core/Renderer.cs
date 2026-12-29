using System;
using System.Globalization;
using CX.Framework;
using CX.Graphics;

namespace CX.Alloy;

/// <summary>The <c>alloy</c> group (spec §4.3 Renderer), and the storage every Alloy boot gate and world-pass
/// dial reads: the Restart rows are read through <c>Boot</c> by the gate or pass that latches them, the Live
/// rows per frame by the pass that owns them. Touched from <see cref="RenderCommands.Register"/> so the group
/// declares at Initialize, ahead of every stand-down: bare <c>/alloy</c> must answer in a dead session.</summary>
internal static class Renderer
{
    internal static readonly KnobGroup G;
    internal static readonly Knob<bool> Enabled;
    /// <summary>Is Alloy drawing this session? Then it draws the CX scene database (ADR 0028) and no engine
    /// <c>Scene</c>/<c>Gob</c>/<c>Part</c> exists. Off is vanilla, whole: a refused Vulkan probe or a seam that stood
    /// down. The seam initializes before every other service, so they all read its verdict.</summary>
    internal static bool On => Compose(Requested, OnDevice, seamRefused: CX.Alloy.Seam.SeamService.StoodDown);

    /// <summary>Did the player ask for Alloy, and can Vulkan start? What the seam asks before it installs.</summary>
    internal static bool Requested => !ModelCompile.HeadlessActive && Enabled.Boot && VulkanUp();

    /// <summary>A real client, not the self-check host: off-device the seam never installs, and the suites run.</summary>
    private static bool OnDevice
    {
        get
        {
            if (_boot.Device < 0) _boot.Device = CX.Framework.Native.Sym(SymbolMap.AppManager) != IntPtr.Zero ? 1 : 0;
            return _boot.Device == 1;
        }
    }

    /// <summary>Alloy is on when it was requested and, in a client, the seam did not stand down.</summary>
    internal static bool Compose(bool requested, bool onDevice, bool seamRefused)
        => requested && !(seamRefused && onDevice);

    /// <summary>The session's Vulkan verdict, taken once at the first <see cref="Requested"/>: -1 untaken, 0 refused, 1 up;
    /// and whether this is a real client, the same way.</summary>
    private sealed class BootState { public int VkUp = -1, Device = -1; }

    private static readonly BootState _boot = new();

    /// <summary>Can Vulkan run here? Its refusal is said once, with the vanilla fallback.</summary>
    private static bool VulkanUp()
    {
        if (_boot.VkUp >= 0) return _boot.VkUp == 1;
        if (KnobGroup.Log is not ExtenderLog log) return true;
        // off-device (the self-check host): no client renders, so there is no Vulkan verdict to take and the suites run
        if (!OnDevice) { _boot.VkUp = 1; return true; }
        string? why = CX.Graphics.Rhi.VkBackend.Refusal(log);
        _boot.VkUp = why == null ? 1 : 0;
        if (why != null)
            log.Always($"Renderer: Vulkan cannot start ({why}) -- Alloy stands down and the game runs vanilla this session");
        return why == null;
    }
    internal static readonly Knob<float> Lod;
    /// <summary>How many layers of itself a see-through creature draws as, under the list resolve that composites it once.</summary>
    internal static readonly Knob<float> Ghost;
    /// <summary>Off, a creature the game draws half see-through draws solid: <see cref="SeeThroughSolid"/>.</summary>
    internal static readonly Knob<bool> SeeThrough;
    internal static readonly Knob<string> Highlight, DrawHooks, DumpTex;
    /// <summary>Smooth context-aware recession on area border tiles (default) versus vanilla's flat darkening.</summary>
    internal static readonly Knob<bool> BorderFade;
    /// <summary>Our fork: upstream's border ring darkening on (default) or off (mode 0), for a content fog library that shades the ring itself.</summary>
    internal static readonly Knob<bool> BorderDark;
    /// <summary>Reduce input-to-display latency via <c>VK_NV_low_latency2</c> or <c>VK_AMD_anti_lag</c> when the GPU driver offers it.</summary>
    internal static readonly Knob<bool> LowLatency;
    /// <summary>Fork (12-12): whether the driver's low-latency pacing runs. It stands aside while CX's own frame cap
    /// (<c>general.fpscap</c>) is set: <see cref="FramePacer"/> then holds every frame to its grid, and NVIDIA's sleep on
    /// top of that held the game 13-21 ms about every five seconds (a camera hitch in play on the v0.17.3 port).</summary>
    internal static bool LowLatencyWanted(bool knob, int fpsCap) => knob && fpsCap <= 0;
    internal static bool LowLatencyLive => LowLatencyWanted(LowLatency.V, General.FpsCap.V);
    /// <summary>The alpha-to-coverage layer's sample count (<see cref="CoverageLayer"/>), and whether it
    /// shapes the mask itself (per-primitive rotation, so stacked equal-alpha cards both show).</summary>
    internal static readonly Knob<int> A2c;
    internal static readonly Knob<bool> A2cMask;
    internal static readonly Knob<bool> ModelMaterials, ModelTrace, PltVerify;
    /// <summary>Fork: head PLTs keep their eye layers in every mip (<see cref="Db.PltImage.KeepLayersFor"/>).</summary>
    internal static readonly Knob<bool> PltEyes;

    /// <summary><c>alloy.wholemaps</c>: relief and gloss maps load at the size their files hold. Off, one with mips starts at its first
    /// level within 1024 pixels, which is v0.19.0's rule.</summary>
    internal static readonly Knob<bool> WholeMaps;
    /// <summary>Fork: a kilt's stage is told whether its wearer has a cloak on (<see cref="Db.CloakWatch"/>).</summary>
    internal static readonly Knob<bool> KiltCloak;
    /// <summary>Fork: washes lying on one another draw at distinct pulls (<see cref="AlloyRenderer.WashPull"/>).</summary>
    internal static readonly Knob<bool> WashTie;
    /// <summary>Fork: a PLT whose <c>.txi</c> says <c>blending punchthrough</c> cuts in a graded colour
    /// (<see cref="AlloyRenderer.PltClass"/>).</summary>
    internal static readonly Knob<bool> PltPunch;
    /// <summary>Fork: the game's own overhead bubbles ease between the places the engine puts them
    /// (<see cref="Db.BubbleGlide"/>).</summary>
    internal static readonly Knob<bool> BubbleGlide;
    /// <summary>Fork: the glow layer's stock programs shade once per this many pixels square, coverage and depth per
    /// pixel (<see cref="AlloyRenderer.VkGlowRate"/>); 1 shades every pixel, as v0.17.3 does.</summary>
    internal static readonly Knob<int> GlowRate;
    /// <summary>Fork: a part its content pair may move or cut sits out while the pair is built
    /// (<see cref="AlloyRenderer.PairWaits"/>); off, it draws the stock stages meanwhile, as upstream has it.</summary>
    internal static readonly Knob<bool> AsyncPairs;
    /// <summary>Content stages' native versions (<c>cx_&lt;stage&gt;</c>) and the images and passes they declare.</summary>
    internal static readonly Knob<bool> Native;
    internal static readonly Knob<bool> TexPreview;
    /// <summary>A hak's, NWSync's or the module's copy of a <c>cx_*</c> shader counts too (<see cref="ShaderResource"/>); off,
    /// CX takes its own shaders only from the player's development and override folders.</summary>
    internal static readonly Knob<bool> ContentShaders;
    internal static readonly Knob<bool> Bcn, Hdr, OwnedTex, TexSingle, DdsRead, HandleDrop,
                                        Spirv, VanillaBridge, HostFs, OwnSkin, DumpShaders, GpuDebug, EngineZones,
                                        Gui, Movie, OneQueue, DynBlend, Gpl;
    internal static readonly Knob<int> Border, Oit, TexCache, BcnDrip, TexDelete, MaxElements, RasterRead,
                                       ClusterCap, SkipBuckets, FrameDiff, ParityDump, StaleAudit;
    /// <summary>MiB the device-local heaps are capped at, as a smaller card would be; 0 caps nothing.</summary>
    internal static readonly Knob<int> VramCap;
    internal static readonly Knob<bool> Light, Prepass, Retest, HlDiag, Poll, PrepassKey, PrepassFeat, IdTarget,
                                        BlendDepth, VisList, WashTest, DepthEqual;
    // ---- CX-103/104/105: the scene pipeline's dials ----
    internal static readonly Knob<bool> CullWatch;
    /// <summary>The seat census reuses its tables from one period line to the next, read per use; off allocates fresh ones.</summary>
    internal static readonly Knob<bool> AllocPool;
    internal static readonly Knob<float> LodHyst;
    /// <summary>Metres from the camera past which a character's pose is advanced every second pass, and past
    /// twice that every fourth, with its swaying parts held at rest. 0 poses everything every frame.</summary>
    internal static readonly Knob<float> AnimDist;
    /// <summary>Authored <c>.lod</c> alternates, loaded and switched for every object. On whatever the game's own
    /// LOD option says: a cfg-only off switch for debugging, not a player choice.</summary>
    internal static readonly Knob<bool> AuthoredLod;
    internal static readonly Knob<int> Viz, Threads, Cull, HlChan, OitViz;
    internal static readonly KnobButton Consts, FrameDumpBtn, ShaderDump, Snap;
    /// <summary>Alloy draws this session, on Vulkan: the one backend.</summary>
    internal static bool OnVulkan => On;
    /// <summary>Arm <see cref="CX.Alloy.Db.HitProbe"/>, the live hit-test instrument.</summary>
    internal static readonly Knob<bool> HitCheck;
    /// <summary>One <c>[click]</c> line per press in play (<see cref="CX.Alloy.Seam.ClickLog"/>), read at each press.</summary>
    internal static readonly Knob<bool> ClickLog;
    /// <summary>A GUI-scale attach (the icon a drag hangs on the pointer) divides its x and y by the GUI scale, as the
    /// engine's own behaviour does; off composes it as a plain attach.</summary>
    internal static readonly Knob<bool> DragScale;
    // P12 (Issues Log #415).
    /// <summary>A texture replace refreshes a part that already shows the new texture only once the part has matched, as
    /// the stock <c>Gob::ReplaceTexture</c> does; off refreshes first (v0.14.0), which put two layers of a three-part item
    /// icon whose part pictures are missing back on the opaque <c>gui_replace0N</c>.</summary>
    internal static readonly Knob<bool> IconLayers;

    /// <summary>Mixed mode also runs the mask pass, but only for placeable roots.</summary>
    internal static bool OutlineHighlight => Outlines(Highlight.V);
    internal static bool Outlines(string mode) => mode is "outline" or "mixed" or HighlightOutlineOnly;
    /// <summary>The highlight mode that draws the outline and leaves the model's own colours alone.</summary>
    internal const string HighlightOutlineOnly = "outlineonly";
    /// <summary>The mode draws the classic glow for whole kinds of object, not only those with nothing to outline.</summary>
    internal static bool GlowHighlight => Highlight.V is "mixed" or "glow";

    /// <summary>The Renderer status line: which renderer this session is running, and why when it is not
    /// Alloy. The renderer is chosen once at boot (ADR 0018's amendment to ADR 0010), so the line names the
    /// failure clause too -- without it "I set alloy.enabled=0 and nothing changed" reads the same as "this
    /// machine cannot run the Alloy renderer".</summary>
    internal static string Status()
    {
        string s = AlloyGate.Alloy ? "Running: Alloy"
                 : AlloyGate.Stand == AlloyStand.Idle ? $"World: idle — {AlloyGate.Reason}"
                 : $"Running: Vanilla — {AlloyGate.Reason}";
        if (AlloyGate.Failed) s += $" — the Alloy renderer FAILED: {AlloyGate.CapabilityReason}";
        return s + " — " + GuiPass.Stats() + "; " + NuiFlush.Stats() + "; " + NullGl.Status();
    }

    /// <summary>The panel's line (ADR 0030): nothing while CX draws the world, and why it does not when it
    /// does not. Without it "I set <c>alloy.enabled=0</c>" and "this machine cannot run the renderer" read the
    /// same -- every Graphics setting silently inert either way. Idle is the main menu, which is neither.</summary>
    internal static string PanelStatus()
        => AlloyGate.Alloy || AlloyGate.Stand == AlloyStand.Idle ? ""
         : "Alloy is inactive this session: "
         + (AlloyGate.Failed ? AlloyGate.CapabilityReason : AlloyGate.Reason) + ".";

    private static string AutoInt(int v) => v < 0 ? "auto" : v.ToString(CultureInfo.InvariantCulture);
    private static (bool, int) ParseAutoInt(string s)
        => s == "auto" ? (true, -1)
         : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? (true, i) : (false, 0);

    static Renderer()
    {
        Quality.Touch();
        G = KnobGroup.Declare("alloy", "Graphics", "Renderer & Quality", master: "Enable Alloy renderer",
            masterHelp: "Use CX's Vulkan renderer for modern lighting, shadows, grass, weather, and post-processing. "
                      + "Turn off to use the game's original OpenGL renderer instead. Requires a restart.",
            masterEffect: Effect.Restart, masterTier: Tier.User, order: 600, title: "Alloy renderer", alloyOnly: true);
        Enabled = G.Master!;
        G.Status = Status;
        G.PanelStatus = PanelStatus;
        CX.Ui.KnobPanel.AlloyRuntime = static () => (
            AlloyGate.Alloy || (On && AlloyGate.Stand == AlloyStand.Idle),
            AlloyGate.Stand == AlloyStand.Incapable || AlloyGate.Failed,
            AlloyGate.Failed ? AlloyGate.CapabilityReason : AlloyGate.Reason);

        LowLatency = G.Toggle("lowlatency", "Low-latency pacing", true, Tier.User, Effect.Live,
                              help: "Keeps the CPU from queueing frames ahead of the GPU to lower input lag "
                                  + "(uses NVIDIA low-latency or AMD Anti-Lag when supported; has no effect on other GPUs). "
                                  + "Stands aside while CX's own frame cap (/general fpscap) is set, which paces the frames then.");

        TexPreview = G.Toggle("texpreview", "Texture streaming previews", true, Tier.Advanced, Effect.Live,
                              help: "Show quick blurry previews while area textures finish loading. Off shows blank white until ready.").AllowServer();
        A2c = G.Dropdown("a2c", "Hair & foliage smoothing", new[] { 0, 2, 4, 8 }, 4, new[] { "off", "2x", "4x", "8x" }, tier: Tier.Advanced,
                         help: "Softens jagged cutout edges on hair and leaves using multi-sample blending. Off uses sharp hard edges.").AllowServer();
        A2cMask = G.Toggle("a2cmask", "a2cmask", false, Tier.ChatOnly);
        Lod = G.Slider("lod", "Hide tiny distant models", 0f, 8f, 0.5f, 1f, "px", Tier.Advanced,
                       help: "Skip drawing distant objects smaller than this size on screen. Higher improves performance; 0 draws everything.",
                       changed: AlloyRenderer.InvalidateRecords)
               .Ladder(Quality.Detail, 2f, 1.5f, 1f, 0.5f).AllowServer();

        G.Place("Graphics", "Effects & Visuals", 660, "World & objects");
        Highlight = G.Dropdown("highlight", "Selection highlight", new[] { "glow", "outline", HighlightOutlineOnly, "mixed" }, "outline",
                               new[] { "Glow", "Outline", "Outline, no fill", "Mixed" },
                               help: "Outline also tints the model faintly; Outline, no fill keeps its own colors. Mixed outlines placeables and uses classic glow for creatures and all other objects.",
                               changed: AlloyRenderer.InvalidateRecords).AllowServer();
        BorderFade = G.Toggle("borderfade", "Smooth area border fade", true,
                              help: "Gently blend edge tiles beyond the playable area into darkness or horizon haze. Off uses flat darkening.").AllowServer();
        // Our fork (2026-12-12): a player's own cx_fog.shd can draw a grey-and-dim ring; with this darkening on top the
        // ring doubles (about x0.33 on screen against P57c's x0.53). Off writes mode 0, cx_border.glsl's own "off".
        BorderDark = G.Toggle("borderdark", "Upstream border ring darkening", true, Tier.ChatOnly,
                              help: "On, tiles past the playable area darken, flat or smooth as alloy.borderfade picks. Off leaves the ring to the content's own fog library, for a cx_fog override that shades the ring itself.");
        Ghost = G.Slider("ghost", "See-through creature visibility", 1f, 3f, 0.1f, 1.2f, "×", Tier.Advanced,
                         help: "Controls how solid translucent creatures such as invisible allies appear so their shape stays readable. Higher looks denser; 1 uses default transparency.").AllowServer();
        SeeThrough = G.Toggle("seethrough", "See-through creatures", false,
                              help: "On, a creature the game draws half see-through, such as one your character hears but "
                                  + "cannot see, draws that way. Off, it draws solid like any other, except your own character, "
                                  + "so hiding still shows on you. A creature fading in or out still fades.");
        G.Place();

        G.Section("");
        Gui = G.Toggle("gui", "Draw the interface with Alloy", true, Tier.ChatOnly,
                       help: "Menus, panels, text, the minimap and the cursor are drawn by CX's renderer from what the game "
                           + "lays out. Off, the game's own renderer draws them again.").AllowServer();
        DragScale = G.Toggle("dragscale", "Drag icon on the pointer", true, Tier.ChatOnly,
                             help: "The icon the game hangs on the pointer while you drag (an item from a stock panel, the quickbar, "
                                 + "a store or the ground) sits on the pointer at any UI scale, as in the stock game. Off, at a UI "
                                 + "scale above 1 it is drawn that many times as far from the bottom-left corner of the screen.");
        IconLayers = G.Toggle("iconlayers", "Three-part item icons", true, Tier.ChatOnly,
                              help: "An item icon built from three part pictures (a key, many weapons and ammo) whose part pictures "
                                  + "are missing shows its default icon, as in the stock game. Off, two of its three layers draw as "
                                  + "the base game's black placeholder squares behind it. Applies to icons drawn after the change.");
        Border = G.Slider("border", "Neighbouring-area ring", 0, AreaBorder.EngineRing, 1, AreaBorder.EngineRing, "tiles", Tier.ChatOnly, Effect.Restart,
                          help: "Tiles drawn past the area edge (capped at the stock game's 5).");
        Oit = G.Dropdown("oit", "Transparency", new[] { 0, 1 }, 1, new[] { "sorted", "weighted" }, tier: Tier.ChatOnly,
                         help: "How overlapping transparent surfaces are combined.", changed: AlloyRenderer.InvalidateRecords).AllowServer();
        TexCache = G.Dropdown("texcache", "Texture memory budget", new[] { -1, 512, 1024, 2048, 4096, 8192 }, -1, tier: Tier.ChatOnly,
                              effect: Effect.Restart, format: AutoInt, parse: ParseAutoInt);
        Native = G.Toggle("native", "Native shader stages", true, Tier.ChatOnly, changed: () => Programs.MarkSpliceStale(keepWanted: true),
                          help: "Run a content shader's native version (cx_<stage>) where the module ships one; off runs the "
                              + "stage the engine runs.").AllowServer();
        Bcn = G.Toggle("bcn", "Compress textures on load", true, Tier.ChatOnly, Effect.Restart,
                       help: "Re-encodes uncompressed textures as BC1/BC3: 3–4× less VRAM, a little load-time CPU.");
        // The kilt's and the hats' relief is 2048, and a hair's outline is the alpha of its normal map: halved, both are soft close up.
        WholeMaps = G.Toggle("wholemaps", "wholemaps", true, Tier.ChatOnly, Effect.Restart,
                             help: "Relief and gloss maps (normal, specular, roughness, height) load at the size their files "
                                 + "hold, so worked cloth, metal and the edges of hair stay sharp up close. Off = none larger than "
                                 + "1024, as v0.19.0 loads them: softer, and less video memory.");

        Hdr = G.Toggle("hdr", "hdr", true, Tier.ChatOnly, Effect.Restart);
        DrawHooks = G.Dropdown("drawhooks", "drawhooks", new[] { DrawFunnelService.DrawModeBatch, DrawFunnelService.DrawModeStats },
                               DrawFunnelService.DrawModeBatch, tier: Tier.ChatOnly, effect: Effect.Restart);
        OwnedTex = G.Toggle("ownedtex", "ownedtex", true, Tier.ChatOnly, Effect.Restart);
        OneQueue = G.Toggle("onequeue", "onequeue", false, Tier.ChatOnly, Effect.Restart);
        DynBlend = G.Toggle("dynblend", "dynblend", true, Tier.ChatOnly, Effect.Restart,
                            help: "Use VK_EXT_extended_dynamic_state3 for blend state when supported. Turn off (0) to bake blend into every pipeline when bisecting driver blend bugs.");
        Gpl = G.Toggle("gpl", "gpl", true, Tier.ChatOnly, Effect.Restart,
                       help: "Use VK_EXT_graphics_pipeline_library for fast pipeline linking when supported. Turn off (0) when bisecting driver pipeline/blend bugs.");
        VramCap = G.Slider("vramcap", "VRAM cap", 0, 65536, 256, 0, "MiB", Tier.ChatOnly, Effect.Restart,
                           help: "Caps the video memory the renderer may use at this many MiB, as a smaller card would; 0 caps nothing.");
        // CX-117: compare Alloy's whole PLT chain (file decode + master palette + scheme rows + resolve)
        // against the engine's own CPU composite, once per PLT texture at its first build. Cold, and
        // off by default: it reads every PLT file a second time.
        ModelMaterials = G.Toggle("modelmaterials", "Model view materials", true, Tier.ChatOnly, Effect.Restart);
        ModelTrace = G.Toggle("modeltrace", "Log model material routes", false, Tier.ChatOnly, Effect.Live);
        PltVerify = G.Toggle("pltverify", "pltverify", false, Tier.ChatOnly, Effect.Restart);
        PltEyes = G.Toggle("plteyes", "plteyes", true, Tier.ChatOnly, Effect.Restart,
                           help: "Heads keep their eyes when the game shows them smaller: in a head's PLT texture, each smaller "
                               + "copy keeps the tattoo layers (where heads paint the irises) wherever they fall, so the eyes stay "
                               + "dark at every zoom instead of thinning to a bar with white chunks. Off = every PLT keeps the "
                               + "majority layer, as v0.17.3 does. Read when a head's texture loads, so a restart applies it to all.");
        KiltCloak = G.Toggle("kiltcloak", "kiltcloak", true, Tier.ChatOnly, Effect.Restart,
                             help: "Tells a kilt whether its wearer has a cloak on, so it tucks behind a cloak only when there is "
                                 + "one: a material that declares 'parameter int kiltCloak 0' reads the cloak's model number when "
                                 + "its wearer wears one and -1 when not. Off = every such material reads its own value, as a "
                                 + "client without CX does. Read as parts stage, so a restart applies it to all.");
        // #477: read at every batch build, and a sheet whose level moves is staged again, so a set applies at once
        WashTie = G.Toggle("washtie", "washtie", true, Tier.ChatOnly, Effect.Live,
                           help: "Flat sheets lying on one another (a dirt sheet over a snow sheet on the ground) keep one order "
                               + "instead of swapping which shows on top from frame to frame: each sheet that overlaps another "
                               + "draws a hair nearer the eye than the one under it in a fixed order. Off = every sheet at one "
                               + "pull, as v0.17.3 draws them. Live.");
        PltPunch = G.Toggle("pltpunch", "pltpunch", true, Tier.ChatOnly, Effect.Restart,
                            help: "A palette-dyed piece whose texture says 'blending punchthrough' in its .txi (a feather hat, a "
                                + "pirate hat) stays solid in a see-through dye colour, as the game draws it. Off = such a piece "
                                + "blends wherever its colour has a soft alpha, as v0.17.3 draws it. Read as parts stage, so a "
                                + "restart applies it to all.");
        // #497: a speech bubble looks blurred while the camera turns.
        BubbleGlide = G.Toggle("bubbleglide", "bubbleglide", true, Tier.ChatOnly, Effect.Live,
                               help: "The game's own overhead text (speech with or without its bubble, floating numbers, and the hover and name plates) slides "
                                   + "smoothly while the camera turns: the game moves it a few pixels at a time (2 to 3 at "
                                   + "UI scale 2.4) and only every few frames, and each jump is spread over the frames the "
                                   + "old place was held, at most four, in whole pixels so the letters stay sharp. At rest "
                                   + "it sits exactly where the game puts it. Off = it jumps as v0.17.3 draws it. Live.");
        // #512: the frame rate fell from 119 to 71 under one cave's light shafts, each 191 additive sheets (550 m2) that
        // re-walked a hundred lamps per layer, about 18 layers a pixel, in the glow pass.
        GlowRate = G.Dropdown("glowrate", "glowrate", new[] { 1, 2, 4 }, 4, tier: Tier.ChatOnly, effect: Effect.Live,
                              help: "Additive glow surfaces lit by lamps (light shafts, glowing sheets) shade once per 4x4 "
                                  + "(or 2x2) pixels instead of every pixel, where the GPU can: their edges, depth and blending "
                                  + "stay per pixel, and their textures keep their own detail. A light shaft is a stack of "
                                  + "many lit sheets, so this cuts its cost by about 13 times at 4. 1 = every pixel, as "
                                  + "v0.17.3 draws them. Live.");
        // P30, P60c: the kilt drawn as its model stands, over the cloak, for as long as its own stage is compiled.
        AsyncPairs = G.Toggle("asyncpairs", "asyncpairs", true, Tier.ChatOnly, Effect.Live,
                              help: "A part whose material brings its own shader to move it or cut it (kilts, hair, plumes) is "
                                  + "not drawn, and casts no shadow, while that shader is being built in the background: drawn "
                                  + "the plain way meanwhile, a kilt would lie over the cloak and hair would be solid. That is a "
                                  + "moment on the first start after an update and a few frames later on, and no part in view stays "
                                  + "out longer than 60 seconds. A part its shader only colours draws plain meanwhile. Off = every "
                                  + "part draws plain until its shader is ready, as v0.19.0 does. Live.");
        BcnDrip = G.Slider("bcndrip", "bcndrip", 1, 64, 1, 1, tier: Tier.ChatOnly, effect: Effect.Restart);
        TexSingle = G.Toggle("texsingle", "texsingle", true, Tier.ChatOnly, Effect.Restart);
        // CX-52 step 1: off until a live session reads zero MISMATCHED on the dds: note (the ticket's acceptance).
        DdsRead = G.Toggle("ddsread", "ddsread", true, Tier.ChatOnly, Effect.Restart);
        // CX-52 step 2: 0 = the engine decodes TGA/PLT, 1 = the engine's decode stands and Alloy's is checked
        // beside it, 2 = Alloy's decode is what the engine gets (live-clean 2026-09-26: 684 TGA + 830 PLT, 0 errors).
        RasterRead = G.Slider("rasterread", "rasterread", 0, 2, 1, 2, tier: Tier.ChatOnly, effect: Effect.Restart);
        TexDelete = G.Slider("texdelete", "texdelete", -1, 1, 1, -1, tier: Tier.ChatOnly, effect: Effect.Restart);
        HandleDrop = G.Toggle("handledrop", "handledrop", true, Tier.ChatOnly, Effect.Restart);
        MaxElements = G.Slider("maxelements", "maxelements", 0, 1 << 24, 1, EnginePools.MaxElementsDefault, tier: Tier.ChatOnly, effect: Effect.Restart);
        Spirv = G.Toggle("spirv", "spirv", false, Tier.ChatOnly, Effect.Restart);
        ContentShaders = G.Toggle("contentshaders", "Content CX shaders", false, Tier.ChatOnly, Effect.Restart,
                                  help: "CX takes its own shaders (cx_*.shd) only from your development and override folders (where "
                                      + "nwn.ini puts them), read once at launch. A server's copy, a silhouette look or a content "
                                      + "environment among them, is ignored. On, every copy a hak, NWSync or the module carries counts "
                                      + "too, as before. Takes effect at the next launch.");
        VanillaBridge = G.Toggle("vanillabridge", "vanillabridge", true, Tier.ChatOnly, Effect.Restart);
        HostFs = G.Toggle("hostfs", "hostfs", true, Tier.ChatOnly, Effect.Restart);
        OwnSkin = G.Toggle("ownskin", "ownskin", true, Tier.ChatOnly, Effect.Restart);
        ClusterCap = G.Slider("clustercap", "clustercap", 8, 128, 1, 64, tier: Tier.ChatOnly, effect: Effect.Restart);
        DumpTex = G.Text("dumptex", "dumptex", "", Tier.ChatOnly, Effect.Restart);
        DumpShaders = G.Toggle("dumpshaders", "dumpshaders", false, Tier.ChatOnly, Effect.Restart);
        GpuDebug = G.Toggle("gpudebug", "gpudebug", false, Tier.ChatOnly, Effect.Restart);
        // CX-120: the pass number to dump the frame's whole input set at, 0 = off. A pass NUMBER rather than a
        // toggle because the first pass of a session is before the camera is placed, and the settled frame is
        // the one worth comparing between the two scene layers.
        FrameDiff = G.Slider("framediff", "framediff", 0, 100000, 1, 0, tier: Tier.ChatOnly, effect: Effect.Restart);
        // CX-120: the world pass to dump every nearby creature's composition at, 0 = off. Same arming as
        // framediff: the first pass of an area is before the body parts are grafted.
        ParityDump = G.Slider("paritydump", "paritydump", 0, 100000, 1, 0, tier: Tier.ChatOnly, effect: Effect.Restart);
        // CX-120: frames between staleness audits of the DB-mode draw records, 0 = off. A PERIOD rather than
        // a toggle because the audit walks every live slot and diffs three GPU mirrors: once a second is a
        // diagnostic, every frame is a different frame.
        StaleAudit = G.Slider("staleaudit", "staleaudit", 0, 100000, 1, 0, tier: Tier.ChatOnly, effect: Effect.Restart);
        SkipBuckets = G.Slider("skipbuckets", "skipbuckets", 0, 3, 1, 3, tier: Tier.ChatOnly, effect: Effect.Restart);
        EngineZones = G.Toggle("enginezones", "enginezones", true, Tier.ChatOnly, Effect.Restart);
        // CX-99: 0 hands every movie frame back to the engine's own quad. Live, because a movie is the one
        // surface a player can be stuck staring at with no way to restart into a different config.
        Movie = G.Toggle("movie", "movie", true, Tier.ChatOnly).AllowServer();

        // The world pass's live dials (the former /draw): a dial can change what a persistent record MEANS
        // (#242), and one dirty-all on a chat command is free, so every one of them invalidates.
        Light = G.Toggle("light", "light", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords).AllowServer();
        Prepass = G.Toggle("prepass", "prepass", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords).AllowServer();
        Viz = G.Slider("viz", "viz", 0, AlloyRenderer.LightVizMax, 1, 0, tier: Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        Threads = G.Slider("threads", "threads", 0, StagePool.MaxChunks - 1, 1, AlloyRenderer.DefThreads, tier: Tier.ChatOnly,
                           changed: () => { StagePool.Rearm(); AlloyRenderer.InvalidateRecords(); });
        Cull = G.Slider("cull", "cull", CullPass.ModeOff, CullPass.ModeHiZ, 1, CullPass.ModeHiZ, tier: Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords).AllowServer();
        Retest = G.Toggle("retest", "retest", CullPass.DefRetest, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        HlDiag = G.Toggle("hldiag", "hldiag", false, Tier.ChatOnly);
        HlChan = G.Slider("hlchan", "hlchan", 0, 31, 1, CX.Alloy.Highlight.DefHlChannels, tier: Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords).AllowServer();
        Poll = G.Toggle("poll", "poll", false, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        PrepassKey = G.Toggle("prepasskey", "prepasskey", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        PrepassFeat = G.Toggle("prepassfeat", "prepassfeat", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        DepthEqual = G.Toggle("depthequal", "depthequal", true, Tier.ChatOnly);
        IdTarget = G.Toggle("idtarget", "idtarget", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        BlendDepth = G.Toggle("blenddepth", "blenddepth", true, Tier.ChatOnly);
        // the GL meters time GL work, of which a Vulkan session has none
        VisList = G.Toggle("vislist", "vislist", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        WashTest = G.Toggle("washtest", "washtest", true, Tier.ChatOnly, changed: AlloyRenderer.InvalidateRecords);
        OitViz = G.Slider("oitviz", "oitviz", 0, 3, 1, 0, tier: Tier.ChatOnly);

        // The flicker hunt's GPU half: every colour dispatch's kept total, read back fenced and never waited
        // on. Off by default -- a per-frame read of a GPU-written buffer is a real wait on Mesa.
        CullWatch = G.Toggle("cullwatch", "cullwatch", false, Tier.ChatOnly);
        AllocPool = G.Toggle("allocpool", "Reused buffers", true, Tier.ChatOnly,
                             help: "The log's seat census reuses its tables, so it leaves no garbage for the collector. No pixel "
                                 + "changes. Off allocates fresh ones.");
        LodHyst = G.Slider("lodhyst", "lodhyst", 0f, 1f, 0.01f, 0.1f, tier: Tier.ChatOnly).AllowServer();
        AnimDist = G.Slider("animdist", "animdist", 0f, 160f, 5f, 30f, "m", tier: Tier.ChatOnly,
                            help: "Characters farther away than this move their limbs every second frame, and "
                                + "past twice this every fourth, with their cloaks and hair held still. Where "
                                + "they stand, what they do and when is unchanged. Anything out of view pauses its animation "
                                + "until you look at it. 0 animates everything every frame.").AllowServer();
        AuthoredLod = G.Toggle("authoredlod", "authoredlod", true, Tier.Hidden);

        Consts = G.Button("consts", "consts", AlloyRenderer.LogScriptables, Tier.ChatOnly);
        FrameDumpBtn = G.Button("framedump", "framedump", FrameDump.Arm, Tier.ChatOnly);
        G.Button("bench", "bench", AlloyRenderer.BenchArm, Tier.ChatOnly,
                 help: "Hold the camera still: steps the GPU-cost settings, measures each, restores them, logs a [bench] table.");
        ShaderDump = G.Button("shaderdump", "shaderdump", ShaderStages.DumpToLog, Tier.ChatOnly);
        Snap = G.Button("snap", "snap", FrameTap.Arm, Tier.ChatOnly);
        // CX-89: every visible door's fade alpha against mindooralpha -- the instrument for "doors still
        // take a click", which no screenshot shows.
        // CX-118: chain the engine's own Scene::HitCheck to measure what a vanilla cast costs and to print
        // the records it fills -- the live cross-check on the CHitInfo layout rows and the only number the
        // CX cast's own benchmark can honestly be compared against.
        HitCheck = G.Toggle("hitcheck", "hitcheck", false, Tier.ChatOnly, Effect.Restart);
        ClickLog = G.Toggle("clicklog", "clicklog", true, Tier.ChatOnly,
                            help: "One [click] line per left or right press in play on the world or a CX window, in cx.log and in "
                                + "clicks.log beside it (kept across launches): what the world pick answered at its pixel (the object and its kind, a static "
                                + "record by model, the ground plane, or nothing), the box-pick margin and the cursor shown, or the CX "
                                + "window that took the press; and a line when a CX window takes a release whose press went to the "
                                + "game. At most four lines a second of each kind, 10,000 press lines and 2,000 window lines a session.");
        // CX-118: re-run the pick benchmark on demand. The boot-time run is measured against a CPU still
        // loading an area, so it reads pessimistically; this is the settled number. It REFUSES while the
        // scene database holds records, because its fixture writes to the real tables.
        G.Button("hitbench", "hitbench", CX.Alloy.Db.HitTestCheck.BenchArm, Tier.ChatOnly,
                 help: "Re-measure what a CX hit-test cast costs, now, and log it next to the engine's.");
        G.Button("water", "water", FluidWater.DumpBodiesToLog, Tier.ChatOnly,
                 help: "Log connected water bodies, cx_water.2da claims, and seed coordinates for the current area.");
    }
}
