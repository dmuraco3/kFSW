using System;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Compiled, immutable WebAssembly module ready to be instantiated one or more times.
    /// </summary>
    public interface IKwasmModule : IDisposable
    {
    }
}
