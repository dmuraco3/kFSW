use alloc::string::String;
use alloc::vec;
use core::f64::consts::{FRAC_PI_2, PI};

use serde::{Deserialize, Serialize};

use crate::__private::{
    alloc_bytes, dispatch_get_command_manifest, dispatch_init, dispatch_on_abort,
    dispatch_on_command, dispatch_tick, free_bytes, parse_arg, tokenize_command, WasmCell,
};
use crate::app::{AbortAction, CommandHandler, FlightSoftware};
use crate::context::{LogLevel, MockFlightContext};
use crate::math::{PidController, Quatd, Vec3d};
use crate::types::{ControlCommand, TelemetryFrame};
use krust_sys::{
    CookedFlags, DiscreteTriggers, ModeFlags, SasMode, Situation, TlmFlags, ToggleMask, CMD_SIZE,
    ERR_BUFFER_TOO_SMALL, ERR_INTERNAL, ERR_INVALID_ARG, TLM_SIZE,
};

const EPS: f64 = 1e-9;

fn assert_vec_near(actual: Vec3d, expected: Vec3d, tol: f64) {
    assert!(
        (actual.x - expected.x).abs() <= tol
            && (actual.y - expected.y).abs() <= tol
            && (actual.z - expected.z).abs() <= tol,
        "expected {expected:?}, got {actual:?} (tol={tol})"
    );
}

#[test]
fn vec3d_operations() {
    let a = Vec3d::new(1.0, 2.0, 3.0);
    let b = Vec3d::new(4.0, -5.0, 6.0);
    assert_eq!(a + b, Vec3d::new(5.0, -3.0, 9.0));
    assert_eq!(a - b, Vec3d::new(-3.0, 7.0, -3.0));
    assert_eq!(-a, Vec3d::new(-1.0, -2.0, -3.0));
    assert_eq!(a * 2.0, Vec3d::new(2.0, 4.0, 6.0));
    assert_eq!(2.0 * a, Vec3d::new(2.0, 4.0, 6.0));
    assert_eq!(Vec3d::UNIT_X.cross(Vec3d::UNIT_Y), Vec3d::UNIT_Z);
    assert_eq!(a.dot(b), 12.0);
    assert!((Vec3d::new(3.0, 4.0, 0.0).norm() - 5.0).abs() < EPS);
    assert!((Vec3d::new(3.0, 4.0, 0.0).distance(Vec3d::ZERO) - 5.0).abs() < EPS);
    assert_eq!(Vec3d::ZERO.normalized(), Vec3d::ZERO);
    assert_eq!(
        Vec3d::new(f64::NAN, 0.0, 0.0).normalized_or(Vec3d::UNIT_Z),
        Vec3d::UNIT_Z
    );
    assert_eq!(Vec3d::UNIT_X.lerp(Vec3d::UNIT_Y, 0.5), Vec3d::new(0.5, 0.5, 0.0));
}

#[test]
fn quat_basis_and_composition() {
    let qz = Quatd::from_axis_angle(Vec3d::UNIT_Z, FRAC_PI_2);
    let qx = Quatd::from_axis_angle(Vec3d::UNIT_X, FRAC_PI_2);
    let v = Vec3d::new(1.0, 0.0, 0.0);
    assert_vec_near(qz.rotate_vec(v), Vec3d::UNIT_Y, EPS);
    assert_vec_near((qx * qz).rotate_vec(v), qx.rotate_vec(qz.rotate_vec(v)), EPS);
    assert_vec_near(
        Quatd::from_basis(Vec3d::UNIT_X, Vec3d::UNIT_Y, Vec3d::UNIT_Z).rotate_vec(v),
        v,
        EPS,
    );
    // 180-degree branches of Shepperd's method
    let flip_x = Quatd::from_basis(Vec3d::UNIT_X, -Vec3d::UNIT_Y, -Vec3d::UNIT_Z);
    assert_vec_near(flip_x.rotate_vec(Vec3d::UNIT_Y), -Vec3d::UNIT_Y, EPS);
    let flip_y = Quatd::from_basis(-Vec3d::UNIT_X, Vec3d::UNIT_Y, -Vec3d::UNIT_Z);
    assert_vec_near(flip_y.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_X, EPS);
    let flip_z = Quatd::from_basis(-Vec3d::UNIT_X, -Vec3d::UNIT_Y, Vec3d::UNIT_Z);
    assert_vec_near(flip_z.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_X, EPS);

    assert!((qz.angular_error_rad(Quatd::IDENTITY) - FRAC_PI_2).abs() < EPS);
    assert!(qz.angular_error_rad(qz) < EPS);
    assert_eq!(Quatd::new(0.0, 0.0, 0.0, 0.0).angular_error_rad(qz), 0.0);
}

#[test]
fn quat_from_heading_pitch_roll_conventions() {
    // At equator, lon = 0 deg: up = +X, east = +Y, north = +Z.
    let mut tlm = TelemetryFrame::new();
    tlm.pos_eci = Vec3d::new(600_000.0, 0.0, 0.0);

    // Heading North, pitch 0, roll 0 -> nose=+Z(north), starboard=+Y(east), ventral=-X(-up).
    let q_north = Quatd::from_heading_pitch_roll(0.0, 0.0, 0.0, &tlm);
    assert_vec_near(q_north.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Z, EPS);
    assert_vec_near(q_north.rotate_vec(Vec3d::UNIT_Y), Vec3d::UNIT_Y, EPS);
    assert_vec_near(q_north.rotate_vec(Vec3d::UNIT_Z), -Vec3d::UNIT_X, EPS);

    // Heading East, pitch 0, roll 0 -> nose=+Y(east), starboard=-Z(-north), ventral=-X(-up).
    let q_east = Quatd::from_heading_pitch_roll(FRAC_PI_2, 0.0, 0.0, &tlm);
    assert_vec_near(q_east.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Y, EPS);
    assert_vec_near(q_east.rotate_vec(Vec3d::UNIT_Y), -Vec3d::UNIT_Z, EPS);
    assert_vec_near(q_east.rotate_vec(Vec3d::UNIT_Z), -Vec3d::UNIT_X, EPS);

    // Vertical (pitch +90 deg, heading North, roll 0) -> nose=+X(up), starboard=+Y(east), ventral=+Z(north).
    let q_vert = Quatd::from_heading_pitch_roll(0.0, FRAC_PI_2, 0.0, &tlm);
    assert_vec_near(q_vert.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_X, EPS);
    assert_vec_near(q_vert.rotate_vec(Vec3d::UNIT_Y), Vec3d::UNIT_Y, EPS);
    assert_vec_near(q_vert.rotate_vec(Vec3d::UNIT_Z), Vec3d::UNIT_Z, EPS);

    // Rolled +90 deg clockwise around nose while flying North -> starboard=-X(-up), ventral=-Y(-east).
    let q_rolled = Quatd::from_heading_pitch_roll(0.0, 0.0, FRAC_PI_2, &tlm);
    assert_vec_near(q_rolled.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Z, EPS);
    assert_vec_near(q_rolled.rotate_vec(Vec3d::UNIT_Y), -Vec3d::UNIT_X, EPS);
    assert_vec_near(q_rolled.rotate_vec(Vec3d::UNIT_Z), -Vec3d::UNIT_Y, EPS);

    // North pole fallback (pos_eci = +Z): east = +Y, north = -X.
    tlm.pos_eci = Vec3d::new(0.0, 0.0, 600_000.0);
    let q_pole = Quatd::from_heading_pitch_roll(0.0, 0.0, 0.0, &tlm);
    assert_vec_near(q_pole.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_X, EPS);
    assert_vec_near(q_pole.rotate_vec(Vec3d::UNIT_Y), Vec3d::UNIT_Y, EPS);
    assert_vec_near(q_pole.rotate_vec(Vec3d::UNIT_Z), -Vec3d::UNIT_Z, EPS);
    assert!((q_pole.norm() - 1.0).abs() < EPS);

    // Degenerate heading/look direction still yields finite unit quaternion.
    let q_look = Quatd::from_look_dir(Vec3d::UNIT_Z, Vec3d::UNIT_Z);
    assert!((q_look.norm() - 1.0).abs() < EPS);
    let q_pi = Quatd::from_heading_pitch_roll(PI, -FRAC_PI_2, 0.0, &tlm);
    assert!((q_pi.norm() - 1.0).abs() < EPS);
}

