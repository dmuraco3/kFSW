#![no_std]
//! Raw `#[repr(C)]` ABI constants, status codes, bitflags, structs, and `env.*` host imports
//! for kFSW / kWASM guest modules (`docs/KWASM_ABI.md` v1.0).

#[cfg(target_arch = "wasm32")]
mod imports;

use bitflags::bitflags;
#[cfg(target_arch = "wasm32")]
pub use imports::*;

// ---------------------------------------------------------------------------
// ABI Version & Sizing Constants
// ---------------------------------------------------------------------------

/// Current kWASM binary ABI version (`v1.0`).
pub const ABI_VERSION_CURRENT: u32 = 0x0001_0000;
/// Bitmask extracting the major version component from `kfsw_abi_version()`.
pub const ABI_VERSION_MAJOR_MASK: u32 = 0xFFFF_0000;

/// Exact byte size of [`TelemetryFrame`].
pub const TLM_SIZE: u32 = 416;
/// Exact byte size of [`ControlCommand`].
pub const CMD_SIZE: u32 = 112;
/// Exact byte size of [`PartInfo`].
pub const PART_INFO_SIZE: u32 = 56;
/// Exact byte size of [`BodyInfo`].
pub const BODY_INFO_SIZE: u32 = 56;
/// Exact byte size of [`OrbitPatchInfo`].
pub const ORBIT_PATCH_INFO_SIZE: u32 = 88;
/// Exact byte size of [`VesselBounds`].
pub const VESSEL_BOUNDS_SIZE: u32 = 48;
/// Exact byte size of [`GuiEvent`].
pub const GUI_EVENT_SIZE: u32 = 24;

/// Sentinel representing an invalid/null generational handle.
pub const INVALID_HANDLE: u64 = 0;

/// Return value from `kfsw_on_abort` requesting host stock abort fallback.
pub const ABORT_UNHANDLED: i32 = 0;
/// Return value from `kfsw_on_abort` indicating the guest handled abort guidance.
pub const ABORT_HANDLED: i32 = 1;

// Log severity levels for `host_log`.
pub const LOG_TRACE: u32 = 0;
pub const LOG_DEBUG: u32 = 1;
pub const LOG_INFO: u32 = 2;
pub const LOG_WARN: u32 = 3;
pub const LOG_ERROR: u32 = 4;

// Engine execution status codes (`KwasmStatus`).
pub const KWASM_OK: i32 = 0;
pub const KWASM_OUT_OF_FUEL: i32 = -100;
pub const KWASM_TRAP: i32 = -101;
pub const KWASM_MISSING_EXPORT: i32 = -102;
pub const KWASM_REENTRANT: i32 = -103;

// Standard host/ABI error codes (`ERR_*`).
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

// Resource query scopes (`host_resource_query`).
pub const RESOURCE_SCOPE_VESSEL: u32 = 0;
pub const RESOURCE_SCOPE_STAGE: u32 = 1;
pub const RESOURCE_SCOPE_PART: u32 = 2;

// 3D vector draw coordinate frames (`host_vecdraw_create` / `host_vecdraw_update`).
pub const VECDRAW_FRAME_BODY_INERTIAL_VESSEL: u32 = 0;
pub const VECDRAW_FRAME_BODY_INERTIAL_BODY: u32 = 1;
pub const VECDRAW_FRAME_TOPOCENTRIC_ENU: u32 = 2;

// Virtual storage volumes (`host_fs_*`).
pub const FS_VOL_FLASH: u32 = 0;
pub const FS_VOL_ARCHIVE: u32 = 1;

// Retained-mode GUI widget types (`host_gui_widget_add`).
pub const GUI_WIDGET_LABEL: u32 = 0;
pub const GUI_WIDGET_BUTTON: u32 = 1;
pub const GUI_WIDGET_SLIDER: u32 = 2;
pub const GUI_WIDGET_TOGGLE: u32 = 3;
pub const GUI_WIDGET_TEXT_INPUT: u32 = 4;
pub const GUI_WIDGET_HGROUP: u32 = 5;
pub const GUI_WIDGET_VGROUP: u32 = 6;

// ---------------------------------------------------------------------------
// Error & Status Enums
// ---------------------------------------------------------------------------

/// Standard ABI error codes returned by fallible `env.*` host imports (`KWASM_ABI.md` §2.1).
#[repr(i32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum AbiError {
    #[default]
    Ok = KWASM_OK,
    InvalidArg = ERR_INVALID_ARG,
    InvalidHandle = ERR_INVALID_HANDLE,
    NotFound = ERR_NOT_FOUND,
    BufferTooSmall = ERR_BUFFER_TOO_SMALL,
    NoCommNet = ERR_NO_COMMNET,
    StorageFull = ERR_STORAGE_FULL,
    Unsupported = ERR_UNSUPPORTED,
    PermissionDenied = ERR_PERMISSION_DENIED,
    Internal = ERR_INTERNAL,
    CapabilityUnsupported = ERR_CAPABILITY_UNSUPPORTED,
}

