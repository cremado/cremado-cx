//! Pure-Rust mouse-look, action camera, aim assist, target fire, and action feedback service
//! (`MouseLookService.cs`, `AimAssist.cs`, `TargetFire.cs`, `ActionFeedback.cs`).

use alloc::format;
use core::ffi::c_void;
use core::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, AtomicIsize, AtomicPtr, AtomicU32, Ordering};

use cx_core::camera::solve::{
    ACTION_TARGET_FIRE_HOVERED, ACTION_TARGET_FIRE_SELF, AI_STATE_ATTACKING,
    ASSIST_DEPTH_PX_PER_M, CREATURE_LIFT, CURSOR_HEAL, CURSOR_MAGIC, DOOR_LIFT,
    GROUND_TARGET_TYPE, HEADER_BYTES, MINOR_CANCEL_ACTION, NO_POINT, OBJECT_INVALID,
    PLACEABLE_LIFT, TARGET_BIT_CREATURE, TYPE_CREATURE, TYPE_DOOR, TYPE_PLACEABLE,
    decide_action_target_activate, feedback_pending_count, feedback_target_offset,
    is_feedback_major, sqrt_f32, turn_blocks_mouse_look,
};
use cx_core::camera::cursor_key::{
    CursorKeyMachine, EV_KEY_DOWN, EV_KEY_UP, EV_MOUSE_DOWN, EV_MOUSE_UP,
};

use crate::platform::clock;
use crate::engine::engine_gen::views::{
    CActionTarget, CClientExoApp, CGuiInGame, CNWCArea, CNWCCreature, CNWCModule, CNWCObject,
    CNWRules,
};
use crate::engine::engine_gen::{SymId, fns};
use crate::runtime::game_gate;
use crate::runtime::knobs::KnobRef;
use crate::platform::sdl::{
    GUI_PRESS_MASK, SDL_BUTTON_LMASK, SDL_BUTTON_MIDDLE, SDL_BUTTON_RIGHT, SDL_BUTTON_RMASK, SDL_EVENT_SIZE,
    SDL_KEYDOWN, SDL_KEYUP, SDL_MOUSEBUTTONDOWN, SDL_MOUSEBUTTONUP, SDL_MOUSEMOTION, SDL_WINDOW_FOCUS_LOST,
    SDL_WINDOWEVENT, SdlRawEvent, engine_gui_wants_press, gui_tag_u32, mouse_buttons, nui_hovered,
    vanilla_gui_at, viewport_size,
};
use crate::runtime::service::HostContext;
use crate::services::camera::service::{
    MODE_TOP_DOWN, app, engine_yaw, gate, gate_name, gate_up, live, mode, mode_action, mode_action_allowed,
    mode_alt_toggle, mode_assist, mode_assist_px, mode_auto_target, mode_enabled, mode_feedback,
    mode_invert, mode_mouse_look, mode_over_windows, mode_right_drag, mode_sens, mode_threshold, module,
    player_creature, read_camera_projector,
};
use crate::services::camera::bridge::{
    action_camera_keyboard_free, keyboard_free, ui_any_suppress_chords, ui_hit_test,
};
use crate::services::{read_slot, read_trampoline, store_opt_fn};
use crate::services::camera::free_cam;
use crate::services::ui::pointer_capture;
use crate::services::camera::tab_target;
use crate::platform::sync::SpinMutex;

const CHAIN_PRIORITY_WIN: i32 = 100;
const CHAIN_PRIORITY_MID: i32 = 50;
const PHASE_POST_PRESENT: usize = 2;
const PICK_OBJECT: i32 = 2;

const TURN_PER_PX: f32 = -288.0;
const TILT_PER_PX: f32 = -121.5;

const FIRST_MODIFIER: i32 = 0x4000_00E0;
const MODIFIER_COUNT: i32 = 8;

pub type CoverPickCb = unsafe extern "C" fn(out_obj: *mut isize) -> u8;

#[repr(u8)]
#[derive(Copy, Clone, Debug, PartialEq, Eq)]
pub enum DragState {
    Idle = 0,
    Pending = 1,
    Looking = 2,
}

#[derive(Copy, Clone, Default)]
pub struct CursorCodes {
    pub a: i32,
    pub b: i32,
}

struct MouseLookState {
    state: DragState,
    button: u8,
    origin_x: i32,
    origin_y: i32,
    held_ev: [u8; SDL_EVENT_SIZE],
    /// A middle press was kept from the engine ([`engine_keeps_middle`]), so its release is kept too, however
    /// the look ended; the next middle press clears it.
    swallow_middle_up: bool,

    /// `[midpress]`: where the middle press being routed went (set by the route, logged by
    /// [`on_win_message`]), when the open press went down (0 = none open) and the engine yaw then, and when the last
    /// middle release came.
    mid_verdict: &'static str,
    mid_why: &'static str,
    mid_down_ms: u64,
    mid_down_yaw: f32,
    mid_up_ms: u64,

    looks: i32,
    clicks: i32,
    actions: i32,
    walks_refused: i32,
    self_hidden: i32,

    cx: i32,
    cy: i32,
    toggle_code: i32,
    cursor_codes: [CursorCodes; 3],
    cursor_machine: CursorKeyMachine,

    // AimAssist / ActionFeedback stats
    hits: i32,
    fires: i32,
    scanned: i32,
    fb_sent: i32,
    fb_at_ms: i64,
    fb_kind: u8,
    fb_target: u32,
    fb_queued: i32,
    fb_attacking: bool,
    fb_ai_target: u32,
}

impl MouseLookState {
    const fn new() -> Self {
        Self {
            state: DragState::Idle,
            button: 0,
            origin_x: 0,
            origin_y: 0,
            held_ev: [0; SDL_EVENT_SIZE],
            swallow_middle_up: false,
            mid_verdict: MID_GAME,
            mid_why: "",
            mid_down_ms: 0,
            mid_down_yaw: 0.0,
            mid_up_ms: 0,
            looks: 0,
            clicks: 0,
            actions: 0,
            walks_refused: 0,
            self_hidden: 0,
            cx: 0,
            cy: 0,
            toggle_code: 0,
            cursor_codes: [CursorCodes { a: 0, b: 0 }; 3],
            cursor_machine: CursorKeyMachine {
                down_a: 0,
                down_b: 0,
                free: 0,
            },
            hits: 0,
            fires: 0,
            scanned: 0,
            fb_sent: 0,
            fb_at_ms: 0,
            fb_kind: 0,
            fb_target: 0,
            fb_queued: 0,
            fb_attacking: false,
            fb_ai_target: 0,
        }
    }
}

static STATE: SpinMutex<MouseLookState> = SpinMutex::new(MouseLookState::new());
static HIDE_HUD_CURSOR: KnobRef = KnobRef::new(b"actioncam.hidehudcursor");
static UI_HIDE_HUD_CURSOR: KnobRef = KnobRef::new(b"ui.hidehudcursor");

static ACTION_HELD: AtomicBool = AtomicBool::new(false);
static CROSSHAIR_VISIBLE: AtomicBool = AtomicBool::new(false);
static ASSIST_READY: AtomicBool = AtomicBool::new(false);
static SPELL_META_READY: AtomicBool = AtomicBool::new(false);
static CURSOR_READY: AtomicBool = AtomicBool::new(false);
static TARGET_FIRE_READY: AtomicBool = AtomicBool::new(false);
static FEEDBACK_READY: AtomicBool = AtomicBool::new(false);
static GRADING: AtomicBool = AtomicBool::new(false);
static TARGET_FIRE_AT: AtomicIsize = AtomicIsize::new(0);
static PENDING_SPELL_ID: AtomicI32 = AtomicI32::new(-1);
static ACTIVE_SELF_CAST_MODE: AtomicIsize = AtomicIsize::new(0);

static ASSIST_TARGET: AtomicU32 = AtomicU32::new(0);
static ASSIST_POINT: AtomicI64 = AtomicI64::new(NO_POINT);

