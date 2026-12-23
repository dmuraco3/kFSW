//! Reference Milestone 5 `kRust` flight software: `MunTransferM5`.
//!
//! Autonomous Kerbin -> Mun Hohmann transfer and lunar orbit insertion autopilot
//! exercising M5 World APIs (`bodies`, `orbit`, `nodes`, `warp`, `targets`,
//! `parts`/`ModuleDeployableSolarPanel`, `vecdraw`) and `kFSW` cooked steering.

use core::f64::consts::PI;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

fn default_mun_orbit_alt_m() -> f64 {
    50_000.0
}

fn default_unset_body_id() -> i32 {
    -1
}

/// Mission phases for the Kerbin -> Mun transfer autopilot.
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Idle,
    Planning,
    WarpingToTransfer,
    AligningTransfer,
    BurningTransfer,
    WarpingToMunPe,
    CorrectingMunPe,
    AligningCapture,
    BurningCapture,
    Complete,
    Failed,
}

/// Serializable state persisted across quicksaves / hot-reloads.
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct MunTransferState {
    #[serde(default)]
    pub phase: Phase,
    #[serde(default = "default_mun_orbit_alt_m")]
    pub target_mun_orbit_alt_m: f64,
    #[serde(default)]
    pub planned_transfer_dv: f64,
    #[serde(default)]
    pub planned_capture_dv: f64,
    #[serde(default)]
    pub remaining_dv: f64,
    #[serde(default)]
    pub transfer_ut: f64,
    #[serde(default)]
    pub capture_ut: f64,
    #[serde(default = "default_unset_body_id")]
    pub mun_body_id: i32,
    #[serde(default)]
    pub mun_encounter_detected: bool,
    #[serde(default)]
    pub solar_deployed: bool,
    #[serde(default)]
    pub warp_active: bool,
    #[serde(default)]
    pub warp_settle_until_ut: f64,
    #[serde(default)]
    pub last_warp_attempt_ut: f64,
    #[serde(default)]
    pub node_ut: f64,
    #[serde(default)]
    pub burn_start_dv: f64,
    #[serde(default)]
    pub min_rem_dv: Option<f64>,
}

impl Default for MunTransferState {
    fn default() -> Self {
        Self {
            phase: Phase::Idle,
            target_mun_orbit_alt_m: default_mun_orbit_alt_m(),
            planned_transfer_dv: 0.0,
            planned_capture_dv: 0.0,
            remaining_dv: 0.0,
            transfer_ut: 0.0,
            capture_ut: 0.0,
            mun_body_id: default_unset_body_id(),
            mun_encounter_detected: false,
            solar_deployed: false,
            warp_active: false,
            warp_settle_until_ut: 0.0,
            last_warp_attempt_ut: 0.0,
            node_ut: 0.0,
            burn_start_dv: 0.0,
            min_rem_dv: None,
        }
    }
}

/// Autonomous Kerbin -> Mun transfer and Mun orbit insertion flight software.
pub struct MunTransferM5 {
    state: MunTransferState,
    active_node: Option<ManeuverNode>,
    burn_vecdraw: Option<VecDraw>,
}

// ---------------------------------------------------------------------------
// Pure Orbital Math Helpers
// ---------------------------------------------------------------------------

/// Normalizes an angle in radians to the half-open interval `(-PI, PI]`.
pub fn normalize_angle_signed(angle_rad: f64) -> f64 {
    if !angle_rad.is_finite() {
        return 0.0;
    }
    let two_pi = 2.0 * PI;
    let wrapped = angle_rad.rem_euclid(two_pi);
    if wrapped > PI {
        wrapped - two_pi
    } else {
        wrapped
    }
}

/// Computes coplanar circular Hohmann transfer `(dv_departure, dv_arrival_primary, transfer_time_s)`
/// between circular radii `r1` and `r2` around a primary body with gravitational parameter `mu`.
pub fn hohmann_transfer_dv(mu: f64, r1: f64, r2: f64) -> (f64, f64, f64) {
    if !mu.is_finite()
        || mu <= 0.0
        || !r1.is_finite()
        || r1 <= 0.0
        || !r2.is_finite()
        || r2 <= 0.0
    {
        return (0.0, 0.0, 0.0);
    }

    let a_t = 0.5 * (r1 + r2);
    let v1 = (mu / r1).sqrt();
    let v2 = (mu / r2).sqrt();
    let v_t1 = (mu * (2.0 / r1 - 1.0 / a_t)).max(0.0).sqrt();
    let v_t2 = (mu * (2.0 / r2 - 1.0 / a_t)).max(0.0).sqrt();

    let dv_departure = (v_t1 - v1).abs();
    let dv_arrival = (v2 - v_t2).abs();
    let transfer_time_s = PI * ((a_t * a_t * a_t) / mu).sqrt();

    (dv_departure, dv_arrival, transfer_time_s)
}

/// Computes Mun SOI hyperbolic capture Δv to circularize at periapsis `r_pe` given
/// hyperbolic excess speed `v_inf` relative to the Mun.
pub fn mun_capture_dv(mu_mun: f64, r_pe: f64, v_inf: f64) -> f64 {
    if !mu_mun.is_finite()
        || mu_mun <= 0.0
        || !r_pe.is_finite()
        || r_pe <= 0.0
        || !v_inf.is_finite()
    {
        return 0.0;
    }

    let v_pe_hyp = (v_inf * v_inf + 2.0 * mu_mun / r_pe).max(0.0).sqrt();
    let v_circ = (mu_mun / r_pe).sqrt();
    (v_pe_hyp - v_circ).max(0.0)
}

/// Computes the required Mun-ahead-of-vessel phase angle (radians in `(-PI, PI]`)
/// for a Hohmann transfer from radius `r1` to radius `r2`.
pub fn required_phase_angle_rad(mu: f64, r1: f64, r2: f64) -> f64 {
    if !mu.is_finite()
        || mu <= 0.0
        || !r1.is_finite()
        || r1 <= 0.0
        || !r2.is_finite()
        || r2 <= 0.0
    {
        return 0.0;
    }

    let (_, _, t_transfer) = hohmann_transfer_dv(mu, r1, r2);
    let n_mun = (mu / (r2 * r2 * r2)).sqrt();
    normalize_angle_signed(PI - n_mun * t_transfer)
}

/// Finds the next Universal Time `>= now + 30.0` when the vessel-to-Mun phase angle
/// matches the Hohmann transfer phase angle in `BodyInertial` ECI coordinates.
pub fn find_transfer_ut(
    now: f64,
    mu: f64,
    vessel_pos_eci: Vec3d,
    vessel_vel_eci: Vec3d,
    mun_pos_eci: Vec3d,
    r1: f64,
    r2: f64,
) -> f64 {
    let base_now = if now.is_finite() { now } else { 0.0 };
    if !mu.is_finite()
        || mu <= 0.0
        || !r1.is_finite()
        || r1 <= 0.0
        || !r2.is_finite()
        || r2 <= 0.0
    {
        return base_now + 60.0;
    }

    let theta_vessel = vessel_pos_eci.y.atan2(vessel_pos_eci.x);
    let theta_mun = mun_pos_eci.y.atan2(mun_pos_eci.x);
    let current_phase = normalize_angle_signed(theta_mun - theta_vessel);
    let req_phase = required_phase_angle_rad(mu, r1, r2);

    let n_v_mag = (mu / (r1 * r1 * r1)).sqrt();
    let h_z = vessel_pos_eci.x * vessel_vel_eci.y - vessel_pos_eci.y * vessel_vel_eci.x;
    let n_v = if !h_z.is_finite() || h_z >= 0.0 {
        n_v_mag
    } else {
        -n_v_mag
    };
    let n_mun = (mu / (r2 * r2 * r2)).sqrt();
    let rel_rate = n_v - n_mun;

    if !rel_rate.is_finite() || rel_rate.abs() <= 1e-12 {
        return base_now + 60.0;
    }

    let two_pi = 2.0 * PI;
    let synodic_period = two_pi / rel_rate.abs();
    let delta_angle = if rel_rate > 0.0 {
        (current_phase - req_phase).rem_euclid(two_pi)
    } else {
        (req_phase - current_phase).rem_euclid(two_pi)
    };

    let mut dt = delta_angle / rel_rate.abs();
    if !dt.is_finite() || dt < 30.0 {
        let steps = ((30.0 - dt.max(0.0)) / synodic_period).ceil().max(1.0);
        dt += steps * synodic_period;
    }

    base_now + dt.max(30.0)
}

// ---------------------------------------------------------------------------
// Internal Guidance Helpers
// ---------------------------------------------------------------------------

impl MunTransferM5 {
    const BURN_COLOR_TRANSFER: u32 = 0x00FF_AAFF;
    const BURN_COLOR_CAPTURE: u32 = 0xFFAA_00FF;
    const BURN_COLOR_PE_FIX: u32 = 0x00CC_FFFF;
    const VECDRAW_WIDTH: f32 = 0.25;
    const ALIGN_GATE_RAD: f64 = 10.0 * PI / 180.0;
    const BURN_THROTTLE_GATE_RAD: f64 = 25.0 * PI / 180.0;
    const SLEW_MARGIN_S: f64 = 60.0;
    const BURN_DONE_DV_MPS: f64 = 1.0;
    const MIN_SAFE_MUN_PE_M: f64 = 20_000.0;
    const MUN_PE_ENTRY_GUARD_M: f64 = 15_000.0;
    const MAX_PLANNING_SWEEP_EVALS: usize = 24;

    fn clear_node(&mut self, ctx: &mut FlightContext) {
        if let Some(node) = self.active_node.take() {
            let _ = ctx.nodes().remove(node);
        }
    }

    fn clear_vecdraw(&mut self, ctx: &mut FlightContext) {
        if let Some(vd) = self.burn_vecdraw.take() {
            let _ = ctx.vecdraw().destroy(vd);
        }
    }

    fn cancel_warp(&mut self, ctx: &mut FlightContext) {
        if self.state.warp_active {
            let _ = ctx.warp().cancel();
            self.state.warp_active = false;
        }
        self.state.last_warp_attempt_ut = 0.0;
    }

