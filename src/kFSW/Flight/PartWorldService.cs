using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using kFSW.Core;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;
using UnityEngine;

namespace kFSW.Flight
{
    /// <summary>
    /// Host services for M5 Parts, dynamic <see cref="PartModule"/> reflection, Resources, and Vessel Bounds
    /// (<c>docs/KWASM_ABI.md</c> §5.3, imports 300–311).
    /// </summary>
    public sealed class PartWorldService
    {
        private const int ScratchCapacity = 4096;
        private const int HandlesPerChunk = ScratchCapacity / sizeof(ulong);

        private readonly ModuleKFSWCore _core;
        private readonly HandleTable _handles;
        private readonly byte[] _scratch = new byte[ScratchCapacity];
        private readonly List<Part> _partScratch = new List<Part>(64);
        private readonly List<ulong> _handleScratch = new List<ulong>(64);
        private readonly List<Collider> _colliderScratch = new List<Collider>(16);
        private readonly HashSet<PartSet> _seenCrossfeedSets = new HashSet<PartSet>();
        private readonly HashSet<Part> _visitedParts = new HashSet<Part>();

        public PartWorldService(ModuleKFSWCore core, HandleTable handles)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _handles = handles ?? throw new ArgumentNullException(nameof(handles));
        }

        public long HandlePartList(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            uint outHandlesPtr = args.GetU32(0);
            uint capCount = args.GetU32(1);

            if (capCount > 0u && outHandlesPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel.parts == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            _partScratch.Clear();
            List<Part> parts = vessel.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (IsValidVesselPart(part, vessel))
                {
                    _partScratch.Add(part);
                }
            }

            return WritePartHandleList(memory, outHandlesPtr, capCount);
        }

        public long HandlePartFindByTag(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            uint tagPtr = args.GetU32(0);
            uint tagLen = args.GetU32(1);
            uint outHandlesPtr = args.GetU32(2);
            uint capCount = args.GetU32(3);

            if (capCount > 0u && outHandlesPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError readErr = ReadUtf8(memory, tagPtr, tagLen, out string tag);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(tag))
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel.parts == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            _partScratch.Clear();
            List<Part> parts = vessel.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (IsValidVesselPart(part, vessel) && PartMatchesTag(part, tag))
                {
                    _partScratch.Add(part);
                }
            }

