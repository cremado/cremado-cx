using System;
using CX.Framework;
using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>The player's backpack, and the bags in it, as <see cref="BagWalk"/> works on them, so the same look runs on the game and
/// on a self-check's double.</summary>
internal interface IBackpack
{
    /// <summary>Nobody is using what the server streams of it: every inventory window and container is closed.</summary>
    bool Free { get; }
    /// <summary>CX's inventory window is open. It asks for the page it shows when it opens.</summary>
    bool CxOpen { get; }
    /// <summary>The game's own window is open, alone or beside a container.</summary>
    bool GameOpen { get; }
    /// <summary>A container is open, a chest or a bag, beside whichever window.</summary>
    bool ContainerOpen { get; }
    /// <summary>The page the game's window is on, open or not. It asks for one only when the player picks another.</summary>
    int GamePage { get; }
    /// <summary>The items that came so far, and whether one of them came on <paramref name="page"/> after <paramref name="since"/>, or
    /// <paramref name="bag"/> itself did.</summary>
    int Seq { get; }
    bool Arrived(int page, int since);
    bool Came(uint bag, int since);
    /// <summary>The items that came so far of the bags peeked into.</summary>
    int PeekSeq { get; }
    /// <summary>The backpack page <paramref name="bag"/> lies on, -1 for none.</summary>
    int PageOf(uint bag);
    /// <summary>Nothing the player used of late can still open a container.</summary>
    bool Calm(long now);
    /// <summary>Have the server send the backpack and what is worn; have it send a page, whole, unless it is on that one already.</summary>
    void Open();
    void Turn(int page);
    /// <summary>Have it send what is in <paramref name="bag"/>, whole, with no window for it; 0: no more. To the server that is the one
    /// container the player has open: any other is closed.</summary>
    void Peek(uint bag);
    /// <summary>The player has a container open, which took the bag's place: the server knows, and is told nothing.</summary>
    void PeekOver();
    /// <summary>Have it stop, and take what came off the closed window again, as the game does at every close of its own. An
    /// open container is closed with it.</summary>
    void Close();
}

/// <summary>What a look goes through: the places wanted of it; those and every page of the backpack; or, after that, the bags wanted and once
/// more the pages that kept quiet.</summary>
internal enum LookKind { Wanted, Pages, Bags }

/// <summary>
/// A look through the backpack with no window, for what the server sends only when asked, page by page and bag by bag. The server
/// knows one current page per player and keeps it when the inventory closes. The game's window counts on that page being its own: when
/// it opens it asks for none, and it drops what comes for another. So however a look ends, <see cref="End"/> leaves the
/// server on the page that window is on, and <see cref="Rest"/> leaves the window as empty as its own close does. A bag it peeks
/// into is to the server the container the player has open, so it peeks only while none can be on its way, and stops before the
/// player uses anything (<see cref="Yield"/>).
/// </summary>
internal sealed class BagWalk(IBackpack bag)
{
    /// <summary>How long after a place's first item the rest of it is in; how long the answer of a page is waited for, which may be empty,
    /// and what is in a bag once the bag has come; and how long the bag, which always comes.</summary>
    private const long SettleMs = 250, QuietMs = 1_000, BusyMs = 5_000;
    /// <summary>The most bags looked into.</summary>
    public const int MostBags = 24;