static NEXT_WIN_MSG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static WALK_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static PICK_HOSTILE_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static PICK_NON_HOSTILE_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ACTIVATE_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static SPELL_TARGET_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static GUI_HIT_NEXT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static ACTION_UPDATE_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static SEND_MSG_NEXT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static SET_DIALOG_CAM_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static COVER_CB: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct MouseLookReportStats {
    pub drag_state: u8,
    pub action: u8,
    pub crosshair_visible: u8,
    pub action_allowed: u8,
    pub mouselook_on: u8,
    pub right_drag: u8,
    pub invert: u8,
    pub assist_ready: u8,
    pub assist_on: u8,
    pub auto_target: u8,
    pub feedback_ready: u8,
    pub feedback_on: u8,
    pub fb_attacking: u8,
    pub sens: f32,
    pub threshold: i32,
    pub assist_px: i32,
    pub looks: i32,
    pub clicks: i32,
    pub actions: i32,
    pub walks_refused: i32,
    pub self_hidden: i32,
    pub hits: i32,
    pub scanned: i32,
    pub fires: i32,
    pub fb_sent: i32,
    pub fb_kind: u8,
    pub fb_target: u32,
    pub fb_age_ms: i64,
    pub fb_queued: i32,
    pub fb_ai_target: u32,
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct ActionFeedbackSample {
    pub ready: u8,
    pub enabled: u8,
    pub attacking: u8,
    pub queued: i32,
    pub ai_target: u32,
    pub at_ms: i64,
    pub now_ms: i64,
}

#[inline]
const fn is_modifier(code: i32) -> bool {
    code >= FIRST_MODIFIER && code < FIRST_MODIFIER + MODIFIER_COUNT
}

#[inline]
pub fn action_held() -> bool {
    ACTION_HELD.load(Ordering::Acquire)
}

#[inline]
pub fn crosshair_visible() -> bool {
    CROSSHAIR_VISIBLE.load(Ordering::Acquire) && !hud_crosshair_hidden()
}

#[inline]
pub fn picks_hooked() -> bool {
    !PICK_HOSTILE_ORIG.load(Ordering::Acquire).is_null()
        && !PICK_NON_HOSTILE_ORIG.load(Ordering::Acquire).is_null()
}

#[inline]
pub fn target_fire_ready() -> bool {
    TARGET_FIRE_READY.load(Ordering::Acquire)
}

#[inline]
pub fn target_fire_in_flight() -> bool {
    TARGET_FIRE_AT.load(Ordering::Acquire) != 0
}

#[inline]
pub fn aim_assist_ready() -> bool {
    ASSIST_READY.load(Ordering::Acquire)
}

#[inline]
pub fn aim_assist_target() -> u32 {
    ASSIST_TARGET.load(Ordering::Acquire)
}

#[inline]
pub fn toggle_code_in(m: i32) -> i32 {
    if (0..3).contains(&m) && mode_enabled(m) {
        STATE.lock().toggle_code
    } else {
        0
    }
}

#[inline]
pub fn action_toggle_wants(toggle: i32, key: i32) -> bool {
    toggle != 0 && key == toggle
}

#[inline]
pub fn set_toggle_code(code: i32) {
    STATE.lock().toggle_code = code;
}

#[inline]
pub fn set_cursor_keys(mode_idx: usize, a: i32, b: i32) {
    if mode_idx < 3 {
        STATE.lock().cursor_codes[mode_idx] = CursorCodes { a, b };
    }
}

#[inline]
pub fn reset_cursor_keys() {
    STATE.lock().cursor_machine.reset();
}

#[inline]
pub fn set_cover_cb(cb: Option<CoverPickCb>) {
    store_opt_fn(&COVER_CB, cb);
}

#[inline]
pub fn centre() -> (i32, i32) {
    let s = STATE.lock();
    (s.cx, s.cy)
}

#[inline]
const fn action_gate_open_for(
    action_allowed: bool,
    in_game: bool,
    in_world: bool,
    options_open: bool,
    gate_up: bool,
    free_cam_active: bool,
    cutscene: bool,
    keyboard_free: bool,
) -> bool {
    action_allowed
        && (in_game || in_world)
        && !options_open
        && !gate_up
        && !free_cam_active
        && !cutscene
        && keyboard_free
}

#[inline]
fn action_gate_open() -> bool {
    action_gate_open_for(
        mode_action_allowed(mode()),
        game_gate::in_game(),
        game_gate::in_world(),
        game_gate::options_open(),
        gate_up(),
        free_cam::active(),
        crate::platform::sdl::cutscene_mode(),
        action_camera_keyboard_free(),
    )
}

#[inline]
pub(crate) const fn should_suppress_dialog_camera(state: u8, action_allowed: bool) -> bool {
    state == 1 && action_allowed
}

unsafe extern "C" fn on_set_dialog_camera(this_ptr: isize, state: u8, speaker: u32) {
    if should_suppress_dialog_camera(state, mode_action_allowed(mode())) {
        return;
    }
    if let Some(orig) = unsafe { read_trampoline::<fns::SetDialogCameraFn>(&SET_DIALOG_CAM_ORIG) } {
        unsafe { orig(this_ptr, state, speaker) };
    }
}

#[inline]
pub(crate) const fn hud_crosshair_hidden_for(
    enabled: bool,
    in_game: bool,
    in_world: bool,
    options_open: bool,
    cutscene: bool,
    focused: bool,
) -> bool {
    enabled && in_world && !in_game && !options_open && !cutscene && focused
}

#[inline]
pub fn hud_crosshair_hidden() -> bool {
    hud_crosshair_hidden_for(
        HIDE_HUD_CURSOR.bool_or(true) || UI_HIDE_HUD_CURSOR.bool_or(false),
        game_gate::in_game(),
        game_gate::in_world(),
        game_gate::options_open(),
        crate::platform::sdl::cutscene_mode(),
        crate::services::ui::ui_input::focused(),
    )
}

#[inline]
pub(crate) const fn hud_cursor_hidden_for(
    hide_in_action_cam: bool,
    hide_always: bool,
    action_allowed: bool,
    in_game: bool,
    in_world: bool,
    options_open: bool,
    cutscene: bool,
    native_dialog: bool,
    keyboard_free: bool,
    focused: bool,
) -> bool {
    (hide_always || (hide_in_action_cam && action_allowed))
        && in_world
        && !in_game
        && !options_open
        && !cutscene
        && !native_dialog
        && keyboard_free
        && focused
}

#[inline]
pub fn hud_cursor_hidden() -> bool {
    // the photo mode toolset needs its pointer, whatever hid the HUD
    !crate::services::camera::free_cam::panel_shown()
        && hud_cursor_hidden_for(
            HIDE_HUD_CURSOR.bool_or(true),
            UI_HIDE_HUD_CURSOR.bool_or(false) || crate::services::camera::free_cam::pointer_off(),
            mode_action_allowed(mode()),
            game_gate::in_game(),
            game_gate::in_world(),
            game_gate::options_open(),
            crate::platform::sdl::cutscene_mode(),
            crate::platform::sdl::native_dialog_open(),
            keyboard_free(),
            crate::services::ui::ui_input::focused(),
        )
}

#[inline]
pub fn sync_hud_cursor() {
    pointer_capture::set_hud_hidden(hud_cursor_hidden());
}

unsafe extern "C" fn on_hud_cursor_tick(_ctx: usize) {
    sync_hud_cursor();
}

pub fn cursor_freed(m: i32) -> bool {
    let s = STATE.lock();
    let valid = (0..3).contains(&m);
    let alt_toggle = valid && mode_alt_toggle(m);
    s.cursor_machine.freed(valid, alt_toggle)
}

#[inline]
fn action_wanted() -> bool {
    action_gate_open() && !cursor_freed(mode())
}

pub fn feed_cursor_event(ev: isize, gate_open: bool, m: i32) -> bool {
    let raw = SdlRawEvent::new(ev);
    let ty = unsafe { raw.ev_type() };
    let (ev_kind, code, repeat) = match ty {
        SDL_KEYDOWN => (EV_KEY_DOWN, unsafe { raw.sym() }, unsafe { raw.repeat() }),
        SDL_KEYUP => (EV_KEY_UP, unsafe { raw.sym() }, 0),
        SDL_MOUSEBUTTONDOWN => {
            let btn = unsafe { raw.button() };
            if btn != 4 && btn != 5 {
                return false;
            }
            (EV_MOUSE_DOWN, -(btn as i32), 0)
        }
        SDL_MOUSEBUTTONUP => {
            let btn = unsafe { raw.button() };
            if btn != 4 && btn != 5 {
                return false;
            }
            (EV_MOUSE_UP, -(btn as i32), 0)
        }
        _ => return false,
    };
    let valid = (0..3).contains(&m);
    let alt_toggle = valid && mode_alt_toggle(m);
    let mut s = STATE.lock();
    let codes = if valid {
        s.cursor_codes[m as usize]
    } else {
        CursorCodes::default()
    };
    s.cursor_machine.feed(
        ev_kind,
        code,
        repeat,
        gate_open,
        valid,
        codes.a,
        codes.b,
        alt_toggle,
        is_modifier(code),
    )
}

/// [`middle_press_keeper`]'s verdicts: CX keeps the press, or the engine does -- outside top-down (nothing to say),
/// for a gate that takes the camera from the player, for the free camera, or for a modal CX window.
pub(crate) const MIDDLE_CX: u8 = 0;
pub(crate) const MIDDLE_ENGINE: u8 = 1;
pub(crate) const MIDDLE_ENGINE_GATE: u8 = 2;
pub(crate) const MIDDLE_ENGINE_FREE_CAM: u8 = 3;
pub(crate) const MIDDLE_ENGINE_MODAL: u8 = 4;

/// Who keeps the middle press that starts a look. The engine's own orbit button: it keeps the
/// press everywhere but top-down, whose armed orbit would hold the view until the release; in top-down too while
/// the camera is not the player's to turn, the free camera is on, or a modal CX window suppresses chords.
#[inline]
pub(crate) const fn middle_press_keeper(top_down: bool, turn_blocked: bool, free_cam: bool, modal: bool) -> u8 {
    if !top_down {
        MIDDLE_ENGINE
    } else if turn_blocked {
        MIDDLE_ENGINE_GATE
    } else if free_cam {
        MIDDLE_ENGINE_FREE_CAM
    } else if modal {
        MIDDLE_ENGINE_MODAL
    } else {
        MIDDLE_CX
    }
}

/// Why the engine keeps the middle press that starts a look in mode `m` (`""` outside top-down), or `None` when CX
/// keeps it.
fn engine_keeps_middle(m: i32) -> Option<&'static str> {
    let g = gate();
    let blocked = live() && turn_blocks_mouse_look(g);
    match middle_press_keeper(m == MODE_TOP_DOWN, blocked, free_cam::active(), ui_any_suppress_chords()) {
        MIDDLE_CX => None,
        MIDDLE_ENGINE_GATE => Some(gate_name(g)),
        MIDDLE_ENGINE_FREE_CAM => Some("the free camera"),
        MIDDLE_ENGINE_MODAL => Some("a modal CX window"),
        _ => Some(""),
    }
}

/// A middle press over a window turns the camera only where CX keeps the press anyway (`cx_keeps`), with
/// `<mode>.overwindows` on, never over a server NUI window (its widgets may use the middle button), and never while
/// the left or right button is down (an item or a window being dragged). The stock panels and the CX windows have no
/// use for the middle button, so the window never sees the press.
#[inline]
pub(crate) const fn middle_over_window_rule(knob: bool, cx_keeps: bool, nui: bool, other_button: bool) -> bool {
    knob && cx_keeps && !nui && !other_button
}

/// [`middle_over_window_rule`] for a middle press in mode `m`, read live.
fn middle_turns_over_window(m: i32) -> bool {
    middle_over_window_rule(
        mode_over_windows(m),
        engine_keeps_middle(m).is_none(),
        nui_hovered(),
        (mouse_buttons() & (SDL_BUTTON_LMASK | SDL_BUTTON_RMASK)) != 0,
    )
}

/// `[midpress]` verdicts: where a middle press went. [`on_win_message`] logs one line per press and one per
/// release, so a press that turns nothing shows in cx.log with its reason.
const MID_GAME: &str = "to the game";
const MID_LOOK: &str = "CX turns the camera";
const MID_LOOK_OVER: &str = "CX turns the camera over the window (topdown.overwindows)";
const MID_LOOK_ENGINE: &str = "CX turns the camera, the game keeps the press";
const MID_ENGINE_ORBIT: &str = "the game's own orbit";
const MID_WINDOW: &str = "the window under it takes it, no turn";
const MID_MLOOK_OFF: &str = "the game's own orbit, CX mouse-look is off in this mode";
const MID_ACTION: &str = "the action camera has the mouse";
const MID_BUSY: &str = "to the game, another drag is on";
const MID_KEY: &str = "a server window waiting for a key takes it";
/// A press this soon after the last release says so on its line: a button that chatters shows as pairs.
const MID_REPRESS_MS: u64 = 500;

#[inline]
fn note_mid(verdict: &'static str, why: &'static str) {
    let mut s = STATE.lock();
    s.mid_verdict = verdict;
    s.mid_why = why;
}

/// What lies under a middle press, read before the route: a stock panel (its tag), a server NUI window, a CX window.
struct MidUnder {
    gui: isize,
    nui: bool,
    cx: bool,
}

impl MidUnder {
    fn at(x: i32, y: i32) -> Self {
        Self { gui: vanilla_gui_at(GUI_PRESS_MASK), nui: nui_hovered(), cx: ui_hit_test(x, y) }
    }

    fn describe(&self) -> alloc::string::String {
        let mut d = alloc::string::String::new();
        if self.cx {
            d.push_str("a CX window");
        }
        if self.nui {
            if !d.is_empty() {
                d.push_str(" + ");
            }
            d.push_str("a NUI window");
        }
        if self.gui != 0 {
            if !d.is_empty() {
                d.push_str(" + ");
            }
            d.push_str("the game's ");
            for c in gui_tag_u32(self.gui).to_be_bytes() {
                d.push(if c.is_ascii_graphic() { c as char } else { '?' });
            }
            d.push_str(" window");
        }
        if d.is_empty() {
            d.push_str("the world");
        }
        d
    }
}

/// A middle press or release in `ev`: (down, x, y).
fn middle_edge(ev: isize) -> Option<(bool, i32, i32)> {
    if ev == 0 {
        return None;
    }
    let raw = SdlRawEvent::new(ev);
    let ty = unsafe { raw.ev_type() };
    if (ty != SDL_MOUSEBUTTONDOWN && ty != SDL_MOUSEBUTTONUP) || unsafe { raw.button() } != SDL_BUTTON_MIDDLE {
        return None;
    }
    Some((ty == SDL_MOUSEBUTTONDOWN, unsafe { raw.mouse_x() }, unsafe { raw.mouse_y() }))
}

fn log_mid_down(x: i32, y: i32, under: &MidUnder) {
    let now = clock::monotonic_ms();
    let yaw = engine_yaw();
    let (verdict, why, last_up) = {
        let mut s = STATE.lock();
        s.mid_down_ms = now.max(1);
        s.mid_down_yaw = yaw;
        (s.mid_verdict, s.mid_why, s.mid_up_ms)
    };
    let mut line = format!("[midpress] down at ({x},{y}) over {}: {verdict}", under.describe());
    if !why.is_empty() {
        line.push_str(&format!(" ({why})"));
    }
    if last_up != 0 && now.saturating_sub(last_up) < MID_REPRESS_MS {
        line.push_str(&format!("; {} ms after the last release", now.saturating_sub(last_up)));
    }
    crate::runtime::log::global_info(&line);
}

