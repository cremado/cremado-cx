//! NVIDIA DLSS Super Resolution: the two calls of `native/dlss/cxdlss.cpp` (`cx_dlss.dll`) that take a command buffer, a
//! feature's creation and its evaluate. The managed side loads that library when DLSS is first picked, keeps NGX itself
//! (identity, sizes, log, shutdown) and hands the two functions over; nothing of NGX is linked here.
//!
//! An evaluate is recorded when its list is: at the present for the frame's, sooner when something else is queued first. It
//! names the feature selected last, so [`select`] queues a held list before it changes which.
//!
//! What NGX refuses costs a frame its sharpness, never the frame: [`run`] answers what stands in ([`Drew`]), and the managed
//! side hands the frames after it to FSR. A refused command would drop its whole list, and a frame's list dropped that way
//! ends the renderer.

use core::ffi::c_void;
use core::ptr;

use ash::vk;

use crate::backend::{Backend, Shared};
use crate::convert;
use crate::device::sync::{self, Lane};
use crate::device::timing;
use crate::error::Outcome;
use crate::execute::{barriers, record, update, upscale};
use crate::resources::copy;
use crate::resources::images::Backing;
use crate::types::{BlitImageCmd, Filter, Format, ImageDescFfi, ImageId, ImageUse, Rect, UpscaleCmd};
use crate::Refusal;

/// `NVSDK_NGX_Result_FAIL_InvalidParameter`: what an evaluate past its feature's sizes is answered with here.
const BAD_SIZE: u32 = 0xBAD0_0005;
/// `NVSDK_NGX_Result_FAIL_NotInitialized`: what an evaluate with no feature selected is answered with here.
const NO_FEATURE: u32 = 0xBAD0_0007;

/// Did an `NVSDK_NGX_Result` succeed?
pub(crate) const fn ngx_ok(r: u32) -> bool {
    r & 0xFFF0_0000 != 0xBAD0_0000
}

/// The device as `cxdlss_init` takes it (`CxDlssDevice`).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NgxDevice {
    pub(crate) instance: vk::Instance,
    pub(crate) gipa: vk::PFN_vkGetInstanceProcAddr,
    pub(crate) physical: vk::PhysicalDevice,
    pub(crate) device: vk::Device,
    pub(crate) gdpa: vk::PFN_vkGetDeviceProcAddr,
}

/// One image of an evaluate (`CxDlssImage`): NGX reads or writes its view. All zero for an absent exposure.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NgxImage {
    pub(crate) image: vk::Image,
    pub(crate) view: vk::ImageView,
    pub(crate) format: vk::Format,
    pub(crate) width: u32,
    pub(crate) height: u32,
    pub(crate) aspect: u32,
}

/// One evaluate (`CxDlssEval`).
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct NgxEval {
    pub(crate) cmd: vk::CommandBuffer,
    pub(crate) color: NgxImage,
    pub(crate) depth: NgxImage,
    pub(crate) motion: NgxImage,
    pub(crate) exposure: NgxImage,
    pub(crate) output: NgxImage,
    pub(crate) jitter_x: f32,
    pub(crate) jitter_y: f32,
    pub(crate) mv_scale_x: f32,
    pub(crate) mv_scale_y: f32,
    pub(crate) render_w: u32,
    pub(crate) render_h: u32,
    pub(crate) pre_exposure: f32,
    pub(crate) exposure_scale: f32,
    pub(crate) frame_ms: f32,
    pub(crate) reset: u32,
    pub(crate) invert_y: u32,
}

/// `cxdlss_create`: the command buffer, the render and output sizes, the mode, the model preset, the flags, the feature out.
pub type NgxCreate = unsafe extern "C" fn(vk::CommandBuffer, u32, u32, u32, u32, i32, u32, i32, *mut *mut c_void) -> u32;
/// `cxdlss_evaluate`.
pub type NgxEvaluate = unsafe extern "C" fn(*mut c_void, *const NgxEval) -> u32;

