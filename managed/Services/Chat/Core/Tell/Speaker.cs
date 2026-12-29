using System;

namespace CX.Services.Chat.Core;

/// <summary>Whom a portrait's line came from, as the roster stands now: the names the line carries, and the player a tell
/// reaches them as, under which id (<see cref="TellTarget.OfLine"/>). <c>Self</c>: that is you. <c>Dm</c>: the engine flags
/// the line DM.</summary>
internal readonly record struct Speaker(string Character, string Account, string? Player, uint? Id, bool Self, bool Dm)
{
    internal static Speaker Of(PortraitHit h, IPlayerResolver? roster)
    {
        (string? player, uint? id) = TellTarget.OfLine(h.Speaker, h.PlayerId, roster);
        return new(Character: h.Character.Length > 0 ? h.Character : id is uint live ? roster?.NameOf(live) ?? "" : "",
                   Account: h.Account.Length > 0 ? h.Account : player ?? "",
                   player, id,
                   Self: roster?.LocalIngestId() is uint me && (h.PlayerId == me || id == me),
                   Dm: (h.Channel & InboundChannel.Dm) != 0);
    }

    /// <summary>Who speaks a line that came with no player, as the voice menu's do: the player online whose character the text names ahead
    /// of its first ": ", under both names. (null, null) for a creature, a line that names nobody, and a name the server gives to
    /// whoever it hides.</summary>
    // Fork
    internal static (string? Character, string? Account) Voice(ColorRun[] runs, IPlayerResolver roster)
    {
        string text = Plain(runs);
        int end = text.IndexOf(": ", StringComparison.Ordinal);
        if (end <= 0 || !IgnoreList.NamesOnePlayer(text[..end])) return default;
        return roster.Resolve(text[..end]) is uint id ? roster.Who(id) : default;
    }

    private static string Plain(ColorRun[] runs) => string.Concat(Array.ConvertAll(runs, static r => r.Text));

    /// <summary>The character's name as chat draws it, without the colour tokens a server may put in it.</summary>
    internal string Shown => Plain(ColorRunParser.Parse(Character));
}
