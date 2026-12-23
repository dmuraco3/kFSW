using System;
using kFSW.Core;
using kWASM.Abi;
using Xunit;

namespace kWASM.Tests
{
    public sealed class TelemetryMathTests
    {
        private const double Tol = 1e-10;

        private static void AssertVec3Near(Vec3d expected, Vec3d actual, double tol = Tol)
        {
            Assert.True(
                Math.Abs(expected.X - actual.X) <= tol &&
                Math.Abs(expected.Y - actual.Y) <= tol &&
                Math.Abs(expected.Z - actual.Z) <= tol,
                $"Expected ({expected.X}, {expected.Y}, {expected.Z}) but got ({actual.X}, {actual.Y}, {actual.Z}).");
        }

        private static void AssertQuatUnit(Quatd q, double tol = Tol)
        {
            double norm = Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
            Assert.True(Math.Abs(norm - 1.0) <= tol, $"Expected unit quaternion, got norm={norm}.");
        }

        private static void AssertQuatMatchesBasis(Vec3d c0, Vec3d c1, Vec3d c2)
        {
            Quatd q = TelemetryMath.QuatFromBasis(c0, c1, c2);
            AssertQuatUnit(q);
            AssertVec3Near(c0, TelemetryMath.RotateByQuat(q, new Vec3d(1.0, 0.0, 0.0)));
            AssertVec3Near(c1, TelemetryMath.RotateByQuat(q, new Vec3d(0.0, 1.0, 0.0)));
            AssertVec3Near(c2, TelemetryMath.RotateByQuat(q, new Vec3d(0.0, 0.0, 1.0)));
        }

        private static (Vec3d C0, Vec3d C1, Vec3d C2) BasisFromAxisAngle(Vec3d axis, double angleRad)
        {
            double norm = Math.Sqrt(axis.X * axis.X + axis.Y * axis.Y + axis.Z * axis.Z);
            double x = axis.X / norm;
            double y = axis.Y / norm;
            double z = axis.Z / norm;
            double c = Math.Cos(angleRad);
            double s = Math.Sin(angleRad);
            double t = 1.0 - c;

            Vec3d c0 = new Vec3d(t * x * x + c, t * x * y + s * z, t * x * z - s * y);
            Vec3d c1 = new Vec3d(t * x * y - s * z, t * y * y + c, t * y * z + s * x);
            Vec3d c2 = new Vec3d(t * x * z + s * y, t * y * z - s * x, t * z * z + c);
            return (c0, c1, c2);
        }

        [Fact]
        public void QuatFromBasisIdentityAndQuarterTurns()
        {
            // Identity (trace = 3 > 0, Branch 1)
            AssertQuatMatchesBasis(
                new Vec3d(1, 0, 0),
                new Vec3d(0, 1, 0),
                new Vec3d(0, 0, 1));

            // +/-90 deg roll (X), pitch (Y), yaw (Z)
            var axes = new[]
            {
                new Vec3d(1, 0, 0),
                new Vec3d(0, 1, 0),
                new Vec3d(0, 0, 1),
            };
            double[] angles = { Math.PI * 0.5, -Math.PI * 0.5 };
            foreach (var axis in axes)
            {
                foreach (double angle in angles)
                {
                    var (c0, c1, c2) = BasisFromAxisAngle(axis, angle);
                    AssertQuatMatchesBasis(c0, c1, c2);
                }
            }
        }