/// What a feature is made for.
#[derive(Clone, Copy, Debug)]
pub struct NgxSpec {
    /// Render width and height, output width and height.
    pub sizes: [u32; 4],
    /// `NVSDK_NGX_PerfQuality_Value`.
    pub mode: i32,
    /// `NVSDK_NGX_DLSS_Hint_Render_Preset`, pinned for every mode.
    pub preset: u32,
    /// `NVSDK_NGX_DLSS_Feature_Flags`.
    pub flags: i32,
}

/// What a creation left: NGX's result, and the feature when it made one, the caller's to release even when the submit that
/// carried its creation did not finish.
#[derive(Clone, Copy, Debug)]
pub struct NgxMade {
    pub feature: *mut c_void,
    pub result: u32,
}

impl NgxMade {
    /// Nothing made, nothing said.
    pub const NONE: Self = Self { feature: ptr::null_mut(), result: 0 };
}

/// The feature that draws, and what NGX last refused.
pub struct Ngx {
    pub(crate) evaluate: Option<NgxEvaluate>,
    pub(crate) feature: *mut c_void,
    /// The sizes of the feature made last ([`NgxSpec::sizes`]).
    pub(crate) made_for: [u32; 4],
    /// The next evaluate starts the history over: the selected feature has none yet, or the list of its last evaluate never
    /// reached the queue.
    fresh: bool,
    /// The list being recorded holds an evaluate.
    recorded: bool,
    /// The first evaluate NGX refused since [`failed`] last forgot one, 0 for none.
    failed: u32,
}

// SAFETY: the feature is an opaque NGX handle, used only by whoever holds the backend.
unsafe impl Send for Ngx {}

impl Ngx {
    /// No feature.
    pub const fn new() -> Self {
        Self { evaluate: None, feature: ptr::null_mut(), made_for: [0; 4], fresh: true, recorded: false, failed: 0 }
    }

    /// Does the evaluate about to be recorded start the history over, whatever its command asks?
    fn starts(&mut self) -> bool {
        !core::mem::replace(&mut self.recorded, true) && self.fresh
    }

    /// The list recorded last reached the queue (`ran`) or never will. NGX counts an evaluate when it is recorded, so one that
    /// never ran leaves the next without the history it expects.
    pub(crate) fn settle(&mut self, ran: bool) {
        if core::mem::take(&mut self.recorded) {
            self.fresh = !ran;
        }
    }
}

impl Default for Ngx {
    fn default() -> Self {
        Self::new()
    }
}

/// How the output of an evaluate came to be drawn. No answer can be refused in its turn.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(crate) enum Drew {
    /// NGX drew it.
    Ngx,
    /// NGX refused: the colour's render rectangle goes over it, stretched, so the frame is soft and never black.
    Blit(BlitImageCmd),
    /// NGX refused, the colour cannot be copied from, and nothing was ever drawn here: black, not what the memory held.
    Clear(ImageId),
    /// NGX refused, and it keeps the frame before.
    Kept,
}

/// Refuses the command with a logged reason.
macro_rules! refuse {
    ($b:expr, $($arg:tt)*) => {
        return Err($b.faults.note(Refusal::BadArg, format_args!($($arg)*)))
    };
}

/// The device as NGX takes it.
pub(crate) fn device(sh: &Shared) -> NgxDevice {
    let g = &sh.gpu;
    NgxDevice {
        instance: g.instance.handle(),
        gipa: g.entry.static_fn().get_instance_proc_addr,
        physical: g.phys,
        device: g.device.handle(),
        gdpa: g.instance.fp_v1_0().get_device_proc_addr,
    }
}

