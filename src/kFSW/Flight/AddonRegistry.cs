using System;
using kFSW.Core;
using kFSW.Parts;
using kWASM.Abi;

namespace kFSW.Flight
{
    /// <summary>
    /// Delegate invoked when a guest WASM module calls <c>host_addon_call</c> for a registered AddOn ID.
    /// Return <c>0</c> (<see cref="AbiError.Ok"/>) or <paramref name="bytesWritten"/> on success,
    /// or a negative <see cref="AbiError"/> code on failure.
    /// </summary>
    /// <remarks>
    /// <paramref name="input"/> and <paramref name="output"/> are reused scratch buffers valid only during the
    /// synchronous callback; handlers must not retain references to either array after returning.
    /// </remarks>
    public delegate int KspAddonCallHandler(
        ModuleKFSWCore core,
        uint opId,
        byte[] input,
        int inputLength,
        byte[] output,
        int outputCapacity,
        out int bytesWritten);

    /// <summary>
    /// Flight-side extension registry wrapping <see cref="AddonCallRegistry"/> for <c>host_addon_call</c> (import 802).
    /// Third-party KSP mods (e.g., FAR, Trajectories, RealFuels, AGX) can register handlers by AddOn ID.
    /// </summary>
    public static class AddonRegistry
    {
        public const int MaxPayloadBytes = AddonCallRegistry.MaxPayloadBytes;

        private static readonly AddonCallRegistry s_registry = new AddonCallRegistry();

        /// <summary>
        /// Number of currently registered AddOn handlers.
        /// </summary>
        public static int RegisteredCount => s_registry.RegisteredCount;

        /// <summary>
        /// Registers or replaces a handler for <paramref name="addonId"/>.
        /// Returns <c>false</c> when <paramref name="handler"/> is <c>null</c>.
        /// </summary>
        public static bool Register(uint addonId, string name, KspAddonCallHandler handler)
        {
            if (handler == null)
            {
                return false;
            }

            AddonCallHandler wrapped = (object context, uint _, uint opId, byte[] input, int inputLength, byte[] output, int outputCapacity, out int bytesWritten) =>
            {
                if (!(context is ModuleKFSWCore core))
                {
                    bytesWritten = 0;
                    return (int)AbiError.InvalidArg;
                }

                return handler(core, opId, input, inputLength, output, outputCapacity, out bytesWritten);
            };

            return s_registry.Register(addonId, name, wrapped);
        }

        /// <summary>
        /// Unregisters the handler for <paramref name="addonId"/>.
        /// </summary>
        public static bool Unregister(uint addonId) => s_registry.Unregister(addonId);

        /// <summary>
        /// Returns <c>true</c> if a handler is registered for <paramref name="addonId"/>.
        /// </summary>
        public static bool IsRegistered(uint addonId) => s_registry.IsRegistered(addonId);

        /// <summary>
        /// Looks up the registered display name for <paramref name="addonId"/>.
        /// </summary>
        public static bool TryGetName(uint addonId, out string name) => s_registry.TryGetName(addonId, out name);

        /// <summary>
        /// Removes all registered AddOn handlers.
        /// </summary>
        public static void Clear() => s_registry.Clear();

        /// <summary>
        /// Dispatches an AddOn call through the underlying <see cref="AddonCallRegistry"/>.
        /// </summary>
        public static int Dispatch(
            ModuleKFSWCore core,
            uint addonId,
            uint opId,
            byte[] input,
            int inputLength,
            byte[] output,
            int outputCapacity,
            out int bytesWritten)
        {
            if (core == null)
            {
                bytesWritten = 0;
                return (int)AbiError.InvalidArg;
            }

            return s_registry.Dispatch(
                core,
                addonId,
                opId,
                input,
                inputLength,
                output,
                outputCapacity,
                out bytesWritten);
        }
    }
}
