using System;
using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Compilation and instantiation backend for WebAssembly flight software modules.
    /// </summary>
    public interface IKwasmEngine : IDisposable
    {
        IKwasmModule CompileModule(byte[] wasmBytes);

        IKwasmModule CompileModule(byte[] wasmBytes, int offset, int length);

        /// <summary>
        /// Instantiates a compiled module with optional host import dispatch and linear memory cap.
        /// Passing <paramref name="maxMemoryBytes"/> as <c>0</c> falls back to
        /// <see cref="KwasmAbiConstants.DefaultMaxMemoryBytes"/> (16 MiB).
        /// </summary>
        IKwasmInstance Instantiate(
            IKwasmModule module,
            IKwasmHostDispatcher? dispatcher = null,
            ulong maxMemoryBytes = KwasmAbiConstants.DefaultMaxMemoryBytes);
    }
}
