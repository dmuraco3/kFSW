using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security;
using System.Text;
using CommNet;
using kFSW.Config;
using kFSW.Core;
using kFSW.Executive;
using kFSW.Parts;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kFSW.Flight
{
    /// <summary>
    /// Host services for M6 Virtual Flash &amp; Archive storage and Inter-CPU Messaging (IPC)
    /// (<c>docs/KWASM_ABI.md</c> §5.7–5.8, imports 700–703 and 800–801).
    /// </summary>
    public sealed class StorageAndIpcService
    {
        public const uint FsVolFlash = 0u;
        public const uint FsVolArchive = 1u;
        public const int MaxArchiveFileBytes = 4 * 1024 * 1024;
        public const long MaxArchiveTotalBytes = 64L * 1024 * 1024;
        public const int MaxArchiveFileCount = 1024;
        private const int MaxPathBytes = 1024;
        private const int MaxRawTagBytes = 256;
        private const int HResultErrorDiskFull = unchecked((int)0x80070070);
        private const int HResultErrorHandleDiskFull = unchecked((int)0x80070027);

        private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);

        private static readonly StringComparison ArchivePathComparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private readonly ModuleKFSWCore _core;
        private readonly IpcRouter? _ipcRouterOverride;
        private readonly Func<string>? _archiveDirectoryProvider;
        private readonly byte[] _pathScratch = new byte[MaxPathBytes];
        private readonly byte[] _tagScratch = new byte[MaxRawTagBytes];
        private byte[] _ipcSenderScratch = new byte[IpcRouter.MaxTagBytes];
        private byte[] _ipcDataScratch = new byte[IpcRouter.DefaultMaxPayloadBytes];
        private readonly byte[] _u32Scratch = new byte[4];
        private CommPath? _commPathScratch;
        private bool _loggedCommNetReflectionWarn;

        private delegate bool CommAreConnectedDelegate(CommNetwork network, CommNode nodeA, CommNode nodeB);
        private delegate bool CommFindPathDelegate(CommNetwork network, CommNode nodeA, CommPath path, CommNode nodeB);

        private static readonly CommAreConnectedDelegate? s_areConnected;
        private static readonly CommFindPathDelegate? s_findPath;
        private static readonly string? s_commNetReflectionError;

        static StorageAndIpcService()
        {
            s_areConnected = TryCreateCommNetDelegate<CommAreConnectedDelegate>(
                "AreConnected",
                new[] { typeof(CommNode), typeof(CommNode) },
                out string? areConnectedMismatch);
            s_findPath = TryCreateCommNetDelegate<CommFindPathDelegate>(
                "FindPath",
                new[] { typeof(CommNode), typeof(CommPath), typeof(CommNode) },
                out string? findPathMismatch);

            if (areConnectedMismatch != null || findPathMismatch != null)
            {
                s_commNetReflectionError = areConnectedMismatch ?? findPathMismatch;
            }
            else if (s_areConnected == null && s_findPath == null)
            {
                s_commNetReflectionError = "Neither CommNetwork.AreConnected nor CommNetwork.FindPath could be resolved.";
            }
        }

        public StorageAndIpcService(
            ModuleKFSWCore core,
            IpcRouter? ipcRouter = null,
            Func<string>? archiveDirectoryProvider = null)
        {
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _ipcRouterOverride = ipcRouter;
            _archiveDirectoryProvider = archiveDirectoryProvider;
        }

        public long HandleFsRead(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            uint vol = args.GetU32(0);
            uint pathPtr = args.GetU32(1);
            uint pathLen = args.GetU32(2);
            uint outPtr = args.GetU32(3);
            uint outCap = args.GetU32(4);

            if ((outCap > 0u && outPtr == 0u) || (ulong)outPtr + outCap > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            if (vol != FsVolFlash && vol != FsVolArchive)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError pathReadErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
            if (pathReadErr != AbiError.Ok)
            {
                return (long)pathReadErr;
            }

            if (vol == FsVolFlash)
            {
                AbiError flashErr = _core.Flash.Read(rawPath, out byte[] data);
                if (flashErr != AbiError.Ok)
                {
                    return (long)flashErr;
                }

                if ((uint)data.Length > outCap)
                {
                    return (long)AbiError.BufferTooSmall;
                }

                if (data.Length > 0)
                {
                    AbiError writeErr = memory.Write(outPtr, data, 0, data.Length);
                    if (writeErr != AbiError.Ok)
                    {
                        return (long)writeErr;
                    }
                }

                return data.Length;
            }

            AbiError commErr = CheckArchiveCommNet(_core.CurrentVessel);
            if (commErr != AbiError.Ok)
            {
                return (long)commErr;
            }

            return ReadArchiveFile(rawPath, memory, outPtr, outCap);
        }

        public long HandleFsWrite(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            uint vol = args.GetU32(0);
            uint pathPtr = args.GetU32(1);
            uint pathLen = args.GetU32(2);
            uint dataPtr = args.GetU32(3);
            uint dataLen = args.GetU32(4);

            if ((dataLen > 0u && dataPtr == 0u) || (ulong)dataPtr + dataLen > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            if (vol != FsVolFlash && vol != FsVolArchive)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError pathReadErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
            if (pathReadErr != AbiError.Ok)
            {
                return (long)pathReadErr;
            }

            if (vol == FsVolFlash)
            {
                if (!FlashVolume.TryNormalizePath(rawPath, out _))
                {
                    return (long)AbiError.InvalidArg;
                }

                if (dataLen > (uint)_core.Flash.QuotaBytes)
                {
                    return (long)AbiError.StorageFull;
                }

                byte[] flashPayload;
                if (dataLen == 0u)
                {
                    flashPayload = Array.Empty<byte>();
                }
                else
                {
                    flashPayload = new byte[dataLen];
                    AbiError readErr = memory.Read(dataPtr, flashPayload, 0, (int)dataLen);
                    if (readErr != AbiError.Ok)
                    {
                        return (long)readErr;
                    }
                }

                return (long)_core.Flash.Write(rawPath, flashPayload);
            }

            AbiError commErr = CheckArchiveCommNet(_core.CurrentVessel);
            if (commErr != AbiError.Ok)
            {
                return (long)commErr;
            }

            return WriteArchiveFile(rawPath, memory, dataPtr, dataLen);
        }

        public long HandleFsDelete(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            uint vol = args.GetU32(0);
            uint pathPtr = args.GetU32(1);
            uint pathLen = args.GetU32(2);

            if (vol != FsVolFlash && vol != FsVolArchive)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError pathReadErr = ReadUtf8(memory, pathPtr, pathLen, _pathScratch, allowEmpty: false, out string rawPath);
            if (pathReadErr != AbiError.Ok)
            {
                return (long)pathReadErr;
            }

            if (vol == FsVolFlash)
            {
                return (long)_core.Flash.Delete(rawPath);
            }

            AbiError commErr = CheckArchiveCommNet(_core.CurrentVessel);
            if (commErr != AbiError.Ok)
            {
                return (long)commErr;
            }

            return DeleteArchiveFile(rawPath);
        }

        public long HandleFsList(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 3)
            {
                return (long)AbiError.InvalidArg;
            }

            uint vol = args.GetU32(0);
            uint outJsonPtr = args.GetU32(1);
            uint outCap = args.GetU32(2);

            if ((outCap > 0u && outJsonPtr == 0u) || (ulong)outJsonPtr + outCap > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            if (vol != FsVolFlash && vol != FsVolArchive)
            {
                return (long)AbiError.InvalidArg;
            }

            string json;
            if (vol == FsVolFlash)
            {
                json = _core.Flash.ListJson();
            }
            else
            {
                AbiError commErr = CheckArchiveCommNet(_core.CurrentVessel);
                if (commErr != AbiError.Ok)
                {
                    return (long)commErr;
                }

                AbiError listErr = TryBuildArchiveListJson(out json);
                if (listErr != AbiError.Ok)
                {
                    return (long)listErr;
                }
            }

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            if ((uint)jsonBytes.Length > outCap)
            {
                return (long)AbiError.BufferTooSmall;
            }

            if (jsonBytes.Length > 0)
            {
                AbiError writeErr = memory.Write(outJsonPtr, jsonBytes, 0, jsonBytes.Length);
                if (writeErr != AbiError.Ok)
                {
                    return (long)writeErr;
                }
            }

            return jsonBytes.Length;
        }

        public long HandleIpcSend(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 5)
            {
                return (long)AbiError.InvalidArg;
            }

            uint targetTagPtr = args.GetU32(0);
            uint targetTagLen = args.GetU32(1);
            uint channel = args.GetU32(2);
            uint dataPtr = args.GetU32(3);
            uint dataLen = args.GetU32(4);

            if ((dataLen > 0u && dataPtr == 0u) || (ulong)dataPtr + dataLen > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            AbiError tagErr = ReadUtf8(memory, targetTagPtr, targetTagLen, _tagScratch, allowEmpty: true, out string targetTag);
            if (tagErr != AbiError.Ok)
            {
                return (long)tagErr;
            }

            IpcRouter? router = GetIpcRouter();
            if (router == null)
            {
                return (long)AbiError.Internal;
            }

            if (dataLen > (uint)router.MaxPayloadBytes)
            {
                return (long)AbiError.InvalidArg;
            }

            byte[] payload;
            if (dataLen == 0u)
            {
                payload = Array.Empty<byte>();
            }
            else
            {
                payload = new byte[dataLen];
                AbiError readErr = memory.Read(dataPtr, payload, 0, (int)dataLen);
                if (readErr != AbiError.Ok)
                {
                    return (long)readErr;
                }
            }

            return (long)router.Send(
                _core.IpcCoreId,
                targetTag,
                channel,
                payload,
                0,
                payload.Length,
                CheckIpcVesselAccess,
                out _);
        }

        public long HandleIpcRecv(IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            if (memory == null || args.Count < 6)
            {
                return (long)AbiError.InvalidArg;
            }

            uint outSenderPtr = args.GetU32(0);
            uint outSenderCap = args.GetU32(1);
            uint outSenderLenPtr = args.GetU32(2);
            uint outChannelPtr = args.GetU32(3);
            uint outDataPtr = args.GetU32(4);
            uint outDataCap = args.GetU32(5);

            if (outSenderLenPtr == 0u || outChannelPtr == 0u)
            {
                return (long)AbiError.InvalidArg;
            }

            if ((outSenderCap > 0u && outSenderPtr == 0u) || (outDataCap > 0u && outDataPtr == 0u))
            {
                return (long)AbiError.InvalidArg;
            }

            if ((ulong)outSenderPtr + outSenderCap > uint.MaxValue ||
                (ulong)outSenderLenPtr + 4UL > uint.MaxValue ||
                (ulong)outChannelPtr + 4UL > uint.MaxValue ||
                (ulong)outDataPtr + outDataCap > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            if (SpansOverlap(outSenderLenPtr, 4u, outChannelPtr, 4u))
            {
                return (long)AbiError.InvalidArg;
            }

            IpcRouter? router = GetIpcRouter();
            if (router == null)
            {
                return (long)AbiError.Internal;
            }

            if (!router.TryPeek(_core.IpcCoreId, out IpcMessage? head) || head == null)
            {
                if (memory.Read(outSenderLenPtr, _u32Scratch, 0, 4) != AbiError.Ok ||
                    memory.Read(outChannelPtr, _u32Scratch, 0, 4) != AbiError.Ok)
                {
                    return (long)AbiError.InvalidArg;
                }

                AbiError errEmptyLen = WriteU32(memory, outSenderLenPtr, 0u);
                if (errEmptyLen != AbiError.Ok)
                {
                    return (long)errEmptyLen;
                }

                AbiError errEmptyChan = WriteU32(memory, outChannelPtr, 0u);
                if (errEmptyChan != AbiError.Ok)
                {
                    return (long)errEmptyChan;
                }

                return 0L;
            }

            byte[] senderBytes = Encoding.UTF8.GetBytes(head.SenderTag);
            byte[] headPayload = head.Payload;
            int payloadLen = headPayload.Length;

            if ((uint)senderBytes.Length > outSenderCap || (uint)payloadLen > outDataCap)
            {
                return (long)AbiError.BufferTooSmall;
            }

            uint senderWriteLen = (uint)senderBytes.Length;
            uint dataWriteLen = (uint)payloadLen;

            if ((ulong)outSenderPtr + senderWriteLen > uint.MaxValue ||
                (ulong)outDataPtr + dataWriteLen > uint.MaxValue)
            {
                return (long)AbiError.InvalidArg;
            }

            if (SpansOverlap(outSenderPtr, senderWriteLen, outDataPtr, dataWriteLen) ||
                SpansOverlap(outSenderPtr, senderWriteLen, outSenderLenPtr, 4u) ||
                SpansOverlap(outSenderPtr, senderWriteLen, outChannelPtr, 4u) ||
                SpansOverlap(outDataPtr, dataWriteLen, outSenderLenPtr, 4u) ||
                SpansOverlap(outDataPtr, dataWriteLen, outChannelPtr, 4u))
            {
                return (long)AbiError.InvalidArg;
            }

            byte[] senderScratch = EnsureIpcSenderScratch(senderBytes.Length);
            byte[] dataScratch = EnsureIpcDataScratch(Math.Max(router.MaxPayloadBytes, payloadLen));

            // Validate full writable guest spans before dequeuing so invalid pointers never lose messages.
            if (memory.Read(outSenderLenPtr, _u32Scratch, 0, 4) != AbiError.Ok ||
                memory.Read(outChannelPtr, _u32Scratch, 0, 4) != AbiError.Ok)
            {
                return (long)AbiError.InvalidArg;
            }

            if (senderBytes.Length > 0 &&
                memory.Read(outSenderPtr, senderScratch, 0, senderBytes.Length) != AbiError.Ok)
            {
                return (long)AbiError.InvalidArg;
            }

            if (payloadLen > 0 &&
                memory.Read(outDataPtr, dataScratch, 0, payloadLen) != AbiError.Ok)
            {
                return (long)AbiError.InvalidArg;
            }

            int rc = router.ReceiveInto(
                _core.IpcCoreId,
                senderScratch,
                0,
                senderBytes.Length,
                out int senderLen,
                out uint channel,
                dataScratch,
                0,
                payloadLen);

            if (rc < 0)
            {
                // Preserve queued message and leave guest output buffers unmodified.
                return rc;
            }

            if (rc == 0 && senderLen == 0)
            {
                AbiError errEmptyLen = WriteU32(memory, outSenderLenPtr, 0u);
                if (errEmptyLen != AbiError.Ok)
                {
                    return (long)errEmptyLen;
                }

                AbiError errEmptyChan = WriteU32(memory, outChannelPtr, 0u);
                if (errEmptyChan != AbiError.Ok)
                {
                    return (long)errEmptyChan;
                }

                return 0L;
            }

            if (senderLen > 0)
            {
                AbiError errSender = memory.Write(outSenderPtr, senderScratch, 0, senderLen);
                if (errSender != AbiError.Ok)
                {
                    return (long)errSender;
                }
            }

            if (rc > 0)
            {
                AbiError errData = memory.Write(outDataPtr, dataScratch, 0, rc);
                if (errData != AbiError.Ok)
                {
                    return (long)errData;
                }
            }

            AbiError errSenderLen = WriteU32(memory, outSenderLenPtr, unchecked((uint)senderLen));
            if (errSenderLen != AbiError.Ok)
            {
                return (long)errSenderLen;
            }

            AbiError errChannel = WriteU32(memory, outChannelPtr, channel);
            if (errChannel != AbiError.Ok)
            {
                return (long)errChannel;
            }

            return rc;
        }

        public static AbiError CheckArchiveCommNet(Vessel? vessel)
        {
            bool commNetEnabled = KFSWGameParameters.IsKspCommNetEnabled && KFSWGameParameters.EnforceCommNetForArchive;
            if (!commNetEnabled)
            {
                return AbiError.Ok;
            }

            return CommNetPolicy.CheckArchiveAccess(commNetEnabled, IsVesselConnectedHome(vessel));
        }

        public static bool TryListArchiveForTerminal(
            out string archiveDirectory,
            out IReadOnlyList<ArchiveEntry> entries,
            out string error,
            string? archiveDirectoryOverride = null,
            Vessel? vessel = null)
        {
            archiveDirectory = string.Empty;
            entries = Array.Empty<ArchiveEntry>();
            error = string.Empty;

            if (CheckArchiveCommNet(vessel ?? FlightGlobals.ActiveVessel) == AbiError.NoCommNet)
            {
                error = "ERR_NO_COMMNET: Archive is unreachable (no CommNet connection to KSC).";
                return false;
            }

            try
            {
                string rawDir = archiveDirectoryOverride ?? ArchiveSettings.GetArchiveDirectory();
                archiveDirectory = Path.GetFullPath(rawDir);
                if (!Directory.Exists(archiveDirectory))
                {
                    return true;
                }

                List<ArchiveEntry> list = new List<ArchiveEntry>();
                ScanArchiveEntries(
                    archiveDirectory,
                    targetResolvedPath: null,
                    list,
                    out _,
                    out _,
                    out _,
                    out _);

                list.Sort(CompareArchiveEntries);
                entries = list;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to list Archive: {ex.Message}";
                return false;
            }
        }

        public static bool TryReadArchiveForTerminal(
            string rawPath,
            out byte[] data,
            out string error,
            string? archiveDirectoryOverride = null,
            Vessel? vessel = null)
        {
            data = Array.Empty<byte>();
            error = string.Empty;

            if (CheckArchiveCommNet(vessel ?? FlightGlobals.ActiveVessel) == AbiError.NoCommNet)
            {
                error = "ERR_NO_COMMNET: Archive is unreachable (no CommNet connection to KSC).";
                return false;
            }

            try
            {
                string rawDir = archiveDirectoryOverride ?? ArchiveSettings.GetArchiveDirectory();
                if (!TryResolveAndValidateArchiveFileForRead(rawDir, rawPath, out string resolved, out AbiError resolveErr))
                {
                    error = FormatTerminalArchiveReadError(rawPath, resolveErr);
                    return false;
                }

                data = File.ReadAllBytes(resolved);
                return true;
            }
            catch (Exception ex)
            {
                AbiError mapped = MapIoException(ex, notFoundOnMissing: true);
                error = FormatTerminalArchiveReadError(rawPath, mapped);
                return false;
            }
        }

        private long ReadArchiveFile(string rawPath, IKwasmCallerMemory memory, uint outPtr, uint outCap)
        {
            if (!TryResolveAndValidateArchiveFileForRead(GetArchiveDirectory(), rawPath, out string resolved, out AbiError resolveErr))
            {
                return (long)resolveErr;
            }

            try
            {
                FileInfo info = new FileInfo(resolved);
                if (info.Length > outCap)
                {
                    return (long)AbiError.BufferTooSmall;
                }

                byte[] bytes = File.ReadAllBytes(resolved);
                if ((uint)bytes.Length > outCap)
                {
                    return (long)AbiError.BufferTooSmall;
                }

                if (bytes.Length > 0)
                {
                    AbiError writeErr = memory.Write(outPtr, bytes, 0, bytes.Length);
                    if (writeErr != AbiError.Ok)
                    {
                        return (long)writeErr;
                    }
                }

                return bytes.Length;
            }
            catch (Exception ex)
            {
                return (long)MapIoException(ex, notFoundOnMissing: true);
            }
        }

        private static bool TryResolveAndValidateArchiveFileForRead(
            string archiveDirectory,
            string rawPath,
            out string resolved,
            out AbiError error)
        {
            resolved = string.Empty;
            if (!TryResolveArchivePath(archiveDirectory, rawPath, out string archiveRoot, out resolved, out string[] segments, out error))
            {
                return false;
            }

            if (IsTempArchiveFileName(Path.GetFileName(resolved)))
            {
                error = AbiError.PermissionDenied;
                return false;
            }

            try
            {
                AbiError attrErr = CheckNoReparsePointsInArchive(archiveRoot, segments);
                if (attrErr != AbiError.Ok)
                {
                    error = attrErr;
                    return false;
                }

                if (Directory.Exists(resolved))
                {
                    error = AbiError.InvalidArg;
                    return false;
                }

                if (!File.Exists(resolved))
                {
                    error = AbiError.NotFound;
                    return false;
                }

                error = AbiError.Ok;
                return true;
            }
            catch (Exception ex)
            {
                error = MapIoException(ex, notFoundOnMissing: true);
                return false;
            }
        }

        private static string FormatTerminalArchiveReadError(string rawPath, AbiError error)
        {
            switch (error)
            {
                case AbiError.NotFound:
                    return $"Archive file not found: '{rawPath}'.";
                case AbiError.PermissionDenied:
                    return $"Access denied for archive path: '{rawPath}'.";
                case AbiError.InvalidArg:
                    return $"Invalid archive path: '{rawPath}'.";
                default:
                    return $"Failed to read archive file '{rawPath}' ({error}).";
            }
        }

        private long WriteArchiveFile(string rawPath, IKwasmCallerMemory memory, uint dataPtr, uint dataLen)
        {
            if (!TryResolveArchivePath(rawPath, out string archiveRoot, out string resolved, out string[] segments, out AbiError resolveErr))
            {
                return (long)resolveErr;
            }

            if (IsProtectedWasmPath(resolved) || IsTempArchiveFileName(Path.GetFileName(resolved)))
            {
                return (long)AbiError.PermissionDenied;
            }

            if (dataLen > (uint)MaxArchiveFileBytes)
            {
                return (long)AbiError.StorageFull;
            }

            string? tempPath = null;
            try
            {
                AbiError attrErr = CheckNoReparsePointsInArchive(archiveRoot, segments);
                if (attrErr != AbiError.Ok)
                {
                    return (long)attrErr;
                }

                if (Directory.Exists(resolved))
                {
                    return (long)AbiError.InvalidArg;
                }

                ScanArchiveEntries(
                    archiveRoot,
                    resolved,
                    entries: null,
                    out long totalBytes,
                    out int fileCount,
                    out bool foundTarget,
                    out long existingSize);

                long newTotalBytes = foundTarget
                    ? totalBytes - existingSize + (long)dataLen
                    : totalBytes + (long)dataLen;
                int newFileCount = foundTarget ? fileCount : fileCount + 1;
                if (newTotalBytes > MaxArchiveTotalBytes || newFileCount > MaxArchiveFileCount)
                {
                    return (long)AbiError.StorageFull;
                }

                byte[] payload;
                if (dataLen == 0u)
                {
                    payload = Array.Empty<byte>();
                }
                else
                {
                    payload = new byte[dataLen];
                    AbiError readErr = memory.Read(dataPtr, payload, 0, (int)dataLen);
                    if (readErr != AbiError.Ok)
                    {
                        return (long)readErr;
                    }
                }

                if (!Directory.Exists(archiveRoot))
                {
                    Directory.CreateDirectory(archiveRoot);
                }

                string? parentDir = Path.GetDirectoryName(resolved);
                if (string.IsNullOrEmpty(parentDir))
                {
                    return (long)AbiError.InvalidArg;
                }

                if (!Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                tempPath = Path.Combine(
                    parentDir,
                    ".k" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");

                using (FileStream fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    try
                    {
                        File.SetAttributes(tempPath, File.GetAttributes(tempPath) | FileAttributes.Hidden);
                    }
                    catch
                    {
                        // Best-effort hidden attribute on temp file.
                    }

                    if (payload.Length > 0)
                    {
                        fs.Write(payload, 0, payload.Length);
                    }

                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(resolved))
                {
                    try
                    {
                        File.Replace(tempPath, resolved, null, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Delete(resolved);
                        File.Move(tempPath, resolved);
                    }
                    catch (NotSupportedException)
                    {
                        File.Delete(resolved);
                        File.Move(tempPath, resolved);
                    }
                }
                else
                {
                    File.Move(tempPath, resolved);
                }

                FileAttributes resolvedAttrs = File.GetAttributes(resolved);
                if ((resolvedAttrs & FileAttributes.Hidden) != 0)
                {
                    File.SetAttributes(resolved, resolvedAttrs & ~FileAttributes.Hidden);
                }

                tempPath = null;
                return (long)AbiError.Ok;
            }
            catch (Exception ex)
            {
                return (long)MapIoException(ex, notFoundOnMissing: false);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath))
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch
                    {
                        // Best-effort temp cleanup.
                    }
                }
            }
        }

        private long DeleteArchiveFile(string rawPath)
        {
            if (!TryResolveArchivePath(rawPath, out string archiveRoot, out string resolved, out string[] segments, out AbiError resolveErr))
            {
                return (long)resolveErr;
            }

            if (IsProtectedWasmPath(resolved) || IsTempArchiveFileName(Path.GetFileName(resolved)))
            {
                return (long)AbiError.PermissionDenied;
            }

            try
            {
                AbiError attrErr = CheckNoReparsePointsInArchive(archiveRoot, segments);
                if (attrErr != AbiError.Ok)
                {
                    return (long)attrErr;
                }

                if (Directory.Exists(resolved))
                {
                    return (long)AbiError.InvalidArg;
                }

                if (!File.Exists(resolved))
                {
                    return (long)AbiError.NotFound;
                }

                File.Delete(resolved);
                return (long)AbiError.Ok;
            }
            catch (Exception ex)
            {
                return (long)MapIoException(ex, notFoundOnMissing: true);
            }
        }

        private AbiError TryBuildArchiveListJson(out string json)
        {
            json = "[]";
            try
            {
                string archiveRoot = Path.GetFullPath(GetArchiveDirectory());
                if (!Directory.Exists(archiveRoot))
                {
                    return AbiError.Ok;
                }

                List<ArchiveEntry> entries = new List<ArchiveEntry>();
                ScanArchiveEntries(
                    archiveRoot,
                    targetResolvedPath: null,
                    entries,
                    out _,
                    out _,
                    out _,
                    out _);

                entries.Sort(CompareArchiveEntries);

                StringBuilder sb = new StringBuilder(64 + entries.Count * 32);
                sb.Append('[');
                for (int i = 0; i < entries.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append("{\"name\":");
                    AppendJsonEscapedString(sb, entries[i].Name);
                    sb.Append(",\"size\":");
                    sb.Append(entries[i].Size.ToString(CultureInfo.InvariantCulture));
                    sb.Append('}');
                }

                sb.Append(']');
                json = sb.ToString();
                return AbiError.Ok;
            }
            catch (Exception ex)
            {
                return MapIoException(ex, notFoundOnMissing: false);
            }
        }

        private static void ScanArchiveEntries(
            string archiveRoot,
            string? targetResolvedPath,
            List<ArchiveEntry>? entries,
            out long totalBytes,
            out int fileCount,
            out bool foundTarget,
            out long targetExistingSize)
        {
            totalBytes = 0L;
            fileCount = 0;
            foundTarget = false;
            targetExistingSize = 0L;

            if (!Directory.Exists(archiveRoot))
            {
                return;
            }

            string archiveRootWithSep = EnsureTrailingSeparator(archiveRoot);
            Stack<string> pendingDirs = new Stack<string>();
            HashSet<string> visitedDirs = new HashSet<string>(
                Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            pendingDirs.Push(archiveRoot);
            visitedDirs.Add(archiveRoot);

            while (pendingDirs.Count > 0)
            {
                string dir = pendingDirs.Pop();

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(dir);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }

                for (int i = 0; i < subDirs.Length; i++)
                {
                    string fullSubDir = Path.GetFullPath(subDirs[i]);
                    if (!fullSubDir.StartsWith(archiveRootWithSep, ArchivePathComparison))
                    {
                        continue;
                    }

                    FileAttributes dirAttrs;
                    try
                    {
                        dirAttrs = File.GetAttributes(fullSubDir);
                    }
                    catch
                    {
                        continue;
                    }

                    if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (entries != null && (dirAttrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    if (visitedDirs.Add(fullSubDir))
                    {
                        pendingDirs.Push(fullSubDir);
                    }
                }

                string[] files;
                try
                {
                    files = Directory.GetFiles(dir);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (IOException)
                {
                    continue;
                }

                for (int i = 0; i < files.Length; i++)
                {
                    string fullFile = Path.GetFullPath(files[i]);
                    if (!fullFile.StartsWith(archiveRootWithSep, ArchivePathComparison))
                    {
                        continue;
                    }

                    string fileName = Path.GetFileName(fullFile);

                    try
                    {
                        FileInfo fi = new FileInfo(fullFile);
                        if (!fi.Exists)
                        {
                            continue;
                        }

                        FileAttributes attrs = fi.Attributes;
                        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        {
                            continue;
                        }

                        bool isHidden = (attrs & FileAttributes.Hidden) != 0;
                        bool isSystem = (attrs & FileAttributes.System) != 0;
                        bool isTemp = IsTempArchiveFileName(fileName);
                        bool includeForQuota = !(isTemp && isHidden);
                        bool includeForListing = !isHidden && !isSystem && !isTemp;

                        if (!includeForQuota && (entries == null || !includeForListing))
                        {
                            continue;
                        }

                        long len = fi.Length;
                        if (includeForQuota)
                        {
                            totalBytes += len;
                            fileCount++;

                            if (targetResolvedPath != null &&
                                string.Equals(fullFile, targetResolvedPath, ArchivePathComparison))
                            {
                                foundTarget = true;
                                targetExistingSize = len;
                            }
                        }

                        if (entries != null && includeForListing)
                        {
                            string rel = fullFile.Substring(archiveRootWithSep.Length).Replace('\\', '/');
                            entries.Add(new ArchiveEntry(rel, len));
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Skip inaccessible entries.
                    }
                    catch (IOException)
                    {
                        // Skip disappearing/locked entries.
                    }
                }
            }
        }

        private bool TryResolveArchivePath(
            string rawPath,
            out string archiveRoot,
            out string resolved,
            out string[] segments,
            out AbiError error)
        {
            return TryResolveArchivePath(GetArchiveDirectory(), rawPath, out archiveRoot, out resolved, out segments, out error);
        }

        private static bool TryResolveArchivePath(
            string archiveDirectory,
            string rawPath,
            out string archiveRoot,
            out string resolved,
            out string[] segments,
            out AbiError error)
        {
            archiveRoot = string.Empty;
            resolved = string.Empty;
            segments = Array.Empty<string>();

            if (!FlashVolume.TryNormalizePath(rawPath, out string normalized))
            {
                error = AbiError.InvalidArg;
                return false;
            }

            if (string.IsNullOrEmpty(normalized) ||
                normalized.IndexOf('\\') >= 0 ||
                normalized.IndexOf(':') >= 0)
            {
                error = AbiError.InvalidArg;
                return false;
            }

            try
            {
                archiveRoot = Path.GetFullPath(archiveDirectory);
                string archiveRootWithSep = EnsureTrailingSeparator(archiveRoot);
                string relativeNative = normalized.Replace('/', Path.DirectorySeparatorChar);
                resolved = Path.GetFullPath(Path.Combine(archiveRoot, relativeNative));

                if (!resolved.StartsWith(archiveRootWithSep, ArchivePathComparison))
                {
                    error = AbiError.PermissionDenied;
                    return false;
                }

                segments = normalized.Split('/');
                for (int i = 0; i < segments.Length; i++)
                {
                    if (segments[i].Length == 0 || segments[i] == "." || segments[i] == "..")
                    {
                        error = AbiError.InvalidArg;
                        return false;
                    }
                }

                error = AbiError.Ok;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = AbiError.PermissionDenied;
                return false;
            }
            catch (SecurityException)
            {
                error = AbiError.PermissionDenied;
                return false;
            }
            catch (Exception)
            {
                error = AbiError.InvalidArg;
                return false;
            }
        }

        private static AbiError CheckNoReparsePointsInArchive(string archiveRoot, string[] segments)
        {
            string current = archiveRoot;
            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                bool isLeaf = i == segments.Length - 1;

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(current);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return AbiError.PermissionDenied;
                }

                bool isDirectory = (attrs & FileAttributes.Directory) != 0;
                if (!isLeaf && !isDirectory)
                {
                    return AbiError.InvalidArg;
                }

                if (isLeaf && isDirectory)
                {
                    return AbiError.InvalidArg;
                }
            }

            return AbiError.Ok;
        }

        private static bool IsProtectedWasmPath(string fullPath)
        {
            return string.Equals(Path.GetExtension(fullPath), ".wasm", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTempArchiveFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) ||
                fileName.Length != 14 ||
                !fileName.StartsWith(".k", StringComparison.OrdinalIgnoreCase) ||
                !fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            for (int i = 2; i < 10; i++)
            {
                char c = fileName[i];
                bool isHex = (c >= '0' && c <= '9') ||
                             (c >= 'a' && c <= 'f') ||
                             (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool SpansOverlap(uint ptrA, uint lenA, uint ptrB, uint lenB)
        {
            if (lenA == 0u || lenB == 0u)
            {
                return false;
            }

            ulong startA = ptrA;
            ulong endA = startA + lenA;
            ulong startB = ptrB;
            ulong endB = startB + lenB;
            return startA < endB && startB < endA;
        }

        private byte[] EnsureIpcSenderScratch(int minBytes)
        {
            if (minBytes > _ipcSenderScratch.Length)
            {
                _ipcSenderScratch = new byte[minBytes];
            }

            return _ipcSenderScratch;
        }

        private byte[] EnsureIpcDataScratch(int minBytes)
        {
            if (minBytes > _ipcDataScratch.Length)
            {
                _ipcDataScratch = new byte[minBytes];
            }

            return _ipcDataScratch;
        }

        private string GetArchiveDirectory()
        {
            return _archiveDirectoryProvider != null
                ? _archiveDirectoryProvider()
                : ArchiveSettings.GetArchiveDirectory();
        }

        private IpcRouter? GetIpcRouter()
        {
            return _ipcRouterOverride ?? KFSWExecutive.Instance?.IpcRouter;
        }

        private static AbiError ReadUtf8(
            IKwasmCallerMemory memory,
            uint ptr,
            uint len,
            byte[] scratch,
            bool allowEmpty,
            out string result)
        {
            if (len == 0u)
            {
                result = string.Empty;
                return allowEmpty ? AbiError.Ok : AbiError.InvalidArg;
            }

            if (ptr == 0u || len > (uint)scratch.Length || (ulong)ptr + len > uint.MaxValue)
            {
                result = string.Empty;
                return AbiError.InvalidArg;
            }

            AbiError readErr = memory.Read(ptr, scratch, 0, (int)len);
            if (readErr != AbiError.Ok)
            {
                result = string.Empty;
                return readErr;
            }

            try
            {
                result = Utf8Strict.GetString(scratch, 0, (int)len);
                return AbiError.Ok;
            }
            catch (DecoderFallbackException)
            {
                result = string.Empty;
                return AbiError.InvalidArg;
            }
        }

        private AbiError WriteU32(IKwasmCallerMemory memory, uint guestPtr, uint value)
        {
            _u32Scratch[0] = (byte)value;
            _u32Scratch[1] = (byte)(value >> 8);
            _u32Scratch[2] = (byte)(value >> 16);
            _u32Scratch[3] = (byte)(value >> 24);
            return memory.Write(guestPtr, _u32Scratch, 0, 4);
        }

        private static AbiError MapIoException(Exception ex, bool notFoundOnMissing)
        {
            if (ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return AbiError.PermissionDenied;
            }

            if (ex is PathTooLongException || ex is ArgumentException || ex is NotSupportedException)
            {
                return AbiError.InvalidArg;
            }

            if (ex is FileNotFoundException || (notFoundOnMissing && ex is DirectoryNotFoundException))
            {
                return AbiError.NotFound;
            }

            if (ex is IOException ioEx &&
                (ioEx.HResult == HResultErrorDiskFull || ioEx.HResult == HResultErrorHandleDiskFull))
            {
                return AbiError.StorageFull;
            }

            return AbiError.Internal;
        }

        private static string EnsureTrailingSeparator(string fullPath)
        {
            if (fullPath.Length == 0)
            {
                return fullPath;
            }

            char last = fullPath[fullPath.Length - 1];
            if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
            {
                return fullPath;
            }

            return fullPath + Path.DirectorySeparatorChar;
        }

        private static void AppendJsonEscapedString(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    default:
                        if (ch < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(ch);
                        }

                        break;
                }
            }

            sb.Append('"');
        }

        private AbiError CheckIpcVesselAccess(Guid srcId, Guid dstId)
        {
            if (srcId == Guid.Empty || dstId == Guid.Empty)
            {
                return AbiError.NotFound;
            }

            if (srcId == dstId)
            {
                return AbiError.Ok;
            }

            bool hasIpcRadio = (_core.EffectiveCapabilities & KfswCapabilities.IpcRadio) != 0;
            if (!hasIpcRadio)
            {
                return AbiError.CapabilityUnsupported;
            }

            Vessel? vesselA = FindVessel(srcId);
            Vessel? vesselB = FindVessel(dstId);
            if (vesselA == null || vesselB == null || !vesselA.loaded || !vesselB.loaded)
            {
                return AbiError.NotFound;
            }

            bool commNetEnabled = KFSWGameParameters.IsKspCommNetEnabled && KFSWGameParameters.EnforceCommNetForRadioIpc;
            bool sourceConnectedHome = commNetEnabled && IsVesselConnectedHome(vesselA);
            bool targetConnectedHome = commNetEnabled && IsVesselConnectedHome(vesselB);
            // Note: HasCommNetLink accepts both direct and multi-hop relay CommNet paths.
            bool hasCommNetLink = commNetEnabled && HasCommNetLink(vesselA, vesselB);

            return CommNetPolicy.CheckIpcSend(
                isSameVessel: false,
                hasIpcRadioCapability: hasIpcRadio,
                commNetEnabled: commNetEnabled,
                sourceConnectedHome: sourceConnectedHome,
                targetConnectedHome: targetConnectedHome,
                hasDirectLink: hasCommNetLink);
        }

        private static bool IsVesselConnectedHome(Vessel? vessel)
        {
            if (vessel == null || vessel.connection == null)
            {
                return false;
            }

            return vessel.connection.IsConnectedHome;
        }

        /// <summary>
        /// Returns <c>true</c> if CommNet reports an active link (including multi-hop relay paths via
        /// <c>CommNetwork.AreConnected</c> or <c>CommNetwork.FindPath</c>) between <paramref name="vesselA"/>
        /// and <paramref name="vesselB"/>.
        /// </summary>
        private bool HasCommNetLink(Vessel vesselA, Vessel vesselB)
        {
            if (s_commNetReflectionError != null)
            {
                LogCommNetWarningOnce(s_commNetReflectionError);
            }

            if (s_areConnected == null && s_findPath == null)
            {
                return false;
            }

            try
            {
                CommNetNetwork? network = CommNetNetwork.Instance;
                CommNetwork? commNet = network != null ? network.CommNet : null;
                CommNode? nodeA = vesselA.connection != null ? vesselA.connection.Comm : null;
                CommNode? nodeB = vesselB.connection != null ? vesselB.connection.Comm : null;
                if (commNet == null || nodeA == null || nodeB == null)
                {
                    return false;
                }

                if (s_areConnected != null && s_areConnected(commNet, nodeA, nodeB))
                {
                    return true;
                }

                if (s_findPath != null)
                {
                    CommPath path = _commPathScratch ??= new CommPath();
                    path.Clear();
                    try
                    {
                        if (s_findPath(commNet, nodeA, path, nodeB))
                        {
                            return path.Count > 0 || ReferenceEquals(nodeA, nodeB);
                        }
                    }
                    finally
                    {
                        path.Clear();
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                LogCommNetWarningOnce($"CommNet link check failed: {ex.Message}");
                return false;
            }
        }

        private void LogCommNetWarningOnce(string message)
        {
            if (_loggedCommNetReflectionWarn)
            {
                return;
            }

            _loggedCommNetReflectionWarn = true;
            _core.LogBuffer.Add(LogLevel.Warn, message, _core.CurrentMet);
            UnityEngine.Debug.LogWarning("[kFSW] StorageAndIpcService: " + message);
        }

        private static TDelegate? TryCreateCommNetDelegate<TDelegate>(
            string methodName,
            Type[] paramTypes,
            out string? mismatchWarning)
            where TDelegate : Delegate
        {
            mismatchWarning = null;
            MethodInfo? method = typeof(CommNetwork).GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                paramTypes,
                null);
            if (method == null)
            {
                return null;
            }

            try
            {
                if (Delegate.CreateDelegate(typeof(TDelegate), null, method, throwOnBindFailure: false) is TDelegate bound)
                {
                    return bound;
                }

                mismatchWarning = $"CommNetwork.{methodName} signature mismatch (return type={method.ReturnType.Name}).";
                return null;
            }
            catch (Exception ex)
            {
                mismatchWarning = $"CommNetwork.{methodName} delegate binding failed: {ex.Message}";
                return null;
            }
        }

        private static Vessel? FindVessel(Guid id)
        {
            List<Vessel>? vessels = FlightGlobals.Vessels;
            if (vessels == null)
            {
                return null;
            }

            for (int i = 0; i < vessels.Count; i++)
            {
                Vessel v = vessels[i];
                if (v != null && v.id == id)
                {
                    return v;
                }
            }

            return null;
        }

        private static int CompareArchiveEntries(ArchiveEntry left, ArchiveEntry right)
        {
            return string.CompareOrdinal(left.Name, right.Name);
        }

        public readonly struct ArchiveEntry
        {
            public readonly string Name;
            public readonly long Size;

            public ArchiveEntry(string name, long size)
            {
                Name = name;
                Size = size;
            }
        }
    }
}
