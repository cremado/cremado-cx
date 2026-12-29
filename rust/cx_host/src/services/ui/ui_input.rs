//! Pure-Rust UI input hook service (`managed/Ui/UiInputService.cs`, `EngineModifiers.cs`).
//!
//! Owns the 6 engine/SDL hooks (`HandleWMKeyDownMessage`, chained `WinMessageHandler`, `OnGainFocus`,
//! `OnLostFocus`, `UpdateMouseCursorAppearance`, `SetMouseCursor`), the engine keyboard-mode gate,
//! `EngineModifiers` live Shift/Ctrl latches, and cursor-fold overrides. Dispatches managed window events
//! back into C# `UiHost` through `UiManagedCallbacks`.

use alloc::format;
use core::ffi::c_void;
use core::sync::atomic::{AtomicBool, AtomicI32, AtomicPtr, AtomicU8, Ordering};

use cx_core::services::hotkey_code::key_of;
use cx_core::ui::arbiter::{
    KeysDownSet, NO_CURSOR, cursor_for, effective_app_focused, keys_down_new, should_turn_off_modal,
    window_focus_transition,
};
use cx_core::ui::caps_hold::CapsHold;
use cx_core::ui::modifiers::{KeyModsState, current_mods, key_mods_new};

use crate::engine::engine_gen::fns::{
    HandleWMKeyDownFn, OnGainFocusFn, OnLostFocusFn, SetMouseCursorFn,
    UpdateMouseCursorAppearanceFn, WinMessageHandlerFn,
};
use crate::engine::engine_gen::{SymId, fns};
use crate::runtime::knobs::KnobRef;
use crate::platform::sdl::{self, SdlRawEvent};
use crate::runtime::service::{HostContext, RustService};
use crate::platform::sync::{LazyGlobal, SpinMutex};
use crate::services::nui::window_keys;

pub type RouteKeyDownCb = unsafe extern "C" fn(u32, i32, u8) -> u8;
pub type PumpKeyDownCb = unsafe extern "C" fn(u32, i32) -> u8;
pub type FireChordsCb = unsafe extern "C" fn(u32, i32);
pub type TextCb = unsafe extern "C" fn(isize);
pub type MouseMotionCb = unsafe extern "C" fn(i32, i32) -> u8;
pub type MouseDownCb = unsafe extern "C" fn(u8, u8, i32, i32, isize, i32, u8) -> u8;
pub type MouseUpCb = unsafe extern "C" fn(u8, i32, i32) -> u8;
pub type MouseWheelCb = unsafe extern "C" fn(i32, f32, f32) -> u8;
pub type WindowEventCb = unsafe extern "C" fn(u8);
pub type CursorProbeCb = unsafe extern "C" fn(i32, i32) -> u8;
pub type CursorPickInputsCb = unsafe extern "C" fn(*mut u8, *mut i32);
pub type FocusChangedCb = unsafe extern "C" fn(u8, isize);
pub type KeyDiagProbeCb = unsafe extern "C" fn(u32, i32, u8, u8, u8, u8);
/// `UiInputService.KeptPress(btn, x, y, mods)`: a press an outer layer kept from this pump (the top-down
/// mouse-look's middle press) still does what an unclaimed world press does here -- focus, then its chords.
pub type KeptPressCb = unsafe extern "C" fn(u8, i32, i32, i32);
pub type SnapModChangedCb = unsafe extern "C" fn(i32, i32);

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct UiManagedCallbacks {
    pub on_key_down: usize,
    pub on_pump_key_down: usize,
    pub on_fire_chords: usize,
    pub on_text: usize,
    pub on_mouse_motion: usize,
    pub on_mouse_down: usize,
    pub on_mouse_up: usize,
    pub on_mouse_wheel: usize,
    pub on_window_event: usize,
    pub on_cursor_probe: usize,
    pub on_cursor_pick_inputs: usize,
    pub on_focus_changed: usize,
    pub on_keydiag_probe: usize,
    pub on_snap_mod_changed: usize,
}

static ORIG_KEY: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static SLOT_WIN_MSG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ORIG_GAIN: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ORIG_LOST: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ORIG_UPDATE_CURSOR: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ORIG_SET_CURSOR: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());

static CB_KEY_DOWN: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_PUMP_KEY_DOWN: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_FIRE_CHORDS: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_TEXT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_MOUSE_MOTION: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_MOUSE_DOWN: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_MOUSE_UP: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_MOUSE_WHEEL: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_WINDOW_EVENT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_CURSOR_PROBE: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_CURSOR_PICK: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_FOCUS_CHANGED: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_KEYDIAG_PROBE: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_KEPT_PRESS: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static CB_SNAP_MOD_CHANGED: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());

static FOCUSED: AtomicBool = AtomicBool::new(true);
static SEEN_SDL_KB_FOCUS: AtomicBool = AtomicBool::new(false);
static KB_HELD: AtomicBool = AtomicBool::new(false);
static FORCE_DEFAULT: AtomicBool = AtomicBool::new(false);
static PREV_OVER_UI: AtomicBool = AtomicBool::new(false);
static CURSOR_FOLD_ACTIVE: AtomicBool = AtomicBool::new(false);
static KEY_DIAG_OVERRIDE: AtomicBool = AtomicBool::new(false);
static WIN_MSG_HOOKED: AtomicBool = AtomicBool::new(false);

