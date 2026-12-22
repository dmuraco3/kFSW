#![no_std]

use core::arch::wasm32;
use core::cell::UnsafeCell;
use core::panic::PanicInfo;
use core::ptr;
use core::slice;

const ABI_VERSION: u32 = 0x0001_0000;
const TLM_SIZE: u32 = 416;
const CMD_SIZE: u32 = 112;

const ERR_INVALID_ARG: i32 = -1;
const ERR_BUFFER_TOO_SMALL: i32 = -4;
const ABORT_UNHANDLED: i32 = 0;

const LOG_INFO: u32 = 2;

const MODE_RAW_ATTITUDE: u32 = 1 << 0;
const MODE_THROTTLE: u32 = 1 << 2;
const MODE_TRANSLATION: u32 = 1 << 3;
const MODE_OVERRIDE_SAS: u32 = 1 << 5;

const TOGGLE_RCS: u32 = 1 << 1;

const TLM_OFF_STRUCT_SIZE: u32 = 0;

const CMD_OFF_STRUCT_SIZE: u32 = 0;
const CMD_OFF_MODE_FLAGS: u32 = 4;
const CMD_OFF_PITCH: u32 = 8;
const CMD_OFF_YAW: u32 = 12;
const CMD_OFF_ROLL: u32 = 16;
const CMD_OFF_THROTTLE: u32 = 20;
const CMD_OFF_TRANSLATE_X: u32 = 24;
const CMD_OFF_TRANSLATE_Y: u32 = 28;
const CMD_OFF_TRANSLATE_Z: u32 = 32;
const CMD_OFF_TOGGLE_MASK: u32 = 48;
const CMD_OFF_TOGGLE_VALUES: u32 = 52;

const HEAP_SIZE: usize = 512 * 1024;
const MANIFEST_JSON: &[u8] = br#"[{"name":"test pitch","summary":"Cycle pitch +0.5, 0, -0.5","args":[]},{"name":"test yaw","summary":"Cycle yaw +0.5, 0, -0.5","args":[]},{"name":"test roll","summary":"Cycle roll +0.5, 0, -0.5","args":[]},{"name":"test rcs","summary":"Cycle RCS +X, -X, +Y, -Y, +Z, -Z","args":[]},{"name":"test throttle","summary":"Hold throttle 0.25 for 2s then 0.0","args":[]},{"name":"stop","summary":"Cancel active sign test","args":[]}]"#;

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
    assert!(core::mem::offset_of!(ControlCommand, pitch) == CMD_OFF_PITCH as usize);
    assert!(core::mem::offset_of!(ControlCommand, yaw) == CMD_OFF_YAW as usize);
    assert!(core::mem::offset_of!(ControlCommand, roll) == CMD_OFF_ROLL as usize);
    assert!(core::mem::offset_of!(ControlCommand, throttle) == CMD_OFF_THROTTLE as usize);
    assert!(core::mem::offset_of!(ControlCommand, translate_x) == CMD_OFF_TRANSLATE_X as usize);
    assert!(core::mem::offset_of!(ControlCommand, translate_y) == CMD_OFF_TRANSLATE_Y as usize);
    assert!(core::mem::offset_of!(ControlCommand, translate_z) == CMD_OFF_TRANSLATE_Z as usize);
    assert!(core::mem::offset_of!(ControlCommand, toggle_mask) == CMD_OFF_TOGGLE_MASK as usize);
    assert!(core::mem::offset_of!(ControlCommand, toggle_values) == CMD_OFF_TOGGLE_VALUES as usize);
};

#[derive(Copy, Clone, PartialEq, Eq)]
enum TestMode {
    Idle,
    Pitch,
    Yaw,
    Roll,
    Rcs,
    Throttle,
}

struct SyncCell<T>(UnsafeCell<T>);

// SAFETY: WASM guest execution is strictly single-threaded per instance.
unsafe impl<T> Sync for SyncCell<T> {}

#[repr(C, align(16))]
struct Heap([u8; HEAP_SIZE]);

