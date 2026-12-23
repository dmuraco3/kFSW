using System;
using kFSW.Core;
using kWASM.Abi;
using Xunit;
using Xunit.Abstractions;

namespace kWASM.Tests
{
    public sealed class CookedSteeringTests
    {
        private const double DegToRad = Math.PI / 180.0;
        private const double RadToDeg = 180.0 / Math.PI;
        private readonly ITestOutputHelper _output;

        public CookedSteeringTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class RigidBody3Dof
        {
            public Quatd AttitudeEci;
            public Vec3d OmegaFrd;
            public Vec3d MoiFrdKgM2;
            public Vec3d PosTorqueFrdNm;
            public Vec3d NegTorqueFrdNm;

            public RigidBody3Dof(
                Quatd initialAttitude,
                Vec3d initialOmega,
                Vec3d moiFrdKgM2,
                Vec3d posTorqueFrdNm,
                Vec3d negTorqueFrdNm)
            {
                AttitudeEci = initialAttitude;
                OmegaFrd = initialOmega;
                MoiFrdKgM2 = moiFrdKgM2;
                PosTorqueFrdNm = posTorqueFrdNm;
                NegTorqueFrdNm = negTorqueFrdNm;
            }

            public void StepRk4(float pitchCmd, float yawCmd, float rollCmd, Vec3d disturbanceTorqueNm, double dt)
            {
                double tauX = rollCmd >= 0f ? rollCmd * PosTorqueFrdNm.X : rollCmd * NegTorqueFrdNm.X;
                double tauY = pitchCmd >= 0f ? pitchCmd * PosTorqueFrdNm.Y : pitchCmd * NegTorqueFrdNm.Y;
                double tauZ = yawCmd >= 0f ? yawCmd * PosTorqueFrdNm.Z : yawCmd * NegTorqueFrdNm.Z;
                Vec3d netTorque = new Vec3d(
                    tauX + disturbanceTorqueNm.X,
                    tauY + disturbanceTorqueNm.Y,
                    tauZ + disturbanceTorqueNm.Z);

                const int substeps = 4;
                double h = dt / substeps;
                for (int s = 0; s < substeps; s++)
                {
                    Deriv(AttitudeEci, OmegaFrd, netTorque, out Quatd dq1, out Vec3d dw1);
                    Deriv(AddQuat(AttitudeEci, dq1, 0.5 * h), AddVec(OmegaFrd, dw1, 0.5 * h), netTorque, out Quatd dq2, out Vec3d dw2);
                    Deriv(AddQuat(AttitudeEci, dq2, 0.5 * h), AddVec(OmegaFrd, dw2, 0.5 * h), netTorque, out Quatd dq3, out Vec3d dw3);
                    Deriv(AddQuat(AttitudeEci, dq3, h), AddVec(OmegaFrd, dw3, h), netTorque, out Quatd dq4, out Vec3d dw4);

                    AttitudeEci = new Quatd(
                        AttitudeEci.X + (h / 6.0) * (dq1.X + 2.0 * dq2.X + 2.0 * dq3.X + dq4.X),
                        AttitudeEci.Y + (h / 6.0) * (dq1.Y + 2.0 * dq2.Y + 2.0 * dq3.Y + dq4.Y),
                        AttitudeEci.Z + (h / 6.0) * (dq1.Z + 2.0 * dq2.Z + 2.0 * dq3.Z + dq4.Z),
                        AttitudeEci.W + (h / 6.0) * (dq1.W + 2.0 * dq2.W + 2.0 * dq3.W + dq4.W));
                    CookedSteeringMath.TryNormalizeQuat(AttitudeEci, out AttitudeEci);

                    OmegaFrd = new Vec3d(
                        OmegaFrd.X + (h / 6.0) * (dw1.X + 2.0 * dw2.X + 2.0 * dw3.X + dw4.X),
                        OmegaFrd.Y + (h / 6.0) * (dw1.Y + 2.0 * dw2.Y + 2.0 * dw3.Y + dw4.Y),
                        OmegaFrd.Z + (h / 6.0) * (dw1.Z + 2.0 * dw2.Z + 2.0 * dw3.Z + dw4.Z));
                }
            }

            private void Deriv(Quatd q, Vec3d w, Vec3d tau, out Quatd dq, out Vec3d dw)
            {
                // Active Hamilton body-frame kinematics: dq/dt = 0.5 * q * (w, 0).
                Quatd wQuat = new Quatd(w.X, w.Y, w.Z, 0.0);
                Quatd prod = CookedSteeringMath.QuatMultiply(q, wQuat);
                dq = new Quatd(0.5 * prod.X, 0.5 * prod.Y, 0.5 * prod.Z, 0.5 * prod.W);

                // Euler rotational equation: I * dw/dt = tau - w x (I * w).
                double iwX = MoiFrdKgM2.X * w.X;
                double iwY = MoiFrdKgM2.Y * w.Y;
                double iwZ = MoiFrdKgM2.Z * w.Z;
                double crossX = (w.Y * iwZ) - (w.Z * iwY);
                double crossY = (w.Z * iwX) - (w.X * iwZ);
                double crossZ = (w.X * iwY) - (w.Y * iwX);

                dw = new Vec3d(
                    (tau.X - crossX) / MoiFrdKgM2.X,
                    (tau.Y - crossY) / MoiFrdKgM2.Y,
                    (tau.Z - crossZ) / MoiFrdKgM2.Z);
            }

            private static Quatd AddQuat(Quatd a, Quatd b, double scale)
            {
                return new Quatd(
                    a.X + (b.X * scale),
                    a.Y + (b.Y * scale),
                    a.Z + (b.Z * scale),
                    a.W + (b.W * scale));
            }

            private static Vec3d AddVec(Vec3d a, Vec3d b, double scale)
            {
                return new Vec3d(
                    a.X + (b.X * scale),
                    a.Y + (b.Y * scale),
                    a.Z + (b.Z * scale));
            }
        }

