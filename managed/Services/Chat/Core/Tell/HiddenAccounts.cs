using System;
using CX.Framework;

namespace CX.Services.Chat.Core;

/// <summary>Tells and ignores on a server that shows a code in place of every account (<see cref="IgnoreList.LastingAccount"/>).
/// The code is one player's and mostly outlives a new login, but not the server's restart. A character's name lasts, but
/// several players can bear one: it means a player only while they are on the roster and nobody else there bears it.</summary>
internal static class HiddenAccounts
{
    /// <summary>Whether <paramref name="player"/> is such a code: the local player's own name gives the server away.</summary>
    internal static bool Hides(string? player, IPlayerResolver? roster)
        => !string.IsNullOrEmpty(player) && roster?.LocalIngestId() is uint me
           && IgnoreList.LastingAccount(player, roster.PlayerNameOf(me) ?? "").Length == 0;

    /// <summary>The one player on the roster who bears <paramref name="character"/>, case-blind, as an ignore compares names.
    /// Null when nobody does or several do, and for a name the server gives to whoever it hides
    /// (<see cref="IgnoreList.NamesOnePlayer"/>).</summary>
    internal static uint? OnlyBearer(string character, IPlayerResolver? roster)
    {
        if (roster == null || !IgnoreList.NamesOnePlayer(character)) return null;
        int bearers = 0;
        foreach (string name in roster.OnlineNames())
            if (string.Equals(name, character, StringComparison.OrdinalIgnoreCase)) bearers++;
        return bearers == 1 ? roster.Resolve(character) : null;
    }

    /// <summary>Whether a line's sender (<see cref="TellTarget.OfLine"/>) is lost: their code is off the roster. Whoever bears
    /// their name now is somebody else, but for the rare player who came back under a new code, and nothing tells the two
    /// apart. So a lost sender is neither told nor ignored.</summary>
    internal static bool Lost(string? player, uint? id, IPlayerResolver? roster) => id == null && Hides(player, roster);

    /// <summary>What an ignore files a speaker under, and whether that is only for now: the account where the server shows
    /// one; else the character's name while they alone bear it; else their code, which holds until it changes. "" for a
    /// speaker nothing names: a lost one, or one with no account whose name is not one player's.</summary>
    internal static (string Item, bool ForNow) IgnoreBy(string character, string account, IPlayerResolver? roster)
    {
        if (account.Length > 0 && !Hides(account, roster)) return (IgnoreList.ItemFor(character, account), false);
        uint? alone = OnlyBearer(character, roster);
        if (account.Length == 0) return (alone != null ? character : "", false);
        if (roster?.ResolvePlayer(account) is not uint here) return ("", false);
        return alone == here ? (character, false) : (account, true);
    }

    /// <summary>What the prompt holds when a tell is started with routing off (<see cref="TellTarget.Prefill"/>):
    /// <c>/t "Character" </c> instead of a code, where that player alone bears the name.</summary>
    internal static string Prefill(string? player, string name, uint? playerId, IPlayerResolver? roster)
    {
        if (playerId is uint id && Hides(player, roster) && roster!.NameOf(id) is string character && OnlyBearer(character, roster) == id)
            return TellTarget.Prefill(null, character);
        return TellTarget.Prefill(player, name);
    }