struct GuestState {
    mode: TestMode,
    phase_tick: u32,
    last_phase: u8,
}

static HEAP: SyncCell<Heap> = SyncCell(UnsafeCell::new(Heap([0u8; HEAP_SIZE])));
static HEAP_OFF: SyncCell<usize> = SyncCell(UnsafeCell::new(0));
static STATE: SyncCell<GuestState> = SyncCell(UnsafeCell::new(GuestState {
    mode: TestMode::Idle,
    phase_tick: 0,
    last_phase: u8::MAX,
}));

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

unsafe fn log_bytes(level: u32, msg: &[u8]) {
    host_log(level, msg.as_ptr() as u32, msg.len() as u32);
}

unsafe fn set_status_bytes(msg: &[u8]) {
    host_set_status(msg.as_ptr() as u32, msg.len() as u32);
}

unsafe fn transition_phase(state: &mut GuestState, phase: u8, log_msg: &[u8], status_msg: &[u8]) {
    if state.last_phase != phase {
        state.last_phase = phase;
        log_bytes(LOG_INFO, log_msg);
        set_status_bytes(status_msg);
    }
}

fn trim_ascii_whitespace(mut bytes: &[u8]) -> &[u8] {
    while let Some((&first, rest)) = bytes.split_first() {
        if first.is_ascii_whitespace() {
            bytes = rest;
        } else {
            break;
        }
    }
    while let Some((&last, rest)) = bytes.split_last() {
        if last.is_ascii_whitespace() {
            bytes = rest;
        } else {
            break;
        }
    }
    bytes
}

fn eq_ignore_ascii_case(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut i = 0;
    while i < a.len() {
        if a[i].to_ascii_lowercase() != b[i].to_ascii_lowercase() {
            return false;
        }
        i += 1;
    }
    true
}

