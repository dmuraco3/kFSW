#![no_std]

use core::arch::wasm32;
use core::cell::UnsafeCell;
use core::hint::black_box;
use core::panic::PanicInfo;
use core::ptr;
use core::slice;

const ABI_VERSION: u32 = 0x0001_0000;
const TLM_SIZE: u32 = 416;
const CMD_SIZE: u32 = 112;

const ERR_INVALID_ARG: i32 = -1;
const ERR_BUFFER_TOO_SMALL: i32 = -4;
const ERR_NO_COMMNET: i32 = -5;
const ERR_STORAGE_FULL: i32 = -6;

const ABORT_UNHANDLED: i32 = 0;
const ABORT_HANDLED: i32 = 1;

const MODE_RAW_ATTITUDE: u32 = 1 << 0;
const MODE_THROTTLE: u32 = 1 << 2;

const STATE_SCHEMA_VER: u32 = 42;
const STATE_BYTES: usize = 16;

// TelemetryFrame offsets (docs/KWASM_ABI.md §4.2)
const TLM_OFF_STRUCT_SIZE: u32 = 0;
const TLM_OFF_ALTITUDE_ASL: u32 = 160;
const TLM_OFF_MASS: u32 = 272;
const TLM_OFF_ACTION_GROUPS: u32 = 404;
const TLM_OFF_STEERING_ERROR_RAD: u32 = 408;

// ControlCommand offsets (docs/KWASM_ABI.md §4.3)
const CMD_OFF_STRUCT_SIZE: u32 = 0;
const CMD_OFF_MODE_FLAGS: u32 = 4;
const CMD_OFF_PITCH: u32 = 8;
const CMD_OFF_YAW: u32 = 12;
const CMD_OFF_ROLL: u32 = 16;
const CMD_OFF_THROTTLE: u32 = 20;
const CMD_OFF_WHEEL_STEER: u32 = 40;
const CMD_OFF_CUSTOM_AG_MASK: u32 = 56;
const CMD_OFF_CUSTOM_AG_VALUES: u32 = 60;
const CMD_OFF_PAD0: u32 = 108;

const HEAP_SIZE: usize = 512 * 1024;
const MANIFEST_JSON: &[u8] = br#"[{"name":"set_gain","summary":"Set gain","args":["f64"]}]"#;

// Compile-time layout assertions matching docs/KWASM_ABI.md §4.2 & §4.3.
#[repr(C)]
struct Vec3d {
    x: f64,
    y: f64,
    z: f64,
}

#[repr(C)]
struct Quatd {
    x: f64,
    y: f64,
    z: f64,
    w: f64,
}

