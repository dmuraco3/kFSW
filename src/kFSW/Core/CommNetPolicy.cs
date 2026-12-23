using kWASM.Abi;

namespace kFSW.Core
{
    /// <summary>
    /// Pure-C# (<c>net472</c>/<c>net8.0</c>, Unity-free) CommNet connectivity policy
    /// for <c>Archive</c> volume access and cross-vessel radio IPC.
    /// </summary>
    public static class CommNetPolicy
    {
        /// <summary>
        /// Evaluates whether the remote <c>Archive</c> volume is reachable under CommNet rules.
        /// </summary>
        public static AbiError CheckArchiveAccess(bool commNetEnabled, bool isConnectedHome)
        {
            if (commNetEnabled && !isConnectedHome)
            {
                return AbiError.NoCommNet;
            }

            return AbiError.Ok;
        }

        /// <summary>
        /// Evaluates whether an IPC send is permitted across hardware capability and CommNet rules.
        /// Same-vessel wired bus sends always return <see cref="AbiError.Ok"/>.
        /// </summary>
        public static AbiError CheckIpcSend(
            bool isSameVessel,
            bool hasIpcRadioCapability,
            bool commNetEnabled,
            bool sourceConnectedHome,
            bool targetConnectedHome,
            bool hasDirectLink)
        {
            if (isSameVessel)
            {
                return AbiError.Ok;
            }

            if (!hasIpcRadioCapability)
            {
                return AbiError.CapabilityUnsupported;
            }

            if (commNetEnabled && !hasDirectLink && !(sourceConnectedHome && targetConnectedHome))
            {
                return AbiError.NoCommNet;
            }

            return AbiError.Ok;
        }
    }
}
