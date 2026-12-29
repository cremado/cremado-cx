using System;
using System.Text;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Which ring slot a button's ring goes to, 1 (the left) or 2 (the right), kept for each character in <c>cx.cfg</c>
/// (<c>quickbar.finger.*</c>). A choice is made for a ring and not for a button: it is stored with the ring's
/// <see cref="ItemMark"/> and says nothing of whatever else the button comes to hold.</summary>
internal static class RingChoice
{
    private sealed class RingChoiceState
    {
        public string Who = "";
        public readonly byte[] Slot = new byte[QuickbarNative.AllButtons];
        public readonly ItemMark[] Ring = new ItemMark[QuickbarNative.AllButtons];
        /// <summary>The item last compared with <see cref="Ring"/> on each button, and whether it was that ring: asked every frame.</summary>
        public readonly uint[] Asked = new uint[QuickbarNative.AllButtons];
        public readonly bool[] Same = new bool[QuickbarNative.AllButtons];
    }

    private static readonly RingChoiceState _s = new();

    /// <summary>Take up the choices of <paramref name="who"/>; "" for nobody. Cheap when they are already taken up.</summary>
    public static void Load(string who)
    {
        if (who == _s.Who) return;
        _s.Who = who;
        for (int b = 0; b < QuickbarNative.AllButtons; b++)
        {
            _s.Slot[b] = who.Length == 0 ? (byte)0 : Read(QuickbarKnobs.Fingers.Get(Key(b)), out _s.Ring[b]);
            _s.Asked[b] = 0;
        }
    }

    private static string Key(int b) => $"{QuickbarKnobs.Fingers.Prefix}.{_s.Who}.b{b + 1}";

    /// <summary>The slot chosen for item <paramref name="oid"/> on button <paramref name="b"/>: 1, 2, or 0 when none was. Allocates only
    /// when the button's item changed.</summary>
    public static int Of(int b, uint oid)
    {
        if (_s.Slot[b] == 0) return 0;
        if (_s.Asked[b] != oid)
        {
            ItemMark have = ItemMark.Of(oid);
            if (have.IsNone) return 0;   // not known yet: ask again
            (_s.Asked[b], _s.Same[b]) = (oid, _s.Ring[b].Is(have));
        }
        return _s.Same[b] ? _s.Slot[b] : 0;
    }

    /// <summary>Button <paramref name="b"/> puts <paramref name="ring"/> on slot <paramref name="slot"/> from now on; 0 forgets.</summary>
    public static void Set(int b, int slot, in ItemMark ring)
    {
        (_s.Slot[b], _s.Ring[b], _s.Asked[b]) = (ring.IsNone ? (byte)0 : (byte)slot, ring, 0);
        Store(b);
    }

    public static void Clear(int b) { if (_s.Slot[b] != 0) Set(b, 0, default); }

    /// <summary>Two buttons changed places, and their choices with them.</summary>
    public static void Swap(int a, int b)
    {
        if (_s.Slot[a] == 0 && _s.Slot[b] == 0) return;
        (_s.Slot[a], _s.Slot[b]) = (_s.Slot[b], _s.Slot[a]);
        (_s.Ring[a], _s.Ring[b]) = (_s.Ring[b], _s.Ring[a]);
        _s.Asked[a] = _s.Asked[b] = 0;
        Store(a); Store(b);
    }

    private static void Store(int b)
    {
        if (_s.Who.Length > 0) QuickbarKnobs.Fingers.Set(Key(b), _s.Slot[b] == 0 ? null : Write(_s.Slot[b], _s.Ring[b]));
    }

    /// <summary>The line <see cref="Read"/> reads back: <c>f=</c> the slot, then the ring's mark.</summary>
    internal static string Write(int slot, in ItemMark ring)
    {
        StringBuilder to = new StringBuilder("f=").Append(slot);
        ring.Write(to, second: false);
        return to.ToString();
    }

    /// <summary>The slot a line keeps and its ring; 0 for a line that names no slot or no ring.</summary>
    internal static byte Read(string? line, out ItemMark ring)
    {
        ring = default;
        byte slot = 0;
        foreach (string pair in (line ?? "").Split(';'))
        {
            if (pair.Length < 2 || pair[1] != '=') continue;
            if (pair[0] == 'f') slot = pair[2..] switch { "1" => 1, "2" => 2, _ => 0 };
            else ring = ring.With(pair[0], pair[2..]);
        }
        return ring.IsNone ? (byte)0 : slot;
    }
}
