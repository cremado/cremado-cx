//! A device with no driver behind it, for tests of what recording a list asks of one. Every submit is run at once, VMA has no
//! room for a staging block, and the calls worth reading are kept in order ([`calls`]). An entry point not written here is
//! ash's own stand-in for a missing one, which ends the test naming it.

use alloc::string::String;
use alloc::sync::Arc;
use alloc::vec::Vec;
use core::cell::RefCell;
use core::ffi::{c_char, c_void, CStr};
use core::mem::size_of;
use core::ptr::{self, NonNull};
use core::sync::atomic::{AtomicBool, AtomicU32};

use arrayvec::ArrayString;
use ash::vk::{self, Handle};
use cx_host::platform::sync::SpinMutex;
use cx_host::platform::thread::OsLock;

use super::{Backend, Gpu, Shared};
use crate::device::open::{ExtFns, QueueRef, Queues};
use crate::device::probe::{DeviceProps, Probe};
use crate::device::sync::Lane;
use crate::error::FaultLog;
use crate::execute::ngx::NgxEval;
use crate::resources::images::{Backing, VkImg};
use crate::toolchain::vma::{AllocInfo, Allocation, Allocator, VmaFns};
use crate::types::{DeviceCaps, DeviceFeatures, Format, ImageDescFfi, ImageId, ImageKind, ImageUse, OpenParams};
use crate::{device, execute, pipeline, resources};

/// One call the driver, or a stand-in for `cx_dlss.dll`, was asked to make.
#[derive(Clone, Debug, PartialEq)]
pub(crate) enum Call {
    /// `vkCmdPipelineBarrier2`: each image's move, and how many memory barriers came with them.
    Barrier(Vec<(vk::Image, vk::ImageLayout, vk::ImageLayout)>, u32),
    /// `vkCmdBindDescriptorSets`.
    Bind(vk::PipelineBindPoint),
    /// `vkCmdBlitImage` of one region: the images, and the far corner of each rectangle (the near ones are the origin).
    Blit(vk::Image, vk::Image, [i32; 2], [i32; 2]),
    /// `vkCmdClearColorImage`.
    Clear(vk::Image),
    /// `cxdlss_evaluate`: the feature's address and its terms.
    Evaluate(usize, NgxEval),
    /// `cxdlss_create`: the sizes, the mode, the preset and the flags.
    Create([u32; 4], i32, u32, i32),
    /// `vkQueueSubmit2`, and whether it was let through.
    Submit(bool),
}

struct Driver {
    calls: Vec<Call>,
    /// Submits to turn away before the next one passes.
    refuse: u32,
    /// The value the last submit signalled.
    done: u64,
    /// The last handle given out.
    handle: u64,
}

impl Driver {
    const fn new() -> Self {
        Self { calls: Vec::new(), refuse: 0, done: 0, handle: 0 }
    }
}

std::thread_local! {
    static DRIVER: RefCell<Driver> = const { RefCell::new(Driver::new()) };
}

/// Keeps `c` as the next call made on this thread.
pub(crate) fn note(c: Call) {
    DRIVER.with_borrow_mut(|d| d.calls.push(c));
}

/// The calls made on this thread since the last ask.
pub(crate) fn calls() -> Vec<Call> {
    DRIVER.with_borrow_mut(|d| core::mem::take(&mut d.calls))
}

/// Turns the next `n` submits away.
pub(crate) fn refuse_submits(n: u32) {
    DRIVER.with_borrow_mut(|d| d.refuse = n);
}

fn next_handle() -> u64 {
    DRIVER.with_borrow_mut(|d| {
        d.handle += 1;
        d.handle
    })
}

/// The device, and its game-thread state.
pub(crate) struct Fake {
    pub(crate) sh: Shared,
    pub(crate) b: Backend,
}

