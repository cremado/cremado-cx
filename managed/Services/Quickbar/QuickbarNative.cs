using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CX.Engine;
using CX.Framework;
using CX.Ui;

namespace CX.Services.Quickbar;

/// <summary>What one engine quick button shows, read for the CX bar each frame.</summary>
internal readonly record struct QuickSlot(byte Type, uint Item, uint Item2, int Param, bool Disabled, int Outline, string Icon, string Count, long Spell = 0, ulong CommandSig = 0);

/// <summary>
/// The engine side of the CX quickbar. The engine's <c>CPanelQuickBar</c> stays alive off-screen and keeps doing all of
/// the work -- the server sync, counts, ghosting, every action -- while CX draws its 36 buttons, each read off its button:
/// the icon's resref and the count label's text. The GUI hit-test answers a CX slot with its engine button, so a click, a
/// right-click menu or a drop there is the engine's own; its tooltip text is CX's to show. The buttons of CX's own sets are
/// 36..71, engine buttons too, in a panel of their own (<see cref="ExtraPanel"/>).
/// </summary>
internal static unsafe partial class QuickbarNative
{
    /// <summary>The trampolines and each button's icon and count as last decoded, one lifetime: the session.</summary>
    private sealed class QuickbarNativeState
    {
        /// <summary>Every setter a slot swap calls resolved; off, the bar works and its buttons stay put.</summary>
        public bool SwapReady;
        /// <summary>Item cast-spell background icon layout and symbols resolved; off, item slots draw the item alone.</summary>
        public bool ItemBgReady;
        public string Caught = "";
        /// <summary>The count label's text as its lines spell it (<see cref="CountRaw"/>) and as the bar shows it.</summary>
        public readonly string[] Icon = new string[AllButtons], CountRaw = new string[AllButtons], Count = new string[AllButtons];
        /// <summary>Per-button cached <c>iprp_spells.2da</c> lookup: table pointer, property subtype (-1 empty), resolved spell id.</summary>
        public readonly IntPtr[] SpellTable = new IntPtr[AllButtons];
        public readonly int[] SpellSubType = new int[AllButtons], SpellId = new int[AllButtons];
        public QuickbarNativeState()
        {
            Array.Fill(Icon, ""); Array.Fill(CountRaw, ""); Array.Fill(Count, "");
            Array.Fill(SpellSubType, -1); Array.Fill(SpellId, -1);
        }
    }

    private static QuickbarNativeState _s = new();

    /// <summary>The game's own buttons, which the server keeps; and every button, CX's own sets' after them, twelve each.</summary>
    internal const int Buttons = EngineLayout.QuickbarButtonCount, AllButtons = Buttons + (QuickbarLayout.AllSets - QuickbarLayout.Sets) * QuickbarLayout.Slots;
    /// <summary>The disabled bit of <see cref="EngineLayout.GuiObjectFlags"/>.</summary>
    private const uint FlagDisabled = 1;
    /// <summary><see cref="QuickSlot.Type"/> of an item button (<c>HandleLeftButton</c>'s case 1).</summary>
    internal const byte TypeItem = 1;
    /// <summary><see cref="QuickSlot.Type"/> of a spell button (<c>HandleLeftButton</c>'s case 2).</summary>
    internal const byte TypeSpell = 2;
    /// <summary><see cref="QuickSlot.Type"/> of a command-line text macro button (<c>HandleLeftButton</c>'s case 0x12).</summary>
    internal const byte TypeCommandLine = 0x12; // not-an-offset: CGuiQuickButton type enum
    /// <summary><see cref="QuickSlot.Type"/> of a spell-like ability button (<c>HandleLeftButton</c>'s case 0x2c).</summary>
    internal const byte TypeSla = 0x2c; // not-an-offset: CGuiQuickButton type enum
    /// <summary><see cref="QuickSlot.Type"/> of an associate's command, whose target is an object id.</summary>
    internal const byte TypeAssociate = 0x27; // not-an-offset: CGuiQuickButton type enum
    /// <summary>Item property type id for Cast Spell (<c>ITEM_PROPERTY_CAST_SPELL</c>).</summary>
    private const ushort PropertyCastSpell = 15;
    /// <summary>Sentinel byte/low-byte for no assigned property index or no sub-radial spell index (<c>0xff</c>).</summary>
    private const int NoProperty = 255;
    private const byte NoSubRadial = 255;
    /// <summary><see cref="QuickSlot.Outline"/>: none, an equipped item, an active mode.</summary>
    internal const int OutlineNone = 0, OutlineEquip = 1, OutlineMode = 2;
    private static readonly IntPtr RulesSym = Native.Sym(SymbolMap.Rules);
    private static ReadOnlySpan<byte> AnimEquip => "qbEquip\0"u8;
    private static ReadOnlySpan<byte> AnimMode => "qbMode\0"u8;

