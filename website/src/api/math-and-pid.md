# Math, PID & Direction Helpers

`krust::math` provides double-precision right-handed 3D vector/quaternion math (`Vec3d`, `Quatd`), a serializable `PidController` with anti-windup, and ECI steering direction helpers. All trigonometry and square roots route through `libm` so results are bit-consistent across `std` and `#![no_std]` builds.

---

## `Vec3d`

`#[repr(C)]` 3D double-precision vector (**24 bytes**, align `8`, matches `krust_sys::Vec3d`).

```rust
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct Vec3d {
    pub x: f64,
    pub y: f64,
    pub z: f64,
}
```

### Constants & Methods

```rust
impl Vec3d {
    pub const ZERO: Self;   // (0.0, 0.0, 0.0)
    pub const UNIT_X: Self; // (1.0, 0.0, 0.0)
    pub const UNIT_Y: Self; // (0.0, 1.0, 0.0)
    pub const UNIT_Z: Self; // (0.0, 0.0, 1.0)

    pub const fn new(x: f64, y: f64, z: f64) -> Self;
    pub const fn from_raw(raw: krust_sys::Vec3d) -> Self;
    pub const fn to_raw(self) -> krust_sys::Vec3d;

    pub fn dot(self, rhs: Self) -> f64;
    pub fn cross(self, rhs: Self) -> Self;
    pub fn norm_sq(self) -> f64;
    pub fn norm(self) -> f64;
    pub fn normalized(self) -> Self;                   // returns Vec3d::ZERO if non-finite or norm_sq <= 1e-24
    pub fn normalized_or(self, fallback: Self) -> Self;
    pub fn distance(self, other: Self) -> f64;
    pub fn lerp(self, other: Self, t: f64) -> Self;
}
```

Implements `Add`, `Sub`, `Neg`, `Mul<f64>`, `f64 * Vec3d`, `Div<f64>`, `AddAssign`, `SubAssign`, and `MulAssign<f64>`.

---

## `Quatd`

`#[repr(C)]` active unit Hamilton quaternion `(x, y, z, w)` (**32 bytes**, align `8`, matches `krust_sys::Quatd`). Rotates vectors via `v_dst = q * v_src * q*`. `Default` returns `Quatd::IDENTITY`.

```rust
#[repr(C)]
#[derive(Copy, Clone, Debug, PartialEq)]
pub struct Quatd {
    pub x: f64,
    pub y: f64,
    pub z: f64,
    pub w: f64,
}
```

### Constants & Methods

```rust
impl Quatd {
    pub const IDENTITY: Self; // (0.0, 0.0, 0.0, 1.0)

    pub const fn new(x: f64, y: f64, z: f64, w: f64) -> Self;
    pub const fn from_raw(raw: krust_sys::Quatd) -> Self;
    pub const fn to_raw(self) -> krust_sys::Quatd;

    /// Unit rotation from axis and angle in radians (IDENTITY if degenerate/non-finite).
    pub fn from_axis_angle(axis: Vec3d, angle_rad: f64) -> Self;

    /// Converts an orthonormal right-handed basis [c0 | c1 | c2] via Shepperd's 4-branch method.
    pub fn from_basis(c0: Vec3d, c1: Vec3d, c2: Vec3d) -> Self;

    /// Builds VesselBody (FRD) -> BodyInertial (ECI) from Topocentric ENU angles (radians):
    /// - `heading_rad`: clockwise from North toward East (0 = North, π/2 = East)
    /// - `pitch_rad`: elevation above local horizon (+π/2 = zenith, -π/2 = nadir)
    /// - `roll_rad`: clockwise roll around forward nose (+X)
    pub fn from_heading_pitch_roll(
        heading_rad: f64,
        pitch_rad: f64,
        roll_rad: f64,
        tlm: &TelemetryFrame,
    ) -> Self;

    /// Aligns +X (nose) with `forward_eci` and dorsal (-Z) toward `up_hint_eci`.
    pub fn from_look_dir(forward_eci: Vec3d, up_hint_eci: Vec3d) -> Self;

    pub const fn conjugate(self) -> Self;
    pub fn norm_sq(self) -> f64;
    pub fn norm(self) -> f64;
    pub fn normalized(self) -> Self;             // IDENTITY if non-finite or norm_sq <= 1e-24
    pub fn rotate_vec(self, v: Vec3d) -> Vec3d;  // active q * v * q*
    pub fn angular_error_rad(self, target: Self) -> f64; // shortest geodesic angle in [0, π]
}
```

Implements `Mul<Quatd>` (Hamilton composition `q_outer * q_inner`).

---

## `PidController`

