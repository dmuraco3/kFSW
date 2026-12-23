# Telemetry & Coordinate Frames

Every 50 Hz `FixedUpdate` tick, the kFSW host samples the vessel's physical state, converts it from Unity's left-handed coordinate spaces into **right-handed SI units**, and passes a read-only [`TelemetryFrame`](#telemetryframe-field-reference) to `FlightSoftware::tick`.

---

## Coordinate Frames

All vectors and quaternions in the kWASM ABI follow **right-handed (`+X × +Y = +Z`)** conventions in **SI units** (`m`, `m/s`, `rad`, `rad/s`, `kg`, `N`, `s`, `Pa`).

### Frame Overview

| Frame Name | Origin | `+X` Axis | `+Y` Axis | `+Z` Axis | Used By |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **`BodyInertial` (ECI)** | `mainBody` center | Universal ref longitude `0°` (equatorial plane) | `90°` East (equatorial plane) | Celestial North Pole | `pos_eci`, `vel_eci`, `vel_srf`, `attitude_eci`, `OrbitState`, `BurnVector`, `DockingPortFacing`, `VecDrawFrame::BodyInertial*` |
| **`BodyFixed` (ECEF)** | `mainBody` center (rotates with body) | Prime meridian (`lat = 0, lon = 0`) | `lat = 0, lon = 90°E` | North Pole | Rotating surface reference (`body_rot_angle` gives ECI ↔ ECEF rotation around `+Z`) |
| **`Topocentric` (ENU)** | Vessel CoM | Local East | Local North | Local Up (radial outward) | `Quatd::from_heading_pitch_roll`, `steer_heading_pitch*`, `VecDrawFrame::TopocentricEnu` |
| **`VesselBody` (FRD)** | Vessel CoM (`ReferenceTransform`) | Forward (rocket nose / `Ref.up`) | Starboard / Right (`Ref.right`) | Ventral / Down (`Ref.forward`) | `ang_vel_body`, `ControlCommand` translation, `VesselBounds` |

### Axis Diagrams

```text
  BodyInertial (ECI) / BodyFixed (ECEF)         Topocentric (ENU) at Vessel CoM
  ─────────────────────────────────────         ───────────────────────────────
                +Z (North Pole)                               +Z (Up / Radial Out)
                │                                             │
                │                                             │     +Y (North)
                │                                             │    ╱
                └────────── +Y (90°E)                         │   ╱
               ╱                                              │  ╱
              ╱                                               └────────── +X (East)
             +X (0° Ref / Prime Meridian)

  Note: BodyFixed rotates relative to BodyInertial around +Z by `tlm.body_rot_angle` rad.
        At poles (`|cross(+Z, up)|² < 1e-12`), Topocentric ENU falls back to East = +Y_eci.
```

```text
  VesselBody (FRD) — Right-Handed Body Frame
  ──────────────────────────────────────────
                     -Z (Dorsal / Canopy)
                      ▲
                      │
                      │    +X (Forward / Nose = Ref.up)
                      │   ╱
                      │  ╱
          -Y (Port) ──┼──●─────────▶ +Y (Starboard = Ref.right)
                      │ CoM
                      │
                      ▼
                     +Z (Ventral / Belly = Ref.forward)

  Right-Hand Rule: +X (Forward) × +Y (Starboard) = +Z (Ventral)
  Angular Velocity (`ang_vel_body`):
    +x = roll right (clockwise looking forward)
    +y = pitch nose up (dorsal)
    +z = yaw nose right (starboard)
```

### `attitude_eci` Convention

`tlm.attitude_eci` (`Quatd`, `(x, y, z, w)`) is an **active unit Hamilton quaternion** that rotates a vector from `VesselBody` (FRD) into `BodyInertial` (ECI):

```text
  v_eci  = attitude_eci * v_body * attitude_eci.conjugate()
         = tlm.attitude_eci.rotate_vec(v_body)

  v_body = tlm.attitude_eci.conjugate().rotate_vec(v_eci)
```

For example, the vessel's nose direction in ECI is `tlm.attitude_eci.rotate_vec(Vec3d::UNIT_X)`. On the host, `attitude_eci` is constructed each tick from the orthonormal column basis `[ToEci(Ref.up) | ToEci(Ref.right) | ToEci(Ref.forward)]` using Shepperd's 4-branch method (`TelemetryMath::QuatFromBasis`).

---

## KSP 1.12.5 Frame Conversions (`.xzy` Note)

KSP's internal Unity world space is **left-handed Y-up** (`(x, y, z)`), switches to a rotating reference frame below `body.inverseRotThresholdAltitude` (~100 km on Kerbin), shifts origins via `FloatingOrigin`, and expresses angular velocities in left-handed `ReferenceTransform` axes.

kFSW normalizes all of these at the host boundary:

| KSP 1.12.5 Source | KSP Representation | kFSW Host Conversion | Resulting ABI Field |
| :--- | :--- | :--- | :--- |
| `vessel.orbit.pos`, `vessel.orbit.vel` | Already body-centered RH Z-up (`+Z` = North) | Direct pass-through | `pos_eci`, `vel_eci` |
| Arbitrary Unity world vector `(x, y, z)` (e.g. `srf_velocity`, `Ref.up/right/forward`, `ManeuverNode.GetBurnVector`) | Unity LH Y-up | **`TelemetryMath.ConvertUnityWorldToEci` (`.xzy`: `(x, z, y)`)** | `vel_srf`, `attitude_eci`, `BurnVector.dv_eci` |
| `vessel.angularVelocity` `(wx, wy, wz)` | LH `(pitch_x, roll_y, yaw_z)` | **`(-wy, -wx, -wz)`** | `ang_vel_body` (RH FRD `rad/s`) |
| `orbit.inclination`, `orbit.LAN`, `orbit.argumentOfPeriapsis`, `vessel.latitude`, `vessel.longitude`, `mainBody.directRotAngle` | Degrees | `* (π / 180)` | `inclination`, `lan`, `arg_pe`, `latitude`, `longitude`, `body_rot_angle` (`rad`) |
| `orbit.trueAnomaly` | Already radians in KSP 1.12.5 | Direct pass-through | `true_anomaly` (`rad`) |

> **Why `.xzy` and NOT `Planetarium.Zup.WorldToLocal`?**
>
> Verified against KSP 1.12.5 IL (`OrbitDriver.TrackRigidbody` → `Orbit.UpdateFromStateVectors` → `Orbit.UpdateFromFixedVectors`): KSP's `Planetarium.Zup.LocalToWorld` and `Planetarium.Zup.WorldToLocal` cancel internally, so `orbit.pos` and `orbit.vel` already equal `(worldVec).xzy` at **all** altitudes (both below and above `inverseRotThresholdAltitude`). Applying `Planetarium.Zup.WorldToLocal` to Unity world vectors would double-rotate them relative to `orbit.pos` and `orbit.vel` below 100 km.

---

## `TelemetryFrame` Field Reference

`krust::TelemetryFrame` is a `#[repr(C)]` struct of **416 bytes** (`align 8`, zero implicit padding), layout-verified at compile time against `krust_sys::TelemetryFrame` (`TLM_SIZE = 416`).

| Offset | Field | Rust Type | Unit | Frame | Description |
| ---: | :--- | :--- | :--- | :--- | :--- |
| `0` | `struct_size` | `u32` | bytes | — | Always `416` (`TLM_SIZE`) |
| `4` | `tick_count` | `u32` | ticks | — | Monotonic 50 Hz tick counter for this CPU |
| `8` | `ut` | `f64` | `s` | — | Universal Time (`Planetarium.GetUniversalTime()`) |
| `16` | `met` | `f64` | `s` | — | Mission Elapsed Time (`vessel.missionTime`) |
| `24` | `dt` | `f64` | `s` | — | Fixed physics delta time (`TimeWarp.fixedDeltaTime`) |
| `32` | `pos_eci` | `Vec3d` | `m` | `BodyInertial` | Vessel position relative to `mainBody` center |
| `56` | `vel_eci` | `Vec3d` | `m/s` | `BodyInertial` | Orbital velocity |
| `80` | `vel_srf` | `Vec3d` | `m/s` | `BodyInertial` | Surface-relative velocity (`vessel.srf_velocity.xzy`) |
| `104` | `attitude_eci` | `Quatd` | — | `VesselBody` → `BodyInertial` | Active Hamilton rotation from FRD to ECI |
| `136` | `ang_vel_body` | `Vec3d` | `rad/s` | `VesselBody` (FRD) | Angular velocity (`+x` roll, `+y` pitch, `+z` yaw) |
| `160` | `altitude_asl` | `f64` | `m` | — | Altitude above sea level |
| `168` | `altitude_radar` | `f64` | `m` | — | Radar altitude above terrain or water |
| `176` | `latitude` | `f64` | `rad` | Geodetic | Geodetic latitude (`[-π/2, +π/2]`) |
| `184` | `longitude` | `f64` | `rad` | Geodetic | Geodetic longitude (`[-π, +π]`) |
| `192` | `apoapsis` | `f64` | `m` | — | Current orbit apoapsis altitude ASL (`orbit.ApA`) |
| `200` | `periapsis` | `f64` | `m` | — | Current orbit periapsis altitude ASL (`orbit.PeA`) |
| `208` | `time_to_ap` | `f64` | `s` | — | Time to apoapsis (`orbit.timeToAp`) |
| `216` | `time_to_pe` | `f64` | `s` | — | Time to periapsis (`orbit.timeToPe`) |
| `224` | `inclination` | `f64` | `rad` | `BodyInertial` | Orbital inclination |
| `232` | `eccentricity` | `f64` | — | — | Orbital eccentricity (dimensionless) |
| `240` | `semi_major_axis` | `f64` | `m` | — | Semi-major axis |
| `248` | `lan` | `f64` | `rad` | `BodyInertial` | Longitude of ascending node |
| `256` | `arg_pe` | `f64` | `rad` | Orbital | Argument of periapsis |
| `264` | `true_anomaly` | `f64` | `rad` | Orbital | True anomaly |
| `272` | `mass` | `f64` | `kg` | — | Total vessel mass (`vessel.totalMass * 1000.0`) |
| `280` | `max_thrust` | `f64` | `N` | — | Available max thrust across ignited, non-flamed-out engines |
| `288` | `current_thrust` | `f64` | `N` | — | Current actual thrust across active engines |
| `296` | `isp` | `f64` | `s` | — | Combined effective specific impulse of active engines (`0.0` if no thrust) |
| `304` | `dynamic_pressure` | `f64` | `Pa` | — | Dynamic pressure `q` |
| `312` | `static_pressure` | `f64` | `Pa` | — | Static atmospheric pressure |
| `320` | `atm_density` | `f64` | `kg/m³` | — | Atmospheric density `ρ` |
| `328` | `mach` | `f64` | — | — | Mach number (dimensionless) |
| `336` | `body_mu` | `f64` | `m³/s²` | — | Current `mainBody.gravParameter` (`GM`) |
| `344` | `body_radius` | `f64` | `m` | — | Current `mainBody.Radius` |
| `352` | `electric_charge` | `f64` | EC | — | Current connected vessel ElectricCharge |
| `360` | `electric_charge_max` | `f64` | EC | — | Max connected vessel ElectricCharge |
| `368` | `commnet_signal` | `f64` | `[0, 1]` | — | CommNet signal strength (`0.0` if disconnected) |
| `376` | `main_body_id` | `i32` | — | — | Non-owning `FlightGlobals.Bodies` index (`-1` if none); use `ctx.bodies().current()` for a `Body` handle |
| `380` | `target_type` | `u32` | — | — | Raw target kind (`0=NONE, 1=VESSEL, 2=BODY, 3=PART_OR_DOCKING_PORT`); prefer `tlm.target_kind()` |
| `384` | `body_rot_angle` | `f64` | `rad` | — | `mainBody.directRotAngle` in radians (ECI ↔ ECEF rotation angle) |
| `392` | `current_stage` | `i32` | — | — | Current KSP stage index (`vessel.currentStage`) |
| `396` | `situation` | `Situation` | — | — | Vessel situation (`u32` transparent wrapper) |
| `400` | `flags` | `TlmFlags` | — | — | Status bitmask (`u32` bitflags) |
| `404` | `action_groups` | `u32` | — | — | Bitmask of Custom01–Custom10 (`BIT0..BIT9`); prefer `tlm.action_group(1..=10)` |
| `408` | `steering_error_rad` | `f64` | `rad` | — | Geodesic angular error to active cooked-steering target (`0.0` if inactive) |

---

## `TelemetryFrame` Helper Methods

```rust
impl TelemetryFrame {
    pub fn new() -> Self;
    pub fn speed_srf(&self) -> f64;
    pub fn speed_eci(&self) -> f64;
    pub fn has_flag(&self, flag: TlmFlags) -> bool;
    pub fn has_control_auth(&self) -> bool;
    pub fn sas_on(&self) -> bool;
    pub fn rcs_on(&self) -> bool;
    pub fn gear_on(&self) -> bool;
    pub fn brakes_on(&self) -> bool;
    pub fn lights_on(&self) -> bool;
    pub fn resumed_from_warp(&self) -> bool;
    pub fn flameout_detected(&self) -> bool;
    pub fn action_group(&self, group_1_to_10: u8) -> bool; // 1..=10; out of range returns false
    pub fn target_kind(&self) -> TargetType;
    pub fn as_raw(&self) -> &krust_sys::TelemetryFrame;
    pub fn as_raw_mut(&mut self) -> &mut krust_sys::TelemetryFrame;
}
```

---

## Status Bitflags & Value Types

### `TlmFlags`

`TlmFlags` is a `bitflags!` `u32` mask in `tlm.flags`:

| Constant | Bit | Meaning |
| :--- | :--- | :--- |
| `TlmFlags::SAS_ON` | `1 << 0` | Stock SAS action group is enabled |
| `TlmFlags::RCS_ON` | `1 << 1` | RCS action group is enabled |
| `TlmFlags::GEAR_ON` | `1 << 2` | Landing gear action group is deployed |
| `TlmFlags::BRAKES_ON` | `1 << 3` | Wheel/airbrakes action group is active |
| `TlmFlags::LIGHTS_ON` | `1 << 4` | Vessel lights action group is on |
| `TlmFlags::HAS_CONTROL_AUTH` | `1 << 5` | This CPU holds `ControlAuthority` and writes to `FlightCtrlState` |
| `TlmFlags::RESUMED_FROM_WARP` | `1 << 6` | First active tick after unpacking from on-rails timewarp |
| `TlmFlags::FLAMEOUT_DETECTED` | `1 << 7` | At least one ignited active engine is currently flamed out |

### `Situation`

`Situation(pub u32)` is a UB-free transparent wrapper providing both `SCREAMING_SNAKE_CASE` constants and `PascalCase` aliases, plus `as_str(&self) -> &'static str`:

| Constant | Alias | Value | `as_str()` |
| :--- | :--- | :---: | :--- |
| `Situation::PRELAUNCH` | `Situation::Prelaunch` | `0` | `"PRELAUNCH"` |
| `Situation::LANDED` | `Situation::Landed` | `1` | `"LANDED"` |
| `Situation::SPLASHED` | `Situation::Splashed` | `2` | `"SPLASHED"` |
| `Situation::FLYING` | `Situation::Flying` | `3` | `"FLYING"` |
| `Situation::SUB_ORBITAL` | `Situation::SubOrbital` | `4` | `"SUB_ORBITAL"` |
| `Situation::ORBITING` | `Situation::Orbiting` | `5` | `"ORBITING"` |
| `Situation::ESCAPING` | `Situation::Escaping` | `6` | `"ESCAPING"` |
| `Situation::DOCKED` | `Situation::Docked` | `7` | `"DOCKED"` |

### `TargetType`

`TargetType(pub u32)` wraps `tlm.target_type` (returned by `tlm.target_kind()`):

| Constant | Value | Meaning |
| :--- | :---: | :--- |
| `TargetType::NONE` | `0` | No target selected |
| `TargetType::VESSEL` | `1` | Another vessel is targeted (`Target::into_vessel`) |
| `TargetType::BODY` | `2` | A celestial body is targeted (`Target::into_body`) |
| `TargetType::PART_OR_DOCKING_PORT` | `3` | A part / docking port is targeted (`Target::into_part`) |