    /// <summary>The places in the order they are asked for, a page by its number and a bag by its object id: each once, and those pages
    /// again that kept quiet. A page may be empty, or the server slow, and that one never sends a page it is taken off before it got round
    /// to it. Most are empty, so in a whole look the bags come before that. A bag is asked for together with the page it lies on: the server
    /// writes what is in it and then that page (<c>WriteGameObjUpdate_MajorGUIPanels_Inventory</c> @0xbb3ab0), so once the bag itself has
    /// come anew, all that is in it has.</summary>
    private readonly uint[] _places = new uint[2 * InventoryModel.Pages + MostBags];
    /// <summary>For a page the look has given up on, <see cref="Since"/> as it was when that was asked for; -1 for any other place.</summary>
    private readonly int[] _missed = new int[2 * InventoryModel.Pages + MostBags];
    private int _planned, _at, _once, _came, _peeked;
    /// <summary>The page the server is on as far as this look knows, -1 for unknown.</summary>
    private int _page;
    /// <summary>The pages that kept quiet in the last look at all of them and were not settled since, a bit for each; and those that came.</summary>
    private int _quiet, _full;
    private long _now, _askedAt, _cameAt;
    /// <summary>How long the answer of a page is waited for now: twice as long as the slowest took, longer still after one that came when the
    /// look had gone on, and shorter again after a look with neither.</summary>
    private long _quietMs = QuietMs;
    private bool _slow;
    /// <summary>The look is over and the server still sends, the way it does for an open window; and it is peeking into a bag.</summary>
    private bool _closing, _peeking;
    /// <summary>When the player last had a window or a container open.</summary>
    private long _openAt = -BusyMs;

    public bool Running { get; private set; }

    /// <summary>What the look goes through, or the last one went through.</summary>
    public LookKind Kind { get; private set; }

    /// <summary>A look may start: nobody is using what the server streams of the backpack, and what a window that has closed was sent is in.
    /// The last of that, one item come onto the page perhaps, would be taken for the page. Nor is a container on its way: one that opens over
    /// an open inventory leaves that open as it closes, and a look opens it.</summary>
    public bool Free { get; private set; }

    /// <summary>Now and then, whether a look runs or not, and before one starts.</summary>
    public void Heed(long now)
    {
        if (!bag.Free) _openAt = now;
        Free = now - _openAt >= _quietMs / 2 && bag.Calm(now);
    }

    /// <summary>A page kept quiet in the last look at all of them, or a bag on it did since, and no look into the bags has asked for it again and
    /// been answered; this one did.</summary>
    public bool AnyQuiet => _quiet != 0;
    public bool KeptQuiet(int page) => (_quiet >> page & 1) != 0;

    /// <summary>A look into bags may start: no container can be on its way, nor, on a slow line, the answer of a page asked for before,
    /// which would be taken for that of a bag on it.</summary>
    public bool MayPeek(long now) => bag.Calm(now) && (_quietMs == QuietMs || _cameAt != 0 || now - _askedAt >= 2 * _quietMs);

    /// <summary>How many places the look asked for.</summary>
    public int Looked => Math.Min(_at + 1, _once);

    /// <summary>The place asked for last: a bag, or a page (-1 for a bag).</summary>
    public bool IsBag => _places[_at] >= InventoryModel.Pages;
    public uint Bag => IsBag ? _places[_at] : 0;
    public int Page => IsBag ? -1 : (int)_places[_at];

    /// <summary><see cref="IBackpack.Seq"/> as it was when the place was asked for, and whether anything in it came since.</summary>
    public int Since { get; private set; }
    public bool Came => _cameAt != 0 && (!IsBag || bag.PeekSeq > _peeked);

    /// <summary>The server answers: something came of one of the look's places, and it has not fallen silent at a bag.</summary>
    public bool Answered => _came > 0;

    /// <summary>The place asked for last is empty. Of a page nothing came, twice, though the server answers, for one that is busy with
    /// other things empties nothing; a look at places wanted goes without that proof. A bag came without anything in it, or its page
    /// without the bag.</summary>
    public bool Empty => !Came && (IsBag ? _cameAt != 0 || bag.Arrived(_page, Since)
                                         : Kind == LookKind.Bags ? Answered : Kind == LookKind.Wanted && _at >= _once);

    /// <summary>Before <see cref="Start"/>: ask for <paramref name="page"/> ahead of those nobody wants in particular.</summary>
    public void Want(int page)
    {
        if ((uint)page < InventoryModel.Pages) Plan((uint)page);
    }

    /// <summary>Before <see cref="Start"/>: peek into <paramref name="oid"/>, a bag in the player's backpack.</summary>
    public void WantBag(uint oid)
    {
        if (oid >= InventoryModel.Pages) Plan(oid);
    }

    private void Plan(uint place)
    {
        if (Running || _planned >= InventoryModel.Pages + MostBags || Array.IndexOf(_places, place, 0, _planned) >= 0) return;
        _places[_planned++] = place;
    }

