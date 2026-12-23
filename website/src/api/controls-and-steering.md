# Controls & Cooked Steering

In every `FlightSoftware::tick`, the host passes a **zero-initialized** `&mut ControlCommand`. Writing to it is completely **fail-safe**: if your program omits a field on a given tick, hits `KwasmStatus::OutOfFuel` (CPU cycle limit exceeded), or traps, the host receives zeros and releases flight controls instead of latching stale inputs.

---

## `ControlCommand` Struct Reference

`krust::ControlCommand` is a `#[repr(C)]` struct of **112 bytes** (`align 8`, zero implicit padding), matching `krust_sys::ControlCommand` (`CMD_SIZE = 112`).

| Offset | Field | Rust Type | Range / Semantics |
| ---: | :--- | :--- | :--- |
| `0` | `struct_size` | `u32` | Always `112` (`CMD_SIZE`) |
| `4` | `mode_flags` | `ModeFlags` | Control arbitration bitmask (`u32` in `krust_sys`) |
| `8` | `pitch` | `f32` | Raw pitch `[-1.0, 1.0]` (`+1.0` = pitch nose up / dorsal) |
| `12` | `yaw` | `f32` | Raw yaw `[-1.0, 1.0]` (`+1.0` = yaw starboard / right) |
| `16` | `roll` | `f32` | Raw roll `[-1.0, 1.0]` (`+1.0` = roll clockwise / right) |
| `20` | `throttle` | `f32` | Main throttle `[0.0, 1.0]` |
| `24` | `translate_x` | `f32` | FRD Fore/Aft `[-1.0, 1.0]` (`+1.0` = forward) |
| `28` | `translate_y` | `f32` | FRD Starboard/Port `[-1.0, 1.0]` (`+1.0` = starboard/right) |
| `32` | `translate_z` | `f32` | FRD Ventral/Dorsal `[-1.0, 1.0]` (`+1.0` = ventral/down) |
| `36` | `wheel_throttle` | `f32` | Rover wheel throttle `[-1.0, 1.0]` |
| `40` | `wheel_steer` | `f32` | Rover wheel steering `[-1.0, 1.0]` |
| `44` | `discrete_triggers` | `DiscreteTriggers` | One-shot triggers (`STAGE`, `ABORT`) |
| `48` | `toggle_mask` | `ToggleMask` | Bitmask selecting which standard toggles to modify |
| `52` | `toggle_values` | `ToggleMask` | Desired on/off state for bits set in `toggle_mask` |
| `56` | `custom_ag_mask` | `u32` | Bitmask for KSP Custom01–Custom10 (`BIT0..BIT9`) |
| `60` | `custom_ag_values` | `u32` | Desired on/off state for bits set in `custom_ag_mask` |
| `64` | `cooked_target_eci` | `Quatd` | Target attitude (`VesselBody` FRD → `BodyInertial` ECI) for `COOKED_STEERING` |
| `96` | `cooked_max_stopping_time` | `f32` | Stopping-time tuning (`0.0` = default `2.0 s`; solver clamps positive values to `[0.1, 20.0] s`) |
| `100` | `cooked_flags` | `CookedFlags` | Flags for cooked steering (`LOCK_ROLL`) |
| `104` | `sas_mode` | `u32` | `SasMode as u32` (`0` = `Unchanged`) |
| `108` | `_pad0` | `u32` | Explicit padding (must be `0`) |

---

## Bitflags & `SasMode`

### `ModeFlags`

| Constant | Bit | Effect |
| :--- | :--- | :--- |
| `ModeFlags::RAW_ATTITUDE` | `1 << 0` | Writes `pitch`, `yaw`, `roll` directly to `FlightCtrlState` |
| `ModeFlags::COOKED_STEERING` | `1 << 1` | Runs host `CookedSteeringController` toward `cooked_target_eci` (takes precedence over `RAW_ATTITUDE` and disables stock SAS) |
| `ModeFlags::THROTTLE` | `1 << 2` | Writes `throttle` to `FlightCtrlState.mainThrottle` |
| `ModeFlags::TRANSLATION` | `1 << 3` | Writes FRD translation (`translate_x/y/z`) to `FlightCtrlState` |
| `ModeFlags::WHEEL` | `1 << 4` | Writes `wheel_throttle` and `wheel_steer` to `FlightCtrlState` |
| `ModeFlags::OVERRIDE_SAS` | `1 << 5` | Disables stock SAS while `RAW_ATTITUDE` is active to prevent dual-controller oscillation |