fn log_mid_up() {
    let now = clock::monotonic_ms();
    let yaw = engine_yaw();
    let (down_ms, yaw0) = {
        let mut s = STATE.lock();
        let d = s.mid_down_ms;
        s.mid_down_ms = 0;
        s.mid_up_ms = now.max(1);
        (d, s.mid_down_yaw)
    };
    if down_ms == 0 {
        crate::runtime::log::global_info("[midpress] up, with no press seen before it");
        return;
    }
    crate::runtime::log::global_info(&format!(
        "[midpress] up after {} ms: yaw {yaw0:.1} -> {yaw:.1} ({:+.1} deg)",
        now.saturating_sub(down_ms),
        yaw - yaw0
    ));
}

/// What ends a look mid-drag, or `None`: the free camera, or a gate that takes the camera from the player. A
/// clear-view search (which flickers near walls) or a server clamp does not: the turn is left to the engine's own
/// limits, as the stock orbit does.
fn drag_ender() -> Option<&'static str> {
    if free_cam::active() {
        return Some("the free camera");
    }
    let g = gate();
    if live() && turn_blocks_mouse_look(g) { Some(gate_name(g)) } else { None }
}

fn release_drag() {
    let (was_looking, ox, oy) = {
        let mut s = STATE.lock();
        let wl = s.state == DragState::Looking;
        let x = s.origin_x;
        let y = s.origin_y;
        s.state = DragState::Idle;
        (wl, x, y)
    };
    if was_looking {
        if let Some((dx, dy)) = pointer_capture::drain_raw() {
            apply_delta(dx, dy);
        }
        pointer_capture::end_at(ox, oy);
    }
}

fn set_action(on: bool) {
    if on {
        let drag_idle = STATE.lock().state == DragState::Idle;
        if !drag_idle {
            release_drag();
        }
        let (vw, vh) = viewport_size();
        let cx = vw / 2;
        let cy = vh / 2;
        {
            let mut s = STATE.lock();
            s.cx = cx;
            s.cy = cy;
            s.actions += 1;
        }
        pointer_capture::begin(cx, cy, true);
    } else {
        if let Some((dx, dy)) = pointer_capture::drain_raw() {
            apply_delta(dx, dy);
        }
        let (cx, cy) = centre();
        pointer_capture::end_at(cx, cy);
    }
    ACTION_HELD.store(on, Ordering::Release);
    CROSSHAIR_VISIBLE.store(on, Ordering::Release);
}

pub fn sync_action() {
    let m = mode();
    if action_held() && (!mode_mouse_look(m) || !action_wanted()) {
        reset_cursor_keys();
        set_action(false);
    }
    sync_hud_cursor();
}

pub fn action_changed() {
    reset_cursor_keys();
    let m = mode();
    if !mode_action(m) && action_held() {
        set_action(false);
    }
    sync_hud_cursor();
}

pub fn master_changed() {
    let m = mode();
    if !mode_mouse_look(m) {
        release_drag();
        if action_held() {
            reset_cursor_keys();
            set_action(false);
        }
    }
    sync_hud_cursor();
}

fn apply_delta(dx: i32, dy: i32) {
    let mod_ptr = module();
    if mod_ptr == 0 {
        return;
    }
    let m = mode();
    let (vw, _) = viewport_size();
    let k = mode_sens(m) / (vw.max(1) as f32);
    let inv = if mode_invert(m) { -1.0 } else { 1.0 };
    let mv = CNWCModule::new(mod_ptr);
    unsafe {
        mv.turn_camera((dx as f32) * TURN_PER_PX * k, 1);
        mv.tilt_camera((dy as f32) * TILT_PER_PX * k * inv, 1);
    }
}

fn turn(ev: isize) {
    let Some((dx, dy)) = pointer_capture::delta(ev) else {
        return;
    };
    apply_delta(dx, dy);
}

/// Drain any queued Linux XInput2 `XI_RawMotion` deltas before the camera solves the frame, so
/// turning continues smoothly even when the confined X11 cursor is clamped against a window edge.
pub fn pump_raw() {
    if !action_held() && STATE.lock().state != DragState::Looking {
        return;
    }
    if let Some((dx, dy)) = pointer_capture::drain_raw() {
        apply_delta(dx, dy);
    }
}

#[inline]
unsafe fn forward_win(ev: isize) -> i32 {
    if let Some(next) = unsafe { read_slot::<fns::WinMessageHandlerFn>(&NEXT_WIN_MSG) } {
        unsafe { next(ev) }
    } else {
        0
    }
}

#[inline]
fn aim_assist_point_internal() -> Option<(i32, i32)> {
    let p = ASSIST_POINT.load(Ordering::Acquire);
    if p == NO_POINT {
        None
    } else {
        Some(((p >> 32) as i32, p as i32))
    }
}

pub fn aim_assist_point() -> Option<(i32, i32)> {
    aim_assist_point_internal()
}

fn on_action_event(ev: isize) -> i32 {
    let (cx, cy) = centre();
    let (ax, ay) = aim_assist_point_internal().unwrap_or((cx, cy));
    let raw = SdlRawEvent::new(ev);
    match unsafe { raw.ev_type() } {
        SDL_MOUSEMOTION => {
            turn(ev);
            unsafe {
                raw.set_x(ax);
                raw.set_y(ay);
                raw.set_xrel(0);
                raw.set_yrel(0);
            }
        }
        SDL_MOUSEBUTTONDOWN | SDL_MOUSEBUTTONUP => unsafe {
            raw.set_x(ax);
            raw.set_y(ay);
        },
        SDL_WINDOWEVENT => {
            if unsafe { raw.window_kind() } == SDL_WINDOW_FOCUS_LOST {
                reset_cursor_keys();
                set_action(false);
            }
        }
        _ => {}
    }
    unsafe { forward_win(ev) }
}

/// The window-message layer: [`route_win_message`] routes the event; a middle press or release also leaves a
/// `[midpress]` line, with what lay under the press, read before the route.
pub unsafe extern "C" fn on_win_message(ev: isize) -> i32 {
    let edge = middle_edge(ev);
    let under = match edge {
        Some((true, x, y)) => {
            let u = MidUnder::at(x, y);
            note_mid(MID_GAME, "");
            Some(u)
        }
        _ => None,
    };
    let r = unsafe { route_win_message(ev) };
    match (edge, under) {
        (Some((true, x, y)), Some(u)) => log_mid_down(x, y, &u),
        (Some((false, _, _)), _) => log_mid_up(),
        _ => {}
    }
    r
}

unsafe fn route_win_message(ev: isize) -> i32 {
    if ev == 0 {
        return unsafe { forward_win(ev) };
    }
    let raw_pre = SdlRawEvent::new(ev);
    let lost_focus = unsafe { raw_pre.ev_type() } == SDL_WINDOWEVENT
        && unsafe { raw_pre.window_kind() } == SDL_WINDOW_FOCUS_LOST;
    if lost_focus {
        pointer_capture::set_hud_hidden(false);
    } else {
        sync_hud_cursor();
    }
    // The release of a middle press kept from the engine is kept too: the engine never had its press.
    let ty_pre = unsafe { raw_pre.ev_type() };
    let mid_edge = (ty_pre == SDL_MOUSEBUTTONDOWN || ty_pre == SDL_MOUSEBUTTONUP)
        && unsafe { raw_pre.button() } == SDL_BUTTON_MIDDLE;
    let mid_down = mid_edge && ty_pre == SDL_MOUSEBUTTONDOWN;
    if mid_edge {
        let (swallow, end_look) = {
            let mut s = STATE.lock();
            let swallow = s.swallow_middle_up;
            s.swallow_middle_up = false;
            (swallow, s.state == DragState::Looking && s.button == SDL_BUTTON_MIDDLE)
        };
        if swallow && ty_pre == SDL_MOUSEBUTTONUP {
            if end_look {
                release_drag();
            }
            return 0;
        }
    }
    if crate::services::nui::window_keys::claims(raw_pre) {
        if mid_down {
            note_mid(MID_KEY, "");
        }
        return unsafe { forward_win(ev) };
    }
    let m = mode();
    if !mode_mouse_look(m) {
        if mid_down {
            note_mid(MID_MLOOK_OFF, "");
        }
        if STATE.lock().state != DragState::Idle {
            release_drag();
        }
        if action_held() {
            reset_cursor_keys();
            set_action(false);
        }
        return unsafe { forward_win(ev) };
    }
    let took = !crate::services::hotkeys::input::claims(raw_pre) && feed_cursor_event(ev, action_gate_open(), m);
    let want = action_wanted();
    if want != action_held() {
        set_action(want);
    }
    if took {
        return 0;
    }
    if action_held() {
        if mid_down {
            note_mid(MID_ACTION, "");
        }
        return on_action_event(ev);
    }
    let raw = SdlRawEvent::new(ev);
    let ty = unsafe { raw.ev_type() };
    let (cur_state, cur_btn, ox, oy) = {
        let s = STATE.lock();
        (s.state, s.button, s.origin_x, s.origin_y)
    };
    if cur_state == DragState::Looking
        && (ty == SDL_MOUSEBUTTONDOWN || ty == SDL_MOUSEBUTTONUP)
        && unsafe { raw.button() } != cur_btn
    {
        if mid_down {
            note_mid(MID_BUSY, "");
        }
        unsafe {
            raw.set_x(ox);
            raw.set_y(oy);
        }
        return unsafe { forward_win(ev) };
    }

    match ty {
        SDL_MOUSEBUTTONDOWN => {
            let b = unsafe { raw.button() };
            let right_on = mode_right_drag(m);
            if mid_down && cur_state != DragState::Idle {
                note_mid(MID_BUSY, "");
            }
            if cur_state == DragState::Idle
                && (b == SDL_BUTTON_MIDDLE || (b == SDL_BUTTON_RIGHT && right_on))
            {
                let mx = unsafe { raw.mouse_x() };
                let my = unsafe { raw.mouse_y() };
                let clear = !engine_gui_wants_press() && !ui_hit_test(mx, my);
                // #486: a middle press over a window with no use for the middle button (the inventory, a container,
                // the chat frame) still turns the camera where CX keeps the press; the window never sees it.
                let over = !clear && b == SDL_BUTTON_MIDDLE && middle_turns_over_window(m);
                if mid_down && !clear && !over {
                    note_mid(MID_WINDOW, "");
                }
                if clear || over {
                    {
                        let mut s = STATE.lock();
                        s.origin_x = mx;
                        s.origin_y = my;
                        s.button = b;
                        if b == SDL_BUTTON_MIDDLE {
                            s.state = DragState::Looking;
                            s.looks += 1;
                        } else {
                            let src = core::ptr::with_exposed_provenance::<u8>(ev as usize);
                            unsafe {
                                core::ptr::copy_nonoverlapping(src, s.held_ev.as_mut_ptr(), SDL_EVENT_SIZE);
                            }
                            s.state = DragState::Pending;
                            return 0;
                        }
                    }
                    pointer_capture::begin(mx, my, false);
                    // The engine's own orbit button: it keeps the press and we keep the cursor, except in top-down
                    // (P24, issue 435), where CX keeps the press and the pump's focus and chords still run.
                    match engine_keeps_middle(m) {
                        Some(why) => {
                            if why.is_empty() {
                                note_mid(MID_LOOK_ENGINE, "");
                            } else {
                                crate::runtime::log::global_info(&format!(
                                    "[mouselook] a top-down middle press went to the game: {why}"
                                ));
                                note_mid(MID_ENGINE_ORBIT, why);
                            }
                        }
                        None => {
                            note_mid(if over { MID_LOOK_OVER } else { MID_LOOK }, "");
                            STATE.lock().swallow_middle_up = true;
                            let _ = crate::services::ui::ui_input::kept_press(b, mx, my, crate::platform::sdl::raw_mods());
                            return 0;
                        }
                    }
                    return unsafe { forward_win(ev) };
                }
            }
        }
        SDL_MOUSEMOTION => {
            if cur_state == DragState::Pending {
                let mx = unsafe { raw.mouse_x() };
                let my = unsafe { raw.mouse_y() };
                let dx = mx - ox;
                let dy = my - oy;
                let thr = mode_threshold(m);
                if dx * dx + dy * dy > thr * thr {
                    {
                        let mut s = STATE.lock();
                        s.state = DragState::Looking;
                        s.looks += 1;
                    }
                    pointer_capture::begin(mx, my, false);
                    return 0;
                }
            } else if cur_state == DragState::Looking {
                if let Some(why) = drag_ender() {
                    crate::runtime::log::global_info(&format!("[mouselook] a look ended mid-drag: {why}"));
                    release_drag();
                    return 0;
                }
                turn(ev);
                return 0;
            }
        }
        SDL_MOUSEBUTTONUP => {
            if cur_state != DragState::Idle && unsafe { raw.button() } == cur_btn {
                if cur_btn == SDL_BUTTON_MIDDLE {
                    release_drag();
                    unsafe {
                        raw.set_x(ox);
                        raw.set_y(oy);
                    }
                    return unsafe { forward_win(ev) };
                }
                if cur_state == DragState::Pending {
                    let mut held_copy = [0u8; SDL_EVENT_SIZE];
                    {
                        let mut s = STATE.lock();
                        s.state = DragState::Idle;
                        s.clicks += 1;
                        held_copy.copy_from_slice(&s.held_ev);
                    }
                    let _ = unsafe { forward_win(held_copy.as_mut_ptr() as isize) };
                    return unsafe { forward_win(ev) };
                }
                release_drag();
                return 0;
            }
        }
        SDL_WINDOWEVENT => {
            if unsafe { raw.window_kind() } == SDL_WINDOW_FOCUS_LOST && cur_state != DragState::Idle {
                release_drag();
            }
        }
        _ => {}
    }
    unsafe { forward_win(ev) }
}

