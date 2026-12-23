//! Reference Milestone 4 `kRust` flight software: `GravityTurnM4`.
//!
//! Hands-free Kerbin orbit insertion (85 km circular orbit by default) powered purely by
//! `kFSW`'s host `CookedSteeringController` (`steer_heading_pitch`, `steer_srf_prograde`,
//! and `steer_orb_prograde` — zero stock SAS dependency!).

use core::f64::consts::FRAC_PI_2;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

fn default_ap_m() -> f64 {
    85_000.0
}

fn default_stopping_time_s() -> f32 {
    2.0
}

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Prelaunch,
    VerticalAscent,
    GravityTurn,
    CoastToAp,
    Circularize,
    Orbit,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct GravityTurnState {
    pub phase: Phase,
    #[serde(default = "default_ap_m")]
    pub target_ap_m: f64,
    #[serde(default)]
    pub target_inc_rad: f64,
    #[serde(default = "default_stopping_time_s")]
    pub max_stopping_time_s: f32,
    #[serde(default)]
    pub stage_cooldown_until_ut: f64,
    #[serde(default)]
    pub abort_requested: bool,
}

impl Default for GravityTurnState {
    fn default() -> Self {
        Self {
            phase: Phase::Prelaunch,
            target_ap_m: default_ap_m(),
            target_inc_rad: 0.0,
            max_stopping_time_s: default_stopping_time_s(),
            stage_cooldown_until_ut: 0.0,
            abort_requested: false,
        }
    }
}

pub struct GravityTurnM4 {
    state: GravityTurnState,
    throttle_pid: PidController,
    circ_error_primed: bool,
}

impl GravityTurnM4 {
    const VERTICAL_CLEAR_ALT_M: f64 = 1_000.0;
    const VERTICAL_CLEAR_SPEED_MPS: f64 = 60.0;
    const GRAVITY_TURN_END_ALT_M: f64 = 45_000.0;
    const MIN_PITCH_DEG: f64 = 5.0;
    const LOW_TAP_GUARD_ALT_M: f64 = 35_000.0;
    const LOW_TAP_THRESHOLD_S: f64 = 18.0;
    const LOW_TAP_MIN_PITCH_DEG: f64 = 12.0;
    const MAX_Q_ENGAGE_PA: f64 = 25_000.0;
    const MAX_Q_LIMIT_PA: f64 = 35_000.0;
    const CIRC_DEFAULT_BURN_TIME_S: f64 = 20.0;
    const CIRC_MIN_BURN_TIME_S: f64 = 2.0;
    const CIRC_MAX_BURN_TIME_S: f64 = 300.0;
    const CIRC_MIN_LEAD_S: f64 = 5.0;
    const CIRC_MAX_LEAD_S: f64 = 120.0;
    const CIRC_LEAD_BIAS_S: f64 = 2.0;
    const CIRC_MIN_ALT_M: f64 = 65_000.0;
    const CIRC_ALIGN_GATE_DEG: f64 = 15.0;
    const CIRC_TAPER_ERR_M: f64 = 15_000.0;
    const CIRC_TAPER_DV_MPS: f64 = 120.0;
    const ORBIT_PE_TOLERANCE_M: f64 = 2_000.0;
    const SAFE_ORBIT_PE_M: f64 = 72_000.0;
    const AP_OVERSHOOT_CUTOFF_M: f64 = 15_000.0;
    const MIN_ASCENT_THROTTLE: f64 = 0.35;
    const MIN_CIRC_THROTTLE: f64 = 0.15;
    const STAGE_COOLDOWN_S: f64 = 1.5;
    const G0_MPS2: f64 = 9.80665;

    fn new_throttle_pid() -> PidController {
        PidController::new(0.00008, 0.00001, 0.00002, Self::MIN_ASCENT_THROTTLE - 1.0, 0.0)
    }

    fn safe_dt(tlm: &TelemetryFrame) -> f64 {
        if tlm.dt > 0.0 && tlm.dt.is_finite() {
            tlm.dt
        } else {
            0.02
        }
    }

    fn apply_stopping_time(&self, cmd: &mut ControlCommand) {
        if cmd.mode_flags.contains(ModeFlags::COOKED_STEERING) {
            let t = self.state.max_stopping_time_s;
            cmd.cooked_max_stopping_time = if t.is_finite() && t > 0.0 {
                t.clamp(0.1, 20.0)
            } else {
                default_stopping_time_s()
            };
        }
    }

    fn maybe_auto_stage(&mut self, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if tlm.flags.contains(TlmFlags::FLAMEOUT_DETECTED)
            && tlm.current_stage > 0
            && tlm.ut.is_finite()
            && (!self.state.stage_cooldown_until_ut.is_finite()
                || tlm.ut >= self.state.stage_cooldown_until_ut)
        {
            cmd.trigger_stage();
            self.state.stage_cooldown_until_ut = tlm.ut + Self::STAGE_COOLDOWN_S;
        }
    }

    fn launch_heading_rad(&self) -> f64 {
        FRAC_PI_2 - self.state.target_inc_rad
    }

