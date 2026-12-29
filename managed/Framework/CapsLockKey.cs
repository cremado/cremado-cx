using System;
using System.Runtime.InteropServices;

namespace CX.Framework;

/// <summary>CapsLock pressed and released once, as a keyboard would: how capitals go back to what they were after the key
/// served as a modifier, which switched them at its press. Windows; elsewhere <see cref="CanTap"/> says no and the key
/// keeps switching capitals.</summary>
internal static unsafe class CapsLockKey
{
    /// <summary>Win32's <c>INPUT</c> holding a <c>KEYBDINPUT</c>, in its 64-bit layout.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct KeyInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
    }

    private const uint TypeKeyboard = 1, FlagKeyUp = 2;   // INPUT_KEYBOARD, KEYEVENTF_KEYUP
    private const ushort VkCapital = 0x14, ScanCapital = 0x3a;   // not-an-offset: VK_CAPITAL and its scan code
    private const uint QueuedKeys = 1;                           // QS_KEY

    [DllImport("user32")] private static extern uint SendInput(uint count, KeyInput* inputs, int size);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32")] private static extern short GetKeyState(int vk);
    [DllImport("user32")] private static extern uint GetQueueStatus(uint flags);

    public static bool CanTap => OperatingSystem.IsWindows();

    /// <summary>The key itself is held, whichever window has the keyboard.</summary>
    public static bool Down => CanTap && GetAsyncKeyState(VkCapital) < 0;

    /// <summary>Capitals are on, as of the last key event the calling thread's window has handled.</summary>
    public static bool On => CanTap && (GetKeyState(VkCapital) & 1) != 0;

    /// <summary>Key events wait for the calling thread's window.</summary>
    public static bool Waiting => CanTap && GetQueueStatus(QueuedKeys) >> 16 != 0;

    /// <summary>False when Windows took fewer than both events (another program holds the input).</summary>
    public static bool Tap()
    {
        if (!CanTap) return false;
        KeyInput* keys = stackalloc KeyInput[2];
        Events(new Span<KeyInput>(keys, 2));
        return SendInput(2, keys, sizeof(KeyInput)) == 2;
    }

    /// <summary>The key's two events, down and up.</summary>
    internal static void Events(Span<KeyInput> keys)
    {
        keys[0] = new KeyInput { Type = TypeKeyboard, Vk = VkCapital, Scan = ScanCapital };
        keys[1] = keys[0] with { Flags = FlagKeyUp };
    }
}