impl Fake {
    /// Opened as `Device::create` leaves it, with a graphics queue alone; the thread's calls start over.
    pub(crate) fn new() -> Self {
        DRIVER.with_borrow_mut(|d| *d = Driver::new());
        let gpu = gpu();
        let graphics = Arc::new(OsLock::new());
        let interlude = device::interlude::Interlude::new(&gpu, graphics.clone());
        let sh = Shared {
            gpu,
            jobs: SpinMutex::new(pipeline::jobs::JobBook::new()),
            warm: SpinMutex::new(execute::upscale::WarmSlot::new()),
            crumb: device::fault::Crumb::new(),
            lost: AtomicBool::new(false),
            graphics,
            interlude,
            workers: AtomicU32::new(0),
            closing: AtomicBool::new(false),
            misuse: AtomicU32::new(0),
        };
        let mut b = Backend {
            dev: device::DeviceState::new(),
            res: resources::ResourceState::new(),
            pipe: pipeline::PipelineState::new(),
            exec: execute::ExecState::new(),
            faults: FaultLog::new(),
            closed: false,
        };
        b.dev.sync.sems[Lane::Graphics.index()] = vk::Semaphore::from_raw(next_handle());
        b.res.bindless.set = vk::DescriptorSet::from_raw(next_handle());
        Self { sh, b }
    }

    /// A 2D image nothing was drawn into yet.
    pub(crate) fn image(&mut self, fmt: Format, w: i32, h: i32, usage: ImageUse, label: &str) -> ImageId {
        let desc = ImageDescFfi {
            kind: ImageKind::Tex2D as u8,
            fmt: fmt as u8,
            usage: usage.bits(),
            w,
            h,
            d: 1,
            mips: 1,
            layers: 1,
            samples: 1,
        };
        ImageId(self.b.res.images.add(VkImg {
            image: vk::Image::from_raw(next_handle()),
            backing: Backing::Own(Allocation(NonNull::dangling())),
            info: AllocInfo { memory_type: 0, memory: vk::DeviceMemory::null(), offset: 0, size: 0, mapped: ptr::null_mut() },
            desc,
            view: vk::ImageView::from_raw(next_handle()),
            layer_views: Vec::new(),
            layout: vk::ImageLayout::UNDEFINED,
            top_down: false,
            moves: 0,
            label: String::from(label),
            last_use: 0,
        }))
    }

    /// The Vulkan image and view of `id`; null for a stale one.
    pub(crate) fn raw(&self, id: ImageId) -> (vk::Image, vk::ImageView) {
        self.b.res.images.get(id.0).map_or((vk::Image::null(), vk::ImageView::null()), |i| (i.image, i.view))
    }
}

/// An entry point as a loader answers for it, its signature checked against ash's.
macro_rules! entry {
    ($pfn:ident, $f:ident) => {{
        let f: vk::$pfn = $f;
        f as *const c_void
    }};
}

fn device_entry(name: &CStr) -> *const c_void {
    match name.to_bytes() {
        b"vkCreateCommandPool" => entry!(PFN_vkCreateCommandPool, create_command_pool),
        b"vkAllocateCommandBuffers" => entry!(PFN_vkAllocateCommandBuffers, allocate_command_buffers),
        b"vkResetCommandPool" => entry!(PFN_vkResetCommandPool, reset_command_pool),
        b"vkBeginCommandBuffer" => entry!(PFN_vkBeginCommandBuffer, begin_command_buffer),
        b"vkEndCommandBuffer" => entry!(PFN_vkEndCommandBuffer, end_command_buffer),
        b"vkQueueSubmit2" => entry!(PFN_vkQueueSubmit2, queue_submit2),
        b"vkGetSemaphoreCounterValue" => entry!(PFN_vkGetSemaphoreCounterValue, semaphore_counter_value),
        b"vkWaitSemaphores" => entry!(PFN_vkWaitSemaphores, wait_semaphores),
        b"vkCmdPipelineBarrier2" => entry!(PFN_vkCmdPipelineBarrier2, pipeline_barrier2),
        b"vkCmdBindDescriptorSets" => entry!(PFN_vkCmdBindDescriptorSets, bind_descriptor_sets),
        b"vkCmdBlitImage" => entry!(PFN_vkCmdBlitImage, blit_image),
        b"vkCmdClearColorImage" => entry!(PFN_vkCmdClearColorImage, clear_color_image),
        _ => ptr::null(),
    }
}

