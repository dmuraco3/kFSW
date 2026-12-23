using System;
using System.Threading;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kWASM.Native
{
    /// <summary>
    /// Concrete <c>kwasm_native</c> WASM engine wrapping a native <c>KwasmEngine*</c>.
    /// </summary>
    public sealed class KwasmEngine : IKwasmEngine
    {
        private const int CompileErrorBufferSize = 1024;

        private readonly KwasmNativeFunctions _functions;
        private readonly KwasmEngineHandle _handle;
        private int _disposed;

        internal KwasmEngineHandle Handle => _handle;

        public KwasmEngine()
            : this(null)
        {
        }

        public KwasmEngine(string? nativeLibraryPath)
        {
            _functions = NativeLoader.Load(nativeLibraryPath);
            IntPtr rawEngine = _functions.EngineNew();
            if (rawEngine == IntPtr.Zero)
            {
                throw new KwasmException(KwasmStatus.ErrInternal, "kwasm_engine_new returned null.");
            }

            _handle = new KwasmEngineHandle(rawEngine, _functions.EngineFree);
        }

        public IKwasmModule CompileModule(byte[] wasmBytes)
        {
            if (wasmBytes == null)
            {
                throw new ArgumentNullException(nameof(wasmBytes));
            }

            return CompileModule(wasmBytes, 0, wasmBytes.Length);
        }

        public unsafe IKwasmModule CompileModule(byte[] wasmBytes, int offset, int length)
        {
            ThrowIfDisposed();

            if (wasmBytes == null)
            {
                throw new ArgumentNullException(nameof(wasmBytes));
            }

            if (offset < 0 || length < 0 || offset > wasmBytes.Length - length)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Invalid slice range for wasmBytes.");
            }

            byte[] errBuf = new byte[CompileErrorBufferSize];
            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                IntPtr enginePtr = _handle.DangerousGetHandle();
                IntPtr rawModule;

                if (length == 0)
                {
                    fixed (byte* errPtr = errBuf)
                    {
                        rawModule = _functions.ModuleCompile(
                            enginePtr,
                            null,
                            UIntPtr.Zero,
                            errPtr,
                            new UIntPtr((uint)errBuf.Length));
                    }
                }
                else
                {
                    fixed (byte* wasmPtr = &wasmBytes[offset])
                    fixed (byte* errPtr = errBuf)
                    {
                        rawModule = _functions.ModuleCompile(
                            enginePtr,
                            wasmPtr,
                            new UIntPtr((uint)length),
                            errPtr,
                            new UIntPtr((uint)errBuf.Length));
                    }
                }

                if (rawModule == IntPtr.Zero)
                {
                    string message = KwasmInstance.DecodeNullTerminatedUtf8(errBuf);
                    if (string.IsNullOrEmpty(message))
                    {
                        message = "kwasm_module_compile failed.";
                    }

                    throw new KwasmException(KwasmStatus.ErrInvalidArg, message);
                }

                return new KwasmModule(rawModule, _functions.ModuleFree, _functions.ModuleGetEnvImports);
            }
            finally
            {
                if (added)
                {
                    _handle.DangerousRelease();
                }
            }
        }

        public IKwasmInstance Instantiate(
            IKwasmModule module,
            IKwasmHostDispatcher? dispatcher = null,
            ulong maxMemoryBytes = KwasmAbiConstants.DefaultMaxMemoryBytes)
        {
            ThrowIfDisposed();

            if (module == null)
            {
                throw new ArgumentNullException(nameof(module));
            }

            if (!(module is KwasmModule nativeModule))
            {
                throw new ArgumentException(
                    $"Expected a {nameof(KwasmModule)} instance compiled by {nameof(KwasmEngine)}.",
                    nameof(module));
            }

            if (UIntPtr.Size == 4 && maxMemoryBytes > uint.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxMemoryBytes),
                    maxMemoryBytes,
                    "maxMemoryBytes exceeds 32-bit address space.");
            }

            return new KwasmInstance(
                this,
                nativeModule,
                _functions,
                dispatcher ?? NullHostDispatcher.Instance,
                maxMemoryBytes);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _handle.Dispose();
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KwasmEngine));
            }
        }
    }
}
