# kFSW Architecture Specification

**Status:** Finalized (Pass 4 — Post-Gauntlet)  
**Target Platform:** Kerbal Space Program 1.12.5 (`Unity 2019.4.18f1 LTS` / Mono / `.NET Framework 4.7.2`)  
**Primary OS:** Windows x64 (with Linux x64 and macOS x64/arm64 architectural support)

---

## 1. System Overview

**kFSW (Kerbal Flight Software)** is an onboard flight computer mod for KSP 1.12.5 that executes compiled WebAssembly (`.wasm`) flight software in-process on KSP's 50 Hz `FixedUpdate()` physics loop.

```mermaid
flowchart TD
    subgraph KSP["KSP 1.12.5 Process (Unity 2019.4 / Mono / net472)"]
        KFSW["kFSW.dll (net472)<br/>PartModule, Telemetry/Control Bus,<br/>Cooked Steering, Handle Table, Terminal & GUI"]
        KWASM["kWASM.dll (net472;net8.0)<br/>IKwasmRuntime, Safe P/Invoke,<br/>Flat-Struct Marshaling, Fuel Policy"]
        NATIVE["kwasm_native.dll (Rust cdylib)<br/>wasmi Register-Machine Interpreter,<br/>Deterministic Fuel Metering, Linear Memory"]
        GUEST["Guest Flight Software (.wasm)<br/>kRust (Rust wasm32-unknown-unknown) or C/C++"]
    end

    KFSW -->|"50 Hz FixedUpdate<br/>TelemetryFrame / ControlCommand"| KWASM
    KWASM -->|"Single Cdecl P/Invoke per tick<br/>(pinned unmanaged buffers)"| NATIVE
    NATIVE -->|"WASM32 Execution<br/>(fuel-metered)"| GUEST
    GUEST -->|"Host Imports (env.*)<br/>Handles, Flash FS, IPC, GUI"| NATIVE
    NATIVE -->|"Pinned Static Cdecl Callbacks<br/>(KwasmCaller* + catch_unwind/try-catch)"| KWASM
    KWASM --> KFSW
```

### Layer Responsibilities

| Layer | Artifact | Target / Language | Responsibility |
| :--- | :--- | :--- | :--- |
| **Host Mod** | `kFSW.dll` | `net472` / C# | `ModuleKFSWCore` `PartModule`, `KSPAddon` executive, KSP API & coordinate conversion, `OnFlyByWire` / cooked steering, generational handle table, `ConfigNode` persistence, IMGUI terminal & custom GUI renderer. |
| **Runtime Bridge** | `kWASM.dll` | `net472;net8.0` / C# | KSP-free runtime abstraction (`IKwasmRuntime`), explicit native library loader, pinned static callback registry, `SafeHandle` native wrappers, flat-struct ABI marshaling, deterministic fuel & memory policy. Ships pure `net472` in KSP 1.12.5 (no `netstandard.dll` dependency) and builds `net8.0` for headless `kWASM.Tests` xUnit tests. |
| **Native Engine** | `kwasm_native.dll` | Rust `cdylib` (`wasmi`) | Compiles/validates `.wasm` modules, instantiates fuel-metered `wasmi` stores, copies `TelemetryFrame`/`ControlCommand` directly in/out of WASM linear memory via cached `u32` offsets, exposes bounds-checked `KwasmCaller*` memory accessors, dispatches host imports behind `catch_unwind`. |
| **Guest SDK** | `krust` | Rust `wasm32-unknown-unknown` | Safe cyclic state machine (`FlightSoftware` trait), optional `async`/`.await` layer, `#[krust::commands]` telecommands, state serialization, RAII handle wrappers. |

---

## 2. WASM Runtime Decision

### 2.1 Candidate Evaluation (KSP 1.12.5 / Unity 2019.4 Mono)

