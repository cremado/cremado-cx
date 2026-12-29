using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CX.Framework;

namespace CX.Services.Perf;

/// <summary>Engine main-loop &amp; resource-demand timing zones thin wrapper backed by <c>cx_host::services::engine_zones</c>.</summary>
public sealed unsafe class EngineZonesService : IExtenderService
{
    public void Initialize(ExtenderLog log, HookService hooks)
    {
        // P57 (DESIGN_hitch D0): a demand past SlowDemandMs into the spike ledger's ring, by restype and resref
        RustHost.EngineZonesSetSlowDemand((nuint)(delegate* unmanaged[Cdecl]<ushort, byte*, long, void>)&OnSlowDemand,
                                          FrameZones.SlowDemandMs);
        RustHost.EngineZonesInit(hooks, Alloy.Renderer.EngineZones.Boot);
    }

    /// <summary>A slow outermost demand from the Rust hook: its 16-byte resref is copied into the ledger's own ring, so
    /// nothing allocates here.</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSlowDemand(ushort type, byte* resref16, long ticks)
        => FrameZones.SlowDemand(type, resref16 == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(resref16, 16), ticks);

    /// <summary>Outermost demands since boot: ticks in all, in models, in other restypes, and calls.</summary>
    public static long DemandTicks => RustHost.EngineZonesDemandTicks;
    public static long DemandMdlTicks => RustHost.EngineZonesDemandMdlTicks;
    public static long DemandOtherTicks => RustHost.EngineZonesDemandOtherTicks;
    public static long DemandCalls => RustHost.EngineZonesDemandCalls;

    /// <summary>Ticks in texture demands at any depth, decode included, never reset.</summary>
    public static long DemandTexTicks => RustHost.EngineZonesDemandTexTicks;

    /// <summary>True while the game thread is inside <c>CExoResMan::Demand</c> or <c>NetProcessReceivedFrames</c>.</summary>
    public static bool ForegroundIoActive => RustHost.EngineZonesForegroundIoActive;
}
