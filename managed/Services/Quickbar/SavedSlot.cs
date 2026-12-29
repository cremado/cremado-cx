using System;
using System.Globalization;
using System.Text;

namespace CX.Services.Quickbar;

/// <summary>One button of the CapsLock set as <c>cx.cfg</c> keeps it: its type and the arguments its engine setter takes, an
/// item by its <see cref="ItemMark"/> rather than an object id, a macro by its two strings. The default is an empty button.</summary>
internal readonly record struct SavedSlot(byte Type, int Param = 0, long Spell = 0, ItemMark Item = default, ItemMark Item2 = default,
                                          string? Label = null, string? Command = null)
{
    /// <summary>The types that mean the same after a new login. Not an associate's command (its target is an object id), a
    /// cancel-polymorph the server gives, nor the DM's.</summary>
    public static bool Keeps(byte type) => type is QuickbarNative.TypeItem or QuickbarNative.TypeSpell or 3 or 4 or 6 or 7 or 8 or 0xa
        or QuickbarNative.TypeCommandLine or 0x25 or 0x26 or 0x28 or 0x29 or 0x2a or QuickbarNative.TypeSla;   // not-an-offset: CGuiQuickButton type enum

    /// <summary>The line <see cref="Read"/> reads back: <c>key=value</c> pairs, texts percent-escaped; "" for an empty button.</summary>
    public string Write()
    {
        if (Type == 0) return "";
        CultureInfo inv = CultureInfo.InvariantCulture;
        var to = new StringBuilder("t=").Append(Type.ToString("x", inv));
        if (Param != 0) to.Append(";p=").Append(((uint)Param).ToString("x", inv));
        if (Spell != 0) to.Append(";s=").Append(((ulong)Spell).ToString("x", inv));
        Item.Write(to, second: false);
        Item2.Write(to, second: true);
        if (!string.IsNullOrEmpty(Label)) to.Append(";l=").Append(Uri.EscapeDataString(Label));
        if (!string.IsNullOrEmpty(Command)) to.Append(";c=").Append(Uri.EscapeDataString(Command));
        return to.ToString();
    }

    /// <summary>The button a line keeps; an empty one for a line that names no type this build keeps, or an item with no name.</summary>
    public static SavedSlot Read(string? line)
    {
        var s = new SavedSlot(0);
        if (string.IsNullOrEmpty(line)) return s;
        CultureInfo inv = CultureInfo.InvariantCulture;
        foreach (string pair in line.Split(';'))
        {
            if (pair.Length < 2 || pair[1] != '=') continue;
            char key = pair[0];
            string value = pair[2..];
            switch (key)
            {
                case 't': if (byte.TryParse(value, NumberStyles.HexNumber, inv, out byte t)) s = s with { Type = t }; break;
                case 'p': if (uint.TryParse(value, NumberStyles.HexNumber, inv, out uint p)) s = s with { Param = (int)p }; break;
                case 's': if (ulong.TryParse(value, NumberStyles.HexNumber, inv, out ulong sp)) s = s with { Spell = (long)sp }; break;
                case 'l': s = s with { Label = Uri.UnescapeDataString(value) }; break;
                case 'c': s = s with { Command = Uri.UnescapeDataString(value) }; break;
                case >= 'A' and <= 'Z': s = s with { Item2 = s.Item2.With((char)(key | 0x20), value) }; break;   // not-an-offset: ASCII lower case
                default: s = s with { Item = s.Item.With(key, value) }; break;
            }
        }
        return Keeps(s.Type) && (s.Type != QuickbarNative.TypeItem || !s.Item.IsNone) ? s : new SavedSlot(0);
    }
}
