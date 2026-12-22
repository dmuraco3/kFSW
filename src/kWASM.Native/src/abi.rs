//! Exact `#[repr(C)]` ABI types, status codes, and sizing constants matching `docs/KWASM_ABI.md`.

use core::ffi::c_void;

/// Current kWASM ABI version (`v1.0`).
pub const ABI_VERSION_CURRENT: u32 = 0x0001_0000;
/// Bitmask extracting the major version component from `kfsw_abi_version()`.
pub const ABI_VERSION_MAJOR_MASK: u32 = 0xFFFF_0000;

/// Default guest linear memory limit (16 MiB = 256 pages of 64 KiB).
pub const DEFAULT_MAX_MEMORY_BYTES: usize = 16 * 1024 * 1024;
/// Default maximum number of elements allowed in any guest Wasm table.
pub const DEFAULT_TABLE_ELEMENTS: usize = 16_384;
/// Fuel budget used during instantiation (`start` section, `kfsw_abi_version`, and `kfsw_alloc`).
pub const INIT_FUEL_BUDGET: u64 = 1_000_000;

/// Exact byte size of [`TelemetryFrame`].
pub const TLM_SIZE: u32 = 416;
/// Exact byte size of [`ControlCommand`].
pub const CMD_SIZE: u32 = 112;
/// Persistent guest slot reserved for `kfsw_save_state`'s `out_schema_ver_ptr` (`u32`, 8-byte aligned).
pub const SCHEMA_SLOT_SIZE: u32 = 8;
/// Persistent guest scratch buffer size (256 KiB).
pub const SCRATCH_SIZE: u32 = 262_144;
/// Prefix of the scratch buffer reserved for `kfsw_on_command` input bytes.
pub const CMD_INPUT_MAX: u32 = 4096;

// Engine execution status codes (`KwasmStatus`).
pub const KWASM_OK: i32 = 0;
pub const KWASM_OUT_OF_FUEL: i32 = -100;
pub const KWASM_TRAP: i32 = -101;
pub const KWASM_MISSING_EXPORT: i32 = -102;
pub const KWASM_REENTRANT: i32 = -103;

// Standard ABI error codes (`ERR_*`).
pub const ERR_INVALID_ARG: i32 = -1;
pub const ERR_INVALID_HANDLE: i32 = -2;
pub const ERR_NOT_FOUND: i32 = -3;
pub const ERR_BUFFER_TOO_SMALL: i32 = -4;
pub const ERR_NO_COMMNET: i32 = -5;
pub const ERR_STORAGE_FULL: i32 = -6;
pub const ERR_UNSUPPORTED: i32 = -7;
pub const ERR_PERMISSION_DENIED: i32 = -8;
pub const ERR_INTERNAL: i32 = -9;
pub const ERR_CAPABILITY_UNSUPPORTED: i32 = -10;

/// Opaque transient caller context passed into host import dispatch callbacks.
pub struct KwasmCaller {
    pub(crate) ctx: *mut c_void,
    pub(crate) read_fn: fn(ctx: *mut c_void, guest_ptr: u32, dst: &mut [u8]) -> i32,
    pub(crate) write_fn: fn(ctx: *mut c_void, guest_ptr: u32, src: &[u8]) -> i32,
}

/// Unified host import dispatch callback signature (C ABI).
pub type KwasmHostDispatchFn = Option<
    unsafe extern "C" fn(
        caller: *mut KwasmCaller,
        user_data: *mut c_void,
        import_id: u32,
        args: *const u64,
        arg_count: u32,
    ) -> i64,
>;

/// Callback table passed to `kwasm_instance_new`.
#[repr(C)]
#[derive(Copy, Clone)]
pub struct KwasmHostCallbacks {
    pub struct_size: u32,
    pub _pad0: u32,
    pub dispatch: KwasmHostDispatchFn,
}

/// 3D vector (`f64`, size 24, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct Vec3d {
    pub x: f64,
    pub y: f64,
    pub z: f64,
}

/// Active Hamilton quaternion `(x, y, z, w)` (`f64`, size 32, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct Quatd {
    pub x: f64,
    pub y: f64,
    pub z: f64,
    pub w: f64,
}

