using System;
using kWASM.Abi;
using kWASM.Abstractions;

namespace kWASM.Native
{
    /// <summary>
    /// Reusable per-instance caller memory proxy. Zero allocations per host import callback.
    /// <see cref="CallerPtr"/> is set exclusively while inside the trampoline and reset in <c>finally</c>.
    /// </summary>
    internal sealed class KwasmCallerMemory : IKwasmCallerMemory
    {
        private readonly KwasmNativeDelegates.CallerMemReadDelegate _memRead;
        private readonly KwasmNativeDelegates.CallerMemWriteDelegate _memWrite;

        internal IntPtr CallerPtr;

        internal KwasmCallerMemory(
            KwasmNativeDelegates.CallerMemReadDelegate memRead,
            KwasmNativeDelegates.CallerMemWriteDelegate memWrite)
        {
            _memRead = memRead;
            _memWrite = memWrite;
        }

        public unsafe AbiError Read(uint guestPtr, byte[] dst, int dstOffset, int len)
        {
            if (CallerPtr == IntPtr.Zero || dst == null || dstOffset < 0 || len < 0 || dstOffset > dst.Length - len)
            {
                return AbiError.InvalidArg;
            }

            if (len == 0)
            {
                return AbiError.Ok;
            }

            fixed (byte* pDst = &dst[dstOffset])
            {
                return (AbiError)_memRead(CallerPtr, guestPtr, pDst, new UIntPtr((uint)len));
            }
        }

        public unsafe AbiError Write(uint guestPtr, byte[] src, int srcOffset, int len)
        {
            if (CallerPtr == IntPtr.Zero || src == null || srcOffset < 0 || len < 0 || srcOffset > src.Length - len)
            {
                return AbiError.InvalidArg;
            }

            if (len == 0)
            {
                return AbiError.Ok;
            }

            fixed (byte* pSrc = &src[srcOffset])
            {
                return (AbiError)_memWrite(CallerPtr, guestPtr, pSrc, new UIntPtr((uint)len));
            }
        }

        public unsafe AbiError Read(uint guestPtr, byte* dst, int len)
        {
            if (CallerPtr == IntPtr.Zero || len < 0 || (len > 0 && dst == null))
            {
                return AbiError.InvalidArg;
            }

            if (len == 0)
            {
                return AbiError.Ok;
            }

            return (AbiError)_memRead(CallerPtr, guestPtr, dst, new UIntPtr((uint)len));
        }

        public unsafe AbiError Write(uint guestPtr, byte* src, int len)
        {
            if (CallerPtr == IntPtr.Zero || len < 0 || (len > 0 && src == null))
            {
                return AbiError.InvalidArg;
            }

            if (len == 0)
            {
                return AbiError.Ok;
            }

            return (AbiError)_memWrite(CallerPtr, guestPtr, src, new UIntPtr((uint)len));
        }
    }
}
