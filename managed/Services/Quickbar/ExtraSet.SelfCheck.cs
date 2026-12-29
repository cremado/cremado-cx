using System;
using System.IO;
using System.Text;
using CX.Engine;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Off-device: what the CapsLock, Alt and Ctrl+Shift sets write to <c>cx.cfg</c> reads back as the same buttons, and an item is
/// found again after a login only as itself or a safe stand-in. Oracle: slots, marks and verdicts written here by hand.</summary>
internal static unsafe class ExtraSetCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "ExtraSet.SelfCheck");
        Lines(check);
        Marks(check);
        StandIns(check);
        Leftovers(check);
        Guard(check, log);
        Follows(check);
        Chooses(check);
        Supplies(check);
        if (check.Ok) log.Info("ExtraSet.SelfCheck: passed");
    }

    /// <summary>A ring at cell (3, 9) with a name the file format could trip on.</summary>
    private static readonly ItemMark Ring = new(52, "Ring; of 50% = Café", 0xdeadbeef, 0x1234abcd, 3, 9);
    private static readonly ItemMark Shield = new(14, "Shield", 0x11, 0x22, -1, -1);

    private static void Lines(Checker check)
    {
        SavedSlot[] slots =
        {
            new(QuickbarNative.TypeItem, 0x00ff00ff, 0, Ring),
            new(QuickbarNative.TypeItem, 0x00ff00ff, 0, new ItemMark(1, "Longsword", 7, 8, 0, 0), Shield),
            new(QuickbarNative.TypeSpell, 0, unchecked((long)0x8000000100000045)),
            new(4, 65535), new(3, -1), new(6), new(7), new(8, 12), new(0xa, 3), new(0x25, 20), new(0x2a, 77),
            new(QuickbarNative.TypeSla, 0, 1234567890123),
            new(QuickbarNative.TypeCommandLine, 0, 0, default, default, "FLOUR", "/say a; b=c %20 \"d\"\tê"),
        };
        for (int i = 0; i < slots.Length; i++)
        {
            string line = slots[i].Write();
            SavedSlot back = SavedSlot.Read(line);
            check.Expect(Same(slots[i], back), $"slot {i} (type {slots[i].Type:x}) reads back as it was written: {line}");
            check.Expect(line.Length > 0 && line.IndexOfAny(['\n', '\r', ' ', '\t']) < 0, $"slot {i} is one unbroken line: {line}");
        }

        check.Expect(new SavedSlot(0).Write().Length == 0 && SavedSlot.Read("").Type == 0 && SavedSlot.Read(null).Type == 0, "an empty button is no line, and no line an empty button");
        foreach (string junk in new[] { "t=", "t=zz;p=1", "nonsense", ";;=;", "t=27;p=10000", "t=2b;p=1", "t=1;p=ff00ff", "t=1;b=52", "p=5" })
            check.Expect(SavedSlot.Read(junk).Type == 0, $"'{junk}' is an empty button: a type nobody keeps, or an item with no name");
        check.Expect(SavedSlot.Read("t=4;p=1d;future=9;z=1") is { Type: 4, Param: 0x1d }, "a field this build does not know changes nothing");   // not-an-offset: a feat id
    }

    private static bool Same(in SavedSlot a, in SavedSlot b)
        => a.Type == b.Type && a.Param == b.Param && a.Spell == b.Spell && Same(a.Item, b.Item) && Same(a.Item2, b.Item2)
           && (a.Label ?? "") == (b.Label ?? "") && (a.Command ?? "") == (b.Command ?? "");

    private static bool Same(in ItemMark a, in ItemMark b) => a.IsNone && b.IsNone || a == b;

    private static void Marks(Checker check)
    {
        check.Expect(Ring.Is(Ring) && Ring.Is(Ring with { X = 0, Y = 0 }) && Ring.Is(Ring with { X = -1, Y = -1 }), "the same item anywhere in the backpack, or worn, is that item");
        check.Expect(Ring.Score(Ring) > Ring.Score(Ring with { X = 4 }), "of two alike, the one in its old cell is the better match");
        check.Expect(!Ring.Is(Ring with { Look = 1 }) && Ring.Score(Ring with { Look = 1 }) >= ItemMark.SameUse, "dyed or reworked, it is a stand-in, not the same item");
        check.Expect(!Ring.Is(Ring with { Props = 1 }) && Ring.Score(Ring with { Props = 1 }) is > 0 and < ItemMark.SameUse, "with other properties it is no more than its namesake");
        check.Expect(Ring.Score(Ring with { Props = 1, Look = 1 }) < ItemMark.SameUse && Ring.Score(Ring with { Props = 1 }) < ItemMark.SameUse, "a namesake in the old cell still is not");
        check.Expect(Ring.Score(Ring with { Name = "Ring" }) == 0 && Ring.Score(Ring with { Base = 53 }) == 0 && Ring.Score(default) == 0 && default(ItemMark).Score(default) == 0,
                     "another name, another kind, or nothing at all is no match");
        bool Tells(ItemMark of, string line) => of.NamedIn(ItemMark.Bare(line), "Some One");
        check.Expect(Tells(Ring, "<cþþþ>Acquired Item: Ring; of 50% = Café</c>") && !Tells(Ring, "Acquired Item: Ring") && !Tells(default, "Lost Item: "),
                     "a line of the game's speaks of the item whose whole name is in it");

        // The names of a server that writes behind them how fresh an item is, or how many a bundle holds, as its lines had them in December 2026.
        check.Expect(Tonic.Is(Tonic with { Name = "Healing Tonic, Mild [FRESH]" }) && Tonic.Is(Tonic with { Name = "Healing Tonic, Mild" }) && Tonic.Score(Tonic with { Name = "Healing Tonic [VERY FRESH]" }) == 0,
                     "what stands in brackets behind a name changes, and the item stays the same");
        check.Expect(Tells(Tonic, "Lost Item: Healing Tonic, Mild [GOOD]") && Tells(Tonic, "<cþþþ>Some One uses Healing Tonic, Mild [FRESH]</c> \n") && Tells(Tonic, "Lost Item: Healing Tonic, Mild"),
                     "a line may have other brackets, or none");
        check.Expect(!Tells(Tonic, "Lost Item: Strong Healing Tonic, Mild [GOOD]") && !Tells(Tonic, "Some One uses Old Healing Tonic, Mild") && !Tells(Tonic, "Another uses Healing Tonic, Mild"),
                     "one whose name only ends like it is another item, and another player's use is none of the player's");
        check.Expect(!Tells(Tonic, "Lost Item: Healing Tonic [VERY FRESH]") && !Tells(Tonic, "Healing Tonic, Mild [VERY FRESH] spoils soon"), "but it names that item, and last");
        check.Expect(Tells(Tonic, "[Crafting System] You have successfully crafted: Healing Tonic, Mild (x2)") && Tells(Tonic, "... crafted: Healing Tonic, Mild [FRESH] (x12)</c>")
                     && ItemMark.Bare("Notes (extra)").SequenceEqual("Notes (extra)") && ItemMark.Bare("(x2)").SequenceEqual("(x2)"), "nor is how many of it were made");
        check.Expect(ItemMark.Bare("[Notes]").SequenceEqual("[Notes]") && ItemMark.Bare("Ore [Iron] [Stack of 40]").SequenceEqual("Ore [Iron]") && ItemMark.Bare("</c>").IsEmpty,
                     "a name of nothing but brackets is a name, and only the last pair goes");
    }

    private static readonly ItemMark Tonic = new(49, "Healing Tonic, Mild [VERY FRESH]", 3, 4, 2, 5);

    private static void StandIns(Checker check)
    {
        const int equip = 0x00ff00ff, firstSpell = 0x00ff0000;   // not-an-offset: an item button's param, no property and property 0
        int namesake = Ring.Score(Ring with { Props = 1, Look = 1, X = 0 });
        check.Expect(ExtraSet.Accepts(ItemMark.Exact, only: false, firstSpell, strict: true), "the same item always takes its slot back");
        check.Expect(ExtraSet.Accepts(ItemMark.SameUse, only: false, firstSpell, strict: false) && !ExtraSet.Accepts(ItemMark.SameUse, only: true, equip, strict: true),
                     "one that only looks different does after a login, not in place of one just lost");
        check.Expect(ExtraSet.Accepts(namesake, only: true, equip, strict: false) && !ExtraSet.Accepts(namesake, only: false, equip, strict: false),
                     "a namesake does when it is the only one");
        check.Expect(!ExtraSet.Accepts(namesake, only: true, firstSpell, strict: false), "never when the button casts one of its spells: the number may mean another spell now");
        check.Expect(!ExtraSet.Accepts(0, only: true, equip, strict: false), "and nothing else ever does");
    }

    private static void Leftovers(Checker check)
    {
        const uint a = 0x80000011, b = 0x80000012, none = Inventory.InventoryModel.Invalid;   // not-an-offset: object ids
        var full = new QuickbarNative.Content(0, a, b, 5, 6, 7);
        check.Expect(ExtraSet.Plain(full) == default, "an emptied button is empty whatever it held before");
        check.Expect(ExtraSet.Plain(full with { Type = 1 }) == new QuickbarNative.Content(1, a, b, 5, 0, 0), "an item button is its two items and its param");
        check.Expect(ExtraSet.Plain(full with { Type = 1, Item2 = none }) == ExtraSet.Plain(full with { Type = 1, Item2 = 0 }), "no second item reads the same however the engine spells it");
        check.Expect(ExtraSet.Plain(full with { Type = 2 }) == new QuickbarNative.Content(2, 0, 0, 0, 6, 0), "a spell button is its spell");
        check.Expect(ExtraSet.Plain(full with { Type = 4 }) == new QuickbarNative.Content(4, 0, 0, 5, 0, 0), "a feat button is its feat");
        check.Expect(ExtraSet.Plain(full with { Type = 7 }) == new QuickbarNative.Content(7, 0, 0, 0, 0, 0), "the attack button is nothing but itself");
        check.Expect(ExtraSet.Plain(full with { Type = 0x27 }) == new QuickbarNative.Content(0x27, 0, 0, 5, 0, 7), "an associate's command is its number and its target");
    }

    /// <summary>Where <c>cx.cfg</c> has button <paramref name="i"/>: <c>set4</c> is the CapsLock set, <c>set5</c> the Alt set, <c>set6</c> the Ctrl+Shift set.</summary>
    private static string Key(string who, int i) => $"set{4 + i / 12}.{who}.s{i % 12 + 1}";
    private static KnobBag Bag(int i) => QuickbarKnobs.Saved[i / 12];
    private static void Clean(string who)
    {
        for (int i = 0; i < ExtraSet.Slots; i++) Bag(i).Set(Key(who, i), null);
        ExtraSet.Begin(null, "", 0);
    }

    /// <summary>The sets on a stand-in panel, its buttons written the way the player's hand and the game each would: only the
    /// player's changes reach <c>cx.cfg</c>. Oracle: the lines written here.</summary>
    private static void Follows(Checker check)
    {
        if (!EngineLayout.KeyOk) { check.Skip("no measured client build, so no button layout to lay a stand-in out by"); return; }
        const string who = "cx-selfcheck";
        string? Line(int i) => Bag(i).Get(Key(who, i));
        CGuiQuickButton Button(int i) => new(QuickbarNative.Button(QuickbarNative.Buttons + i));
        var mem = default(NativeBuffer<byte>);
        IntPtr was = ExtraPanel.StandIn(IntPtr.Zero);
        try
        {
            check.Expect(mem.Take(EngineLayout.QuickbarButtons + QuickbarNative.Buttons * EngineLayout.QuickbarButtonStride), "the stand-in panel allocates");
            ExtraPanel.StandIn((IntPtr)mem.Pointer);

            // Given a character with nothing kept, When nobody touches the sets, Then nothing is written
            check.Expect(ExtraSet.Slots == 36, $"three sets of twelve ({ExtraSet.Slots})");
            ExtraSet.Begin(null, who, 0);
            ExtraSet.Show(caps: true, alt: true, ctrlShift: true, 0);
            ExtraSet.Watch();
            check.Expect(Line(0) == null && Line(12) == null, "an untouched empty set writes nothing");

            // When the player puts Attack on the first button and a feat on the last, Then both are kept
            Button(0).Type = 7;
            Button(11).Type = 4; Button(11).Param = 0x1d;   // not-an-offset: a feat id
            ExtraSet.Watch();
            check.Expect(Line(0) == "t=7" && Line(11) == "t=4;p=1d", $"what the player puts there is kept ('{Line(0)}', '{Line(11)}')");

            // When the player puts something on the Alt set's ends, Then its lines are its own, and the other set's stay as they are
            Button(12).Type = 6;
            Button(23).Type = 4; Button(23).Param = 0x2e;   // not-an-offset: a feat id
            ExtraSet.Watch();
            check.Expect(Line(12) == "t=6" && Line(23) == "t=4;p=2e" && Line(0) == "t=7" && Line(11) == "t=4;p=1d", $"the Alt set's buttons are kept beside them ('{Line(12)}', '{Line(23)}', '{Line(0)}', '{Line(11)}')");

            // When the player puts something on the Ctrl+Shift set's ends, Then the same holds for it
            Button(24).Type = 7;
            Button(35).Type = 4; Button(35).Param = 0x3f;   // not-an-offset: a feat id
            ExtraSet.Watch();
            check.Expect(Line(24) == "t=7" && Line(35) == "t=4;p=3f" && Line(12) == "t=6" && Line(23) == "t=4;p=2e", $"so are the Ctrl+Shift set's ('{Line(24)}', '{Line(35)}', '{Line(12)}', '{Line(23)}')");

            // When the game empties a button in a refresh of its own, Then the line stays: the slot waits for it
            Button(11).Type = 0;
            ExtraSet.Refreshed(); ExtraSet.Watch();
            check.Expect(Line(11) == "t=4;p=1d", $"what the game takes off is still kept ('{Line(11)}')");

            // When the player then puts something else there, or clears a button, Then that is what is kept
            Button(11).Type = 6;
            Button(0).Type = 0;
            ExtraSet.Watch();
            check.Expect(Line(11) == "t=6" && Line(0) == null, $"the player's next change wins, and a cleared button has no line ('{Line(11)}', '{Line(0)}')");

            // When it is an associate's command, whose target is an object of this login, Then it is not kept
            Button(3).Type = 0x27; Button(3).Target = 5;
            ExtraSet.Watch();
            check.Expect(Line(3) == null, $"an associate's command is not kept ('{Line(3)}')");

            // When a new panel is built for the same character, Then the kept buttons wait for it and empty ones change nothing
            mem.Span.Clear();
            ExtraSet.Begin(null, who, 0);
            ExtraSet.Watch();
            check.Expect(Line(11) == "t=6" && Line(12) == "t=6", $"a new, still empty panel wipes nothing ('{Line(11)}', '{Line(12)}')");
            check.Expect(ExtraSet.Awaited(11) && ExtraSet.Awaited(12) && !ExtraSet.Awaited(0), "what is kept waits to go on, on both sets, and what is not does not");

            // When the player turns the Alt set off, Then its buttons wait for nothing and all it holds stays kept; turned on again, they wait once more
            ExtraSet.Show(caps: true, alt: false, ctrlShift: true, 0);
            ExtraSet.Watch(); ExtraSet.Refreshed();
            check.Expect(ExtraSet.Awaited(24) && ExtraSet.Awaited(35), "the set beside it still waits for its own");
            check.Expect(ExtraSet.Awaited(11) && !ExtraSet.Awaited(12) && !ExtraSet.Awaited(23) && Line(12) == "t=6" && Line(23) == "t=4;p=2e", $"a set that is off looks for nothing and forgets nothing ('{Line(12)}', '{Line(23)}')");
            ExtraSet.Begin(null, who, 0);
            check.Expect(ExtraSet.Awaited(11) && !ExtraSet.Awaited(12), "nor on the next panel");
            ExtraSet.Show(caps: false, alt: true, ctrlShift: false, 0);
            check.Expect(!ExtraSet.Awaited(24) && Line(24) == "t=7", "the Ctrl+Shift set goes off as the others do, and forgets nothing");
            check.Expect(!ExtraSet.Awaited(11) && ExtraSet.Awaited(12) && ExtraSet.Awaited(23) && Line(11) == "t=6", "on again it waits as after a login, and the other one, off, does not");
        }
        finally
        {
            ExtraSet.Show(caps: false, alt: false, ctrlShift: false, 0);
            ExtraPanel.StandIn(was);
            Clean(who);
            mem.Free();
        }
    }

    /// <summary>After a login a button takes only the item it is kept for while the backpack is still being looked through; then the
    /// next best may stand in, and its slot goes on waiting. Oracle: buttons, items and verdicts written here by hand.</summary>
    private static void Chooses(Checker check)
    {
        if (!EngineLayout.KeyOk) { check.Skip("no measured client build, so no button layout to lay a stand-in out by"); return; }
        const string who = "cx-selfcheck-choice";
        const int equip = 0x00ff00ff, firstSpell = 0x00ff0000;   // not-an-offset: an item button's param, no property and property 0
        const uint a = 0x80000021, b = 0x80000022, c = 0x80000023, blade = 0x80000024, other = 0x80000025, shield = 0x80000026;   // not-an-offset: object ids
        ItemMark ringA = Ring with { X = 1, Y = 2 }, ringB = Ring with { X = 4, Y = 20 }, sword = new(1, "Longsword", 7, 8, 5, 9);

        CGuiQuickButton Button(int i) => new(QuickbarNative.Button(QuickbarNative.Buttons + i));
        uint Pick(int i, uint[] ids, ItemMark[] marks, bool looked, out bool whole) => ExtraSet.Choice(i, ids, marks, looked, out whole).Item;
        SavedSlot[] kept = { new(QuickbarNative.TypeItem, equip, 0, ringA), new(QuickbarNative.TypeItem, equip, 0, ringB),
                             new(QuickbarNative.TypeItem, equip, 0, sword), new(QuickbarNative.TypeItem, firstSpell, 0, ringA),
                             new(QuickbarNative.TypeItem, firstSpell, 0, Tonic), new(QuickbarNative.TypeItem, equip, 0, sword with { X = 0, Y = 30 }, Shield with { X = 7, Y = 7 }) };
        var mem = default(NativeBuffer<byte>);
        IntPtr was = ExtraPanel.StandIn(IntPtr.Zero);
        try
        {
            check.Expect(mem.Take(EngineLayout.QuickbarButtons + QuickbarNative.Buttons * EngineLayout.QuickbarButtonStride), "the stand-in panel allocates");
            ExtraPanel.StandIn((IntPtr)mem.Pointer);
            for (int i = 0; i < kept.Length; i++) Bag(i).Set(Key(who, i), kept[i].Write());
            ExtraSet.Begin(null, who, 0);
            ExtraSet.Show(caps: true, alt: true, ctrlShift: true, 0);

            // Given two rings alike on two buttons, When the page of the second comes first, Then the first button waits for its own
            uint first = Pick(0, [b], [ringB], false, out bool whole), second = Pick(1, [b], [ringB], false, out bool whole2);
            check.Expect(first == 0 && !whole && second == b && whole2, $"a ring goes to the button it was on, not to its twin's ({first:x}, {second:x})");
            check.Expect(Pick(0, [b, a], [ringB, ringA], false, out whole) == a && whole && Pick(1, [b, a], [ringB, ringA], false, out _) == b, "and both to theirs once both are there");
            check.Expect(Pick(3, [b, a], [ringB, ringA], false, out _) == a, "one ring kept on two buttons goes to both");

            // Given the second ring on its button, When the look ends without the first, Then the first button does not take it
            Button(1).Type = QuickbarNative.TypeItem; Button(1).ItemOid = b; Button(1).Param = equip;
            ExtraSet.Refreshed();
            check.Expect(Pick(0, [b], [ringB], true, out whole) == 0 && !whole, "a button never takes what another holds for itself");
            check.Expect(Pick(0, [c], [ringB with { X = 9, Y = 30 }], true, out whole) == c && whole, "a third alike will do, once the look is over");

            // Given a sword kept on a button, When a namesake with other properties is in hand and the look is still on, Then it waits
            ItemMark inHand = sword with { Props = 99, X = -1, Y = -1 };
            check.Expect(Pick(2, [c], [inHand], false, out whole) == 0 && !whole, "a namesake in hand is not taken for a sword on a page still to come");
            check.Expect(Pick(2, [c, a], [inHand, sword], false, out whole) == a && whole, "which is the one it gets");
            check.Expect(Pick(2, [c], [inHand], true, out whole) == c && !whole, "the look over, the namesake stands in, and the button still waits");
            check.Expect(Pick(2, [c], [sword with { X = -1, Y = -1 }], false, out whole) == c && whole, "the sword itself, worn, needs no look");

            // Given a tonic that has aged since it was put on its button, When there are others, Then it is known by its cell, and without it the one as fresh as it was goes first
            ItemMark aged = Tonic with { Name = "Healing Tonic, Mild [FRESH]" };
            check.Expect(Pick(4, [c, a], [Tonic with { X = 9, Y = 9 }, aged], false, out whole) == a && whole, "a tonic that aged is still the one in its cell");
            check.Expect(Pick(4, [c, a], [aged with { X = 8, Y = 8 }, Tonic with { X = 9, Y = 9 }], true, out whole) == a && whole
                         && Pick(4, [c, a], [Tonic with { X = 9, Y = 9 }, aged with { X = 8, Y = 8 }], true, out _) == c, "of others the one that is as fresh as it was");

            // Given a sword on two buttons, one of them without the shield that goes with it, When the shield turns up, Then it joins the sword that is there, though the
            // sword has long been put away elsewhere; and another sword like it changes nothing
            Button(2).Type = Button(5).Type = QuickbarNative.TypeItem;
            Button(2).ItemOid = Button(5).ItemOid = blade; Button(2).Param = Button(5).Param = equip;
            ExtraSet.Refreshed();
            ItemMark away = sword with { X = 2, Y = 2 }, found = Shield with { X = 7, Y = 7 };
            QuickbarNative.Content pair = ExtraSet.Choice(5, [blade, shield], [away, found], false, out whole), third = ExtraSet.Choice(5, [other, blade, shield], [sword with { X = 3, Y = 3 }, away, found], true, out _);
            check.Expect(pair.Item == blade && pair.Item2 == shield && whole && third.Item == blade && third.Item2 == shield, $"a pair keeps the half it has ({pair.Item:x}+{pair.Item2:x}, {third.Item:x}+{third.Item2:x})");

            // When the game takes the second ring off its button in play, Then only the same will do, from any cell, look or no look
            Button(1).Type = 0;
            ExtraSet.Refreshed();
            check.Expect(Pick(1, [c], [ringB with { X = 9, Y = 30 }], false, out whole) == c && whole, "more of what was used up fills the button from wherever it lies");
            check.Expect(Pick(1, [c], [ringB with { Look = 1 }], true, out _) == 0, "something that only looks like it does not");
        }
        finally
        {
            ExtraSet.Show(caps: false, alt: false, ctrlShift: false, 0);
            ExtraPanel.StandIn(was);
            Clean(who);
            mem.Free();
        }
    }

    /// <summary>What an item button uses up, read off a stand-in item. Oracle: the rows of <c>iprp_chargecost.2da</c> and the property
    /// numbers of <c>nwscript.nss</c>, written here by hand.</summary>
    private static void Supplies(Checker check)
    {
        if (!EngineLayout.KeyOk) { check.Skip("no measured client build, so no item layout to lay a stand-in out by"); return; }
        const int props = 10;
        var body = default(NativeBuffer<byte>);
        var list = default(NativeBuffer<byte>);
        try
        {
            check.Expect(body.Take(1024) && list.Take(props * EngineLayout.ItemPropertyStride), "the stand-in item allocates");
            var item = new CNWCItem((IntPtr)body.Pointer);
            var all = new CNWItemProperty((IntPtr)list.Pointer);
            item.ActiveProperties = all;
            item.ActivePropertyCount = props;
            item.StackSize = 5;
            void Set(int i, ushort name, ushort cost, ushort uses)
            {
                all[i].PropertyName = name;
                all[i].CostValue = cost;
                if (i < item.PropertyUses.Length) item.PropertyUses[i] = uses;
            }
            QuickbarNative.Supply Of(int param) => QuickbarNative.SupplyOf(item, param);
            Set(0, 15, 1, 4);    // cast spell, single use: a potion, four left by the server's last word
            Set(1, 15, 4, 7);    // cast spell, three charges a use: a wand
            Set(2, 15, 9, 3);    // cast spell, twice a day
            Set(3, 15, 13, 0);   // cast spell, without end
            Set(4, 80, 0, 0);    // a healing kit
            Set(5, 6, 0, 0);     // an enhancement bonus, which nothing uses
            Set(6, 15, 8, 1);    // cast spell, once a day
            Set(9, 15, 1, 0);    // a single use past the eight the server tells of
            check.Expect(Of(0) == new QuickbarNative.Supply(5, 5, 4, true, true), $"a potion's stack runs out, and the server tells ({Of(0)})");
            check.Expect(Of(1) is { Left: 7, Told: true, Single: false }, $"a wand's uses do ({Of(1)})");
            check.Expect(Of(2) is { Left: -1, Uses: 3 } && Of(3).Left == -1 && Of(5).Left == -1, $"uses a day come back, and what has no end has none ({Of(2)}, {Of(3)}, {Of(5)})");
            check.Expect(Of(4) is { Left: 5, Told: false }, $"of a healing kit the server tells nothing ({Of(4)})");
            check.Expect(Of(9) is { Left: 5, Told: false, Single: false }, $"nor of a ninth property ({Of(9)})");
            check.Expect(Of(0x00ff00ff).Left == -1 && Of(0x00030001).Left == 7, "a button that only equips uses nothing up, and a spell's variant is no other property");   // not-an-offset: an item button's param

            // One use less, where the server tells nobody: off the stack, or off the property's own uses; never the last one.
            foreach (int used in new[] { 0, 1, 3, 5, 9 }) QuickbarNative.TakeOne(item, used);
            check.Expect(Of(0) is { Left: 3, Stack: 3, Uses: 4 } && Of(1) is { Left: 6, Stack: 3 } && Of(3).Uses == 0, $"two off the stack, one off the wand's uses ({Of(0)}, {Of(1)})");
            for (int k = 0; k < 9; k++) { QuickbarNative.TakeOne(item, 4); QuickbarNative.TakeOne(item, 1); }
            check.Expect(Of(4).Left == 1 && Of(1).Left == 1, $"down to one, and no further ({Of(4)}, {Of(1)})");
            check.Expect(QuickbarNative.DailyOf(item, 2) == 2 && QuickbarNative.DailyOf(item, 6) == 1 && QuickbarNative.DailyOf(item, 0) == 0 && QuickbarNative.DailyOf(item, 3) == 0
                         && QuickbarNative.DailyOf(item, 5) == 0 && QuickbarNative.DailyOf(item, 0x00ff00ff) == 0, "how often a day, and what is not by the day");   // not-an-offset: an item button's param
            QuickbarNative.TakeOne(item, 6); QuickbarNative.TakeOne(item, 6);
            check.Expect(Of(6) is { Left: -1, Uses: 0 }, $"what a rest gives back goes down to none ({Of(6)})");
        }
        finally { body.Free(); list.Free(); }
    }

    /// <summary>The crash guard, in a folder of this check's own: a game that ends inside trips the next one, once, until the
    /// player asks again; one that leaves in order does not; a folder that cannot be written stops nothing.</summary>
    private static void Guard(Checker check, ExtenderLog log)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cx-guard-selfcheck-{Environment.ProcessId}");
        const string name = "trial";
        try
        {
            Directory.CreateDirectory(dir);
            var first = new CrashGuard(name);
            first.Attach(log, dir);
            first.Enter("one"); first.Leave();
            check.Expect(!first.Tripped && Directory.GetFiles(dir).Length == 0, "in and out leaves nothing behind");
            first.Enter("two"); first.Enter("three");
            check.Expect(File.ReadAllText(Path.Combine(dir, name), Encoding.UTF8).Contains("two"), "what was under way is named, the first of two");

            var second = new CrashGuard(name);
            second.Attach(log, dir);
            check.Expect(second.Tripped, "the game after one that never left is told");
            second.Leave();
            check.Expect(second.Tripped, "leaving what it never entered is no pardon");
            second.Forgive();
            var third = new CrashGuard(name);
            third.Attach(log, dir);
            check.Expect(!second.Tripped && !third.Tripped, "asking again is, for that game and the next");

            var nowhere = new CrashGuard(name);
            nowhere.Attach(log, Path.Combine(dir, "missing"));
            nowhere.Enter("x"); nowhere.Leave();
            check.Expect(!nowhere.Tripped, "with no folder to write in there is no guard, and no fault");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
