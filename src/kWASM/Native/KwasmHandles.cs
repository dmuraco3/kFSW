using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace kWASM.Native
{
    internal sealed class KwasmEngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly KwasmNativeDelegates.EngineFreeDelegate _free;

        internal KwasmEngineHandle(IntPtr handle, KwasmNativeDelegates.EngineFreeDelegate free)
            : base(ownsHandle: true)
        {
            _free = free;
            SetHandle(handle);
        }

        protected override bool ReleaseHandle()
        {
            if (!IsInvalid)
            {
                _free(handle);
            }

            return true;
        }
    }

    internal sealed class KwasmModuleHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly KwasmNativeDelegates.ModuleFreeDelegate _free;

        internal KwasmModuleHandle(IntPtr handle, KwasmNativeDelegates.ModuleFreeDelegate free)
            : base(ownsHandle: true)
        {
            _free = free;
            SetHandle(handle);
        }

        protected override bool ReleaseHandle()
        {
            if (!IsInvalid)
            {
                _free(handle);
            }

            return true;
        }
    }

    /// <summary>
    /// Owns both the native <c>KwasmInstance*</c> and the <see cref="GCHandle"/> passed as <c>user_data</c>.
    /// <see cref="ReleaseHandle"/> frees the native instance first and strictly afterwards frees the
    /// <see cref="GCHandle"/>, preventing finalizer ordering races and use-after-free.
    /// </summary>
    internal sealed class KwasmInstanceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly KwasmNativeDelegates.InstanceFreeDelegate _free;
        private GCHandle _gcHandle;

        internal KwasmInstanceHandle(
            IntPtr handle,
            KwasmNativeDelegates.InstanceFreeDelegate free,
            GCHandle gcHandle)
            : base(ownsHandle: true)
        {
            _free = free;
            _gcHandle = gcHandle;
            SetHandle(handle);
        }

        protected override bool ReleaseHandle()
        {
            try
            {
                if (!IsInvalid)
                {
                    _free(handle);
                }
            }
            finally
            {
                if (_gcHandle.IsAllocated)
                {
                    _gcHandle.Free();
                }
            }

            return true;
        }
    }
}