static KEY_DIAG_KNOB: KnobRef = KnobRef::new(b"hotkeys.keydiag");
static KEYS_DOWN: LazyGlobal<SpinMutex<KeysDownSet>> = LazyGlobal::new();
static MODS_STATE: LazyGlobal<SpinMutex<KeyModsState>> = LazyGlobal::new();

/// CapsLock as the quickbar's modifier. `mode`: 0 not at all (its events pass as if this file knew nothing of them),
/// 1 while nothing takes typing, 2 even then, for the bar's own bind mode, which owns the keyboard.
struct CapsState {
    mode: AtomicU8,
    hold: SpinMutex<CapsHold>,
}

static CAPS: CapsState = CapsState { mode: AtomicU8::new(0), hold: SpinMutex::new(CapsHold::new()) };

/// The engine's own cursor updates in flight: a world pick made inside one is the hover's, which the click log must
/// not take for an armed press (`ClickLog.Answer`).
struct CursorUpdateState {
    depth: AtomicI32,
}

static CURSOR_UPDATE: CursorUpdateState = CursorUpdateState { depth: AtomicI32::new(0) };

struct SnapOverrideState {
    /// `-1` = read live SDL modifiers, `0` = force unsuppressed, `1` = force suppressed.
    mode: i8,
}

static SNAP_OVERRIDE: SpinMutex<SnapOverrideState> = SpinMutex::new(SnapOverrideState { mode: -1 });

#[inline]
fn keys_down() -> &'static SpinMutex<KeysDownSet> {
    KEYS_DOWN.get_or_init(|| SpinMutex::new(keys_down_new()))
}

#[inline]
fn mods_state() -> &'static SpinMutex<KeyModsState> {
    MODS_STATE.get_or_init(|| SpinMutex::new(key_mods_new()))
}

/// Set `CAPS.mode`; stopping forgets a hold in progress.
pub fn set_caps_mode(mode: u8) {
    if CAPS.mode.swap(mode, Ordering::AcqRel) != 0 && mode == 0 {
        CAPS.hold.lock().forget();
    }
}

/// CapsLock is held for the quickbar, as of the event being handled.
#[inline]
pub fn caps_held() -> bool {
    CAPS.mode.load(Ordering::Acquire) != 0 && CAPS.hold.lock().held()
}

/// A quickbar chord fired with CapsLock held, so capitals are put back after it.
pub fn caps_chord() {
    CAPS.hold.lock().chord();
}

/// CapsLock has served as a modifier, and [`caps_frame`] has not looked at capitals yet.
#[inline]
pub fn caps_served() -> bool {
    CAPS.hold.lock().served()
}

/// Once a frame, what [`CapsHold::frame`] takes. The caller that is told true must tap CapsLock.
pub fn caps_frame(busy: bool, on: bool) -> bool {
    CAPS.hold.lock().frame(crate::platform::clock::monotonic_ms(), busy, on)
}

/// CapsLock's own down or up edge, in event order. A press while something takes typing stays the plain key.
fn on_caps_edge(down: bool, kb_mode: bool) {
    let mode = CAPS.mode.load(Ordering::Acquire);
    if mode == 0 {
        return;
    }
    let now = crate::platform::clock::monotonic_ms();
    if down {
        let typing = kb_mode || sdl::nui_edit_focused() || sdl::native_dialog_open();
        let takes = app_focused() && (mode == 2 || !typing);
        CAPS.hold.lock().press(now, takes);
    } else {
        CAPS.hold.lock().release(now);
    }
}

#[inline]
unsafe fn store_cb(slot: &AtomicPtr<c_void>, addr: usize) {
    slot.store(core::ptr::with_exposed_provenance_mut(addr), Ordering::Release);
}

pub unsafe fn set_callbacks(cbs: &UiManagedCallbacks) {
    unsafe {
        store_cb(&CB_KEY_DOWN, cbs.on_key_down);
        store_cb(&CB_PUMP_KEY_DOWN, cbs.on_pump_key_down);
        store_cb(&CB_FIRE_CHORDS, cbs.on_fire_chords);
        store_cb(&CB_TEXT, cbs.on_text);
        store_cb(&CB_MOUSE_MOTION, cbs.on_mouse_motion);
        store_cb(&CB_MOUSE_DOWN, cbs.on_mouse_down);
        store_cb(&CB_MOUSE_UP, cbs.on_mouse_up);
        store_cb(&CB_MOUSE_WHEEL, cbs.on_mouse_wheel);
        store_cb(&CB_WINDOW_EVENT, cbs.on_window_event);
        store_cb(&CB_CURSOR_PROBE, cbs.on_cursor_probe);
        store_cb(&CB_CURSOR_PICK, cbs.on_cursor_pick_inputs);
        store_cb(&CB_FOCUS_CHANGED, cbs.on_focus_changed);
        store_cb(&CB_KEYDIAG_PROBE, cbs.on_keydiag_probe);
        store_cb(&CB_SNAP_MOD_CHANGED, cbs.on_snap_mod_changed);
    }
}