### `DiscreteTriggers`

| Constant | Bit | Effect |
| :--- | :--- | :--- |
| `DiscreteTriggers::STAGE` | `1 << 0` | Fires the next stage once (`StageManager.ActivateNextStage()` on active vessel; stage-targeted `part.activate(...)` on non-active loaded vessels) |
| `DiscreteTriggers::ABORT` | `1 << 1` | Fires KSP's stock Abort action group directly and cuts throttle to `0.0` (does **not** re-enter `FlightSoftware::on_abort`) |

### `ToggleMask`

| Constant | Bit | KSP Action Group |
| :--- | :--- | :--- |
| `ToggleMask::SAS` | `1 << 0` | `KSPActionGroup.SAS` (suppressed when `COOKED_STEERING` or `OVERRIDE_SAS` forces SAS off) |
| `ToggleMask::RCS` | `1 << 1` | `KSPActionGroup.RCS` |
| `ToggleMask::GEAR` | `1 << 2` | `KSPActionGroup.Gear` |
| `ToggleMask::BRAKES` | `1 << 3` | `KSPActionGroup.Brakes` |
| `ToggleMask::LIGHTS` | `1 << 4` | `KSPActionGroup.Light` |

### `CookedFlags`

| Constant | Bit | Effect |
| :--- | :--- | :--- |
| `CookedFlags::LOCK_ROLL` | `1 << 0` | When unset (`0`), cooked steering is **roll-free** (aligns nose `+X_body` only). When set (`1`), controls all 3 axes (`roll`, `pitch`, `yaw`). |

### `SasMode`

`#[repr(u32)]` enum for `ControlCommand.sas_mode`:

| Variant | Value | Variant | Value |
| :--- | :---: | :--- | :---: |
| `SasMode::Unchanged` | `0` | `SasMode::RadialOut` | `6` |
| `SasMode::StabilityAssist` | `1` | `SasMode::RadialIn` | `7` |
| `SasMode::Prograde` | `2` | `SasMode::Target` | `8` |
| `SasMode::Retrograde` | `3` | `SasMode::AntiTarget` | `9` |
| `SasMode::Normal` | `4` | `SasMode::Maneuver` | `10` |
| `SasMode::Antinormal` | `5` | `SasMode::from_u32(v: u32) -> Self` | — |

---

## Raw Fly-By-Wire & Throttle Methods

```rust
impl ControlCommand {
    /// Creates a fail-safe zeroed command with `struct_size = CMD_SIZE`.
    pub fn new() -> Self;

    /// Overrides main throttle, clamping finite values to `[0.0, 1.0]` (`NaN`/`Inf` -> `0.0`).
    pub fn set_throttle(&mut self, throttle: f32);

    /// Writes raw pitch/yaw/roll inputs, clamping finite values to `[-1.0, 1.0]`.
    pub fn set_raw_attitude(&mut self, pitch: f32, yaw: f32, roll: f32);

    /// Requests disabling stock SAS while `RAW_ATTITUDE` is active.
    pub fn set_override_sas(&mut self, override_sas: bool);

    /// Writes FRD RCS translation inputs `(fore, starboard, ventral)`, clamped to `[-1.0, 1.0]`.
    pub fn set_translation(&mut self, x: f32, y: f32, z: f32);

    /// Writes rover wheel throttle and steering inputs, clamped to `[-1.0, 1.0]`.
    pub fn set_wheel(&mut self, throttle: f32, steer: f32);
}
```

- **Throttle release handoff:** When `ModeFlags::THROTTLE` transitions from active to inactive (for example, entering an idle `Orbit` phase), the host syncs `FlightInputHandler.state.mainThrottle` to the last commanded throttle so the vessel does not snap back to the player's pre-flight slider position.
- **FRD Translation → KSP Mapping:** The host maps `(translate_x, translate_y, translate_z)` in `[-1, 1]` to KSP `FlightCtrlState` as `X = -translate_y`, `Y = translate_z`, `Z = -translate_x`.

