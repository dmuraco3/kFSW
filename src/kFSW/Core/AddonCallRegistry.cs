using System;
using System.Collections.Generic;
using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Callback invoked by <see cref="AddonCallRegistry.Dispatch"/> for a registered AddOn ID.
    /// <paramref name="input"/> and <paramref name="output"/> are reused scratch buffers valid only
    /// during the synchronous callback invocation; handlers must not retain references to them.
    /// Should return <c>0</c> (<see cref="AbiError.Ok"/>) or <paramref name="bytesWritten"/> on success,
    /// or a negative <see cref="AbiError"/> code on failure.
    /// </summary>
    public delegate int AddonCallHandler(
        object context,
        uint addonId,
        uint opId,
        byte[] input,
        int inputLength,
        byte[] output,
        int outputCapacity,
        out int bytesWritten);

    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>, Unity-free) thread-safe extension registry
    /// backing <c>host_addon_call</c>.
    /// </summary>
    public sealed class AddonCallRegistry
    {
        public const int MaxPayloadBytes = KwasmAbiConstants.ScratchSize;

        private sealed class Entry
        {
            public readonly string Name;
            public readonly AddonCallHandler Handler;

            public Entry(string name, AddonCallHandler handler)
            {
                Name = name;
                Handler = handler;
            }
        }

        private readonly object _lock = new object();
        private readonly Dictionary<uint, Entry> _entries = new Dictionary<uint, Entry>();

        /// <summary>
        /// Number of currently registered AddOn handlers.
        /// </summary>
        public int RegisteredCount
        {
            get
            {
                lock (_lock)
                {
                    return _entries.Count;
                }
            }
        }

        /// <summary>
        /// Registers or replaces a handler for <paramref name="addonId"/> (any <c>uint</c> ID is allowed).
        /// Returns <c>false</c> when <paramref name="handler"/> is <c>null</c>.
        /// </summary>
        public bool Register(uint addonId, string? name, AddonCallHandler handler)
        {
            if (handler == null)
            {
                return false;
            }

            string safeName = string.IsNullOrWhiteSpace(name) ? $"addon_{addonId}" : name!.Trim();
            lock (_lock)
            {
                _entries[addonId] = new Entry(safeName, handler);
            }

            return true;
        }

        /// <summary>
        /// Unregisters the handler for <paramref name="addonId"/>.
        /// </summary>
        public bool Unregister(uint addonId)
        {
            lock (_lock)
            {
                return _entries.Remove(addonId);
            }
        }

        /// <summary>
        /// Returns <c>true</c> if a handler is registered for <paramref name="addonId"/>.
        /// </summary>
        public bool IsRegistered(uint addonId)
        {
            lock (_lock)
            {
                return _entries.ContainsKey(addonId);
            }
        }

        /// <summary>
        /// Looks up the registered display name for <paramref name="addonId"/>.
        /// </summary>
        public bool TryGetName(uint addonId, out string name)
        {
            lock (_lock)
            {
                if (_entries.TryGetValue(addonId, out Entry? entry))
                {
                    name = entry.Name;
                    return true;
                }
            }

            name = string.Empty;
            return false;
        }

        /// <summary>
        /// Removes all registered AddOn handlers.
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
            }
        }

        /// <summary>
        /// Validates payload bounds and invokes the registered handler for <paramref name="addonId"/>
        /// outside the registry lock.
        /// </summary>
        public int Dispatch(
            object? context,
            uint addonId,
            uint opId,
            byte[]? input,
            int inputLength,
            byte[]? output,
            int outputCapacity,
            out int bytesWritten)
        {
            bytesWritten = 0;

            if (inputLength < 0 ||
                inputLength > MaxPayloadBytes ||
                outputCapacity < 0 ||
                outputCapacity > MaxPayloadBytes)
            {
                return (int)AbiError.InvalidArg;
            }

            if (inputLength > 0 && (input == null || inputLength > input.Length))
            {
                return (int)AbiError.InvalidArg;
            }

            if (outputCapacity > 0 && (output == null || outputCapacity > output.Length))
            {
                return (int)AbiError.InvalidArg;
            }

            AddonCallHandler? handler;
            lock (_lock)
            {
                handler = _entries.TryGetValue(addonId, out Entry? entry) ? entry.Handler : null;
            }

            if (handler == null)
            {
                return (int)AbiError.Unsupported;
            }

            int status;
            int written;
            try
            {
                status = handler(
                    context!,
                    addonId,
                    opId,
                    input ?? Array.Empty<byte>(),
                    inputLength,
                    output ?? Array.Empty<byte>(),
                    outputCapacity,
                    out written);
            }
            catch
            {
                bytesWritten = 0;
                return (int)AbiError.Internal;
            }

            if (status < 0)
            {
                bytesWritten = 0;
                return status;
            }

            if (written < 0 || written > outputCapacity || (status != 0 && status != written))
            {
                bytesWritten = 0;
                return (int)AbiError.Internal;
            }

            bytesWritten = written;
            return written;
        }
    }
}
