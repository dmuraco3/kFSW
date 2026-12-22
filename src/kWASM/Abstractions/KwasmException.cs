using System;
using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Exception raised when native engine initialization, compilation, or instantiation fails.
    /// </summary>
    public sealed class KwasmException : Exception
    {
        public KwasmStatus Status { get; }

        public KwasmException(KwasmStatus status, string message)
            : base(message)
        {
            Status = status;
        }

        public KwasmException(KwasmStatus status, string message, Exception innerException)
            : base(message, innerException)
        {
            Status = status;
        }
    }
}