impl AbiError {
    /// Converts a raw ABI `i32` return value into [`AbiError`]. Any value `>= 0` maps to `Ok`.
    #[inline]
    pub const fn from_i32(code: i32) -> Self {
        if code >= 0 {
            return Self::Ok;
        }
        match code {
            ERR_INVALID_ARG => Self::InvalidArg,
            ERR_INVALID_HANDLE => Self::InvalidHandle,
            ERR_NOT_FOUND => Self::NotFound,
            ERR_BUFFER_TOO_SMALL => Self::BufferTooSmall,
            ERR_NO_COMMNET => Self::NoCommNet,
            ERR_STORAGE_FULL => Self::StorageFull,
            ERR_UNSUPPORTED => Self::Unsupported,
            ERR_PERMISSION_DENIED => Self::PermissionDenied,
            ERR_INTERNAL => Self::Internal,
            ERR_CAPABILITY_UNSUPPORTED => Self::CapabilityUnsupported,
            _ => Self::Internal,
        }
    }

    #[inline]
    pub const fn is_ok(self) -> bool {
        matches!(self, Self::Ok)
    }

    #[inline]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Ok => "OK",
            Self::InvalidArg => "ERR_INVALID_ARG",
            Self::InvalidHandle => "ERR_INVALID_HANDLE",
            Self::NotFound => "ERR_NOT_FOUND",
            Self::BufferTooSmall => "ERR_BUFFER_TOO_SMALL",
            Self::NoCommNet => "ERR_NO_COMMNET",
            Self::StorageFull => "ERR_STORAGE_FULL",
            Self::Unsupported => "ERR_UNSUPPORTED",
            Self::PermissionDenied => "ERR_PERMISSION_DENIED",
            Self::Internal => "ERR_INTERNAL",
            Self::CapabilityUnsupported => "ERR_CAPABILITY_UNSUPPORTED",
        }
    }
}

impl core::fmt::Display for AbiError {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        f.write_str(self.as_str())
    }
}

/// Execution status codes returned by `kwasm_*` engine calls (`KWASM_ABI.md` §2.2).
#[repr(i32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum KwasmStatus {
    #[default]
    Ok = KWASM_OK,
    OutOfFuel = KWASM_OUT_OF_FUEL,
    Trap = KWASM_TRAP,
    MissingExport = KWASM_MISSING_EXPORT,
    Reentrant = KWASM_REENTRANT,
    InvalidArg = ERR_INVALID_ARG,
    InvalidHandle = ERR_INVALID_HANDLE,
    NotFound = ERR_NOT_FOUND,
    BufferTooSmall = ERR_BUFFER_TOO_SMALL,
    NoCommNet = ERR_NO_COMMNET,
    StorageFull = ERR_STORAGE_FULL,
    Unsupported = ERR_UNSUPPORTED,
    PermissionDenied = ERR_PERMISSION_DENIED,
    Internal = ERR_INTERNAL,
    CapabilityUnsupported = ERR_CAPABILITY_UNSUPPORTED,
}

impl KwasmStatus {
    /// Converts a raw `i32` engine status into [`KwasmStatus`]. Any value `>= 0` maps to `Ok`.
    #[inline]
    pub const fn from_i32(code: i32) -> Self {
        if code >= 0 {
            return Self::Ok;
        }
        match code {
            KWASM_OUT_OF_FUEL => Self::OutOfFuel,
            KWASM_TRAP => Self::Trap,
            KWASM_MISSING_EXPORT => Self::MissingExport,
            KWASM_REENTRANT => Self::Reentrant,
            ERR_INVALID_ARG => Self::InvalidArg,
            ERR_INVALID_HANDLE => Self::InvalidHandle,
            ERR_NOT_FOUND => Self::NotFound,
            ERR_BUFFER_TOO_SMALL => Self::BufferTooSmall,
            ERR_NO_COMMNET => Self::NoCommNet,
            ERR_STORAGE_FULL => Self::StorageFull,
            ERR_UNSUPPORTED => Self::Unsupported,
            ERR_PERMISSION_DENIED => Self::PermissionDenied,
            ERR_INTERNAL => Self::Internal,
            ERR_CAPABILITY_UNSUPPORTED => Self::CapabilityUnsupported,
            _ => Self::Internal,
        }
    }

    #[inline]
    pub const fn is_ok(self) -> bool {
        matches!(self, Self::Ok)
    }