    /// <summary>Arm the three hooks in Rust; false (and a logged reason) leaves the stock bar the only one.</summary>
    public static bool Attach(ExtenderLog log, HookService hooks)
    {
        if (!SymbolMap.Require(log, "CX quickbar", SymbolMap.QuickbarClickButton,
                               SymbolMap.QuickButtonHandleLeftButton, SymbolMap.GuiObjectHitCheck, SymbolMap.GuiMan,
                               SymbolMap.GuiManShowTooltipText)) return false;
        if (!EngineLayout.Require(log, "CX quickbar", "CGuiQuickButton", "CGuiButton", "CGuiObject", "CGuiIcon", "CPanelQuickBar", "CGuiInGame", "CGuiDragSource", "CGuiMan")) return false;
        if (DragMove == IntPtr.Zero) log.Always("QuickbarService: no CGuiDragSource::HandleMouseMoveCaptured -- a drop on the CX bar's grip falls through and a dragged icon draws under the bar");
        _s.SwapReady = SymbolMap.Require(log, "CX quickbar slot drag", SymbolMap.QuickbarSendButton, SymbolMap.QuickbarSetEmpty, SymbolMap.QuickbarSetItem,
            SymbolMap.QuickbarSetSkill, SymbolMap.QuickbarSetFeat, SymbolMap.QuickbarSetDialog, SymbolMap.QuickbarSetAttack, SymbolMap.QuickbarSetEmote,
            SymbolMap.QuickbarSetModeToggle, SymbolMap.QuickbarSetQuickChat, SymbolMap.QuickbarSetCancelPoly, SymbolMap.QuickbarSetFamiliar,
            SymbolMap.QuickbarSetExamine, SymbolMap.QuickbarSetBarter, SymbolMap.QuickbarSetRollDie, SymbolMap.QuickbarSetAssociate,
            SymbolMap.QuickButtonSetSpell, SymbolMap.QuickButtonSetSla, SymbolMap.QuickButtonSetCommand,
            SymbolMap.ExoStringInit, SymbolMap.ExoStringDtor);
        _s.ItemBgReady = SymbolMap.Require(log, "CX quickbar item spell background",
                                           SymbolMap.Rules, SymbolMap.GetGameObject, SymbolMap.C2DAGetINTEntry,
                                           SymbolMap.ExoStringInit, SymbolMap.ExoStringDtor)
                      && EngineLayout.Require(log, "CX quickbar item spell background",
                                              "CNWRules", "CTwoDimArrays", "CNWCItem", "CNWItemProperty",
                                              "CNWSpellArray", "CNWSpell", "CGameObject");
        if (RustHost.QuickbarInitNative(hooks,
            (nuint)(delegate* unmanaged[Cdecl]<int, int, int>)&OnRustHit,
            (nuint)(delegate* unmanaged[Cdecl]<IntPtr, void>)&OnRustCatchTip)) return true;
        log.Always("QuickbarService: the CX quickbar stands down -- a hook was refused (see the hook: lines above)");
        return false;
    }

    // ---- Rust hook callbacks ----

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int OnRustHit(int x, int sy)
    {
        if (QuickbarService.CxShowing)
        {
            if (QuickbarService.SlotDragging) return QuickbarService.OverBar(x, sy) ? HitNothing : -1;
            int slot = QuickbarService.SlotAt(x, sy);
            if (slot >= 0) return slot;
            if (QuickbarService.OverCompass(x, sy)) return HitCompass;
        }
        if (!EngineDragging()) return -1;
        Window? w = UiHost.HitTest(x, sy);
        return DropOver(w is { CapturesPointer: true }, w != null && RustHost.UiOverGuiWindow((byte)w.Layer, true),
                        Chat.ChatService.Covers(x, sy));
    }

    /// <summary>What a point answers while an item is dragged out of a stock panel, when no bar button is there. CX draws its windows where the
    /// engine sees the bare world, so an item let go over one would drop on the ground, open a trade or, a potion, be drunk. A window that
    /// takes the pointer keeps the item, whole where it lies over the stock panels (<paramref name="overGui"/>), else only where no stock
    /// panel is drawn on it; so does a chat window's frame, whose background no click takes.</summary>
    internal static int DropOver(bool window, bool overGui, bool chat) => window && overGui ? HitCompass : window || chat ? HitKept : -1;

    /// <summary>Answers of <see cref="OnRustHit"/> that are no slot: nothing at all; the game's compass panel, for CX's compass, which stands
    /// in for it, and for a dragged item that must stay where it was; and that same answer only where no stock panel has the point.</summary>
    internal const int HitNothing = -2, HitCompass = -3, HitKept = -4;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnRustCatchTip(IntPtr text) => _s.Caught = Native.ReadExo(text);

    /// <summary>Button <paramref name="b"/>'s tooltip as the engine words it (its own <c>HandleTriggerTooltip</c>),
    /// decoded with inline colour tokens and newlines intact; "" when it has none. Allocates: call on a hover change, not per frame.</summary>
    public static string TipText(int b)
    {
        IntPtr p = Button(b);
        if (p == IntPtr.Zero) return "";
        _s.Caught = ""; RustHost.QuickbarSetCatchingTip(true);
        try { new CGuiQuickButton(p).HandleTriggerTooltip(); }
        finally { RustHost.QuickbarSetCatchingTip(false); }
        return _s.Caught.Length == 0 ? "" : ColorTokens.DecodeEngineText(_s.Caught).Trim();
    }

    // ---- reads ----

    private static readonly IntPtr DragMove = Native.Sym(SymbolMap.DragSourceMoveCaptured);

