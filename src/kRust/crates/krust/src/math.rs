//! Right-handed double-precision aerospace math (`Vec3d`, `Quatd`) and PID control.
//!
//! All trigonometric and square-root operations go through `libm` so results are identical
//! under `std` and `no_std`.

use core::ops::{Add, AddAssign, Div, Mul, MulAssign, Neg, Sub, SubAssign};

use crate::types::TelemetryFrame;

#[inline]
fn sanitize_f64(value: f64) -> f64 {
    if value.is_finite() {
        value
    } else {
        0.0
    }
}

/// Right-handed 3D double-precision vector (size 24, align 8; matches `krust_sys::Vec3d`).
#[repr(C)]
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct Vec3d {
    pub x: f64,
    pub y: f64,
    pub z: f64,
}

impl Vec3d {
    pub const ZERO: Self = Self::new(0.0, 0.0, 0.0);
    pub const UNIT_X: Self = Self::new(1.0, 0.0, 0.0);
    pub const UNIT_Y: Self = Self::new(0.0, 1.0, 0.0);
    pub const UNIT_Z: Self = Self::new(0.0, 0.0, 1.0);

    #[inline]
    pub const fn new(x: f64, y: f64, z: f64) -> Self {
        Self { x, y, z }
    }

    #[inline]
    pub const fn from_raw(raw: krust_sys::Vec3d) -> Self {
        Self {
            x: raw.x,
            y: raw.y,
            z: raw.z,
        }
    }

    #[inline]
    pub const fn to_raw(self) -> krust_sys::Vec3d {
        krust_sys::Vec3d {
            x: self.x,
            y: self.y,
            z: self.z,
        }
    }

    #[inline]
    pub fn dot(self, rhs: Self) -> f64 {
        (self.x * rhs.x) + (self.y * rhs.y) + (self.z * rhs.z)
    }

    #[inline]
    pub fn cross(self, rhs: Self) -> Self {
        Self {
            x: (self.y * rhs.z) - (self.z * rhs.y),
            y: (self.z * rhs.x) - (self.x * rhs.z),
            z: (self.x * rhs.y) - (self.y * rhs.x),
        }
    }

    #[inline]
    pub fn norm_sq(self) -> f64 {
        self.dot(self)
    }

    #[inline]
    pub fn norm(self) -> f64 {
        libm::sqrt(self.norm_sq())
    }

    /// Normalizes this vector, returning [`Self::ZERO`] if non-finite or near-zero.
    #[inline]
    pub fn normalized(self) -> Self {
        self.normalized_or(Self::ZERO)
    }

    /// Normalizes this vector, returning `fallback` if non-finite or near-zero.
    #[inline]
    pub fn normalized_or(self, fallback: Self) -> Self {
        if !self.x.is_finite() || !self.y.is_finite() || !self.z.is_finite() {
            return fallback;
        }
        let nsq = self.norm_sq();
        if !nsq.is_finite() || nsq <= 1e-24 {
            return fallback;
        }
        let inv = 1.0 / libm::sqrt(nsq);
        Self {
            x: self.x * inv,
            y: self.y * inv,
            z: self.z * inv,
        }
    }

    #[inline]
    pub fn distance(self, other: Self) -> f64 {
        (self - other).norm()
    }

    #[inline]
    pub fn lerp(self, other: Self, t: f64) -> Self {
        Self {
            x: self.x + (other.x - self.x) * t,
            y: self.y + (other.y - self.y) * t,
            z: self.z + (other.z - self.z) * t,
        }
    }
}

impl Add for Vec3d {
    type Output = Self;
    #[inline]
    fn add(self, rhs: Self) -> Self {
        Self::new(self.x + rhs.x, self.y + rhs.y, self.z + rhs.z)
    }
}

impl Sub for Vec3d {
    type Output = Self;
    #[inline]
    fn sub(self, rhs: Self) -> Self {
        Self::new(self.x - rhs.x, self.y - rhs.y, self.z - rhs.z)
    }
}

impl Neg for Vec3d {
    type Output = Self;
    #[inline]
    fn neg(self) -> Self {
        Self::new(-self.x, -self.y, -self.z)
    }
}

impl Mul<f64> for Vec3d {
    type Output = Self;
    #[inline]
    fn mul(self, rhs: f64) -> Self {
        Self::new(self.x * rhs, self.y * rhs, self.z * rhs)
    }
}

impl Mul<Vec3d> for f64 {
    type Output = Vec3d;
    #[inline]
    fn mul(self, rhs: Vec3d) -> Vec3d {
        rhs * self
    }
}

