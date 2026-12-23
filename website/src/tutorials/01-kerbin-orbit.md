# Tutorial 1: Hands-Free Kerbin Orbit (`gravity_turn_m4`)

In this tutorial you will build a simple two-stage Kerbin launcher equipped with a `kFSW-125` flight computer and launch it into a circular **85 km** equatorial orbit completely hands-free using `gravity_turn_m4.wasm`—with **zero stock SAS** enabled.

By the end of this walkthrough, you will know how to:

- Attach and configure a standalone `kFSW-125 Inline Flight Computer`
- Load `gravity_turn_m4.wasm` and invoke Layer 2 custom commands (`set_ap`, `set_stopping_time`, `mission_status`)
- Understand how `kFSW`'s pure cooked steering (`CookedSteeringController`) flies an ascent from liftoff through vis-viva + Tsiolkovsky-centered circularization

> **Note on the M3 Precursor (`ascent_m3.wasm`):** The repository also ships an earlier Milestone 3 example, `ascent_m3.wasm` (`AscentComputer` in `src/kRust/crates/krust-examples/src/lib.rs`). That earlier version used a **hybrid** approach: cooked steering during `Ascent`, then handing attitude hold off to stock SAS (`SasMode::Prograde`) for `CoastToAp` and `Circularize`. Starting in Milestone 4, `gravity_turn_m4.wasm` (`GravityTurnM4`) eliminates stock SAS entirely (`SasMode::Unchanged`, `ToggleMask::empty()`) and uses `kFSW`'s host `CookedSteeringController` end-to-end.

---

## 1. Building the Rocket

Build any standard two-stage rocket in the VAB with:

1. **Upper Stage:** A lightweight orbital stage (probe core or pod, fuel tank, vacuum-friendly engine such as a Terrier, plus a `kFSW-125 Inline Flight Computer` from the **Control** category).
   - Part ID: `kfsw_core_125` (`kFSW-125 Inline Flight Computer`)
   - Internal battery: `50` ElectricCharge (`0.05` EC/s draw while active, `0` EC/s while `IDLE`)
   - Default CPU budget: `100,000` `cyclesPerTick` (Tier 1; `512 KiB` Flash)
2. **Booster Stage:** A decoupler beneath the upper stage, booster tank, and a high-TWR atmospheric engine (such as a Swivel or Reliant) for liftoff TWR around `1.4–1.8`.
3. **Control Authority:** Ensure your stages have gimballed engines or reaction wheels so `CookedSteeringController` has torque authority throughout coast and circularization.

> **Do not enable stock SAS** on the launchpad—`gravity_turn_m4` drives attitude purely through `kFSW` cooked steering.

---

## 2. Loading the Software & Configuring Target Orbit

Place the rocket on the launchpad and open the `kFSW` terminal from the **kFSW** app-launcher toolbar button.

1. Inspect the bundled Archive programs and load `gravity_turn_m4.wasm`:

```text
LS archive
LOAD gravity_turn_m4.wasm
```

2. As soon as `LOAD` completes, `GravityTurnM4::init` prints its ready banner and begins ticking at 50 Hz. If you want a custom target apoapsis or inclination (the defaults are `85.0 km` and `0.0°`), enter Layer 2 commands before or right after liftoff:

```text
set_ap 100
set_ap 85 0
set_stopping_time 2.0
mission_status
```

### Layer 2 Command Reference (`gravity_turn_m4`)

| Command | Signature | Valid Range & Behavior |
| :--- | :--- | :--- |
| `set_ap` | `set_ap <ap_km> [inc_deg=0.0]` | Sets `target_ap_m` (`70.0..=80_000.0` km) and `target_inc_rad` (`-180.0..=180.0` deg). |
| `set_stopping_time` | `set_stopping_time <seconds>` | Tunes `max_stopping_time_s` (`0.1..=20.0` s, default `2.0` s) passed via `cmd.cooked_max_stopping_time`. |
| `mission_status` | `mission_status` | Prints `phase`, `ap_km`, `inc_deg`, `stop_s`, and `abort`. |

> **Terminal Reminder:** Built-in executive commands (`STATUS`, `LOAD`, `RELOAD`, `HALT`, `RESUME`, `REBOOT`, `ABORT`, `CYCLES`, `PARTS`, `INSPECT`, `TLM`, `ARCHIVE`, `TAG`, `LS`, `CAT`, `RM`, `CLEAR`, `HELP`) always take precedence over guest commands. Layer 1 `CLEAR` has **no** `CLS` alias.

---

## 3. Flight State Machine

`GravityTurnM4` stores its state in `GravityTurnState` (`phase`, `target_ap_m`, `target_inc_rad`, `max_stopping_time_s`, `stage_cooldown_until_ut`, `abort_requested`) and steps through six phases:

```text
+-----------+  Prelaunch: stage + throttle=1.0   +----------------+
| Prelaunch | ---------------------------------> | VerticalAscent |
+-----------+                                    +----------------+
      |                                                   |
      | (Orbiting/Escaping -> Orbit;                      | speed_srf >= 60 m/s
      |  already flying    -> GravityTurn)                | OR alt_asl >= 1,000 m
      v                                                   v
+-----------+  Pe >= target_ap - 2,000 m         +----------------+
|   Orbit   | <--------------------------------- |  GravityTurn   |
+-----------+  (or SafePe >= 72 km & overshoot,  +----------------+
      ^         or hyperbolic cutoff)                     |
      |                                                   | apoapsis >= target_ap_m
      |                                                   | (MECO: throttle = 0.0)
      |                                                   v
+-------------+  time_to_ap <= t_lead (alt > 65km) +--------------+
| Circularize | <--------------------------------- |  CoastToAp   |
+-------------+  OR descending past Ap (r·v < 0)   +--------------+
```

---

## 4. How Guidance, Throttling & Circularization Work

### Vertical Ascent & Gravity Turn (`VerticalAscent` → `GravityTurn`)

- **Liftoff (`Prelaunch` → `VerticalAscent`):** Fires `cmd.trigger_stage()`, commands `1.0` throttle, and holds vertical (`FRAC_PI_2` pitch) along `launch_heading_rad = FRAC_PI_2 - target_inc_rad`.
- **Pitch Schedule (`GravityTurn`):** Once surface speed reaches `VERTICAL_CLEAR_SPEED_MPS` (`60.0 m/s`) or altitude exceeds `VERTICAL_CLEAR_ALT_M` (`1,000.0 m`), pitch curves smoothly down to `MIN_PITCH_DEG` (`5.0°`) at `GRAVITY_TURN_END_ALT_M` (`45,000.0 m`):

```rust
let turn_span = Self::GRAVITY_TURN_END_ALT_M - Self::VERTICAL_CLEAR_ALT_M;
let frac = ((tlm.altitude_asl - Self::VERTICAL_CLEAR_ALT_M) / turn_span).clamp(0.0, 1.0);
let mut pitch_rad = (FRAC_PI_2 * (1.0 - frac).powf(0.65)).max(Self::MIN_PITCH_DEG.to_radians());
```