    /// <summary>The engine's live drag past its slop and the <c>CGuiIcon*</c> it drags (zero when it shows none): the mouse
    /// captor whose <c>HandleMouseMoveCaptured</c> slot is the drag source's, which no derived source overrides.</summary>
    public static bool EngineDrag(out IntPtr icon)
    {
        icon = IntPtr.Zero;
        IntPtr gm = Native.Sym(SymbolMap.GuiMan);
        if (gm == IntPtr.Zero || *(IntPtr*)gm == IntPtr.Zero || DragMove == IntPtr.Zero) return false;
        IntPtr src = new CGuiMan(*(IntPtr*)gm).MouseCapture;
        if (src == IntPtr.Zero || new CGuiDragSource(src).HandleMouseMoveCapturedFn != DragMove) return false;
        var drag = new CGuiDragSource(src);
        if (drag.Dragging == 0) return false;
        icon = drag.Icon;
        return true;
    }

    public static bool EngineDragging() => EngineDrag(out _);

    /// <summary>The live <c>CPanelQuickBar*</c>, or zero outside a module.</summary>
    public static IntPtr Panel()
    {
        IntPtr app = PlayerIdentity.App();
        if (app == IntPtr.Zero) return IntPtr.Zero;
        CClientExoAppInternal intern = new CClientExoApp(app).Internal;
        return intern.IsNull || intern.InGameGui.IsNull ? IntPtr.Zero : intern.InGameGui.Quickbar;
    }

    /// <summary>The game's own conversation panel is there.</summary>
    internal static bool GameDialogOpen()
    {
        IntPtr app = PlayerIdentity.App();
        CClientExoAppInternal intern = app == IntPtr.Zero ? default : new CClientExoApp(app).Internal;
        return !intern.IsNull && !intern.InGameGui.IsNull && intern.InGameGui.Dialog != IntPtr.Zero;
    }

    /// <summary>Button <paramref name="b"/> (set × 12 + column, the CapsLock set's 36..47, the Alt set's 48..59, the Ctrl+Shift set's 60..71), or zero.</summary>
    public static IntPtr Button(int b) => Button(Panel(), b);

    /// <summary>Button <paramref name="b"/>, <paramref name="panel"/> being the game's own panel, already walked to.</summary>
    public static IntPtr Button(IntPtr panel, int b)
    {
        if ((uint)b >= AllButtons) return IntPtr.Zero;
        IntPtr home = Home(panel, b, out int slot);
        return home == IntPtr.Zero ? IntPtr.Zero : new CPanelQuickBar(home).Button(slot);
    }

    /// <summary>The panel button <paramref name="b"/> lives in, <paramref name="panel"/> or that of CX's own sets, and its slot there.</summary>
    private static IntPtr Home(IntPtr panel, int b, out int slot)
    {
        bool extra = b >= Buttons;
        slot = extra ? b - Buttons : b;
        return extra ? ExtraPanel.Panel : panel;
    }

    /// <summary>The button <paramref name="button"/> is (0..71), in the game's own panel or that of CX's own sets; -1 for neither.</summary>
    internal static int IndexOf(IntPtr button)
    {
        int own = Index(Panel(), button);
        if (own >= 0) return own;
        int extra = Index(ExtraPanel.Panel, button);
        return (uint)extra < AllButtons - Buttons ? Buttons + extra : -1;
    }

    /// <summary>Slot index (0..35) of <paramref name="button"/> within <paramref name="panel"/>, or -1 when outside it.</summary>
    internal static int Index(IntPtr panel, IntPtr button)
    {
        if (panel == IntPtr.Zero || button == IntPtr.Zero) return -1;
        long off = (long)button - (long)panel - EngineLayout.QuickbarButtons;
        return RustHost.QuickbarButtonIndexFromOffset(off, EngineLayout.QuickbarButtonStride);
    }

    /// <summary>Pure occlusion and routing decision for dropping onto either the CX quickbar or the native quickbar:
    /// an engine modal, another CX window covering the point, or (for the native bar) a covering NUI window declines.</summary>
    internal static int ResolveDropSlot(
        bool modalUp, Window? over, bool cxShowing, int cxSlot, bool nuiCovers, int nativeSlot)
        => RustHost.QuickbarResolveDropSlot(modalUp, over != null && !QuickbarService.IsBar(over), cxShowing, cxSlot, nuiCovers, nativeSlot);

    /// <summary>Quickbar slot (0..35, those of CX's own sets 36..71) under screen point (<paramref name="sx"/>, <paramref name="sy"/>) on either
    /// the CX quickbar (when shown) or the native quickbar, or -1 when none or occluded by another window/modal.</summary>
    internal static int SlotAtScreen(int sx, int sy)
    {
        bool modalUp = Native.ModalPanelUp();
        Window? over = UiHost.HitTest(sx, sy);
        bool cxShowing = QuickbarService.CxShowing;
        if (modalUp || (over != null && !QuickbarService.IsBar(over))) return -1;
        int cxSlot = cxShowing ? QuickbarService.SlotAt(sx, sy) : -1;
        bool nuiCovers = !cxShowing && UiInputService.NuiCovers(sx, sy);
        int nativeSlot = !cxShowing && !nuiCovers ? NativeSlotAt(sx, sy) : -1;
        return ResolveDropSlot(modalUp, over, cxShowing, cxSlot, nuiCovers, nativeSlot);
    }

