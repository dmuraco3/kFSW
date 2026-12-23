//! Ergonomic `#[repr(C)]` wrappers for `TelemetryFrame` and `ControlCommand` matching
//! `krust_sys` bit-for-bit (verified at compile time).

use krust_sys::{
    CookedFlags, DiscreteTriggers, ModeFlags, SasMode, Situation, TargetType, TlmFlags, ToggleMask,
    CMD_SIZE, TLM_SIZE,
};

use crate::math::{
    orb_antinormal_eci, orb_normal_eci, orb_prograde_eci, orb_radial_in_eci, orb_radial_out_eci,
    orb_retrograde_eci, srf_prograde_eci, srf_retrograde_eci, vertical_up_eci, Quatd, Vec3d,
};

#[inline]
fn clamp_finite_f32(value: f32, min: f32, max: f32) -> f32 {
    if !value.is_finite() {
        0.0
    } else {
        value.clamp(min, max)
    }
}

/// Fixed 50 Hz telemetry snapshot passed to [`crate::FlightSoftware::tick`] (size 416, align 8).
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
    pub situation: Situation,
    pub flags: TlmFlags,
    pub action_groups: u32,
    pub steering_error_rad: f64,
}

impl TelemetryFrame {
    /// Creates a zeroed frame with `struct_size = TLM_SIZE` and identity attitude.
    #[inline]
    pub fn new() -> Self {
        Self {
            struct_size: TLM_SIZE,
            ..Self::default()
        }
    }

    #[inline]
    pub fn speed_srf(&self) -> f64 {
        self.vel_srf.norm()
    }

    #[inline]
    pub fn speed_eci(&self) -> f64 {
        self.vel_eci.norm()
    }

    #[inline]
    pub fn has_flag(&self, flag: TlmFlags) -> bool {
        self.flags.contains(flag)
    }

    #[inline]
    pub fn has_control_auth(&self) -> bool {
        self.flags.contains(TlmFlags::HAS_CONTROL_AUTH)
    }

    #[inline]
    pub fn sas_on(&self) -> bool {
        self.flags.contains(TlmFlags::SAS_ON)
    }

    #[inline]
    pub fn rcs_on(&self) -> bool {
        self.flags.contains(TlmFlags::RCS_ON)
    }

    #[inline]
    pub fn gear_on(&self) -> bool {
        self.flags.contains(TlmFlags::GEAR_ON)
    }

    #[inline]
    pub fn brakes_on(&self) -> bool {
        self.flags.contains(TlmFlags::BRAKES_ON)
    }

    #[inline]
    pub fn lights_on(&self) -> bool {
        self.flags.contains(TlmFlags::LIGHTS_ON)
    }

    #[inline]
    pub fn resumed_from_warp(&self) -> bool {
        self.flags.contains(TlmFlags::RESUMED_FROM_WARP)
    }

    #[inline]
    pub fn flameout_detected(&self) -> bool {
        self.flags.contains(TlmFlags::FLAMEOUT_DETECTED)
    }

    /// Returns the state of KSP Custom01–Custom10 (`1..=10`), or `false` if out of range.
    #[inline]
    pub fn action_group(&self, group_1_to_10: u8) -> bool {
        if !(1..=10).contains(&group_1_to_10) {
            return false;
        }
        (self.action_groups & (1u32 << (group_1_to_10 - 1))) != 0
    }

    #[inline]
    pub fn target_kind(&self) -> TargetType {
        TargetType(self.target_type)
    }

    #[inline]
    pub fn as_raw(&self) -> &krust_sys::TelemetryFrame {
        // SAFETY: Layout identity is verified by compile-time assertions below.
        unsafe { &*(self as *const Self).cast::<krust_sys::TelemetryFrame>() }
    }

    #[inline]
    pub fn as_raw_mut(&mut self) -> &mut krust_sys::TelemetryFrame {
        // SAFETY: Layout identity is verified by compile-time assertions below.
        unsafe { &mut *(self as *mut Self).cast::<krust_sys::TelemetryFrame>() }
    }
}