    fn try_engage_warp(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, warp_target: f64) {
        if !tlm.ut.is_finite() || !warp_target.is_finite() {
            return;
        }
        if tlm.ut < self.state.last_warp_attempt_ut {
            self.state.last_warp_attempt_ut = 0.0;
        }
        if tlm.ut < self.state.warp_settle_until_ut - 10.0 {
            self.state.warp_settle_until_ut = 0.0;
        }
        if tlm.ut >= warp_target - 5.0 {
            return;
        }

        if self.state.warp_active {
            match ctx.warp().status() {
                Ok(status) if status.rate > 1.0 => return,
                Ok(_) => {
                    if warp_target - tlm.ut > 30.0
                        && (self.state.last_warp_attempt_ut == 0.0
                            || tlm.ut >= self.state.last_warp_attempt_ut + 2.0)
                    {
                        self.state.warp_active = false;
                    } else {
                        return;
                    }
                }
                Err(_) => return,
            }
        }

        if tlm.ut < self.state.warp_settle_until_ut {
            return;
        }
        if !tlm.current_thrust.is_finite() || tlm.current_thrust >= 1.0 {
            return;
        }
        if self.state.last_warp_attempt_ut != 0.0
            && tlm.ut < self.state.last_warp_attempt_ut + 2.0
        {
            return;
        }

        self.state.last_warp_attempt_ut = tlm.ut;
        if ctx.warp().warp_to(warp_target).is_ok() {
            self.state.warp_active = true;
        } else {
            self.state.warp_active = false;
        }
    }

    fn cleanup_handles(&mut self, ctx: &mut FlightContext) {
        self.clear_node(ctx);
        self.clear_vecdraw(ctx);
        self.cancel_warp(ctx);
    }

    fn update_burn_vecdraw(
        &mut self,
        ctx: &mut FlightContext,
        dv_eci: Vec3d,
        rgba: u32,
        label: &str,
    ) {
        let safe_vec = if dv_eci.x.is_finite() && dv_eci.y.is_finite() && dv_eci.z.is_finite() {
            dv_eci
        } else {
            Vec3d::ZERO
        };

        if let Some(ref vd) = self.burn_vecdraw {
            if vd.is_valid() {
                let _ = ctx.vecdraw().update(
                    vd,
                    VecDrawFrame::BodyInertialVessel,
                    Vec3d::ZERO,
                    safe_vec,
                    rgba,
                    true,
                );
                return;
            }
        }

        self.burn_vecdraw = None;
        if let Ok(vd) = ctx.vecdraw().create(
            VecDrawFrame::BodyInertialVessel,
            Vec3d::ZERO,
            safe_vec,
            rgba,
            Self::VECDRAW_WIDTH,
            label,
        ) {
            self.burn_vecdraw = Some(vd);
        }
    }

    fn ensure_active_node(&mut self, ctx: &mut FlightContext) -> bool {
        if let Some(ref node) = self.active_node {
            if node.is_valid() {
                return true;
            }
        }
        self.active_node = ctx.nodes().next();
        self.active_node.as_ref().is_some_and(|n| n.is_valid())
    }

    fn estimate_max_accel(tlm: &TelemetryFrame) -> f64 {
        if tlm.max_thrust.is_finite()
            && tlm.max_thrust > 1.0
            && tlm.mass.is_finite()
            && tlm.mass > 1.0
        {
            (tlm.max_thrust / tlm.mass).max(0.1)
        } else {
            10.0
        }
    }

    fn estimate_burn_lead_s(rem_dv: f64, tlm: &TelemetryFrame) -> f64 {
        let max_accel = Self::estimate_max_accel(tlm);
        if !rem_dv.is_finite() || rem_dv <= 0.0 {
            return 5.0;
        }
        (0.5 * rem_dv / max_accel).clamp(5.0, 300.0)
    }

    fn is_burn_aligned(tlm: &TelemetryFrame, burn_dir_eci: Vec3d) -> bool {
        let dir = burn_dir_eci.normalized();
        let fwd = tlm.attitude_eci.rotate_vec(Vec3d::UNIT_X).normalized();
        if dir.norm_sq() <= 1e-12 || fwd.norm_sq() <= 1e-12 {
            return false;
        }
        let dot = fwd.dot(dir).clamp(-1.0, 1.0);
        dot.acos() <= Self::BURN_THROTTLE_GATE_RAD
    }

    fn update_min_rem_dv(&mut self, rem_dv: f64) -> bool {
        let min_dv = match self.state.min_rem_dv {
            Some(prev) if prev.is_finite() => prev.min(rem_dv),
            _ => rem_dv,
        };
        self.state.min_rem_dv = Some(min_dv);
        rem_dv > min_dv + 2.0 && min_dv < 20.0
    }

    fn deploy_solar_inner(&mut self, ctx: &mut FlightContext) -> Result<usize, AbiError> {
        let parts = ctx.parts().list()?;
        let mut extended = 0usize;
        for part in &parts {
            if let Ok(module) = ctx.parts().get_module(part, "ModuleDeployableSolarPanel") {
                let res = ctx
                    .parts()
                    .do_event(&module, "Extend")
                    .or_else(|_| ctx.parts().do_event(&module, "Extend Solar Panel"));
                if res.is_ok() {
                    extended += 1;
                }
            }
        }
        self.state.solar_deployed = extended > 0;
        Ok(extended)
    }

    fn is_mun_patch_acceptable(patch: Option<OrbitPatchInfo>, target_alt_m: f64) -> bool {
        match patch {
            Some(p) if p.periapsis_m.is_finite() => {
                p.periapsis_m >= Self::MIN_SAFE_MUN_PE_M
                    && p.periapsis_m >= target_alt_m * 0.6
                    && p.periapsis_m <= target_alt_m * 3.0
            }
            _ => false,
        }
    }

    fn score_mun_patch(patch: Option<OrbitPatchInfo>, target_alt_m: f64) -> f64 {
        match patch {
            None => 1.0e15,
            Some(p) if !p.periapsis_m.is_finite() => 5.0e14,
            Some(p) if p.periapsis_m < Self::MIN_SAFE_MUN_PE_M => {
                1.0e12 + (Self::MIN_SAFE_MUN_PE_M - p.periapsis_m)
            }
            Some(p) => (p.periapsis_m - target_alt_m).abs(),
        }
    }

    fn sweep_transfer_node(
        base_ut: f64,
        base_dv: f64,
        min_ut: f64,
        target_alt_m: f64,
        initial_patch: Option<OrbitPatchInfo>,
        mut evaluate: impl FnMut(f64, f64) -> Option<OrbitPatchInfo>,
    ) -> (f64, f64, Option<OrbitPatchInfo>) {
        if Self::is_mun_patch_acceptable(initial_patch, target_alt_m) {
            return (base_ut, base_dv, initial_patch);
        }

        const DV_OFFSETS: [f64; 12] = [
            -12.0, -8.0, -4.0, -2.0, -1.0, 1.0, 2.0, 4.0, 8.0, 12.0, 16.0, -16.0,
        ];
        const UT_OFFSETS: [f64; 8] = [-15.0, 15.0, -30.0, 30.0, -45.0, 45.0, -60.0, 60.0];
        const FINE_DV_OFFSETS: [f64; 4] = [-4.0, 4.0, -8.0, 8.0];
        const WIDE_DV_OFFSETS: [f64; 4] = [-20.0, 20.0, -24.0, 24.0];

        struct SweepBest {
            ut: f64,
            dv: f64,
            patch: Option<OrbitPatchInfo>,
            score: f64,
            evals: usize,
        }

        let mut best = SweepBest {
            ut: base_ut,
            dv: base_dv,
            patch: initial_patch,
            score: Self::score_mun_patch(initial_patch, target_alt_m),
            evals: 0,
        };

        let mut try_candidate = |best: &mut SweepBest, cand_ut: f64, cand_dv: f64| {
            if best.evals >= Self::MAX_PLANNING_SWEEP_EVALS
                || !cand_ut.is_finite()
                || !cand_dv.is_finite()
                || cand_ut < min_ut
                || cand_dv <= 1.0
            {
                return;
            }
            best.evals += 1;
            let patch = evaluate(cand_ut, cand_dv);
            let score = Self::score_mun_patch(patch, target_alt_m);
            if score < best.score {
                best.score = score;
                best.ut = cand_ut;
                best.dv = cand_dv;
                best.patch = patch;
            }
        };

        for d_dv in DV_OFFSETS {
            try_candidate(&mut best, base_ut, base_dv + d_dv);
        }

        if !Self::is_mun_patch_acceptable(best.patch, target_alt_m) {
            let ut_sweep_dv = best.dv;
            for d_ut in UT_OFFSETS {
                try_candidate(&mut best, base_ut + d_ut, ut_sweep_dv);
            }
        }

        if !Self::is_mun_patch_acceptable(best.patch, target_alt_m)
            && best.evals < Self::MAX_PLANNING_SWEEP_EVALS
        {
            if (best.ut - base_ut).abs() > 1e-6 {
                let refine_ut = best.ut;
                let refine_dv = best.dv;
                for d_dv in FINE_DV_OFFSETS {
                    try_candidate(&mut best, refine_ut, refine_dv + d_dv);
                }
            } else {
                for d_dv in WIDE_DV_OFFSETS {
                    try_candidate(&mut best, base_ut, base_dv + d_dv);
                }
            }
        }

        (best.ut, best.dv, best.patch)
    }

    fn scan_mun_patches(
        &mut self,
        ctx: &mut FlightContext,
    ) -> (Option<f64>, Option<OrbitPatchInfo>) {
        let mut encounter_start_ut: Option<f64> = None;
        let mut mun_patch: Option<OrbitPatchInfo> = None;

        if let Ok(patches) = ctx.orbit().patches(0) {
            for patch in &patches {
                if self.state.mun_body_id >= 0 && patch.body_id == self.state.mun_body_id {
                    self.state.mun_encounter_detected = true;
                    if mun_patch.is_none() {
                        mun_patch = Some(*patch);
                    }
                    if encounter_start_ut.is_none() && patch.start_ut.is_finite() {
                        encounter_start_ut = Some(patch.start_ut);
                    }
                } else if patch.end_transition == OrbitEndTransition::ENCOUNTER.0 {
                    self.state.mun_encounter_detected = true;
                    if encounter_start_ut.is_none() && patch.end_ut.is_finite() {
                        encounter_start_ut = Some(patch.end_ut);
                    }
                }
            }
        }

        (encounter_start_ut, mun_patch)
    }