/// Makes a feature on a list of its own, submitted and waited out. `made` is written whatever the answer. [`select`] makes it
/// the one evaluates name.
pub(crate) fn create(sh: &Shared, b: &mut Backend, make: NgxCreate, spec: NgxSpec, made: &mut NgxMade) -> Outcome<()> {
    *made = NgxMade::NONE;
    let NgxSpec { sizes, mode, preset, flags } = spec;
    let [rw, rh, dw, dh] = sizes;
    let stamp = copy::one_shot(sh, b, "dlss feature", |_, _, cmd| {
        // SAFETY: `make` is the loaded shim's `cxdlss_create`, whose NGX runs on this device; `cmd` is recording on the
        // graphics queue outside any pass; the out pointer lives across the call.
        made.result = unsafe { make(cmd, rw, rh, dw, dh, mode, preset, flags, &mut made.feature) };
        ngx_ok(made.result) && !made.feature.is_null()
    })?;
    sync::wait_lane(sh, b, Lane::Graphics, stamp)?;
    b.exec.ngx.made_for = sizes;
    Ok(())
}

/// Names the feature evaluates run from here on (null for none). A list still held would be recorded with it too, so that
/// list goes first; its refusal is the answer, and the feature changes all the same, since the caller frees the old one.
pub(crate) fn select(sh: &Shared, b: &mut Backend, evaluate: Option<NgxEvaluate>, feature: *mut c_void) -> Outcome<()> {
    let held = record::submit_held(sh, b, None);
    let n = &mut b.exec.ngx;
    (n.evaluate, n.feature, n.fresh) = (evaluate, feature, true);
    held
}

/// NGX's answer to the first evaluate it refused (0: none), forgotten with `forget`.
pub(crate) fn failed(b: &mut Backend, forget: bool) -> u32 {
    let n = &mut b.exec.ngx;
    if forget { core::mem::take(&mut n.failed) } else { n.failed }
}

/// An image as an evaluate takes it, or `None` for a stale id or one with no device image. A view of a format with stencil
/// shows its depth alone.
fn image(b: &Backend, id: ImageId) -> Option<NgxImage> {
    if id.is_null() {
        return None;
    }
    let i = b.res.images.get(id.0)?;
    if i.image == vk::Image::null() {
        return None;
    }
    let f = Format::from_u8(i.desc.fmt).unwrap_or(Format::Unknown);
    let aspect = if f.is_depth() { vk::ImageAspectFlags::DEPTH } else { vk::ImageAspectFlags::COLOR };
    Some(NgxImage {
        image: i.image,
        view: i.view,
        format: convert::format(f),
        width: i.desc.w.max(0) as u32,
        height: i.desc.h.max(0) as u32,
        aspect: aspect.as_raw(),
    })
}

/// What stands in for an evaluate of `c` that NGX refused, by what its two images were made for; `drawn`: the output holds a
/// picture already.
fn stand_in(c: &UpscaleCmd, color: &ImageDescFfi, output: &ImageDescFfi, drawn: bool) -> Drew {
    let lacks = |d: &ImageDescFfi, src| update::image_copy_missing(ImageUse::from_bits_truncate(d.usage), src).is_some();
    let aspect = |d: &ImageDescFfi| convert::aspect(Format::from_u8(d.fmt).unwrap_or(Format::Unknown));
    let (w, h) = (c.render_w.min(color.w), c.render_h.min(color.h));
    let copies = !lacks(color, true) && color.samples <= 1 && aspect(color) == aspect(output) && c.color != c.output;
    if lacks(output, false) {
        Drew::Kept
    } else if copies && w > 0 && h > 0 {
        Drew::Blit(BlitImageCmd {
            src: c.color,
            from: Rect { x: 0, y: 0, w, h },
            dst: c.output,
            to: Rect { x: 0, y: 0, w: output.w, h: output.h },
            filter: Filter::Linear as u8,
            _pad: [0; 3],
        })
    } else if !drawn {
        Drew::Clear(c.output)
    } else {
        Drew::Kept
    }
}