        private static void AssertVecNear(Vec3d expected, Vec3d actual, double tol = 1e-9)
        {
            Assert.True(
                Math.Abs(expected.X - actual.X) <= tol &&
                Math.Abs(expected.Y - actual.Y) <= tol &&
                Math.Abs(expected.Z - actual.Z) <= tol,
                $"Expected ({expected.X}, {expected.Y}, {expected.Z}), got ({actual.X}, {actual.Y}, {actual.Z}).");
        }

        [Fact]
        public void ConvertKspTorqueAndMoiPermuteAxesAndScaleToSi()
        {
            // KSP ReferenceTransform: (x=pitch, y=roll, z=yaw) in kN*m / t*m^2.
            // FRD: (x=roll, y=pitch, z=yaw) in N*m / kg*m^2.
            Vec3d torqueFrd = CookedSteeringMath.ConvertKspTorqueToFrdNm(pitchKnM: 12.0, rollKnM: -5.0, yawKnM: 20.0);
            AssertVecNear(new Vec3d(5_000.0, 12_000.0, 20_000.0), torqueFrd, 0.0);

            Vec3d moiFrd = CookedSteeringMath.ConvertKspMoiToFrdKgM2(pitchTM2: 400.0, rollTM2: 35.0, yawTM2: 410.0);
            AssertVecNear(new Vec3d(35_000.0, 400_000.0, 410_000.0), moiFrd, 0.0);
        }

        [Fact]
        public void ComputeAttitudeErrorFrd_IdentityQuarterTurnsDoubleCoverAnd180()
        {
            // Identity
            AttitudeErrorResult id = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, Quatd.Identity, lockRoll: true);
            AssertVecNear(new Vec3d(0, 0, 0), id.ErrorFrd);
            Assert.Equal(0.0, id.SteeringErrorRad, 12);

