# Tutorial 2: Automated Kerbin → Mun Transfer & Capture (`mun_transfer_m5`)

In this tutorial you will take a vessel already parked in Kerbin orbit and send it autonomously to Mun orbit using `mun_transfer_m5.wasm` (`MunTransferM5` in `src/kRust/crates/krust-examples/mun_transfer_m5/src/lib.rs`).

`mun_transfer_m5` showcases `kFSW`'s Milestone 5 World APIs:

- Body and orbit prediction (`ctx.bodies()`, `ctx.orbit()`)
- Maneuver node planning & patched-conic scanning (`ctx.nodes()`, `ctx.orbit().patches(0)`)
- Automatic rails timewarp (`ctx.warp()`) with post-burn thrust gating
- `PartModule` reflection (`ModuleDeployableSolarPanel`)
- 3D in-flight burn vector visualization (`ctx.vecdraw()`)

---

## 1. Prerequisites & Rocket Notes

Before starting the transfer:

1. **Parking Orbit:** Place a vessel in a stable, roughly equatorial Kerbin parking orbit (for example, the **85.88 km × 83.26 km** orbit from [Tutorial 1](01-kerbin-orbit.md)).
2. **Flight Computer & Δv:** Ensure the vessel carries a `kFSW-125` or `kFSW-R` flight computer, reaction wheels or engine gimbal authority, and at least **~1,200 m/s** of vacuum Δv (~860 m/s for Trans-Munar Injection + ~300 m/s for Mun capture + margin).
3. **Solar Panels:** Attach one or more deployable solar panels (`ModuleDeployableSolarPanel`) so `mun_transfer_m5` can extend them automatically after the TMI burn.

> **Auto-Staging Is Intentionally Omitted:** Unlike `gravity_turn_m4`, `mun_transfer_m5` does **not** perform automatic `FLAMEOUT_DETECTED` staging. Auto-staging was intentionally left out as a personal `kRust` exercise—either fly with a single transfer/capture stage or stage manually before calling `start_transfer`.

---

## 2. Loading & Launching the Autopilot

Open the `kFSW` terminal in Kerbin orbit and load `mun_transfer_m5.wasm`:

```text
LOAD mun_transfer_m5.wasm
start_transfer 50000
mun_status
```

### Layer 2 Command Reference (`mun_transfer_m5`)

| Command | Signature | Description |
| :--- | :--- | :--- |
| `start_transfer` | `start_transfer [mun_orbit_alt_m=50000.0]` | Cleans up prior handles, validates `mun_orbit_alt_m >= 10_000.0` m, and enters `Planning`. |
| `mun_status` | `mun_status` | Reports `phase`, `alt_km`, `transfer_dv`, `capture_dv`, `rem_dv`, `transfer_ut`, `capture_ut`, `encounter`, `solar`, `warp`, and `warp_rate`. |
| `deploy_solar` | `deploy_solar` | Manually invokes `ModuleDeployableSolarPanel` `"Extend"` (fallback `"Extend Solar Panel"`) across all vessel parts. |

> **Terminal Tip During Timewarp:** `ModuleKFSWCore` drains both Layer 1 and Layer 2 terminal commands during loaded on-rails timewarp (`vessel.packed == true`). You can run `mun_status`, `STATUS`, or `TLM` at any warp factor without dropping out of timewarp!

---

## 3. Complete 11-Phase State Machine

`MunTransferState` persists all mission state (`phase`, `target_mun_orbit_alt_m`, `planned_transfer_dv`, `planned_capture_dv`, `remaining_dv`, `transfer_ut`, `capture_ut`, `mun_body_id`, `mun_encounter_detected`, `solar_deployed`, `warp_active`, `warp_settle_until_ut`, `last_warp_attempt_ut`, `node_ut`, `burn_start_dv`, `min_rem_dv`) across 11 phases:

```text
+------+  start_transfer   +----------+  node + 24-eval sweep   +-------------------+
| Idle | ----------------> | Planning | ----------------------> | WarpingToTransfer |
+------+                   +----------+                         +-------------------+
                                |                                         |
                                | Kerbin/Mun lookup fail                  | ut >= transfer_ut
                                | or wrong main_body_id                   |   - lead_s - 60s
                                v                                         v
                           +--------+  missing node / no enc.   +-------------------+
                           | Failed | <------------------------ | AligningTransfer  |
                           +--------+                           +-------------------+
                                ^                                         |
                                | no Mun encounter                        | ut >= transfer_ut - lead_s
                                | after burn                              | & (err <= 10° or at TMI)
                                |                                         v
                       +-----------------+  rem_dv <= 1 m/s     +-------------------+
                       | BurningTransfer | -------------------> |  WarpingToMunPe   | <---+
                       +-----------------+  + deploy solar      +-------------------+     |
                                                                  |               |       |
                                         in Mun SOI &             |               |       |
                                         Pe < 15,000 m            |               |       |
                                              |                   |               |       |
                                              v                   | in Mun SOI &  | Pe >= |
                                     +-----------------+          | Pe >= 15 km & | 80%   |
                                     | CorrectingMunPe | ---------+ near Pe       | target|
                                     +-----------------+   (returns after fix)    |       |
                                                                                  v       |
+----------+  rem_dv <= 1 m/s or    +----------------+  aligned/at Pe   +-----------------+
| Complete | <--------------------- | BurningCapture | <--------------- | AligningCapture |
+----------+  (in Mun SOI, ecc<0.1, +----------------+                  +-----------------+
               Pe > 5,000 m)
```

---

## 4. Conic-Patch Sweep, Safety Guards & World APIs

### 1. Analytical Hohmann + 24-Evaluation Conic-Patch Sweep (`Planning`)

In `handle_planning`:

1. Looks up `ctx.bodies().find("Kerbin")` and `ctx.bodies().find("Mun")`, verifies `tlm.main_body_id == kerbin_info.body_id`, and targets the Mun via `ctx.targets().set_body(&mun)`.
2. Computes the analytical Hohmann departure Δv (`hohmann_transfer_dv`), departure phase window (`find_transfer_ut` in `BodyInertial` ECI), and expected hyperbolic capture Δv (`mun_capture_dv`).
3. Creates a maneuver node (`ctx.nodes().create(transfer_ut, 0.0, 0.0, dv_dep)`) and inspects `ctx.orbit().patches(0)` via `scan_mun_patches`.
4. If the initial node does not already produce an acceptable Mun periapsis (`periapsis_m >= 20_000.0` m and `0.6 * target_alt_m <= periapsis_m <= 3.0 * target_alt_m`), `sweep_transfer_node` runs up to **`MAX_PLANNING_SWEEP_EVALS` (`24`)** node updates:
   - First sweeps `DV_OFFSETS`: `[-12, -8, -4, -2, -1, +1, +2, +4, +8, +12, +16, -16]` m/s.
   - If still not acceptable, sweeps `UT_OFFSETS`: `[-15, +15, -30, +30, -45, +45, -60, +60]` s at the best Δv.
   - If budget remains, refines either `FINE_DV_OFFSETS` (`±4, ±8` m/s) around the shifted UT or `WIDE_DV_OFFSETS` (`±20, ±24` m/s) around the original UT.