#[test]
fn pid_controller_anti_windup_and_derivative() {
    let mut pid = PidController::new(0.0, 1.0, 2.0, -1.0, 1.0).with_integral_limits(-0.5, 0.5);

    // First call: derivative is 0.0 even with huge setpoint step.
    let out1 = pid.update(10.0, 0.0, 0.5);
    assert!((pid.integral() - 0.5).abs() < EPS);
    assert!((out1 - 0.5).abs() < EPS);

    // Guard invalid dt / non-finite inputs.
    assert_eq!(pid.update(10.0, 0.0, 0.0), 0.0);
    assert_eq!(pid.update(f64::NAN, 0.0, 0.1), 0.0);
    assert_eq!(pid.update(10.0, f64::INFINITY, 0.1), 0.0);

    // Derivative-on-measurement opposes upward movement of measurement even if setpoint jumps.
    let out2 = pid.update(100.0, 0.25, 0.5);
    // integral stays clamped at 0.5, derivative = -(0.25 - 0.0) / 0.5 = -0.5, d = -1.0 -> total = -0.5.
    assert!((pid.integral() - 0.5).abs() < EPS);
    assert!((out2 - (-0.5)).abs() < EPS);

    pid.reset();
    assert_eq!(pid.integral(), 0.0);
}

#[test]
fn control_command_and_telemetry_helpers() {
    let mut tlm = TelemetryFrame::new();
    assert_eq!(tlm.struct_size, TLM_SIZE);
    tlm.vel_srf = Vec3d::new(3.0, 4.0, 0.0);
    tlm.vel_eci = Vec3d::new(0.0, 0.0, 2200.0);
    tlm.flags = TlmFlags::SAS_ON | TlmFlags::HAS_CONTROL_AUTH | TlmFlags::FLAMEOUT_DETECTED;
    tlm.action_groups = (1 << 0) | (1 << 9);
    tlm.situation = Situation::Orbiting;

    assert!((tlm.speed_srf() - 5.0).abs() < EPS);
    assert!((tlm.speed_eci() - 2200.0).abs() < EPS);
    assert!(tlm.sas_on());
    assert!(tlm.has_control_auth());
    assert!(tlm.flameout_detected());
    assert!(!tlm.rcs_on());
    assert!(tlm.action_group(1));
    assert!(tlm.action_group(10));
    assert!(!tlm.action_group(2));
    assert!(!tlm.action_group(0));
    assert!(!tlm.action_group(11));
    assert_eq!(tlm.as_raw().struct_size, TLM_SIZE);

    let mut cmd = ControlCommand::new();
    assert_eq!(cmd.struct_size, CMD_SIZE);
    cmd.set_throttle(f32::NAN);
    assert_eq!(cmd.throttle, 0.0);
    assert!(cmd.mode_flags.contains(ModeFlags::THROTTLE));
    cmd.set_throttle(5.0);
    assert_eq!(cmd.throttle, 1.0);
    cmd.set_raw_attitude(2.0, -3.0, f32::INFINITY);
    assert_eq!((cmd.pitch, cmd.yaw, cmd.roll), (1.0, -1.0, 0.0));
    cmd.set_override_sas(true);
    assert!(cmd.mode_flags.contains(ModeFlags::OVERRIDE_SAS));
    cmd.set_translation(-2.0, 0.5, 4.0);
    assert_eq!((cmd.translate_x, cmd.translate_y, cmd.translate_z), (-1.0, 0.5, 1.0));
    cmd.set_wheel(2.0, -2.0);
    assert_eq!((cmd.wheel_throttle, cmd.wheel_steer), (1.0, -1.0));
    cmd.set_cooked_steering_with_options(Quatd::new(0.0, 0.0, 0.0, 0.0), -1.0, true);
    assert_eq!(cmd.cooked_target_eci, Quatd::IDENTITY);
    assert_eq!(cmd.cooked_max_stopping_time, 0.0);
    assert!(cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    cmd.trigger_stage();
    cmd.trigger_stock_abort();
    assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
    assert!(cmd.discrete_triggers.contains(DiscreteTriggers::ABORT));
    cmd.set_sas(true);
    cmd.set_gear(false);
    assert!(cmd.toggle_mask.contains(ToggleMask::SAS | ToggleMask::GEAR));
    assert!(cmd.toggle_values.contains(ToggleMask::SAS));
    assert!(!cmd.toggle_values.contains(ToggleMask::GEAR));
    cmd.set_sas_mode(SasMode::Prograde);
    assert_eq!(cmd.sas_mode, SasMode::Prograde as u32);
    cmd.set_custom_ag(1, true);
    cmd.set_custom_ag(5, false);
    cmd.set_custom_ag(0, true);
    cmd.set_custom_ag(11, true);
    assert_eq!(cmd.custom_ag_mask, (1 << 0) | (1 << 4));
    assert_eq!(cmd.custom_ag_values, 1 << 0);
    assert_eq!(cmd.as_raw_mut().struct_size, CMD_SIZE);
}

#[test]
fn mock_flight_context_records_events() {
    let mut mock = MockFlightContext::new();
    mock.set_cycles_remaining(12345);
    assert_eq!(mock.cycles_remaining(), 12345);
    mock.info(format_args!("ap={}", 80));
    mock.warn("low ec");
    mock.hud("Orbit!", 4.5);
    mock.set_status("ASCENT");

    assert_eq!(mock.logs().len(), 2);
    assert_eq!(mock.logs()[0].level, LogLevel::Info);
    assert_eq!(mock.logs()[0].message, "ap=80");
    assert_eq!(mock.last_log().unwrap().level, LogLevel::Warn);
    assert_eq!(mock.hud_messages().len(), 1);
    assert_eq!(mock.hud_messages()[0].text, "Orbit!");
    assert_eq!(mock.status(), Some("ASCENT"));

    mock.clear();
    assert!(mock.logs().is_empty());
    assert!(mock.hud_messages().is_empty());
    assert_eq!(mock.status(), None);
}

#[test]
fn alloc_bytes_guards_invalid_inputs() {
    assert_eq!(alloc_bytes(0, 8), 0);
    assert_eq!(alloc_bytes(16, 0), 0);
    assert_eq!(alloc_bytes(16, 3), 0);
    assert_eq!(alloc_bytes(u32::MAX, 16), 0);
    // Must not crash on zero/invalid frees.
    free_bytes(0, 16, 8);
    free_bytes(16, 0, 8);
    free_bytes(16, 16, 3);
}

#[test]
fn tokenize_and_parse_args() {
    let tokens = tokenize_command(r#"set_name "Kerbal X" --flag="a \"b\" \\c" 42 true"#).unwrap();
    assert_eq!(
        tokens,
        vec![
            "set_name",
            "Kerbal X",
            r#"--flag=a "b" \c"#,
            "42",
            "true",
        ]
    );
    assert!(tokenize_command(r#"unterminated "abc"#).is_err());

    assert_eq!(parse_arg::<f64>("12.5", "ap", "f64").unwrap(), 12.5);
    assert!(parse_arg::<f64>("NaN", "ap", "f64").is_err());
    assert!(parse_arg::<f32>("inf", "t", "f32").is_err());
    assert_eq!(parse_arg::<i32>("-7", "n", "i32").unwrap(), -7);
    assert_eq!(parse_arg::<u32>("99", "n", "u32").unwrap(), 99);
    assert!(parse_arg::<bool>("YES", "arm", "bool").unwrap());
    assert!(!parse_arg::<bool>("off", "arm", "bool").unwrap());
    assert!(parse_arg::<bool>("maybe", "arm", "bool").is_err());
    let err = parse_arg::<f64>("abc", "ap_km", "f64").unwrap_err();
    assert!(err.contains("ap_km") && err.contains("f64"));
}

#[test]
#[should_panic(expected = "re-entrant guest call")]
fn wasm_cell_panics_on_reentrancy() {
    let cell = WasmCell::<i32>::new();
    cell.with_mut(|_| {
        cell.with_mut(|_| {});
    });
}

#[cfg(feature = "json")]
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
struct TestStateV1 {
    phase: u32,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
struct TestStateV2 {
    phase: u32,
    #[serde(default = "default_target")]
    target_ap_m: f64,
}

fn default_target() -> f64 {
    85_000.0
}

impl Default for TestStateV2 {
    fn default() -> Self {
        Self {
            phase: 0,
            target_ap_m: default_target(),
        }
    }
}

struct DummyApp {
    state: TestStateV2,
}

impl FlightSoftware for DummyApp {
    type State = TestStateV2;

    fn init(_ctx: &mut crate::context::FlightContext) -> Self {
        Self {
            state: TestStateV2::default(),
        }
    }

    fn tick(
        &mut self,
        _ctx: &mut crate::context::FlightContext,
        _tlm: &TelemetryFrame,
        cmd: &mut ControlCommand,
    ) {
        self.state.phase += 1;
        cmd.set_throttle(0.5);
    }

    fn on_abort(&mut self, _ctx: &mut crate::context::FlightContext, reason: &str) -> AbortAction {
        if reason == "handled" {
            AbortAction::Handled
        } else {
            AbortAction::HostFallback
        }
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(_ctx: &mut crate::context::FlightContext, state: Self::State) -> Self {
        Self { state }
    }
}

impl CommandHandler for DummyApp {
    fn command_manifest() -> &'static str {
        r#"[{"name":"fail"}]"#
    }

    fn handle_command(
        &mut self,
        _ctx: &mut crate::context::FlightContext,
        cmd_line: &str,
    ) -> Result<String, String> {
        if cmd_line == "fail" {
            Err(String::from("bad arg"))
        } else if cmd_line == "big" {
            // Mix ASCII and 4-byte emoji so truncation lands across multi-byte boundaries.
            let mut s = String::from("a");
            for _ in 0..10 {
                s.push('🚀');
            }
            Ok(s)
        } else if cmd_line == "emoji_only" {
            Ok(String::from("🚀🚀🚀🚀🚀🚀"))
        } else {
            Ok(String::from("OK"))
        }
    }
}

#[test]
fn state_round_trip_and_serde_default_forward_compat() {
    let app = DummyApp {
        state: TestStateV2 {
            phase: 3,
            target_ap_m: 120_000.0,
        },
    };

    #[cfg(feature = "json")]
    {
        let bytes = crate::__private::save_state_json_bytes(&app).unwrap();
        let loaded = crate::__private::load_state_json_bytes::<DummyApp>(&bytes).unwrap();
        assert_eq!(loaded, app.state);

        // Older v1 JSON payload loads cleanly into v2 using #[serde(default)].
        let v1_bytes = serde_json::to_vec(&TestStateV1 { phase: 7 }).unwrap();
        let upgraded = crate::__private::load_state_json_bytes::<DummyApp>(&v1_bytes).unwrap();
        assert_eq!(
            upgraded,
            TestStateV2 {
                phase: 7,
                target_ap_m: 85_000.0,
            }
        );
    }

    #[cfg(feature = "postcard")]
    {
        let bytes = crate::__private::save_state_postcard_bytes(&app).unwrap();
        let loaded = crate::__private::load_state_postcard_bytes::<DummyApp>(&bytes).unwrap();
        assert_eq!(loaded, app.state);
    }
}

#[test]
fn dispatch_validation_guards() {
    let cell = WasmCell::<DummyApp>::new();
    assert_eq!(dispatch_tick(&cell, 0, 0), ERR_INVALID_ARG);
    assert_eq!(dispatch_on_abort(&cell, 0, 5), ERR_INVALID_ARG);
    assert_eq!(dispatch_get_command_manifest::<DummyApp>(0, 16), ERR_INVALID_ARG);
    assert_eq!(dispatch_on_command(&cell, 0, 1, 0, 0), ERR_INVALID_ARG);

    // Uninitialized cell: init returns 0, manifest too small returns ERR_BUFFER_TOO_SMALL.
    assert_eq!(dispatch_init(&cell), 0);
    let mut small = [0u8; 4];
    if let Ok(ptr) = u32::try_from(small.as_mut_ptr() as usize) {
        assert_eq!(
            dispatch_get_command_manifest::<DummyApp>(ptr, small.len() as u32),
            ERR_BUFFER_TOO_SMALL
        );
    }

    // Calling tick before init returns ERR_INTERNAL.
    let uninit = WasmCell::<DummyApp>::new();
    let tlm = TelemetryFrame::new();
    let mut cmd = ControlCommand::new();
    if let (Ok(tp), Ok(cp)) = (
        u32::try_from((&tlm as *const TelemetryFrame) as usize),
        u32::try_from((&mut cmd as *mut ControlCommand) as usize),
    ) {
        assert_eq!(dispatch_tick(&uninit, tp, cp), ERR_INTERNAL);
    }

    // Overflowing pointers must be rejected across all dispatch helpers.
    assert_eq!(dispatch_on_abort(&cell, u32::MAX - 2, 8), ERR_INVALID_ARG);
    assert_eq!(
        dispatch_get_command_manifest::<DummyApp>(u32::MAX - 2, 8),
        ERR_INVALID_ARG
    );
    assert_eq!(
        dispatch_on_command(&cell, u32::MAX - 2, 8, 0, 0),
        ERR_INVALID_ARG
    );
    assert_eq!(
        dispatch_on_command(&cell, 0, 0, u32::MAX - 2, 8),
        ERR_INVALID_ARG
    );
    #[cfg(feature = "json")]
    {
        assert_eq!(
            crate::__private::dispatch_save_state_json(&cell, 0, 0, u32::MAX - 1),
            ERR_INVALID_ARG
        );
        assert_eq!(
            crate::__private::dispatch_save_state_json(&cell, u32::MAX - 2, 8, 16),
            ERR_INVALID_ARG
        );
        assert_eq!(
            crate::__private::dispatch_load_state_json(&cell, u32::MAX - 2, 8, 1),
            ERR_INVALID_ARG
        );
    }
    #[cfg(feature = "postcard")]
    {
        assert_eq!(
            crate::__private::dispatch_save_state_postcard(&cell, 0, 0, u32::MAX - 1),
            ERR_INVALID_ARG
        );
        assert_eq!(
            crate::__private::dispatch_save_state_postcard(&cell, u32::MAX - 2, 8, 16),
            ERR_INVALID_ARG
        );
        assert_eq!(
            crate::__private::dispatch_load_state_postcard(&cell, u32::MAX - 2, 8, 1),
            ERR_INVALID_ARG
        );
    }
}

#[test]
fn tokenize_handles_cr_escape() {
    let tokens = tokenize_command("note \"line1\\r\\nline2\\t!\\r\"").unwrap();
    assert_eq!(tokens, vec!["note", "line1\r\nline2\t!\r"]);
}

#[test]
fn dispatch_on_command_truncates_utf8_safely() {
    // Always exercise the exact UTF-8 truncation helper regardless of 64-bit host addresses.
    let big = "a🚀🚀🚀🚀🚀🚀🚀🚀🚀🚀";
    let emoji_only = "🚀🚀🚀🚀🚀🚀";
    let mut b20 = [0u8; 20];
    let n20 = crate::__private::write_command_response(big, &mut b20);
    assert_eq!(core::str::from_utf8(&b20[..n20]).unwrap(), "a🚀... [truncated]");

    let mut b18 = [0u8; 18];
    let n18 = crate::__private::write_command_response(big, &mut b18);
    assert_eq!(core::str::from_utf8(&b18[..n18]).unwrap(), "a... [truncated]");

    let mut b16 = [0u8; 16];
    let n16 = crate::__private::write_command_response(emoji_only, &mut b16);
    assert_eq!(n16, 15);
    assert_eq!(core::str::from_utf8(&b16[..n16]).unwrap(), "... [truncated]");

    let mut b10 = [0u8; 10];
    let n10 = crate::__private::write_command_response(emoji_only, &mut b10);
    assert_eq!(n10, 8);
    assert_eq!(core::str::from_utf8(&b10[..n10]).unwrap(), "🚀🚀");

    let mut b0 = [0u8; 0];
    assert_eq!(crate::__private::write_command_response(emoji_only, &mut b0), 0);

    // Also exercise the full dispatch_on_command ABI path when host pointers fit in u32.
    let cell = WasmCell::<DummyApp>::new();
    assert_eq!(dispatch_init(&cell), 0);
    let cmd = b"big";
    let mut resp20 = [0u8; 20];
    if let (Ok(cp), Ok(rp)) = (
        u32::try_from(cmd.as_ptr() as usize),
        u32::try_from(resp20.as_mut_ptr() as usize),
    ) {
        let n = dispatch_on_command(&cell, cp, cmd.len() as u32, rp, resp20.len() as u32);
        assert!(n >= 0);
        assert_eq!(core::str::from_utf8(&resp20[..n as usize]).unwrap(), "a🚀... [truncated]");
    }
    if let Ok(cp) = u32::try_from(cmd.as_ptr() as usize) {
        assert_eq!(dispatch_on_command(&cell, cp, cmd.len() as u32, 0, 0), 0);
    }
}

#[test]
fn pid_controller_edge_cases_and_deserialized_bounds() {
    // PD mode (ki == 0.0) must not accumulate integral.
    let mut pd = PidController::new(1.0, 0.0, 0.5, -10.0, 10.0);
    let out = pd.update(5.0, 2.0, 0.5);
    assert!((out - 3.0).abs() < EPS);
    assert_eq!(pd.integral(), 0.0);

    // Non-finite output must not mutate prev_measurement or integral.
    let mut overflow_pid = PidController::new(1e308, 1.0, 0.0, -10.0, 10.0);
    assert_eq!(overflow_pid.update(100.0, 0.0, 0.5), 0.0);
    assert_eq!(overflow_pid.integral(), 0.0);
    // Because prev_measurement was not updated, the next finite call still has derivative == 0.0,
    // so output equals ki * (error * dt) = 1.0 * ((1.0 - 0.5) * 0.5) = 0.25.
    overflow_pid.kp = 0.0;
    overflow_pid.kd = 10.0;
    let out_after = overflow_pid.update(1.0, 0.5, 0.5);
    assert!((out_after - 0.25).abs() < EPS);

    // Deserialized inverted/non-finite bounds must never panic.
    #[cfg(feature = "json")]
    {
        let mut bad: PidController = serde_json::from_str(
            r#"{
                "kp": 1.0,
                "ki": 1.0,
                "kd": 0.0,
                "output_min": 5.0,
                "output_max": -5.0,
                "integral_min": 2.0,
                "integral_max": -2.0,
                "integral": 1.5,
                "prev_measurement": null
            }"#,
        )
        .unwrap();
        let clamped = bad.update(10.0, 0.0, 1.0);
        assert!(clamped.is_finite() && (-5.0..=5.0).contains(&clamped));
        assert!(bad.integral() >= -2.0 && bad.integral() <= 2.0);
    }
}

#[test]
fn context_buffers_truncate_utf8_and_cap_properly() {
    use core::fmt::Write as _;

    // StackBuf::<512> (used for HUD) never overflows past 512 bytes and stays valid UTF-8.
    let mut hud = crate::context::StackBuf::<512>::new();
    let emoji_stream = core::iter::repeat('🚀').take(200).collect::<String>();
    let _ = write!(&mut hud, "a{emoji_stream}");
    let hud_bytes = hud.as_bytes();
    assert!(hud_bytes.len() <= 512);
    assert_eq!(hud_bytes.len(), 1 + 127 * 4); // 509 bytes (cannot fit 128th 4-byte emoji)
    assert!(core::str::from_utf8(hud_bytes).is_ok());

    // TruncatingHybridBuf::<16, 64> spills once to heap and caps at 64 bytes on UTF-8 boundary.
    let mut log_buf = crate::context::TruncatingHybridBuf::<16, 64>::new();
    let _ = write!(&mut log_buf, "b{emoji_stream}");
    let log_bytes = log_buf.as_bytes();
    assert!(log_bytes.len() <= 64);
    assert_eq!(log_bytes.len(), 1 + 15 * 4); // 61 bytes
    assert!(core::str::from_utf8(log_bytes).is_ok());

    // Short write stays completely in stack buffer and matches verbatim.
    let mut short_buf = crate::context::TruncatingHybridBuf::<16, 64>::new();
    write!(&mut short_buf, "ok {}", 42).unwrap();
    assert_eq!(short_buf.as_bytes(), b"ok 42");
}

#[test]
fn steering_helpers_match_eci_frame_and_fallbacks() {
    // Circular equatorial orbit at lon=0: pos=(R,0,0) (up=+X), vel=(0,V,0) (east=+Y).
    let mut tlm = TelemetryFrame::new();
    tlm.pos_eci = Vec3d::new(685_000.0, 0.0, 0.0);
    tlm.vel_eci = Vec3d::new(0.0, 2_270.0, 0.0);
    tlm.vel_srf = Vec3d::new(0.0, 2_095.0, 0.0);

    let mut cmd = ControlCommand::new();
    cmd.steer_orb_prograde(&tlm);
    assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
    assert!(!cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Y, EPS);

    cmd = ControlCommand::new();
    cmd.steer_orb_retrograde(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_Y, EPS);

    cmd = ControlCommand::new();
    cmd.steer_srf_prograde(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Y, EPS);

    cmd = ControlCommand::new();
    cmd.steer_srf_retrograde(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_Y, EPS);

    cmd = ControlCommand::new();
    cmd.steer_normal(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Z, EPS);

    cmd = ControlCommand::new();
    cmd.steer_antinormal(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_Z, EPS);

    cmd = ControlCommand::new();
    cmd.steer_radial_out(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_X, EPS);

    cmd = ControlCommand::new();
    cmd.steer_radial_in(&tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_X, EPS);

    // Elliptical ascending orbit: radial_out stays orthogonal to velocity and points outward (dot r > 0).
    let mut ellip = TelemetryFrame::new();
    ellip.pos_eci = Vec3d::new(685_000.0, 0.0, 0.0);
    ellip.vel_eci = Vec3d::new(300.0, 2_200.0, 0.0);
    let r_out = crate::math::orb_radial_out_eci(&ellip);
    assert!(r_out.dot(ellip.vel_eci).abs() < 1e-9);
    assert!(r_out.dot(ellip.pos_eci) > 0.0);
    assert_vec_near(r_out, -crate::math::orb_radial_in_eci(&ellip), EPS);

    // Arbitrary vector steering (roll-free) and degenerate zero/NaN fallback to local up.
    let target_dir = Vec3d::new(1.0, 1.0, 1.0).normalized();
    cmd = ControlCommand::new();
    cmd.steer_vector_eci(target_dir, &tlm);
    assert!(!cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), target_dir, EPS);

    cmd = ControlCommand::new();
    cmd.steer_vector_eci(Vec3d::new(f64::NAN, 0.0, 0.0), &tlm);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_X, EPS);

    // Launchpad fallback when |vel_srf| < 1.0 m/s and |vel_eci| < 1.0 m/s: vertical-up (+X).
    let mut pad = TelemetryFrame::new();
    pad.pos_eci = Vec3d::new(600_070.0, 0.0, 0.0);
    pad.vel_srf = Vec3d::new(0.2, 0.3, 0.0);
    pad.vel_eci = Vec3d::new(0.0, 0.5, 0.0);
    for steer in [
        ControlCommand::steer_srf_prograde,
        ControlCommand::steer_srf_retrograde,
        ControlCommand::steer_orb_prograde,
        ControlCommand::steer_orb_retrograde,
        ControlCommand::steer_radial_out,
    ] {
        cmd = ControlCommand::new();
        steer(&mut cmd, &pad);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_X, EPS);
    }

    // Degenerate radial_in falls back to local down (-X).
    cmd = ControlCommand::new();
    cmd.steer_radial_in(&pad);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), -Vec3d::UNIT_X, EPS);

    // Heading/pitch (roll-free) vs heading/pitch/roll (roll-locked) vs steer_direction_eci.
    cmd = ControlCommand::new();
    cmd.steer_heading_pitch(FRAC_PI_2, 0.0, &tlm);
    assert!(!cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Y, EPS);

    cmd = ControlCommand::new();
    cmd.steer_heading_pitch_roll(0.0, 0.0, FRAC_PI_2, &tlm);
    assert!(cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X), Vec3d::UNIT_Z, EPS);
    assert_vec_near(cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_Y), -Vec3d::UNIT_X, EPS);

    cmd = ControlCommand::new();
    let custom_q = Quatd::from_axis_angle(Vec3d::UNIT_Y, 0.7);
    cmd.steer_direction_eci(custom_q, true, 3.5);
    assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
    assert!(cmd.cooked_flags.contains(CookedFlags::LOCK_ROLL));
    assert_eq!(cmd.cooked_max_stopping_time, 3.5);
    assert!((cmd.cooked_target_eci.angular_error_rad(custom_q)) < EPS);
}

