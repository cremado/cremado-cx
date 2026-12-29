using System;
using System.Runtime.CompilerServices;

namespace CX.Services.Quickbar;

/// <summary>
/// The uses asked of the item on one button of the CapsLock set that nothing has answered yet. The server counts a button's
/// item for its own 36 only. Of any other item it tells the owner how many are left after a use, as long as some are; of the last
/// one, of a healing kit or a lockpick that leaves more, and of anything in a bag it says nothing. So uses without an answer are
/// followed by looks at the item's backpack page or into its bag (<see cref="BagWalk"/>), close together at first and then rarer, until
/// one shows that the item is fewer or gone, or until they run out: then the use never came to be. Pure, the clock is the caller's.
/// </summary>
internal struct UseTrack
{
    /// <summary>When the looks are due, in ms from the last use, or from what last answered one.</summary>
    private static ReadOnlySpan<int> LookMs => [1_500, 2_500, 4_000, 7_000, 12_000, 24_000, 48_000];
    /// <summary>The first of them while the server still answers by itself: a use may take a round of combat to come up.</summary>
    private const int WhileTold = 3;
    private const int MostOwed = 99;
    /// <summary>A use that was asked for so long ago has come up, or never will: a key pressed over and over puts as many of them in line, each
    /// for a round of combat.</summary>
    private const int OverMs = 60_000;

    /// <summary>When the last few were asked for, 0 for none.</summary>
    [InlineArray(Recent)]
    private struct Times { private long _first; }
    private const int Recent = 8;

    private int _owed, _look, _asked;
    private long _from;
    private Times _askedAt;

    public readonly bool Owes => _owed > 0;
    public readonly int Owed => _owed;

    /// <summary>The server was asked to use one.</summary>
    public void Used(long now)
    {
        _owed = Math.Min(_owed + 1, MostOwed);
        _askedAt[_asked] = now;
        _asked = (_asked + 1) % Recent;
        Restart(now);
    }

    /// <summary>The number the client has is the server's own: only what was asked for of late can still change it.</summary>
    public void Seen(long now)
    {
        int late = 0;
        foreach (long at in _askedAt)
            if (at != 0 && now - at < OverMs) late++;
        _owed = Math.Min(_owed, late);
    }

    /// <summary>There are <paramref name="fewer"/> of them than before.</summary>
    public void Answered(int fewer, long now)
    {
        _owed = Math.Max(0, _owed - fewer);
        Restart(now);
    }

    /// <summary>Time to look for the answer? <paramref name="left"/>: how many there are as far as is known;
    /// <paramref name="told"/>: the server tells of a use that leaves some.</summary>
    public bool Due(int left, bool told, long now)
    {
        if (_owed == 0) return false;
        if (told && left > _owed) _look = Math.Max(_look, WhileTold);
        return now - _from >= LookMs[_look];
    }

    /// <summary>A look found it all there, or could not be made.</summary>
    public void Looked()
    {
        if (++_look == LookMs.Length) (_owed, _look) = (0, 0);
    }

    private void Restart(long now) => (_look, _from) = (0, now);
}
