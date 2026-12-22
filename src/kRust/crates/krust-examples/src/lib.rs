//! Reference Milestone 3 `kRust` flight software: `AscentComputer`.
//!
//! Demonstrates the cyclic `FlightSoftware` state machine, typed `#[krust::commands]`
//! telecommands, `#[serde(default)]` forward-compatible persistence, `PidController`
//! throttling, aerospace quaternion steering, and `on_abort` handling.

use core::f64::consts::FRAC_PI_2;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

fn default_ap_m() -> f64 {
    85_000.0
}

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Prelaunch,
    Ascent,
    CoastToAp,
    Circularize,
    Orbit,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct AscentState {
    pub phase: Phase,
    #[serde(default = "default_ap_m")]
    pub target_ap_m: f64,
    #[serde(default)]
    pub target_inc_rad: f64,
    #[serde(default)]
    pub abort_requested: bool,
    #[serde(default)]
    pub mission_note: String,
    #[serde(default)]
    pub stage_cooldown_until_ut: f64,
}

impl Default for AscentState {
    fn default() -> Self {
        Self {
            phase: Phase::Prelaunch,
            target_ap_m: default_ap_m(),
            target_inc_rad: 0.0,
            abort_requested: false,
            mission_note: String::new(),
            stage_cooldown_until_ut: 0.0,
        }
    }
}

pub struct AscentComputer {
    state: AscentState,
    throttle_pid: PidController,
}

impl AscentComputer {
    const MAX_Q_PA: f64 = 35_000.0;
    const MAX_Q_ENGAGE_PA: f64 = 25_000.0;
    const GRAVITY_TURN_ALT_M: f64 = 45_000.0;
    const MIN_PITCH_DEG: f64 = 5.0;
    const CIRC_START_TIME_TO_AP_S: f64 = 15.0;
    const CIRC_MIN_ALT_M: f64 = 70_000.0;
    const CIRC_TAPER_ERR_M: f64 = 10_000.0;
    const ORBIT_PE_TOLERANCE_M: f64 = 2_000.0;
    const MIN_THROTTLE: f64 = 0.35;
    const STAGE_COOLDOWN_S: f64 = 1.5;

    fn new_throttle_pid() -> PidController {
        // Negative-acting adjustment in [-0.65, 0.0] added to nominal 1.0 throttle.
        // Anti-windup clamping prevents overshoot when returning from max-Q or Pe taper.
        PidController::new(0.00008, 0.00001, 0.00002, Self::MIN_THROTTLE - 1.0, 0.0)
    }

    fn safe_dt(tlm: &TelemetryFrame) -> f64 {
        if tlm.dt > 0.0 && tlm.dt.is_finite() {
            tlm.dt
        } else {
            0.02
        }
    }
}

#[krust::commands]
impl AscentComputer {
    /// Set target apoapsis (km) and optional inclination (deg) mid-flight.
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

    /// Report current mission phase, target apoapsis, and inclination.
    #[krust::command(name = "mission_status")]
    fn mission_status(&mut self, _ctx: &mut FlightContext) -> Result<String, String> {
        Ok(format!(
            "phase={:?} ap_km={:.1} inc_deg={:.1} abort={} note={:?}",
            self.state.phase,
            self.state.target_ap_m / 1000.0,
            self.state.target_inc_rad.to_degrees(),
            self.state.abort_requested,
            self.state.mission_note
        ))
    }

    /// Record a short mission note stored in persistent flight state.
    #[krust::command(name = "set_note")]
    fn set_note(&mut self, ctx: &mut FlightContext, note: String) -> Result<String, String> {
        self.state.mission_note = note;
        ctx.info(format_args!(
            "Mission note updated: {}",
            self.state.mission_note
        ));
        Ok(format!("OK: note={}", self.state.mission_note))
    }
}