#[test]
fn raii_handles_drop_validity_and_target_conversions() {
    use crate::handles::{Body, ManeuverNode, Part, PartModule, Target, VecDraw, Vessel};
    use crate::world::{DockingPortFacing, MockBody, MockPart, MockPartModule, MockVessel, VecDrawFrame};
    use krust_sys::{AbiError, BodyInfo, BodyInfoFlags, PartInfo, PartInfoFlags};

    let mut mock = MockFlightContext::new();
    mock.mock_world_mut().add_part(
        MockPart::new(
            "port",
            PartInfo {
                flags: PartInfoFlags::IS_DOCKING_PORT.bits(),
                ..PartInfo::default()
            },
        )
        .with_module("ModuleDockingNode", MockPartModule::new())
        .with_docking_facing(DockingPortFacing {
            pos_eci: Vec3d::UNIT_X,
            dir_eci: Vec3d::UNIT_Y,
            state: 1,
        }),
    );
    mock.mock_world_mut().add_body(MockBody::new(
        "Mun",
        BodyInfo {
            mu: 6.513_839_8e10,
            radius_m: 200_000.0,
            body_id: 2,
            parent_body_id: 1,
            flags: BodyInfoFlags::TIDALLY_LOCKED.bits(),
            ..BodyInfo::default()
        },
    ));
    mock.mock_world_mut()
        .add_nearby_vessel(MockVessel::new("Lander", 500.0));

    assert_eq!(mock.live_handle_count(), 0);
    assert!(mock.released_handles().is_empty());

    // Acquire all 6 primary handle types + Target in a nested scope and verify Drop releases all.
    {
        let parts: Vec<Part> = mock.parts().list().unwrap();
        assert_eq!(parts.len(), 1);
        let part = &parts[0];
        let module: PartModule = mock.parts().get_module(part, "ModuleDockingNode").unwrap();
        let body: Body = mock.bodies().find("Mun").unwrap();
        let vessels: Vec<Vessel> = mock.vessels().list(1_000.0).unwrap();
        assert_eq!(vessels.len(), 1);
        let node: ManeuverNode = mock.nodes().create(1200.0, 0.0, 0.0, 860.0).unwrap();
        let vd: VecDraw = mock
            .vecdraw()
            .create(
                VecDrawFrame::BodyInertialVessel,
                Vec3d::ZERO,
                Vec3d::UNIT_X,
                0x00FF_00FF,
                0.2,
                "burn",
            )
            .unwrap();

        mock.targets().set_body(&body).unwrap();
        let target: Target = mock.targets().current().unwrap();

        assert!(part.is_valid());
        assert!(module.is_valid());
        assert!(body.is_valid());
        assert!(vessels[0].is_valid());
        assert!(node.is_valid());
        assert!(vd.is_valid());
        assert!(target.is_valid());
        assert_eq!(mock.live_handle_count(), 7);
        assert_eq!(part, part);
        assert_ne!(part.raw(), 0);
    }

    assert_eq!(mock.live_handle_count(), 0);
    assert_eq!(mock.released_handles().len(), 7);

    // Target ownership conversion into Body / Vessel / Part without leaking or double-releasing.
    let target = mock.targets().current().unwrap();
    let target_raw = target.raw();
    let body_from_target = target.into_body();
    assert_eq!(body_from_target.raw(), target_raw);
    assert!(body_from_target.is_valid());
    let info = mock.bodies().get_info(&body_from_target).unwrap();
    assert_eq!(info.body_id, 2);

    // Re-interpreting a Body target handle as a Part must fail with InvalidHandle.
    let wrong_part = body_from_target.into_target().into_part();
    assert_eq!(mock.parts().get_info(&wrong_part), Err(AbiError::InvalidHandle));
    drop(wrong_part);
    assert_eq!(mock.live_handle_count(), 0);
}