#[repr(C)]
struct TelemetryFrame {
    struct_size: u32,
    tick_count: u32,
    ut: f64,
    met: f64,
    dt: f64,
    pos_eci: Vec3d,
    vel_eci: Vec3d,
    vel_srf: Vec3d,
    attitude_eci: Quatd,
    ang_vel_body: Vec3d,
    altitude_asl: f64,
    altitude_radar: f64,
    latitude: f64,
    longitude: f64,
    apoapsis: f64,
    periapsis: f64,
    time_to_ap: f64,
    time_to_pe: f64,
    inclination: f64,
    eccentricity: f64,
    semi_major_axis: f64,
    lan: f64,
    arg_pe: f64,
    true_anomaly: f64,
    mass: f64,
    max_thrust: f64,
    current_thrust: f64,
    isp: f64,
    dynamic_pressure: f64,
    static_pressure: f64,
    atm_density: f64,
    mach: f64,
    body_mu: f64,
    body_radius: f64,
    electric_charge: f64,
    electric_charge_max: f64,
    commnet_signal: f64,
    main_body_id: i32,
    target_type: u32,
    body_rot_angle: f64,
    current_stage: i32,
    situation: u32,
    flags: u32,
    action_groups: u32,
    steering_error_rad: f64,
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
    assert!(core::mem::size_of::<Vec3d>() == 24);
    assert!(core::mem::size_of::<Quatd>() == 32);
    assert!(core::mem::size_of::<TelemetryFrame>() == TLM_SIZE as usize);
    assert!(core::mem::size_of::<ControlCommand>() == CMD_SIZE as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, struct_size) == TLM_OFF_STRUCT_SIZE as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, altitude_asl) == TLM_OFF_ALTITUDE_ASL as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, mass) == TLM_OFF_MASS as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, action_groups) == TLM_OFF_ACTION_GROUPS as usize);
    assert!(
        core::mem::offset_of!(TelemetryFrame, steering_error_rad)
            == TLM_OFF_STEERING_ERROR_RAD as usize
    );
    assert!(core::mem::offset_of!(ControlCommand, struct_size) == CMD_OFF_STRUCT_SIZE as usize);
    assert!(core::mem::offset_of!(ControlCommand, mode_flags) == CMD_OFF_MODE_FLAGS as usize);
    assert!(core::mem::offset_of!(ControlCommand, pitch) == CMD_OFF_PITCH as usize);
    assert!(core::mem::offset_of!(ControlCommand, yaw) == CMD_OFF_YAW as usize);
    assert!(core::mem::offset_of!(ControlCommand, roll) == CMD_OFF_ROLL as usize);
    assert!(core::mem::offset_of!(ControlCommand, throttle) == CMD_OFF_THROTTLE as usize);
    assert!(core::mem::offset_of!(ControlCommand, wheel_steer) == CMD_OFF_WHEEL_STEER as usize);
    assert!(
        core::mem::offset_of!(ControlCommand, custom_ag_mask) == CMD_OFF_CUSTOM_AG_MASK as usize
    );
    assert!(
        core::mem::offset_of!(ControlCommand, custom_ag_values)
            == CMD_OFF_CUSTOM_AG_VALUES as usize
    );
    assert!(core::mem::offset_of!(ControlCommand, _pad0) == CMD_OFF_PAD0 as usize);
};

struct SyncCell<T>(UnsafeCell<T>);

// SAFETY: WASM guest execution is strictly single-threaded per instance.
unsafe impl<T> Sync for SyncCell<T> {}

#[repr(C, align(16))]
struct Heap([u8; HEAP_SIZE]);

struct GuestState {
    init_count: u32,
    tick_seen: u32,
    gain: f64,
}

static HEAP: SyncCell<Heap> = SyncCell(UnsafeCell::new(Heap([0u8; HEAP_SIZE])));
static HEAP_OFF: SyncCell<usize> = SyncCell(UnsafeCell::new(0));
static STATE: SyncCell<GuestState> = SyncCell(UnsafeCell::new(GuestState {
    init_count: 0,
    tick_seen: 0,
    gain: 2.0,
}));