    /// Computes vis-viva circularization delta-v at apoapsis (`None` if body parameters are unavailable).
    fn vis_viva_circ_dv_at_ap(tlm: &TelemetryFrame) -> Option<f64> {
        let mu = tlm.body_mu;
        let radius = tlm.body_radius;
        if !mu.is_finite() || mu <= 0.0 || !radius.is_finite() || radius <= 0.0 {
            return None;
        }
        if !tlm.apoapsis.is_finite() {
            return None;
        }
        let r_ap = radius + tlm.apoapsis;
        if !r_ap.is_finite() || r_ap <= 0.0 {
            return None;
        }
        let a = if tlm.semi_major_axis.is_finite() && tlm.semi_major_axis > 0.0 {
            tlm.semi_major_axis
        } else if tlm.periapsis.is_finite() {
            0.5 * (2.0 * radius + tlm.apoapsis + tlm.periapsis)
        } else {
            return None;
        };
        if !a.is_finite() || a <= 0.0 {
            return None;
        }
        let v_ap_sq = (mu * (2.0 / r_ap - 1.0 / a)).max(0.0);
        let v_ap = v_ap_sq.sqrt();
        let v_circ = (mu / r_ap).sqrt();
        Some((v_circ - v_ap).max(0.0))
    }

    /// Estimates burn duration in seconds using Tsiolkovsky's rocket equation when Isp is known.
    fn estimate_burn_time_s(dv: f64, tlm: &TelemetryFrame) -> f64 {
        if !dv.is_finite() || dv < 0.0 {
            return Self::CIRC_DEFAULT_BURN_TIME_S;
        }
        let has_thrust_mass = tlm.max_thrust.is_finite()
            && tlm.max_thrust > 1.0
            && tlm.mass.is_finite()
            && tlm.mass > 1.0;
        if !has_thrust_mass {
            return Self::CIRC_DEFAULT_BURN_TIME_S;
        }
        let t_burn = if tlm.isp.is_finite() && tlm.isp > 1.0 {
            let v_e = tlm.isp * Self::G0_MPS2;
            let mdot = tlm.max_thrust / v_e;
            (tlm.mass / mdot) * (1.0 - (-dv / v_e).exp())
        } else {
            dv / (tlm.max_thrust / tlm.mass)
        };
        if t_burn.is_finite() {
            t_burn.clamp(Self::CIRC_MIN_BURN_TIME_S, Self::CIRC_MAX_BURN_TIME_S)
        } else {
            Self::CIRC_DEFAULT_BURN_TIME_S
        }
    }

    /// Returns `(r_hat, horiz_pro)` in ECI, falling back to orbital prograde when degenerate.
    fn local_horizontal_frame(tlm: &TelemetryFrame) -> (Vec3d, Vec3d) {
        let r_hat = tlm.pos_eci.normalized();
        let h_hat = tlm.pos_eci.cross(tlm.vel_eci).normalized();
        let horiz_pro = if r_hat != Vec3d::ZERO && h_hat != Vec3d::ZERO {
            h_hat.cross(r_hat).normalized()
        } else {
            Vec3d::ZERO
        };
        let horiz_pro = if horiz_pro != Vec3d::ZERO {
            horiz_pro
        } else {
            krust::math::orb_prograde_eci(tlm)
        };
        (r_hat, horiz_pro)
    }
}

#[krust::commands]
impl GravityTurnM4 {
    /// Set target apoapsis (km) and optional inclination (deg).
    #[krust::command(name = "set_ap")]
    fn set_apoapsis(
        &mut self,
        ctx: &mut FlightContext,
        ap_km: f64,
        #[arg(default = 0.0)] inc_deg: f64,
    ) -> Result<String, String> {
        if !ap_km.is_finite() || !(70.0..=80_000.0).contains(&ap_km) {
            return Err("Apoapsis must be a finite value between 70 and 80000 km".into());
        }
        if !inc_deg.is_finite() || !(-180.0..=180.0).contains(&inc_deg) {
            return Err("Inclination must be a finite value between -180 and 180 deg".into());
        }

        self.state.target_ap_m = ap_km * 1000.0;
        self.state.target_inc_rad = inc_deg.to_radians();
        ctx.info(format_args!(
            "Target updated: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"
        ));
        Ok(format!("OK: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"))
    }

    /// Tune cooked-steering max stopping time in seconds (0.1..=20.0).
    #[krust::command(name = "set_stopping_time")]
    fn set_stopping_time(
        &mut self,
        ctx: &mut FlightContext,
        seconds: f64,
    ) -> Result<String, String> {
        if !seconds.is_finite() || !(0.1..=20.0).contains(&seconds) {
            return Err("Stopping time must be between 0.1 and 20.0 seconds".into());
        }
        self.state.max_stopping_time_s = seconds as f32;
        ctx.info(format_args!("Stopping time set to {seconds:.2} s"));
        Ok(format!("OK: max_stopping_time={seconds:.2} s"))
    }

    /// Report current mission phase, target orbit, and steering tuning.
    #[krust::command(name = "mission_status")]
    fn mission_status(&mut self, _ctx: &mut FlightContext) -> Result<String, String> {
        Ok(format!(
            "phase={:?} ap_km={:.1} inc_deg={:.1} stop_s={:.2} abort={}",
            self.state.phase,
            self.state.target_ap_m / 1000.0,
            self.state.target_inc_rad.to_degrees(),
            self.state.max_stopping_time_s,
            self.state.abort_requested
        ))
    }
}

