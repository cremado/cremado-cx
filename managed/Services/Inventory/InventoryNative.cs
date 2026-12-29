using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CX.Engine;
using CX.Framework;
using CX.Services.Camera;
using CX.Services.Radial;

namespace CX.Services.Inventory;

/// <summary>What a world pick hit: nothing, the ground, or a game object.</summary>
internal enum WorldKind { None, Ground, Object }

/// <summary>A world pick: the kind, the object's id and <c>GetGameobjectHit</c> type (0 for ground), and the hit point.</summary>
internal readonly record struct WorldHit(WorldKind Kind, uint Oid, int Type, Vector3 Point);

/// <summary>An item and the open container: not on the page it shows, on it in a bag of the player's, on it anywhere else.</summary>
internal enum InContainer { No, OwnBag, Elsewhere }

/// <summary>An item and the backpack page it lies on, or lay: off the screen, on it with the item, on it without.</summary>
internal enum OnPage { Off, There, Gone }

/// <summary>
/// Thin C# facade over <c>cx_host::services::inventory</c>. All 9 inventory hooks, per-frame backpack/container reads,
/// label sync, world picking, barter/store helpers, and stock senders live in Rust.
/// </summary>
internal static unsafe class InventoryNative
{
    private sealed class NativeState
    {
        public ExtenderLog? Log;
        public readonly RustInvItemData[] EqBuf = new RustInvItemData[InventoryModel.Slots.Length];
        public readonly RustInvItemData[] BagBuf = new RustInvItemData[InventoryModel.MaxItems];
        public readonly RustInvItemData[] LootBuf = new RustInvItemData[LootModel.MaxItems];
    }

    private static readonly NativeState _s = new();

    /// <summary><c>CNWCItem::ActivateRadialMenu</c> flags the stock widgets pass: possessed, and possessed + equipped;
    /// a container's cell passes possessed for a bag, none (the ground menu) for a placeable.</summary>
    internal const int RadialGround = 0, RadialPossessed = 1, RadialEquipped = 3;

    /// <summary><c>GetGameobjectHit</c> types (the gob's object type) the drops act on.</summary>
    internal const int HitCreature = 5, HitItem = 6, HitPlaceable = 9;

    /// <summary><c>CGuiStoreInvBox::GetGuiObjType</c>'s tag, an open store's item box, where the stock drag sells.</summary>
    public const int StoreBoxTag = 0x53746f72;   // not-an-offset: 'Stor'

    private const byte VerbDrop = 1, VerbUse = 2, VerbBarter = 3;