---

## Cooked Steering Methods

```rust
impl ControlCommand {
    /// Enables host cooked steering targeting `target_eci` (roll-free, default stopping time).
    pub fn set_cooked_steering(&mut self, target_eci: Quatd);

    /// Enables host cooked steering with explicit stopping time (`0.0` = host default `2.0 s`)
    /// and optional roll lock.
    pub fn set_cooked_steering_with_options(
        &mut self,
        target_eci: Quatd,
        max_stopping_time_s: f32,
        lock_roll: bool,
    );

    /// Enables host cooked steering targeting `target_quat` with explicit roll-lock and stopping time
    /// (`0.0` = host default `2.0 s`).
    pub fn steer_direction_eci(
        &mut self,
        target_quat: Quatd,
        lock_roll: bool,
        max_stopping_time_s: f32,
    );

    /// Targets a local topocentric heading and pitch in radians (roll-free).
    pub fn steer_heading_pitch(&mut self, heading_rad: f64, pitch_rad: f64, tlm: &TelemetryFrame);

    /// Targets a local topocentric heading, pitch, and roll in radians (roll-locked).
    pub fn steer_heading_pitch_roll(
        &mut self,
        heading_rad: f64,
        pitch_rad: f64,
        roll_rad: f64,
        tlm: &TelemetryFrame,
    );

    /// Aligns vessel nose (`+X_body`) along any arbitrary ECI direction vector (roll-free).
    /// Falls back to local vertical-up if `dir_eci` is zero or non-finite.
    pub fn steer_vector_eci(&mut self, dir_eci: Vec3d, tlm: &TelemetryFrame);

    /// Velocity & orbital frame steering (roll-free; falls back to vertical-up if speed < 1.0 m/s):
    pub fn steer_srf_prograde(&mut self, tlm: &TelemetryFrame);
    pub fn steer_srf_retrograde(&mut self, tlm: &TelemetryFrame);
    pub fn steer_orb_prograde(&mut self, tlm: &TelemetryFrame);
    pub fn steer_orb_retrograde(&mut self, tlm: &TelemetryFrame);
    pub fn steer_normal(&mut self, tlm: &TelemetryFrame);
    pub fn steer_antinormal(&mut self, tlm: &TelemetryFrame);
    pub fn steer_radial_out(&mut self, tlm: &TelemetryFrame);
    pub fn steer_radial_in(&mut self, tlm: &TelemetryFrame);
}
```

### Pointing at a Target (No `steer_target` Method)

`ControlCommand` intentionally does **not** have a `steer_target` method—`TelemetryFrame` carries no handles and the host has no hidden target-tracking mode inside `COOKED_STEERING`. Instead, choose one of two explicit approaches:

1. **Cooked vector pointing (`steer_vector_eci`):** Query the target's ECI position via `ctx.orbit().predict_pos_vel(...)` (or `ctx.vessels().docking_port_facing(...)`) and steer toward the relative vector:
   ```rust
   let tgt_state = ctx.orbit().predict_pos_vel(target_handle, tlm.ut)?;
   let to_target_eci = tgt_state.pos_eci - tlm.pos_eci;
   cmd.steer_vector_eci(to_target_eci, tlm);
   ```
2. **Stock SAS target mode (`SasMode::Target`):** Delegate pointing to KSP's stock SAS autopilot (omit `COOKED_STEERING` / `OVERRIDE_SAS`):
   ```rust
   cmd.set_sas(true);
   cmd.set_sas_mode(SasMode::Target);
   ```

---

## Discrete Triggers, Toggles & Raw Casts

```rust
impl ControlCommand {
    pub fn trigger_stage(&mut self);
    pub fn trigger_stock_abort(&mut self);

    pub fn set_sas(&mut self, on: bool);
    pub fn set_rcs(&mut self, on: bool);
    pub fn set_gear(&mut self, on: bool);
    pub fn set_brakes(&mut self, on: bool);
    pub fn set_lights(&mut self, on: bool);

    pub fn set_sas_mode(&mut self, mode: SasMode);
    pub fn set_custom_ag(&mut self, group_1_to_10: u8, on: bool); // 1..=10; others ignored

    pub fn as_raw(&self) -> &krust_sys::ControlCommand;
    pub fn as_raw_mut(&mut self) -> &mut krust_sys::ControlCommand;
}
```

