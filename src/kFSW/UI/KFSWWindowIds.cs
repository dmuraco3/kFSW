using System.Threading;

namespace kFSW.UI
{
    /// <summary>
    /// Deterministic 32-bit IMGUI window ID allocator starting at <c>0x4B460000</c> (<c>"KF\0\0"</c>).
    /// </summary>
    public static class KFSWWindowIds
    {
        private const uint BaseWindowId = 0x4B460000u;
        private static int _nextOffset;

        public static int Allocate()
        {
            int offset = Interlocked.Increment(ref _nextOffset) - 1;
            return unchecked((int)(BaseWindowId + (uint)offset));
        }
    }
}
