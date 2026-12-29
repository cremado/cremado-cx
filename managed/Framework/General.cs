using System;

namespace CX.Framework;

/// <summary>
/// The General category: the <c>general</c> group (command gate, boot forensics) and the
/// <c>about</c> group (what this build is, the releases link, the row that copies the knob surface for a bug
/// report). Declared on first touch -- <see cref="HookService"/>'s constructor reads <see cref="HookDebug"/> right
/// after <see cref="Settings.Load"/> -- so it is the first group in the walk.
/// </summary>
public static partial class General
{
    public static readonly KnobGroup G;
    /// <summary>Off by default: every CX command but <c>/settings</c> then goes to the server as chat.</summary>
    public static readonly Knob<bool> Commands;
    public static readonly Knob<bool> HookDebug;
    public static readonly Knob<int> Pin;
    /// <summary>Debug: log the frame-time percentiles, and what model views cost in CPU and GPU, every few seconds.</summary>
    public static readonly Knob<bool> FrameTimes;
    /// <summary>Seconds after the first present at which this run halves the window's width; twice that is where it
    /// puts the width back, and 0 = off. A DEBUG trigger for the engine's own re-layout path
    /// (<c>SDL_SetWindowSize</c> -&gt; <c>SDL_WINDOWEVENT_SIZE_CHANGED</c> -&gt; <c>CGuiMan::SetGuiSize</c>), because
    /// the live harness runs in a headless compositor with no window edge to drag.</summary>
    public static readonly Knob<int> ResizeAt;
    /// <summary>Debug: log the player's position and the step guard's refusal count once a second, the lines the
    /// live step-guard examples read.</summary>
    public static readonly Knob<bool> StepLog;
    /// <summary>On by default: a collection <see cref="MemorySettle"/> asks for in play runs beside the game, a background
    /// gen2, and compaction waits for the game to be held. Off, v0.19.0's own two tiers: that collection first, and past its
    /// ceiling a blocking, compacting one, which stops the game about a quarter of a second.</summary>
    public static readonly Knob<bool> BgGc;
    /// <summary>Off by default: on, <see cref="MainThreadCores"/> holds the main thread on the cores Windows ranks fastest.</summary>
    public static readonly Knob<bool> FastCores;
    /// <summary>0 (off) by default: N holds every present to an even 1/N s through <see cref="FramePacer"/>.</summary>
    public static readonly Knob<int> FpsCap;
    /// <summary>On by default: CX runs render-group knob sets and reads from <c>cx_cmd.txt</c> beside cx.cfg (<c>CommandFileService</c>).
    /// Off leaves the file alone; what it finds there when it comes back on is set aside unrun.</summary>
    public static readonly Knob<bool> CmdFile;
    /// <summary>On by default: the period line also names every frame past 16.7 ms, with its zones, events and flags, and the
    /// slow engine loads (<see cref="FrameZones.SpikeLine"/>). Diagnostics only.</summary>
    public static readonly Knob<bool> SpikeLedger;
    /// <summary>On by default: <see cref="MemorySettle"/> holds the collection after a load for a quiet moment (focus lost,
    /// a loading screen, a menu); its growth bound still collects in play.</summary>
    public static readonly Knob<bool> SettleQuiet;

    public static readonly KnobGroup About;

