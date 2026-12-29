using System;
using System.Collections.Generic;
using CX.Engine;
using CX.Framework;
using CX.Services.Inventory;

namespace CX.Services.Quickbar;

/// <summary>
/// What the CapsLock, Alt and Ctrl+Shift sets hold. The server keeps the game's 36 buttons and knows nothing of these thirty-six, so
/// CX keeps them itself, for each character, in <c>cx.cfg</c> (<c>quickbar.set4.*</c> to <c>quickbar.set6.*</c>): what the
/// player changes is saved as they change it, and a new panel is filled from there. An object id dies with the login, so an item
/// is found again by its <see cref="ItemMark"/> among those the server has sent; until it is there its slot stays empty and
/// waits. Nor does the server say when an item of theirs is used, sold or gone, as it does for its own buttons: that is followed
/// here, for all as one, since they share the backpack that is looked through.
/// </summary>
internal static class ExtraSet
{
    private sealed class ExtraSetState
    {
        public ExtenderLog? Log;
        /// <summary>The character, as the lines of <c>cx.cfg</c> name them, and as the game's own lines do.</summary>
        public string Who = "", Name = "";
        /// <summary>The character the sets are for, as an object: not the familiar they may possess.</summary>
        public uint Me;
        /// <summary>The sets that are on the bar: the CapsLock, Alt and Ctrl+Shift sets.</summary>
        public readonly bool[] On = new bool[Slots / QuickbarLayout.Slots];
        public readonly SavedSlot[] Saved = new SavedSlot[Slots];
        /// <summary>Each slot's line, as <c>cx.cfg</c> has it.</summary>
        public readonly string[] Line = new string[Slots];
        /// <summary>What each button held when last looked at.</summary>
        public readonly Held[] Seen = new Held[Slots];
        /// <summary>The slot is kept but not on its button, or only in part or by a stand-in; and, lost while playing, only the
        /// same item fills it.</summary>
        public readonly bool[] Waiting = new bool[Slots], Strict = new bool[Slots];
        /// <summary>The slot has waited since the whole look began; and one went by without the item it waits for: the next best may do now, and
        /// no other look is made for it, though news may still bring it.</summary>
        public readonly bool[] Asked = new bool[Slots], Vain = new bool[Slots];
        /// <summary>The item each button was sought for as the whole look began, 0 for none: one that went missing since may lie where the look
        /// had been by then. And the bags it has been through, for more may turn up with a page that was late.</summary>
        public readonly uint[] Hunted = new uint[Slots];
        public readonly List<uint> Been = new(BagWalk.MostBags);
        /// <summary>The bags there were as the last whole look that ran to its end was over: what waits in vain is in none of them.</summary>
        public readonly List<uint> Searched = new(BagWalk.MostBags);
        /// <summary>A line of the game's own has named the slot's item, and nobody has looked after it yet.</summary>
        public readonly bool[] Heard = new bool[Slots];
        /// <summary>The bare name of the bag that went with the slot's item, sold, dropped or put away; "" for none. When it comes back, so may
        /// that.</summary>
        public readonly string[] WentWith = new string[Slots];
        /// <summary>The bags to look into before anything else: what a slot has lost was in there, or something is that will do when nothing
        /// better turns up.</summary>
        public readonly List<uint> Beside = new(BagWalk.MostBags);
        /// <summary>What is on the button was put there from what was known of the backpack, which may be old: it was not seen since.</summary>
        public readonly bool[] Put = new bool[Slots];
        /// <summary>The uses of items the server was asked for and the game has written nothing of, on the set or not, in turn: which property
        /// of it, and when.</summary>
        public readonly List<(uint Item, int Property, long At)> Asks = new(MostAsks);
        public readonly Followed[] Items = new Followed[Slots], ItemsWere = new Followed[Slots];
        public long LookAt, FillAt, MarksAt, AgainAt, PausedTill;
        /// <summary>Fills since something last changed, and the inventory's counters at the last look.</summary>
        public int Tries, BagSeq, EquipSeq;
        /// <summary><see cref="InventoryNative.BagSeq"/> as the game's window was last closed.</summary>
        public int ShutSeq;
        /// <summary>The items that may fill a slot, and what tells each of them.</summary>
        public readonly uint[] Ids = new uint[MaxItems];
        public readonly ItemMark[] Marks = new ItemMark[MaxItems];
        /// <summary>The looks through the backpack and its bags, and whether one that was to find what is missing ran to its end, or none
        /// was needed: until then the item a slot waits for may still turn up. And whether that look is through with the pages, and
        /// only the bags are left.</summary>
        public readonly GameBackpack Bag = new();
        public readonly BagWalk Walk;
        public bool Looked, PagesDone;
        /// <summary>Something has arrived, and nobody has looked whether it is a bag.</summary>
        public bool Came;
        /// <summary>How many whole looks in a row the server has not answered at all; and it had nothing to say of a bag, which a look at
        /// everything has to clear up: the bag may be gone, and its page empty.</summary>
        public int Unanswered;
        public bool Unclear;
        /// <summary>When everything is looked through again after a whole look that nothing answered, 0 for never, and how long after the next
        /// such one.</summary>
        public long RetryAt, RetryMs;
        /// <summary>The items on the game's own buttons, two to a button.</summary>
        public readonly uint[] GameBar = new uint[2 * QuickbarNative.Buttons];

        public ExtraSetState() => Walk = new BagWalk(Bag);
    }

    /// <summary>A button's content less what its type does not use, and a hash of a macro's two strings: equal while nobody
    /// changed the button. The default is an empty one.</summary>
    private readonly record struct Held(QuickbarNative.Content Content, ulong Text);

    /// <summary>What is followed of the item, or pair, on one button.</summary>
    private struct Followed
    {
        public Trail First, Second;
        public int Param;
        /// <summary>It is looked for, or one of the pair is: nobody is known to have it, or it is in a bag and nobody knows which. And one of the
        /// game's own buttons holds it as well.</summary>
        public bool Sought, Barred;
        /// <summary>The property of it the server was last asked to use, and when; and when the game last wrote that the player lost
        /// something of its name.</summary>
        public int Property;
        public long UsedAt, LostAt;
        /// <summary>When the game last wrote that a use of it has come up.</summary>
        public long CameAt;
        /// <summary>When it is next looked whether a rest has given back what it had for the day, 0 for not said yet.</summary>
        public long DailyAt;
        /// <summary>The first one's number, and when each of the two is to be looked at.</summary>
        public Tally Count, Other;
    }

    private static readonly ExtraSetState _s = new();

