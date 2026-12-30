using System;
using System.Runtime.InteropServices;
using CX.Engine;
using CX.Framework;
using CX.Services.Chat;
using CX.Services.Chat.Core;
using CX.Services.Spellbook;
using CX.Ui;
using static CX.Ui.PanelChrome;

namespace CX.Services.Quickbar;

// CX's own sets: the CapsLock set (quickbar.caps), twelve more buttons fired with CapsLock held the way Shift and Ctrl fire
// theirs, in a row of their own under the middle of the bar; the Alt set (quickbar.alt, the Alt bar), twelve more with Alt, under
// the plain set; and the Ctrl+Caps set (quickbar.ctrlshift, by its first keys), twelve with Ctrl and CapsLock, under the Ctrl set. Their engine
// buttons live in a second panel (ExtraPanel), what they hold is kept by CX for each character
// (ExtraSet). Held, CapsLock is a modifier; tapped, it still switches capitals. All off by default; off, there is no second
// panel, the keys are the plain keys, and the bar draws as before.
public sealed unsafe partial class QuickbarService
{
    private sealed class QuickbarCapsState
    {
        /// <summary>The rows shown last frame.</summary>
        public (bool Caps, bool Alt, bool CtrlCaps) Shown;
        /// <summary>Alt+F4 is a key like any other just now.</summary>
        public bool AltF4;
        public int Mode;
        public string Who = "";
        /// <summary>The next layers under CX's hooks on what the client asks of the server; null when a hook was refused.</summary>
        public SendInputUseItemFn* UseItem;
        public SendInputUseObjectFn* UseObject;
        public SendInvRepositoryMoveFn* Move;
        public SendInvUnequipFn* TakeOff;
        public int Faults;
        public bool TapRefused;
    }

    /// <summary>How many faults are written down; one that comes back every frame would fill the log.</summary>
    private const int MostFaultsSaid = 5;

    private static readonly QuickbarCapsState _caps = new();

    /// <summary><see cref="RustHost.UiCapsArm"/>'s modes: the plain key, a modifier while nothing takes typing, a modifier always.</summary>
    private const int CapsPlain = 0, CapsHeld = 1, CapsBinds = 2;

    /// <summary>The set's row is part of the bar: the bar is CX's, the setting is on and the sets' panel stands.</summary>
    internal static bool CapsShown => QuickbarKnobs.Caps.V && CxActive && ExtraPanel.Panel != IntPtr.Zero;
    internal static bool AltShown => QuickbarKnobs.Alt.V && CxActive && ExtraPanel.Panel != IntPtr.Zero;
    internal static bool CtrlCapsShown => QuickbarKnobs.CtrlCaps.V && CxActive && ExtraPanel.Panel != IntPtr.Zero;

    /// <summary>Whether <paramref name="set"/>'s key row counts: the engine's three always, CX's own while they are on.</summary>
    private static bool KeysOf(int set) => set switch
    {
        QuickbarLayout.CapsSet => QuickbarKnobs.Caps.V,
        QuickbarLayout.AltSet => QuickbarKnobs.Alt.V,
        QuickbarLayout.CtrlCapsSet => QuickbarKnobs.CtrlCaps.V,
        _ => true,
    };

    private static void InitCaps(ExtenderLog log, HookService hooks)
    {
        if (!ExtraPanel.Attach(log, hooks)) return;
        _caps.UseItem = hooks.ChainSendInputUseItem(&OnUseItem, 0);
        _caps.UseObject = hooks.ChainSendInputUseObject(&OnUseObject, 0);
        _caps.Move = hooks.ChainSendInvRepositoryMove(&OnMove, 0);
        _caps.TakeOff = hooks.ChainSendInvUnequip(&OnTakeOff, 0);
        ChatService.Listen(static line => { if ((line.Channel & IgnoreList.SpeechMask) == 0) ExtraSet.Read(line.RawText, Environment.TickCount64); });
        log.Info($"QuickbarService: CapsLock set armed ({(QuickbarKnobs.Caps.V ? "on" : "off -- quickbar.caps")}), Alt bar too ({(QuickbarKnobs.Alt.V ? "on" : "off -- quickbar.alt")}), and the Ctrl+Caps bar ({(QuickbarKnobs.CtrlCaps.V ? "on" : "off -- quickbar.ctrlshift")})");
    }