impl Div<f64> for Vec3d {
    type Output = Self;
    #[inline]
    fn div(self, rhs: f64) -> Self {
        Self::new(self.x / rhs, self.y / rhs, self.z / rhs)
    }
}

impl AddAssign for Vec3d {
    #[inline]
    fn add_assign(&mut self, rhs: Self) {
        self.x += rhs.x;
        self.y += rhs.y;
        self.z += rhs.z;
    }
}

impl SubAssign for Vec3d {
    #[inline]
    fn sub_assign(&mut self, rhs: Self) {
        self.x -= rhs.x;
        self.y -= rhs.y;
        self.z -= rhs.z;
    }
}

impl MulAssign<f64> for Vec3d {
    #[inline]
    fn mul_assign(&mut self, rhs: f64) {
        self.x *= rhs;
        self.y *= rhs;
        self.z *= rhs;
    }
}

/// Active unit Hamilton quaternion `(x, y, z, w)` (size 32, align 8; matches `krust_sys::Quatd`).
///
/// Rotates vectors via `v_dst = q * v_src * q*`.
#[repr(C)]
#[derive(Copy, Clone, Debug, PartialEq)]
pub struct Quatd {
    pub x: f64,
    pub y: f64,
    pub z: f64,
    pub w: f64,
}

impl Default for Quatd {
    #[inline]
    fn default() -> Self {
        Self::IDENTITY
    }
}

impl Quatd {
    pub const IDENTITY: Self = Self::new(0.0, 0.0, 0.0, 1.0);

    #[inline]
    pub const fn new(x: f64, y: f64, z: f64, w: f64) -> Self {
        Self { x, y, z, w }
    }

    #[inline]
    pub const fn from_raw(raw: krust_sys::Quatd) -> Self {
        Self {
            x: raw.x,
            y: raw.y,
            z: raw.z,
            w: raw.w,
        }
    }

    #[inline]
    pub const fn to_raw(self) -> krust_sys::Quatd {
        krust_sys::Quatd {
            x: self.x,
            y: self.y,
            z: self.z,
            w: self.w,
        }
    }

    /// Constructs a unit rotation quaternion from an axis and angle in radians.
    ///
    /// Falls back to [`Self::IDENTITY`] if `axis` is degenerate or any input is non-finite.
    pub fn from_axis_angle(axis: Vec3d, angle_rad: f64) -> Self {
        if !angle_rad.is_finite() {
            return Self::IDENTITY;
        }
        let unit = axis.normalized();
        if unit.norm_sq() <= 1e-24 {
            return Self::IDENTITY;
        }
        let half = 0.5 * angle_rad;
        let s = libm::sin(half);
        let c = libm::cos(half);
        Self::new(unit.x * s, unit.y * s, unit.z * s, c).normalized()
    }

