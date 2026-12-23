using System.Collections.Generic;
using kFSW.Core;
using kWASM.Abi;
using UnityEngine;

namespace kFSW.Flight
{
    /// <summary>
    /// Host-side cooked steering controller bridging KSP 1.12.5 <see cref="ITorqueProvider"/> modules
    /// (<see cref="ModuleReactionWheel"/>, <see cref="ModuleRCS"/>/<see cref="ModuleRCSFX"/>,
    /// <see cref="ModuleGimbal"/>, <see cref="ModuleControlSurface"/>/<see cref="ModuleAeroSurface"/>)
    /// and <c>vessel.MOI</c> into <see cref="CookedSteeringSolver"/> with zero steady-state GC allocations.
    /// </summary>
    public sealed class CookedSteeringController
    {
        private enum TorqueProviderKind : byte
        {
            ReactionWheel = 0,
            Rcs = 1,
            Gimbal = 2,
            ControlSurface = 3,
        }

        private readonly struct TorqueProviderEntry
        {
            public readonly TorqueProviderKind Kind;
            public readonly ITorqueProvider Provider;
            public readonly PartModule Module;
            public readonly ModuleReactionWheel? ReactionWheel;
            public readonly ModuleRCS? Rcs;
            public readonly ModuleGimbal? Gimbal;
            public readonly ModuleControlSurface? ControlSurface;

            public TorqueProviderEntry(
                TorqueProviderKind kind,
                ITorqueProvider provider,
                PartModule module,
                ModuleReactionWheel? reactionWheel = null,
                ModuleRCS? rcs = null,
                ModuleGimbal? gimbal = null,
                ModuleControlSurface? controlSurface = null)
            {
                Kind = kind;
                Provider = provider;
                Module = module;
                ReactionWheel = reactionWheel;
                Rcs = rcs;
                Gimbal = gimbal;
                ControlSurface = controlSurface;
            }
        }

        private readonly List<TorqueProviderEntry> _providers = new List<TorqueProviderEntry>(16);
        private readonly CookedSteeringSolver _solver = new CookedSteeringSolver();
        private Vessel? _cachedVessel;
        private Transform? _cachedRefTransform;
        private double _previewErrorRad;
        private bool _hasPreviewError;

        public double SteeringErrorRad => _hasPreviewError ? _previewErrorRad : _solver.SteeringErrorRad;
        public float LastPitch => _solver.LastPitch;
        public float LastYaw => _solver.LastYaw;
        public float LastRoll => _solver.LastRoll;

        /// <summary>
        /// Rebuilds the cached torque-provider list. Call on vessel creation, coupling, or modification —
        /// never in the 50 Hz hot path.
        /// </summary>
        public void RefreshTorqueProviders(Vessel? vessel)
        {
            _providers.Clear();
            _cachedVessel = vessel;

            if (vessel == null || vessel.parts == null)
            {
                return;
            }

            List<Part> parts = vessel.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (part == null || part.Modules == null)
                {
                    continue;
                }

                PartModuleList modules = part.Modules;
                for (int j = 0; j < modules.Count; j++)
                {
                    PartModule module = modules[j];
                    if (module == null)
                    {
                        continue;
                    }

                    // ModuleRCSFX derives from ModuleRCS, and ModuleAeroSurface derives from ModuleControlSurface,
                    // so both subclasses are captured here without per-part list allocations.
                    if (module is ModuleReactionWheel rw)
                    {
                        _providers.Add(new TorqueProviderEntry(
                            TorqueProviderKind.ReactionWheel,
                            rw,
                            rw,
                            reactionWheel: rw));
                    }
                    else if (module is ModuleRCS rcs)
                    {
                        _providers.Add(new TorqueProviderEntry(
                            TorqueProviderKind.Rcs,
                            rcs,
                            rcs,
                            rcs: rcs));
                    }
                    else if (module is ModuleGimbal gimbal)
                    {
                        _providers.Add(new TorqueProviderEntry(
                            TorqueProviderKind.Gimbal,
                            gimbal,
                            gimbal,
                            gimbal: gimbal));
                    }
                    else if (module is ModuleControlSurface cs)
                    {
                        _providers.Add(new TorqueProviderEntry(
                            TorqueProviderKind.ControlSurface,
                            cs,
                            cs,
                            controlSurface: cs));
                    }
                }
            }
        }

