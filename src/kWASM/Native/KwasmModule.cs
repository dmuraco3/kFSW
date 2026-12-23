using System;
using System.Text;
using System.Threading;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kWASM.Native
{
    /// <summary>
    /// Concrete <c>kwasm_native</c> compiled WASM module wrapping a native <c>KwasmModule*</c>.
    /// </summary>
    public sealed class KwasmModule : IKwasmModule
    {
        private static readonly char[] ImportNameSeparators = { '\n' };

        private readonly KwasmModuleHandle _handle;
        private readonly KwasmNativeDelegates.ModuleGetEnvImportsDelegate _getEnvImports;
        private int _disposed;

        internal KwasmModuleHandle Handle => _handle;

        internal KwasmModule(
            IntPtr rawModule,
            KwasmNativeDelegates.ModuleFreeDelegate free,
            KwasmNativeDelegates.ModuleGetEnvImportsDelegate getEnvImports)
        {
            _handle = new KwasmModuleHandle(rawModule, free);
            _getEnvImports = getEnvImports ?? throw new ArgumentNullException(nameof(getEnvImports));
        }

        /// <inheritdoc />
        public unsafe string[] GetImportedEnvFunctions()
        {
            ThrowIfDisposed();

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                IntPtr modulePtr = _handle.DangerousGetHandle();

                uint requiredLen = 0;
                KwasmStatus status = (KwasmStatus)_getEnvImports(modulePtr, null, 0, &requiredLen);
                if (status == KwasmStatus.Ok || (status == KwasmStatus.ErrBufferTooSmall && requiredLen == 0))
                {
                    return Array.Empty<string>();
                }

                if (status != KwasmStatus.ErrBufferTooSmall)
                {
                    throw new KwasmException(
                        status,
                        $"kwasm_module_get_env_imports failed with status {status}.");
                }

                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (requiredLen == 0)
                    {
                        return Array.Empty<string>();
                    }

                    if (requiredLen > int.MaxValue)
                    {
                        throw new KwasmException(
                            KwasmStatus.ErrInternal,
                            $"kwasm_module_get_env_imports returned oversized length {requiredLen}.");
                    }

                    byte[] buffer = new byte[(int)requiredLen];
                    uint writtenLen = 0;
                    fixed (byte* bufPtr = buffer)
                    {
                        status = (KwasmStatus)_getEnvImports(
                            modulePtr,
                            bufPtr,
                            (uint)buffer.Length,
                            &writtenLen);
                    }

                    if (status == KwasmStatus.Ok)
                    {
                        if (writtenLen == 0)
                        {
                            return Array.Empty<string>();
                        }

                        if (writtenLen > (uint)buffer.Length)
                        {
                            throw new KwasmException(
                                KwasmStatus.ErrInternal,
                                $"kwasm_module_get_env_imports wrote {writtenLen} bytes into {buffer.Length}-byte buffer.");
                        }

                        string joined = Encoding.UTF8.GetString(buffer, 0, (int)writtenLen);
                        return joined.Split(ImportNameSeparators, StringSplitOptions.RemoveEmptyEntries);
                    }

                    if (status != KwasmStatus.ErrBufferTooSmall)
                    {
                        throw new KwasmException(
                            status,
                            $"kwasm_module_get_env_imports failed with status {status}.");
                    }

                    requiredLen = writtenLen;
                }

                throw new KwasmException(
                    KwasmStatus.ErrBufferTooSmall,
                    "kwasm_module_get_env_imports failed to fit after retries.");
            }
            finally
            {
                if (added)
                {
                    _handle.DangerousRelease();
                }

                GC.KeepAlive(this);
            }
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