    /// Converts an orthonormal right-handed basis matrix `[c0 | c1 | c2]` into an active unit
    /// Hamilton quaternion using Shepperd's 4-branch method (matching `TelemetryMath.QuatFromBasis`).
    ///
    /// Falls back to [`Self::IDENTITY`] if non-finite or degenerate.
    pub fn from_basis(c0: Vec3d, c1: Vec3d, c2: Vec3d) -> Self {
        let (m00, m01, m02) = (c0.x, c1.x, c2.x);
        let (m10, m11, m12) = (c0.y, c1.y, c2.y);
        let (m20, m21, m22) = (c0.z, c1.z, c2.z);

        if !m00.is_finite()
            || !m01.is_finite()
            || !m02.is_finite()
            || !m10.is_finite()
            || !m11.is_finite()
            || !m12.is_finite()
            || !m20.is_finite()
            || !m21.is_finite()
            || !m22.is_finite()
        {
            return Self::IDENTITY;
        }

        let len_sq0 = c0.norm_sq();
        let len_sq1 = c1.norm_sq();
        let len_sq2 = c2.norm_sq();
        if !len_sq0.is_finite()
            || !len_sq1.is_finite()
            || !len_sq2.is_finite()
            || len_sq0 <= 1e-12
            || len_sq1 <= 1e-12
            || len_sq2 <= 1e-12
        {
            return Self::IDENTITY;
        }

        let det = c0.dot(c1.cross(c2));
        if !det.is_finite() || libm::fabs(det) <= 1e-12 {
            return Self::IDENTITY;
        }

        let trace = m00 + m11 + m22;
        let (x, y, z, w) = if trace > 0.0 {
            let rad = trace + 1.0;
            if !rad.is_finite() || rad <= 1e-12 {
                return Self::IDENTITY;
            }
            let s = 2.0 * libm::sqrt(rad);
            ((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25 * s)
        } else if m00 > m11 && m00 > m22 {
            let rad = 1.0 + m00 - m11 - m22;
            if !rad.is_finite() || rad <= 1e-12 {
                return Self::IDENTITY;
            }
            let s = 2.0 * libm::sqrt(rad);
            (0.25 * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s)
        } else if m11 > m22 {
            let rad = 1.0 - m00 + m11 - m22;
            if !rad.is_finite() || rad <= 1e-12 {
                return Self::IDENTITY;
            }
            let s = 2.0 * libm::sqrt(rad);
            ((m01 + m10) / s, 0.25 * s, (m12 + m21) / s, (m02 - m20) / s)
        } else {
            let rad = 1.0 - m00 - m11 + m22;
            if !rad.is_finite() || rad <= 1e-12 {
                return Self::IDENTITY;
            }
            let s = 2.0 * libm::sqrt(rad);
            ((m02 + m20) / s, (m12 + m21) / s, 0.25 * s, (m10 - m01) / s)
        };

        Self::new(x, y, z, w).normalized()
    }

    /// Builds a `VesselBody` (FRD) → `BodyInertial` (ECI) target attitude from local topocentric
    /// heading, pitch, and roll angles (radians).
    ///
    /// - `heading_rad`: clockwise from local North toward East (`0` = North, `π/2` = East).
    /// - `pitch_rad`: elevation above the local horizon (`+π/2` = zenith, `-π/2` = nadir).
    /// - `roll_rad`: clockwise roll around the forward nose (`+X`).
    ///
    /// Uses the `ARCHITECTURE.md` §5 pole fallback (`east = +Y` when `cross(+Z, up)` has squared
    /// norm `< 1e-12`) and falls back to `horiz_dir × up` at exact zenith/nadir pitch.
    pub fn from_heading_pitch_roll(
        heading_rad: f64,
        pitch_rad: f64,
        roll_rad: f64,
        tlm: &TelemetryFrame,
    ) -> Self {
        let heading = sanitize_f64(heading_rad);
        let pitch = sanitize_f64(pitch_rad);
        let roll = sanitize_f64(roll_rad);

        let up = tlm.pos_eci.normalized_or(Vec3d::UNIT_Z);
        let raw_east = Vec3d::UNIT_Z.cross(up);
        let east = if raw_east.norm_sq() < 1e-12 {
            Vec3d::UNIT_Y
        } else {
            raw_east.normalized_or(Vec3d::UNIT_Y)
        };
        let north = up.cross(east).normalized_or(Vec3d::UNIT_X);

        let horiz_dir = (north * libm::cos(heading) + east * libm::sin(heading)).normalized();
        let forward = (horiz_dir * libm::cos(pitch) + up * libm::sin(pitch)).normalized_or(up);

        let raw_starboard = forward.cross(up);
        let starboard_0 = if raw_starboard.norm_sq() < 1e-12 {
            horiz_dir.cross(up).normalized_or(east)
        } else {
            raw_starboard.normalized_or(east)
        };
        let ventral_0 = forward.cross(starboard_0).normalized_or(-up);

        let cr = libm::cos(roll);
        let sr = libm::sin(roll);
        // Clockwise roll around +X curls +Y (starboard) toward +Z (ventral).
        let starboard = (starboard_0 * cr + ventral_0 * sr).normalized_or(starboard_0);
        let ventral = (forward.cross(starboard)).normalized_or(ventral_0);

        Self::from_basis(forward, starboard, ventral)
    }

    /// Builds a `VesselBody` (FRD) → `BodyInertial` (ECI) quaternion aligning `+X` (nose) with
    /// `forward_eci` and dorsal (`-Z`) as close as possible to `up_hint_eci`.
    pub fn from_look_dir(forward_eci: Vec3d, up_hint_eci: Vec3d) -> Self {
        let forward = forward_eci.normalized_or(Vec3d::UNIT_X);
        let up_hint = up_hint_eci.normalized_or(Vec3d::UNIT_Z);

        let raw_starboard = forward.cross(up_hint);
        let starboard = if raw_starboard.norm_sq() < 1e-12 {
            let fallback = if libm::fabs(forward.z) < 0.9 {
                Vec3d::UNIT_Z
            } else {
                Vec3d::UNIT_Y
            };
            forward.cross(fallback).normalized_or(Vec3d::UNIT_Y)
        } else {
            raw_starboard.normalized_or(Vec3d::UNIT_Y)
        };
        let ventral = forward.cross(starboard).normalized_or(Vec3d::UNIT_Z);

        Self::from_basis(forward, starboard, ventral)
    }

    #[inline]
    pub const fn conjugate(self) -> Self {
        Self::new(-self.x, -self.y, -self.z, self.w)
    }

    #[inline]
    pub fn norm_sq(self) -> f64 {
        (self.x * self.x) + (self.y * self.y) + (self.z * self.z) + (self.w * self.w)
    }

    #[inline]
    pub fn norm(self) -> f64 {
        libm::sqrt(self.norm_sq())
    }

    /// Normalizes this quaternion, returning [`Self::IDENTITY`] if non-finite or degenerate.
    #[inline]
    pub fn normalized(self) -> Self {
        if !self.x.is_finite() || !self.y.is_finite() || !self.z.is_finite() || !self.w.is_finite()
        {
            return Self::IDENTITY;
        }
        let nsq = self.norm_sq();
        if !nsq.is_finite() || nsq <= 1e-24 {
            return Self::IDENTITY;
        }
        let inv = 1.0 / libm::sqrt(nsq);
        Self::new(self.x * inv, self.y * inv, self.z * inv, self.w * inv)
    }

    #[inline]
    fn is_unit_candidate(self) -> bool {
        self.x.is_finite()
            && self.y.is_finite()
            && self.z.is_finite()
            && self.w.is_finite()
            && self.norm_sq() > 1e-24
    }

    /// Rotates `v` by this active Hamilton quaternion (`q * v * q*`).
    pub fn rotate_vec(self, v: Vec3d) -> Vec3d {
        let vx = sanitize_f64(v.x);
        let vy = sanitize_f64(v.y);
        let vz = sanitize_f64(v.z);
        if !self.is_unit_candidate() {
            return Vec3d::new(vx, vy, vz);
        }
        let q = self.normalized();
        let qv = Vec3d::new(q.x, q.y, q.z);
        let sv = Vec3d::new(vx, vy, vz);
        let t = qv.cross(sv) * 2.0;
        let r = sv + t * q.w + qv.cross(t);
        Vec3d::new(sanitize_f64(r.x), sanitize_f64(r.y), sanitize_f64(r.z))
    }

    /// Shortest geodesic rotation angle in radians (`[0, π]`) between `self` and `target`.
    pub fn angular_error_rad(self, target: Self) -> f64 {
        if !self.is_unit_candidate() || !target.is_unit_candidate() {
            return 0.0;
        }
        let err = target.normalized() * self.normalized().conjugate();
        let vec_norm = libm::sqrt((err.x * err.x) + (err.y * err.y) + (err.z * err.z));
        2.0 * libm::atan2(vec_norm, libm::fabs(err.w))
    }
}

impl Mul for Quatd {
    type Output = Self;