    private static int NativeSlotAt(int sx, int sy)
    {
        if (!EngineLayout.KeyOk || EngineFn.GuiObjectHitCheck == null) return -1;
        IntPtr gmp = Native.Sym(SymbolMap.GuiMan);
        IntPtr gm = gmp == IntPtr.Zero ? IntPtr.Zero : *(IntPtr*)gmp;
        IntPtr panel = Panel();
        if (gm == IntPtr.Zero || panel == IntPtr.Zero) return -1;
        var man = new CGuiMan(gm);
        IntPtr obj = man.GuiObjectHitCheck(sx, man.VpHeight - sy, 1, 1);
        return Index(panel, obj);
    }

    internal static bool HasItem(uint oid) => oid != 0 && oid != Inventory.InventoryModel.Invalid;

    /// <summary>An item button's <paramref name="param"/> asks for none of the item's properties: it equips it, or uses the item itself.</summary>
    internal static bool NoItemProperty(int param) => (param & NoProperty) == NoProperty;

    /// <summary>The engine greyed <paramref name="button"/>: its press does nothing.</summary>
    internal static bool Disabled(IntPtr button) => (new CGuiObject(button).Flags & FlagDisabled) != 0;

    /// <summary>Reset per-button cached <c>iprp_spells.2da</c> lookups when leaving a module.</summary>
    internal static void ClearSpellCache()
    {
        Array.Clear(_s.SpellTable);
        Array.Fill(_s.SpellSubType, -1);
        Array.Fill(_s.SpellId, -1);
    }

    /// <summary>Button <paramref name="b"/> of <paramref name="panel"/> as it stands. The game thread, inside the present; allocates
    /// only when the button's icon or count changed since the last read.</summary>
    public static QuickSlot Read(IntPtr panel, int b)
    {
        IntPtr p = Button(panel, b);
        if (p == IntPtr.Zero) return default;
        var qb = new CGuiQuickButton(p);
        IntPtr anim = new CGuiButton(p).NormalAnim;
        int outline = anim == IntPtr.Zero ? OutlineNone : NameIs(anim, AnimEquip) ? OutlineEquip : NameIs(anim, AnimMode) ? OutlineMode : OutlineNone;
        byte type = qb.Type;
        uint item = qb.ItemOid, item2 = qb.ItemOid2;
        int param = qb.Param;
        long spell = type == TypeSpell || type == TypeSla ? qb.Spell : 0;
        ulong commandSig = type == TypeCommandLine ? RustHost.QuickbarCommandSig(p) : 0;
        string icon = type == TypeItem ? ItemSpellIcon(item, item2, param, b) : DecodeIcon(qb.Icon, b);
        return new QuickSlot(type, item, item2, param, Disabled(p), outline, icon, Count(qb, b), spell, commandSig);
    }

    /// <summary>Button <paramref name="b"/>'s icon name, lower-case: the string last decoded while <paramref name="raw"/>
    /// still spells it, a new one only when the resref changed.</summary>
    internal static string DecodeIcon(ReadOnlySpan<byte> raw, int b)
    {
        int n = raw.IndexOf((byte)0);
        if (n >= 0) raw = raw[..n];
        if (raw.IsEmpty) return "";
        if (Ascii.EqualsIgnoreCase(raw, _s.Icon[b])) return _s.Icon[b];
        Span<char> name = stackalloc char[ResRef.Chars];
        Ascii.ToLower(raw, name, out int w);
        return _s.Icon[b] = new string(name[..w]);
    }

    /// <summary>Base item types for which vanilla <c>SetButtonItem</c> suppresses the spell background icon (bits in <c>0x80000004000021</c> from base 49, including spell scrolls at 75).</summary>
    internal static bool SuppressesSpellBackground(int baseItem) => RustHost.QuickbarSuppressesSpellBg(baseItem);

    /// <summary>Unpack an assigned cast-spell property subtype and optional sub-radial index from an item quickbutton's <c>param</c>.</summary>
    internal static bool TryReadCastSpellProp(CNWCItem item, int param, out ushort subType, out byte subRadial)
    {
        subType = 0; subRadial = NoSubRadial;
        if (item.IsNull || SuppressesSpellBackground(item.BaseItem)) return false;
        int propIndex = RustHost.QuickbarUnpackCastSpellParam(param, out byte sr);
        if (propIndex < 0) return false;
        int count = item.ActivePropertyCount;
        CNWItemProperty props = item.ActiveProperties;
        if (props.IsNull || propIndex >= count) return false;
        CNWItemProperty prop = props[propIndex];
        if (prop.PropertyName != PropertyCastSpell) return false;
        subType = prop.SubType;
        subRadial = sr;
        return true;
    }

    /// <summary>Per-button cached <c>iprp_spells.2da</c> subtype-&gt;spell id lookup; avoids per-frame native CExoString churn in steady state.</summary>
    internal static int CachedSpellId(int b, IntPtr table, ushort subType, delegate*<IntPtr, ushort, int> lookup)
    {
        if (_s.SpellTable[b] == table && _s.SpellSubType[b] == subType) return _s.SpellId[b];
        int id = lookup(table, subType);
        _s.SpellTable[b] = table; _s.SpellSubType[b] = subType;
        return _s.SpellId[b] = id;
    }