    static General()
    {
        G = KnobGroup.Declare("general", "General", "General", order: 100, title: "General",
            header: "Core CX behavior. Every major feature can be toggled independently in its own section.");
        Commands = G.Toggle("commands", "Enable chat commands", false,
            help: "Lets you use /grass, /shadow, and other CX commands in chat. Off sends them to the server instead, "
                + "in case your server uses the same names. /settings always works.");
        HookDebug = G.Toggle("hookdebug", "hookdebug", false, Tier.ChatOnly, Effect.Restart);
        FrameTimes = G.Toggle("frametimes", "frametimes", false, Tier.ChatOnly,
            help: "Debug: every few seconds, log p50, p95, p99 and max of the frame time and of the CPU model views took, and the GPU time of the GUI replay.");
        Pin = G.Slider("pin", "pin", -1, 1023, 1, -1, tier: Tier.ChatOnly, effect: Effect.Restart);
        ResizeAt = G.Slider("resizeat", "resizeat", 0, 600, 1, 0, unit: "s",
            tier: Tier.ChatOnly, effect: Effect.Restart,
            help: "Debug: halve the window's width this many seconds in, and restore it at twice that, through "
                + "SDL and the engine's own panel re-layout. 0 = off.");
        StepLog = G.Toggle("steplog", "steplog", false, Tier.ChatOnly,
            help: "Debug: log the step guard's refusals and the player's position once a second.");
        BgGc = G.Toggle("bggc", "bggc", true, Tier.ChatOnly,
            help: "Collect a load's garbage beside the game instead of stopping it. Where the game is held anyway (the lighting "
                + "bake's loading screen, or no module loaded) the memory is also compacted; a collection beside the game "
                + "leaves that compaction for the next such hold, and only a PC short of memory stops the game in play. Off, "
                + "CX's stock rule: the garbage of a load is collected beside the game first, and past 768 MiB all the same by "
                + "stopping it for about a quarter of a second.");
        FastCores = G.Toggle("fastcores", "fastcores", false, Tier.ChatOnly,
            help: "Hold the game's main thread on the cores Windows ranks fastest. Meant for hybrid Intel processors, where "
                + "those are the favoured performance cores; leave it off on AMD. Off, Windows may run it on any core. "
                + "Takes effect at the next frame.");
        FpsCap = G.Slider("fpscap", "fpscap", 0, 1000, 1, 0, unit: "fps", tier: Tier.ChatOnly,
            help: "CX's own frame cap: after each frame the game waits for the next point of an even 1/N s grid, a "
                + "high-resolution timer then a short spin. A slow frame starts a new grid, so the next one is never rushed "
                + "to catch up. 0 = off. Turn the game's own frame limiter off or set it above this, or the two fight. Load "
                + "screens run free. Takes effect at the next frame.");
        CmdFile = G.Toggle("cmdfile", "Commands from a file", true, Tier.ChatOnly,
            help: "Runs CX render settings from cx_cmd.txt beside cx.cfg, one per line as typed in chat (/shadow floor 0.4), "
                + "with an optional id first. Only number and on/off settings in the render groups (alloy, shadow, light, "
                + "post, anim, emitsim, fog) are set or read, plus two diagnostics that only write to cx.log and change no pixel "
                + "(/alloy consts, /shadow movers); every other group, text setting, button and reset is refused, and so are "
                + "settings that act only at the next launch, settings that move others with them, render scale above 1, and the "
                + "few that reach past the picture (the darkness test, the footstep sounds and the leg recorder with the switches "
                + "that turn them on, the click log, anything that re-sends CX's capabilities). Nothing goes to chat or the server. "
                + "Write cx_cmd.tmp, then rename it to cx_cmd.txt, and end every line with a line break; the file "
                + "is taken once nobody holds it, so a line never runs twice. A file there at launch or written while this is "
                + "off is set aside as cx_cmd.stale, unrun. Results go to cx_cmd.out and cx.log. Needs Enable chat commands on.");
        SpikeLedger = G.Toggle("spikeledger", "spikeledger", true, Tier.ChatOnly,
            help: "Diagnostics: every ten seconds cx.log also names each frame that took longer than 16.7 ms, with where its time "
                + "went, what it carried (a window focus change, a collection, a slow engine load) and the slow loads by name. "
                + "Changes no pixel. Off keeps nothing.");
        SettleQuiet = G.Toggle("settlequiet", "settlequiet", true, Tier.ChatOnly,
            help: "Holds the collection that follows a load for a quiet moment: the game window loses the focus, a loading "
                + "screen is up, or the game is at a menu. A load that piles up more garbage than the usual bound is still "
                + "collected at once, in play. Off, a background collection runs as soon as the load goes quiet, and a "
                + "blocking one (bggc off) still waits for the lighting bake's loading screen or for no module to be loaded. "
                + "Changes no pixel.");
        CommandRegistry.Global.Gate = () => Commands.V;

        About = KnobGroup.Declare("about", "General", "About", order: 110, title: "About",
            header: "Version details, update notifications, and bug-reporting tools.");
        About.Status = Product.About;
        About.PanelStatus = Product.About;
        About.Link("releases", "Releases", Product.Url);
        About.Button("copy", "Copy my settings for a bug report", CopySurface,
            help: "Copies your current CX settings and startup info to the clipboard so you can paste them into a bug report.");
        About.Button("savelog", "Save my log for a bug report", LogReport.Press,
            help: "Saves a frozen cx-report.log snapshot next to cx.log and copies its path. Attach cx-report.log instead of "
                + "cx.log so uploads don't fail while the game is running.");
        About.Button("savebundle", "Save bug report (.zip)", LogReport.PressBundle,
            help: "Saves a single cx-bugreport.zip next to cx.log containing cx-report.log, your settings + GPU/driver info, "
                + "and the latest framedump (if any), and copies its path.");

        CommandRegistry.Global.Register("/settings", "open the CX settings panel", OpenSettings, exempt: true);
    }

    /// <summary>The door: registered here, exempt, before any service, so it always dispatches.</summary>
    private static string? OpenSettings(string args) { CX.Ui.KnobPanelService.Open(); return null; }

    /// <summary>The About row that makes a bug report one paste: the <c>/knobs</c> surface on the clipboard. The
    /// refusal is loud -- a clipboard that said no must not look like a copy.</summary>
    private static void CopySurface()
    {
        if (!CX.Ui.SelectableText.Copy(KnobSurface.Report())) KnobGroup.Log?.Info("About: the clipboard refused the copy");
    }
}