    #[inline]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Ok => "KWASM_OK",
            Self::OutOfFuel => "KWASM_OUT_OF_FUEL",
            Self::Trap => "KWASM_TRAP",
            Self::MissingExport => "KWASM_MISSING_EXPORT",
            Self::Reentrant => "KWASM_REENTRANT",
            Self::InvalidArg => "ERR_INVALID_ARG",
            Self::InvalidHandle => "ERR_INVALID_HANDLE",
            Self::NotFound => "ERR_NOT_FOUND",
            Self::BufferTooSmall => "ERR_BUFFER_TOO_SMALL",
            Self::NoCommNet => "ERR_NO_COMMNET",
            Self::StorageFull => "ERR_STORAGE_FULL",
            Self::Unsupported => "ERR_UNSUPPORTED",
            Self::PermissionDenied => "ERR_PERMISSION_DENIED",
            Self::Internal => "ERR_INTERNAL",
            Self::CapabilityUnsupported => "ERR_CAPABILITY_UNSUPPORTED",
        }
    }
}

impl core::fmt::Display for KwasmStatus {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        f.write_str(self.as_str())
    }
}

// ---------------------------------------------------------------------------
// Bitflags
// ---------------------------------------------------------------------------

bitflags! {
    /// Status bitmask in `TelemetryFrame.flags`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct TlmFlags: u32 {
        const SAS_ON = 1 << 0;
        const RCS_ON = 1 << 1;
        const GEAR_ON = 1 << 2;
        const BRAKES_ON = 1 << 3;
        const LIGHTS_ON = 1 << 4;
        const HAS_CONTROL_AUTH = 1 << 5;
        const RESUMED_FROM_WARP = 1 << 6;
        const FLAMEOUT_DETECTED = 1 << 7;
    }

    /// Control arbitration bitmask in `ControlCommand.mode_flags`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct ModeFlags: u32 {
        const RAW_ATTITUDE = 1 << 0;
        const COOKED_STEERING = 1 << 1;
        const THROTTLE = 1 << 2;
        const TRANSLATION = 1 << 3;
        const WHEEL = 1 << 4;
        const OVERRIDE_SAS = 1 << 5;
    }

    /// One-shot discrete actions in `ControlCommand.discrete_triggers`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct DiscreteTriggers: u32 {
        const STAGE = 1 << 0;
        const ABORT = 1 << 1;
    }

    /// Standard toggle groups in `ControlCommand.toggle_mask` / `toggle_values`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct ToggleMask: u32 {
        const SAS = 1 << 0;
        const RCS = 1 << 1;
        const GEAR = 1 << 2;
        const BRAKES = 1 << 3;
        const LIGHTS = 1 << 4;
    }

    /// Flags controlling host cooked steering in `ControlCommand.cooked_flags`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct CookedFlags: u32 {
        const LOCK_ROLL = 1 << 0;
    }

    /// Flags in `PartInfo.flags`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct PartInfoFlags: u32 {
        const IS_ENGINE = 1 << 0;
        const IS_FLAMED_OUT = 1 << 1;
        const IS_DOCKING_PORT = 1 << 2;
        const IS_ROOT = 1 << 3;
    }

    /// Flags in `BodyInfo.flags`.
    #[repr(transparent)]
    #[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
    pub struct BodyInfoFlags: u32 {
        const HAS_ATM = 1 << 0;
        const HAS_OCEAN = 1 << 1;
        const TIDALLY_LOCKED = 1 << 2;
    }
}

// ---------------------------------------------------------------------------
// UB-Free Value Types & Enums
// ---------------------------------------------------------------------------

/// Vessel situation value in `TelemetryFrame.situation` (UB-free transparent wrapper).
#[repr(transparent)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub struct Situation(pub u32);

impl Situation {
    pub const PRELAUNCH: Self = Self(0);
    pub const LANDED: Self = Self(1);
    pub const SPLASHED: Self = Self(2);
    pub const FLYING: Self = Self(3);
    pub const SUB_ORBITAL: Self = Self(4);
    pub const ORBITING: Self = Self(5);
    pub const ESCAPING: Self = Self(6);
    pub const DOCKED: Self = Self(7);

    // Ergonomic PascalCase aliases matching `docs/KRUST_SDK.md`.
    #[allow(non_upper_case_globals)]
    pub const Prelaunch: Self = Self::PRELAUNCH;
    #[allow(non_upper_case_globals)]
    pub const Landed: Self = Self::LANDED;
    #[allow(non_upper_case_globals)]
    pub const Splashed: Self = Self::SPLASHED;
    #[allow(non_upper_case_globals)]
    pub const Flying: Self = Self::FLYING;
    #[allow(non_upper_case_globals)]
    pub const SubOrbital: Self = Self::SUB_ORBITAL;
    #[allow(non_upper_case_globals)]
    pub const Orbiting: Self = Self::ORBITING;
    #[allow(non_upper_case_globals)]
    pub const Escaping: Self = Self::ESCAPING;
    #[allow(non_upper_case_globals)]
    pub const Docked: Self = Self::DOCKED;