#[test]
fn world_api_parts_modules_resources_and_bounds() {
    use crate::world::{MockPart, MockPartModule, ResourceScope, ResourceTotals};
    use krust_sys::{AbiError, PartInfo, PartInfoFlags};

    let mut mock = MockFlightContext::new();
    let solar_mod = MockPartModule::new()
        .with_f64("efficiency", 0.95)
        .with_str("deployState", "RETRACTED")
        .with_event("Extend Solar Panel")
        .with_action("Toggle Panels");

    mock.mock_world_mut().add_part(
        MockPart::new(
            "solar_port",
            PartInfo {
                mass_kg: 120.0,
                dry_mass_kg: 120.0,
                temp_k: 290.0,
                max_temp_k: 1200.0,
                flight_id: 42,
                stage: 2,
                decouple_stage: 1,
                flags: PartInfoFlags::IS_ROOT.bits(),
                _pad0: 0,
            },
        )
        .with_module("ModuleDeployableSolarPanel", solar_mod)
        .with_resource("ElectricCharge", 150.0, 200.0),
    );
    mock.mock_world_mut()
        .set_vessel_resource("LiquidFuel", 360.0, 720.0);
    mock.mock_world_mut()
        .set_stage_resource("LiquidFuel", 180.0, 360.0);
    mock.mock_world_mut()
        .set_vessel_bounds(Vec3d::new(-2.0, -1.0, -1.0), Vec3d::new(3.5, 1.0, 1.0));

    let tagged = mock.parts().find_by_tag("solar_port").unwrap();
    assert_eq!(tagged.len(), 1);
    let part = &tagged[0];

    let info = mock.parts().get_info(part).unwrap();
    assert_eq!(info.flight_id, 42);
    assert!(PartInfoFlags::from_bits_truncate(info.flags).contains(PartInfoFlags::IS_ROOT));

    mock.parts().make_reference(part).unwrap();
    assert_eq!(mock.mock_world().reference_part_index, Some(0));

    assert_eq!(
        mock.parts().get_module(part, "MissingModule"),
        Err(AbiError::NotFound)
    );
    let module = mock
        .parts()
        .get_module(part, "ModuleDeployableSolarPanel")
        .unwrap();
    assert!((mock.parts().get_field_f64(&module, "efficiency").unwrap() - 0.95).abs() < EPS);
    mock.parts().set_field_f64(&module, "efficiency", 0.88).unwrap();
    assert!((mock.parts().get_field_f64(&module, "efficiency").unwrap() - 0.88).abs() < EPS);
    assert_eq!(
        mock.parts().get_field_str(&module, "deployState").unwrap(),
        "RETRACTED"
    );

    mock.parts().do_event(&module, "Extend Solar Panel").unwrap();
    assert_eq!(
        mock.parts().do_event(&module, "UnknownEvent"),
        Err(AbiError::NotFound)
    );
    mock.parts().do_action(&module, "Toggle Panels", true).unwrap();
    assert_eq!(
        mock.mock_world().parts[0].modules["ModuleDeployableSolarPanel"].events_triggered,
        vec!["Extend Solar Panel"]
    );
    assert_eq!(
        mock.mock_world().parts[0].modules["ModuleDeployableSolarPanel"].actions_triggered,
        vec![(String::from("Toggle Panels"), true)]
    );

    let bounds = mock.parts().vessel_bounds().unwrap();
    assert_eq!(Vec3d::from_raw(bounds.max_frd), Vec3d::new(3.5, 1.0, 1.0));

    assert_eq!(
        mock.resources().vessel("LiquidFuel").unwrap(),
        ResourceTotals {
            amount: 360.0,
            max: 720.0
        }
    );
    assert_eq!(
        mock.resources().stage("LiquidFuel").unwrap(),
        ResourceTotals {
            amount: 180.0,
            max: 360.0
        }
    );
    assert_eq!(
        mock.resources().part(part, "ElectricCharge").unwrap(),
        ResourceTotals {
            amount: 150.0,
            max: 200.0
        }
    );
    assert_eq!(
        mock.resources().query(ResourceScope::Part, None, "ElectricCharge"),
        Err(AbiError::InvalidArg)
    );

    drop(module);
    drop(tagged);
    assert_eq!(mock.live_handle_count(), 0);
}

