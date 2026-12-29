using System;
using System.Globalization;
using System.Text;
using CX.Engine;
using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>What tells one of the player's items from another between logins, when object ids mean nothing: its base item, its
/// name as the game shows it, a hash of its look, one of the properties it is used through, and the backpack cell it sat in
/// (-1 while worn). The default is no item.</summary>
internal readonly record struct ItemMark(int Base, string Name, uint Look, uint Props, int X, int Y)
{
    /// <summary><see cref="Score"/>'s parts: the same kind and name, look, properties, cell.</summary>
    private const int Named = 1, SameLook = 2, SameProps = 4, SameCell = 1;
    /// <summary>The score of the same item, or one like it in every way that shows, wherever it sits.</summary>
    public const int Exact = Named + SameLook + SameProps;
    /// <summary>The score of an item of the same name and use that looks different.</summary>
    public const int SameUse = Named + SameProps;
    /// <summary>The most properties read: past it the count is not one.</summary>
    private const int MaxProps = 256;

    public bool IsNone => string.IsNullOrEmpty(Name);

    /// <summary>How well <paramref name="have"/> stands in for this item: 0 for another kind or name, higher the closer.</summary>
    public int Score(in ItemMark have)
    {
        if (IsNone || Base != have.Base || !Bare(Name).Equals(Bare(have.Name), StringComparison.Ordinal)) return 0;
        return Named + (Look == have.Look ? SameLook : 0) + (Props == have.Props ? SameProps : 0) + (X >= 0 && X == have.X && Y == have.Y ? SameCell : 0);
    }

    /// <summary><paramref name="have"/> is this item, wherever it sits.</summary>
    public bool Is(in ItemMark have) => Score(have) >= Exact;

    /// <summary>One of the game's own lines is about this item; <paramref name="line"/> as <see cref="Bare"/> leaves it, <paramref name="who"/>
    /// the player's name.</summary>
    public bool NamedIn(ReadOnlySpan<char> line, string who) => !IsNone && Names(line, Bare(Name), who);

    /// <summary><paramref name="line"/> ends with <paramref name="name"/>, and with nothing but that of a name: one stands after a colon
    /// (<c>Lost Item: Rope</c>) or after <paramref name="who"/> and a word (<c>... uses Rope</c>), for a name may be the end of another
    /// (<c>Cloth Rope</c>).</summary>
    internal static bool Names(ReadOnlySpan<char> line, ReadOnlySpan<char> name, string who)
    {
        if (name.IsEmpty || !line.EndsWith(name, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> before = line[..^name.Length].TrimEnd();
        if (before.IsEmpty || before.EndsWith(":")) return true;
        int at = who.Length == 0 ? -1 : before.LastIndexOf(who, StringComparison.Ordinal);
        return at >= 0 && !before[(at + who.Length)..].Trim().Contains(' ');
    }

    /// <summary><paramref name="text"/>, a name or a line that ends with one, less the closing colour tags, how many there are
    /// (<c>... successfully crafted: Rope (x2)</c>) and the last pair of square brackets. Servers keep there what changes while the item stays
    /// the same: <c>[VERY FRESH]</c>, <c>[Stack of 40]</c>.</summary>
    internal static ReadOnlySpan<char> Bare(ReadOnlySpan<char> text)
    {
        const string end = "</c>", times = "(x";
        text = text.TrimEnd();
        while (text.EndsWith(end)) text = text[..^end.Length].TrimEnd();
        int at = text.EndsWith(")") ? text.LastIndexOf(times) : -1;
        if (at > 0 && int.TryParse(text[(at + times.Length)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out _)) text = text[..at].TrimEnd();
        at = text.EndsWith("]") ? text.LastIndexOf('[') : -1;
        return at > 0 ? text[..at].TrimEnd() : text;
    }

    /// <summary>The mark of item <paramref name="oid"/>; none when it is no item or not identified. Allocates its name.</summary>
    public static ItemMark Of(uint oid)
    {
        CNWCItem item = QuickbarNative.Item(oid);
        if (item.IsNull || item.Identified == 0) return default;
        string name = InventoryNative.Name(oid);
        if (name.Length == 0) return default;
        uint look = Fnv1a.Seed, props = Fnv1a.Seed;
        foreach (ushort model in item.Models) look = Fnv1a.Add(look, model);
        foreach (byte colour in item.Colors) look = Fnv1a.Add(look, colour);
        CNWItemProperty list = item.ActiveProperties;
        int n = list.IsNull ? 0 : Math.Clamp(item.ActivePropertyCount, 0, MaxProps);
        for (int i = 0; i < n; i++) props = Fnv1a.Add(Fnv1a.Add(props, list[i].PropertyName), list[i].SubType);
        bool worn = item.EquippedBy == InventoryNative.PlayerId();
        return new ItemMark(item.BaseItem, name, look, props, worn ? -1 : item.RepoX, worn ? -1 : item.RepoY);
    }

    /// <summary>Append this mark to a <c>key=value;...</c> line: b base, n name, k look, r properties, x and y the cell;
    /// upper case for a pair's second item. Nothing for no item.</summary>
    public void Write(StringBuilder to, bool second)
    {
        if (IsNone) return;
        Put(to, second ? 'B' : 'b', Base.ToString(CultureInfo.InvariantCulture));
        Put(to, second ? 'N' : 'n', Uri.EscapeDataString(Name));
        Put(to, second ? 'K' : 'k', Look.ToString("x", CultureInfo.InvariantCulture));
        Put(to, second ? 'R' : 'r', Props.ToString("x", CultureInfo.InvariantCulture));
        Put(to, second ? 'X' : 'x', X.ToString(CultureInfo.InvariantCulture));
        Put(to, second ? 'Y' : 'y', Y.ToString(CultureInfo.InvariantCulture));
    }

    private static void Put(StringBuilder to, char key, string value)
    {
        if (to.Length > 0) to.Append(';');
        to.Append(key).Append('=').Append(value);
    }

    /// <summary>This mark with field <paramref name="key"/> (lower case) read from <paramref name="value"/>; unchanged for a key it
    /// does not know or a value that does not read.</summary>
    public ItemMark With(char key, string value)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        switch (key)
        {
            case 'b': return int.TryParse(value, NumberStyles.Integer, inv, out int b) ? this with { Base = b } : this;
            case 'n': return this with { Name = Uri.UnescapeDataString(value) };
            case 'k': return uint.TryParse(value, NumberStyles.HexNumber, inv, out uint k) ? this with { Look = k } : this;
            case 'r': return uint.TryParse(value, NumberStyles.HexNumber, inv, out uint r) ? this with { Props = r } : this;
            case 'x': return int.TryParse(value, NumberStyles.Integer, inv, out int x) ? this with { X = x } : this;
            case 'y': return int.TryParse(value, NumberStyles.Integer, inv, out int y) ? this with { Y = y } : this;
            default: return this;
        }
    }
}

/// <summary>32-bit FNV-1a, a value at a time.</summary>
internal static class Fnv1a
{
    public const uint Seed = 2166136261;   // not-an-offset: FNV-1a 32 offset basis
    private const uint Prime = 16777619;   // not-an-offset: FNV-1a 32 prime

    public static uint Add(uint hash, byte value) => (hash ^ value) * Prime;
    public static uint Add(uint hash, ushort value) => Add(Add(hash, (byte)value), (byte)(value >> 8));
}
