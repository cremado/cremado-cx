//! Pure-Rust engine loop zone timing & resource source tallies
//! (`managed/Services/Perf/EngineZonesService.cs`, `managed/Alloy/ResSources.cs`).

use core::ffi::c_void;
use core::sync::atomic::{AtomicI32, AtomicI64, AtomicPtr, Ordering};

use cx_core::framework::frame_zones::ZONE_PACE;
use cx_core::perf::cores::{
    EV_DEMANDS, RES_SOURCE_BUCKETS, RESTYPE_MDL, ZONE_AI, ZONE_ALLOY, ZONE_BCN, ZONE_DEMAND,
    ZONE_ENROLL, ZONE_GUI, ZONE_IMAGE, ZONE_NET, ZONE_PRESENT, ZONE_RES, ZONE_SEAM, ZONE_SHADOW,
    ZONE_SHIM, ZONE_TEX_DECODE, ZONE_TEX_READ, ZONE_UI, demand_zone_and_ev, is_texture_restype,
    res_source_bucket,
};

use crate::engine::engine_gen::views::{CKeyTableEntry, CRes};
use crate::engine::engine_gen::{SymId, fns};
use crate::runtime::frame_zones;
use crate::runtime::service::HostContext;
use crate::services::{read_slot, read_trampoline, store_opt_fn};

const IMAGE_PRIORITY: i32 = 100;
const DEMAND_PRIORITY: i32 = 100;

static NET_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static RES_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static AI_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static GUI_ORIG: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static DEMAND_SLOT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
static IMAGE_SLOT: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());

static DEMAND_DEPTH: AtomicI32 = AtomicI32::new(0);
static NET_DEPTH: AtomicI32 = AtomicI32::new(0);
static IMAGE_DEPTH: AtomicI32 = AtomicI32::new(0);

static DEMAND_TICKS: AtomicI64 = AtomicI64::new(0);
static DEMAND_MDL_TICKS: AtomicI64 = AtomicI64::new(0);
static DEMAND_OTHER_TICKS: AtomicI64 = AtomicI64::new(0);
static DEMAND_CALLS: AtomicI64 = AtomicI64::new(0);
static DEMAND_TEX_TICKS: AtomicI64 = AtomicI64::new(0);

static RES_TEX: [AtomicI64; RES_SOURCE_BUCKETS] = [const { AtomicI64::new(0) }; RES_SOURCE_BUCKETS];
static RES_REST: [AtomicI64; RES_SOURCE_BUCKETS] =
    [const { AtomicI64::new(0) }; RES_SOURCE_BUCKETS];

/// `FrameZones.SlowDemand(restype, resref, ticks)`: an outermost demand past the managed side's `SlowDemandMs`,
/// with the resource's 16-byte resref (all zero when it has no key entry). Called on the demanding thread.
pub type SlowDemandCb = unsafe extern "C" fn(restype: u16, resref16: *const u8, ticks: i64);

static SLOW_DEMAND_CB: AtomicPtr<c_void> = AtomicPtr::new(core::ptr::null_mut());
/// The slow-demand report's threshold.
struct SlowDemandState {
    /// The demand time, in ticks, past which a demand is named to `SLOW_DEMAND_CB`; 0 names none.
    ticks: AtomicI64,
}
static SLOW_DEMAND: SlowDemandState = SlowDemandState { ticks: AtomicI64::new(0) };

/// Ticks of `slow_ms` milliseconds at `freq` ticks a second; 0 (name nothing) for a non-positive input.
pub(crate) fn slow_demand_threshold(slow_ms: f64, freq: i64) -> i64 {
    if slow_ms.is_nan() || slow_ms <= 0.0 || freq <= 0 {
        return 0;
    }
    let t = slow_ms * (freq as f64) / 1000.0;
    if t >= i64::MAX as f64 { i64::MAX } else { (t as i64).max(1) }
}

/// An outermost demand of `dt` ticks is named when a threshold is set and `dt` is past it.
#[inline]
pub(crate) const fn is_slow_demand(dt: i64, threshold: i64) -> bool {
    threshold > 0 && dt > threshold
}

