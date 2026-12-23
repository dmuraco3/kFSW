using System;
using System.Collections.Generic;
using System.Text;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Immutable-view inter-CPU message queued by <see cref="IpcRouter"/>.
    /// </summary>
    public sealed class IpcMessage
    {
        private readonly byte[] _payload;

        public IpcMessage(string senderTag, uint channel, byte[] payload)
            : this(senderTag, channel, payload ?? throw new ArgumentNullException(nameof(payload)), takeOwnership: false)
        {
        }

        internal IpcMessage(string senderTag, uint channel, byte[] payload, bool takeOwnership)
        {
            if (payload == null)
            {
                throw new ArgumentNullException(nameof(payload));
            }

            SenderTag = senderTag ?? throw new ArgumentNullException(nameof(senderTag));
            Channel = channel;
            _payload = takeOwnership ? payload : CloneBytes(payload);
        }

        public string SenderTag { get; }

        public uint Channel { get; }

        /// <summary>
        /// Defensive copy of the message payload bytes.
        /// </summary>
        public byte[] Payload => CloneBytes(_payload);

        internal byte[] PayloadUnsafe => _payload;

        private static byte[] CloneBytes(byte[] source)
        {
            if (source.Length == 0)
            {
                return Array.Empty<byte>();
            }

            byte[] copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }
    }

    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>) bounded inter-CPU message router supporting
    /// same-vessel wired delivery, cross-vessel CommNet-gated radio delivery, targeted and
    /// broadcast addressing, and non-destructive receive on <see cref="AbiError.BufferTooSmall"/>.
    /// </summary>
    public sealed class IpcRouter
    {
        public const int DefaultMaxQueueDepth = 64;
        public const int DefaultMaxPayloadBytes = 16 * 1024;
        public const int MaxTagBytes = 64;

        private sealed class EndpointState
        {
            public readonly ulong CoreId;
            public Guid VesselId;
            public string CpuTag;
            public bool Enabled;
            public readonly Queue<IpcMessage> Queue = new Queue<IpcMessage>();

            public EndpointState(ulong coreId, Guid vesselId, string cpuTag, bool enabled)
            {
                CoreId = coreId;
                VesselId = vesselId;
                CpuTag = cpuTag;
                Enabled = enabled;
            }
        }

        private readonly struct CandidateTarget
        {
            public readonly ulong CoreId;
            public readonly Guid VesselId;

            public CandidateTarget(ulong coreId, Guid vesselId)
            {
                CoreId = coreId;
                VesselId = vesselId;
            }
        }

        private readonly object _gate = new object();
        private readonly Dictionary<ulong, EndpointState> _endpoints = new Dictionary<ulong, EndpointState>();

        public IpcRouter(int maxQueueDepth = DefaultMaxQueueDepth, int maxPayloadBytes = DefaultMaxPayloadBytes)
        {
            if (maxQueueDepth <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxQueueDepth), "Max queue depth must be positive.");
            }

            if (maxPayloadBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes), "Max payload bytes must be non-negative.");
            }

            MaxQueueDepth = maxQueueDepth;
            MaxPayloadBytes = maxPayloadBytes;
        }

        public int MaxQueueDepth { get; }

        public int MaxPayloadBytes { get; }

        public void RegisterCore(ulong coreId, Guid vesselId, string? cpuTag, bool enabled = true)
        {
            string normalizedTag = NormalizeStoredTag(cpuTag);
            lock (_gate)
            {
                if (_endpoints.TryGetValue(coreId, out EndpointState? existing))
                {
                    existing.VesselId = vesselId;
                    existing.CpuTag = normalizedTag;
                    existing.Enabled = enabled;
                }
                else
                {
                    _endpoints.Add(coreId, new EndpointState(coreId, vesselId, normalizedTag, enabled));
                }
            }
        }

        public void UpdateCore(ulong coreId, Guid vesselId, string? cpuTag, bool enabled)
        {
            string normalizedTag = NormalizeStoredTag(cpuTag);
            lock (_gate)
            {
                if (_endpoints.TryGetValue(coreId, out EndpointState? existing))
                {
                    existing.VesselId = vesselId;
                    existing.CpuTag = normalizedTag;
                    existing.Enabled = enabled;
                }
            }
        }

        public void UnregisterCore(ulong coreId)
        {
            lock (_gate)
            {
                _endpoints.Remove(coreId);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _endpoints.Clear();
            }
        }

        public int GetQueuedCount(ulong coreId)
        {
            lock (_gate)
            {
                return _endpoints.TryGetValue(coreId, out EndpointState? existing)
                    ? existing.Queue.Count
                    : 0;
            }
        }

        public AbiError Send(
            ulong senderCoreId,
            string? targetTag,
            uint channel,
            byte[] payload,
            Func<Guid, Guid, bool>? canReachVessel = null)
        {
            if (payload == null)
            {
                return AbiError.InvalidArg;
            }

            return Send(senderCoreId, targetTag, channel, payload, 0, payload.Length, canReachVessel);
        }

        public AbiError Send(
            ulong senderCoreId,
            string? targetTag,
            uint channel,
            byte[] payload,
            int offset,
            int length,
            Func<Guid, Guid, bool>? canReachVessel = null)
        {
            Func<Guid, Guid, AbiError>? checkVesselAccess = canReachVessel == null
                ? null
                : (src, dst) => canReachVessel(src, dst) ? AbiError.Ok : AbiError.NotFound;

            return Send(senderCoreId, targetTag, channel, payload, offset, length, checkVesselAccess, out _);
        }

        public AbiError Send(
            ulong senderCoreId,
            string? targetTag,
            uint channel,
            byte[] payload,
            int offset,
            int length,
            Func<Guid, Guid, AbiError>? checkVesselAccess,
            out int deliveredCount)
        {
            deliveredCount = 0;
            if (payload == null ||
                offset < 0 ||
                length < 0 ||
                offset > payload.Length - length ||
                length > MaxPayloadBytes)
            {
                return AbiError.InvalidArg;
            }

            Guid senderVesselId;
            string senderTag;
            lock (_gate)
            {
                if (!_endpoints.TryGetValue(senderCoreId, out EndpointState? sender) || !sender.Enabled)
                {
                    return AbiError.InvalidArg;
                }

                senderVesselId = sender.VesselId;
                senderTag = sender.CpuTag.Length > 0 ? sender.CpuTag : $"cpu_{senderCoreId}";
            }

            return SendCore(
                senderCoreId,
                senderVesselId,
                senderTag,
                requireRegisteredSender: true,
                targetTag,
                channel,
                payload,
                offset,
                length,
                checkVesselAccess,
                out deliveredCount);
        }

        public AbiError Send(
            ulong senderId,
            Guid senderVesselId,
            string? senderTag,
            string? targetTag,
            byte[] payload,
            int payloadLength,
            Func<Guid, Guid, AbiError>? checkVesselAccess,
            out int deliveredCount)
        {
            deliveredCount = 0;
            if (payload == null ||
                payloadLength < 0 ||
                payloadLength > payload.Length ||
                payloadLength > MaxPayloadBytes)
            {
                return AbiError.InvalidArg;
            }

            lock (_gate)
            {
                if (_endpoints.TryGetValue(senderId, out EndpointState? registeredSender) && !registeredSender.Enabled)
                {
                    return AbiError.InvalidArg;
                }
            }

            string normalizedSenderTag = NormalizeStoredTag(senderTag);
            if (normalizedSenderTag.Length == 0)
            {
                normalizedSenderTag = $"cpu_{senderId}";
            }

            return SendCore(
                senderId,
                senderVesselId,
                normalizedSenderTag,
                requireRegisteredSender: false,
                targetTag,
                0u,
                payload,
                0,
                payloadLength,
                checkVesselAccess,
                out deliveredCount);
        }

        private AbiError SendCore(
            ulong senderCoreId,
            Guid senderVesselId,
            string senderTag,
            bool requireRegisteredSender,
            string? targetTag,
            uint channel,
            byte[] payload,
            int offset,
            int length,
            Func<Guid, Guid, AbiError>? checkVesselAccess,
            out int deliveredCount)
        {
            deliveredCount = 0;

            if (targetTag != null && ContainsInvalidTagChars(targetTag))
            {
                return AbiError.InvalidArg;
            }

            string trimmedTarget = targetTag == null ? string.Empty : targetTag.Trim();
            if (Encoding.UTF8.GetByteCount(trimmedTarget) > MaxTagBytes)
            {
                return AbiError.InvalidArg;
            }

            bool isBroadcast = trimmedTarget.Length == 0;
            List<CandidateTarget> candidates;

            lock (_gate)
            {
                if (_endpoints.TryGetValue(senderCoreId, out EndpointState? sender))
                {
                    if (!sender.Enabled)
                    {
                        return AbiError.InvalidArg;
                    }
                }
                else if (requireRegisteredSender)
                {
                    return AbiError.InvalidArg;
                }

                candidates = new List<CandidateTarget>(_endpoints.Count);

                foreach (KeyValuePair<ulong, EndpointState> kvp in _endpoints)
                {
                    EndpointState candidate = kvp.Value;
                    if (candidate.CoreId == senderCoreId || !candidate.Enabled)
                    {
                        continue;
                    }

                    if (!isBroadcast && !string.Equals(candidate.CpuTag, trimmedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    candidates.Add(new CandidateTarget(candidate.CoreId, candidate.VesselId));
                }
            }

            if (candidates.Count == 0)
            {
                return AbiError.NotFound;
            }

            candidates.Sort((a, b) => a.CoreId.CompareTo(b.CoreId));

            List<ulong> reachableTargets = new List<ulong>(candidates.Count);
            AbiError bestBlockedError = AbiError.Ok;
            for (int i = 0; i < candidates.Count; i++)
            {
                CandidateTarget candidate = candidates[i];
                bool sameVessel = senderVesselId != Guid.Empty && candidate.VesselId == senderVesselId;
                if (sameVessel)
                {
                    reachableTargets.Add(candidate.CoreId);
                    continue;
                }

                AbiError access = checkVesselAccess != null
                    ? checkVesselAccess(senderVesselId, candidate.VesselId)
                    : AbiError.NotFound;
                if (access == AbiError.Ok)
                {
                    reachableTargets.Add(candidate.CoreId);
                }
                else
                {
                    bestBlockedError = SelectHigherPriorityBlockedError(bestBlockedError, access);
                }
            }

            if (reachableTargets.Count == 0)
            {
                return bestBlockedError != AbiError.Ok ? bestBlockedError : AbiError.NotFound;
            }

            int delivered = 0;
            int fullCount = 0;

            lock (_gate)
            {
                if (_endpoints.TryGetValue(senderCoreId, out EndpointState? sender))
                {
                    if (!sender.Enabled)
                    {
                        return AbiError.InvalidArg;
                    }
                }
                else if (requireRegisteredSender)
                {
                    return AbiError.InvalidArg;
                }

                for (int i = 0; i < reachableTargets.Count; i++)
                {
                    ulong targetId = reachableTargets[i];
                    if (!_endpoints.TryGetValue(targetId, out EndpointState? recipient) || !recipient.Enabled)
                    {
                        continue;
                    }

                    if (recipient.Queue.Count >= MaxQueueDepth)
                    {
                        fullCount++;
                        continue;
                    }

                    byte[] copy;
                    if (length == 0)
                    {
                        copy = Array.Empty<byte>();
                    }
                    else
                    {
                        copy = new byte[length];
                        Buffer.BlockCopy(payload, offset, copy, 0, length);
                    }

                    recipient.Queue.Enqueue(new IpcMessage(senderTag, channel, copy, takeOwnership: true));
                    delivered++;
                }
            }

            deliveredCount = delivered;

            if (delivered == 0 && fullCount > 0)
            {
                return AbiError.StorageFull;
            }

            if (delivered == 0)
            {
                return bestBlockedError != AbiError.Ok ? bestBlockedError : AbiError.NotFound;
            }

            return AbiError.Ok;
        }

        private static AbiError SelectHigherPriorityBlockedError(AbiError current, AbiError candidate)
        {
            if (current == AbiError.Ok)
            {
                return candidate;
            }

            return GetBlockedErrorPriority(candidate) > GetBlockedErrorPriority(current)
                ? candidate
                : current;
        }

        private static int GetBlockedErrorPriority(AbiError error)
        {
            switch (error)
            {
                case AbiError.CapabilityUnsupported:
                    return 4;
                case AbiError.NoCommNet:
                    return 3;
                case AbiError.NotFound:
                    return 1;
                case AbiError.Ok:
                    return 0;
                default:
                    return 2;
            }
        }

        public bool TryPeek(ulong receiverCoreId, out IpcMessage? message)
        {
            lock (_gate)
            {
                if (_endpoints.TryGetValue(receiverCoreId, out EndpointState? endpoint) && endpoint.Queue.Count > 0)
                {
                    message = endpoint.Queue.Peek();
                    return true;
                }

                message = null;
                return false;
            }
        }

        public bool TryDequeue(ulong receiverCoreId, out IpcMessage? message)
        {
            lock (_gate)
            {
                if (_endpoints.TryGetValue(receiverCoreId, out EndpointState? endpoint) && endpoint.Queue.Count > 0)
                {
                    message = endpoint.Queue.Dequeue();
                    return true;
                }

                message = null;
                return false;
            }
        }

        public int ReceiveInto(
            ulong receiverCoreId,
            byte[] senderBuffer,
            int senderOffset,
            int senderCap,
            out int senderLen,
            out uint channel,
            byte[] dataBuffer,
            int dataOffset,
            int dataCap)
        {
            if (senderBuffer == null ||
                dataBuffer == null ||
                senderOffset < 0 ||
                senderCap < 0 ||
                senderOffset > senderBuffer.Length - senderCap ||
                dataOffset < 0 ||
                dataCap < 0 ||
                dataOffset > dataBuffer.Length - dataCap)
            {
                senderLen = 0;
                channel = 0;
                return (int)AbiError.InvalidArg;
            }

            lock (_gate)
            {
                if (!_endpoints.TryGetValue(receiverCoreId, out EndpointState? endpoint) || endpoint.Queue.Count == 0)
                {
                    senderLen = 0;
                    channel = 0;
                    return 0;
                }

                IpcMessage head = endpoint.Queue.Peek();
                byte[] senderBytes = Encoding.UTF8.GetBytes(head.SenderTag);
                byte[] payloadBytes = head.PayloadUnsafe;

                if (senderBytes.Length > senderCap || payloadBytes.Length > dataCap)
                {
                    senderLen = 0;
                    channel = 0;
                    return (int)AbiError.BufferTooSmall;
                }

                endpoint.Queue.Dequeue();

                if (senderBytes.Length > 0)
                {
                    Buffer.BlockCopy(senderBytes, 0, senderBuffer, senderOffset, senderBytes.Length);
                }

                if (payloadBytes.Length > 0)
                {
                    Buffer.BlockCopy(payloadBytes, 0, dataBuffer, dataOffset, payloadBytes.Length);
                }

                senderLen = senderBytes.Length;
                channel = head.Channel;
                return payloadBytes.Length;
            }
        }

        private static bool ContainsInvalidTagChars(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch < 0x20 || ch == 0x7F || char.IsControl(ch) ||
                    ch == '{' || ch == '}' || ch == '=')
                {
                    return true;
                }

                if (ch == '/' && i + 1 < value.Length && value[i + 1] == '/')
                {
                    return true;
                }
            }

            return false;
        }

        internal static string NormalizeStoredTag(string? rawTag)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                return string.Empty;
            }

            string trimmed = rawTag!.Trim();
            StringBuilder? filtered = null;
            bool prevSlash = false;

            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                bool invalid = ch < 0x20 || ch == 0x7F || char.IsControl(ch) ||
                               ch == '{' || ch == '}' || ch == '=';
                bool collapseSlash = ch == '/' && prevSlash;

                if (invalid || collapseSlash)
                {
                    if (filtered == null)
                    {
                        filtered = new StringBuilder(trimmed.Length);
                        filtered.Append(trimmed, 0, i);
                    }
                }
                else
                {
                    if (filtered != null)
                    {
                        filtered.Append(ch);
                    }

                    prevSlash = ch == '/';
                }
            }

            string cleaned = (filtered != null ? filtered.ToString() : trimmed).Trim();
            if (cleaned.Length == 0 || Encoding.UTF8.GetByteCount(cleaned) <= MaxTagBytes)
            {
                return cleaned;
            }

            // Truncate cleanly on UTF-16 codepoint/surrogate boundaries to fit MaxTagBytes.
            char[] chars = cleaned.ToCharArray();
            int charLen = chars.Length;
            while (charLen > 0)
            {
                if (char.IsLowSurrogate(chars[charLen - 1]) && charLen >= 2 && char.IsHighSurrogate(chars[charLen - 2]))
                {
                    if (Encoding.UTF8.GetByteCount(chars, 0, charLen) <= MaxTagBytes)
                    {
                        break;
                    }

                    charLen -= 2;
                }
                else
                {
                    if (Encoding.UTF8.GetByteCount(chars, 0, charLen) <= MaxTagBytes)
                    {
                        break;
                    }

                    charLen--;
                }
            }

            return new string(chars, 0, charLen).TrimEnd();
        }
    }
}