    /// <summary>Look at the places wanted, and with <see cref="LookKind.Pages"/> then at all the other pages. With a bag among them only
    /// when it <see cref="MayPeek"/>, and the bags come first: a page asked for before them may be late, and would be taken for that of a bag on
    /// it. Without one a page comes first that did before: when it does again, the server answers, and one that still keeps quiet is empty.</summary>
    public void Start(long now, LookKind kind)
    {
        if (Running) return;
        if (kind == LookKind.Bags && _planned == 0 && _quiet != 0 && _full != 0) Want(System.Numerics.BitOperations.TrailingZeroCount(_full));
        for (int p = 0; kind != LookKind.Wanted && p < InventoryModel.Pages; p++)
            if (kind == LookKind.Pages || KeptQuiet(p)) Want(p);
        if (kind == LookKind.Pages) _quiet = _full = 0;
        _now = now;
        if (_planned == 0) return;
        if (kind == LookKind.Wanted) { Array.Sort(_places, 0, _planned); Array.Reverse(_places, 0, _planned); }
        (Running, Kind, _closing, _once, _came, _page) = (true, kind, false, _planned, 0, -1);
        if (!_slow) _quietMs = Math.Max(QuietMs, _quietMs / 2);
        _slow = false;
        bag.Open();
        Ask(0, now);
    }

    /// <summary>Now and then while <see cref="Running"/>: true once the place asked for is in, or nothing of it has come for too
    /// long; <see cref="Next"/> then says how to go on. The moment a window or a container opens the look is over.</summary>
    public bool IsIn(long now)
    {
        _now = now;
        if (bag.CxOpen || bag.GameOpen) { End(); return false; }
        if (_cameAt == 0 && (IsBag ? bag.Came(Bag, Since) : bag.Arrived(Page, Since)))
        {
            (_cameAt, _came) = (now, _came + 1);
            if (now - _askedAt > _quietMs / 2) Slow(now - _askedAt);
        }
        for (int k = 0; k < _at; k++)
            if (_missed[k] >= 0 && bag.Arrived((int)_places[k], _missed[k])) { _missed[k] = -1; Slow(_quietMs); }
        // A bag with nothing in it yet: its page may have been on its way before, for a window that just closed say, and the answer is still to come.
        return _cameAt != 0 ? now - _cameAt >= (Came ? SettleMs : _quietMs) : now - _askedAt >= (IsBag ? BusyMs : _quietMs);
    }

    private void Slow(long ms) => (_quietMs, _slow) = (Math.Min(BusyMs, 2 * ms), true);

    /// <summary>The next place while something is still <paramref name="missing"/> and there is one, else the end.</summary>
    public void Next(bool missing, long now)
    {
        if (IsBag && !Came && !Empty)   // the server has nothing to say any more, and the look proves nothing; or the bag was the last on its page, and is gone
        {
            (missing, _came) = (false, 0);
            if (Kind == LookKind.Bags) _quiet |= 1 << _page;
        }
        if (!IsBag && !Came)
        {
            _missed[_at] = Since;
            if (Kind == LookKind.Pages) _quiet |= 1 << Page;
            else if (Kind == LookKind.Wanted && _at < _once) _places[_planned++] = _places[_at];
        }
        else if (!IsBag && Kind == LookKind.Pages) _full |= 1 << Page;
        if (!IsBag && Kind == LookKind.Bags && Answered) _quiet &= ~(1 << Page);
        if (missing && _at + 1 < _planned) Ask(_at + 1, now);
        else End();
    }

    /// <summary>End a running look, however far it got, with the server on the page the game's window is on. With a window or a
    /// container open what it streams is theirs from here, and so is the close to come.</summary>
    public void End()
    {
        if (!Running) return;
        (Running, _planned) = (false, 0);
        if (_peeking) { if (bag.ContainerOpen) bag.PeekOver(); else bag.Peek(0); }
        _peeking = false;
        if (bag.CxOpen) return;
        bool shut = !bag.GameOpen && bag.Calm(_now);
        if (shut) bag.Close();   // first, and then the page comes no more
        bag.Turn(bag.GamePage);
        if (shut) return;
        (_askedAt, _cameAt) = (_now, 0);
        _closing = !bag.GameOpen;
    }