        [Fact]
        public void QuatFromBasisExercisesAllFourShepperdBranches()
        {
            // Branch 1 (trace > 0): oblique rotation by 70 deg
            var oblique1 = BasisFromAxisAngle(new Vec3d(1, 2, 3), TelemetryMath.DegreesToRadians(70.0));
            Assert.True(oblique1.C0.X + oblique1.C1.Y + oblique1.C2.Z > 0.0);
            AssertQuatMatchesBasis(oblique1.C0, oblique1.C1, oblique1.C2);

            // Branch 2 (trace <= 0, m00 largest): 180 deg around X and oblique X-dominant 180 deg
            AssertQuatMatchesBasis(
                new Vec3d(1, 0, 0),
                new Vec3d(0, -1, 0),
                new Vec3d(0, 0, -1));
            var oblique2 = BasisFromAxisAngle(new Vec3d(0.8, 0.6, 0.0), Math.PI);
            Assert.True(oblique2.C0.X + oblique2.C1.Y + oblique2.C2.Z <= 0.0);
            Assert.True(oblique2.C0.X > oblique2.C1.Y && oblique2.C0.X > oblique2.C2.Z);
            AssertQuatMatchesBasis(oblique2.C0, oblique2.C1, oblique2.C2);

            // Branch 3 (trace <= 0, m11 largest): 180 deg around Y and oblique Y-dominant 180 deg
            AssertQuatMatchesBasis(
                new Vec3d(-1, 0, 0),
                new Vec3d(0, 1, 0),
                new Vec3d(0, 0, -1));
            var oblique3 = BasisFromAxisAngle(new Vec3d(0.6, 0.8, 0.0), Math.PI);
            Assert.True(oblique3.C0.X + oblique3.C1.Y + oblique3.C2.Z <= 0.0);
            Assert.True(oblique3.C1.Y > oblique3.C2.Z && !(oblique3.C0.X > oblique3.C1.Y));
            AssertQuatMatchesBasis(oblique3.C0, oblique3.C1, oblique3.C2);

            // Branch 4 (trace <= 0, m22 largest): 180 deg around Z and 120 deg around (1,1,1)
            AssertQuatMatchesBasis(
                new Vec3d(-1, 0, 0),
                new Vec3d(0, -1, 0),
                new Vec3d(0, 0, 1));
            var oblique4 = BasisFromAxisAngle(new Vec3d(1, 1, 1), TelemetryMath.DegreesToRadians(120.0));
            Assert.True(oblique4.C0.X + oblique4.C1.Y + oblique4.C2.Z <= 1e-12);
            AssertQuatMatchesBasis(oblique4.C0, oblique4.C1, oblique4.C2);

            // Oblique 170 deg around Z-dominant axis
            var oblique4b = BasisFromAxisAngle(new Vec3d(0.2, 0.3, 0.9), TelemetryMath.DegreesToRadians(170.0));
            Assert.True(oblique4b.C0.X + oblique4b.C1.Y + oblique4b.C2.Z <= 0.0);
            Assert.True(oblique4b.C2.Z >= oblique4b.C0.X && oblique4b.C2.Z >= oblique4b.C1.Y);
            AssertQuatMatchesBasis(oblique4b.C0, oblique4b.C1, oblique4b.C2);
        }

        [Fact]
        public void QuatFromBasisDegenerateAndNonFiniteReturnIdentity()
        {
            Vec3d zero = new Vec3d(0, 0, 0);
            Quatd qZero = TelemetryMath.QuatFromBasis(zero, zero, zero);
            Assert.Equal(Quatd.Identity.X, qZero.X);
            Assert.Equal(Quatd.Identity.Y, qZero.Y);
            Assert.Equal(Quatd.Identity.Z, qZero.Z);
            Assert.Equal(Quatd.Identity.W, qZero.W);

            Quatd qNan = TelemetryMath.QuatFromBasis(
                new Vec3d(double.NaN, 0, 0),
                new Vec3d(0, 1, 0),
                new Vec3d(0, 0, 1));
            Assert.Equal(Quatd.Identity.W, qNan.W);
            Assert.Equal(0.0, qNan.X);
            Assert.Equal(0.0, qNan.Y);
            Assert.Equal(0.0, qNan.Z);

            Quatd qInf = TelemetryMath.QuatFromBasis(
                new Vec3d(1, 0, 0),
                new Vec3d(0, double.PositiveInfinity, 0),
                new Vec3d(0, 0, 1));
            Assert.Equal(Quatd.Identity.W, qInf.W);
            Assert.Equal(0.0, qInf.Y);
        }

        [Fact]
        public void RotateByQuatHandlesNonFiniteAndDegenerateQuat()
        {
            var v = new Vec3d(1.5, -2.5, 3.0);
            AssertVec3Near(v, TelemetryMath.RotateByQuat(new Quatd(0, 0, 0, 0), v));
            AssertVec3Near(v, TelemetryMath.RotateByQuat(new Quatd(double.NaN, 0, 0, 1), v));
            AssertVec3Near(new Vec3d(0, -2.5, 0), TelemetryMath.RotateByQuat(Quatd.Identity, new Vec3d(double.NaN, -2.5, double.PositiveInfinity)));
        }

        [Fact]
        public void ConvertAngularVelocityToFrdPermutesNegatesAndSanitizes()
        {
            Vec3d frd = TelemetryMath.ConvertAngularVelocityToFrd(1.25, -2.5, 3.75);
            AssertVec3Near(new Vec3d(2.5, -1.25, -3.75), frd, 0.0);

            Vec3d sanitized = TelemetryMath.ConvertAngularVelocityToFrd(double.NaN, double.PositiveInfinity, double.NegativeInfinity);
            AssertVec3Near(new Vec3d(0.0, 0.0, 0.0), sanitized, 0.0);
        }