    fn recompute_mun_capture_dv(
        &self,
        tlm: &TelemetryFrame,
        mun_patch: Option<OrbitPatchInfo>,
    ) -> f64 {
        let mu_mun = if tlm.body_mu.is_finite() && tlm.body_mu > 0.0 {
            tlm.body_mu
        } else {
            return self.state.planned_capture_dv;
        };
        let radius_m = if tlm.body_radius.is_finite() && tlm.body_radius > 0.0 {
            tlm.body_radius
        } else {
            return self.state.planned_capture_dv;
        };

        let vis_viva = |pe_alt_m: f64, a_m: f64| -> Option<f64> {
            if !pe_alt_m.is_finite() || !a_m.is_finite() || a_m.abs() <= 1.0 {
                return None;
            }
            let r_pe = radius_m + pe_alt_m;
            if !r_pe.is_finite() || r_pe <= 0.0 {
                return None;
            }
            let v_pe_sq = mu_mun * (2.0 / r_pe - 1.0 / a_m);
            let v_circ_sq = mu_mun / r_pe;
            if !v_pe_sq.is_finite() || v_pe_sq <= 0.0 || !v_circ_sq.is_finite() || v_circ_sq <= 0.0 {
                return None;
            }
            let dv = (v_pe_sq.sqrt() - v_circ_sq.sqrt()).max(0.0);
            dv.is_finite().then_some(dv)
        };

        if let Some(dv) = vis_viva(tlm.periapsis, tlm.semi_major_axis) {
            return dv;
        }
        if let Some(patch) = mun_patch {
            if let Some(dv) = vis_viva(patch.periapsis_m, patch.semi_major_axis_m) {
                return dv;
            }
        }
        self.state.planned_capture_dv
    }

    fn fail_mission(&mut self, ctx: &mut FlightContext, cmd: &mut ControlCommand, msg: &str) {
        cmd.set_throttle(0.0);
        self.cleanup_handles(ctx);
        ctx.error(msg);
        ctx.set_status("FAILED: Mun transfer");
        self.state.phase = Phase::Failed;
    }

    fn handle_planning(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        let kerbin = match ctx.bodies().find("Kerbin").or_else(|_| ctx.bodies().current()) {
            Ok(b) => b,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Kerbin lookup failed: {e}"));
                return;
            }
        };
        let mun = match ctx.bodies().find("Mun") {
            Ok(b) => b,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Mun lookup failed: {e}"));
                return;
            }
        };

        let kerbin_info = match ctx.bodies().get_info(&kerbin) {
            Ok(info) => info,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Kerbin info failed: {e}"));
                return;
            }
        };
        if tlm.main_body_id != kerbin_info.body_id {
            self.fail_mission(
                ctx,
                cmd,
                &format!(
                    "Cannot plan Kerbin->Mun transfer from body_id={} (expected Kerbin body_id={})",
                    tlm.main_body_id, kerbin_info.body_id
                ),
            );
            return;
        }
        let mun_info = match ctx.bodies().get_info(&mun) {
            Ok(info) => info,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Mun info failed: {e}"));
                return;
            }
        };

        self.state.mun_body_id = mun_info.body_id;
        let now = if tlm.ut.is_finite() { tlm.ut } else { 0.0 };

        let vessel_state = ctx
            .orbit()
            .predict_vessel(now)
            .ok()
            .filter(|s| s.pos_eci.norm_sq() > 1.0)
            .unwrap_or(OrbitState {
                pos_eci: tlm.pos_eci,
                vel_eci: tlm.vel_eci,
            });
        let mun_state = match ctx.orbit().predict_body(&mun, now) {
            Ok(s) => s,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Mun orbit prediction failed: {e}"));
                return;
            }
        };

        let r1 = {
            let norm = vessel_state.pos_eci.norm();
            if norm.is_finite() && norm > 1.0 {
                norm
            } else if tlm.body_radius.is_finite() && tlm.body_radius > 0.0 {
                tlm.body_radius + tlm.altitude_asl.max(70_000.0)
            } else {
                kerbin_info.radius_m + 80_000.0
            }
        };
        let r2 = {
            let norm = mun_state.pos_eci.norm();
            if norm.is_finite() && norm > 1.0 {
                norm
            } else {
                12_000_000.0
            }
        };

        let (dv_dep, _dv_arr_primary, t_transfer) = hohmann_transfer_dv(kerbin_info.mu, r1, r2);
        let a_t = 0.5 * (r1 + r2);
        let v_t2 = (kerbin_info.mu * (2.0 / r2 - 1.0 / a_t)).max(0.0).sqrt();
        let v_mun_orb = (kerbin_info.mu / r2).max(0.0).sqrt();
        let v_inf = (v_t2 - v_mun_orb).abs();
        let r_pe_mun = mun_info.radius_m + self.state.target_mun_orbit_alt_m;
        let dv_cap = mun_capture_dv(mun_info.mu, r_pe_mun, v_inf);

        let transfer_ut = find_transfer_ut(
            now,
            kerbin_info.mu,
            vessel_state.pos_eci,
            vessel_state.vel_eci,
            mun_state.pos_eci,
            r1,
            r2,
        );

        self.state.planned_transfer_dv = dv_dep;
        self.state.planned_capture_dv = dv_cap;
        self.state.remaining_dv = dv_dep;
        self.state.transfer_ut = transfer_ut;
        self.state.capture_ut = transfer_ut + t_transfer;
        self.state.node_ut = transfer_ut;
        self.state.burn_start_dv = dv_dep;
        self.state.min_rem_dv = None;
        self.state.mun_encounter_detected = false;

        let _ = ctx.targets().set_body(&mun);
        self.clear_node(ctx);

        let node = match ctx.nodes().create(transfer_ut, 0.0, 0.0, dv_dep) {
            Ok(n) => n,
            Err(e) => {
                self.fail_mission(ctx, cmd, &format!("Failed to create transfer node: {e}"));
                return;
            }
        };

        let (_, initial_patch) = self.scan_mun_patches(ctx);
        let target_alt_m = self.state.target_mun_orbit_alt_m;
        let (best_ut, best_dv, _) = Self::sweep_transfer_node(
            transfer_ut,
            dv_dep,
            now + 10.0,
            target_alt_m,
            initial_patch,
            |cand_ut, cand_dv| {
                if ctx.nodes().update(&node, cand_ut, 0.0, 0.0, cand_dv).is_err() {
                    return None;
                }
                self.scan_mun_patches(ctx).1
            },
        );
        if !Self::is_mun_patch_acceptable(initial_patch, target_alt_m) {
            let _ = ctx.nodes().update(&node, best_ut, 0.0, 0.0, best_dv);
        }

        self.state.mun_encounter_detected = false;
        let (_, final_patch) = self.scan_mun_patches(ctx);

        self.state.planned_transfer_dv = best_dv;
        self.state.remaining_dv = best_dv;
        self.state.transfer_ut = best_ut;
        self.state.capture_ut = best_ut + t_transfer;
        self.state.node_ut = best_ut;
        self.state.burn_start_dv = best_dv;

        if let Ok(bv) = ctx.nodes().burn_vector(&node) {
            self.state.remaining_dv = bv.dv_eci.norm();
            self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_TRANSFER, "BURN");
        }

        self.active_node = Some(node);
        self.state.warp_active = false;
        self.state.last_warp_attempt_ut = 0.0;
        self.state.warp_settle_until_ut =
            if !tlm.current_thrust.is_finite() || tlm.current_thrust >= 1.0 {
                now + 1.0
            } else {
                0.0
            };
        if let Some(patch) = final_patch {
            ctx.info(format_args!(
                "Transfer planned: dV={best_dv:.1} m/s, cap_dV={dv_cap:.1} m/s, TMI UT={best_ut:.1}, Mun Pe={:.1} km",
                patch.periapsis_m / 1000.0
            ));
        } else {
            ctx.info(format_args!(
                "Transfer planned: dV={best_dv:.1} m/s, cap_dV={dv_cap:.1} m/s, TMI UT={best_ut:.1}, Mun Pe=none"
            ));
        }
        ctx.set_status(format_args!("WARP | TMI in {:.0}s", best_ut - now));
        self.state.phase = Phase::WarpingToTransfer;
    }
}

// ---------------------------------------------------------------------------
// Layer 2 Telecommands
// ---------------------------------------------------------------------------

#[krust::commands]
impl MunTransferM5 {
    /// Plan and begin an autonomous Kerbin -> Mun transfer to the specified lunar orbit altitude (m).
    #[krust::command]
    fn start_transfer(
        &mut self,
        ctx: &mut FlightContext,
        #[arg(default = 50_000.0)] mun_orbit_alt_m: f64,
    ) -> Result<String, String> {
        if !mun_orbit_alt_m.is_finite() || mun_orbit_alt_m < 10_000.0 {
            return Err("mun_orbit_alt_m must be finite and >= 10000.0 m".into());
        }

        self.cleanup_handles(ctx);
        self.state = MunTransferState {
            phase: Phase::Planning,
            target_mun_orbit_alt_m: mun_orbit_alt_m,
            ..MunTransferState::default()
        };

        ctx.info(format_args!(
            "MunTransferM5 starting transfer for {:.1} km Mun orbit.",
            mun_orbit_alt_m / 1000.0
        ));
        ctx.set_status("PLANNING: Mun transfer");
        Ok(format!(
            "OK: Mun transfer queued (target_alt={:.1} km)",
            mun_orbit_alt_m / 1000.0
        ))
    }

    /// Return current transfer phase, encounter status, remaining Δv, solar deployment, and warp state.
    #[krust::command]
    fn mun_status(&mut self, ctx: &mut FlightContext) -> Result<String, String> {
        let warp_rate = ctx.warp().status().map(|w| w.rate).unwrap_or(1.0);
        Ok(format!(
            "phase={:?} alt_km={:.1} transfer_dv={:.1} capture_dv={:.1} rem_dv={:.1} transfer_ut={:.1} capture_ut={:.1} encounter={} solar={} warp={} warp_rate={:.0}",
            self.state.phase,
            self.state.target_mun_orbit_alt_m / 1000.0,
            self.state.planned_transfer_dv,
            self.state.planned_capture_dv,
            self.state.remaining_dv,
            self.state.transfer_ut,
            self.state.capture_ut,
            self.state.mun_encounter_detected,
            self.state.solar_deployed,
            self.state.warp_active,
            warp_rate
        ))
    }

    /// Extend all deployable solar panels on the vessel via PartModule reflection.
    #[krust::command]
    fn deploy_solar(&mut self, ctx: &mut FlightContext) -> Result<String, String> {
        match self.deploy_solar_inner(ctx) {
            Ok(count) => {
                ctx.info(format_args!("Extended {count} solar panel(s)."));
                Ok(format!("OK: extended {count} solar panel(s)"))
            }
            Err(e) => Err(format!("Failed to deploy solar panels: {e}")),
        }
    }
}

// ---------------------------------------------------------------------------
// FlightSoftware Implementation
// ---------------------------------------------------------------------------