/// True while UI snapping is temporarily disabled (Shift held in live SDL state, or overridden by tests).
#[inline]
pub fn snap_suppressed() -> bool {
    let mode = SNAP_OVERRIDE.lock().mode;
    cx_core::ui::window_frame::resolve_snap_suppressed(mode, sdl::raw_mods())
}

/// Test helper: overrides [`snap_suppressed`] (`-1` = live SDL, `0` = false, `1` = true); returns prior mode.
pub fn set_snap_suppressed_override(mode: i8) -> i8 {
    let mut st = SNAP_OVERRIDE.lock();
    let prev = st.mode;
    st.mode = mode;
    prev
}

fn notify_shift_snap_change() {
    if crate::services::ui::native_panels::on_shift_changed() {
        return;
    }
    if let Some(cb) = unsafe { crate::services::read_trampoline::<SnapModChangedCb>(&CB_SNAP_MOD_CHANGED) }
        && let Some((mx, my)) = sdl::mouse_state()
    {
        unsafe { cb(mx, my) };
    }
}

/// Register (or clear with 0) `UiInputService.KeptPress`.
///
/// # Safety
/// A non-zero `addr` must be a function with the [`KeptPressCb`] signature that stays valid for the session.
pub unsafe fn set_kept_press_cb(addr: usize) {
    unsafe { store_cb(&CB_KEPT_PRESS, addr) };
}

/// Hand a press an outer layer kept from this pump to `UiInputService.KeptPress`; false when none is registered.
pub fn kept_press(btn: u8, mx: i32, my: i32, mods: i32) -> bool {
    match unsafe { crate::services::read_trampoline::<KeptPressCb>(&CB_KEPT_PRESS) } {
        Some(cb) => {
            unsafe { cb(btn, mx, my, mods) };
            true
        }
        None => false,
    }
}

/// The engine's cursor-update calls in flight on any thread (0 outside one).
#[inline]
pub fn cursor_update_depth() -> i32 {
    CURSOR_UPDATE.depth.load(Ordering::Acquire)
}

/// Whether the engine's cursor update is hooked, so its hover pick can be told apart from a press's own.
#[inline]
pub fn cursor_update_hooked() -> bool {
    !ORIG_UPDATE_CURSOR.load(Ordering::Acquire).is_null()
}

#[inline]
pub fn app_focused() -> bool {
    let tracked = FOCUSED.load(Ordering::Acquire);
    if !tracked {
        return false;
    }
    if WIN_MSG_HOOKED.load(Ordering::Acquire)
        && let Some(get_kb) = fns::sdl_get_keyboard_focus()
    {
        let kb = unsafe { get_kb() } != 0;
        if kb {
            SEEN_SDL_KB_FOCUS.store(true, Ordering::Release);
        }
        return effective_app_focused(tracked, SEEN_SDL_KB_FOCUS.load(Ordering::Acquire), kb);
    }
    true
}

#[inline]
pub fn set_app_focused(focused: bool) {
    FOCUSED.store(focused, Ordering::Release);
}

fn apply_window_focus_event(kind: u8) {
    match window_focus_transition(kind) {
        -1 => {
            FOCUSED.store(false, Ordering::Release);
            keys_down().lock().clear();
            CAPS.hold.lock().forget();
            mod_on_focus_lost();
            crate::services::ui::native_panels::on_focus_lost();
            if let Some(cb) = unsafe { crate::services::read_trampoline::<FocusChangedCb>(&CB_FOCUS_CHANGED) }
            {
                unsafe { cb(0, 0) };
            }
        }
        1 => {
            FOCUSED.store(true, Ordering::Release);
            if let Some(cb) = unsafe { crate::services::read_trampoline::<FocusChangedCb>(&CB_FOCUS_CHANGED) }
            {
                unsafe { cb(1, 0) };
            }
        }
        _ => {}
    }
}

/// Does an input event belong to a server window that waits for a key, or to a server's hotkey? The services chained above
/// this one pass such an event on, whatever keys of their own it matches.
pub fn claimed(ev: SdlRawEvent) -> bool {
    window_keys::claims(ev) || crate::services::hotkeys::input::claims(ev)
}

#[inline]
pub fn key_diag() -> bool {
    KEY_DIAG_KNOB.bool_or(KEY_DIAG_OVERRIDE.load(Ordering::Acquire))
}

#[inline]
pub fn set_key_diag(on: bool) {
    KEY_DIAG_OVERRIDE.store(on, Ordering::Release);
}

#[inline]
pub fn win_msg_hooked() -> bool {
    WIN_MSG_HOOKED.load(Ordering::Acquire)
}

#[inline]
pub fn focused() -> bool {
    app_focused()
}

