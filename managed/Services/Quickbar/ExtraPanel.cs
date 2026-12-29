using System;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>
/// The engine panel of CX's own sets: a <c>CPanelQuickBar</c> built in game beside the game's one and destroyed just before it.
/// Its thirty-six buttons are the CapsLock set, the Alt set and the Ctrl+Shift set, twelve each, so all a button does (use, cast, its
/// right-click menu, a drop, its count and greying) stays the engine's. It is never activated, so the game neither draws it nor lists it, and the server hears
/// nothing of it: <c>SendButtonUpdateToServer</c> looks a button up among the game panel's 36 and returns when it is none of
/// them. What the game's message handlers refresh on their panel is refreshed here right after, by the same function.
/// </summary>
internal static unsafe class ExtraPanel
{
    private sealed class ExtraPanelState
    {
        public ExtenderLog? Log;
        /// <summary>The sets' panel, and the game's one it was built beside; both zero while there is none.</summary>
        public IntPtr Panel, Main;
        public bool Ready, OnTrial, Said, Busy;
        public long BuiltAt, Faults;
        public readonly CrashGuard Guard = new("cx-capsset.trial");
        public QuickbarDeleteFn Delete;
        public QuickbarRemoveItemFn RemoveItem;
        public QuickbarUpdateItemsFn Items;
        public QuickbarUpdateItemCountFn ItemCount;
        public QuickbarUpdateFeatsFn Feats;
        public QuickbarUpdateModesFn Modes;
        public QuickbarUpdatePolymorphFn Polymorph;
        public QuickbarUpdateSpellsFn Spells;
        public QuickbarUpdateSlaFn Sla;
        public QuickbarUpdateSpontaneousFn Spontaneous;
        public QuickbarUpdateSummonFn Summon;
        public QuickbarUpdateEmotesFn Emotes;
        public QuickbarUpdateAssociatesFn Associates;
        public QuickbarUpdateAttacksFn Attacks;
    }

    private static readonly ExtraPanelState _s = new();

    /// <summary>How long a panel must stand in game before the crash guard lets go: its contents are back and drawn well before.</summary>
    private const long TrialMs = 10_000;
    /// <summary>The deleting destructor's flag that frees the memory too (Windows; Linux's always does).</summary>
    private const int AndFree = 1;

    /// <summary>The sets' <c>CPanelQuickBar*</c>, or zero.</summary>
    public static IntPtr Panel => _s.Panel;

    /// <summary>Put <paramref name="panel"/> in the sets' place and return what was there: a self-check's stand-in, never the engine's.</summary>
    internal static IntPtr StandIn(IntPtr panel)
    {
        IntPtr was = _s.Panel;
        _s.Panel = panel;
        return was;
    }

    /// <summary>Every symbol and hook the sets stand on is there.</summary>
    public static bool Ready => _s.Ready;

    /// <summary>When the live panel was built, <see cref="Environment.TickCount64"/>.</summary>
    public static long BuiltAt => _s.BuiltAt;

    /// <summary>Resolve and hook. False, with the reason logged, leaves the bar without the sets and everything else as it was.</summary>
    public static bool Attach(ExtenderLog log, HookService hooks)
    {
        _s.Log = log;
        if (!QuickbarNative.SwapReady || !InventoryRead(log)
            || !SymbolMap.Require(log, "CX quickbar CapsLock set", SymbolMap.OperatorNew, SymbolMap.QuickbarCtor, SymbolMap.QuickbarDelete,
                                  SymbolMap.QuickbarRemoveItem)) return false;
        _s.Delete = hooks.InstallQuickbarDelete(&OnDelete);
        _s.RemoveItem = hooks.InstallQuickbarRemoveItem(&OnRemoveItem);
        if (_s.Delete == null || _s.RemoveItem == null)
        {
            log.Always("QuickbarService: the CapsLock set, the Alt bar and the Ctrl+Shift bar stand down -- a hook was refused (see the hook: lines above)");
            return false;
        }
        // A refresh whose hook is refused leaves only its own kind of button stale on the sets.
        _s.Items = hooks.InstallQuickbarUpdateItems(&OnItems);
        _s.ItemCount = hooks.InstallQuickbarUpdateItemCount(&OnItemCount);
        _s.Feats = hooks.InstallQuickbarUpdateFeats(&OnFeats);
        _s.Modes = hooks.InstallQuickbarUpdateModes(&OnModes);
        _s.Polymorph = hooks.InstallQuickbarUpdatePolymorph(&OnPolymorph);
        _s.Spells = hooks.InstallQuickbarUpdateSpells(&OnSpells);
        _s.Sla = hooks.InstallQuickbarUpdateSla(&OnSla);
        _s.Spontaneous = hooks.InstallQuickbarUpdateSpontaneous(&OnSpontaneous);
        _s.Summon = hooks.InstallQuickbarUpdateSummon(&OnSummon);
        _s.Emotes = hooks.InstallQuickbarUpdateEmotes(&OnEmotes);
        _s.Associates = hooks.InstallQuickbarUpdateAssociates(&OnAssociates);
        _s.Attacks = hooks.InstallQuickbarUpdateAttacks(&OnAttacks);
        _s.Guard.Attach(log);
        return _s.Ready = true;
    }

