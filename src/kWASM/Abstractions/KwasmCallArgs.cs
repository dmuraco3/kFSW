using System;
using kWASM.Abi;

namespace kWASM.Abstractions
{
    /// <summary>
    /// Zero-allocation, bounds-checked view over raw <c>u64</c> host import arguments.
    /// Valid only during the synchronous invocation of <see cref="IKwasmHostDispatcher.Dispatch"/>.
    /// </summary>
    public readonly unsafe struct KwasmCallArgs
    {
        private readonly ulong* _args;
        private readonly uint _count;

        public uint Count => _count;

        public KwasmCallArgs(ulong* args, uint count)
        {
            if (count > 0 && args == null)
            {
                throw new ArgumentNullException(nameof(args));
            }

            _args = args;
            _count = count;
        }

        public ulong GetU64(int index)
        {
            if ((uint)index >= _count)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, $"Argument index out of range (count={_count}).");
            }

            return _args[index];
        }

        public long GetI64(int index)
        {
            return unchecked((long)GetU64(index));
        }

        public uint GetU32(int index)
        {
            return unchecked((uint)GetU64(index));
        }

        public int GetI32(int index)
        {
            return unchecked((int)GetU64(index));
        }

        public float GetF32(int index)
        {
            return KwasmValueBits.DecodeF32(GetU64(index));
        }

        public double GetF64(int index)
        {
            return KwasmValueBits.DecodeF64(GetU64(index));
        }
    }
}