        public void Reset()
        {
            _solver.Reset();
            _cachedRefTransform = null;
            _previewErrorRad = 0.0;
            _hasPreviewError = false;
        }

        /// <summary>
        /// Immediately computes and caches the geodesic attitude error for a newly commanded target
        /// so <c>TelemetryFrame.steering_error_rad</c> is never falsely <c>0.0</c> before the first <c>OnFlyByWire</c>.
        /// </summary>
        public void PreviewSteeringError(Vessel? vessel, in ControlCommand cmd)
        {
            Transform? refT = vessel != null ? vessel.ReferenceTransform : null;
            if (refT == null)
            {
                _previewErrorRad = 0.0;
                _hasPreviewError = false;
                return;
            }

            if (refT != _cachedRefTransform)
            {
                _solver.Reset();
                _cachedRefTransform = refT;
            }

            Vec3d c0 = TelemetrySampler.ToEci(refT.up);
            Vec3d c1 = TelemetrySampler.ToEci(refT.right);
            Vec3d c2 = TelemetrySampler.ToEci(refT.forward);
            Quatd attitudeEci = TelemetryMath.QuatFromBasis(c0, c1, c2);
            bool lockRoll = (cmd.CookedFlags & (uint)CookedFlags.LockRoll) != 0u;
            AttitudeErrorResult err = CookedSteeringMath.ComputeAttitudeErrorFrd(attitudeEci, cmd.CookedTargetEci, lockRoll);
            _previewErrorRad = err.SteeringErrorRad;
            _hasPreviewError = true;
        }

        /// <summary>
        /// Samples current vessel attitude, angular velocity, MOI, and available torque, then runs one
        /// step of the cascaded cooked-steering controller.
        /// </summary>
        public void Step(
            Vessel vessel,
            in ControlCommand cmd,
            double dtSeconds,
            out float pitch,
            out float yaw,
            out float roll)
        {
            if (vessel == null)
            {
                Reset();
                pitch = 0f;
                yaw = 0f;
                roll = 0f;
                return;
            }

            if (vessel != _cachedVessel)
            {
                RefreshTorqueProviders(vessel);
            }

            Transform? refT = vessel.ReferenceTransform;
            if (refT == null)
            {
                Reset();
                pitch = 0f;
                yaw = 0f;
                roll = 0f;
                return;
            }

            if (refT != _cachedRefTransform)
            {
                _solver.Reset();
                _cachedRefTransform = refT;
            }

            _hasPreviewError = false;

            Vec3d c0 = TelemetrySampler.ToEci(refT.up);
            Vec3d c1 = TelemetrySampler.ToEci(refT.right);
            Vec3d c2 = TelemetrySampler.ToEci(refT.forward);
            Quatd attitudeEci = TelemetryMath.QuatFromBasis(c0, c1, c2);

            Vector3 w = vessel.angularVelocity;
            Vec3d angVelBodyFrd = TelemetryMath.ConvertAngularVelocityToFrd(w.x, w.y, w.z);

            Vector3 rawMoi = vessel.MOI;
            Vec3d moiFrdKgM2 = CookedSteeringMath.ConvertKspMoiToFrdKgM2(rawMoi.x, rawMoi.y, rawMoi.z);

            AggregatePotentialTorqueFrdNm(vessel, out Vec3d posTorqueFrdNm, out Vec3d negTorqueFrdNm);

            bool lockRoll = (cmd.CookedFlags & (uint)CookedFlags.LockRoll) != 0u;
            _solver.Solve(
                in attitudeEci,
                in angVelBodyFrd,
                in cmd.CookedTargetEci,
                lockRoll,
                cmd.CookedMaxStoppingTime,
                in moiFrdKgM2,
                in posTorqueFrdNm,
                in negTorqueFrdNm,
                dtSeconds,
                out pitch,
                out yaw,
                out roll);
        }

