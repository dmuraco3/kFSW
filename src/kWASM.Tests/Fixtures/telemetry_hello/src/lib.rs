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

const STATE_SCHEMA_VER: u32 = 2;
const STATE_BYTES: usize = 32;

const HEAP_SIZE: usize = 512 * 1024;
const MANIFEST_JSON: &[u8] =
    br#"[{"name":"ping","summary":"Increment ping counter and reply with pong","args":[]},{"name":"info","summary":"Show latest telemetry and ping summary","args":[]}]"#;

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

const TLM_OFF_STRUCT_SIZE: u32 = 0;
const TLM_OFF_VEL_SRF: u32 = 80;
const TLM_OFF_ALTITUDE_ASL: u32 = 160;
const TLM_OFF_CURRENT_STAGE: u32 = 392;
const TLM_OFF_SITUATION: u32 = 396;
const CMD_OFF_STRUCT_SIZE: u32 = 0;

const _: () = {
    assert!(core::mem::size_of::<Vec3d>() == 24);
    assert!(core::mem::size_of::<Quatd>() == 32);
    assert!(core::mem::size_of::<TelemetryFrame>() == TLM_SIZE as usize);
    assert!(core::mem::size_of::<ControlCommand>() == CMD_SIZE as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, struct_size) == TLM_OFF_STRUCT_SIZE as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, vel_srf) == TLM_OFF_VEL_SRF as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, altitude_asl) == TLM_OFF_ALTITUDE_ASL as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, current_stage) == TLM_OFF_CURRENT_STAGE as usize);
    assert!(core::mem::offset_of!(TelemetryFrame, situation) == TLM_OFF_SITUATION as usize);
    assert!(core::mem::offset_of!(ControlCommand, struct_size) == CMD_OFF_STRUCT_SIZE as usize);
};

struct SyncCell<T>(UnsafeCell<T>);

// SAFETY: WASM guest execution is strictly single-threaded per instance.
unsafe impl<T> Sync for SyncCell<T> {}

#[repr(C, align(16))]
struct Heap([u8; HEAP_SIZE]);

struct GuestState {
    tick_count: u32,
    ping_count: u32,
    last_alt_m: i64,
    last_vel_ms: i64,
    last_situation: u32,
    last_stage: i32,
}

static HEAP: SyncCell<Heap> = SyncCell(UnsafeCell::new(Heap([0u8; HEAP_SIZE])));
static HEAP_OFF: SyncCell<usize> = SyncCell(UnsafeCell::new(0));
static STATE: SyncCell<GuestState> = SyncCell(UnsafeCell::new(GuestState {
    tick_count: 0,
    ping_count: 0,
    last_alt_m: 0,
    last_vel_ms: 0,
    last_situation: 0,
    last_stage: 0,
}));

#[link(wasm_import_module = "env")]
extern "C" {
    fn host_log(level: u32, ptr: u32, len: u32) -> i32;
    fn host_set_status(ptr: u32, len: u32) -> i32;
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
unsafe fn read_i32(base: u32, offset: u32) -> i32 {
    ptr::read_unaligned((base.wrapping_add(offset)) as *const i32)
}

#[inline(always)]
unsafe fn read_f64(base: u32, offset: u32) -> f64 {
    ptr::read_unaligned((base.wrapping_add(offset)) as *const f64)
}

struct BufWriter<'a> {
    buf: &'a mut [u8],
    len: usize,
}

impl<'a> BufWriter<'a> {
    fn new(buf: &'a mut [u8]) -> Self {
        Self { buf, len: 0 }
    }

    fn push_bytes(&mut self, bytes: &[u8]) {
        let avail = self.buf.len().saturating_sub(self.len);
        let mut n = if bytes.len() < avail { bytes.len() } else { avail };
        if n < bytes.len() {
            // Back up to avoid splitting a multi-byte UTF-8 sequence.
            while n > 0 && (bytes[n] & 0xC0) == 0x80 {
                n -= 1;
            }
        }
        if n > 0 {
            self.buf[self.len..self.len + n].copy_from_slice(&bytes[..n]);
            self.len += n;
        }
    }

    fn push_u64(&mut self, mut v: u64) {
        let mut tmp = [0u8; 20];
        let mut idx = tmp.len();
        if v == 0 {
            self.push_bytes(b"0");
            return;
        }
        while v > 0 {
            idx -= 1;
            tmp[idx] = b'0' + (v % 10) as u8;
            v /= 10;
        }
        self.push_bytes(&tmp[idx..]);
    }