fn gpu() -> Gpu {
    unsafe extern "system" fn nothing(_: vk::Instance, _: *const c_char) -> vk::PFN_vkVoidFunction {
        None
    }
    // SAFETY: each table is loaded from entry points of the right signature (`entry!`), and answers its own stand-in for the
    // rest; no handle here reaches a driver.
    let (entry, instance, device) = unsafe {
        (
            ash::Entry::from_static_fn(ash::StaticFn { get_instance_proc_addr: nothing }),
            ash::Instance::load_with(|_| ptr::null(), vk::Instance::from_raw(next_handle())),
            ash::Device::load_with(device_entry, vk::Device::from_raw(next_handle())),
        )
    };
    Gpu {
        entry,
        instance,
        phys: vk::PhysicalDevice::from_raw(next_handle()),
        device,
        queues: Queues {
            graphics: QueueRef { queue: vk::Queue::from_raw(next_handle()), family: 0 },
            async_compute: None,
            transfer: None,
            present: None,
        },
        ext: ExtFns {
            surface: None,
            #[cfg(not(windows))]
            xlib_surface: None,
            #[cfg(windows)]
            win32_surface: None,
            swapchain: None,
            debug_utils_instance: None,
            debug_utils: None,
            messenger: vk::DebugUtilsMessengerEXT::null(),
            eds3: None,
            mesh: None,
            device_fault: None,
            low_latency2: None,
            nv_timings: false,
            anti_lag: None,
            gpl: false,
        },
        vma: vma(),
        props: DeviceProps {
            probe: Probe { vendor_id: 0, device_id: 0, name: ArrayString::new_const(), driver: ArrayString::new_const() },
            limits: vk::PhysicalDeviceLimits::default(),
            memory: vk::PhysicalDeviceMemoryProperties::default(),
            extensions: Vec::new(),
            family: 0,
            queue_families: Vec::new(),
            has: vk::PhysicalDeviceFeatures::default(),
            viewport_index: false,
            scalar_block_layout: false,
            lazy_memory: false,
            mesh_refusal: None,
            coarse_shading: 1,
            instance_exts: Vec::new(),
            device_exts: Vec::new(),
            ngx_refusal: None,
            asked: OpenParams::default(),
        },
        caps: DeviceCaps::default(),
        features: DeviceFeatures::default(),
        mesh_stages: 0,
    }
}

/// A VMA with no room for a buffer; a test that asks it for anything else ends there.
fn vma() -> Allocator {
    unsafe extern "C" fn unwritten() {
        panic!("a test reached a VMA call the fake device does not answer");
    }
    unsafe extern "C" fn no_buffer(
        _: *mut c_void,
        _: *const vk::BufferCreateInfo<'static>,
        _: *const c_void,
        _: *mut vk::Buffer,
        _: *mut *mut c_void,
        _: *mut c_void,
    ) -> vk::Result {
        vk::Result::ERROR_OUT_OF_DEVICE_MEMORY
    }
    static FNS: std::sync::OnceLock<VmaFns> = std::sync::OnceLock::new();
    let fns = FNS.get_or_init(|| {
        const N: usize = size_of::<VmaFns>() / size_of::<unsafe extern "C" fn()>();
        // SAFETY: `VmaFns` is C function pointers and nothing else, as many as fit its size; `unwritten` ends the process
        // whatever it is passed.
        let all: VmaFns = unsafe { core::mem::transmute_copy(&[unwritten as unsafe extern "C" fn(); N]) };
        VmaFns { create_buffer: no_buffer, ..all }
    });
    Allocator { raw: NonNull::dangling(), fns }
}

// ---- the entry points ----

unsafe extern "system" fn create_command_pool(
    _: vk::Device,
    _: *const vk::CommandPoolCreateInfo<'_>,
    _: *const vk::AllocationCallbacks<'_>,
    out: *mut vk::CommandPool,
) -> vk::Result {
    // SAFETY: ash passes a live out pointer.
    unsafe { out.write(vk::CommandPool::from_raw(next_handle())) };
    vk::Result::SUCCESS
}