    /// <summary>The buttons of all of them, the CapsLock set's twelve first, then the Alt set's.</summary>
    internal const int Slots = QuickbarNative.AllButtons - QuickbarNative.Buttons;
    /// <summary>The backpack's most, the worn slots, and the pairs on the game bar's buttons and on these.</summary>
    private const int MaxItems = InventoryModel.MaxItems + 20 + 2 * QuickbarNative.AllButtons;
    private const long LookMs = 100, MarksMs = 5_000, PauseMs = 30_000;
    /// <summary>How soon an item that just arrived is tried, and how often while a bag is open, whose items arrive unannounced.</summary>
    private const long NewsMs = 300, OpenBagMs = 1_000;
    /// <summary>How often a slot is tried with no news, and how many times before only news helps.</summary>
    private const long FirstRetryMs = 1_000, LastRetryMs = 30_000;
    private const int MostTries = 8;
    /// <summary>How long after the panel the backpack is looked through.</summary>
    private const long BagLookAfterMs = 1_000;
    /// <summary>So many whole looks without any answer are the server's fault, and are made again at once; after one more the backpack is empty,
    /// or the server hangs, as it may while somebody logs in: then again only after so long, twice as long each time.</summary>
    private const int MostUnanswered = 3;
    private const long FirstSilentMs = 20_000, LastSilentMs = 300_000;
    /// <summary>For so long a use, or a loss, may be why an item is not where it was.</summary>
    private const long LatelyMs = 30_000;
    /// <summary>How soon after the line of a use that of the loss comes, if the use has taken the item.</summary>
    private const long TakenMs = 3_000;
    /// <summary>How often what a rest gives back is looked at.</summary>
    private const long DailyMs = 120_000;
    private const int MostAsks = 16;
    /// <summary>How long a use that was asked for may take to come up: a key pressed over and over puts many in line.</summary>
    private const long AskMs = 60_000;
    /// <summary>How often the player may have everything looked through by pressing a button that is empty.</summary>
    private const long AgainMs = 10_000;
    /// <summary>The game's lines for an item the player loses and for one used that has a script of the server's, which does not name
    /// it (<c>Lost Item: &lt;CUSTOM0&gt;</c>, <c>&lt;CUSTOM0&gt; uses item's special power.</c>).</summary>
    private const uint LostItem = 10_469, SpecialPower = 53_220;   // not-an-offset: strrefs of dialog.tlk

    /// <summary>A new panel for <paramref name="who"/>, empty: everything kept for them waits to go on it.</summary>
    public static void Begin(ExtenderLog? log, string who, long now)
    {
        _s.Walk.End();
        (_s.Log, _s.Who, _s.Name, _s.Me) = (log, who, PlayerIdentity.CharacterName(), InventoryNative.PlayerId());
        for (int i = 0; i < Slots; i++)
        {
            _s.Line[i] = Bag(i).Get(Key(i)) ?? "";
            _s.Saved[i] = SavedSlot.Read(_s.Line[i]);
            Anew(i);
        }
        (_s.RetryAt, _s.RetryMs) = (0, FirstSilentMs);
        (_s.LookAt, _s.FillAt, _s.MarksAt, _s.AgainAt, _s.Tries, _s.Unanswered, _s.Unclear) = (now, now, now + MarksMs, now, 0, 0, false);
        _s.Asks.Clear();
        _s.Beside.Clear();
        LookAgain();
    }

    /// <summary>Button <paramref name="i"/> is empty, and what is kept for it waits to go on it, if its set is on the bar.</summary>
    private static void Anew(int i)
    {
        _s.Seen[i] = default;
        _s.Items[i] = default;
        _s.Waiting[i] = _s.On[i / QuickbarLayout.Slots] && _s.Saved[i].Type != 0;
        _s.Strict[i] = _s.Asked[i] = _s.Vain[i] = _s.Heard[i] = _s.Put[i] = false;
        _s.Hunted[i] = 0;
        _s.WentWith[i] = "";
    }

    /// <summary>Which of them are on the bar, while there is a panel. One that goes takes what it holds off its buttons, for nothing is looked
    /// for on behalf of buttons nobody sees; all of it stays kept, and goes on again when the set is back.</summary>
    public static void Show(bool caps, bool alt, bool ctrlShift, long now)
    {
        if (caps == _s.On[0] && alt == _s.On[1] && ctrlShift == _s.On[2]) return;
        Watch();   // what the player has just put on one that goes
        Turn(0, caps, now);
        Turn(1, alt, now);
        Turn(2, ctrlShift, now);
    }

    private static void Turn(int set, bool on, long now)
    {
        if (on == _s.On[set]) return;
        _s.On[set] = on;
        for (int i = set * QuickbarLayout.Slots, n = i + QuickbarLayout.Slots; i < n; i++)
        {
            if (!on) QuickbarNative.PutExtra(i, default, default);
            Anew(i);
        }
        if (!on) return;
        (_s.Tries, _s.FillAt) = (0, now);
        LookAgain();
    }

    private static KnobBag Bag(int i) => QuickbarKnobs.Saved[i / QuickbarLayout.Slots];

    private static string Key(int i) => $"{Bag(i).Prefix}.{_s.Who}.s{i % QuickbarLayout.Slots + 1}";

    /// <summary>Once an in-game frame while one of the sets is shown.</summary>
    public static void Tick(long now)
    {
        if (now < _s.LookAt) return;
        _s.LookAt = now + LookMs;
        if (now < _s.PausedTill) { Rest(now); return; }
        if (!_s.Bag.GameOpen) _s.ShutSeq = InventoryNative.BagSeq;
        Watch();
        if (InventoryNative.PlayerId() != _s.Me) { Rest(now); return; }   // possessing a familiar, whose pack this is not
        Follow(now);
        Heed(now);
        News(now);
        if (now >= _s.FillAt && Waits(itemsOnly: false)) Fill(now);
        if (now >= _s.MarksAt) { _s.MarksAt = now + MarksMs; FreshenMarks(); }
        LookAtBackpack(now);
    }

    /// <summary>Once an in-game frame while none of the sets is shown: a look under way ends, for nothing would go on with it.</summary>
    public static void Rest(long now)
    {
        _s.Walk.End();
        _s.Walk.Rest(now);
    }

    /// <summary>Something went wrong in <see cref="Tick"/>: end what is under way, and begin again later.</summary>
    public static void Pause(long now)
    {
        _s.PausedTill = now + PauseMs;
        _s.Walk.End();
    }

    // ---- what the player and the game change ----

    /// <summary>Save what the player has changed since the last look.</summary>
    public static void Watch()
    {
        for (int i = 0; i < Slots; i++)
        {
            Held now = Look(i);
            if (now == _s.Seen[i]) continue;
            Beside(_s.Items[i].First.Bag);   // what the player took off may do for a slot that waits
            (_s.Tries, _s.FillAt) = (0, 0);
            _s.Seen[i] = now;
            _s.Waiting[i] = _s.Strict[i] = _s.Put[i] = false;
            Remember(i);
        }
    }

    /// <summary>The game has just worked on the panel (<see cref="ExtraPanel"/>): what differs since <see cref="Watch"/> is its
    /// doing and changes nothing kept. A slot it took an item off waits for that same item, or more of them.</summary>
    public static void Refreshed()
    {
        for (int i = 0; i < Slots; i++)
        {
            Held was = _s.Seen[i], now = Look(i);
            if (now == was) continue;
            _s.Seen[i] = now;
            bool lost = now.Content.Type == 0 || was.Content.Item2 != 0 && now.Content.Item2 == 0;
            if (!lost || _s.Saved[i].Type == 0) continue;
            Await(i, Environment.TickCount64);
            LookAgain();   // more of them may lie anywhere
        }
    }

