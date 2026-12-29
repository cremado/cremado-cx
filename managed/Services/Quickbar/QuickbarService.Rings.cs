using System;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;
using CX.Services.Inventory;
using CX.Ui;
using static CX.Ui.PanelChrome;

namespace CX.Services.Quickbar;

// A ring's slot, chosen on its button (quickbar.ringslot). Left to itself the server picks which of the two a ring goes to.
// With this on, a ring put on the bar opens a menu, ring slot 1 (up) or 2 (down), as the inventory shows the two slots; the button puts it there from then on
// and shows the number in its corner. Ctrl+click on the button asks again; closing the menu unanswered changes nothing.
// Off by default; off, every button does what the game's does.
public sealed unsafe partial class QuickbarService
{
    private sealed class QuickbarRingState
    {
        /// <summary>The engine's own setter and press, under CX's hooks; both, or the setting stands down.</summary>
        public QuickButtonSetItemFn SetItem;
        public QuickButtonHandleLeftButtonFn Press;
        public bool Ready;
        public readonly ContextMenu Menu = new();
        public Window? MenuWin;
        /// <summary>The button a ring has just been put on (-1 none) and that ring: asked about at the next frame.</summary>
        public int Dropped = -1;
        public uint DroppedItem;
        /// <summary>The button the menu is about, and its ring.</summary>
        public int Asking = -1;
        public uint AskedItem;
        /// <summary>The bar took a Ctrl+click for the menu: its release is the bar's too.</summary>
        public bool ClickTaken;
        /// <summary>The badge's face at the bar's scale; the labels' own while the setting is off.</summary>
        public float BadgePx;
        public GlyphAtlas? Badge;
        public long Faults;
    }

    private static readonly QuickbarRingState _rings = new();

    /// <summary>The two ring slots' <c>INVENTORY_SLOT</c> masks: 1 is the left ring, 2 the right.</summary>
    private const uint RingSlot1 = 0x80, RingSlot2 = 0x100;   // not-an-offset: INVENTORY_SLOT mask
    private static readonly CascadeItem[] RingRows = { new("Ring slot 1 (up)", tag: 1), new("Ring slot 2 (down)", tag: 2) };

    /// <summary>Design px, x the bar's scale: the badge's text, its box's height, the box's inset from the slot's corner, the
    /// text's from the box; and how far the menu stands off the button.</summary>
    private const float BadgeTextPx = 13f, BadgeHighPx = 14f, BadgeInsetPx = 2.5f, BadgePadPx = 2.5f, RingMenuGapPx = 4f;
    private const uint BadgeFill = 0x101012, BadgeLine = 0x78787c, BadgeText = 0xececec;  // not-an-offset: a colour

    private static bool RingsOn => _rings.Ready && CxActive && QuickbarKnobs.RingSlot.V;

    private static void InitRings(ExtenderLog log, HookService hooks)
    {
        if (!SymbolMap.Require(log, "CX quickbar ring slots", SymbolMap.QuickButtonSetItem, SymbolMap.GetGameObject, SymbolMap.GetBaseItem, SymbolMap.Rules)
            || !EngineLayout.Require(log, "CX quickbar ring slots", "CGuiQuickButton", "CGuiObject", "CGameObject", "CNWCItem", "CNWCCreature", "CNWBaseItem", "CNWRules")) return;
        _rings.SetItem = hooks.InstallQuickButtonSetItem(&OnSetButtonItem);
        _rings.Press = hooks.InstallQuickButtonHandleLeftButton(&OnPressButton);
        _rings.Ready = _rings.SetItem != null && _rings.Press != null;
        if (!_rings.Ready) { log.Always("QuickbarService: ring slots stand down -- a hook was refused (see the hook: lines above)"); return; }
        _rings.MenuWin = new Window(0, 0, 0, 0)
        {
            Layer = UiLayer.Popup,
            Focusable = false,
            CapturesPointer = true,
            DropUnderGui = Native.ModalPanelUp,
            DrawContent = DrawRingMenu,
            OnMouseButton = (down, btn, x, y) => !Native.ModalPanelUp() && _rings.Menu.MouseButton(down, btn, x, y),
            OnMouseMotion = (x, y) => !Native.ModalPanelUp() && _rings.Menu.MouseMove(x, y),
            OnMouseWheel = dy => !Native.ModalPanelUp() && _rings.Menu.MouseWheel(dy),
            OnKey = (k, m) => !Native.ModalPanelUp() && !UiHost.HotkeyHolds(k, m) && _rings.Menu.Key(k, m),
            YieldToChord = CloseRingMenu,
            HitTestOverride = (px, py) => _rings.Menu.Open && !Native.ModalPanelUp(),
        };
        log.Info($"QuickbarService: ring slots armed ({(QuickbarKnobs.RingSlot.V ? "on" : "off -- quickbar.ringslot")})");
    }