unsafe extern "system" fn allocate_command_buffers(
    _: vk::Device,
    info: *const vk::CommandBufferAllocateInfo<'_>,
    out: *mut vk::CommandBuffer,
) -> vk::Result {
    // SAFETY: ash passes a live create info, and room for the count it names.
    unsafe {
        for i in 0..(*info).command_buffer_count as usize {
            out.add(i).write(vk::CommandBuffer::from_raw(next_handle()));
        }
    }
    vk::Result::SUCCESS
}

unsafe extern "system" fn reset_command_pool(_: vk::Device, _: vk::CommandPool, _: vk::CommandPoolResetFlags) -> vk::Result {
    vk::Result::SUCCESS
}

unsafe extern "system" fn begin_command_buffer(_: vk::CommandBuffer, _: *const vk::CommandBufferBeginInfo<'_>) -> vk::Result {
    vk::Result::SUCCESS
}

unsafe extern "system" fn end_command_buffer(_: vk::CommandBuffer) -> vk::Result {
    vk::Result::SUCCESS
}

unsafe extern "system" fn queue_submit2(_: vk::Queue, _: u32, infos: *const vk::SubmitInfo2<'_>, _: vk::Fence) -> vk::Result {
    // SAFETY: the backend submits one info at a time, whose signal array it keeps alive across the call.
    let value = unsafe {
        let i = &*infos;
        (0..i.signal_semaphore_info_count as usize).map(|k| (*i.p_signal_semaphore_infos.add(k)).value).max()
    };
    let passes = DRIVER.with_borrow_mut(|d| {
        let passes = d.refuse == 0;
        d.refuse = d.refuse.saturating_sub(1);
        if passes {
            d.done = d.done.max(value.unwrap_or(0));
        }
        passes
    });
    note(Call::Submit(passes));
    if passes { vk::Result::SUCCESS } else { vk::Result::ERROR_OUT_OF_HOST_MEMORY }
}

unsafe extern "system" fn semaphore_counter_value(_: vk::Device, _: vk::Semaphore, out: *mut u64) -> vk::Result {
    // SAFETY: ash passes a live out pointer.
    unsafe { out.write(DRIVER.with_borrow(|d| d.done)) };
    vk::Result::SUCCESS
}

unsafe extern "system" fn wait_semaphores(_: vk::Device, _: *const vk::SemaphoreWaitInfo<'_>, _: u64) -> vk::Result {
    vk::Result::SUCCESS
}

unsafe extern "system" fn pipeline_barrier2(_: vk::CommandBuffer, info: *const vk::DependencyInfo<'_>) {
    // SAFETY: the recorder keeps the info and its arrays alive across the call.
    let (moves, memory) = unsafe {
        let i = &*info;
        let moves = (0..i.image_memory_barrier_count as usize).map(|k| {
            let m = &*i.p_image_memory_barriers.add(k);
            (m.image, m.old_layout, m.new_layout)
        });
        (moves.collect(), i.memory_barrier_count)
    };
    note(Call::Barrier(moves, memory));
}

unsafe extern "system" fn bind_descriptor_sets(
    _: vk::CommandBuffer,
    point: vk::PipelineBindPoint,
    _: vk::PipelineLayout,
    _: u32,
    _: u32,
    _: *const vk::DescriptorSet,
    _: u32,
    _: *const u32,
) {
    note(Call::Bind(point));
}

unsafe extern "system" fn blit_image(
    _: vk::CommandBuffer,
    src: vk::Image,
    _: vk::ImageLayout,
    dst: vk::Image,
    _: vk::ImageLayout,
    _: u32,
    regions: *const vk::ImageBlit,
    _: vk::Filter,
) {
    // SAFETY: the recorder blits one region, alive across the call.
    let r = unsafe { &*regions };
    note(Call::Blit(src, dst, [r.src_offsets[1].x, r.src_offsets[1].y], [r.dst_offsets[1].x, r.dst_offsets[1].y]));
}

unsafe extern "system" fn clear_color_image(
    _: vk::CommandBuffer,
    image: vk::Image,
    _: vk::ImageLayout,
    _: *const vk::ClearColorValue,
    _: u32,
    _: *const vk::ImageSubresourceRange,
) {
    note(Call::Clear(image));
}