#[krust::app(commands)]
impl FlightSoftware for AscentComputer {
    type State = AscentState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("AscentComputer M3 initialized. Commands: set_ap, mission_status, set_note");
        ctx.set_status("PRELAUNCH: ready");
        Self {
            state: AscentState::default(),
            throttle_pid: Self::new_throttle_pid(),
        }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        match self.state.phase {
            Phase::Prelaunch => match tlm.situation {
                Situation::Prelaunch => {
                    cmd.set_throttle(1.0);
                    cmd.trigger_stage();
                    ctx.set_status("PRELAUNCH: Igniting");
                    self.state.phase = Phase::Ascent;
                }
                Situation::Orbiting | Situation::Escaping => {
                    ctx.set_status("ORBIT ACHIEVED");
                    self.state.phase = Phase::Orbit;
                }
                _ => {
                    ctx.set_status("ASCENT: resuming");
                    self.state.phase = Phase::Ascent;
                }
            },
            Phase::Ascent => {
                let frac = (tlm.altitude_asl / Self::GRAVITY_TURN_ALT_M).clamp(0.0, 1.0);
                let pitch_rad = (FRAC_PI_2 * (1.0 - frac).powf(0.65))
                    .max(Self::MIN_PITCH_DEG.to_radians());
                let heading_rad = FRAC_PI_2 - self.state.target_inc_rad;
                let target_q = Quatd::from_heading_pitch_roll(heading_rad, pitch_rad, 0.0, tlm);
                cmd.set_cooked_steering(target_q);

                let throttle = if tlm.dynamic_pressure > Self::MAX_Q_ENGAGE_PA {
                    let adj = self.throttle_pid.update(
                        Self::MAX_Q_PA,
                        tlm.dynamic_pressure,
                        Self::safe_dt(tlm),
                    );
                    (1.0 + adj).clamp(Self::MIN_THROTTLE, 1.0) as f32
                } else {
                    self.throttle_pid.reset();
                    1.0
                };
                cmd.set_throttle(throttle);

                if tlm.flags.contains(TlmFlags::FLAMEOUT_DETECTED)
                    && tlm.current_stage > 0
                    && tlm.ut.is_finite()
                    && (!self.state.stage_cooldown_until_ut.is_finite()
                        || tlm.ut >= self.state.stage_cooldown_until_ut)
                {
                    cmd.trigger_stage();
                    self.state.stage_cooldown_until_ut = tlm.ut + Self::STAGE_COOLDOWN_S;
                }

                if tlm.apoapsis >= self.state.target_ap_m {
                    cmd.set_throttle(0.0);
                    ctx.info(format_args!(
                        "MECO at Ap {:.1} km; coasting to apoapsis.",
                        tlm.apoapsis / 1000.0
                    ));
                    ctx.set_status(format_args!("COAST | T-Ap {:.1}s", tlm.time_to_ap));
                    self.state.phase = Phase::CoastToAp;
                } else {
                    ctx.set_status(format_args!(
                        "ASCENT | Ap {:.1} km | Thr {:.0}%",
                        tlm.apoapsis / 1000.0,
                        throttle * 100.0
                    ));
                }
            }
            Phase::CoastToAp => {
                cmd.set_sas_mode(SasMode::Prograde);
                cmd.set_sas(true);
                cmd.set_throttle(0.0);

                if tlm.eccentricity >= 0.0
                    && tlm.eccentricity < 1.0
                    && tlm.time_to_ap > 0.0
                    && tlm.time_to_ap < Self::CIRC_START_TIME_TO_AP_S
                    && tlm.altitude_asl > Self::CIRC_MIN_ALT_M
                {
                    // Reset PID so Ascent dynamic-pressure derivative state does not kick Pe taper.
                    self.throttle_pid = Self::new_throttle_pid();
                    ctx.info("Starting circularization burn.");
                    ctx.set_status(format_args!("CIRC | Pe {:.1} km", tlm.periapsis / 1000.0));
                    self.state.phase = Phase::Circularize;
                } else {
                    ctx.set_status(format_args!("COAST | T-Ap {:.1}s", tlm.time_to_ap));
                }
            }
            Phase::Circularize => {
                cmd.set_sas_mode(SasMode::Prograde);
                cmd.set_sas(true);

                if tlm.periapsis >= self.state.target_ap_m - Self::ORBIT_PE_TOLERANCE_M {
                    cmd.set_throttle(0.0);
                    ctx.hud("Orbit achieved!", 5.0);
                    ctx.info(format_args!(
                        "Orbit achieved! Ap {:.1} km, Pe {:.1} km",
                        tlm.apoapsis / 1000.0,
                        tlm.periapsis / 1000.0
                    ));
                    ctx.set_status("ORBIT ACHIEVED");
                    self.state.phase = Phase::Orbit;
                } else {
                    let pe_err = self.state.target_ap_m - tlm.periapsis;
                    let throttle = if pe_err < Self::CIRC_TAPER_ERR_M {
                        let adj = self.throttle_pid.update(
                            self.state.target_ap_m - Self::CIRC_TAPER_ERR_M,
                            tlm.periapsis,
                            Self::safe_dt(tlm),
                        );
                        (1.0 + adj).clamp(Self::MIN_THROTTLE, 1.0) as f32
                    } else {
                        1.0
                    };
                    cmd.set_throttle(throttle);
                    ctx.set_status(format_args!("CIRC | Pe {:.1} km", tlm.periapsis / 1000.0));
                }
            }
            Phase::Orbit => {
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
        ctx.info("AscentComputer restored from saved state.");
        Self {
            state,
            throttle_pid: Self::new_throttle_pid(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn base_telemetry(altitude_asl: f64) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::default();
        tlm.dt = 0.02;
        tlm.altitude_asl = altitude_asl;
        tlm.pos_eci = Vec3d {
            x: 600_000.0 + altitude_asl,
            y: 0.0,
            z: 0.0,
        };
        tlm.situation = Situation::Prelaunch;
        tlm
    }

    #[test]
    fn full_mission_simulation_reaches_orbit() {
        let mut mock = MockFlightContext::new();
        let mut app = AscentComputer::init(mock.ctx());
        assert_eq!(app.state().phase, Phase::Prelaunch);
        assert!(format!("{:?}", mock.status()).contains("PRELAUNCH: ready"));

        // 1. Prelaunch -> Ascent (full throttle + stage trigger)
        let tlm_pad = base_telemetry(70.0);
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_pad, &mut cmd);
        assert_eq!(app.state().phase, Phase::Ascent);
        assert_eq!(cmd.throttle, 1.0);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // 2. Ascent with flameout staging and high-Q throttling
        let mut tlm_ascent = base_telemetry(12_000.0);
        tlm_ascent.situation = Situation::Flying;
        tlm_ascent.ut = 10.0;
        tlm_ascent.current_stage = 1;
        tlm_ascent.apoapsis = 32_000.0;
        tlm_ascent.dynamic_pressure = 42_000.0;
        tlm_ascent.flags = TlmFlags::FLAMEOUT_DETECTED;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_ascent, &mut cmd);
        assert_eq!(app.state().phase, Phase::Ascent);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert!(cmd.throttle >= 0.35 && cmd.throttle < 0.99);

        // 3. MECO -> CoastToAp
        let mut tlm_meco = base_telemetry(55_000.0);
        tlm_meco.situation = Situation::SubOrbital;
        tlm_meco.apoapsis = 86_000.0;
        tlm_meco.time_to_ap = 45.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_meco, &mut cmd);
        assert_eq!(app.state().phase, Phase::CoastToAp);
        assert_eq!(cmd.throttle, 0.0);

        // 4. CoastToAp holds prograde + SAS
        let mut tlm_coast = base_telemetry(75_000.0);
        tlm_coast.situation = Situation::SubOrbital;
        tlm_coast.apoapsis = 86_000.0;
        tlm_coast.time_to_ap = 30.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_coast, &mut cmd);
        assert_eq!(app.state().phase, Phase::CoastToAp);
        assert_eq!(cmd.sas_mode, SasMode::Prograde as u32);
        assert!(cmd.toggle_mask.contains(ToggleMask::SAS));
        assert!(cmd.toggle_values.contains(ToggleMask::SAS));
        assert_eq!(cmd.throttle, 0.0);

