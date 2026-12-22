namespace kWASM.Abi
{
    /// <summary>
    /// Unified host import identifiers passed from <c>kwasm_native</c> to the C# dispatcher.
    /// Values match <c>docs/KWASM_ABI.md</c> §5 and the Rust <c>kwasm_native</c> import table.
    /// </summary>
    public enum KwasmImportId : uint
    {
        // Logging, HUD & Diagnostics
        HostLog = 100,
        HostHudText = 101,
        HostSetStatus = 102,
        /// <summary>
        /// Handled directly inside <c>kwasm_native</c> via <c>caller.get_fuel()</c> without invoking
        /// <c>IKwasmHostDispatcher.Dispatch</c>.
        /// </summary>
        HostFuelRemaining = 103,

        // Handle Lifecycle
        HostHandleRelease = 200,
        HostHandleIsValid = 201,

        // Parts, Dynamic PartModule Reflection, Bounds & Resources
        HostPartList = 300,
        HostPartFindByTag = 301,
        HostPartGetInfo = 302,
        HostPartMakeReference = 303,
        HostPartGetModule = 304,
        HostModuleGetFieldF64 = 305,
        HostModuleSetFieldF64 = 306,
        HostModuleGetFieldStr = 307,
        HostModuleDoEvent = 308,
        HostModuleDoAction = 309,
        HostResourceQuery = 310,
        HostVesselGetBounds = 311,

        // Bodies, Terrain, Orbits, Conic Patches, Maneuver Nodes & Timewarp
        HostBodyCurrent = 400,
        HostBodyFind = 401,
        HostBodyGetInfo = 402,
        HostBodyTerrainAltitude = 403,
        HostOrbitPredictPosVel = 404,
        HostOrbitGetPatchCount = 405,
        HostOrbitGetPatchInfo = 406,
        HostNodeCreate = 407,
        HostNodeUpdate = 408,
        HostNodeRemove = 409,
        HostNodeGetNext = 410,
        HostNodeGetBurnVector = 411,
        HostWarpSetRate = 412,
        HostWarpTo = 413,
        HostWarpCancel = 414,
        HostWarpGetStatus = 415,

        // Targets, Nearby Vessels & Docking Ports
        HostTargetCurrent = 500,
        HostTargetSet = 501,
        HostTargetClear = 502,
        HostVesselList = 503,
        HostDockingPortGetFacing = 504,

        // 3D Vector Drawing
        HostVecdrawCreate = 600,
        HostVecdrawUpdate = 601,
        HostVecdrawDestroy = 602,

        // Virtual Flash & Archive Storage
        HostFsRead = 700,
        HostFsWrite = 701,
        HostFsDelete = 702,
        HostFsList = 703,

        // Inter-CPU Messaging (IPC) & AddOn Bridge
        HostIpcSend = 800,
        HostIpcRecv = 801,
        HostAddonCall = 802,

        // Custom GUI & Live Telemetry Plots
        HostGuiWindowCreate = 900,
        HostGuiWidgetAdd = 901,
        HostGuiWidgetSetText = 902,
        HostGuiWidgetGetText = 903,
        HostGuiWidgetSetF64 = 904,
        HostGuiPollEvents = 905,
        HostPlotCreate = 906,
        HostPlotPushSample = 907,
        HostPlotClear = 908,
    }

    /// <summary>
    /// Bit-reinterpretation helpers for packing/unpacking floating-point host import arguments
    /// without relying on APIs unavailable in <c>netstandard2.0</c>.
    /// </summary>
    public static class KwasmValueBits
    {
        public static unsafe float DecodeF32(ulong raw)
        {
            uint bits = unchecked((uint)raw);
            return *(float*)&bits;
        }

        public static unsafe double DecodeF64(ulong raw)
        {
            return *(double*)&raw;
        }

        public static unsafe ulong EncodeF32(float value)
        {
            return *(uint*)&value;
        }

        public static unsafe ulong EncodeF64(double value)
        {
            return *(ulong*)&value;
        }
    }
}
