#![no_std]

use core::arch::wasm32;
use core::cell::UnsafeCell;
use core::panic::PanicInfo;
use core::ptr;

const TLM_SIZE: u32 = 416;
const CMD_SIZE: u32 = 112;
const CMD_OFF_THROTTLE: u32 = 20;
const HEAP_SIZE: usize = 300 * 1024;

struct SyncCell<T>(UnsafeCell<T>);
unsafe impl<T> Sync for SyncCell<T> {}

#[repr(C, align(16))]
struct Heap([u8; HEAP_SIZE]);

static HEAP: SyncCell<Heap> = SyncCell(UnsafeCell::new(Heap([0u8; HEAP_SIZE])));
static HEAP_OFF: SyncCell<usize> = SyncCell(UnsafeCell::new(0));

#[panic_handler]
fn panic(_info: &PanicInfo) -> ! {
    wasm32::unreachable()
}

#[no_mangle]
pub extern "C" fn kfsw_abi_version() -> u32 {
    0x0001_0002
}

#[no_mangle]
pub extern "C" fn kfsw_alloc(size: u32, align: u32) -> u32 {
    let align_usize = if align == 0 { 1usize } else { align as usize };
    if !align_usize.is_power_of_two() {
        return 0;
    }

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
        let new_off = match aligned_off.checked_add(size as usize) {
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
pub extern "C" fn kfsw_free(_ptr: u32, _size: u32, _align: u32) {}

#[no_mangle]
pub extern "C" fn kfsw_init() -> i32 {
    0
}

#[no_mangle]
pub extern "C" fn kfsw_tick(tlm_ptr: u32, cmd_ptr: u32) -> i32 {
    if tlm_ptr == 0 || cmd_ptr == 0 {
        return -1;
    }

    unsafe {
        if ptr::read_unaligned(tlm_ptr as *const u32) != TLM_SIZE {
            return -1;
        }
        if ptr::read_unaligned(cmd_ptr as *const u32) != CMD_SIZE {
            return -1;
        }
        ptr::write_unaligned(cmd_ptr.wrapping_add(CMD_OFF_THROTTLE) as *mut f32, 0.25);
    }

    0
}