---

## How `CookedSteeringController` Works

When `ModeFlags::COOKED_STEERING` is set, the host disables stock SAS and runs `CookedSteeringController` + `CookedSteeringSolver` inside `vessel.OnFlyByWire`:

```text
  cooked_target_eci ──▶ Attitude Error (FRD) ──▶ Outer Loop (Angle -> Target Rate)
  (Quatd + LOCK_ROLL)    - Roll-free: nose +X     - Linear rate: kPos * |err|
                         - Roll-locked: 3-axis    - Torque-limited brake curve:
                                                    sqrt(2 * 0.6 * alpha_brake * |err|)
                                                            │
                                                            ▼
  FlightCtrlState ◀── Torque Normalization ◀── Inner Rate Loop + Gyro Feedforward
  (pitch/yaw/roll)     desired / avail_torque   - P + leaky anti-windup I (< 0.35 rad)
                                                - Euler feedforward: ω × (I · ω)
```

1. **Torque & MOI Aggregation:** On vessel load or modification (`GameEvents.onVesselWasModified`), `CookedSteeringController` caches every `ITorqueProvider` on the vessel:
   - `ModuleReactionWheel` (requiring `wheelState == Active` and `actuatorModeCycle != 2`, scaled by `authorityLimiter * 0.01`, without checking `rw.operational` so idle wheels never deadlock)
   - `ModuleRCS` / `ModuleRCSFX` (when vessel RCS is enabled, unshielded, and not flamed out, respecting per-axis `enablePitch`/`enableRoll`/`enableYaw`)
   - `ModuleGimbal` (when not gimbal-locked, respecting per-axis `enablePitch`/`enableRoll`/`enableYaw`)
   - `ModuleControlSurface` / `ModuleAeroSurface` (when not deployed or airstream-shielded, scaled by `|authorityLimiter| * 0.01` and an atmospheric dynamic-pressure authority factor from `0.0` in vacuum to `1.0` between `100 Pa` and `2000 Pa`, respecting `ignorePitch`/`ignoreRoll`/`ignoreYaw`)

   KSP torque (`kN·m` in `(pitch, roll, yaw)`) and `vessel.MOI` (`t·m²`) are converted into FRD `N·m` and `kg·m²` (`× 1000.0`).
2. **Critically Damped Gains:** From `cooked_max_stopping_time` (`0.0` = default `2.0 s`; solver clamps positive values to `[0.1, 20.0] s`), the solver chooses `tau_pos` and `tau_rate` so `kPos * tauRate <= 0.24`, keeping the closed loop critically damped/slightly overdamped even under physics warp.
3. **Live Geodesic Error:** `TelemetryFrame.steering_error_rad` reports the current geodesic error in radians (`PreviewSteeringError` computes it immediately on the tick a new target is commanded).

> **Atmospheric Control Surfaces (Aero Steering):** `CookedSteeringController` automatically blends `ModuleControlSurface` / `ModuleAeroSurface` aerodynamic torque with reaction wheels, RCS, and gimbals in atmosphere (`0.0` torque in vacuum when `atmDensity <= 1e-6 kg/m³` or `q <= 1e-4 kPa`, ramping linearly to full authority between `100 Pa` and `2000 Pa`).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/api-cooked-steering-flight.png`]**
>
> **Scene:** Rocket in mid-gravity-turn ascent over Kerbin (`~20–35 km` altitude) with engine plume visible.
> **Camera:** External chase view angled slightly behind and to the side of the rocket so its pitch-over angle along the prograde trajectory is clear.
> **UI State:** Unified kFSW terminal open in compact Flight Strip or expanded view showing `ASCENT` status, `cycles` usage bar, and a `0°–2°` steering error / active `COOKED_STEERING` telemetry readout.
> **Must Show:** The vessel cleanly tracking its gravity-turn attitude under `steer_heading_pitch` alongside the kFSW UI.

</div>
