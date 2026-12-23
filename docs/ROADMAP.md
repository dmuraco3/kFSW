# kFSW Engineering Roadmap

**Status:** Finalized (Pass 4 — Post-Gauntlet)  
**Test Environments:**
- **Headless CI / Unit Tests:** `src/kWASM.Tests` (`net8.0` xUnit) + `cargo test` (`src/kRust`, `src/kWASM.Native`)
- **In-Game Integration:** `C:\KSP_Dev` (KSP 1.12.5 Stock + ModuleManager, fast ~10–15s boot)

---

## Milestone Summary

| Milestone | Scope | Primary Exit Criterion |
| :---: | :--- | :--- |
| **M0** | Repo & Toolchain Skeleton | Solution & Cargo workspace build cleanly (**Done**) |
| **M1** | `kwasm_native` (`wasmi`) + `kWASM` Runtime | Headless xUnit tests execute `.wasm` at 50 Hz, enforce fuel traps, verify ABI struct layouts & `Caller` memory access |
| **M2** | `kFSW` Core `PartModule`, Raw Controls & MVP Terminal | Launch rocket in `C:\KSP_Dev` with minimal raw `.wasm` fixture; verify terminal input-lock, `ABORT`/`HALT`, hot-reload, and FRD control signs |
| **M3** | `kRust` SDK Core (`FlightSoftware`, Macros, Commands, Save/Load) | Quicksave mid-ascent, edit & recompile Rust `.wasm`, quickload, resume ascent with state intact |
| **M4** | Rocket & Probe Cooked Steering (`ITorqueProvider` + PID) | Hands-free Kerbin gravity turn & circularization into 85 km orbit across nimble probe & heavy multistage rocket |
| **M5** | Full kOS World API (Parts/Modules, Orbits/Patches, Nodes, Warp, Targets, `HUDTEXT`, `VECDRAW`) | Automated Mun transfer & orbit insertion using maneuver nodes, conic patches, timewarp, `PartModule` triggers, and `VECDRAW` |
| **M6** | `kRust` `async`/`.await` Layer + Flash FS + Multi-CPU IPC + Boot Files | Two-stage mission with `async` auto-stager + dual-CPU IPC handoff (within KSP physics range) + VAB boot files |
| **M7** | Career Tiers, CommNet, Power Draw, Aero Steering, Lifecycle Hardening & Cross-Platform | Tiered avionics `.cfg`s + capability gating, docking/undocking, rails warp, EC brownout, CommNet blackout, spaceplane aero steering pass, Linux/macOS builds |
| **M8** | **Stretch Goal 1:** Custom User-Programmable GUIs & Live Telemetry Plots | Guest `.wasm` renders custom slider/button window + 10–20 Hz live altitude/pitch plot in KSP |
| **M9** | **Stretch Goal 2:** Cosmic Radiation Bit-Flips (SEU) & Multi-CPU TMR Voting | Toggleable SEU bit-flip simulation survived hands-free by a 3-CPU 2-of-3 TMR Voting Group with automatic CPU scrub/reboot |

---

## Detailed Milestone Breakdown

### M1: `kwasm_native` (`wasmi`) + `kWASM` Managed Bridge
- **Deliverables:**
  - `src/kWASM.Native` Rust `cdylib` crate embedding latest stable `wasmi` (register-machine release, verified against crates.io at start of M1) with `catch_unwind`-guarded C FFI (`kwasm_engine_*`, `kwasm_module_*`, `kwasm_instance_*`, `kwasm_caller_mem_read/write`, `kwasm_tick`, `kwasm_init`, `kwasm_get_command_manifest`, `kwasm_on_command`, `kwasm_on_abort`, `kwasm_save_state`, `kwasm_load_state`).
  - `src/kWASM` C# explicit native loader (`LoadLibraryW`/`dlopen` + `GetProcAddress`/`dlsym`), `SafeHandle` wrappers, `GCHandle` instance pinning, static `try/catch`-guarded dispatch delegate, and `TelemetryFrame`/`ControlCommand` `[StructLayout(LayoutKind.Sequential)]` structs.
  - MSBuild target copying `kwasm_native.dll` to `GameData/kFSW/Plugins/PluginData/x86_64/`.
- **Verification (`kWASM.Tests`):**
  - Automated ABI layout test asserting `Marshal.SizeOf` and `Marshal.OffsetOf` match Rust `core::mem::size_of` / `offset_of!` for every struct (`TelemetryFrame`, `ControlCommand`, `PartInfo`, `BodyInfo`, `OrbitPatchInfo`, `VesselBounds`, `GuiEvent`).
  - Infinite-loop `.wasm` traps deterministically with `KWASM_OUT_OF_FUEL` in < 5 ms.
  - `memory.grow` stress test verifying `kwasm_caller_mem_read/write` and cached `u32` offsets never UAF.
  - Memory-bomb `.wasm` traps cleanly at 16 MiB cap.
  - 5,000-tick benchmark verifying `< 0.5 ms` average tick and zero steady-state GC allocations.