    /// <summary>Off-device proof on hand-written rosters: one server that shows codes, one that shows accounts.</summary>
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "HiddenAccounts.SelfCheck");
        const string moll = "vZJ2G8o", other = "ZYdwfxn", hidden = "8JDwtGz";
        var coded = new TellTarget.FakeRoster { Local = 1u };
        coded.Add(1u, player: "Co17Up0", character: "Me");
        coded.Add(42u, player: moll, character: "Moll");
        coded.Add(7u, player: hidden, character: "Unknown");
        bool LostLine(string code, uint id) { var (player, now) = TellTarget.OfLine(code, id, coded); return Lost(player, now, coded); }
        check.Expect(Hides(moll, coded) && !Hides("Tester One", coded) && !Hides("", coded) && !Hides(moll, null),
                     "a code beside your own code is a hidden account, a readable name is not");
        check.Expect(!LostLine(moll, 42u) && Prefill(moll, moll, 42u, coded) == "/t \"Moll\" ", "the only Moll is told by name, not by a code");
        check.Expect(IgnoreBy("Moll", moll, coded) == ("Moll", false), "and ignored by it, for good");
        check.Expect(Prefill(hidden, hidden, 7u, coded) == "/tp \"8JDwtGz\" " && IgnoreBy("Unknown", hidden, coded) == (hidden, true),
                     "a player shown only as Unknown is told by code, and ignored by it for now");

        // Another Moll logs in: the name could mean either, so each goes by code.
        coded.Add(57u, player: other, character: "Moll");
        check.Expect(OnlyBearer("Moll", coded) == null && OnlyBearer("MOLL", coded) == null, "a name two players bear is nobody's");
        check.Expect(Prefill(moll, moll, 42u, coded) == "/tp \"vZJ2G8o\" " && Prefill(other, other, 57u, coded) == "/tp \"ZYdwfxn\" ",
                     "each of two Molls is told by code, the one /t would find too");
        check.Expect(IgnoreBy("Moll", moll, coded) == (moll, true) && IgnoreBy("Moll", other, coded) == (other, true), "and ignored by code");
        IgnoreList byCode = IgnoreList.From(new[] { IgnoreBy("Moll", other, coded).Item });
        check.Expect(byCode.Matches(other, "Moll") && !byCode.Matches(moll, "Moll"), "which hides that Moll and lets the other speak");

        // The first Moll logs out: the one left is somebody else, though alone in bearing the name.
        coded.Remove(42u);
        check.Expect(LostLine(moll, 42u) && IgnoreBy("Moll", moll, coded) == ("", false), "a line whose sender logged out is not taken for the only Moll left");
        check.Expect(!LostLine(other, 57u) && Prefill(other, other, 57u, coded) == "/t \"Moll\" ", "whose own lines reach her");
        check.Expect(LostLine("Xy7Kp2Q", 90u) && IgnoreBy("Unknown", "Xy7Kp2Q", coded) == ("", false), "nor for whoever else shows as Unknown");
        coded.Add(63u, player: moll, character: "Moll");
        check.Expect(!LostLine(moll, 42u) && TellTarget.OfLine(moll, 42u, coded) == (moll, 63u) && IgnoreBy("Moll", moll, coded) == (moll, true),
                     "logged in again under her code, she is reached under her new id");

        // A line keeps the name its sender had: a player renamed since is still told apart from a new bearer of it.
        coded.Remove(63u);
        coded.Add(63u, player: moll, character: "Ann");
        check.Expect(IgnoreBy("Moll", moll, coded) == (moll, true), "a sender under another name now is not taken for the only bearer of the old one");

        var shown = new TellTarget.FakeRoster { Local = 1u };
        shown.Add(1u, player: "Tester One", character: "Me");
        shown.Add(43u, player: "x1", character: "Moll");
        check.Expect(!Lost("alice_acct", null, shown) && Prefill("x1", "x1", 43u, shown) == "/tp \"x1\" ", "a server that shows accounts tells by them, as the game does");
        check.Expect(IgnoreBy("Moll", "alice_acct", shown) == ("Moll (alice_acct)", false), "and ignores by them, on or off the roster");
        check.Expect(IgnoreBy("Moll", "", shown) == ("Moll", false) && IgnoreBy("Bob", "", shown) == ("", false),
                     "a line with no account ignores its name while one player bears it");
        log.Info(check.Ok ? "HiddenAccounts.SelfCheck: passed" : "HiddenAccounts.SelfCheck: FAILED");
    }
}