| Candidate | `net472` / `netstandard2.0` | Deterministic Fuel Metering | Unity/Mono Signal Safety (VEH / `SIGSEGV`) | Modern `rustc` WASM Spec | Binary Size | Verdict |
| :--- | :---: | :---: | :---: | :---: | :---: | :--- |
| **`wasmi` (latest stable register-machine release) via custom Rust `cdylib`** | Full (custom P/Invoke) | First-class, built-in | **Zero risk** (pure interpreter, no JIT, no guard pages) | Full (MVP, sign-ext, bulk-memory, multi-value, SIMD) | ~0.9–1.5 MB stripped | **PRIMARY** |
| **Wasmtime C API (`wasmtime.dll`)** | Full (C API P/Invoke; NuGet pulls `System.Memory` deps) | First-class, built-in | **High risk by default** (4 GiB guard pages + VEH/`SIGSEGV` collide with Mono; requires `signals_based_traps(false)`) | Full | ~10–15 MB | **FALLBACK** |
| **WAMR (`iwasm.dll`)** | Full (C API P/Invoke) | Interpreter-only (recent PRs, ~15–30% overhead) | Low in interpreter mode | Good (CMake flags) | ~0.5–1.0 MB | Rejected (heavier CMake FFI maintenance than Cargo) |
| **`WACS` (`Wacs.Core`)** | **Incompatible** (`netstandard2.1` / C# 9+) | Yes | Zero | Full | Managed | Rejected (cannot load in Unity 2019.4) |
| **`WebAssembly-for-.NET`** | Dropped `netstandard2.0` in current releases | **None** (CIL emit cannot safely stop infinite loops) | Zero | Partial | Managed | Rejected (no fuel metering) |

### 2.2 Selected Primary Runtime: `wasmi` via `kwasm_native` Rust `cdylib`

1. **Zero Unity/Mono Stability Hazards:** Unity 2019.4's Mono runtime relies on Windows Vectored Exception Handling (VEH) and Unix `SIGSEGV` handlers for `NullReferenceException`, stack-overflow checks, and GC write barriers. JIT runtimes with virtual-memory guard pages (like default Wasmtime) conflict directly with these handlers and cause hard process crashes. `wasmi` is a pure register-machine interpreter with no `RWX` pages and no signal handlers.
2. **Deterministic Fuel Metering:** Every WASM instruction deducts fuel natively inside `wasmi`. Infinite loops or runaway guidance math trap cleanly with `OutOfFuel` in microseconds without ever stalling Unity's `FixedUpdate()` thread.
3. **Single-Crossing 50 Hz Hot Path:** Wrapping `wasmi` in a thin Rust `cdylib` (rather than binding raw `wasmi_c_api`) lets `kWASM` execute an entire 50 Hz `tick(dt)` — writing `TelemetryFrame`, refueling, invoking `kfsw_tick`, and reading `ControlCommand` — in **one `Cdecl` P/Invoke call** with zero managed heap allocations.
4. **Toolchain Synergy:** This repository already requires Rust (`rustup`) for `kRust`. Building `kwasm_native` is a standard `cargo build --release` crate in `src/kWASM.Native` (exact `wasmi` crate version verified against crates.io at M1).

### 2.3 Concrete Fallback: Wasmtime C API

`kWASM` isolates the backend behind `IKwasmEngine` / `IKwasmInstance`. If future workloads require JIT throughput beyond `wasmi`, a Wasmtime C API backend can be swapped in with:
- `wasmtime_config_consume_fuel_set(cfg, true)`
- `wasmtime_config_signals_based_traps_set(cfg, false)`
- `wasmtime_config_memory_guard_size_set(cfg, 0)`

> **Future Exploration (Not on Current Roadmap) — Heavy Off-Tick Compute:** Running heavy numerical optimization (e.g., convex MPC trajectory solvers) or onboard neural nets is an exciting educational/experimental direction, but likely does not belong synchronously inside KSP's main 50 Hz `FixedUpdate()` physics loop. Future research should evaluate an **async background coprocessor** (a dedicated worker thread exchanging snapshots/results via lock-free queues) or an **external WebSocket/RPC bridge** to the user's host machine.

---

## 3. Native DLL Loading, FFI Safety & Mono P/Invoke Strategy

### 3.1 Platform Binary Layout
```text
GameData/kFSW/Plugins/
├── kFSW.dll
├── kWASM.dll
└── PluginData/
    └── x86_64/
        ├── kwasm_native.dll       (Windows x64)
        ├── libkwasm_native.so     (Linux x64)
        └── libkwasm_native.dylib  (macOS x64 — runs on Apple Silicon via Rosetta 2)
```
*Why `PluginData/x86_64/`?* KSP's `AssemblyLoader` scans all `.dll` files in `GameData/` (except directories named `PluginData/`) and calls `Version.Parse(FileVersionInfo.FileVersion)` on them—which throws `ArgumentNullException` and hangs `GameDatabase.LoadObjects` on native Rust DLLs. Placing `kwasm_native.*` inside `PluginData/x86_64/` keeps KSP's `AssemblyLoader` completely away from it while `NativeLoader` loads it explicitly via `LoadLibraryW`/`dlopen`.
*Note on Apple Silicon:* KSP 1.12.5 on macOS is strictly an `x86_64` binary (executing under Rosetta 2 on M-series Macs). Because an `x86_64` process can only load `x86_64` dynamic libraries, `libkwasm_native.dylib` targets `x86_64-apple-darwin` and covers both Intel and Apple Silicon Macs for as long as KSP 1.12.5 runs on macOS.

### 3.2 Explicit Preload & Manual Symbol Binding
Unity/Mono on KSP 1.12.5 does **not** add `GameData/kFSW/Plugins/PluginData/x86_64/` to the native DLL search path, and calling `SetDllDirectory` mutates process-wide state (risking conflicts with other mods).

`kWASM` therefore uses **explicit dynamic loading**:
1. Locate `pluginDir = Path.GetDirectoryName(typeof(NativeLoader).Assembly.Location)`.
2. Construct `nativePath = Path.Combine(pluginDir, "x86_64", platformLibName)`.
3. Load via `kernel32.dll!LoadLibraryW(nativePath)` on Windows (`dlopen(nativePath, RTLD_NOW | RTLD_LOCAL)` on Linux/macOS). The native library stays loaded for process lifetime (never `FreeLibrary`'d) to avoid unloading code still referenced by Mono finalizers.
4. Resolve each exported C symbol once via `GetProcAddress` / `dlsym` and bind to `[UnmanagedFunctionPointer(CallingConvention.Cdecl)]` delegates via `Marshal.GetDelegateForFunctionPointer`.
5. Never call bare `[DllImport("kwasm_native")]` — this eliminates Mono's permanent negative DLL-load caching and surfaces exact `GetLastWin32Error()` / `dlerror()` diagnostics if a binary is missing.

### 3.3 FFI Crash Boundaries, `GCHandle` Pinning & Zero-GC Hot Path
- **Mandatory Panic/Exception Boundaries (Zero UB):**
  - Every `extern "C"` export in `kwasm_native` **must** wrap its body in `std::panic::catch_unwind`, converting any Rust panic into `KWASM_ERR_INTERNAL` and writing the panic message into `err_buf` (never unwinding across FFI).
  - Every static C# `[UnmanagedFunctionPointer(CallingConvention.Cdecl)]` host callback **must** wrap its body in `try { ... } catch (Exception ex)`, logging the exception and returning `ERR_INTERNAL` (never throwing a managed exception across Rust frames).
- **Safe `wasmi::Caller` Memory Access:** During a host import callback, `kwasm_native` passes a transient opaque `KwasmCaller*` pointer into C#. C# reads/writes guest linear memory exclusively through `kwasm_caller_mem_read` / `kwasm_caller_mem_write` (bounds-checked against `memory.data(&caller)`). `kwasm_native` caches only `u32` linear-memory offsets (`tlm_ptr`, `cmd_ptr`, `scratch_ptr`) — never raw `uint8_t*` pointers across guest execution — so `memory.grow` can never cause use-after-free.
- **Delegate & Instance Pinning:**
  - All C#→Native host-import callbacks are **static** methods stored in a `static readonly` table for process lifetime (never GC'd).
  - Each `KwasmInstance` allocates a `GCHandle.Alloc(this, GCHandleType.Weak)` passed as `user_data` to `kwasm_instance_new` (avoiding a self-rooting strong-handle cycle that would defeat `SafeHandle` finalization) and calls `GC.KeepAlive(this)` in the `finally` block of every native invocation so `this` remains reachable while native code holds `user_data`. Native pointers (`KwasmEngine*`, `KwasmModule*`, `KwasmInstance*`) are wrapped in `SafeHandle` subclasses; `GCHandle.Free()` is invoked strictly **after** `kwasm_instance_free(inst)` returns.
- **Zero-GC 50 Hz Hot Path:** Each `ModuleKFSWCore` pre-allocates one reusable `TelemetryFrame`, one `ControlCommand` (passed via `fixed` pointer), and a pre-allocated scratch `byte[]` buffer for string/slice marshaling. Target: **0 B/tick managed GC allocation** in steady state.
- **Single-Threaded & Non-Reentrant:** A `KwasmInstance` is invoked exclusively on Unity's main thread and is strictly non-reentrant. Terminal commands, `ABORT`, `RELOAD`, and `OnSave` requests arriving from UI/callbacks are queued and executed strictly between `kwasm_tick` calls.

---

## 4. KSP 1.12.5 Integration & Execution Pipeline

### 4.1 Core KSP Classes
- **`KFSWExecutive` (`[KSPAddon(KSPAddon.Startup.Flight, false)]`)**: Manages active flight computers across loaded vessels, routes inter-CPU messages, manages shared IMGUI windows & `InputLockManager` locks, and coordinates file-watcher hot-reload. Subscribes to `GameEvents.onGameSceneLoadRequested` and `GameEvents.onHideUI` for deterministic cleanup.
- **`ModuleKFSWCore` (`PartModule`)**: Hosted on standalone `kFSW` Flight Computer parts under `GameData/kFSW/Parts/` (`kFSW-125 Inline Flight Computer` and `kFSW-R Radial Flight Computer`, placed under **Control** in the VAB/SPH rather than patched onto stock `ModuleCommand` pods/probes). Owns:
  - One `KwasmInstance` (isolated linear memory + fuel counter + generational handle table).
  - Virtual flash storage directory (`Flash` volume) + shared `Archive` access.
  - Per-CPU terminal ring buffer & command dispatcher.
  - Per-CPU `CookedSteeringController`.
  - Configurable ElectricCharge power draw (`ecPerSecond`, default `0.05 EC/s` while `RUNNING`/`PAUSED`, **`0 EC/s` while `IDLE`** so multi-pod craft do not silently drain batteries; transitions to `BROWNOUT` if vessel EC hits `0`, resuming automatically when power returns; includes a VAB toggle to disable unused cores).
  - Buffered `ControlCommand` applied during `OnFlyByWire`.

### 4.2 50 Hz `FixedUpdate()` Execution Order
```mermaid
sequenceDiagram
    participant Unity as Unity FixedUpdate (50 Hz)
    participant Core as ModuleKFSWCore
    participant Native as kwasm_native (wasmi)
    participant Guest as Guest .wasm
    participant FBW as Vessel OnFlyByWire

    Unity->>Core: FixedUpdate()
    Note over Core: Guard: vessel != null && loaded && !packed && EC > 0
    Core->>Core: Sample KSP state → TelemetryFrame (SI, RH)
    Core->>Core: Drain pending Telecommands & IPC queue
    Core->>Core: Zero-initialize ControlCommand (fail-safe)
    Core->>Native: kwasm_tick(inst, &tlm, &cmd, fuel_budget)
    Native->>Guest: kfsw_tick(tlm_ptr, cmd_ptr)
    Guest-->>Native: Host imports (via KwasmCaller*) + return
    Native-->>Core: KwasmStatus (OK / OUT_OF_FUEL / TRAP)
    Note over Core: On Trap/OutOfFuel: enter FAULTED state,<br/>zero buffered cmd, log to terminal
    Core->>Core: Buffer ControlCommand & apply discrete triggers<br/>(stage, AG, SAS/SASMode, RCS)
    Unity->>FBW: OnFlyByWire(FlightCtrlState)
    FBW->>Core: Apply buffered raw FBW or CookedSteering output
```

### 4.3 Control Injection, Staging & SAS Arbitration
KSP invokes control hooks in order: `OnPreAutopilotUpdate` → Stock SAS (`vessel.Autopilot`) → `OnFlyByWire` → `OnPostAutopilotUpdate`. Because `PartModule.FixedUpdate()` has no guaranteed order relative to `Vessel.FixedUpdate()`, `ModuleKFSWCore` buffers the latest `ControlCommand` and applies it inside **`vessel.OnFlyByWire`** (re-bound automatically on `GameEvents.onPartCouple` / `onVesselCreate`).
- **Fail-Safe Zeroing:** `ControlCommand` is **zero-initialized before every `kfsw_tick`**. If a guest omits a field or traps, controls safely release instead of latching stale values.
- **Control Modes** (bitmask in `ControlCommand.mode_flags`):
  - `NONE`: Pass-through; player and stock SAS retain full control.
  - `RAW_ATTITUDE`: Writes `FlightCtrlState.pitch`, `yaw`, `roll` (clamped `[-1, 1]`). If `OVERRIDE_SAS` is set, disables stock SAS to prevent dual-controller oscillation.
  - `COOKED_STEERING`: Host-side `CookedSteeringController` computes angular error quaternion, aggregates positive/negative torque per axis from `ITorqueProvider` (`ModuleReactionWheel`, `ModuleRCSFX`, `ModuleGimbal`, `ModuleControlSurface`) against `vessel.MOI`, and drives cascaded angular-rate / attitude PIDs into `FlightCtrlState`. Torque/MOI cache is invalidated on `GameEvents.onVesselWasModified` and refreshed smoothly as mass/thrust change.
  - `THROTTLE`: Overrides `FlightCtrlState.mainThrottle` (`[0, 1]`). On transition from `THROTTLE` active → released, optionally syncs `FlightInputHandler.state.mainThrottle` to the last commanded throttle (preventing sudden snap-back to the player's pre-flight slider position).
  - `TRANSLATION`: Overrides `FlightCtrlState.X`, `Y`, `Z` (`[-1, 1]`) mapped from FRD axes (see §5).
  - `WHEEL`: Overrides `wheelThrottle` / `wheelSteer`.
- **Stock `SASMode`:** `ControlCommand.sas_mode` allows selecting KSP stock SAS modes (`StabilityAssist`, `Prograde`, `Retrograde`, `Normal`, `Antinormal`, `RadialOut`, `RadialIn`, `Target`, `AntiTarget`, `Maneuver`) via `vessel.Autopilot.SetMode(...)`.
- **Active vs Non-Active Vessel Staging:** If `vessel.isActiveVessel`, `discrete_triggers.STAGE` calls `StageManager.ActivateNextStage()`. For non-active loaded vessels (e.g., a decoupled booster within physics range), `kFSW` activates parts in `vessel.currentStage - 1` directly (`part.activate(...)`) so a booster CPU can **never** accidentally stage the player's active vessel!
- **Multi-CPU Arbitration:** If multiple `ModuleKFSWCore` parts exist on the same vessel, only CPUs with `ControlAuthority == Active` write to `FlightCtrlState` (default: primary CPU on root/control-from-here part, deterministic tie-break by `part.flightID`).

---

## 5. Coordinate Frames, Attitude & Sign Conventions

All ABI values use **SI units** (`m`, `m/s`, `m/s²`, `kg`, `N`, `N·m`, `rad`, `rad/s`, `Pa`, `K`, `s`) and **64-bit `double` (`f64`)** for positions, velocities, orbits, and time.

KSP's internal coordinate system has five notorious traps: (1) Unity is left-handed Y-up, (2) below `body.inverseRotThresholdAltitude` (~100 km on Kerbin) Unity world space switches to a **rotating** frame (`Planetarium.InverseRotation`), (3) `FloatingOrigin` shifts world origin every ~6 km, (4) `Krakensbane` shifts local rigidbody velocity, and (5) `vessel.ReferenceTransform.up` (`+Y`) is the rocket's nose.

**`kFSW` eliminates all five traps at the host boundary** by exposing strictly **Right-Handed** frames:

| Frame Name | Origin | Basis Vectors (Right-Handed, `+X × +Y = +Z`) | Exact KSP 1.12.5 Conversion |
| :--- | :--- | :--- | :--- |
| **`BodyInertial` (ECI)** | `mainBody` center | `+X`: Universal ref longitude `0°` in equatorial plane<br/>`+Y`: `90°` east in equatorial plane<br/>`+Z`: Celestial North Pole | **Positions & Velocities:** `vessel.orbit.pos` and `vessel.orbit.vel` are already body-centered, right-handed Z-up (`+Z` = North) in KSP's active `Planetarium.Zup` local frame (verified in KSP 1.12.5 IL: `OrbitDriver.TrackRigidbody` passes `(CoMD - body.position).xzy` into `Orbit.UpdateFromStateVectors`, whose `Zup.LocalToWorld` cancels `UpdateFromFixedVectors`'s `Zup.WorldToLocal`). For arbitrary Unity Y-up world-space vectors `v_world`, convert with **`v_world.xzy`** (i.e. `(v.x, v.z, v.y)`) — do **not** call `Planetarium.Zup.WorldToLocal(v_world).xzy`, which double-rotates relative to `orbit.pos`/`orbit.vel` below 100 km. Surface velocity: `vessel.srf_velocity.xzy`. |
| **`BodyFixed` (ECEF)** | `mainBody` center (rotates with body) | `+X`: Prime meridian (`lat=0, lon=0`)<br/>`+Y`: `lat=0, lon=90°E`<br/>`+Z`: North Pole | Construct orthonormal basis from `e_x = body.GetSurfaceNVector(0, 0)`, `e_y = body.GetSurfaceNVector(0, 90)`, `e_z = body.GetSurfaceNVector(90, 0)` (in world space, all in degrees) and dot against `(worldPos - body.position)`, or rotate `BodyInertial` by `-body.directRotAngle * Mathf.Deg2Rad` around `+Z`. |
| **`Topocentric` (ENU)** | Vessel CoM | `+X`: Local East<br/>`+Y`: Local North<br/>`+Z`: Local Up (radial outward) | In ECI: `Up = pos_eci.normalized`. `rawEast = cross((0, 0, 1), Up)`. Pole fallback: if `rawEast.sqrMagnitude < 1e-12`, use `East = (0, 1, 0)`; else `East = rawEast.normalized`. `North = cross(Up, East)`. |
| **`VesselBody` (FRD)** | Vessel CoM (`vessel.ReferenceTransform`, queried every tick) | `+X`: Forward / Rocket Nose (`Ref.up`)<br/>`+Y`: Starboard / Right (`Ref.right`)<br/>`+Z`: Ventral / Down (`Ref.forward`) | Verify RH: in Unity LH, `Ref.up ×_LH Ref.right = -Ref.forward`, so in RH `Ref.up ×_RH Ref.right = +Ref.forward` (`+X × +Y = +Z`). |

### Attitude, Angular Velocity & Control Sign Conventions
- **`attitude_eci` (`Quatd`, Hamilton `(x, y, z, w)`):** Active rotation transforming a vector from `VesselBody` (FRD) into `BodyInertial` (ECI): `v_eci = q ⊗ v_body ⊗ q*`. Constructed each tick by transforming `Ref.up`, `Ref.right`, `Ref.forward` into `BodyInertial` (`c0 = ToEci(Ref.up)`, `c1 = ToEci(Ref.right)`, `c2 = ToEci(Ref.forward)`) and converting the resulting orthonormal 3×3 rotation matrix `[c0 | c1 | c2]` to a unit Hamilton quaternion.
- **`ang_vel_body` (`Vec3d`, `rad/s`):** Right-handed angular velocity in `VesselBody` FRD (`+x` = roll right, `+y` = pitch up, `+z` = yaw right). Because KSP's `vessel.angularVelocity` is in left-handed `ReferenceTransform` coordinates `(pitch_x, roll_y, yaw_z)`, the exact right-handed conversion is:
  ```csharp
  // KSP vessel.angularVelocity is LH (x=pitch, y=roll, z=yaw)
  // RH FRD (x=roll, y=pitch, z=yaw) requires permuting (y,x,z) AND negating all 3 axes:
  ang_vel_body = new Vec3d(-w.y, -w.x, -w.z);
  ```
- **Control Axis Sign Mapping (`ControlCommand` → `FlightCtrlState`):**
  - `pitch` (`+1` = pitch nose up / dorsal, `-1` = pitch down) → `FlightCtrlState.pitch`
  - `yaw` (`+1` = yaw right / starboard, `-1` = yaw left) → `FlightCtrlState.yaw`
  - `roll` (`+1` = roll right / clockwise looking forward, `-1` = roll left) → `FlightCtrlState.roll`
  - FRD Translation: `translate_x` (`+1` fore / H) → `-FlightCtrlState.Z`; `translate_y` (`+1` starboard / L) → `-FlightCtrlState.X`; `translate_z` (`+1` ventral/down / K) → `FlightCtrlState.Y` (verified empirically in M2 on launchpad).
- **KSP Angle Unit Quirk:** In KSP 1.12.5, `orbit.inclination`, `orbit.LAN`, `orbit.argumentOfPeriapsis`, `vessel.latitude`, and `vessel.longitude` are in **degrees** (host multiplies by `π / 180`), whereas `orbit.trueAnomaly` is **already in radians** (passed through directly).

---

## 6. Two-Layer NASA F'/cFS Command System

Flight software must remain controllable even if guest code enters an infinite loop, panics, or traps. `kFSW` implements a two-layer command executive:

### Layer 1: Built-In Host Executive Commands (Always Available)
Handled directly in C# by `ModuleKFSWCore` regardless of guest VM state:
- `STATUS` — Displays VM state (`IDLE`, `RUNNING`, `PAUSED`, `FAULTED`, `BROWNOUT`), loaded `.wasm` hash/path, CPU cycles used last tick / peak cycles, memory usage, and active control authority.
- `LOAD <path>` — Loads a `.wasm` binary from `Archive` or `Flash` into the CPU (validates ABI version, calls `kfsw_init`).
- `RELOAD [--keep-state | --clean]` — Hot-reloads the current `.wasm` file from disk, preserving serialized `State` by default (`--keep-state`) or starting fresh (`--clean`).
- `HALT` — Immediately halts guest execution, zeroes buffered controls, releases cooked steering, transitions to `PAUSED`.
- `RESUME` — Resumes execution of a `PAUSED` program after `HALT` (also available as a dynamic `HALT`/`RESUME` toggle button).
- `REBOOT` — Destroys and recreates the `wasmi` store, clears all handles, clears transient state, runs boot file if configured.
- `ABORT [reason]` — **Immediate host-level safety action**:
  1. Queues invocation of optional guest `kfsw_on_abort(reason_ptr, reason_len)` with a dedicated emergency cycle limit (500k cycles).
  2. If the guest returns `ABORT_HANDLED (1)`, the guest takes over abort guidance (e.g., launch escape tower / RTLS).
  3. If the guest is `FAULTED`, traps, exceeds its cycle limit, or returns `ABORT_UNHANDLED (0)`, the host immediately fires KSP's stock `KSPActionGroup.Abort` and cuts throttle to `0`.
- `CYCLES [limit]` — Inspects or overrides per-tick CPU cycle limit (legacy alias: `FUEL`; backed by `wasmi` instruction fuel metering).
- `CLEAR` — Clears the terminal log buffer.
- `PARTS [filter]` — Lists parts on the current vessel (index, name, tag, stage) for quick discovery without compiling a `.wasm`.
- `INSPECT <part_idx>` — Prints all `PartModule` names, `BaseField`s, `BaseEvent`s, and `BaseAction`s on a part (replaces kOS's REPL for discovering KSP reflection string names).
- `TLM` — Prints a formatted live snapshot of key `TelemetryFrame` fields (altitude, orbit, velocity, attitude, mass, thrust, stage).
- `LS [flash|archive]` — Lists files and byte sizes on virtual `Flash` (default) or host `Archive`.
- `CAT <path> [--archive]` — Prints a UTF-8 text file from `Flash` (default) or `Archive` (capped at 8 KiB; binary/`.wasm` files print a summary notice).
- `RM <path>` — Deletes a file from virtual `Flash` (Flash-only; host `Archive` files cannot be deleted from the terminal).
- `HELP [cmd]` — Lists both Layer 1 host commands and Layer 2 guest commands (with typed signatures & descriptions).

### Layer 2: Extensible Guest Telecommands (`#[krust::commands]`)
- On `LOAD`, the host queries `kfsw_get_command_manifest` to retrieve a UTF-8 JSON manifest of guest-registered commands (`name`, `summary`, typed parameter list).
- When the user types a command in the terminal (e.g., `set_ap 120 --inc 28.5`), the host checks Layer 1 first; if not a built-in command, it queues the command string for `kfsw_on_command` on the next `FixedUpdate` (strictly before `kfsw_tick`).

---

## 7. Persistence, Quicksave/Quickload & Vessel Lifecycle

### 7.1 Strict `OnLoad` vs `OnStart` Separation
KSP invokes `PartModule.OnLoad(ConfigNode)` during game startup on **part prefabs** (`vessel == null`), in the **VAB/SPH editor**, and in Flight *before* `OnStart()` completes.
- **`OnLoad(ConfigNode node)`:** **ONLY** parses and caches raw serialized fields (`programPath`, `programSha256`, `vmState`, `stateSchemaVersion`, `stateBase64`, `bootFile`, `cpuTag`, `flashFiles`). Never creates a `KwasmInstance` or touches `vessel`.
- **`OnStart(StartState state)`:** Guarded by `if (!HighLogic.LoadedSceneIsFlight || state == StartState.Editor || vessel == null) return;`. Initializes the `KwasmInstance`, loads `.wasm` from `programPath` (or `bootFile` on fresh launch), calls `kfsw_load_state` if `stateBase64` is present (falling back to `kfsw_init` on mismatch), and subscribes to `vessel.OnFlyByWire` and `GameEvents`.

### 7.2 State Survival Across Quicksave AND Mid-Mission Recompile
- **Never** dump raw WASM linear memory into `.sfs` save files (raw memory snapshots break if the user edits and recompiles `.wasm` and bloat save files by megabytes).
- In `OnSave(ConfigNode node)`:
  - If in Editor or `vmState == IDLE`, write metadata (`bootFile`, `cpuTag`, `flashFiles`) only.
  - If in Flight and `vmState` is `RUNNING` or `PAUSED`, invoke `kfsw_save_state` (dedicated 500k fuel budget, max 256 KiB payload) and Base64-encode into `stateBase64` (guaranteed newline-free for `ConfigNode`).
  - If `vmState == FAULTED`, **do not** call into the poisoned VM; persist the last good cached `stateBase64` alongside `vmState = FAULTED`.

### 7.3 Vessel Lifecycle & Timewarp Edge Cases
- **Docking (`GameEvents.onPartCouple`)**: Re-binds `vessel.OnFlyByWire` to the surviving `Vessel`; preserves both CPUs' states and invalidates vessel-scoped handles cleanly.
- **Staging / Undocking (`GameEvents.onVesselWasModified`, `onVesselCreate`)**: Re-scans `ITorqueProvider`, refreshes `vessel` reference for decoupled cores so independent cores continue running cleanly.
- **On-Rails Timewarp (`vessel.packed == true`)**: By default, `kFSW` suspends `kfsw_tick` while `vessel.packed` is true, and resumes on unpack with `RESUMED_FROM_WARP` set in `TelemetryFrame.flags`. (An opt-in low-rate rails-warp wake mode at 1 Hz is available for warp-to-node monitoring.)
- **Unloaded Vessels (`!vessel.loaded`)**: Execution pauses; state remains serialized in `PartModule`.
- **Cleanup (`OnDestroy` & `onGameSceneLoadRequested`)**: Unsubscribes all `GameEvents` and `vessel.OnFlyByWire`, releases `InputLockManager` locks, disposes `KwasmInstance` `SafeHandle`, and frees its `GCHandle`.

---

## 8. Multi-CPU, Virtual Flash Storage, IPC & AddOn Bridge

- **Virtual Storage:**
  - `Archive`: Defaults to `GameData/kFSW/FlightSoftware/` (pre-populated with 2–3 precompiled example `.wasm` binaries for 60-second out-of-the-box testing), and is **user-configurable to any directory on disk** in `kFSW` settings (so developers can point `Archive` straight at Cargo's `target/wasm32-unknown-unknown/release/` folder for zero-copy hot-reload!). Gated by CommNet connection if CommNet realism mode is enabled.
  - `Flash` (per-CPU volume): Local non-volatile storage persisted per `ModuleKFSWCore` (always accessible regardless of CommNet blackout), with tiered byte quotas (512 KiB / 2 MiB / 8 MiB).
  - Boot files: Configurable per part in VAB/SPH (`bootFile`), plus optional "auto-reload last program on Revert to Launch" so tuning ascent scripts doesn't require re-typing `LOAD` every launch.
- **Inter-CPU Messaging (IPC):**
  - Each `ModuleKFSWCore` has a `cpuTag` (e.g., `"booster"`, `"upper_stage"`).
  - Bounded FIFO message queues (`host_ipc_send`/`recv`) work across CPUs on the same vessel (wired bus) and across loaded vessels within physics range (radio bus, optionally CommNet-gated).
- **CommNet & AddOn Bridge:**
  - Exposes `CommNetVessel` signal strength, home connection status, and signal delay.
  - Extensible `host_addon_call(addon_id, op_id, ...)` hook for future third-party mod bridges (FAR, RealFuels, Trajectories, AGX).

### 8.1 Career Progression & Computer Tiers
To fit naturally into KSP Career & Science modes, `ModuleKFSWCore` supports **tiered avionics parts** configured in `.cfg` files across three hardware axes (with Flash quotas sized realistically for compiled Rust `std` `.wasm` binaries using size-optimized release profiles):

| Tier | Tech Node (Target) | Flash Volume | CPU Cycles / Tick (`50 Hz`) | Hardware Capabilities (`capabilities` bitmask) |
| :---: | :--- | :---: | :---: | :--- |
| **Tier 1** *(Early Flight Computer)* | Flight Control / Electrics | 512 KiB | ~100k | `RAW_CONTROL`, **`COOKED_STEERING`**, basic telemetry, staging, terminal/telecommands, local `Flash` |
| **Tier 2** *(Guidance Computer)* | Precision Eng. / Automation | 2 MiB | ~500k | Adds `ORBIT_SOLVER`, `MANEUVER_NODES`, `TIMEWARP`, `PART_REFLECTION` |
| **Tier 3** *(Deep-Space Avionics Core)* | Large Probes / Unmanned Tech | 8 MiB | ~2M+ | Adds `IPC_RADIO`, `TMR_VOTING` (stretch), ultra-low power & mass |

- **QoL Never Gated:** **`CUSTOM_GUI` & live telemetry plots (M8) are never tech-gated** — player visualization/dashboards work on all tiers.
- **Enforcement:**
  - **Load-Time Import Inspection:** On `LOAD`, `kWASM` inspects the `.wasm` module's import table before calling `kfsw_init` and rejects binaries requiring unsupported capabilities with a clear diagnostic (e.g., *"Cannot load `mun_transfer.wasm`: requires `MANEUVER_NODES` (Tier 2+ CPU)"*).
  - **Runtime Guard:** Calling a gated host import or control mode returns `ERR_CAPABILITY_UNSUPPORTED (-10)`.
- **Settings Toggle (`UnlockAllCapabilities`):** A KSP Difficulty Settings toggle (default `false` in Career, `true` in Sandbox) disables **feature/capability gating only**, while **CPU speed (`cyclesPerTick`) and Flash volume continue to scale with hardware tier** so upgrading avionics remains meaningful.

---

## 9. UI Architecture (MVP Terminal + Stretch Goal Custom GUIs)

### 9.1 MVP: In-Game Terminal (`IMGUI`)
- Dockable/draggable `GUI.Window` per selected `ModuleKFSWCore`, toggled via KSP's `ApplicationLauncher` toolbar button.
- **Deterministic Window IDs:** All `kFSW` IMGUI windows allocate IDs from a dedicated 32-bit namespace (`0x4B460000 + nextId++`) to prevent collisions with stock KSP and other mods.
- Scrollable monospace log ring buffer (color-coded by severity), command input bar with history (`Up`/`Down`), Tab-completion from the merged Layer 1 + Layer 2 manifest, and one-click **Reload `.wasm`** / **HALT** / **ABORT** buttons.
- **Strict Input Locking:** Whenever the terminal text field has keyboard focus, applies `InputLockManager.SetControlLock(ControlTypes.ALL_SHIP_CONTROLS | ControlTypes.STAGING | ControlTypes.ACTIONS_ALL | ControlTypes.TIMEWARP, "kFSW_Terminal_" + id)`. Locks are cleared every frame when unfocused/hidden, AND unconditionally on `GameEvents.onHideUI` (`F2`), `GameEvents.onGameSceneLoadRequested`, `OnDisable()`, and `OnDestroy()`.
- **File Watcher Hot-Reload:** Optional toggle polls the loaded `.wasm` file's last-write timestamp on the UI thread (debounced ~200 ms) and triggers `RELOAD --keep-state`.
- **Unified Collapsible Terminal / Flight Strip & Fault Alerts:** The terminal and compact flight strip are a single collapsible window (default opaque dark theme) toggled on/off by the `FW` toolbar button. Clicking `STRIP` collapses it into a 2-line status bar showing CPU state, program, CPU cycle % bar, `ctx.set_status(...)`, and `RELOAD`/`HALT|RESUME`/`ABORT`/`EXPAND`/`X`; hovering over the window locks camera scroll zoom. On any `FAULTED`, `BROWNOUT`, or `OUT_OF_FUEL` (displayed as `CPU CYCLES` / cycle limit exceeded) transition, `kFSW` **always** emits a prominent red KSP `ScreenMessage` banner and tints the toolbar icon red even if the window is closed.

### 9.2 Stretch Goal: User-Programmable Custom GUIs & Live Telemetry Plots
Architected upfront as a **retained-mode widget tree** over the handle ABI:
- Guest creates a window (`host_gui_window_create`) and adds typed widgets (`Label`, `Button`, `Slider`, `Toggle`, `TextInput`, `HGroup`, `VGroup`, `Plot`) during `init()`/`restore()`, storing the RAII handles on `Self`.
- Host renders the widget tree in `OnGUI` (IMGUI); user interactions (including `WINDOW_CLOSED`) are queued per-window and drained via `host_gui_poll_events(window_h, ...)` on `FixedUpdate`.
- **Shared Input Locking:** Focused `TextInput` widgets in custom GUIs share the exact same `InputLockManager` guard as the terminal so typing into a custom box can never accidentally stage or throttle the rocket.
- **Live Telemetry Plots:** Guest creates a `Plot` handle with fixed capacity and pushes `(x, y)` samples (`host_plot_push_sample`). Host maintains a fixed ring buffer and rasterizes into a `Texture2D` (`SetPixels32` + `Apply(false)`) at 10–20 Hz — zero shaders, clean `GUI.Window` clipping, negligible CPU/GC cost.

### 9.3 Stretch Goal 2: Cosmic Radiation Bit-Flips (SEU) & Multi-CPU TMR Voting
*(Scheduled after Custom GUIs & Live Plots)*
- **Toggleable Realism Setting (`SimulateCosmicSEU`, default `false`):** Periodically injects Single-Event Upsets (flipping a random bit in a `wasmi` instance's linear memory or triggering a transient CPU fault), optionally scaled by altitude, radiation belts, or solar proximity.
- **Triple Modular Redundancy (TMR) Voting Groups:** Players can link **3 `ModuleKFSWCore` parts** into a TMR Voting Group running the same `.wasm` binary on identical `TelemetryFrame` inputs:
  - **2-of-3 Majority Vote:** `kFSW` votes on `ControlCommand` every tick; if one CPU diverges or traps due to a bit-flip, the other two outvote it cleanly.
  - **Quorum-Deduplicated Side Effects:** Side-effecting host imports (`host_node_create`, `host_module_do_event`, `host_fs_write`, `host_ipc_send`, `host_log`) are buffered across the 3 CPUs during the tick and executed **once** on 2-of-3 quorum agreement (preventing 3× duplicate nodes/events/logs).
  - **Peer State-Copy Scrub:** When a corrupted CPU is detected, the host logs the SEU, recreates its `wasmi` store, and restores it by calling `kfsw_save_state()` on a healthy majority peer → `kfsw_load_state()` into the scrubbed CPU (instead of `kfsw_init()`, which would desync its flight phase back to `Prelaunch`).

---

## 10. Full kOS Feature Parity Matrix

| kOS Capability | `kFSW` / `kWASM` / `kRust` Equivalent | Target Milestone |
| :--- | :--- | :---: |
| Raw Flight Controls (`SHIP:CONTROL`) | `ControlCommand` raw FBW fields + `sas_mode` | M2 |
| Cooked Steering (`LOCK STEERING`) | Host `CookedSteeringController` (`ITorqueProvider` + MOI + cascaded PID) | M4 |
| Vessel Telemetry, Resources, Staging, Bounds | `TelemetryFrame` + Resource/Stage/Bounds host queries | M2 / M5 |
| Orbits, Conic Patches, Bodies, Terrain (`POSITIONAT`, `NEXTPATCH`, `TERRAINHEIGHT`) | `Orbit`, `OrbitPatchInfo`, `Body` & `host_body_terrain_altitude` APIs | M5 |
| Maneuver Nodes (`NODE`, `ADD`, `REMOVE`) | `ManeuverNode` handle API | M5 |
| Timewarp Control (`WARP`, `WARPTO`) | `host_warp_set_rate` / `host_warp_to` / `host_warp_cancel` | M5 |
| Targets, Vessels & Docking Ports (`CONTROLFROM`) | `host_vessel_list`, `host_target_*`, `host_docking_port_*`, `host_part_make_reference` | M5 |
| Parts & Dynamic `PartModule` (`GETFIELD`/`SETFIELD`/`DOEVENT`/`DOACTION`) | Generational `Part` & `PartModule` reflection host imports | M5 |
| `HUDTEXT` & `VECDRAW` | `host_hud_text` (`ScreenMessages`) & `host_vecdraw_*` (`LineRenderer`) | M5 |
| `WAIT UNTIL`, `WHEN`/`ON` Triggers | Cyclic State Machine + optional `kRust` `async`/`.await` (`wait_until`, `select!`, watchdogs) | M3 / M6 |
| Archive, Local Volume, Boot Files | `Archive` + per-CPU `Flash` virtual FS + VAB `bootFile` field | M6 |
| Multi-CPU & Inter-CPU Messaging | Multiple `ModuleKFSWCore` + `host_ipc_send/recv` | M6 |
| Terminal & Interactive Commands | MVP IMGUI Terminal + Two-Layer NASA F'/cFS Command System | M2 / M3 |
| CommNet, Power Draw & AddOn Hooks | `ecPerSecond` brownout + `host_commnet_status` + `host_addon_call` | M7 |
| kOS `GUI` + Live Plots (Stretch) | Retained-mode `host_gui_*` widget handles + `Texture2D` `host_plot_*` | M8 |