    /// <summary>Slot <paramref name="i"/> lost its item while playing: only the same one, or more of them, fills it again.</summary>
    private static void Await(int i, long now)
    {
        (_s.Waiting[i], _s.Strict[i], _s.Asked[i], _s.Vain[i]) = (true, true, false, false);
        (_s.Tries, _s.FillAt) = (0, now + NewsMs);
        uint bag = _s.Items[i].First.Bag;
        _s.WentWith[i] = bag != 0 && InventoryNative.InBackpack(bag) == 0 ? ItemMark.Bare(InventoryNative.Name(bag)).ToString() : "";
        Beside(bag);
    }

    private static void Beside(uint bag)
    {
        if (bag != 0 && _s.Beside.Count < BagWalk.MostBags && !_s.Beside.Contains(bag)) _s.Beside.Add(bag);
    }

    private static Held Look(int i)
    {
        IntPtr p = QuickbarNative.Button(QuickbarNative.Buttons + i);
        if (p == IntPtr.Zero) return default;
        QuickbarNative.Content c = Plain(QuickbarNative.Take(p));
        return new Held(c, c.Type == QuickbarNative.TypeCommandLine ? RustHost.QuickbarCommandSig(p) : 0);
    }

    /// <summary><paramref name="c"/> with every field its type does not use at zero, whatever the button held there before.</summary>
    internal static QuickbarNative.Content Plain(in QuickbarNative.Content c)
    {
        bool item = c.Type == QuickbarNative.TypeItem;
        bool param = item || c.Type is 3 or 4 or 8 or 0xa or 0x25 or QuickbarNative.TypeAssociate or 0x2a or 0x2b;   // not-an-offset: CGuiQuickButton type enum
        return new QuickbarNative.Content(c.Type, item && QuickbarNative.HasItem(c.Item) ? c.Item : 0, item && QuickbarNative.HasItem(c.Item2) ? c.Item2 : 0,
                                          param ? c.Param : 0, c.Type is QuickbarNative.TypeSpell or QuickbarNative.TypeSla ? c.Spell : 0,
                                          c.Type == QuickbarNative.TypeAssociate ? c.Target : 0);
    }

    /// <summary>Keep what slot <paramref name="i"/> holds now; nothing, for a type that means nothing after a login or an item
    /// the game has not told the name of.</summary>
    private static void Remember(int i)
    {
        QuickbarNative.Content c = _s.Seen[i].Content;
        SavedSlot was = _s.Saved[i];
        QuickbarNative.Macro m = c.Type == QuickbarNative.TypeCommandLine ? QuickbarNative.TakeMacro(QuickbarNative.Button(QuickbarNative.Buttons + i)) : default;
        ItemMark item = Mark(c.Item, was.Item);
        _s.Saved[i] = SavedSlot.Keeps(c.Type) && (c.Type != QuickbarNative.TypeItem || !item.IsNone)
            ? new SavedSlot(c.Type, c.Param, c.Spell, item, Mark(c.Item2, was.Item2), m.Label, m.Command)
            : default;
        string line = _s.Saved[i].Write();
        if (line == _s.Line[i]) return;
        _s.Line[i] = line;
        Bag(i).Set(Key(i), line.Length == 0 ? null : line);
    }

    /// <summary>The mark of <paramref name="oid"/>. While the item is worn it keeps the cell it had: that is where it goes back to.</summary>
    private static ItemMark Mark(uint oid, in ItemMark was)
    {
        ItemMark now = ItemMark.Of(oid);
        return now.X < 0 && was.Is(now) ? now with { X = was.X, Y = was.Y } : now;
    }

    /// <summary>Items move, change colour or are named anew while they sit on a set: keep them as they are now. Never a
    /// stand-in's mark, whose slot still waits for the item it is kept for.</summary>
    private static void FreshenMarks()
    {
        for (int i = 0; i < Slots; i++)
        {
            QuickbarNative.Content c = _s.Seen[i].Content;
            if (c.Item == 0 || _s.Waiting[i] || ItemMark.Of(c.Item).IsNone || c.Item2 != 0 && ItemMark.Of(c.Item2).IsNone) continue;
            Remember(i);
        }
    }

    // ---- what becomes of the items on it ----

    /// <summary>What the game's own buttons hold, which the server keeps true.</summary>
    private static void ReadGameBar()
    {
        IntPtr panel = QuickbarNative.Panel();
        for (int b = 0; b < QuickbarNative.Buttons; b++)
        {
            IntPtr p = QuickbarNative.Button(panel, b);
            QuickbarNative.Content c = p == IntPtr.Zero ? default : Plain(QuickbarNative.Take(p));
            (_s.GameBar[2 * b], _s.GameBar[2 * b + 1]) = (c.Item, c.Item2);
        }
    }

    private static bool OnGameBar(uint oid) => oid != 0 && Array.IndexOf(_s.GameBar, oid) >= 0;

    /// <summary>What a button holds now for the first time: what was known of it on another button of the sets stays known, and so do the uses
    /// asked for lately, that may still come up.</summary>
    private static Followed Newly(in QuickbarNative.Content c, long now)
    {
        for (int i = 0; c.Item != 0 && i < Slots; i++)
            if (Holds(_s.ItemsWere[i], c)) return _s.ItemsWere[i];
        var f = new Followed { First = TrailOf(c.Item), Second = TrailOf(c.Item2), Param = c.Param };
        if (c.Item == 0) return f;
        Count(ref f, now);
        foreach ((uint item, int property, long at) in _s.Asks)
            if (item == c.Item && now - at < AskMs) Asked(ref f, property, at);
        return f;
    }

    private static bool Holds(in Followed f, in QuickbarNative.Content c) => f.First.Oid == c.Item && f.Second.Oid == c.Item2 && f.Param == c.Param;

    private static Trail TrailOf(uint oid)
    {
        if (oid == 0) return default;
        for (int i = 0; i < Slots; i++)
        {
            if (_s.ItemsWere[i].First.Oid == oid) return _s.ItemsWere[i].First;
            if (_s.ItemsWere[i].Second.Oid == oid) return _s.ItemsWere[i].Second;
        }
        return new Trail(oid);
    }

    /// <summary>What is in the bag peeked into is seen in it. What is not there yet may still come: <see cref="Settle"/> says when not.</summary>
    private static Owner Whose(ref Trail t, uint bag, long now)
    {
        CNWCItem item = QuickbarNative.Item(t.Oid);
        if (item.IsNull) return t.Unseen(now);
        bool contained = item.InContainer != 0;
        InContainer shown = contained ? InventoryNative.InOpenContainer(t.Oid) : InContainer.No;
        if (bag == 0 && shown == InContainer.OwnBag) bag = InventoryNative.Peeked;
        uint home = t.Bag;   // what is in it goes where it goes
        bool gone = home != 0 && InventoryNative.InBackpack(home) == 0;
        if (gone && InventoryNative.InOpenContainer(home) == InContainer.Elsewhere) shown = InContainer.Elsewhere;
        int packed = InventoryNative.InBackpack(t.Oid);
        return t.See(new Sight(item.EquippedBy == _s.Me, packed, InventoryNative.PageOf(t.Oid), packed <= _s.ShutSeq, item.Ghost != 0, contained,
                               shown, bag, gone, OnGameBar(t.Oid)), now);
    }