#[inline]
pub fn chord_gate_clear(any_owner: bool, any_suppress: bool) -> bool {
    cx_core::ui::arbiter::chord_gate_clear(
        app_focused(),
        any_owner,
        any_suppress,
        sdl::nui_edit_focused(),
        sdl::keyboard_mode_active(),
        sdl::native_dialog_open(),
    )
}

pub fn kb_gate(on: bool) {
    let inst = sdl::exo_input();
    if inst == 0 {
        return;
    }
    if on {
        if let Some(kb_on) = fns::keyboard_mode_on() {
            unsafe { kb_on(inst) };
        }
        let was_held = KB_HELD.load(Ordering::Acquire);
        if should_turn_off_modal(was_held, true)
            && !sdl::app_internal().is_null()
            && let Some(turn_off) = fns::turn_off_keyboard_modal()
        {
            unsafe { turn_off() };
        }
    } else if let Some(kb_off) = fns::keyboard_mode_off() {
        unsafe { kb_off(inst) };
    }
    KB_HELD.store(on, Ordering::Release);
}

// ---- Live EngineModifiers ----

pub fn mod_bar_stale() -> bool {
    mods_state().lock().bar_stale
}

/// The modifiers the key event being handled was pressed with: by the time a slow frame handles it, a quick tap has let
/// them go and SDL's live state no longer has them.
fn key_event_mods() -> i32 {
    current_mods(mods_state().lock().mods, sdl::raw_mods())
}

pub fn mod_on_key(mods: u16, dropped: bool) {
    let engine = sdl::exo_input_internal();
    if engine.is_null() {
        mods_state().lock().mods = mods as i32;
        return;
    }
    let shift = unsafe { engine.shift_held() };
    let ctrl = unsafe { engine.ctrl_held() };
    let res = mods_state().lock().on_key(shift, ctrl, mods as i32, dropped);
    unsafe {
        engine.set_shift_held(res.shift);
        engine.set_ctrl_held(res.ctrl);
    }
    if res.changed {
        sdl::redraw_quickbar();
    }
}

pub fn mod_on_button(sdl_mods_now: i32, keyboard_mode: bool) {
    let engine = sdl::exo_input_internal();
    if engine.is_null() {
        return;
    }
    let shift = unsafe { engine.shift_held() };
    let ctrl = unsafe { engine.ctrl_held() };
    let res = mods_state()
        .lock()
        .on_button(shift, ctrl, sdl_mods_now, keyboard_mode);
    unsafe {
        engine.set_shift_held(res.shift);
        engine.set_ctrl_held(res.ctrl);
    }
    if res.changed {
        sdl::redraw_quickbar();
    }
}

pub fn mod_on_idle(keyboard_mode: bool) {
    let redraw = mods_state().lock().owe(false, keyboard_mode);
    if redraw {
        sdl::redraw_quickbar();
    }
}

pub fn mod_on_focus_lost() {
    mods_state().lock().focus_lost();
}

pub fn mod_describe_held(out_shift: &mut i32, out_ctrl: &mut i32) -> bool {
    let engine = sdl::exo_input_internal();
    if engine.is_null() {
        *out_shift = 0;
        *out_ctrl = 0;
        return false;
    }
    *out_shift = unsafe { engine.shift_held() };
    *out_ctrl = unsafe { engine.ctrl_held() };
    true
}

// ---- Native Hook Trampolines ----

unsafe extern "C" fn on_key_down(key: u32, flags: u32) -> i32 {
    let mods = key_event_mods();
    let focused = app_focused();
    let nui_edit = sdl::nui_edit_focused();
    let kb_mode = sdl::keyboard_mode_active();
    let nat_dlg = sdl::native_dialog_open();

    if key_diag()
        && let Some(probe) = unsafe { crate::services::read_trampoline::<KeyDiagProbeCb>(&CB_KEYDIAG_PROBE) }
    {
        unsafe {
            probe(
                key,
                mods,
                u8::from(focused),
                u8::from(nui_edit),
                u8::from(kb_mode),
                u8::from(nat_dlg),
            )
        };
    }

    if focused
        && let Some(route) = unsafe { crate::services::read_trampoline::<RouteKeyDownCb>(&CB_KEY_DOWN) }
        && unsafe { route(key, mods, u8::from(nui_edit)) } != 0
    {
        return 0;
    }

    let fresh = keys_down().lock().press(key_of(key));
    if fresh
        && focused
        && !nui_edit
        && !kb_mode
        && !nat_dlg
        && let Some(chords) = unsafe { crate::services::read_trampoline::<FireChordsCb>(&CB_FIRE_CHORDS) }
    {
        unsafe { chords(key, mods) };
    }

    if let Some(orig) = unsafe { crate::services::read_trampoline::<HandleWMKeyDownFn>(&ORIG_KEY) } {
        unsafe { orig(key, flags) }
    } else {
        0
    }
}

