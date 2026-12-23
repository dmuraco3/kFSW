using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using kFSW.Core;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;
using UnityEngine;

namespace kFSW.Flight
{
    /// <summary>
    /// Host services for M5 Targets, Nearby Vessels, Docking Ports, and 3D <c>VECDRAW</c>
    /// (<c>docs/KWASM_ABI.md</c> §5.5–5.6, imports 500–504 and 600–602).
    /// </summary>
    public sealed class TargetAndVisualService
    {
        private const int ScratchCapacity = 4096;
        private const int HandlesPerChunk = ScratchCapacity / sizeof(ulong);
        private const int MaxVecDraws = 128;
        private const int MaxVecDrawLabelChars = 64;

        private const uint FrameBodyInertialVessel = 0u;
        private const uint FrameBodyInertialBody = 1u;
        private const uint FrameTopocentricEnu = 2u;

        private const uint DockStateReady = 0u;
        private const uint DockStateDocked = 1u;
        private const uint DockStatePreAttached = 2u;
        private const uint DockStateAcquire = 3u;
        private const uint DockStateDisengage = 4u;
        private const uint DockStateDisabled = 5u;

        private sealed class VecDrawEntry
        {
            public uint Id;
            public uint Frame;
            public Vec3d Start;
            public Vec3d Vec;
            public uint Rgba;
            public float Width;
            public bool Visible;
            public string Label = string.Empty;
            public GameObject? Root;
            public LineRenderer? Shaft;
            public LineRenderer? Head;
            public Material? Material;
            public bool Disposed;
        }

        private readonly ModuleKFSWCore _core;
        private readonly HandleTable _handles;
        private readonly byte[] _scratch = new byte[ScratchCapacity];
        private readonly List<VecDrawEntry> _vecDraws = new List<VecDrawEntry>(16);
        private readonly List<Vessel> _vesselMatchesScratch = new List<Vessel>(32);
        private readonly List<ulong> _allocatedHandlesScratch = new List<ulong>(32);
        private uint _nextVecDrawId = 1u;

        public TargetAndVisualService(ModuleKFSWCore core, HandleTable handles)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _handles = handles ?? throw new ArgumentNullException(nameof(handles));
        }

        /// <summary>
        /// Updates all active VecDraw LineRenderers smoothly in world space. Call from <c>ModuleKFSWCore.LateUpdate()</c>.
        /// </summary>
        public void LateUpdate()
        {
            if (_vecDraws.Count == 0)
            {
                return;
            }

            Vessel? vessel = _core.CurrentVessel;
            CelestialBody? body = vessel != null ? vessel.mainBody : null;
            bool canDraw = CanDraw(vessel, body);

            for (int i = 0; i < _vecDraws.Count; i++)
            {
                VecDrawEntry entry = _vecDraws[i];
                if (entry.Disposed)
                {
                    continue;
                }

                if (!canDraw || !entry.Visible)
                {
                    SetEntryRenderersEnabled(entry, false);
                    continue;
                }

                UpdateEntryVisual(entry, vessel!, body!);
            }
        }

        /// <summary>
        /// Callback registered with <see cref="HandleTable.SetReleaseCallback"/> to destroy VecDraw GameObjects when released/cleared.
        /// </summary>
        public void OnHandleReleased(HandleKind kind, object target)
        {
            if (kind != HandleKind.VecDraw || !(target is VecDrawEntry entry))
            {
                return;
            }

            DestroyEntryUnityObjects(entry);
            _vecDraws.Remove(entry);
        }

        /// <summary>
        /// Destroys all live VecDraw GameObjects and clears internal tracking list.
        /// </summary>
        public void DisposeAllVecDraws()
        {
            for (int i = _vecDraws.Count - 1; i >= 0; i--)
            {
                DestroyEntryUnityObjects(_vecDraws[i]);
            }

            _vecDraws.Clear();
        }

        public long HandleTargetCurrent(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return (long)HandleTable.InvalidHandle;
            }