/// Register (or clear with `None`) the slow-demand report and its threshold in milliseconds.
pub fn set_slow_demand(cb: Option<SlowDemandCb>, slow_ms: f64) {
    store_opt_fn(&SLOW_DEMAND_CB, cb);
    let ticks = if cb.is_some() { slow_demand_threshold(slow_ms, frame_zones::freq()) } else { 0 };
    SLOW_DEMAND.ticks.store(ticks, Ordering::Release);
}

/// Name a slow outermost demand: its restype, the resref through its key-table entry, and its ticks.
fn report_slow_demand(rt: u16, res: isize, dt: i64) {
    let Some(cb) = (unsafe { read_trampoline::<SlowDemandCb>(&SLOW_DEMAND_CB) }) else {
        return;
    };
    let mut name = [0u8; CKeyTableEntry::RES_REF_COUNT];
    if res != 0 {
        let entry = CKeyTableEntry::new(unsafe { CRes::new(res).key_entry() });
        if !entry.is_null() {
            unsafe { core::ptr::copy_nonoverlapping(entry.res_ref_ptr(), name.as_mut_ptr(), name.len()) };
        }
    }
    unsafe { cb(rt, name.as_ptr(), dt) };
}

#[repr(C)]
#[derive(Copy, Clone, Default)]
pub struct ResSourcesSnap {
    pub tex0: i64,
    pub tex1: i64,
    pub tex2: i64,
    pub tex3: i64,
    pub tex4: i64,
    pub tex5: i64,
    pub rest0: i64,
    pub rest1: i64,
    pub rest2: i64,
    pub rest3: i64,
    pub rest4: i64,
    pub rest5: i64,
}

#[inline]
pub fn demand_ticks() -> i64 {
    DEMAND_TICKS.load(Ordering::Acquire)
}

#[inline]
pub fn demand_mdl_ticks() -> i64 {
    DEMAND_MDL_TICKS.load(Ordering::Acquire)
}

#[inline]
pub fn demand_other_ticks() -> i64 {
    DEMAND_OTHER_TICKS.load(Ordering::Acquire)
}

#[inline]
pub fn demand_calls() -> i64 {
    DEMAND_CALLS.load(Ordering::Acquire)
}

#[inline]
pub fn demand_tex_ticks() -> i64 {
    DEMAND_TEX_TICKS.load(Ordering::Acquire)
}

#[inline]
pub fn foreground_io_active() -> bool {
    DEMAND_DEPTH.load(Ordering::Acquire) > 0 || NET_DEPTH.load(Ordering::Acquire) > 0
}

#[inline]
pub fn res_sources_note(kind: i32, texture: bool) {
    let b = res_source_bucket(kind);
    if texture {
        RES_TEX[b].fetch_add(1, Ordering::AcqRel);
    } else {
        RES_REST[b].fetch_add(1, Ordering::AcqRel);
    }
}

pub fn res_sources_reset() {
    for i in 0..RES_SOURCE_BUCKETS {
        RES_TEX[i].store(0, Ordering::Release);
        RES_REST[i].store(0, Ordering::Release);
    }
}

pub fn res_sources_snapshot() -> ResSourcesSnap {
    ResSourcesSnap {
        tex0: RES_TEX[0].load(Ordering::Acquire),
        tex1: RES_TEX[1].load(Ordering::Acquire),
        tex2: RES_TEX[2].load(Ordering::Acquire),
        tex3: RES_TEX[3].load(Ordering::Acquire),
        tex4: RES_TEX[4].load(Ordering::Acquire),
        tex5: RES_TEX[5].load(Ordering::Acquire),
        rest0: RES_REST[0].load(Ordering::Acquire),
        rest1: RES_REST[1].load(Ordering::Acquire),
        rest2: RES_REST[2].load(Ordering::Acquire),
        rest3: RES_REST[3].load(Ordering::Acquire),
        rest4: RES_REST[4].load(Ordering::Acquire),
        rest5: RES_REST[5].load(Ordering::Acquire),
    }
}

