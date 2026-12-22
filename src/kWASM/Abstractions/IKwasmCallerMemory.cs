using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Bounds-checked accessor for a guest instance's linear memory during a host import callback.
    /// Instances are transient and must not be retained or used after the callback returns.
    /// </summary>
    public interface IKwasmCallerMemory
    {
        AbiError Read(uint guestPtr, byte[] dst, int dstOffset, int len);

        AbiError Write(uint guestPtr, byte[] src, int srcOffset, int len);

        unsafe AbiError Read(uint guestPtr, byte* dst, int len);

        unsafe AbiError Write(uint guestPtr, byte* src, int len);
    }
}