#[test]
fn world_api_bodies_orbit_nodes_warp_targets_vessels_and_vecdraw() {
    use crate::world::{
        BurnVector, DockingPortFacing, MockBody, MockPart, MockVessel, MockWarpCall, OrbitState,
        VecDrawFrame, WarpStatus,
    };
    use krust_sys::{AbiError, BodyInfo, BodyInfoFlags, OrbitEndTransition, OrbitPatchInfo, PartInfo};

    let mut mock = MockFlightContext::new();
    mock.mock_world_mut().add_body(
        MockBody::new(
            "Kerbin",
            BodyInfo {
                mu: 3.531_6e12,
                radius_m: 600_000.0,
                atm_height_m: 70_000.0,
                rotation_period_s: 21_549.425,
                soi_radius_m: 84_159_286.0,
                body_id: 1,
                parent_body_id: 0,
                flags: (BodyInfoFlags::HAS_ATM | BodyInfoFlags::HAS_OCEAN).bits(),
                _pad0: 0,
            },
        )
        .with_terrain_fn(|lat, _lon| 100.0 + lat * 10.0)
        .with_orbit(Vec3d::ZERO, Vec3d::ZERO),
    );
    mock.mock_world_mut().add_body(
        MockBody::new(
            "Mun",
            BodyInfo {
                mu: 6.513_839_8e10,
                radius_m: 200_000.0,
                soi_radius_m: 2_429_559.0,
                body_id: 2,
                parent_body_id: 1,
                ..BodyInfo::default()
            },
        )
        .with_terrain_altitude(450.0)
        .with_orbit_predictor(|ut| OrbitState {
            pos_eci: Vec3d::new(12_000_000.0, ut, 0.0),
            vel_eci: Vec3d::new(0.0, 542.5, 0.0),
        }),
    );
    mock.mock_world_mut()
        .set_vessel_orbit(Vec3d::new(685_000.0, 0.0, 0.0), Vec3d::new(0.0, 2_270.0, 0.0));
    mock.mock_world_mut().set_vessel_patches(vec![
        OrbitPatchInfo {
            apoapsis_m: 12_100_000.0,
            periapsis_m: 85_000.0,
            body_id: 1,
            end_transition: OrbitEndTransition::ENCOUNTER.0,
            ..OrbitPatchInfo::default()
        },
        OrbitPatchInfo {
            periapsis_m: 35_000.0,
            body_id: 2,
            end_transition: OrbitEndTransition::FINAL.0,
            ..OrbitPatchInfo::default()
        },
    ]);

    // Bodies & terrain
    let kerbin = mock.bodies().current().unwrap();
    assert_eq!(mock.bodies().get_info(&kerbin).unwrap().body_id, 1);
    assert!((mock.bodies().terrain_altitude(&kerbin, 0.5, 0.0).unwrap() - 105.0).abs() < EPS);
    let mun = mock.bodies().find("Mun").unwrap();
    assert!((mock.bodies().terrain_altitude(&mun, 0.0, 0.0).unwrap() - 450.0).abs() < EPS);
    assert_eq!(mock.bodies().find("Eeloo"), Err(AbiError::NotFound));

    // Orbit predictions & patches
    let v_state = mock.orbit().predict_vessel(100.0).unwrap();
    assert_eq!(v_state.pos_eci, Vec3d::new(685_000.0, 0.0, 0.0));
    let m_state = mock.orbit().predict_body(&mun, 50.0).unwrap();
    assert_eq!(m_state.pos_eci, Vec3d::new(12_000_000.0, 50.0, 0.0));
    assert_eq!(mock.orbit().patch_count(0).unwrap(), 2);
    let patches = mock.orbit().patches(0).unwrap();
    assert_eq!(patches.len(), 2);
    assert_eq!(patches[0].end_transition, OrbitEndTransition::ENCOUNTER.0);
    assert_eq!(patches[1].body_id, 2);

    // Maneuver nodes: create two, verify next() returns earliest, update, burn_vector, remove
    assert!(mock.nodes().next().is_none());
    let n_late = mock.nodes().create(2000.0, 0.0, 0.0, 300.0).unwrap();
    let n_early = mock.nodes().create(1000.0, 10.0, 20.0, 860.0).unwrap();
    mock.mock_set_node_burn_vector(&n_early, Vec3d::new(860.0, 20.0, 10.0), 1000.0);
    let next = mock.nodes().next().unwrap();
    let bv = mock.nodes().burn_vector(&next).unwrap();
    assert_eq!(
        bv,
        BurnVector {
            dv_eci: Vec3d::new(860.0, 20.0, 10.0),
            ut: 1000.0
        }
    );
    mock.nodes().update(&n_early, 1050.0, 5.0, 15.0, 855.0).unwrap();
    mock.nodes().remove(n_early).unwrap();
    mock.nodes().remove(n_late).unwrap();
    // `next` still holds a handle to the removed node until dropped; reading it now fails.
    assert_eq!(mock.nodes().burn_vector(&next), Err(AbiError::InvalidHandle));
    drop(next);
    assert!(mock.nodes().next().is_none());

    // Timewarp
    mock.warp().set_rate(3, false).unwrap();
    assert_eq!(
        mock.warp().status().unwrap(),
        WarpStatus {
            rate: 50.0,
            is_physics: false
        }
    );
    mock.warp().warp_to(980.0).unwrap();
    mock.warp().cancel().unwrap();
    assert_eq!(
        mock.warp().status().unwrap(),
        WarpStatus {
            rate: 1.0,
            is_physics: false
        }
    );
    assert_eq!(
        mock.mock_world().warp_calls,
        vec![
            MockWarpCall::SetRate {
                rate_index: 3,
                physics_warp: false
            },
            MockWarpCall::WarpTo { target_ut: 980.0 },
            MockWarpCall::Cancel,
        ]
    );

    // Targets, nearby vessels & docking port facing
    mock.mock_world_mut()
        .add_nearby_vessel(MockVessel::new("Station", 250.0));
    mock.mock_world_mut()
        .add_nearby_vessel(MockVessel::new("FarSat", 5_000.0));
    let nearby = mock.vessels().list(1_000.0).unwrap();
    assert_eq!(nearby.len(), 1);
    mock.targets().set_vessel(&nearby[0]).unwrap();
    assert!(mock.targets().current().is_some());
    mock.targets().clear().unwrap();
    assert!(mock.targets().current().is_none());

    mock.mock_world_mut().add_part(
        MockPart::new("dock_a", PartInfo::default()).with_docking_facing(DockingPortFacing {
            pos_eci: Vec3d::new(1.0, 2.0, 3.0),
            dir_eci: Vec3d::UNIT_Z,
            state: 2,
        }),
    );
    let dock_parts = mock.parts().find_by_tag("dock_a").unwrap();
    let facing = mock.vessels().docking_port_facing(&dock_parts[0]).unwrap();
    assert_eq!(facing.dir_eci, Vec3d::UNIT_Z);
    assert_eq!(facing.state, 2);

    // VecDraw create, update, destroy & Drop cleanup
    let vd1 = mock
        .vecdraw()
        .create(
            VecDrawFrame::TopocentricEnu,
            Vec3d::ZERO,
            Vec3d::new(0.0, 10.0, 0.0),
            0xFF00_00FF,
            0.3,
            "dv",
        )
        .unwrap();
    mock.vecdraw()
        .update(
            &vd1,
            VecDrawFrame::BodyInertialVessel,
            Vec3d::UNIT_X,
            Vec3d::UNIT_Y,
            0x00FF_FFFF,
            false,
        )
        .unwrap();
    assert!(!mock.mock_world().vecdraws[0].visible);
    mock.vecdraw().destroy(vd1).unwrap();
    assert!(mock.mock_world().vecdraws[0].destroyed);

    drop(dock_parts);
    drop(nearby);
    drop(mun);
    drop(kerbin);
    assert_eq!(mock.live_handle_count(), 0);
}

