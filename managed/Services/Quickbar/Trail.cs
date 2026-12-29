using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>Who has an item, as far as the client knows.</summary>
internal enum Owner { Player, Unknown, Other }

/// <summary>What the client shows of where an item is, at one moment.</summary>
/// <param name="Worn">In one of the player's worn slots.</param>
/// <param name="Packed">When it last arrived in the backpack (<see cref="InventoryNative.InBackpack"/>), 0 while it is not there.</param>
/// <param name="Page">The backpack page it lies on, or lay: off the screen, or on it with the item or without.</param>
/// <param name="Old">It is shown there since before the window opened: the window opened over a look of CX's own, and what was lost
/// meanwhile still has its icon.</param>
/// <param name="Moving">A move of it waits for the server's answer.</param>
/// <param name="Contained">Marked as lying in a container, open or not.</param>
/// <param name="Shown">Where it is with regard to the container open now.</param>
/// <param name="Bag">The bag that is open, 0 for none.</param>
/// <param name="BagGone">The bag it is in is not in the backpack any more: sold, dropped or put away with all that is in it.</param>
/// <param name="OnGameBar">One of the game's own buttons holds it, which the server empties when it goes.</param>
internal readonly record struct Sight(bool Worn, int Packed, OnPage Page, bool Old, bool Moving, bool Contained, InContainer Shown, uint Bag, bool BagGone, bool OnGameBar);

/// <summary>
/// Where one item of the CapsLock set is, and so whether the player still has it. The client hears of an item only while the backpack
/// page, the worn slot or the container it is in is on the screen. One put on the icon of a closed bag just leaves the backpack, as if
/// it were sold, and nobody is known to have it; one sold as the window closes seems to lie there for good. So what the player asked
/// for is kept in mind (<see cref="Asked"/>), and a page or a bag is trusted to hold what went into it until it is on the screen, or
/// looked into, without it. Pure, the clock is the caller's.
/// </summary>
internal struct Trail(uint oid)
{
    /// <summary>A move is two messages, and between them the item is nobody's.</summary>
    public const long AfterMs = 500;
    /// <summary>How long a page or a bag may be on the screen before all that is in it has come; and how long after the server's answer
    /// to a move the windows may still show the item where it was.</summary>
    public const long FillMs = 1_000, AskMs = 1_000;
    /// <summary>A bag of the player's, nobody knows which.</summary>
    private const uint SomeBag = InventoryModel.Invalid;

    public readonly uint Oid = oid;
    /// <summary>The bag it is in (0: none), the one the player asked to have it put into, and the last arrival in the backpack that
    /// is over.</summary>
    private uint _bag, _asked;
    private int _packed;
    /// <summary>It was in the bag that is open, at the last look; seen in its bag, it is marked by it; and it is not in it any more.</summary>
    private bool _here, _marked, _left;
    /// <summary>It was on the backpack page that is on the screen, at the last look.</summary>
    private bool _onPage;
    /// <summary>The server has answered the move asked for; and the page it lies on was off the screen meanwhile, so that nothing
    /// shows what became of it.</summary>
    private bool _answered, _blind;
    /// <summary>Since when the page or bag it should be in is on the screen without it, and since when nobody is known to have it.</summary>
    private long _bareAt, _unknownAt, _askedAt, _movedAt;

    /// <summary>In a bag of the player's. The server tells of its uses to whoever has the item, and there that is the bag.</summary>
    public readonly bool InBag => _bag != 0 && !_left;

    /// <summary>In the bag that is open or on the page that is: what the client knows of it is what the server has.</summary>
    public readonly bool Here => _here || _onPage;

    /// <summary>The bag of the player's it is in, 0 for none known; and in one, but nobody knows which.</summary>
    public readonly uint Bag => InBag && _bag != SomeBag ? _bag : 0;
    public readonly bool Unplaced => InBag && _bag == SomeBag;