    private static int LookupItemPropSpellId(IntPtr table, ushort subType)
    {
        if (table == IntPtr.Zero || EngineFn.C2DAGetINTEntry == null || EngineFn.ExoStringInit == null || EngineFn.ExoStringDtor == null)
            return -1;
        ExoStringRec col = default;
        ReadOnlySpan<byte> name = "SpellIndex\0"u8;
        fixed (byte* p = name) EngineFn.ExoStringInit((IntPtr)(&col), p, uint.MaxValue);
        int spellId = -1;
        int found = EngineFn.C2DAGetINTEntry(table, subType, (IntPtr)(&col), &spellId);
        EngineFn.ExoStringDtor((IntPtr)(&col));
        return found != 0 ? spellId : -1;
    }

    /// <summary>Resolve a spell (and optional sub-radial variant) icon resref span, or empty when invalid.</summary>
    internal static ReadOnlySpan<byte> SpellIconResRef(CNWSpellArray spells, int spellId, byte subRadial)
    {
        CNWSpell spell = spells.SpellAt(spellId);
        if (spell.IsNull) return default;
        if (subRadial != NoSubRadial && spell.SubRadialSpellCount != 0)
        {
            ReadOnlySpan<uint> subs = spell.SubRadialList;
            if (subRadial >= subs.Length) return default;
            spell = spells.SpellAt((int)subs[subRadial]);
            if (spell.IsNull) return default;
        }
        return spell.IconResRef;
    }

    private static string ItemSpellIcon(uint itemOid, uint itemOid2, int param, int b)
    {
        if (!_s.ItemBgReady || !HasItem(itemOid) || HasItem(itemOid2) || NoItemProperty(param)) return "";
        CNWRules rules = Rules();
        if (rules.IsNull || !TryReadCastSpellProp(Item(itemOid), param, out ushort subType, out byte subRadial)) return "";
        CNWSpellArray spells = rules.SpellArray;
        IntPtr arrays = rules.TwoDimArrays;
        IntPtr table = arrays == IntPtr.Zero ? IntPtr.Zero : new CTwoDimArrays(arrays).ItemPropCastSpell;
        if (spells.IsNull || table == IntPtr.Zero) return "";
        int spellId = CachedSpellId(b, table, subType, &LookupItemPropSpellId);
        return DecodeIcon(SpellIconResRef(spells, spellId, subRadial), b);
    }

    /// <summary>The most lines and bytes a line of a count label is read to: a count is a number or a mark, a command label a few words.</summary>
    private const int CountLines = 4, CountLineBytes = 256;

    /// <summary>Button <paramref name="b"/>'s count as its label shows it, "" with no label (an empty count frees it): the string
    /// last decoded while the label's lines still spell it, a new one only when they changed.</summary>
    private static string Count(CGuiQuickButton qb, int b)
    {
        CAurString label = qb.CountLabel;
        if (label.IsNull) return "";
        string last = _s.CountRaw[b];
        int lines = Math.Min(label.GetTextLineCount(), CountLines), at = 0;
        bool same = true;
        for (int k = 0; same && k < lines; k++)
        {
            byte* p = (byte*)label.GetTextLine(k);
            for (int j = 0; same && p != null && j < CountLineBytes && p[j] != 0; j++) same = at < last.Length && last[at++] == p[j];
        }
        if (same && at == last.Length) return _s.Count[b];
        var sb = new StringBuilder();
        for (int k = 0; k < lines; k++)
        {
            byte* p = (byte*)label.GetTextLine(k);
            for (int j = 0; p != null && j < CountLineBytes && p[j] != 0; j++) sb.Append((char)p[j]);
        }
        _s.CountRaw[b] = sb.ToString();
        return _s.Count[b] = Native.EngineText(_s.CountRaw[b]);
    }

    private static bool NameIs(IntPtr s, ReadOnlySpan<byte> z)
    {
        var name = new ReadOnlySpan<byte>((void*)s, z.Length);
        for (int i = 0; i < z.Length; i++) if (name[i] != z[i]) return false;
        return true;
    }

    /// <summary>Pure gate for <see cref="Press"/> matching <c>CClientExoAppInternal::HandleInputEvent</c>:
    /// requires a live button, the Options panel shut, and either no player creature or a commandable one
    /// (<c>AiFlags != 0</c>). <see cref="Native.ModalPanelUp"/> is intentionally omitted so hotkeys like
    /// Examine work while <c>CGuiExaminePanel</c> is open; typing modals are already filtered by
    /// <c>keyboard_mode_active</c> before <c>FireChords</c>.</summary>
    internal static bool CanPress(IntPtr button, bool optionsOpen, bool hasCreature, bool aiActive)
        => RustHost.QuickbarCanPress(button != IntPtr.Zero, optionsOpen, hasCreature, aiActive);

