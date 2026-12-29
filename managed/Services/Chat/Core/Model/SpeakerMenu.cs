using System.Collections.Generic;
using CX.Framework;

namespace CX.Services.Chat.Core;

/// <summary>What a right press on a chat portrait offers. Every portrait gives at least one row: a press that showed
/// nothing, as on your own portrait, read as a dead button.</summary>
internal static class SpeakerMenu
{
    internal enum Act { None, Tell, Ignore }

    /// <summary>One row. <see cref="Act.None"/> is greyed and says why there is nothing to pick.</summary>
    internal readonly record struct Row(Act Act, string Label);

    internal const string Yours = "This is you", NoPlayer = "Not a player", DmLine = "Can't ignore: a DM's lines always show",
                          LoggedOut = "The player who said this logged out";

    /// <summary>The rows for <paramref name="who"/> as <paramref name="roster"/> stands: a lost speaker
    /// (<see cref="HiddenAccounts.Lost"/>) can be neither told nor ignored, and an ignore that will not last says so.</summary>
    internal static List<Row> For(Speaker who, IPlayerResolver? roster)
    {
        var rows = new List<Row>(2);
        if (who.Self) { rows.Add(new(Act.None, Yours)); return rows; }
        if (who.Character.Length == 0 && who.Account.Length == 0) { rows.Add(new(Act.None, NoPlayer)); return rows; }
        if (HiddenAccounts.Lost(who.Player, who.Id, roster)) { rows.Add(new(Act.None, LoggedOut)); return rows; }
        if (who.Character.Length > 0) rows.Add(new(Act.Tell, "Send tell"));
        string name = who.Character.Length > 0 ? who.Shown : who.Account;
        (string item, bool forNow) = HiddenAccounts.IgnoreBy(who.Character, who.Account, roster);
        if (who.Dm) rows.Add(new(Act.None, DmLine));
        else if (item.Length == 0) rows.Add(new(Act.None, "Can't ignore: anyone can show as " + name));
        else rows.Add(new(Act.Ignore, $"Ignore {name}{(forNow ? " for now" : "")}"));
        return rows;
    }

    /// <summary>Off-device proof against hand-written lines and rosters: whose portrait offers what, and that none offers nothing.</summary>
    public static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log);
        static string Of(IPlayerResolver roster, uint id, string character, string account = "", uint channel = 0x001)
            => string.Join("|", For(Speaker.Of(new PortraitHit(0f, 0f, 1f, 1f, id, account, Account: account, Character: character, Channel: channel), roster), roster)
                                .ConvertAll(r => (r.Act == Act.None ? "-" : "") + r.Label));

        var shown = new TellTarget.FakeRoster { Local = 1u };
        shown.Add(1u, player: "my_acct", character: "Me");
        shown.Add(42u, player: "acc1", character: "Bob");
        check.Expect(Of(shown, 42u, "Bob", "acc1") == "Send tell|Ignore Bob", "a player's portrait offers a tell and an ignore");
        check.Expect(Of(shown, 90u, "Ann", "acc3") == "Send tell|Ignore Ann", "and so does that of one who logged out, by their account");
        check.Expect(Of(shown, 1u, "Me", "my_acct") == "-This is you", "your own portrait says so instead of showing nothing");
        check.Expect(Of(shown, 0xfffffffeu, "") == "-Not a player", "a creature's portrait says so instead of showing nothing");
        check.Expect(Of(shown, 42u, "Bob", "acc1", 0x401) == "Send tell|-Can't ignore: a DM's lines always show", "a DM's line offers the tell and says why no ignore");
        check.Expect(Of(shown, 90u, "Hooded Figure", "acc3") == "Send tell|Ignore Hooded Figure", "a name the server gives to anyone it hides is ignored by its account");
        check.Expect(Of(shown, 90u, "Hooded Figure") == "Send tell|-Can't ignore: anyone can show as Hooded Figure", "or, with none known, not at all");
        check.Expect(Of(shown, 90u, "", "acc4") == "Ignore acc4", "a speaker with only an account is ignored by it");

        // A server that hides accounts, where one Moll bears her name and two players are called Bo.
        var coded = new TellTarget.FakeRoster { Local = 1u };
        coded.Add(1u, player: "Co17Up0", character: "Me");
        coded.Add(42u, player: "vZJ2G8o", character: "Moll (ignored)");
        coded.Add(43u, player: "8JDwtGz", character: "Bo");
        coded.Add(44u, player: "Qw3Rt5Y", character: "Bo");
        coded.Add(45u, player: "ZYdwfxn", character: "<cabc>Unknown</c>");
        check.Expect(Of(coded, 42u, "Moll (ignored)", "vZJ2G8o") == "Send tell|Ignore Moll (ignored)", "a player whose account the server hides is ignored by name");
        check.Expect(Of(coded, 44u, "Bo", "Qw3Rt5Y") == "Send tell|Ignore Bo for now", "one of two of a name is ignored by code, and the row says it will not last");
        check.Expect(Of(coded, 45u, "<cabc>Unknown</c>", "ZYdwfxn") == "Send tell|Ignore Unknown for now", "and so is a player the server hides");
        foreach (string name in new[] { "Moll (ignored)", "Bo", "Ann", "Unknown" })
            check.Expect(Of(coded, 30u, name, "Xy7Kp2Q") == "-The player who said this logged out", $"the line of a {name} who logged out offers nothing, whoever bears the name now");

        // Fork: a line of the voice menu, which comes with no player. Its text alone says who speaks.
        static string Voice(string raw, IPlayerResolver roster)
            => Speaker.Voice(ColorRunParser.Parse(raw, engine: false), roster) is (string c, string a) ? c + "/" + a : "nobody";
        check.Expect(Voice("Moll (ignored): I greet you.", coded) == "Moll (ignored)/vZJ2G8o" && Voice("Bob: Beware: a trap!", shown) == "Bob/acc1",
                     "a voice line is its speaker's, by the name ahead of the first colon");
        check.Expect(Voice("Guard Captain: Halt!", shown) == "nobody" && Voice("Unknown: Halt!", coded) == "nobody" && Voice("Halt!", shown) == "nobody",
                     "a creature's line stays nobody's, and so does one under a name the server hides players behind");
        Speaker voiced = Speaker.Of(new PortraitHit(0f, 0f, 1f, 1f, 0xfffffffeu, "", Account: "vZJ2G8o", Character: "Moll (ignored)", Channel: 0x002), coded);
        check.Expect(string.Join("|", For(voiced, coded).ConvertAll(r => r.Label)) == "Send tell|Ignore Moll (ignored)", "and its portrait offers what any player's does");
        log.Info(check.Ok ? "SpeakerMenu.SelfCheck: passed" : "SpeakerMenu.SelfCheck: FAILED");
    }
}
