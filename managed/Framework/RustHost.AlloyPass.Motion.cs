using System.Numerics;
using System.Runtime.InteropServices;
using CX.Alloy;

namespace CX.Framework;

/// <summary>One frame's velocity inputs, matching <c>cx_alloy::motion::MotionFrame</c> (184 bytes; checked against
/// <c>cxrs_alloy_motion_abi_size</c> by <c>MotionVectors.SelfCheck</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RustAlloyMotionFrame
{
    public ulong Epoch;
    public int Seq;
    public uint Depth;
    public int W, H, Clock;
    /// <summary><see cref="SkyOnDome"/> 1: a sky pixel moves with <see cref="Dome"/> around the player, not with the far plane.</summary>
    public byte LastTry, SkyOnDome;
    private byte _p0, _p1;
    public Vector2 Jitter;
    public Matrix4x4 Vp, VpClean;
    /// <summary>The sky dome this frame parked: its centre and radius; radius 0 for none.</summary>
    public Vector4 Dome;
}

/// <summary>What a velocity record answers, matching <c>cx_alloy::motion::MotionOut</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RustAlloyMotionOut
{
    public byte Status, Need, Cleared;
    private byte _p0;
    public int Bytes, Binds;
    public uint Vel;
    public int FieldClock;
    public Matrix4x4 Prev;
    /// <summary>The block the camera stage drew by; zeros when <see cref="Cleared"/>.</summary>
    public MotionCamBlock Cam;
}

/// <summary>The velocity pass's exports (<c>rust/cx_ffi/src/alloy/pass_motion.rs</c>).</summary>
public static unsafe partial class RustHost
{
    /// <summary><c>cx_alloy::PASS_MOTION</c>.</summary>
    internal const byte PassMotion = 2;

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern byte cxrs_alloy_motion_record(nint dev, RustAlloyMotionFrame* frame, RustAlloyMotionOut* output);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition]
    internal static extern void cxrs_alloy_motion_roll(ulong epoch);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition]
    internal static extern void cxrs_alloy_motion_revoke();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition]
    internal static extern byte cxrs_alloy_motion_failed();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint cxrs_alloy_motion_stats(int frames, byte* buf, nuint cap);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl), SuppressGCTransition]
    internal static extern nuint cxrs_alloy_motion_abi_size(byte which);
}