            return WritePartHandleList(memory, outHandlesPtr, capCount);
        }

        public long HandlePartGetInfo(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong partHandle = args.GetU64(0);
            uint outInfoPtr = args.GetU32(1);
            if (outInfoPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!TryGetOwnedPart(partHandle, out Vessel? vessel, out Part? part))
            {
                return (long)AbiError.InvalidHandle;
            }

            double dryMassKg = TelemetryMath.SafeDouble(part!.mass) * 1000.0;
            double wetMassKg = (TelemetryMath.SafeDouble(part.mass) + TelemetryMath.SafeDouble(part.GetResourceMass())) * 1000.0;
            double tempK = TelemetryMath.SafeDouble(part.temperature);
            double maxTempK = TelemetryMath.SafeDouble(part.maxTemp);

            uint flags = 0u;
            if (part == vessel!.rootPart)
            {
                flags |= (uint)PartInfoFlags.IsRoot;
            }

            PartModuleList? modules = part.Modules;
            if (modules != null)
            {
                for (int i = 0; i < modules.Count; i++)
                {
                    PartModule mod = modules[i];
                    if (mod == null)
                    {
                        continue;
                    }

                    if (mod is ModuleEngines eng)
                    {
                        flags |= (uint)PartInfoFlags.IsEngine;
                        if (eng.EngineIgnited && eng.flameout)
                        {
                            flags |= (uint)PartInfoFlags.IsFlamedOut;
                        }
                    }
                    else if (mod is ModuleDockingNode)
                    {
                        flags |= (uint)PartInfoFlags.IsDockingPort;
                    }
                }
            }

            WriteF64(_scratch, 0, wetMassKg);
            WriteF64(_scratch, 8, dryMassKg);
            WriteF64(_scratch, 16, tempK);
            WriteF64(_scratch, 24, maxTempK);
            WriteU64(_scratch, 32, part.flightID);
            WriteI32(_scratch, 40, part.inverseStage);
            WriteI32(_scratch, 44, GetDecoupleStage(part));
            WriteU32(_scratch, 48, flags);
            WriteU32(_scratch, 52, 0u);

            AbiError writeErr = memory.Write(outInfoPtr, _scratch, 0, (int)kWASM.Abi.PartInfo.ExpectedSize);
            return (long)writeErr;
        }

        public long HandlePartMakeReference(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong partHandle = args.GetU64(0);
            if (!TryGetOwnedPart(partHandle, out Vessel? vessel, out Part? part))
            {
                return (long)AbiError.InvalidHandle;
            }

            if (part!.FindModuleImplementing<ModuleDockingNode>() is ModuleDockingNode dockingNode)
            {
                dockingNode.MakeReferenceTransform();
            }
            else if (part.FindModuleImplementing<ModuleCommand>() is ModuleCommand commandModule)
            {
                commandModule.MakeReference();
            }
            else
            {
                vessel!.SetReferenceTransform(part);
            }

            return (long)AbiError.Ok;
        }

        public long HandlePartGetModule(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)HandleTable.InvalidHandle;
            }

            ulong partHandle = args.GetU64(0);
            uint namePtr = args.GetU32(1);
            uint nameLen = args.GetU32(2);

            if (!TryGetOwnedPart(partHandle, out _, out Part? part) || part!.Modules == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            AbiError readErr = ReadUtf8(memory, namePtr, nameLen, out string modName);
            if (readErr != AbiError.Ok || string.IsNullOrEmpty(modName))
            {
                return (long)HandleTable.InvalidHandle;
            }

            PartModule? found = null;
            PartModuleList modules = part.Modules;
            for (int i = 0; i < modules.Count; i++)
            {
                PartModule mod = modules[i];
                if (mod == null)
                {
                    continue;
                }

                if (string.Equals(mod.moduleName, modName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod.GetType().Name, modName, StringComparison.OrdinalIgnoreCase))
                {
                    found = mod;
                    break;
                }
            }

            if (found == null)
            {
                return (long)HandleTable.InvalidHandle;
            }

            ulong handle = _handles.Allocate(HandleKind.PartModule, found);
            return unchecked((long)handle);
        }

        public long HandleModuleGetFieldF64(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong modHandle = args.GetU64(0);
            uint fieldPtr = args.GetU32(1);
            uint fieldLen = args.GetU32(2);
            uint outValPtr = args.GetU32(3);

            if (outValPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!TryGetOwnedModule(modHandle, out PartModule? mod))
            {
                return (long)AbiError.InvalidHandle;
            }

            AbiError readErr = ReadUtf8(memory, fieldPtr, fieldLen, out string fieldName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(fieldName))
            {
                return (long)AbiError.InvalidArg;
            }

            BaseField? field = FindField(mod!, fieldName);
            if (field == null)
            {
                return (long)AbiError.NotFound;
            }

            object host = field.host ?? mod!;
            object? rawValue;
            try
            {
                rawValue = field.GetValue(host);
            }
            catch (Exception)
            {
                return (long)AbiError.Unsupported;
            }

            if (!TryConvertToDouble(rawValue, out double numericValue))
            {
                return (long)AbiError.Unsupported;
            }

            WriteF64(_scratch, 0, numericValue);
            AbiError writeErr = memory.Write(outValPtr, _scratch, 0, sizeof(double));
            return (long)writeErr;
        }

        public long HandleModuleSetFieldF64(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong modHandle = args.GetU64(0);
            uint fieldPtr = args.GetU32(1);
            uint fieldLen = args.GetU32(2);
            double value = args.GetF64(3);

            if (!IsFinite(value))
            {
                return (long)AbiError.InvalidArg;
            }

            if (!TryGetOwnedModule(modHandle, out PartModule? mod))
            {
                return (long)AbiError.InvalidHandle;
            }

            if (mod is ModuleKFSWCore)
            {
                return (long)AbiError.PermissionDenied;
            }

            AbiError readErr = ReadUtf8(memory, fieldPtr, fieldLen, out string fieldName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(fieldName))
            {
                return (long)AbiError.InvalidArg;
            }

            BaseField? field = FindField(mod!, fieldName);
            if (field == null)
            {
                return (long)AbiError.NotFound;
            }

            FieldInfo? fieldInfo = field.FieldInfo;
            if (fieldInfo != null && fieldInfo.IsInitOnly)
            {
                return (long)AbiError.PermissionDenied;
            }

            object host = field.host ?? mod!;
            object? oldValue = null;
            Type? targetType;
            if (fieldInfo != null)
            {
                targetType = fieldInfo.FieldType;
                try
                {
                    oldValue = field.GetValue(host);
                }
                catch (Exception)
                {
                    oldValue = null;
                }
            }
            else
            {
                try
                {
                    oldValue = field.GetValue(host);
                    targetType = oldValue?.GetType();
                }
                catch (Exception)
                {
                    return (long)AbiError.Unsupported;
                }
            }

            if (!TryConvertFromDouble(value, targetType, out object? converted))
            {
                return (long)AbiError.Unsupported;
            }

            try
            {
                if (!field.SetValue(converted, host))
                {
                    return (long)AbiError.Unsupported;
                }

                try
                {
                    field.uiControlFlight?.onFieldChanged?.Invoke(field, oldValue);
                }
                catch (Exception)
                {
                    // Ignore PAW field-change callback errors after mutation succeeds.
                }

                return (long)AbiError.Ok;
            }
            catch (UnauthorizedAccessException)
            {
                return (long)AbiError.PermissionDenied;
            }
            catch (MemberAccessException)
            {
                return (long)AbiError.PermissionDenied;
            }
            catch (Exception)
            {
                return (long)AbiError.Unsupported;
            }
        }

        public long HandleModuleGetFieldStr(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong modHandle = args.GetU64(0);
            uint fieldPtr = args.GetU32(1);
            uint fieldLen = args.GetU32(2);
            uint outPtr = args.GetU32(3);
            uint outCap = args.GetU32(4);

            if (outCap > 0u && outPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!TryGetOwnedModule(modHandle, out PartModule? mod))
            {
                return (long)AbiError.InvalidHandle;
            }

            AbiError readErr = ReadUtf8(memory, fieldPtr, fieldLen, out string fieldName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(fieldName))
            {
                return (long)AbiError.InvalidArg;
            }

            BaseField? field = FindField(mod!, fieldName);
            if (field == null)
            {
                return (long)AbiError.NotFound;
            }

            object host = field.host ?? mod!;
            string text;
            try
            {
                text = field.GetValue(host)?.ToString() ?? string.Empty;
            }
            catch (Exception)
            {
                return (long)AbiError.Unsupported;
            }

            int byteCount = Encoding.UTF8.GetByteCount(text);
            if ((uint)byteCount > outCap)
            {
                return (long)AbiError.BufferTooSmall;
            }

            if (byteCount == 0)
            {
                return 0L;
            }

            if (byteCount <= ScratchCapacity)
            {
                int written = Encoding.UTF8.GetBytes(text, 0, text.Length, _scratch, 0);
                AbiError writeErr = memory.Write(outPtr, _scratch, 0, written);
                return writeErr == AbiError.Ok ? written : (long)writeErr;
            }

            byte[] largeBuffer = Encoding.UTF8.GetBytes(text);
            AbiError largeWriteErr = memory.Write(outPtr, largeBuffer, 0, largeBuffer.Length);
            return largeWriteErr == AbiError.Ok ? largeBuffer.Length : (long)largeWriteErr;
        }

        public long HandleModuleDoEvent(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong modHandle = args.GetU64(0);
            uint eventPtr = args.GetU32(1);
            uint eventLen = args.GetU32(2);

            if (!TryGetOwnedModule(modHandle, out PartModule? mod))
            {
                return (long)AbiError.InvalidHandle;
            }

            if (mod is ModuleKFSWCore)
            {
                return (long)AbiError.PermissionDenied;
            }

            AbiError readErr = ReadUtf8(memory, eventPtr, eventLen, out string eventName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(eventName))
            {
                return (long)AbiError.InvalidArg;
            }

            BaseEvent? ev = FindEvent(mod!, eventName);
            if (ev == null)
            {
                return (long)AbiError.NotFound;
            }

            if (!ev.active)
            {
                return (long)AbiError.Unsupported;
            }

            try
            {
                ev.Invoke();
                return (long)AbiError.Ok;
            }
            catch (Exception)
            {
                return (long)AbiError.Internal;
            }
        }

        public long HandleModuleDoAction(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 4)
            {
                return (long)AbiError.InvalidArg;
            }

            ulong modHandle = args.GetU64(0);
            uint actionPtr = args.GetU32(1);
            uint actionLen = args.GetU32(2);
            uint activate = args.GetU32(3);

            if (!TryGetOwnedModule(modHandle, out PartModule? mod))
            {
                return (long)AbiError.InvalidHandle;
            }

            if (mod is ModuleKFSWCore)
            {
                return (long)AbiError.PermissionDenied;
            }

            AbiError readErr = ReadUtf8(memory, actionPtr, actionLen, out string actionName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(actionName))
            {
                return (long)AbiError.InvalidArg;
            }

            BaseAction? act = FindAction(mod!, actionName);
            if (act == null)
            {
                return (long)AbiError.NotFound;
            }

            if (!act.active)
            {
                return (long)AbiError.Unsupported;
            }

            KSPActionType actionType = activate != 0u ? KSPActionType.Activate : KSPActionType.Deactivate;
            try
            {
                act.Invoke(new KSPActionParam(KSPActionGroup.None, actionType));
                return (long)AbiError.Ok;
            }
            catch (Exception)
            {
                return (long)AbiError.Internal;
            }
        }

        public long HandleResourceQuery(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 6)
            {
                return (long)AbiError.InvalidArg;
            }

            uint scope = args.GetU32(0);
            ulong scopeHandle = args.GetU64(1);
            uint resNamePtr = args.GetU32(2);
            uint resNameLen = args.GetU32(3);
            uint outAmountPtr = args.GetU32(4);
            uint outMaxPtr = args.GetU32(5);

            if (scope > 2u || outAmountPtr == 0u || outMaxPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel.parts == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            AbiError readErr = ReadUtf8(memory, resNamePtr, resNameLen, out string resName);
            if (readErr != AbiError.Ok)
            {
                return (long)readErr;
            }

            if (string.IsNullOrEmpty(resName))
            {
                return (long)AbiError.InvalidArg;
            }

            PartResourceDefinition? def = PartResourceLibrary.Instance?.GetDefinition(resName);
            if (def == null)
            {
                return (long)AbiError.NotFound;
            }

            double amount = 0.0;
            double maxAmount = 0.0;

            switch (scope)
            {
                case 0u: // VESSEL
                    vessel.GetConnectedResourceTotals(def.id, out amount, out maxAmount, true);
                    break;

                case 1u: // STAGE
                {
                    ComputeStageResourceTotals(vessel, def, out amount, out maxAmount);
                    break;
                }

                case 2u: // PART
                {
                    if (!TryGetOwnedPart(scopeHandle, out _, out Part? part))
                    {
                        return (long)AbiError.InvalidHandle;
                    }

                    AccumulatePartResource(part!, def.id, ref amount, ref maxAmount);
                    break;
                }
            }

            WriteF64(_scratch, 0, TelemetryMath.SafeDouble(amount));
            AbiError amtWriteErr = memory.Write(outAmountPtr, _scratch, 0, sizeof(double));
            if (amtWriteErr != AbiError.Ok)
            {
                return (long)amtWriteErr;
            }

            WriteF64(_scratch, 0, TelemetryMath.SafeDouble(maxAmount));
            AbiError maxWriteErr = memory.Write(outMaxPtr, _scratch, 0, sizeof(double));
            return (long)maxWriteErr;
        }

        public long HandleVesselGetBounds(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 1)
            {
                return (long)AbiError.InvalidArg;
            }

            uint outBoundsPtr = args.GetU32(0);
            if (outBoundsPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null || vessel.parts == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            Transform? refT = vessel.ReferenceTransform;
            if (refT == null)
            {
                return (long)AbiError.InvalidHandle;
            }

            Vector3 com = vessel.CoM;
            Vector3 axisF = refT.up;
            Vector3 axisR = refT.right;
            Vector3 axisD = refT.forward;

            double minX = double.PositiveInfinity;
            double minY = double.PositiveInfinity;
            double minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity;
            double maxY = double.NegativeInfinity;
            double maxZ = double.NegativeInfinity;
            bool hasAnyPoint = false;

            List<Part> parts = vessel.parts;
            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (!IsValidVesselPart(part, vessel))
                {
                    continue;
                }

                bool partHadCollider = false;
                _colliderScratch.Clear();
                part.GetComponentsInChildren<Collider>(false, _colliderScratch);

                for (int j = 0; j < _colliderScratch.Count; j++)
                {
                    Collider col = _colliderScratch[j];
                    if (col == null || !col.enabled || !col.gameObject.activeInHierarchy || col.isTrigger)
                    {
                        continue;
                    }

                    partHadCollider = true;
                    Bounds b = col.bounds;
                    Vector3 center = b.center;
                    Vector3 ext = b.extents;

                    for (int sx = -1; sx <= 1; sx += 2)
                    {
                        for (int sy = -1; sy <= 1; sy += 2)
                        {
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                Vector3 corner = new Vector3(
                                    center.x + (sx * ext.x),
                                    center.y + (sy * ext.y),
                                    center.z + (sz * ext.z));
                                ExpandBounds(
                                    corner - com,
                                    axisF,
                                    axisR,
                                    axisD,
                                    ref minX,
                                    ref minY,
                                    ref minZ,
                                    ref maxX,
                                    ref maxY,
                                    ref maxZ,
                                    ref hasAnyPoint);
                            }
                        }
                    }
                }

                if (!partHadCollider && part.transform != null)
                {
                    ExpandBounds(
                        part.transform.position - com,
                        axisF,
                        axisR,
                        axisD,
                        ref minX,
                        ref minY,
                        ref minZ,
                        ref maxX,
                        ref maxY,
                        ref maxZ,
                        ref hasAnyPoint);
                }
            }

            if (!hasAnyPoint ||
                !IsFinite(minX) || !IsFinite(minY) || !IsFinite(minZ) ||
                !IsFinite(maxX) || !IsFinite(maxY) || !IsFinite(maxZ))
            {
                minX = 0.0;
                minY = 0.0;
                minZ = 0.0;
                maxX = 0.0;
                maxY = 0.0;
                maxZ = 0.0;
            }

            WriteVec3d(_scratch, 0, minX, minY, minZ);
            WriteVec3d(_scratch, 24, maxX, maxY, maxZ);

            AbiError writeErr = memory.Write(outBoundsPtr, _scratch, 0, (int)VesselBounds.ExpectedSize);
            return (long)writeErr;
        }

        private long WritePartHandleList(IKwasmCallerMemory memory, uint outHandlesPtr, uint capCount)
        {
            int count = _partScratch.Count;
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

            if ((ulong)outHandlesPtr + ((ulong)count * sizeof(ulong)) > (ulong)uint.MaxValue + 1UL)
            {
                return (long)AbiError.InvalidArg;
            }

            _handleScratch.Clear();
            for (int i = 0; i < count; i++)
            {
                ulong handle = _handles.Allocate(HandleKind.Part, _partScratch[i]);
                if (handle == HandleTable.InvalidHandle)
                {
                    ReleaseScratchHandles();
                    return (long)AbiError.Internal;
                }

                _handleScratch.Add(handle);
            }

            int writtenHandles = 0;
            while (writtenHandles < count)
            {
                int chunkCount = count - writtenHandles;
                if (chunkCount > HandlesPerChunk)
                {
                    chunkCount = HandlesPerChunk;
                }

                for (int i = 0; i < chunkCount; i++)
                {
                    WriteU64(_scratch, i * sizeof(ulong), _handleScratch[writtenHandles + i]);
                }

                uint chunkPtr = outHandlesPtr + (uint)(writtenHandles * sizeof(ulong));
                AbiError writeErr = memory.Write(chunkPtr, _scratch, 0, chunkCount * sizeof(ulong));
                if (writeErr != AbiError.Ok)
                {
                    ReleaseScratchHandles();
                    return (long)writeErr;
                }

                writtenHandles += chunkCount;
            }

            _handleScratch.Clear();
            return count;
        }

        private void ReleaseScratchHandles()
        {
            for (int i = 0; i < _handleScratch.Count; i++)
            {
                _handles.Release(_handleScratch[i]);
            }

            _handleScratch.Clear();
        }

        private bool TryGetOwnedPart(ulong partHandle, out Vessel? vessel, out Part? part)
        {
            vessel = _core.CurrentVessel;
            if (vessel == null)
            {
                part = null;
                return false;
            }

            if (!_handles.TryGet<Part>(partHandle, HandleKind.Part, out Part? resolved) ||
                !IsValidVesselPart(resolved, vessel))
            {
                part = null;
                return false;
            }

            part = resolved;
            return true;
        }

        private bool TryGetOwnedModule(ulong modHandle, out PartModule? mod)
        {
            Vessel? vessel = _core.CurrentVessel;
            if (vessel == null)
            {
                mod = null;
                return false;
            }

            if (!_handles.TryGet<PartModule>(modHandle, HandleKind.PartModule, out PartModule? resolved) ||
                resolved == null ||
                !IsValidVesselPart(resolved.part, vessel))
            {
                mod = null;
                return false;
            }

            mod = resolved;
            return true;
        }

        private static bool IsValidVesselPart(Part? part, Vessel vessel)
        {
            return part != null && part.gameObject != null && part.vessel == vessel;
        }

        private static int GetDecoupleStage(Part part)
        {
            int decoupleStage = -1;

            if (part.isDecoupler(out ModuleDecouple? selfDec) &&
                selfDec != null && !selfDec.isDecoupled && selfDec.stagingEnabled)
            {
                decoupleStage = part.inverseStage;
            }
            else if (part.isAnchoredDecoupler(out ModuleAnchoredDecoupler? selfAnchored) &&
                selfAnchored != null && !selfAnchored.isDecoupled && selfAnchored.stagingEnabled)
            {
                decoupleStage = part.inverseStage;
            }
            else if (part.FindModuleImplementing<LaunchClamp>() != null)
            {
                decoupleStage = part.inverseStage;
            }

            Part? cursor = part.parent;
            int depth = 0;
            while (cursor != null && depth < 512)
            {
                depth++;
                bool separatesHere = false;
                if (cursor.isDecoupler(out ModuleDecouple? dec) &&
                    dec != null && !dec.isDecoupled && dec.stagingEnabled)
                {
                    separatesHere = true;
                }
                else if (cursor.isAnchoredDecoupler(out ModuleAnchoredDecoupler? anchored) &&
                         anchored != null && !anchored.isDecoupled && anchored.stagingEnabled)
                {
                    separatesHere = true;
                }
                else if (cursor.FindModuleImplementing<LaunchClamp>() != null)
                {
                    separatesHere = true;
                }
                else if (cursor.FindModuleImplementing<ModuleDockingNode>() is ModuleDockingNode dock &&
                         dock.staged && dock.stagingEnabled)
                {
                    separatesHere = true;
                }

                if (separatesHere && cursor.inverseStage > decoupleStage)
                {
                    decoupleStage = cursor.inverseStage;
                }

                cursor = cursor.parent;
            }

            return decoupleStage;
        }

        private static bool PartMatchesTag(Part part, string tag)
        {
            PartModuleList? modules = part.Modules;
            if (modules != null)
            {
                for (int i = 0; i < modules.Count; i++)
                {
                    if (modules[i] is ModuleKFSWCore kfswCore &&
                        !string.IsNullOrEmpty(kfswCore.CpuTag) &&
                        string.Equals(kfswCore.CpuTag, tag, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (part.partInfo != null &&
                !string.IsNullOrEmpty(part.partInfo.name) &&
                string.Equals(part.partInfo.name, tag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !string.IsNullOrEmpty(part.name) &&
                   string.Equals(part.name, tag, StringComparison.OrdinalIgnoreCase);
        }

        private static BaseField? FindField(PartModule mod, string fieldName)
        {
            BaseFieldList? fields = mod.Fields;
            if (fields == null)
            {
                return null;
            }

            BaseField? exact = fields[fieldName];
            if (exact != null)
            {
                return exact;
            }

            BaseField? guiMatch = null;
            for (int i = 0; i < fields.Count; i++)
            {
                BaseField f = fields[i];
                if (f == null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(f.name) &&
                    string.Equals(f.name, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }

                if (guiMatch == null &&
                    !string.IsNullOrEmpty(f.guiName) &&
                    string.Equals(f.guiName, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    guiMatch = f;
                }
            }

            return guiMatch;
        }

        private static BaseEvent? FindEvent(PartModule mod, string eventName)
        {
            BaseEventList? events = mod.Events;
            if (events == null)
            {
                return null;
            }

            BaseEvent? exact = events[eventName];
            if (exact != null)
            {
                return exact;
            }

            BaseEvent? guiMatch = null;
            for (int i = 0; i < events.Count; i++)
            {
                BaseEvent ev = events[i];
                if (ev == null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(ev.name) &&
                    string.Equals(ev.name, eventName, StringComparison.OrdinalIgnoreCase))
                {
                    return ev;
                }

                if (guiMatch == null &&
                    !string.IsNullOrEmpty(ev.guiName) &&
                    string.Equals(ev.guiName, eventName, StringComparison.OrdinalIgnoreCase))
                {
                    guiMatch = ev;
                }
            }

            return guiMatch;
        }

        private static BaseAction? FindAction(PartModule mod, string actionName)
        {
            BaseActionList? actions = mod.Actions;
            if (actions == null)
            {
                return null;
            }

            BaseAction? exact = actions[actionName];
            if (exact != null)
            {
                return exact;
            }

            BaseAction? guiMatch = null;
            for (int i = 0; i < actions.Count; i++)
            {
                BaseAction act = actions[i];
                if (act == null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(act.name) &&
                    string.Equals(act.name, actionName, StringComparison.OrdinalIgnoreCase))
                {
                    return act;
                }

                if (guiMatch == null &&
                    !string.IsNullOrEmpty(act.guiName) &&
                    string.Equals(act.guiName, actionName, StringComparison.OrdinalIgnoreCase))
                {
                    guiMatch = act;
                }
            }

            return guiMatch;
        }

        private void ComputeStageResourceTotals(Vessel vessel, PartResourceDefinition def, out double amount, out double maxAmount)
        {
            amount = 0.0;
            maxAmount = 0.0;

            vessel.UpdateResourceSetsIfDirty();

            _seenCrossfeedSets.Clear();
            _visitedParts.Clear();
            _partScratch.Clear();

            int currentStage = vessel.currentStage;
            List<Part> parts = vessel.parts;
            ResourceFlowMode flowMode = def.resourceFlowMode;
            bool isVesselWideFlow =
                flowMode == ResourceFlowMode.ALL_VESSEL ||
                flowMode == ResourceFlowMode.ALL_VESSEL_BALANCE ||
                flowMode == ResourceFlowMode.STAGE_PRIORITY_FLOW ||
                flowMode == ResourceFlowMode.STAGE_PRIORITY_FLOW_BALANCE;

            for (int i = 0; i < parts.Count; i++)
            {
                Part part = parts[i];
                if (!IsValidVesselPart(part, vessel) || part.Modules == null)
                {
                    continue;
                }

                bool isStageOrActiveEngine = false;
                PartModuleList modules = part.Modules;
                for (int m = 0; m < modules.Count; m++)
                {
                    if (modules[m] is ModuleEngines eng &&
                        (part.inverseStage == currentStage || eng.EngineIgnited))
                    {
                        isStageOrActiveEngine = true;
                        break;
                    }
                }

                if (!isStageOrActiveEngine)
                {
                    continue;
                }

                if (flowMode == ResourceFlowMode.NO_FLOW)
                {
                    if (_visitedParts.Add(part))
                    {
                        AccumulatePartResource(part, def.id, ref amount, ref maxAmount);
                    }

                    continue;
                }

                if (isVesselWideFlow)
                {
                    vessel.GetConnectedResourceTotals(def.id, out amount, out maxAmount, true);
                    return;
                }

                PartSet? crossfeedSet = part.crossfeedPartSet;
                if (crossfeedSet != null)
                {
                    if (_seenCrossfeedSets.Add(crossfeedSet))
                    {
                        crossfeedSet.GetConnectedResourceTotals(def.id, out double setAmount, out double setMaxAmount, true);
                        amount += TelemetryMath.SafeDouble(setAmount);
                        maxAmount += TelemetryMath.SafeDouble(setMaxAmount);
                    }
                }
                else if (_visitedParts.Add(part))
                {
                    _partScratch.Add(part);
                }
            }

            while (_partScratch.Count > 0)
            {
                int lastIndex = _partScratch.Count - 1;
                Part current = _partScratch[lastIndex];
                _partScratch.RemoveAt(lastIndex);

                AccumulatePartResource(current, def.id, ref amount, ref maxAmount);

                if (current.fuelLookupTargets != null)
                {
                    for (int t = 0; t < current.fuelLookupTargets.Count; t++)
                    {
                        Part target = current.fuelLookupTargets[t];
                        if (IsValidVesselPart(target, vessel) && _visitedParts.Add(target))
                        {
                            _partScratch.Add(target);
                        }
                    }
                }

                if (current.fuelCrossFeed)
                {
                    if (IsValidVesselPart(current.parent, vessel) &&
                        current.parent.fuelCrossFeed &&
                        _visitedParts.Add(current.parent))
                    {
                        _partScratch.Add(current.parent);
                    }

                    if (current.children != null)
                    {
                        for (int c = 0; c < current.children.Count; c++)
                        {
                            Part child = current.children[c];
                            if (IsValidVesselPart(child, vessel) &&
                                child.fuelCrossFeed &&
                                _visitedParts.Add(child))
                            {
                                _partScratch.Add(child);
                            }
                        }
                    }
                }
            }
        }

        private static void AccumulatePartResource(Part part, int resourceId, ref double amount, ref double maxAmount)
        {
            PartResourceList? resources = part.Resources;
            if (resources == null)
            {
                return;
            }

            for (int i = 0; i < resources.Count; i++)
            {
                PartResource res = resources[i];
                if (res != null && res.info != null && res.info.id == resourceId)
                {
                    amount += TelemetryMath.SafeDouble(res.amount);
                    maxAmount += TelemetryMath.SafeDouble(res.maxAmount);
                }
            }
        }

        private static void ExpandBounds(
            Vector3 delta,
            Vector3 axisF,
            Vector3 axisR,
            Vector3 axisD,
            ref double minX,
            ref double minY,
            ref double minZ,
            ref double maxX,
            ref double maxY,
            ref double maxZ,
            ref bool hasAnyPoint)
        {
            double x = Vector3.Dot(delta, axisF);
            double y = Vector3.Dot(delta, axisR);
            double z = Vector3.Dot(delta, axisD);

            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z))
            {
                return;
            }

            if (!hasAnyPoint)
            {
                minX = x;
                minY = y;
                minZ = z;
                maxX = x;
                maxY = y;
                maxZ = z;
                hasAnyPoint = true;
                return;
            }

            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }

        private static bool TryConvertToDouble(object? rawValue, out double value)
        {
            switch (rawValue)
            {
                case double d:
                    value = d;
                    return true;
                case float f:
                    value = f;
                    return true;
                case int i:
                    value = i;
                    return true;
                case uint u:
                    value = u;
                    return true;
                case long l:
                    value = l;
                    return true;
                case ulong ul:
                    value = ul;
                    return true;
                case short s:
                    value = s;
                    return true;
                case ushort us:
                    value = us;
                    return true;
                case byte b:
                    value = b;
                    return true;
                case sbyte sb:
                    value = sb;
                    return true;
                case bool bo:
                    value = bo ? 1.0 : 0.0;
                    return true;
                default:
                    value = 0.0;
                    return false;
            }
        }

        private static bool TryConvertFromDouble(double value, Type? targetType, out object? converted)
        {
            if (targetType == typeof(double))
            {
                converted = value;
                return true;
            }

            if (targetType == typeof(float))
            {
                if (value >= float.MaxValue)
                {
                    converted = float.MaxValue;
                }
                else if (value <= float.MinValue)
                {
                    converted = float.MinValue;
                }
                else
                {
                    converted = (float)value;
                }

                return true;
            }

            if (targetType == typeof(int))
            {
                converted = (int)ClampAndRound(value, int.MinValue, int.MaxValue);
                return true;
            }

            if (targetType == typeof(uint))
            {
                converted = (uint)ClampAndRound(value, 0.0, uint.MaxValue);
                return true;
            }

            if (targetType == typeof(long))
            {
                if (value >= 9223372036854775808.0)
                {
                    converted = long.MaxValue;
                }
                else if (value <= -9223372036854775808.0)
                {
                    converted = long.MinValue;
                }
                else
                {
                    converted = (long)Math.Round(value);
                }

                return true;
            }

            if (targetType == typeof(ulong))
            {
                if (value >= 18446744073709551616.0)
                {
                    converted = ulong.MaxValue;
                }
                else if (value <= 0.0)
                {
                    converted = 0UL;
                }
                else
                {
                    converted = (ulong)Math.Round(value);
                }

                return true;
            }

            if (targetType == typeof(short))
            {
                converted = (short)ClampAndRound(value, short.MinValue, short.MaxValue);
                return true;
            }

            if (targetType == typeof(ushort))
            {
                converted = (ushort)ClampAndRound(value, ushort.MinValue, ushort.MaxValue);
                return true;
            }

            if (targetType == typeof(byte))
            {
                converted = (byte)ClampAndRound(value, byte.MinValue, byte.MaxValue);
                return true;
            }

            if (targetType == typeof(sbyte))
            {
                converted = (sbyte)ClampAndRound(value, sbyte.MinValue, sbyte.MaxValue);
                return true;
            }

            if (targetType == typeof(bool))
            {
                converted = value != 0.0;
                return true;
            }

            converted = null;
            return false;
        }

        private static double ClampAndRound(double value, double min, double max)
        {
            double rounded = Math.Round(value);
            if (rounded < min)
            {
                return min;
            }

            if (rounded > max)
            {
                return max;
            }

            return rounded;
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

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static void WriteU32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteI32(byte[] buf, int offset, int value)
        {
            WriteU32(buf, offset, unchecked((uint)value));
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

        private static void WriteVec3d(byte[] buf, int offset, double x, double y, double z)
        {
            WriteF64(buf, offset, x);
            WriteF64(buf, offset + 8, y);
            WriteF64(buf, offset + 16, z);
        }
    }
}
