using System;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Compiled, immutable WebAssembly module ready to be instantiated one or more times.
    /// </summary>
    public interface IKwasmModule : IDisposable
    {
        /// <summary>
        /// Returns the deduplicated names of all functions imported from the <c>"env"</c> module.
        /// </summary>
        string[] GetImportedEnvFunctions();
    }
}
