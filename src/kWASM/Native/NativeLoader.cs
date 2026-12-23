using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace kWASM.Native
{
    /// <summary>
    /// Explicit dynamic loader for <c>kwasm_native</c>.
    /// Avoids bare <c>[DllImport("kwasm_native")]</c> so Unity/Mono finds <c>x86_64/</c>
    /// reliably without mutating process-wide DLL search paths.
    /// The loaded native library intentionally remains loaded for process lifetime.
    /// </summary>
    public static class NativeLoader
    {
        private const int RtldNow = 0x2;
        private const int RtldLocalLinux = 0x0;
        private const int RtldLocalMacOs = 0x4;

        private enum LinuxDlLibrary
        {
            LibDlSo2,
            LibDl,
            LibCSo6,
        }

        private static readonly object SyncLock = new object();
        private static KwasmNativeFunctions? _functions;
        private static string? _loadedPath;
        private static IntPtr _libraryHandle;
        private static LinuxDlLibrary _linuxDlLibrary = LinuxDlLibrary.LibDlSo2;

        public static bool IsLoaded
        {
            get
            {
                lock (SyncLock)
                {
                    return _functions != null;
                }
            }
        }

        public static string? LoadedLibraryPath
        {
            get
            {
                lock (SyncLock)
                {
                    return _loadedPath;
                }
            }
        }

        /// <summary>
        /// Returns the expected absolute path to the platform-specific <c>kwasm_native</c> binary
        /// under <c>PluginData/x86_64/</c> alongside <c>kWASM.dll</c>.
        /// Keeping native libraries inside <c>PluginData/</c> prevents KSP's <c>AssemblyLoader</c>
        /// from trying to parse unmanaged DLLs as .NET assemblies during game load.
        /// </summary>
        public static string GetDefaultLibraryPath()
        {
            string libName = GetPlatformLibraryName();
            string? assemblyLocation = typeof(NativeLoader).Assembly.Location;
            string? assemblyDir = string.IsNullOrEmpty(assemblyLocation)
                ? null
                : Path.GetDirectoryName(assemblyLocation);
            if (string.IsNullOrWhiteSpace(assemblyDir))
            {
                assemblyDir = AppContext.BaseDirectory;
            }

            if (string.IsNullOrWhiteSpace(assemblyDir))
            {
                throw new DllNotFoundException(
                    $"Could not determine base directory to locate '{libName}' (both Assembly.Location and AppContext.BaseDirectory are empty).");
            }

            return Path.Combine(assemblyDir, "PluginData", "x86_64", libName);
        }

        internal static KwasmNativeFunctions Load(string? explicitLibraryPath = null)
        {
            string? normalizedExplicit = null;
            if (explicitLibraryPath != null)
            {
                if (string.IsNullOrWhiteSpace(explicitLibraryPath))
                {
                    throw new ArgumentException("Native library path must not be empty or whitespace.", nameof(explicitLibraryPath));
                }

                normalizedExplicit = Path.GetFullPath(explicitLibraryPath);
            }

            lock (SyncLock)
            {
                if (_functions != null)
                {
                    if (normalizedExplicit == null || PathsEqual(_loadedPath, normalizedExplicit))
                    {
                        return _functions;
                    }

                    throw new InvalidOperationException(
                        $"kwasm_native is already loaded from '{_loadedPath}' and cannot be reloaded from '{normalizedExplicit}'.");
                }

                string resolvedPath = normalizedExplicit ?? Path.GetFullPath(GetDefaultLibraryPath());
                if (!File.Exists(resolvedPath))
                {
                    throw new DllNotFoundException($"Native runtime library not found at '{resolvedPath}'.");
                }

                IntPtr handle = LoadPlatformLibrary(resolvedPath);
                KwasmNativeFunctions functions = BindAllSymbols(handle, resolvedPath);

                _libraryHandle = handle;
                _loadedPath = resolvedPath;
                _functions = functions;
                return functions;
            }
        }

        private static string GetPlatformLibraryName()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return "kwasm_native.dll";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return "libkwasm_native.so";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return "libkwasm_native.dylib";
            }

            throw new PlatformNotSupportedException($"Unsupported OS platform: {RuntimeInformation.OSDescription}");
        }

        private static bool PathsEqual(string? left, string right)
        {
            StringComparison comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(left, right, comparison);
        }

        private static IntPtr LoadPlatformLibrary(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                IntPtr handle = LoadLibraryW(path);
                if (handle == IntPtr.Zero)
                {
                    int win32Error = Marshal.GetLastWin32Error();
                    string detail = new Win32Exception(win32Error).Message;
                    throw new DllNotFoundException(
                        $"LoadLibraryW failed for '{path}' (Win32 error {win32Error}: {detail}).");
                }

                return handle;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                IntPtr handle = UnixDlOpen(path, RtldNow | RtldLocalLinux);
                if (handle == IntPtr.Zero)
                {
                    string err = UnixDlError();
                    throw new DllNotFoundException($"dlopen failed for '{path}': {err}");
                }

                return handle;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                IntPtr handle = MacDlOpen(path, RtldNow | RtldLocalMacOs);
                if (handle == IntPtr.Zero)
                {
                    string err = MacDlError();
                    throw new DllNotFoundException($"dlopen failed for '{path}': {err}");
                }

                return handle;
            }

            throw new PlatformNotSupportedException($"Unsupported OS platform: {RuntimeInformation.OSDescription}");
        }

        private static KwasmNativeFunctions BindAllSymbols(IntPtr handle, string libraryPath)
        {
            return new KwasmNativeFunctions(
                BindSymbol<KwasmNativeDelegates.CallerMemReadDelegate>(handle, "kwasm_caller_mem_read", libraryPath),
                BindSymbol<KwasmNativeDelegates.CallerMemWriteDelegate>(handle, "kwasm_caller_mem_write", libraryPath),
                BindSymbol<KwasmNativeDelegates.EngineNewDelegate>(handle, "kwasm_engine_new", libraryPath),
                BindSymbol<KwasmNativeDelegates.EngineFreeDelegate>(handle, "kwasm_engine_free", libraryPath),
                BindSymbol<KwasmNativeDelegates.ModuleCompileDelegate>(handle, "kwasm_module_compile", libraryPath),
                BindSymbol<KwasmNativeDelegates.ModuleFreeDelegate>(handle, "kwasm_module_free", libraryPath),
                BindSymbol<KwasmNativeDelegates.ModuleGetEnvImportsDelegate>(handle, "kwasm_module_get_env_imports", libraryPath),
                BindSymbol<KwasmNativeDelegates.InstanceNewDelegate>(handle, "kwasm_instance_new", libraryPath),
                BindSymbol<KwasmNativeDelegates.InstanceFreeDelegate>(handle, "kwasm_instance_free", libraryPath),
                BindSymbol<KwasmNativeDelegates.TickDelegate>(handle, "kwasm_tick", libraryPath),
                BindSymbol<KwasmNativeDelegates.InitDelegate>(handle, "kwasm_init", libraryPath),
                BindSymbol<KwasmNativeDelegates.GetCommandManifestDelegate>(handle, "kwasm_get_command_manifest", libraryPath),
                BindSymbol<KwasmNativeDelegates.OnCommandDelegate>(handle, "kwasm_on_command", libraryPath),
                BindSymbol<KwasmNativeDelegates.OnAbortDelegate>(handle, "kwasm_on_abort", libraryPath),
                BindSymbol<KwasmNativeDelegates.SaveStateDelegate>(handle, "kwasm_save_state", libraryPath),
                BindSymbol<KwasmNativeDelegates.LoadStateDelegate>(handle, "kwasm_load_state", libraryPath));
        }

        private static T BindSymbol<T>(IntPtr handle, string symbolName, string libraryPath)
            where T : Delegate
        {
            IntPtr symbolPtr;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                symbolPtr = GetProcAddress(handle, symbolName);
                if (symbolPtr == IntPtr.Zero)
                {
                    int win32Error = Marshal.GetLastWin32Error();
                    string detail = new Win32Exception(win32Error).Message;
                    throw new EntryPointNotFoundException(
                        $"Missing native export '{symbolName}' in '{libraryPath}' (Win32 error {win32Error}: {detail}).");
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                UnixRawDlError();
                symbolPtr = UnixDlSym(handle, symbolName);
                if (symbolPtr == IntPtr.Zero)
                {
                    string err = UnixDlError();
                    throw new EntryPointNotFoundException(
                        $"Missing native export '{symbolName}' in '{libraryPath}': {err}");
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                MacDlErrorPtr();
                symbolPtr = MacDlSym(handle, symbolName);
                if (symbolPtr == IntPtr.Zero)
                {
                    string err = MacDlError();
                    throw new EntryPointNotFoundException(
                        $"Missing native export '{symbolName}' in '{libraryPath}': {err}");
                }
            }
            else
            {
                throw new PlatformNotSupportedException($"Unsupported OS platform: {RuntimeInformation.OSDescription}");
            }

            return Marshal.GetDelegateForFunctionPointer<T>(symbolPtr);
        }

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("libdl.so.2", EntryPoint = "dlopen", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlOpenSo2(string filename, int flags);

        [DllImport("libdl.so.2", EntryPoint = "dlsym", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlSymSo2(IntPtr handle, string symbol);

        [DllImport("libdl.so.2", EntryPoint = "dlerror", ExactSpelling = true)]
        private static extern IntPtr LinuxDlErrorSo2();

        [DllImport("libdl", EntryPoint = "dlopen", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlOpen(string filename, int flags);

        [DllImport("libdl", EntryPoint = "dlsym", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlSym(IntPtr handle, string symbol);

        [DllImport("libdl", EntryPoint = "dlerror", ExactSpelling = true)]
        private static extern IntPtr LinuxDlError();

        [DllImport("libc.so.6", EntryPoint = "dlopen", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlOpenLibC(string filename, int flags);

        [DllImport("libc.so.6", EntryPoint = "dlsym", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr LinuxDlSymLibC(IntPtr handle, string symbol);

        [DllImport("libc.so.6", EntryPoint = "dlerror", ExactSpelling = true)]
        private static extern IntPtr LinuxDlErrorLibC();

        [DllImport("libSystem.dylib", EntryPoint = "dlopen", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr MacDlOpen(string filename, int flags);

        [DllImport("libSystem.dylib", EntryPoint = "dlsym", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr MacDlSym(IntPtr handle, string symbol);

        [DllImport("libSystem.dylib", EntryPoint = "dlerror", ExactSpelling = true)]
        private static extern IntPtr MacDlErrorPtr();

        private static IntPtr UnixDlOpen(string filename, int flags)
        {
            if (_linuxDlLibrary == LinuxDlLibrary.LibDlSo2)
            {
                try
                {
                    return LinuxDlOpenSo2(filename, flags);
                }
                catch (DllNotFoundException)
                {
                    _linuxDlLibrary = LinuxDlLibrary.LibDl;
                }
            }

            if (_linuxDlLibrary == LinuxDlLibrary.LibDl)
            {
                try
                {
                    return LinuxDlOpen(filename, flags);
                }
                catch (DllNotFoundException)
                {
                    _linuxDlLibrary = LinuxDlLibrary.LibCSo6;
                }
            }

            return LinuxDlOpenLibC(filename, flags);
        }

        private static IntPtr UnixDlSym(IntPtr handle, string symbol)
        {
            switch (_linuxDlLibrary)
            {
                case LinuxDlLibrary.LibDlSo2:
                    return LinuxDlSymSo2(handle, symbol);
                case LinuxDlLibrary.LibDl:
                    return LinuxDlSym(handle, symbol);
                default:
                    return LinuxDlSymLibC(handle, symbol);
            }
        }

        private static IntPtr UnixRawDlError()
        {
            switch (_linuxDlLibrary)
            {
                case LinuxDlLibrary.LibDlSo2:
                    return LinuxDlErrorSo2();
                case LinuxDlLibrary.LibDl:
                    return LinuxDlError();
                default:
                    return LinuxDlErrorLibC();
            }
        }

        private static string UnixDlError()
        {
            IntPtr ptr = UnixRawDlError();
            return ptr == IntPtr.Zero ? "unknown dlerror" : (Marshal.PtrToStringAnsi(ptr) ?? "unknown dlerror");
        }

        private static string MacDlError()
        {
            IntPtr ptr = MacDlErrorPtr();
            return ptr == IntPtr.Zero ? "unknown dlerror" : (Marshal.PtrToStringAnsi(ptr) ?? "unknown dlerror");
        }
    }
}