    /// <summary>What somebody else has now leaves its button; what nobody is known to have is looked for; what there are fewer
    /// of shows its new number.</summary>
    private static void Follow(long now)
    {
        ReadGameBar();
        _s.Items.CopyTo(_s.ItemsWere, 0);
        uint bag = InventoryNative.OpenBag();
        for (int i = 0; i < Slots; i++)
        {
            QuickbarNative.Content c = _s.Seen[i].Content;
            ref Followed f = ref _s.Items[i];
            if (!Holds(f, c))
            {
                f = Newly(c, now);
                if (_s.Put[i]) Doubt(ref f, now - Tally.DoubtMs);   // due at once
            }
            if (c.Item == 0) continue;
            bool barred = OnGameBar(c.Item) || OnGameBar(c.Item2);
            if (f.Barred && !barred) Doubt(ref f, now - Tally.DoubtMs);   // the server empties its own button of what is gone, and says no more of it
            f.Barred = barred;
            bool missed = f.First.Missed || f.Second.Missed;
            Owner one = Whose(ref f.First, bag, now), two = c.Item2 == 0 ? Owner.Player : Whose(ref f.Second, bag, now);
            if (one == Owner.Other || two == Owner.Other) { Lose(i, now); LookAgain(); continue; }   // more of them may lie anywhere
            if (missed && !f.First.Missed && !f.Second.Missed) Doubt(ref f, now);
            if ((one == Owner.Unknown || two == Owner.Unknown) && Lately(f.LostAt, now)) { Lose(i, now); LookAgain(); continue; }
            bool sought = Sought(f, now);
            if (sought && !f.Sought) LookAgain();
            f.Sought = sought;
            if (f.First.Astray(now) && f.Count.Spent) Lose(i, now);   // the last one was used, and it left the page that is open
            else Count(ref f, now);
        }
    }

    private static bool Sought(in Followed f, long now) => Sought(f.First, now) || Sought(f.Second, now);

    /// <summary>For what one of the game's own buttons holds as well the server answers, in whichever bag it is.</summary>
    private static bool Sought(in Trail t, long now) => t.Astray(now) || t.Unplaced && !OnGameBar(t.Oid);

    private static bool Lately(long at, long now) => at != 0 && now - at < LatelyMs;

    private static void Doubt(ref Followed f, long now)
    {
        f.Count.Doubt(now);
        f.Other.Doubt(now);
    }

    private static void LookAgain() => _s.Looked = _s.PagesDone = false;

    private static void Count(ref Followed f, long now)
    {
        CNWCItem item = QuickbarNative.Item(f.First.Oid);
        if (item.IsNull) return;
        QuickbarNative.Supply s = QuickbarNative.SupplyOf(item, f.Param);
        int size = f.Count.Correction(s);
        if (size > 0) { item.StackSize = size; s = QuickbarNative.SupplyOf(item, f.Param); }
        if (f.Count.Take(s, f.First.Here, now)) ExtraPanel.RefreshCount(f.First.Oid);
        f.Other.Take(new QuickbarNative.Supply(-1, 1, 0, false, false), f.Second.Here, now);
    }

    /// <summary>The player no longer has the item on button <paramref name="i"/>: empty it, as the game does with its own. Not when they have put
    /// something else there since <see cref="Watch"/>.</summary>
    private static void Lose(int i, long now)
    {
        if (Look(i) != _s.Seen[i]) return;
        QuickbarNative.PutExtra(i, default, default);
        _s.Seen[i] = Look(i);
        if (_s.Saved[i].Type != 0) Await(i, now);
        _s.Items[i] = default;
    }

    /// <summary>The player has pressed button <paramref name="i"/>, on any other bar if there is none such here. An empty one that waits for its
    /// item has it looked for again: they press it because they have it.</summary>
    public static void Pressed(int i, long now)
    {
        if ((uint)i >= Slots || !_s.Waiting[i] || _s.Seen[i].Content.Type != 0 || now < _s.AgainAt) return;
        _s.AgainAt = now + AgainMs;
        _s.Vain[i] = false;
        LookAgain();
    }

    /// <summary>The server was asked to use <paramref name="oid"/> through its property <paramref name="property"/>, whatever button, menu
    /// or target it was asked from.</summary>
    public static void Used(uint oid, int property, long now)
    {
        if (_s.Asks.Count == MostAsks) _s.Asks.RemoveAt(0);
        _s.Asks.Add((oid, property, now));
        for (int i = 0; i < Slots; i++)
            if (_s.Items[i].First.Oid == oid) Asked(ref _s.Items[i], property, now);
    }

    private static void Asked(ref Followed f, int property, long at)
    {
        f.Count.Used(at);
        (f.Property, f.UsedAt) = (property, at);
    }

    /// <summary>The server is about to be asked to use <paramref name="oid"/>, an object in the world or a bag, which may open. The one that
    /// is open it closes, and nothing else comes of that.</summary>
    public static void UsedObject(uint oid, long now)
    {
        if (oid == InventoryNative.OpenContainer()) return;
        _s.Walk.Yield(now);
        _s.Bag.UsedAt = now;
    }

    /// <summary>The server was asked to move <paramref name="oid"/>, or to take it off, into <paramref name="to"/>, which matters for the
    /// player's backpack and a bag in it. The game writes no line of what comes out of a chest or a crafting station: afterwards there may be
    /// more of what a button has, or what an empty one waits for, which may also be in a bag that is moved.</summary>
    public static void Moved(uint oid, uint to, long now)
    {
        CNWCItem bag = QuickbarNative.Item(to);
        if (bag.IsNull ? to == InventoryNative.OpenContainer() : bag.Possessor != _s.Me && bag.Possessor != InventoryModel.Invalid) return;   // a chest, or a companion's bag
        ItemMark moved = ItemMark.Of(oid);
        bool holds = QuickbarNative.IsBag(oid);
        for (int i = 0; i < Slots; i++)
        {
            ref Followed f = ref _s.Items[i];
            bool like = _s.Saved[i].Item.Is(moved) || _s.Saved[i].Item2.Is(moved);
            if (_s.Waiting[i] ? like || holds : like && f.First.Oid != oid) _s.Heard[i] = true;
            if (bag.IsNull) continue;
            if (_s.Waiting[i] && like) Beside(to);
            if (f.First.Oid == oid) f.First.Asked(to, now);
            if (f.Second.Oid == oid) f.Second.Asked(to, now);
        }
    }