pub fn init(ctx: &mut HostContext<'_>, boot_enabled: bool) {
    if !boot_enabled {
        ctx.log.info("EngineZones: off (alloy.enginezones=0)");
        return;
    }
    let net = ctx.hooks.install_sym(
        SymId::NetProcessReceivedFrames,
        on_net as *const () as usize as isize,
    );
    let res = ctx.hooks.install_sym(
        SymId::ResManUpdate,
        on_res as *const () as usize as isize,
    );
    let ai = ctx.hooks.chain_sym(
        SymId::ClientAiUpdateState,
        on_ai as *const () as usize as isize,
        100,
    );
    let gui = ctx.hooks.chain_sym(
        SymId::GuiUpdateAndRender,
        on_gui as *const () as usize as isize,
        100,
    );
    let dem = ctx.hooks.chain_sym(
        SymId::ResManDemand,
        on_demand as *const () as usize as isize,
        DEMAND_PRIORITY,
    );
    let img = ctx.hooks.chain_sym(
        SymId::AurGetImageWrapper,
        on_image as *const () as usize as isize,
        IMAGE_PRIORITY,
    );
    NET_ORIG.store(core::ptr::with_exposed_provenance_mut(net as usize), Ordering::Release);
    RES_ORIG.store(core::ptr::with_exposed_provenance_mut(res as usize), Ordering::Release);
    AI_ORIG.store(ai.cast::<c_void>(), Ordering::Release);
    GUI_ORIG.store(gui.cast::<c_void>(), Ordering::Release);
    DEMAND_SLOT.store(dem.cast::<c_void>(), Ordering::Release);
    IMAGE_SLOT.store(img.cast::<c_void>(), Ordering::Release);
    ctx.log.info(
        "EngineZones: timing the engine loop's net / resman / AI / GUI steps and resource demands into [zones] (config alloy.enginezones=0 disables)",
    );
}

#[inline]
unsafe fn res_type_of(res: isize) -> u16 {
    if res == 0 {
        return 0;
    }
    let entry = CKeyTableEntry::new(unsafe { CRes::new(res).key_entry() });
    if entry.is_null() {
        0
    } else {
        unsafe { entry.res_type() }
    }
}

unsafe extern "C" fn on_demand(self_ptr: isize, res: isize) -> i64 {
    let rt = unsafe { res_type_of(res) };
    let tex = is_texture_restype(rt);
    let tr = if tex { frame_zones::now() } else { 0 };
    let dec0 = if tex {
        frame_zones::ticks(ZONE_TEX_DECODE)
    } else {
        0
    };
    let prev = DEMAND_DEPTH.fetch_add(1, Ordering::AcqRel);
    let t = if prev == 0 { frame_zones::now() } else { 0 };

    let r = if let Some(next) = unsafe { read_slot::<fns::ResManDemandFn>(&DEMAND_SLOT) } {
        unsafe { next(self_ptr, res) }
    } else {
        0
    };

    if tex {
        let now = frame_zones::now();
        DEMAND_TEX_TICKS.fetch_add(now.saturating_sub(tr), Ordering::AcqRel);
        let dec = frame_zones::ticks(ZONE_TEX_DECODE).saturating_sub(dec0);
        frame_zones::add(ZONE_TEX_READ, tr, dec);
    }

    let source_kind = if res == 0 {
        0
    } else {
        unsafe { CRes::new(res).source_kind() }
    };
    res_sources_note(source_kind, tex);

    if DEMAND_DEPTH.fetch_sub(1, Ordering::AcqRel) == 1 {
        let dt = frame_zones::now().saturating_sub(t);
        DEMAND_TICKS.fetch_add(dt, Ordering::AcqRel);
        DEMAND_CALLS.fetch_add(1, Ordering::AcqRel);
        if rt == RESTYPE_MDL {
            DEMAND_MDL_TICKS.fetch_add(dt, Ordering::AcqRel);
        } else if !tex {
            DEMAND_OTHER_TICKS.fetch_add(dt, Ordering::AcqRel);
        }
        frame_zones::add(ZONE_DEMAND, t, 0);
        frame_zones::count(EV_DEMANDS, 1);
        let (z, ev) = demand_zone_and_ev(rt);
        frame_zones::add(z, t, 0);
        if let Some(ev_idx) = ev {
            frame_zones::count(ev_idx, 1);
        }
        // P57 (DESIGN_hitch D0): a slow one by restype and resref into the spike ledger's ring (cold: past 4 ms only)
        if is_slow_demand(dt, SLOW_DEMAND.ticks.load(Ordering::Acquire)) {
            report_slow_demand(rt, res, dt);
        }
    }
    r
}

