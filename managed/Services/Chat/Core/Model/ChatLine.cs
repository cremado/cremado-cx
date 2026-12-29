using System;

namespace CX.Services.Chat.Core;

/// <summary>
/// One ingested chat line. A <c>class</c> (not struct): ingest is a cold network-thread path where
/// per-line allocation is fine, and reference identity lets the ring alias entries cheaply.
/// Immutable after construction -- a hard design rule so a data-bearing toggle (e.g. timestamps)
/// changes only lines ingested afterward, never rewrites the backlog.
/// </summary>
public sealed class ChatLine
{
    public uint Channel { get; }
    /// <summary>The speaker's PLAYER (account) name, read off the roster as the line arrived; "" for a line other than a
    /// tell with no portrait, or a speaker the roster did not hold. It outlives <see cref="PlayerId"/>, which a relog
    /// replaces, so a tell tab still finds its sender's earlier tells.</summary>
    public string SenderName { get; }
    /// <summary><see cref="SenderName"/> for any player's speech, portrait or not (a shout from another area has none):
    /// the one name a player keeps across characters, so an ignore follows them (<see cref="IgnoreList"/>).</summary>
    public string AccountName { get; }
    /// <summary>The speaker's CHARACTER name for any player's speech, portrait or not, as the line arrived: what an ignore
    /// by character reads and what a portrait's menu calls them.</summary>
    public string SpeakerName { get; }
    public uint PlayerId { get; }
    public string PortraitResref { get; }
    public ColorRun[] ColorRuns { get; }
    public DateTime Timestamp { get; }
    /// <summary>In-game world time at ingest (for the Game timestamp source); default/invalid = use local.</summary>
    public GameStamp GameTime { get; }
    public string RawText { get; }
    /// <summary>For outbound Tell echoes: the recipient's name parsed from the "[To Name]" prefix.
    /// Empty for incoming Tells and all other channels. Enables two-sided conversation tabs.</summary>
    public string TellRecipient { get; }
    /// <summary>For a note of <c>chat.ignorenote</c>, the lines it stands for; null for every other line.</summary>
    // Fork
    public HeldLines? Held { get; }

    /// <summary>This line's number among every line built this run, from 1: what a <see cref="TabFilters"/> keys its
    /// remembered answers on.</summary>
    internal long Seq { get; } = System.Threading.Interlocked.Increment(ref _seq.Next);

    private sealed class SeqState { public long Next; }
    private static readonly SeqState _seq = new();

    private string? _plain;

    /// <summary>The text as the window shows it, colour tokens gone: what a tab's text filter reads. A line built with no
    /// runs reads as its raw text. Built on first use and kept; two threads racing build equal strings.</summary>
    public string PlainText => _plain ??= ColorRuns.Length switch
    {
        0 => RawText,
        1 => ColorRuns[0].Text,
        _ => string.Concat(System.Array.ConvertAll(ColorRuns, r => r.Text)),
    };

    public ChatLine(uint channel, string senderName, uint playerId, string portraitResref,
                    ColorRun[] colorRuns, DateTime timestamp, string rawText, GameStamp gameTime = default,
                    string tellRecipient = "", string accountName = "", string speakerName = "", HeldLines? held = null)
    {
        Channel = channel;
        SenderName = senderName;
        AccountName = accountName;
        SpeakerName = speakerName;
        PlayerId = playerId;
        PortraitResref = portraitResref;
        ColorRuns = colorRuns;
        Timestamp = timestamp;
        GameTime = gameTime;
        RawText = rawText;
        TellRecipient = tellRecipient;
        Held = held;
    }
}