#[link(wasm_import_module = "env")]
extern "C" {
    fn host_log(level: u32, ptr: u32, len: u32) -> i32;
    fn host_fuel_remaining() -> u64;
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
unsafe fn read_f64(base: u32, offset: u32) -> f64 {
    ptr::read_unaligned((base.wrapping_add(offset)) as *const f64)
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
    unsafe {
        let state = &mut *STATE.0.get();
        state.init_count = state.init_count.wrapping_add(1);
        state.tick_seen = 0;
        state.gain = 2.0;

        let msg = b"init ok";
        host_log(2, msg.as_ptr() as u32, msg.len() as u32);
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

        let mode = read_u32(tlm_ptr, TLM_OFF_ACTION_GROUPS);
        let state = &mut *STATE.0.get();

        match mode {
            0 => {
                // Fast 50 Hz benchmark & normal tick.
                let alt = read_f64(tlm_ptr, TLM_OFF_ALTITUDE_ASL);
                let mass = read_f64(tlm_ptr, TLM_OFF_MASS);
                let err = read_f64(tlm_ptr, TLM_OFF_STEERING_ERROR_RAD);
                let _ = black_box(alt);
                let _ = black_box(mass);

                state.tick_seen = state.tick_seen.wrapping_add(1);
                write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, MODE_RAW_ATTITUDE | MODE_THROTTLE);
                write_f32(cmd_ptr, CMD_OFF_PITCH, (err * state.gain) as f32);
                write_f32(cmd_ptr, CMD_OFF_YAW, -0.25);
                write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.75);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, state.tick_seen);
                0
            }
            1 => {
                // Host import round-trip & fuel remaining check.
                let mut buf = *b"hello from wasm";
                let buf_ptr = buf.as_mut_ptr();
                host_log(2, buf_ptr as u32, buf.len() as u32);

                let ack = [
                    ptr::read_volatile(buf_ptr),
                    ptr::read_volatile(buf_ptr.add(1)),
                    ptr::read_volatile(buf_ptr.add(2)),
                    ptr::read_volatile(buf_ptr.add(3)),
                ];
                let ok = &ack == b"ACK!";

                write_f32(cmd_ptr, CMD_OFF_ROLL, 0.75);
                write_f32(cmd_ptr, CMD_OFF_WHEEL_STEER, 1.0);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, if ok { 0xAA } else { 0xEE });

                let rem = host_fuel_remaining();
                write_u32(
                    cmd_ptr,
                    CMD_OFF_CUSTOM_AG_MASK,
                    if rem > 0 && rem < 2_000_000 { 1 } else { 0 },
                );
                0
            }
            2 => {
                // Infinite loop fuel trap.
                let mut x: u64 = 0;
                loop {
                    x = x.wrapping_add(1);
                    let _ = black_box(x);
                }
            }
            3 => {
                // memory.grow stress across 3x 4-page grows.
                let saved_alt = read_f64(tlm_ptr, TLM_OFF_ALTITUDE_ASL).to_bits();
                let saved_err = read_f64(tlm_ptr, TLM_OFF_STEERING_ERROR_RAD).to_bits();

                let mut local_sentinel: u8 = 0x5A;
                let local_sentinel_ptr = &mut local_sentinel as *mut u8;
                ptr::write_volatile(local_sentinel_ptr, 0x5A);

                let mut grown_sentinel_ptr: *mut u8 = ptr::null_mut();

                let mut i = 0u32;
                while i < 3 {
                    let prev_pages = wasm32::memory_grow(0, 4);
                    if prev_pages == usize::MAX {
                        return ERR_INVALID_ARG;
                    }

                    let page_base = (prev_pages * 65536) as *mut u8;
                    if i == 0 {
                        grown_sentinel_ptr = page_base.add(16);
                        ptr::write_volatile(grown_sentinel_ptr, 0x5A);
                    }

                    let msg = b"grow?";
                    let mut j = 0usize;
                    while j < msg.len() {
                        ptr::write_volatile(page_base.add(j), msg[j]);
                        j += 1;
                    }

                    host_log(2, page_base as u32, msg.len() as u32);

                    let expected = b"GROWN";
                    let mut k = 0usize;
                    while k < expected.len() {
                        if ptr::read_volatile(page_base.add(k)) != expected[k] {
                            return ERR_INVALID_ARG;
                        }
                        k += 1;
                    }

                    i += 1;
                }

                if ptr::read_volatile(local_sentinel_ptr) != 0x5A {
                    return ERR_INVALID_ARG;
                }
                if grown_sentinel_ptr.is_null() || ptr::read_volatile(grown_sentinel_ptr) != 0x5A {
                    return ERR_INVALID_ARG;
                }
                if read_f64(tlm_ptr, TLM_OFF_ALTITUDE_ASL).to_bits() != saved_alt {
                    return ERR_INVALID_ARG;
                }
                if read_f64(tlm_ptr, TLM_OFF_STEERING_ERROR_RAD).to_bits() != saved_err {
                    return ERR_INVALID_ARG;
                }

                let pages_after = wasm32::memory_size(0) as u32;
                write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.5);
                write_f32(cmd_ptr, CMD_OFF_PITCH, 0.25);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, pages_after);
                0
            }
            4 => {
                // Dynamic memory-bomb grow (300 pages = 18.75 MiB > 16 MiB cap).
                let prev = wasm32::memory_grow(0, 300);
                if prev == usize::MAX {
                    return ERR_STORAGE_FULL;
                }
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, wasm32::memory_size(0) as u32);
                0
            }
            5 => {
                // Explicit WASM trap.
                wasm32::unreachable();
            }
            6 => {
                // Negative return fail-safe.
                write_f32(cmd_ptr, CMD_OFF_THROTTLE, 1.0);
                write_u32(cmd_ptr, CMD_OFF_MODE_FLAGS, 0x3F);
                ERR_NO_COMMNET
            }
            7 => {
                // Re-entrancy test.
                let msg = b"reent";
                let rc = host_log(99, msg.as_ptr() as u32, msg.len() as u32);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, rc as u32);
                0
            }
            8 => {
                // Managed callback exception test.
                let msg = b"throw";
                let rc = host_log(98, msg.as_ptr() as u32, msg.len() as u32);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, rc as u32);
                0
            }
            9 => {
                // State verification tick.
                write_f32(cmd_ptr, CMD_OFF_PITCH, state.gain as f32);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, state.tick_seen);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_MASK, state.init_count);
                0
            }
            10 => {
                // Oversized struct_size and _pad0 tamper test.
                write_u32(cmd_ptr, CMD_OFF_STRUCT_SIZE, 999);
                write_u32(cmd_ptr, CMD_OFF_PAD0, 0xDEAD_BEEF);
                write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.5);
                0
            }
            11 => {
                // Quiet host callback round-trip for zero-GC callback benchmark.
                let mut buf = *b"PING";
                let buf_ptr = buf.as_mut_ptr();
                let rc = host_log(2, buf_ptr as u32, buf.len() as u32);
                if rc != 0 {
                    return rc;
                }
                let reply = [
                    ptr::read_volatile(buf_ptr),
                    ptr::read_volatile(buf_ptr.add(1)),
                    ptr::read_volatile(buf_ptr.add(2)),
                    ptr::read_volatile(buf_ptr.add(3)),
                ];
                if &reply != b"PONG" {
                    return ERR_INVALID_ARG;
                }
                state.tick_seen = state.tick_seen.wrapping_add(1);
                write_f32(cmd_ptr, CMD_OFF_THROTTLE, 0.5);
                write_u32(cmd_ptr, CMD_OFF_CUSTOM_AG_VALUES, state.tick_seen);
                0
            }
            _ => ERR_INVALID_ARG,
        }
    }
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

    let cmd = if cmd_len == 0 {
        &[]
    } else {
        unsafe { slice::from_raw_parts(cmd_ptr as *const u8, cmd_len as usize) }
    };

    if cmd.len() >= 5 && &cmd[..5] == b"gain=" {
        let val = match parse_f64(&cmd[5..]) {
            Some(v) => v,
            None => return ERR_INVALID_ARG,
        };
        unsafe {
            (*STATE.0.get()).gain = val;
        }
        let resp = b"ok";
        if (resp_cap as usize) < resp.len() {
            return ERR_BUFFER_TOO_SMALL;
        }
        if resp_ptr == 0 {
            return ERR_INVALID_ARG;
        }
        unsafe {
            ptr::copy_nonoverlapping(resp.as_ptr(), resp_ptr as *mut u8, resp.len());
        }
        return resp.len() as i32;
    }

    let prefix = b"echo:";
    let total = match prefix.len().checked_add(cmd.len()) {
        Some(v) => v,
        None => return ERR_INVALID_ARG,
    };
    if (resp_cap as usize) < total {
        return ERR_BUFFER_TOO_SMALL;
    }
    if resp_ptr == 0 {
        return ERR_INVALID_ARG;
    }
    unsafe {
        let dst = resp_ptr as *mut u8;
        ptr::copy_nonoverlapping(prefix.as_ptr(), dst, prefix.len());
        if !cmd.is_empty() {
            ptr::copy_nonoverlapping(cmd.as_ptr(), dst.add(prefix.len()), cmd.len());
        }
    }
    total as i32
}

