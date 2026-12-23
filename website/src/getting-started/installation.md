# Installation

## Requirements

### Playing with Prebuilt `.wasm` Programs
- **Kerbal Space Program:** `1.12.5` (Windows x64, Linux x64, or macOS under Rosetta 2 `x86_64`)
- **ModuleManager:** `4.2.3` (used by `kFSW` as its standard KSP dependency)

### Writing Your Own `kRust` Flight Software (Optional)
- **Rust toolchain (`rustup`):**
  ```bash
  rustup target add wasm32-unknown-unknown
  ```

### Building the KSP Mod from Source (Optional)
- **Git**
- **.NET 8 SDK** (builds `net472` assemblies for KSP 1.12.5 + `net8.0` headless tests)
- **Rust (`rustup`)** with `wasm32-unknown-unknown` and your host target (`x86_64-pc-windows-msvc`, `x86_64-unknown-linux-gnu`, or `x86_64-apple-darwin`)
- **Windows only:** Visual Studio 2022 Build Tools (**Desktop development with C++**)

---

## Installing `GameData/kFSW/`

Copy the `kFSW` folder into your KSP installation's `GameData/` directory alongside `ModuleManager.4.2.3.dll`:

```text
<KSP_ROOT>/
└── GameData/
    ├── ModuleManager.4.2.3.dll
    └── kFSW/
        ├── FlightSoftware/                  <-- Default Archive folder (.wasm programs)
        │   ├── ascent_m3.wasm
        │   ├── booster_m6.wasm
        │   ├── gravity_turn_m4.wasm
        │   ├── infinite_loop_test.wasm
        │   ├── launchpad_sign_test.wasm
        │   ├── mun_transfer_m5.wasm
        │   ├── telemetry_hello.wasm
        │   └── upper_m6.wasm
        ├── Parts/
        │   ├── kfsw_core_125.cfg            <-- kFSW-125 Inline Flight Computer (Tier 1)
        │   ├── kfsw_core_radial.cfg         <-- kFSW-R Radial Flight Computer (Tier 1)
        │   ├── kfsw_core_t2_125.cfg         <-- kFSW-250 Guidance Computer (Tier 2)
        │   └── kfsw_core_t3_250.cfg         <-- kFSW-900 Deep-Space Avionics Core (Tier 3)
        └── Plugins/
            ├── kFSW.dll
            ├── kWASM.dll
            └── PluginData/
                └── x86_64/
                    └── kwasm_native.dll     <-- (or libkwasm_native.so / .dylib)
```

### Important Native Binary Rules

1. **Keep native binaries inside `PluginData/`:** The unmanaged Rust engine binary (`kwasm_native.dll` on Windows, `libkwasm_native.so` on Linux, `libkwasm_native.dylib` on macOS) **must** reside in `GameData/kFSW/Plugins/PluginData/x86_64/`. KSP's `AssemblyLoader` skips `PluginData/` and crashes on startup if it scans an unmanaged binary outside `PluginData/`.
2. **macOS Apple Silicon (M1–M4):** KSP 1.12.5 runs on macOS under **Rosetta 2 (`x86_64`)**. Therefore `libkwasm_native.dylib` must be compiled for `x86_64-apple-darwin` on both Intel and Apple Silicon Macs:
   ```bash
   rustup target add x86_64-apple-darwin
   ```

---

## Default Archive & Included `.wasm` Fixtures

Out of the box, `kFSW` reads flight programs from:

```text
<KSP_ROOT>/GameData/kFSW/FlightSoftware
```

Eight prebuilt `.wasm` programs are shipped in `GameData/kFSW/FlightSoftware/` so you can fly immediately without installing Rust:

| Binary | Purpose |
| :--- | :--- |
| `telemetry_hello.wasm` | Minimal diagnostic guest with `ping` and `info` Layer 2 commands |
| `launchpad_sign_test.wasm` | Pad sign-convention verifier (`test pitch`, `test yaw`, `test roll`, `test rcs`, `test throttle`, `stop`) |
| `infinite_loop_test.wasm` | Deliberately exhausts `cyclesPerTick` to verify deterministic `CycleLimitExceeded` fault trapping (`CPU CYCLES` terminal banner / internal `OutOfFuel` status) |
| `ascent_m3.wasm` | M3 cyclic ascent demo with typed commands (`set_ap`, `mission_status`, `set_note`) |
| `gravity_turn_m4.wasm` | M4 hands-free Kerbin gravity turn & vis-viva circularization via cooked steering |
| `mun_transfer_m5.wasm` | M5 hands-free Kerbin → Mun transfer, conic-patch guard, auto-warp, and Mun orbit capture |
| `upper_m6.wasm` | M6 cooperating upper-stage guidance using `krust::task` async & IPC |
| `booster_m6.wasm` | M6 cooperating booster recovery controller communicating via `IpcRouter` |

---

## Building the Mod from Source (Developers)

If you cloned [https://github.com/dmuraco3/kFSW](https://github.com/dmuraco3/kFSW) and want to build and deploy `kFSW.dll`, `kWASM.dll`, and `kwasm_native` directly to your local KSP install:

1. By default, `Directory.Build.props` points `<KspInstallDir>` at `C:\KSP_Dev`. To point at your own KSP installation without dirtying Git, create a gitignored `Directory.Build.props.user` file in the repository root:
   ```xml
   <Project>
     <PropertyGroup>
       <KspInstallDir>D:\Games\Kerbal Space Program</KspInstallDir>
       <!-- On macOS Steam, Managed DLLs live inside KSP.app/Contents/Resources/Data/Managed -->
       <!-- <KspManagedDir>$(KspInstallDir)/KSP.app/Contents/Resources/Data/Managed</KspManagedDir> -->
     </PropertyGroup>
   </Project>
   ```
2. Build and deploy:
   ```bash
   dotnet build kFSW.sln --no-restore -p:DeployToKsp=true -m:1
   ```
   (Run `dotnet restore kFSW.sln` once first if NuGet packages are not yet restored.)