        // 5. CoastToAp -> Circularize
        tlm_coast.time_to_ap = 10.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_coast, &mut cmd);
        assert_eq!(app.state().phase, Phase::Circularize);

        // 6. Circularize tapers throttle near target Pe
        let mut tlm_circ = base_telemetry(84_500.0);
        tlm_circ.situation = Situation::SubOrbital;
        tlm_circ.apoapsis = 86_000.0;
        tlm_circ.periapsis = 80_000.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(app.state().phase, Phase::Circularize);
        assert_eq!(cmd.sas_mode, SasMode::Prograde as u32);
        assert!(cmd.throttle >= 0.35 && cmd.throttle < 0.99);

        // 7. Circularize -> Orbit emits HUD message
        tlm_circ.periapsis = 83_500.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_circ, &mut cmd);
        assert_eq!(app.state().phase, Phase::Orbit);
        assert_eq!(cmd.throttle, 0.0);
        assert!(format!("{:?}", mock.hud_messages()).contains("Orbit achieved!"));

        // 8. Orbit releases controls
        let mut tlm_orbit = base_telemetry(85_000.0);
        tlm_orbit.situation = Situation::Orbiting;
        tlm_orbit.tick_count = 50;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm_orbit, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);
        assert!(!cmd.mode_flags.contains(ModeFlags::THROTTLE));
        assert!(!cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
    }

    #[test]
    fn commands_validate_and_update_state() {
        let mut mock = MockFlightContext::new();
        let mut app = AscentComputer::init(mock.ctx());

        let r1 = app.set_apoapsis(mock.ctx(), 100.0, 0.0).unwrap();
        assert!(r1.contains("100.0"));
        assert_eq!(app.state().target_ap_m, 100_000.0);
        assert_eq!(app.state().target_inc_rad, 0.0);

        let r2 = app.set_apoapsis(mock.ctx(), 120.0, 28.5).unwrap();
        assert!(r2.contains("120.0") && r2.contains("28.5"));
        assert_eq!(app.state().target_ap_m, 120_000.0);
        assert!((app.state().target_inc_rad.to_degrees() - 28.5).abs() < 1e-9);

        assert!(app.set_apoapsis(mock.ctx(), 69.9, 0.0).is_err());
        assert!(app.set_apoapsis(mock.ctx(), f64::NAN, 0.0).is_err());
        assert!(app.set_apoapsis(mock.ctx(), 85_000.0, 0.0).is_err());
        assert!(app.set_apoapsis(mock.ctx(), 100.0, 181.0).is_err());
        assert!(app.set_apoapsis(mock.ctx(), 100.0, -181.0).is_err());
        assert!(app.set_apoapsis(mock.ctx(), 100.0, f64::INFINITY).is_err());

        let note_reply = app.set_note(mock.ctx(), "KSP M3".into()).unwrap();
        assert!(note_reply.contains("KSP M3"));
        assert_eq!(app.state().mission_note, "KSP M3");

        let status = app.mission_status(mock.ctx()).unwrap();
        assert!(status.contains("phase=Prelaunch"));
        assert!(status.contains("ap_km=120.0"));
        assert!(status.contains("inc_deg=28.5"));
        assert!(status.contains("abort=false"));
        assert!(status.contains(r#"note="KSP M3""#));
    }

    #[test]
    fn on_abort_marks_state_and_requests_host_fallback() {
        let mut mock = MockFlightContext::new();
        let mut app = AscentComputer::init(mock.ctx());
        let action = app.on_abort(mock.ctx(), "booster anomaly");
        assert_eq!(action, AbortAction::HostFallback);
        assert!(app.state().abort_requested);
        assert!(app.mission_status(mock.ctx()).unwrap().contains("abort=true"));
        assert!(format!("{:?}", mock.logs()).contains("booster anomaly"));
    }

    #[test]
    fn serde_json_forward_compatibility_defaults_missing_fields() {
        let parsed: AscentState = serde_json::from_str(r#"{"phase":"Ascent"}"#).unwrap();
        assert_eq!(parsed.phase, Phase::Ascent);
        assert_eq!(parsed.target_ap_m, 85_000.0);
        assert_eq!(parsed.target_inc_rad, 0.0);
        assert!(!parsed.abort_requested);
        assert_eq!(parsed.mission_note, "");
        assert_eq!(parsed.stage_cooldown_until_ut, 0.0);

        let mut mock = MockFlightContext::new();
        let restored = AscentComputer::restore(mock.ctx(), parsed);
        assert_eq!(restored.state().phase, Phase::Ascent);
        assert_eq!(restored.state().target_ap_m, 85_000.0);
    }

    #[test]
    fn prelaunch_guard_avoids_rogue_staging_when_not_on_pad() {
        for situation in [Situation::Orbiting, Situation::Escaping] {
            let mut mock = MockFlightContext::new();
            let mut app = AscentComputer::init(mock.ctx());
            let mut tlm = base_telemetry(100_000.0);
            tlm.situation = situation;
            let mut cmd = ControlCommand::default();
            app.tick(mock.ctx(), &tlm, &mut cmd);
            assert_eq!(app.state().phase, Phase::Orbit);
            assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        }

        for situation in [
            Situation::Flying,
            Situation::SubOrbital,
            Situation::Landed,
            Situation::Splashed,
        ] {
            let mut mock = MockFlightContext::new();
            let mut app = AscentComputer::init(mock.ctx());
            let mut tlm = base_telemetry(5_000.0);
            tlm.situation = situation;
            let mut cmd = ControlCommand::default();
            app.tick(mock.ctx(), &tlm, &mut cmd);
            assert_eq!(app.state().phase, Phase::Ascent);
            assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        }
    }

    #[test]
    fn flameout_staging_debounces_and_resets_max_q_pid() {
        let mut mock = MockFlightContext::new();
        let mut app = AscentComputer::init(mock.ctx());
        app.state.phase = Phase::Ascent;

        // Stage 0 never stages.
        let mut tlm = base_telemetry(10_000.0);
        tlm.situation = Situation::Flying;
        tlm.ut = 10.0;
        tlm.current_stage = 0;
        tlm.flags = TlmFlags::FLAMEOUT_DETECTED;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // Non-finite UT never stages.
        tlm.current_stage = 2;
        tlm.ut = f64::NAN;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // Valid flameout stages once and engages 1.5s cooldown; moderate high Q (below saturation) accumulates PID integral.
        tlm.ut = 10.0;
        tlm.dynamic_pressure = 40_000.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert!((app.state().stage_cooldown_until_ut - 11.5).abs() < 1e-9);
        assert!(app.throttle_pid.integral() < 0.0);

        // Within cooldown window does not stage again; low Q resets PID integral.
        tlm.ut = 11.0;
        tlm.dynamic_pressure = 10_000.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert_eq!(app.throttle_pid.integral(), 0.0);

        // At cooldown expiry stages again.
        tlm.ut = 11.5;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
    }

    #[test]
    fn coast_to_ap_rejects_post_ap_and_hyperbolic_orbits() {
        let mut mock = MockFlightContext::new();
        let mut app = AscentComputer::init(mock.ctx());
        app.state.phase = Phase::CoastToAp;

        for (ecc, time_to_ap, alt) in [
            (0.2, 0.0, 80_000.0),
            (0.2, -5.0, 80_000.0),
            (0.2, f64::NAN, 80_000.0),
            (1.0, 10.0, 80_000.0),
            (1.5, 10.0, 80_000.0),
            (f64::NAN, 10.0, 80_000.0),
            (0.2, 10.0, 69_000.0),
        ] {
            let mut tlm = base_telemetry(alt);
            tlm.situation = Situation::SubOrbital;
            tlm.eccentricity = ecc;
            tlm.time_to_ap = time_to_ap;
            let mut cmd = ControlCommand::default();
            app.tick(mock.ctx(), &tlm, &mut cmd);
            assert_eq!(
                app.state().phase,
                Phase::CoastToAp,
                "unexpected transition for ecc={ecc}, time_to_ap={time_to_ap}, alt={alt}"
            );
        }

        let mut tlm = base_telemetry(75_000.0);
        tlm.situation = Situation::SubOrbital;
        tlm.eccentricity = 0.2;
        tlm.time_to_ap = 10.0;
        let mut cmd = ControlCommand::default();
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(app.state().phase, Phase::Circularize);
    }
}