pub unsafe extern "C" fn on_walk_player_to_point(
    app_internal: isize,
    x: f32,
    y: f32,
    z: f32,
    flags: i32,
    obj: u32,
    extra: i32,
) -> i32 {
    if action_held() {
        STATE.lock().walks_refused += 1;
        return 0;
    }
    if let Some(orig) = unsafe { read_trampoline::<fns::WalkPlayerToPointFn>(&WALK_ORIG) } {
        unsafe { orig(app_internal, x, y, z, flags, obj, extra) }
    } else {
        0
    }
}

pub fn walk_past_action_camera(
    app_ptr: isize,
    x: f32,
    y: f32,
    z: f32,
    flags: i32,
    obj: u32,
    extra: i32,
) -> i32 {
    if app_ptr == 0 {
        return 0;
    }
    let intern = unsafe { CClientExoApp::new(app_ptr).internal() };
    if intern.is_null() {
        return 0;
    }
    if let Some(orig) = unsafe { read_trampoline::<fns::WalkPlayerToPointFn>(&WALK_ORIG) } {
        unsafe { orig(intern.ptr, x, y, z, flags, obj, extra) }
    } else {
        unsafe { intern.walk_player_to_point(x, y, z, flags, obj, extra) }.unwrap_or(0)
    }
}

fn hide_player(verdict: i32, obj: *mut isize) -> i32 {
    if !action_held() || verdict == 0 || obj.is_null() {
        return verdict;
    }
    let hit = unsafe { *obj };
    if hit == 0 || hit != player_creature() {
        return verdict;
    }
    unsafe { *obj = 0 };
    STATE.lock().self_hidden += 1;
    0
}

unsafe extern "C" fn on_pick_hostile(
    app_ptr: isize,
    obj: *mut isize,
    point: isize,
    p3: *mut i32,
    p4: i32,
) -> i32 {
    let mut v = 0i32;
    if unsafe { override_pick(obj, point, &mut v) } {
        return v;
    }
    let r = if let Some(orig) =
        unsafe { read_slot::<fns::FeedbackHitCheckHostileFn>(&PICK_HOSTILE_ORIG) }
    {
        unsafe { orig(app_ptr, obj, point, p3, p4) }
    } else {
        0
    };
    hide_player(r, obj)
}

unsafe extern "C" fn on_pick_non_hostile(
    app_ptr: isize,
    obj: *mut isize,
    point: isize,
    p3: *mut i32,
    p4: i32,
) -> i32 {
    let mut v = 0i32;
    if unsafe { override_pick(obj, point, &mut v) } {
        return v;
    }
    let r = if let Some(orig) =
        unsafe { read_slot::<fns::FeedbackHitCheckNonHostileFn>(&PICK_NON_HOSTILE_ORIG) }
    {
        unsafe { orig(app_ptr, obj, point, p3, p4) }
    } else {
        0
    };
    hide_player(r, obj)
}

// ---- AimAssist + TargetFire + ActionFeedback ------------------------------------------------

#[inline]
pub fn cursor_id() -> i32 {
    if !CURSOR_READY.load(Ordering::Acquire) {
        return 0;
    }
    let a = app();
    if a == 0 {
        return 0;
    }
    let intern = unsafe { CClientExoApp::new(a).internal() };
    if intern.is_null() {
        return 0;
    }
    let mgr = unsafe { intern.cursor_manager() };
    if mgr.is_null() {
        0
    } else {
        unsafe { mgr.current_cursor() }
    }
}

#[inline]
unsafe fn allowed_pairs<'a>(self_ptr: isize) -> &'a [i32] {
    if self_ptr == 0 {
        return &[];
    }
    let at = CActionTarget::new(self_ptr);
    let n = unsafe { at.allowed_count() };
    let a = unsafe { at.allowed() as *const i32 };
    if a.is_null() || n <= 0 {
        return &[];
    }
    unsafe { core::slice::from_raw_parts(a, (n as usize) * 2) }
}

#[inline]
fn pairs_take_object(pairs: &[i32]) -> bool {
    pairs.chunks_exact(2).any(|p| p[0] != GROUND_TARGET_TYPE)
}

#[inline]
fn pairs_allow_ground(pairs: &[i32]) -> bool {
    pairs.chunks_exact(2).any(|p| p[0] == GROUND_TARGET_TYPE)
}

#[inline]
fn pairs_accept_type(pairs: &[i32], obj_type: i32) -> bool {
    pairs.chunks_exact(2).any(|p| p[0] == obj_type)
}

#[inline]
fn pairs_have_magic_cursor(pairs: &[i32]) -> bool {
    pairs.chunks_exact(2).any(|p| p[1] == CURSOR_MAGIC)
}

/// Identifies `CGuiItemActionTarget::InitializeActionTargetHealersKit` by its unique allowed-pair
/// signature: both `(GROUND_TARGET_TYPE, CURSOR_HEAL)` and `(TYPE_CREATURE, CURSOR_HEAL)`.
/// DM Heal only registers `(TYPE_CREATURE, CURSOR_HEAL)` and is excluded.
#[inline]
fn pairs_are_healers_kit(pairs: &[i32]) -> bool {
    let mut has_ground_heal = false;
    let mut has_creature_heal = false;
    for p in pairs.chunks_exact(2) {
        if p[1] == CURSOR_HEAL {
            if p[0] == GROUND_TARGET_TYPE {
                has_ground_heal = true;
            } else if p[0] == TYPE_CREATURE as i32 {
                has_creature_heal = true;
            }
        }
    }
    has_ground_heal && has_creature_heal
}

#[inline]
pub fn takes_an_object(self_ptr: isize) -> bool {
    pairs_take_object(unsafe { allowed_pairs(self_ptr) })
}

#[inline]
pub fn allows_ground(self_ptr: isize) -> bool {
    pairs_allow_ground(unsafe { allowed_pairs(self_ptr) })
}

#[inline]
fn accepts_target_type(self_ptr: isize, obj_type: i32) -> bool {
    pairs_accept_type(unsafe { allowed_pairs(self_ptr) }, obj_type)
}

#[inline]
fn has_magic_cursor(self_ptr: isize) -> bool {
    pairs_have_magic_cursor(unsafe { allowed_pairs(self_ptr) })
}

#[inline]
fn is_healers_kit(self_ptr: isize) -> bool {
    pairs_are_healers_kit(unsafe { allowed_pairs(self_ptr) })
}

fn lookup_spell_meta(spell_id: i32) -> Option<(u16, bool)> {
    if !SPELL_META_READY.load(Ordering::Acquire) || spell_id < 0 {
        return None;
    }
    let rules_sym = crate::engine::symbols::resolve_sym(SymId::Rules);
    if rules_sym <= 0 {
        return None;
    }
    let rules = unsafe {
        core::ptr::read_unaligned(core::ptr::with_exposed_provenance::<isize>(rules_sym as usize))
    };
    if rules == 0 {
        return None;
    }
    let array = unsafe { CNWRules::new(rules).spell_array() };
    if array.is_null() {
        return None;
    }
    let count = unsafe { array.count() };
    if spell_id >= count {
        return None;
    }
    let spells = unsafe { array.spells() };
    if spells.is_null() {
        return None;
    }
    let spell = spells.at(spell_id as isize);
    let target_type = unsafe { spell.target_type() };
    let hostile = unsafe { spell.hostile_setting() != 0 };
    Some((target_type, hostile))
}