#[krust::app(commands)]
impl FlightSoftware for MunTransferM5 {
    type State = MunTransferState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("MunTransferM5 ready. Commands: start_transfer, mun_status, deploy_solar");
        ctx.set_status("IDLE: MunTransferM5 ready");
        Self {
            state: MunTransferState::default(),
            active_node: None,
            burn_vecdraw: None,
        }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        match self.state.phase {
            Phase::Idle => {
                if tlm.tick_count % 50 == 0 {
                    ctx.set_status("IDLE: awaiting start_transfer");
                }
            }

            Phase::Planning => {
                self.handle_planning(ctx, tlm, cmd);
            }

            Phase::WarpingToTransfer => {
                if !self.ensure_active_node(ctx) {
                    self.fail_mission(ctx, cmd, "Transfer maneuver node lost during warp");
                    return;
                }
                let bv = {
                    let node = self.active_node.as_ref().unwrap();
                    ctx.nodes().burn_vector(node)
                };
                if let Ok(bv) = bv {
                    self.state.remaining_dv = bv.dv_eci.norm();
                    self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_TRANSFER, "BURN");
                }

                let lead_s = Self::estimate_burn_lead_s(self.state.remaining_dv, tlm);
                let warp_target = self.state.transfer_ut - lead_s - Self::SLEW_MARGIN_S;
                if tlm.ut >= warp_target {
                    self.cancel_warp(ctx);
                    self.state.phase = Phase::AligningTransfer;
                    ctx.set_status("ALIGNING: Transfer burn");
                } else {
                    self.try_engage_warp(ctx, tlm, warp_target);
                    ctx.set_status(format_args!(
                        "WARP | TMI in {:.0}s",
                        (self.state.transfer_ut - tlm.ut).max(0.0)
                    ));
                }
            }

            Phase::AligningTransfer => {
                if !self.ensure_active_node(ctx) {
                    self.fail_mission(ctx, cmd, "Transfer maneuver node lost during alignment");
                    return;
                }
                let bv = {
                    let node = self.active_node.as_ref().unwrap();
                    match ctx.nodes().burn_vector(node) {
                        Ok(bv) => bv,
                        Err(e) => {
                            self.fail_mission(ctx, cmd, &format!("Burn vector query failed: {e}"));
                            return;
                        }
                    }
                };
                let rem_dv = bv.dv_eci.norm();
                self.state.remaining_dv = rem_dv;
                self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_TRANSFER, "BURN");

                cmd.steer_vector_eci(bv.dv_eci, tlm);
                cmd.set_throttle(0.0);

                let lead_s = Self::estimate_burn_lead_s(rem_dv, tlm);
                let aligned = tlm.steering_error_rad.is_finite()
                    && tlm.steering_error_rad <= Self::ALIGN_GATE_RAD;

                if tlm.ut >= self.state.transfer_ut - lead_s
                    && (aligned || tlm.ut >= self.state.transfer_ut)
                {
                    self.state.burn_start_dv = rem_dv;
                    self.state.min_rem_dv = Some(rem_dv);
                    self.state.phase = Phase::BurningTransfer;
                    ctx.set_status("BURN: Transfer");
                } else {
                    ctx.set_status(format_args!(
                        "ALIGN TMI | Err {:.1} deg | T-{:.0}s",
                        tlm.steering_error_rad.to_degrees(),
                        (self.state.transfer_ut - tlm.ut).max(0.0)
                    ));
                }
            }

            Phase::BurningTransfer => {
                if !self.ensure_active_node(ctx) {
                    self.fail_mission(ctx, cmd, "Transfer maneuver node lost during burn");
                    return;
                }
                let bv = {
                    let node = self.active_node.as_ref().unwrap();
                    match ctx.nodes().burn_vector(node) {
                        Ok(bv) => bv,
                        Err(e) => {
                            self.fail_mission(ctx, cmd, &format!("Burn vector query failed: {e}"));
                            return;
                        }
                    }
                };
                let rem_dv = bv.dv_eci.norm();
                self.state.remaining_dv = rem_dv;
                let overshoot_cutoff = self.update_min_rem_dv(rem_dv);

                if rem_dv <= Self::BURN_DONE_DV_MPS || overshoot_cutoff {
                    cmd.set_throttle(0.0);
                    self.clear_node(ctx);
                    self.clear_vecdraw(ctx);
                    self.state.remaining_dv = 0.0;
                    self.state.min_rem_dv = None;
                    if let Err(e) = self.deploy_solar_inner(ctx) {
                        ctx.warn(format_args!("Post-TMI solar deployment skipped: {e}"));
                    }
                    self.state.mun_encounter_detected = false;
                    let _ = self.scan_mun_patches(ctx);
                    if !self.state.mun_encounter_detected {
                        ctx.warn("Transfer burn complete, but no Mun encounter detected in conic patches.");
                        self.fail_mission(ctx, cmd, "No Mun encounter detected after transfer burn");
                        return;
                    }
                    self.state.warp_active = false;
                    self.state.last_warp_attempt_ut = 0.0;
                    self.state.warp_settle_until_ut = if tlm.ut.is_finite() {
                        tlm.ut + 1.0
                    } else {
                        0.0
                    };
                    self.state.phase = Phase::WarpingToMunPe;
                    ctx.info("Transfer burn complete; coasting to Mun encounter.");
                    ctx.set_status("COAST: En route to Mun");
                } else {
                    let dir = bv.dv_eci.normalized_or(krust::math::orb_prograde_eci(tlm));
                    cmd.steer_vector_eci(dir, tlm);
                    self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_TRANSFER, "BURN");
                    if Self::is_burn_aligned(tlm, dir) {
                        let thr = (rem_dv / 15.0).clamp(0.05, 1.0) as f32;
                        cmd.set_throttle(thr);
                        ctx.set_status(format_args!("BURN TMI | dV {:.1} m/s", rem_dv));
                    } else {
                        cmd.set_throttle(0.0);
                        ctx.set_status(format_args!("SLEW TMI | dV {:.1} m/s", rem_dv));
                    }
                }
            }

            Phase::WarpingToMunPe => {
                let (encounter_start_ut, mun_patch) = self.scan_mun_patches(ctx);
                let in_mun_soi =
                    self.state.mun_body_id >= 0 && tlm.main_body_id == self.state.mun_body_id;

                if !in_mun_soi {
                    if let Some(enc_ut) = encounter_start_ut {
                        let soi_warp_target = enc_ut - Self::SLEW_MARGIN_S;
                        if tlm.ut >= soi_warp_target {
                            self.cancel_warp(ctx);
                            ctx.set_status(format_args!(
                                "COAST | Mun SOI in {:.0}s",
                                (enc_ut - tlm.ut).max(0.0)
                            ));
                        } else {
                            self.try_engage_warp(ctx, tlm, soi_warp_target);
                            ctx.set_status(format_args!(
                                "WARP | Mun SOI in {:.0}s",
                                (enc_ut - tlm.ut).max(0.0)
                            ));
                        }
                    } else {
                        self.cancel_warp(ctx);
                        ctx.set_status("COAST: Searching Mun encounter");
                    }
                } else {
                    if !tlm.periapsis.is_finite() || tlm.periapsis < Self::MUN_PE_ENTRY_GUARD_M {
                        self.cancel_warp(ctx);
                        let _ = self.ensure_active_node(ctx);
                        self.clear_node(ctx);
                        self.clear_vecdraw(ctx);
                        let pe_km = if tlm.periapsis.is_finite() {
                            tlm.periapsis / 1000.0
                        } else {
                            f64::NAN
                        };
                        ctx.warn(format_args!(
                            "Unsafe Mun periapsis ({pe_km:.1} km < 15.0 km); cancelling warp for Pe correction burn."
                        ));
                        self.state.phase = Phase::CorrectingMunPe;
                        ctx.set_status(format_args!("CORRECT PE | {pe_km:.1} km"));
                        return;
                    }

                    let capture_ut = if tlm.time_to_pe.is_finite() && tlm.time_to_pe > 0.0 {
                        tlm.ut + tlm.time_to_pe
                    } else {
                        self.state.capture_ut.max(tlm.ut + 1.0)
                    };
                    self.state.capture_ut = capture_ut;

                    let dv_cap = self.recompute_mun_capture_dv(tlm, mun_patch);
                    self.state.planned_capture_dv = dv_cap;

                    if !self.ensure_active_node(ctx) {
                        self.cancel_warp(ctx);
                        match ctx.nodes().create(capture_ut, 0.0, 0.0, -dv_cap) {
                            Ok(node) => {
                                self.state.node_ut = capture_ut;
                                if let Ok(bv) = ctx.nodes().burn_vector(&node) {
                                    self.state.remaining_dv = bv.dv_eci.norm();
                                    self.update_burn_vecdraw(
                                        ctx,
                                        bv.dv_eci,
                                        Self::BURN_COLOR_CAPTURE,
                                        "CAPTURE",
                                    );
                                }
                                self.active_node = Some(node);
                            }
                            Err(e) => {
                                self.fail_mission(
                                    ctx,
                                    cmd,
                                    &format!("Failed to create capture node: {e}"),
                                );
                                return;
                            }
                        }
                    } else {
                        if (capture_ut - self.state.node_ut).abs() > 1.0 {
                            let update_res = {
                                let node = self.active_node.as_ref().unwrap();
                                ctx.nodes().update(node, capture_ut, 0.0, 0.0, -dv_cap)
                            };
                            if update_res.is_ok() {
                                self.state.node_ut = capture_ut;
                            }
                        }
                        let bv = {
                            let node = self.active_node.as_ref().unwrap();
                            ctx.nodes().burn_vector(node)
                        };
                        if let Ok(bv) = bv {
                            self.state.remaining_dv = bv.dv_eci.norm();
                            self.update_burn_vecdraw(
                                ctx,
                                bv.dv_eci,
                                Self::BURN_COLOR_CAPTURE,
                                "CAPTURE",
                            );
                        }
                    }

                    let lead_s = Self::estimate_burn_lead_s(self.state.remaining_dv, tlm);
                    let warp_target = capture_ut - lead_s - Self::SLEW_MARGIN_S;
                    if tlm.ut >= warp_target {
                        self.cancel_warp(ctx);
                        self.state.phase = Phase::AligningCapture;
                        ctx.set_status("ALIGNING: Mun capture");
                    } else {
                        self.try_engage_warp(ctx, tlm, warp_target);
                        ctx.set_status(format_args!(
                            "WARP | Mun Pe in {:.0}s",
                            (capture_ut - tlm.ut).max(0.0)
                        ));
                    }
                }
            }

            Phase::CorrectingMunPe => {
                self.cancel_warp(ctx);
                let in_mun_soi =
                    self.state.mun_body_id >= 0 && tlm.main_body_id == self.state.mun_body_id;
                if !in_mun_soi {
                    cmd.set_throttle(0.0);
                    self.clear_vecdraw(ctx);
                    self.state.phase = Phase::WarpingToMunPe;
                    ctx.set_status("COAST: Outside Mun SOI");
                    return;
                }

                let target_pe = (self.state.target_mun_orbit_alt_m * 0.8).max(25_000.0);
                if tlm.periapsis.is_finite() && tlm.periapsis >= target_pe {
                    cmd.set_throttle(0.0);
                    self.clear_vecdraw(ctx);
                    self.state.warp_active = false;
                    self.state.last_warp_attempt_ut = 0.0;
                    self.state.warp_settle_until_ut = if tlm.ut.is_finite() {
                        tlm.ut + 1.0
                    } else {
                        0.0
                    };
                    self.state.phase = Phase::WarpingToMunPe;
                    ctx.info(format_args!(
                        "Mun Pe corrected to {:.1} km; resuming Mun Pe coast.",
                        tlm.periapsis / 1000.0
                    ));
                    ctx.set_status(format_args!(
                        "COAST | Mun Pe {:.1} km",
                        tlm.periapsis / 1000.0
                    ));
                    return;
                }

                let r = tlm.pos_eci;
                let v = tlm.vel_eci;
                let r_hat = r.normalized_or(Vec3d::UNIT_X);
                let h = r.cross(v);
                let n_hat = if h.norm() > 1e-3 {
                    h.normalized()
                } else if r_hat.z.abs() < 0.9 {
                    Vec3d::UNIT_Z
                } else {
                    Vec3d::UNIT_Y
                };
                let t_hat = n_hat.cross(r_hat).normalized();

                self.update_burn_vecdraw(ctx, t_hat * 10.0, Self::BURN_COLOR_PE_FIX, "PE_FIX");
                cmd.steer_vector_eci(t_hat, tlm);

                let pe_km = if tlm.periapsis.is_finite() {
                    tlm.periapsis / 1000.0
                } else {
                    f64::NAN
                };
                let emergency_low = tlm.altitude_asl.is_finite() && tlm.altitude_asl < 25_000.0;
                if emergency_low {
                    cmd.set_throttle(1.0);
                    ctx.set_status(format_args!(
                        "EMERG PE | Pe {pe_km:.1} km | Alt {:.1} km",
                        tlm.altitude_asl / 1000.0
                    ));
                } else if Self::is_burn_aligned(tlm, t_hat) {
                    let pe_err = if tlm.periapsis.is_finite() {
                        (target_pe - tlm.periapsis).max(0.0)
                    } else {
                        100_000.0
                    };
                    let thr = (pe_err / 100_000.0).clamp(0.05, 0.5) as f32;
                    cmd.set_throttle(thr);
                    ctx.set_status(format_args!(
                        "BURN PE | {pe_km:.1} -> {:.1} km",
                        target_pe / 1000.0
                    ));
                } else {
                    cmd.set_throttle(0.0);
                    ctx.set_status(format_args!(
                        "SLEW PE | {pe_km:.1} -> {:.1} km",
                        target_pe / 1000.0
                    ));
                }
            }

            Phase::AligningCapture => {
                if !self.ensure_active_node(ctx) {
                    self.fail_mission(ctx, cmd, "Capture maneuver node lost during alignment");
                    return;
                }
                let bv = {
                    let node = self.active_node.as_ref().unwrap();
                    match ctx.nodes().burn_vector(node) {
                        Ok(bv) => bv,
                        Err(e) => {
                            self.fail_mission(ctx, cmd, &format!("Burn vector query failed: {e}"));
                            return;
                        }
                    }
                };
                let rem_dv = bv.dv_eci.norm();
                self.state.remaining_dv = rem_dv;
                self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_CAPTURE, "CAPTURE");

                cmd.steer_vector_eci(bv.dv_eci, tlm);
                cmd.set_throttle(0.0);

                let lead_s = Self::estimate_burn_lead_s(rem_dv, tlm);
                let aligned = tlm.steering_error_rad.is_finite()
                    && tlm.steering_error_rad <= Self::ALIGN_GATE_RAD;

                if tlm.ut >= self.state.capture_ut - lead_s
                    && (aligned || tlm.ut >= self.state.capture_ut)
                {
                    self.state.burn_start_dv = rem_dv;
                    self.state.min_rem_dv = Some(rem_dv);
                    self.state.phase = Phase::BurningCapture;
                    ctx.set_status("BURN: Mun capture");
                } else {
                    ctx.set_status(format_args!(
                        "ALIGN CAP | Err {:.1} deg | T-{:.0}s",
                        tlm.steering_error_rad.to_degrees(),
                        (self.state.capture_ut - tlm.ut).max(0.0)
                    ));
                }
            }

            Phase::BurningCapture => {
                if !self.ensure_active_node(ctx) {
                    self.fail_mission(ctx, cmd, "Capture maneuver node lost during burn");
                    return;
                }
                let bv = {
                    let node = self.active_node.as_ref().unwrap();
                    match ctx.nodes().burn_vector(node) {
                        Ok(bv) => bv,
                        Err(e) => {
                            self.fail_mission(ctx, cmd, &format!("Burn vector query failed: {e}"));
                            return;
                        }
                    }
                };
                let rem_dv = bv.dv_eci.norm();
                self.state.remaining_dv = rem_dv;
                let overshoot_cutoff = self.update_min_rem_dv(rem_dv);

                let in_mun_soi =
                    self.state.mun_body_id >= 0 && tlm.main_body_id == self.state.mun_body_id;
                let circularized = in_mun_soi
                    && tlm.eccentricity.is_finite()
                    && tlm.eccentricity >= 0.0
                    && tlm.eccentricity < 0.1
                    && tlm.periapsis.is_finite()
                    && tlm.periapsis > 5_000.0;

                if rem_dv <= Self::BURN_DONE_DV_MPS || circularized || overshoot_cutoff {
                    cmd.set_throttle(0.0);
                    self.clear_node(ctx);
                    self.clear_vecdraw(ctx);
                    self.state.remaining_dv = 0.0;
                    self.state.min_rem_dv = None;
                    self.state.phase = Phase::Complete;
                    ctx.hud("Mun orbit achieved!", 5.0);
                    ctx.info("Mun orbit insertion complete.");
                    ctx.set_status("COMPLETE: Mun Orbit");
                } else {
                    let dir = bv
                        .dv_eci
                        .normalized_or(krust::math::orb_retrograde_eci(tlm));
                    cmd.steer_vector_eci(dir, tlm);
                    self.update_burn_vecdraw(ctx, bv.dv_eci, Self::BURN_COLOR_CAPTURE, "CAPTURE");
                    if Self::is_burn_aligned(tlm, dir) {
                        let thr = (rem_dv / 15.0).clamp(0.05, 1.0) as f32;
                        cmd.set_throttle(thr);
                        ctx.set_status(format_args!("BURN CAP | dV {:.1} m/s", rem_dv));
                    } else {
                        cmd.set_throttle(0.0);
                        ctx.set_status(format_args!("SLEW CAP | dV {:.1} m/s", rem_dv));
                    }
                }
            }

            Phase::Complete => {
                self.cleanup_handles(ctx);
                if tlm.tick_count % 50 == 0 {
                    ctx.set_status("COMPLETE: Mun Orbit");
                }
            }

            Phase::Failed => {
                self.cleanup_handles(ctx);
            }
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        self.cleanup_handles(ctx);
        self.state.phase = Phase::Failed;
        ctx.warn(format_args!(
            "MunTransferM5 aborted ({reason}); cleaned up handles and falling back to host abort."
        ));
        ctx.set_status("ABORTED: Safe shutdown");
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, mut state: Self::State) -> Self {
        state.warp_active = false;
        state.warp_settle_until_ut = 0.0;
        state.last_warp_attempt_ut = 0.0;
        let active_node = match state.phase {
            Phase::WarpingToTransfer
            | Phase::AligningTransfer
            | Phase::BurningTransfer
            | Phase::WarpingToMunPe
            | Phase::AligningCapture
            | Phase::BurningCapture => ctx.nodes().next(),
            _ => None,
        };
        ctx.info("MunTransferM5 restored from saved state.");
        Self {
            state,
            active_node,
            burn_vecdraw: None,
        }
    }
}