`score_mun_patch` heavily penalizes missing encounters (`1.0e15`) and sub-`20 km` / impact periapses (`1.0e12 + (20_000.0 - periapsis_m)`), while ranking safe encounters by closeness to `target_mun_orbit_alt_m`.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial2-mun-encounter-plan.png`]**
>
> **Scene:** KSP Map View immediately after `start_transfer 50000` finishes `Planning` and enters `WarpingToTransfer`.
> **Camera:** Map View zoomed out to show Kerbin parking orbit, the planned TMI maneuver node, and the patched-conic Mun encounter trajectory.
> **UI State:** `kFSW` terminal open showing `Transfer planned: dV=... m/s, cap_dV=... m/s, TMI UT=..., Mun Pe=... km` and `WARP | TMI in ...s` (or `mun_status` output with `encounter=true`).
> **Must Show:** Active Kerbin → Mun maneuver node, Mun encounter conic patch, and `kFSW` terminal readout.

</div>

### 2. 3D `VecDraw` Burn Vectors

`update_burn_vecdraw` renders a `0.25`-width 3D arrow (`VECDRAW_WIDTH = 0.25`) in `VecDrawFrame::BodyInertialVessel` pointing along the required burn direction:

| Vector Label | Hex RGBA | Phase |
| :--- | :--- | :--- |
| `"BURN"` | `0x00FF_AAFF` | `WarpingToTransfer`, `AligningTransfer`, `BurningTransfer` |
| `"PE_FIX"` | `0x00CC_FFFF` | `CorrectingMunPe` |
| `"CAPTURE"` | `0xFFAA_00FF` | `WarpingToMunPe` (inside Mun SOI), `AligningCapture`, `BurningCapture` |

All `ManeuverNode` and `VecDraw` handles are cleaned up automatically in `Complete`, `Failed`, or `on_abort`.

### 3. Solar Panel Deployment (`PartModule::do_event`)

As soon as `BurningTransfer` finishes and before entering `WarpingToMunPe`, `deploy_solar_inner` scans `ctx.parts().list()`, retrieves each `"ModuleDeployableSolarPanel"` module, and calls `do_event(&module, "Extend")` (with `"Extend Solar Panel"` fallback). This guarantees electric charge stays full during the multi-hour coast to the Mun.

### 4. Warp Settle & `CanRailsWarp` Retry Logic

KSP refuses on-rails timewarp (`CanRailsWarp`) immediately after an engine shutdown while residual thrust is decaying. `try_engage_warp` prevents warp lockups through three rules:

1. **1.0 s Post-Burn Settle Window:** After TMI cutoff or Mun Pe correction, `warp_settle_until_ut` is set to `tlm.ut + 1.0`.
2. **Engine Thrust Gate:** Refuses to call `ctx.warp().warp_to(...)` while `!tlm.current_thrust.is_finite() || tlm.current_thrust >= 1.0` N.
3. **2.0 s Cooldown Retry:** If KSP rejects warp (`status.rate <= 1.0`) while more than `30.0` s remain before `warp_target`, `MunTransferM5` resets `warp_active` and retries every `2.0` s (`last_warp_attempt_ut`). On quickload (`restore()`), `warp_active`, `warp_settle_until_ut`, and `last_warp_attempt_ut` are reset and the active maneuver node is re-acquired via `ctx.nodes().next()`.

### 5. `CorrectingMunPe` Safety Guard

When the vessel crosses into the Mun's SOI (`tlm.main_body_id == mun_body_id`), `WarpingToMunPe` checks Mun periapsis **before** creating the capture node or warping toward Pe:

- If `!tlm.periapsis.is_finite() || tlm.periapsis < MUN_PE_ENTRY_GUARD_M` (`15,000.0` m—including negative/impact trajectories), it immediately cancels timewarp and transitions to `CorrectingMunPe`.
- Using orbital angular momentum `h = r × v`, it constructs the transverse direction `t_hat = n_hat × r_hat`, displays the cyan `"PE_FIX"` `VecDraw`, and burns gently (`0.05..=0.5` throttle once aligned within `25°`, or `1.0` emergency throttle if `altitude_asl < 25,000.0` m) until `tlm.periapsis >= (target_mun_orbit_alt_m * 0.8).max(25_000.0)` m.
- Once safe, it cuts throttle, clears `"PE_FIX"`, and returns to `WarpingToMunPe` to create the capture node at `tlm.ut + tlm.time_to_pe` (`recompute_mun_capture_dv`) and complete capture.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial2-mun-capture-vecdraw.png`]**
>
> **Scene:** Vessel in Mun SOI during `AligningCapture` or `BurningCapture` over the Mun's lit surface.
> **Camera:** External vessel view angled so the Mun horizon, vessel attitude, engine plume (if burning), and the amber `"CAPTURE"` `VecDraw` arrow are clearly visible.
> **UI State:** `kFSW` terminal open showing `BURN CAP | dV ... m/s` (or `ALIGN CAP | Err ... deg`), solar panels visibly extended, and `mun_status` showing `solar=true`.
> **Must Show:** Extended solar panels, amber `"CAPTURE"` 3D `VecDraw` vector, Mun in the background, and live capture status in the `kFSW` terminal.

</div>

---

## 5. Personal Exercise: Add Auto-Staging to `mun_transfer_m5`

Because `mun_transfer_m5` intentionally leaves out auto-staging, try adding it yourself:

1. Add `#[serde(default)] pub stage_cooldown_until_ut: f64` to `MunTransferState`.
2. During `BurningTransfer`, `CorrectingMunPe`, and `BurningCapture`, check `tlm.flags.contains(TlmFlags::FLAMEOUT_DETECTED) && tlm.current_stage > 0`.
3. Trigger `cmd.trigger_stage()` with a `1.5 s` cooldown (`tlm.ut + 1.5`), then run `cargo test -p mun-transfer-m5` to verify all existing mock-world tests still pass alongside your new staging test!
