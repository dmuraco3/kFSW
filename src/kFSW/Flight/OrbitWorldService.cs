using System;
using System.Collections.Generic;
using System.Text;
using kFSW.Core;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;
using UnityEngine;

namespace kFSW.Flight
{
    /// <summary>
    /// Milestone 5 host service implementing celestial bodies, terrain altitude, orbit prediction,
    /// conic patches, maneuver nodes, and timewarp control (imports 400-415).
    /// </summary>
    public sealed class OrbitWorldService
    {
        private const int ScratchCapacity = 4096;
        private const int MaxBodyNameBytes = 256;
        private const int MaxOrbitPatches = 16;
        private const double RadToDeg = 180.0 / Math.PI;

        private readonly ModuleKFSWCore _core;
        private readonly HandleTable _handles;
        private readonly byte[] _scratch = new byte[ScratchCapacity];
        private readonly List<Orbit> _patchScratch = new List<Orbit>(MaxOrbitPatches);
        private bool _loggedConicCareerLock;
        private bool _loggedCareerLock;

        public OrbitWorldService(ModuleKFSWCore core, HandleTable handles)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _handles = handles ?? throw new ArgumentNullException(nameof(handles));
        }

        // -----------------------------------------------------------------
        // 400-403: Bodies & Terrain
        // -----------------------------------------------------------------

