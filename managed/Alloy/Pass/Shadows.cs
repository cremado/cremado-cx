using CX.Framework;

namespace CX.Alloy;

/// <summary>The <c>shadow</c> group (spec §4.3 Shadows), and the storage the shadow path reads:
/// <see cref="SceneInputs"/> (the focus), <see cref="CasterPass"/> (the bake and its cadence),
/// <see cref="AlloyLights"/> (the receiver's softness terms) and <see cref="AlloyRenderer"/> (the sun bias).
/// <see cref="Enabled"/> collapses the <c>shadows</c> key and the feed's own flag; sizing rows are Restart.</summary>
internal static class Shadows
{
    internal static readonly KnobGroup G;
    internal static readonly Knob<bool> Enabled, SunDyn, Casters, Gather, Receiver, Rebake, Split, RefreshAll, DynSrc,
                                        DynEvents, FlipCollect, Trace, Detail, FadeCast, Carried, StockLight, BiasFit,
                                        DynSoft, DynLog;
    internal static readonly Knob<float> Dist, Soft, Floor, DiscPx, Near, CsmBias, MaskHoles, MaskGraded, FocusDist, DynMin, CubeDist,
                                         SunAngle, Hysteresis, Opacity, NightFill, FloorScale, HeadSelf, ZoomFit, HatSelf,
                                         HeadSkin, DynFloor;
    internal static readonly Knob<int> Cascades, Size, Cubes, CubeSize, DynSize, DynCount, Cap, Fade, FadeSlots,
                                       Mask, MaskDither, StaticCap, DynHold, DynFull, SunFull, SunLatch, DynRanks,
                                       Stage, Taps, DeferredRes, PerPixel, Search, MeshFlags, DynCap;
    internal static readonly KnobButton Movers;
    /// <summary><c>shadow.meshflags</c>' values: v0.14.0's casters; those plus the hidden <c>render 0</c> casters, nothing
    /// dropped; <c>shadow 0</c> honoured on creature heads that keep a caster; honoured on every model (tile ground excepted).</summary>
    internal const int MeshFlagsOff = 0, MeshFlagsHidden = 1, MeshFlagsHeads = 2, MeshFlagsAll = 3;
    /// <summary><c>shadow.headself</c>'s default, metres: the gap between a head's <c>shadow 0</c> vertices and its nearest
    /// <c>shadow 1</c> or core surface is at most 0.072 for 95% of them (the installed heads that keep a caster), so
    /// 0.08 lifts the hair off the skin it lies on and leaves a beard's or braid's shadow on the body past that.</summary>
    internal const float HeadSelfDefault = 0.08f;
    /// <summary><c>shadow.hatself</c>'s default, metres: 0.15, picked by eye, so a hat casts from 15 cm beyond itself, its brim
    /// leaves the wearer's face unshaded and the ground keeps the hat's shadow. 0 casts from the hat itself.</summary>
    internal const float HatSelfDefault = 0.15f;
    /// <summary><c>shadow.headskin</c>'s default, metres: a head's depth front to back (about 0.2) with its hair on, so a
    /// lookup moved this far toward the light clears its own nose, brow, ears and hair from any side, while a wall, a
    /// raised arm or another creature farther off still shades it.</summary>
    internal const float HeadSkinDefault = 0.25f;
    /// <summary><c>shadow.zoomfit</c>'s default. Zoomed in, cascade 0 covers 1.25 times the camera's distance from the
    /// focus (the view's half-width is 0.77 of it at a 45 degree fov and a 16:9 screen), on its rungs.</summary>
    internal const float ZoomFitDefault = 1.25f;
    /// <summary><c>shadow.nightfill</c>'s default: a moon shadow keeps a tenth of the moon. On the lit ground of a zero-ambient
    /// night area, (102, 84, 76) on screen under the default tone curve, the shadowed ground reads (28, 24, 22): dark and
    /// plainly a shadow, a quarter of the lit value on screen, not black. 0.05 gives (20, 17, 16), black on a dark screen;
    /// 0.15 gives (35, 29, 27), past a third of the lit value, an overcast look more than a shadow.</summary>
    internal const float NightFillDefault = 0.1f;