    /// <summary>Press button <paramref name="b"/> as its key would: the stock key's own gates first -- no player creature,
    /// or one the player commands (<c>HandleInputEvent</c>'s test), and the Options panel shut.
    /// <see cref="Native.ModalPanelUp"/> is intentionally omitted here to match <c>CClientExoAppInternal::HandleInputEvent</c>
    /// (so hotkeys like Examine work while <c>CGuiExaminePanel</c> is open, while typing modals are already filtered by
    /// <c>keyboard_mode_active</c> before <c>FireChords</c>).</summary>
    public static void Press(int b)
    {
        IntPtr button = Button(b);
        bool optionsOpen = GameGate.OptionsOpen;
        if (button == IntPtr.Zero || optionsOpen) return;
        IntPtr app = PlayerIdentity.App();
        uint me = app == IntPtr.Zero ? Inventory.InventoryModel.Invalid : new CClientExoApp(app).Internal.PlayerCreatureId;
        IntPtr cre = me == Inventory.InventoryModel.Invalid ? IntPtr.Zero : EngineFn.GetGameObject(app, me);
        bool aiActive = cre == IntPtr.Zero || new CNWCCreature(cre).AiFlags != 0;
        if (!CanPress(button, optionsOpen, cre != IntPtr.Zero, aiActive)) return;
        UiSound.PlayButton();
        EngineFn.QuickButtonHandleLeftButton(button);
    }

    // ---- how many are left ----

    /// <summary>Properties whose every use takes one off the stack: <c>ITEM_PROPERTY_THIEVES_TOOLS</c>, <c>_TRAP</c>, <c>_HEALERS_KIT</c>.</summary>
    private const ushort PropertyTools = 55, PropertyTrap = 70, PropertyKit = 80;
    /// <summary><c>iprp_chargecost.2da</c>'s rows that use something up: a single use, and five charges a use down to one.</summary>
    private const int CostSingleUse = 1, CostFirstCharges = 2, CostLastCharges = 6;
    /// <summary>And those that a rest gives back: once a day up to five times.</summary>
    private const int CostFirstDaily = 8, CostLastDaily = 12;

    /// <summary>What an item button's item has left of what the button uses: <c>Left</c>, -1 when it does not run out; the two
    /// counts the client keeps, the stack and the property's own uses; whether the server tells of a use that leaves some
    /// (<c>ActiveItemPropertyUpdate</c>, for the first eight properties); and whether those uses are the stack's size.</summary>
    internal readonly record struct Supply(int Left, int Stack, int Uses, bool Told, bool Single);

    internal static Supply SupplyOf(CNWCItem item, int param)
    {
        int stack = item.StackSize, i = param & 0xffff;   // not-an-offset: the property's index, 0xff for none
        CNWItemProperty list = item.ActiveProperties;
        if (list.IsNull || i >= item.ActivePropertyCount) return new Supply(-1, stack, 0, false, false);
        Span<ushort> all = item.PropertyUses;
        bool told = i < all.Length;
        int uses = told ? all[i] : 0;
        return list[i].PropertyName switch
        {
            PropertyCastSpell when list[i].CostValue == CostSingleUse => new Supply(stack, stack, uses, told, told),
            PropertyCastSpell when told && list[i].CostValue is >= CostFirstCharges and <= CostLastCharges => new Supply(uses, stack, uses, true, false),
            PropertyTools or PropertyTrap or PropertyKit => new Supply(stack, stack, uses, false, false),
            _ => new Supply(-1, stack, uses, false, false),
        };
    }

    /// <summary>How often a day <paramref name="item"/> has what an item button of <paramref name="param"/> uses; 0 for what no rest gives
    /// back.</summary>
    internal static int DailyOf(CNWCItem item, int param)
    {
        int i = param & 0xffff;   // not-an-offset: the property's index, 0xff for none
        CNWItemProperty list = item.ActiveProperties;
        if (list.IsNull || i >= item.ActivePropertyCount || i >= item.PropertyUses.Length || list[i].PropertyName != PropertyCastSpell) return 0;
        return list[i].CostValue is >= CostFirstDaily and <= CostLastDaily ? list[i].CostValue - CostFirstDaily + 1 : 0;
    }

    /// <summary>One use of property <paramref name="i"/> of <paramref name="item"/> less, as the server's word for one of the game's buttons
    /// would make it. Not of the last one, which takes the item with it, unless a rest gives it back.</summary>
    internal static void TakeOne(CNWCItem item, int i)
    {
        if (DailyOf(item, i) > 0) { if (item.PropertyUses[i] > 0) item.PropertyUses[i]--; return; }
        Supply s = SupplyOf(item, i);
        if (s.Left < 2) return;
        if (s.Left == s.Stack) item.StackSize = s.Stack - 1;
        else item.PropertyUses[i] = (ushort)(s.Uses - 1);
    }

    // ---- slot swap ----

    /// <summary>A button's content in the setters' own terms: <c>SendButtonUpdateToServer</c>'s reads.</summary>
    internal readonly record struct Content(byte Type, uint Item, uint Item2, int Param, long Spell, uint Target);

    /// <summary>A text macro's two strings, a character for each engine byte (<see cref="Native.ReadExo"/>'s reading).</summary>
    internal readonly record struct Macro(string Label, string Command);

    internal static Content Take(IntPtr p)
    {
        var q = new CGuiQuickButton(p);
        return new Content(q.Type, q.ItemOid, q.ItemOid2, q.Param, q.Spell, q.Target);
    }

    /// <summary>The strings of button <paramref name="p"/>, a macro's; empty for any other type.</summary>
    internal static Macro TakeMacro(IntPtr p)
    {
        var q = new CGuiQuickButton(p);
        return q.Type == TypeCommandLine ? new Macro(q.CommandLabel.Text, q.Command.Text) : new Macro("", "");
    }