unsafe extern "C" fn on_image(
    name: isize,
    w: *mut i32,
    h: *mut i32,
    bpp: *mut i32,
    size: *mut i32,
    container: *mut i32,
    format: *mut i32,
    alpha: *mut f32,
    allow: i32,
) -> isize {
    let prev = IMAGE_DEPTH.fetch_add(1, Ordering::AcqRel);
    let t = if prev == 0 { frame_zones::now() } else { 0 };
    let r = if let Some(slot) = unsafe { read_slot::<fns::AurGetImageWrapperFn>(&IMAGE_SLOT) } {
        unsafe { slot(name, w, h, bpp, size, container, format, alpha, allow) }
    } else {
        0
    };
    if IMAGE_DEPTH.fetch_sub(1, Ordering::AcqRel) == 1 {
        frame_zones::add(ZONE_IMAGE, t, 0);
    }
    r
}

unsafe extern "C" fn on_net(self_ptr: isize, a: i32) -> i64 {
    NET_DEPTH.fetch_add(1, Ordering::AcqRel);
    let t = frame_zones::now();
    let r = if let Some(orig) =
        unsafe { read_trampoline::<fns::NetProcessReceivedFramesFn>(&NET_ORIG) }
    {
        unsafe { orig(self_ptr, a) }
    } else {
        0
    };
    frame_zones::add(ZONE_NET, t, 0);
    NET_DEPTH.fetch_sub(1, Ordering::AcqRel);
    r
}

unsafe extern "C" fn on_res(self_ptr: isize, a: u32) -> i64 {
    let t = frame_zones::now();
    let r = if let Some(orig) = unsafe { read_trampoline::<fns::ResManUpdateFn>(&RES_ORIG) } {
        unsafe { orig(self_ptr, a) }
    } else {
        0
    };
    frame_zones::add(ZONE_RES, t, 0);
    r
}

/// The brackets the AI update contains, net of which `Ai` is the update itself: every renderer bracket the scene
/// render runs from it, the present, and `Pace` -- the driver's low-latency sleep and `general.fpscap`'s wait at
/// PostPresent, up to ~8 ms a frame at 120 fps. `Bcn` is subtracted from `Enroll` already,
/// so it must not land in `Ai` instead.
pub(crate) const AI_INNER_ZONES: [usize; 9] = [
    ZONE_ENROLL,
    ZONE_SHADOW,
    ZONE_SHIM,
    ZONE_ALLOY,
    ZONE_UI,
    ZONE_PRESENT,
    ZONE_SEAM,
    ZONE_PACE,
    ZONE_BCN,
];

#[inline]
fn inner_ai_ticks() -> i64 {
    let mut sum = 0i64;
    for z in AI_INNER_ZONES {
        sum = sum.saturating_add(frame_zones::ticks(z));
    }
    sum
}

unsafe extern "C" fn on_ai(self_ptr: isize) -> i64 {
    let t = frame_zones::now();
    let inner0 = inner_ai_ticks();
    let r = if let Some(orig) = unsafe { read_slot::<fns::ClientAiUpdateStateFn>(&AI_ORIG) }
    {
        unsafe { orig(self_ptr) }
    } else {
        0
    };
    frame_zones::add(ZONE_AI, t, inner_ai_ticks().saturating_sub(inner0));
    r
}