    static Shadows()
    {
        G = KnobGroup.Declare("shadow", "Graphics", "Shadows & Reflections", master: "Enable Alloy shadows",
            masterHelp: "Real-time sun cascades and point-light shadow cubes, replacing the stock stencil shadows. "
                      + "Off, no surface takes a shadow from CX at all. Takes effect at the next launch.",
            masterEffect: Effect.Restart, masterTier: Tier.ChatOnly, order: 630, title: "Shadows", alloyOnly: true);
        Enabled = G.Master!;

        Dist = G.Slider("dist", "Sun shadow distance", 20f, 400f, 10f, 120f, "m", Tier.User,
                        help: "How far around you outdoor sunlight and moonlight cast shadows. Higher reaches farther across large areas.",
                        changed: CasterPass.ShadowInvalidate)
                .Ladder(Quality.Shadows, 60f, 90f, 120f, 200f).AllowServer();
        Soft = G.Slider("soft", "Shadow softness", 0f, 16f, 0.25f, 4f, tier: Tier.User,
                        help: "How softly shadow edges blur as they stretch away from objects. Higher looks softer; 0 draws sharp edges and runs fastest.")
                .Ladder(Quality.Shadows, 0f, 2f, 4f, 6f).AllowServer();

        G.Section("Sun");
        Size = G.Dropdown("size", "Sun shadow resolution", new[] { 512, 1024, 2048, 4096 }, 2048, tier: Tier.Advanced,
                          effect: Effect.Restart,
                          help: "Detail of outdoor sun and moon shadow maps. Higher gives crisper shadows at a higher GPU cost. Requires a restart.")
                .Ladder(Quality.Shadows, 512, 1024, 2048, 4096);
        // CX-49: the sun's source size, which is what makes its shadows harden toward the caster. An angle,
        // where a point light's own source is a world-unit radius (light.radius) -- the one shadow term the
        // sun cannot share with the cubes. The texel ceiling and the tap budget it DOES share (soft, taps).
        SunAngle = G.Slider("sunangle", "Sun shadow penumbra", 0f, 5f, 0.05f, 0.53f, "deg", Tier.Advanced,
                            help: "How quickly sun shadows soften with distance from what casts them. Higher softens shadows more; 0 uses a fast fixed edge.")
                   // The sun lights every outdoor fragment, so this is the costliest shadow dial there is:
                   // off below the top two rungs, where the fixed cross is what the card can afford.
                   .Ladder(Quality.Shadows, 0f, 0f, 0.53f, 0.53f).AllowServer();
        G.Section("Point lights");
        Cubes = G.Slider("cubes", "Shadow-casting lights", 0, CasterPass.MaxCubes, 4, 32, tier: Tier.Advanced,
                         effect: Effect.Restart,
                         help: "Maximum nearby torches and lamps that cast real-time shadows at once. Lower saves video memory and GPU time. Requires a restart.")
                 .Ladder(Quality.Shadows, 8, 16, 32, 48);
        CubeSize = G.Dropdown("cubesize", "Point-light shadow resolution", new[] { 128, 256, 512, 1024, 2048 }, 512,
                              tier: Tier.Advanced, effect: Effect.Restart,
                              help: "Sharpness of shadows cast by torches and lamps. Higher looks crisper but uses more video memory. Requires a restart.")
                    .Ladder(Quality.Shadows, 128, 256, 512, 1024);
        CubeSize.Note = () => VramLadder.ShadowsLowered ? VramLadder.LoweredNote : null;
        CubeDist = G.Slider("cubedist", "Point-light shadow distance", 0f, 200f, 5f, 30f, "m", Tier.Advanced,
                            help: "How far away torches and lamps cast shadows before smoothly fading out. 0 removes the distance limit.")
                    .Ladder(Quality.Shadows, 15f, 20f, 30f, 50f).AllowServer();

        G.Section("");
        Cascades = G.Dropdown("cascades", "Sun shadow cascades", new[] { 1, 2, 3, 4 }, 4, tier: Tier.ChatOnly,
                              effect: Effect.Restart,
                              help: "More cascades = sharper shadows near you at the same distance.")
                    .Ladder(Quality.Shadows, 2, 3, 4, 4);
        Floor = G.Slider("floor", "Shadow floor", 0f, 1f, 0.05f, 0.35f, tier: Tier.ChatOnly,
                         help: "How much of a point light still reaches its own shadow, tinted by the light. 0 = black cutouts.").AllowServer();
        DynSize = G.Dropdown("dynsize", "Moving-caster resolution", new[] { 64, 128, 256, 512 }, 256, tier: Tier.ChatOnly, effect: Effect.Restart);
        DynCount = G.Slider("dyncount", "Moving-caster pool", 0, CasterPass.MaxCubes, 1, 32, tier: Tier.ChatOnly, effect: Effect.Restart,
                            help: "0 = no separate pool.");
        DynMin = G.Slider("dynmin", "Smallest moving caster", 0f, 3f, 0.1f, 0.5f, "m", Tier.ChatOnly,
                          help: "A moving part smaller than this (a candle flame, a swinging lantern) claims no moving-caster page; creatures always do.").AllowServer();
        SunDyn = G.Toggle("sundyn", "Separate moving-caster sun layer", true, Tier.ChatOnly, Effect.Restart);
        DiscPx = G.Slider("discpx", "Softness cutoff", 0f, 16f, 0.5f, 1.25f, "px", Tier.ChatOnly,
                          help: "Below this screen radius the blur stands down. 0 = never (consistent softness at every distance).").AllowServer();
        Taps = G.Slider("taps", "Shadow blur taps", 0, 16, 1, 8, tier: Tier.ChatOnly,
                        help: "Disc taps per shadowing light, and per sun cascade. 0 = no blur.").AllowServer();
        // CX-49: the ring the blocker search spends before the disc -- the cost that buys the contact
        // hardening, on both receivers (the sun caps it at CX_SUN_SEARCH, which it pays per outdoor fragment).
        Search = G.Slider("search", "Blocker search taps", 1, 16, 1, 8, tier: Tier.ChatOnly,
                          help: "How many taps look for what is casting the shadow, which is what lets the blur narrow "
                              + "toward the caster. Fewer is cheaper and guesses the width off less of the map.")
                  .Ladder(Quality.Shadows, 4, 8, 8, 16).AllowServer();
        Cap = G.Slider("cap", "Softened shadows per pixel", 0, 2, 1, 2, tier: Tier.ChatOnly,
                       help: "How many of a pixel's shadowed lights get the soft, contact-hardened filter; the rest take a "
                           + "single hardware tap. 0 = every light one hardware tap, and it stands the per-pixel budget "
                           + "and the deferred shadow record down with it.").AllowServer();
        // CX-188 budget: the per-pixel SHADOW BUDGET -- how many of a pixel's lights cast a shadow AT ALL. The
        // rest light it unshadowed, which is what the forward cap's evicted candidates already did; what this
        // ends is the deferred walk's hardware tap for a pixel's fifth-and-later shadowed light (measured ~1.1M
        // of them a frame on the test area). Default = the record's own size, so the shipped look is the
        // record's verdict for the four it holds and nothing beyond it.
        PerPixel = G.Slider("perpixel", "Shadowed lights per pixel", 0, DeferredShadows.RecordLights, 1,
                            DeferredShadows.RecordLights, tier: Tier.ChatOnly,
                            help: "How many lights may cast a shadow on one pixel. The strongest ones at that pixel win; the "
                                + "rest light it without a shadow, which is far cheaper where many lamps overlap. 0 = no limit.").AllowServer();
        // CX-188 step 3 (ADR 0029): the deferred path evaluates each pixel's shadows once into a visibility
        // record, so it -- and only it -- can take that record at half resolution and upsample it with a
        // depth- and normal-aware filter. Half by default: the record is the expensive half of the deferred
        // frame, and the upsample mixes the four disc rotations the pass interleaves across a 2x2 block of
        // record texels, so half resolution integrates sixteen tap positions a pixel where full takes four.
        DeferredRes = G.Dropdown("deferredres", "Deferred shadow resolution", new[] { 1, 2 }, 2,
                                 new[] { "full", "half" }, tier: Tier.ChatOnly,
                                 help: "Point-light shadows on solid surfaces are worked out once per pixel, or once per "
                                     + "2x2 block and blurred back up along surfaces. Half is much cheaper and slightly softer; "
                                     + "full keeps every shadow edge exactly where the pixel puts it.").AllowServer();
        Near = G.Slider("near", "Self-shadow skip", 0f, 4f, 0.05f, 1f, tier: Tier.ChatOnly,
                        help: "Carried lights don't shadow their bearer inside this radius.").AllowServer();
        CsmBias = G.Slider("csmbias", "Sun depth bias", 0f, 0.5f, 0.01f, 0.03f, tier: Tier.ChatOnly).AllowServer();
        // P15 (#416): no `changed:` -- the cap goes out in every pass block.
        BiasFit = G.Toggle("biasfit", "Sun bias follows its cascade", true, Tier.ChatOnly,
                           help: "The sun and moon's depth bias (csmbias) suits the default cascade's 1.5 cm texels. On, on a "
                               + "sharper cascade (a bigger map, a shorter distance or the close-up one) a creature takes the shadows "
                               + "of creatures and moving things at the same share of the finer texel, so they start right at what "
                               + "casts them: a hat brim shades the forehead just under it. Everything else keeps csmbias, and so "
                               + "does all of it without the separate moving-caster layer (sundyn). Off = csmbias everywhere.");
        Fade = G.Slider("fade", "Shadow fade-in", 0, 120, 1, 60, "frames", Tier.ChatOnly, help: "0 = pop.").AllowServer();
        FadeSlots = G.Slider("fadeslots", "Fade reserve", 0, 16, 1, 4, tier: Tier.ChatOnly).AllowServer();
        Mask = G.Dropdown("mask", "Cut-out shadows", new[] { -1, 0, 1, 2 }, 2, new[] { "skip", "solid", "alpha-tested", "auto" },
                          tier: Tier.ChatOnly, help: "Auto = alpha-tested where the texture is mostly holes, solid elsewhere.",
                          changed: CasterPass.MaskChanged).AllowServer();
        MaskHoles = G.Slider("maskholes", "Auto threshold", 0f, 1f, 0.05f, 0.65f, tier: Tier.ChatOnly, changed: CasterPass.MaskChanged).AllowServer();
        MaskGraded = G.Slider("maskgraded", "Glass threshold", 0f, 1f, 0.05f, 0.15f, tier: Tier.ChatOnly, changed: CasterPass.MaskChanged).AllowServer();
        MaskDither = G.Slider("maskdither", "Translucent shadow dither", 0, CasterPass.MaskDitherMax, 1, 1, tier: Tier.ChatOnly,
                              changed: CasterPass.MaskChanged).AllowServer();
        FocusDist = G.Slider("focusdist", "Cascade look-ahead", 0f, 100f, 1f, 24f, "m", Tier.ChatOnly).AllowServer();
        StaticCap = G.Slider("staticcap", "Static re-bakes per frame", 0, 16, 1, 3, tier: Tier.ChatOnly, help: "0 = unbounded (hitches).").AllowServer();
        DynHold = G.Slider("dynhold", "Mover hold", 0, 120, 1, 30, "frames", Tier.ChatOnly).AllowServer();
        DynFull = G.Slider("dynfull", "Full-rate cube ranks", 0, CasterPass.MaxCubes, 1, 12, tier: Tier.ChatOnly, help: "Cube ranks past this re-bake movers every other frame.").AllowServer();
        // v0.19.0 redraws 8 pages a frame and holds the rest up to 4 frames, in which a runner moves 18 cm (4 m/s at 90 fps) out
        // of the shadow a lamp keeps for it; no limit by default, as before it
        DynCap = G.Slider("dyncap", "Moving shadows redrawn per frame", 0, CasterPass.MaxCubes, 1, 0, tier: Tier.ChatOnly,
                          help: "How many lamps may redraw the shadows of creatures and moving things in one frame. 0 = no limit: "
                              + $"the dynfull nearest every frame and the rest every other frame. {CasterPass.DynBakeCap} is CX 0.19's own "
                              + $"schedule: the {CasterPass.DynFullNear} nearest every frame, the rest as their turn comes, up to "
                              + $"{CasterPass.DynHoldMax} frames late, and the farthest at a quarter of the rate. Carried lights redraw "
                              + "every frame either way.");
        SunFull = G.Slider("sunfull", "Full-rate sun cascades", 0, CasterPass.MaxCascades, 1, 2, tier: Tier.ChatOnly, help: "Cascades past this re-bake movers every other frame.").AllowServer();
        SunLatch = G.Slider("sunlatch", "Cascade re-latches per frame", 0, CasterPass.MaxCascades, 1, 0, tier: Tier.ChatOnly, help: "0 = every drifted cascade re-fits the same frame.").AllowServer();
        DynRanks = G.Slider("dynranks", "Mover pages", 0, CasterPass.MaxCubes, 1, CasterPass.MaxCubes, tier: Tier.ChatOnly,
                            changed: CasterPass.ShadowInvalidate).AllowServer();
        MeshFlags = G.Dropdown("meshflags", "Model shadow flags", new[] { MeshFlagsOff, MeshFlagsHidden, MeshFlagsHeads, MeshFlagsAll },
                               MeshFlagsHidden, new[] { "off", "hidden", "heads", "all" }, tier: Tier.ChatOnly, changed: CasterPass.RulesChanged,
                               help: "Each model's own shadow flags. Hidden: every drawn part casts, and a hidden mesh marked render 0 "
                                   + "with shadow 1 casts without being drawn (a head's core, a hat or lantern caster); nothing is left out. "
                                   + "Heads: as hidden, and a creature's part-based head also leaves out the meshes it marks shadow 0, unless "
                                   + "that would leave it casting no more than eyes, a strap or a speck of a core. All: every model's "
                                   + "shadow 0 is honoured; on a tile only the see-through parts (foliage, cards, sheets) follow it, since "
                                   + "tile ground carries shadow 0 for the stock shadow volumes. Off = every drawn part casts and no hidden "
                                   + "one does.");
        HeadSelf = G.Slider("headself", "Hair skips its own head", 0f, 0.6f, 0.01f, HeadSelfDefault, "m", Tier.ChatOnly,
                            changed: CasterPass.HeadSelfChanged,
                            help: "The meshes a creature's part-based head marks shadow 0 (its hair, a beard) cast from this far "
                                + "beyond themselves, away from the light: the skin they lie on takes no shadow from them, while "
                                + "the body, the ground and anything farther still do. 0 = they cast from where they are.");
        // P16 (#416): a hat's shadow stays off its wearer's face -- the hair push, for what hangs on the head.
        HatSelf = G.Slider("hatself", "Hats skip their wearer's face", 0f, 0.6f, 0.01f, HatSelfDefault, "m", Tier.ChatOnly,
                           changed: CasterPass.HeadSelfChanged,
                           help: "A hat, helmet or anything else hung on a creature's head (not the head itself) casts from this "
                               + "far beyond itself, away from the light: the face and head under it take no shadow from it, while "
                               + "the ground and anything farther still do. 0 = it casts from where it is.");
        // P60 (Issues Log #454): read by the lit stage and the deferred shadow passes off each head record's head mark (its
        // emi.w at AlloyRenderer.HeadSkinEmi)
        HeadSkin = G.Slider("headskin", "A head never shadows its own face", 0f, 0.6f, 0.01f, HeadSkinDefault, "m", Tier.ChatOnly,
                            help: "A creature's part-based head (its skin, and the hair and beard it carries) takes its own shadow "
                                + "lookups from this far toward each light, the sun and every lamp: its nose, brow, ears and hair "
                                + "cast nothing on its own face and hair, while the head still casts its shadow on the body and the "
                                + "ground exactly as before, and walls and other creatures farther off still shade it. "
                                + "0 = heads shadow themselves as before.");
        FadeCast = G.Toggle("fadecast", "Camera fade hides shadows", false, Tier.ChatOnly, changed: CasterPass.RulesChanged,
                            help: "On, a roof, canopy or door the camera fades out of the way stops casting while it is faded, so "
                                + "its shadow comes and goes with the camera angle. Off, it casts as it stands in the world.");
        Carried = G.Toggle("carried", "Carried lights cast", true, Tier.ChatOnly,
                           help: "Lights a creature carries (a held torch, a light effect on it, a light spell) cast shadows "
                               + "too. Off, only placed lights do, which also stills the shadows that swing with every step.");
        StockLight = G.Toggle("stocklight", "Stock light shadows", true, Tier.ChatOnly,
                              help: "Point lights cast from their shadow origin, as the stock game does (verticaldisplacement metres "
                                  + "above the light, which still shines from where it is), and a light whose live shadow flag says so "
                                  + "casts even where its model says shadow 0 (a light effect's flag comes from its progfx row). Off = "
                                  + "every light whose model says shadow 1 casts from itself.");
        Hysteresis = G.Slider("hysteresis", "Shadow-light hold", 0f, 0.9f, 0.05f, 0.25f, tier: Tier.ChatOnly,
                              help: "A light that has a shadow cube keeps it until another light is this share nearer to you, and "
                                  + "a little past the shadow distance, so lamp shadows stop trading places as you walk. "
                                  + "0 = every light re-ranked every frame.");
        Opacity = G.Slider("opacity", "Area shadow opacity", 0f, 1f, 0.05f, 0f, tier: Tier.ChatOnly,
                           help: "How much the area's own Shadow Opacity lightens sun and moon shadows, as in the stock game: 1 "
                               + "follows the area, its dusk and dawn fades and a lightning flash; 0 = every sun shadow at full strength.");
        NightFill = G.Slider("nightfill", "Moonlit shadow fill", 0f, 1f, 0.01f, NightFillDefault, tier: Tier.ChatOnly,
                             help: "At night, the share of the moon's own diffuse light a surface in a moon shadow still takes, so "
                                 + "ground the moon shadows stays faintly moonlit instead of black where the area has no ambient light. "
                                 + "Highlights take none of it: moon glitter on water and the sheen of wet ground stay as dark as the "
                                 + "shadow. Every shadow keeps its shape and stays dark. The sun, interiors and lamps are untouched. "
                                 + "0 = moon shadows at full strength.");
        FloorScale = G.Slider("floorscale", "Floor follows ambient", 0f, 1f, 0.05f, 0f, tier: Tier.ChatOnly,
                              help: "How much a dark area lowers the shadow floor: 0 = the floor exactly as set, 1 = scaled by the "
                                  + "area's ambient brightness, so a night area keeps almost none of it. A change re-bakes the "
                                  + "area's baked lighting.",
                              changed: LightmapBake.RekeyAll);
        // P13 (#416): no `changed:` -- a new value moves cascade 0's rung, which re-keys the layers it touches next frame.
        ZoomFit = G.Slider("zoomfit", "Close-up sun cascade", 0f, 4f, 0.25f, ZoomFitDefault, tier: Tier.ChatOnly,
                           help: "Zoomed in close, the sharpest sun and moon shadow cascade shrinks to cover this many times the "
                               + "camera's distance from you (in steps, never under 2.75 m), and the next cascade takes over what it "
                               + "covered, so a hat brim's or a beard's shadow on a face is drawn in fine texels instead of stair "
                               + "steps. Zoomed out it changes nothing, and the farther cascades never move. 0 = the fixed fit.");

        G.Section("");
        Casters = G.Toggle("casters", "casters", true, Tier.ChatOnly, Effect.Restart);
        Stage = G.Slider("stage", "stage", 2, 4, 1, 4, tier: Tier.ChatOnly, effect: Effect.Restart);
        Gather = G.Toggle("gather", "gather", true, Tier.ChatOnly).AllowServer();
        Receiver = G.Toggle("receiver", "receiver", true, Tier.ChatOnly).AllowServer();
        Rebake = G.Toggle("rebake", "rebake", true, Tier.ChatOnly).AllowServer();
        Split = G.Toggle("split", "split", true, Tier.ChatOnly, changed: CasterPass.ShadowInvalidate).AllowServer();
        RefreshAll = G.Toggle("refreshall", "refreshall", false, Tier.ChatOnly).AllowServer();
        DynSrc = G.Toggle("dynsrc", "dynsrc", true, Tier.ChatOnly).AllowServer();
        DynEvents = G.Toggle("dynevents", "dynevents", true, Tier.ChatOnly, changed: CasterPass.ShadowInvalidate).AllowServer();
        // #476, #487: read by AlloyRenderer.FillPassBlock into uMoverSoft (CxMoverVisQ's soft read, CxLocalShadowFast's disc over
        // the moving page and the weaker lanes of the deferred record, cx_shpick) and by CasterPass.HotPad, which widens the
        // mover spheres the hot ray test reads by the wider read's reach
        DynSoft = G.Toggle("dynsoft", "Soft creature shadows from lamps", true, Tier.ChatOnly,
                           help: "A creature's or a moving object's shadow from a lamp takes the width its own distances give it: the "
                               + "moving-shadow map is searched for what casts, as the still map is, and blurred that wide, up to "
                               + "shadow.soft, and every lamp that shades a pixel keeps it. Off, baked surfaces (walls, floors, "
                               + "furniture) read it through a narrow four-tap blur one coarse texel wide and the rest through a "
                               + "single read, which draws hard, ragged steps, and a pixel's third and fourth lamps leave it out, so it can "
                               + "end along a line. Costs a few more shadow-map reads where a moving shadow falls.");
        // #487c: read by AlloyRenderer.FillPassBlock into uMoverLift, which the mover debt (cx_moverdebt) and the forward walk's
        // hot pair and tap (cx_lightfrag) take off what a moving caster owes a lamp; the deferred record carries the result
        DynFloor = G.Slider("dynfloor", "Creature shadow floor", 0f, 1f, 0.05f, 0.5f, tier: Tier.ChatOnly,
                            help: "How much of a lamp's light still reaches the shadow a creature or a moving object casts from it "
                                + "on baked surfaces (floors, walls, furniture), so the surface shows through instead of going black. "
                                + "Never darker than shadow.floor, which keeps the still shadows of walls and furniture. "
                                + "0 or a value at or below shadow.floor draws them as before.");
        // #487: read by CasterPass.DynLogFrame at the end of each cube pass
        DynLog = G.Toggle("dynlog", "Log what casts strong lamp shadows", true, Tier.ChatOnly,
                          help: "When the creatures and moving objects that take about half or more of a placed lamp's baked light "
                              + "off a surface change, one line in cx.log names them, with every other caster of that lamp that takes "
                              + "a quarter or more: each object with its model, where it stands and how much it darkens, and its "
                              + "parts by texture and by how they cast (drawn, hidden by the camera's fade or keyhole, faded by the "
                              + "game, or a shadow-only mesh). At most one line a lamp every 10 seconds. No pixel changes. Off logs "
                              + "nothing.");
        FlipCollect = G.Toggle("flipcollect", "flipcollect", false, Tier.ChatOnly).AllowServer();
        Trace = G.Toggle("trace", "trace", false, Tier.ChatOnly);
        // the thresholds are not in any bake's key, so a change has to invalidate the held static maps --
        // otherwise the A/B measures the detail the maps were already baked at
        Detail = G.Toggle("detail", "detail", true, Tier.ChatOnly, changed: CasterPass.ShadowInvalidate).AllowServer();
        Movers = G.Button("movers", "movers", CasterPass.DumpMoversNext, Tier.ChatOnly);
    }
}