#[test]
fn addon_call_mock_dispatch_errors_and_isolation() {
    use krust_sys::AbiError;

    let mut mock = MockFlightContext::new();
    let mut out = [0u8; 16];

    // Unregistered addon defaults to Err(AbiError::Unsupported).
    assert_eq!(
        mock.addon_call(0x1001, 1, b"ping", &mut out),
        Err(AbiError::Unsupported)
    );

    // Register addon 1: echoes op_id (LE u32) + input if buffer is large enough.
    mock.register_addon_handler(0x1001, |op_id, input, out| {
        if op_id == 99 {
            return Err(AbiError::PermissionDenied);
        }
        let needed = 4 + input.len();
        if out.len() < needed {
            return Err(AbiError::BufferTooSmall);
        }
        out[..4].copy_from_slice(&op_id.to_le_bytes());
        out[4..needed].copy_from_slice(input);
        Ok(needed)
    });

    // Register isolated addon 2: transforms input bytes by XOR 0xFF.
    mock.register_addon_handler(0x2002, |op_id, input, out| {
        if op_id != 7 {
            return Err(AbiError::InvalidArg);
        }
        if out.len() < input.len() {
            return Err(AbiError::BufferTooSmall);
        }
        for (dst, &src) in out.iter_mut().zip(input.iter()) {
            *dst = src ^ 0xFF;
        }
        Ok(input.len())
    });

    // Invoke via FlightContext (&mut FlightContext from mock.ctx()).
    let n1 = mock.ctx().addon_call(0x1001, 42, b"hello", &mut out).unwrap();
    assert_eq!(n1, 9);
    assert_eq!(&out[..4], &42u32.to_le_bytes());
    assert_eq!(&out[4..9], b"hello");

    // Empty input / empty out edge case.
    let mut empty_out = [];
    assert_eq!(
        mock.addon_call(0x2002, 7, &[], &mut empty_out),
        Ok(0)
    );

    // Oversized input/output payloads (> 256 KiB scratch limit) return Err(AbiError::InvalidArg).
    let oversized_in = vec![0u8; 262_145];
    assert_eq!(
        mock.addon_call(0x1001, 42, &oversized_in, &mut out),
        Err(AbiError::InvalidArg)
    );
    let mut oversized_out = vec![0u8; 262_145];
    assert_eq!(
        mock.addon_call(0x1001, 42, b"ok", &mut oversized_out),
        Err(AbiError::InvalidArg)
    );

    // BufferTooSmall and custom AbiError propagation.
    let mut tiny = [0u8; 4];
    assert_eq!(
        mock.addon_call(0x1001, 1, b"abc", &mut tiny),
        Err(AbiError::BufferTooSmall)
    );
    assert_eq!(
        mock.addon_call(0x1001, 99, b"", &mut out),
        Err(AbiError::PermissionDenied)
    );

    // Addon 2 stays isolated from addon 1.
    let n2 = mock.addon_call(0x2002, 7, &[0x0F, 0xA5], &mut out).unwrap();
    assert_eq!(n2, 2);
    assert_eq!(&out[..2], &[0xF0, 0x5A]);
    assert_eq!(
        mock.addon_call(0x2002, 8, &[0x01], &mut out),
        Err(AbiError::InvalidArg)
    );

    // Overwrite handler for addon 1 and verify new behavior + out-of-bounds return guard.
    mock.register_addon_handler(0x1001, |op_id, _input, _out| {
        if op_id == 0 {
            Ok(999) // Intentionally larger than out.len() -> Err(AbiError::Internal)
        } else {
            Err(AbiError::NotFound)
        }
    });
    assert_eq!(
        mock.addon_call(0x1001, 0, b"", &mut out),
        Err(AbiError::Internal)
    );
    assert_eq!(
        mock.addon_call(0x1001, 1, b"", &mut out),
        Err(AbiError::NotFound)
    );

    // Unregister addon 1 while keeping addon 2 intact.
    assert!(mock.unregister_addon_handler(0x1001));
    assert!(!mock.unregister_addon_handler(0x1001));
    assert_eq!(
        mock.addon_call(0x1001, 1, b"", &mut out),
        Err(AbiError::Unsupported)
    );
    assert_eq!(mock.addon_call(0x2002, 7, &[0x00], &mut out), Ok(1));
    assert_eq!(out[0], 0xFF);

    // Clear all remaining handlers.
    mock.clear_addon_handlers();
    assert_eq!(
        mock.addon_call(0x2002, 7, &[0x00], &mut out),
        Err(AbiError::Unsupported)
    );
}