    // ---- the engine's calls ----

    /// <summary>A fault here must not reach the engine, which would end the game: say it once and go on.</summary>
    private static void RingFault(Exception e)
    {
        if (_rings.Faults++ == 0) _log?.Always($"QuickbarService: ring slot fault (swallowed): {e}");
    }

    /// <summary><c>CGuiQuickButton::SetButtonItem(item, param, force)</c>: force 0 is the player's own drop, 1 the server's word
    /// or a button moved, which asks nothing.</summary>
    [UnmanagedCallersOnly]
    private static void OnSetButtonItem(IntPtr button, uint item, int param, int force)
    {
        _rings.SetItem(button, item, param, force);
        if (force != 0) return;
        try { NoteDrop(button, item); }
        catch (Exception e) { RingFault(e); }
    }

    /// <summary>The player has put <paramref name="item"/> on <paramref name="button"/>. A ring is asked about; anything else
    /// ends what was chosen for the ring that was there. A drop the engine refused leaves the button, and that, as it was.</summary>
    private static void NoteDrop(IntPtr button, uint item)
    {
        int b = RingsOn ? QuickbarNative.IndexOf(button) : -1;
        if (b < 0) return;
        uint ring = RingOn(button);
        if (ring == 0) RingChoice.Clear(b);
        else if (ring == item) (_rings.Dropped, _rings.DroppedItem) = (b, ring);
    }

    /// <summary><c>CGuiQuickButton::HandleLeftButton()</c>: a click on the button or its key.</summary>
    [UnmanagedCallersOnly]
    private static void OnPressButton(IntPtr button)
    {
        bool done = false;
        try { done = PutOnChosen(button); }
        catch (Exception e) { RingFault(e); }
        try { ExtraSet.Pressed(QuickbarNative.IndexOf(button) - QuickbarNative.Buttons, Environment.TickCount64); }
        catch (Exception e) { CapsFault(e); }
        if (!done) _rings.Press(button);
    }

    /// <summary>Ask the server to put the button's ring on the slot chosen for it: what the inventory asks for a ring dropped on
    /// that slot, so a ring already there changes places with it. False, and the engine's own press runs, when nothing was
    /// chosen, the button is greyed, the ring is worn (the press takes it off), the player is polymorphed, or the server
    /// handles equipping itself.</summary>
    private static bool PutOnChosen(IntPtr button)
    {
        if (!RingsOn || QuickbarNative.Disabled(button)) return false;
        uint ring = RingOn(button);
        int b = ring == 0 ? -1 : QuickbarNative.IndexOf(button);
        int slot = b < 0 ? 0 : RingChoice.Of(b, ring);
        if (slot == 0 || QuickbarNative.Item(ring).EquippedBy == InventoryNative.PlayerId()) return false;
        var me = new CNWCCreature(PlayerIdentity.Creature());
        if (me.IsNull || me.Polymorphed != 0 || ServerPolicy.Route("inventory.equip") != PolicyRoute.Engine) return false;
        InventoryNative.Equip(ring, slot == 1 ? RingSlot1 : RingSlot2);
        _log?.Info($"QuickbarService: button {b + 1} asks for its ring on slot {slot}");
        return true;
    }

    /// <summary>The ring <paramref name="button"/> puts on: its one item, a ring, with none of its spells asked for. 0 when it
    /// holds anything else.</summary>
    private static uint RingOn(IntPtr button)
    {
        if (button == IntPtr.Zero) return 0;
        var q = new CGuiQuickButton(button);
        if (q.Type != QuickbarNative.TypeItem || QuickbarNative.HasItem(q.ItemOid2) || !QuickbarNative.NoItemProperty(q.Param)) return 0;
        CNWBaseItem kind = QuickbarNative.BaseOf(QuickbarNative.Item(q.ItemOid));
        return !kind.IsNull && (kind.EquipSlots & (RingSlot1 | RingSlot2)) != 0 ? q.ItemOid : 0;
    }

    // ---- the menu ----

    /// <summary>Once an in-game frame: this character's choices, and the question a drop left.</summary>
    private static void RingsTick()
    {
        RingChoice.Load(Who());
        int b = _rings.Dropped;
        if (b < 0) return;
        _rings.Dropped = -1;
        if (RingOn(QuickbarNative.Button(b)) == _rings.DroppedItem) AskSlot(b, _rings.DroppedItem);
    }

    private static void RingsSleep()
    {
        _rings.Dropped = -1;
        _rings.ClickTaken = false;
        if (_rings.Menu.Open) _rings.Menu.Close();
        if (GameGate.InModule) return;
        RingChoice.Load("");
        _rings.Menu.Rearm();
    }

