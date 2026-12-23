using System;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Decomposition of attitude error between current and target attitudes in right-handed
    /// VesselBody FRD coordinates (<c>+X</c> = roll/forward, <c>+Y</c> = pitch/starboard, <c>+Z</c> = yaw/ventral).
    /// </summary>
    public readonly struct AttitudeErrorResult
    {
        /// <summary>Axis-angle rotation error vector in FRD radians: <c>(roll_err, pitch_err, yaw_err)</c>.</summary>
        public readonly Vec3d ErrorFrd;

        /// <summary>Non-negative scalar geodesic error in radians (<c>[0, pi]</c>).</summary>
        public readonly double SteeringErrorRad;

        /// <summary>True when computed in roll-free pointing mode.</summary>
        public readonly bool RollFree;

        public AttitudeErrorResult(Vec3d errorFrd, double steeringErrorRad, bool rollFree)
        {
            ErrorFrd = errorFrd;
            SteeringErrorRad = steeringErrorRad;
            RollFree = rollFree;
        }
    }

    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>, Unity-free) quaternion algebra, KSP-to-FRD torque/MOI conversion,
    /// and attitude error decomposition for cooked steering.
    /// </summary>
    public static class CookedSteeringMath
    {
        public const float DefaultMaxStoppingTimeS = 2.0f;
        public const double MinStoppingTimeS = 0.1;
        public const double MaxStoppingTimeS = 20.0;
        public const double KspToSiScale = 1000.0;
        public const double DefaultMinAeroQPa = 100.0;
        public const double DefaultFullAeroQPa = 2000.0;
        public const double VacuumAtmDensityThresholdKgM3 = 1e-6;
        public const double VacuumDynamicPressureThresholdKPa = 1e-4;

        /// <summary>
        /// Computes a smooth <c>[0, 1]</c> aerodynamic control-surface authority factor from atmospheric density
        /// and dynamic pressure. Returns strictly <c>0.0</c> in vacuum (<c>atmDensityKgM3 &lt;= 1e-6</c> or
        /// <c>dynamicPressureKPa &lt;= 1e-4</c>) and linearly fades in between <paramref name="minQPa"/> and
        /// <paramref name="fullQPa"/>.
        /// </summary>
        public static double ComputeControlSurfaceAuthorityFactor(
            double atmDensityKgM3,
            double dynamicPressureKPa,
            double minQPa = DefaultMinAeroQPa,
            double fullQPa = DefaultFullAeroQPa)
        {
            double rho = TelemetryMath.SafeDouble(atmDensityKgM3);
            double qKPa = TelemetryMath.SafeDouble(dynamicPressureKPa);
            if (rho <= VacuumAtmDensityThresholdKgM3 || qKPa <= VacuumDynamicPressureThresholdKPa)
            {
                return 0.0;
            }

            double qPa = qKPa * 1000.0;
            double low = Math.Max(0.0, TelemetryMath.SafeDouble(minQPa));
            double high = TelemetryMath.SafeDouble(fullQPa);
            if (high <= low)
            {
                return qPa >= low ? 1.0 : 0.0;
            }

            if (qPa <= low)
            {
                return 0.0;
            }

            if (qPa >= high)
            {
                return 1.0;
            }

            return (qPa - low) / (high - low);
        }

        /// <summary>
        /// Combines base non-aerodynamic torque (<paramref name="baseTorqueFrdNm"/>) with aerodynamic
        /// control-surface torque (<paramref name="aeroTorqueFrdNm"/>) scaled by <paramref name="aeroAuthorityFactor"/>
        /// (clamped to <c>[0, 1]</c>). All components are sanitized to finite non-negative magnitudes in <c>N*m</c>.
        /// </summary>
        public static Vec3d CombineActuatorTorqueFrdNm(
            in Vec3d baseTorqueFrdNm,
            in Vec3d aeroTorqueFrdNm,
            double aeroAuthorityFactor)
        {
            double factor = TelemetryMath.ClampFinite(aeroAuthorityFactor, 0.0, 1.0);
            double bx = Math.Max(TelemetryMath.SafeDouble(baseTorqueFrdNm.X), 0.0);
            double by = Math.Max(TelemetryMath.SafeDouble(baseTorqueFrdNm.Y), 0.0);
            double bz = Math.Max(TelemetryMath.SafeDouble(baseTorqueFrdNm.Z), 0.0);
            double ax = Math.Max(TelemetryMath.SafeDouble(aeroTorqueFrdNm.X), 0.0);
            double ay = Math.Max(TelemetryMath.SafeDouble(aeroTorqueFrdNm.Y), 0.0);
            double az = Math.Max(TelemetryMath.SafeDouble(aeroTorqueFrdNm.Z), 0.0);

            return new Vec3d(
                bx + (ax * factor),
                by + (ay * factor),
                bz + (az * factor));
        }

        /// <summary>
        /// Converts a KSP <c>ReferenceTransform</c> torque magnitude vector <c>(x=pitch, y=roll, z=yaw)</c> in <c>kN*m</c>
        /// into non-negative FRD torque magnitudes <c>(x=roll, y=pitch, z=yaw)</c> in <c>N*m</c>.
        /// </summary>
        public static Vec3d ConvertKspTorqueToFrdNm(double pitchKnM, double rollKnM, double yawKnM)
        {
            return new Vec3d(
                Math.Abs(TelemetryMath.SafeDouble(rollKnM)) * KspToSiScale,
                Math.Abs(TelemetryMath.SafeDouble(pitchKnM)) * KspToSiScale,
                Math.Abs(TelemetryMath.SafeDouble(yawKnM)) * KspToSiScale);
        }

        /// <summary>
        /// Converts KSP <c>vessel.MOI</c> <c>(x=pitch, y=roll, z=yaw)</c> in <c>t*m^2</c>
        /// into FRD moments of inertia <c>(x=roll, y=pitch, z=yaw)</c> in <c>kg*m^2</c>.
        /// </summary>
        public static Vec3d ConvertKspMoiToFrdKgM2(double pitchTM2, double rollTM2, double yawTM2)
        {
            return new Vec3d(
                Math.Abs(TelemetryMath.SafeDouble(rollTM2)) * KspToSiScale,
                Math.Abs(TelemetryMath.SafeDouble(pitchTM2)) * KspToSiScale,
                Math.Abs(TelemetryMath.SafeDouble(yawTM2)) * KspToSiScale);
        }

        public static Quatd QuatConjugate(Quatd q)
        {
            return new Quatd(-q.X, -q.Y, -q.Z, q.W);
        }

        public static Quatd QuatMultiply(Quatd a, Quatd b)
        {
            return new Quatd(
                (a.W * b.X) + (a.X * b.W) + (a.Y * b.Z) - (a.Z * b.Y),
                (a.W * b.Y) - (a.X * b.Z) + (a.Y * b.W) + (a.Z * b.X),
                (a.W * b.Z) + (a.X * b.Y) - (a.Y * b.X) + (a.Z * b.W),
                (a.W * b.W) - (a.X * b.X) - (a.Y * b.Y) - (a.Z * b.Z));
        }

        public static bool TryNormalizeQuat(Quatd q, out Quatd unit)
        {
            if (!IsFinite(q.X) || !IsFinite(q.Y) || !IsFinite(q.Z) || !IsFinite(q.W))
            {
                unit = Quatd.Identity;
                return false;
            }

            double normSq = (q.X * q.X) + (q.Y * q.Y) + (q.Z * q.Z) + (q.W * q.W);
            if (!IsFinite(normSq) || normSq <= 1e-24)
            {
                unit = Quatd.Identity;
                return false;
            }

            double invNorm = 1.0 / Math.Sqrt(normSq);
            unit = new Quatd(q.X * invNorm, q.Y * invNorm, q.Z * invNorm, q.W * invNorm);
            return true;
        }

        public static bool TryNormalizeVec(Vec3d v, out Vec3d unit)
        {
            if (!IsFinite(v.X) || !IsFinite(v.Y) || !IsFinite(v.Z))
            {
                unit = default;
                return false;
            }

            double normSq = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
            if (!IsFinite(normSq) || normSq <= 1e-24)
            {
                unit = default;
                return false;
            }

            double invNorm = 1.0 / Math.Sqrt(normSq);
            unit = new Vec3d(v.X * invNorm, v.Y * invNorm, v.Z * invNorm);
            return true;
        }

        public static Quatd QuatFromAxisAngle(Vec3d axis, double angleRad)
        {
            if (!IsFinite(angleRad) || !TryNormalizeVec(axis, out Vec3d unit))
            {
                return Quatd.Identity;
            }

            double half = 0.5 * angleRad;
            double s = Math.Sin(half);
            double c = Math.Cos(half);
            return new Quatd(unit.X * s, unit.Y * s, unit.Z * s, c);
        }

        /// <summary>
        /// Computes the shortest-arc rotational error vector in right-handed <c>VesselBody</c> FRD coordinates
        /// required to move the vessel from <paramref name="currentEci"/> to <paramref name="targetEci"/>.
        /// </summary>
        /// <remarks>
        /// Both quaternions are active Hamilton rotations (<c>VesselBody FRD -> BodyInertial ECI</c>).
        /// In roll-locked mode, <c>q_err = q_current.Conjugate() * q_target</c> with <c>q_err.W &gt;= 0</c>
        /// produces the exact 3-axis body-frame rotation vector.
        /// In roll-free mode, only the shortest-arc nose (<c>+X_body</c>) alignment vector is returned,
        /// with <c>ErrorFrd.X == 0.0</c>; an exact 180-degree opposite target pitches up around <c>+Y_body</c>.
        /// </remarks>
        public static AttitudeErrorResult ComputeAttitudeErrorFrd(
            Quatd currentEci,
            Quatd targetEci,
            bool lockRoll)
        {
            if (!TryNormalizeQuat(currentEci, out Quatd qCur) ||
                !TryNormalizeQuat(targetEci, out Quatd qTgt))
            {
                return new AttitudeErrorResult(default, 0.0, !lockRoll);
            }

            Quatd qCurConj = QuatConjugate(qCur);

            if (lockRoll)
            {
                Quatd qErr = QuatMultiply(qCurConj, qTgt);
                if (!TryNormalizeQuat(qErr, out qErr))
                {
                    return new AttitudeErrorResult(default, 0.0, false);
                }

                // Enforce shortest arc on SU(2) double cover.
                if (qErr.W < 0.0)
                {
                    qErr = new Quatd(-qErr.X, -qErr.Y, -qErr.Z, -qErr.W);
                }

                double vNorm = Math.Sqrt((qErr.X * qErr.X) + (qErr.Y * qErr.Y) + (qErr.Z * qErr.Z));
                double angle = 2.0 * Math.Atan2(vNorm, qErr.W);

                Vec3d errFrd;
                if (vNorm > 1e-12)
                {
                    double scale = angle / vNorm;
                    errFrd = new Vec3d(qErr.X * scale, qErr.Y * scale, qErr.Z * scale);
                }
                else
                {
                    errFrd = new Vec3d(2.0 * qErr.X, 2.0 * qErr.Y, 2.0 * qErr.Z);
                }

                return new AttitudeErrorResult(errFrd, angle, false);
            }

            // Roll-free pointing: transform target nose (+X_body) into current FRD frame.
            Vec3d targetNoseEci = TelemetryMath.RotateByQuat(qTgt, new Vec3d(1.0, 0.0, 0.0));
            Vec3d targetNoseBody = TelemetryMath.RotateByQuat(qCurConj, targetNoseEci);
            if (!TryNormalizeVec(targetNoseBody, out targetNoseBody))
            {
                return new AttitudeErrorResult(default, 0.0, true);
            }

            // cross((1, 0, 0), (tx, ty, tz)) = (0, -tz, ty)
            double axisY = -targetNoseBody.Z;
            double axisZ = targetNoseBody.Y;
            double axisNorm = Math.Sqrt((axisY * axisY) + (axisZ * axisZ));
            double pointingAngle = Math.Atan2(axisNorm, targetNoseBody.X);

            if (axisNorm > 1e-12)
            {
                double scale = pointingAngle / axisNorm;
                return new AttitudeErrorResult(
                    new Vec3d(0.0, axisY * scale, axisZ * scale),
                    pointingAngle,
                    true);
            }

            if (targetNoseBody.X < 0.0)
            {
                // Exact 180-degree antiparallel singularity: deterministically pitch up (+Y_body).
                return new AttitudeErrorResult(new Vec3d(0.0, Math.PI, 0.0), Math.PI, true);
            }

            return new AttitudeErrorResult(default, 0.0, true);
        }

        public static double NormalizeStoppingTime(float maxStoppingTimeS)
        {
            if (float.IsNaN(maxStoppingTimeS) || float.IsInfinity(maxStoppingTimeS) || maxStoppingTimeS <= 0f)
            {
                return DefaultMaxStoppingTimeS;
            }

            return TelemetryMath.ClampFinite(maxStoppingTimeS, MinStoppingTimeS, MaxStoppingTimeS);
        }

        public static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }

    /// <summary>
    /// Auto-tuned cascaded attitude -&gt; angular-rate -&gt; torque controller with torque-limited braking,
    /// gyroscopic cross-coupling feedforward, and anti-windup integral disturbance rejection.
    /// Zero steady-state heap allocations.
    /// </summary>
    public sealed class CookedSteeringSolver
    {
        private const double MinMoiKgM2 = 1e-3;
        private const double MinTorqueNm = 1e-6;
        private const double BrakeSafetyFactor = 0.6;
        private const double MaxPitchYawSlewRateRadS = 1.5;
        private const double MaxRollSlewRateRadS = 2.0;
        private const double IntegralCaptureBandRad = 0.35; // ~20 deg
        private const double IntegralLeakTimeConstantS = 0.19;
        private const double IntegralMaxTorqueFraction = 0.80;
        private const double IntegralGainFactor = 0.06; // kInt = 0.06 * kRate^2 (1/s^2)
        private const double TargetJumpResetRad = Math.PI * 0.25; // 45 deg

        // Per-axis integral of rate error (rad/s * s = rad).
        private double _intRoll;
        private double _intPitch;
        private double _intYaw;

        private bool _hasPrevTarget;
        private Quatd _prevTargetEci;
        private bool _prevLockRoll;

        /// <summary>Latest geodesic attitude error in radians (<c>0.0</c> when inactive or reset).</summary>
        public double SteeringErrorRad { get; private set; }

        public float LastPitch { get; private set; }
        public float LastYaw { get; private set; }
        public float LastRoll { get; private set; }

        public void Reset()
        {
            _intRoll = 0.0;
            _intPitch = 0.0;
            _intYaw = 0.0;
            _hasPrevTarget = false;
            _prevTargetEci = Quatd.Identity;
            _prevLockRoll = false;
            SteeringErrorRad = 0.0;
            LastPitch = 0f;
            LastYaw = 0f;
            LastRoll = 0f;
        }

        public void Solve(
            in Quatd currentEci,
            in Vec3d angVelBodyFrd,
            in Quatd targetEci,
            bool lockRoll,
            float maxStoppingTimeS,
            in Vec3d moiFrdKgM2,
            in Vec3d posTorqueFrdNm,
            in Vec3d negTorqueFrdNm,
            double dtSeconds,
            out float pitch,
            out float yaw,
            out float roll)
        {
            if (!CookedSteeringMath.TryNormalizeQuat(currentEci, out Quatd qCur) ||
                !CookedSteeringMath.TryNormalizeQuat(targetEci, out Quatd qTgt))
            {
                Reset();
                pitch = 0f;
                yaw = 0f;
                roll = 0f;
                return;
            }

            if (_hasPrevTarget)
            {
                AttitudeErrorResult jump = CookedSteeringMath.ComputeAttitudeErrorFrd(_prevTargetEci, qTgt, lockRoll);
                if (jump.SteeringErrorRad > TargetJumpResetRad)
                {
                    _intRoll = 0.0;
                    _intPitch = 0.0;
                    _intYaw = 0.0;
                }
                else if (_prevLockRoll != lockRoll)
                {
                    _intRoll = 0.0;
                }
            }

            _prevTargetEci = qTgt;
            _prevLockRoll = lockRoll;
            _hasPrevTarget = true;

            AttitudeErrorResult err = CookedSteeringMath.ComputeAttitudeErrorFrd(qCur, qTgt, lockRoll);
            SteeringErrorRad = err.SteeringErrorRad;

            double tStop = CookedSteeringMath.NormalizeStoppingTime(maxStoppingTimeS);
            double dt = CookedSteeringMath.IsFinite(dtSeconds) && dtSeconds > 0.0
                ? TelemetryMath.ClampFinite(dtSeconds, 1e-4, 0.5)
                : 0.02;

            // Choose outer-loop position gain and inner-loop rate time constant so kPos * tauRate <= 0.24
            // (damping ratio zeta >= 1.02, critically damped / slightly overdamped) even at physics-warp dt
            // or aggressive maxStoppingTimeS, while keeping discrete pole <= 0.67.
            double tauPos = TelemetryMath.ClampFinite(tStop * 0.25, 0.20, 1.50);
            double tauRate = Math.Max(Math.Min(0.12, tauPos * 0.24), 3.0 * dt);
            tauPos = Math.Max(tauPos, tauRate / 0.24);
            double kPos = 1.0 / tauPos;
            double kRate = 1.0 / tauRate;
            double kInt = (kRate * kRate) * IntegralGainFactor;

            double moiX = Math.Max(TelemetryMath.SafeDouble(moiFrdKgM2.X), MinMoiKgM2);
            double moiY = Math.Max(TelemetryMath.SafeDouble(moiFrdKgM2.Y), MinMoiKgM2);
            double moiZ = Math.Max(TelemetryMath.SafeDouble(moiFrdKgM2.Z), MinMoiKgM2);

            double wx = TelemetryMath.SafeDouble(angVelBodyFrd.X);
            double wy = TelemetryMath.SafeDouble(angVelBodyFrd.Y);
            double wz = TelemetryMath.SafeDouble(angVelBodyFrd.Z);

            // Euler gyroscopic cross-coupling feedforward: tau_ff = omega x (I * omega).
            double iwX = moiX * wx;
            double iwY = moiY * wy;
            double iwZ = moiZ * wz;
            double ffX = (wy * iwZ) - (wz * iwY);
            double ffY = (wz * iwX) - (wx * iwZ);
            double ffZ = (wx * iwY) - (wy * iwX);

            double rollCmd = SolveAxis(
                err.ErrorFrd.X,
                wx,
                moiX,
                posTorqueFrdNm.X,
                negTorqueFrdNm.X,
                ffX,
                kPos,
                kRate,
                kInt,
                MaxRollSlewRateRadS,
                dt,
                enableIntegral: lockRoll,
                ref _intRoll);

            double pitchCmd = SolveAxis(
                err.ErrorFrd.Y,
                wy,
                moiY,
                posTorqueFrdNm.Y,
                negTorqueFrdNm.Y,
                ffY,
                kPos,
                kRate,
                kInt,
                MaxPitchYawSlewRateRadS,
                dt,
                enableIntegral: true,
                ref _intPitch);

            double yawCmd = SolveAxis(
                err.ErrorFrd.Z,
                wz,
                moiZ,
                posTorqueFrdNm.Z,
                negTorqueFrdNm.Z,
                ffZ,
                kPos,
                kRate,
                kInt,
                MaxPitchYawSlewRateRadS,
                dt,
                enableIntegral: true,
                ref _intYaw);

            roll = TelemetryMath.ClampFinite((float)rollCmd, -1f, 1f);
            pitch = TelemetryMath.ClampFinite((float)pitchCmd, -1f, 1f);
            yaw = TelemetryMath.ClampFinite((float)yawCmd, -1f, 1f);

            LastRoll = roll;
            LastPitch = pitch;
            LastYaw = yaw;
        }

        private static double SolveAxis(
            double angleErr,
            double omega,
            double moi,
            double rawPosTorque,
            double rawNegTorque,
            double gyroFeedforward,
            double kPos,
            double kRate,
            double kInt,
            double maxSlewRate,
            double dt,
            bool enableIntegral,
            ref double integral)
        {
            double posT = Math.Max(TelemetryMath.SafeDouble(rawPosTorque), 0.0);
            double negT = Math.Max(TelemetryMath.SafeDouble(rawNegTorque), 0.0);
            double maxT = Math.Max(posT, negT);

            if (maxT <= MinTorqueNm)
            {
                integral = 0.0;
                return 0.0;
            }

            // Outer loop: angle error -> target angular velocity, capped by torque-limited braking curve.
            double absErr = Math.Abs(angleErr);
            double omegaTarget = 0.0;
            if (absErr > 1e-9)
            {
                double brakeTorque = angleErr >= 0.0 ? negT : posT;
                if (brakeTorque > MinTorqueNm)
                {
                    double alphaBrake = brakeTorque / moi;
                    double omegaLinear = kPos * absErr;
                    double omegaBrake = Math.Sqrt(2.0 * BrakeSafetyFactor * alphaBrake * absErr);
                    double mag = Math.Min(Math.Min(omegaLinear, omegaBrake), maxSlewRate);
                    omegaTarget = angleErr >= 0.0 ? mag : -mag;
                }
                // If braking authority is zero on the opposing side, keep omegaTarget == 0 to avoid
                // accelerating into an unbrakeable overshoot while still allowing active damping.
            }

            double rateErr = omegaTarget - omega;
            double ff = TelemetryMath.SafeDouble(gyroFeedforward);

            if (!enableIntegral || absErr >= IntegralCaptureBandRad)
            {
                integral = enableIntegral ? integral * Math.Exp(-dt / IntegralLeakTimeConstantS) : 0.0;
            }
            else
            {
                // Cap integral contribution at 80% of available torque in the direction it acts.
                // Clamp existing integral first so a sudden torque drop (staging/MECO) cannot leave it oversized.
                double intLimitPos = IntegralMaxTorqueFraction * (posT / moi) / kInt;
                double intLimitNeg = IntegralMaxTorqueFraction * (negT / moi) / kInt;
                integral = TelemetryMath.ClampFinite(integral, -intLimitNeg, intLimitPos);
                double candidateInt = TelemetryMath.ClampFinite(integral + (rateErr * dt), -intLimitNeg, intLimitPos);
                double candidateTorque = (moi * ((kRate * rateErr) + (kInt * candidateInt))) + ff;

                bool saturatesHigh = candidateTorque > posT && rateErr > 0.0;
                bool saturatesLow = candidateTorque < -negT && rateErr < 0.0;
                if (!saturatesHigh && !saturatesLow)
                {
                    integral = candidateInt;
                }
            }

            double desiredTorque = (moi * ((kRate * rateErr) + (kInt * integral))) + ff;
            if (!CookedSteeringMath.IsFinite(desiredTorque))
            {
                return 0.0;
            }

            if (desiredTorque >= 0.0)
            {
                return posT > MinTorqueNm
                    ? TelemetryMath.ClampFinite(desiredTorque / posT, 0.0, 1.0)
                    : 0.0;
            }

            return negT > MinTorqueNm
                ? TelemetryMath.ClampFinite(desiredTorque / negT, -1.0, 0.0)
                : 0.0;
        }
    }
}