        public long HandleBodyCurrent(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            Vessel? vessel = _core.CurrentVessel;
            CelestialBody? body = vessel != null ? vessel.mainBody : null;
            if (body == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            return unchecked((long)_handles.Allocate(HandleKind.Body, body));
        }

        public long HandleBodyFind(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 2)
            {
                return (long)HandleTable.InvalidHandle;
            }

            uint namePtr = args.GetU32(0);
            uint nameLen = args.GetU32(1);
            if (namePtr == 0u || nameLen == 0u || nameLen > MaxBodyNameBytes)
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (memory.Read(namePtr, _scratch, 0, (int)nameLen) != AbiError.Ok)
            {
                return (long)HandleTable.InvalidHandle;
            }

            List<CelestialBody>? bodies = FlightGlobals.Bodies;
            if (bodies == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            string query = Encoding.UTF8.GetString(_scratch, 0, (int)nameLen);
            CelestialBody? ciMatch = null;
            for (int i = 0; i < bodies.Count; i++)
            {
                CelestialBody? candidate = bodies[i];
                if (candidate == null || string.IsNullOrEmpty(candidate.bodyName))
                {
                    continue;
                }

                if (string.Equals(candidate.bodyName, query, StringComparison.Ordinal))
                {
                    return unchecked((long)_handles.Allocate(HandleKind.Body, candidate));
                }

                if (ciMatch == null && string.Equals(candidate.bodyName, query, StringComparison.OrdinalIgnoreCase))
                {
                    ciMatch = candidate;
                }
            }

            if (ciMatch == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            return unchecked((long)_handles.Allocate(HandleKind.Body, ciMatch));
        }

        public long HandleBodyGetInfo(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong bodyHandle = args.GetU64(0);
            uint outInfoPtr = args.GetU32(1);
            if (outInfoPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!_handles.TryGet<CelestialBody>(bodyHandle, HandleKind.Body, out CelestialBody? body) || body == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            List<CelestialBody>? bodies = FlightGlobals.Bodies;
            int bodyId = bodies != null ? bodies.IndexOf(body) : body.flightGlobalsIndex;
            int parentBodyId = -1;
            if (body.referenceBody != null && body.referenceBody != body)
            {
                parentBodyId = bodies != null ? bodies.IndexOf(body.referenceBody) : body.referenceBody.flightGlobalsIndex;
            }

            uint flags = 0u;
            if (body.atmosphere)
            {
                flags |= (uint)BodyInfoFlags.HasAtmosphere;
            }

            if (body.ocean)
            {
                flags |= (uint)BodyInfoFlags.HasOcean;
            }

            if (body.tidallyLocked)
            {
                flags |= (uint)BodyInfoFlags.TidallyLocked;
            }

            double soiRadius = double.IsNaN(body.sphereOfInfluence) ? 0.0 : body.sphereOfInfluence;

            WriteF64(0, TelemetryMath.SafeDouble(body.gravParameter));
            WriteF64(8, TelemetryMath.SafeDouble(body.Radius));
            WriteF64(16, body.atmosphere ? TelemetryMath.SafeDouble(body.atmosphereDepth) : 0.0);
            WriteF64(24, TelemetryMath.SafeDouble(body.rotationPeriod));
            WriteF64(32, soiRadius);
            WriteI32(40, bodyId);
            WriteI32(44, parentBodyId);
            WriteU32(48, flags);
            WriteU32(52, 0u);

            return (long)memory.Write(outInfoPtr, _scratch, 0, (int)BodyInfo.ExpectedSize);
        }

        public long HandleBodyTerrainAltitude(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong bodyHandle = args.GetU64(0);
            double latRad = args.GetF64(1);
            double lonRad = args.GetF64(2);
            uint outAltPtr = args.GetU32(3);

            if (outAltPtr == 0u || !IsFinite(latRad) || !IsFinite(lonRad))
            {
                return (long)AbiError.InvalidArg;
            }

            if (!_handles.TryGet<CelestialBody>(bodyHandle, HandleKind.Body, out CelestialBody? body) || body == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            double altitude = 0.0;
            if (body.pqsController != null)
            {
                double latDeg = latRad * RadToDeg;
                double lonDeg = lonRad * RadToDeg;
                altitude = TelemetryMath.SafeDouble(body.TerrainAltitude(latDeg, lonDeg, !body.ocean));
            }

            WriteF64(0, altitude);
            return (long)memory.Write(outAltPtr, _scratch, 0, 8);
        }

        // -----------------------------------------------------------------
        // 404-406: Orbits & Conic Patches
        // -----------------------------------------------------------------

        public long HandleOrbitPredictPosVel(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong targetHandle = args.GetU64(0);
            double ut = args.GetF64(1);
            uint outPosPtr = args.GetU32(2);
            uint outVelPtr = args.GetU32(3);

            if (outPosPtr == 0u || outVelPtr == 0u || !IsFinite(ut))
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError resolveErr = ResolveTargetOrbit(targetHandle, out Orbit? orbit, out _);
            if (resolveErr != AbiError.Ok)
            {
                return (long)resolveErr;
            }

            if (orbit == null)
            {
                return (long)AbiError.Unsupported;
            }

            // In KSP 1.12.5, getRelativePositionAtUT and getOrbitalVelocityAtUT already return
            // Planetarium RH Z-up (BodyInertial) vectors matching orbit.pos / orbit.vel.
            Vector3d pos = orbit.getRelativePositionAtUT(ut);
            Vector3d vel = orbit.getOrbitalVelocityAtUT(ut);

            WriteVec3d(0, pos);
            AbiError posErr = memory.Write(outPosPtr, _scratch, 0, (int)Vec3d.ExpectedSize);
            if (posErr != AbiError.Ok)
            {
                return (long)posErr;
            }

            WriteVec3d(0, vel);
            return (long)memory.Write(outVelPtr, _scratch, 0, (int)Vec3d.ExpectedSize);
        }

        public long HandleOrbitGetPatchCount(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong targetHandle = args.GetU64(0);
            AbiError err = CollectPatches(targetHandle);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            return _patchScratch.Count;
        }

        public long HandleOrbitGetPatchInfo(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong targetHandle = args.GetU64(0);
            uint patchIdx = args.GetU32(1);
            uint outPatchPtr = args.GetU32(2);
            if (outPatchPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError err = CollectPatches(targetHandle);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            if (patchIdx >= (uint)_patchScratch.Count)
            {
                return (long)AbiError.InvalidArg;
            }

            Orbit patch = _patchScratch[(int)patchIdx];
            List<CelestialBody>? bodies = FlightGlobals.Bodies;
            int bodyId = -1;
            if (patch.referenceBody != null)
            {
                bodyId = bodies != null ? bodies.IndexOf(patch.referenceBody) : patch.referenceBody.flightGlobalsIndex;
            }

            WriteF64(0, TelemetryMath.SafeDouble(patch.ApA));
            WriteF64(8, TelemetryMath.SafeDouble(patch.PeA));
            WriteF64(16, TelemetryMath.SafeDouble(patch.semiMajorAxis));
            WriteF64(24, TelemetryMath.SafeDouble(patch.eccentricity));
            WriteF64(32, TelemetryMath.DegreesToRadians(patch.inclination));
            WriteF64(40, TelemetryMath.DegreesToRadians(patch.LAN));
            WriteF64(48, TelemetryMath.DegreesToRadians(patch.argumentOfPeriapsis));
            WriteF64(56, TelemetryMath.SafeDouble(patch.StartUT));
            WriteF64(64, TelemetryMath.SafeDouble(patch.EndUT));
            WriteI32(72, bodyId);
            WriteU32(76, (uint)MapPatchTransition(patch.patchEndTransition));
            WriteU64(80, 0UL);

            return (long)memory.Write(outPatchPtr, _scratch, 0, (int)OrbitPatchInfo.ExpectedSize);
        }

        // -----------------------------------------------------------------
        // 407-411: Maneuver Nodes
        // -----------------------------------------------------------------

        public long HandleNodeCreate(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 4)
            {
                return (long)HandleTable.InvalidHandle;
            }

            double ut = args.GetF64(0);
            double radial = args.GetF64(1);
            double normal = args.GetF64(2);
            double prograde = args.GetF64(3);

            if (!IsFinite(ut) || !IsFinite(radial) || !IsFinite(normal) || !IsFinite(prograde))
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (!HasFlightPlanning(out _, out PatchedConicSolver? solver) || solver == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            ManeuverNode? node = solver.AddManeuverNode(ut);
            if (node == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            try
            {
                Vector3d deltaV = new Vector3d(radial, normal, prograde);
                node.DeltaV = deltaV;
                node.OnGizmoUpdated(deltaV, ut);
                solver.UpdateFlightPlan();

                if (solver.maneuverNodes == null || !solver.maneuverNodes.Contains(node))
                {
                    node.RemoveSelf();
                    return (long)HandleTable.InvalidHandle;
                }

                ulong handle = _handles.Allocate(HandleKind.ManeuverNode, node);
                if (handle == HandleTable.InvalidHandle)
                {
                    node.RemoveSelf();
                    solver.UpdateFlightPlan();
                    return (long)HandleTable.InvalidHandle;
                }

                return unchecked((long)handle);
            }
            catch
            {
                try
                {
                    node.RemoveSelf();
                }
                catch
                {
                    // Best-effort cleanup of orphaned maneuver node.
                }

                throw;
            }
        }

        public long HandleNodeUpdate(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong nodeHandle = args.GetU64(0);
            double ut = args.GetF64(1);
            double radial = args.GetF64(2);
            double normal = args.GetF64(3);
            double prograde = args.GetF64(4);

            if (!IsFinite(ut) || !IsFinite(radial) || !IsFinite(normal) || !IsFinite(prograde))
            {
                return (long)AbiError.InvalidArg;
            }

            if (!HasFlightPlanning(out _, out PatchedConicSolver? solver) || solver == null)
            {
                return (long)AbiError.Unsupported;
            }

            if (!TryGetOwnedNode(nodeHandle, solver, out ManeuverNode? node) || node == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            Vector3d deltaV = new Vector3d(radial, normal, prograde);
            node.UT = ut;
            node.DeltaV = deltaV;
            node.OnGizmoUpdated(deltaV, ut);
            solver.UpdateFlightPlan();
            return (long)AbiError.Ok;
        }

        public long HandleNodeRemove(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong nodeHandle = args.GetU64(0);
            if (!HasFlightPlanning(out _, out PatchedConicSolver? solver) || solver == null)
            {
                return (long)AbiError.Unsupported;
            }

            if (!TryGetOwnedNode(nodeHandle, solver, out ManeuverNode? node) || node == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            try
            {
                node.RemoveSelf();
                solver.UpdateFlightPlan();
            }
            finally
            {
                _handles.Release(nodeHandle);
            }

            return (long)AbiError.Ok;
        }

        public long HandleNodeGetNext(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (!HasFlightPlanning(out _, out PatchedConicSolver? solver) || solver == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            List<ManeuverNode>? nodes = solver.maneuverNodes;
            if (nodes == null || nodes.Count == 0)
            {
                return (long)HandleTable.InvalidHandle;
            }

            ManeuverNode? earliest = null;
            double earliestUt = double.PositiveInfinity;
            for (int i = 0; i < nodes.Count; i++)
            {
                ManeuverNode? candidate = nodes[i];
                if (candidate != null && candidate.UT < earliestUt)
                {
                    earliest = candidate;
                    earliestUt = candidate.UT;
                }
            }

            if (earliest == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            return unchecked((long)_handles.Allocate(HandleKind.ManeuverNode, earliest));
        }

        public long HandleNodeGetBurnVector(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong nodeHandle = args.GetU64(0);
            uint outVecPtr = args.GetU32(1);
            uint outUtPtr = args.GetU32(2);
            if (outVecPtr == 0u || outUtPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!HasFlightPlanning(out Vessel? vessel, out PatchedConicSolver? solver) || vessel == null || solver == null)
            {
                return (long)AbiError.Unsupported;
            }

            if (!TryGetOwnedNode(nodeHandle, solver, out ManeuverNode? node) || node == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            Orbit? referenceOrbit = node.patch ?? vessel.orbit;
            if (referenceOrbit == null)
            {
                return (long)AbiError.Unsupported;
            }

            // Verified via KSP 1.12.5 ManeuverNode.GetBurnVector(Orbit) IL: it computes
            // (nextPatch.getOrbitalVelocityAtUT(UT) - patch.getOrbitalVelocityAtUT(UT)).xzy,
            // returning Unity Y-up world space, so ConvertUnityWorldToEci (.xzy) restores ECI Z-up.
            Vector3d worldBurn = node.GetBurnVector(referenceOrbit);
            Vec3d eciBurn = TelemetryMath.ConvertUnityWorldToEci(worldBurn.x, worldBurn.y, worldBurn.z);

            WriteF64(0, eciBurn.X);
            WriteF64(8, eciBurn.Y);
            WriteF64(16, eciBurn.Z);
            AbiError vecErr = memory.Write(outVecPtr, _scratch, 0, (int)Vec3d.ExpectedSize);
            if (vecErr != AbiError.Ok)
            {
                return (long)vecErr;
            }

            WriteF64(0, TelemetryMath.SafeDouble(node.UT));
            return (long)memory.Write(outUtPtr, _scratch, 0, 8);
        }

        // -----------------------------------------------------------------
        // 412-415: Timewarp
        // -----------------------------------------------------------------

        public long HandleWarpSetRate(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            uint rateIndex = args.GetU32(0);
            uint physicsWarp = args.GetU32(1);

            TimeWarp? warp = TimeWarp.fetch;
            if (warp == null)
            {
                return (long)AbiError.Unsupported;
            }

            TimeWarp.Modes desiredMode = physicsWarp != 0u ? TimeWarp.Modes.LOW : TimeWarp.Modes.HIGH;
            float[]? rates = desiredMode == TimeWarp.Modes.LOW ? warp.physicsWarpRates : warp.warpRates;
            if (rates == null || rateIndex >= (uint)rates.Length)
            {
                return (long)AbiError.InvalidArg;
            }

            if (desiredMode == TimeWarp.Modes.HIGH && rateIndex > 0u)
            {
                if (!CanGlobalRailsWarp(_core.CurrentVessel))
                {
                    return (long)AbiError.Unsupported;
                }
            }

            if (warp.Mode != desiredMode)
            {
                if (warp.current_rate_index != 0 || TimeWarp.CurrentRateIndex != 0)
                {
                    TimeWarp.SetRate(0, true, false);
                }

                warp.Mode = desiredMode;
                GameEvents.onTimeWarpRateChanged?.Fire();
            }

            TimeWarp.SetRate((int)rateIndex, false, true);
            return (long)AbiError.Ok;
        }

        public long HandleWarpTo(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            double targetUt = args.GetF64(0);
            if (!IsFinite(targetUt) || targetUt <= Planetarium.GetUniversalTime())
            {
                return (long)AbiError.InvalidArg;
            }

            TimeWarp? warp = TimeWarp.fetch;
            if (warp == null || warp.warpRates == null || !CanGlobalRailsWarp(_core.CurrentVessel))
            {
                return (long)AbiError.Unsupported;
            }

            warp.WarpTo(targetUt);
            return (long)AbiError.Ok;
        }

        public long HandleWarpCancel(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            TimeWarp? warp = TimeWarp.fetch;
            if (warp == null)
            {
                return (long)AbiError.Unsupported;
            }

            warp.CancelAutoWarp();
            TimeWarp.SetRate(0, true, false);
            return (long)AbiError.Ok;
        }

        public long HandleWarpGetStatus(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            uint outRatePtr = args.GetU32(0);
            uint outIsPhysicsPtr = args.GetU32(1);
            if (outRatePtr == 0u || outIsPhysicsPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            TimeWarp? warp = TimeWarp.fetch;
            if (warp == null)
            {
                return (long)AbiError.Unsupported;
            }

            double currentRate = TelemetryMath.SafeDouble(TimeWarp.CurrentRate);
            uint isPhysics = TimeWarp.WarpMode == TimeWarp.Modes.LOW ? 1u : 0u;

            WriteF64(0, currentRate);
            AbiError rateErr = memory.Write(outRatePtr, _scratch, 0, 8);
            if (rateErr != AbiError.Ok)
            {
                return (long)rateErr;
            }

            WriteU32(0, isPhysics);
            return (long)memory.Write(outIsPhysicsPtr, _scratch, 0, 4);
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        private static bool CanGlobalRailsWarp(Vessel? vessel)
        {
            if (!CanRailsWarp(vessel))
            {
                return false;
            }

            Vessel? active = FlightGlobals.ActiveVessel;
            if (active != null && active != vessel && !CanRailsWarp(active))
            {
                return false;
            }

            return true;
        }

        private static bool CanRailsWarp(Vessel? vessel)
        {
            if (vessel == null)
            {
                return false;
            }

            CelestialBody? body = vessel.mainBody;
            if (!vessel.LandedOrSplashed &&
                (vessel.situation == Vessel.Situations.FLYING ||
                 (body != null && body.atmosphere && vessel.altitude < body.atmosphereDepth)))
            {
                return false;
            }

            if (vessel.ctrlState != null && vessel.ctrlState.mainThrottle > 1e-4f)
            {
                return false;
            }

            if (vessel == FlightGlobals.ActiveVessel &&
                FlightInputHandler.state != null &&
                FlightInputHandler.state.mainThrottle > 1e-4f)
            {
                return false;
            }

            List<Part>? parts = vessel.parts;
            if (parts != null)
            {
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
                        if (modules[j] is ModuleEngines eng &&
                            (eng.finalThrust > 0.001f ||
                             (eng.EngineIgnited && !eng.flameout && eng.currentThrottle > 1e-4f)))
                        {
                            return false;
                        }
                    }
                }
            }

            return true;
        }

        private AbiError ResolveTargetOrbit(ulong targetHandle, out Orbit? orbit, out Vessel? vessel)
        {
            orbit = null;
            vessel = null;

            if (targetHandle == HandleTable.InvalidHandle)
            {
                Vessel? active = _core.CurrentVessel;
                if (active == null)
                {
                    return AbiError.Unsupported;
                }

                vessel = active;
                orbit = active.orbit;
                return AbiError.Ok;
            }

            if (!_handles.TryGetKind(targetHandle, out HandleKind kind))
            {
                return AbiError.InvalidHandle;
            }

            if (kind == HandleKind.Vessel)
            {
                if (!_handles.TryGet<Vessel>(targetHandle, HandleKind.Vessel, out Vessel? targetVessel) || targetVessel == null)
                {
                    return AbiError.InvalidHandle;
                }

                vessel = targetVessel;
                orbit = targetVessel.orbit;
                return AbiError.Ok;
            }

            if (kind == HandleKind.Body)
            {
                if (!_handles.TryGet<CelestialBody>(targetHandle, HandleKind.Body, out CelestialBody? targetBody) || targetBody == null)
                {
                    return AbiError.InvalidHandle;
                }

                orbit = targetBody.orbit;
                return AbiError.Ok;
            }

            return AbiError.InvalidHandle;
        }

        private AbiError CollectPatches(ulong targetHandle)
        {
            _patchScratch.Clear();

            AbiError resolveErr = ResolveTargetOrbit(targetHandle, out Orbit? rootOrbit, out Vessel? vessel);
            if (resolveErr != AbiError.Ok)
            {
                return resolveErr;
            }

            if (vessel != null)
            {
                if (!HasConicPatches(vessel, out PatchedConicSolver? solver) || solver == null)
                {
                    return AbiError.Unsupported;
                }

                if (rootOrbit == null)
                {
                    return AbiError.Unsupported;
                }

                if (solver.maneuverNodes != null &&
                    solver.maneuverNodes.Count > 0 &&
                    solver.flightPlan != null &&
                    solver.flightPlan.Count > 0)
                {
                    if (rootOrbit.referenceBody != null && !ReferenceEquals(solver.flightPlan[0], rootOrbit))
                    {
                        _patchScratch.Add(rootOrbit);
                    }

                    for (int i = 0; i < solver.flightPlan.Count && _patchScratch.Count < MaxOrbitPatches; i++)
                    {
                        Orbit? patch = solver.flightPlan[i];
                        if (patch != null && patch.referenceBody != null && !ContainsOrbit(_patchScratch, patch))
                        {
                            _patchScratch.Add(patch);
                        }
                    }

                    if (_patchScratch.Count > 0)
                    {
                        return AbiError.Ok;
                    }
                }
            }
            else if (rootOrbit == null)
            {
                return AbiError.Unsupported;
            }

            _patchScratch.Add(rootOrbit);
            Orbit? next = rootOrbit.nextPatch;
            while (next != null && next.activePatch && _patchScratch.Count < MaxOrbitPatches)
            {
                if (ContainsOrbit(_patchScratch, next))
                {
                    break;
                }

                _patchScratch.Add(next);
                next = next.nextPatch;
            }

            return AbiError.Ok;
        }

        private static bool ContainsOrbit(List<Orbit> list, Orbit target)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], target))
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasConicPatches(Vessel? vessel, out PatchedConicSolver? solver)
        {
            if (vessel == null)
            {
                solver = null;
                return false;
            }

            solver = vessel.patchedConicSolver;
            if (solver == null)
            {
                return false;
            }

            return IsCareerConicPatchesUnlocked();
        }

        private bool IsCareerConicPatchesUnlocked()
        {
            if (HighLogic.CurrentGame != null &&
                HighLogic.CurrentGame.Mode == Game.Modes.CAREER &&
                GameVariables.Instance != null &&
                ScenarioUpgradeableFacilities.Instance != null)
            {
                float tsLevel = ScenarioUpgradeableFacilities.GetFacilityLevel(SpaceCenterFacility.TrackingStation);
                bool unlocked = GameVariables.Instance.GetOrbitDisplayMode(tsLevel) == GameVariables.OrbitDisplayMode.PatchedConics;
                if (!unlocked)
                {
                    if (!_loggedConicCareerLock)
                    {
                        _loggedConicCareerLock = true;
                        string msg = $"Patched conics locked in Career mode (TrackingStation={tsLevel:F2}; requires Level 2).";
                        _core.LogBuffer.Add(LogLevel.Warn, msg, _core.CurrentMet);
                        Debug.Log("[kFSW] OrbitWorldService: " + msg);
                    }

                    return false;
                }

                _loggedConicCareerLock = false;
            }

            return true;
        }

        private bool HasFlightPlanning(out Vessel? vessel, out PatchedConicSolver? solver)
        {
            vessel = _core.CurrentVessel;
            if (vessel == null)
            {
                solver = null;
                return false;
            }

            solver = vessel.patchedConicSolver;
            if (solver == null)
            {
                return false;
            }

            return IsCareerFlightPlanningUnlocked();
        }

        private bool IsCareerFlightPlanningUnlocked()
        {
            if (HighLogic.CurrentGame != null &&
                HighLogic.CurrentGame.Mode == Game.Modes.CAREER &&
                GameVariables.Instance != null &&
                ScenarioUpgradeableFacilities.Instance != null)
            {
                float tsLevel = ScenarioUpgradeableFacilities.GetFacilityLevel(SpaceCenterFacility.TrackingStation);
                float mcLevel = ScenarioUpgradeableFacilities.GetFacilityLevel(SpaceCenterFacility.MissionControl);
                bool unlocked = GameVariables.Instance.UnlockedFlightPlanning(mcLevel) &&
                                GameVariables.Instance.GetOrbitDisplayMode(tsLevel) == GameVariables.OrbitDisplayMode.PatchedConics;
                if (!unlocked)
                {
                    if (!_loggedCareerLock)
                    {
                        _loggedCareerLock = true;
                        string msg = $"Flight planning locked in Career mode (TrackingStation={tsLevel:F2}, MissionControl={mcLevel:F2}; requires Level 2 for both).";
                        _core.LogBuffer.Add(LogLevel.Warn, msg, _core.CurrentMet);
                        Debug.Log("[kFSW] OrbitWorldService: " + msg);
                    }

                    return false;
                }

                _loggedCareerLock = false;
            }

            return true;
        }

        private bool TryGetOwnedNode(ulong nodeHandle, PatchedConicSolver solver, out ManeuverNode? node)
        {
            if (!_handles.TryGet<ManeuverNode>(nodeHandle, HandleKind.ManeuverNode, out node) || node == null)
            {
                node = null;
                return false;
            }

            if (solver.maneuverNodes == null || !solver.maneuverNodes.Contains(node))
            {
                node = null;
                return false;
            }

            return true;
        }

        private static OrbitEndTransition MapPatchTransition(Orbit.PatchTransitionType transition)
        {
            switch (transition)
            {
                case Orbit.PatchTransitionType.ENCOUNTER:
                    return OrbitEndTransition.Encounter;
                case Orbit.PatchTransitionType.ESCAPE:
                    return OrbitEndTransition.Escape;
                case Orbit.PatchTransitionType.IMPACT:
                    return OrbitEndTransition.Impact;
                case Orbit.PatchTransitionType.MANEUVER:
                    return OrbitEndTransition.Maneuver;
                case Orbit.PatchTransitionType.FINAL:
                case Orbit.PatchTransitionType.INITIAL:
                default:
                    return OrbitEndTransition.Final;
            }
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private void WriteI32(int offset, int value)
        {
            WriteU32(offset, unchecked((uint)value));
        }

        private void WriteU32(int offset, uint value)
        {
            _scratch[offset] = (byte)value;
            _scratch[offset + 1] = (byte)(value >> 8);
            _scratch[offset + 2] = (byte)(value >> 16);
            _scratch[offset + 3] = (byte)(value >> 24);
        }

        private void WriteU64(int offset, ulong value)
        {
            _scratch[offset] = (byte)value;
            _scratch[offset + 1] = (byte)(value >> 8);
            _scratch[offset + 2] = (byte)(value >> 16);
            _scratch[offset + 3] = (byte)(value >> 24);
            _scratch[offset + 4] = (byte)(value >> 32);
            _scratch[offset + 5] = (byte)(value >> 40);
            _scratch[offset + 6] = (byte)(value >> 48);
            _scratch[offset + 7] = (byte)(value >> 56);
        }

        private void WriteF64(int offset, double value)
        {
            ulong bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(value));
            WriteU64(offset, bits);
        }

        private void WriteVec3d(int offset, Vector3d vec)
        {
            WriteF64(offset, TelemetryMath.SafeDouble(vec.x));
            WriteF64(offset + 8, TelemetryMath.SafeDouble(vec.y));
            WriteF64(offset + 16, TelemetryMath.SafeDouble(vec.z));
        }
    }
}
