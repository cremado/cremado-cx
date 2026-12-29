using System;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;
using CX.Graphics;
using CX.Graphics.Rhi;

namespace CX.Alloy;

/// <summary>Alloy owns the screen's clears and its present once the window is known: Vulkan presents every frame and
/// GL's swap never runs. The engine's screen clears are swallowed at <c>RenderInterface::Clear</c> when they
/// target the default framebuffer; the present is <c>SDL_GL_SwapWindow</c> or Vulkan's, then <c>ResetRenderStates</c>.</summary>
internal static unsafe class ScreenOwner
{
    private static ExtenderLog? _log;
    private static RiClearFn _origClear;
    private static RiSetClearColorFn _origClearColor;
    private static SdlGlSwapWindowFn _swap;
    private static SdlGlGetSwapIntervalFn _interval;
    private static RiResetRenderStatesFn _reset;
    private static uint* _defaultFbo;
    /// <summary><c>GLRender::BindFramebuffer</c>'s two binding caches, resolved at install; null where one did not.</summary>
    private sealed unsafe class FboCacheState { public uint* Draw, Read; }

    private static readonly FboCacheState _cache = new();

    /// <summary>An engine draw that owns the whole screen is running (a movie frame handed back to the engine's quad):
    /// its clears are its own, and so is its draw -- <see cref="RspShim"/> lets that one through.</summary>
    internal static bool EngineFrame
    {
        get => RustHost.P19RendererScreenEngineFrame();
        set => RustHost.P19RendererScreenSetEngineFrame(value);
    }

    /// <summary>The engine's last <c>glClearColor</c>: the fog colour in an area, black at the menus.</summary>
    internal static readonly float[] ClearRgba = { 0f, 0f, 0f, 1f };

    internal static void Install(ExtenderLog log, HookService hooks)
    {
        _log = log;
        _swap = EngineFn.SdlGlSwapWindow;
        _interval = EngineFn.SdlGlGetSwapInterval;
        _reset = EngineFn.RiResetRenderStates;
        _defaultFbo = (uint*)Native.Sym(SymbolMap.GlDefaultFramebuffer);
        _cache.Draw = (uint*)Native.Sym(SymbolMap.GlDrawFramebufferBound);
        _cache.Read = (uint*)Native.Sym(SymbolMap.GlReadFramebufferBound);
        if (_swap == null || _reset == null || _defaultFbo == null || _cache.Draw == null)
        {
            RustHost.P19RendererScreenSetArmed(false);
            log.Always("ScreenOwner: SDL_GL_SwapWindow, ResetRenderStates or the framebuffer caches did not resolve -- "
                     + "the engine keeps its clears and its present (CX-101 not armed)");
            return;
        }
        _origClearColor = hooks.InstallRiSetClearColor(&OnSetClearColor);
        _origClear = hooks.InstallRiClear(&OnClear);
        RustHost.P19RendererScreenSetArmed(_origClear != null && _swap != null);
        if (_origClear == null || _origClearColor == null)
            log.Always("ScreenOwner: RenderInterface::Clear/SetClearColor did not hook -- the engine keeps its clears");
        // Bracket Alloy's frame recording at PrePresent head and pace the next frame at PostPresent tail, right before SDL_PollEvent.
        FrameRegistry.Global.Register(FramePhase.PrePresent, -1, OnBeginRenderSubmit, "ScreenOwner.latencyBegin", log);
        FrameRegistry.Global.Register(FramePhase.PostPresent, 1000, OnLowLatencySleep, "ScreenOwner.latencySleep", log);
    }

    /// <summary>What the present remembers: the last state of <see cref="Renderer.LowLatencyLive"/> said in cx.log (1 on, 0 off,
    /// 2 the knob is on but CX's own frame cap holds the driver's pacing off; -1 before the first frame), and the upload staging
    /// blocks the last present left.</summary>
    private sealed class PresentState { public int LatencySaid = -1, Staging; }

    private static readonly PresentState _shown = new();

    /// <summary>Whether the driver's low-latency pacing runs this frame (<see cref="Renderer.LowLatencyLive"/>); a change
    /// into or out of the frame cap's hold is said once.</summary>
    private static bool LowLatencyNow()
    {
        bool knob = Renderer.LowLatency.V;
        int cap = General.FpsCap.V;
        bool live = Renderer.LowLatencyWanted(knob, cap);
        int state = live ? 1 : knob ? 2 : 0;
        if (state != _shown.LatencySaid)
        {
            if (state == 2)
                _log?.Info($"ScreenOwner: low-latency pacing stands aside while general.fpscap is {cap}: CX's own frame cap paces the frames");
            else if (_shown.LatencySaid == 2)
                _log?.Info(live ? "ScreenOwner: low-latency pacing runs again (general.fpscap off)" : "ScreenOwner: low-latency pacing off (alloy.lowlatency off)");
            _shown.LatencySaid = state;
        }
        return live;
    }