#[krust::app(commands)]
impl FlightSoftware for GravityTurnM4 {
    type State = GravityTurnState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("GravityTurnM4 ready (cooked steering). Commands: set_ap, set_stopping_time, mission_status");
        ctx.set_status("PRELAUNCH: ready");
        Self {
            state: GravityTurnState::default(),
            throttle_pid: Self::new_throttle_pid(),
            circ_error_primed: false,
        }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        match self.state.phase {
            Phase::Prelaunch => match tlm.situation {
                Situation::Prelaunch => {
                    cmd.steer_heading_pitch(self.launch_heading_rad(), FRAC_PI_2, tlm);
                    self.apply_stopping_time(cmd);
                    cmd.set_throttle(1.0);
                    cmd.trigger_stage();
                    ctx.set_status("PRELAUNCH: Liftoff");
                    self.state.phase = Phase::VerticalAscent;
                }
                Situation::Orbiting | Situation::Escaping => {
                    ctx.set_status("ORBIT ACHIEVED");
                    self.state.phase = Phase::Orbit;
                }
                _ => {
                    ctx.set_status("ASCENT: resuming");
                    self.state.phase = Phase::GravityTurn;
                }
            },

            Phase::VerticalAscent => {
                cmd.steer_heading_pitch(self.launch_heading_rad(), FRAC_PI_2, tlm);
                self.apply_stopping_time(cmd);
                cmd.set_throttle(1.0);
                self.maybe_auto_stage(tlm, cmd);

                if tlm.speed_srf() >= Self::VERTICAL_CLEAR_SPEED_MPS
                    || tlm.altitude_asl >= Self::VERTICAL_CLEAR_ALT_M
                {
                    ctx.info("Clearing pad; starting gravity turn.");
                    self.state.phase = Phase::GravityTurn;
                }

                ctx.set_status(format_args!(
                    "VERT | Alt {:.0} m | Err {:.1} deg",
                    tlm.altitude_asl,
                    tlm.steering_error_rad.to_degrees()
                ));
            }

            Phase::GravityTurn => {
                let turn_span = Self::GRAVITY_TURN_END_ALT_M - Self::VERTICAL_CLEAR_ALT_M;
                let frac = ((tlm.altitude_asl - Self::VERTICAL_CLEAR_ALT_M) / turn_span)
                    .clamp(0.0, 1.0);
                let mut pitch_rad = (FRAC_PI_2 * (1.0 - frac).powf(0.65))
                    .max(Self::MIN_PITCH_DEG.to_radians());

                let low_tap_guard = tlm.altitude_asl > Self::LOW_TAP_GUARD_ALT_M
                    && tlm.time_to_ap.is_finite()
                    && tlm.time_to_ap > 0.0
                    && tlm.time_to_ap < Self::LOW_TAP_THRESHOLD_S;
                if low_tap_guard {
                    pitch_rad = pitch_rad.max(Self::LOW_TAP_MIN_PITCH_DEG.to_radians());
                }

                let use_srf_prograde =
                    !low_tap_guard && tlm.altitude_asl > Self::GRAVITY_TURN_END_ALT_M && tlm.eccentricity < 1.0;
                if use_srf_prograde {
                    cmd.steer_srf_prograde(tlm);
                } else {
                    cmd.steer_heading_pitch(self.launch_heading_rad(), pitch_rad, tlm);
                }
                self.apply_stopping_time(cmd);

                let throttle = if tlm.dynamic_pressure > Self::MAX_Q_ENGAGE_PA {
                    let adj = self.throttle_pid.update(
                        Self::MAX_Q_LIMIT_PA,
                        tlm.dynamic_pressure,
                        Self::safe_dt(tlm),
                    );
                    (1.0 + adj).clamp(Self::MIN_ASCENT_THROTTLE, 1.0) as f32
                } else {
                    self.throttle_pid.reset();
                    1.0
                };
                cmd.set_throttle(throttle);
                self.maybe_auto_stage(tlm, cmd);

                if tlm.apoapsis >= self.state.target_ap_m {
                    cmd.set_throttle(0.0);
                    ctx.info(format_args!(
                        "MECO at Ap {:.1} km; coasting to apoapsis.",
                        tlm.apoapsis / 1000.0
                    ));
                    ctx.set_status(format_args!("COAST | T-Ap {:.1}s", tlm.time_to_ap));
                    self.state.phase = Phase::CoastToAp;
                } else if use_srf_prograde {
                    ctx.set_status(format_args!(
                        "TURN | Ap {:.1} km | PRO | Err {:.1}",
                        tlm.apoapsis / 1000.0,
                        tlm.steering_error_rad.to_degrees()
                    ));
                } else {
                    ctx.set_status(format_args!(
                        "TURN | Ap {:.1} km | Pit {:.0} deg | Err {:.1}",
                        tlm.apoapsis / 1000.0,
                        pitch_rad.to_degrees(),
                        tlm.steering_error_rad.to_degrees()
                    ));
                }
            }

            Phase::CoastToAp => {
                cmd.steer_orb_prograde(tlm);
                self.apply_stopping_time(cmd);
                cmd.set_throttle(0.0);

                let (dv_circ, t_burn) = match Self::vis_viva_circ_dv_at_ap(tlm) {
                    Some(dv) => (dv, Self::estimate_burn_time_s(dv, tlm)),
                    None => (0.0, Self::CIRC_DEFAULT_BURN_TIME_S),
                };
                let t_lead = (0.5 * t_burn + Self::CIRC_LEAD_BIAS_S)
                    .clamp(Self::CIRC_MIN_LEAD_S, Self::CIRC_MAX_LEAD_S);

                let r_dot_v = tlm.pos_eci.dot(tlm.vel_eci);
                let descending_past_ap =
                    r_dot_v.is_finite() && r_dot_v < 0.0 && tlm.altitude_asl > Self::CIRC_MIN_ALT_M;
                let approaching_ap = tlm.eccentricity >= 0.0
                    && tlm.eccentricity < 1.0
                    && tlm.time_to_ap.is_finite()
                    && tlm.time_to_ap > 0.0
                    && tlm.time_to_ap <= t_lead
                    && tlm.altitude_asl > Self::CIRC_MIN_ALT_M;

                if approaching_ap || descending_past_ap {
                    ctx.info(format_args!(
                        "Entering circularization phase (dV {dv_circ:.1} m/s, burn {t_burn:.1} s, lead {t_lead:.1} s)."
                    ));
                    ctx.set_status(format_args!("CIRC | Pe {:.1} km", tlm.periapsis / 1000.0));
                    self.circ_error_primed = false;
                    self.state.phase = Phase::Circularize;
                } else {
                    ctx.set_status(format_args!(
                        "COAST | T-Ap {:.1}s | Err {:.1} deg",
                        tlm.time_to_ap,
                        tlm.steering_error_rad.to_degrees()
                    ));
                }
            }

            Phase::Circularize => {
                let (r_hat, horiz_pro) = Self::local_horizontal_frame(tlm);
                let v_r = if r_hat != Vec3d::ZERO
                    && tlm.vel_eci.x.is_finite()
                    && tlm.vel_eci.y.is_finite()
                    && tlm.vel_eci.z.is_finite()
                {
                    r_hat.dot(tlm.vel_eci)
                } else {
                    0.0
                };
                let v_h = if tlm.vel_eci.x.is_finite()
                    && tlm.vel_eci.y.is_finite()
                    && tlm.vel_eci.z.is_finite()
                {
                    tlm.vel_eci.dot(horiz_pro)
                } else {
                    0.0
                };
                let r_mag = tlm.pos_eci.norm();
                let has_mu = tlm.body_mu.is_finite()
                    && tlm.body_mu > 0.0
                    && r_mag.is_finite()
                    && r_mag > 0.0;
                let pe_err = self.state.target_ap_m - tlm.periapsis;
                let dv_rem = if has_mu {
                    let v_circ_local = (tlm.body_mu / r_mag).sqrt();
                    (v_circ_local - v_h).max(0.0)
                } else {
                    (pe_err.max(0.0) * 0.01).max(0.0)
                };

                // Steer along local horizontal prograde with a bounded radial adjustment:
                // gentle radial-out when descending with low Pe, slight radial-in when climbing past target Ap.
                let radial_bias = if v_r < 0.0 && tlm.periapsis < Self::SAFE_ORBIT_PE_M {
                    (-v_r / 300.0).clamp(0.0, 0.25)
                } else if v_r > 0.0 && tlm.apoapsis > self.state.target_ap_m + 3_000.0 {
                    -((tlm.apoapsis - (self.state.target_ap_m + 3_000.0)) / 30_000.0).clamp(0.0, 0.15)
                } else {
                    0.0
                };
                let steer_dir = if radial_bias != 0.0 && r_hat != Vec3d::ZERO {
                    (horiz_pro + r_hat * radial_bias).normalized_or(horiz_pro)
                } else {
                    horiz_pro
                };
                cmd.steer_vector_eci(steer_dir, tlm);
                self.apply_stopping_time(cmd);
                self.maybe_auto_stage(tlm, cmd);

                let hyperbolic = !tlm.eccentricity.is_finite()
                    || tlm.eccentricity >= 1.0
                    || tlm.apoapsis < 0.0;
                let target_reached =
                    tlm.periapsis >= self.state.target_ap_m - Self::ORBIT_PE_TOLERANCE_M;
                let overshoot_cutoff = hyperbolic
                    || (tlm.periapsis >= Self::SAFE_ORBIT_PE_M
                        && tlm.apoapsis > self.state.target_ap_m + Self::AP_OVERSHOOT_CUTOFF_M);

                let error_unprimed = !self.circ_error_primed || tlm.resumed_from_warp();
                self.circ_error_primed = !tlm.resumed_from_warp();

                let t_burn_rem = Self::estimate_burn_time_s(dv_rem, tlm).max(4.0);
                let early_coast_wait = v_r > 0.0
                    && tlm.altitude_asl > 70_000.0
                    && tlm.apoapsis > self.state.target_ap_m + 5_000.0
                    && tlm.time_to_ap.is_finite()
                    && tlm.time_to_ap > (0.5 * t_burn_rem) + 8.0;

                if target_reached || overshoot_cutoff {
                    cmd.set_throttle(0.0);
                    if hyperbolic {
                        ctx.warn("Circularization cutoff: hyperbolic trajectory detected!");
                        ctx.set_status("CUTOFF: HYPERBOLIC");
                    } else {
                        ctx.hud("Orbit achieved (cooked steering)!", 5.0);
                        ctx.info(format_args!(
                            "Orbit achieved! Ap {:.1} km, Pe {:.1} km",
                            tlm.apoapsis / 1000.0,
                            tlm.periapsis / 1000.0
                        ));
                        ctx.set_status("ORBIT ACHIEVED");
                    }
                    self.state.phase = Phase::Orbit;
                } else if error_unprimed
                    || !(tlm.steering_error_rad <= Self::CIRC_ALIGN_GATE_DEG.to_radians())
                {
                    // Hold throttle at zero until a fresh cooked-steering error sample confirms alignment.
                    cmd.set_throttle(0.0);
                    ctx.set_status(format_args!(
                        "CIRC ALIGN | Err {:.1} deg",
                        tlm.steering_error_rad.to_degrees()
                    ));
                } else if early_coast_wait {
                    cmd.set_throttle(0.0);
                    ctx.set_status(format_args!(
                        "CIRC WAIT | T-Ap {:.1}s | Ap {:.1} km",
                        tlm.time_to_ap,
                        tlm.apoapsis / 1000.0
                    ));
                } else {
                    let pe_frac = if pe_err < Self::CIRC_TAPER_ERR_M {
                        (pe_err / Self::CIRC_TAPER_ERR_M).clamp(0.0, 1.0)
                    } else {
                        1.0
                    };
                    let dv_frac = if has_mu && dv_rem < Self::CIRC_TAPER_DV_MPS {
                        (dv_rem / Self::CIRC_TAPER_DV_MPS).clamp(0.0, 1.0)
                    } else {
                        1.0
                    };
                    let frac = pe_frac.min(dv_frac);
                    let throttle =
                        (Self::MIN_CIRC_THROTTLE + (1.0 - Self::MIN_CIRC_THROTTLE) * frac) as f32;
                    cmd.set_throttle(throttle);
                    ctx.set_status(format_args!(
                        "CIRC | Pe {:.1} km | Thr {:.0}%",
                        tlm.periapsis / 1000.0,
                        throttle * 100.0
                    ));
                }
            }

            Phase::Orbit => {
                // ControlCommand stays zeroed each tick, cleanly releasing cooked steering & throttle.
                if tlm.tick_count % 50 == 0 {
                    ctx.set_status("ORBIT ACHIEVED");
                }
            }
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        self.state.abort_requested = true;
        ctx.warn(format_args!(
            "Abort requested ({reason}); falling back to host abort."
        ));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        ctx.info("GravityTurnM4 restored from saved state.");
        Self {
            state,
            throttle_pid: Self::new_throttle_pid(),
            circ_error_primed: false,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn base_tlm(alt_m: f64, situation: Situation) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::new();
        tlm.dt = 0.02;
        tlm.altitude_asl = alt_m;
        tlm.pos_eci = Vec3d::new(600_000.0 + alt_m, 0.0, 0.0);
        tlm.vel_eci = Vec3d::new(0.0, 175.0, 0.0);
        tlm.vel_srf = Vec3d::new(0.0, 0.0, 0.0);
        tlm.current_stage = 2;
        tlm.situation = situation;
        tlm
    }

    #[test]
    fn full_hands_free_mission_uses_cooked_steering_only() {
        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());
        assert_eq!(app.state().phase, Phase::Prelaunch);

        // 1. Prelaunch -> VerticalAscent
        let tlm_pad = base_tlm(70.0, Situation::Prelaunch);
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_pad, &mut cmd);
        assert_eq!(app.state().phase, Phase::VerticalAscent);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_eq!(cmd.sas_mode, SasMode::Unchanged as u32);
        assert_eq!(cmd.throttle, 1.0);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // 2. VerticalAscent -> GravityTurn once speed clears 60 m/s
        let mut tlm_vert = base_tlm(350.0, Situation::Flying);
        tlm_vert.vel_srf = Vec3d::new(75.0, 0.0, 0.0);
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_vert, &mut cmd);
        assert_eq!(app.state().phase, Phase::GravityTurn);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));

        // 3. GravityTurn with high-Q throttling + flameout stage trigger
        let mut tlm_turn = base_tlm(15_000.0, Situation::Flying);
        tlm_turn.ut = 20.0;
        tlm_turn.apoapsis = 40_000.0;
        tlm_turn.dynamic_pressure = 42_000.0;
        tlm_turn.flags = TlmFlags::FLAMEOUT_DETECTED;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_turn, &mut cmd);
        assert_eq!(app.state().phase, Phase::GravityTurn);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert!(cmd.throttle >= 0.35 && cmd.throttle < 0.99);

        // 4. MECO -> CoastToAp
        let mut tlm_meco = base_tlm(55_000.0, Situation::SubOrbital);
        tlm_meco.apoapsis = 86_000.0;
        tlm_meco.time_to_ap = 50.0;
        tlm_meco.eccentricity = 0.5;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_meco, &mut cmd);
        assert_eq!(app.state().phase, Phase::CoastToAp);
        assert_eq!(cmd.throttle, 0.0);

        // 5. CoastToAp steers orbital prograde via cooked steering (zero stock SAS)
        let mut tlm_coast = base_tlm(78_000.0, Situation::SubOrbital);
        tlm_coast.apoapsis = 86_000.0;
        tlm_coast.time_to_ap = 35.0;
        tlm_coast.eccentricity = 0.3;
        tlm_coast.vel_eci = Vec3d::new(0.0, 2_000.0, 0.0);
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_coast, &mut cmd);
        assert_eq!(app.state().phase, Phase::CoastToAp);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_eq!(cmd.sas_mode, SasMode::Unchanged as u32);
        assert_eq!(cmd.toggle_mask, ToggleMask::empty());
        assert_eq!(cmd.throttle, 0.0);

        // 6. CoastToAp -> Circularize (default fallback lead is 12.0 s)
        tlm_coast.time_to_ap = 10.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_coast, &mut cmd);
        assert_eq!(app.state().phase, Phase::Circularize);

        // 8. Circularize first tick primes steering error (holds throttle 0 even if error reads 0.0).
        let mut tlm_circ = base_tlm(84_500.0, Situation::SubOrbital);
        tlm_circ.apoapsis = 86_000.0;
        tlm_circ.periapsis = 40_000.0;
        tlm_circ.vel_eci = Vec3d::new(0.0, 2_100.0, 0.0);
        tlm_circ.steering_error_rad = 0.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_eq!(cmd.throttle, 0.0);

        // 9. Alignment gate holds throttle at 0 when steering error > 15 deg or resumed from warp.
        tlm_circ.steering_error_rad = 25.0_f64.to_radians();
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);

        tlm_circ.steering_error_rad = 2.0_f64.to_radians();
        tlm_circ.flags = TlmFlags::RESUMED_FROM_WARP;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);

        // Next tick after warp primes again, then burns when aligned.
        tlm_circ.flags = TlmFlags::empty();
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);

        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(cmd.throttle, 1.0);

        tlm_circ.periapsis = 79_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert!(cmd.throttle >= 0.15 && cmd.throttle < 0.99);

        // 9. Circularize -> Orbit releases controls
        tlm_circ.periapsis = 83_500.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(app.state().phase, Phase::Orbit);
        assert_eq!(cmd.throttle, 0.0);

        let tlm_orbit = base_tlm(85_000.0, Situation::Orbiting);
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_orbit, &mut cmd);
        assert_eq!(cmd.mode_flags, ModeFlags::empty());
    }

    #[test]
    fn commands_abort_and_serde_forward_compat() {
        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());

        assert!(app.set_apoapsis(mock.ctx(), 100.0, 10.0).is_ok());
        assert!(app.set_apoapsis(mock.ctx(), 60.0, 0.0).is_err());
        assert!(app.set_stopping_time(mock.ctx(), 1.25).is_ok());
        assert!(app.set_stopping_time(mock.ctx(), 0.05).is_err());
        assert!(app.set_stopping_time(mock.ctx(), 25.0).is_err());

        let status = app.mission_status(mock.ctx()).unwrap();
        assert!(status.contains("ap_km=100.0"));
        assert!(status.contains("inc_deg=10.0"));
        assert!(status.contains("stop_s=1.25"));

        assert_eq!(app.on_abort(mock.ctx(), "test"), AbortAction::HostFallback);
        assert!(app.state().abort_requested);

        let parsed: GravityTurnState = serde_json::from_str(r#"{"phase":"CoastToAp"}"#).unwrap();
        assert_eq!(parsed.phase, Phase::CoastToAp);
        assert_eq!(parsed.target_ap_m, 85_000.0);
        assert_eq!(parsed.max_stopping_time_s, 2.0);
    }

    #[test]
    fn high_altitude_gravity_turn_switches_to_srf_prograde_and_guards_overshoot() {
        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());
        app.state.phase = Phase::GravityTurn;

        let mut tlm = base_tlm(48_000.0, Situation::Flying);
        tlm.apoapsis = 70_000.0;
        tlm.eccentricity = 0.6;
        tlm.vel_srf = Vec3d::new(0.0, 1_500.0, 0.0);
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        let nose = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X);
        assert!((nose.y - 1.0).abs() < 1e-9);

        app.state.phase = Phase::Circularize;
        tlm.altitude_asl = 85_000.0;
        tlm.periapsis = 73_000.0;
        tlm.apoapsis = 125_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(app.state().phase, Phase::Orbit);
        assert_eq!(cmd.throttle, 0.0);
    }

    #[test]
    fn hyperbolic_cutoff_low_tap_guard_and_descending_coast_entry() {
        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());

        // C1: Hyperbolic orbit (ecc >= 1.0 and negative ApA) cuts throttle immediately in Circularize.
        app.state.phase = Phase::Circularize;
        app.circ_error_primed = true;
        let mut tlm = base_tlm(90_000.0, Situation::Escaping);
        tlm.apoapsis = -500_000.0;
        tlm.periapsis = 65_000.0;
        tlm.eccentricity = 1.05;
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(app.state().phase, Phase::Orbit);
        assert_eq!(cmd.throttle, 0.0);

        // M5: CoastToAp enters Circularize when descending past Ap (r·v < 0) even if time_to_ap wrapped.
        app.state.phase = Phase::CoastToAp;
        tlm = base_tlm(82_000.0, Situation::SubOrbital);
        tlm.vel_eci = Vec3d::new(-25.0, 2_100.0, 0.0);
        tlm.time_to_ap = 1_800.0;
        tlm.eccentricity = 0.25;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(app.state().phase, Phase::Circularize);
        assert!(!app.circ_error_primed);

        // M5: Circularize biases slightly outward when descending past Ap with Pe < 72 km.
        tlm.periapsis = 40_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        let nose = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X);
        assert!(nose.x > 0.01 && nose.y > 0.9);

        // M6: Above 45 km with low time_to_ap (< 18 s), keeps heading/pitch floor instead of dropping to srf prograde.
        app.state.phase = Phase::GravityTurn;
        tlm = base_tlm(48_000.0, Situation::Flying);
        tlm.apoapsis = 70_000.0;
        tlm.eccentricity = 0.6;
        tlm.time_to_ap = 10.0;
        tlm.vel_srf = Vec3d::new(0.0, 1_500.0, 0.0);
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        let nose_low_tap = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X);
        assert!(nose_low_tap.x >= 12.0_f64.to_radians().sin() - 1e-6);
    }

    struct SimResult {
        final_ap_m: f64,
        final_pe_m: f64,
        burn_duration_s: f64,
        logged_dv_circ: bool,
    }

    fn kepler_elements(r: Vec3d, v: Vec3d, mu: f64, radius: f64) -> (f64, f64, f64, f64, f64) {
        let r_mag = r.norm();
        let v_sq = v.norm_sq();
        let eps = 0.5 * v_sq - mu / r_mag;
        let a = -mu / (2.0 * eps);
        let e_vec = (r * (v_sq - mu / r_mag) - v * r.dot(v)) * (1.0 / mu);
        let e = e_vec.norm();
        let ap_m = a * (1.0 + e) - radius;
        let pe_m = a * (1.0 - e) - radius;
        let time_to_ap = if a > 0.0 && e > 1e-8 && e < 1.0 {
            let cos_nu = (e_vec.dot(r) / (e * r_mag)).clamp(-1.0, 1.0);
            let mut nu = cos_nu.acos();
            if r.dot(v) < 0.0 {
                nu = core::f64::consts::TAU - nu;
            }
            let half_nu = 0.5 * nu;
            let mut big_e = 2.0 * ((1.0 - e).sqrt() * half_nu.sin())
                .atan2((1.0 + e).sqrt() * half_nu.cos());
            if big_e < 0.0 {
                big_e += core::f64::consts::TAU;
            }
            let m = big_e - e * big_e.sin();
            let n = (mu / (a * a * a)).sqrt();
            if m <= core::f64::consts::PI {
                (core::f64::consts::PI - m) / n
            } else {
                (3.0 * core::f64::consts::PI - m) / n
            }
        } else {
            0.0
        };
        (ap_m, pe_m, a, e, time_to_ap)
    }

    fn rk4_step(r: Vec3d, v: Vec3d, thrust_acc: Vec3d, mu: f64, dt: f64) -> (Vec3d, Vec3d) {
        let accel = |pos: Vec3d| -> Vec3d {
            let rm = pos.norm();
            pos * (-mu / (rm * rm * rm)) + thrust_acc
        };
        let k1_r = v;
        let k1_v = accel(r);
        let k2_r = v + k1_v * (0.5 * dt);
        let k2_v = accel(r + k1_r * (0.5 * dt));
        let k3_r = v + k2_v * (0.5 * dt);
        let k3_v = accel(r + k2_r * (0.5 * dt));
        let k4_r = v + k3_v * dt;
        let k4_v = accel(r + k3_r * dt);
        let next_r = r + (k1_r + k2_r * 2.0 + k3_r * 2.0 + k4_r) * (dt / 6.0);
        let next_v = v + (k1_v + k2_v * 2.0 + k3_v * 2.0 + k4_v) * (dt / 6.0);
        (next_r, next_v)
    }

    fn run_kepler_circ_sim(
        init_ap_m: f64,
        init_pe_m: f64,
        init_mass_kg: f64,
        max_thrust_n: f64,
        isp_s: f64,
        coast_lead_in_s: f64,
    ) -> SimResult {
        const MU: f64 = 3.5316e12;
        const RADIUS: f64 = 600_000.0;
        const DT: f64 = 0.05;
        const SLEW_RATE_RAD_S: f64 = 0.35;

        let r_ap = RADIUS + init_ap_m;
        let r_pe = RADIUS + init_pe_m;
        let a_init = 0.5 * (r_ap + r_pe);
        let v_ap = (MU * (2.0 / r_ap - 1.0 / a_init)).sqrt();

        // Integrate backward from apoapsis so initial state has exact Ap/Pe and time_to_ap.
        let mut r = Vec3d::new(r_ap, 0.0, 0.0);
        let mut v = Vec3d::new(0.0, v_ap, 0.0);
        let back_steps = (coast_lead_in_s / DT).round() as usize;
        for _ in 0..back_steps {
            (r, v) = rk4_step(r, v, Vec3d::ZERO, MU, -DT);
        }

        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());
        app.state.phase = Phase::CoastToAp;
        app.state.target_ap_m = init_ap_m;

        let mut mass = init_mass_kg;
        let mut nose = v.normalized();
        let mut circ_start_t: Option<f64> = None;
        let mut circ_end_t: Option<f64> = None;
        let mut t = 0.0;

        for step in 0..6000 {
            let (ap_m, pe_m, a, e, time_to_ap) = kepler_elements(r, v, MU, RADIUS);
            let alt = r.norm() - RADIUS;

            let mut tlm = TelemetryFrame::new();
            tlm.tick_count = step;
            tlm.ut = t;
            tlm.met = t;
            tlm.dt = DT;
            tlm.pos_eci = r;
            tlm.vel_eci = v;
            tlm.altitude_asl = alt;
            tlm.apoapsis = ap_m;
            tlm.periapsis = pe_m;
            tlm.semi_major_axis = a;
            tlm.eccentricity = e;
            tlm.time_to_ap = time_to_ap;
            tlm.body_mu = MU;
            tlm.body_radius = RADIUS;
            tlm.mass = mass;
            tlm.max_thrust = max_thrust_n;
            tlm.isp = isp_s;
            tlm.current_stage = 1;
            tlm.situation = if pe_m >= 70_000.0 {
                Situation::Orbiting
            } else {
                Situation::SubOrbital
            };

            // Steering error relative to previous tick's target (approximated via nose alignment).
            let mut cmd = ControlCommand::new();
            if app.state.phase == Phase::Circularize {
                // First compute desired direction using current nose error before tick updates target.
                let (_, horiz_pro) = GravityTurnM4::local_horizontal_frame(&tlm);
                tlm.steering_error_rad = nose.dot(horiz_pro).clamp(-1.0, 1.0).acos();
            } else {
                tlm.steering_error_rad = nose.dot(v.normalized()).clamp(-1.0, 1.0).acos();
            }

            let prev_phase = app.state.phase;
            app.tick(mock.ctx(), &tlm, &mut cmd);
            if prev_phase == Phase::CoastToAp && app.state.phase == Phase::Circularize {
                circ_start_t = Some(t);
            }
            if prev_phase == Phase::Circularize && app.state.phase == Phase::Orbit {
                circ_end_t = Some(t);
                break;
            }

            if cmd.mode_flags.contains(ModeFlags::COOKED_STEERING) {
                let target_dir = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X).normalized();
                let ang = nose.dot(target_dir).clamp(-1.0, 1.0).acos();
                let max_step = SLEW_RATE_RAD_S * DT;
                if ang > 1e-9 {
                    let frac = (max_step / ang).min(1.0);
                    nose = nose.lerp(target_dir, frac).normalized();
                }
            }

            let throttle = cmd.throttle.clamp(0.0, 1.0) as f64;
            let thrust = throttle * max_thrust_n;
            let thrust_acc = if thrust > 0.0 {
                nose * (thrust / mass)
            } else {
                Vec3d::ZERO
            };
            (r, v) = rk4_step(r, v, thrust_acc, MU, DT);
            if thrust > 0.0 {
                let mdot = thrust / (isp_s * GravityTurnM4::G0_MPS2);
                mass = (mass - mdot * DT).max(500.0);
            }
            t += DT;
        }

        assert_eq!(
            app.state().phase,
            Phase::Orbit,
            "Simulation did not reach Orbit phase"
        );
        let (final_ap_m, final_pe_m, _, _, _) = kepler_elements(r, v, MU, RADIUS);
        let burn_duration_s = circ_end_t.unwrap() - circ_start_t.unwrap();
        let logged_dv_circ = mock
            .logs()
            .iter()
            .any(|l| l.message.contains("dV ") && l.message.contains("burn "));
        SimResult {
            final_ap_m,
            final_pe_m,
            burn_duration_s,
            logged_dv_circ,
        }
    }

    #[test]
    fn closed_loop_kepler_circularization_nominal_and_low_twr() {
        // Case 1: Nominal upper-stage burn (~20 s duration, moderate TWR).
        let nominal = run_kepler_circ_sim(85_000.0, -200_000.0, 8_000.0, 130_000.0, 320.0, 50.0);
        assert!(nominal.logged_dv_circ);
        assert!(
            nominal.burn_duration_s >= 15.0 && nominal.burn_duration_s <= 32.0,
            "unexpected nominal burn time: {:.1} s (Ap={:.1} km, Pe={:.1} km)",
            nominal.burn_duration_s,
            nominal.final_ap_m / 1000.0,
            nominal.final_pe_m / 1000.0
        );
        assert!(
            nominal.final_pe_m >= 78_000.0,
            "nominal Pe too low: {:.1} m",
            nominal.final_pe_m
        );
        assert!(
            nominal.final_ap_m <= 105_000.0,
            "nominal Ap overshoot: {:.1} m",
            nominal.final_ap_m
        );

        // Case 2: Long low-TWR burn (~40 s duration, matching live [185.5] -> [224.7] flight).
        let low_twr = run_kepler_circ_sim(85_000.0, -200_000.0, 10_500.0, 110_000.0, 320.0, 60.0);
        assert!(low_twr.logged_dv_circ);
        assert!(
            low_twr.burn_duration_s >= 32.0 && low_twr.burn_duration_s <= 48.0,
            "unexpected low-TWR burn time: {:.1} s (Ap={:.1} km, Pe={:.1} km)",
            low_twr.burn_duration_s,
            low_twr.final_ap_m / 1000.0,
            low_twr.final_pe_m / 1000.0
        );
        assert!(
            low_twr.final_pe_m >= 78_000.0,
            "low-TWR Pe too low: {:.1} m",
            low_twr.final_pe_m
        );
        assert!(
            low_twr.final_ap_m <= 105_000.0,
            "low-TWR Ap overshoot: {:.1} m",
            low_twr.final_ap_m
        );

        eprintln!(
            "Kepler sim nominal: Ap={:.2} km, Pe={:.2} km, burn={:.1} s | low-TWR: Ap={:.2} km, Pe={:.2} km, burn={:.1} s",
            nominal.final_ap_m / 1000.0,
            nominal.final_pe_m / 1000.0,
            nominal.burn_duration_s,
            low_twr.final_ap_m / 1000.0,
            low_twr.final_pe_m / 1000.0,
            low_twr.burn_duration_s
        );
    }

    #[test]
    fn early_coast_wait_and_radial_in_bias_guard_apoapsis() {
        let mut mock = MockFlightContext::new();
        let mut app = GravityTurnM4::init(mock.ctx());
        app.state.phase = Phase::Circularize;
        app.circ_error_primed = true;

        // Ascending above 70 km with Ap > target + 5 km and plenty of T-Ap -> pauses at 0 throttle.
        let mut tlm = base_tlm(76_000.0, Situation::SubOrbital);
        tlm.pos_eci = Vec3d::new(676_000.0, 0.0, 0.0);
        tlm.vel_eci = Vec3d::new(120.0, 2_050.0, 0.0);
        tlm.apoapsis = 95_000.0;
        tlm.periapsis = 20_000.0;
        tlm.time_to_ap = 35.0;
        tlm.eccentricity = 0.2;
        tlm.body_mu = 3.5316e12;
        tlm.body_radius = 600_000.0;
        tlm.mass = 8_000.0;
        tlm.max_thrust = 120_000.0;
        tlm.isp = 320.0;
        tlm.steering_error_rad = 0.01;
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);
        let nose = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X);
        // Slight radial-in bias (< 0 in X) while pointing mostly +Y horizontal prograde.
        assert!(nose.x < 0.0 && nose.x >= -0.16 && nose.y > 0.98);
    }
}