#[no_mangle]
pub extern "C" fn kfsw_on_abort(reason_ptr: u32, reason_len: u32) -> i32 {
    if reason_len > 0 && reason_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    let reason = if reason_len == 0 {
        &[]
    } else {
        unsafe { slice::from_raw_parts(reason_ptr as *const u8, reason_len as usize) }
    };

    if reason.len() >= 6 && &reason[..6] == b"handle" {
        ABORT_HANDLED
    } else {
        ABORT_UNHANDLED
    }
}

#[no_mangle]
pub extern "C" fn kfsw_save_state(
    buf_ptr: u32,
    buf_cap: u32,
    out_schema_ver_ptr: u32,
) -> i32 {
    if (buf_cap as usize) < STATE_BYTES {
        return ERR_BUFFER_TOO_SMALL;
    }
    if buf_ptr == 0 || out_schema_ver_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    unsafe {
        let state = &*STATE.0.get();
        ptr::write_unaligned(out_schema_ver_ptr as *mut u32, STATE_SCHEMA_VER);
        let dst = buf_ptr as *mut u8;
        ptr::copy_nonoverlapping(state.init_count.to_le_bytes().as_ptr(), dst, 4);
        ptr::copy_nonoverlapping(state.tick_seen.to_le_bytes().as_ptr(), dst.add(4), 4);
        ptr::copy_nonoverlapping(state.gain.to_le_bytes().as_ptr(), dst.add(8), 8);
    }

    STATE_BYTES as i32
}