            FlightGlobals? fg = FlightGlobals.fetch;
            if (fg == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            ITargetable? target = fg.VesselTarget;
            if (target == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (target is CelestialBody body && body != null)
            {
                return unchecked((long)_handles.Allocate(HandleKind.Body, body));
            }

            if (target is Vessel targetVessel && targetVessel != null)
            {
                return unchecked((long)_handles.Allocate(HandleKind.Vessel, targetVessel));
            }

            if (target is ModuleDockingNode dock && dock != null && dock.part != null)
            {
                return unchecked((long)_handles.Allocate(HandleKind.Part, dock.part));
            }

            if (target is Part targetPart && targetPart != null)
            {
                return unchecked((long)_handles.Allocate(HandleKind.Part, targetPart));
            }

            return (long)HandleTable.InvalidHandle;
        }

        public long HandleTargetSet(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return (long)AbiError.Unsupported;
            }

            FlightGlobals? fg = FlightGlobals.fetch;
            if (fg == null)
            {
                return (long)AbiError.Unsupported;
            }

            ulong handle = args.GetU64(0);
            if (!_handles.TryGetRaw(handle, out HandleKind kind, out object? obj) || obj == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            switch (kind)
            {
                case HandleKind.Body:
                {
                    if (!(obj is CelestialBody body) || body == null)
                    {
                        return (long)AbiError.InvalidHandle;
                    }

                    fg.SetVesselTarget(body, false);
                    return (long)AbiError.Ok;
                }

                case HandleKind.Vessel:
                {
                    if (!(obj is Vessel targetVessel) || targetVessel == null)
                    {
                        return (long)AbiError.InvalidHandle;
                    }

                    if (targetVessel == vessel)
                    {
                        return (long)AbiError.InvalidArg;
                    }

                    fg.SetVesselTarget(targetVessel, false);
                    return (long)AbiError.Ok;
                }

                case HandleKind.Part:
                {
                    if (!(obj is Part part) || part == null)
                    {
                        return (long)AbiError.InvalidHandle;
                    }

                    if (part.vessel == vessel)
                    {
                        return (long)AbiError.InvalidArg;
                    }

                    ModuleDockingNode? dock = part.FindModuleImplementing<ModuleDockingNode>();
                    if (dock == null)
                    {
                        return (long)AbiError.InvalidArg;
                    }

                    fg.SetVesselTarget(dock, false);
                    return (long)AbiError.Ok;
                }

                default:
                    return (long)AbiError.InvalidHandle;
            }
        }

        public long HandleTargetClear(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel != FlightGlobals.ActiveVessel)
            {
                return (long)AbiError.Unsupported;
            }

            FlightGlobals? fg = FlightGlobals.fetch;
            if (fg != null)
            {
                fg.SetVesselTarget(null, false);
            }

            return (long)AbiError.Ok;
        }