/// Fixed 50 Hz control command populated by [`crate::FlightSoftware::tick`] (size 112, align 8).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct ControlCommand {
    pub struct_size: u32,
    pub mode_flags: ModeFlags,
    pub pitch: f32,
    pub yaw: f32,
    pub roll: f32,
    pub throttle: f32,
    pub translate_x: f32,
    pub translate_y: f32,
    pub translate_z: f32,
    pub wheel_throttle: f32,
    pub wheel_steer: f32,
    pub discrete_triggers: DiscreteTriggers,
    pub toggle_mask: ToggleMask,
    pub toggle_values: ToggleMask,
    pub custom_ag_mask: u32,
    pub custom_ag_values: u32,
    pub cooked_target_eci: Quatd,
    pub cooked_max_stopping_time: f32,
    pub cooked_flags: CookedFlags,
    pub sas_mode: u32,
    pub _pad0: u32,
}

impl ControlCommand {
    /// Creates a fail-safe zeroed command with `struct_size = CMD_SIZE`.
    #[inline]
    pub fn new() -> Self {
        Self {
            struct_size: CMD_SIZE,
            ..Self::default()
        }
    }

    /// Overrides main throttle, clamping finite values to `[0.0, 1.0]` (`NaN`/`Inf` → `0.0`).
    #[inline]
    pub fn set_throttle(&mut self, throttle: f32) {
        self.mode_flags.insert(ModeFlags::THROTTLE);
        self.throttle = clamp_finite_f32(throttle, 0.0, 1.0);
    }

    /// Writes raw pitch/yaw/roll inputs, clamping finite values to `[-1.0, 1.0]`.
    #[inline]
    pub fn set_raw_attitude(&mut self, pitch: f32, yaw: f32, roll: f32) {
        self.mode_flags.insert(ModeFlags::RAW_ATTITUDE);
        self.pitch = clamp_finite_f32(pitch, -1.0, 1.0);
        self.yaw = clamp_finite_f32(yaw, -1.0, 1.0);
        self.roll = clamp_finite_f32(roll, -1.0, 1.0);
    }

    /// Requests disabling stock SAS while `RAW_ATTITUDE` is active.
    #[inline]
    pub fn set_override_sas(&mut self, override_sas: bool) {
        self.mode_flags.set(ModeFlags::OVERRIDE_SAS, override_sas);
    }

    /// Writes FRD RCS translation inputs `(fore, starboard, ventral)`, clamped to `[-1.0, 1.0]`.
    #[inline]
    pub fn set_translation(&mut self, x: f32, y: f32, z: f32) {
        self.mode_flags.insert(ModeFlags::TRANSLATION);
        self.translate_x = clamp_finite_f32(x, -1.0, 1.0);
        self.translate_y = clamp_finite_f32(y, -1.0, 1.0);
        self.translate_z = clamp_finite_f32(z, -1.0, 1.0);
    }

    /// Writes rover wheel throttle and steering inputs, clamped to `[-1.0, 1.0]`.
    #[inline]
    pub fn set_wheel(&mut self, throttle: f32, steer: f32) {
        self.mode_flags.insert(ModeFlags::WHEEL);
        self.wheel_throttle = clamp_finite_f32(throttle, -1.0, 1.0);
        self.wheel_steer = clamp_finite_f32(steer, -1.0, 1.0);
    }

    /// Enables host cooked steering targeting `target_eci` (roll-free, default stopping time).
    #[inline]
    pub fn set_cooked_steering(&mut self, target_eci: Quatd) {
        self.set_cooked_steering_with_options(target_eci, 0.0, false);
    }

    /// Enables host cooked steering with explicit stopping time (`0.0` = host default `2.0 s`)
    /// and optional roll lock.
    #[inline]
    pub fn set_cooked_steering_with_options(
        &mut self,
        target_eci: Quatd,
        max_stopping_time_s: f32,
        lock_roll: bool,
    ) {
        self.mode_flags.insert(ModeFlags::COOKED_STEERING);
        self.cooked_target_eci = target_eci.normalized();
        self.cooked_max_stopping_time = if max_stopping_time_s.is_finite() && max_stopping_time_s > 0.0
        {
            max_stopping_time_s
        } else {
            0.0
        };
        self.cooked_flags.set(CookedFlags::LOCK_ROLL, lock_roll);
    }

