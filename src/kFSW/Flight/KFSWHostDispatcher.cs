using System;
using System.Text;
using kFSW.Core;
using kFSW.Executive;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kFSW.Flight
{
    /// <summary>
    /// Host import dispatcher handling M2 logging/HUD/status and M5 world/orbit/part/visual services.
    /// Pre-allocates a reusable linear-memory read buffer to avoid per-call byte[] allocations.
    /// </summary>
    public sealed class KFSWHostDispatcher : IKwasmHostDispatcher
    {
        private const int ScratchCapacity = 4096;
        private const int MaxHudTextBytes = 512;
        private const int MaxStatusChars = 160;

        private readonly ModuleKFSWCore _core;
        private readonly HandleTable _handles;
        private readonly PartWorldService _parts;
        private readonly OrbitWorldService _orbits;
        private readonly TargetAndVisualService _visuals;
        private readonly StorageAndIpcService _storageAndIpc;
        private readonly byte[] _scratch = new byte[ScratchCapacity];
        private byte[] _addonInScratch = Array.Empty<byte>();
        private byte[] _addonOutScratch = Array.Empty<byte>();
        private KfswCapabilities _loggedDeniedCaps;

        public KFSWHostDispatcher(ModuleKFSWCore core)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _handles = new HandleTable();
            _parts = new PartWorldService(_core, _handles);
            _orbits = new OrbitWorldService(_core, _handles);
            _visuals = new TargetAndVisualService(_core, _handles);
            _storageAndIpc = new StorageAndIpcService(_core);
            _handles.SetReleaseCallback(_visuals.OnHandleReleased);
            _handles.SetValidityCallback(IsHandleTargetAlive);
        }

        public HandleTable Handles => _handles;

        public void LateUpdate() => _visuals.LateUpdate();

        public void InvalidateVesselScopedHandles() => _handles.InvalidateVesselScoped();

        public void ClearHandlesAndVisuals()
        {
            try
            {
                _handles.Clear();
            }
            finally
            {
                _visuals.DisposeAllVecDraws();
            }
        }

        private bool IsHandleTargetAlive(HandleKind kind, object target)
        {
            if (target == null || (target is UnityEngine.Object uo && uo == null))
            {
                return false;
            }

            switch (kind)
            {
                case HandleKind.Part:
                    return target is Part p
                        && p != null
                        && p.gameObject != null
                        && p.vessel != null
                        && p.vessel == _core.CurrentVessel
                        && p.vessel.loaded;

                case HandleKind.PartModule:
                    return target is PartModule m
                        && m != null
                        && m.part != null
                        && m.part.gameObject != null
                        && m.part.vessel != null
                        && m.part.vessel == _core.CurrentVessel
                        && m.part.vessel.loaded;

                case HandleKind.Body:
                    return target is CelestialBody b && b != null;

                case HandleKind.Vessel:
                    return target is Vessel v && v != null;

                case HandleKind.ManeuverNode:
                    return target is ManeuverNode n
                        && _core.CurrentVessel != null
                        && _core.CurrentVessel.patchedConicSolver != null
                        && _core.CurrentVessel.patchedConicSolver.maneuverNodes != null
                        && _core.CurrentVessel.patchedConicSolver.maneuverNodes.Contains(n);

                case HandleKind.VecDraw:
                    return target != null;

                default:
                    return false;
            }
        }

        public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null)
            {
                return (long)AbiError.InvalidArg;
            }

            if (!IsAlwaysAllowedImport(importId) &&
                !CapabilityGating.CheckImportAllowed(importId, _core.EffectiveCapabilities, out KfswCapabilities missingCap))
            {
                LogCapabilityDeniedOnce(importId, missingCap);
                return (long)AbiError.CapabilityUnsupported;
            }

            switch (importId)
            {
                // M2 Logging, HUD & Status
                case KwasmImportId.HostLog:
                    return HandleLog(memory, ref args);

                case KwasmImportId.HostHudText:
                    return HandleHudText(memory, ref args);

                case KwasmImportId.HostSetStatus:
                    return HandleSetStatus(memory, ref args);

                // M5 Handle Lifecycle
                case KwasmImportId.HostHandleRelease:
                    return args.Count < 1
                        ? (long)AbiError.InvalidArg
                        : (_handles.Release(args.GetU64(0)) ? (long)AbiError.Ok : (long)AbiError.InvalidHandle);

                case KwasmImportId.HostHandleIsValid:
                    return args.Count >= 1 && _handles.IsValid(args.GetU64(0)) ? 1L : 0L;

                // M5 Parts, Dynamic PartModule Reflection, Resources & Vessel Bounds
                case KwasmImportId.HostPartList:
                    return _parts.HandlePartList(memory, ref args);

                case KwasmImportId.HostPartFindByTag:
                    return _parts.HandlePartFindByTag(memory, ref args);

                case KwasmImportId.HostPartGetInfo:
                    return _parts.HandlePartGetInfo(memory, ref args);

                case KwasmImportId.HostPartMakeReference:
                    return _parts.HandlePartMakeReference(memory, ref args);

                case KwasmImportId.HostPartGetModule:
                    return _parts.HandlePartGetModule(memory, ref args);

                case KwasmImportId.HostModuleGetFieldF64:
                    return _parts.HandleModuleGetFieldF64(memory, ref args);

                case KwasmImportId.HostModuleSetFieldF64:
                    return _parts.HandleModuleSetFieldF64(memory, ref args);

                case KwasmImportId.HostModuleGetFieldStr:
                    return _parts.HandleModuleGetFieldStr(memory, ref args);

                case KwasmImportId.HostModuleDoEvent:
                    return _parts.HandleModuleDoEvent(memory, ref args);

                case KwasmImportId.HostModuleDoAction:
                    return _parts.HandleModuleDoAction(memory, ref args);

                case KwasmImportId.HostResourceQuery:
                    return _parts.HandleResourceQuery(memory, ref args);

                case KwasmImportId.HostVesselGetBounds:
                    return _parts.HandleVesselGetBounds(memory, ref args);

                // M5 Bodies, Terrain, Orbits, Conic Patches, Maneuver Nodes & Timewarp
                case KwasmImportId.HostBodyCurrent:
                    return _orbits.HandleBodyCurrent(memory, ref args);

                case KwasmImportId.HostBodyFind:
                    return _orbits.HandleBodyFind(memory, ref args);

                case KwasmImportId.HostBodyGetInfo:
                    return _orbits.HandleBodyGetInfo(memory, ref args);

                case KwasmImportId.HostBodyTerrainAltitude:
                    return _orbits.HandleBodyTerrainAltitude(memory, ref args);

                case KwasmImportId.HostOrbitPredictPosVel:
                    return _orbits.HandleOrbitPredictPosVel(memory, ref args);

                case KwasmImportId.HostOrbitGetPatchCount:
                    return _orbits.HandleOrbitGetPatchCount(memory, ref args);

                case KwasmImportId.HostOrbitGetPatchInfo:
                    return _orbits.HandleOrbitGetPatchInfo(memory, ref args);

                case KwasmImportId.HostNodeCreate:
                    return _orbits.HandleNodeCreate(memory, ref args);

                case KwasmImportId.HostNodeUpdate:
                    return _orbits.HandleNodeUpdate(memory, ref args);

                case KwasmImportId.HostNodeRemove:
                    return _orbits.HandleNodeRemove(memory, ref args);

                case KwasmImportId.HostNodeGetNext:
                    return _orbits.HandleNodeGetNext(memory, ref args);

                case KwasmImportId.HostNodeGetBurnVector:
                    return _orbits.HandleNodeGetBurnVector(memory, ref args);

                case KwasmImportId.HostWarpSetRate:
                    return _orbits.HandleWarpSetRate(memory, ref args);

                case KwasmImportId.HostWarpTo:
                    return _orbits.HandleWarpTo(memory, ref args);

                case KwasmImportId.HostWarpCancel:
                    return _orbits.HandleWarpCancel(memory, ref args);

                case KwasmImportId.HostWarpGetStatus:
                    return _orbits.HandleWarpGetStatus(memory, ref args);

                // M5 Targets, Nearby Vessels & Docking Ports
                case KwasmImportId.HostTargetCurrent:
                    return _visuals.HandleTargetCurrent(memory, ref args);

                case KwasmImportId.HostTargetSet:
                    return _visuals.HandleTargetSet(memory, ref args);

                case KwasmImportId.HostTargetClear:
                    return _visuals.HandleTargetClear(memory, ref args);

                case KwasmImportId.HostVesselList:
                    return _visuals.HandleVesselList(memory, ref args);

                case KwasmImportId.HostDockingPortGetFacing:
                    return _visuals.HandleDockingPortGetFacing(memory, ref args);

                // M5 3D Vector Drawing
                case KwasmImportId.HostVecdrawCreate:
                    return _visuals.HandleVecdrawCreate(memory, ref args);

                case KwasmImportId.HostVecdrawUpdate:
                    return _visuals.HandleVecdrawUpdate(memory, ref args);

                case KwasmImportId.HostVecdrawDestroy:
                    return _visuals.HandleVecdrawDestroy(memory, ref args);

                // M6 Virtual Flash & Archive Storage
                case KwasmImportId.HostFsRead:
                    return _storageAndIpc.HandleFsRead(memory, ref args);

                case KwasmImportId.HostFsWrite:
                    return _storageAndIpc.HandleFsWrite(memory, ref args);

                case KwasmImportId.HostFsDelete:
                    return _storageAndIpc.HandleFsDelete(memory, ref args);

                case KwasmImportId.HostFsList:
                    return _storageAndIpc.HandleFsList(memory, ref args);

                // M6 Inter-CPU Messaging (IPC) & AddOn Bridge
                case KwasmImportId.HostIpcSend:
                    return _storageAndIpc.HandleIpcSend(memory, ref args);

                case KwasmImportId.HostIpcRecv:
                    return _storageAndIpc.HandleIpcRecv(memory, ref args);

                case KwasmImportId.HostAddonCall:
                    return HandleAddonCall(memory, ref args);

                default:
                    return (long)AbiError.Unsupported;
            }
        }

        private long HandleLog(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            uint level = args.GetU32(0);
            uint ptr = args.GetU32(1);
            uint len = args.GetU32(2);

            if (len > ScratchCapacity)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string message);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            LogLevel logLevel = level <= (uint)LogLevel.Error ? (LogLevel)level : LogLevel.Info;
            _core.LogBuffer.Add(logLevel, SanitizeLogLine(message), _core.CurrentMet);
            return (long)AbiError.Ok;
        }

        private long HandleHudText(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            uint ptr = args.GetU32(0);
            uint len = args.GetU32(1);
            float duration = args.GetF32(2);
            uint style = args.GetU32(3);
            uint rgba = args.GetU32(4);

            if (len > MaxHudTextBytes)
            {
                return (long)AbiError.InvalidArg;
            }

            if (float.IsNaN(duration) || float.IsInfinity(duration))
            {
                return (long)AbiError.InvalidArg;
            }

            if (duration < 0.1f)
            {
                duration = 0.1f;
            }
            else if (duration > 60f)
            {
                duration = 60f;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string message);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            KFSWExecutive.Instance?.PostHudText(SanitizeHudText(message), duration, style, rgba);
            return (long)AbiError.Ok;
        }

        private long HandleSetStatus(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 2)
            {
                return (long)AbiError.InvalidArg;
            }

            uint ptr = args.GetU32(0);
            uint len = args.GetU32(1);

            if (len > ScratchCapacity)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError err = ReadUtf8(memory, ptr, len, out string raw);
            if (err != AbiError.Ok)
            {
                return (long)err;
            }

            _core.SetStatusLine(SanitizeSingleLine(raw, MaxStatusChars));
            return (long)AbiError.Ok;
        }

        private long HandleAddonCall(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (args.Count < 6)
            {
                return (long)AbiError.InvalidArg;
            }

            uint addonId = args.GetU32(0);
            uint opId = args.GetU32(1);
            uint inPtr = args.GetU32(2);
            uint inLen = args.GetU32(3);
            uint outPtr = args.GetU32(4);
            uint outCap = args.GetU32(5);

            if (inLen > (uint)AddonCallRegistry.MaxPayloadBytes ||
                outCap > (uint)AddonCallRegistry.MaxPayloadBytes ||
                (inLen > 0u && (inPtr == 0u || (ulong)inPtr + inLen > uint.MaxValue)) ||
                (outCap > 0u && (outPtr == 0u || (ulong)outPtr + outCap > uint.MaxValue)))
            {
                return (long)AbiError.InvalidArg;
            }

            byte[] inBuf;
            if (inLen == 0u)
            {
                inBuf = Array.Empty<byte>();
            }
            else
            {
                inBuf = EnsureBuffer(ref _addonInScratch, (int)inLen);
                AbiError readErr = memory.Read(inPtr, inBuf, 0, (int)inLen);
                if (readErr != AbiError.Ok)
                {
                    return (long)readErr;
                }
            }

            byte[] outBuf = outCap == 0u
                ? Array.Empty<byte>()
                : EnsureBuffer(ref _addonOutScratch, (int)outCap);

            int rc = AddonRegistry.Dispatch(
                _core,
                addonId,
                opId,
                inBuf,
                (int)inLen,
                outBuf,
                (int)outCap,
                out int bytesWritten);

            if (rc < 0)
            {
                return rc;
            }

            if (bytesWritten < 0 || bytesWritten > (int)outCap)
            {
                return (long)AbiError.Internal;
            }

            if (bytesWritten > 0)
            {
                AbiError writeErr = memory.Write(outPtr, outBuf, 0, bytesWritten);
                if (writeErr != AbiError.Ok)
                {
                    return (long)writeErr;
                }
            }

            return bytesWritten;
        }

        private static bool IsAlwaysAllowedImport(KwasmImportId importId)
        {
            switch (importId)
            {
                case KwasmImportId.HostLog:
                case KwasmImportId.HostHudText:
                case KwasmImportId.HostSetStatus:
                case KwasmImportId.HostHandleRelease:
                case KwasmImportId.HostHandleIsValid:
                    return true;
                default:
                    return false;
            }
        }

        private void LogCapabilityDeniedOnce(KwasmImportId importId, KfswCapabilities missingCap)
        {
            if (missingCap == KfswCapabilities.None || (_loggedDeniedCaps & missingCap) == missingCap)
            {
                return;
            }

            _loggedDeniedCaps |= missingCap;
            int requiredTier = CapabilityGating.RequiredTierFor(missingCap);
            string capName = CapabilityGating.FormatCapabilities(missingCap);
            string msg = $"[ERR_CAPABILITY_UNSUPPORTED] Host import {importId} blocked: requires {capName} (Tier {requiredTier}+ CPU).";
            _core.LogBuffer.Add(LogLevel.Warn, msg, _core.CurrentMet);
            UnityEngine.Debug.LogWarning($"[kFSW] {_core.DisplayName}: {msg}");
        }

        private static byte[] EnsureBuffer(ref byte[] buffer, int minBytes)
        {
            if (buffer.Length < minBytes)
            {
                buffer = new byte[minBytes];
            }

            return buffer;
        }

        private AbiError ReadUtf8(IKwasmCallerMemory memory, uint ptr, uint len, out string result)
        {
            if (len == 0u)
            {
                result = string.Empty;
                return AbiError.Ok;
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

        internal static string SanitizeSingleLine(string? value, int maxChars)
        {
            return SanitizeText(value, maxChars, escapeAngleBrackets: false);
        }

        internal static string SanitizeLogLine(string? value)
        {
            return SanitizeText(value, int.MaxValue, escapeAngleBrackets: false);
        }

        internal static string SanitizeHudText(string? value)
        {
            return SanitizeText(value, int.MaxValue, escapeAngleBrackets: true);
        }

        private static string SanitizeText(string? value, int maxChars, bool escapeAngleBrackets)
        {
            if (string.IsNullOrEmpty(value) || maxChars <= 0)
            {
                return string.Empty;
            }

            string text = value!;
            int length = text.Length;
            if (length > maxChars)
            {
                length = maxChars;
                if (length > 0 && char.IsHighSurrogate(text[length - 1]))
                {
                    length--;
                }
            }

            bool needsSanitize = false;
            for (int i = 0; i < length; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\t' || char.IsControl(ch) ||
                    (escapeAngleBrackets && (ch == '<' || ch == '>')))
                {
                    needsSanitize = true;
                    break;
                }
            }

            if (!needsSanitize)
            {
                return length == text.Length ? text : text.Substring(0, length);
            }

            char[] buffer = new char[length];
            int writeIdx = 0;
            for (int i = 0; i < length; i++)
            {
                char ch = text[i];
                if (ch == '\r' || ch == '\n' || ch == '\t')
                {
                    buffer[writeIdx++] = ' ';
                }
                else if (char.IsControl(ch))
                {
                    continue;
                }
                else if (escapeAngleBrackets && ch == '<')
                {
                    buffer[writeIdx++] = '\u2039';
                }
                else if (escapeAngleBrackets && ch == '>')
                {
                    buffer[writeIdx++] = '\u203A';
                }
                else
                {
                    buffer[writeIdx++] = ch;
                }
            }

            return new string(buffer, 0, writeIdx);
        }
    }
}
