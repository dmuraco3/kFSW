using System;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Pure C# (<c>netstandard2.0</c>-compatible, Unity-free) math, frame-conversion, and command-sanitization helpers
    /// shared between <c>kFSW</c> and headless <c>kWASM.Tests</c>.
    /// </summary>
    public static class TelemetryMath
    {
        public const double DegToRad = Math.PI / 180.0;

        public static double SafeDouble(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : value;
        }

        public static float SafeFloat(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
        }

        public static double ClampFinite(double value, double min, double max)
        {
            double v = SafeDouble(value);
            if (v < min)
            {
                return min;
            }

            if (v > max)
            {
                return max;
            }

            return v;
        }

        public static float ClampFinite(float value, float min, float max)
        {
            float v = SafeFloat(value);
            if (v < min)
            {
                return min;
            }

            if (v > max)
            {
                return max;
            }

            return v;
        }

        public static double DegreesToRadians(double degrees)
        {
            return SafeDouble(degrees) * DegToRad;
        }

        /// <summary>
        /// Converts a vector from KSP 1.12.5 Unity Y-up world space <c>(x, y, z)</c> into KSP's
        /// right-handed Z-up <c>orbit.pos</c>/<c>orbit.vel</c> frame <c>(x, z, y)</c> (<c>.xzy</c>).
        /// </summary>
        /// <remarks>
        /// Verified against KSP 1.12.5 <c>OrbitDriver.TrackRigidbody</c> -&gt; <c>Orbit.UpdateFromStateVectors</c>
        /// -&gt; <c>Orbit.UpdateFromFixedVectors</c>, where <c>Planetarium.Zup.LocalToWorld</c> and
        /// <c>Planetarium.Zup.WorldToLocal</c> cancel so <c>orbit.pos</c> and <c>orbit.vel</c> equal
        /// <c>(worldVec).xzy</c> at all altitudes (both below and above <c>inverseRotThresholdAltitude</c>).
        /// </remarks>
        public static Vec3d ConvertUnityWorldToEci(double x, double y, double z)
        {
            return new Vec3d(SafeDouble(x), SafeDouble(z), SafeDouble(y));
        }

        /// <summary>
        /// Converts KSP's left-handed <c>vessel.angularVelocity</c> <c>(pitch_x, roll_y, yaw_z)</c>
        /// into right-handed VesselBody FRD angular velocity <c>(roll_x, pitch_y, yaw_z)</c> rad/s.
        /// Matches <c>docs/ARCHITECTURE.md</c> §5: <c>(-wy, -wx, -wz)</c>.
        /// </summary>
        public static Vec3d ConvertAngularVelocityToFrd(double wx, double wy, double wz)
        {
            return new Vec3d(-SafeDouble(wy), -SafeDouble(wx), -SafeDouble(wz));
        }

        /// <summary>
        /// Converts an orthonormal 3x3 rotation matrix with columns <c>[c0 | c1 | c2]</c>
        /// (e.g. <c>ToEci(Ref.up)</c>, <c>ToEci(Ref.right)</c>, <c>ToEci(Ref.forward)</c>)
        /// into an active unit Hamilton quaternion <see cref="Quatd"/> <c>(x, y, z, w)</c>
        /// using Shepperd's 4-branch method. Falls back to <see cref="Quatd.Identity"/> if non-finite or degenerate.
        /// </summary>
        public static Quatd QuatFromBasis(Vec3d c0, Vec3d c1, Vec3d c2)
        {
            double m00 = c0.X, m01 = c1.X, m02 = c2.X;
            double m10 = c0.Y, m11 = c1.Y, m12 = c2.Y;
            double m20 = c0.Z, m21 = c1.Z, m22 = c2.Z;

            if (!IsFinite(m00) || !IsFinite(m01) || !IsFinite(m02) ||
                !IsFinite(m10) || !IsFinite(m11) || !IsFinite(m12) ||
                !IsFinite(m20) || !IsFinite(m21) || !IsFinite(m22))
            {
                return Quatd.Identity;
            }

            double lenSq0 = (c0.X * c0.X) + (c0.Y * c0.Y) + (c0.Z * c0.Z);
            double lenSq1 = (c1.X * c1.X) + (c1.Y * c1.Y) + (c1.Z * c1.Z);
            double lenSq2 = (c2.X * c2.X) + (c2.Y * c2.Y) + (c2.Z * c2.Z);
            if (!IsFinite(lenSq0) || !IsFinite(lenSq1) || !IsFinite(lenSq2) ||
                lenSq0 <= 1e-12 || lenSq1 <= 1e-12 || lenSq2 <= 1e-12)
            {
                return Quatd.Identity;
            }

            double crossX = (c1.Y * c2.Z) - (c1.Z * c2.Y);
            double crossY = (c1.Z * c2.X) - (c1.X * c2.Z);
            double crossZ = (c1.X * c2.Y) - (c1.Y * c2.X);
            double det = (c0.X * crossX) + (c0.Y * crossY) + (c0.Z * crossZ);
            if (!IsFinite(det) || Math.Abs(det) <= 1e-12)
            {
                return Quatd.Identity;
            }

            double trace = m00 + m11 + m22;
            double x, y, z, w;

            if (trace > 0.0)
            {
                double rad = trace + 1.0;
                if (!IsFinite(rad) || rad <= 1e-12)
                {
                    return Quatd.Identity;
                }

                double s = 2.0 * Math.Sqrt(rad);
                w = 0.25 * s;
                x = (m21 - m12) / s;
                y = (m02 - m20) / s;
                z = (m10 - m01) / s;
            }
            else if (m00 > m11 && m00 > m22)
            {
                double rad = 1.0 + m00 - m11 - m22;
                if (!IsFinite(rad) || rad <= 1e-12)
                {
                    return Quatd.Identity;
                }

                double s = 2.0 * Math.Sqrt(rad);
                w = (m21 - m12) / s;
                x = 0.25 * s;
                y = (m01 + m10) / s;
                z = (m02 + m20) / s;
            }
            else if (m11 > m22)
            {
                double rad = 1.0 - m00 + m11 - m22;
                if (!IsFinite(rad) || rad <= 1e-12)
                {
                    return Quatd.Identity;
                }

                double s = 2.0 * Math.Sqrt(rad);
                w = (m02 - m20) / s;
                x = (m01 + m10) / s;
                y = 0.25 * s;
                z = (m12 + m21) / s;
            }
            else
            {
                double rad = 1.0 - m00 - m11 + m22;
                if (!IsFinite(rad) || rad <= 1e-12)
                {
                    return Quatd.Identity;
                }

                double s = 2.0 * Math.Sqrt(rad);
                w = (m10 - m01) / s;
                x = (m02 + m20) / s;
                y = (m12 + m21) / s;
                z = 0.25 * s;
            }

            double normSq = (x * x) + (y * y) + (z * z) + (w * w);
            if (!IsFinite(normSq) || normSq <= 1e-24)
            {
                return Quatd.Identity;
            }

            double invNorm = 1.0 / Math.Sqrt(normSq);
            return new Quatd(x * invNorm, y * invNorm, z * invNorm, w * invNorm);
        }

        /// <summary>
        /// Maps FRD translation inputs <c>(fore, starboard, ventral)</c> in <c>[-1, 1]</c>
        /// to KSP <c>FlightCtrlState.(X, Y, Z)</c> per <c>docs/ARCHITECTURE.md</c> §5.
        /// </summary>
        public static void MapFrdTranslationToKsp(
            float tx,
            float ty,
            float tz,
            out float kspX,
            out float kspY,
            out float kspZ)
        {
            kspX = -ClampFinite(ty, -1f, 1f);
            kspY = ClampFinite(tz, -1f, 1f);
            kspZ = -ClampFinite(tx, -1f, 1f);
        }

        /// <summary>
        /// Zero-initializes a <see cref="ControlCommand"/> fail-safe with <see cref="ControlCommand.StructSize"/> populated.
        /// </summary>
        public static void ZeroCommandFailSafe(ref ControlCommand cmd)
        {
            cmd = default;
            cmd.StructSize = ControlCommand.ExpectedSize;
        }

        /// <summary>
        /// Clamps numeric fields, masks invalid SAS modes, clears padding, and enforces <see cref="ControlCommand.StructSize"/>.
        /// </summary>
        public static void SanitizeControlCommand(ref ControlCommand cmd)
        {
            cmd.StructSize = ControlCommand.ExpectedSize;
            cmd.Pitch = ClampFinite(cmd.Pitch, -1f, 1f);
            cmd.Yaw = ClampFinite(cmd.Yaw, -1f, 1f);
            cmd.Roll = ClampFinite(cmd.Roll, -1f, 1f);
            cmd.Throttle = ClampFinite(cmd.Throttle, 0f, 1f);
            cmd.TranslateX = ClampFinite(cmd.TranslateX, -1f, 1f);
            cmd.TranslateY = ClampFinite(cmd.TranslateY, -1f, 1f);
            cmd.TranslateZ = ClampFinite(cmd.TranslateZ, -1f, 1f);
            cmd.WheelThrottle = ClampFinite(cmd.WheelThrottle, -1f, 1f);
            cmd.WheelSteer = ClampFinite(cmd.WheelSteer, -1f, 1f);

            float stoppingTime = SafeFloat(cmd.CookedMaxStoppingTime);
            if (stoppingTime <= 0f)
            {
                cmd.CookedMaxStoppingTime = 0f;
            }
            else if (stoppingTime > 20f)
            {
                cmd.CookedMaxStoppingTime = 20f;
            }
            else
            {
                cmd.CookedMaxStoppingTime = stoppingTime;
            }

            if (IsFinite(cmd.CookedTargetEci.X) &&
                IsFinite(cmd.CookedTargetEci.Y) &&
                IsFinite(cmd.CookedTargetEci.Z) &&
                IsFinite(cmd.CookedTargetEci.W))
            {
                double qNormSq = (cmd.CookedTargetEci.X * cmd.CookedTargetEci.X) +
                                 (cmd.CookedTargetEci.Y * cmd.CookedTargetEci.Y) +
                                 (cmd.CookedTargetEci.Z * cmd.CookedTargetEci.Z) +
                                 (cmd.CookedTargetEci.W * cmd.CookedTargetEci.W);
                if (!IsFinite(qNormSq) || qNormSq <= 1e-24)
                {
                    cmd.CookedTargetEci = Quatd.Identity;
                }
            }
            else
            {
                cmd.CookedTargetEci = Quatd.Identity;
            }

            if (cmd.SasMode > (uint)SasMode.Maneuver)
            {
                cmd.SasMode = 0u;
            }

            cmd.Pad0 = 0u;
        }

        /// <summary>
        /// Rotates vector <paramref name="v"/> by active Hamilton quaternion <paramref name="q"/>
        /// (<c>q * v * q*</c>). Normalizes <paramref name="q"/>; returns sanitized <paramref name="v"/> if degenerate.
        /// </summary>
        public static Vec3d RotateByQuat(Quatd q, Vec3d v)
        {
            double vx = SafeDouble(v.X);
            double vy = SafeDouble(v.Y);
            double vz = SafeDouble(v.Z);

            if (!IsFinite(q.X) || !IsFinite(q.Y) || !IsFinite(q.Z) || !IsFinite(q.W))
            {
                return new Vec3d(vx, vy, vz);
            }

            double normSq = (q.X * q.X) + (q.Y * q.Y) + (q.Z * q.Z) + (q.W * q.W);
            if (!IsFinite(normSq) || normSq <= 1e-24)
            {
                return new Vec3d(vx, vy, vz);
            }

            double invNorm = 1.0 / Math.Sqrt(normSq);
            double qx = q.X * invNorm;
            double qy = q.Y * invNorm;
            double qz = q.Z * invNorm;
            double qw = q.W * invNorm;

            // t = 2 * (q_vec x v)
            double tx = 2.0 * ((qy * vz) - (qz * vy));
            double ty = 2.0 * ((qz * vx) - (qx * vz));
            double tz = 2.0 * ((qx * vy) - (qy * vx));

            // v' = v + qw * t + (q_vec x t)
            double rx = vx + (qw * tx) + ((qy * tz) - (qz * ty));
            double ry = vy + (qw * ty) + ((qz * tx) - (qx * tz));
            double rz = vz + (qw * tz) + ((qx * ty) - (qy * tx));
            return new Vec3d(SafeDouble(rx), SafeDouble(ry), SafeDouble(rz));
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