    /// Enables host cooked steering targeting `target_eci` with explicit roll-lock and stopping time
    /// (`0.0` = host default `2.0 s`).
    #[inline]
    pub fn steer_direction_eci(
        &mut self,
        target_quat: Quatd,
        lock_roll: bool,
        max_stopping_time_s: f32,
    ) {
        self.set_cooked_steering_with_options(target_quat, max_stopping_time_s, lock_roll);
    }

    /// Convenience helper targeting a local topocentric heading and pitch (radians, roll-free).
    #[inline]
    pub fn steer_heading_pitch(&mut self, heading_rad: f64, pitch_rad: f64, tlm: &TelemetryFrame) {
        self.set_cooked_steering(Quatd::from_heading_pitch_roll(
            heading_rad,
            pitch_rad,
            0.0,
            tlm,
        ));
    }

    /// Convenience helper targeting a local topocentric heading, pitch, and roll (radians, roll-locked).
    #[inline]
    pub fn steer_heading_pitch_roll(
        &mut self,
        heading_rad: f64,
        pitch_rad: f64,
        roll_rad: f64,
        tlm: &TelemetryFrame,
    ) {
        self.steer_direction_eci(
            Quatd::from_heading_pitch_roll(heading_rad, pitch_rad, roll_rad, tlm),
            true,
            0.0,
        );
    }

    /// Aligns vessel nose (`+X_body`) along any arbitrary ECI direction vector (roll-free).
    /// Falls back to local vertical-up if `dir_eci` is zero or non-finite.
    #[inline]
    pub fn steer_vector_eci(&mut self, dir_eci: Vec3d, tlm: &TelemetryFrame) {
        let up = vertical_up_eci(tlm);
        let dir = dir_eci.normalized_or(up);
        self.set_cooked_steering(Quatd::from_look_dir(dir, up));
    }

    /// Aligns vessel nose with surface prograde (`tlm.vel_srf`, roll-free).
    /// Falls back to local vertical-up when `|vel_srf| < 1.0 m/s`.
    #[inline]
    pub fn steer_srf_prograde(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(srf_prograde_eci(tlm), tlm);
    }