    /// <summary>The player turned one of the sets on or off. Asked for again, it is tried again even after a game that ended inside it.</summary>
    internal static void OwnSetsChanged()
    {
        ExtraPanel.AskedAgain();
        KeysChanged();
        Relayout();
    }

    /// <summary>Once an in-game frame: the panel comes up when it is wanted, the bar takes or drops the rows, and CapsLock is
    /// a modifier exactly while a row shows that it fires.</summary>
    private static void CapsTick()
    {
        long now = Environment.TickCount64;
        ExtraPanel.Tick(CxActive && QuickbarKnobs.OwnSets, Who(), now);
        (bool Caps, bool Alt, bool CtrlCaps) shown = (CapsShown, AltShown, CtrlCapsShown);
        if (shown != _caps.Shown) { _caps.Shown = shown; _cx.LayoutDirty = true; }
        ArmCaps(CapsMode(shown.Caps, shown.CtrlCaps, _cx.Binding));
        CapsFrame();
        HoldAltF4();
        FollowSet(shown.Caps || shown.Alt || shown.CtrlCaps, now);
    }

    /// <summary>The sets see to their items while one shows; with none, or behind a menu, they let go of what they have the server do.
    /// Nothing under the frame would catch a fault of theirs: it is written down here, and they rest a while.</summary>
    private static void FollowSet(bool shown, long now)
    {
        try
        {
            if (ExtraPanel.Panel != IntPtr.Zero) ExtraSet.Show(QuickbarKnobs.Caps.V, QuickbarKnobs.Alt.V, QuickbarKnobs.CtrlCaps.V, now);
            if (shown) ExtraSet.Tick(now); else ExtraSet.Rest(now);
        }
        catch (Exception e) { CapsFault(e); ExtraSet.Pause(now); }
    }

    /// <summary>On Windows SDL closes the window on Alt+F4, whatever else is held, and says nothing of the key, unless told not to; it asks at every
    /// press. In the world it is a key like any other while the Alt set is on the bar, whose fourth button it is beside the third and the fifth,
    /// while any button has it, and while a key is being bound; with the HUD off it then does nothing. In the game's menus, and otherwise, it
    /// closes the game as ever.</summary>
    private static void HoldAltF4()
    {
        bool key = GameGate.InWorld && CxActive && (_cx.Binding || AltShown || _cx.Keys.WithAlt(SdlkF4));
        if (key == _caps.AltF4 || EngineFn.SdlSetHint == null) return;
        _caps.AltF4 = key;
        fixed (byte* name = NoCloseOnAltF4, value = key ? "1\0"u8 : "0\0"u8) EngineFn.SdlSetHint(name, value);
    }

    private static ReadOnlySpan<byte> NoCloseOnAltF4 => "SDL_WINDOWS_NO_CLOSE_ON_ALT_F4\0"u8;
    private const int SdlkF4 = 0x4000003D;  // not-an-offset: SDL key/event code

    /// <summary>What CapsLock is while these rows show: its own set's, and the one it fires with Ctrl.</summary>
    private static int CapsMode(bool caps, bool ctrlCaps, bool binding) => !caps && !ctrlCaps ? CapsPlain : binding ? CapsBinds : CapsHeld;

    private static void ArmCaps(int mode)
    {
        if (mode == _caps.Mode) return;
        _caps.Mode = mode;
        RustHost.UiCapsArm(mode);
    }

    /// <summary>The played character as the per-character rows of <c>cx.cfg</c> name them; "" until the game knows the name.
    /// Read once in a module, so a possessed familiar's name never takes its place.</summary>
    private static string Who()
    {
        if (_caps.Who.Length == 0 && PlayerIdentity.Creature() != IntPtr.Zero)
        {
            string name = PlayerIdentity.CharacterName();
            if (name.Length > 0) _caps.Who = SpellbookStore.SafeKey(name);
        }
        return _caps.Who;
    }