unsafe extern "C" fn on_win_message(ev: isize) -> i32 {
    if ev != 0 {
        let kb_mode = sdl::keyboard_mode_active();
        if mod_bar_stale() {
            mod_on_idle(kb_mode);
        }
        let raw = SdlRawEvent::new(ev);
        match unsafe { raw.ev_type() } {
            sdl::SDL_WINDOWEVENT => {
                let kind = unsafe { raw.window_kind() };
                apply_window_focus_event(kind);
                if let Some(cb) = unsafe { crate::services::read_trampoline::<WindowEventCb>(&CB_WINDOW_EVENT) } {
                    unsafe { cb(kind) };
                }
            }
            sdl::SDL_KEYDOWN => {
                mod_on_key(unsafe { raw.key_mod() }, kb_mode);
                if unsafe { raw.sym_u() } == sdl::SDL_CAPSLOCK && unsafe { raw.repeat() } == 0 {
                    on_caps_edge(true, kb_mode);
                }
                if unsafe { raw.repeat() } == 0
                    && matches!(unsafe { raw.scancode() }, sdl::SC_LSHIFT | sdl::SC_RSHIFT)
                {
                    notify_shift_snap_change();
                }
                window_keys::note_key(unsafe { raw.repeat() } != 0);
                if app_focused()
                    && let Some(cb) = unsafe { crate::services::read_trampoline::<PumpKeyDownCb>(&CB_PUMP_KEY_DOWN) }
                    && unsafe { cb(raw.sym_u(), i32::from(raw.key_mod())) } != 0
                {
                    return 0;
                }
            }
            sdl::SDL_KEYUP => {
                mod_on_key(unsafe { raw.key_mod() }, kb_mode);
                let sym = unsafe { raw.sym_u() };
                // the engine makes the keypad's Enter an Enter when it goes down, but not when it comes up
                keys_down().lock().release(key_of(sym));
                if sym == sdl::SDL_CAPSLOCK {
                    on_caps_edge(false, kb_mode);
                }
                // hotkeys.keydiag's up edge, as P57c's C# pump logged it: a stuck key shows as a down with no up.
                if key_diag() {
                    let focused = if app_focused() { "True" } else { "False" };
                    crate::runtime::log::global_info(&format!("[keydiag] key up={sym} focused={focused}"));
                }
                window_keys::note_key_up(sym);
                if matches!(unsafe { raw.scancode() }, sdl::SC_LSHIFT | sdl::SC_RSHIFT) {
                    notify_shift_snap_change();
                }
            }
            sdl::SDL_TEXTINPUT => {
                if window_keys::takes_text() {
                    return 0;
                }
                if app_focused()
                    && !sdl::nui_edit_focused()
                    && let Some(cb) = unsafe { crate::services::read_trampoline::<TextCb>(&CB_TEXT) }
                {
                    unsafe { cb(raw.text_ptr()) };
                }
            }
            sdl::SDL_MOUSEMOTION => {
                let mx = unsafe { raw.mouse_x() };
                let my = unsafe { raw.mouse_y() };
                if crate::services::ui::native_panels::on_sdl_mouse_motion(mx, my) {
                    sdl::sync_gui_pointer(mx, my);
                    return 0;
                }
                if let Some(cb) = unsafe { crate::services::read_trampoline::<MouseMotionCb>(&CB_MOUSE_MOTION) }
                    && unsafe { cb(mx, my) } != 0
                {
                    sdl::nk_sdl_copy_event(ev);
                    sdl::sync_gui_pointer(mx, my);
                    return 0;
                }
            }
            sdl::SDL_MOUSEBUTTONDOWN => {
                let mods = sdl::raw_mods();
                mod_on_button(mods, kb_mode);
                let btn = unsafe { raw.button() };
                let clicks = unsafe { raw.clicks() };
                let mx = unsafe { raw.mouse_x() };
                let my = unsafe { raw.mouse_y() };
                let gui = sdl::vanilla_gui_at(sdl::GUI_PRESS_MASK);
                let env_clear = app_focused()
                    && !sdl::nui_edit_focused()
                    && !kb_mode
                    && !sdl::native_dialog_open();
                if let Some(cb) = unsafe { crate::services::read_trampoline::<MouseDownCb>(&CB_MOUSE_DOWN) }
                    && unsafe { cb(btn, clicks, mx, my, gui, mods, u8::from(env_clear)) } != 0
                {
                    return 0;
                }
                if crate::services::ui::native_panels::on_sdl_alt_mouse_down(btn, mods, mx, my) {
                    return 0;
                }
            }
            sdl::SDL_MOUSEBUTTONUP => {
                mod_on_button(sdl::raw_mods(), kb_mode);
                let btn = unsafe { raw.button() };
                if window_keys::takes_release(btn) {
                    return 0;
                }
                let panel_dropped = crate::services::ui::native_panels::on_sdl_mouse_up(btn);
                // The release that drops a stock panel is told too: its press was, and a button the managed side
                // still counts as held keeps hover and focus off every window until the next click.
                let taken = match unsafe { crate::services::read_trampoline::<MouseUpCb>(&CB_MOUSE_UP) } {
                    Some(cb) => unsafe { cb(btn, raw.mouse_x(), raw.mouse_y()) != 0 },
                    None => false,
                };
                if panel_dropped || taken {
                    return 0;
                }
            }
            sdl::SDL_MOUSEWHEEL => {
                let (px, py) = sdl::mouse_state().map_or((0.0f32, 0.0f32), |(x, y)| (x as f32, y as f32));
                if let Some(cb) = unsafe { crate::services::read_trampoline::<MouseWheelCb>(&CB_MOUSE_WHEEL) }
                    && unsafe { cb(raw.wheel_y(), px, py) } != 0
                {
                    return 0;
                }
            }
            _ => {}
        }
    }

    if let Some(next) = unsafe { crate::services::read_slot::<WinMessageHandlerFn>(&SLOT_WIN_MSG) } {
        unsafe { next(ev) }
    } else {
        0
    }
}