    fn push_i64(&mut self, v: i64) {
        if v < 0 {
            self.push_bytes(b"-");
            self.push_u64(v.unsigned_abs());
        } else {
            self.push_u64(v as u64);
        }
    }

    fn as_bytes(&self) -> &[u8] {
        &self.buf[..self.len]
    }
}

fn sqrt_f64(x: f64) -> f64 {
    if !x.is_finite() || x <= 0.0 {
        return 0.0;
    }
    let mut g = f64::from_bits((x.to_bits() >> 1) + (0x3FF0_0000_0000_0000u64 >> 1));
    let mut i = 0;
    while i < 5 {
        g = 0.5 * (g + x / g);
        i += 1;
    }
    g
}

fn f64_to_i64_saturating(v: f64) -> i64 {
    if !v.is_finite() {
        return 0;
    }
    if v >= 9.0e15 {
        return 9_000_000_000_000_000;
    }
    if v <= -9.0e15 {
        return -9_000_000_000_000_000;
    }
    v as i64
}

fn situation_name(sit: u32) -> &'static [u8] {
    match sit {
        0 => b"PRELAUNCH",
        1 => b"LANDED",
        2 => b"SPLASHED",
        3 => b"FLYING",
        4 => b"SUB_ORBITAL",
        5 => b"ORBITING",
        6 => b"ESCAPING",
        7 => b"DOCKED",
        _ => b"UNKNOWN",
    }
}

fn format_telemetry_line(state: &GuestState, buf: &mut [u8]) -> usize {
    let mut w = BufWriter::new(buf);
    w.push_bytes(b"t=");
    w.push_u64(state.tick_count as u64);
    w.push_bytes(b" alt=");
    w.push_i64(state.last_alt_m);
    w.push_bytes(b"m vel=");
    w.push_i64(state.last_vel_ms);
    w.push_bytes(b"m/s sit=");
    w.push_bytes(situation_name(state.last_situation));
    w.push_bytes(b" stg=");
    w.push_i64(state.last_stage as i64);
    w.len
}