// ---------------------------------------------------------------------------
// Unit & MockWorld Integration Tests
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use krust::{MockBody, MockPart, MockPartModule, MockTarget, MockWarpCall, PartInfo};

    const KERBIN_MU: f64 = 3.5316e12;
    const KERBIN_RADIUS_M: f64 = 600_000.0;
    const MUN_MU: f64 = 6.5138398e10;
    const MUN_RADIUS_M: f64 = 200_000.0;
    const MUN_SMA_M: f64 = 12_000_000.0;

    fn setup_mock_world(mock: &mut MockFlightContext) {
        let mut kerbin_info = BodyInfo::default();
        kerbin_info.mu = KERBIN_MU;
        kerbin_info.radius_m = KERBIN_RADIUS_M;
        kerbin_info.atm_height_m = 70_000.0;
        kerbin_info.soi_radius_m = 84_159_286.0;
        kerbin_info.body_id = 1;
        kerbin_info.parent_body_id = 0;

        let mut mun_info = BodyInfo::default();
        mun_info.mu = MUN_MU;
        mun_info.radius_m = MUN_RADIUS_M;
        mun_info.soi_radius_m = 2_429_559.0;
        mun_info.body_id = 2;
        mun_info.parent_body_id = 1;

        let kerbin_v = (KERBIN_MU / 680_000.0).sqrt();
        let mun_v = (KERBIN_MU / MUN_SMA_M).sqrt();
        // Put Mun at +115 deg ahead of vessel at +X so phase window is ~5 deg away (> 30s).
        let mun_angle = 115.0_f64.to_radians();
        let mun_pos = Vec3d::new(MUN_SMA_M * mun_angle.cos(), MUN_SMA_M * mun_angle.sin(), 0.0);
        let mun_vel = Vec3d::new(-mun_v * mun_angle.sin(), mun_v * mun_angle.cos(), 0.0);

        let world = mock.mock_world_mut();
        world.add_body(MockBody::new("Kerbin", kerbin_info));
        world.add_body(MockBody::new("Mun", mun_info).with_orbit(mun_pos, mun_vel));
        world.set_current_body("Kerbin");
        world.set_vessel_orbit(Vec3d::new(680_000.0, 0.0, 0.0), Vec3d::new(0.0, kerbin_v, 0.0));

        let mut enc_patch = OrbitPatchInfo::default();
        enc_patch.body_id = 1;
        enc_patch.end_transition = OrbitEndTransition::ENCOUNTER.0;
        enc_patch.start_ut = 100.0;
        enc_patch.end_ut = 26_785.0;

        let mut mun_patch = OrbitPatchInfo::default();
        mun_patch.body_id = 2;
        mun_patch.periapsis_m = 50_000.0;
        mun_patch.semi_major_axis_m = -180_000.0;
        mun_patch.start_ut = 26_785.0;
        mun_patch.end_ut = 28_785.0;

        world.set_vessel_patches(vec![enc_patch, mun_patch]);

        let solar_mod = MockPartModule::new()
            .with_event("Extend")
            .with_event("Retract");
        let solar_part = MockPart::new("solar_1", PartInfo::default())
            .with_module("ModuleDeployableSolarPanel", solar_mod);
        world.add_part(solar_part);
    }

    fn base_tlm(ut: f64, tick_count: u32) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::new();
        tlm.tick_count = tick_count;
        tlm.ut = ut;
        tlm.dt = 0.02;
        tlm.main_body_id = 1;
        tlm.body_mu = KERBIN_MU;
        tlm.body_radius = KERBIN_RADIUS_M;
        tlm.altitude_asl = 80_000.0;
        tlm.pos_eci = Vec3d::new(680_000.0, 0.0, 0.0);
        tlm.vel_eci = Vec3d::new(0.0, 2278.9, 0.0);
        tlm.mass = 5_000.0;
        tlm.max_thrust = 60_000.0;
        tlm.situation = Situation::Orbiting;
        tlm.attitude_eci = Quatd::IDENTITY;
        tlm.steering_error_rad = 0.01;
        tlm
    }

    #[test]
    fn hohmann_math_kerbin_to_mun_matches_physics() {
        let (dv_dep, _dv_arr, t_trans) =
            hohmann_transfer_dv(KERBIN_MU, 680_000.0, MUN_SMA_M);
        assert!(
            (dv_dep - 856.355).abs() < 0.1,
            "expected ~856.355 m/s for 80 km -> Mun, got {dv_dep}"
        );
        assert!(
            (t_trans - 26_686.9).abs() < 200.0,
            "expected ~26686.9 s for 80 km -> Mun, got {t_trans}"
        );

        let a_t = 0.5 * (680_000.0 + MUN_SMA_M);
        let v_t2 = (KERBIN_MU * (2.0 / MUN_SMA_M - 1.0 / a_t)).sqrt();
        let v_mun = (KERBIN_MU / MUN_SMA_M).sqrt();
        let v_inf = (v_t2 - v_mun).abs();
        let dv_cap = mun_capture_dv(MUN_MU, MUN_RADIUS_M + 50_000.0, v_inf);
        assert!((dv_cap - 298.3).abs() < 2.0, "expected ~298 m/s, got {dv_cap}");

        let phase_deg = required_phase_angle_rad(KERBIN_MU, 680_000.0, MUN_SMA_M).to_degrees();
        assert!((phase_deg - 110.9).abs() < 1.0, "expected ~110.9 deg, got {phase_deg}");

        let kerbin_v = (KERBIN_MU / 680_000.0).sqrt();
        let ut = find_transfer_ut(
            100.0,
            KERBIN_MU,
            Vec3d::new(680_000.0, 0.0, 0.0),
            Vec3d::new(0.0, kerbin_v, 0.0),
            Vec3d::new(
                MUN_SMA_M * 115.0_f64.to_radians().cos(),
                MUN_SMA_M * 115.0_f64.to_radians().sin(),
                0.0,
            ),
            680_000.0,
            MUN_SMA_M,
        );
        assert!(ut >= 130.0);

        // #31: Retrograde vessel orbit (h_z < 0) converges to required phase angle
        let mun_angle_retro = 100.0_f64.to_radians();
        let ut_retro = find_transfer_ut(
            100.0,
            KERBIN_MU,
            Vec3d::new(680_000.0, 0.0, 0.0),
            Vec3d::new(0.0, -kerbin_v, 0.0),
            Vec3d::new(
                MUN_SMA_M * mun_angle_retro.cos(),
                MUN_SMA_M * mun_angle_retro.sin(),
                0.0,
            ),
            680_000.0,
            MUN_SMA_M,
        );
        assert!(ut_retro >= 130.0);
        let dt_retro = ut_retro - 100.0;
        let n_v_retro = -(KERBIN_MU / 680_000.0_f64.powi(3)).sqrt();
        let n_m = (KERBIN_MU / MUN_SMA_M.powi(3)).sqrt();
        let phase_at_burn = normalize_angle_signed((mun_angle_retro + n_m * dt_retro) - (n_v_retro * dt_retro));
        let req_phase = required_phase_angle_rad(KERBIN_MU, 680_000.0, MUN_SMA_M);
        assert!(
            normalize_angle_signed(phase_at_burn - req_phase).abs() < 1e-6,
            "retrograde phase mismatch: got {phase_at_burn}, expected {req_phase}"
        );
    }

    #[test]
    fn full_mun_transfer_mission_lifecycle_and_zero_leaked_handles() {
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        let mut app = MunTransferM5::init(mock.ctx());
        assert_eq!(app.state().phase, Phase::Idle);

        // Reject invalid target altitude
        assert!(app.start_transfer(mock.ctx(), 5_000.0).is_err());
        assert!(app.start_transfer(mock.ctx(), f64::NAN).is_err());

        // Start transfer
        let reply = app.start_transfer(mock.ctx(), 50_000.0).unwrap();
        assert!(reply.contains("50.0 km"));
        assert_eq!(app.state().phase, Phase::Planning);

        // 1. Planning -> WarpingToTransfer
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(100.0, 0), &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToTransfer);
        assert!(app.state().mun_encounter_detected);
        assert_eq!(mock.mock_world().active_nodes().count(), 1);
        assert_eq!(mock.mock_world().vecdraws.len(), 1);
        assert!(!mock.mock_world().vecdraws[0].destroyed);
        assert!(matches!(mock.mock_world().target, Some(MockTarget::Body(1))));

        // 2. WarpingToTransfer issues WarpTo with lead_s + 60s slew margin
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(101.0, 1), &mut cmd);
        assert!(app.state().warp_active);
        let transfer_ut = app.state().transfer_ut;
        let expected_lead = MunTransferM5::estimate_burn_lead_s(
            app.state().remaining_dv,
            &base_tlm(101.0, 1),
        );
        assert!(expected_lead > 30.0, "expected uncapped half-lead > 30s, got {expected_lead}");
        assert!(mock
            .mock_world()
            .warp_calls
            .iter()
            .any(|c| matches!(c, MockWarpCall::WarpTo { target_ut } if (*target_ut - (transfer_ut - expected_lead - 60.0)).abs() < 1e-3)));

        // 3. Reached warp_target -> cancels warp and transitions to AligningTransfer
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut - expected_lead - 59.0, 2), &mut cmd);
        assert_eq!(app.state().phase, Phase::AligningTransfer);
        assert!(!app.state().warp_active);
        assert!(mock
            .mock_world()
            .warp_calls
            .contains(&MockWarpCall::Cancel));

        // 4. AligningTransfer steers with throttle = 0
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut - expected_lead - 30.0, 3), &mut cmd);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_eq!(cmd.throttle, 0.0);

        // 5. Enter burn window -> BurningTransfer (unaligned attitude gates throttle to 0)
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut - 1.0, 4), &mut cmd);
        assert_eq!(app.state().phase, Phase::BurningTransfer);

        let mut tlm_unaligned = base_tlm(transfer_ut, 5);
        tlm_unaligned.attitude_eci = Quatd::from_axis_angle(Vec3d::UNIT_Z, 45.0_f64.to_radians());
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_unaligned, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);

        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 0.5, 6), &mut cmd);
        assert!(cmd.throttle > 0.05);

        // 6. Transfer burn completes -> removes node, destroys vecdraw, deploys solar, enters WarpingToMunPe
        mock.ctx().mock_set_node_burn_vector(
            app.active_node.as_ref().unwrap(),
            Vec3d::new(0.4, 0.0, 0.0),
            transfer_ut,
        );
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 10.0, 7), &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);
        assert_eq!(cmd.throttle, 0.0);
        assert!(app.state().solar_deployed);
        assert_eq!(
            mock.mock_world().parts[0].modules["ModuleDeployableSolarPanel"].events_triggered,
            vec!["Extend".to_string()]
        );
        assert_eq!(mock.mock_world().active_nodes().count(), 0);
        assert!(mock.mock_world().vecdraws[0].destroyed);

        // 7. WarpingToMunPe while still in Kerbin SOI does NOT create capture node; warps to Mun SOI start - 60s
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 20.0, 8), &mut cmd);
        assert_eq!(mock.mock_world().active_nodes().count(), 0);
        assert_eq!(mock.mock_world().vecdraws.len(), 1);
        assert!(app.state().warp_active);
        assert!(mock
            .mock_world()
            .warp_calls
            .iter()
            .any(|c| matches!(c, MockWarpCall::WarpTo { target_ut } if (*target_ut - (26_785.0 - 60.0)).abs() < 1e-3)));

        // 8. Enter Mun SOI (well before Pe) -> cancels SOI warp, creates capture node at tlm.ut + time_to_pe, warps to Pe
        let mut tlm_mun = base_tlm(26_790.0, 9);
        tlm_mun.main_body_id = 2;
        tlm_mun.body_mu = MUN_MU;
        tlm_mun.body_radius = MUN_RADIUS_M;
        tlm_mun.periapsis = 50_000.0;
        tlm_mun.semi_major_axis = -180_000.0;
        tlm_mun.time_to_pe = 1_000.0;
        tlm_mun.eccentricity = 1.4;
        tlm_mun.attitude_eci = Quatd::from_axis_angle(Vec3d::UNIT_Z, PI);
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);
        assert_eq!(mock.mock_world().active_nodes().count(), 1);
        assert_eq!(mock.mock_world().vecdraws.len(), 2);
        assert!((app.state().capture_ut - 27_790.0).abs() < 1e-3);
        assert!((app.state().node_ut - 27_790.0).abs() < 1e-3);
        assert!(app.state().warp_active);

        // Shift time_to_pe by > 1s -> updates capture node UT
        tlm_mun.ut = 26_800.0;
        tlm_mun.tick_count = 10;
        tlm_mun.time_to_pe = 995.0; // capture_ut = 27_795.0 (delta = 5s > 1s)
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        let capture_ut = app.state().capture_ut;
        assert!((capture_ut - 27_795.0).abs() < 1e-3);
        assert!((app.state().node_ut - 27_795.0).abs() < 1e-3);
        assert!((mock.mock_world().active_nodes().next().unwrap().ut - 27_795.0).abs() < 1e-3);

        // Arrive at capture warp target -> AligningCapture
        tlm_mun.ut = capture_ut - 19.0;
        tlm_mun.tick_count = 11;
        tlm_mun.time_to_pe = 19.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::AligningCapture);

        // 9. AligningCapture -> BurningCapture -> Complete (requires periapsis > 5_000 m)
        tlm_mun.ut = capture_ut - 1.0;
        tlm_mun.tick_count = 12;
        tlm_mun.time_to_pe = 1.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::BurningCapture);

        tlm_mun.ut = capture_ut;
        tlm_mun.tick_count = 13;
        tlm_mun.time_to_pe = 0.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert!(cmd.throttle > 0.05);

        // Low periapsis (< 5000 m) with ecc < 0.1 must NOT declare Complete
        tlm_mun.ut = capture_ut + 2.0;
        tlm_mun.tick_count = 14;
        tlm_mun.eccentricity = 0.05;
        tlm_mun.periapsis = 2_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::BurningCapture);

        mock.ctx().mock_set_node_burn_vector(
            app.active_node.as_ref().unwrap(),
            Vec3d::new(-0.2, 0.0, 0.0),
            capture_ut,
        );
        tlm_mun.ut = capture_ut + 5.0;
        tlm_mun.tick_count = 15;
        tlm_mun.eccentricity = 0.02;
        tlm_mun.periapsis = 50_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::Complete);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(mock.mock_world().active_nodes().count(), 0);
        assert!(mock.mock_world().vecdraws[1].destroyed);
        assert_eq!(mock.live_handle_count(), 0);

        let status = app.mun_status(mock.ctx()).unwrap();
        assert!(status.contains("phase=Complete"));
        assert!(status.contains("solar=true"));
        assert!(status.contains("encounter=true"));
        assert_eq!(mock.live_handle_count(), 0);
    }

    #[test]
    fn edge_cases_solar_zero_panels_planning_guard_overshoot_and_restore() {
        // 1. deploy_solar with 0 solar panels keeps solar_deployed == false
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        mock.mock_world_mut().parts.clear();
        let mut app = MunTransferM5::init(mock.ctx());
        let reply = app.deploy_solar(mock.ctx()).unwrap();
        assert!(reply.contains("0 solar panel"));
        assert!(!app.state().solar_deployed);

        // 2. handle_planning outside Kerbin SOI fails cleanly
        app.start_transfer(mock.ctx(), 50_000.0).unwrap();
        let mut wrong_body = base_tlm(100.0, 0);
        wrong_body.main_body_id = 2;
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &wrong_body, &mut cmd);
        assert_eq!(app.state().phase, Phase::Failed);

        // 3. BurningTransfer with no encounter fails cleanly; overshoot cutoff cuts burn
        let mut mock2 = MockFlightContext::new();
        setup_mock_world(&mut mock2);
        let mut app2 = MunTransferM5::init(mock2.ctx());
        app2.start_transfer(mock2.ctx(), 50_000.0).unwrap();
        app2.tick(mock2.ctx(), &base_tlm(100.0, 0), &mut cmd);
        let transfer_ut = app2.state().transfer_ut;
        app2.tick(mock2.ctx(), &base_tlm(transfer_ut - 1.0, 1), &mut cmd);
        app2.tick(mock2.ctx(), &base_tlm(transfer_ut - 0.5, 2), &mut cmd);
        assert_eq!(app2.state().phase, Phase::BurningTransfer);

        // Drive min_rem_dv down to 10 m/s, then rebound to 13 m/s (> 10 + 2) with no Mun patches
        mock2.ctx().mock_set_node_burn_vector(
            app2.active_node.as_ref().unwrap(),
            Vec3d::new(10.0, 0.0, 0.0),
            transfer_ut,
        );
        app2.tick(mock2.ctx(), &base_tlm(transfer_ut, 3), &mut cmd);
        assert_eq!(app2.state().phase, Phase::BurningTransfer);

        mock2.mock_world_mut().set_vessel_patches(Vec::new());
        mock2.ctx().mock_set_node_burn_vector(
            app2.active_node.as_ref().unwrap(),
            Vec3d::new(13.0, 0.0, 0.0),
            transfer_ut,
        );
        cmd = ControlCommand::new();
        app2.tick(mock2.ctx(), &base_tlm(transfer_ut + 1.0, 4), &mut cmd);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(app2.state().phase, Phase::Failed);
        assert_eq!(mock2.live_handle_count(), 0);

        // 4. restore resets warp_active=false, warp_settle_until_ut=0, last_warp_attempt_ut=0 and re-acquires WarpingToMunPe node
        let mut mock3 = MockFlightContext::new();
        setup_mock_world(&mut mock3);
        let _node = mock3.nodes().create(27_000.0, 0.0, 0.0, -300.0).unwrap();
        let saved = MunTransferState {
            phase: Phase::WarpingToMunPe,
            warp_active: true,
            warp_settle_until_ut: 999.0,
            last_warp_attempt_ut: 995.0,
            mun_body_id: 2,
            ..MunTransferState::default()
        };
        let restored = MunTransferM5::restore(mock3.ctx(), saved);
        assert!(!restored.state().warp_active);
        assert_eq!(restored.state().warp_settle_until_ut, 0.0);
        assert_eq!(restored.state().last_warp_attempt_ut, 0.0);
        assert!(restored.active_node.is_some());
        drop(_node);
        drop(restored);
        assert_eq!(mock3.live_handle_count(), 0);
    }

    #[test]
    fn deploy_solar_fallback_abort_cleanup_and_serde_defaults() {
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        mock.mock_world_mut().parts.clear();
        let fallback_mod = MockPartModule::new().with_event("Extend Solar Panel");
        mock.mock_world_mut().add_part(
            MockPart::new("panel_fallback", PartInfo::default())
                .with_module("ModuleDeployableSolarPanel", fallback_mod),
        );

        let mut app = MunTransferM5::init(mock.ctx());
        let res = app.deploy_solar(mock.ctx()).unwrap();
        assert!(res.contains("1 solar panel"));
        assert!(app.state().solar_deployed);
        assert_eq!(mock.live_handle_count(), 0);

        // Start transfer, create node + vecdraw, then abort -> 0 leaked handles
        app.start_transfer(mock.ctx(), 50_000.0).unwrap();
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(100.0, 0), &mut cmd);
        assert_eq!(mock.live_handle_count(), 2);

        assert_eq!(app.on_abort(mock.ctx(), "user abort"), AbortAction::HostFallback);
        assert_eq!(app.state().phase, Phase::Failed);
        assert_eq!(mock.live_handle_count(), 0);
        assert_eq!(mock.mock_world().active_nodes().count(), 0);

        // Serde forward compat
        let parsed: MunTransferState =
            serde_json::from_str(r#"{"phase":"WarpingToMunPe"}"#).unwrap();
        assert_eq!(parsed.phase, Phase::WarpingToMunPe);
        assert_eq!(parsed.target_mun_orbit_alt_m, 50_000.0);
        assert_eq!(parsed.mun_body_id, -1);
        assert_eq!(parsed.warp_settle_until_ut, 0.0);
        assert_eq!(parsed.last_warp_attempt_ut, 0.0);
    }

    #[test]
    fn post_burn_settle_thrust_gate_and_stuck_1x_warp_retry() {
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        let mut app = MunTransferM5::init(mock.ctx());
        app.start_transfer(mock.ctx(), 50_000.0).unwrap();

        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(100.0, 0), &mut cmd);
        let transfer_ut = app.state().transfer_ut;

        // Advance through AligningTransfer -> BurningTransfer
        app.tick(mock.ctx(), &base_tlm(transfer_ut - 1.0, 1), &mut cmd);
        app.tick(mock.ctx(), &base_tlm(transfer_ut, 2), &mut cmd);
        assert_eq!(app.state().phase, Phase::BurningTransfer);

        // Burn cutoff at transfer_ut + 10.0 sets 1.0s settle window
        mock.ctx().mock_set_node_burn_vector(
            app.active_node.as_ref().unwrap(),
            Vec3d::new(0.2, 0.0, 0.0),
            transfer_ut,
        );
        let warp_calls_before = mock.mock_world().warp_calls.len();
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 10.0, 3), &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);
        assert!(!app.state().warp_active);
        assert!((app.state().warp_settle_until_ut - (transfer_ut + 11.0)).abs() < 1e-6);

        // Inside 1.0s settle window (even with thrust = 0): warp_to must NOT be called
        let mut tlm = base_tlm(transfer_ut + 10.5, 4);
        tlm.current_thrust = 0.0;
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before);
        assert!(!app.state().warp_active);

        // Past 1.0s settle window, but engine thrust >= 1.0 N: warp_to must NOT be called
        tlm = base_tlm(transfer_ut + 11.2, 5);
        tlm.current_thrust = 5.0;
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before);
        assert!(!app.state().warp_active);

        // Past settle window AND current_thrust < 1.0 N: warp_to IS called
        tlm = base_tlm(transfer_ut + 11.4, 6);
        tlm.current_thrust = 0.5;
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 1);
        assert!(app.state().warp_active);
        assert!((app.state().last_warp_attempt_ut - (transfer_ut + 11.4)).abs() < 1e-6);

        // Warp rate remains 1.0 (KSP refused rails warp): within 2.0s cooldown -> no retry
        tlm = base_tlm(transfer_ut + 12.5, 7);
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 1);

        // After 2.0s cooldown with > 30s remaining -> clears warp_active and retries warp_to
        tlm = base_tlm(transfer_ut + 13.5, 8);
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 2);
        assert!(app.state().warp_active);
        assert!((app.state().last_warp_attempt_ut - (transfer_ut + 13.5)).abs() < 1e-6);

        // When warp_status.rate > 1.0, no retry even after cooldown
        mock.mock_world_mut().warp_status.rate = 100.0;
        tlm = base_tlm(transfer_ut + 20.0, 9);
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 2);

        // When rate drops to 1.0 but <= 30s remain to target (26785 - 60 = 26725), no retry
        mock.mock_world_mut().warp_status.rate = 1.0;
        tlm = base_tlm(26_705.0, 10);
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 2);

        // Quickload UT jump backwards resets last_warp_attempt_ut and allows immediate retry
        tlm = base_tlm(transfer_ut + 12.0, 11);
        app.tick(mock.ctx(), &tlm, &mut cmd);
        assert_eq!(mock.mock_world().warp_calls.len(), warp_calls_before + 3);
        assert!((app.state().last_warp_attempt_ut - (transfer_ut + 12.0)).abs() < 1e-6);
    }

    #[test]
    fn kerbin_planning_sweep_avoids_impact_and_skips_when_already_good() {
        let mun_patch = |pe_m: f64| -> OrbitPatchInfo {
            let mut p = OrbitPatchInfo::default();
            p.body_id = 2;
            p.periapsis_m = pe_m;
            p.semi_major_axis_m = -180_000.0;
            p.start_ut = 26_785.0;
            p.end_ut = 28_785.0;
            p
        };

        // 1. Acceptable initial patch (50 km) -> 0 sweep evaluations
        let mut eval_count = 0usize;
        let (ut_ok, dv_ok, patch_ok) = MunTransferM5::sweep_transfer_node(
            10_000.0,
            856.0,
            110.0,
            50_000.0,
            Some(mun_patch(50_000.0)),
            |_ut, _dv| {
                eval_count += 1;
                None
            },
        );
        assert_eq!(eval_count, 0);
        assert_eq!(ut_ok, 10_000.0);
        assert_eq!(dv_ok, 856.0);
        assert_eq!(patch_ok.unwrap().periapsis_m, 50_000.0);

        // 2. Impact trajectory (-192 km) at nominal dv -> sweep picks dv+4 (~50 km) within <= 24 evals
        let mut dv_eval_count = 0usize;
        let (ut_fixed, dv_fixed, patch_fixed) = MunTransferM5::sweep_transfer_node(
            10_000.0,
            856.0,
            110.0,
            50_000.0,
            Some(mun_patch(-192_000.0)),
            |_ut, dv| {
                dv_eval_count += 1;
                if (dv - 860.0).abs() < 1e-6 {
                    Some(mun_patch(50_000.0))
                } else if (dv - 864.0).abs() < 1e-6 {
                    Some(mun_patch(180_000.0))
                } else {
                    Some(mun_patch(-150_000.0))
                }
            },
        );
        assert!(dv_eval_count > 0 && dv_eval_count <= 24);
        assert_eq!(ut_fixed, 10_000.0);
        assert!((dv_fixed - 860.0).abs() < 1e-6);
        assert!((patch_fixed.unwrap().periapsis_m - 50_000.0).abs() < 1e-6);

        // 3. No encounter at base UT -> UT+30s & dv-4 yields safe ~52 km Mun Pe within <= 24 evals
        let mut ut_eval_count = 0usize;
        let (ut_miss, dv_miss, patch_miss) = MunTransferM5::sweep_transfer_node(
            10_000.0,
            856.0,
            110.0,
            50_000.0,
            None,
            |ut, dv| {
                ut_eval_count += 1;
                if (ut - 10_030.0).abs() < 1e-6 && (dv - 852.0).abs() < 1e-6 {
                    Some(mun_patch(52_000.0))
                } else if (ut - 10_030.0).abs() < 1e-6 {
                    Some(mun_patch(-50_000.0))
                } else {
                    None
                }
            },
        );
        assert!(ut_eval_count > 0 && ut_eval_count <= 24);
        assert!((ut_miss - 10_030.0).abs() < 1e-6);
        assert!((dv_miss - 852.0).abs() < 1e-6);
        assert!((patch_miss.unwrap().periapsis_m - 52_000.0).abs() < 1e-6);

        // 4. Full handle_planning with impact patch in MockWorld completes planning cleanly with 0 leaked handles
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        let mut enc_patch = OrbitPatchInfo::default();
        enc_patch.body_id = 1;
        enc_patch.end_transition = OrbitEndTransition::ENCOUNTER.0;
        enc_patch.start_ut = 100.0;
        enc_patch.end_ut = 26_785.0;
        mock.mock_world_mut()
            .set_vessel_patches(vec![enc_patch, mun_patch(-192_000.0)]);
        let mut app = MunTransferM5::init(mock.ctx());
        app.start_transfer(mock.ctx(), 50_000.0).unwrap();
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(100.0, 0), &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToTransfer);
        assert!(app.state().mun_encounter_detected);
        assert_eq!(mock.mock_world().active_nodes().count(), 1);
        drop(app);
        assert_eq!(mock.live_handle_count(), 0);
    }

    #[test]
    fn mun_soi_entry_negative_pe_triggers_correction_and_completes_capture() {
        let mut mock = MockFlightContext::new();
        setup_mock_world(&mut mock);
        let mut app = MunTransferM5::init(mock.ctx());
        app.start_transfer(mock.ctx(), 50_000.0).unwrap();

        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &base_tlm(100.0, 0), &mut cmd);
        let transfer_ut = app.state().transfer_ut;

        app.tick(mock.ctx(), &base_tlm(transfer_ut - 1.0, 1), &mut cmd);
        app.tick(mock.ctx(), &base_tlm(transfer_ut, 2), &mut cmd);
        mock.ctx().mock_set_node_burn_vector(
            app.active_node.as_ref().unwrap(),
            Vec3d::new(0.2, 0.0, 0.0),
            transfer_ut,
        );
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 10.0, 3), &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);

        // Engage SOI warp in Kerbin SOI
        app.tick(mock.ctx(), &base_tlm(transfer_ut + 20.0, 4), &mut cmd);
        assert!(app.state().warp_active);
        let warp_to_count_before_soi = mock
            .mock_world()
            .warp_calls
            .iter()
            .filter(|c| matches!(c, MockWarpCall::WarpTo { .. }))
            .count();

        // Enter Mun SOI with Pe = -192,298 m (impact trajectory!)
        let r_mun = Vec3d::new(755_475.0, 0.0, 0.0);
        let v_mun = Vec3d::new(-420.0, 60.0, 0.0);
        let mut tlm_mun = base_tlm(26_790.0, 5);
        tlm_mun.main_body_id = 2;
        tlm_mun.body_mu = MUN_MU;
        tlm_mun.body_radius = MUN_RADIUS_M;
        tlm_mun.altitude_asl = 555_475.0;
        tlm_mun.pos_eci = r_mun;
        tlm_mun.vel_eci = v_mun;
        tlm_mun.periapsis = -192_298.0;
        tlm_mun.semi_major_axis = -180_000.0;
        tlm_mun.time_to_pe = 1_900.0;
        tlm_mun.eccentricity = 1.4;

        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);

        // Must NOT warp into the ground; must cancel warp, create no capture node, and enter CorrectingMunPe
        let warp_to_count_after_soi = mock
            .mock_world()
            .warp_calls
            .iter()
            .filter(|c| matches!(c, MockWarpCall::WarpTo { .. }))
            .count();
        assert_eq!(warp_to_count_after_soi, warp_to_count_before_soi);
        assert!(!app.state().warp_active);
        assert_eq!(mock.mock_world().warp_calls.last(), Some(&MockWarpCall::Cancel));
        assert_eq!(mock.mock_world().active_nodes().count(), 0);
        assert_eq!(app.state().phase, Phase::CorrectingMunPe);
        assert!(app.mun_status(mock.ctx()).unwrap().contains("phase=CorrectingMunPe"));

        // Tick 1 in CorrectingMunPe (unaligned +X attitude vs +Y transverse burn) -> throttle 0, PE_FIX vecdraw, +h torque
        tlm_mun.ut = 26_791.0;
        tlm_mun.tick_count = 6;
        tlm_mun.attitude_eci = Quatd::IDENTITY;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert_eq!(cmd.throttle, 0.0);
        let cmd_dir = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X).normalized();
        let h_vec = r_mun.cross(v_mun).normalized();
        let torque_dir = r_mun.cross(cmd_dir).normalized();
        assert!(
            torque_dir.dot(h_vec) > 0.99,
            "expected r x dir aligned with +h, got dot={}",
            torque_dir.dot(h_vec)
        );
        assert!(cmd_dir.dot(r_mun.normalized()).abs() < 1e-6);
        assert!(mock
            .mock_world()
            .vecdraws
            .iter()
            .any(|vd| !vd.destroyed && vd.label == "PE_FIX" && vd.rgba == 0x00CC_FFFF));

        // Tick 2 in CorrectingMunPe (aligned with transverse burn) -> conservative proportional throttle in (0.05..=0.5)
        tlm_mun.ut = 26_792.0;
        tlm_mun.tick_count = 7;
        tlm_mun.attitude_eci = cmd.cooked_target_eci;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert!(cmd.throttle >= 0.05 && cmd.throttle <= 0.5);

        // Tick 3: emergency low altitude (< 25 km) even unaligned -> immediate full throttle 1.0
        tlm_mun.ut = 26_793.0;
        tlm_mun.tick_count = 8;
        tlm_mun.altitude_asl = 20_000.0;
        tlm_mun.attitude_eci = Quatd::IDENTITY;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(cmd.throttle, 1.0);

        // Tick 4: Pe reaches target_pe (50_000 * 0.8 = 40_000 m) -> cuts throttle, destroys PE_FIX, sets settle window, returns to WarpingToMunPe
        tlm_mun.ut = 26_800.0;
        tlm_mun.tick_count = 9;
        tlm_mun.altitude_asl = 540_000.0;
        tlm_mun.periapsis = 40_000.0;
        tlm_mun.time_to_pe = 1_000.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);
        assert!((app.state().warp_settle_until_ut - 26_801.0).abs() < 1e-6);
        assert!(mock
            .mock_world()
            .vecdraws
            .iter()
            .filter(|vd| vd.label == "PE_FIX")
            .all(|vd| vd.destroyed));

        // Tick 5: past settle window in WarpingToMunPe -> creates capture node and warps to safe Mun Pe
        tlm_mun.ut = 26_801.5;
        tlm_mun.tick_count = 10;
        tlm_mun.time_to_pe = 998.5;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::WarpingToMunPe);
        assert_eq!(mock.mock_world().active_nodes().count(), 1);
        assert!(app.state().warp_active);

        // Complete capture burn
        let capture_ut = app.state().capture_ut;
        tlm_mun.ut = capture_ut - 15.0;
        tlm_mun.tick_count = 11;
        tlm_mun.time_to_pe = 15.0;
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::AligningCapture);

        tlm_mun.ut = capture_ut - 1.0;
        tlm_mun.tick_count = 12;
        tlm_mun.time_to_pe = 1.0;
        tlm_mun.attitude_eci = Quatd::from_axis_angle(Vec3d::UNIT_Z, PI);
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::BurningCapture);

        mock.ctx().mock_set_node_burn_vector(
            app.active_node.as_ref().unwrap(),
            Vec3d::new(-0.2, 0.0, 0.0),
            capture_ut,
        );
        tlm_mun.ut = capture_ut + 2.0;
        tlm_mun.tick_count = 13;
        tlm_mun.eccentricity = 0.02;
        tlm_mun.periapsis = 40_000.0;
        app.tick(mock.ctx(), &tlm_mun, &mut cmd);
        assert_eq!(app.state().phase, Phase::Complete);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(mock.live_handle_count(), 0);
    }
}
