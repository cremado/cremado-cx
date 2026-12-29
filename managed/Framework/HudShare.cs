using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CX.Framework;

/// <summary>A little of what the game shows, for a HUD program on the same computer to read: whether the game's HUD is up, which way
/// the camera looks, and where CX draws its compass. A HUD over the picture had to find all that in the picture. 64 bytes of shared memory under a name of
/// this Windows session (<see cref="Name"/>), written once a frame while <c>quickbar.compassshare</c> is on; nothing is ever read
/// back from it, and nothing leaves the computer. The block goes with the game that made it, so after a restart a reader opens the name
/// again: what it holds open still bears the old game's <see cref="Block.Pid"/>. Elsewhere than Windows it stays off.</summary>
internal static unsafe class HudShare
{
    internal const string Name = @"Local\cx-hud";
    /// <summary>"CXHD", and the version of <see cref="Block"/>'s layout, which a reader checks.</summary>
    internal const uint Magic = 0x44485843, Version = 1;  // not-an-offset: four letters
    internal const uint FlagUp = 1, FlagCompass = 2;

    /// <summary>The bytes as a reader finds them. <see cref="Seq"/> is odd while they change: read it, the rest, and it again.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct Block
    {
        [FieldOffset(0)] public uint Magic;
        [FieldOffset(4)] public uint Version;
        [FieldOffset(8)] public uint Pid;
        [FieldOffset(12)] public int Seq;
        /// <summary>Milliseconds since Windows started (<c>GetTickCount64</c>) at the last write.</summary>
        [FieldOffset(16)] public long At;
        /// <summary>Degrees clockwise from north, 0 up to 360.</summary>
        [FieldOffset(24)] public float Heading;
        /// <summary>1 the game's HUD is up, 2 CX's compass is.</summary>
        [FieldOffset(28)] public uint Flags;
        /// <summary>CX's compass, px from the picture's top left; the far edges are the first px outside it.</summary>
        [FieldOffset(32)] public int X0;
        [FieldOffset(36)] public int Y0;
        [FieldOffset(40)] public int X1;
        [FieldOffset(44)] public int Y1;
    }

    private const uint PageReadWrite = 4, MapWrite = 2;   // PAGE_READWRITE, FILE_MAP_WRITE
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(IntPtr file, IntPtr security, uint protect, uint sizeHigh, uint sizeLow, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, nuint size);

    private sealed class ShareState { public IntPtr View; public bool Wanted, Refused; }
    private static readonly ShareState _s = new();

    /// <summary>Someone may be reading: the setting is on and the memory is there.</summary>
    public static bool On => _s.Wanted && _s.View != IntPtr.Zero;

    /// <summary>The setting. The memory is made once and kept: a reader may have it open.</summary>
    public static void Set(bool on, ExtenderLog? log)
    {
        if (!on && On) Down();
        _s.Wanted = on;
        if (!on || _s.View != IntPtr.Zero || _s.Refused || !OperatingSystem.IsWindows()) return;
        IntPtr map = CreateFileMappingW(-1, IntPtr.Zero, PageReadWrite, 0, (uint)sizeof(Block), Name);
        IntPtr view = map == IntPtr.Zero ? IntPtr.Zero : MapViewOfFile(map, MapWrite, 0, 0, (nuint)sizeof(Block));
        if (view == IntPtr.Zero)
        {
            _s.Refused = true;
            log?.Always($"HudShare: Windows gave no shared memory (error {Marshal.GetLastWin32Error()}); a HUD outside the game cannot read the heading");
            return;
        }
        _s.View = view;
        log?.Always($"HudShare: a HUD may read the camera's heading from {Name}");
    }

    public static void Write(bool up, float heading, bool compass, float x0, float y0, float x1, float y1)
    {
        if (!On) return;
        Put((Block*)_s.View, (up ? FlagUp : 0) | (compass ? FlagCompass : 0), heading, compass ? Rect(x0, y0, x1, y1) : default,
            Environment.TickCount64, (uint)Environment.ProcessId);
    }

    /// <summary>The game's HUD went down: said once, the heading left as it was. What another client has written since is not this one's to take
    /// down.</summary>
    public static void Down()
    {
        if (!On || ((Block*)_s.View)->Flags == 0 || ((Block*)_s.View)->Pid != (uint)Environment.ProcessId) return;
        Put((Block*)_s.View, 0, ((Block*)_s.View)->Heading, default, Environment.TickCount64, (uint)Environment.ProcessId);
    }

    private static (int X0, int Y0, int X1, int Y1) Rect(float x0, float y0, float x1, float y1)
        => ((int)MathF.Round(x0), (int)MathF.Round(y0), (int)MathF.Round(x1), (int)MathF.Round(y1));

    /// <summary>One whole reading into <paramref name="b"/>, between two steps of its count.</summary>
    internal static void Put(Block* b, uint flags, float heading, (int X0, int Y0, int X1, int Y1) at, long now, uint pid)
    {
        if ((Interlocked.Increment(ref b->Seq) & 1) == 0) Interlocked.Increment(ref b->Seq);   // left odd by a game that died in the middle
        b->Magic = Magic; b->Version = Version; b->Pid = pid;
        b->At = now; b->Heading = heading; b->Flags = flags;
        (b->X0, b->Y0, b->X1, b->Y1) = at;
        Interlocked.Increment(ref b->Seq);
    }
}