    /// <summary>Open the menu over button <paramref name="b"/>, or under it where there is no room above.</summary>
    private static void AskSlot(int b, uint ring)
    {
        if (_rings.MenuWin == null || !CxShowing || SlotShown(b, out float x0, out float y0, out float y1) is not { } bar) return;
        int vw = TextRig.ViewportW, vh = TextRig.ViewportH;
        float gap = RingMenuGapPx * bar.S;
        if (!_rings.Menu.OpenAt(RingRows, x0, y1 + gap, vw, vh, OnRingSlotPicked, onClosed: OnRingMenuClosed)) return;
        float above = y0 - gap - _rings.Menu.Inner.Level(0).H;   // its height is known only once it is laid out
        if (above >= 0f) _rings.Menu.OpenAt(RingRows, x0, above, vw, vh, OnRingSlotPicked, onClosed: OnRingMenuClosed);
        (_rings.Asking, _rings.AskedItem) = (b, ring);
        _cx.Tip.Cut();
        _rings.MenuWin.SuppressChords = true;
        UiHost.BringToFront(_rings.MenuWin);
    }

    /// <summary>Where button <paramref name="b"/> is drawn now, and on which bar; null when its set is on none.</summary>
    private static QuickbarLayout? SlotShown(int b, out float x0, out float y0, out float y1)
    {
        for (int k = 0; k < (_cx.LooseMode ? _cx.LooseCount : 1); k++)
        {
            QuickbarLayout l = _cx.LooseMode ? _cx.Loose[k] : _cx.Layout;
            int held = _cx.LooseMode ? LooseSet(k, _cx.Held) : _cx.Held;
            for (int i = 0; i < l.Count; i++)
            {
                if (l.ButtonOf(i, held) != b) continue;
                l.SlotRect(i, out x0, out y0, out _, out y1);
                return l;
            }
        }
        x0 = y0 = y1 = 0f;
        return null;
    }

    private static void OnRingSlotPicked(object? tag)
    {
        int b = _rings.Asking;
        if (tag is not int slot || b < 0 || RingOn(QuickbarNative.Button(b)) != _rings.AskedItem) return;
        RingChoice.Set(b, slot, ItemMark.Of(_rings.AskedItem));
    }

    /// <summary>Close it with nothing chosen: the ring goes where the game puts it, as after Escape.</summary>
    private static void CloseRingMenu()
    {
        if (_rings.Menu.Open) _rings.Menu.Close();
        OnRingMenuClosed();
    }

    private static void OnRingMenuClosed()
    {
        if (_rings.MenuWin != null) _rings.MenuWin.SuppressChords = false;
    }

    private static void DrawRingMenu()
    {
        if (!_rings.Menu.Open) return;
        if (!CxShowing) { _rings.Menu.Close(); return; }
        _rings.Menu.Draw(_log, TextRig.ViewportW, TextRig.ViewportH);
    }

    /// <summary>Ctrl+click on a ring's button: ask for its slot again. True when the bar takes the press, or its release.</summary>
    private static bool RingClick(bool down, int button, int x, int y)
    {
        if (button != 1) return false;
        if (!down) { bool taken = _rings.ClickTaken; _rings.ClickTaken = false; return taken; }
        _rings.ClickTaken = false;
        if (!RingsOn || EngineFn.SdlGetModState == null || (EngineFn.SdlGetModState() & SdlKeymod.Ctrl) == 0) return false;
        int b = SlotAt(x, y);
        uint ring = b < 0 ? 0 : RingOn(QuickbarNative.Button(b));
        if (ring == 0) return false;
        AskSlot(b, ring);
        return _rings.ClickTaken = true;
    }

    // ---- the badge ----

    /// <summary>The chosen slot's number in the corner of its button; returns the box's left edge, where the key label ends.</summary>
    private static float DrawRingBadge(VertexBatch over, int slot, float x1, float y0, float s, float alpha)
    {
        GlyphAtlas face = _rings.Badge ?? _cx.Text!;
        string text = slot == 1 ? "1" : "2";
        float w = UiText.Measure(face, text);
        float bx1 = MathF.Round(x1 - BadgeInsetPx * s), bx0 = MathF.Round(bx1 - w - 2f * BadgePadPx * s);
        float by0 = MathF.Round(y0 + BadgeInsetPx * s), by1 = MathF.Round(by0 + BadgeHighPx * s);
        Fill(over, bx0, by0, bx1, by1, BadgeFill, alpha);
        Outline(over, bx0, by0, bx1, by1, BadgeLine, alpha);
        UiText.Draw(over, face, text, (bx0 + bx1 - w) / 2f, (by0 + by1 - face.LineHeight) / 2f + face.Ascent, BadgeText, bx1, alpha);
        return bx0;
    }
}
