using System;

namespace CX.Services.Quickbar;

/// <summary>
/// How many are left of what one button of the CapsLock set uses up, and when the server is to be asked for that. The button shows the
/// client's own number, as the game's do, and the server keeps those right by itself. For this set it does so only in part: it
/// tells of an item's uses to whoever has it, which for one in a bag is the bag, never of the last use, and never that a stack has
/// grown where nothing shows it. What it does not tell is looked up, on the item's page or in its bag (<see cref="BagWalk"/>): after a
/// use that nothing answered (<see cref="UseTrack"/>), and when the number is in <see cref="Doubt"/>. Pure, the clock is the caller's.
/// </summary>
internal struct Tally
{
    /// <summary>How long what a doubt is about takes at most to come up, and the rest of a handful to come after the first.</summary>
    public const int DoubtMs = 1_000;
    /// <summary>How long a use of what does not run out may go without a line of the game's.</summary>
    private const int SilenceMs = 5_000;

    /// <summary>The uses that nothing has answered yet.</summary>
    public UseTrack Uses;
    /// <summary>The number last taken, -1 for what does not run out, and whether the server tells whoever has the item of a use that
    /// leaves some.</summary>
    public int Left { get; private set; }
    public bool Told { get; private set; }

    private int _stack, _uses;
    /// <summary>How many of the uses owed <see cref="Left"/> has been lowered for already.</summary>
    private int _guessed;
    private bool _taken, _wasHere;
    /// <summary>When it last came into doubt how many there are, 0 for no doubt; and when a use of what does not run out has gone without a
    /// line for too long, 0 for none asked for. The two are apart, for a line may be another item's.</summary>
    private long _doubtAt, _silentAt;

    /// <summary>A use was asked for that nothing is known of; and as many as there are.</summary>
    public readonly bool Awaits => Uses.Owed > _guessed;
    public readonly bool Spent => Awaits && Left >= 0 && Left <= Uses.Owed - _guessed;

    /// <summary>The server was asked to use one. Nobody counts the uses of what does not run out, but it may be gone itself: without a line
    /// that tells of the use a look is due.</summary>
    public void Used(long now)
    {
        if (!_taken) return;
        if (Left >= 0) Uses.Used(now); else _silentAt = now + SilenceMs;
    }

    /// <summary>A line tells of a use of what does not run out: it was there.</summary>
    public void WasThere() => _silentAt = 0;

    /// <summary>There may be more of them now than the client knows, or fewer.</summary>
    public void Doubt(long now) => _doubtAt = now;

    /// <summary>A use seems to have come up, and the client's numbers were lowered for it. That is no word of the server's: the use stays
    /// owed until a look shows the number, and when it is not as guessed, for good.</summary>
    public void Guess(in QuickbarNative.Supply s, long now)
    {
        _guessed += Math.Max(0, Left - s.Left);
        (Left, _stack, _uses) = (s.Left, s.Stack, s.Uses);
        Doubt(now);
    }

    /// <summary>What the doubt is about has come up: the number that comes now is right.</summary>
    private readonly bool Over(long now) => now - _doubtAt >= DoubtMs;

    private readonly bool Silent(long now) => _silentAt != 0 && now >= _silentAt;

    /// <summary>Time for a look at its page, or into its bag (<paramref name="inBag"/>)?</summary>
    public bool Due(bool inBag, long now) => Uses.Due(Left, Told && !inBag, now) || _doubtAt != 0 && Over(now) || Silent(now);

    /// <summary>A look found it there, or could not be made.</summary>
    public void Looked(bool inBag, long now)
    {
        if (Uses.Due(Left, Told && !inBag, now)) Uses.Looked();
        if (Over(now)) _doubtAt = 0;
        if (Silent(now)) _silentAt = 0;
    }

    /// <summary>What the server's last word makes of the stack's size, which the game takes over for its own buttons only; 0 where the
    /// client's is right. That of a stack that just changed is: the uses counted for it may be from before it grew.</summary>
    public readonly int Correction(in QuickbarNative.Supply s)
        => s.Single && s.Stack == _stack && s.Uses != _uses && s.Uses != s.Stack ? s.Uses : 0;

    /// <summary>Take the client's numbers as they are now, the item being on the screen, or looked at (<paramref name="here"/>), or
    /// not. True when they changed.</summary>
    public bool Take(in QuickbarNative.Supply s, bool here, long now)
    {
        bool changed = _taken && (s.Stack != _stack || s.Uses != _uses);
        int fewer = _taken && s.Left >= 0 ? Left - s.Left : 0;
        if (fewer < 0) _guessed = Math.Max(0, _guessed + fewer);
        if (here && !_wasHere) (fewer, _guessed) = (Math.Max(0, fewer) + _guessed, 0);   // the server's number, and it is as guessed
        if (fewer > 0) Uses.Answered(fewer, now);
        (Left, _stack, _uses, Told, _taken) = (s.Left, s.Stack, s.Uses, s.Told, true);

        // There the server tells of a stack's size as it changes, but of charges only as they come.
        if (here && (s.Left == s.Stack || !_wasHere)) Uses.Seen(now);
        if (here && Over(now)) _doubtAt = 0;
        if (here) _silentAt = 0;
        _wasHere = here;
        return changed;
    }
}