    #[inline]
    pub const fn as_str(self) -> &'static str {
        match self.0 {
            0 => "PRELAUNCH",
            1 => "LANDED",
            2 => "SPLASHED",
            3 => "FLYING",
            4 => "SUB_ORBITAL",
            5 => "ORBITING",
            6 => "ESCAPING",
            7 => "DOCKED",
            _ => "UNKNOWN",
        }
    }
}

impl core::fmt::Display for Situation {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        f.write_str(self.as_str())
    }
}

/// Target kind value in `TelemetryFrame.target_type` (UB-free transparent wrapper).
#[repr(transparent)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub struct TargetType(pub u32);

impl TargetType {
    pub const NONE: Self = Self(0);
    pub const VESSEL: Self = Self(1);
    pub const BODY: Self = Self(2);
    pub const PART_OR_DOCKING_PORT: Self = Self(3);
}

/// Orbit conic patch transition type in `OrbitPatchInfo.end_transition` (UB-free wrapper).
#[repr(transparent)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub struct OrbitEndTransition(pub u32);

impl OrbitEndTransition {
    pub const FINAL: Self = Self(0);
    pub const ENCOUNTER: Self = Self(1);
    pub const ESCAPE: Self = Self(2);
    pub const IMPACT: Self = Self(3);
    pub const MANEUVER: Self = Self(4);
}

/// GUI event kind in `GuiEvent.event_type` (UB-free transparent wrapper).
#[repr(transparent)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub struct GuiEventType(pub u32);

impl GuiEventType {
    pub const CLICK: Self = Self(0);
    pub const VALUE_CHANGED: Self = Self(1);
    pub const TEXT_SUBMIT: Self = Self(2);
    pub const WINDOW_CLOSED: Self = Self(3);
}

/// Stock KSP autopilot SAS mode for `ControlCommand.sas_mode`.
#[repr(u32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum SasMode {
    #[default]
    Unchanged = 0,
    StabilityAssist = 1,
    Prograde = 2,
    Retrograde = 3,
    Normal = 4,
    Antinormal = 5,
    RadialOut = 6,
    RadialIn = 7,
    Target = 8,
    AntiTarget = 9,
    Maneuver = 10,
}

impl SasMode {
    /// Converts a raw `u32` into [`SasMode`]; out-of-range values map to `SasMode::Unchanged`.
    #[inline]
    pub const fn from_u32(v: u32) -> Self {
        match v {
            1 => Self::StabilityAssist,
            2 => Self::Prograde,
            3 => Self::Retrograde,
            4 => Self::Normal,
            5 => Self::Antinormal,
            6 => Self::RadialOut,
            7 => Self::RadialIn,
            8 => Self::Target,
            9 => Self::AntiTarget,
            10 => Self::Maneuver,
            _ => Self::Unchanged,
        }
    }
}

// ---------------------------------------------------------------------------
// Exact #[repr(C)] ABI Structs
// ---------------------------------------------------------------------------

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

// ---------------------------------------------------------------------------
// Compile-Time Size, Alignment, and Field-Offset Assertions
// ---------------------------------------------------------------------------

