using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Receives unified host import callbacks dispatched from a running WASM instance.
    /// Returns an <c>i64</c> result (<c>i32</c> results sign-extend; <c>u64</c> handles cast directly).
    /// </summary>
    public interface IKwasmHostDispatcher
    {
        long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args);
    }

    /// <summary>
    /// Default no-op host dispatcher that rejects all host imports with <see cref="AbiError.Unsupported"/>.
    /// </summary>
    public sealed class NullHostDispatcher : IKwasmHostDispatcher
    {
        public static readonly NullHostDispatcher Instance = new NullHostDispatcher();

        private NullHostDispatcher()
        {
        }

        public long Dispatch(KwasmImportId importId, IKwasmCallerMemory memory, ref KwasmCallArgs args)
        {
            return (long)AbiError.Unsupported;
        }
    }
}