        [Fact]
        public void MapFrdTranslationToKspMapsAxesClampsAndSanitizes()
        {
            TelemetryMath.MapFrdTranslationToKsp(1f, 0f, 0f, out float x, out float y, out float z);
            Assert.Equal(0f, x);
            Assert.Equal(0f, y);
            Assert.Equal(-1f, z);

            TelemetryMath.MapFrdTranslationToKsp(0f, 1f, 0f, out x, out y, out z);
            Assert.Equal(-1f, x);
            Assert.Equal(0f, y);
            Assert.Equal(0f, z);

            TelemetryMath.MapFrdTranslationToKsp(0f, 0f, 1f, out x, out y, out z);
            Assert.Equal(0f, x);
            Assert.Equal(1f, y);
            Assert.Equal(0f, z);

            // Clamping & NaN/Inf sanitization
            TelemetryMath.MapFrdTranslationToKsp(5f, -9f, float.NaN, out x, out y, out z);
            Assert.Equal(1f, x);
            Assert.Equal(0f, y);
            Assert.Equal(-1f, z);

            TelemetryMath.MapFrdTranslationToKsp(float.PositiveInfinity, float.NegativeInfinity, 2f, out x, out y, out z);
            Assert.Equal(0f, x);
            Assert.Equal(1f, y);
            Assert.Equal(0f, z);
        }

        [Fact]
        public void DegreesToRadiansAndClampFinite()
        {
            Assert.Equal(Math.PI, TelemetryMath.DegreesToRadians(180.0), 12);
            Assert.Equal(-Math.PI * 0.5, TelemetryMath.DegreesToRadians(-90.0), 12);
            Assert.Equal(0.0, TelemetryMath.DegreesToRadians(double.NaN));
            Assert.Equal(0.0, TelemetryMath.DegreesToRadians(double.PositiveInfinity));

            Assert.Equal(1.0, TelemetryMath.ClampFinite(2.5, -1.0, 1.0));
            Assert.Equal(-1.0, TelemetryMath.ClampFinite(-2.5, -1.0, 1.0));
            Assert.Equal(0.25, TelemetryMath.ClampFinite(0.25, -1.0, 1.0));
            Assert.Equal(0.0, TelemetryMath.ClampFinite(double.NaN, -1.0, 1.0));
            Assert.Equal(0.0, TelemetryMath.ClampFinite(double.NegativeInfinity, -1.0, 1.0));

            Assert.Equal(1f, TelemetryMath.ClampFinite(3f, -1f, 1f));
            Assert.Equal(-1f, TelemetryMath.ClampFinite(-3f, -1f, 1f));
            Assert.Equal(0f, TelemetryMath.ClampFinite(float.NaN, -1f, 1f));
            Assert.Equal(0f, TelemetryMath.ClampFinite(float.PositiveInfinity, -1f, 1f));
        }

        [Fact]
        public void ZeroCommandFailSafeClearsAllFieldsAndSetsStructSize()
        {
            ControlCommand cmd = ControlCommand.Create();
            cmd.StructSize = 999u;
            cmd.ModeFlags = 0x3Fu;
            cmd.Pitch = 0.5f;
            cmd.Yaw = -0.5f;
            cmd.Roll = 0.25f;
            cmd.Throttle = 1.0f;
            cmd.TranslateX = 1.0f;
            cmd.TranslateY = -1.0f;
            cmd.TranslateZ = 0.5f;
            cmd.WheelThrottle = 0.8f;
            cmd.WheelSteer = -0.8f;
            cmd.DiscreteTriggers = 3u;
            cmd.ToggleMask = 0x1Fu;
            cmd.ToggleValues = 0x1Fu;
            cmd.CustomAgMask = 0x3FFu;
            cmd.CustomAgValues = 0x3FFu;
            cmd.CookedTargetEci = Quatd.Identity;
            cmd.CookedMaxStoppingTime = 4.0f;
            cmd.CookedFlags = 1u;
            cmd.SasMode = (uint)SasMode.Maneuver;
            cmd.Pad0 = 0xDEAD_BEEFu;

            TelemetryMath.ZeroCommandFailSafe(ref cmd);
            TestFixtures.AssertCommandZeroed(in cmd);
        }