fn write_resp(resp: &[u8], resp_ptr: u32, resp_cap: u32) -> i32 {
    if (resp_cap as usize) < resp.len() {
        return ERR_BUFFER_TOO_SMALL;
    }
    if resp_ptr == 0 {
        return ERR_INVALID_ARG;
    }
    unsafe {
        ptr::copy_nonoverlapping(resp.as_ptr(), resp_ptr as *mut u8, resp.len());
    }
    resp.len() as i32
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
    unsafe {
        let state = &mut *STATE.0.get();
        state.mode = TestMode::Idle;
        state.phase_tick = 0;
        state.last_phase = u8::MAX;

        log_bytes(LOG_INFO, b"launchpad_sign_test initialized");
        set_status_bytes(b"SIGN TEST: idle");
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

        let state = &mut *STATE.0.get();
        let t = state.phase_tick;

        match state.mode {
            TestMode::Idle => {}
            TestMode::Pitch => {
                if t < 75 {
                    transition_phase(state, 0, b"PITCH +0.5 (NOSE UP)", b"SIGN TEST: PITCH +0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_PITCH, 0.5);
                    state.phase_tick = t + 1;
                } else if t < 100 {
                    transition_phase(state, 1, b"PITCH 0.0 (NEUTRAL)", b"SIGN TEST: PITCH 0.0");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_PITCH, 0.0);
                    state.phase_tick = t + 1;
                } else if t < 175 {
                    transition_phase(state, 2, b"PITCH -0.5 (NOSE DOWN)", b"SIGN TEST: PITCH -0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_PITCH, -0.5);
                    state.phase_tick = t + 1;
                } else {
                    state.mode = TestMode::Idle;
                    state.phase_tick = 0;
                    state.last_phase = u8::MAX;
                    log_bytes(LOG_INFO, b"PITCH test complete");
                    set_status_bytes(b"SIGN TEST: idle");
                }
            }
            TestMode::Yaw => {
                if t < 75 {
                    transition_phase(state, 0, b"YAW +0.5 (RIGHT/STBD)", b"SIGN TEST: YAW +0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_YAW, 0.5);
                    state.phase_tick = t + 1;
                } else if t < 100 {
                    transition_phase(state, 1, b"YAW 0.0 (NEUTRAL)", b"SIGN TEST: YAW 0.0");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_YAW, 0.0);
                    state.phase_tick = t + 1;
                } else if t < 175 {
                    transition_phase(state, 2, b"YAW -0.5 (LEFT/PORT)", b"SIGN TEST: YAW -0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_YAW, -0.5);
                    state.phase_tick = t + 1;
                } else {
                    state.mode = TestMode::Idle;
                    state.phase_tick = 0;
                    state.last_phase = u8::MAX;
                    log_bytes(LOG_INFO, b"YAW test complete");
                    set_status_bytes(b"SIGN TEST: idle");
                }
            }
            TestMode::Roll => {
                if t < 75 {
                    transition_phase(state, 0, b"ROLL +0.5 (RIGHT/CW)", b"SIGN TEST: ROLL +0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_ROLL, 0.5);
                    state.phase_tick = t + 1;
                } else if t < 100 {
                    transition_phase(state, 1, b"ROLL 0.0 (NEUTRAL)", b"SIGN TEST: ROLL 0.0");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_ROLL, 0.0);
                    state.phase_tick = t + 1;
                } else if t < 175 {
                    transition_phase(state, 2, b"ROLL -0.5 (LEFT/CCW)", b"SIGN TEST: ROLL -0.5");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_OVERRIDE_SAS | MODE_RAW_ATTITUDE);
                    write_f32(cmd_ptr, CMD_OFF_ROLL, -0.5);
                    state.phase_tick = t + 1;
                } else {
                    state.mode = TestMode::Idle;
                    state.phase_tick = 0;
                    state.last_phase = u8::MAX;
                    log_bytes(LOG_INFO, b"ROLL test complete");
                    set_status_bytes(b"SIGN TEST: idle");
                }
            }
            TestMode::Rcs => {
                if t < 425 {
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_TRANSLATION);
                    write_u32(cmd_ptr, CMD_OFF_TOGGLE_MASK, TOGGLE_RCS);
                    write_u32(cmd_ptr, CMD_OFF_TOGGLE_VALUES, TOGGLE_RCS);

                    if t < 50 {
                        transition_phase(state, 0, b"RCS +X FORE", b"SIGN TEST: RCS +X FORE");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_X, 1.0);
                    } else if t < 75 {
                        transition_phase(state, 1, b"RCS NEUTRAL", b"SIGN TEST: RCS NEUTRAL");
                    } else if t < 125 {
                        transition_phase(state, 2, b"RCS -X AFT", b"SIGN TEST: RCS -X AFT");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_X, -1.0);
                    } else if t < 150 {
                        transition_phase(state, 3, b"RCS NEUTRAL", b"SIGN TEST: RCS NEUTRAL");
                    } else if t < 200 {
                        transition_phase(state, 4, b"RCS +Y STBD", b"SIGN TEST: RCS +Y STBD");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_Y, 1.0);
                    } else if t < 225 {
                        transition_phase(state, 5, b"RCS NEUTRAL", b"SIGN TEST: RCS NEUTRAL");
                    } else if t < 275 {
                        transition_phase(state, 6, b"RCS -Y PORT", b"SIGN TEST: RCS -Y PORT");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_Y, -1.0);
                    } else if t < 300 {
                        transition_phase(state, 7, b"RCS NEUTRAL", b"SIGN TEST: RCS NEUTRAL");
                    } else if t < 350 {
                        transition_phase(state, 8, b"RCS +Z DOWN", b"SIGN TEST: RCS +Z DOWN");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_Z, 1.0);
                    } else if t < 375 {
                        transition_phase(state, 9, b"RCS NEUTRAL", b"SIGN TEST: RCS NEUTRAL");
                    } else {
                        transition_phase(state, 10, b"RCS -Z UP", b"SIGN TEST: RCS -Z UP");
                        write_f32(cmd_ptr, CMD_OFF_TRANSLATE_Z, -1.0);
                    }
                    state.phase_tick = t + 1;
                } else {
                    state.mode = TestMode::Idle;
                    state.phase_tick = 0;
                    state.last_phase = u8::MAX;
                    log_bytes(LOG_INFO, b"RCS test complete");
                    set_status_bytes(b"SIGN TEST: idle");
                }
            }
            TestMode::Throttle => {
                if t < 100 {
                    transition_phase(state, 0, b"THROTTLE 0.25", b"SIGN TEST: THROTTLE 0.25");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_THROTTLE);
                    write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.25);
                    state.phase_tick = t + 1;
                } else if t < 125 {
                    transition_phase(state, 1, b"THROTTLE 0.0 (NEUTRAL)", b"SIGN TEST: THROTTLE 0.0");
                    write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_THROTTLE);
                    write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.0);
                    state.phase_tick = t + 1;
                } else {
                    state.mode = TestMode::Idle;
                    state.phase_tick = 0;
                    state.last_phase = u8::MAX;
                    log_bytes(LOG_INFO, b"THROTTLE test complete");
                    set_status_bytes(b"SIGN TEST: idle");
                }
            }
        }
    }

    0
}

