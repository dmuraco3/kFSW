using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kWASM.Native
{
    /// <summary>
    /// Concrete <c>kwasm_native</c> WASM instance wrapping a native <c>KwasmInstance*</c>.
    /// Keeps the 50 Hz <see cref="Tick"/> path allocation-free by pinning caller structs and a
    /// pre-allocated error buffer directly with <c>fixed</c>.
    /// </summary>
    public sealed class KwasmInstance : IKwasmInstance
    {
        private const int ErrorBufferSize = 1024;

        private static readonly unsafe KwasmNativeDelegates.KwasmHostDispatchDelegate DispatchDelegate = HostDispatchTrampoline;
        private static readonly IntPtr DispatchFnPtr = Marshal.GetFunctionPointerForDelegate(DispatchDelegate);

        private readonly KwasmNativeFunctions _functions;
        private readonly KwasmInstanceHandle _handle;
        private readonly IKwasmHostDispatcher _dispatcher;
        private readonly KwasmCallerMemory _callerMemory;
        private readonly byte[] _errorBuffer = new byte[ErrorBufferSize];

        private bool _hasError;
        private bool _errorDecoded;
        private string _lastError = string.Empty;
        private Exception? _lastCallbackException;
        private int _disposed;

        /// <summary>
        /// Exception captured from a managed host import callback during the most recent call, if any.
        /// Cleared at the start of every call into this instance.
        /// </summary>
        public Exception? LastCallbackException => _lastCallbackException;

        /// <inheritdoc />
        public string LastError
        {
            get
            {
                if (!_hasError)
                {
                    return string.Empty;
                }

                if (!_errorDecoded)
                {
                    string nativeMessage = DecodeNullTerminatedUtf8(_errorBuffer);
                    Exception? callbackEx = _lastCallbackException;
                    if (callbackEx != null)
                    {
                        string exMessage = $"Managed host callback threw {callbackEx.GetType().Name}: {callbackEx.Message}";
                        _lastError = string.IsNullOrEmpty(nativeMessage)
                            ? exMessage
                            : $"{nativeMessage} ({exMessage})";
                    }
                    else
                    {
                        _lastError = nativeMessage;
                    }

                    _errorDecoded = true;
                }

                return _lastError;
            }
        }

        internal unsafe KwasmInstance(
            KwasmEngine engine,
            KwasmModule module,
            KwasmNativeFunctions functions,
            IKwasmHostDispatcher dispatcher,
            ulong maxMemoryBytes)
        {
            module.ThrowIfDisposed();

            // Initialize all fields accessed by HostDispatchTrampoline before calling kwasm_instance_new
            // in case the module invokes host imports during instantiation (e.g. a WASM start function).
            _functions = functions;
            _dispatcher = dispatcher;
            _callerMemory = new KwasmCallerMemory(functions.CallerMemRead, functions.CallerMemWrite);

            GCHandle gcHandle = GCHandle.Alloc(this, GCHandleType.Weak);
            bool gcHandleTransferred = false;
            bool engineAdded = false;
            bool moduleAdded = false;

            try
            {
                engine.Handle.DangerousAddRef(ref engineAdded);
                module.Handle.DangerousAddRef(ref moduleAdded);

                KwasmHostCallbacks callbacks = KwasmHostCallbacks.Create(DispatchFnPtr);
                IntPtr rawInstance;

                fixed (byte* errPtr = _errorBuffer)
                {
                    rawInstance = _functions.InstanceNew(
                        engine.Handle.DangerousGetHandle(),
                        module.Handle.DangerousGetHandle(),
                        &callbacks,
                        GCHandle.ToIntPtr(gcHandle),
                        new UIntPtr(maxMemoryBytes),
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));
                }

                if (rawInstance == IntPtr.Zero)
                {
                    _hasError = true;
                    string message = LastError;
                    if (string.IsNullOrEmpty(message))
                    {
                        message = "kwasm_instance_new failed.";
                    }

                    throw new KwasmException(KwasmStatus.ErrInternal, message);
                }

                try
                {
                    _handle = new KwasmInstanceHandle(rawInstance, _functions.InstanceFree, gcHandle);
                    gcHandleTransferred = true;
                }
                catch
                {
                    _functions.InstanceFree(rawInstance);
                    throw;
                }
            }
            finally
            {
                GC.KeepAlive(this);

                if (moduleAdded)
                {
                    module.Handle.DangerousRelease();
                }

                if (engineAdded)
                {
                    engine.Handle.DangerousRelease();
                }

                if (!gcHandleTransferred && gcHandle.IsAllocated)
                {
                    gcHandle.Free();
                }
            }
        }

        /// <inheritdoc />
        public unsafe KwasmStatus Tick(
            ref TelemetryFrame telemetry,
            ref ControlCommand command,
            ulong fuelBudget,
            out ulong fuelConsumed)
        {
            ThrowIfDisposed();
            ResetErrorState();
            fuelConsumed = 0;

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (TelemetryFrame* tlmPtr = &telemetry)
                fixed (ControlCommand* cmdPtr = &command)
                fixed (ulong* fuelPtr = &fuelConsumed)
                fixed (byte* errPtr = _errorBuffer)
                {
                    KwasmStatus status = (KwasmStatus)_functions.Tick(
                        _handle.DangerousGetHandle(),
                        tlmPtr,
                        cmdPtr,
                        fuelBudget,
                        fuelPtr,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (status < 0)
                    {
                        _hasError = true;
                    }

                    return status;
                }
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

        /// <inheritdoc />
        public unsafe KwasmStatus Init(ulong fuelBudget, out ulong fuelConsumed)
        {
            ThrowIfDisposed();
            ResetErrorState();
            fuelConsumed = 0;

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (ulong* fuelPtr = &fuelConsumed)
                fixed (byte* errPtr = _errorBuffer)
                {
                    KwasmStatus status = (KwasmStatus)_functions.Init(
                        _handle.DangerousGetHandle(),
                        fuelBudget,
                        fuelPtr,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (status < 0)
                    {
                        _hasError = true;
                    }

                    return status;
                }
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

        /// <inheritdoc />
        public unsafe int GetCommandManifest(byte[] outputBuffer, ulong fuelBudget)
        {
            ThrowIfDisposed();
            if (outputBuffer == null)
            {
                throw new ArgumentNullException(nameof(outputBuffer));
            }

            ResetErrorState();

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (byte* outPtr = outputBuffer)
                fixed (byte* errPtr = _errorBuffer)
                {
                    int result = _functions.GetCommandManifest(
                        _handle.DangerousGetHandle(),
                        outPtr,
                        new UIntPtr((uint)outputBuffer.Length),
                        fuelBudget,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (result < 0)
                    {
                        _hasError = true;
                    }

                    return result;
                }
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

        /// <inheritdoc />
        public unsafe int OnCommand(
            byte[] commandUtf8,
            int commandLength,
            byte[] responseBuffer,
            ulong fuelBudget,
            out ulong fuelConsumed)
        {
            ThrowIfDisposed();
            if (commandUtf8 == null)
            {
                throw new ArgumentNullException(nameof(commandUtf8));
            }

            if (responseBuffer == null)
            {
                throw new ArgumentNullException(nameof(responseBuffer));
            }

            if (commandLength < 0 || commandLength > commandUtf8.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(commandLength));
            }

            ResetErrorState();
            fuelConsumed = 0;

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (byte* cmdPtr = commandUtf8)
                fixed (byte* respPtr = responseBuffer)
                fixed (ulong* fuelPtr = &fuelConsumed)
                fixed (byte* errPtr = _errorBuffer)
                {
                    int result = _functions.OnCommand(
                        _handle.DangerousGetHandle(),
                        commandLength > 0 ? cmdPtr : null,
                        new UIntPtr((uint)commandLength),
                        respPtr,
                        new UIntPtr((uint)responseBuffer.Length),
                        fuelBudget,
                        fuelPtr,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (result < 0)
                    {
                        _hasError = true;
                    }

                    return result;
                }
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

        /// <inheritdoc />
        public unsafe int OnAbort(
            byte[] reasonUtf8,
            int reasonLength,
            ulong fuelBudget,
            out ulong fuelConsumed)
        {
            ThrowIfDisposed();
            if (reasonUtf8 == null)
            {
                throw new ArgumentNullException(nameof(reasonUtf8));
            }

            if (reasonLength < 0 || reasonLength > reasonUtf8.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(reasonLength));
            }

            ResetErrorState();
            fuelConsumed = 0;

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (byte* reasonPtr = reasonUtf8)
                fixed (ulong* fuelPtr = &fuelConsumed)
                fixed (byte* errPtr = _errorBuffer)
                {
                    int result = _functions.OnAbort(
                        _handle.DangerousGetHandle(),
                        reasonLength > 0 ? reasonPtr : null,
                        new UIntPtr((uint)reasonLength),
                        fuelBudget,
                        fuelPtr,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (result < 0)
                    {
                        _hasError = true;
                    }

                    return result;
                }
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

        /// <inheritdoc />
        public unsafe int SaveState(byte[] outputBuffer, out uint schemaVersion, ulong fuelBudget)
        {
            ThrowIfDisposed();
            if (outputBuffer == null)
            {
                throw new ArgumentNullException(nameof(outputBuffer));
            }

            ResetErrorState();
            schemaVersion = 0;

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (byte* outPtr = outputBuffer)
                fixed (uint* schemaPtr = &schemaVersion)
                fixed (byte* errPtr = _errorBuffer)
                {
                    int result = _functions.SaveState(
                        _handle.DangerousGetHandle(),
                        outPtr,
                        new UIntPtr((uint)outputBuffer.Length),
                        schemaPtr,
                        fuelBudget,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (result < 0)
                    {
                        _hasError = true;
                    }

                    return result;
                }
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

        /// <inheritdoc />
        public unsafe KwasmStatus LoadState(
            byte[] stateBytes,
            int stateLength,
            uint schemaVersion,
            ulong fuelBudget)
        {
            ThrowIfDisposed();
            if (stateBytes == null)
            {
                throw new ArgumentNullException(nameof(stateBytes));
            }

            if (stateLength < 0 || stateLength > stateBytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(stateLength));
            }

            ResetErrorState();

            bool added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
                fixed (byte* bufPtr = stateBytes)
                fixed (byte* errPtr = _errorBuffer)
                {
                    KwasmStatus status = (KwasmStatus)_functions.LoadState(
                        _handle.DangerousGetHandle(),
                        stateLength > 0 ? bufPtr : null,
                        new UIntPtr((uint)stateLength),
                        schemaVersion,
                        fuelBudget,
                        errPtr,
                        new UIntPtr((uint)_errorBuffer.Length));

                    if (status < 0)
                    {
                        _hasError = true;
                    }

                    return status;
                }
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

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _handle.Dispose();
            }
        }

        internal static string DecodeNullTerminatedUtf8(byte[] buffer)
        {
            int length = 0;
            while (length < buffer.Length && buffer[length] != 0)
            {
                length++;
            }

            return length == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, length);
        }

        private void ResetErrorState()
        {
            _hasError = false;
            _errorDecoded = false;
            _lastError = string.Empty;
            _lastCallbackException = null;
            _errorBuffer[0] = 0;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(KwasmInstance));
            }
        }

        private static unsafe long HostDispatchTrampoline(
            IntPtr caller,
            IntPtr userData,
            uint importId,
            ulong* args,
            uint argCount)
        {
            KwasmInstance? instance = null;
            try
            {
                if (userData == IntPtr.Zero)
                {
                    return (long)AbiError.Internal;
                }

                GCHandle gcHandle = GCHandle.FromIntPtr(userData);
                if (!gcHandle.IsAllocated)
                {
                    return (long)AbiError.Internal;
                }

                instance = gcHandle.Target as KwasmInstance;
                if (instance == null)
                {
                    return (long)AbiError.Internal;
                }

                if (caller == IntPtr.Zero || (argCount > 0 && args == null))
                {
                    return (long)AbiError.InvalidArg;
                }

                if (instance._callerMemory.CallerPtr != IntPtr.Zero)
                {
                    return (long)AbiError.Internal;
                }

                instance._callerMemory.CallerPtr = caller;
                try
                {
                    var callArgs = new KwasmCallArgs(args, argCount);
                    return instance._dispatcher.Dispatch((KwasmImportId)importId, instance._callerMemory, ref callArgs);
                }
                finally
                {
                    instance._callerMemory.CallerPtr = IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                if (instance != null)
                {
                    instance._lastCallbackException = ex;
                }

                return (long)AbiError.Internal;
            }
        }
    }
}