            // +90 deg roll (+X), pitch (+Y), yaw (+Z)
            Quatd rRoll = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(1, 0, 0), Math.PI * 0.5);
            Quatd rPitch = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), Math.PI * 0.5);
            Quatd rYaw = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 0, 1), Math.PI * 0.5);

            AssertVecNear(new Vec3d(Math.PI * 0.5, 0, 0), CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, rRoll, true).ErrorFrd);
            AssertVecNear(new Vec3d(0, Math.PI * 0.5, 0), CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, rPitch, true).ErrorFrd);
            AssertVecNear(new Vec3d(0, 0, Math.PI * 0.5), CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, rYaw, true).ErrorFrd);

            // Double-cover invariance: q and -q produce identical shortest-arc error.
            Quatd negTarget = new Quatd(-rPitch.X, -rPitch.Y, -rPitch.Z, -rPitch.W);
            AttitudeErrorResult errPos = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, rPitch, true);
            AttitudeErrorResult errNeg = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, negTarget, true);
            AssertVecNear(errPos.ErrorFrd, errNeg.ErrorFrd);
            Assert.Equal(errPos.SteeringErrorRad, errNeg.SteeringErrorRad, 12);

            // 180 deg flip (roll-locked)
            Quatd flip180 = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), Math.PI);
            AttitudeErrorResult err180Locked = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, flip180, true);
            Assert.Equal(Math.PI, err180Locked.SteeringErrorRad, 10);
            Assert.Equal(Math.PI, Math.Abs(err180Locked.ErrorFrd.Y), 10);

            // 180 deg flip (roll-free): deterministically pitches up around +Y with zero roll error.
            AttitudeErrorResult err180Free = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, flip180, false);
            Assert.Equal(Math.PI, err180Free.SteeringErrorRad, 10);
            AssertVecNear(new Vec3d(0, Math.PI, 0), err180Free.ErrorFrd);

            // Roll-free ignores pure roll offset (zero nose error).
            AttitudeErrorResult rollFreePureRoll = CookedSteeringMath.ComputeAttitudeErrorFrd(Quatd.Identity, rRoll, false);
            AssertVecNear(new Vec3d(0, 0, 0), rollFreePureRoll.ErrorFrd);
            Assert.Equal(0.0, rollFreePureRoll.SteeringErrorRad, 12);

            // Roll-free pitch/yaw error on an already-pitched vessel.
            Quatd cur = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 0, 1), 0.3);
            Quatd tgt = CookedSteeringMath.QuatMultiply(
                CookedSteeringMath.QuatMultiply(cur, CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 0.4)),
                CookedSteeringMath.QuatFromAxisAngle(new Vec3d(1, 0, 0), 1.1));
            AttitudeErrorResult errFree = CookedSteeringMath.ComputeAttitudeErrorFrd(cur, tgt, false);
            Assert.Equal(0.0, errFree.ErrorFrd.X, 12);
            Assert.Equal(0.4, errFree.SteeringErrorRad, 10);
            Assert.Equal(0.4, errFree.ErrorFrd.Y, 10);
            Assert.Equal(0.0, errFree.ErrorFrd.Z, 10);

            // Non-finite and zero quaternions return safe zero error.
            AttitudeErrorResult bad = CookedSteeringMath.ComputeAttitudeErrorFrd(
                new Quatd(double.NaN, 0, 0, 1),
                new Quatd(0, 0, 0, 0),
                true);
            Assert.Equal(0.0, bad.SteeringErrorRad);
            AssertVecNear(new Vec3d(0, 0, 0), bad.ErrorFrd);
        }

        [Fact]
        public void AxisSignVerification_PositiveCommandsIncreasePositiveRatesAndReduceError()
        {
            const double dt = 0.02;
            var cases = new[]
            {
                (Axis: new Vec3d(1, 0, 0), Name: "Roll"),
                (Axis: new Vec3d(0, 1, 0), Name: "Pitch"),
                (Axis: new Vec3d(0, 0, 1), Name: "Yaw"),
            };

            foreach (var c in cases)
            {
                var body = new RigidBody3Dof(
                    Quatd.Identity,
                    new Vec3d(0, 0, 0),
                    new Vec3d(100, 100, 100),
                    new Vec3d(500, 500, 500),
                    new Vec3d(500, 500, 500));
                var solver = new CookedSteeringSolver();
                Quatd target = CookedSteeringMath.QuatFromAxisAngle(c.Axis, 0.5);

                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);

                if (c.Name == "Roll") Assert.True(roll > 0f && Math.Abs(pitch) < 1e-6f && Math.Abs(yaw) < 1e-6f);
                if (c.Name == "Pitch") Assert.True(pitch > 0f && Math.Abs(roll) < 1e-6f && Math.Abs(yaw) < 1e-6f);
                if (c.Name == "Yaw") Assert.True(yaw > 0f && Math.Abs(roll) < 1e-6f && Math.Abs(pitch) < 1e-6f);

                double prevErr = solver.SteeringErrorRad;
                body.StepRk4(pitch, yaw, roll, default, dt);
                if (c.Name == "Roll") Assert.True(body.OmegaFrd.X > 0.0);
                if (c.Name == "Pitch") Assert.True(body.OmegaFrd.Y > 0.0);
                if (c.Name == "Yaw") Assert.True(body.OmegaFrd.Z > 0.0);

                // First 10 steps reduce error strictly monotonically on each single axis.
                for (int i = 0; i < 10; i++)
                {
                    solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                        body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                        out pitch, out yaw, out roll);
                    Assert.True(solver.SteeringErrorRad < prevErr, $"{c.Name} step {i}: error did not decrease.");
                    prevErr = solver.SteeringErrorRad;
                    body.StepRk4(pitch, yaw, roll, default, dt);
                }
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ClosedLoop_NimbleProbe_90DegSlewSettlesUnderHalfDegree(bool lockRoll)
        {
            const double dt = 0.02;
            var body = new RigidBody3Dof(
                Quatd.Identity,
                new Vec3d(0, 0, 0),
                new Vec3d(8.0, 15.0, 15.0),
                new Vec3d(300.0, 300.0, 300.0),
                new Vec3d(300.0, 300.0, 300.0));
            Quatd target = CookedSteeringMath.QuatMultiply(
                CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), Math.PI * 0.5),
                CookedSteeringMath.QuatFromAxisAngle(new Vec3d(1, 0, 0), lockRoll ? 0.6 : 1.4));

            var solver = new CookedSteeringSolver();
            double settleTime = -1.0;
            double maxLateErrDeg = 0.0;
            double maxOvershootDeg = 0.0;
            bool crossedTarget = false;

            for (int tick = 0; tick < 500; tick++) // 10 s
            {
                double t = tick * dt;
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, lockRoll, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);

                double errDeg = solver.SteeringErrorRad * RadToDeg;
                if (errDeg < 0.5 && settleTime < 0.0)
                {
                    settleTime = t;
                }
                else if (errDeg >= 0.5 && settleTime >= 0.0)
                {
                    settleTime = -1.0;
                }

                if (t >= 6.0 && errDeg > maxLateErrDeg)
                {
                    maxLateErrDeg = errDeg;
                }

                // Track pitch overshoot past 90 deg.
                Vec3d nose = TelemetryMath.RotateByQuat(body.AttitudeEci, new Vec3d(1, 0, 0));
                double pitchDeg = Math.Atan2(-nose.Z, nose.X) * RadToDeg;
                if (pitchDeg >= 90.0)
                {
                    crossedTarget = true;
                }

                if (crossedTarget && (pitchDeg - 90.0) > maxOvershootDeg)
                {
                    maxOvershootDeg = pitchDeg - 90.0;
                }

                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            double finalErrDeg = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target, lockRoll).SteeringErrorRad * RadToDeg;
            _output.WriteLine($"Nimble probe (lockRoll={lockRoll}): settle={settleTime:F2}s, finalErr={finalErrDeg:F4} deg, maxLateErr={maxLateErrDeg:F4} deg, overshoot={maxOvershootDeg:F3} deg");

            Assert.True(settleTime > 0.0 && settleTime < 5.0, $"Probe did not settle cleanly: settleTime={settleTime:F2}s");
            Assert.True(finalErrDeg < 0.5, $"Final error too high: {finalErrDeg:F4} deg");
            Assert.True(maxLateErrDeg < 0.5, $"Sustained oscillation detected: {maxLateErrDeg:F4} deg");
            Assert.True(maxOvershootDeg < 5.0, $"Excessive overshoot: {maxOvershootDeg:F3} deg");
        }

        [Fact]
        public void ClosedLoop_HeavyRocket_90DegSlewAndGravityTurnTracking()
        {
            const double dt = 0.02;
            var body = new RigidBody3Dof(
                Quatd.Identity,
                new Vec3d(0, 0, 0),
                new Vec3d(40_000.0, 500_000.0, 500_000.0),
                new Vec3d(15_000.0, 60_000.0, 60_000.0),
                new Vec3d(15_000.0, 60_000.0, 60_000.0));
            Quatd target90 = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), Math.PI * 0.5);
            var solver = new CookedSteeringSolver();

            double settleTime = -1.0;
            double maxOvershootDeg = 0.0;
            for (int tick = 0; tick < 1000; tick++) // 20 s
            {
                double t = tick * dt;
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target90, false, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);

                double errDeg = solver.SteeringErrorRad * RadToDeg;
                if (errDeg < 0.5 && settleTime < 0.0)
                {
                    settleTime = t;
                }
                else if (errDeg >= 0.5 && settleTime >= 0.0)
                {
                    settleTime = -1.0;
                }

                Vec3d nose = TelemetryMath.RotateByQuat(body.AttitudeEci, new Vec3d(1, 0, 0));
                double pitchDeg = Math.Atan2(-nose.Z, nose.X) * RadToDeg;
                if (pitchDeg - 90.0 > maxOvershootDeg)
                {
                    maxOvershootDeg = pitchDeg - 90.0;
                }

                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            double finalErr90 = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target90, false).SteeringErrorRad * RadToDeg;
            _output.WriteLine($"Heavy rocket 90 deg slew: settle={settleTime:F2}s, finalErr={finalErr90:F4} deg, overshoot={maxOvershootDeg:F3} deg");
            Assert.True(settleTime > 0.0 && settleTime < 15.0, $"Heavy rocket did not settle cleanly: settleTime={settleTime:F2}s");
            Assert.True(finalErr90 < 0.5, $"Final 90 deg error too high: {finalErr90:F4} deg");
            Assert.True(maxOvershootDeg < 5.0, $"Heavy rocket overshot excessively: {maxOvershootDeg:F3} deg");

            // Dynamic 45 deg gravity-turn ramp over 30 s, then hold for 10 s.
            body = new RigidBody3Dof(
                Quatd.Identity,
                new Vec3d(0, 0, 0),
                new Vec3d(40_000.0, 500_000.0, 500_000.0),
                new Vec3d(15_000.0, 60_000.0, 60_000.0),
                new Vec3d(15_000.0, 60_000.0, 60_000.0));
            solver.Reset();

            double maxTrackErrDeg = 0.0;
            for (int tick = 0; tick < 2000; tick++) // 40 s
            {
                double t = tick * dt;
                double frac = Math.Min(t / 30.0, 1.0);
                double targetAngle = (45.0 * DegToRad) * frac;
                Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), targetAngle);

                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, false, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);

                double errDeg = solver.SteeringErrorRad * RadToDeg;
                if (t > 2.0 && errDeg > maxTrackErrDeg)
                {
                    maxTrackErrDeg = errDeg;
                }

                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            Quatd finalTarget = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 45.0 * DegToRad);
            double finalTrackErr = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, finalTarget, false).SteeringErrorRad * RadToDeg;
            _output.WriteLine($"Heavy rocket 45 deg gravity-turn tracking: maxTrackErr={maxTrackErrDeg:F3} deg, finalErr={finalTrackErr:F4} deg");
            Assert.True(maxTrackErrDeg < 2.0, $"Tracking lag too high: {maxTrackErrDeg:F3} deg");
            Assert.True(finalTrackErr < 0.25, $"Final tracking error too high: {finalTrackErr:F4} deg");
        }

        [Fact]
        public void ClosedLoop_ConstantDisturbanceTorque_IntegralEliminatesSteadyStateError()
        {
            const double dt = 0.02;
            var body = new RigidBody3Dof(
                Quatd.Identity,
                new Vec3d(0, 0, 0),
                new Vec3d(200.0, 1_500.0, 1_500.0),
                new Vec3d(2_000.0, 6_000.0, 6_000.0),
                new Vec3d(2_000.0, 6_000.0, 6_000.0));
            Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 20.0 * DegToRad);
            // Constant 25% opposing pitch disturbance (simulating CoM offset / aero torque).
            Vec3d disturbance = new Vec3d(0.0, -1_500.0, 0.0);

            var solver = new CookedSteeringSolver();
            for (int tick = 0; tick < 500; tick++) // 10 s with disturbance
            {
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);
                body.StepRk4(pitch, yaw, roll, disturbance, dt);
            }

            double errWithDisturbanceDeg = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target, true).SteeringErrorRad * RadToDeg;
            Assert.True(errWithDisturbanceDeg < 0.5, $"Integral failed to cancel disturbance: {errWithDisturbanceDeg:F4} deg");

            // Drop disturbance abruptly and confirm clean recovery without windup explosion.
            double maxRecoveryErrDeg = 0.0;
            for (int tick = 0; tick < 400; tick++) // 8 s recovery
            {
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);
                double errDeg = solver.SteeringErrorRad * RadToDeg;
                if (errDeg > maxRecoveryErrDeg)
                {
                    maxRecoveryErrDeg = errDeg;
                }

                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            double finalErrDeg = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target, true).SteeringErrorRad * RadToDeg;
            _output.WriteLine($"Disturbance rejection: steadyErr={errWithDisturbanceDeg:F4} deg, maxRecoveryErr={maxRecoveryErrDeg:F3} deg, finalErr={finalErrDeg:F4} deg");
            Assert.True(maxRecoveryErrDeg < 10.0, $"Integral windup kick too large: {maxRecoveryErrDeg:F3} deg");
            Assert.True(finalErrDeg < 0.5, $"Did not recover after disturbance removal: {finalErrDeg:F4} deg");
        }

        [Fact]
        public void ClosedLoop_RollFreeDampsResidualSpinWithoutChasingRollAngle()
        {
            const double dt = 0.02;
            var body = new RigidBody3Dof(
                Quatd.Identity,
                new Vec3d(1.0, 0.0, 0.0), // 1 rad/s roll spin
                new Vec3d(50.0, 200.0, 200.0),
                new Vec3d(400.0, 1_000.0, 1_000.0),
                new Vec3d(400.0, 1_000.0, 1_000.0));
            Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(1, 0, 0), 1.5); // Pure roll offset
            var solver = new CookedSteeringSolver();

            for (int tick = 0; tick < 150; tick++) // 3 s
            {
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, lockRoll: false, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);
                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            Assert.True(Math.Abs(body.OmegaFrd.X) < 0.05, $"Residual roll rate not damped: {body.OmegaFrd.X:F4} rad/s");
            Assert.True(solver.SteeringErrorRad * RadToDeg < 0.1, $"Nose wandered: {solver.SteeringErrorRad * RadToDeg:F4} deg");
            // Roll angle must NOT have chased the arbitrary 1.5 rad target angle.
            double rollErrLocked = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target, true).SteeringErrorRad;
            Assert.True(rollErrLocked > 0.5, $"Roll-free mode unexpectedly chased target roll angle (remaining err={rollErrLocked:F3} rad)");
        }

        [Fact]
        public void ClosedLoop_AsymmetricTorqueAndZeroTorqueAndResetAreSafe()
        {
            const double dt = 0.02;
            var solver = new CookedSteeringSolver();

            // Zero torque outputs zeros and stays finite.
            solver.Solve(
                Quatd.Identity,
                new Vec3d(0.2, -0.3, 0.4),
                CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 0.8),
                true,
                2.0f,
                new Vec3d(100, 100, 100),
                default,
                default,
                dt,
                out float pitch,
                out float yaw,
                out float roll);
            Assert.Equal(0f, pitch);
            Assert.Equal(0f, yaw);
            Assert.Equal(0f, roll);
            Assert.True(solver.SteeringErrorRad > 0.7);

            solver.Reset();
            Assert.Equal(0.0, solver.SteeringErrorRad);
            Assert.Equal(0f, solver.LastPitch);
            Assert.Equal(0f, solver.LastYaw);
            Assert.Equal(0f, solver.LastRoll);

            // Asymmetric torque still settles cleanly.
            var asym = new RigidBody3Dof(
                Quatd.Identity,
                default,
                new Vec3d(100, 1_000, 1_000),
                new Vec3d(500, 4_000, 4_000),
                new Vec3d(500, 1_500, 1_500));
            Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 60.0 * DegToRad);
            for (int tick = 0; tick < 600; tick++)
            {
                solver.Solve(asym.AttitudeEci, asym.OmegaFrd, target, true, 2.0f,
                    asym.MoiFrdKgM2, asym.PosTorqueFrdNm, asym.NegTorqueFrdNm, dt,
                    out pitch, out yaw, out roll);
                asym.StepRk4(pitch, yaw, roll, default, dt);
            }

            double finalAsymErr = CookedSteeringMath.ComputeAttitudeErrorFrd(asym.AttitudeEci, target, true).SteeringErrorRad * RadToDeg;
            Assert.True(finalAsymErr < 0.5, $"Asymmetric torque did not settle: {finalAsymErr:F4} deg");
        }

        [Theory]
        [InlineData(0.1f, 0.02)]
        [InlineData(0.5f, 0.08)]
        [InlineData(2.0f, 0.08)]
        [InlineData(0.5f, 0.50)]
        public void ClosedLoop_PhysicsWarpAndAggressiveStoppingTime_StayCriticallyDamped(float maxStopS, double dt)
        {
            var body = new RigidBody3Dof(
                Quatd.Identity,
                default,
                new Vec3d(20.0, 40.0, 40.0),
                new Vec3d(200.0, 200.0, 200.0),
                new Vec3d(200.0, 200.0, 200.0));
            Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 45.0 * DegToRad);
            var solver = new CookedSteeringSolver();

            double maxOvershootDeg = 0.0;
            // Scale horizon with the discrete-stability-limited outer time constant (3 * dt / 0.24).
            double simDurationS = Math.Max(40.0, 10.0 * (3.0 * dt / 0.24));
            int ticks = (int)Math.Ceiling(simDurationS / dt);
            for (int i = 0; i < ticks; i++)
            {
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, maxStopS,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out float pitch, out float yaw, out float roll);
                Vec3d nose = TelemetryMath.RotateByQuat(body.AttitudeEci, new Vec3d(1, 0, 0));
                double pitchDeg = Math.Atan2(-nose.Z, nose.X) * RadToDeg;
                if (pitchDeg - 45.0 > maxOvershootDeg)
                {
                    maxOvershootDeg = pitchDeg - 45.0;
                }

                body.StepRk4(pitch, yaw, roll, default, dt);
            }

            double finalErrDeg = CookedSteeringMath.ComputeAttitudeErrorFrd(body.AttitudeEci, target, true).SteeringErrorRad * RadToDeg;
            _output.WriteLine($"Warp/tStop test (tStop={maxStopS}s, dt={dt}s): finalErr={finalErrDeg:F4} deg, overshoot={maxOvershootDeg:F3} deg");
            Assert.True(finalErrDeg < 0.5, $"Did not settle (tStop={maxStopS}, dt={dt}): {finalErrDeg:F4} deg");
            Assert.True(maxOvershootDeg < 5.0, $"Overshot under warp/aggressive tStop (tStop={maxStopS}, dt={dt}): {maxOvershootDeg:F3} deg");
        }

        [Fact]
        public void OneSidedTorque_AndSuddenTorqueDrop_AndSanitizeCookedFields()
        {
            const double dt = 0.02;
            var solver = new CookedSteeringSolver();

            // One-sided torque (posT > 0, negT == 0) with positive pitch error must NOT accelerate into unbrakeable overshoot.
            solver.Solve(
                Quatd.Identity,
                default,
                CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 0.5),
                true,
                2.0f,
                new Vec3d(100, 100, 100),
                new Vec3d(0, 500, 0),
                new Vec3d(0, 0, 0),
                dt,
                out float pitch,
                out float yaw,
                out float roll);
            Assert.Equal(0f, pitch);
            Assert.Equal(0f, yaw);
            Assert.Equal(0f, roll);

            // Build up integral with disturbance, then drop available torque 10x and verify smooth clamped output.
            var body = new RigidBody3Dof(
                Quatd.Identity,
                default,
                new Vec3d(100, 1_000, 1_000),
                new Vec3d(2_000, 6_000, 6_000),
                new Vec3d(2_000, 6_000, 6_000));
            Quatd target = CookedSteeringMath.QuatFromAxisAngle(new Vec3d(0, 1, 0), 10.0 * DegToRad);
            Vec3d disturbance = new Vec3d(0, -3_000, 0);
            for (int i = 0; i < 200; i++)
            {
                solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                    body.MoiFrdKgM2, body.PosTorqueFrdNm, body.NegTorqueFrdNm, dt,
                    out pitch, out yaw, out roll);
                body.StepRk4(pitch, yaw, roll, disturbance, dt);
            }

            solver.Solve(body.AttitudeEci, body.OmegaFrd, target, true, 2.0f,
                body.MoiFrdKgM2, new Vec3d(200, 600, 600), new Vec3d(200, 600, 600), dt,
                out pitch, out yaw, out roll);
            Assert.InRange(pitch, -1f, 1f);
            Assert.True(!float.IsNaN(pitch) && !float.IsInfinity(pitch));

            // TelemetryMath.SanitizeControlCommand fixes zero/NaN CookedTargetEci and clamps stopping time > 20s.
            ControlCommand cmd = ControlCommand.Create();
            cmd.CookedTargetEci = new Quatd(double.NaN, 0, 0, 1);
            cmd.CookedMaxStoppingTime = 99f;
            TelemetryMath.SanitizeControlCommand(ref cmd);
            Assert.Equal(Quatd.Identity.W, cmd.CookedTargetEci.W);
            Assert.Equal(0.0, cmd.CookedTargetEci.X);
            Assert.Equal(20f, cmd.CookedMaxStoppingTime);

            cmd.CookedTargetEci = new Quatd(0, 0, 0, 0);
            TelemetryMath.SanitizeControlCommand(ref cmd);
            Assert.Equal(Quatd.Identity.W, cmd.CookedTargetEci.W);
        }
    }
}