    /// Aligns vessel nose with surface retrograde (`-tlm.vel_srf`, roll-free).
    /// Falls back to local vertical-up when `|vel_srf| < 1.0 m/s`.
    #[inline]
    pub fn steer_srf_retrograde(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(srf_retrograde_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital prograde (`tlm.vel_eci`, roll-free).
    /// Falls back to local vertical-up when `|vel_eci| < 1.0 m/s`.
    #[inline]
    pub fn steer_orb_prograde(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_prograde_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital retrograde (`-tlm.vel_eci`, roll-free).
    /// Falls back to local vertical-up when `|vel_eci| < 1.0 m/s`.
    #[inline]
    pub fn steer_orb_retrograde(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_retrograde_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital normal (`pos_eci × vel_eci`, roll-free).
    #[inline]
    pub fn steer_normal(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_normal_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital antinormal (`-(pos_eci × vel_eci)`, roll-free).
    #[inline]
    pub fn steer_antinormal(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_antinormal_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital radial-out (`vel_eci × (pos_eci × vel_eci)`, roll-free).
    #[inline]
    pub fn steer_radial_out(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_radial_out_eci(tlm), tlm);
    }

    /// Aligns vessel nose with orbital radial-in (`-(vel_eci × (pos_eci × vel_eci))`, roll-free).
    #[inline]
    pub fn steer_radial_in(&mut self, tlm: &TelemetryFrame) {
        self.steer_vector_eci(orb_radial_in_eci(tlm), tlm);
    }

    /// Fires the next stage once.
    #[inline]
    pub fn trigger_stage(&mut self) {
        self.discrete_triggers.insert(DiscreteTriggers::STAGE);
    }

    /// Fires KSP's stock Abort action group directly (does not re-enter `on_abort`).
    #[inline]
    pub fn trigger_stock_abort(&mut self) {
        self.discrete_triggers.insert(DiscreteTriggers::ABORT);
    }

    #[inline]
    fn set_toggle(&mut self, flag: ToggleMask, on: bool) {
        self.toggle_mask.insert(flag);
        self.toggle_values.set(flag, on);
    }

    #[inline]
    pub fn set_sas(&mut self, on: bool) {
        self.set_toggle(ToggleMask::SAS, on);
    }

    #[inline]
    pub fn set_rcs(&mut self, on: bool) {
        self.set_toggle(ToggleMask::RCS, on);
    }

    #[inline]
    pub fn set_gear(&mut self, on: bool) {
        self.set_toggle(ToggleMask::GEAR, on);
    }

    #[inline]
    pub fn set_brakes(&mut self, on: bool) {
        self.set_toggle(ToggleMask::BRAKES, on);
    }

    #[inline]
    pub fn set_lights(&mut self, on: bool) {
        self.set_toggle(ToggleMask::LIGHTS, on);
    }

    #[inline]
    pub fn set_sas_mode(&mut self, mode: SasMode) {
        self.sas_mode = mode as u32;
    }

    /// Sets KSP Custom01–Custom10 (`1..=10`). Out-of-range group numbers are ignored.
    #[inline]
    pub fn set_custom_ag(&mut self, group_1_to_10: u8, on: bool) {
        if !(1..=10).contains(&group_1_to_10) {
            return;
        }
        let bit = 1u32 << (group_1_to_10 - 1);
        self.custom_ag_mask |= bit;
        if on {
            self.custom_ag_values |= bit;
        } else {
            self.custom_ag_values &= !bit;
        }
    }

    #[inline]
    pub fn as_raw(&self) -> &krust_sys::ControlCommand {
        // SAFETY: Layout identity is verified by compile-time assertions below.
        unsafe { &*(self as *const Self).cast::<krust_sys::ControlCommand>() }
    }

    #[inline]
    pub fn as_raw_mut(&mut self) -> &mut krust_sys::ControlCommand {
        // SAFETY: Layout identity is verified by compile-time assertions below.
        unsafe { &mut *(self as *mut Self).cast::<krust_sys::ControlCommand>() }
    }
}

// ---------------------------------------------------------------------------
// Compile-Time Layout Equivalence Assertions (krust vs krust_sys)
// ---------------------------------------------------------------------------

const _: () = {
    use core::mem::{align_of, offset_of, size_of};

    assert!(size_of::<Vec3d>() == size_of::<krust_sys::Vec3d>());
    assert!(align_of::<Vec3d>() == align_of::<krust_sys::Vec3d>());
    assert!(offset_of!(Vec3d, x) == offset_of!(krust_sys::Vec3d, x));
    assert!(offset_of!(Vec3d, y) == offset_of!(krust_sys::Vec3d, y));
    assert!(offset_of!(Vec3d, z) == offset_of!(krust_sys::Vec3d, z));

    assert!(size_of::<Quatd>() == size_of::<krust_sys::Quatd>());
    assert!(align_of::<Quatd>() == align_of::<krust_sys::Quatd>());
    assert!(offset_of!(Quatd, x) == offset_of!(krust_sys::Quatd, x));
    assert!(offset_of!(Quatd, y) == offset_of!(krust_sys::Quatd, y));
    assert!(offset_of!(Quatd, z) == offset_of!(krust_sys::Quatd, z));
    assert!(offset_of!(Quatd, w) == offset_of!(krust_sys::Quatd, w));

    assert!(size_of::<TelemetryFrame>() == size_of::<krust_sys::TelemetryFrame>());
    assert!(align_of::<TelemetryFrame>() == align_of::<krust_sys::TelemetryFrame>());
    assert!(offset_of!(TelemetryFrame, struct_size) == offset_of!(krust_sys::TelemetryFrame, struct_size));
    assert!(offset_of!(TelemetryFrame, tick_count) == offset_of!(krust_sys::TelemetryFrame, tick_count));
    assert!(offset_of!(TelemetryFrame, ut) == offset_of!(krust_sys::TelemetryFrame, ut));
    assert!(offset_of!(TelemetryFrame, met) == offset_of!(krust_sys::TelemetryFrame, met));
    assert!(offset_of!(TelemetryFrame, dt) == offset_of!(krust_sys::TelemetryFrame, dt));
    assert!(offset_of!(TelemetryFrame, pos_eci) == offset_of!(krust_sys::TelemetryFrame, pos_eci));
    assert!(offset_of!(TelemetryFrame, vel_eci) == offset_of!(krust_sys::TelemetryFrame, vel_eci));
    assert!(offset_of!(TelemetryFrame, vel_srf) == offset_of!(krust_sys::TelemetryFrame, vel_srf));
    assert!(offset_of!(TelemetryFrame, attitude_eci) == offset_of!(krust_sys::TelemetryFrame, attitude_eci));
    assert!(offset_of!(TelemetryFrame, ang_vel_body) == offset_of!(krust_sys::TelemetryFrame, ang_vel_body));
    assert!(offset_of!(TelemetryFrame, altitude_asl) == offset_of!(krust_sys::TelemetryFrame, altitude_asl));
    assert!(offset_of!(TelemetryFrame, altitude_radar) == offset_of!(krust_sys::TelemetryFrame, altitude_radar));
    assert!(offset_of!(TelemetryFrame, latitude) == offset_of!(krust_sys::TelemetryFrame, latitude));
    assert!(offset_of!(TelemetryFrame, longitude) == offset_of!(krust_sys::TelemetryFrame, longitude));
    assert!(offset_of!(TelemetryFrame, apoapsis) == offset_of!(krust_sys::TelemetryFrame, apoapsis));
    assert!(offset_of!(TelemetryFrame, periapsis) == offset_of!(krust_sys::TelemetryFrame, periapsis));
    assert!(offset_of!(TelemetryFrame, time_to_ap) == offset_of!(krust_sys::TelemetryFrame, time_to_ap));
    assert!(offset_of!(TelemetryFrame, time_to_pe) == offset_of!(krust_sys::TelemetryFrame, time_to_pe));
    assert!(offset_of!(TelemetryFrame, inclination) == offset_of!(krust_sys::TelemetryFrame, inclination));
    assert!(offset_of!(TelemetryFrame, eccentricity) == offset_of!(krust_sys::TelemetryFrame, eccentricity));
    assert!(offset_of!(TelemetryFrame, semi_major_axis) == offset_of!(krust_sys::TelemetryFrame, semi_major_axis));
    assert!(offset_of!(TelemetryFrame, lan) == offset_of!(krust_sys::TelemetryFrame, lan));
    assert!(offset_of!(TelemetryFrame, arg_pe) == offset_of!(krust_sys::TelemetryFrame, arg_pe));
    assert!(offset_of!(TelemetryFrame, true_anomaly) == offset_of!(krust_sys::TelemetryFrame, true_anomaly));
    assert!(offset_of!(TelemetryFrame, mass) == offset_of!(krust_sys::TelemetryFrame, mass));
    assert!(offset_of!(TelemetryFrame, max_thrust) == offset_of!(krust_sys::TelemetryFrame, max_thrust));
    assert!(offset_of!(TelemetryFrame, current_thrust) == offset_of!(krust_sys::TelemetryFrame, current_thrust));
    assert!(offset_of!(TelemetryFrame, isp) == offset_of!(krust_sys::TelemetryFrame, isp));
    assert!(offset_of!(TelemetryFrame, dynamic_pressure) == offset_of!(krust_sys::TelemetryFrame, dynamic_pressure));
    assert!(offset_of!(TelemetryFrame, static_pressure) == offset_of!(krust_sys::TelemetryFrame, static_pressure));
    assert!(offset_of!(TelemetryFrame, atm_density) == offset_of!(krust_sys::TelemetryFrame, atm_density));
    assert!(offset_of!(TelemetryFrame, mach) == offset_of!(krust_sys::TelemetryFrame, mach));
    assert!(offset_of!(TelemetryFrame, body_mu) == offset_of!(krust_sys::TelemetryFrame, body_mu));
    assert!(offset_of!(TelemetryFrame, body_radius) == offset_of!(krust_sys::TelemetryFrame, body_radius));
    assert!(offset_of!(TelemetryFrame, electric_charge) == offset_of!(krust_sys::TelemetryFrame, electric_charge));
    assert!(offset_of!(TelemetryFrame, electric_charge_max) == offset_of!(krust_sys::TelemetryFrame, electric_charge_max));
    assert!(offset_of!(TelemetryFrame, commnet_signal) == offset_of!(krust_sys::TelemetryFrame, commnet_signal));
    assert!(offset_of!(TelemetryFrame, main_body_id) == offset_of!(krust_sys::TelemetryFrame, main_body_id));
    assert!(offset_of!(TelemetryFrame, target_type) == offset_of!(krust_sys::TelemetryFrame, target_type));
    assert!(offset_of!(TelemetryFrame, body_rot_angle) == offset_of!(krust_sys::TelemetryFrame, body_rot_angle));
    assert!(offset_of!(TelemetryFrame, current_stage) == offset_of!(krust_sys::TelemetryFrame, current_stage));
    assert!(offset_of!(TelemetryFrame, situation) == offset_of!(krust_sys::TelemetryFrame, situation));
    assert!(offset_of!(TelemetryFrame, flags) == offset_of!(krust_sys::TelemetryFrame, flags));
    assert!(offset_of!(TelemetryFrame, action_groups) == offset_of!(krust_sys::TelemetryFrame, action_groups));
    assert!(offset_of!(TelemetryFrame, steering_error_rad) == offset_of!(krust_sys::TelemetryFrame, steering_error_rad));

    assert!(size_of::<ControlCommand>() == size_of::<krust_sys::ControlCommand>());
    assert!(align_of::<ControlCommand>() == align_of::<krust_sys::ControlCommand>());
    assert!(offset_of!(ControlCommand, struct_size) == offset_of!(krust_sys::ControlCommand, struct_size));
    assert!(offset_of!(ControlCommand, mode_flags) == offset_of!(krust_sys::ControlCommand, mode_flags));
    assert!(offset_of!(ControlCommand, pitch) == offset_of!(krust_sys::ControlCommand, pitch));
    assert!(offset_of!(ControlCommand, yaw) == offset_of!(krust_sys::ControlCommand, yaw));
    assert!(offset_of!(ControlCommand, roll) == offset_of!(krust_sys::ControlCommand, roll));
    assert!(offset_of!(ControlCommand, throttle) == offset_of!(krust_sys::ControlCommand, throttle));
    assert!(offset_of!(ControlCommand, translate_x) == offset_of!(krust_sys::ControlCommand, translate_x));
    assert!(offset_of!(ControlCommand, translate_y) == offset_of!(krust_sys::ControlCommand, translate_y));
    assert!(offset_of!(ControlCommand, translate_z) == offset_of!(krust_sys::ControlCommand, translate_z));
    assert!(offset_of!(ControlCommand, wheel_throttle) == offset_of!(krust_sys::ControlCommand, wheel_throttle));
    assert!(offset_of!(ControlCommand, wheel_steer) == offset_of!(krust_sys::ControlCommand, wheel_steer));
    assert!(offset_of!(ControlCommand, discrete_triggers) == offset_of!(krust_sys::ControlCommand, discrete_triggers));
    assert!(offset_of!(ControlCommand, toggle_mask) == offset_of!(krust_sys::ControlCommand, toggle_mask));
    assert!(offset_of!(ControlCommand, toggle_values) == offset_of!(krust_sys::ControlCommand, toggle_values));
    assert!(offset_of!(ControlCommand, custom_ag_mask) == offset_of!(krust_sys::ControlCommand, custom_ag_mask));
    assert!(offset_of!(ControlCommand, custom_ag_values) == offset_of!(krust_sys::ControlCommand, custom_ag_values));
    assert!(offset_of!(ControlCommand, cooked_target_eci) == offset_of!(krust_sys::ControlCommand, cooked_target_eci));
    assert!(offset_of!(ControlCommand, cooked_max_stopping_time) == offset_of!(krust_sys::ControlCommand, cooked_max_stopping_time));
    assert!(offset_of!(ControlCommand, cooked_flags) == offset_of!(krust_sys::ControlCommand, cooked_flags));
    assert!(offset_of!(ControlCommand, sas_mode) == offset_of!(krust_sys::ControlCommand, sas_mode));
    assert!(offset_of!(ControlCommand, _pad0) == offset_of!(krust_sys::ControlCommand, _pad0));
};