    /// <summary>Resolve symbols/layouts and install all 9 inventory hooks in <c>cx_host::services::inventory</c>.</summary>
    public static bool Attach(ExtenderLog log, HookService hooks)
    {
        _s.Log = log;
        var cbs = new RustInvCallbacks
        {
            OnSetVisible = (nuint)(delegate* unmanaged[Cdecl]<byte, byte, void>)&OnSetVisibleCb,
            OnYield = (nuint)(delegate* unmanaged[Cdecl]<void>)&OnYieldCb,
            OnNotice = (nuint)(delegate* unmanaged[Cdecl]<byte*, nuint, void>)&OnNoticeCb,
        };
        return RustHost.InvAttach(hooks, in cbs);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnSetVisibleCb(byte show, byte notify)
        => InventoryService.OnSetVisible(show != 0, notify != 0);

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnYieldCb()
        => InventoryService.Yield();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnNoticeCb(byte* msgPtr, nuint len)
    {
        string msg = msgPtr == null || len == 0 ? "" : Encoding.UTF8.GetString(msgPtr, (int)len);
        Notice.Show(_s.Log, msg);
    }

    // ---- hooks / state bridges ----

    /// <summary>Make the hidden stock panel the player's, as its own open does.</summary>
    public static void Adopt() => RustHost.InvAdopt();

    internal static void TrackBarterAdd(uint oid) => RustHost.InvTrackBarterAdd(oid);

    internal static void TrackBagAdd(uint oid) => RustHost.InvTrackBagAdd(oid);

    internal static bool IsBartered(uint oid) => RustHost.InvIsBartered(oid);

    /// <summary>Clear tracked barter offers (e.g. on module unload or test reset).</summary>
    internal static void Clear() => RustHost.InvClearBartered();

    /// <summary>The backpack add counter: taken when a page is asked for, it tells what came after.</summary>
    public static int BagSeq => RustHost.InvBagSeq();

    /// <summary>The equip-slot update counter: bumped on every <c>EquipToInventorySlot</c> call.</summary>
    public static int EquipSeq => RustHost.InvEquipSeq();

    /// <summary>Latest inbound server-forced <c>SelectPanel</c> sequence/page and external inventory-mutating event sequence
    /// (store confirmation/close, dialog entry/close, barter accept/close).</summary>
    public static void ServerEvents(out int panelSeq, out int panelPage, out int extSeq)
        => RustHost.InvServerEvents(out panelSeq, out panelPage, out extSeq);

    /// <summary>Whether the player panel is idle and safe for a silent worn-slot warm-up.</summary>
    public static bool CanWarmup(IntPtr panel) => RustHost.InvCanWarmup(panel);

    /// <summary>Has the server sent an item on backpack page <paramref name="page"/> since <paramref name="since"/>?</summary>
    public static bool BagArrived(int page, int since) => RustHost.InvBagArrived(page, since);

    /// <summary>Drop items remembered on <paramref name="page"/> that were not re-sent after <paramref name="since"/>.</summary>
    public static void PruneBagPage(int page, int since) => RustHost.InvPruneBagPage(page, since);

    // ---- lookups ----

    public static uint PlayerId() => RustHost.InvPlayerId();

    public static IntPtr MyPanel() => RustHost.InvMyPanel();

    public static bool IsMyPanel(IntPtr panel) => RustHost.InvIsMyPanel(panel);

    public static bool ContainerMode(IntPtr panel) => RustHost.InvContainerMode(panel);

    /// <summary>The player's stock inventory is open, alone or beside a container; while the whole interface is hidden it
    /// still is.</summary>
    internal static bool StockOpen(IntPtr panel)
        => panel != IntPtr.Zero && (new CGuiPanel(panel).Active || ContainerMode(panel));

    /// <summary>The backpack page the stock inventory is on, open or not: it asks the server for a page only when the player
    /// picks another, so whoever turns the server's leaves it on this one.</summary>
    internal static int StockPage(IntPtr panel)
    {
        int page = panel == IntPtr.Zero ? 0 : new CPanelInventory(panel).BackpackGrid.Page;
        return (uint)page < InventoryModel.Pages ? page : 0;
    }

    /// <summary>Take every item off the closed stock inventory, as the game does when it closes and never when it opens: what came
    /// for it behind its back would still show at the next open, wherever it went meanwhile.</summary>
    internal static void EmptyStock(IntPtr panel)
    {
        if (panel != IntPtr.Zero && EngineFn.InvClearInventory != null) new CPanelInventory(panel).InvClearInventory();
    }

    /// <summary>Where item <paramref name="oid"/> is with regard to the container open now, or the bag peeked into.</summary>
    internal static InContainer InOpenContainer(uint oid) => (InContainer)RustHost.InvInOpenContainer(oid);

    /// <summary>Have the server send what is in <paramref name="bag"/>, one the player carries, as for an open window but with none and
    /// nothing opened; 0: no more. Only while no container is open, for it would be closed. <see cref="PeekOver"/> when another has
    /// been opened meanwhile, and there is nothing to tell the server.</summary>
    internal static void Peek(uint bag) => RustHost.InvPeek(bag);
    internal static void PeekOver() => RustHost.InvPeekOver();

    /// <summary>The bag peeked into, 0 for none; and a counter bumped by every item that comes of one.</summary>
    internal static uint Peeked => RustHost.InvPeeked();
    internal static int PeekSeq => RustHost.InvPeekSeq();

    /// <summary>The server has taken item <paramref name="oid"/> from the player: until it comes again it is in no backpack, and in no bag
    /// peeked into.</summary>
    internal static void Forget(uint oid) => RustHost.InvForget(oid);

    /// <summary><see cref="BagSeq"/> as item <paramref name="oid"/> last arrived in the backpack, if it still is there as far as the client
    /// knows; 0 for one that is worn from the start, in a bag, on offer in a trade, on the ground, or never shown.</summary>
    internal static int InBackpack(uint oid) => RustHost.InvInBackpack(oid);

    /// <summary>The backpack page item <paramref name="oid"/> lies on, or lay when the client last heard, in the game's own window.</summary>
    internal static OnPage PageOf(uint oid) => (OnPage)RustHost.InvPageOf(oid);

    /// <summary>The bag that is open, 0 while none is or the container is no item. A bag has one page.</summary>
    internal static uint OpenBag()
    {
        IntPtr panel = MyPanel();
        if (!ContainerMode(panel)) return 0;
        var p = new CPanelInventory(panel);
        return p.ContainerIsItem != 0 ? p.ContainerOid : 0;
    }

    /// <summary>The container that is open, a bag or an object in the world, 0 while none is.</summary>
    internal static uint OpenContainer()
    {
        IntPtr panel = MyPanel();
        return ContainerMode(panel) ? new CPanelInventory(panel).ContainerOid : 0;
    }

    /// <summary>The CX window covers the pointer while the target cursor grades: <paramref name="obj"/> is the CNWCObject* of
    /// the item under it, Zero over an empty cell or the frame. Game thread, per frame; allocates nothing.</summary>
    internal static bool Cover(InventoryWindow w, out IntPtr obj)
    {
        obj = IntPtr.Zero;
        if (!w.Aim(out uint oid)) return false;
        if (oid == InventoryModel.Invalid) return true;
        obj = RustHost.InvItemNwcObject(oid);
        return true;
    }

    /// <summary>Resolve the engine's live target cursor at item <paramref name="oid"/>.</summary>
    public static string FireTarget(uint oid)
    {
        IntPtr mode = TargetFire.Live();
        if (mode == IntPtr.Zero) return "no target mode is up";
        IntPtr obj = RustHost.InvItemNwcObject(oid);
        if (obj == IntPtr.Zero) return "not an item";
        if (!TargetFire.Fire(mode, obj)) return "the fire hooks are not up";
        return TargetFire.Live() == IntPtr.Zero ? "resolved" : "the mode refused it and stays up";
    }

    public static int Mods() => RustHost.InvMods();

    // ---- per-frame snapshots ----

    private static InvItem FromRust(in RustInvItemData r) => new()
    {
        Oid = r.Oid,
        X = r.X,
        Y = r.Y,
        W = r.W,
        H = r.H,
        Stack = r.Stack,
        BaseId = r.BaseId,
        SlotMask = r.SlotMask,
        Ghost = r.Ghost,
        Stackable = r.Stackable,
        Container = r.Container,
        CastSpell = r.CastSpell,
        Unusable = r.Unusable,
        Unidentified = r.Unidentified,
    };

    /// <summary>Copy the player's inventory into <paramref name="m"/>. Render thread; allocates nothing.</summary>
    public static void Fill(InventoryModel m)
    {
        RustInvFillBackpackResult res = RustHost.InvFillBackpack(_s.EqBuf, _s.BagBuf);
        if (res.Ok == 0) { m.Count = 0; return; }
        for (int i = 0; i < m.Equipped.Length; i++) m.Equipped[i] = FromRust(in _s.EqBuf[i]);
        m.Gold = res.Gold;
        m.WeightTenths = res.WeightTenths;
        int n = Math.Min(res.Count, m.Items.Length);
        for (int i = 0; i < n; i++) m.Items[i] = FromRust(in _s.BagBuf[i]);
        m.Count = n;
        if (res.EpochBumped != 0) m.Epoch++;
    }

    /// <summary>The id each paper-doll slot shows (<see cref="InventoryModel.Slots"/> order): the stock panel's slot box,
    /// else the creature's own slot (<paramref name="worn"/>, by the mask's bit) for a panel never built.</summary>
    internal static void WornIds(ReadOnlySpan<uint> boxes, ReadOnlySpan<uint> worn, Span<uint> ids)
        => RustHost.InvResolveWornIds(boxes, worn, ids);

    /// <summary>Mirror the player's open container into <paramref name="m"/>. Render thread, no allocation when steady.</summary>
    public static void FillLoot(LootModel m, IntPtr panel, long now, long grace)
    {
        RustInvFillLootResult res = RustHost.InvFillLoot(
            panel, m.Oid, m.IsItem, m.OpenedAt, m.Awaiting, m.Fresh, now, grace, _s.LootBuf, out string? title);
        if (res.Reset != 0)
        {
            m.Reset(res.Oid, now);
            if (res.Open == 0) return;
            m.IsItem = res.IsItem != 0;
            m.Title = title ?? "";
            m.Pages = res.Pages;
            if (m.Pages > 1) m.Ask(0, now);
        }
        if (res.Open == 0) return;
        m.Pages = res.Pages;
        m.EnginePage = res.EnginePage;
        if (res.ArrivedPage >= 0) m.Arrived(res.ArrivedPage);
        if (res.ArrivedGrace != 0) m.Arrived(0);
        int n = Math.Min(res.Count, m.Items.Length);
        for (int i = 0; i < n; i++) m.Items[i] = FromRust(in _s.LootBuf[i]);
        m.Count = n;
        if (res.EpochBumped != 0) m.Epoch++;
    }

    /// <summary>Turn the stock container view one page forward or back.</summary>
    public static void LootStep(IntPtr panel, bool forward) => RustHost.InvLootStep(panel, forward);

    /// <summary>Close the open container via <c>SetContainerGUIVisible(0, notify: 1)</c> so the server closes only the container and keeps the inventory open.</summary>
    public static void CloseContainer(IntPtr panel) => RustHost.InvCloseContainer(panel);

    /// <summary>Mark the cached AC and max-weight labels stale so the next draw re-reads them.</summary>
    public static void InvalidateLabels() => RustHost.InvInvalidateLabels();

    /// <summary>Clear remembered label inputs and tracked barter offers (e.g. on module unload or relog).</summary>
    public static void ResetLabels() => RustHost.InvResetLabels();

    /// <summary>Run the stock <c>SetCharacterData</c> when stale (or forced) and refresh AC and max-weight labels.</summary>
    public static void RefreshLabels(InventoryModel m, bool force = false)
    {
        if (RustHost.InvRefreshLabels(force, out string ac, out string maxWeight))
        {
            m.ArmorClass = ac;
            m.MaxWeight = maxWeight;
        }
    }

    /// <summary>The item's display name as the stock panel builds it (<c>CNWCItem::GetName(1)</c>).</summary>
    public static string Name(uint oid) => RustHost.InvItemName(oid);

    /// <summary>The item's tooltip text matching <c>CGuiInvbox::ShowInvItemToolTip</c> (name plus any text-bubble override).</summary>
    public static string ItemTooltip(uint oid) => RustHost.InvItemTooltip(oid);

    // ---- senders ----

    public static void Status(bool visible) => RustHost.InvSendStatus(visible);

    public static void SelectPanel(int page) => RustHost.InvSendSelectPanel(page);

    public static void Equip(uint oid, uint mask) => RustHost.InvSendEquip(oid, mask);

    public static void Unequip(uint oid, int x, int y, uint target) => RustHost.InvSendUnequip(oid, x, y, target);

    public static void Move(uint oid, int x, int y, uint target) => RustHost.InvSendMove(oid, x, y, target);

    public static void UseObject(uint oid) => RustHost.InvSendUseObject(oid);

    public static void Split(uint oid, int count) => RustHost.InvSendSplit(oid, count);

    public static void Merge(uint dst, uint src) => RustHost.InvSendMerge(dst, src);

    public static void DoubleClick(uint oid) => RustHost.InvDoubleClick(oid);

    /// <summary>The item's own radial (<c>CNWCItem::ActivateRadialMenu</c>), opened at screen px (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static void Radial(uint oid, int x, int y, int flags = -1)
    {
        RadialService.OpenAt = (x, y);
        try { RustHost.InvActivateRadial(oid, flags); }
        finally { RadialService.OpenAt = null; }
    }

    // ---- world pick, quickbar, barter, store, gold ----

    private static RustInvWorldHit ToRustHit(in WorldHit w) => new()
    {
        Kind = (byte)w.Kind,
        Oid = w.Oid,
        ObjType = w.Type,
        Px = w.Point.X,
        Py = w.Point.Y,
        Pz = w.Point.Z,
    };

    public static WorldHit PickWorld(int sx, int sy)
    {
        RustInvWorldHit r = RustHost.InvPickWorld(sx, sy);
        return new WorldHit((WorldKind)r.Kind, r.Oid, r.ObjType, new Vector3(r.Px, r.Py, r.Pz));
    }

    public static string? DropVerb(uint oid, bool notBackpack, in WorldHit w)
    {
        RustInvWorldHit rh = ToRustHit(in w);
        return RustHost.InvDropVerb(oid, notBackpack, in rh) switch
        {
            VerbDrop => "drop",
            VerbUse => "use",
            VerbBarter => "barter",
            _ => null,
        };
    }

    public static IntPtr QuickButtonAt(int sx, int sy, out int slot) => RustHost.InvQuickButtonAt(sx, sy, out slot);

    public static void AssignQuickButton(IntPtr button, uint oid) => RustHost.InvAssignQuickButton(button, oid);

    /// <summary>The player's own items the server has sent so far, into <paramref name="ids"/>: the backpack's, those in a
    /// bag of theirs that is open or peeked into, then the worn ones; returns how many. Safe with the inventory closed.</summary>
    internal static int OwnItems(Span<uint> ids) => RustHost.InvOwnItems(ids);

    public static IntPtr GuiObjectAt(int sx, int sy, out int tag) => RustHost.InvGuiObjectAt(sx, sy, out tag);

    /// <summary>Does item <paramref name="oid"/>, dropped on the engine GUI object <paramref name="gui"/>, get used on a creature? True
    /// for a potion on the party-bar portrait of the player or one of their associates, with that creature as the target.</summary>
    public static bool PortraitTarget(IntPtr gui, uint oid, out WorldHit w)
    {
        uint target = RustHost.InvPortraitTarget(gui, oid);
        bool takes = target != InventoryModel.Invalid;
        w = takes ? new WorldHit(WorldKind.Object, target, HitCreature, default) : default;
        return takes;
    }

    public static void Offer(IntPtr box, uint oid) => RustHost.InvOffer(box, oid);

    public static (uint Oid, int W, int H) StoreDrag()
    {
        RustInvStoreDrag d = RustHost.InvStoreDrag();
        return (d.Oid, d.W, d.H);
    }

    /// <summary>The item the engine is dragging off the player's own side of a trade, and its size in cells.</summary>
    public static (uint Oid, int W, int H) BarterDrag()
    {
        RustInvStoreDrag d = RustHost.InvBarterDrag();
        return (d.Oid, d.W, d.H);
    }

    public static void Buy(uint oid, int x, int globalY) => RustHost.InvSendBuy(oid, x, globalY);

    /// <summary>Take an offered item back out of the trade, to a backpack cell or one the server picks.</summary>
    public static void Reclaim(uint oid, int x, int globalY) => RustHost.InvSendBarterRemove(oid, x, globalY);

    public static void PriceInStore(uint oid) => RustHost.InvPriceInStore(oid);

    public static void Sell(uint oid) => RustHost.InvSendSell(oid);

    public static void DropOn(string verb, uint oid, in WorldHit w)
    {
        byte code = verb switch
        {
            "drop" => VerbDrop,
            "use" => VerbUse,
            "barter" => VerbBarter,
            _ => 0,
        };
        if (code == 0) return;
        RustInvWorldHit rh = ToRustHit(in w);
        RustHost.InvSendDropOn(code, oid, in rh);
    }

    public static bool GoldTarget(in WorldHit w, out uint target)
    {
        RustInvWorldHit rh = ToRustHit(in w);
        return RustHost.InvGoldTarget(in rh, out target);
    }

    public static void SendGold(uint target, int amount, in WorldHit w)
    {
        RustInvWorldHit rh = ToRustHit(in w);
        RustHost.InvSendGold(target, amount, in rh);
    }

    public static int Gold() => RustHost.InvGold();

    /// <summary>A refusal the player must see.</summary>
    public static void Feedback(string text) => Notice.Show(_s.Log, text);

    /// <summary>Plays the interface sound <paramref name="resref"/> once, as the stock panel plays its refusals.</summary>
    public static void GuiSound(string resref) => RustHost.InvGuiSound(resref);
}