`PidController` implements **derivative-on-measurement**, **clamped anti-windup**, and derives `serde::Serialize` / `serde::Deserialize` so controller gains and state persist seamlessly across KSP quicksave/quickload and hot-reload.

```rust
#[derive(Clone, Debug, serde::Serialize, serde::Deserialize)]
pub struct PidController {
    pub kp: f64,
    pub ki: f64,
    pub kd: f64,
    pub output_min: f64,
    pub output_max: f64,
    pub integral_min: f64,
    pub integral_max: f64,
    // private: integral: f64, prev_measurement: Option<f64>
}

impl PidController {
    pub fn new(kp: f64, ki: f64, kd: f64, output_min: f64, output_max: f64) -> Self;
    pub fn with_integral_limits(mut self, min: f64, max: f64) -> Self;
    pub fn set_output_limits(&mut self, min: f64, max: f64);
    pub fn set_integral_limits(&mut self, min: f64, max: f64);
    pub fn integral(&self) -> f64;
    pub fn reset(&mut self);
    pub fn update(&mut self, setpoint: f64, measurement: f64, dt: f64) -> f64;
}
```

### Design Behavior

- **Derivative-on-measurement:** Computes `-(measurement - prev) / dt` rather than `d(error)/dt`, preventing sharp derivative spikes ("derivative kick") when your guidance law changes `setpoint`. On the first call (or immediately after `reset()`), the derivative term is `0.0`.
- **Anti-windup integral clamping:** `PidController::new` defaults `integral_min`/`integral_max` to `[output_min / |ki|, output_max / |ki|]` (when `|ki| > 1e-12`). During `update`, integration pauses whenever the output is already saturated and `ki * error` would push it further past `output_min`/`output_max`.
- **Non-finite / zero-dt guard:** Returns `0.0` safely without corrupting internal state if `setpoint`, `measurement`, or `dt` is `NaN`/`Inf` or `dt <= 0.0`.

### Usage Snippet: Hover Throttle Controller

```rust
use krust::prelude::*;
use serde::{Deserialize, Serialize};

#[derive(Serialize, Deserialize)]
struct HoverState {
    vz_pid: PidController,
    target_alt_m: f64,
}

impl Default for HoverState {
    fn default() -> Self {
        Self {
            // Output throttle in [0.0, 1.0], tighter integral clamp to prevent hover bounce
            vz_pid: PidController::new(0.18, 0.05, 0.04, 0.0, 1.0)
                .with_integral_limits(-4.0, 4.0),
            target_alt_m: 100.0,
        }
    }
}

fn hover_tick(state: &mut HoverState, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
    let up = krust::math::vertical_up_eci(tlm);
    let vertical_speed = tlm.vel_srf.dot(up);

    // Outer loop: altitude error -> target vertical speed (clamped to ±15 m/s)
    let alt_err = state.target_alt_m - tlm.altitude_radar;
    let target_vz = (0.4 * alt_err).clamp(-15.0, 15.0);

    // Inner loop: vertical speed PID -> throttle
    let throttle = state.vz_pid.update(target_vz, vertical_speed, tlm.dt);
    cmd.steer_vector_eci(up, tlm);
    cmd.set_throttle(throttle as f32);
}
```

---

## ECI Direction Helpers

`krust::math` exports unit direction helpers in `BodyInertial` (ECI) with safe low-speed and singularity fallbacks:

```rust
pub const MIN_STEERING_SPEED_MPS: f64 = 1.0;

pub fn vertical_up_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn srf_prograde_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn srf_retrograde_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_prograde_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_retrograde_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_normal_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_antinormal_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_radial_out_eci(tlm: &TelemetryFrame) -> Vec3d;
pub fn orb_radial_in_eci(tlm: &TelemetryFrame) -> Vec3d;
```

- **Low-speed fallback (`MIN_STEERING_SPEED_MPS = 1.0`):** `srf_prograde_eci`, `srf_retrograde_eci`, `orb_prograde_eci`, and `orb_retrograde_eci` return `vertical_up_eci(tlm)` whenever the corresponding speed is `< 1.0 m/s` or non-finite, preventing wild attitude flips on the launchpad or at hover apex.
- **Angular-momentum degeneracy check:** `orb_normal_eci` (`pos_eci × vel_eci`), `orb_antinormal_eci`, `orb_radial_out_eci` (`vel_eci × h`), and `orb_radial_in_eci` require `|vel_eci| >= 1.0 m/s` and `sin(angle(pos_eci, vel_eci)) > 1e-3`. If degenerate (e.g., straight vertical ascent), `orb_normal_eci` falls back to `Vec3d::UNIT_Z` and `orb_radial_out_eci` falls back to `vertical_up_eci(tlm)`.
