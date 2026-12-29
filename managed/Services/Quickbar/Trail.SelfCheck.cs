using System;
using System.Collections.Generic;
using CX.Framework;
using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>Off-device: whatever the player does with an item of the CapsLock set, its button keeps it as long as they have it and
/// lets it go once they do not and anything can tell. Oracle: a double of the server, which knows where the item is, and of what its
/// messages do to the client's copy of it (<c>HandleServerToPlayerUpdate_GuiRepository</c> @0x79e320, <c>_GuiInventory</c>
/// @0x79dd90, <c>_GuiContainer</c> @0x79ee90, <c>HandleServerToPlayerItemUpdate_Add</c> @0x79d740).</summary>
internal static class TrailCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "Trail.SelfCheck");
        Lives(check);
        FromTheBar(check);
        Between(check);
        Moves(check);
        if (check.Ok) log.Info("Trail.SelfCheck: passed");
    }

    private const uint Item = 0x80000031, BagA = 0x80000041, BagB = 0x80000042, Chest = 0x80000051, Trade = 1, Ground = 2, Gone = 3, Pack = 4, Worn = 5;   // not-an-offset: object ids
    private const int TickMs = 100, Pages = 3;
    private const long T0 = 1_000_000;

    /// <summary>One item, the server that has it, and the client's windows and copy of it.</summary>
    private sealed class World(Random dice, bool onBar)
    {
        private readonly List<(long Due, Action Do)> _due = new();
        /// <summary>The server: where the item is, on which page of the backpack; the windows it knows of, and what it has sent for each.</summary>
        public uint At;
        private int _page, _serverPage;
        private bool _serverInventory, _sentPack, _sentWorn, _sentIn, _toldTrade, _toldGround;
        private uint _serverOpen;
        /// <summary>The client: the inventory and the page it is on, the container that is open.</summary>
        public bool Inventory, Trading;
        private bool _deal;
        private long _tradeEnds;
        private int _shown;
        public uint Open;
        /// <summary>Its copy of the item, and on which grid the item is.</summary>
        private bool _mine, _contained, _traded, _onGrid, _inPack, _worn, _moving;
        private int _stamp, _seq, _cellPage;
        /// <summary>The last of it was used up in a closed bag, behind everybody's back: a look into that bag is due.</summary>
        private bool _drunk;
        private long _answeredAt = T0 - TickMs * 100;

        public long Now = T0;
        public Trail Trail = new(Item);
        public bool Lost;
        public string Story = "";

        public bool InHand => At is Pack or Worn or BagA or BagB;
        private bool Quiet => !Inventory && Open == 0 && !Trading;

        public Sight Sight => new(_worn, _mine && !_contained && !_traded ? _stamp : 0,
                                  !Inventory || _shown != _cellPage ? OnPage.Off : _inPack ? OnPage.There : OnPage.Gone, Old: false, _moving, _contained,
                                  !_onGrid ? InContainer.No : Open == Chest ? InContainer.Elsewhere : InContainer.OwnBag,
                                  Open is BagA or BagB ? Open : 0, BagGone: false, OnGameBar: false);

        /// <summary>What the client sends arrives in the order it was sent, and never within a tenth of a second.</summary>
        private void Later(Action what)
        {
            long due = Now + (1 + dice.Next(4)) * TickMs;
            foreach ((long earlier, _) in _due) due = Math.Max(due, earlier);
            _due.Add((due, what));
        }

        /// <summary>A tenth of a second: the server does what has reached it and tells what changed, and the set takes its look.</summary>
        public void Tick()
        {
            Now += TickMs;
            if (Trading && Now >= _tradeEnds)
            {
                Trading = false;
                if (At == Trade) (At, _page) = (_deal ? Gone : Pack, dice.Next(Pages));
            }
            for (int i = 0; i < _due.Count; i++)
                if (_due[i].Due <= Now) { Action act = _due[i].Do; _due.RemoveAt(i--); act(); }
            if (dice.Next(3) != 0) Tell();   // the windows are brought up to date now and then
            if (!Lost && Trail.See(Sight, Now) == Owner.Other) Lost = true;
            if (Lost || !Quiet) return;
            if (_drunk && Trail.Bag != 0) { PeekInto(Trail.Bag); _drunk = false; }
            if (Sought) LookEverywhere();
        }

        private bool Sought => Trail.Astray(Now) || Trail.Unplaced;

        public void Wait(int ticks) { for (int i = 0; i < ticks; i++) Tick(); }

        /// <summary>What an update does to the client's copy, its parts in any order.</summary>
        private void Tell()
        {
            _seq += dice.Next(2);   // other items come and go
            for (int first = dice.Next(3), k = 0; k < 3; k++)
                switch ((first + k) % 3)
                {
                    case 0:
                        bool pack = _serverInventory && At == Pack && _page == _serverPage;
                        if (pack && !_sentPack) (_mine, _contained, _traded, _stamp, _cellPage, _inPack) = (true, false, false, ++_seq, _page, Inventory && _shown == _page);
                        else if (_sentPack && !pack) (_mine, _inPack) = (false, false);
                        _sentPack = pack;
                        break;
                    case 1:
                        bool worn = _serverInventory && At == Worn;
                        if (worn && !_sentWorn) (_mine, _contained) = (true, false);
                        else if (_sentWorn && !worn) _mine = false;
                        (_sentWorn, _worn) = (worn, At == Worn);
                        break;
                    default:
                        bool inside = _serverOpen != 0 && At == _serverOpen;
                        if (inside && !_sentIn) (_mine, _contained, _stamp, _onGrid) = (true, true, 0, Open == _serverOpen);
                        else if (_sentIn && !inside) (_mine, _onGrid) = (true, false);
                        _sentIn = inside;
                        break;
                }
            if (At == Ground && !_toldGround) _contained = false;
            if (At == Trade && !_toldTrade) (_mine, _contained, _traded) = (dice.Next(2) == 0 || _mine, false, true);
            (_toldGround, _toldTrade) = (At == Ground, At == Trade);
        }

        /// <summary>A look into a closed bag: what is in it is seen as in an open one, and of what is not the trail is told.</summary>
        private void PeekInto(uint bag)
        {
            Now += 4 * TickMs;
            if (At == bag)
            {
                (_mine, _contained, _stamp) = (true, true, 0);
                Trail.See(Sight with { Shown = InContainer.OwnBag, Bag = bag }, Now);
            }
            else if (Trail.Bag == bag) Trail.NotThere();
            Trail.See(Sight, Now);
        }

        /// <summary>The set's look through the backpack and its bags, which ends where the item turns up.</summary>
        private void LookEverywhere()
        {
            _serverInventory = true;
            for (int p = 0; p < Pages && Sought; p++)
            {
                (_serverPage, _sentPack) = (p, false);
                Now += 4 * TickMs;
                Tell();
                Trail.See(Sight, Now);
            }
            (_serverInventory, _sentPack, _sentWorn) = (false, false, false);
            foreach (uint bag in new[] { BagA, BagB }) if (Sought) PeekInto(bag);
            Lost = Sought;
        }

        public void OpenInventory(int page)
        {
            (Inventory, _shown, _inPack) = (true, page, false);
            Later(() => (_serverInventory, _serverPage, _sentPack, _sentWorn) = (true, page, false, false));
        }

        public void CloseInventory()
        {
            Inventory = _inPack = false;
            Later(() => (_serverInventory, _sentPack, _sentWorn) = (false, false, false));
        }

        /// <summary>The server opens it, and the client's window comes with the first of what is in it.</summary>
        public void OpenContainer(uint which) => Later(() => (_serverOpen, _sentIn, Open, _onGrid) = (which, false, which, false));

        public void CloseContainer()
        {
            (Open, _onGrid) = (0, false);
            Later(() => { if (Open == 0) (_serverOpen, _sentIn) = (0, false); });
        }

        /// <summary>Put it somewhere to begin with, as the client has it when it was dragged from there.</summary>
        public void Begin(uint at)
        {
            At = at;
            _page = dice.Next(Pages);
            if (onBar) return;                                  // dragged off the game's own bar: nothing of it was ever shown
            if (at == Pack) { (Inventory, _shown, _serverInventory, _serverPage) = (true, _page, true, _page); }
            else (Open, _serverOpen) = (at, at);
            Tell();
            Trail.See(Sight, Now);
        }

        /// <summary>It can be dragged: it is on the screen, no move of it is under way, and nobody drags it twice in half a second.</summary>
        private bool InSight => !_moving && Now - _answeredAt >= 5 * TickMs
                                && (Inventory && (At == Pack && _sentPack && _shown == _page || At == Worn && _sentWorn) || _onGrid);

        /// <summary>Everything is closed; then the player leafs through the backpack and looks into both bags; and all is closed again.</summary>
        public void LookAround()
        {
            CloseInventory(); Wait(5); CloseContainer(); Wait(5); CloseContainer(); Wait(35);     // moves and trades come to their end
            for (int p = 0; p < Pages; p++) { OpenInventory(p); Wait(18); CloseInventory(); Wait(5); }
            foreach (uint bag in new[] { BagA, BagB }) { OpenContainer(bag); Wait(18); CloseContainer(); Wait(5); }
            Wait(10);
        }

        /// <summary>One thing a player may do, if it can be done now; the server takes its time, and refuses one move in eight.</summary>
        public void Act()
        {
            int what = dice.Next(16);
            bool takes = dice.Next(8) != 0;
            uint bag = dice.Next(2) == 0 ? BagA : BagB;
            uint from = At;
            void Move(uint to)
            {
                Story += $" {from & 0xff}>{to & 0xff}{(takes ? "" : " refused")}";   // not-an-offset: the last byte of an id
                _moving = true;
                Later(() => { (_moving, _answeredAt) = (false, Now); if (takes && At == from) (At, _page) = (to, dice.Next(Pages)); });
            }
            switch (what)
            {
                case 0 or 1: Story += " inv"; if (Inventory) CloseInventory(); else OpenInventory(dice.Next(Pages)); break;
                case 2 when Inventory:
                    Story += " page";
                    int p = dice.Next(Pages);
                    if (p == _shown) break;
                    (_shown, _inPack) = (p, false);
                    Later(() => (_serverPage, _sentPack) = (p, false));
                    break;
                case 3 or 4: Story += $" open {bag & 0xff}"; OpenContainer(bag); break;
                case 5: Story += " chest"; OpenContainer(Chest); break;
                case 6: Story += " close"; CloseContainer(); break;
                case 7 when At is Pack or BagA or BagB: Move(Worn); break;                                  // its own button
                case 8 when At == Worn: Move(Pack); break;
                case 9 or 10 when InSight && At != bag: Trail.Asked(bag, Now); Move(bag); break;              // onto a bag's icon, or into it
                case 11 when InSight && Open == Chest && At != Chest: Move(Chest); break;
                case 12 when InSight && Inventory && At != Pack: Move(Pack); break;
                case 13 when InSight && At != Worn: Move(dice.Next(2) == 0 ? Ground : Gone); break;           // dropped, or sold
                case 14 when InSight && At is Pack or BagA or BagB && !Trading && _onGrid | _sentPack:
                    Move(Trade);
                    Trading = true;
                    (_tradeEnds, _deal) = (Now + (10 + dice.Next(20)) * TickMs, dice.Next(2) == 0);
                    break;
                case 15 when At is BagA or BagB && Open != At && _serverOpen != At && _due.Count == 0: Story += " drunk"; (_drunk, At) = (true, Gone); break;
            }
        }
    }

    /// <summary>Long lives of one item, thousands of them: never off its button while the player has it, and off it, if not, once they
    /// have looked around.</summary>
    private static void Lives(Checker check)
    {
        const int lives = 6_000, acts = 14;
        int taken = 0, kept = 0, gone = 0;
        string first = "", second = "";
        for (int seed = 0; seed < lives; seed++)
        {
            var dice = new Random(seed);
            bool onBar = seed % 4 == 0;
            var w = new World(dice, onBar);
            uint start = seed % 3 == 0 ? BagA : Pack;
            w.Begin(start);
            for (int k = 0; k < acts && !w.Lost; k++) { w.Act(); w.Wait(dice.Next(14)); }
            if (!w.Lost) w.LookAround();
            if (!w.InHand) gone++;
            if (w.Lost && w.InHand && taken++ == 0) first = $"life {seed} from {start}{(onBar ? " on the bar" : "")}, now at {w.At}:{w.Story}";
            if (!w.Lost && !w.InHand && kept++ == 0) second = $"life {seed} from {start}{(onBar ? " on the bar" : "")}, now at {w.At}:{w.Story}";
        }
        check.Expect(taken == 0, $"a button never loses what the player still has ({taken} of {lives} times it did; {first})");
        check.Expect(kept == 0, $"nor keeps what is gone ({kept} of {gone} times it did; {second})");
        check.Expect(gone > lives / 4 && gone < lives * 3 / 4, $"the lives are worth looking at: {gone} of {lives} items are gone in the end");
    }

    /// <summary>An item dragged off the game's own bar, of which the client was never shown where it is: a look finds it.</summary>
    private static void FromTheBar(Checker check)
    {
        var w = new World(new Random(1), true);
        w.Begin(BagB);
        w.Wait(30);
        check.Expect(!w.Lost && w.Trail.Bag == BagB, "from a closed bag onto the set: the look finds the bag it is in");
        w = new World(new Random(2), true);
        w.Begin(Pack);
        w.Wait(30);
        check.Expect(!w.Lost && !w.Trail.InBag, "from the backpack: the look finds it");
        w = new World(new Random(3), false);
        w.Begin(Pack);
        w.CloseInventory();
        w.At = Gone;
        w.Wait(10);
        check.Expect(!w.Lost && !w.Trail.InBag, "what leaves the backpack with no window open goes unseen");
    }

    private static void Between(Checker check)
    {
        const long after = Trail.AfterMs;
        var item = new Trail(Item);
        Sight seen = new(false, 7, OnPage.Off, false, false, false, InContainer.No, 0, false, false), nowhere = seen with { Packed = 0 };
        check.Expect(item.See(seen, 1_000) == Owner.Player && item.See(nowhere, 2_000) == Owner.Unknown && !item.Astray(2_000 + after - 1), "an item between two places is not astray");
        check.Expect(item.See(nowhere, 2_000 + after) == Owner.Unknown && item.Astray(2_000 + after), "one nobody is known to have for half a second is");
        check.Expect(item.See(seen with { Packed = 8 }, 20_000) == Owner.Player && item.See(nowhere, 20_100) == Owner.Unknown && !item.Astray(20_100), "found again, it starts afresh");
        check.Expect(item.Unseen(20_100 + after) == Owner.Unknown && item.Astray(20_100 + after), "and one the client does not have is nobody's as well");
        var barred = new Trail(Item);
        check.Expect(barred.See(nowhere with { OnGameBar = true }, 1_000) == Owner.Player && !barred.InBag, "while the game's own bar holds it, the server answers for it");
    }

    /// <summary>What seldom comes up in a life: each of these ends otherwise when one rule is left out.</summary>
    private static void Moves(Checker check)
    {
        Sight packed = new(false, 7, OnPage.There, false, false, false, InContainer.No, 0, false, false), gone = packed with { Packed = 0, Page = OnPage.Gone };
        Sight inside = new(false, 0, OnPage.Off, false, false, true, InContainer.OwnBag, BagA, false, false);
        Trail Play(params (int Ms, Sight Seen)[] looks)
        {
            var t = new Trail(Item);
            t.See(looks[0].Seen, T0);
            t.Asked(BagB, T0 + 1);
            for (int i = 1; i < looks.Length; i++) t.See(looks[i].Seen, T0 + looks[i].Ms);
            return t;
        }
        check.Expect(Play((0, packed)).Here && !Play((0, packed), (100, packed with { Page = OnPage.Off })).Here && !Play((0, packed), (100, gone)).Here,
                     "what lies on the page that is on the screen is known to the last one, and nothing else in the backpack is");
        var ghost = new Trail(Item);
        check.Expect(ghost.See(packed with { Old = true }, T0) == Owner.Player && !ghost.Here, "nor what has been there since before the window opened: it is not taken away, but may be a ghost");
        check.Expect(Play((0, inside)).Here && !Play((0, inside), (100, inside with { Shown = InContainer.No, Bag = 0 })).Here, "nor in a bag, unless it is open");
        check.Expect(Play((0, packed), (100, packed with { Moving = true }), (300, gone)).InBag, "what leaves the backpack for a bag's icon is in the bag");
        check.Expect(!Play((0, packed), (100, packed with { Moving = true }), (300, packed), (800, packed with { Moving = true }), (900, gone)).InBag,
                     "not when the bag refused it, and it was sold half a second later");
        check.Expect(Play((0, inside), (100, inside with { Moving = true }), (300, inside with { Shown = InContainer.No }), (400, inside with { Shown = InContainer.No, Bag = 0 })).Bag == BagB,
                     "from the open bag into a closed one it is in that one");
        check.Expect(Play((0, inside), (100, inside with { Moving = true }), (200, inside with { Shown = InContainer.No, Bag = 0 })).Unplaced, "the bag closed before the answer, it is in the one or in the other");
        Sight turned = packed with { Page = OnPage.Off };
        check.Expect(Play((0, packed), (100, packed with { Moving = true }), (300, turned), (300 + (int)Trail.AskMs, turned)).Bag == BagB, "and with its page turned before the answer, where it was asked to go");
        check.Expect(new Trail(Item).See(inside with { Shown = InContainer.Elsewhere, Bag = 0 }, T0) == Owner.Other, "what a chest shows is the player's no more, at once");

        var t = new Trail(Item);
        t.See(inside, T0);
        Sight reopened = inside with { Shown = InContainer.No };
        check.Expect(t.See(reopened, T0 + 100) == Owner.Player && t.See(reopened with { Bag = 0 }, T0 + 200) == Owner.Player && t.InBag, "a bag opened once more is not empty before it has filled");
        Sight another = reopened with { Bag = BagB }, closed = reopened with { Bag = 0 };
        check.Expect(t.See(another, T0 + 300) == Owner.Player && t.See(another, T0 + 5_000) == Owner.Player && t.Bag == BagA && !t.Unplaced,
                     "what was seen in one bag is in that one, whatever another shows");
        check.Expect(t.See(closed with { Contained = false }, T0 + 5_100) == Owner.Unknown && !t.InBag && t.Bag == 0, "what lies on the ground is in no bag");

        // Its bag was looked into without a window, and it is not there; the next look finds it there after all.
        t = new Trail(Item);
        t.See(inside, T0); t.See(closed, T0 + 100);
        t.NotThere();
        check.Expect(t.See(closed, T0 + 200) == Owner.Unknown && !t.InBag && t.Bag == 0, "a look into its bag says when it is gone from there");
        check.Expect(t.See(inside, T0 + 900) == Owner.Player && t.See(closed, T0 + 1_000) == Owner.Player && t.Bag == BagA, "and when it is there again");
        check.Expect(t.See(closed with { BagGone = true }, T0 + 1_100) == Owner.Unknown && t.See(closed, T0 + 1_200) == Owner.Player && t.Bag == BagA, "what is in a bag goes with it, and comes back with it");

        // Put into a bag before anybody looked: the client knows that it is in one, and not in which.
        var some = new Trail(Item);
        bool stays = some.See(closed, T0) == Owner.Player && some.See(another, T0 + 100) == Owner.Player && some.See(another, T0 + 5_000) == Owner.Player;
        check.Expect(stays && some.Unplaced && some.Bag == 0, "a bag without it proves nothing while it may be in another");
        some.See(inside with { Bag = BagB }, T0 + 5_100);
        check.Expect(some.InBag && !some.Unplaced && some.Bag == BagB, "and once it was seen in one, that is its bag");
    }
}