const _: () = {
    use core::mem::{align_of, offset_of, size_of};

    // Sizes and alignments
    assert!(size_of::<Vec3d>() == 24 && align_of::<Vec3d>() == 8);
    assert!(size_of::<Quatd>() == 32 && align_of::<Quatd>() == 8);
    assert!(size_of::<TelemetryFrame>() == TLM_SIZE as usize && align_of::<TelemetryFrame>() == 8);
    assert!(size_of::<ControlCommand>() == CMD_SIZE as usize && align_of::<ControlCommand>() == 8);
    assert!(size_of::<PartInfo>() == PART_INFO_SIZE as usize && align_of::<PartInfo>() == 8);
    assert!(size_of::<BodyInfo>() == BODY_INFO_SIZE as usize && align_of::<BodyInfo>() == 8);
    assert!(
        size_of::<OrbitPatchInfo>() == ORBIT_PATCH_INFO_SIZE as usize
            && align_of::<OrbitPatchInfo>() == 8
    );
    assert!(
        size_of::<VesselBounds>() == VESSEL_BOUNDS_SIZE as usize
            && align_of::<VesselBounds>() == 8
    );
    assert!(size_of::<GuiEvent>() == GUI_EVENT_SIZE as usize && align_of::<GuiEvent>() == 8);

    // Vec3d
    assert!(offset_of!(Vec3d, x) == 0);
    assert!(offset_of!(Vec3d, y) == 8);
    assert!(offset_of!(Vec3d, z) == 16);

    // Quatd
    assert!(offset_of!(Quatd, x) == 0);
    assert!(offset_of!(Quatd, y) == 8);
    assert!(offset_of!(Quatd, z) == 16);
    assert!(offset_of!(Quatd, w) == 24);

    // TelemetryFrame
    assert!(offset_of!(TelemetryFrame, struct_size) == 0);
    assert!(offset_of!(TelemetryFrame, tick_count) == 4);
    assert!(offset_of!(TelemetryFrame, ut) == 8);
    assert!(offset_of!(TelemetryFrame, met) == 16);
    assert!(offset_of!(TelemetryFrame, dt) == 24);
    assert!(offset_of!(TelemetryFrame, pos_eci) == 32);
    assert!(offset_of!(TelemetryFrame, vel_eci) == 56);
    assert!(offset_of!(TelemetryFrame, vel_srf) == 80);
    assert!(offset_of!(TelemetryFrame, attitude_eci) == 104);
    assert!(offset_of!(TelemetryFrame, ang_vel_body) == 136);
    assert!(offset_of!(TelemetryFrame, altitude_asl) == 160);
    assert!(offset_of!(TelemetryFrame, altitude_radar) == 168);
    assert!(offset_of!(TelemetryFrame, latitude) == 176);
    assert!(offset_of!(TelemetryFrame, longitude) == 184);
    assert!(offset_of!(TelemetryFrame, apoapsis) == 192);
    assert!(offset_of!(TelemetryFrame, periapsis) == 200);
    assert!(offset_of!(TelemetryFrame, time_to_ap) == 208);
    assert!(offset_of!(TelemetryFrame, time_to_pe) == 216);
    assert!(offset_of!(TelemetryFrame, inclination) == 224);
    assert!(offset_of!(TelemetryFrame, eccentricity) == 232);
    assert!(offset_of!(TelemetryFrame, semi_major_axis) == 240);
    assert!(offset_of!(TelemetryFrame, lan) == 248);
    assert!(offset_of!(TelemetryFrame, arg_pe) == 256);
    assert!(offset_of!(TelemetryFrame, true_anomaly) == 264);
    assert!(offset_of!(TelemetryFrame, mass) == 272);
    assert!(offset_of!(TelemetryFrame, max_thrust) == 280);
    assert!(offset_of!(TelemetryFrame, current_thrust) == 288);
    assert!(offset_of!(TelemetryFrame, isp) == 296);
    assert!(offset_of!(TelemetryFrame, dynamic_pressure) == 304);
    assert!(offset_of!(TelemetryFrame, static_pressure) == 312);
    assert!(offset_of!(TelemetryFrame, atm_density) == 320);
    assert!(offset_of!(TelemetryFrame, mach) == 328);
    assert!(offset_of!(TelemetryFrame, body_mu) == 336);
    assert!(offset_of!(TelemetryFrame, body_radius) == 344);
    assert!(offset_of!(TelemetryFrame, electric_charge) == 352);
    assert!(offset_of!(TelemetryFrame, electric_charge_max) == 360);
    assert!(offset_of!(TelemetryFrame, commnet_signal) == 368);
    assert!(offset_of!(TelemetryFrame, main_body_id) == 376);
    assert!(offset_of!(TelemetryFrame, target_type) == 380);
    assert!(offset_of!(TelemetryFrame, body_rot_angle) == 384);
    assert!(offset_of!(TelemetryFrame, current_stage) == 392);
    assert!(offset_of!(TelemetryFrame, situation) == 396);
    assert!(offset_of!(TelemetryFrame, flags) == 400);
    assert!(offset_of!(TelemetryFrame, action_groups) == 404);
    assert!(offset_of!(TelemetryFrame, steering_error_rad) == 408);

    // ControlCommand
    assert!(offset_of!(ControlCommand, struct_size) == 0);
    assert!(offset_of!(ControlCommand, mode_flags) == 4);
    assert!(offset_of!(ControlCommand, pitch) == 8);
    assert!(offset_of!(ControlCommand, yaw) == 12);
    assert!(offset_of!(ControlCommand, roll) == 16);
    assert!(offset_of!(ControlCommand, throttle) == 20);
    assert!(offset_of!(ControlCommand, translate_x) == 24);
    assert!(offset_of!(ControlCommand, translate_y) == 28);
    assert!(offset_of!(ControlCommand, translate_z) == 32);
    assert!(offset_of!(ControlCommand, wheel_throttle) == 36);
    assert!(offset_of!(ControlCommand, wheel_steer) == 40);
    assert!(offset_of!(ControlCommand, discrete_triggers) == 44);
    assert!(offset_of!(ControlCommand, toggle_mask) == 48);
    assert!(offset_of!(ControlCommand, toggle_values) == 52);
    assert!(offset_of!(ControlCommand, custom_ag_mask) == 56);
    assert!(offset_of!(ControlCommand, custom_ag_values) == 60);
    assert!(offset_of!(ControlCommand, cooked_target_eci) == 64);
    assert!(offset_of!(ControlCommand, cooked_max_stopping_time) == 96);
    assert!(offset_of!(ControlCommand, cooked_flags) == 100);
    assert!(offset_of!(ControlCommand, sas_mode) == 104);
    assert!(offset_of!(ControlCommand, _pad0) == 108);

    // PartInfo
    assert!(offset_of!(PartInfo, mass_kg) == 0);
    assert!(offset_of!(PartInfo, dry_mass_kg) == 8);
    assert!(offset_of!(PartInfo, temp_k) == 16);
    assert!(offset_of!(PartInfo, max_temp_k) == 24);
    assert!(offset_of!(PartInfo, flight_id) == 32);
    assert!(offset_of!(PartInfo, stage) == 40);
    assert!(offset_of!(PartInfo, decouple_stage) == 44);
    assert!(offset_of!(PartInfo, flags) == 48);
    assert!(offset_of!(PartInfo, _pad0) == 52);

    // BodyInfo
    assert!(offset_of!(BodyInfo, mu) == 0);
    assert!(offset_of!(BodyInfo, radius_m) == 8);
    assert!(offset_of!(BodyInfo, atm_height_m) == 16);
    assert!(offset_of!(BodyInfo, rotation_period_s) == 24);
    assert!(offset_of!(BodyInfo, soi_radius_m) == 32);
    assert!(offset_of!(BodyInfo, body_id) == 40);
    assert!(offset_of!(BodyInfo, parent_body_id) == 44);
    assert!(offset_of!(BodyInfo, flags) == 48);
    assert!(offset_of!(BodyInfo, _pad0) == 52);

    // OrbitPatchInfo
    assert!(offset_of!(OrbitPatchInfo, apoapsis_m) == 0);
    assert!(offset_of!(OrbitPatchInfo, periapsis_m) == 8);
    assert!(offset_of!(OrbitPatchInfo, semi_major_axis_m) == 16);
    assert!(offset_of!(OrbitPatchInfo, eccentricity) == 24);
    assert!(offset_of!(OrbitPatchInfo, inclination_rad) == 32);
    assert!(offset_of!(OrbitPatchInfo, lan_rad) == 40);
    assert!(offset_of!(OrbitPatchInfo, arg_pe_rad) == 48);
    assert!(offset_of!(OrbitPatchInfo, start_ut) == 56);
    assert!(offset_of!(OrbitPatchInfo, end_ut) == 64);
    assert!(offset_of!(OrbitPatchInfo, body_id) == 72);
    assert!(offset_of!(OrbitPatchInfo, end_transition) == 76);
    assert!(offset_of!(OrbitPatchInfo, _reserved) == 80);

    // VesselBounds
    assert!(offset_of!(VesselBounds, min_frd) == 0);
    assert!(offset_of!(VesselBounds, max_frd) == 24);

    // GuiEvent
    assert!(offset_of!(GuiEvent, widget_h) == 0);
    assert!(offset_of!(GuiEvent, value_f64) == 8);
    assert!(offset_of!(GuiEvent, event_type) == 16);
    assert!(offset_of!(GuiEvent, text_len) == 20);
};

