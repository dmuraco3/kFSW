using System.Collections.Generic;
using kFSW.Core;
using kWASM.Abi;
using UnityEngine;

namespace kFSW.Flight
{
    /// <summary>
    /// Zero-GC 50 Hz telemetry sampler converting KSP 1.12.5 vessel state into right-handed SI <see cref="TelemetryFrame"/> values.
    /// </summary>
    public sealed class TelemetrySampler
    {
        public static readonly KSPActionGroup[] CustomActionGroups =
        {
            KSPActionGroup.Custom01,
            KSPActionGroup.Custom02,
            KSPActionGroup.Custom03,
            KSPActionGroup.Custom04,
            KSPActionGroup.Custom05,
            KSPActionGroup.Custom06,
            KSPActionGroup.Custom07,
            KSPActionGroup.Custom08,
            KSPActionGroup.Custom09,
            KSPActionGroup.Custom10,
        };

        private readonly List<ModuleEngines> _engines = new List<ModuleEngines>(16);
        private bool _electricChargeResolved;
        private int _electricChargeId;

        /// <summary>
        /// Rebuilds cached part-module references. Call on vessel creation, coupling, or modification — never in the 50 Hz hot path.
        /// </summary>
        public void RefreshCaches(Vessel? vessel)
        {
            _engines.Clear();
            EnsureElectricChargeId();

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
                    if (modules[j] is ModuleEngines engine)
                    {
                        _engines.Add(engine);
                    }
                }
            }
        }

        public bool TryGetElectricChargeId(out int resourceId)
        {
            EnsureElectricChargeId();
            resourceId = _electricChargeId;
            return _electricChargeResolved;
        }

        public void Sample(
            Vessel vessel,
            uint tickCount,
            bool hasControlAuth,
            bool resumedFromWarp,
            ref TelemetryFrame frame)
        {
            frame = default;
            frame.StructSize = TelemetryFrame.ExpectedSize;
            frame.TickCount = tickCount;
            frame.MainBodyId = -1;

            if (vessel == null)
            {
                frame.AttitudeEci = Quatd.Identity;
                return;
            }

            frame.Ut = TelemetryMath.SafeDouble(Planetarium.GetUniversalTime());
            frame.Met = TelemetryMath.SafeDouble(vessel.missionTime);
            frame.Dt = TelemetryMath.SafeDouble(TimeWarp.fixedDeltaTime);

            Orbit? orbit = vessel.orbit;
            if (orbit != null)
            {
                Vector3d pos = orbit.pos;
                Vector3d vel = orbit.vel;
                frame.PosEci = new Vec3d(
                    TelemetryMath.SafeDouble(pos.x),
                    TelemetryMath.SafeDouble(pos.y),
                    TelemetryMath.SafeDouble(pos.z));
                frame.VelEci = new Vec3d(
                    TelemetryMath.SafeDouble(vel.x),
                    TelemetryMath.SafeDouble(vel.y),
                    TelemetryMath.SafeDouble(vel.z));

                frame.Apoapsis = TelemetryMath.SafeDouble(orbit.ApA);
                frame.Periapsis = TelemetryMath.SafeDouble(orbit.PeA);
                frame.TimeToAp = TelemetryMath.SafeDouble(orbit.timeToAp);
                frame.TimeToPe = TelemetryMath.SafeDouble(orbit.timeToPe);
                frame.Inclination = TelemetryMath.DegreesToRadians(orbit.inclination);
                frame.Eccentricity = TelemetryMath.SafeDouble(orbit.eccentricity);
                frame.SemiMajorAxis = TelemetryMath.SafeDouble(orbit.semiMajorAxis);
                frame.Lan = TelemetryMath.DegreesToRadians(orbit.LAN);
                frame.ArgPe = TelemetryMath.DegreesToRadians(orbit.argumentOfPeriapsis);
                frame.TrueAnomaly = TelemetryMath.SafeDouble(orbit.trueAnomaly); // Already radians in KSP 1.12.5.
            }

            frame.VelSrf = ToEci(vessel.srf_velocity);

            Transform? refT = vessel.ReferenceTransform;
            if (refT != null)
            {
                Vec3d c0 = ToEci(refT.up);
                Vec3d c1 = ToEci(refT.right);
                Vec3d c2 = ToEci(refT.forward);
                frame.AttitudeEci = TelemetryMath.QuatFromBasis(c0, c1, c2);
            }
            else
            {
                frame.AttitudeEci = Quatd.Identity;
            }

            Vector3 w = vessel.angularVelocity;
            frame.AngVelBody = TelemetryMath.ConvertAngularVelocityToFrd(w.x, w.y, w.z);

            frame.AltitudeAsl = TelemetryMath.SafeDouble(vessel.altitude);
            frame.AltitudeRadar = TelemetryMath.SafeDouble(vessel.radarAltitude);
            frame.Latitude = TelemetryMath.DegreesToRadians(vessel.latitude);
            frame.Longitude = TelemetryMath.DegreesToRadians(vessel.longitude);

            // KSP totalMass is metric tonnes -> kg.
            frame.Mass = TelemetryMath.SafeDouble(vessel.totalMass) * 1000.0;

            const double KpaToAtm = 0.009869232667160128; // 1.0 / 101.325
            float atmP = (float)TelemetryMath.ClampFinite(vessel.staticPressurekPa * KpaToAtm, 0.0, float.MaxValue);
            double atmT = TelemetryMath.SafeDouble(vessel.atmosphericTemperature);
            double atmD = TelemetryMath.SafeDouble(vessel.atmDensity);

            double maxThrustKn = 0.0;
            double currentThrustKn = 0.0;
            double sumMdot = 0.0;
            bool flameoutDetected = false;

            for (int i = 0; i < _engines.Count; i++)
            {
                ModuleEngines eng = _engines[i];
                if (eng == null || eng.part == null || eng.vessel != vessel)
                {
                    continue;
                }

                if (!eng.isEnabled || !eng.moduleIsEnabled || eng.manuallyOverridden || !eng.EngineIgnited)
                {
                    continue;
                }

                if (eng.flameout)
                {
                    flameoutDetected = true;
                }
                else
                {
                    double engMaxKn = TelemetryMath.SafeDouble(eng.MaxThrustOutputAtm(true, true, atmP, atmT, atmD));
                    if (engMaxKn > 0.0)
                    {
                        maxThrustKn += engMaxKn;
                    }
                }

                double engThrustKn = TelemetryMath.SafeDouble(eng.finalThrust);
                if (engThrustKn > 0.0)
                {
                    currentThrustKn += engThrustKn;
                    double realIsp = TelemetryMath.SafeDouble(eng.realIsp);
                    if (realIsp > 0.0)
                    {
                        sumMdot += engThrustKn / realIsp;
                    }
                }
            }

            // kN -> N.
            frame.MaxThrust = maxThrustKn * 1000.0;
            frame.CurrentThrust = currentThrustKn * 1000.0;
            frame.Isp = sumMdot > 0.0 ? TelemetryMath.SafeDouble(currentThrustKn / sumMdot) : 0.0;

            // kPa -> Pa.
            frame.DynamicPressure = TelemetryMath.SafeDouble(vessel.dynamicPressurekPa) * 1000.0;
            frame.StaticPressure = TelemetryMath.SafeDouble(vessel.staticPressurekPa) * 1000.0;
            frame.AtmDensity = TelemetryMath.SafeDouble(vessel.atmDensity);
            frame.Mach = TelemetryMath.SafeDouble(vessel.mach);

            CelestialBody? mainBody = vessel.mainBody;
            if (mainBody != null)
            {
                frame.BodyMu = TelemetryMath.SafeDouble(mainBody.gravParameter);
                frame.BodyRadius = TelemetryMath.SafeDouble(mainBody.Radius);
                frame.MainBodyId = mainBody.flightGlobalsIndex;
                frame.BodyRotAngle = TelemetryMath.DegreesToRadians(mainBody.directRotAngle);
            }

            EnsureElectricChargeId();
            if (_electricChargeResolved)
            {
                vessel.GetConnectedResourceTotals(_electricChargeId, out double ec, out double ecMax, true);
                frame.ElectricCharge = TelemetryMath.SafeDouble(ec);
                frame.ElectricChargeMax = TelemetryMath.SafeDouble(ecMax);
            }

            frame.CommnetSignal = vessel.connection != null
                ? TelemetryMath.ClampFinite(vessel.connection.SignalStrength, 0.0, 1.0)
                : 0.0;

            frame.TargetType = MapTargetType(vessel.targetObject);
            frame.CurrentStage = vessel.currentStage;
            frame.Situation = MapSituation(vessel.situation);

            uint flags = 0u;
            uint actionGroups = 0u;
            if (vessel.ActionGroups != null)
            {
                if (vessel.ActionGroups[KSPActionGroup.SAS]) flags |= (uint)TelemetryFlags.SasOn;
                if (vessel.ActionGroups[KSPActionGroup.RCS]) flags |= (uint)TelemetryFlags.RcsOn;
                if (vessel.ActionGroups[KSPActionGroup.Gear]) flags |= (uint)TelemetryFlags.GearOn;
                if (vessel.ActionGroups[KSPActionGroup.Brakes]) flags |= (uint)TelemetryFlags.BrakesOn;
                if (vessel.ActionGroups[KSPActionGroup.Light]) flags |= (uint)TelemetryFlags.LightsOn;

                for (int i = 0; i < CustomActionGroups.Length; i++)
                {
                    if (vessel.ActionGroups[CustomActionGroups[i]])
                    {
                        actionGroups |= 1u << i;
                    }
                }
            }

            if (hasControlAuth) flags |= (uint)TelemetryFlags.HasControlAuth;
            if (resumedFromWarp) flags |= (uint)TelemetryFlags.ResumedFromWarp;
            if (flameoutDetected) flags |= (uint)TelemetryFlags.FlameoutDetected;

            frame.Flags = flags;
            frame.ActionGroups = actionGroups;
            frame.SteeringErrorRad = 0.0;
        }

        private void EnsureElectricChargeId()
        {
            if (_electricChargeResolved)
            {
                return;
            }

            PartResourceLibrary? lib = PartResourceLibrary.Instance;
            if (lib == null)
            {
                return;
            }

            PartResourceDefinition? def = lib.GetDefinition("ElectricCharge");
            if (def != null)
            {
                _electricChargeId = def.id;
                _electricChargeResolved = true;
            }
        }

        private static Vec3d ToEci(Vector3 v)
        {
            Vector3d local = Planetarium.Zup.WorldToLocal(new Vector3d(v.x, v.y, v.z));
            return new Vec3d(
                TelemetryMath.SafeDouble(local.x),
                TelemetryMath.SafeDouble(local.z),
                TelemetryMath.SafeDouble(local.y));
        }

        private static Vec3d ToEci(Vector3d v)
        {
            Vector3d local = Planetarium.Zup.WorldToLocal(v);
            return new Vec3d(
                TelemetryMath.SafeDouble(local.x),
                TelemetryMath.SafeDouble(local.z),
                TelemetryMath.SafeDouble(local.y));
        }

        private static uint MapTargetType(object? target)
        {
            if (target == null)
            {
                return (uint)TargetType.None;
            }

            if (target is Vessel)
            {
                return (uint)TargetType.Vessel;
            }

            if (target is CelestialBody)
            {
                return (uint)TargetType.Body;
            }

            if (target is Part || target is ModuleDockingNode)
            {
                return (uint)TargetType.PartOrDockingPort;
            }

            return (uint)TargetType.None;
        }

        private static uint MapSituation(Vessel.Situations situation)
        {
            switch (situation)
            {
                case Vessel.Situations.PRELAUNCH: return (uint)Situation.Prelaunch;
                case Vessel.Situations.LANDED: return (uint)Situation.Landed;
                case Vessel.Situations.SPLASHED: return (uint)Situation.Splashed;
                case Vessel.Situations.FLYING: return (uint)Situation.Flying;
                case Vessel.Situations.SUB_ORBITAL: return (uint)Situation.SubOrbital;
                case Vessel.Situations.ORBITING: return (uint)Situation.Orbiting;
                case Vessel.Situations.ESCAPING: return (uint)Situation.Escaping;
                case Vessel.Situations.DOCKED: return (uint)Situation.Docked;
                default: return (uint)Situation.Prelaunch;
            }
        }
    }
}
