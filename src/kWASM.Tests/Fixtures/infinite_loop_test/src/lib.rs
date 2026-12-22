#![no_std]

use core::arch::wasm32;
use core::cell::UnsafeCell;
use core::hint::black_box;
use core::panic::PanicInfo;
use core::ptr;

const ABI_VERSION: u32 = 0x0001_0000;
const TLM_SIZE: u32 = 416;
const CMD_SIZE: u32 = 112;

const ERR_INVALID_ARG: i32 = -1;
const LOG_WARN: u32 = 3;

const MODE_THROTTLE: u32 = 1 << 2;

const TLM_OFF_STRUCT_SIZE: u32 = 0;
const CMD_OFF_STRUCT_SIZE: u32 = 0;
const CMD_OFF_MODE_FLAGS: u32 = 4;
const CMD_OFF_THROTTLE: u32 = 20;

const HEAP_SIZE: usize = 512 * 1024;

// Compile-time layout assertions matching docs/KWASM_ABI.md §4.3.
#[repr(C)]
struct Quatd {
    x: f64,
    y: f64,
    z: f64,
    w: f64,
}

#[repr(C)]
struct ControlCommand {
    struct_size: u32,
    mode_flags: u32,
    pitch: f32,
    yaw: f32,
    roll: f32,
    throttle: f32,
    translate_x: f32,
    translate_y: f32,
    translate_z: f32,
    wheel_throttle: f32,
    wheel_steer: f32,
    discrete_triggers: u32,
    toggle_mask: u32,
    toggle_values: u32,
    custom_ag_mask: u32,
    custom_ag_values: u32,
    cooked_target_eci: Quatd,
    cooked_max_stopping_time: f32,
    cooked_flags: u32,
    sas_mode: u32,
    _pad0: u32,
}

const _: () = {
    assert!(core::mem::size_of::<ControlCommand>() == CMD_SIZE as usize);
    assert!(core::mem::offset_of!(ControlCommand, struct_size) == CMD_OFF_STRUCT_SIZE as usize);
    assert!(core::mem::offset_of!(ControlCommand, mode_flags) == CMD_OFF_MODE_FLAGS as usize);
    assert!(core::mem::offset_of!(ControlCommand, throttle) == CMD_OFF_THROTTLE as usize);
};

struct SyncCell<T>(UnsafeCell<T>);

// SAFETY: WASM guest execution is strictly single-threaded per instance.
unsafe impl<T> Sync for SyncCell<T> {}

#[repr(C, align(16))]
struct Heap([u8; HEAP_SIZE]);

static HEAP: SyncCell<Heap> = SyncCell(UnsafeCell::new(Heap([0u8; HEAP_SIZE])));
static HEAP_OFF: SyncCell<usize> = SyncCell(UnsafeCell::new(0));

#[link(wasm_import_module = "env")]
extern "C" {
    fn host_log(level: u32, ptr: u32, len: u32) -> i32;
    fn host_set_status(ptr: u32, len: u32) -> i32;
}

#[panic_handler]
fn panic(_info: &PanicInfo) -> ! {
    wasm32::unreachable()
}

#[inline(always)]
unsafe fn read_u32(base: u32, offset: u32) -> u32 {
    ptr::read_unaligned((base.wrapping_add(offset)) as *const u32)
}

#[inline(always)]
unsafe fn write_u32(base: u32, offset: u32, val: u32) {
    ptr::write_unaligned((base.wrapping_add(offset)) as *mut u32, val);
}

#[inline(always)]
unsafe fn write_f32(base: u32, offset: u32, val: f32) {
    ptr::write_unaligned((base.wrapping_add(offset)) as *mut f32, val);
}

#[no_mangle]
pub extern "C" fn kfsw_abi_version() -> u32 {
    ABI_VERSION
}

#[no_mangle]
pub extern "C" fn kfsw_alloc(size: u32, align: u32) -> u32 {
    let align_usize = if align == 0 { 1usize } else { align as usize };
    if !align_usize.is_power_of_two() {
        return 0;
    }

    let size_usize = size as usize;
    unsafe {
        let base = (*HEAP.0.get()).0.as_mut_ptr() as usize;
        let current = *HEAP_OFF.0.get();
        let abs_addr = match base.checked_add(current) {
            Some(v) => v,
            None => return 0,
        };
        let mask = align_usize - 1;
        let aligned_abs = match abs_addr.checked_add(mask) {
            Some(v) => v & !mask,
            None => return 0,
        };
        let aligned_off = aligned_abs - base;
        let new_off = match aligned_off.checked_add(size_usize) {
            Some(v) if v <= HEAP_SIZE => v,
            _ => return 0,
        };

        if aligned_abs == 0 || aligned_abs > u32::MAX as usize {
            return 0;
        }

        *HEAP_OFF.0.get() = new_off;
        aligned_abs as u32
    }
}

#[no_mangle]
pub extern "C" fn kfsw_free(_ptr: u32, _size: u32, _align: u32) {
    // Bump allocator no-op.
}

#[no_mangle]
pub extern "C" fn kfsw_init() -> i32 {
    let msg = b"infinite_loop_test initialized";
    let status = b"LOOP TEST: armed";
    unsafe {
        host_log(LOG_WARN, msg.as_ptr() as u32, msg.len() as u32);
        host_set_status(status.as_ptr() as u32, status.len() as u32);
    }
    0
}

#[no_mangle]
pub extern "C" fn kfsw_tick(tlm_ptr: u32, cmd_ptr: u32) -> i32 {
    if tlm_ptr == 0 || cmd_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    unsafe {
        if read_u32(tlm_ptr, TLM_OFF_STRUCT_SIZE) != TLM_SIZE {
            return ERR_INVALID_ARG;
        }
        if read_u32(cmd_ptr, CMD_OFF_STRUCT_SIZE) != CMD_SIZE {
            return ERR_INVALID_ARG;
        }

        let msg = b"infinite_loop_test: entering intentional infinite loop...";
        let status = b"LOOPING...";
        host_log(LOG_WARN, msg.as_ptr() as u32, msg.len() as u32);
        host_set_status(status.as_ptr() as u32, status.len() as u32);

        // Intentionally command full throttle before looping so host tests verify fail-safe zeroing.
        write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_THROTTLE);
        write_f32(cmd_ptr, CMD_OFF_THROTTLE, 1.0);
    }

    let mut x: u64 = 0;
    loop {
        let _ = black_box(x);
        x = x.wrapping_add(1);
    }
}