        public long HandleVesselList(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            double maxRangeM = args.GetF64(0);
            uint outHandlesPtr = args.GetU32(1);
            uint capCount = args.GetU32(2);

            if (double.IsNaN(maxRangeM) || maxRangeM < 0.0)
            {
                return (long)AbiError.InvalidArg;
            }

            if (capCount > 0u && outHandlesPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if ((ulong)outHandlesPtr + ((ulong)capCount * 8UL) > (ulong)uint.MaxValue + 1UL)
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? self = _core.CurrentVessel;
            if (self == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            _vesselMatchesScratch.Clear();
            List<Vessel>? loaded = FlightGlobals.VesselsLoaded;
            if (loaded != null)
            {
                bool includeAll = double.IsPositiveInfinity(maxRangeM);
                Vector3 selfCom = self.CoM;

                for (int i = 0; i < loaded.Count; i++)
                {
                    Vessel v = loaded[i];
                    if (v == null || !v.loaded || v == self)
                    {
                        continue;
                    }

                    if (!includeAll)
                    {
                        double dist = (v.CoM - selfCom).magnitude;
                        if (!IsFinite(dist) || dist > maxRangeM)
                        {
                            continue;
                        }
                    }

                    _vesselMatchesScratch.Add(v);
                }
            }

            int count = _vesselMatchesScratch.Count;
            if (capCount == 0u)
            {
                return count;
            }

            if (capCount < (uint)count)
            {
                return (long)AbiError.BufferTooSmall;
            }

            if (count == 0)
            {
                return 0L;
            }

            _allocatedHandlesScratch.Clear();
            for (int i = 0; i < count; i++)
            {
                ulong handle = _handles.Allocate(HandleKind.Vessel, _vesselMatchesScratch[i]);
                if (handle == HandleTable.InvalidHandle)
                {
                    ReleaseAllocatedScratchHandles();
                    return (long)AbiError.Internal;
                }

                _allocatedHandlesScratch.Add(handle);
            }

            int written = 0;
            while (written < count)
            {
                int chunkCount = count - written;
                if (chunkCount > HandlesPerChunk)
                {
                    chunkCount = HandlesPerChunk;
                }

                for (int i = 0; i < chunkCount; i++)
                {
                    WriteU64(_scratch, i * sizeof(ulong), _allocatedHandlesScratch[written + i]);
                }

                uint chunkPtr = outHandlesPtr + (uint)(written * sizeof(ulong));
                AbiError writeErr = memory.Write(chunkPtr, _scratch, 0, chunkCount * sizeof(ulong));
                if (writeErr != AbiError.Ok)
                {
                    ReleaseAllocatedScratchHandles();
                    return (long)writeErr;
                }

                written += chunkCount;
            }

            _allocatedHandlesScratch.Clear();
            return count;
        }

        public long HandleDockingPortGetFacing(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong partHandle = args.GetU64(0);
            uint outPosEciPtr = args.GetU32(1);
            uint outDirEciPtr = args.GetU32(2);
            uint outStatePtr = args.GetU32(3);

            if (outPosEciPtr == 0u || outDirEciPtr == 0u || outStatePtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!_handles.TryGet<Part>(partHandle, HandleKind.Part, out Part? part) ||
                part == null ||
                part.gameObject == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            ModuleDockingNode? dock = part.FindModuleImplementing<ModuleDockingNode>();
            if (dock == null)
            {
                return (long)AbiError.Unsupported;
            }

            Vessel? bodySourceVessel = part.vessel != null ? part.vessel : _core.CurrentVessel;
            CelestialBody? body = bodySourceVessel != null ? bodySourceVessel.mainBody : null;
            if (body == null)
            {
                return (long)AbiError.Unsupported;
            }

            Transform? t = dock.nodeTransform != null ? dock.nodeTransform : part.transform;
            if (t == null)
            {
                return (long)AbiError.Unsupported;
            }

            Vector3d posW = (Vector3d)t.position - body.position;
            Vec3d posEci = TelemetryMath.ConvertUnityWorldToEci(posW.x, posW.y, posW.z);

            Vector3 fwd = t.forward;
            Vec3d rawDirEci = TelemetryMath.ConvertUnityWorldToEci(fwd.x, fwd.y, fwd.z);
            Vec3d dirEci = NormalizeVec3d(rawDirEci, new Vec3d(1.0, 0.0, 0.0));
            uint stateCode = MapDockingState(dock.state);

            WriteVec3d(_scratch, 0, posEci);
            AbiError posErr = memory.Write(outPosEciPtr, _scratch, 0, (int)Vec3d.ExpectedSize);
            if (posErr != AbiError.Ok)
            {
                return (long)posErr;
            }

            WriteVec3d(_scratch, 0, dirEci);
            AbiError dirErr = memory.Write(outDirEciPtr, _scratch, 0, (int)Vec3d.ExpectedSize);
            if (dirErr != AbiError.Ok)
            {
                return (long)dirErr;
            }

            WriteU32(_scratch, 0, stateCode);
            AbiError stateErr = memory.Write(outStatePtr, _scratch, 0, sizeof(uint));
            return (long)stateErr;
        }

        public long HandleVecdrawCreate(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 7)
            {
                return (long)HandleTable.InvalidHandle;
            }

            uint frame = args.GetU32(0);
            uint startPtr = args.GetU32(1);
            uint vecPtr = args.GetU32(2);
            uint rgba = args.GetU32(3);
            float width = args.GetF32(4);
            uint labelPtr = args.GetU32(5);
            uint labelLen = args.GetU32(6);

            if (frame > FrameTopocentricEnu ||
                startPtr == 0u ||
                vecPtr == 0u ||
                !IsFinite(width) ||
                width <= 0f ||
                labelLen > ScratchCapacity ||
                (labelLen > 0u && labelPtr == 0u) ||
                _vecDraws.Count >= MaxVecDraws)
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (ReadVec3d(memory, startPtr, out Vec3d start) != AbiError.Ok ||
                !IsFiniteVec3d(start))
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (ReadVec3d(memory, vecPtr, out Vec3d vec) != AbiError.Ok ||
                !IsFiniteVec3d(vec))
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (ReadUtf8(memory, labelPtr, labelLen, out string rawLabel) != AbiError.Ok)
            {
                return (long)HandleTable.InvalidHandle;
            }

            string label = KFSWHostDispatcher.SanitizeSingleLine(rawLabel, MaxVecDrawLabelChars);

            VecDrawEntry entry = new VecDrawEntry
            {
                Id = _nextVecDrawId++,
                Frame = frame,
                Start = start,
                Vec = vec,
                Rgba = rgba,
                Width = width,
                Visible = true,
                Label = label,
            };

            ulong handle = _handles.Allocate(HandleKind.VecDraw, entry);
            if (handle == HandleTable.InvalidHandle)
            {
                return (long)HandleTable.InvalidHandle;
            }

            if (!InitializeEntryUnityObjects(entry))
            {
                _handles.Release(handle);
                return (long)HandleTable.InvalidHandle;
            }

            _vecDraws.Add(entry);

            Vessel? vessel = _core.CurrentVessel;
            CelestialBody? body = vessel != null ? vessel.mainBody : null;
            if (CanDraw(vessel, body))
            {
                UpdateEntryVisual(entry, vessel!, body!);
            }
            else
            {
                SetEntryRenderersEnabled(entry, false);
            }

            return unchecked((long)handle);
        }

        public long HandleVecdrawUpdate(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 6)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong handle = args.GetU64(0);
            uint frame = args.GetU32(1);
            uint startPtr = args.GetU32(2);
            uint vecPtr = args.GetU32(3);
            uint rgba = args.GetU32(4);
            uint visible = args.GetU32(5);

            if (!_handles.TryGet<VecDrawEntry>(handle, HandleKind.VecDraw, out VecDrawEntry? entry) ||
                entry == null ||
                entry.Disposed)
            {
                return (long)AbiError.InvalidHandle;
            }

            if (frame > FrameTopocentricEnu || startPtr == 0u || vecPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError startErr = ReadVec3d(memory, startPtr, out Vec3d start);
            if (startErr != AbiError.Ok)
            {
                return (long)startErr;
            }

            if (!IsFiniteVec3d(start))
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError vecErr = ReadVec3d(memory, vecPtr, out Vec3d vec);
            if (vecErr != AbiError.Ok)
            {
                return (long)vecErr;
            }

            if (!IsFiniteVec3d(vec))
            {
                return (long)AbiError.InvalidArg;
            }

            entry.Frame = frame;
            entry.Start = start;
            entry.Vec = vec;
            entry.Rgba = rgba;
            entry.Visible = visible != 0u;

            Vessel? vessel = _core.CurrentVessel;
            CelestialBody? body = vessel != null ? vessel.mainBody : null;
            if (!entry.Visible || !CanDraw(vessel, body))
            {
                SetEntryRenderersEnabled(entry, false);
            }
            else
            {
                UpdateEntryVisual(entry, vessel!, body!);
            }

            return (long)AbiError.Ok;
        }

        public long HandleVecdrawDestroy(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong handle = args.GetU64(0);
            if (!_handles.TryGetKind(handle, out HandleKind kind) || kind != HandleKind.VecDraw)
            {
                return (long)AbiError.InvalidHandle;
            }

            if (!_handles.Release(handle))
            {
                return (long)AbiError.InvalidHandle;
            }

            return (long)AbiError.Ok;
        }

        private bool CanDraw(Vessel? vessel, CelestialBody? body)
        {
            return HighLogic.LoadedSceneIsFlight
                && _core.CoreEnabled
                && _core.State == VmState.Running
                && vessel != null
                && vessel.loaded
                && body != null;
        }

        private bool InitializeEntryUnityObjects(VecDrawEntry entry)
        {
            try
            {
                string idText = entry.Id.ToString(CultureInfo.InvariantCulture);
                string rootName = string.IsNullOrEmpty(entry.Label)
                    ? "kFSW_VecDraw_" + idText
                    : "kFSW_VecDraw_" + idText + "_" + entry.Label;

                GameObject root = new GameObject(rootName);
                root.layer = 0;

                Shader? shader = Shader.Find("Sprites/Default")
                    ?? Shader.Find("Particles/Standard Unlit")
                    ?? Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                    ?? Shader.Find("UI/Default");
                Material? mat = shader != null ? new Material(shader) : null;

                LineRenderer shaft = root.AddComponent<LineRenderer>();
                ConfigureLineRenderer(shaft, mat);

                GameObject headObj = new GameObject("Arrowhead");
                headObj.layer = 0;
                headObj.transform.SetParent(root.transform, false);
                LineRenderer head = headObj.AddComponent<LineRenderer>();
                ConfigureLineRenderer(head, mat);

                entry.Root = root;
                entry.Shaft = shaft;
                entry.Head = head;
                entry.Material = mat;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[kFSW] Failed to initialize VecDraw GameObject: " + ex.Message);
                DestroyEntryUnityObjects(entry);
                return false;
            }
        }

        private static void ConfigureLineRenderer(LineRenderer lr, Material? sharedMat)
        {
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.numCapVertices = 2;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            if (sharedMat != null)
            {
                lr.sharedMaterial = sharedMat;
            }
        }

        private static void SetEntryRenderersEnabled(VecDrawEntry entry, bool enabled)
        {
            if (entry.Shaft != null)
            {
                entry.Shaft.enabled = enabled;
            }

            if (entry.Head != null)
            {
                entry.Head.enabled = enabled;
            }
        }

        private static void DestroyEntryUnityObjects(VecDrawEntry entry)
        {
            if (entry.Disposed)
            {
                return;
            }

            entry.Disposed = true;
            entry.Visible = false;

            if (entry.Root != null)
            {
                UnityEngine.Object.Destroy(entry.Root);
                entry.Root = null;
            }

            entry.Shaft = null;
            entry.Head = null;

            if (entry.Material != null)
            {
                UnityEngine.Object.Destroy(entry.Material);
                entry.Material = null;
            }
        }

        private static void UpdateEntryVisual(VecDrawEntry entry, Vessel vessel, CelestialBody body)
        {
            if (entry.Disposed || entry.Shaft == null || entry.Head == null)
            {
                return;
            }

            if (!TryComputeWorldEndpoints(entry, vessel, body, out Vector3d worldStart, out Vector3d worldVec))
            {
                SetEntryRenderersEnabled(entry, false);
                return;
            }

            double lenSq = worldVec.sqrMagnitude;
            if (!IsFinite(lenSq) || lenSq <= 1e-12)
            {
                SetEntryRenderersEnabled(entry, false);
                return;
            }

            double len = Math.Sqrt(lenSq);
            Vector3d dir = worldVec / len;
            Vector3d worldEnd = worldStart + worldVec;

            double headLen = Math.Min(len * 0.25, entry.Width * 5.0);
            if (headLen < 0.0)
            {
                headLen = 0.0;
            }

            Vector3d headBase = worldEnd - (dir * headLen);
            Color color = DecodeRgba(entry.Rgba);

            LineRenderer shaft = entry.Shaft;
            shaft.enabled = true;
            shaft.startWidth = entry.Width;
            shaft.endWidth = entry.Width;
            shaft.startColor = color;
            shaft.endColor = color;
            shaft.SetPosition(0, (Vector3)worldStart);
            shaft.SetPosition(1, (Vector3)headBase);

            LineRenderer head = entry.Head;
            if (headLen > 1e-6)
            {
                head.enabled = true;
                head.startWidth = entry.Width * 2.5f;
                head.endWidth = 0f;
                head.startColor = color;
                head.endColor = color;
                head.SetPosition(0, (Vector3)headBase);
                head.SetPosition(1, (Vector3)worldEnd);
            }
            else
            {
                head.enabled = false;
            }
        }

        private static bool TryComputeWorldEndpoints(
            VecDrawEntry entry,
            Vessel vessel,
            CelestialBody body,
            out Vector3d worldStart,
            out Vector3d worldVec)
        {
            switch (entry.Frame)
            {
                case FrameBodyInertialVessel:
                    worldStart = (Vector3d)vessel.CoM + EciToUnityWorld(entry.Start);
                    worldVec = EciToUnityWorld(entry.Vec);
                    break;

                case FrameBodyInertialBody:
                    worldStart = body.position + EciToUnityWorld(entry.Start);
                    worldVec = EciToUnityWorld(entry.Vec);
                    break;

                case FrameTopocentricEnu:
                {
                    Vec3d posEci;
                    if (vessel.orbit != null)
                    {
                        Vector3d orbitPos = vessel.orbit.pos;
                        posEci = new Vec3d(orbitPos.x, orbitPos.y, orbitPos.z);
                    }
                    else
                    {
                        Vector3d rel = (Vector3d)vessel.CoM - body.position;
                        posEci = TelemetryMath.ConvertUnityWorldToEci(rel.x, rel.y, rel.z);
                    }

                    Vec3d up = NormalizeVec3d(posEci, new Vec3d(0.0, 0.0, 1.0));
                    Vec3d rawEast = new Vec3d(-up.Y, up.X, 0.0); // Cross((0,0,1), up)
                    double rawEastLenSq = (rawEast.X * rawEast.X) + (rawEast.Y * rawEast.Y) + (rawEast.Z * rawEast.Z);
                    Vec3d east = rawEastLenSq < 1e-12
                        ? new Vec3d(0.0, 1.0, 0.0)
                        : NormalizeVec3d(rawEast, new Vec3d(0.0, 1.0, 0.0));
                    Vec3d north = Cross(up, east);

                    Vec3d startEci = CombineBasis(entry.Start, east, north, up);
                    Vec3d vecEci = CombineBasis(entry.Vec, east, north, up);
                    worldStart = (Vector3d)vessel.CoM + EciToUnityWorld(startEci);
                    worldVec = EciToUnityWorld(vecEci);
                    break;
                }

                default:
                    worldStart = Vector3d.zero;
                    worldVec = Vector3d.zero;
                    return false;
            }

            return IsFinite(worldStart.x) && IsFinite(worldStart.y) && IsFinite(worldStart.z)
                && IsFinite(worldVec.x) && IsFinite(worldVec.y) && IsFinite(worldVec.z);
        }

        private void ReleaseAllocatedScratchHandles()
        {
            for (int i = 0; i < _allocatedHandlesScratch.Count; i++)
            {
                _handles.Release(_allocatedHandlesScratch[i]);
            }

            _allocatedHandlesScratch.Clear();
        }

        private AbiError ReadVec3d(IKwasmCallerMemory memory, uint ptr, out Vec3d vec)
        {
            AbiError err = memory.Read(ptr, _scratch, 0, (int)Vec3d.ExpectedSize);
            if (err != AbiError.Ok)
            {
                vec = default;
                return err;
            }

            vec = new Vec3d(
                ReadF64(_scratch, 0),
                ReadF64(_scratch, 8),
                ReadF64(_scratch, 16));
            return AbiError.Ok;
        }

        private AbiError ReadUtf8(IKwasmCallerMemory memory, uint ptr, uint len, out string result)
        {
            if (len == 0u)
            {
                result = string.Empty;
                return AbiError.Ok;
            }

            if (ptr == 0u || len > ScratchCapacity)
            {
                result = string.Empty;
                return AbiError.InvalidArg;
            }

            AbiError err = memory.Read(ptr, _scratch, 0, (int)len);
            if (err != AbiError.Ok)
            {
                result = string.Empty;
                return err;
            }

            result = Encoding.UTF8.GetString(_scratch, 0, (int)len);
            return AbiError.Ok;
        }

        private static uint MapDockingState(string? state)
        {
            if (string.IsNullOrEmpty(state))
            {
                return DockStateReady;
            }

            if (string.Equals(state, "Ready", StringComparison.OrdinalIgnoreCase))
            {
                return DockStateReady;
            }

            if (state!.StartsWith("Docked", StringComparison.OrdinalIgnoreCase))
            {
                return DockStateDocked;
            }

            if (string.Equals(state, "PreAttached", StringComparison.OrdinalIgnoreCase))
            {
                return DockStatePreAttached;
            }

            if (string.Equals(state, "Acquire", StringComparison.OrdinalIgnoreCase))
            {
                return DockStateAcquire;
            }

            if (string.Equals(state, "Disengage", StringComparison.OrdinalIgnoreCase))
            {
                return DockStateDisengage;
            }

            if (string.Equals(state, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                return DockStateDisabled;
            }

            return DockStateReady;
        }

        private static Color DecodeRgba(uint rgba)
        {
            float r = ((rgba >> 24) & 0xFFu) / 255f;
            float g = ((rgba >> 16) & 0xFFu) / 255f;
            float b = ((rgba >> 8) & 0xFFu) / 255f;
            float a = (rgba & 0xFFu) / 255f;
            return new Color(r, g, b, a);
        }

        private static Vector3d EciToUnityWorld(Vec3d v)
        {
            return new Vector3d(v.X, v.Z, v.Y);
        }

        private static Vec3d CombineBasis(Vec3d coords, Vec3d east, Vec3d north, Vec3d up)
        {
            return new Vec3d(
                (coords.X * east.X) + (coords.Y * north.X) + (coords.Z * up.X),
                (coords.X * east.Y) + (coords.Y * north.Y) + (coords.Z * up.Y),
                (coords.X * east.Z) + (coords.Y * north.Z) + (coords.Z * up.Z));
        }

        private static Vec3d Cross(Vec3d a, Vec3d b)
        {
            return new Vec3d(
                (a.Y * b.Z) - (a.Z * b.Y),
                (a.Z * b.X) - (a.X * b.Z),
                (a.X * b.Y) - (a.Y * b.X));
        }

        private static Vec3d NormalizeVec3d(Vec3d v, Vec3d fallback)
        {
            if (!IsFiniteVec3d(v))
            {
                return fallback;
            }

            double lenSq = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
            if (!IsFinite(lenSq) || lenSq <= 1e-24)
            {
                return fallback;
            }

            double invLen = 1.0 / Math.Sqrt(lenSq);
            return new Vec3d(v.X * invLen, v.Y * invLen, v.Z * invLen);
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static bool IsFiniteVec3d(Vec3d v) => IsFinite(v.X) && IsFinite(v.Y) && IsFinite(v.Z);

        private static ulong ReadU64(byte[] buf, int offset)
        {
            return (ulong)buf[offset]
                | ((ulong)buf[offset + 1] << 8)
                | ((ulong)buf[offset + 2] << 16)
                | ((ulong)buf[offset + 3] << 24)
                | ((ulong)buf[offset + 4] << 32)
                | ((ulong)buf[offset + 5] << 40)
                | ((ulong)buf[offset + 6] << 48)
                | ((ulong)buf[offset + 7] << 56);
        }

        private static double ReadF64(byte[] buf, int offset)
        {
            return BitConverter.Int64BitsToDouble(unchecked((long)ReadU64(buf, offset)));
        }

        private static void WriteU32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteU64(byte[] buf, int offset, ulong value)
        {
            buf[offset] = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
            buf[offset + 4] = (byte)(value >> 32);
            buf[offset + 5] = (byte)(value >> 40);
            buf[offset + 6] = (byte)(value >> 48);
            buf[offset + 7] = (byte)(value >> 56);
        }

        private static void WriteF64(byte[] buf, int offset, double value)
        {
            WriteU64(buf, offset, unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
        }

        private static void WriteVec3d(byte[] buf, int offset, Vec3d v)
        {
            WriteF64(buf, offset, v.X);
            WriteF64(buf, offset + 8, v.Y);
            WriteF64(buf, offset + 16, v.Z);
        }
    }
}
