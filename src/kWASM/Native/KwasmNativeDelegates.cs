using System;
using System.Runtime.InteropServices;
using kWASM.Abi;

namespace kWASM.Native
{
    /// <summary>
    /// <c>CallingConvention.Cdecl</c> delegate signatures matching <c>docs/KWASM_ABI.md</c> §6.
    /// </summary>
    internal static unsafe class KwasmNativeDelegates
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate long KwasmHostDispatchDelegate(
            IntPtr caller,
            IntPtr userData,
            uint importId,
            ulong* args,
            uint argCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CallerMemReadDelegate(
            IntPtr caller,
            uint guestPtr,
            byte* dst,
            UIntPtr len);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CallerMemWriteDelegate(
            IntPtr caller,
            uint guestPtr,
            byte* src,
            UIntPtr len);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr EngineNewDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void EngineFreeDelegate(IntPtr engine);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr ModuleCompileDelegate(
            IntPtr engine,
            byte* wasmBytes,
            UIntPtr len,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void ModuleFreeDelegate(IntPtr module);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ModuleGetEnvImportsDelegate(
            IntPtr module,
            byte* outPtr,
            uint outCap,
            uint* outLen);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr InstanceNewDelegate(
            IntPtr engine,
            IntPtr module,
            KwasmHostCallbacks* callbacks,
            IntPtr userData,
            UIntPtr maxMemoryBytes,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void InstanceFreeDelegate(IntPtr inst);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int TickDelegate(
            IntPtr inst,
            TelemetryFrame* tlm,
            ControlCommand* cmd,
            ulong fuelBudget,
            ulong* outFuelConsumed,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int InitDelegate(
            IntPtr inst,
            ulong fuelBudget,
            ulong* outFuelConsumed,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int GetCommandManifestDelegate(
            IntPtr inst,
            byte* outBuf,
            UIntPtr outCap,
            ulong fuelBudget,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int OnCommandDelegate(
            IntPtr inst,
            byte* cmd,
            UIntPtr cmdLen,
            byte* respBuf,
            UIntPtr respCap,
            ulong fuelBudget,
            ulong* outFuelConsumed,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int OnAbortDelegate(
            IntPtr inst,
            byte* reason,
            UIntPtr reasonLen,
            ulong fuelBudget,
            ulong* outFuelConsumed,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int SaveStateDelegate(
            IntPtr inst,
            byte* outBuf,
            UIntPtr outCap,
            uint* outSchemaVer,
            ulong fuelBudget,
            byte* errBuf,
            UIntPtr errCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int LoadStateDelegate(
            IntPtr inst,
            byte* buf,
            UIntPtr len,
            uint schemaVer,
            ulong fuelBudget,
            byte* errBuf,
            UIntPtr errCap);
    }

    /// <summary>
    /// Cached table of all 16 bound <c>kwasm_native</c> C FFI entry points.
    /// </summary>
    internal sealed class KwasmNativeFunctions
    {
        internal KwasmNativeDelegates.CallerMemReadDelegate CallerMemRead { get; }
        internal KwasmNativeDelegates.CallerMemWriteDelegate CallerMemWrite { get; }
        internal KwasmNativeDelegates.EngineNewDelegate EngineNew { get; }
        internal KwasmNativeDelegates.EngineFreeDelegate EngineFree { get; }
        internal KwasmNativeDelegates.ModuleCompileDelegate ModuleCompile { get; }
        internal KwasmNativeDelegates.ModuleFreeDelegate ModuleFree { get; }
        internal KwasmNativeDelegates.ModuleGetEnvImportsDelegate ModuleGetEnvImports { get; }
        internal KwasmNativeDelegates.InstanceNewDelegate InstanceNew { get; }
        internal KwasmNativeDelegates.InstanceFreeDelegate InstanceFree { get; }
        internal KwasmNativeDelegates.TickDelegate Tick { get; }
        internal KwasmNativeDelegates.InitDelegate Init { get; }
        internal KwasmNativeDelegates.GetCommandManifestDelegate GetCommandManifest { get; }
        internal KwasmNativeDelegates.OnCommandDelegate OnCommand { get; }
        internal KwasmNativeDelegates.OnAbortDelegate OnAbort { get; }
        internal KwasmNativeDelegates.SaveStateDelegate SaveState { get; }
        internal KwasmNativeDelegates.LoadStateDelegate LoadState { get; }

        internal KwasmNativeFunctions(
            KwasmNativeDelegates.CallerMemReadDelegate callerMemRead,
            KwasmNativeDelegates.CallerMemWriteDelegate callerMemWrite,
            KwasmNativeDelegates.EngineNewDelegate engineNew,
            KwasmNativeDelegates.EngineFreeDelegate engineFree,
            KwasmNativeDelegates.ModuleCompileDelegate moduleCompile,
            KwasmNativeDelegates.ModuleFreeDelegate moduleFree,
            KwasmNativeDelegates.ModuleGetEnvImportsDelegate moduleGetEnvImports,
            KwasmNativeDelegates.InstanceNewDelegate instanceNew,
            KwasmNativeDelegates.InstanceFreeDelegate instanceFree,
            KwasmNativeDelegates.TickDelegate tick,
            KwasmNativeDelegates.InitDelegate init,
            KwasmNativeDelegates.GetCommandManifestDelegate getCommandManifest,
            KwasmNativeDelegates.OnCommandDelegate onCommand,
            KwasmNativeDelegates.OnAbortDelegate onAbort,
            KwasmNativeDelegates.SaveStateDelegate saveState,
            KwasmNativeDelegates.LoadStateDelegate loadState)
        {
            CallerMemRead = callerMemRead;
            CallerMemWrite = callerMemWrite;
            EngineNew = engineNew;
            EngineFree = engineFree;
            ModuleCompile = moduleCompile;
            ModuleFree = moduleFree;
            ModuleGetEnvImports = moduleGetEnvImports;
            InstanceNew = instanceNew;
            InstanceFree = instanceFree;
            Tick = tick;
            Init = init;
            GetCommandManifest = getCommandManifest;
            OnCommand = onCommand;
            OnAbort = onAbort;
            SaveState = saveState;
            LoadState = loadState;
        }
    }
}