    #[inline]
    fn mul(self, rhs: Self) -> Self {
        Self {
            x: (self.w * rhs.x) + (self.x * rhs.w) + (self.y * rhs.z) - (self.z * rhs.y),
            y: (self.w * rhs.y) - (self.x * rhs.z) + (self.y * rhs.w) + (self.z * rhs.x),
            z: (self.w * rhs.z) + (self.x * rhs.y) - (self.y * rhs.x) + (self.z * rhs.w),
            w: (self.w * rhs.w) - (self.x * rhs.x) - (self.y * rhs.y) - (self.z * rhs.z),
        }
    }
}

/// Serializable PID controller with anti-windup integral clamping and derivative-on-measurement.
#[derive(Clone, Debug, serde::Serialize, serde::Deserialize)]
pub struct PidController {
    pub kp: f64,
    pub ki: f64,
    pub kd: f64,
    pub output_min: f64,
    pub output_max: f64,
    pub integral_min: f64,
    pub integral_max: f64,
    integral: f64,
    prev_measurement: Option<f64>,
}

impl PidController {
    /// Creates a new PID controller with output limits `[output_min, output_max]`.
    ///
    /// Default integral bounds are scaled to keep `ki * integral` within `[output_min, output_max]`.
    pub fn new(kp: f64, ki: f64, kd: f64, output_min: f64, output_max: f64) -> Self {
        let kp = sanitize_f64(kp);
        let ki = sanitize_f64(ki);
        let kd = sanitize_f64(kd);
        let (out_min, out_max) = ordered_limits(output_min, output_max);
        let abs_ki = libm::fabs(ki);
        let (int_min, int_max) = if abs_ki > 1e-12 {
            ordered_limits(out_min / abs_ki, out_max / abs_ki)
        } else {
            (out_min, out_max)
        };
        Self {
            kp,
            ki,
            kd,
            output_min: out_min,
            output_max: out_max,
            integral_min: int_min,
            integral_max: int_max,
            integral: 0.0,
            prev_measurement: None,
        }
    }