    /// <summary>The game wrote <paramref name="line"/>, as a message of the server's told it to. It names an item the player gets or
    /// loses, and with the inventory closed that is all the client hears of it, or of a stack it went onto; and it names the player as a
    /// use of an item comes up. The game's own buttons change at these very moments, by messages that are for them alone; so do these. A
    /// line does not say which item it means, and may not even name it: it is taken to be the one that was asked for first, for the server
    /// does things in turn, and the look that follows puts right what that gets wrong.</summary>
    public static void Read(string line, long now)
    {
        ReadOnlySpan<char> said = ItemMark.Bare(line);
        int used = -1;
        bool lost = false;
        for (int i = 0; i < Slots; i++)
        {
            if (_s.Waiting[i] && ItemMark.Names(said, _s.WentWith[i], _s.Name)) _s.Heard[i] = true;   // the bag is back, perhaps
            if (!_s.Saved[i].Item.NamedIn(said, _s.Name) && !_s.Saved[i].Item2.NamedIn(said, _s.Name)) continue;
            _s.Heard[i] = true;
            ref Followed f = ref _s.Items[i];
            if (f.First.Oid == 0) continue;
            if (lost || (lost = Says(line, LostItem))) f.LostAt = now;
            if (ItsOwn(f, now) && (used < 0 || f.UsedAt < _s.Items[used].UsedAt)) used = i;
        }
        if (lost) { if (used >= 0) UsedUp(used, now); return; }
        if (Says(line, LostItem)) { LostBag(said, now); return; }

        while (_s.Asks.Count > 0 && now - _s.Asks[0].At >= AskMs) _s.Asks.RemoveAt(0);
        if (_s.Asks.Count == 0 || _s.Name.Length == 0 || !line.Contains(_s.Name, StringComparison.Ordinal)) return;
        uint item = CameUp(line, said);
        for (int i = 0; item != 0 && i < Slots; i++)
            if (_s.Items[i].First.Oid == item) { TakeOne(i, now); return; }   // on whichever other button it is as well
    }

    /// <summary>A loss of its name is likely its own: a use of it has just come up, or, where the game writes nothing of that as of a healing
    /// kit's, was asked for. Any other may as well be that of a namesake somewhere, and only a look tells.</summary>
    private static bool ItsOwn(in Followed f, long now) => now - f.CameAt < TakenMs || !f.Count.Told && f.Count.Uses.Owes && Lately(f.UsedAt, now);

    /// <summary>The player has lost what <paramref name="said"/> names: a bag perhaps, with something of the set in it.</summary>
    private static void LostBag(ReadOnlySpan<char> said, long now)
    {
        for (int i = 0; i < Slots; i++)
        {
            ref Followed f = ref _s.Items[i];
            foreach (uint bag in (ReadOnlySpan<uint>)[f.First.Bag, f.Second.Bag])
                if (bag != 0 && ItemMark.Names(said, ItemMark.Bare(InventoryNative.Name(bag)), _s.Name)) (_s.Heard[i], f.LostAt) = (true, now);
        }
    }

    /// <summary><paramref name="line"/> is entry <paramref name="strref"/> of the game's texts, whose blank still holds what the game has
    /// just put there for it.</summary>
    private static bool Says(string line, uint strref)
        => Native.TlkText(strref) is { Length: > 0 } text && Native.EngineText(line).Contains(text, StringComparison.Ordinal);

    /// <summary>The item whose use <paramref name="line"/> tells of, 0 for none: the first asked for that it names, <paramref name="said"/>
    /// being its bare end, or the first of all when it only says that one was used. What was asked for before that never came to be.</summary>
    private static uint CameUp(string line, ReadOnlySpan<char> said)
    {
        int at = -1;
        for (int k = 0; at < 0 && k < _s.Asks.Count; k++)
            if (ItemMark.Names(said, ItemMark.Bare(InventoryNative.Name(_s.Asks[k].Item)), _s.Name)) at = k;
        if (at < 0 && Says(line, SpecialPower)) at = 0;
        if (at < 0) return 0;
        uint item = _s.Asks[at].Item;
        _s.Asks.RemoveRange(0, at + 1);
        return item;
    }

    /// <summary>What a line has named, or a move has brought, is looked at once, on its page or in its bag; or everywhere, if its slot waits for
    /// one.</summary>
    private static void Heed(long now)
    {
        if (_s.Walk.Running) return;   // the look may be past the place already
        for (int i = 0; i < Slots; i++)
        {
            if (!_s.Heard[i]) continue;
            _s.Heard[i] = false;
            if (_s.Waiting[i]) { _s.Vain[i] = false; LookAgain(); }
            if (_s.Items[i].First.Oid != 0) Doubt(ref _s.Items[i], now);
        }
    }

    /// <summary>A use of what is on button <paramref name="i"/> has come up. The server tells whoever has the item how many are left, and
    /// that is nobody for one in a bag that has no window; of the last one the next line tells.</summary>
    private static void TakeOne(int i, long now)
    {
        ref Followed f = ref _s.Items[i];
        CNWCItem item = QuickbarNative.Item(f.First.Oid);
        if (item.IsNull) return;
        f.CameAt = now;
        bool shown = f.First.Here && (f.First.Bag == 0 || f.First.Bag != InventoryNative.Peeked), barred = OnGameBar(f.First.Oid);   // in a window of the player's
        if (f.Count.Left < 0)
        {
            f.Count.WasThere();
            if (barred || QuickbarNative.DailyOf(item, f.Property) == 0) return;
            if (f.First.InBag && !shown) { QuickbarNative.TakeOne(item, f.Property); ExtraPanel.RefreshCount(f.First.Oid); }
            f.Count.Doubt(now);   // of the last one for the day the server tells nobody
            return;
        }
        if (barred || shown || !f.First.InBag && f.Count.Told) return;
        QuickbarNative.TakeOne(item, f.Property);
        f.Count.Guess(QuickbarNative.SupplyOf(item, f.Param), now);
        ExtraPanel.RefreshCount(f.First.Oid);
    }

    /// <summary>The player has used what is on button <paramref name="i"/> and lost one of its name: it is gone, unless there were more in
    /// one stack.</summary>
    private static void UsedUp(int i, long now)
    {
        uint oid = _s.Items[i].First.Oid;
        CNWCItem item = QuickbarNative.Item(oid);
        if (item.IsNull || item.StackSize > 1) return;
        InventoryNative.Forget(oid);
        for (int j = i; j < Slots; j++)
            if (_s.Items[j].First.Oid == oid) Lose(j, now);
        LookAgain();
    }

    // ---- filling the panel ----

    private static bool Waits(bool itemsOnly)
    {
        for (int i = 0; i < Slots; i++)
            if (_s.Waiting[i] && (!itemsOnly || _s.Saved[i].Type == QuickbarNative.TypeItem)) return true;
        return false;
    }

    /// <summary>An item arrived, or was put on or taken off, since the last look: try the slots that wait soon.</summary>
    private static void News(long now)
    {
        int bag = InventoryNative.BagSeq, equip = InventoryNative.EquipSeq;
        if (bag != _s.BagSeq || equip != _s.EquipSeq)
        {
            (_s.BagSeq, _s.EquipSeq, _s.Tries) = (bag, equip, 0);
            _s.FillAt = Math.Min(_s.FillAt, now + NewsMs);
            _s.Came = true;
        }
        else if (InventoryNative.ContainerMode(InventoryNative.MyPanel())) _s.FillAt = Math.Min(_s.FillAt, now + OpenBagMs);
    }