    /// <summary>The player is about to use something: a chest, whose opening would be undone by the next peek or its end, or the very bag,
    /// which would close instead of open; and the inventory, had it been open before, would stay on the screen when that closes. The server
    /// learns first that nothing is open, unless something used before may still open.</summary>
    public void Yield(long now)
    {
        _now = now;
        End();
        Rest(now);
    }

    /// <summary>Now and then while no look runs: close what the last one opened, as soon as that cannot shut a container the
    /// player is about to see. Until then the server and the closed window stand as if it were open, so opening it is fine.</summary>
    public void Rest(long now)
    {
        if (!_closing || Running) return;
        if (!bag.CxOpen && !bag.GameOpen)
        {
            if (!bag.Calm(now)) return;
            bag.Close();
        }
        _closing = false;
    }

    private void Ask(int at, long now)
    {
        _at = at;
        _missed[at] = -1;
        if (_peeking) bag.Peek(0);   // as the window of the last one would, closing
        _peeking = IsBag;
        int page = IsBag ? Math.Max(0, bag.PageOf(Bag)) : Page;
        (Since, _peeked, _askedAt, _cameAt) = (bag.Seq, bag.PeekSeq, now, 0);
        if (IsBag) bag.Peek(Bag);
        if (_page < 0 || _page == page) bag.Turn(page == 0 ? 1 : 0);   // one it is on already it would not send
        _page = page;
        bag.Turn(page);
    }
}

/// <summary>The backpack of the game under way.</summary>
internal sealed class GameBackpack : IBackpack
{
    /// <summary>How long after the player used an object it may still open: they may have to walk to it first. And after a conversation what they
    /// chose in it: chests and crafting stations open that way on some servers.</summary>
    private const long WalkMs = 15_000, ChosenMs = 10_000;

    /// <summary>When the player last asked to use an object in the world or a bag, <see cref="Environment.TickCount64"/>.</summary>
    public long UsedAt = -WalkMs;

    /// <summary>It has opened: nothing else is on its way.</summary>
    public void Opened() => UsedAt = -WalkMs;

    /// <summary>A conversation is open, in CX's window or in the game's own; and what is chosen in it may open something.</summary>
    public static bool Talking => Dialog.DialogService.Showing || QuickbarNative.GameDialogOpen();
    public void Talks(long now) => UsedAt = Math.Max(UsedAt, now - WalkMs + ChosenMs);

    public bool Free => InventoryService.CanPeek && !GameOpen;
    public bool CxOpen => InventoryService.IsOpen;
    public bool GameOpen => InventoryNative.StockOpen(InventoryNative.MyPanel());
    public bool ContainerOpen => InventoryNative.ContainerMode(InventoryNative.MyPanel());
    public int GamePage => InventoryNative.StockPage(InventoryNative.MyPanel());
    public int Seq => InventoryNative.BagSeq;
    public bool Arrived(int page, int since) => InventoryNative.BagArrived(page, since);
    public bool Came(uint bag, int since) => InventoryNative.InBackpack(bag) > since;
    public int PeekSeq => InventoryNative.PeekSeq;
    public int PageOf(uint bag) => QuickbarNative.BackpackPage(bag);
    public bool Calm(long now) => now - UsedAt >= WalkMs;

    public void Open()
    {
        InventoryNative.Adopt();
        InventoryNative.Status(true);
    }

    public void Turn(int page) => InventoryNative.SelectPanel(page);
    public void Peek(uint bag) => InventoryNative.Peek(bag);
    public void PeekOver() => InventoryNative.PeekOver();

    public void Close()
    {
        // While CX has the inventory the closed window is not the player's, and its worn boxes are what CX shows beside a container.
        if (!InventoryKnobs.Enabled.V) InventoryNative.EmptyStock(InventoryNative.MyPanel());
        InventoryNative.Status(false);
    }
}