    /// <summary>Every frame, in the game or out of it: once CapsLock has served as a modifier and is up again, capitals go back to
    /// what they were before it.</summary>
    private static void CapsFrame()
    {
        bool served = RustHost.UiCapsServed();
        if (!CapsLockKey.CanTap || _caps.Mode == CapsPlain && !served) return;
        bool busy = CapsLockKey.Down || served && CapsLockKey.Waiting;
        if (!RustHost.UiCapsFrame(busy, CapsLockKey.On) || CapsLockKey.Tap() || _caps.TapRefused) return;
        _caps.TapRefused = true;
        _log?.Info("QuickbarService: Windows refused CapsLock's tap; capitals stay switched");
    }

    private static void CapsFault(Exception e)
    {
        if (_caps.Faults >= MostFaultsSaid) return;
        _caps.Faults++;
        _log?.Always($"QuickbarService: CapsLock set fault (swallowed): {e}");
    }

    // ---- what the client asks of the server ----

    /// <summary><c>SendPlayerToServerInput_UseItem</c>: every use of an item passes here, from a button of either bar, a menu or
    /// a target chosen for it.</summary>
    [UnmanagedCallersOnly]
    private static void OnUseItem(IntPtr msg, uint item, byte property, byte sub, uint target, VectorArg at)
    {
        (*_caps.UseItem)(msg, item, property, sub, target, at);
        try { ExtraSet.Used(item, property, Environment.TickCount64); }
        catch (Exception e) { CapsFault(e); }
    }

    /// <summary><c>SendPlayerToServerInput_UseObject</c>: a chest, a corpse, a door, a bag. What the sets have the server do about bags
    /// ends before it.</summary>
    [UnmanagedCallersOnly]
    private static void OnUseObject(IntPtr msg, uint oid, int a, int b)
    {
        try { ExtraSet.UsedObject(oid, Environment.TickCount64); }
        catch (Exception e) { CapsFault(e); }
        (*_caps.UseObject)(msg, oid, a, b);
    }

    /// <summary><c>SendPlayerToServerInventory_RepositoryMove</c>: an item dropped in the backpack, in an open container or on a bag's icon.</summary>
    [UnmanagedCallersOnly]
    private static void OnMove(IntPtr msg, uint item, byte x, byte y, uint to)
    {
        (*_caps.Move)(msg, item, x, y, to);
        try { ExtraSet.Moved(item, to, Environment.TickCount64); }
        catch (Exception e) { CapsFault(e); }
    }

    /// <summary><c>SendPlayerToServerInventory_Unequip</c>: the same for one that is worn.</summary>
    [UnmanagedCallersOnly]
    private static void OnTakeOff(IntPtr msg, uint item, byte x, byte y, uint to)
    {
        (*_caps.TakeOff)(msg, item, x, y, to);
        try { ExtraSet.Moved(item, to, Environment.TickCount64); }
        catch (Exception e) { CapsFault(e); }
    }

    // ---- drawing ----

    /// <summary>How much further than the rows their frame is drawn, all of it before the clip, so that the frame's own near
    /// edge never shows: the bar's bottom edge, or a vertical one's right, is the line between them.</summary>
    private const float FrameOverPx = 32f;

    /// <summary>The frame round the rows of CX's own sets, one for all, in the bar's own look: the native art into <paramref name="skin"/>'s
    /// clipped part, else the flat one.</summary>
    private static void DrawRowsFrame(VertexBatch under, Skin? skin, QuickbarLayout l, float alpha)
    {
        if (!l.RowsRect(out float x0, out float y0, out float x1, out float y1)) return;
        if (skin != null) { skin.Draw(KRows, l.Vertical ? x0 - FrameOverPx : x0, l.Vertical ? y0 : y0 - FrameOverPx, x1, y1, NativeChrome.White(alpha)); return; }
        Fill(under, x0, y0, x1, y1, PanelBg, alpha);
        uint line = Theme.Rgba(Role.Border);
        if (l.Vertical) FillRgba(under, x0, y0, x1, y0 + 1f, line); else FillRgba(under, x0, y0, x0 + 1f, y1, line);
        FillRgba(under, x1 - 1f, y0, x1, y1, line);
        FillRgba(under, x0, y1 - 1f, x1, y1, line);
    }