unsafe extern "C" fn on_gain_focus(this: isize) {
    FOCUSED.store(true, Ordering::Release);
    if let Some(cb) = unsafe { crate::services::read_trampoline::<FocusChangedCb>(&CB_FOCUS_CHANGED) } {
        unsafe { cb(1, this) };
    }
    if let Some(orig) = unsafe { crate::services::read_trampoline::<OnGainFocusFn>(&ORIG_GAIN) } {
        unsafe { orig(this) };
    }
}

unsafe extern "C" fn on_lost_focus(this: isize) {
    FOCUSED.store(false, Ordering::Release);
    keys_down().lock().clear();
    CAPS.hold.lock().forget();
    mod_on_focus_lost();
    crate::services::ui::native_panels::on_focus_lost();
    if let Some(cb) = unsafe { crate::services::read_trampoline::<FocusChangedCb>(&CB_FOCUS_CHANGED) } {
        unsafe { cb(0, this) };
    }
    if let Some(orig) = unsafe { crate::services::read_trampoline::<OnLostFocusFn>(&ORIG_LOST) } {
        unsafe { orig(this) };
    }
}

/// The engine's own cursor update, bracketed for the click log: the world pick it makes is the hover's, so an armed
/// press never takes it for its own.
#[inline]
unsafe fn update_cursor_orig(this: isize, param1: i32) {
    if let Some(orig) = unsafe { crate::services::read_trampoline::<UpdateMouseCursorAppearanceFn>(&ORIG_UPDATE_CURSOR) } {
        CURSOR_UPDATE.depth.fetch_add(1, Ordering::AcqRel);
        unsafe { orig(this, param1) };
        CURSOR_UPDATE.depth.fetch_sub(1, Ordering::AcqRel);
    }
}

unsafe extern "C" fn on_update_cursor(this: isize, mut param1: i32) {
    // told the pointer is taken, the engine looks for nothing under it and lets go of what it had highlighted; it does
    // this every tick, so a pointer outside the window finds nothing either
    if crate::services::camera::free_cam::hover_off() {
        param1 = 1;
    }
    if !CURSOR_FOLD_ACTIVE.load(Ordering::Acquire) {
        unsafe { update_cursor_orig(this, param1) };
        return;
    }
    let (mx, my) = sdl::mouse_state().unwrap_or((0, 0));
    let over_ui = !sdl::vanilla_radial_open()
        && unsafe { crate::services::read_trampoline::<CursorProbeCb>(&CB_CURSOR_PROBE) }
            .is_some_and(|cb| unsafe { cb(mx, my) != 0 });
    let prev = PREV_OVER_UI.swap(over_ui, Ordering::AcqRel);
    if over_ui != prev {
        crate::runtime::log::global_info(&format!("[cursor] overUi {prev}->{over_ui} at ({mx},{my})"));
    }
    if over_ui && param1 == 0 {
        param1 = 1;
    }
    FORCE_DEFAULT.store(over_ui, Ordering::Release);
    unsafe { update_cursor_orig(this, param1) };
}

unsafe extern "C" fn on_set_mouse_cursor(
    this: isize,
    cursor_id: i32,
    hotspot: i32,
    p3: i32,
    p4: i32,
    p5: i32,
) {
    let Some(orig) = (unsafe { crate::services::read_trampoline::<SetMouseCursorFn>(&ORIG_SET_CURSOR) }) else {
        return;
    };
    let mut target_mode = 0u8;
    let mut held = NO_CURSOR;
    if let Some(cb) = unsafe { crate::services::read_trampoline::<CursorPickInputsCb>(&CB_CURSOR_PICK) } {
        unsafe { cb(&mut target_mode, &mut held) };
    }
    let pick = cursor_for(
        cursor_id,
        FORCE_DEFAULT.load(Ordering::Acquire),
        target_mode != 0,
        held,
    );
    if pick != cursor_id {
        unsafe { orig(this, pick, 0, 1, 0, p5) };
    } else {
        unsafe { orig(this, cursor_id, hotspot, p3, p4, p5) };
    }
}

pub struct UiInputRustService;