fn has_valid_hovered_target(
    self_ptr: isize,
    spell_meta: Option<(u16, bool)>,
    healers_kit: bool,
) -> bool {
    let hovered = hovered_oid();
    if hovered == 0 || hovered == OBJECT_INVALID {
        return false;
    }
    let a = app();
    if a == 0 {
        return false;
    }
    let Some(go) = (unsafe { CClientExoApp::new(a).get_game_object(hovered) }) else {
        return false;
    };
    if go.is_null() {
        return false;
    }
    let obj = unsafe { go.as_nwc_object() };
    if obj.is_null() {
        return false;
    }
    let obj_type = unsafe { obj.r#type() };
    if healers_kit {
        return obj_type == TYPE_CREATURE;
    }
    if !accepts_target_type(self_ptr, obj_type as i32) {
        return false;
    }
    if obj_type == TYPE_CREATURE {
        if let Some((target_type, _)) = spell_meta {
            if (target_type & TARGET_BIT_CREATURE) == 0 {
                return false;
            }
        }
    }
    true
}

#[inline]
fn hovered_oid() -> u32 {
    let cre = player_creature();
    if cre == 0 {
        OBJECT_INVALID
    } else {
        unsafe { CNWCCreature::new(cre).hovered_oid() }
    }
}

#[inline]
pub fn aim_assist_resolve(self_ptr: isize) {
    STATE.lock().fires += 1;
    if let Some(lmouse) = fns::action_target_l_mouse_down() {
        unsafe { lmouse(self_ptr) };
    }
}

/// Resolves a cursor-targeted mode (e.g. TabTarget preview release): fires at the cursor, or
/// falls back to self in Action Camera when no valid target is hovered on a self-castable heal/buff.
pub fn resolve_cursor_or_self(self_ptr: isize) {
    if action_held()
        && self_ptr != 0
        && ACTIVE_SELF_CAST_MODE.load(Ordering::Acquire) == self_ptr
    {
        let healers_kit = is_healers_kit(self_ptr);
        if !has_valid_hovered_target(self_ptr, None, healers_kit) {
            let player = player_creature();
            if player != 0 && target_fire_ready() {
                ACTIVE_SELF_CAST_MODE.store(0, Ordering::Release);
                let _ = target_fire(self_ptr, player);
                return;
            }
        }
    }
    aim_assist_resolve(self_ptr);
}

#[inline]
fn clear_assist() {
    ASSIST_TARGET.store(0, Ordering::Release);
    ASSIST_POINT.store(NO_POINT, Ordering::Release);
}

unsafe extern "C" fn on_aim_assist_tick(_ctx: usize) {
    let m = mode();
    let px = mode_assist_px(m);
    if !ASSIST_READY.load(Ordering::Acquire) || !action_held() || !mode_assist(m) || px <= 0 {
        clear_assist();
        return;
    }
    let mod_ptr = module();
    let app_ptr = app();
    if mod_ptr == 0 || app_ptr == 0 {
        clear_assist();
        return;
    }
    let mv = CNWCModule::new(mod_ptr);
    let cam_ptr = unsafe { mv.camera().ptr };
    let area = unsafe { mv.current_area() };
    let intern = unsafe { CClientExoApp::new(app_ptr).internal() };
    if cam_ptr == 0 || area.is_null() || intern.is_null() {
        clear_assist();
        return;
    }
    let (cx, cy) = centre();
    let Some((proj, _, _)) = read_camera_projector(cam_ptr) else {
        clear_assist();
        return;
    };
    let n = unsafe { CNWCArea::new(area.ptr).object_count() };
    let ids = unsafe { CNWCArea::new(area.ptr).object_ids() as *const u32 };
    if n <= 0 || ids.is_null() {
        clear_assist();
        return;
    }
    let player_id = unsafe { intern.player_creature_id() };
    let radius2 = (px as f32) * (px as f32);
    let mut best = f32::MAX;
    let mut best_point = NO_POINT;
    let mut best_id = 0u32;
    let app_view = CClientExoApp::new(app_ptr);

    for i in 0..(n as usize) {
        let id = unsafe { *ids.add(i) };
        if id == player_id || id == OBJECT_INVALID {
            continue;
        }
        let Some(go) = (unsafe { app_view.get_game_object(id) }) else {
            continue;
        };
        if go.is_null() {
            continue;
        }
        let obj = unsafe { go.as_nwc_object() };
        if obj.is_null() || unsafe { obj.visible() == 0 } {
            continue;
        }
        let ty = unsafe { obj.r#type() };
        let lift = match ty {
            TYPE_CREATURE => CREATURE_LIFT,
            TYPE_PLACEABLE => PLACEABLE_LIFT,
            TYPE_DOOR => DOOR_LIFT,
            _ => continue,
        };
        let hil = if ty != TYPE_PLACEABLE {
            obj
        } else {
            unsafe { CGameObject_placeable(obj.ptr) }
        };
        if hil.is_null() || unsafe { hil.highlightable() == 0 } {
            continue;
        }
        let w = unsafe { obj.position() };
        let Some(([sx, sy], ez)) = proj.screen([w.x, w.y, w.z + lift]) else {
            continue;
        };
        let dx = sx - cx as f32;
        let dy = sy - cy as f32;
        let d2 = dx * dx + dy * dy;
        if d2 >= radius2 {
            continue;
        }
        let score = sqrt_f32(d2) + ez * ASSIST_DEPTH_PX_PER_M;
        if score >= best {
            continue;
        }
        best = score;
        best_id = id;
        best_point = (((sx as i32) as i64) << 32) | ((sy as i32 as u32) as i64);
    }

    ASSIST_TARGET.store(best_id, Ordering::Release);
    ASSIST_POINT.store(best_point, Ordering::Release);
    let mut s = STATE.lock();
    s.scanned = n;
    if best_id != 0 {
        s.hits += 1;
    }
}

#[allow(non_snake_case)]
#[inline]
unsafe fn CGameObject_placeable(obj_ptr: isize) -> CNWCObject {
    unsafe { crate::engine::engine_gen::views::CGameObject::new(obj_ptr).as_nwc_placeable() }
}

unsafe extern "C" fn on_update_spell_targeting_static_data(
    width: f32,
    height: f32,
    flags: i32,
    spell_id: i32,
    feat_id: i32,
) {
    PENDING_SPELL_ID.store(spell_id, Ordering::Release);
    if let Some(orig) =
        unsafe { read_trampoline::<fns::UpdateSpellTargetingStaticDataFn>(&SPELL_TARGET_ORIG) }
    {
        unsafe { orig(width, height, flags, spell_id, feat_id) };
    }
}

unsafe extern "C" fn on_activate_target_mode(self_ptr: isize) {
    if let Some(orig) = unsafe { read_trampoline::<fns::ActivateTargetModeFn>(&ACTIVATE_ORIG) } {
        unsafe { orig(self_ptr) };
    }
    let pending_spell = PENDING_SPELL_ID.swap(-1, Ordering::AcqRel);
    if !ASSIST_READY.load(Ordering::Acquire) || self_ptr == 0 {
        ACTIVE_SELF_CAST_MODE.store(0, Ordering::Release);
        return;
    }
    let spell_meta = if pending_spell >= 0 && has_magic_cursor(self_ptr) {
        lookup_spell_meta(pending_spell)
    } else {
        None
    };
    let healers_kit = is_healers_kit(self_ptr);
    let takes_obj = takes_an_object(self_ptr);
    let allows_gnd = allows_ground(self_ptr);
    let (has_spell, spell_tt, spell_hostile) = match spell_meta {
        Some((tt, h)) => (true, tt, h),
        None => (false, 0, false),
    };
    let self_eligible = decide_action_target_activate(
        takes_obj,
        allows_gnd,
        false,
        has_spell,
        spell_tt,
        spell_hostile,
        healers_kit,
        true,
    ) == ACTION_TARGET_FIRE_SELF;
    ACTIVE_SELF_CAST_MODE.store(if self_eligible { self_ptr } else { 0 }, Ordering::Release);
    if tab_target::on_activate(self_ptr) {
        return;
    }
    let m = mode();
    if !mode_auto_target(m) || !action_held() {
        return;
    }
    let valid_hover = has_valid_hovered_target(self_ptr, spell_meta, healers_kit);
    let player = player_creature();
    match decide_action_target_activate(
        takes_obj,
        allows_gnd,
        valid_hover,
        has_spell,
        spell_tt,
        spell_hostile,
        healers_kit,
        player != 0 && target_fire_ready(),
    ) {
        ACTION_TARGET_FIRE_HOVERED => aim_assist_resolve(self_ptr),
        ACTION_TARGET_FIRE_SELF => {
            ACTIVE_SELF_CAST_MODE.store(0, Ordering::Release);
            let _ = target_fire(self_ptr, player);
        }
        _ => {}
    }
}

#[inline]
fn covered_pick(out_obj: &mut isize) -> bool {
    *out_obj = 0;
    if !GRADING.load(Ordering::Acquire) {
        return false;
    }
    let Some(cb) = (unsafe { read_trampoline::<CoverPickCb>(&COVER_CB) }) else {
        return false;
    };
    unsafe { cb(out_obj as *mut isize) != 0 }
}

pub unsafe fn override_pick(obj: *mut isize, point: isize, out_verdict: &mut i32) -> bool {
    *out_verdict = 0;
    let at = TARGET_FIRE_AT.load(Ordering::Acquire);
    let mut covered_obj = 0isize;
    if at == 0 && covered_pick(&mut covered_obj) {
        if !obj.is_null() {
            unsafe { *obj = covered_obj };
        }
        *out_verdict = if covered_obj != 0 { PICK_OBJECT } else { 0 };
        return true;
    }
    if at == 0 {
        return false;
    }
    if !obj.is_null() {
        unsafe { *obj = at };
    }
    if point != 0 {
        let w = unsafe { CNWCObject::new(at).position() };
        let p = point as *mut f32;
        unsafe {
            *p = w.x;
            *p.add(1) = w.y;
            *p.add(2) = w.z;
        }
    }
    *out_verdict = PICK_OBJECT;
    true
}

pub fn target_fire(mode_ptr: isize, obj_ptr: isize) -> bool {
    if !target_fire_ready() || mode_ptr == 0 || obj_ptr == 0 {
        return false;
    }
    TARGET_FIRE_AT.store(obj_ptr, Ordering::Release);
    aim_assist_resolve(mode_ptr);
    TARGET_FIRE_AT.store(0, Ordering::Release);
    true
}

unsafe extern "C" fn on_gui_hit_check(
    self_ptr: isize,
    x: i32,
    y: i32,
    fresh: i32,
    mask: i32,
) -> isize {
    let mut dummy = 0isize;
    if TARGET_FIRE_AT.load(Ordering::Acquire) != 0 || covered_pick(&mut dummy) {
        return 0;
    }
    if let Some(next) = unsafe { read_slot::<fns::GuiObjectHitCheckFn>(&GUI_HIT_NEXT) } {
        unsafe { next(self_ptr, x, y, fresh, mask) }
    } else {
        0
    }
}

unsafe extern "C" fn on_action_target_update(self_ptr: isize, dt: f32) -> i32 {
    GRADING.store(true, Ordering::Release);
    let r = if let Some(orig) =
        unsafe { read_trampoline::<fns::ActionTargetUpdateFn>(&ACTION_UPDATE_ORIG) }
    {
        unsafe { orig(self_ptr, dt) }
    } else {
        0
    };
    GRADING.store(false, Ordering::Release);
    r
}

fn latch_feedback(minor: u8, buf: *const u8, len: u32) {
    if minor == MINOR_CANCEL_ACTION {
        let mut s = STATE.lock();
        s.fb_at_ms = 0;
        s.fb_kind = 0;
        s.fb_target = 0;
        return;
    }
    if len < HEADER_BYTES {
        return;
    }
    let bytes = u32::from_le_bytes(unsafe {
        [*buf.add(3), *buf.add(4), *buf.add(5), *buf.add(6)]
    });
    if bytes < HEADER_BYTES || bytes > len {
        return;
    }
    let cast_flags = if (bytes as usize) > cx_core::camera::solve::CAST_SPELL_FLAGS_OFF {
        unsafe { *buf.add(cx_core::camera::solve::CAST_SPELL_FLAGS_OFF) }
    } else {
        0
    };
    let off = feedback_target_offset(minor, bytes, cast_flags);
    if off < 0 {
        return;
    }
    let oid = if off > 0 && (off as u32) + 4 <= bytes {
        let o = off as usize;
        u32::from_le_bytes(unsafe {
            [*buf.add(o), *buf.add(o + 1), *buf.add(o + 2), *buf.add(o + 3)]
        })
    } else {
        OBJECT_INVALID
    };
    let now = clock::monotonic_ms() as i64;
    let mut s = STATE.lock();
    s.fb_target = if oid == OBJECT_INVALID { 0 } else { oid };
    s.fb_kind = minor;
    s.fb_at_ms = now;
    s.fb_sent += 1;
}

unsafe extern "C" fn on_send_player_msg(
    self_ptr: isize,
    major: u8,
    minor: u8,
    buf: *mut u8,
    len: u32,
) -> i32 {
    if !buf.is_null() && is_feedback_major(major) {
        latch_feedback(minor, buf, len);
    }
    if let Some(next) = unsafe { read_slot::<fns::SendPlayerToServerMessageFn>(&SEND_MSG_NEXT) } {
        unsafe { next(self_ptr, major, minor, buf, len) }
    } else {
        0
    }
}

pub fn sample_feedback() -> ActionFeedbackSample {
    let ready = FEEDBACK_READY.load(Ordering::Acquire);
    let enabled = mode_feedback(mode());
    if !ready || !enabled {
        return ActionFeedbackSample {
            ready: u8::from(ready),
            enabled: u8::from(enabled),
            ..Default::default()
        };
    }
    let gui = game_gate::in_game_gui() as isize;
    let queued = if gui == 0 {
        0
    } else {
        let panel = unsafe { CGuiInGame::new(gui).action_queue_panel() };
        if panel.is_null() {
            0
        } else {
            let has_cur = unsafe { panel.current() != 0 };
            let n = unsafe { panel.queued_count() };
            feedback_pending_count(true, has_cur, n)
        }
    };
    let cre = player_creature();
    let attacking = cre != 0 && unsafe { CNWCCreature::new(cre).ai_state() == AI_STATE_ATTACKING };
    let ai_target = if attacking {
        unsafe { CNWCCreature::new(cre).ai_target() }
    } else {
        0
    };
    let now = clock::monotonic_ms() as i64;
    let at_ms = {
        let mut s = STATE.lock();
        s.fb_queued = queued;
        s.fb_attacking = attacking;
        s.fb_ai_target = ai_target;
        s.fb_at_ms
    };
    ActionFeedbackSample {
        ready: 1,
        enabled: 1,
        attacking: u8::from(attacking),
        queued,
        ai_target,
        at_ms,
        now_ms: now,
    }
}

pub fn report_stats() -> MouseLookReportStats {
    let m = mode();
    let now = clock::monotonic_ms() as i64;
    let s = STATE.lock();
    MouseLookReportStats {
        drag_state: s.state as u8,
        action: u8::from(action_held()),
        crosshair_visible: u8::from(crosshair_visible()),
        action_allowed: u8::from(mode_action_allowed(m)),
        mouselook_on: u8::from(mode_mouse_look(m)),
        right_drag: u8::from(mode_right_drag(m)),
        invert: u8::from(mode_invert(m)),
        assist_ready: u8::from(aim_assist_ready()),
        assist_on: u8::from(mode_assist(m)),
        auto_target: u8::from(mode_auto_target(m)),
        feedback_ready: u8::from(FEEDBACK_READY.load(Ordering::Acquire)),
        feedback_on: u8::from(mode_feedback(m)),
        fb_attacking: u8::from(s.fb_attacking),
        sens: mode_sens(m),
        threshold: mode_threshold(m),
        assist_px: mode_assist_px(m),
        looks: s.looks,
        clicks: s.clicks,
        actions: s.actions,
        walks_refused: s.walks_refused,
        self_hidden: s.self_hidden,
        hits: s.hits,
        scanned: s.scanned,
        fires: s.fires,
        fb_sent: s.fb_sent,
        fb_kind: s.fb_kind,
        fb_target: s.fb_target,
        fb_age_ms: if s.fb_at_ms == 0 { -1 } else { now.saturating_sub(s.fb_at_ms) },
        fb_queued: s.fb_queued,
        fb_ai_target: s.fb_ai_target,
    }
}

pub fn init(ctx: &mut HostContext<'_>) -> bool {
    // Chain SDL_ShowCursor and CGuiMan::RefreshMouseModel even if camera hooks stand down.
    pointer_capture::init(ctx);
    if !ctx.builds.require_classes(&["CGuiMan"]) {
        return false;
    }
    if !crate::services::require_syms(
        ctx,
        &[
            SymId::WinMessageHandler,
            SymId::TurnCamera,
            SymId::TiltCamera,
            SymId::SdlSetRelativeMouseMode,
            SymId::SdlWarpMouseInWindow,
            SymId::SdlShowCursor,
            SymId::SdlGetKeyboardFocus,
            SymId::SdlSetWindowGrab,
            SymId::SdlGetWindowGrab,
            SymId::SdlGetWindowSize,
            SymId::GuiMan,
            SymId::GuiObjectHitCheck,
            SymId::GetModule,
            SymId::AppManager,
        ],
        "MouseLook",
    ) {
        return false;
    }

    // Walk / pick hooks
    if crate::services::require_syms(
        ctx,
        &[
            SymId::WalkPlayerToPoint,
            SymId::FeedbackHitCheckHostile,
            SymId::FeedbackHitCheckNonHostile,
        ],
        "MouseLook.action",
    ) {
        let w = ctx.hooks.install_sym(
            SymId::WalkPlayerToPoint,
            on_walk_player_to_point as *const () as usize as isize,
        );
        let ph = ctx.hooks.chain_sym(
            SymId::FeedbackHitCheckHostile,
            on_pick_hostile as *const () as usize as isize,
            CHAIN_PRIORITY_MID,
        );
        let pnh = ctx.hooks.chain_sym(
            SymId::FeedbackHitCheckNonHostile,
            on_pick_non_hostile as *const () as usize as isize,
            CHAIN_PRIORITY_MID,
        );
        WALK_ORIG.store(core::ptr::with_exposed_provenance_mut(w as usize), Ordering::Release);
        PICK_HOSTILE_ORIG.store(ph.cast::<c_void>(), Ordering::Release);
        PICK_NON_HOSTILE_ORIG.store(pnh.cast::<c_void>(), Ordering::Release);
        ctx.log.info(if w == 0 || ph.is_null() || pnh.is_null() {
            "MouseLook: action camera refusals partly unhooked (walk/pick install refused) -- click-to-move or self-pick may survive it"
        } else {
            "MouseLook: action camera hooks WalkPlayerToPoint + FeedbackHitCheck{Hostile,NonHostile}"
        });
    }

    if ctx.symbols.resolve(ctx.builds, SymId::SetDialogCamera) > 0 {
        let sdc = ctx.hooks.install_sym(
            SymId::SetDialogCamera,
            on_set_dialog_camera as *const () as usize as isize,
        );
        SET_DIALOG_CAM_ORIG.store(core::ptr::with_exposed_provenance_mut(sdc as usize), Ordering::Release);
        ctx.log.info(if sdc != 0 {
            "MouseLook: hooked CNWCModule::SetDialogCamera -- action camera stays in player control during dialogue"
        } else {
            "MouseLook: CNWCModule::SetDialogCamera install refused -- dialogue will still switch camera mode"
        });
    }

    // AimAssist + cursor read
    let cursor_ok = ctx.builds.require_classes(&[
        "CClientExoApp",
        "CClientExoAppInternal",
        "CCachedMouseCursorManager",
    ]) && ctx.symbols.resolve(ctx.builds, SymId::AppManager) > 0;
    CURSOR_READY.store(cursor_ok, Ordering::Release);

    if fns::get_game_object().is_some()
        && ctx.builds.require_classes(&[
            "CNWCObject",
            "CNWCArea",
            "CNWCCreature",
            "CGameObject",
            "CClientExoAppInternal",
            "CCachedMouseCursorManager",
            "CActionTarget",
            "Camera",
            "CNWCModule",
            "CClientExoApp",
        ])
        && crate::services::require_syms(
            ctx,
            &[
                SymId::ActivateTargetMode,
                SymId::ActionTargetLMouseDown,
                SymId::GetGameObject,
                SymId::GetModule,
                SymId::AppManager,
            ],
            "MouseLook.assist",
        )
    {
        let act = ctx.hooks.install_sym(
            SymId::ActivateTargetMode,
            on_activate_target_mode as *const () as usize as isize,
        );
        ACTIVATE_ORIG.store(core::ptr::with_exposed_provenance_mut(act as usize), Ordering::Release);
        let ok = act != 0 && fns::action_target_l_mouse_down().is_some();
        ASSIST_READY.store(ok, Ordering::Release);
        if ok {
            let _ = ctx.frames.register_native(
                PHASE_POST_PRESENT,
                60,
                on_aim_assist_tick,
                0,
                "AimAssist",
            );
            ctx.log.info("MouseLook.assist: aim assist ticking per frame; auto-target hooks CActionTarget::ActivateTargetMode");
            let spell_meta_ok = ctx
                .builds
                .require_classes(&["CNWRules", "CNWSpellArray", "CNWSpell"])
                && ctx.symbols.resolve(ctx.builds, SymId::Rules) > 0
                && ctx
                    .symbols
                    .resolve(ctx.builds, SymId::UpdateSpellTargetingStaticData)
                    > 0;
            if spell_meta_ok {
                let st = ctx.hooks.install_sym(
                    SymId::UpdateSpellTargetingStaticData,
                    on_update_spell_targeting_static_data as *const () as usize as isize,
                );
                SPELL_TARGET_ORIG.store(
                    core::ptr::with_exposed_provenance_mut(st as usize),
                    Ordering::Release,
                );
                SPELL_META_READY.store(st != 0, Ordering::Release);
                ctx.log.info(if st != 0 {
                    "MouseLook.assist: hooked SpellTargeting::UpdateSpellTargetingStaticData -- friendly heals/buffs self-cast with no target"
                } else {
                    "MouseLook.assist: UpdateSpellTargetingStaticData install refused -- spell self-cast fallback inactive"
                });
            } else {
                SPELL_META_READY.store(false, Ordering::Release);
            }
        } else {
            ctx.log.info("MouseLook.assist: standing down (ActivateTargetMode install refused)");
        }
    }

    // TargetFire
    if aim_assist_ready() && picks_hooked() {
        let gui_hit = ctx.hooks.chain_sym(
            SymId::GuiObjectHitCheck,
            on_gui_hit_check as *const () as usize as isize,
            CHAIN_PRIORITY_MID,
        );
        GUI_HIT_NEXT.store(gui_hit.cast::<c_void>(), Ordering::Release);
        TARGET_FIRE_READY.store(!gui_hit.is_null(), Ordering::Release);
        if !gui_hit.is_null() && ctx.symbols.resolve(ctx.builds, SymId::ActionTargetUpdate) > 0 {
            let upd = ctx.hooks.install_sym(
                SymId::ActionTargetUpdate,
                on_action_target_update as *const () as usize as isize,
            );
            ACTION_UPDATE_ORIG.store(core::ptr::with_exposed_provenance_mut(upd as usize), Ordering::Release);
        } else if gui_hit.is_null() {
            ctx.log.info("TargetFire: standing down (GuiObjectHitCheck chain refused)");
        }
    } else {
        ctx.log.info("TargetFire: standing down (target-mode or pick hooks are not up)");
    }

    // ActionFeedback
    if ctx
        .builds
        .require_classes(&["CGuiInGame", "CPanelActionQueue", "CNWCCreature"])
        && crate::services::require_syms(ctx, &[SymId::SendPlayerToServerMessage], "MouseLook.feedback")
    {
        let sm = ctx.hooks.chain_sym(
            SymId::SendPlayerToServerMessage,
            on_send_player_msg as *const () as usize as isize,
            CHAIN_PRIORITY_MID,
        );
        SEND_MSG_NEXT.store(sm.cast::<c_void>(), Ordering::Release);
        FEEDBACK_READY.store(!sm.is_null(), Ordering::Release);
        ctx.log.info(if !sm.is_null() {
            "MouseLook.feedback: chained CNWCMessage::SendPlayerToServerMessage; crosshair answers the action queue"
        } else {
            "MouseLook.feedback: standing down (SendPlayerToServerMessage chain refused)"
        });
    }

    let next = ctx.hooks.chain_sym(
        SymId::WinMessageHandler,
        on_win_message as *const () as usize as isize,
        CHAIN_PRIORITY_WIN,
    );
    NEXT_WIN_MSG.store(next.cast::<c_void>(), Ordering::Release);
    if next.is_null() {
        ctx.log.info("MouseLook: standing down (WinMessageHandler chain refused)");
        return false;
    }
    let _ = ctx.frames.register_native(
        PHASE_POST_PRESENT,
        61,
        on_hud_cursor_tick,
        0,
        "MouseLook.hudCursor",
    );
    true
}

// ---- Test helpers for SelfChecks ------------------------------------------------------------

pub fn test_swap_next_win(new_slot: *mut isize) -> *mut isize {
    NEXT_WIN_MSG.swap(new_slot.cast::<c_void>(), Ordering::AcqRel).cast::<isize>()
}

pub fn test_swap_walk_orig(new_fn: usize) -> usize {
    let p = core::ptr::with_exposed_provenance_mut(new_fn);
    WALK_ORIG.swap(p, Ordering::AcqRel) as usize
}

pub fn test_set_action_state(action: bool, crosshair: bool, drag_state: u8, walks_refused: i32) {
    ACTION_HELD.store(action, Ordering::Release);
    CROSSHAIR_VISIBLE.store(crosshair, Ordering::Release);
    let mut s = STATE.lock();
    s.state = match drag_state {
        1 => DragState::Pending,
        2 => DragState::Looking,
        _ => DragState::Idle,
    };
    s.walks_refused = walks_refused;
}

pub fn test_get_action_state() -> (bool, bool, u8, i32) {
    let s = STATE.lock();
    (
        action_held(),
        crosshair_visible(),
        s.state as u8,
        s.walks_refused,
    )
}

pub fn test_set_target_fire_state(grading: bool, at: isize) {
    GRADING.store(grading, Ordering::Release);
    TARGET_FIRE_AT.store(at, Ordering::Release);
}

pub fn test_get_target_fire_state() -> (bool, isize, usize) {
    (
        GRADING.load(Ordering::Acquire),
        TARGET_FIRE_AT.load(Ordering::Acquire),
        COVER_CB.load(Ordering::Acquire) as usize,
    )
}

pub fn reset_for_test() {
    *STATE.lock() = MouseLookState::new();
    ACTION_HELD.store(false, Ordering::Release);
    CROSSHAIR_VISIBLE.store(false, Ordering::Release);
    ASSIST_READY.store(false, Ordering::Release);
    SPELL_META_READY.store(false, Ordering::Release);
    CURSOR_READY.store(false, Ordering::Release);
    TARGET_FIRE_READY.store(false, Ordering::Release);
    FEEDBACK_READY.store(false, Ordering::Release);
    GRADING.store(false, Ordering::Release);
    TARGET_FIRE_AT.store(0, Ordering::Release);
    PENDING_SPELL_ID.store(-1, Ordering::Release);
    ACTIVE_SELF_CAST_MODE.store(0, Ordering::Release);
    ASSIST_TARGET.store(0, Ordering::Release);
    ASSIST_POINT.store(NO_POINT, Ordering::Release);
    NEXT_WIN_MSG.store(core::ptr::null_mut(), Ordering::Release);
    WALK_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    PICK_HOSTILE_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    PICK_NON_HOSTILE_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    ACTIVATE_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    SPELL_TARGET_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    GUI_HIT_NEXT.store(core::ptr::null_mut(), Ordering::Release);
    ACTION_UPDATE_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    SEND_MSG_NEXT.store(core::ptr::null_mut(), Ordering::Release);
    SET_DIALOG_CAM_ORIG.store(core::ptr::null_mut(), Ordering::Release);
    COVER_CB.store(core::ptr::null_mut(), Ordering::Release);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn action_gate_stays_open_with_hud_hidden_and_yields_to_menus_or_cutscenes() {
        // Normal gameplay (HUD visible).
        assert!(action_gate_open_for(true, true, true, false, false, false, false, true));
        // HUD toggled off via H: in_game is false, in_world stays true -> action camera stays active.
        assert!(action_gate_open_for(true, false, true, false, false, false, false, true));
        // Off-device tests setting only in_game=true continue to pass.
        assert!(action_gate_open_for(true, true, false, false, false, false, false, true));

        // Main menu / loading screen (neither in_game nor in_world).
        assert!(!action_gate_open_for(true, false, false, false, false, false, false, true));
        // ESC / Options menu (top-level or sub-panel): in_world=false.
        assert!(!action_gate_open_for(true, false, false, true, false, false, false, true));
        assert!(!action_gate_open_for(true, false, true, true, false, false, false, true));
        // Free camera active.
        assert!(!action_gate_open_for(true, false, true, false, false, true, false, true));
        // Cutscene active.
        assert!(!action_gate_open_for(true, false, true, false, false, false, true, true));
        // Camera gate up (dialog / cutscene / server lock / etc.).
        assert!(!action_gate_open_for(true, false, true, false, true, false, false, true));
        // Chat typing or CX modal UI owns keyboard / suppresses chords.
        assert!(!action_gate_open_for(true, false, true, false, false, false, false, false));
        // Action camera disabled for the current mode.
        assert!(!action_gate_open_for(false, false, true, false, false, false, false, true));
    }

    #[test]
    fn hud_cursor_hidden_requires_knob_hidden_hud_and_clear_gates() {
        // Both toggles off: never hides cursor.
        assert!(!hud_cursor_hidden_for(false, false, true, false, true, false, false, false, true, true));

        // Default (actioncam=on, ui=off): hides in Action Camera, stays visible outside Action Camera.
        assert!(hud_cursor_hidden_for(true, false, true, false, true, false, false, false, true, true));
        assert!(!hud_cursor_hidden_for(true, false, false, false, true, false, false, false, true, true));

        // Global toggle on (ui.hidehudcursor=on): hides even outside Action Camera.
        assert!(hud_cursor_hidden_for(false, true, false, false, true, false, false, false, true, true));
        assert!(hud_cursor_hidden_for(true, true, false, false, true, false, false, false, true, true));

        // HUD visible: does not hide.
        assert!(!hud_cursor_hidden_for(true, true, true, true, true, false, false, false, true, true));
        // Main menu / loading screen: does not hide.
        assert!(!hud_cursor_hidden_for(true, true, true, false, false, false, false, false, true, true));
        // Off-device tests with only in_game=true: does not hide.
        assert!(!hud_cursor_hidden_for(true, true, true, true, false, false, false, false, true, true));
        // ESC / Options menu open: cursor must be visible.
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, true, false, false, true, true));
        // Cutscene active: leave cutscene cursor alone.
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, false, true, false, true, true));
        // Native dialog open: cursor must be visible.
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, false, false, true, true, true));
        // CX modal / chat typing owns keyboard: cursor must be visible.
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, false, false, false, false, true));
        // Window unfocused: cursor must not be held hidden.
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, false, false, false, true, false));
    }

    #[test]
    fn dialog_camera_suppressed_only_when_entering_with_action_camera_allowed() {
        // Entering dialog camera (state=1) while action camera is allowed is suppressed.
        assert!(should_suppress_dialog_camera(1, true));
        // Leaving/clearing dialog camera (state=2, state=0) always passes through so active dialog cameras still clean up.
        assert!(!should_suppress_dialog_camera(2, true));
        assert!(!should_suppress_dialog_camera(0, true));
        // With action camera disabled, vanilla dialog camera runs untouched.
        assert!(!should_suppress_dialog_camera(1, false));
        assert!(!should_suppress_dialog_camera(2, false));
    }

    #[test]
    fn top_down_middle_press_is_kept_from_the_engine_unless_the_camera_is_not_the_players() {
        // P24 (issue 435): only top-down keeps the press, and not under a turn-blocking gate, the free camera or a
        // modal CX window (those leave the stock orbit, or the window, owning it).
        assert_eq!(middle_press_keeper(true, false, false, false), MIDDLE_CX);
        assert_eq!(middle_press_keeper(false, false, false, false), MIDDLE_ENGINE);
        assert_eq!(middle_press_keeper(false, true, true, true), MIDDLE_ENGINE);
        assert_eq!(middle_press_keeper(true, true, true, true), MIDDLE_ENGINE_GATE);
        assert_eq!(middle_press_keeper(true, false, true, true), MIDDLE_ENGINE_FREE_CAM);
        assert_eq!(middle_press_keeper(true, false, false, true), MIDDLE_ENGINE_MODAL);
    }

    use cx_core::camera::solve::{
        GATE_ACTIVE, GATE_ATTACHED, GATE_CLEAR_VIEW, GATE_CUTSCENE, GATE_DIALOG, GATE_LOCKED, GATE_NO_MODULE,
        GATE_OFF,
    };

    static FORWARDED: AtomicI32 = AtomicI32::new(0);
    static KEPT: AtomicI32 = AtomicI32::new(0);
    static KEPT_AT: AtomicI64 = AtomicI64::new(0);
    static SUPPRESS: AtomicBool = AtomicBool::new(false);

    unsafe extern "C" fn fake_forward(_ev: isize) -> i32 {
        FORWARDED.fetch_add(1, Ordering::AcqRel);
        1
    }

    unsafe extern "C" fn fake_kept_press(btn: u8, x: i32, y: i32, _mods: i32) {
        KEPT.fetch_add(1, Ordering::AcqRel);
        KEPT_AT.store(((btn as i64) << 48) | ((x as i64) << 24) | (y as i64), Ordering::Release);
    }

    unsafe extern "C" fn fake_suppress() -> u8 {
        u8::from(SUPPRESS.load(Ordering::Acquire))
    }

    /// One SDL event in a zeroed, aligned 56-byte buffer: type, button and position.
    #[repr(C, align(8))]
    struct Ev([u8; SDL_EVENT_SIZE]);

    fn send(ty: u32, button: u8, x: i32, y: i32) -> i32 {
        let mut ev = Ev([0; SDL_EVENT_SIZE]);
        ev.0[0..4].copy_from_slice(&ty.to_le_bytes());
        ev.0[0x10] = button;
        ev.0[0x14..0x18].copy_from_slice(&x.to_le_bytes());
        ev.0[0x18..0x1C].copy_from_slice(&y.to_le_bytes());
        unsafe { on_win_message(ev.0.as_mut_ptr() as isize) }
    }

    fn drag_state() -> DragState {
        STATE.lock().state
    }

    #[test]
    fn a_drag_rides_out_the_clear_view_gate_and_top_down_keeps_its_middle_press() {
        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        reset_for_test();
        crate::services::ui::pointer_capture::reset_for_test();
        let mut slot: isize = fake_forward as *const () as usize as isize;
        let prev_next = test_swap_next_win(&raw mut slot);
        unsafe { crate::services::ui::ui_input::set_kept_press_cb(fake_kept_press as *const () as usize) };
        let bridge = crate::services::camera::bridge::CameraUiBridgeConfig {
            any_suppress_cb: fake_suppress as *const () as usize,
            ..Default::default()
        };
        unsafe { crate::services::camera::bridge::configure(&bridge) };
        let reset_counts = || {
            FORWARDED.store(0, Ordering::Release);
            KEPT.store(0, Ordering::Release);
        };
        let (down, up, motion) = (SDL_MOUSEBUTTONDOWN, SDL_MOUSEBUTTONUP, SDL_MOUSEMOTION);

        // Chase: the engine keeps its orbit press; near a wall the clear-view gate flickers on mid-drag.
        crate::services::camera::service::test_set_verdict(true, GATE_ACTIVE, 0);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 400, 300), 1);
        assert_eq!((FORWARDED.load(Ordering::Acquire), KEPT.load(Ordering::Acquire)), (1, 0));
        assert_eq!(drag_state(), DragState::Looking);
        for g in [GATE_CLEAR_VIEW, GATE_LOCKED, GATE_OFF, GATE_ACTIVE, GATE_CLEAR_VIEW] {
            crate::services::camera::service::test_set_verdict(true, g, 0);
            assert_eq!(send(motion, 0, 410, 305), 0);
            assert_eq!(drag_state(), DragState::Looking, "gate {g} must not end the drag (issue 435)");
        }
        crate::services::camera::service::test_set_verdict(true, GATE_DIALOG, 0);
        assert_eq!(send(motion, 0, 420, 310), 0);
        assert_eq!(drag_state(), DragState::Idle, "a dialog camera ends the drag");
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 420, 310), 1, "the engine had the press, so it gets the release");

        // Top-down with the mode master off (as played): CX keeps the press and its release; focus and chords still run.
        for (gate, label) in [(GATE_OFF, "off"), (GATE_CLEAR_VIEW, "clear-view"), (GATE_ACTIVE, "active")] {
            crate::services::camera::service::test_set_verdict(true, gate, MODE_TOP_DOWN);
            reset_counts();
            assert_eq!(send(down, SDL_BUTTON_MIDDLE, 100, 200), 0, "{label}: the press is CX's");
            assert_eq!(FORWARDED.load(Ordering::Acquire), 0, "{label}: the engine never sees the press");
            assert_eq!(KEPT.load(Ordering::Acquire), 1, "{label}: the pump's focus and chords run");
            assert_eq!(KEPT_AT.load(Ordering::Acquire), (2 << 48) | (100 << 24) | 200);
            assert_eq!(drag_state(), DragState::Looking);
            crate::services::camera::service::test_set_verdict(true, GATE_CLEAR_VIEW, MODE_TOP_DOWN);
            assert_eq!(send(motion, 0, 130, 220), 0);
            assert_eq!(drag_state(), DragState::Looking, "{label}: clear-view does not end a top-down drag");
            assert_eq!(send(up, SDL_BUTTON_MIDDLE, 130, 220), 0, "{label}: the release is kept with its press");
            assert_eq!(FORWARDED.load(Ordering::Acquire), 0);
            assert_eq!(drag_state(), DragState::Idle);
            assert!(!STATE.lock().swallow_middle_up);
        }

        // A kept press whose look another gate ended still keeps its release; the next press starts clean.
        crate::services::camera::service::test_set_verdict(true, GATE_OFF, MODE_TOP_DOWN);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 50, 60), 0);
        crate::services::camera::service::test_set_verdict(true, GATE_CUTSCENE, MODE_TOP_DOWN);
        assert_eq!(send(motion, 0, 70, 80), 0);
        assert_eq!(drag_state(), DragState::Idle, "a cutscene ends the drag");
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 70, 80), 0, "the engine never had the press");
        assert_eq!(FORWARDED.load(Ordering::Acquire), 0);

        // Top-down while the camera is not the player's, or a modal CX window is up: the engine keeps the press.
        for gate in [GATE_DIALOG, GATE_ATTACHED, GATE_NO_MODULE] {
            crate::services::camera::service::test_set_verdict(true, gate, MODE_TOP_DOWN);
            reset_counts();
            assert_eq!(send(down, SDL_BUTTON_MIDDLE, 10, 20), 1, "gate {gate}: the stock press");
            assert_eq!((FORWARDED.load(Ordering::Acquire), KEPT.load(Ordering::Acquire)), (1, 0));
            assert_eq!(send(motion, 0, 30, 40), 0);
            assert_eq!(drag_state(), DragState::Idle, "gate {gate} ends the look");
            assert_eq!(send(up, SDL_BUTTON_MIDDLE, 30, 40), 1, "gate {gate}: its release goes with it");
        }
        crate::services::camera::service::test_set_verdict(true, GATE_OFF, MODE_TOP_DOWN);
        SUPPRESS.store(true, Ordering::Release);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 10, 20), 1, "a modal CX window: the stock press");
        assert_eq!(KEPT.load(Ordering::Acquire), 0);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 10, 20), 1);
        assert_eq!(drag_state(), DragState::Idle);
        SUPPRESS.store(false, Ordering::Release);

        crate::services::camera::bridge::clear_for_test();
        unsafe { crate::services::ui::ui_input::set_kept_press_cb(0) };
        test_swap_next_win(prev_next);
        crate::services::camera::service::reset_for_test();
        crate::services::ui::pointer_capture::reset_for_test();
        reset_for_test();
    }

    static OVER_CX: AtomicBool = AtomicBool::new(false);

    unsafe extern "C" fn fake_hit_test(_x: i32, _y: i32) -> u8 {
        u8::from(OVER_CX.load(Ordering::Acquire))
    }

    #[test]
    fn a_middle_press_over_a_window_turns_the_top_down_camera() {
        // #486, the rule: only where CX keeps the press, with the switch on, never over NUI or during another drag.
        assert!(middle_over_window_rule(true, true, false, false));
        assert!(!middle_over_window_rule(false, true, false, false), "topdown.overwindows off: the window keeps it");
        assert!(!middle_over_window_rule(true, false, false, false), "the game keeps the press: no override");
        assert!(!middle_over_window_rule(true, true, true, false), "a server NUI window keeps its press");
        assert!(!middle_over_window_rule(true, true, false, true), "an item or a window on the move");

        let _guard = crate::services::INPUT_TEST_LOCK.lock();
        reset_for_test();
        crate::services::ui::pointer_capture::reset_for_test();
        let mut slot: isize = fake_forward as *const () as usize as isize;
        let prev_next = test_swap_next_win(&raw mut slot);
        unsafe { crate::services::ui::ui_input::set_kept_press_cb(fake_kept_press as *const () as usize) };
        let bridge = crate::services::camera::bridge::CameraUiBridgeConfig {
            hit_test_cb: fake_hit_test as *const () as usize,
            any_suppress_cb: fake_suppress as *const () as usize,
            ..Default::default()
        };
        unsafe { crate::services::camera::bridge::configure(&bridge) };
        let reset_counts = || {
            FORWARDED.store(0, Ordering::Release);
            KEPT.store(0, Ordering::Release);
        };
        let (down, up, motion) = (SDL_MOUSEBUTTONDOWN, SDL_MOUSEBUTTONUP, SDL_MOUSEMOTION);
        OVER_CX.store(true, Ordering::Release);

        // Top-down over a CX window (a chat frame): CX keeps the press and turns; the window never sees it.
        crate::services::camera::service::test_set_verdict(true, GATE_OFF, MODE_TOP_DOWN);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 600, 900), 0, "the press is the look's");
        assert_eq!((FORWARDED.load(Ordering::Acquire), KEPT.load(Ordering::Acquire)), (0, 1));
        assert_eq!(drag_state(), DragState::Looking);
        assert_eq!(STATE.lock().mid_verdict, MID_LOOK_OVER);
        assert!(STATE.lock().mid_down_ms != 0, "the press is open");
        assert_eq!(send(motion, 0, 640, 910), 0, "the motion is the turn's");
        assert_eq!(drag_state(), DragState::Looking);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 640, 910), 0, "the release is kept with its press");
        assert_eq!(FORWARDED.load(Ordering::Acquire), 0);
        assert_eq!(drag_state(), DragState::Idle);
        assert_eq!(STATE.lock().mid_down_ms, 0, "the release closed the press");
        assert!(STATE.lock().mid_up_ms != 0);

        // Nothing under the press: the plain look, as before.
        OVER_CX.store(false, Ordering::Release);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 1600, 700), 0);
        assert_eq!(STATE.lock().mid_verdict, MID_LOOK);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 1600, 700), 0);
        assert_eq!(drag_state(), DragState::Idle);
        OVER_CX.store(true, Ordering::Release);

        // The switch off: the window takes the press, as before #486.
        crate::runtime::knobs::bind_bool(b"topdown.overwindows", false, false).unwrap();
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 600, 900), 1, "the window's press");
        assert_eq!((FORWARDED.load(Ordering::Acquire), KEPT.load(Ordering::Acquire)), (1, 0));
        assert_eq!(drag_state(), DragState::Idle);
        assert_eq!(STATE.lock().mid_verdict, MID_WINDOW);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 600, 900), 1);
        crate::runtime::knobs::bind_bool(b"topdown.overwindows", true, true).unwrap();

        // A modal CX window or a dialog: the game keeps the press there anyway, so the window under it takes it.
        SUPPRESS.store(true, Ordering::Release);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 600, 900), 1);
        assert_eq!(drag_state(), DragState::Idle);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 600, 900), 1);
        SUPPRESS.store(false, Ordering::Release);
        crate::services::camera::service::test_set_verdict(true, GATE_DIALOG, MODE_TOP_DOWN);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 600, 900), 1);
        assert_eq!(drag_state(), DragState::Idle);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 600, 900), 1);

        // Chase keeps the stock rule: the engine keeps its orbit press, and the window under it takes it.
        crate::services::camera::service::test_set_verdict(true, GATE_ACTIVE, 0);
        reset_counts();
        assert_eq!(send(down, SDL_BUTTON_MIDDLE, 600, 900), 1);
        assert_eq!(drag_state(), DragState::Idle);
        assert_eq!(send(up, SDL_BUTTON_MIDDLE, 600, 900), 1);

        OVER_CX.store(false, Ordering::Release);
        crate::services::camera::bridge::clear_for_test();
        unsafe { crate::services::ui::ui_input::set_kept_press_cb(0) };
        test_swap_next_win(prev_next);
        crate::services::camera::service::reset_for_test();
        crate::services::ui::pointer_capture::reset_for_test();
        reset_for_test();
    }

    #[test]
    fn hud_crosshair_stays_hidden_in_dialog_while_os_cursor_releases_for_alt_clicks() {
        // HUD hidden during CX dialog (keyboard_free=false): crosshair stays hidden, OS cursor is NOT held hidden
        // so unlocking with Alt shows the cursor to click dialogue options.
        assert!(hud_crosshair_hidden_for(true, false, true, false, false, true));
        assert!(!hud_cursor_hidden_for(true, true, true, false, true, false, false, false, false, true));
        // HUD visible or knob off: crosshair is not hidden.
        assert!(!hud_crosshair_hidden_for(false, false, true, false, false, true));
        assert!(!hud_crosshair_hidden_for(true, true, true, false, false, true));
    }

    #[test]
    fn action_target_allowed_table_helpers_classify_magic_healers_kit_and_types() {
        // Healer's Kit: (2, 0x37), (5, 0x37), (10, 0x37), (9, 0x37)
        let kit_pairs: [i32; 8] = [2, CURSOR_HEAL, 5, CURSOR_HEAL, 10, CURSOR_HEAL, 9, CURSOR_HEAL];
        assert!(pairs_are_healers_kit(&kit_pairs));
        assert!(!pairs_have_magic_cursor(&kit_pairs));
        assert!(pairs_take_object(&kit_pairs));
        assert!(pairs_allow_ground(&kit_pairs));
        assert!(pairs_accept_type(&kit_pairs, TYPE_CREATURE as i32));

        // DM Heal: (5, 0x37) only -- must NOT be treated as a player healer's kit.
        let dm_heal_pairs: [i32; 2] = [5, CURSOR_HEAL];
        assert!(!pairs_are_healers_kit(&dm_heal_pairs));

        // Cure Light Wounds (0x2B): (5, 0x1d), (5, 0x1d), (6, 0x1d), (9, 0x1d) -- no Door (10), no Ground (2).
        let cure_pairs: [i32; 8] = [5, CURSOR_MAGIC, 5, CURSOR_MAGIC, 6, CURSOR_MAGIC, 9, CURSOR_MAGIC];
        assert!(pairs_have_magic_cursor(&cure_pairs));
        assert!(!pairs_are_healers_kit(&cure_pairs));
        assert!(pairs_take_object(&cure_pairs));
        assert!(!pairs_allow_ground(&cure_pairs));
        assert!(pairs_accept_type(&cure_pairs, TYPE_CREATURE as i32));
        assert!(!pairs_accept_type(&cure_pairs, TYPE_DOOR as i32));

        // Ground-only spell: (2, 0x1d)
        let ground_only: [i32; 2] = [2, CURSOR_MAGIC];
        assert!(!pairs_take_object(&ground_only));
        assert!(pairs_allow_ground(&ground_only));
        assert!(pairs_have_magic_cursor(&ground_only));

        // Pending spell id is consumed even when ActivateTargetMode exits early.
        PENDING_SPELL_ID.store(32, Ordering::Release);
        ASSIST_READY.store(false, Ordering::Release);
        unsafe { on_activate_target_mode(0) };
        assert_eq!(PENDING_SPELL_ID.load(Ordering::Acquire), -1);
        assert_eq!(ACTIVE_SELF_CAST_MODE.load(Ordering::Acquire), 0);
    }
}