    /// <summary>Draw what <see cref="DrawRowsFrame"/> left in the clipped part, from the edge of the bar the rows hang on.</summary>
    private static void FlushRowsFrame(Skin skin, QuickbarLayout l)
    {
        if (!l.RowsRect(out float x0, out float y0, out float x1, out float y1)) return;
        int x = (int)(l.Vertical ? MathF.Ceiling(x0 - 0.5f) : MathF.Floor(x0)), y = (int)(l.Vertical ? MathF.Floor(y0) : MathF.Ceiling(y0 - 0.5f));   // on that edge the first pixels the bar's own frame leaves
        skin.FlushClipped(KRows, x, y, (int)MathF.Ceiling(x1) - x, (int)MathF.Ceiling(y1) - y);
    }

    /// <summary>The shadow the bar casts; with rows on it, the shadow of all as one shape: the bar's edge casts none where they
    /// hang from it, and they cast their own.</summary>
    private static void DrawBarShadow(VertexBatch under, QuickbarLayout l, float alpha)
    {
        float right = l.X + l.W, bottom = l.Y + l.H;
        if (!l.RowsRect(out float ex0, out float ey0, out float ex1, out float ey1)) { DropShadow(under, l.X, l.Y, right, bottom, alpha); return; }
        Span<RustShadowStrip> strips = stackalloc RustShadowStrip[3];
        int n = RustHost.UiChromeDropShadowPlan(l.X, l.Y, right, bottom, float.MaxValue, float.MaxValue, alpha, 0f, Metrics.Scale, strips);
        for (int i = 0; i < n; i++)
        {
            RustShadowStrip s = strips[i];
            if (l.Vertical ? s.X0 < right : s.Y0 < bottom) ShadowStrip(under, s, s.X0, s.Y0, s.X1, s.Y1);   // the side the rows are not on
            else if (l.Vertical)
            {
                if (s.Y0 >= bottom - 0.5f && ey1 >= bottom - 0.5f) continue;   // the corner, where the rows' own lower side shades
                ShadowStrip(under, s, s.X0, s.Y0, s.X1, MathF.Min(s.Y1, ey0));
                ShadowStrip(under, s, s.X0, MathF.Max(s.Y0, ey1), s.X1, s.Y1);
            }
            else
            {
                if (s.X0 >= right - 0.5f && ex1 >= right - 0.5f) continue;   // the corner, where the rows' own right side shades
                ShadowStrip(under, s, s.X0, s.Y0, MathF.Min(s.X1, ex0), s.Y1);
                ShadowStrip(under, s, MathF.Max(s.X0, ex1), s.Y0, s.X1, s.Y1);
            }
        }
        if (l.Vertical) DropShadow(under, right, ey0, ex1, ey1, alpha); else DropShadow(under, ex0, bottom, ex1, ey1, alpha);
    }

    /// <summary>The part (<paramref name="x0"/>, <paramref name="y0"/>)-(<paramref name="x1"/>, <paramref name="y1"/>) of strip
    /// <paramref name="s"/>, in its own corner alphas: whole but for a piece of the edge the rows hang on, along which they do not change.</summary>
    private static void ShadowStrip(VertexBatch b, in RustShadowStrip s, float x0, float y0, float x1, float y1)
    {
        if (x1 > x0 && y1 > y0) b.GradientRect(x0, y0, x1, y1, (0f, 0f, 0f, s.TlA), (0f, 0f, 0f, s.TrA), (0f, 0f, 0f, s.BrA), (0f, 0f, 0f, s.BlA));
    }
}