/// One evaluate, recorded straight into the list's command buffer: the inputs to SHADER_READ_ONLY and the output to GENERAL
/// first, where NGX leaves them, with a full barrier on each side, since its kernels run in stages the layouts do not name.
/// NGX may leave any state of the command buffer changed: the caller restores it whatever the answer.
pub(crate) fn run(sh: &Shared, b: &mut Backend, cmd: vk::CommandBuffer, on_async: bool, c: &UpscaleCmd) -> Outcome<Drew> {
    if b.exec.state.in_render_pass {
        refuse!(b, "DLSS inside a render pass");
    }
    if on_async {
        refuse!(b, "DLSS on the async compute queue");
    }
    let (Some(color), Some(depth), Some(motion), Some(output)) =
        (image(b, c.color), image(b, c.depth), image(b, c.motion), image(b, c.output))
    else {
        refuse!(b, "DLSS: a stale image");
    };
    let exposure = if c.exposure.is_null() {
        NgxImage::default()
    } else {
        match image(b, c.exposure) {
            Some(i) => i,
            None => refuse!(b, "DLSS: a stale exposure image"),
        }
    };
    if !upscale::is_storage(b, c.output) {
        let label = upscale::label_of(&b.res, c.output);
        refuse!(b, "DLSS into {label}, which is not a storage image");
    }
    let (Some(src), Some(dst)) = (b.res.images.get(c.color.0), b.res.images.get(c.output.0)) else {
        refuse!(b, "DLSS: a stale image");
    };
    // an alias member's memory may have gone to another image since it was drawn
    let drawn = dst.layout != vk::ImageLayout::UNDEFINED && !matches!(dst.backing, Backing::Alias { .. });
    let instead = stand_in(c, &src.desc, &dst.desc, drawn);
    let (rw, rh) = (c.render_w.max(0) as u32, c.render_h.max(0) as u32);
    let Ngx { evaluate, feature, made_for: [mw, mh, dw, dh], .. } = b.exec.ngx;
    let r = match evaluate {
        Some(_) if rw == 0 || rh == 0 || rw > mw || rh > mh || (output.width, output.height) != (dw, dh) => BAD_SIZE,
        Some(evaluate) if !feature.is_null() => {
            let read = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL;
            record::transition(b, c.color, read, false);
            record::transition(b, c.depth, read, false);
            record::transition(b, c.motion, read, false);
            if !c.exposure.is_null() {
                record::transition(b, c.exposure, read, false);
            }
            record::transition(b, c.output, vk::ImageLayout::GENERAL, true);
            barriers::flush(sh, b, cmd);
            barriers::full_barrier(sh, cmd);
            timing::note_barrier(b);
            let fresh = b.exec.ngx.starts();
            let e = NgxEval {
                cmd,
                color,
                depth,
                motion,
                exposure,
                output,
                jitter_x: c.jitter_x,
                jitter_y: c.jitter_y,
                mv_scale_x: c.mv_scale_x,
                mv_scale_y: c.mv_scale_y,
                render_w: rw,
                render_h: rh,
                pre_exposure: 1.0,
                exposure_scale: 1.0,
                frame_ms: c.frame_ms,
                reset: u32::from(c.reset != 0 || fresh),
                invert_y: 1,
            };
            // SAFETY: `evaluate` is the loaded shim's `cxdlss_evaluate`; the feature lives until `select` names another, which
            // queues every list naming it first; `e` lives across the call and names live images in the layouts just flushed
            // into `cmd`, which is recording on the graphics queue outside any rendering.
            let r = unsafe { evaluate(feature, &e) };
            barriers::full_barrier(sh, cmd);
            timing::note_barrier(b);
            record::written(b, c.output);
            r
        }
        _ => NO_FEATURE,
    };
    if ngx_ok(r) {
        return Ok(Drew::Ngx);
    }
    let n = &mut b.exec.ngx;
    if n.failed == 0 {
        n.failed = r;
    }
    Ok(instead)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::backend::fake::{self, Call, Fake};
    use crate::execute::encode::Encoder;
    use crate::types::{SubmitFlags, UPSCALE_DLSS};
    use alloc::vec::Vec;
    use core::mem::{offset_of, size_of};

    /// `NVSDK_NGX_Result_FAIL_PlatformError`.
    const REFUSED: u32 = 0xBAD0_0002;
    const LOW: [i32; 2] = [960, 540];
    const FULL: [i32; 2] = [1920, 1080];

    unsafe extern "C" fn draws(feature: *mut c_void, e: *const NgxEval) -> u32 {
        // SAFETY: `run` passes a live record.
        fake::note(Call::Evaluate(feature.addr(), unsafe { *e }));
        1
    }

    unsafe extern "C" fn refuses(feature: *mut c_void, e: *const NgxEval) -> u32 {
        // SAFETY: as above.
        unsafe { draws(feature, e) };
        REFUSED
    }

    /// A feature as the shim hands one out: an address, never read here.
    fn feature(n: usize) -> *mut c_void {
        ptr::without_provenance_mut(n)
    }

    /// The images of one upscale, and one more the list clears after it.
    struct Rig {
        f: Fake,
        color: ImageId,
        depth: ImageId,
        motion: ImageId,
        output: ImageId,
        after: ImageId,
    }

    impl Rig {
        /// With a feature selected whose evaluate is `evaluate`, and a colour made for `color` beside sampling.
        fn new(evaluate: NgxEvaluate, color: ImageUse) -> Self {
            let mut f = Fake::new();
            let sampled = ImageUse::SAMPLED;
            let out = sampled | ImageUse::STORAGE | ImageUse::COLOR_TARGET | ImageUse::COPY_DST;
            let color = f.image(Format::Rgba16F, LOW[0], LOW[1], sampled | color, "colour");
            let depth = f.image(Format::D32F, LOW[0], LOW[1], sampled | ImageUse::DEPTH_TARGET, "depth");
            let motion = f.image(Format::Rg16F, LOW[0], LOW[1], sampled | ImageUse::COLOR_TARGET, "motion");
            let output = f.image(Format::Rgba16F, FULL[0], FULL[1], out, "output");
            let after = f.image(Format::Rgba8, 4, 4, ImageUse::COPY_DST, "after");
            let mut r = Self { f, color, depth, motion, output, after };
            r.f.b.exec.ngx.made_for = [LOW[0] as u32, LOW[1] as u32, FULL[0] as u32, FULL[1] as u32];
            r.select(Some(evaluate), 0x40);
            r
        }

        fn select(&mut self, evaluate: Option<NgxEvaluate>, n: usize) {
            assert_eq!(select(&self.f.sh, &mut self.f.b, evaluate, feature(n)), Ok(()));
        }

        /// A frame's list: the upscale, then a clear of `after`.
        fn list(&self, reset: bool) -> Encoder {
            let mut e = Encoder::new();
            e.upscale(UpscaleCmd {
                color: self.color,
                depth: self.depth,
                motion: self.motion,
                output: self.output,
                jitter_x: 0.25,
                mv_scale_x: 1.0,
                mv_scale_y: 1.0,
                render_w: LOW[0],
                render_h: LOW[1],
                frame_ms: 16.0,
                reset: u8::from(reset),
                with: UPSCALE_DLSS,
                ..UpscaleCmd::default()
            });
            e.clear_image(self.after);
            e
        }

        fn submit(&mut self, list: &Encoder) -> Outcome<u64> {
            let bytes = list.bytes().expect("a whole list");
            record::submit(&self.f.sh, &mut self.f.b, bytes, "frame", &[], SubmitFlags::empty())
        }

        /// The frame's list, submitted: the calls it made.
        fn frame(&mut self, reset: bool) -> Vec<Call> {
            let list = self.list(reset);
            let _ = fake::calls();
            assert!(self.submit(&list).is_ok(), "the list was dropped: {}", self.f.b.faults.last_text());
            fake::calls()
        }

        fn image(&self, id: ImageId) -> vk::Image {
            self.f.raw(id).0
        }
    }

    /// The resets of the evaluates among `calls`, in order.
    fn resets(calls: &[Call]) -> Vec<u32> {
        calls.iter().filter_map(|c| if let Call::Evaluate(_, e) = c { Some(e.reset) } else { None }).collect()
    }

    #[test]
    #[cfg(target_pointer_width = "64")]
    fn records_match_the_shims_layout() {
        assert_eq!(size_of::<NgxDevice>(), 40);
        assert_eq!(offset_of!(NgxDevice, gdpa), 32);
        assert_eq!(size_of::<NgxImage>(), 32);
        assert_eq!(offset_of!(NgxImage, view), 8);
        assert_eq!(offset_of!(NgxImage, format), 16);
        assert_eq!(offset_of!(NgxImage, aspect), 28);
        assert_eq!(size_of::<NgxEval>(), 216);
        assert_eq!(offset_of!(NgxEval, color), 8);
        assert_eq!(offset_of!(NgxEval, output), 136);
        assert_eq!(offset_of!(NgxEval, jitter_x), 168);
        assert_eq!(offset_of!(NgxEval, render_w), 184);
        assert_eq!(offset_of!(NgxEval, pre_exposure), 192);
        assert_eq!(offset_of!(NgxEval, reset), 204);
        assert_eq!(offset_of!(NgxEval, invert_y), 208);
    }

    #[test]
    fn a_result_is_a_failure_by_its_top_bits() {
        assert!(ngx_ok(1));
        assert!(!ngx_ok(0xBAD0_0000));
        assert!(!ngx_ok(0xBAD0_0011));
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn an_evaluate_reads_every_input_and_leaves_the_bindings_as_they_were() {
        let mut r = Rig::new(draws, ImageUse::COPY_SRC);
        let calls = r.frame(false);
        let read = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL;
        let new = vk::ImageLayout::UNDEFINED;
        let (color, depth, motion, output, after) =
            (r.image(r.color), r.image(r.depth), r.image(r.motion), r.image(r.output), r.image(r.after));
        // the list's own two binds of the bindless set at its head
        assert_eq!(calls[..2], [Call::Bind(vk::PipelineBindPoint::GRAPHICS), Call::Bind(vk::PipelineBindPoint::COMPUTE)]);
        let moves = [(color, new, read), (depth, new, read), (motion, new, read), (output, new, vk::ImageLayout::GENERAL)];
        assert_eq!(calls[2..4], [Call::Barrier(moves.to_vec(), 0), Call::Barrier(Vec::new(), 1)]);
        let Call::Evaluate(f, e) = &calls[4] else { panic!("{:?}", calls[4]) };
        assert_eq!((*f, e.render_w, e.render_h), (0x40, 960, 540));
        assert_eq!((e.color.image, e.color.view), r.f.raw(r.color));
        assert_eq!((e.depth.format, e.depth.aspect), (vk::Format::D32_SFLOAT, vk::ImageAspectFlags::DEPTH.as_raw()));
        assert_eq!((e.output.image, e.output.width, e.output.height), (output, 1920, 1080));
        assert_eq!(e.exposure, NgxImage::default());
        assert_eq!((e.jitter_x, e.mv_scale_x, e.pre_exposure, e.exposure_scale, e.frame_ms), (0.25, 1.0, 1.0, 1.0, 16.0));
        assert_eq!((e.reset, e.invert_y), (1, 1));
        assert_eq!(
            calls[5..],
            [
                Call::Barrier(Vec::new(), 1),
                Call::Bind(vk::PipelineBindPoint::COMPUTE),
                Call::Bind(vk::PipelineBindPoint::GRAPHICS),
                Call::Barrier([(after, new, vk::ImageLayout::TRANSFER_DST_OPTIMAL)].to_vec(), 0),
                Call::Clear(after),
                Call::Submit(true),
            ]
        );
        assert_eq!(failed(&mut r.f.b, false), 0);
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn a_refused_evaluate_shows_the_colour_and_keeps_its_list() {
        let mut r = Rig::new(refuses, ImageUse::COPY_SRC);
        let calls = r.frame(false);
        assert!(calls.contains(&Call::Blit(r.image(r.color), r.image(r.output), LOW, FULL)), "{calls:?}");
        assert_eq!(calls[calls.len() - 2..], [Call::Clear(r.image(r.after)), Call::Submit(true)]);
        assert_eq!(failed(&mut r.f.b, false), REFUSED);
        assert_eq!(failed(&mut r.f.b, true), REFUSED, "kept until it is forgotten");
        assert_eq!(failed(&mut r.f.b, false), 0);
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn a_refused_evaluate_of_a_colour_no_copy_reads_keeps_its_list_too() {
        let mut r = Rig::new(refuses, ImageUse::empty());
        let (output, after) = (r.image(r.output), r.image(r.after));
        let clears = |calls: &[Call]| -> Vec<vk::Image> {
            calls.iter().filter_map(|c| if let Call::Clear(i) = c { Some(*i) } else { None }).collect()
        };
        let first = r.frame(false);
        assert_eq!(clears(&first), [output, after], "nothing was ever drawn into the output, so it goes black");
        let second = r.frame(false);
        assert_eq!(clears(&second), [after], "the output keeps what it holds");
        assert_eq!((resets(&second).len(), second.last()), (1, Some(&Call::Submit(true))));
        assert!(![first, second].iter().flatten().any(|c| matches!(c, Call::Blit(..))));
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn an_evaluate_ngx_is_not_asked_for_is_stood_in_for() {
        let mut r = Rig::new(draws, ImageUse::COPY_SRC);
        let blit = Call::Blit(r.image(r.color), r.image(r.output), LOW, FULL);
        r.f.b.exec.ngx.made_for[0] -= 1;
        let calls = r.frame(false);
        assert_eq!((resets(&calls).len(), calls.contains(&blit)), (0, true), "past the feature's render width");
        assert_eq!(failed(&mut r.f.b, true), BAD_SIZE);
        r.f.b.exec.ngx.made_for = [960, 540, 1919, 1080];
        assert_eq!((r.frame(false).contains(&blit), failed(&mut r.f.b, true)), (true, BAD_SIZE), "another output size");
        r.select(None, 0);
        assert_eq!((r.frame(false).contains(&blit), failed(&mut r.f.b, true)), (true, NO_FEATURE));
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn a_history_starts_with_its_feature_and_after_a_list_that_never_ran() {
        let mut r = Rig::new(draws, ImageUse::COPY_SRC);
        assert_eq!(resets(&r.frame(false)), [1], "a new feature has no history");
        assert_eq!(resets(&r.frame(false)), [0]);
        assert_eq!(resets(&r.frame(true)), [1], "the frame asked");
        // the queue turns the list away once: it is recorded again, and what NGX counted the first time never ran
        fake::refuse_submits(1);
        assert_eq!(resets(&r.frame(false)), [0, 1]);
        assert_eq!(resets(&r.frame(false)), [0]);
        // and for good: the next frame's has no history to go on either
        fake::refuse_submits(u32::MAX);
        let list = r.list(false);
        assert!(r.submit(&list).is_err());
        fake::refuse_submits(0);
        assert_eq!(resets(&r.frame(false)), [1]);
        r.select(Some(draws), 0x80);
        assert_eq!(resets(&r.frame(false)), [1], "another feature");
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn a_held_list_is_recorded_with_the_feature_it_was_handed_over_under() {
        let mut r = Rig::new(draws, ImageUse::COPY_SRC);
        let list = r.list(false);
        let bytes = list.bytes().expect("a whole list");
        let _ = fake::calls();
        assert_eq!(record::hold_for_present(&r.f.sh, &mut r.f.b, bytes, &[]), Ok(true));
        assert_eq!(fake::calls(), [], "a held list is bytes alone");
        r.select(Some(draws), 0x80);
        let of = |calls: Vec<Call>| calls.into_iter().find_map(|c| if let Call::Evaluate(f, _) = c { Some(f) } else { None });
        assert_eq!(of(fake::calls()), Some(0x40), "queued before the feature changed");
        assert_eq!(of(r.frame(false)), Some(0x80));
    }

    #[test]
    #[cfg_attr(miri, ignore = "the fake device takes the operating system's locks")]
    fn a_creation_says_what_ngx_made_whether_or_not_its_list_ran() {
        unsafe extern "C" fn makes(
            _: vk::CommandBuffer,
            rw: u32,
            rh: u32,
            dw: u32,
            dh: u32,
            mode: i32,
            preset: u32,
            flags: i32,
            out: *mut *mut c_void,
        ) -> u32 {
            fake::note(Call::Create([rw, rh, dw, dh], mode, preset, flags));
            // SAFETY: `create` passes a live out pointer.
            unsafe { out.write(feature(0x77)) };
            1
        }
        unsafe extern "C" fn makes_none(
            _: vk::CommandBuffer,
            _: u32,
            _: u32,
            _: u32,
            _: u32,
            _: i32,
            _: u32,
            _: i32,
            _: *mut *mut c_void,
        ) -> u32 {
            REFUSED
        }
        let mut f = Fake::new();
        let spec = NgxSpec { sizes: [960, 540, 1920, 1080], mode: 1, preset: 11, flags: 11 };
        let mut made = NgxMade::NONE;
        assert_eq!(create(&f.sh, &mut f.b, makes, spec, &mut made), Ok(()));
        assert_eq!((made.feature.addr(), made.result, f.b.exec.ngx.made_for), (0x77, 1, spec.sizes));
        assert!(f.b.exec.ngx.feature.is_null(), "naming it is the caller's");
        assert_eq!(fake::calls(), [Call::Create([960, 540, 1920, 1080], 1, 11, 11), Call::Submit(true)]);
        // NGX made it, but its list never ran: the caller gets it back to release
        fake::refuse_submits(1);
        assert!(create(&f.sh, &mut f.b, makes, spec, &mut made).is_err());
        assert_eq!((made.feature.addr(), made.result), (0x77, 1));
        assert!(create(&f.sh, &mut f.b, makes_none, spec, &mut made).is_err());
        assert_eq!((made.feature.is_null(), made.result), (true, REFUSED));
    }

    #[test]
    fn nothing_that_stands_in_can_be_refused() {
        let out = ImageUse::SAMPLED | ImageUse::STORAGE | ImageUse::COPY_DST;
        let of = |fmt: Format, w, h, usage: ImageUse| ImageDescFfi {
            fmt: fmt as u8,
            usage: usage.bits(),
            w,
            h,
            samples: 1,
            ..Default::default()
        };
        let c = UpscaleCmd { color: ImageId(1), output: ImageId(2), render_w: 960, render_h: 540, ..UpscaleCmd::default() };
        let color = of(Format::Rgba16F, 960, 540, ImageUse::COPY_SRC);
        let output = of(Format::Rgba16F, 1920, 1080, out);
        let Drew::Blit(b) = stand_in(&c, &color, &output, true) else { panic!("a copyable colour is stretched") };
        assert_eq!((b.src, b.dst, b.filter), (c.color, c.output, Filter::Linear as u8));
        assert_eq!((b.from, b.to), (Rect { x: 0, y: 0, w: 960, h: 540 }, Rect { x: 0, y: 0, w: 1920, h: 1080 }));
        // a render size past the colour stays inside it
        let Drew::Blit(b) = stand_in(&UpscaleCmd { render_w: 4000, ..c }, &color, &output, true) else { panic!() };
        assert_eq!((b.from.w, b.from.h), (960, 540));
        let bad = [
            (c, of(Format::Rgba16F, 960, 540, ImageUse::SAMPLED)),
            (c, ImageDescFfi { samples: 4, ..color }),
            (c, of(Format::D32F, 960, 540, ImageUse::COPY_SRC)),
            (UpscaleCmd { render_w: 0, ..c }, color),
            (UpscaleCmd { output: c.color, ..c }, color),
        ];
        for (c, color) in bad {
            assert_eq!(stand_in(&c, &color, &output, true), Drew::Kept);
            assert_eq!(stand_in(&c, &color, &output, false), Drew::Clear(c.output));
        }
        // an output no copy writes keeps what it holds, whatever that is
        let sealed = of(Format::Rgba16F, 1920, 1080, ImageUse::STORAGE);
        assert_eq!((stand_in(&c, &color, &sealed, false), stand_in(&c, &color, &sealed, true)), (Drew::Kept, Drew::Kept));
    }
}