### M2: `kFSW` Core `PartModule`, Raw Controls & MVP Terminal
- **Deliverables:**
  - `ModuleKFSWCore` `PartModule` (strict `OnLoad` cache vs `OnStart` Flight init, 0 EC/s when `IDLE`, VAB `bootFile` selector & auto-reload on Revert) + standalone Flight Computer parts (`kFSW-125 Inline Flight Computer` and `kFSW-R Radial Flight Computer` under `GameData/kFSW/Parts/`).
  - `KFSWExecutive` `KSPAddon` + `ApplicationLauncher` toolbar button (with red fault tint + `ScreenMessage` alert on `FAULTED`/`BROWNOUT`/`OUT_OF_FUEL`).
  - Telemetry sampler (`Planetarium.Zup.WorldToLocal`, `Orbit.pos`/`vel`, `ang_vel_body = (-w.y, -w.x, -w.z)`, `steering_error_rad`) + buffered `OnFlyByWire` raw control injector + `sas_mode` support.
  - MVP IMGUI Terminal window (namespaced window IDs, strict `InputLockManager` cleanup on focus-loss/`onHideUI`/`onGameSceneLoadRequested`), unified collapsible **Flight Strip** (`host_set_status`, CPU cycle %, `HALT`/`RESUME`/`ABORT`/`RELOAD`), Layer 1 executive & inspection commands (`STATUS`, `LOAD`, `RELOAD`, `HALT`, `RESUME`, `REBOOT`, `ABORT`, `CYCLES`, `PARTS`, `INSPECT`, `TLM`, `ARCHIVE`, `CLEAR`, `HELP`), user-configurable external `Archive` directory (point directly at Cargo `target/`), and debounced file-watcher hot-reload.
  - Precompiled starter `.wasm` fixtures in `GameData/kFSW/FlightSoftware/` (decoupled from M3's `kRust` SDK) to verify telemetry & controls on the launchpad in 60 seconds.
- **Verification (`C:\KSP_Dev`):**
  - Load test fixture `.wasm` on launchpad, empirically verify FRD pitch/yaw/roll/RCS translation signs and `attitude_eci` both below and above 100 km, verify `Space` in terminal does not stage rocket, test `ABORT` fallback while guest is trapped in infinite loop, hot-reload `.wasm` mid-flight.

### M3: `kRust` SDK Core & State Persistence
- **Deliverables:**
  - `krust-sys`, `krust-macros` (`#[krust::app]`, `#[krust::commands]`), `krust` core (`FlightSoftware`, `FlightContext` + `MockFlightContext`, `TelemetryFrame`, `ControlCommand`, `krust::math`, `PidController`).
  - `ModuleKFSWCore.OnSave`/`OnLoad` Base64 state persistence (guarding `FAULTED`/`IDLE`/Editor) + `kfsw_get_command_manifest` integration into terminal `HELP` & tab-completion.
- **Verification:**
  - Native `cargo test` unit test of ascent logic via `MockFlightContext`.
  - In-game (`C:\KSP_Dev`): launch rocket, run custom command `set_ap 100`, quicksave (`F5`), add a `#[serde(default)]` field in Rust, recompile `.wasm`, quickload (`F9`), confirm mission resumes seamlessly.

### M4: Rocket & Probe Cooked Steering Manager
- **Deliverables:**
  - `CookedSteeringController`: `ITorqueProvider` torque aggregation (reaction wheels, RCS, engine gimbals), `vessel.MOI` inertia tracking, cascaded attitude/angular-rate PID, SAS override arbitration, and `TelemetryFrame.steering_error_rad` feedback.
  - `kRust` steering helpers (`steer_heading_pitch`, `steer_srf_prograde`, `steer_orb_prograde`, `steer_srf_retrograde`, `steer_orb_retrograde`, `steer_target`).
- **Verification (`C:\KSP_Dev`):**
  - Automated Kerbin orbit insertion across nimble probe and heavy multistage launcher with zero wild oscillation. *(Aerodynamic spaceplane control-surface tuning is deferred to M7 to keep M4 focused.)*

### M5: Full kOS World API
- **Deliverables:**
  - Generational handle table (`u64` index + generation) in `kFSW`.
  - Host imports & `kRust` RAII wrappers for Parts, dynamic `PartModule` reflection (`get/set_field`, `do_event`, `do_action`, `make_reference`), Resources, Vessel Bounds, Bodies, Terrain Altitude, Orbit Predictions & Conic Patches (`OrbitPatchInfo`), Timewarp Control (`host_warp_*`), Maneuver Nodes, Targets/Vessels/Docking Ports, `HUDTEXT`, `VECDRAW`.
- **Verification (`C:\KSP_Dev`):**
  - End-to-end Mun transfer & orbit insertion script using maneuver nodes, conic-patch encounter detection, automated timewarp, solar panel deployment via `PartModule.do_event`, and live `VECDRAW` burn vector visualization.

### M6: `async`/`.await`, Virtual Flash FS, Multi-CPU & Boot Files
- **Deliverables:**
  - `krust::task` cooperative single-threaded executor (`wait_until`, `sleep_ut`, `sleep_met`, `join!`, `select!`, drop-guarded TLS `with_cmd`).
  - `Archive` + per-CPU `Flash` virtual filesystem (`host_fs_*`) + VAB/SPH `bootFile` selector.
  - Multi-CPU control authority arbitration, non-active vessel stage activation, and `host_ipc_send`/`recv`.
- **Verification (`C:\KSP_Dev`):**
  - Two-stage orbital mission where upper stage and decoupled stage run independent `ModuleKFSWCore` CPUs within KSP's physics range, exchange staging handoff over IPC, and run `async` auto-staging watchdogs. *(Note: stock KSP unloads/deletes vessels >2.25 km away below 23 km altitude, so simultaneous booster+upper-stage testing is scoped to orbital/upper-atmosphere physics range.)*

### M7: Career Tiers, CommNet, Power Draw, Aero Steering, Lifecycle Hardening & Cross-Platform
- **Deliverables:**
  - Tiered `ModuleKFSWCore` Career parts (Tier 1/2/3 Flash 512 KiB / 2 MiB / 8 MiB, `cyclesPerTick`, `COOKED_STEERING` at Tier 1, `CUSTOM_GUI` ungated, `capabilities` bitmask enforced at load-time & runtime, plus `UnlockAllCapabilities` difficulty toggle that unlocks capability gating only).
  - Career building-unlock guards (`vessel.patchedConicSolver != null` and `GameVariables.Instance.UnlockedFlightPlanning`).
  - `ModuleKFSWCore` ElectricCharge draw (`0 EC/s` when `IDLE`) & brownout/recovery behavior.
  - CommNet signal/blackout enforcement for `Archive` & radio IPC.
  - `host_addon_call` extension registry.
  - Aerodynamic control-surface torque/steering pass for spaceplanes & atmospheric planes.
  - Stress tests for docking (`onPartCouple`), undocking, vessel switching, rails timewarp (`vessel.packed`), and unload/reload.
  - CI build scripts for Windows x64, Linux x64, and macOS `x86_64` `kwasm_native` binaries.

### M8 (Stretch Goal 1): User-Programmable Custom GUIs & Live Telemetry Plots
- **Deliverables:**
  - Retained-mode `host_gui_*` widget tree renderer in `kFSW` (Windows, Labels, Buttons, Sliders, Toggles, TextInputs sharing the terminal's `InputLockManager` focus guard, H/V Groups) with per-window event queues including `WINDOW_CLOSED`.
  - `host_plot_*` ring-buffer + `Texture2D` rasterizer at 10–20 Hz.
  - `kRust` `GuiWindow` / `GuiWidget` / `Plot` RAII wrappers + example ascent dashboard.
- **Verification (`C:\KSP_Dev`):**
  - Live ascent dashboard tweaking target apoapsis mid-flight via slider while plotting real-time altitude & pitch at 10–20 Hz with < 0.2 ms UI frame cost.

### M9 (Stretch Goal 2): Cosmic Radiation Bit-Flips (SEU) & Multi-CPU TMR Voting
- **Deliverables:**
  - Toggleable `SimulateCosmicSEU` difficulty setting (off by default) injecting periodic linear-memory bit-flips / transient faults into `wasmi` instances.
  - 3-CPU TMR Voting Group arbitration: 2-of-3 majority vote on `ControlCommand`, quorum-deduplicated side-effecting host imports (preventing 3× duplicate nodes/events/logs), and peer state-copy scrub (`kfsw_save_state` from healthy peer → `kfsw_load_state` into scrubbed CPU).
- **Verification (`C:\KSP_Dev`):**
  - Inject a forced bit-flip into 1 of 3 linked CPUs mid-ascent; verify the 2 healthy CPUs outvote it with zero attitude glitch, side-effecting imports execute once, and the faulted CPU automatically scrubs to the peers' current flight phase and rejoins the voting group.