/// Fixed 50 Hz telemetry snapshot passed from host to guest (size 416, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct TelemetryFrame {
    pub struct_size: u32,
    pub tick_count: u32,
    pub ut: f64,
    pub met: f64,
    pub dt: f64,
    pub pos_eci: Vec3d,
    pub vel_eci: Vec3d,
    pub vel_srf: Vec3d,
    pub attitude_eci: Quatd,
    pub ang_vel_body: Vec3d,
    pub altitude_asl: f64,
    pub altitude_radar: f64,
    pub latitude: f64,
    pub longitude: f64,
    pub apoapsis: f64,
    pub periapsis: f64,
    pub time_to_ap: f64,
    pub time_to_pe: f64,
    pub inclination: f64,
    pub eccentricity: f64,
    pub semi_major_axis: f64,
    pub lan: f64,
    pub arg_pe: f64,
    pub true_anomaly: f64,
    pub mass: f64,
    pub max_thrust: f64,
    pub current_thrust: f64,
    pub isp: f64,
    pub dynamic_pressure: f64,
    pub static_pressure: f64,
    pub atm_density: f64,
    pub mach: f64,
    pub body_mu: f64,
    pub body_radius: f64,
    pub electric_charge: f64,
    pub electric_charge_max: f64,
    pub commnet_signal: f64,
    pub main_body_id: i32,
    pub target_type: u32,
    pub body_rot_angle: f64,
    pub current_stage: i32,
    pub situation: u32,
    pub flags: u32,
    pub action_groups: u32,
    pub steering_error_rad: f64,
}

/// Fixed 50 Hz control command returned from guest to host (size 112, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct ControlCommand {
    pub struct_size: u32,
    pub mode_flags: u32,
    pub pitch: f32,
    pub yaw: f32,
    pub roll: f32,
    pub throttle: f32,
    pub translate_x: f32,
    pub translate_y: f32,
    pub translate_z: f32,
    pub wheel_throttle: f32,
    pub wheel_steer: f32,
    pub discrete_triggers: u32,
    pub toggle_mask: u32,
    pub toggle_values: u32,
    pub custom_ag_mask: u32,
    pub custom_ag_values: u32,
    pub cooked_target_eci: Quatd,
    pub cooked_max_stopping_time: f32,
    pub cooked_flags: u32,
    pub sas_mode: u32,
    pub _pad0: u32,
}

/// Part metadata returned by `host_part_get_info` (size 56, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct PartInfo {
    pub mass_kg: f64,
    pub dry_mass_kg: f64,
    pub temp_k: f64,
    pub max_temp_k: f64,
    pub flight_id: u64,
    pub stage: i32,
    pub decouple_stage: i32,
    pub flags: u32,
    pub _pad0: u32,
}

/// Celestial body metadata returned by `host_body_get_info` (size 56, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct BodyInfo {
    pub mu: f64,
    pub radius_m: f64,
    pub atm_height_m: f64,
    pub rotation_period_s: f64,
    pub soi_radius_m: f64,
    pub body_id: i32,
    pub parent_body_id: i32,
    pub flags: u32,
    pub _pad0: u32,
}

/// Orbit conic patch metadata returned by `host_orbit_get_patch_info` (size 88, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct OrbitPatchInfo {
    pub apoapsis_m: f64,
    pub periapsis_m: f64,
    pub semi_major_axis_m: f64,
    pub eccentricity: f64,
    pub inclination_rad: f64,
    pub lan_rad: f64,
    pub arg_pe_rad: f64,
    pub start_ut: f64,
    pub end_ut: f64,
    pub body_id: i32,
    pub end_transition: u32,
    pub _reserved: u64,
}

/// Axis-aligned vessel bounding box in `VesselBody` FRD coordinates (size 48, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct VesselBounds {
    pub min_frd: Vec3d,
    pub max_frd: Vec3d,
}

/// Custom GUI interaction event returned by `host_gui_poll_events` (size 24, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct GuiEvent {
    pub widget_h: u64,
    pub value_f64: f64,
    pub event_type: u32,
    pub text_len: u32,
}

// Compile-time struct size assertions so ABI drift fails compilation immediately.
const _: () = assert!(core::mem::size_of::<Vec3d>() == 24);
const _: () = assert!(core::mem::size_of::<Quatd>() == 32);
const _: () = assert!(core::mem::size_of::<TelemetryFrame>() == TLM_SIZE as usize);
const _: () = assert!(core::mem::size_of::<ControlCommand>() == CMD_SIZE as usize);
const _: () = assert!(core::mem::size_of::<PartInfo>() == 56);
const _: () = assert!(core::mem::size_of::<BodyInfo>() == 56);
const _: () = assert!(core::mem::size_of::<OrbitPatchInfo>() == 88);
const _: () = assert!(core::mem::size_of::<VesselBounds>() == 48);
const _: () = assert!(core::mem::size_of::<GuiEvent>() == 24);
#[cfg(target_pointer_width = "64")]
const _: () = assert!(core::mem::size_of::<KwasmHostCallbacks>() == 16);