unsafe extern "C" fn on_gui(self_ptr: isize, dt: f32) -> i64 {
    let t = frame_zones::now();
    let r = if let Some(orig) = unsafe { read_slot::<fns::GuiUpdateAndRenderFn>(&GUI_ORIG) } {
        unsafe { orig(self_ptr, dt) }
    } else {
        0
    };
    frame_zones::add(ZONE_GUI, t, 0);
    r
}

#[cfg(test)]
mod tests {
    use super::*;
    use core::sync::atomic::AtomicU64;
    use cx_core::framework::frame_zones::NESTED_IDX;

    #[test]
    fn ai_is_net_of_pace_and_present() {
        // P57c's Inner(): the renderer brackets, the present, Pace (driver sleep + fpscap wait) and Bcn.
        for z in [ZONE_PRESENT, ZONE_PACE, ZONE_ALLOY, ZONE_SEAM, ZONE_BCN] {
            assert!(AI_INNER_ZONES.contains(&z), "Ai must subtract zone {z}");
        }
        assert!(!AI_INNER_ZONES.contains(&ZONE_AI) && !AI_INNER_ZONES.contains(&ZONE_NET));
        assert!(!AI_INNER_ZONES.contains(&ZONE_DEMAND), "a demand inside the AI update is the update's own");
        // Every inner zone but Bcn is top-level, so none of them double-counts against the residual.
        assert!(AI_INNER_ZONES.iter().all(|&z| z < NESTED_IDX || z == ZONE_BCN));
    }

    #[test]
    fn slow_demand_threshold_matches_the_managed_rule() {
        // FrameZones.SlowDemandMs = 4: `dt * 1000 > 4 * freq`, i.e. past 40,000 ticks at 10 MHz.
        assert_eq!(slow_demand_threshold(4.0, 10_000_000), 40_000);
        assert!(is_slow_demand(40_001, 40_000) && !is_slow_demand(40_000, 40_000));
        assert_eq!(slow_demand_threshold(0.0, 10_000_000), 0);
        assert_eq!(slow_demand_threshold(f64::NAN, 10_000_000), 0);
        assert_eq!(slow_demand_threshold(4.0, 0), 0);
        assert!(!is_slow_demand(i64::MAX, 0), "no threshold set names nothing");
    }

    static SEEN: AtomicU64 = AtomicU64::new(0);
    static SEEN_TICKS: AtomicI64 = AtomicI64::new(0);

    unsafe extern "C" fn fake_slow_demand(restype: u16, resref16: *const u8, ticks: i64) {
        let name = unsafe { core::slice::from_raw_parts(resref16, 16) };
        let zeros = name.iter().all(|&b| b == 0);
        SEEN.store(u64::from(restype) | (u64::from(zeros) << 32), Ordering::Release);
        SEEN_TICKS.store(ticks, Ordering::Release);
    }

    #[test]
    fn slow_demand_reaches_the_managed_ring_with_restype_resref_and_ticks() {
        set_slow_demand(Some(fake_slow_demand), 4.0);
        assert_eq!(SLOW_DEMAND.ticks.load(Ordering::Acquire), slow_demand_threshold(4.0, frame_zones::freq()));
        assert!(SLOW_DEMAND.ticks.load(Ordering::Acquire) > 0);
        report_slow_demand(2017, 0, 123_456);
        assert_eq!(SEEN.load(Ordering::Acquire), 2017 | (1 << 32), "restype, and an empty resref with no key entry");
        assert_eq!(SEEN_TICKS.load(Ordering::Acquire), 123_456);

        set_slow_demand(None, 4.0);
        assert_eq!(SLOW_DEMAND.ticks.load(Ordering::Acquire), 0);
        SEEN.store(0, Ordering::Release);
        report_slow_demand(2017, 0, 999);
        assert_eq!(SEEN.load(Ordering::Acquire), 0, "cleared, nothing is named");
    }
}