#[no_mangle]
pub extern "C" fn kfsw_load_state(buf_ptr: u32, buf_len: u32, schema_ver: u32) -> i32 {
    if schema_ver != STATE_SCHEMA_VER || (buf_len as usize) != STATE_BYTES {
        return ERR_INVALID_ARG;
    }
    if buf_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    unsafe {
        let src = buf_ptr as *const u8;
        let mut init_bytes = [0u8; 4];
        let mut tick_bytes = [0u8; 4];
        let mut gain_bytes = [0u8; 8];
        ptr::copy_nonoverlapping(src, init_bytes.as_mut_ptr(), 4);
        ptr::copy_nonoverlapping(src.add(4), tick_bytes.as_mut_ptr(), 4);
        ptr::copy_nonoverlapping(src.add(8), gain_bytes.as_mut_ptr(), 8);

        let state = &mut *STATE.0.get();
        state.init_count = u32::from_le_bytes(init_bytes);
        state.tick_seen = u32::from_le_bytes(tick_bytes);
        state.gain = f64::from_le_bytes(gain_bytes);
    }

    0
}

fn parse_f64(bytes: &[u8]) -> Option<f64> {
    if bytes.is_empty() {
        return None;
    }

    let mut idx = 0usize;
    let mut neg = false;
    if bytes[idx] == b'-' {
        neg = true;
        idx += 1;
    } else if bytes[idx] == b'+' {
        idx += 1;
    }

    if idx >= bytes.len() {
        return None;
    }

    let mut value = 0.0f64;
    let mut seen_digit = false;
    while idx < bytes.len() && bytes[idx].is_ascii_digit() {
        value = value * 10.0 + (bytes[idx] - b'0') as f64;
        seen_digit = true;
        idx += 1;
    }

    if idx < bytes.len() && bytes[idx] == b'.' {
        idx += 1;
        let mut scale = 0.1f64;
        while idx < bytes.len() && bytes[idx].is_ascii_digit() {
            value += (bytes[idx] - b'0') as f64 * scale;
            scale *= 0.1;
            seen_digit = true;
            idx += 1;
        }
    }

    if !seen_digit || idx != bytes.len() {
        return None;
    }

    Some(if neg { -value } else { value })
}