    private static bool InventoryRead(ExtenderLog log)
        => EngineLayout.Require(log, "CX quickbar CapsLock set", "CPanelQuickBar", "CGuiQuickButton", "CNWCItem", "CNWCCreature", "CNWBaseItem", "CGameObject");

    /// <summary>The player turned a set on or off: a trip of the crash guard is forgiven.</summary>
    public static void AskedAgain() { _s.Guard.Forgive(); _s.Said = false; }

    /// <summary>Have the sets' buttons that hold <paramref name="item"/> show how many there are now, by the game's own function.</summary>
    public static void RefreshCount(uint item)
    {
        if (_s.Panel != IntPtr.Zero && _s.ItemCount != null) _s.ItemCount(_s.Panel, item);
    }

    /// <summary>Once an in-game frame: build the panel when <paramref name="want"/> and the player's character is there
    /// (<paramref name="who"/>, "" until its name is known), and end its trial. Once built it stays until the game's own goes,
    /// wanted or not: something may be aimed from one of its buttons.</summary>
    public static void Tick(bool want, string who, long now)
    {
        if (!_s.Ready) return;
        IntPtr main = QuickbarNative.Panel();
        if (_s.Panel != IntPtr.Zero && main != _s.Main)
        {
            // Never seen: the game's bar went without its destructor passing here. What it left is not touched again.
            _s.Log?.Always("QuickbarService: the game's quickbar changed under the CapsLock set; its old panel is abandoned");
            RustHost.QuickbarSetExtra(IntPtr.Zero);
            _s.Panel = _s.Main = IntPtr.Zero;
        }
        if (_s.Panel != IntPtr.Zero)
        {
            if (_s.OnTrial && now - _s.BuiltAt >= TrialMs) { _s.OnTrial = false; _s.Guard.Leave(); }
            return;
        }
        if (!want || main == IntPtr.Zero || who.Length == 0 || PlayerIdentity.Creature() == IntPtr.Zero) return;
        if (_s.Guard.Tripped)
        {
            if (!_s.Said) Notice.Show(_s.Log, "The CapsLock set, the Alt bar and the Ctrl+Shift bar are off: last time, the game closed while they were being made. To try again, turn one of them off and on in the CX settings menu, under Quickbar.");
            _s.Said = true;
            return;
        }
        Build(main, who, now);
    }

    /// <summary>The engine's own steps (<c>CGuiInGame::Initialize</c>) up to the activation, which never comes.</summary>
    private static void Build(IntPtr main, string who, long now)
    {
        _s.Guard.Enter("building the CapsLock set");
        IntPtr p = EngineFn.OperatorNew((nuint)EngineLayout.SizeOfQuickbarPanel);
        if (p == IntPtr.Zero) { _s.Guard.Leave(); return; }
        NativeMemory.Clear((void*)p, (nuint)EngineLayout.SizeOfQuickbarPanel);
        EngineFn.QuickbarCtor(p);
        new CPanelQuickBar(p).SendGate = 0;   // nothing of it is ever the server's
        (_s.Panel, _s.Main, _s.BuiltAt, _s.OnTrial) = (p, main, now, true);
        ExtraSet.Begin(_s.Log, who, now);
        RustHost.QuickbarSetExtra(p);
        _s.Log?.Info($"QuickbarService: CapsLock set built (0x{p:x} beside 0x{main:x})");
    }

