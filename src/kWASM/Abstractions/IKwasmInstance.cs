using System;
using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Isolated, fuel-metered WebAssembly execution instance for a single flight computer.
    /// Calls are strictly single-threaded and non-reentrant.
    /// </summary>
    public interface IKwasmInstance : IDisposable
    {
        KwasmStatus Tick(
            ref TelemetryFrame telemetry,
            ref ControlCommand command,
            ulong fuelBudget,
            out ulong fuelConsumed);

        KwasmStatus Init(ulong fuelBudget, out ulong fuelConsumed);

        int GetCommandManifest(byte[] outputBuffer, ulong fuelBudget);

        int OnCommand(
            byte[] commandUtf8,
            int commandLength,
            byte[] responseBuffer,
            ulong fuelBudget,
            out ulong fuelConsumed);

        int OnAbort(
            byte[] reasonUtf8,
            int reasonLength,
            ulong fuelBudget,
            out ulong fuelConsumed);

        int SaveState(byte[] outputBuffer, out uint schemaVersion, ulong fuelBudget);

        KwasmStatus LoadState(byte[] stateBytes, int stateLength, uint schemaVersion, ulong fuelBudget);

        /// <summary>
        /// Error diagnostic from the most recent failing call.
        /// Returns <see cref="string.Empty"/> on success and decodes lazily only on error.
        /// </summary>
        string LastError { get; }
    }
}