    /// <summary>The spike ledger's staging flags (<c>general.spikeledger</c>), after the present, whose submit frees blocks: the
    /// backend makes and frees them, so a count other than the last present's is this frame's doing.</summary>
    private static void NoteStaging(VkBackend vk)
    {
        if (!General.SpikeLedger.V) return;
        int blocks = vk.Staging.Blocks;
        if (blocks != _shown.Staging) FrameZones.Flag(blocks > _shown.Staging ? FrameZones.Spike.StagingMade : FrameZones.Spike.StagingFreed);
        _shown.Staging = blocks;
    }

    private static void OnBeginRenderSubmit()
    {
        if (Owned && AlloyDevice.VulkanMade is VkBackend vk) vk.BeginRenderSubmit(LowLatencyNow());
    }

    private static void OnLowLatencySleep()
    {
        if (Owned && AlloyDevice.VulkanMade is VkBackend vk)
        {
            long t0 = FrameZones.Now;
            vk.LowLatencySleep(LowLatencyNow());
            FrameZones.Add(FrameZones.Zone.Pace, t0);
        }
    }

    /// <summary>Did <see cref="Install"/> hook the clear/swap entry points so Vulkan can take the present?</summary>
    internal static bool Armed => RustHost.P19RendererScreenIsArmed();

    /// <summary>Is the screen Alloy's this frame? Whenever Alloy draws and the window is known: nothing the engine
    /// draws in GL reaches the screen.</summary>
    internal static bool Owned => RustHost.P19RendererScreenIsOwned(Renderer.On, FramePump.Available);

    [UnmanagedCallersOnly]
    private static void OnClear(uint mask)
    {
        if (_cache.Draw != null && _defaultFbo != null
            && RustHost.P19RendererScreenOnClear(Renderer.On, FramePump.Available, *_cache.Draw, *_defaultFbo) == RustHost.P19ClearActSwallow)
            return;
        if (_origClear != null) _origClear(mask);
    }

    [UnmanagedCallersOnly]
    private static void OnSetClearColor(float r, float g, float b, float a)
    {
        RustHost.P19RendererScreenSetClearColor(r, g, b, a, ClearRgba);
        if (_origClearColor != null) _origClearColor(r, g, b, a);
    }

    /// <summary>The present, at the engine's own swap point -- where the GUI hand-back and every engine draw
    /// landed. False = not Alloy's to present; the caller runs the engine's <c>GLRender::SwapBuffers</c>.</summary>
    internal static bool Present(IntPtr window)
    {
        return Owned && PresentVulkan();
    }

    /// <summary>Vulkan's present of the screen, then the engine's state reset the swap was wrapped in. A refusal
    /// fails Alloy loudly and nothing is presented: GL's swap would show a back buffer nothing on Vulkan drew.</summary>
    private static bool PresentVulkan()
    {
        // the frames before the first flush sizes the screen: nothing to show yet, and nothing GL drew may stand in
        if (_log != null && AlloyDevice.Vulkan(_log) is VkBackend v && !v.HasScreen)
        {
            if (RustHost.P19RendererScreenNotePresent(1))
                _log.Info("ScreenOwner: a frame came before Vulkan's screen was sized -- nothing is presented until it is");
            if (_reset != null) _reset();
            return true;
        }
        if (_log == null || AlloyDevice.Vulkan(_log) is not VkBackend vk || !vk.Present(_interval != null ? _interval() : 1, _log, LowLatencyNow()))
        {
            AlloyGate.Fail("Vulkan could not present the frame to the window (logged above) -- the window keeps its last frame");
            RustHost.P19RendererScreenNotePresent(2);
            if (_reset != null) _reset();
            return true;
        }
        NoteStaging(vk);
        if (_reset != null) _reset();
        if (RustHost.P19RendererScreenNotePresent(0))
        {
            _log.Info("ScreenOwner: LIVE -- Vulkan presents the frame and Alloy swallows the screen clears; the engine's "
                    + "GLRender::SwapBuffers, its default-framebuffer clears and the GL swap no longer run");
        }
        return true;
    }

    /// <summary>Vulkan presents the screen now, outside the frame's own present: a notice put up ahead of a blocking
    /// compile. False (logged by the device) when it could not.</summary>
    internal static bool PresentVulkanNow()
        => _log != null && AlloyDevice.Vulkan(_log) is VkBackend vk && vk.HasScreen && vk.Present(_interval != null ? _interval() : 1, _log, LowLatencyNow());

    internal static string Stats()
    {
        if (_origClear == null) return "screen: engine (not armed)";
        RustRendererScreenStatsOut s = RustHost.P19RendererScreenStats();
        // The clear colour is on the line because it IS the void: every pixel the world does not cover ends up
        // this colour, and nothing else in a session reports it.
        return $"screen: {(Owned ? "Alloy" : "engine")} -- {s.Presents} Vulkan presents"
             + (s.Refused == 0 ? "" : $" ({s.Refused} REFUSED, nothing shown)")
             + (s.Blank == 0 ? "" : $" ({s.Blank} before the screen, nothing shown)")
             + $", {s.Swallowed} engine clears swallowed, "
             + $"{s.Passed} passed, clear=({s.ClearR:F3},{s.ClearG:F3},{s.ClearB:F3})"
             + (AlloyDevice.VulkanMade is VkBackend vk ? $", low-latency={vk.LowLatencyStatus}{FrameGen.Stats(vk)}" : "");
    }
}