        public void ApplyCached(FlightCtrlState state)
        {
            state.pitch = _solver.LastPitch;
            state.yaw = _solver.LastYaw;
            state.roll = _solver.LastRoll;
        }

        private void AggregatePotentialTorqueFrdNm(
            Vessel vessel,
            out Vec3d posTorqueFrdNm,
            out Vec3d negTorqueFrdNm)
        {
            double basePosPitch = 0.0;
            double basePosRoll = 0.0;
            double basePosYaw = 0.0;
            double baseNegPitch = 0.0;
            double baseNegRoll = 0.0;
            double baseNegYaw = 0.0;

            double aeroPosPitch = 0.0;
            double aeroPosRoll = 0.0;
            double aeroPosYaw = 0.0;
            double aeroNegPitch = 0.0;
            double aeroNegRoll = 0.0;
            double aeroNegYaw = 0.0;

            bool rcsGroupOn = vessel.ActionGroups != null && vessel.ActionGroups[KSPActionGroup.RCS];
            double aeroAuthorityFactor = CookedSteeringMath.ComputeControlSurfaceAuthorityFactor(
                vessel.atmDensity,
                vessel.dynamicPressurekPa);

            for (int i = 0; i < _providers.Count; i++)
            {
                TorqueProviderEntry entry = _providers[i];
                PartModule mod = entry.Module;
                if (mod == null || mod.part == null || mod.vessel != vessel)
                {
                    continue;
                }

                if (!mod.isEnabled || !mod.moduleIsEnabled)
                {
                    continue;
                }

                double scale = 1.0;
                switch (entry.Kind)
                {
                    case TorqueProviderKind.ReactionWheel:
                    {
                        ModuleReactionWheel? rw = entry.ReactionWheel;
                        // Do NOT check rw.operational: KSP 1.12.5 ModuleReactionWheel.ActiveUpdate sets
                        // operational = false whenever inputSum <= 0, causing a zero-torque deadlock on idle wheels.
                        // Match ModuleReactionWheel.GetPotentialTorque: require Active state and non-SAS-only mode
                        // (actuatorModeCycle == 2 is "SAS Only", ignored while cooked steering disables SAS).
                        if (rw == null ||
                            rw.wheelState != ModuleReactionWheel.WheelState.Active ||
                            rw.actuatorModeCycle == 2)
                        {
                            continue;
                        }

                        // Stock KSP 1.12.5 ModuleReactionWheel.GetPotentialTorque ignores authorityLimiter.
                        scale = TelemetryMath.ClampFinite(rw.authorityLimiter * 0.01, 0.0, 1.0);
                        if (scale <= 0.0)
                        {
                            continue;
                        }

                        break;
                    }

                    case TorqueProviderKind.Rcs:
                    {
                        ModuleRCS? rcs = entry.Rcs;
                        if (rcs == null ||
                            !rcsGroupOn ||
                            !rcs.rcsEnabled ||
                            rcs.isJustForShow ||
                            rcs.flameout ||
                            (rcs.part.ShieldedFromAirstream && !rcs.shieldedCanThrust))
                        {
                            continue;
                        }

                        break;
                    }

                    case TorqueProviderKind.Gimbal:
                    {
                        ModuleGimbal? gimbal = entry.Gimbal;
                        if (gimbal == null || gimbal.gimbalLock)
                        {
                            continue;
                        }

                        break;
                    }

                    case TorqueProviderKind.ControlSurface:
                    {
                        ModuleControlSurface? cs = entry.ControlSurface;
                        // Strictly zero aerodynamic torque in vacuum or when deployed/shielded.
                        if (aeroAuthorityFactor <= 0.0 ||
                            cs == null ||
                            cs.deploy ||
                            cs.part.ShieldedFromAirstream)
                        {
                            continue;
                        }

                        scale = TelemetryMath.ClampFinite(System.Math.Abs(cs.authorityLimiter) * 0.01, 0.0, 1.5);
                        if (scale <= 0.0)
                        {
                            continue;
                        }

                        break;
                    }
                }

                entry.Provider.GetPotentialTorque(out Vector3 pos, out Vector3 neg);
                double pX = System.Math.Abs(TelemetryMath.SafeDouble(pos.x)) * scale;
                double pY = System.Math.Abs(TelemetryMath.SafeDouble(pos.y)) * scale;
                double pZ = System.Math.Abs(TelemetryMath.SafeDouble(pos.z)) * scale;
                double nX = System.Math.Abs(TelemetryMath.SafeDouble(neg.x)) * scale;
                double nY = System.Math.Abs(TelemetryMath.SafeDouble(neg.y)) * scale;
                double nZ = System.Math.Abs(TelemetryMath.SafeDouble(neg.z)) * scale;

                if (entry.Kind == TorqueProviderKind.Rcs && entry.Rcs != null)
                {
                    if (!entry.Rcs.enablePitch) { pX = 0.0; nX = 0.0; }
                    if (!entry.Rcs.enableRoll) { pY = 0.0; nY = 0.0; }
                    if (!entry.Rcs.enableYaw) { pZ = 0.0; nZ = 0.0; }
                }
                else if (entry.Kind == TorqueProviderKind.Gimbal && entry.Gimbal != null)
                {
                    if (!entry.Gimbal.enablePitch) { pX = 0.0; nX = 0.0; }
                    if (!entry.Gimbal.enableRoll) { pY = 0.0; nY = 0.0; }
                    if (!entry.Gimbal.enableYaw) { pZ = 0.0; nZ = 0.0; }
                }
                else if (entry.Kind == TorqueProviderKind.ControlSurface && entry.ControlSurface != null)
                {
                    if (entry.ControlSurface.ignorePitch) { pX = 0.0; nX = 0.0; }
                    if (entry.ControlSurface.ignoreRoll) { pY = 0.0; nY = 0.0; }
                    if (entry.ControlSurface.ignoreYaw) { pZ = 0.0; nZ = 0.0; }

                    aeroPosPitch += pX;
                    aeroPosRoll += pY;
                    aeroPosYaw += pZ;
                    aeroNegPitch += nX;
                    aeroNegRoll += nY;
                    aeroNegYaw += nZ;
                    continue;
                }

                basePosPitch += pX;
                basePosRoll += pY;
                basePosYaw += pZ;
                baseNegPitch += nX;
                baseNegRoll += nY;
                baseNegYaw += nZ;
            }

            Vec3d basePosFrdNm = CookedSteeringMath.ConvertKspTorqueToFrdNm(basePosPitch, basePosRoll, basePosYaw);
            Vec3d baseNegFrdNm = CookedSteeringMath.ConvertKspTorqueToFrdNm(baseNegPitch, baseNegRoll, baseNegYaw);
            Vec3d aeroPosFrdNm = CookedSteeringMath.ConvertKspTorqueToFrdNm(aeroPosPitch, aeroPosRoll, aeroPosYaw);
            Vec3d aeroNegFrdNm = CookedSteeringMath.ConvertKspTorqueToFrdNm(aeroNegPitch, aeroNegRoll, aeroNegYaw);

            posTorqueFrdNm = CookedSteeringMath.CombineActuatorTorqueFrdNm(in basePosFrdNm, in aeroPosFrdNm, aeroAuthorityFactor);
            negTorqueFrdNm = CookedSteeringMath.CombineActuatorTorqueFrdNm(in baseNegFrdNm, in aeroNegFrdNm, aeroAuthorityFactor);
        }
    }
}