    /// <summary>What should hold it is on the screen without it. When that closes before it is sure what this means, only a look tells.</summary>
    public readonly bool Missed => _bareAt != 0;

    /// <summary>Its bag was looked into, and it is not there any more.</summary>
    public void NotThere() => _left = true;

    /// <summary>Nobody has been known to have it for so long that it is on no way from one place to another.</summary>
    public readonly bool Astray(long now) => _unknownAt != 0 && now - _unknownAt >= AfterMs;

    /// <summary>The server was asked to move it into <paramref name="bag"/>, and may refuse.</summary>
    public void Asked(uint bag, long now) => (_asked, _askedAt, _movedAt, _answered, _blind) = (bag, now, now, false, false);

    public Owner See(in Sight s, long now)
    {
        Owner who = Where(s, now);
        if (who != Owner.Unknown) _unknownAt = 0; else if (_unknownAt == 0) _unknownAt = now;
        return who;
    }

    /// <summary>The client has no such item for now, as while an area loads; when it is destroyed, the game empties the button itself.</summary>
    public Owner Unseen(long now)
    {
        if (_unknownAt == 0) _unknownAt = now;
        return Owner.Unknown;
    }


    private Owner Where(in Sight s, long now)
    {
        bool wasHere = _here, asked = Pending(s.Moving, now);
        (_here, _onPage) = (!s.Worn && s.Shown == InContainer.OwnBag, s.Page == OnPage.There && !s.Old);
        if (s.Worn || _here)
        {
            Settle(_here ? s.Bag : 0, marked: _here);
            if (!asked) _asked = 0;   // refused
            return Owner.Player;
        }
        if (s.Shown == InContainer.Elsewhere) return Owner.Other;

        if (s.Packed > _packed)
        {
            Settle(0);
            _blind |= s.Page == OnPage.Off;
            if (!Bare(s.Page == OnPage.Gone, now))
            {
                if (asked) return Owner.Player;
                if (_asked != 0 && _blind) { _packed = s.Packed; Settle(_asked); }   // nothing showed it, but moves are seldom refused
                _asked = 0;
                return Owner.Player;
            }
            _packed = s.Packed;
        }
        if (_bag == 0 && s.Contained) _bag = SomeBag;   // put into one before anybody looked
        if (InBag)
        {
            bool open = s.Bag == _bag;
            // The moment it leaves the open bag it is gone, if it was being moved. Without the mark it lies on the ground or in a trade.
            _left = Bare(open, now, atOnce: wasHere && now - _movedAt < AskMs) || _marked && !s.Contained;
            if (asked && wasHere && !open) { _asked = 0; Settle(SomeBag); }   // closed before the answer: it is in this one or in that
        }
        if (asked && !InBag) Settle(_asked);   // it has left where it was: it went where it was asked to go
        return InBag && !s.BagGone || s.OnGameBar ? Owner.Player : Owner.Unknown;
    }

    /// <summary>A move into a bag was asked for, and the windows may not show yet what came of it.</summary>
    private bool Pending(bool moving, long now)
    {
        if (moving) _movedAt = now;
        if (_asked != 0 && !_answered) (_askedAt, _answered) = (now, !moving);
        else if (moving) _asked = 0;   // refused, for by now something else is asked of it
        return _asked != 0 && now - _askedAt < AskMs;
    }

    /// <summary>What should hold it is on the screen without it, and that is no page whose items are still to come.</summary>
    private bool Bare(bool bare, long now, bool atOnce = false)
    {
        if (!bare) _bareAt = 0; else if (_bareAt == 0) _bareAt = now;
        return bare && (atOnce || now - _bareAt >= FillMs);
    }

    /// <summary>It is in <paramref name="bag"/>, or in none (0); a move that was asked for into that bag is done.</summary>
    private void Settle(uint bag, bool marked = false)
    {
        if (_asked == bag) _asked = 0;
        if (_bag != bag || marked) _bareAt = 0;
        (_bag, _marked, _left) = (bag, marked, false);
    }
}
