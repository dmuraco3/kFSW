namespace kFSW.Core
{
    /// <summary>
    /// Execution lifecycle state of a <c>ModuleKFSWCore</c> flight computer.
    /// </summary>
    public enum VmState : uint
    {
        Idle = 0,
        Running = 1,
        Paused = 2,
        Faulted = 3,
        Brownout = 4,
    }

    /// <summary>
    /// Classification of the most recent fault or power-loss event on a CPU.
    /// </summary>
    public enum FaultKind : uint
    {
        None = 0,
        Trap = 1,
        OutOfFuel = 2,
        Brownout = 3,
        LoadError = 4,
        RuntimeError = 5,
    }

    /// <summary>
    /// Vessel flight-control arbitration state for multi-CPU craft.
    /// </summary>
    public enum ControlAuthority : uint
    {
        Passive = 0,
        Active = 1,
    }
}