fn format_status_line(state: &GuestState, buf: &mut [u8]) -> usize {
    let mut w = BufWriter::new(buf);
    w.push_bytes(b"T");
    w.push_u64(state.tick_count as u64);
    w.push_bytes(b" ALT ");
    w.push_i64(state.last_alt_m);
    w.push_bytes(b"m V ");
    w.push_i64(state.last_vel_ms);
    w.push_bytes(b"m/s PINGS ");
    w.push_u64(state.ping_count as u64);
    w.len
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

unsafe fn log_bytes(level: u32, msg: &[u8]) {
    host_log(level, msg.as_ptr() as u32, msg.len() as u32);
}

unsafe fn set_status_bytes(msg: &[u8]) {
    host_set_status(msg.as_ptr() as u32, msg.len() as u32);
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
        state.tick_count = 0;
        state.ping_count = 0;
        state.last_alt_m = 0;
        state.last_vel_ms = 0;
        state.last_situation = 0;
        state.last_stage = 0;

        log_bytes(LOG_INFO, b"telemetry_hello initialized");
        set_status_bytes(b"HELLO: waiting");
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
        state.tick_count = state.tick_count.wrapping_add(1);

        let alt = read_f64(tlm_ptr, TLM_OFF_ALTITUDE_ASL);
        let vx = read_f64(tlm_ptr, TLM_OFF_VEL_SRF);
        let vy = read_f64(tlm_ptr, TLM_OFF_VEL_SRF + 8);
        let vz = read_f64(tlm_ptr, TLM_OFF_VEL_SRF + 16);
        let speed = sqrt_f64(vx * vx + vy * vy + vz * vz);
        let stage = read_i32(tlm_ptr, TLM_OFF_CURRENT_STAGE);
        let situation = read_u32(tlm_ptr, TLM_OFF_SITUATION);

        state.last_alt_m = f64_to_i64_saturating(alt);
        state.last_vel_ms = f64_to_i64_saturating(speed);
        state.last_stage = stage;
        state.last_situation = situation;

        if state.tick_count == 1 || state.tick_count % 50 == 0 {
            let _fuel = host_fuel_remaining();

            let mut log_buf = [0u8; 160];
            let log_len = format_telemetry_line(state, &mut log_buf);
            log_bytes(LOG_INFO, &log_buf[..log_len]);

            let mut status_buf = [0u8; 128];
            let status_len = format_status_line(state, &mut status_buf);
            set_status_bytes(&status_buf[..status_len]);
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

    let mut out_buf = [0u8; 256];
    let mut w = BufWriter::new(&mut out_buf);

    let mut is_ping = false;
    let mut next_ping = 0u32;

    unsafe {
        let state = &*STATE.0.get();
        if eq_ignore_ascii_case(cmd, b"ping") {
            is_ping = true;
            next_ping = state.ping_count.wrapping_add(1);
            w.push_bytes(b"pong (count=");
            w.push_u64(next_ping as u64);
            w.push_bytes(b")");
        } else if eq_ignore_ascii_case(cmd, b"info") {
            let fuel = host_fuel_remaining();
            w.push_bytes(b"t=");
            w.push_u64(state.tick_count as u64);
            w.push_bytes(b" alt=");
            w.push_i64(state.last_alt_m);
            w.push_bytes(b"m vel=");
            w.push_i64(state.last_vel_ms);
            w.push_bytes(b"m/s sit=");
            w.push_bytes(situation_name(state.last_situation));
            w.push_bytes(b" stg=");
            w.push_i64(state.last_stage as i64);
            w.push_bytes(b" pings=");
            w.push_u64(state.ping_count as u64);
            w.push_bytes(b" fuel=");
            w.push_u64(fuel);
        } else {
            w.push_bytes(b"unknown command: ");
            w.push_bytes(cmd);
        }
    }

    let resp = w.as_bytes();
    if (resp_cap as usize) < resp.len() {
        return ERR_BUFFER_TOO_SMALL;
    }
    if resp_ptr == 0 {
        return ERR_INVALID_ARG;
    }

    unsafe {
        if is_ping {
            let state = &mut *STATE.0.get();
            state.ping_count = next_ping;

            let mut status_buf = [0u8; 128];
            let status_len = format_status_line(state, &mut status_buf);
            set_status_bytes(&status_buf[..status_len]);
        }
        ptr::copy_nonoverlapping(resp.as_ptr(), resp_ptr as *mut u8, resp.len());
    }
    resp.len() as i32
}

#[no_mangle]
pub extern "C" fn kfsw_on_abort(_reason_ptr: u32, _reason_len: u32) -> i32 {
    ABORT_UNHANDLED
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
        ptr::copy_nonoverlapping(state.tick_count.to_le_bytes().as_ptr(), dst, 4);
        ptr::copy_nonoverlapping(state.ping_count.to_le_bytes().as_ptr(), dst.add(4), 4);
        ptr::copy_nonoverlapping(state.last_alt_m.to_le_bytes().as_ptr(), dst.add(8), 8);
        ptr::copy_nonoverlapping(state.last_vel_ms.to_le_bytes().as_ptr(), dst.add(16), 8);
        ptr::copy_nonoverlapping(state.last_situation.to_le_bytes().as_ptr(), dst.add(24), 4);
        ptr::copy_nonoverlapping(state.last_stage.to_le_bytes().as_ptr(), dst.add(28), 4);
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
        let mut tick_bytes = [0u8; 4];
        let mut ping_bytes = [0u8; 4];
        let mut alt_bytes = [0u8; 8];
        let mut vel_bytes = [0u8; 8];
        let mut sit_bytes = [0u8; 4];
        let mut stage_bytes = [0u8; 4];
        ptr::copy_nonoverlapping(src, tick_bytes.as_mut_ptr(), 4);
        ptr::copy_nonoverlapping(src.add(4), ping_bytes.as_mut_ptr(), 4);
        ptr::copy_nonoverlapping(src.add(8), alt_bytes.as_mut_ptr(), 8);
        ptr::copy_nonoverlapping(src.add(16), vel_bytes.as_mut_ptr(), 8);
        ptr::copy_nonoverlapping(src.add(24), sit_bytes.as_mut_ptr(), 4);
        ptr::copy_nonoverlapping(src.add(28), stage_bytes.as_mut_ptr(), 4);

        let state = &mut *STATE.0.get();
        state.tick_count = u32::from_le_bytes(tick_bytes);
        state.ping_count = u32::from_le_bytes(ping_bytes);
        state.last_alt_m = i64::from_le_bytes(alt_bytes);
        state.last_vel_ms = i64::from_le_bytes(vel_bytes);
        state.last_situation = u32::from_le_bytes(sit_bytes);
        state.last_stage = i32::from_le_bytes(stage_bytes);
    }

    0
}
