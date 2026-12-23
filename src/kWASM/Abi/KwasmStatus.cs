using System;

namespace kWASM.Abi
{
    /// <summary>
    /// Native engine execution status codes returned by <c>kwasm_*</c> C FFI exports.
    /// Values match <c>docs/KWASM_ABI.md</c> §2.2.
    /// </summary>
    public enum KwasmStatus : int
    {
        Ok = 0,
        ErrInvalidArg = -1,
        ErrInvalidHandle = -2,
        ErrNotFound = -3,
        ErrBufferTooSmall = -4,
        ErrNoCommNet = -5,
        ErrStorageFull = -6,
        ErrUnsupported = -7,
        ErrPermissionDenied = -8,
        ErrInternal = -9,
        ErrCapabilityUnsupported = -10,
        OutOfFuel = -100,
        Trap = -101,
        MissingExport = -102,
        Reentrant = -103,
    }

    /// <summary>
    /// Host import error codes returned by <c>env.*</c> callbacks.
    /// Values match <c>docs/KWASM_ABI.md</c> §2.1.
    /// </summary>
    public enum AbiError : int
    {
        Ok = 0,
        InvalidArg = -1,
        InvalidHandle = -2,
        NotFound = -3,
        BufferTooSmall = -4,
        NoCommNet = -5,
        StorageFull = -6,
        Unsupported = -7,
        PermissionDenied = -8,
        Internal = -9,
        CapabilityUnsupported = -10,
    }

    /// <summary>
    /// ABI version, resource limits, and protocol constants matching <c>docs/KWASM_ABI.md</c>.
    /// </summary>
    public static class KwasmAbiConstants
    {
        public const uint AbiVersionCurrent = 0x0001_0000u;
        public const uint AbiVersionMajorMask = 0xFFFF_0000u;
        public const ulong DefaultFuelBudget = 2_000_000UL;
        public const ulong EmergencyFuelBudget = 500_000UL;
        public const ulong DefaultMaxMemoryBytes = 16UL * 1024 * 1024;
        public const int ScratchSize = 262_144;
        public const int CommandInputMax = 4096;
        public const ulong InvalidHandle = 0UL;
        public const int AbortUnhandled = 0;
        public const int AbortHandled = 1;

        public static bool IsVersionCompatible(uint guestAbiVersion)
        {
            return (guestAbiVersion & AbiVersionMajorMask) == (AbiVersionCurrent & AbiVersionMajorMask);
        }
    }

    /// <summary>
    /// Bitmask for <see cref="ControlCommand.ModeFlags"/>.
    /// </summary>
    [Flags]
    public enum ControlModeFlags : uint
    {
        None = 0,
        RawAttitude = 1u << 0,
        CookedSteering = 1u << 1,
        Throttle = 1u << 2,
        Translation = 1u << 3,
        Wheel = 1u << 4,
        OverrideSas = 1u << 5,
    }

    /// <summary>
    /// One-shot trigger bitmask for <see cref="ControlCommand.DiscreteTriggers"/>.
    /// </summary>
    [Flags]
    public enum DiscreteTriggers : uint
    {
        None = 0,
        Stage = 1u << 0,
        Abort = 1u << 1,
    }

    /// <summary>
    /// Bitmask for <see cref="ControlCommand.ToggleMask"/> and <see cref="ControlCommand.ToggleValues"/>.
    /// </summary>
    [Flags]
    public enum ToggleMask : uint
    {
        None = 0,
        Sas = 1u << 0,
        Rcs = 1u << 1,
        Gear = 1u << 2,
        Brakes = 1u << 3,
        Lights = 1u << 4,
    }

    /// <summary>
    /// Bitmask for <see cref="ControlCommand.CookedFlags"/>.
    /// </summary>
    [Flags]
    public enum CookedFlags : uint
    {
        None = 0,
        LockRoll = 1u << 0,
    }

    /// <summary>
    /// Stock SAS mode values for <see cref="ControlCommand.SasMode"/>.
    /// </summary>
    public enum SasMode : uint
    {
        Unchanged = 0,
        StabilityAssist = 1,
        Prograde = 2,
        Retrograde = 3,
        Normal = 4,
        Antinormal = 5,
        RadialOut = 6,
        RadialIn = 7,
        Target = 8,
        AntiTarget = 9,
        Maneuver = 10,
    }

    /// <summary>
    /// Status bitmask for <see cref="TelemetryFrame.Flags"/>.
    /// </summary>
    [Flags]
    public enum TelemetryFlags : uint
    {
        None = 0,
        SasOn = 1u << 0,
        RcsOn = 1u << 1,
        GearOn = 1u << 2,
        BrakesOn = 1u << 3,
        LightsOn = 1u << 4,
        HasControlAuth = 1u << 5,
        ResumedFromWarp = 1u << 6,
        FlameoutDetected = 1u << 7,
    }

    /// <summary>
    /// Vessel flight situation values for <see cref="TelemetryFrame.Situation"/>.
    /// </summary>
    public enum Situation : uint
    {
        Prelaunch = 0,
        Landed = 1,
        Splashed = 2,
        Flying = 3,
        SubOrbital = 4,
        Orbiting = 5,
        Escaping = 6,
        Docked = 7,
    }

    /// <summary>
    /// Target classification values for <see cref="TelemetryFrame.TargetType"/>.
    /// </summary>
    public enum TargetType : uint
    {
        None = 0,
        Vessel = 1,
        Body = 2,
        PartOrDockingPort = 3,
    }

    /// <summary>
    /// Part capability/state bitmask for <see cref="PartInfo.Flags"/>.
    /// </summary>
    [Flags]
    public enum PartInfoFlags : uint
    {
        None = 0,
        IsEngine = 1u << 0,
        IsFlamedOut = 1u << 1,
        IsDockingPort = 1u << 2,
        IsRoot = 1u << 3,
    }

    /// <summary>
    /// Celestial body property bitmask for <see cref="BodyInfo.Flags"/>.
    /// </summary>
    [Flags]
    public enum BodyInfoFlags : uint
    {
        None = 0,
        HasAtmosphere = 1u << 0,
        HasOcean = 1u << 1,
        TidallyLocked = 1u << 2,
    }

    /// <summary>
    /// Conic patch end transition values for <see cref="OrbitPatchInfo.EndTransition"/>.
    /// </summary>
    public enum OrbitEndTransition : uint
    {
        Final = 0,
        Encounter = 1,
        Escape = 2,
        Impact = 3,
        Maneuver = 4,
    }

    /// <summary>
    /// Event type values for <see cref="GuiEvent.EventType"/>.
    /// </summary>
    public enum GuiEventType : uint
    {
        Click = 0,
        ValueChanged = 1,
        TextSubmit = 2,
        WindowClosed = 3,
    }

    /// <summary>
    /// Hardware-tier and sandbox capability bitmask for flight computer capability gating.
    /// </summary>
    [Flags]
    public enum KfswCapabilities : uint
    {
        None = 0,
        RawControl = 1u << 0,
        CookedSteering = 1u << 1,
        OrbitSolver = 1u << 2,
        ManeuverNodes = 1u << 3,
        Timewarp = 1u << 4,
        PartReflection = 1u << 5,
        IpcRadio = 1u << 6,
        TmrVoting = 1u << 7,
        Tier1 = RawControl | CookedSteering,
        Tier2 = Tier1 | OrbitSolver | ManeuverNodes | Timewarp | PartReflection,
        Tier3 = Tier2 | IpcRadio | TmrVoting,
        All = Tier3,
    }
}