    /// <summary>A bag has turned up that was not there when what a slot waits for was given up on: it may lie there.</summary>
    private static bool NewBag()
    {
        int n = InventoryNative.OwnItems(_s.Ids);
        for (int k = 0; k < n; k++)
            if (IsMyBag(_s.Ids[k]) && !_s.Searched.Contains(_s.Ids[k])) return true;
        return false;
    }

    private static bool IsMyBag(uint oid) => QuickbarNative.BackpackPage(oid) >= 0 && QuickbarNative.IsBag(oid);

    /// <summary>Put every waiting slot on its button, as far as its items are there.</summary>
    private static void Fill(long now)
    {
        int n = Waits(itemsOnly: true) ? Candidates() : 0, put = 0, left = 0;
        for (int i = 0; i < Slots; i++)
        {
            if (!_s.Waiting[i]) continue;
            SavedSlot s = _s.Saved[i];
            bool whole = Wanted(i, n, out QuickbarNative.Content want);
            if (want.Type != 0 && want != _s.Seen[i].Content)
            {
                QuickbarNative.PutExtra(i, want, new QuickbarNative.Macro(s.Label ?? "", s.Command ?? ""));
                _s.Seen[i] = Look(i);
                bool took = _s.Seen[i].Content.Type == want.Type;   // the engine may refuse a setter: keep trying
                whole &= took;
                _s.Put[i] = took;
                if (took) put++;
            }
            _s.Waiting[i] = !whole;
            if (!whole) left++;
        }
        _s.FillAt = ++_s.Tries > MostTries ? long.MaxValue : now + Math.Min(LastRetryMs, FirstRetryMs << Math.Min(_s.Tries - 1, 5));
        if (put == 0) return;
        Follow(now);   // a player who hammers the key uses it at once
        _s.Log?.Info($"QuickbarService: CX's own sets: {put} button(s) put back, {left} still waiting for an item");
    }

    /// <summary>What slot <paramref name="i"/> should hold as far as its items are among the first <paramref name="n"/>
    /// candidates; true when that is all of it and no stand-in.</summary>
    private static bool Wanted(int i, int n, out QuickbarNative.Content want)
    {
        SavedSlot s = _s.Saved[i];
        want = Plain(new QuickbarNative.Content(s.Type, 0, 0, s.Param, s.Spell, 0));
        if (s.Type != QuickbarNative.TypeItem) return true;
        bool any = _s.Vain[i] || _s.Strict[i];
        uint first = Find(i, s.Item, 0, n, any, out bool same), second = 0;
        bool whole = same;
        if (!s.Item2.IsNone) { second = Find(i, s.Item2, first, n, any, out same); whole &= same; }
        if (first == 0) (first, second) = (second, 0);
        want = first == 0 ? default : want with { Item = first, Item2 = second };
        return whole;
    }

    /// <summary>Slot <paramref name="i"/> waits for what is kept for it: a self-check's way in.</summary>
    internal static bool Awaited(int i) => _s.Waiting[i];

    /// <summary>What slot <paramref name="i"/> would hold were these the player's items: a self-check's way in.</summary>
    internal static QuickbarNative.Content Choice(int i, ReadOnlySpan<uint> ids, ReadOnlySpan<ItemMark> marks, bool looked, out bool whole)
    {
        ids.CopyTo(_s.Ids);
        marks.CopyTo(_s.Marks);
        _s.Vain[i] = looked;
        whole = Wanted(i, ids.Length, out QuickbarNative.Content want);
        return want;
    }

    /// <summary>The candidate that is <paramref name="want"/>, <paramref name="same"/> then, or the best stand-in
    /// <see cref="Accepts"/> takes; 0 for none. Of several alike, the one in its old cell, then the one the slot has already, then one no
    /// button holds yet, of this set or the game's, then one as fresh as it was; never one another slot holds for itself. Not
    /// <paramref name="any"/> of them, but only the one in its old cell, or worn, while the look through the backpack is still to come: the
    /// right one may be on a page not seen yet. For one on the game's own buttons that look has to be over in any case: it is wanted there.</summary>
    private static uint Find(int slot, in ItemMark want, uint not, int n, bool any, out bool same)
    {
        int best = -1, bestRank = 0, named = 0;
        for (int i = 0; i < n; i++)
        {
            int score = _s.Ids[i] == not ? 0 : want.Score(_s.Marks[i]);
            if (score == 0) continue;
            named++;
            if (Anothers(slot, _s.Ids[i], want)) continue;
            int rank = score * 8 + (Holds(slot, _s.Ids[i]) ? 6 : OnSet(_s.Ids[i]) ? 0 : OnGameBar(_s.Ids[i]) ? 2 : 4) + (want.Name == _s.Marks[i].Name ? 1 : 0);
            if (rank > bestRank) (best, bestRank) = (i, rank);
        }
        int got = bestRank / 8;
        same = got >= ItemMark.Exact;
        if (best < 0) return 0;
        bool sure = got > ItemMark.Exact || same && (want.X < 0 || _s.Marks[best].X < 0);
        any &= _s.Vain[slot] || !OnGameBar(_s.Ids[best]);
        if (Holds(slot, _s.Ids[best]) || (sure || any) && Accepts(got, named == 1, _s.Saved[slot].Param, _s.Strict[slot])) return _s.Ids[best];
        same = false;
        return 0;
    }

    /// <summary>May an item that scores <paramref name="score"/> take the slot: the same item always. After a login also one of
    /// its name and use that looks different, or the only one of its name when the button asks for no property of it, whose
    /// number may stand for another spell now.</summary>
    internal static bool Accepts(int score, bool only, int param, bool strict)
        => score >= ItemMark.Exact || !strict && (score >= ItemMark.SameUse || only && score > 0 && QuickbarNative.NoItemProperty(param));

    private static bool Holds(int slot, uint oid) => _s.Seen[slot].Content.Item == oid || _s.Seen[slot].Content.Item2 == oid;

    private static bool OnSet(uint oid)
    {
        for (int i = 0; i < Slots; i++)
            if (Holds(i, oid)) return true;
        return false;
    }

    /// <summary>A slot other than <paramref name="slot"/> holds <paramref name="oid"/>, and for an item of another cell than
    /// <paramref name="want"/>: the two were never one item on two buttons. But what the slot has itself, for want of the other half of a
    /// pair say, stays its own, whatever has become of the cells.</summary>
    private static bool Anothers(int slot, uint oid, in ItemMark want)
    {
        if (Holds(slot, oid)) return false;
        for (int i = 0; i < Slots; i++)
        {
            if (i == slot) continue;
            QuickbarNative.Content c = _s.Seen[i].Content;
            ItemMark kept = c.Item == oid ? _s.Saved[i].Item : c.Item2 == oid ? _s.Saved[i].Item2 : default;
            if (!kept.IsNone && (kept.X != want.X || kept.Y != want.Y)) return true;
        }
        return false;
    }