- **Low-`T-Ap` Guard:** Above `LOW_TAP_GUARD_ALT_M` (`35,000.0 m`), if `time_to_ap` is positive and drops below `LOW_TAP_THRESHOLD_S` (`18.0 s`), `GravityTurnM4` clamps pitch up to at least `LOW_TAP_MIN_PITCH_DEG` (`12.0°`) and stays in heading/pitch mode instead of dropping onto surface prograde.
- **Upper-Atmosphere Prograde Handoff:** Above `45,000.0 m` (when the low-`T-Ap` guard is inactive and `eccentricity < 1.0`), steering switches to `cmd.steer_srf_prograde(tlm)`.
- **Max-Q Throttle PID:** Above `MAX_Q_ENGAGE_PA` (`25,000.0 Pa`), a `PidController` modulates throttle to hold dynamic pressure near `MAX_Q_LIMIT_PA` (`35,000.0 Pa`), clamped between `MIN_ASCENT_THROTTLE` (`0.35`) and `1.0`.
- **Flameout Auto-Staging:** `maybe_auto_stage` watches `TlmFlags::FLAMEOUT_DETECTED` when `current_stage > 0` and triggers staging with a `STAGE_COOLDOWN_S` (`1.5 s`) debounce.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial1-gravity-turn.png`]**
>
> **Scene:** Kerbin atmospheric ascent during `GravityTurn` at ~15–25 km altitude, showing the rocket pitching smoothly downrange with the `kFSW-125` core visible below the upper stage.
> **Camera:** External chase camera angled slightly from behind and below the rocket so the exhaust plume, Kerbin curvature, and horizon are visible.
> **UI State:** `kFSW` terminal open on screen showing `TURN | Ap ... km | Pit ... deg | Err ...` status, stock SAS indicator visibly **OFF**, and throttle modulated near Max-Q.
> **Must Show:** Active cooked steering attitude hold with SAS off, `kFSW` terminal status/log output, and clean gravity-turn pitch profile.

</div>

### Coast & Vis-Viva + Tsiolkovsky Burn Centering (`CoastToAp` → `Circularize`)

At Main Engine Cutoff (`tlm.apoapsis >= target_ap_m`), throttle drops to `0.0` and the rocket coasts in `CoastToAp` holding `cmd.steer_orb_prograde(tlm)`:

1. **Vis-Viva Circularization Δv (`vis_viva_circ_dv_at_ap`):** Computes orbital speed at apoapsis (`r_ap = body_radius + apoapsis`) and compares it to circular speed `sqrt(mu / r_ap)`:
   - `v_ap = sqrt(mu * (2 / r_ap - 1 / a))`
   - `dv_circ = (v_circ - v_ap).max(0.0)`
2. **Tsiolkovsky Burn Duration (`estimate_burn_time_s`):** When `tlm.isp > 1.0`, computes exhaust velocity `v_e = isp * 9.80665` (`G0_MPS2`), mass flow `mdot = max_thrust / v_e`, and exact rocket-equation burn time `(mass / mdot) * (1 - exp(-dv / v_e))`, clamped to `2.0..=300.0 s` (`CIRC_MIN_BURN_TIME_S..=CIRC_MAX_BURN_TIME_S`, fallback `20.0 s`).
3. **Centered Lead Time:** Enters `Circularize` when `altitude_asl > 65_000.0 m` (`CIRC_MIN_ALT_M`) and `time_to_ap <= t_lead`, where:
   - `t_lead = (0.5 * t_burn + 2.0).clamp(5.0, 120.0)` (`CIRC_LEAD_BIAS_S = 2.0`, `CIRC_MIN_LEAD_S = 5.0`, `CIRC_MAX_LEAD_S = 120.0`), **or** if already descending past apoapsis (`pos_eci.dot(vel_eci) < 0.0`).
4. **Alignment Gate & Radial Bias (`Circularize`):**
   - Builds a local horizontal prograde frame (`local_horizontal_frame`) with a bounded radial bias (`+0.25` outward if descending with `periapsis < 72_000.0 m`; `-0.15` inward if climbing above `target_ap_m + 3_000.0 m`).
   - Holds throttle at `0.0` until `circ_error_primed` confirms a fresh steering sample (cleared on `TlmFlags::RESUMED_FROM_WARP`) and `steering_error_rad <= 15.0°` (`CIRC_ALIGN_GATE_DEG`).
   - Tapers throttle linearly down to `MIN_CIRC_THROTTLE` (`0.15`) inside `CIRC_TAPER_ERR_M` (`15,000.0 m`) or `CIRC_TAPER_DV_MPS` (`120.0 m/s`), and cuts off cleanly when `periapsis >= target_ap_m - 2_000.0 m` (`ORBIT_PE_TOLERANCE_M`) or on overshoot/hyperbolic safety guards.

### Verified Live Flight Result

In live KSP 1.12.5 flight testing with zero stock SAS and zero manual input after `LOAD gravity_turn_m4.wasm`, `GravityTurnM4` achieved an **85.88 km × 83.26 km** circular Kerbin orbit.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial1-kerbin-orbit-map.png`]**
>
> **Scene:** KSP Map View around Kerbin right after `Circularize` transitions to `Phase::Orbit`.
> **Camera:** Map View zoomed to show the full circularized parking orbit around Kerbin with both Ap and Pe markers visible.
> **UI State:** `kFSW` terminal open showing `Orbit achieved! Ap ... km, Pe ... km` and `ORBIT ACHIEVED` status, plus HUD banner or orbit readout showing ~85 km × 83 km.
> **Must Show:** Completed circular Kerbin orbit (`~85.88 km × 83.26 km`), `ORBIT ACHIEVED` in the `kFSW` terminal, and released controls (`Phase::Orbit`).

</div>

---

## 5. Suggested Reader Exercises

Once you have flown the default 85 km launch, try modifying `src/kRust/crates/krust-examples/gravity_turn_m4/src/lib.rs` (or tuning it live):

1. **Inclined Orbit:** Run `set_ap 120 28.5` on the pad and verify how `launch_heading_rad()` (`FRAC_PI_2 - target_inc_rad`) steers into an inclined orbit.
2. **Heavy vs. Nimble Upper Stages:** Experiment with `set_stopping_time 0.8` vs. `set_stopping_time 4.0` on low-torque vs. high-torque vessels and compare `steering_error_rad` in `TLM`.
3. **Coast Timewarp:** Use `ctx.warp().warp_to(...)` inside `Phase::CoastToAp` to automatically warp from MECO to `t_lead + 20.0` s before circularization—just remember to stop warp before slewing!
4. **Post-Orbit Solar Deployment:** On entering `Phase::Orbit`, iterate `ctx.parts().list()` to extend any `ModuleDeployableSolarPanel` modules automatically (see [Tutorial 2](02-mun-transfer.md) for the exact pattern).