    /// Overrides the raw integral accumulator bounds `[min, max]` (builder style).
    pub fn with_integral_limits(mut self, min: f64, max: f64) -> Self {
        self.set_integral_limits(min, max);
        self
    }

    /// Updates output saturation limits `[min, max]`.
    pub fn set_output_limits(&mut self, min: f64, max: f64) {
        let (lo, hi) = ordered_limits(min, max);
        self.output_min = lo;
        self.output_max = hi;
    }

    /// Updates integral accumulator limits `[min, max]` and clamps the current integral.
    pub fn set_integral_limits(&mut self, min: f64, max: f64) {
        let (lo, hi) = ordered_limits(min, max);
        self.integral_min = lo;
        self.integral_max = hi;
        self.integral = safe_clamp(self.integral, lo, hi);
    }

    /// Returns the current accumulated integral state.
    #[inline]
    pub fn integral(&self) -> f64 {
        self.integral
    }

    /// Clears the integral accumulator and previous measurement history.
    pub fn reset(&mut self) {
        self.integral = 0.0;
        self.prev_measurement = None;
    }

    /// Computes one PID step using derivative-on-measurement and clamped anti-windup.
    ///
    /// Returns `0.0` if `dt <= 0.0` or any input is non-finite. On the first call (or after
    /// [`Self::reset`]), the derivative term is `0.0`.
    pub fn update(&mut self, setpoint: f64, measurement: f64, dt: f64) -> f64 {
        if !setpoint.is_finite() || !measurement.is_finite() || !dt.is_finite() || dt <= 0.0 {
            return 0.0;
        }

        let (out_min, out_max) = ordered_limits(self.output_min, self.output_max);
        let (int_min, int_max) = ordered_limits(self.integral_min, self.integral_max);

        let error = setpoint - measurement;
        let derivative = match self.prev_measurement {
            Some(prev) => -(measurement - prev) / dt,
            None => 0.0,
        };

        let p = self.kp * error;
        let d = self.kd * derivative;

        let (next_integral, i_term) = if self.ki == 0.0 || !self.ki.is_finite() {
            (self.integral, 0.0)
        } else {
            let candidate_i = safe_clamp(self.integral + error * dt, int_min, int_max);
            let candidate_out = p + (self.ki * candidate_i) + d;
            let pushes_high = candidate_out > out_max && (self.ki * error) > 0.0;
            let pushes_low = candidate_out < out_min && (self.ki * error) < 0.0;
            if !pushes_high && !pushes_low {
                (candidate_i, self.ki * candidate_i)
            } else {
                (self.integral, self.ki * self.integral)
            }
        };

        let output = p + i_term + d;
        if !output.is_finite() {
            return 0.0;
        }

        self.prev_measurement = Some(measurement);
        self.integral = next_integral;
        safe_clamp(output, out_min, out_max)
    }
}

#[inline]
fn safe_clamp(val: f64, min: f64, max: f64) -> f64 {
    let v = sanitize_f64(val);
    let (lo, hi) = ordered_limits(min, max);
    v.clamp(lo, hi)
}

/// Minimum speed threshold (m/s) before velocity-derived steering directions fall back to local up.
pub const MIN_STEERING_SPEED_MPS: f64 = 1.0;

/// Returns the local vertical-up unit vector in `BodyInertial` (ECI), falling back to `+Z`.
#[inline]
pub fn vertical_up_eci(tlm: &TelemetryFrame) -> Vec3d {
    tlm.pos_eci.normalized_or(Vec3d::UNIT_Z)
}

/// Returns the surface-relative prograde unit vector in `BodyInertial` (ECI),
/// falling back to local vertical-up when `|vel_srf| < 1.0 m/s` or non-finite.
#[inline]
pub fn srf_prograde_eci(tlm: &TelemetryFrame) -> Vec3d {
    unit_vel_or_up(tlm.vel_srf, tlm)
}

/// Returns the surface-relative retrograde unit vector in `BodyInertial` (ECI),
/// falling back to local vertical-up when `|vel_srf| < 1.0 m/s` or non-finite.
#[inline]
pub fn srf_retrograde_eci(tlm: &TelemetryFrame) -> Vec3d {
    let speed = tlm.vel_srf.norm();
    if speed.is_finite() && speed >= MIN_STEERING_SPEED_MPS {
        -(tlm.vel_srf / speed)
    } else {
        vertical_up_eci(tlm)
    }
}

/// Returns the orbital prograde unit vector in `BodyInertial` (ECI),
/// falling back to local vertical-up when `|vel_eci| < 1.0 m/s` or non-finite.
#[inline]
pub fn orb_prograde_eci(tlm: &TelemetryFrame) -> Vec3d {
    unit_vel_or_up(tlm.vel_eci, tlm)
}

/// Returns the orbital retrograde unit vector in `BodyInertial` (ECI),
/// falling back to local vertical-up when `|vel_eci| < 1.0 m/s` or non-finite.
#[inline]
pub fn orb_retrograde_eci(tlm: &TelemetryFrame) -> Vec3d {
    let speed = tlm.vel_eci.norm();
    if speed.is_finite() && speed >= MIN_STEERING_SPEED_MPS {
        -(tlm.vel_eci / speed)
    } else {
        vertical_up_eci(tlm)
    }
}

/// Returns the orbital normal unit vector (`pos_eci × vel_eci`, normalized) in ECI,
/// falling back to `+Z` if angular momentum is degenerate (e.g. vertical trajectory on pad).
#[inline]
pub fn orb_normal_eci(tlm: &TelemetryFrame) -> Vec3d {
    if let Some(h) = angular_momentum_eci(tlm) {
        h.normalized_or(Vec3d::UNIT_Z)
    } else {
        Vec3d::UNIT_Z
    }
}

/// Returns the orbital antinormal unit vector (`-(pos_eci × vel_eci)`, normalized) in ECI.
#[inline]
pub fn orb_antinormal_eci(tlm: &TelemetryFrame) -> Vec3d {
    -orb_normal_eci(tlm)
}

/// Returns the orbital radial-out unit vector (`vel_eci × (pos_eci × vel_eci)`, normalized) in ECI,
/// perpendicular to orbital velocity in the orbital plane and pointing outward.
/// Falls back to local vertical-up when angular momentum is degenerate.
#[inline]
pub fn orb_radial_out_eci(tlm: &TelemetryFrame) -> Vec3d {
    if let Some(h) = angular_momentum_eci(tlm) {
        tlm.vel_eci.cross(h).normalized_or(vertical_up_eci(tlm))
    } else {
        vertical_up_eci(tlm)
    }
}

/// Returns the orbital radial-in unit vector (`-orb_radial_out_eci`) in ECI.
/// Falls back to `-vertical_up_eci` when angular momentum is degenerate.
#[inline]
pub fn orb_radial_in_eci(tlm: &TelemetryFrame) -> Vec3d {
    -orb_radial_out_eci(tlm)
}

#[inline]
fn unit_vel_or_up(vel: Vec3d, tlm: &TelemetryFrame) -> Vec3d {
    let speed = vel.norm();
    if speed.is_finite() && speed >= MIN_STEERING_SPEED_MPS {
        vel / speed
    } else {
        vertical_up_eci(tlm)
    }
}

#[inline]
fn angular_momentum_eci(tlm: &TelemetryFrame) -> Option<Vec3d> {
    let r = tlm.pos_eci;
    let v = tlm.vel_eci;
    if !r.x.is_finite()
        || !r.y.is_finite()
        || !r.z.is_finite()
        || !v.x.is_finite()
        || !v.y.is_finite()
        || !v.z.is_finite()
    {
        return None;
    }
    let r_sq = r.norm_sq();
    let v_sq = v.norm_sq();
    if !r_sq.is_finite() || !v_sq.is_finite() || r_sq <= 1e-12 || v_sq < MIN_STEERING_SPEED_MPS * MIN_STEERING_SPEED_MPS {
        return None;
    }
    let h = r.cross(v);
    let h_sq = h.norm_sq();
    // Scale-invariant collinearity check: require sin(angle(r, v)) > 1e-3.
    if h_sq.is_finite() && h_sq > 1e-6 * r_sq * v_sq {
        Some(h)
    } else {
        None
    }
}

#[inline]
fn ordered_limits(a: f64, b: f64) -> (f64, f64) {
    let a = sanitize_f64(a);
    let b = sanitize_f64(b);
    if a <= b {
        (a, b)
    } else {
        (b, a)
    }
}