    /// <summary>Every item of the player's the server has sent that the game lets a button hold: the backpack's, an open
    /// bag's, the worn ones and those on the game's own buttons, which it sends at login; and what the set has on its buttons, wherever
    /// that is: <see cref="Follow"/> says when it is gone.</summary>
    private static int Candidates()
    {
        int n = InventoryNative.OwnItems(_s.Ids);
        IntPtr panel = QuickbarNative.Panel();
        for (int b = 0; b < QuickbarNative.Buttons; b++)
        {
            IntPtr p = QuickbarNative.Button(panel, b);
            if (p == IntPtr.Zero) continue;
            QuickbarNative.Content c = Plain(QuickbarNative.Take(p));
            n = Add(Add(n, c.Item), c.Item2);
        }
        for (int i = 0; i < Slots; i++) n = Add(Add(n, _s.Seen[i].Content.Item), _s.Seen[i].Content.Item2);
        for (int i = 0; i < n; i++)
        {
            CNWCItem item = QuickbarNative.Item(_s.Ids[i]);
            _s.Marks[i] = item.IsNull || item.Usable == 0 ? default : ItemMark.Of(_s.Ids[i]);
        }
        return n;
    }

    private static int Add(int n, uint oid)
    {
        if (oid == 0 || n >= MaxItems || Array.IndexOf(_s.Ids, oid, 0, n) >= 0) return n;
        _s.Ids[n] = oid;
        return n + 1;
    }

    // ---- the backpack, which the server sends only when asked ----

    private static void LookAtBackpack(long now)
    {
        BagWalk walk = _s.Walk;
        if (_s.Bag.ContainerOpen) _s.Bag.Opened(); else if (GameBackpack.Talking) { walk.Yield(now); _s.Bag.Talks(now); }
        walk.Heed(now);
        if (walk.Running)
        {
            if (!walk.IsIn(now)) return;
            Settle(now);
            if (Waits(itemsOnly: true)) { Fill(now); Settle(now); }   // what goes on a button is known to lie here only while this lasts
            bool silent = walk.IsBag && !walk.Came && !walk.Empty;
            if (walk.IsBag) NoteBag(walk.Bag, whole: walk.Kind == LookKind.Bags && !silent);
            walk.Next(walk.Kind == LookKind.Wanted || Missing(), now);
            if (walk.Running) return;
            if (silent && walk.Kind == LookKind.Wanted) { _s.Unclear = true; LookAgain(); }
            if (walk.Kind != LookKind.Wanted && (walk.Answered || ++_s.Unanswered > MostUnanswered))
            {
                (_s.Unanswered, _s.PagesDone) = (0, true);
                if (walk.Answered) (_s.RetryAt, _s.RetryMs) = (0, FirstSilentMs);
                else   // the server says nothing at all
                {
                    Conclude(now);
                    (_s.RetryAt, _s.RetryMs) = (now + _s.RetryMs, Math.Min(LastSilentMs, 2 * _s.RetryMs));
                }
            }
        }
        if (_s.Came && _s.Looked)
        {
            _s.Came = false;
            if (Waits(itemsOnly: true) && NewBag()) { Array.Clear(_s.Vain); LookAgain(); }
        }
        if (_s.RetryAt != 0 && now >= _s.RetryAt) { _s.RetryAt = 0; Array.Clear(_s.Vain); LookAgain(); }
        LookBeside(now);
        if (!_s.Looked && now - ExtraPanel.BuiltAt >= BagLookAfterMs) LookForMissing(now);
        LookForUses(now);
        walk.Rest(now);
    }

    /// <summary><paramref name="bag"/> has been looked into, and needs no look of its own any more. But in a look at everything
    /// (<paramref name="whole"/>) something in it may do for a slot that still waits at the end, and by then nobody would know that it is
    /// there.</summary>
    private static void NoteBag(uint bag, bool whole)
    {
        _s.Beside.Remove(bag);
        if (!whole) return;
        _s.Been.Add(bag);
        if (!Waits(itemsOnly: true)) return;
        int n = Candidates();
        for (int k = 0; k < n; k++)
            if (InventoryNative.InOpenContainer(_s.Ids[k]) != InContainer.OwnBag) _s.Marks[k] = default;   // what is known of the pages may be old
        for (int i = 0; i < Slots; i++)
            if (_s.Waiting[i] && !_s.Strict[i] && (Find(i, _s.Saved[i].Item, 0, n, any: true, out _) | Find(i, _s.Saved[i].Item2, 0, n, any: true, out _)) != 0) Beside(bag);
    }

    /// <summary>The bags of <see cref="ExtraSetState.Beside"/> come first, for the next of what was used up is wanted soon; but not halfway
    /// through a look at everything, which goes into them all. When the player cuts that look short it is made again.</summary>
    private static void LookBeside(long now)
    {
        if (_s.Beside.Count == 0 || _s.PagesDone && !_s.Looked || _s.Walk.Running || !_s.Walk.Free || !_s.Walk.MayPeek(now)) return;
        for (int k = _s.Beside.Count - 1; k >= 0; k--)
            if (QuickbarNative.BackpackPage(_s.Beside[k]) < 0 || !Waits(itemsOnly: true)) _s.Beside.RemoveAt(k);
            else _s.Walk.WantBag(_s.Beside[k]);
        _s.Walk.Start(now, LookKind.Wanted);
    }

    /// <summary>The whole look is over: what did not turn up will not. For what went missing on the way, and for a slot that lost its item,
    /// another is made: it, or the next of them, may lie where this one had been already.</summary>
    private static void Conclude(long now)
    {
        for (int i = 0; i < Slots; i++)
        {
            uint oid = _s.Items[i].First.Oid;
            if (oid != 0 && oid == _s.Hunted[i] && Sought(_s.Items[i], now)) Lose(i, now);
            _s.Vain[i] = _s.Waiting[i] && _s.Asked[i];
        }
        _s.Searched.Clear();
        for (int n = InventoryNative.OwnItems(_s.Ids), k = 0; k < n; k++)
            if (IsMyBag(_s.Ids[k])) _s.Searched.Add(_s.Ids[k]);
        _s.Unclear = false;
        if (Waits(itemsOnly: true)) Fill(now);   // the next best may do
        if (Missing()) LookAgain(); else _s.Looked = true;
        _s.Log?.Info($"QuickbarService: CX's own sets: looked through the backpack{(_s.Walk.Kind == LookKind.Bags ? " and its bags" : "")}{(Waits(itemsOnly: true) ? "; some items are not there" : "")}");
    }

    /// <summary>A whole look may help: an item of the set is sought, or a slot waits for one not looked for yet.</summary>
    private static bool Missing(bool waitedForOnly = false)
    {
        for (int i = 0; i < Slots; i++)
            if (WaitedFor(i) || !waitedForOnly && _s.Items[i].Sought) return true;
        return _s.Unclear;
    }

    private static bool WaitedFor(int i) => _s.Waiting[i] && !_s.Vain[i] && _s.Saved[i].Type == QuickbarNative.TypeItem;