impl RustService for UiInputRustService {
    fn name(&self) -> &'static str {
        "UiInputService"
    }

    fn initialize(&mut self, ctx: &mut HostContext<'_>) -> Result<(), &'static str> {
        // Warm symbol slots once; optional UI/cursor hooks degrade gracefully off-device.
        let _ = ctx.symbols.resolve(ctx.builds, SymId::ExoInput);
        let _ = ctx.symbols.resolve(ctx.builds, SymId::AppManager);
        let _ = ctx.symbols.resolve(ctx.builds, SymId::Nuklear);
        let _ = ctx.symbols.resolve(ctx.builds, SymId::GuiMan);
        let _ = ctx.symbols.resolve(ctx.builds, SymId::RadialMenuDepth);
        let _ = ctx.symbols.resolve(ctx.builds, SymId::SdlGetKeyboardFocus);

        let key_orig = unsafe { ctx.hooks.install_handle_wm_key_down(on_key_down) };
        crate::services::store_opt_fn(&ORIG_KEY, key_orig);

        let win_slot = unsafe { ctx.hooks.chain_win_message_handler(on_win_message, 0) };
        SLOT_WIN_MSG.store(win_slot.cast(), Ordering::Release);
        let hooked = !win_slot.is_null();
        WIN_MSG_HOOKED.store(hooked, Ordering::Release);

        let gain_orig = unsafe { ctx.hooks.install_on_gain_focus(on_gain_focus) };
        crate::services::store_opt_fn(&ORIG_GAIN, gain_orig);

        let lost_orig = unsafe { ctx.hooks.install_on_lost_focus(on_lost_focus) };
        crate::services::store_opt_fn(&ORIG_LOST, lost_orig);

        let upd_orig = unsafe { ctx.hooks.install_update_mouse_cursor_appearance(on_update_cursor) };
        crate::services::store_opt_fn(&ORIG_UPDATE_CURSOR, upd_orig);
        if upd_orig.is_some() {
            let set_orig = unsafe { ctx.hooks.install_set_mouse_cursor(on_set_mouse_cursor) };
            crate::services::store_opt_fn(&ORIG_SET_CURSOR, set_orig);
            let active = set_orig.is_some();
            CURSOR_FOLD_ACTIVE.store(active, Ordering::Release);
            if !active {
                ctx.log.info("UiInputService: cursor fold disabled (SetMouseCursor hook unavailable)");
            }
        }

        ctx.log.info(if hooked {
            "UiInputService: input capture owned (keys/mouse/focus) -- routing through the UiHost arbiter"
        } else {
            "UiInputService: input capture not installed (Chain refused: symbol unresolved or single-owned)"
        });
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use cx_core::ui::arbiter::{
        SDL_WIN_FOCUS_GAINED, SDL_WIN_FOCUS_LOST, SDL_WIN_HIDDEN, SDL_WIN_MINIMIZED,
    };
    use std::string::String;
    use std::sync::Mutex;

    #[test]
    fn sdl_window_events_drive_focus_and_clear_keys_down() {
        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        let prev = FOCUSED.load(Ordering::Acquire);
        set_app_focused(true);
        assert!(keys_down().lock().press(0x0D));
        apply_window_focus_event(3); // EXPOSED: must not drop focus or keys
        assert!(app_focused());
        assert!(keys_down().lock().contains(0x0D));

        for ev in [SDL_WIN_FOCUS_LOST, SDL_WIN_MINIMIZED, SDL_WIN_HIDDEN] {
            set_app_focused(true);
            let _ = keys_down().lock().press(0x09);
            apply_window_focus_event(ev);
            assert!(!app_focused(), "event {ev} must clear focus");
            assert!(!keys_down().lock().contains(0x09), "event {ev} must clear stuck keys");
        }

        apply_window_focus_event(SDL_WIN_FOCUS_GAINED);
        assert!(app_focused());
        set_app_focused(prev);
    }

    #[test]
    fn snap_suppressed_override_round_trips_and_defaults_off_device() {
        struct Restore(i8);
        impl Drop for Restore {
            fn drop(&mut self) {
                set_snap_suppressed_override(self.0);
            }
        }
        let prev = set_snap_suppressed_override(-1);
        let _guard = Restore(prev);
        assert!(!snap_suppressed());
        assert_eq!(set_snap_suppressed_override(1), -1);
        assert!(snap_suppressed());
        assert_eq!(set_snap_suppressed_override(0), 1);
        assert!(!snap_suppressed());
        assert_eq!(set_snap_suppressed_override(-1), 0);
        assert!(!snap_suppressed());
    }

    static LINES: Mutex<String> = Mutex::new(String::new());
    static DEPTH_SEEN: AtomicI32 = AtomicI32::new(-1);
    static KEPT_SEEN: AtomicI32 = AtomicI32::new(0);

    unsafe extern "C" fn fake_log(_ctx: usize, _always: u8, msg: *const u8, len: usize) {
        let text = unsafe { core::str::from_utf8_unchecked(core::slice::from_raw_parts(msg, len)) };
        if text.starts_with("[keydiag]") {
            let mut lines = LINES.lock().unwrap();
            lines.push_str(text);
            lines.push('\n');
        }
    }

    unsafe extern "C" fn fake_update_cursor(_this: isize, _param1: i32) {
        DEPTH_SEEN.store(cursor_update_depth(), Ordering::Release);
    }

    unsafe extern "C" fn fake_kept(btn: u8, x: i32, y: i32, mods: i32) {
        KEPT_SEEN.store(i32::from(btn) * 1000 + x + y + mods, Ordering::Release);
    }

    fn key_up(sym: u32) -> i32 {
        let mut ev = [0u64; sdl::SDL_EVENT_SIZE / 8];
        let bytes = ev.as_mut_ptr().cast::<u8>();
        unsafe {
            core::ptr::write_unaligned(bytes.cast::<u32>(), sdl::SDL_KEYUP);
            core::ptr::write_unaligned(bytes.add(0x14).cast::<u32>(), sym);
            on_win_message(bytes as isize)
        }
    }

    fn caps_event(ev_type: u32, repeat: u8) {
        let mut ev = [0u64; sdl::SDL_EVENT_SIZE / 8];
        let bytes = ev.as_mut_ptr().cast::<u8>();
        unsafe {
            core::ptr::write_unaligned(bytes.cast::<u32>(), ev_type);
            *bytes.add(0x0D) = repeat;
            core::ptr::write_unaligned(bytes.add(0x14).cast::<u32>(), sdl::SDL_CAPSLOCK);
            on_win_message(bytes as isize);
        }
    }

    #[test]
    fn capslock_is_a_modifier_only_while_armed_and_asks_for_its_tap_once() {
        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        let was = focused();
        set_app_focused(true);

        // Off, the key means nothing here.
        set_caps_mode(0);
        assert!(!caps_frame(false, false));
        caps_event(sdl::SDL_KEYDOWN, 0);
        assert!(!caps_held());
        caps_event(sdl::SDL_KEYUP, 0);
        assert!(!caps_served() && !caps_frame(false, false));

        // Armed: held between its two edges, a repeat changing nothing; after a chord the next frame asks for a tap, once.
        set_caps_mode(1);
        caps_event(sdl::SDL_KEYDOWN, 0);
        assert!(caps_held() && !caps_frame(true, true));
        caps_chord();
        caps_event(sdl::SDL_KEYDOWN, 1);
        assert!(caps_held());
        caps_event(sdl::SDL_KEYUP, 0);
        assert!(!caps_held() && caps_served());
        assert!(caps_frame(false, true) && !caps_served());
        // The tap's own events ask for no second one.
        caps_event(sdl::SDL_KEYDOWN, 0);
        caps_event(sdl::SDL_KEYUP, 0);
        assert!(!caps_served() && !caps_frame(false, false));

        // Disarmed mid-hold (the set went away): nothing held, and capitals are still put back.
        caps_event(sdl::SDL_KEYDOWN, 0);
        assert!(caps_held());
        set_caps_mode(0);
        assert!(!caps_held() && caps_served());
        caps_event(sdl::SDL_KEYUP, 0);
        assert!(caps_frame(false, true) && !caps_served());

        *CAPS.hold.lock() = CapsHold::new();
        set_app_focused(was);
    }

    #[test]
    fn keydiag_logs_the_key_up_edge() {
        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        LINES.lock().unwrap().clear();
        crate::runtime::log::set_global_log(Some(fake_log), 0);
        set_key_diag(false);
        assert_eq!(key_up(0x61), 0);
        assert!(LINES.lock().unwrap().is_empty(), "keydiag off: no line");
        set_key_diag(true);
        key_up(0x61);
        set_key_diag(false);
        crate::runtime::log::set_global_log(None, 0);
        let expected = if focused() { "[keydiag] key up=97 focused=True\n" } else { "[keydiag] key up=97 focused=False\n" };
        assert_eq!(*LINES.lock().unwrap(), expected);
    }

    #[test]
    fn the_cursor_update_is_bracketed_and_kept_presses_reach_the_pump() {
        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        assert!(!cursor_update_hooked());
        ORIG_UPDATE_CURSOR.store(
            core::ptr::with_exposed_provenance_mut(fake_update_cursor as *const () as usize),
            Ordering::Release,
        );
        assert!(cursor_update_hooked());
        unsafe { update_cursor_orig(0, 0) };
        assert_eq!(DEPTH_SEEN.load(Ordering::Acquire), 1, "the engine's update runs inside the bracket");
        assert_eq!(cursor_update_depth(), 0, "and the bracket closes after it");
        ORIG_UPDATE_CURSOR.store(core::ptr::null_mut(), Ordering::Release);

        assert!(!kept_press(2, 1, 2, 3), "nothing registered");
        unsafe { set_kept_press_cb(fake_kept as *const () as usize) };
        assert!(kept_press(2, 10, 20, 0x40));
        assert_eq!(KEPT_SEEN.load(Ordering::Acquire), 2000 + 10 + 20 + 0x40);
        unsafe { set_kept_press_cb(0) };
        assert!(!kept_press(2, 10, 20, 0x40));
    }
}