#[no_mangle]
pub extern "C" fn kfsw_get_command_manifest(buf_ptr: u32, buf_cap: u32) -> i32 {
    if (buf_cap as usize) < MANIFEST_JSON.len() {
        return ERR_BUFFER_TOO_SMALL;
    }
    if buf_ptr == 0 {
        return ERR_INVALID_ARG;
    }
    unsafe {
        ptr::copy_nonoverlapping(MANIFEST_JSON.as_ptr(), buf_ptr as *mut u8, MANIFEST_JSON.len());
    }
    MANIFEST_JSON.len() as i32
}

#[no_mangle]
pub extern "C" fn kfsw_on_command(
    cmd_ptr: u32,
    cmd_len: u32,
    resp_ptr: u32,
    resp_cap: u32,
) -> i32 {
    if cmd_len > 0 && cmd_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    let raw_cmd = if cmd_len == 0 {
        &[]
    } else {
        unsafe { slice::from_raw_parts(cmd_ptr as *const u8, cmd_len as usize) }
    };
    let cmd = trim_ascii_whitespace(raw_cmd);

    let (next_mode, resp, is_stop): (Option<TestMode>, &[u8], bool) =
        if eq_ignore_ascii_case(cmd, b"test pitch") {
            (Some(TestMode::Pitch), b"starting pitch test", false)
        } else if eq_ignore_ascii_case(cmd, b"test yaw") {
            (Some(TestMode::Yaw), b"starting yaw test", false)
        } else if eq_ignore_ascii_case(cmd, b"test roll") {
            (Some(TestMode::Roll), b"starting roll test", false)
        } else if eq_ignore_ascii_case(cmd, b"test rcs") {
            (Some(TestMode::Rcs), b"starting rcs test", false)
        } else if eq_ignore_ascii_case(cmd, b"test throttle") {
            (Some(TestMode::Throttle), b"starting throttle test", false)
        } else if eq_ignore_ascii_case(cmd, b"stop") {
            (Some(TestMode::Idle), b"stopped", true)
        } else {
            (None, b"unknown command", false)
        };

    let written = write_resp(resp, resp_ptr, resp_cap);
    if written < 0 {
        return written;
    }

    if let Some(mode) = next_mode {
        unsafe {
            let state = &mut *STATE.0.get();
            state.mode = mode;
            state.phase_tick = 0;
            state.last_phase = u8::MAX;
            if is_stop {
                log_bytes(LOG_INFO, b"SIGN TEST: stopped");
                set_status_bytes(b"SIGN TEST: idle");
            }
        }
    }

    written
}

#[no_mangle]
pub extern "C" fn kfsw_on_abort(_reason_ptr: u32, _reason_len: u32) -> i32 {
    ABORT_UNHANDLED
}