        [Fact]
        public void SanitizeControlCommandClampsAndEnforcesAbiInvariants()
        {
            ControlCommand cmd = new ControlCommand
            {
                StructSize = 77u,
                Pitch = float.NaN,
                Yaw = 2.5f,
                Roll = -3.0f,
                Throttle = -0.5f,
                TranslateX = float.PositiveInfinity,
                TranslateY = 5.0f,
                TranslateZ = -5.0f,
                WheelThrottle = float.NegativeInfinity,
                WheelSteer = 1.5f,
                CookedMaxStoppingTime = -2.0f,
                SasMode = 11u, // > Maneuver (10)
                Pad0 = 0xCAFE_BABEu,
            };

            TelemetryMath.SanitizeControlCommand(ref cmd);

            Assert.Equal(ControlCommand.ExpectedSize, cmd.StructSize);
            Assert.Equal(0f, cmd.Pitch);
            Assert.Equal(1f, cmd.Yaw);
            Assert.Equal(-1f, cmd.Roll);
            Assert.Equal(0f, cmd.Throttle);
            Assert.Equal(0f, cmd.TranslateX);
            Assert.Equal(1f, cmd.TranslateY);
            Assert.Equal(-1f, cmd.TranslateZ);
            Assert.Equal(0f, cmd.WheelThrottle);
            Assert.Equal(1f, cmd.WheelSteer);
            Assert.Equal(0f, cmd.CookedMaxStoppingTime);
            Assert.Equal(0u, cmd.SasMode);
            Assert.Equal(0u, cmd.Pad0);

            // Throttle > 1 clamps to 1, valid SasMode == 10 is preserved.
            cmd.Throttle = 4.0f;
            cmd.SasMode = (uint)SasMode.Maneuver;
            cmd.CookedMaxStoppingTime = float.NaN;
            TelemetryMath.SanitizeControlCommand(ref cmd);
            Assert.Equal(1f, cmd.Throttle);
            Assert.Equal((uint)SasMode.Maneuver, cmd.SasMode);
            Assert.Equal(0f, cmd.CookedMaxStoppingTime);
        }

        [Fact]
        public void ConvertUnityWorldToEciMatchesOrbitXzyAndPreservesLaunchpadOrientation()
        {
            // Unity Y-up world: lon 0 = (1,0,0), lon 90E = (0,0,1), North Pole = (0,1,0).
            AssertVec3Near(new Vec3d(1, 0, 0), TelemetryMath.ConvertUnityWorldToEci(1, 0, 0), 0.0);
            AssertVec3Near(new Vec3d(0, 1, 0), TelemetryMath.ConvertUnityWorldToEci(0, 0, 1), 0.0);
            AssertVec3Near(new Vec3d(0, 0, 1), TelemetryMath.ConvertUnityWorldToEci(0, 1, 0), 0.0);
            AssertVec3Near(new Vec3d(0, 0, 0), TelemetryMath.ConvertUnityWorldToEci(double.NaN, double.PositiveInfinity, double.NegativeInfinity), 0.0);

            // Upright rocket on equator at lon = 0: Ref.up = (1,0,0), Ref.right = (0,0,1) (East), Ref.forward = (0,1,0) (North).
            // Matches orbit.pos.normalized = (1,0,0) with zero attitude error (unlike old WorldToLocal(v).xzy).
            Vec3d c0 = TelemetryMath.ConvertUnityWorldToEci(1, 0, 0);
            Vec3d c1 = TelemetryMath.ConvertUnityWorldToEci(0, 0, 1);
            Vec3d c2 = TelemetryMath.ConvertUnityWorldToEci(0, 1, 0);
            Quatd attitude = TelemetryMath.QuatFromBasis(c0, c1, c2);
            AssertVec3Near(new Vec3d(1, 0, 0), TelemetryMath.RotateByQuat(attitude, new Vec3d(1, 0, 0)));
            AssertVec3Near(new Vec3d(0, 1, 0), TelemetryMath.RotateByQuat(attitude, new Vec3d(0, 1, 0)));
            AssertVec3Near(new Vec3d(0, 0, 1), TelemetryMath.RotateByQuat(attitude, new Vec3d(0, 0, 1)));

            // Verify pitching 64 deg above horizon heading East (90 deg) points nose East (+Y > 0), never West (-Y).
            double pitchRad = TelemetryMath.DegreesToRadians(64.0);
            Vec3d targetNose = new Vec3d(Math.Sin(pitchRad), Math.Cos(pitchRad), 0.0);
            Vec3d targetStbd = new Vec3d(0.0, 0.0, -1.0);
            Vec3d targetVent = new Vec3d(-Math.Cos(pitchRad), Math.Sin(pitchRad), 0.0);
            Quatd target = TelemetryMath.QuatFromBasis(targetNose, targetStbd, targetVent);
            AttitudeErrorResult err = CookedSteeringMath.ComputeAttitudeErrorFrd(attitude, target, lockRoll: false);
            Assert.Equal(TelemetryMath.DegreesToRadians(26.0), err.SteeringErrorRad, 10);
            Assert.True(err.ErrorFrd.Z > 0.0, "Heading East from vertical must command positive yaw (+Z FRD / starboard).");
            Assert.True(Math.Abs(err.ErrorFrd.Y) < 1e-10);
        }
    }
}