// ---------------------------------------------------------------------------
// Layout & Enum Unit Tests
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use core::mem::{align_of, offset_of, size_of};

    #[test]
    fn vec3d_and_quatd_layout() {
        assert_eq!(size_of::<Vec3d>(), 24);
        assert_eq!(align_of::<Vec3d>(), 8);
        assert_eq!(offset_of!(Vec3d, x), 0);
        assert_eq!(offset_of!(Vec3d, y), 8);
        assert_eq!(offset_of!(Vec3d, z), 16);

        assert_eq!(size_of::<Quatd>(), 32);
        assert_eq!(align_of::<Quatd>(), 8);
        assert_eq!(offset_of!(Quatd, x), 0);
        assert_eq!(offset_of!(Quatd, y), 8);
        assert_eq!(offset_of!(Quatd, z), 16);
        assert_eq!(offset_of!(Quatd, w), 24);
    }

    #[test]
    fn telemetry_frame_layout() {
        assert_eq!(size_of::<TelemetryFrame>(), 416);
        assert_eq!(align_of::<TelemetryFrame>(), 8);
        assert_eq!(offset_of!(TelemetryFrame, struct_size), 0);
        assert_eq!(offset_of!(TelemetryFrame, tick_count), 4);
        assert_eq!(offset_of!(TelemetryFrame, ut), 8);
        assert_eq!(offset_of!(TelemetryFrame, met), 16);
        assert_eq!(offset_of!(TelemetryFrame, dt), 24);
        assert_eq!(offset_of!(TelemetryFrame, pos_eci), 32);
        assert_eq!(offset_of!(TelemetryFrame, vel_eci), 56);
        assert_eq!(offset_of!(TelemetryFrame, vel_srf), 80);
        assert_eq!(offset_of!(TelemetryFrame, attitude_eci), 104);
        assert_eq!(offset_of!(TelemetryFrame, ang_vel_body), 136);
        assert_eq!(offset_of!(TelemetryFrame, altitude_asl), 160);
        assert_eq!(offset_of!(TelemetryFrame, altitude_radar), 168);
        assert_eq!(offset_of!(TelemetryFrame, latitude), 176);
        assert_eq!(offset_of!(TelemetryFrame, longitude), 184);
        assert_eq!(offset_of!(TelemetryFrame, apoapsis), 192);
        assert_eq!(offset_of!(TelemetryFrame, periapsis), 200);
        assert_eq!(offset_of!(TelemetryFrame, time_to_ap), 208);
        assert_eq!(offset_of!(TelemetryFrame, time_to_pe), 216);
        assert_eq!(offset_of!(TelemetryFrame, inclination), 224);
        assert_eq!(offset_of!(TelemetryFrame, eccentricity), 232);
        assert_eq!(offset_of!(TelemetryFrame, semi_major_axis), 240);
        assert_eq!(offset_of!(TelemetryFrame, lan), 248);
        assert_eq!(offset_of!(TelemetryFrame, arg_pe), 256);
        assert_eq!(offset_of!(TelemetryFrame, true_anomaly), 264);
        assert_eq!(offset_of!(TelemetryFrame, mass), 272);
        assert_eq!(offset_of!(TelemetryFrame, max_thrust), 280);
        assert_eq!(offset_of!(TelemetryFrame, current_thrust), 288);
        assert_eq!(offset_of!(TelemetryFrame, isp), 296);
        assert_eq!(offset_of!(TelemetryFrame, dynamic_pressure), 304);
        assert_eq!(offset_of!(TelemetryFrame, static_pressure), 312);
        assert_eq!(offset_of!(TelemetryFrame, atm_density), 320);
        assert_eq!(offset_of!(TelemetryFrame, mach), 328);
        assert_eq!(offset_of!(TelemetryFrame, body_mu), 336);
        assert_eq!(offset_of!(TelemetryFrame, body_radius), 344);
        assert_eq!(offset_of!(TelemetryFrame, electric_charge), 352);
        assert_eq!(offset_of!(TelemetryFrame, electric_charge_max), 360);
        assert_eq!(offset_of!(TelemetryFrame, commnet_signal), 368);
        assert_eq!(offset_of!(TelemetryFrame, main_body_id), 376);
        assert_eq!(offset_of!(TelemetryFrame, target_type), 380);
        assert_eq!(offset_of!(TelemetryFrame, body_rot_angle), 384);
        assert_eq!(offset_of!(TelemetryFrame, current_stage), 392);
        assert_eq!(offset_of!(TelemetryFrame, situation), 396);
        assert_eq!(offset_of!(TelemetryFrame, flags), 400);
        assert_eq!(offset_of!(TelemetryFrame, action_groups), 404);
        assert_eq!(offset_of!(TelemetryFrame, steering_error_rad), 408);
    }

    #[test]
    fn control_command_layout() {
        assert_eq!(size_of::<ControlCommand>(), 112);
        assert_eq!(align_of::<ControlCommand>(), 8);
        assert_eq!(offset_of!(ControlCommand, struct_size), 0);
        assert_eq!(offset_of!(ControlCommand, mode_flags), 4);
        assert_eq!(offset_of!(ControlCommand, pitch), 8);
        assert_eq!(offset_of!(ControlCommand, yaw), 12);
        assert_eq!(offset_of!(ControlCommand, roll), 16);
        assert_eq!(offset_of!(ControlCommand, throttle), 20);
        assert_eq!(offset_of!(ControlCommand, translate_x), 24);
        assert_eq!(offset_of!(ControlCommand, translate_y), 28);
        assert_eq!(offset_of!(ControlCommand, translate_z), 32);
        assert_eq!(offset_of!(ControlCommand, wheel_throttle), 36);
        assert_eq!(offset_of!(ControlCommand, wheel_steer), 40);
        assert_eq!(offset_of!(ControlCommand, discrete_triggers), 44);
        assert_eq!(offset_of!(ControlCommand, toggle_mask), 48);
        assert_eq!(offset_of!(ControlCommand, toggle_values), 52);
        assert_eq!(offset_of!(ControlCommand, custom_ag_mask), 56);
        assert_eq!(offset_of!(ControlCommand, custom_ag_values), 60);
        assert_eq!(offset_of!(ControlCommand, cooked_target_eci), 64);
        assert_eq!(offset_of!(ControlCommand, cooked_max_stopping_time), 96);
        assert_eq!(offset_of!(ControlCommand, cooked_flags), 100);
        assert_eq!(offset_of!(ControlCommand, sas_mode), 104);
        assert_eq!(offset_of!(ControlCommand, _pad0), 108);
    }

    #[test]
    fn auxiliary_struct_layouts() {
        assert_eq!(size_of::<PartInfo>(), 56);
        assert_eq!(align_of::<PartInfo>(), 8);
        assert_eq!(offset_of!(PartInfo, mass_kg), 0);
        assert_eq!(offset_of!(PartInfo, dry_mass_kg), 8);
        assert_eq!(offset_of!(PartInfo, temp_k), 16);
        assert_eq!(offset_of!(PartInfo, max_temp_k), 24);
        assert_eq!(offset_of!(PartInfo, flight_id), 32);
        assert_eq!(offset_of!(PartInfo, stage), 40);
        assert_eq!(offset_of!(PartInfo, decouple_stage), 44);
        assert_eq!(offset_of!(PartInfo, flags), 48);
        assert_eq!(offset_of!(PartInfo, _pad0), 52);

        assert_eq!(size_of::<BodyInfo>(), 56);
        assert_eq!(align_of::<BodyInfo>(), 8);
        assert_eq!(offset_of!(BodyInfo, mu), 0);
        assert_eq!(offset_of!(BodyInfo, radius_m), 8);
        assert_eq!(offset_of!(BodyInfo, atm_height_m), 16);
        assert_eq!(offset_of!(BodyInfo, rotation_period_s), 24);
        assert_eq!(offset_of!(BodyInfo, soi_radius_m), 32);
        assert_eq!(offset_of!(BodyInfo, body_id), 40);
        assert_eq!(offset_of!(BodyInfo, parent_body_id), 44);
        assert_eq!(offset_of!(BodyInfo, flags), 48);
        assert_eq!(offset_of!(BodyInfo, _pad0), 52);

        assert_eq!(size_of::<OrbitPatchInfo>(), 88);
        assert_eq!(align_of::<OrbitPatchInfo>(), 8);
        assert_eq!(offset_of!(OrbitPatchInfo, apoapsis_m), 0);
        assert_eq!(offset_of!(OrbitPatchInfo, periapsis_m), 8);
        assert_eq!(offset_of!(OrbitPatchInfo, semi_major_axis_m), 16);
        assert_eq!(offset_of!(OrbitPatchInfo, eccentricity), 24);
        assert_eq!(offset_of!(OrbitPatchInfo, inclination_rad), 32);
        assert_eq!(offset_of!(OrbitPatchInfo, lan_rad), 40);
        assert_eq!(offset_of!(OrbitPatchInfo, arg_pe_rad), 48);
        assert_eq!(offset_of!(OrbitPatchInfo, start_ut), 56);
        assert_eq!(offset_of!(OrbitPatchInfo, end_ut), 64);
        assert_eq!(offset_of!(OrbitPatchInfo, body_id), 72);
        assert_eq!(offset_of!(OrbitPatchInfo, end_transition), 76);
        assert_eq!(offset_of!(OrbitPatchInfo, _reserved), 80);

        assert_eq!(size_of::<VesselBounds>(), 48);
        assert_eq!(align_of::<VesselBounds>(), 8);
        assert_eq!(offset_of!(VesselBounds, min_frd), 0);
        assert_eq!(offset_of!(VesselBounds, max_frd), 24);

        assert_eq!(size_of::<GuiEvent>(), 24);
        assert_eq!(align_of::<GuiEvent>(), 8);
        assert_eq!(offset_of!(GuiEvent, widget_h), 0);
        assert_eq!(offset_of!(GuiEvent, value_f64), 8);
        assert_eq!(offset_of!(GuiEvent, event_type), 16);
        assert_eq!(offset_of!(GuiEvent, text_len), 20);
    }

    #[test]
    fn error_status_and_enums() {
        assert_eq!(AbiError::from_i32(0), AbiError::Ok);
        assert_eq!(AbiError::from_i32(42), AbiError::Ok);
        assert!(AbiError::Ok.is_ok());
        assert!(!AbiError::InvalidArg.is_ok());
        assert_eq!(AbiError::from_i32(-1), AbiError::InvalidArg);
        assert_eq!(AbiError::from_i32(-10), AbiError::CapabilityUnsupported);
        assert_eq!(AbiError::from_i32(-999), AbiError::Internal);

        assert_eq!(KwasmStatus::from_i32(1), KwasmStatus::Ok);
        assert_eq!(KwasmStatus::from_i32(-100), KwasmStatus::OutOfFuel);
        assert_eq!(KwasmStatus::from_i32(-103), KwasmStatus::Reentrant);
        assert_eq!(KwasmStatus::from_i32(-4), KwasmStatus::BufferTooSmall);

        assert_eq!(Situation::Prelaunch, Situation::PRELAUNCH);
        assert_eq!(Situation::Docked.as_str(), "DOCKED");
        assert_eq!(Situation(99).as_str(), "UNKNOWN");

        assert_eq!(SasMode::from_u32(10), SasMode::Maneuver);
        assert_eq!(SasMode::from_u32(11), SasMode::Unchanged);
    }
}
