using CX.Framework;

namespace CX.Services.Chat.Core;

/// <summary>A line left half-typed on a tab (<see cref="Tab.Draft"/>, <see cref="Tab.CutLine"/>), with the way it was going:
/// its channel and, for a tell to a typed name, the player that name reached. It comes back going that way or going
/// nowhere, whatever was selected and whoever logged in since: never a whisper said aloud, never a tell to somebody else.</summary>
public sealed class KeptLine
{
    private readonly string _text, _player;
    private readonly Channel _channel;

    private KeptLine(string text, Channel channel, string player) { _text = text; _channel = channel; _player = player; }

    /// <summary>The line to leave waiting, typed while <paramref name="selected"/> was the channel; null for a blank one.</summary>
    internal static KeptLine? Of(string text, Channel selected, IPlayerResolver? roster)
        => string.IsNullOrWhiteSpace(text) ? null : new(text, selected, TypedTell(text) is (string name, _) ? Reached(name, roster) : "");

    /// <summary>The line to type on, now that <paramref name="selected"/> is the channel. With another channel than its own
    /// it opens with its own channel's word, <c>/w </c> for a whisper. A tell whose name reaches another player now is
    /// addressed to the one it was for, and so to nobody once they left. A line on Tell that named nobody has no word: "".</summary>
    internal string Back(Channel selected, IPlayerResolver? roster)
    {
        if (_player.Length > 0 && TypedTell(_text) is (string name, string rest))
        {
            string now = Reached(name, roster);
            return now.Length == 0 || now == _player ? _text : TellTarget.Prefill(Native.EngineText(_player), name) + rest;
        }
        if (_channel == selected || ChatCommands.NamesItsWay(_text)) return _text;
        string word = ChatCommands.WordOf(_channel);
        return word.Length == 0 ? "" : word + " " + _text;
    }

    /// <summary>The character a <c>/t</c> line names, and its message; null for any other line, <c>/tp</c> and <c>/o</c> too.</summary>
    private static (string Name, string Message)? TypedTell(string text)
    {
        var (channel, name, rest) = ChatCommands.Parse(text, out bool byPlayer, out bool byServer);
        return channel == Channel.Tell && name != null && !byPlayer && !byServer ? (name, rest) : null;
    }

    /// <summary>The player name of whoever <c>/t</c> finds under <paramref name="character"/>, "" for nobody.</summary>
    private static string Reached(string character, IPlayerResolver? roster)
        => roster?.Resolve(character) is uint id ? roster.PlayerNameOf(id) ?? "" : "";

    /// <summary>Off-device proof: every channel against every other, the lines that carry their own way, and a tell whose
    /// name somebody else bears by the time it comes back. Oracle: texts and rosters written by hand.</summary>
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "KeptLine.SelfCheck");
        string Back(string text, Channel typedOn, Channel selected) => Of(text, typedOn, null)!.Back(selected, null);

        check.Expect(Back("*leans in", Channel.Whisper, Channel.Whisper) == "*leans in", "a line comes back as typed on the channel it was typed on");
        check.Expect(Back("*leans in", Channel.Whisper, Channel.Shout) == "/w *leans in" && Back("*leans in", Channel.Whisper, Channel.Talk) == "/w *leans in",
                     "a half-typed whisper comes back as a whisper when Shout or Talk is selected by then");
        foreach (Channel was in ChatWindow.SendChannels)
            foreach (Channel now in ChatWindow.SendChannels)
            {
                if (was == now || was == Channel.Tell) continue;
                string back = Back(" two  words", was, now);
                check.Expect(ChatCommands.Parse(back) == (was, null, " two  words"), $"typed on {was}, back with {now} selected, it goes out on {was} unchanged: '{back}'");
            }
        check.Expect(Back("psst", Channel.Tell, Channel.Tell) == "psst" && Back("psst", Channel.Tell, Channel.Talk) == "",
                     "a line on Tell stays on its Tell tab; where Tell is off by then it does not come back, for it named nobody");
        foreach (string own in new[] { "/s hey", "/w", "/dm help", "/tp \"x1\" hi", "/t hi", "/invite Bob", "/accept", "##dm_god", "/", "/whis" })
            check.Expect(Back(own, Channel.Whisper, Channel.Talk) == own, $"a line that says where it goes, or a word still being typed, is left alone: '{own}'");
        foreach (string said in new[] { "/dance now", "//brb", "// one sec", "/ hm" })
            check.Expect(Back(said, Channel.Whisper, Channel.Shout) == "/w " + said, $"any other line with a slash goes out as typed on the selected channel, so it keeps its own too: '{said}'");
        check.Expect(Of("", Channel.Talk, null) == null && Of("  ", Channel.Talk, null) == null, "a blank line leaves nothing waiting");

        // A tell to "Moll", typed while the first of two Molls bore the name.
        const string tell = "/t \"Moll\" meet me";
        var roster = new TellTarget.FakeRoster();
        roster.Add(42u, player: "moll_acct", character: "Moll");
        roster.Add(43u, player: "other_acct", character: "Moll");
        KeptLine kept = Of(tell, Channel.Talk, roster)!;
        uint? Sent(string line) => TellTarget.SendTarget(new Tab("All", 0xffffffff), ChatCommands.Parse(line, out bool byPlayer).tellTarget, byPlayer, roster).Id;
        string same = kept.Back(Channel.Shout, roster);
        check.Expect(same == tell && Sent(same) == 42u, "a tell whose name still reaches the same player comes back as typed");
        roster.Remove(42u);
        string gone = kept.Back(Channel.Talk, roster);
        check.Expect(gone == "/tp \"moll_acct\" meet me" && Sent(gone) == null, $"she left and the other Moll bears the name: the tell is addressed to her and reaches nobody: '{gone}'");
        roster.Add(57u, player: "moll_acct", character: "Moll");
        check.Expect(Sent(kept.Back(Channel.Talk, roster)) == 57u, "she is back, second of the name: the tell reaches her, not the first");
        roster.Remove(43u);
        roster.Remove(57u);
        string nobody = kept.Back(Channel.Talk, roster);
        check.Expect(nobody == tell && Sent(nobody) == null, "nobody bears the name any more: as typed, and it reaches nobody");

        log.Info(check.Ok ? "KeptLine.SelfCheck: passed" : "KeptLine.SelfCheck: FAILED");
    }
}