    /// <summary>The types a swap re-sets through their own setter: empty, item, spell, skill, feat, dialog, attack, emote,
    /// mode, command-line text macro, roll, familiar, associate, examine, barter, quick chat, cancel polymorph, spell-like
    /// ability. DM buttons stay put.</summary>
    public static bool Movable(byte type) => RustHost.QuickbarMovable(type);

    /// <summary>Fixed-layout slot types that fit in <see cref="CxQbSlotEntry"/> snapshots (all movable types except
    /// string-backed command-line macros).</summary>
    internal static bool Snapshotable(byte type) => RustHost.QuickbarSnapshotable(type);

    public static bool SwapReady => _s.SwapReady;

    /// <summary>The type engine button <paramref name="b"/> holds (0 empty).</summary>
    public static byte TypeOf(int b) { IntPtr p = Button(b); return p == IntPtr.Zero ? (byte)0 : new CGuiQuickButton(p).Type; }

    /// <summary>Swap buttons <paramref name="a"/> and <paramref name="b"/> the way the server's own set does: both set with the
    /// send gate shut, then one update each, which the engine drops for a button of CX's own sets (not one of its 36).
    /// False (nothing changed) when either holds a type <see cref="Movable"/> refuses.</summary>
    public static bool Swap(int a, int b, ExtenderLog? log)
    {
        byte status = RustHost.QuickbarSwap(Panel(), a, b, out RustQuickbarSwapResult r);
        if (status == 0) return false;
        if (status == 2)
            log?.Always($"QuickbarService: swapping buttons {a} and {b} left types {r.GotA}/{r.GotB}, wanted {r.WantA}/{r.WantB} -- the engine refused a setter");
        return true;
    }

    /// <summary>Set button <paramref name="i"/> of CX's own sets (0..11 CapsLock's, 12..23 Alt's, 24..35 Ctrl+Shift's), the game's own send gate shut
    /// meanwhile: nothing of them is ever the server's.</summary>
    internal static void PutExtra(int i, in Content c, in Macro m)
    {
        IntPtr own = Panel(), p = Button(own, Buttons + i);
        if (own == IntPtr.Zero || p == IntPtr.Zero) return;
        var qp = new CPanelQuickBar(own);
        int gate = qp.SendGate;
        qp.SendGate = 0;
        try
        {
            if (c.Type == TypeCommandLine) PutMacro(ExtraPanel.Panel, (byte)i, p, m);
            else RustHost.QuickbarPutSnapshotSlot(ExtraPanel.Panel, (byte)i, p, c.Type, c.Item, HasItem(c.Item2) ? c.Item2 : Inventory.InventoryModel.Invalid, c.Param, c.Spell, c.Target);
        }
        finally { qp.SendGate = gate; }
    }

    /// <summary>Set button <paramref name="p"/>, <paramref name="slot"/> of <paramref name="panel"/>, to a macro by the engine's own
    /// setter, which copies both strings.</summary>
    private static void PutMacro(IntPtr panel, byte slot, IntPtr p, in Macro m)
    {
        EngineFn.QuickbarSetEmpty(panel, slot);
        ExoStringRec label = default, command = default;
        fixed (byte* l = Zeroed(m.Label), c = Zeroed(m.Command))
        {
            EngineFn.ExoStringInit((IntPtr)(&label), l, uint.MaxValue);
            EngineFn.ExoStringInit((IntPtr)(&command), c, uint.MaxValue);
            EngineFn.QuickButtonSetCommand(p, (IntPtr)(&label), (IntPtr)(&command));
        }
        EngineFn.ExoStringDtor((IntPtr)(&label));
        EngineFn.ExoStringDtor((IntPtr)(&command));
    }

    /// <summary>A macro string's engine bytes, zero-terminated.</summary>
    private static byte[] Zeroed(string? s)
    {
        s ??= "";
        var bytes = new byte[Encoding.Latin1.GetByteCount(s) + 1];
        Encoding.Latin1.GetBytes(s, bytes);
        return bytes;
    }

    /// <summary>Snapshot all 36 quickbar slots that <see cref="Snapshotable"/> supports into <paramref name="dst"/>.
    /// Returns the number of entries written.</summary>
    internal static int ReadSnapshot(Span<CxQbSlotEntry> dst)
    {
        IntPtr panel = Panel();
        if (panel == IntPtr.Zero) return 0;
        return ReadSnapshot(panel, dst);
    }

    /// <summary>Snapshot <paramref name="panel"/>'s <see cref="Snapshotable"/> slots into <paramref name="dst"/>.</summary>
    internal static int ReadSnapshot(IntPtr panel, Span<CxQbSlotEntry> dst)
    {
        if (panel == IntPtr.Zero) return 0;
        int n = 0;
        for (int i = 0; i < Buttons && n < dst.Length; i++)
        {
            IntPtr p = Button(panel, i);
            if (p == IntPtr.Zero) continue;
            Content c = Take(p);
            if (c.Type == 0 || !Snapshotable(c.Type)) continue;
            dst[n++] = new CxQbSlotEntry
            {
                Slot = (byte)i,
                Type = c.Type,
                Item = c.Item,
                Item2 = c.Item2,
                Param = c.Param,
                Target = c.Target,
                Spell = c.Spell,
            };
        }
        return n;
    }

