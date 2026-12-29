using System;
using System.Collections.Generic;
using CX.Framework;
using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>Off-device: whenever the player opens the inventory, before, during or after a look through the backpack and its bags, it
/// shows what is on its page and nothing that is not, and no look closes a container. Oracle: a double of the server and the game's
/// window with the rules of their own code (server: a page change and a close both forget what was sent,
/// <c>CNWSPlayerInventoryGUI::SetPanel</c> @0xba00e0 and <c>SetOpen</c> @0xb9edf0, what is gone from the page it is on is told,
/// <c>WriteRepositoryUpdate</c> @0xbb1c00, one container is open at a time and using it again closes it,
/// <c>HandlePlayerToServerGuiContainerMessage</c> @0xb1bcc0, and what is in it is written before the page; client: an open sends the
/// status alone, <c>SetInventoryVisible</c> @0x68e760, a close empties the window, <c>HandleInventoryClose</c> @0x671ca0, and the grid
/// drops what is on another page, <c>AddItem</c> @0x6943f0).</summary>
internal static class BagWalkCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "BagWalk.SelfCheck");
        DoubleIsTrue(check);
        Opens(check);
        Leftovers(check);
        Containers(check);
        CxWindow(check);
        SwitchedOff(check);
        Finds(check);
        Bags(check);
        OnePage(check);
        Empties(check);
        SlowServer(check);
        SlowLine(check);
        Closing(check);
        if (check.Ok) log.Info("BagWalk.SelfCheck: passed");
    }

    /// <summary>Looks at every tenth of a second, as the set does; a look at every page and every bag is over long before the last.</summary>
    private const int Ticks = 90, TickMs = 100;
    private const long T0 = 1_000_000;
    private const int EmptyPage = 4;
    /// <summary>How soon after the player opens something the look must have left it alone, with its page in: they are watching.</summary>
    private const int SoonTicks = 3;
    /// <summary>The bags the player has, each an item of the page its first digit names, two of them on one, and the purse with nothing in
    /// it; and a chest.</summary>
    private const uint Sack = 12, Twin = 13, Purse = 23, Pouch = 51, Chest = 90;
    private static readonly uint[] AllBags = [Sack, Twin, Purse, Pouch];

    private sealed class BackpackDouble : IBackpack
    {
        private readonly int[] _seqOf = new int[InventoryModel.Pages];
        private readonly Dictionary<uint, int> _cameAt = new();
        private readonly HashSet<int> _sent = new(), _sentIn = new();
        /// <summary>The bag the client knows it is peeking into.</summary>
        private uint _peeked;

        /// <summary>What the player has, by page, and what is in each container; an item is a number.</summary>
        public readonly HashSet<int>[] Has = new HashSet<int>[InventoryModel.Pages];
        public readonly Dictionary<uint, HashSet<int>> In = new() { [Sack] = new() { 121, 122 }, [Twin] = new() { 131 }, [Purse] = new(), [Pouch] = new() { 511 }, [Chest] = new() { 901, 902 } };
        /// <summary>The server: sending, the page it is on, the container it holds open for the player, and whether that has a window.</summary>
        public bool Sending, HoldsWindow;
        public int Page;
        public uint Holds;
        /// <summary>What must never be: a container the player opened was closed, or their own use of a bag closed it.</summary>
        public bool ContainerLost;
        /// <summary>A container opened over an inventory the server took for open, though the player had no window: that stays when it closes.</summary>
        public bool OverOpen;
        /// <summary>The game's window: up, a container beside it, the page it is on and the items its two grids hold.</summary>
        public bool Window, Container;
        public int Shown;
        public readonly HashSet<int> Grid = new(), Inside = new();
        /// <summary>What came of the bags peeked into, each with the bag the client took it to be in.</summary>
        public readonly List<(uint Bag, int Item)> Peeped = new();
        /// <summary>The player has just used something in the world; and the set is switched off.</summary>
        public bool Busy, Off;
        /// <summary>The server does nothing for now: what it is asked meanwhile it does when it goes on, and tells only then.</summary>
        public bool Paused;
        /// <summary>For so many ticks what it tells is under way; and it gets round to telling after every single thing it is asked.</summary>
        public int Lag;
        public bool Split;
        private readonly Queue<(int Due, List<Action> News)> _mail = new();
        private int _tick;

        public BackpackDouble(int shown)
        {
            Shown = Page = shown;
            for (int p = 0; p < Has.Length; p++) Has[p] = p == EmptyPage ? new() : new() { p * 10 + 1, p * 10 + 2, p * 10 + 3 };
        }

        /// <summary>The window shows what is on its page, all of it and nothing else, and so does the container's.</summary>
        public bool Right => Grid.SetEquals(Has[Shown]) && (!Container || Holds != 0 && Inside.SetEquals(In[Holds]));

        public bool Free => !CxOpen && !GameOpen;
        public bool CxOpen { get; set; }
        public bool GameOpen => Window || Container;
        public bool ContainerOpen => Container;
        public int GamePage => Shown;
        public int Seq { get; private set; }
        public int PeekSeq => Peeped.Count;
        public bool Arrived(int page, int since) => _seqOf[page] > since;
        public bool Came(uint bag, int since) => _cameAt.GetValueOrDefault(bag) > since;
        /// <summary>As the client last heard, so that of a bag that is gone it still says so.</summary>
        public int PageOf(uint bag) => (int)bag / 10;
        public bool Calm(long now) => !Busy;

        public void Open() => Sending = true;

        public void Turn(int page)
        {
            if (page == Page) return;
            Page = page;
            _sent.Clear();
            if (Split) Tell();
        }

        public void Peek(uint which)
        {
            _peeked = which;
            if (which != 0 && !Has[which / 10].Contains((int)which)) which = 0;   // not a bag they carry
            if (which != Holds) Hold(which, window: false);
        }

        public void PeekOver() => _peeked = 0;

        public void Close()
        {
            Grid.Clear();
            if (!Sending) return;
            Sending = false;
            _sent.Clear();
            Hold(0, window: false);
        }

        private void Hold(uint which, bool window)
        {
            ContainerLost |= HoldsWindow && !window;
            (Holds, HoldsWindow) = (which, window);
            _sentIn.Clear();
        }

        /// <summary>The player uses a chest or a bag, and the server gets to it: it opens, or closes when it is the one that is open.</summary>
        public void Used(uint which)
        {
            OverOpen |= Sending && !Window;
            if (which == Holds) { ContainerLost = true; Holds = 0; }
            else Hold(which, window: true);
        }

        /// <summary>One update of the server's, and what it has sent comes in time. What is in a container comes no sooner than its window.</summary>
        public void Update()
        {
            _tick++;
            Tell();
            while (_mail.Count > 0 && _mail.Peek().Due <= _tick)
                foreach (Action come in _mail.Dequeue().News) come();
        }

        private void Tell()
        {
            if (Sending && !Paused) _mail.Enqueue((_tick + Lag, News(Page)));
        }

        private List<Action> News(int page)
        {
            var news = new List<Action>();
            if (Holds != 0 && (Container || !HoldsWindow))
                foreach (int item in In[Holds])
                    if (_sentIn.Add(item)) news.Add(() => { if (Container) Inside.Add(item); else if (_peeked != 0) Peeped.Add((_peeked, item)); });
            foreach (int item in new List<int>(_sent))
                if (!Has[page].Contains(item)) { _sent.Remove(item); news.Add(() => Grid.Remove(item)); }
            foreach (int item in Has[page])
                if (_sent.Add(item)) news.Add(() => { _seqOf[page] = _cameAt[(uint)item] = ++Seq; if (page == Shown) Grid.Add(item); });
            return news;
        }

        public void PlayerOpens() { Window = true; Open(); }

        /// <summary>The window of the container the server holds open comes up.</summary>
        public void ContainerShows() { Container = true; PlayerOpens(); }
    }

    /// <summary>Play a look at the pages and one into the bags, and at one page more, that find nothing, with <paramref name="at"/> given its
    /// say on every tick, and stop after tick <paramref name="last"/>.</summary>
    private static BackpackDouble Play(int shown, Action<BackpackDouble, BagWalk, int> at, int last = Ticks)
    {
        var bag = new BackpackDouble(shown);
        var walk = new BagWalk(bag);
        walk.Want(3);
        walk.Start(T0, LookKind.Pages);
        bool bags = false;
        for (int t = 0; t <= last; t++)
        {
            long now = T0 + t * TickMs;
            at(bag, walk, t);
            bag.Update();
            if (bag.Off) walk.End();
            else if (walk.Running && walk.IsIn(now)) walk.Next(missing: true, now);
            if (!walk.Running && !bags && !bag.Off && bag.Free && bag.Calm(now))
            {
                walk.Want(3);
                foreach (uint one in AllBags) walk.WantBag(one);
                walk.Start(now, LookKind.Wanted);
                bags = true;
            }
            walk.Rest(now);
        }
        return bag;
    }

    /// <summary>The double itself: a window opened on the server's page is right; one opened with the server left elsewhere is
    /// empty; one filled behind the player's back and not emptied shows what is long gone. A bag asked for twice in a row comes once, a
    /// chest is closed by a peek, and a bag peeked into by the player's own use of it.</summary>
    private static void DoubleIsTrue(Checker check)
    {
        var good = new BackpackDouble(2);
        good.PlayerOpens(); good.Update();
        var left = new BackpackDouble(2);
        left.Open(); left.Turn(5); left.Update(); left.Close();
        left.PlayerOpens(); left.Update();
        var stale = new BackpackDouble(2);
        stale.Open(); stale.Update(); stale.Turn(5); stale.Has[2].Remove(21); stale.Turn(2);
        stale.PlayerOpens(); stale.Update();
        check.Expect(good.Right && left.Grid.Count == 0 && stale.Grid.Contains(21), "the double shows an empty page, or a ghost, when it was left so");

        var twice = new BackpackDouble(2);
        twice.Open();
        twice.Peek(Sack); twice.Update(); twice.Peek(Sack); twice.Update();
        int once = twice.PeekSeq;
        twice.Peek(0); twice.Peek(Sack); twice.Update();
        var chest = new BackpackDouble(2);
        chest.Used(Chest); chest.ContainerShows(); chest.Update();
        bool shows = chest.Right && !chest.ContainerLost;
        chest.Peek(Sack);
        var own = new BackpackDouble(2);
        own.Peek(Sack); own.Used(Sack);
        check.Expect(once == 2 && twice.PeekSeq == 4 && shows && chest.ContainerLost && own.ContainerLost, $"and minds one container at a time ({once} and {twice.PeekSeq} came, the chest {shows}, {chest.ContainerLost}, {own.ContainerLost})");
    }

    private static void Opens(Checker check)
    {
        int bad = 0, first = -1;
        for (int shown = 0; shown < InventoryModel.Pages; shown++)
            for (int when = 0; when < Ticks - SoonTicks; when++)
            {
                BackpackDouble g = Play(shown, (bag, _, t) => { if (t == when) bag.PlayerOpens(); }, when + SoonTicks);
                if (g.Right && g.Page == shown && g.Sending && g.Holds == 0) continue;
                if (bad++ == 0) first = shown * 1000 + when;
            }
        check.Expect(bad == 0, $"the inventory shows its page whenever it is opened ({bad} times not, first on page {first / 1000} at tick {first % 1000})");

        BackpackDouble alone = Play(2, static (_, _, _) => { });
        check.Expect(alone.Page == 2 && !alone.Sending && alone.Grid.Count == 0 && alone.Holds == 0 && alone.PeekSeq == 4,
                     $"looks nobody disturbs leave things as a closed inventory does (page {alone.Page}, sending {alone.Sending}, {alone.Grid.Count} items in the window, bag {alone.Holds} open, {alone.PeekSeq} seen in bags)");
    }

    /// <summary>An item of the window's page is used up at any moment, and the inventory opened for the first time long after.</summary>
    private static void Leftovers(Checker check)
    {
        int ghosts = 0;
        for (int gone = 0; gone < Ticks; gone++)
        {
            BackpackDouble g = Play(2, (bag, _, t) => { if (t == gone) bag.Has[2].Remove(21); });
            g.PlayerOpens(); g.Update();
            if (!g.Right) ghosts++;
        }
        check.Expect(ghosts == 0, $"what was used up behind the closed window is not in it ({ghosts} times it was)");

        // Nor does anything come for it when the look is over, however the messages fall.
        var bag = new BackpackDouble(2) { Lag = 3, Split = true };
        var walk = new BagWalk(bag);
        walk.Want(5);
        walk.Start(T0, LookKind.Wanted);
        for (int t = 0; t < Ticks; t++)
        {
            bag.Update();
            if (walk.Running && walk.IsIn(T0 + t * TickMs)) walk.Next(missing: false, T0 + t * TickMs);
            walk.Rest(T0 + t * TickMs);
        }
        check.Expect(!bag.Sending && bag.Page == 2 && bag.Grid.Count == 0, $"and nothing comes for it after a look ({bag.Grid.Count} items did, server on page {bag.Page}, sending {bag.Sending})");
    }

    /// <summary>A container opened at any moment stays open, and so does one the player has asked for and the server has opened
    /// while the client knows nothing of it yet; be it the very bag the look is at.</summary>
    private static void Containers(Checker check)
    {
        foreach (uint which in new[] { Chest, Sack, Pouch })
        {
            int lost = 0, wrong = 0, over = 0;
            for (int when = 0; when < Ticks - 10; when++)
            {
                BackpackDouble g;
                if (which == Chest)   // a script of the server's opens it, unasked
                {
                    g = Play(2, (bag, _, t) => { if (t == when) { bag.Used(which); bag.ContainerShows(); } }, when + SoonTicks);
                    if (g.ContainerLost) lost++;
                    if (!g.Right || g.Page != 2) wrong++;
                }
                g = Play(2, (bag, walk, t) =>
                {
                    if (t == when) { walk.Yield(T0 + t * TickMs); bag.Busy = true; }   // the click
                    if (t == when + 4) bag.Used(which);                  // the server opens it
                    if (t == when + 6) bag.ContainerShows();             // the client hears of it
                }, when + 6 + SoonTicks);
                if (g.ContainerLost) lost++;
                if (g.OverOpen) over++;
                if (!g.Right || g.Page != 2) wrong++;
            }
            check.Expect(lost == 0 && wrong == 0 && over == 0, $"container {which} stays open, the backpack beside it is right, and closes with it ({lost} closed, {wrong} wrong, {over} times it was open before)");
        }

        var later = new BackpackDouble(2);
        var walk = new BagWalk(later);
        walk.Want(5);
        walk.Start(T0, LookKind.Wanted);
        bool early = false;
        for (int t = 0; t < Ticks; t++)
        {
            later.Busy = t < 60;
            later.Update();
            if (walk.Running && walk.IsIn(T0 + t * TickMs)) walk.Next(missing: false, T0 + t * TickMs);
            walk.Rest(T0 + t * TickMs);
            early |= later.Busy && !later.Sending;
        }
        check.Expect(!early && !later.Sending && later.Page == 2 && later.Grid.Count == 0, "and with nothing to open the look closes what it opened, only later");

        // The look is over and waits to close; the player opens the inventory first, and it stays theirs when nothing is left to wait for.
        int shut = 0;
        for (int when = 50; when < 75; when++)
        {
            BackpackDouble g = Play(2, (bag, _, t) => { bag.Busy = t < 80; if (t == when) bag.PlayerOpens(); });
            if (!g.Right || !g.Sending) shut++;
        }
        check.Expect(shut == 0, $"nor does it close an inventory opened meanwhile ({shut} times it did)");
    }

    /// <summary>CX's window asks for a page of its own as it opens, and from then on the page is its business.</summary>
    private static void CxWindow(Checker check)
    {
        int bad = 0;
        for (int when = 0; when < Ticks - SoonTicks; when++)
        {
            BackpackDouble g = Play(2, (bag, _, t) => { if (t == when) { bag.CxOpen = true; bag.Open(); bag.Turn(0); bag.Turn(5); } });
            if (g.Page != 5 || !g.Sending || g.Holds != 0) bad++;
        }
        check.Expect(bad == 0, $"CX's window keeps the page it asked for ({bad} times not)");
    }

    /// <summary>The set is switched off in the middle of a look: the inventory opened later is right.</summary>
    private static void SwitchedOff(Checker check)
    {
        int bad = 0;
        for (int when = 0; when < Ticks - SoonTicks; when++)
        {
            BackpackDouble g = Play(1, (bag, _, t) => bag.Off = t >= when, when + 1);
            bool rests = !g.Sending && g.Page == 1 && g.Holds == 0;
            g.PlayerOpens(); g.Update();
            if (!rests || !g.Right) bad++;
        }
        check.Expect(bad == 0, $"a look cut short leaves nothing behind ({bad} times it did)");
    }

    /// <summary>What is missing turns up: the look stops there, the pages wanted first having been asked for first.</summary>
    private static void Finds(Checker check)
    {
        var bag = new BackpackDouble(0);
        var walk = new BagWalk(bag);
        walk.Want(5); walk.Want(2); walk.Want(5); walk.Want(-1); walk.Want(InventoryModel.Pages);
        walk.Start(T0, LookKind.Pages);
        int on = -1;
        for (int t = 0; walk.Running && t < Ticks; t++)
        {
            bag.Update();
            long now = T0 + t * TickMs;
            if (!walk.IsIn(now)) continue;
            on = bag.Page;
            walk.Next(missing: on != 2, now);
        }
        walk.Rest(T0 + Ticks * TickMs);
        check.Expect(!walk.Running && on == 2 && walk.Looked == 2 && bag.Page == 0 && !bag.Sending,
                     $"found on the second page asked for, the look ends there (on page {on}, {walk.Looked} looked at, server on {bag.Page})");
    }

    /// <summary>Run <paramref name="walk"/> to its end, from tick <paramref name="t"/> on; what each bag held, and <c>-</c> for one that is
    /// called empty.</summary>
    private static string Peeks(BackpackDouble bag, BagWalk walk, ref int t, Action<int>? at = null, bool missing = true)
    {
        string story = "";
        for (int seen = bag.Peeped.Count; walk.Running && t < 10 * Ticks; t++)
        {
            at?.Invoke(t);
            bag.Update();
            long now = T0 + t * TickMs;
            if (!walk.IsIn(now)) continue;
            story += $" {walk.Bag}:";
            if (walk.Came) for (; seen < bag.Peeped.Count; seen++) story += bag.Peeped[seen].Bag == walk.Bag ? $"{bag.Peeped[seen].Item}," : "stray,";
            else story += walk.Empty ? "-" : "?";
            walk.Next(missing, now);
        }
        return story;
    }

    private static void Bags(Checker check)
    {
        const string all = " 12:121,122, 13:131, 23:- 51:511,";
        BagWalk Look(BackpackDouble of, LookKind kind, params uint[] bags)
        {
            var w = new BagWalk(of);
            w.WantBag(0); w.WantBag(InventoryModel.Pages - 1);
            foreach (uint one in bags) w.WantBag(one);
            w.Start(T0, kind);
            return w;
        }
        void Expect(string what, string got, string want, BackpackDouble of, BagWalk w, bool answered = true)
            => check.Expect(got == want && w.Answered == answered && !w.Running && of.Page == of.Shown && of.Holds == 0, $"{what}:{got} (answered {w.Answered}, server on page {of.Page}, bag {of.Holds} open)");

        var bag = new BackpackDouble(0);
        BagWalk walk = Look(bag, LookKind.Bags, Sack, Twin, Purse, Pouch, Sack);
        int t = 0;
        Expect("each bag tells what is in it, and one that is empty says so", Peeks(bag, walk, ref t), all, bag, walk);
        check.Expect(t <= 25 && walk.Looked == 4, $"all of it within two and a half seconds ({t} ticks, {walk.Looked} places)");
        walk.Rest(T0 + t * TickMs);
        check.Expect(!bag.Sending, "and closes what it opened");

        // At once again, as after a second use: the server was on the last bag before, and on its page.
        t = 0;
        walk.WantBag(Pouch); walk.Start(T0, LookKind.Wanted);
        Expect("the same bag asked for again tells again", Peeks(bag, walk, ref t), " 51:511,", bag, walk);

        t = 0;
        bag = new BackpackDouble(0);
        walk = Look(bag, LookKind.Bags, AllBags);
        Expect("what was missing is in the first", Peeks(bag, walk, ref t, missing: false), " 12:121,122,", bag, walk);

        // One that is gone, whatever the client believes: its page comes without it.
        t = 0;
        bag = new BackpackDouble(0);
        bag.Has[1].Remove((int)Sack);
        walk = Look(bag, LookKind.Bags, AllBags);
        Expect("a bag that is gone is empty, and the next is asked for", Peeks(bag, walk, ref t), all.Replace("121,122,", "-"), bag, walk);

        // Something else comes on the bag's page just after it was asked for: that is not its answer.
        t = 0;
        bag = new BackpackDouble(0);
        walk = Look(bag, LookKind.Wanted, Sack);
        bag.Has[1].Remove((int)Sack); bag.In[Sack].Clear();
        string early = Peeks(bag, walk, ref t, at => { if (at == 15) { bag.Has[1].Add((int)Sack); bag.In[Sack].Add(121); } });
        Expect("and one that comes later than the rest of its page is waited for", early, " 12:121,", bag, walk);

        // The player's own window was on the bag's page, and closed while that was under way: it is no answer either, and empties no bag.
        t = 0;
        bag = new BackpackDouble(1) { Lag = 10 };
        bag.PlayerOpens(); bag.Update();
        bag.Window = false; bag.Close();
        for (int k = 0; k < 8; k++) bag.Update();
        walk = Look(bag, LookKind.Wanted, Sack);
        Expect("a page that was under way before the look says nothing of a bag on it", Peeks(bag, walk, ref t), " 12:121,122,", bag, walk);

        // The server falls silent, at once or at the second bag: nothing is empty, and the look proves nothing.
        foreach (int from in new[] { 0, 4 })
        {
            t = 0;
            bag = new BackpackDouble(0);
            walk = Look(bag, LookKind.Bags, AllBags);
            string silent = Peeks(bag, walk, ref t, at => bag.Paused = at >= from);
            Expect($"a server that says nothing from tick {from} on", silent, from == 0 ? " 12:?" : " 12:121,122, 13:?", bag, walk, answered: false);
        }
    }

    /// <summary>The server pauses at any moment of the look, for up to a second and a half: what is there is found all the same, and
    /// nothing is taken to be in another bag.</summary>
    private static void SlowServer(Checker check)
    {
        int lost = 0, first = -1, mixed = 0;
        for (int from = 0; from < 60; from++)
            for (int ticks = 5; ticks <= 15; ticks += 5)
            {
                foreach (int item in new[] { 1, 31, 51 })
                {
                    var bag = new BackpackDouble(0);
                    var walk = new BagWalk(bag);
                    bool found = false;
                    int t = 0;
                    foreach (LookKind kind in new[] { LookKind.Pages, LookKind.Bags })
                    {
                        if (!found) walk.Start(T0 + t * TickMs, kind);
                        for (; walk.Running && t < 2 * Ticks; t++)
                        {
                            long now = T0 + t * TickMs;
                            bag.Paused = t >= from && t < from + ticks;
                            bag.Update();
                            if (!walk.IsIn(now)) continue;
                            found |= walk.Came && !walk.IsBag && bag.Has[walk.Page].Contains(item);
                            walk.Next(missing: !found, now);
                        }
                    }
                    if (found && !walk.Running) continue;
                    if (lost++ == 0) first = from * 100 + ticks;
                }
                var sacks = new BackpackDouble(0);
                var peek = new BagWalk(sacks);
                foreach (uint one in AllBags) peek.WantBag(one);
                peek.Start(T0, LookKind.Bags);
                int at = 0;
                if (Peeks(sacks, peek, ref at, t => sacks.Paused = t >= from && t < from + ticks) != " 12:121,122, 13:131, 23:- 51:511,") mixed++;
            }
        check.Expect(lost == 0, $"a server that pauses hides nothing ({lost} times it did, first a pause of {first % 100} ticks from tick {first / 100})");
        check.Expect(mixed == 0, $"nor does it mix up the bags ({mixed} times it did)");
    }

    /// <summary>What the server sends takes up to two seconds to come, longer than the answer of a page is waited for: all is found.</summary>
    private static void SlowLine(Checker check)
    {
        string wrong = "";
        for (int lag = 0; lag <= 20; lag++)
        {
            var bag = new BackpackDouble(0) { Lag = lag };
            var walk = new BagWalk(bag);
            var found = new HashSet<int>();
            string story = "";
            int t = 0;
            foreach (LookKind kind in new[] { LookKind.Pages, LookKind.Bags })
            {
                if (kind == LookKind.Bags)
                {
                    for (; !walk.MayPeek(T0 + t * TickMs); t++) bag.Update();
                    foreach (uint one in AllBags) walk.WantBag(one);
                }
                walk.Start(T0 + t * TickMs, kind);
                for (int seen = bag.Peeped.Count; walk.Running && t < 10 * Ticks; t++)
                {
                    bag.Update();
                    if (!walk.IsIn(T0 + t * TickMs)) continue;
                    if (walk.IsBag) { story += $" {walk.Bag}:"; for (; seen < bag.Peeped.Count; seen++) story += $"{bag.Peeped[seen].Item},"; }
                    else if (walk.Came) found.Add(walk.Page);
                    else if (walk.Empty && walk.Page != EmptyPage) wrong += $" {lag}: page {walk.Page} is not empty;";
                    walk.Next(missing: true, T0 + t * TickMs);
                }
                if (!walk.Answered) wrong += $" {lag}: no answer to {kind};";
            }
            if (found.Count != InventoryModel.Pages - 1) wrong += $" {lag}: {found.Count} pages found;";
            if (story != " 12:121,122, 13:131, 23: 51:511,") wrong += $" {lag}:{story};";
        }
        check.Expect(wrong.Length == 0, $"a slow line hides nothing (by its ticks:{wrong})");

        // It gets slower: an answer that took long gives the next ones longer, and none is missed the first time.
        var slower = new BackpackDouble(0) { Lag = 8 };
        var patient = new BagWalk(slower);
        patient.Start(T0, LookKind.Pages);
        string came = "";
        for (int t = 0; patient.Running && t < 10 * Ticks; t++)
        {
            slower.Update();
            if (!patient.IsIn(T0 + t * TickMs)) continue;
            came += patient.Came ? $" {patient.Page}" : " -";
            slower.Lag = 14;
            patient.Next(missing: true, T0 + t * TickMs);
        }
        check.Expect(came == " 0 1 2 3 - 5", $"and one that gets slower is given more time ({came})");
    }

    /// <summary>Something comes onto the page of the game's window, and the player closes that before it is in; what the server is asked then
    /// reaches it late as well. A look at the page starts as soon as it may: when it says that the page came, all that lies on it did.</summary>
    private static void Closing(Checker check)
    {
        string wrong = "";
        for (int lag = 0; lag <= 4; lag++)
        {
            var bag = new BackpackDouble(1) { Lag = lag };
            var walk = new BagWalk(bag);
            long now = T0;
            void Tick()
            {
                now += TickMs;
                bag.Update();
                walk.Heed(now);
            }
            bag.PlayerOpens();
            for (int k = 0; k < 10; k++) Tick();
            bool open = walk.Free;
            bag.Has[1].Add(14);
            Tick();
            bag.Window = false;
            bag.Close();
            bag.Paused = true;
            int waited = 0, missed = 0;
            for (; !walk.Free && waited < Ticks; waited++) Tick();
            walk.Want(1);
            walk.Start(now, LookKind.Wanted);
            for (int k = 1; !walk.IsIn(now) && k < Ticks; k++) { bag.Paused = k < 5; Tick(); }
            foreach (int item in bag.Has[1]) if (!bag.Came((uint)item, walk.Since)) missed++;
            if (open || waited > 10 || !walk.Came || missed > 0) wrong += $" {lag}: {missed} missed after {waited} ticks (free while open {open}, came {walk.Came});";
        }
        check.Expect(wrong.Length == 0, $"what was under way for a window that closed is not taken for its page (by the line's ticks:{wrong})");
    }

    /// <summary>In a whole look a page is called empty when nothing came of it twice, the second time after the bags, and only by a server that
    /// answers. With no bag and no quiet page there is nothing left to ask for.</summary>
    private static void Empties(Checker check)
    {
        var bag = new BackpackDouble(0);
        var walk = new BagWalk(bag);
        void Whole(string what, bool withBag, string want, int slow = -1)
        {
            string story = "";
            int t = 0;
            foreach (LookKind kind in new[] { LookKind.Pages, LookKind.Bags })
            {
                if (kind == LookKind.Bags && withBag) walk.WantBag(Sack);
                walk.Start(T0 + t * TickMs, kind);
                for (; walk.Running && t < 4 * Ticks; t++)
                {
                    if (slow >= 0) bag.Paused = kind == LookKind.Pages && walk.Page == slow;
                    bag.Update();
                    long now = T0 + t * TickMs;
                    if (!walk.IsIn(now)) continue;
                    story += (walk.IsBag ? " bag" : $" {walk.Page}") + (walk.Empty ? " empty" : "");
                    walk.Next(missing: true, now);
                }
                story += walk.Answered ? "" : " unanswered";
            }
            check.Expect(!walk.Running && story == want, $"{what}:{story}");
        }
        Whole("the page that kept quiet comes again after the bags", withBag: true, $" 0 1 2 3 4 5 bag {EmptyPage} empty");
        Whole("and so does one the server was too busy for, right after the bag that lies on it", withBag: true, $" 0 1 2 3 4 5 bag 1 {EmptyPage} empty", slow: 1);
        bag.Paused = true;
        Whole("a server that says nothing empties no page", withBag: false, " 0 1 2 3 4 5 unanswered 0 1 2 3 4 5 unanswered");
        Whole("nor does it say anything of a bag", withBag: true, " 0 1 2 3 4 5 unanswered bag unanswered");
        bag.Paused = false;
        bag.Has[EmptyPage].Add(41);
        Whole("a page that came is not asked for again", withBag: true, " 0 1 2 3 4 5 bag");
        Whole("and with no bag that is all", withBag: false, " 0 1 2 3 4 5");
        bag.Has[EmptyPage].Clear();
        bag.Has[0].Clear();
        Whole("with no bag, a page that came shows that the server answers", withBag: false, $" 0 1 2 3 4 5 1 0 empty {EmptyPage} empty");

        // The player opens the inventory while the look into the bags is at the first of them, or the server says nothing the second time either.
        foreach (bool opens in new[] { true, false })
        {
            bag = new BackpackDouble(0);
            walk = new BagWalk(bag);
            long now = T0;
            string Look(LookKind kind, int most = 4 * Ticks)
            {
                string story = "";
                walk.Start(now, kind);
                for (int t = 0; walk.Running && t < most; t++, now += TickMs)
                {
                    bag.Update();
                    if (!walk.IsIn(now)) continue;
                    story += walk.IsBag ? " bag" : $" {walk.Page}";
                    walk.Next(missing: true, now);
                }
                return story;
            }
            string first = Look(LookKind.Pages);
            if (opens) walk.WantBag(Sack);
            bag.Paused = !opens;
            string cut = Look(LookKind.Bags, opens ? 1 : 4 * Ticks);
            if (opens) { bag.PlayerOpens(); Look(LookKind.Bags, 2); bag.Window = false; bag.Close(); }
            bag.Paused = false;
            bool waits = !walk.Running && walk.KeptQuiet(EmptyPage);
            walk.WantBag(Sack);
            string again = Look(LookKind.Bags);
            check.Expect(waits && first == " 0 1 2 3 4 5" && cut == (opens ? "" : $" 0 {EmptyPage}") && again == $" bag {EmptyPage}" && !walk.AnyQuiet,
                         $"the page that kept quiet is not forgotten when {(opens ? "the look is cut short" : "nothing answers")} (first{first}, then{cut}, still waits {waits}, again{again}, any left {walk.AnyQuiet})");
        }

        // A bag that was the last on its page is gone, and nothing comes of either: the page is asked for next, and that empties it.
        bag = new BackpackDouble(0);
        bag.Has[EmptyPage].Add(1);
        bag.Has[5].Clear();
        walk = new BagWalk(bag);
        int at = 0;
        walk.WantBag(Sack); walk.WantBag(Pouch); walk.WantBag(Twin);
        walk.Start(T0, LookKind.Bags);
        string gone = Peeks(bag, walk, ref at);
        bool asks = walk.KeptQuiet(5) && !walk.Answered;
        walk.WantBag(Twin);
        walk.Start(T0 + at * TickMs, LookKind.Bags);
        gone += " |" + Peeks(bag, walk, ref at) + $" page {walk.Page} empty {walk.Empty}";
        check.Expect(asks && gone == " 12:121,122, 51:? | 13:131, 0:- page 5 empty True" && !walk.AnyQuiet, $"a bag that is gone with all that was on its page:{gone} (asks for the page {asks})");
    }

    /// <summary>A look at one page asks for no other, and tells a page with something on it from one where nothing came, which it
    /// asks for twice.</summary>
    private static void OnePage(Checker check)
    {
        foreach (int page in new[] { 0, 2, EmptyPage })
        {
            var bag = new BackpackDouble(0);
            var walk = new BagWalk(bag);
            walk.Start(T0, LookKind.Wanted);
            check.Expect(!walk.Running && !bag.Sending, "with no page wanted there is no look");
            walk.Want(page);
            walk.Start(T0, LookKind.Wanted);
            int asked = 0, others = 0;
            bool came = false;
            for (int t = 0; walk.Running && t < Ticks; t++)
            {
                bag.Update();
                long now = T0 + t * TickMs;
                if (!walk.IsIn(now)) continue;
                (asked, came) = (asked + 1, walk.Came);
                if (walk.Page != page || bag.Page != page) others++;
                walk.Next(missing: true, now);
            }
            check.Expect(asked == (page == EmptyPage ? 2 : 1) && others == 0 && came == (page != EmptyPage) && walk.Empty != came && walk.Looked == 1 && bag.Page == 0,
                         $"a look at page {page} alone (asked {asked} times, for others {others}, came {came}, empty {walk.Empty}, server on {bag.Page})");
        }

        // Two looks at the window's own page, the second before the first one's close: the server is on it already, and sends it anew.
        var again = new BackpackDouble(0) { Busy = true };
        var twice = new BagWalk(again);
        int full = 0;
        for (int look = 0; look < 2; look++)
        {
            twice.Want(0);
            twice.Start(T0, LookKind.Wanted);
            for (int t = 0; twice.Running && t < Ticks; t++)
            {
                again.Update();
                if (!twice.IsIn(T0 + t * TickMs)) continue;
                if (twice.Came) full++;
                twice.Next(missing: false, T0 + t * TickMs);
            }
            twice.Rest(T0 + Ticks * TickMs);
        }
        check.Expect(full == 2 && again.Sending, $"a page looked at twice comes twice ({full} times, still sending {again.Sending})");

        // After a look at everything, in which one page kept quiet, a look at another asks for that one only.
        var all = new BackpackDouble(0);
        var then = new BagWalk(all);
        string asks = "";
        foreach (LookKind kind in new[] { LookKind.Pages, LookKind.Wanted })
        {
            asks = "";
            then.Want(2);
            then.Start(T0, kind);
            for (int t = 0; then.Running && t < Ticks; t++)
            {
                all.Update();
                if (!then.IsIn(T0 + t * TickMs)) continue;
                asks += $" {then.Page}";
                then.Next(missing: true, T0 + t * TickMs);
            }
        }
        check.Expect(asks == " 2", $"and a look at one page after one at all of them asks for that page ({asks})");
    }
}