    /// <summary>After entering a game, and when an item went astray or the last of it was used up, as soon as nobody has the
    /// inventory open: ask for the backpack page by page, those the missing items were last on first, and then for what is in the bags
    /// that lie there. A look the player cut short by opening something starts again when all is closed. Where a weapon went that was
    /// put away in a fight can wait for its end; more of what was used up cannot.</summary>
    private static void LookForMissing(long now)
    {
        if (!Missing()) { if (_s.PagesDone) Conclude(now); else _s.Looked = true; return; }
        if (!_s.Walk.Free || _s.Walk.Running || Fighting && !Missing(waitedForOnly: true)) return;
        if (_s.PagesDone) { LookIntoBags(now); return; }
        for (int i = 0; i < Slots; i++)
            if (WaitedFor(i)) { WantPage(_s.Saved[i].Item); WantPage(_s.Saved[i].Item2); }
        for (int i = 0; i < Slots; i++) (_s.Asked[i], _s.Hunted[i]) = (_s.Waiting[i], _s.Items[i].Sought ? _s.Items[i].First.Oid : 0);
        _s.Been.Clear();
        _s.Walk.Start(now, LookKind.Pages);
    }

    /// <summary>Into the bags the whole look has not been in, and once more at the pages that kept quiet, or a bag on them; when there are neither,
    /// that was all. What the client believes to lie on such a page may be long gone, and a bag of them would never answer: first the page.</summary>
    private static void LookIntoBags(long now)
    {
        int n = InventoryNative.OwnItems(_s.Ids), bags = 0;
        for (int i = 0; i < n; i++)
        {
            if (IsMyBag(_s.Ids[i]) && !_s.Walk.KeptQuiet(QuickbarNative.BackpackPage(_s.Ids[i])) && !_s.Been.Contains(_s.Ids[i])) _s.Ids[bags++] = _s.Ids[i];
        }
        if (bags == 0 && !_s.Walk.AnyQuiet) { Conclude(now); return; }
        if (!_s.Walk.MayPeek(now)) return;
        for (int i = 0; i < bags; i++) _s.Walk.WantBag(_s.Ids[i]);
        _s.Walk.Start(now, LookKind.Bags);
    }

    private static bool Fighting
    {
        get
        {
            IntPtr me = PlayerIdentity.Creature();
            return me != IntPtr.Zero && new CNWCCreature(me).CombatState != 0;
        }
    }

    private static void WantPage(in ItemMark item)
    {
        if (!item.IsNone && item.Y >= 0) _s.Walk.Want(item.Y / InventoryModel.Rows);
    }

    /// <summary>Uses nothing has answered, and items there may be more or fewer of, or none: ask for their pages, and for what is in their
    /// bags.</summary>
    private static void LookForUses(long now)
    {
        if (_s.Walk.Running || _s.Unclear) return;
        for (int i = 0; i < Slots; i++)
        {
            ref Followed f = ref _s.Items[i];
            if (f.Sought) continue;
            if (now >= f.DailyAt) Rested(ref f, now);
            LookFor(ref f.First, ref f.Count, now);
            LookFor(ref f.Second, ref f.Other, now);
        }
        _s.Walk.Start(now, LookKind.Wanted);
    }

    /// <summary>A rest gives back what an item had for the day, and nobody tells the client: while there is less of it than that, it is looked
    /// at now and then.</summary>
    private static void Rested(ref Followed f, long now)
    {
        CNWCItem item = QuickbarNative.Item(f.First.Oid);
        if (f.DailyAt != 0 && !item.IsNull && !OnGameBar(f.First.Oid) && QuickbarNative.SupplyOf(item, f.Param).Uses < QuickbarNative.DailyOf(item, f.Param))
            f.Count.Doubt(now - Tally.DoubtMs);   // due at once
        f.DailyAt = now + DailyMs;
    }

    private static void LookFor(ref Trail t, ref Tally count, long now)
    {
        if (t.Oid == 0 || !count.Due(t.InBag, now) || QuickbarNative.Item(t.Oid).IsNull) return;
        uint place = PlaceOf(t);
        if (place == NoPlace) count.Looked(t.InBag, now);
        else if (!_s.Walk.Free) return;
        else if (place < InventoryModel.Pages) _s.Walk.Want((int)place);
        else if (QuickbarNative.BackpackPage(place) < 0) t.NotThere();   // the bag is gone itself
        else if (_s.Walk.MayPeek(now)) _s.Walk.WantBag(place);
    }

    /// <summary>Where the server has <paramref name="t"/>'s item, as far as is known: the number of a backpack page, or a bag; for one that is
    /// worn the first page, for with any page comes what is worn. <see cref="NoPlace"/> for none, and for one it tells of by itself, being on
    /// the game's own bar.</summary>
    private static uint PlaceOf(in Trail t)
    {
        CNWCItem item = QuickbarNative.Item(t.Oid);
        if (item.IsNull || t.Unplaced || OnGameBar(t.Oid)) return NoPlace;
        if (item.EquippedBy == _s.Me) return 0;
        return t.InBag ? t.Bag : (uint)(item.RepoY / InventoryModel.Rows);
    }

    private const uint NoPlace = uint.MaxValue;

    /// <summary>The page or bag a look asked for is in, or it is empty. An item of it that was used lately, or was put on its button from
    /// memory, is there, or it is gone; any other may lie elsewhere now, and keeps its button until <see cref="Follow"/> has had it
    /// looked for. So does what lay on a page nothing came of: the server may have been busy, and only a look at everything makes sure
    /// that it answers.</summary>
    private static void Settle(long now)
    {
        BagWalk walk = _s.Walk;
        if (!walk.Came && !walk.Empty) return;
        if (!walk.IsBag) InventoryNative.PruneBagPage(walk.Page, walk.Since);
        Follow(now);
        int n = InventoryNative.OwnItems(_s.Ids);
        uint here = walk.IsBag ? walk.Bag : (uint)walk.Page;
        bool Came(uint oid) => walk.IsBag ? InventoryNative.InOpenContainer(oid) == InContainer.OwnBag : Array.IndexOf(_s.Ids, oid, 0, n) >= 0;
        for (int i = 0; i < Slots; i++)
        {
            ref Followed f = ref _s.Items[i];
            if (f.Second.Oid != 0 && PlaceOf(f.Second) == here)
            {
                f.Other.Looked(walk.IsBag, now);
                if (walk.IsBag && !Came(f.Second.Oid)) f.Second.NotThere();
            }
            if (PlaceOf(f.First) != here) continue;
            bool there = Came(f.First.Oid), sure = walk.IsBag || walk.Came || walk.Kind != LookKind.Wanted;
            if (there || !sure || !f.Count.Uses.Owes && !Lately(f.UsedAt, now) && !_s.Put[i])
            {
                f.Count.Looked(walk.IsBag, now);
                if (there) _s.Put[i] = false;
                else if (walk.IsBag) f.First.NotThere();
                continue;
            }
            _s.Log?.Info($"QuickbarService: the item of {QuickbarLayout.Called(QuickbarNative.Buttons + i)} is gone");
            Lose(i, now);
            LookAgain();   // more of them may lie anywhere
        }
    }
}