    /// <summary>Apply a saved quickbar snapshot atomically using <c>SendGate</c>, clearing slots omitted from the
    /// snapshot (except command-line macro and DM slots) and syncing only changed buttons to the server.</summary>
    internal static int ApplySnapshot(ReadOnlySpan<CxQbSlotEntry> entries)
    {
        if (!_s.SwapReady) return 0;
        IntPtr panel = Panel();
        if (panel == IntPtr.Zero) return 0;

        Span<Content> target = stackalloc Content[Buttons];
        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly CxQbSlotEntry e = ref entries[i];
            if (e.Slot < Buttons && Snapshotable(e.Type))
                target[e.Slot] = new Content(e.Type, e.Item, e.Item2, e.Param, e.Spell, e.Target);
        }

        Span<bool> changed = stackalloc bool[Buttons];
        int count = 0;
        var qp = new CPanelQuickBar(panel);
        int gate = qp.SendGate;
        qp.SendGate = 0;
        try
        {
            for (int i = 0; i < Buttons; i++)
            {
                IntPtr p = Button(panel, i);
                if (p == IntPtr.Zero) continue;
                Content cur = Take(p);
                if (!Snapshotable(cur.Type)) continue;
                if (cur == target[i]) continue;
                Content t = target[i];
                if (!RustHost.QuickbarPutSnapshotSlot(panel, (byte)i, p, t.Type, t.Item, t.Item2, t.Param, t.Spell, t.Target)) continue;
                changed[i] = true;
                count++;
            }
        }
        finally { qp.SendGate = gate; }

        for (int i = 0; i < Buttons; i++)
        {
            if (!changed[i]) continue;
            IntPtr p = Button(panel, i);
            if (p != IntPtr.Zero) EngineFn.QuickbarSendButton(panel, p);
        }
        return count;
    }

    /// <summary>Assign a packed spell (or SLA) directly to quickbar <paramref name="slot"/> and sync to the server.
    /// Suppresses <c>SendGate</c> around the setter so its internal <c>ClearSlot</c> does not send a separate empty update.</summary>
    internal static bool AssignSpell(int slot, long packedSpellId, bool isSla = false)
    {
        if (!EngineLayout.KeyOk || (uint)slot >= AllButtons) return false;
        if (EngineFn.QuickbarSendButton == null) return false;
        if (isSla ? EngineFn.QuickButtonSetSla == null : EngineFn.QuickButtonSetSpell == null) return false;
        IntPtr panel = Panel();
        IntPtr p = Button(panel, slot);
        if (panel == IntPtr.Zero || p == IntPtr.Zero) return false;
        var qp = new CPanelQuickBar(panel);
        int gate = qp.SendGate;
        qp.SendGate = 0;
        try
        {
            if (isSla) EngineFn.QuickButtonSetSla(p, packedSpellId);
            else EngineFn.QuickButtonSetSpell(p, packedSpellId);
        }
        finally { qp.SendGate = gate; }
        EngineFn.QuickbarSendButton(panel, p);
        UiSound.Play(UiSound.QuickAdd);
        return true;
    }

    /// <summary>The item's inventory size in cells (1x1 when it or its base item is gone).</summary>
    public static void ItemCells(uint oid, out int w, out int h)
    {
        w = h = 1;
        CNWBaseItem bi = BaseOf(Item(oid));
        if (bi.IsNull) return;
        w = Math.Max(1, (int)bi.InvSlotWidth); h = Math.Max(1, (int)bi.InvSlotHeight);
    }

    private static CNWRules Rules() => new(RulesSym == IntPtr.Zero ? IntPtr.Zero : *(IntPtr*)RulesSym);

    /// <summary>The item <paramref name="oid"/> names; a null view when it is gone or no item.</summary>
    internal static CNWCItem Item(uint oid)
    {
        IntPtr app = HasItem(oid) ? PlayerIdentity.App() : IntPtr.Zero;
        IntPtr go = app == IntPtr.Zero ? IntPtr.Zero : EngineFn.GetGameObject(app, oid);
        return go == IntPtr.Zero || new CGameObject(go).Type != GameObjItem ? default : new CNWCItem(new CGameObject(go).AsNWCItem());
    }

    /// <summary>The <c>baseitems.2da</c> row of <paramref name="item"/>; a null view when either is missing.</summary>
    internal static CNWBaseItem BaseOf(CNWCItem item)
    {
        CNWRules rules = Rules();
        IntPtr bases = item.IsNull || rules.IsNull ? IntPtr.Zero : rules.BaseItems;
        return new CNWBaseItem(bases == IntPtr.Zero ? IntPtr.Zero : EngineFn.GetBaseItem(bases, item.BaseItem));
    }

    /// <summary>The backpack page item <paramref name="oid"/> lies on, -1 for one that does not lie there.</summary>
    internal static int BackpackPage(uint oid)
    {
        CNWCItem item = Item(oid);
        return item.IsNull || item.InContainer != 0 ? -1 : item.RepoY / Inventory.InventoryModel.Rows;
    }

    /// <summary>Item <paramref name="oid"/> is a bag.</summary>
    internal static bool IsBag(uint oid)
    {
        CNWBaseItem kind = BaseOf(Item(oid));
        return !kind.IsNull && kind.Container != 0;
    }

    /// <summary>CGameObject type byte of an item (<c>GetItemByGameObjectID</c>'s test).</summary>
    private const byte GameObjItem = 6;
}
