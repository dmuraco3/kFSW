using System;
using System.Threading;
using kWASM.Abstractions;

namespace kWASM.Native
{
    /// <summary>
    /// Concrete <c>kwasm_native</c> compiled WASM module wrapping a native <c>KwasmModule*</c>.
    /// </summary>
    public sealed class KwasmModule : IKwasmModule
    {
        private readonly KwasmModuleHandle _handle;
        private int _disposed;

        internal KwasmModuleHandle Handle => _handle;

        internal KwasmModule(IntPtr rawModule, KwasmNativeDelegates.ModuleFreeDelegate free)
        {
            _handle = new KwasmModuleHandle(rawModule, free);
        }

        internal void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KwasmModule));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _handle.Dispose();
            }
        }
    }
}