    /// <summary>Destroy the panel as the engine destroys its own, the hit-test told first.</summary>
    private static void Destroy()
    {
        IntPtr p = _s.Panel;
        if (p == IntPtr.Zero) return;
        RustHost.QuickbarSetExtra(IntPtr.Zero);
        _s.Panel = _s.Main = IntPtr.Zero;
        _s.OnTrial = false;
        _s.Guard.Leave();
        _s.Guard.Enter("taking the CapsLock set down");
        _s.Delete(p, AndFree);
        _s.Guard.Leave();
        _s.Log?.Info("QuickbarService: CapsLock set gone with the game's quickbar");
    }

    // ---- the game's own calls, on its panel ----

    /// <summary>A fault here must not reach the engine, which would end the game: say it once and go on.</summary>
    private static void Fault(Exception e)
    {
        if (_s.Faults++ == 0) _s.Log?.Always($"QuickbarService: CapsLock set fault (swallowed): {e}");
    }

    [UnmanagedCallersOnly]
    private static IntPtr OnDelete(IntPtr panel, int flags)
    {
        try { if (panel != IntPtr.Zero && panel == _s.Main) Destroy(); }
        catch (Exception e) { Fault(e); }
        return _s.Delete(panel, flags);
    }

    /// <summary>The sets' panel, to be worked on the way the game just worked on its own; zero when the call was about something
    /// else or came from inside such work. What the player changed on it is noted first, so that what this call empties is
    /// told from a slot they cleared. <see cref="Leave"/> after it.</summary>
    private static IntPtr Enter(IntPtr panel)
    {
        if (panel == IntPtr.Zero || panel != _s.Main || _s.Busy) return IntPtr.Zero;
        try { ExtraSet.Watch(); } catch (Exception e) { Fault(e); }
        _s.Busy = true;
        return _s.Panel;
    }

    private static void Leave()
    {
        _s.Busy = false;
        try { ExtraSet.Refreshed(); } catch (Exception e) { Fault(e); }
    }

    private static void Both(delegate* unmanaged<nint, void> refresh, IntPtr panel)
    {
        refresh(panel);
        IntPtr twin = Enter(panel);
        if (twin == IntPtr.Zero) return;
        refresh(twin);
        Leave();
    }

    [UnmanagedCallersOnly] private static void OnItems(IntPtr panel) => Both(_s.Items, panel);
    [UnmanagedCallersOnly] private static void OnFeats(IntPtr panel) => Both(_s.Feats, panel);
    [UnmanagedCallersOnly] private static void OnModes(IntPtr panel) => Both(_s.Modes, panel);
    [UnmanagedCallersOnly] private static void OnPolymorph(IntPtr panel) => Both(_s.Polymorph, panel);
    [UnmanagedCallersOnly] private static void OnSpells(IntPtr panel) => Both(_s.Spells, panel);
    [UnmanagedCallersOnly] private static void OnSla(IntPtr panel) => Both(_s.Sla, panel);
    [UnmanagedCallersOnly] private static void OnSummon(IntPtr panel) => Both(_s.Summon, panel);
    [UnmanagedCallersOnly] private static void OnEmotes(IntPtr panel) => Both(_s.Emotes, panel);
    [UnmanagedCallersOnly] private static void OnAttacks(IntPtr panel) => Both(_s.Attacks, panel);

    [UnmanagedCallersOnly]
    private static void OnRemoveItem(IntPtr panel, IntPtr item)
    {
        _s.RemoveItem(panel, item);
        IntPtr twin = Enter(panel);
        if (twin == IntPtr.Zero) return;
        _s.RemoveItem(twin, item);
        Leave();
    }

    [UnmanagedCallersOnly]
    private static void OnItemCount(IntPtr panel, uint item)
    {
        _s.ItemCount(panel, item);
        IntPtr twin = Enter(panel);
        if (twin == IntPtr.Zero) return;
        _s.ItemCount(twin, item);
        Leave();
    }

    [UnmanagedCallersOnly]
    private static void OnSpontaneous(IntPtr panel, byte multiclass)
    {
        _s.Spontaneous(panel, multiclass);
        IntPtr twin = Enter(panel);
        if (twin == IntPtr.Zero) return;
        _s.Spontaneous(twin, multiclass);
        Leave();
    }

    [UnmanagedCallersOnly]
    private static void OnAssociates(IntPtr panel, uint creature, int gone)
    {
        _s.Associates(panel, creature, gone);
        IntPtr twin = Enter(panel);
        if (twin == IntPtr.Zero) return;
        _s.Associates(twin, creature, gone);
        Leave();
    }
}
