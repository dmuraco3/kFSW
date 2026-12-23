# kFSW Master Project Tracker

> **Living Source of Truth** — Keep this file up to date whenever a milestone finishes, a design decision changes, or a new KSP/runtime lesson is discovered (see [AGENTS.md](../AGENTS.md)).

**Repository:** `https://github.com/dmuraco3/kFSW`  
**Target Platform:** Kerbal Space Program 1.12.5 (`Unity 2019.4.18f1 LTS` / Mono / `.NET Framework 4.7.2`)  
**Last Updated:** 2026-12-23 (Milestone 7 implemented; pending live `C:\KSP_Dev` verification)

---

## 1. Milestone Tracker

| Milestone | Status | Commit | Summary & Test Baseline |
| :---: | :---: | :---: | :--- |
| **M0** | **Done** | `0bf79ad` | Repo skeleton, `.NET 8` solution (`kFSW.sln`), Cargo workspace (`src/kRust`), GitHub setup |
| **Plan** | **Done** | `cc4fe2b` | 5-pass Planning Gauntlet (Systems Red-Team + Player/DX Outsider Critic): 33 findings resolved across `docs/` |
| **M1** | **Done** | `8f3c002` | `kwasm_native` (`wasmi 2.0.6` Rust `cdylib`) + `kWASM` managed bridge + `kWASM.Tests` (0 B/tick GC, `< 1.2 µs/tick`) |
| **M2** | **Done** | `2a2910c` | `ModuleKFSWCore`, standalone parts (`kFSW-125`, `kFSW-R`), `TelemetrySampler`, `FlightControlInjector`, unified collapsible IMGUI Terminal (`CYCLES`, `CLEAR`, `RESUME`, `PARTS`, `INSPECT`, `TLM`, `ARCHIVE`) |
| **M3** | **Done** | `81c74a7` | `kRust` SDK (`krust-sys`, `krust-macros` `#[krust::app]`/`#[krust::commands]`, `krust`, `MockFlightContext`), Base64 `OnSave`/`OnLoad` state survival across `F5` → edit/recompile → `F9` |
| **M4** | **Done** | `311ea7e` | `CookedSteeringController` (`ITorqueProvider` + `vessel.MOI` cascaded PID), `kRust` steering helpers, `gravity_turn_m4.wasm` (verified live in KSP: **85.88 km × 83.26 km** hands-free orbit!) |
| **M5** | **Done** | `c48feaf` | Full kOS World API (38 host imports): generational `HandleTable`, `PartWorldService`, `OrbitWorldService`, `TargetAndVisualService` (`VECDRAW`), `kRust` RAII handles, `mun_transfer_m5.wasm` (verified live in KSP: hands-free Kerbin → Mun orbit!) |
| **M6** | **Done** | `d5df724` | `krust::task` cooperative `async`/`.await` executor (`wait_until`, `wait_for_duration`, `sleep_ut`, `join!`, `select!`), `FlashVolume` (512 KiB), `IpcRouter` multi-CPU bus, `TAG`/`LS`/`CAT`/`RM` terminal commands, `upper_m6.wasm` + `booster_m6.wasm` |
| **M7** | **Implemented** *(pending live `C:\KSP_Dev` verification)* | — | Tiered hardware parts (`T1`/`T2`/`T3` 512 KiB / 2 MiB / 8 MiB Flash, `cyclesPerTick`, capability bitmask + `KFSWGameParameters`), CommNet enforcement, Aero spaceplane `ModuleControlSurface` steering, `host_addon_call` (802), lifecycle hardening, cross-platform CI |
| **M8** | Planned | — | **Stretch Goal 1:** User-programmable custom in-game GUIs (ungated on all tiers, shared `InputLockManager`) & 10–20 Hz `Texture2D` live telemetry plots |
| **M9** | Planned | — | **Stretch Goal 2:** Toggleable Cosmic Radiation Bit-Flips (`SimulateCosmicSEU`) & 3-CPU 2-of-3 TMR Voting Groups (quorum-deduplicated host imports + peer state-copy scrub) |

### Current Automated Test Baseline (All 0 Warnings, 0 Errors)
- `src/kRust` (`cargo test --workspace`): **90 / 90 passed** (`no_std + alloc` `postcard` & `wasm32-unknown-unknown` verified; 0 warnings, 0 errors)
- `src/kWASM.Native` (`cargo test`): **17 / 17 passed** (0 warnings, 0 errors)
- `src/kWASM.Tests` (`dotnet test`): **309 / 309 passed** (0 warnings, 0 errors; +113 new test cases across `M7CareerTests.cs`, `AddonRegistryTests.cs`, `LifecycleStressTests.cs`)
- `kWASM` (`net472;net8.0`, zero `netstandard` ref) & `kFSW` (`net472`, deployed to `C:\KSP_Dev`): **0 warnings, 0 errors**
- Native binary parity: `GameData/kFSW/Plugins/PluginData/x86_64/kwasm_native.dll` SHA-256 matches `target/release/kwasm_native.dll` (`D262AA6AC7D1CB15FE5AFED08A7FBD3082A379CF59323EDD0CCA5172D0A29987`), exports `kwasm_module_get_env_imports`
- **Total:** **416 / 416 tests green**

---

## 2. Changelog

### 2026-12-23 — Milestone 7 (Implemented; Pending Live `C:\KSP_Dev` Verification)
- **Tiered Standalone Hardware Parts:**
  - Tier 1: `kfsw_core_125` & `kfsw_core_radial` (512 KiB Flash, 100k `cyclesPerTick`, `flightControl`).
  - Tier 2: `kfsw_core_t2_125` (2 MiB Flash, 500k `cyclesPerTick`, `precisionEngineering`).
  - Tier 3: `kfsw_core_t3_250` (2.5m `probeStackLarge`, 8 MiB Flash, 2M `cyclesPerTick`, `largeUnmanned`).
- **Capability Gating & Hardware Ceilings:**
  - Implemented `KfswCapabilities` bitmask (`COOKED_STEERING` unlocked at Tier 1; `CUSTOM_GUI` never tech-gated), load-time import inspection (`kwasm_module_get_env_imports` + `CapabilityGating.CheckModuleImports`), runtime import/control-mode gating (`ERR_CAPABILITY_UNSUPPORTED = -10`), and a `MaxCyclesPerTick` hardware ceiling on `CYCLES <n>` that cannot be bypassed by edited saves or `UnlockAllCapabilities`.
- **Difficulty Settings & Career Building Guards:**
  - Added `KFSWGameParameters` (`GameParameters.CustomParameterNode`) with `CapabilityGatingMode` (`AutoByGameMode` / `AlwaysUnlockAll` / `AlwaysEnforceTiers`, IL-verified to render cleanly via `DifficultyOptionsMenu.CreateDifficultWindow()` slider), `enforceCommNetForArchive`, and `enforceCommNetForRadioIpc`.
  - Split Career building-unlock guards cleanly in `OrbitWorldService`: conic patches require Tracking Station Lv2 (`PatchedConics`); maneuver nodes require both Tracking Station Lv2 and Mission Control Lv2 (`UnlockedFlightPlanning`), with a `ScenarioUpgradeableFacilities.Instance != null` guard.
- **EC Power Draw & `BROWNOUT` Hardening:**
  - Enforced `0 EC/s` when `IDLE` or `FAULTED`, added small-probe recovery cap, `coreEnabled` toggle & `HALT` support in `Brownout`, and preserved the fault icon across vessel unload/reload.
- **CommNet Signal & Blackout Enforcement:**
  - Enforced CommNet connectivity in `CommNetPolicy`, `StorageAndIpcService`, `IpcRouter` (`AbiError` overload), terminal `LOAD`/`RELOAD`/`LS archive`/`CAT --archive`, and `PollHotReload`, while keeping local Flash and same-vessel wired IPC always available. Uses cached typed delegates (`AreConnected`/`FindPath`) and a reused `CommPath` scratch buffer (zero per-call reflection or allocations).
- **`host_addon_call` (802) Extension Registry:**
  - Added `Core.AddonCallRegistry`, `Flight.AddonRegistry`, `KFSWHostDispatcher.HandleAddonCall`, and `krust` `FlightContext::addon_call` + `MockFlightContext` with a 256 KiB payload limit.
- **Aerodynamic `ModuleControlSurface` Steering:**
  - Added aerodynamic control-surface torque steering in `CookedSteeringController` + `CookedSteeringMath` (vacuum cutoff, Q ramp, `|authorityLimiter|` up to 150%, `ignorePitch/Yaw/Roll`, `deploy`/`ShieldedFromAirstream` guards) while keeping the `ModuleReactionWheel.operational` fix intact.
- **Lifecycle Hardening & Stress Tests:**
  - Added `onUndock`/`onStageSeparation`/`onVesselChange`/`onPartCouple` handling, vessel-ownership checks in `IsHandleTargetAlive`, IPC vessel ID sync, unload/reload and warp-exit handling, plus `M7CareerTests.cs`, `AddonRegistryTests.cs`, and `LifecycleStressTests.cs` (+113 `.NET` tests).
- **Cross-Platform CI & Native Build Scripts:**
  - Added `.github/workflows/ci.yml` (Windows x64, Linux x64, macOS `x86_64-apple-darwin` Rosetta 2, `kRust`, `kWASM`/`kWASM.Tests`) alongside `scripts/build-native.ps1` and `scripts/build-native.sh`.
- **Deployment Status:** Code, builds, and automated tests are complete and deployed to `C:\KSP_Dev` (live in-game verification pending; stale `C:\KSP_Dev\GameData\kFSW\Parts\kfsw_core_t3_125.cfg` requires manual removal).

### 2026-12-23 — Public Documentation Site (`website/`)
- Added the public `mdBook` documentation site in `website/` (`book.toml` with `navy` theme, search, and `site-url = "/kFSW/"`), targeting `https://dmuraco3.github.io/kFSW/`.
- Authored 22 content pages (23 `.md` files including `SUMMARY.md`) under `website/src/` across Getting Started, In-Game Guide, Writing Flight Software (`kRust`), kRust API Reference, Tutorials, Advanced (`kWASM` ABI), and Roadmap.
- Added `.github/workflows/pages.yml` (`mdBook v0.4.43` build and GitHub Pages deployment on `main` pushes touching `website/**` or the workflow, plus `workflow_dispatch`).
- Added `website/SCREENSHOT_CHECKLIST.md` for planned `website/src/images/` screenshot assets.

### 2026-12-23 — Milestone 6 (`d5df724`)
- Added `krust::task` (`std` and `no_std + alloc` cooperative `Executor`, drop-guarded TLS `with_cmd`/`with_tlm`, `wait_until`, `wait_for_duration`, `sleep_ut`/`sleep_met`, `join!`, `select!`, `TaskHandle::cancel`).
- Added `FlashVolume` (512 KiB quota, `ConfigNode` Base64 persistence, path/Windows-reserved-name validation) and `IpcRouter` (64-msg / 16 KiB bounded FIFO queues, same-vessel wired + physics-range radio routing).
- Added `StorageAndIpcService` (`host_fs_*`, `host_ipc_*`, Archive containment & `.wasm` write/delete protection), `ctx.fs()`, `ctx.ipc()`, and Layer 1 terminal commands `TAG`, `LS [flash|archive]`, `CAT <path> [--archive]`, and Flash-only `RM <path>`.
- Added cooperating dual-CPU examples `upper_m6.wasm` (`93.0 KiB`) & `booster_m6.wasm` (`80.5 KiB`).
- Synced remaining `fuelPerTick` references in `docs/ROADMAP.md` and `docs/ARCHITECTURE.md` to `cyclesPerTick`.

### 2026-12-22 — Milestone 5 (`c48feaf`)
- Implemented generational `u64` `HandleTable` and all 38 M5 World API host imports (`PartWorldService`, `OrbitWorldService`, `TargetAndVisualService` + `LineRenderer` `VECDRAW`).
- Added safe `kRust` RAII handle types (`Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, `Target`) and `MockWorld`.
- Built & live-verified `mun_transfer_m5.wasm` (Kerbin SOI conic-patch sweep, Mun SOI negative-Pe `CorrectingMunPe` guard, auto-warp with post-burn `CanRailsWarp` thrust check & 1x retry, solar panel `PartModule.do_event`, and live Mun orbit capture).
- Enabled Layer 1 & Layer 2 command draining in `ModuleKFSWCore.Update()` during loaded on-rails timewarp (`vessel.packed == true`).

### 2026-12-22 — Milestone 4 (`311ea7e`)
- Implemented `CookedSteeringMath` (critically damped cascaded attitude→rate→torque solver) and `CookedSteeringController` (`ITorqueProvider` + `vessel.MOI`, SAS arbitration, `TelemetryFrame.steering_error_rad`).
- Added `kRust` steering helpers (`steer_heading_pitch`, `steer_srf/orb_prograde`, `steer_srf/orb_retrograde`, `steer_normal`, `steer_radial_*`, `steer_vector_eci`) and `gravity_turn_m4.wasm` (vis-viva centered circularization).
- Fixed two major live-flight KSP discoveries: `Orbit.pos`/`vel` `.xzy` frame alignment (removed erroneous `Planetarium.Zup.WorldToLocal`) and `ModuleReactionWheel.operational` idle deadlock.
- Verified live in KSP 1.12.5: **85.88 km × 83.26 km** hands-free Kerbin orbit.

### 2026-12-22 — Milestone 3 (`81c74a7`)
- Created `src/kRust` crates (`krust-sys`, `krust-macros`, `krust`, `krust-examples` `ascent_m3.wasm` at `153.6 KiB`).
- Implemented `#[krust::app]` (`RefCell` singleton, panic hook → terminal, `serde_json`/`postcard` codecs), `#[krust::commands]` typed CLI + JSON manifest, `MockFlightContext`, and `StatePersistence` (`OnSave`/`OnLoad` Base64).
- Verified live in KSP 1.12.5: `F5` quicksave → add `#[serde(default)]` field → recompile `.wasm` → `F9` quickload + `RELOAD --keep-state`.

### 2026-12-22 — Milestone 2 (`2a2910c`)
- Implemented `ModuleKFSWCore`, `KFSWExecutive`, `TelemetrySampler`, `FlightControlInjector`, `KFSWHostDispatcher`, `CommandProcessor`, `ArchiveSettings`, and unified collapsible opaque dark IMGUI `TerminalWindow` with hover scroll lock & stable focus.
- Replaced temporary stock-pod patch with standalone parts `kfsw_core_125.cfg` & `kfsw_core_radial.cfg`.
- Multi-targeted `kWASM.csproj` (`net472;net8.0`) to eliminate `netstandard.dll` load failure in KSP 1.12.5 Mono, and moved `kwasm_native.dll` into `Plugins/PluginData/x86_64/` to avoid `AssemblyLoader` crash.

### 2026-12-22 — Milestone 1 (`8f3c002`)
- Implemented `src/kWASM.Native` (`wasmi 2.0.6` Rust `cdylib`, `catch_unwind` FFI, deterministic fuel/cycle metering, 16 MiB memory + 16,384 table caps) and `src/kWASM` (`LoadLibraryW`/`dlopen`, `SafeHandle` + `GCHandleType.Weak`, zero-GC 50 Hz `Tick`).
- Built headless `kWASM.Tests` suite + 4 `#![no_std]` `.wasm` fixtures.

### 2026-12-22 — Planning & Project Setup (`0bf79ad` .. `cc4fe2b`)
- Initialized Git repo, `.NET` solution, Cargo workspace, and completed 5-pass Planning Gauntlet (`docs/ARCHITECTURE.md`, `KWASM_ABI.md`, `KRUST_SDK.md`, `ROADMAP.md`, `GAUNTLET_LOG.md`).

---

## 3. Important Design Notes & Future Exploration
- **Heavy Off-Tick Compute (Not on Current Roadmap):** Running heavy numerical optimization (MPC/convex solvers) or onboard neural nets should be explored later as an async background coprocessor thread or external WebSocket/RPC bridge rather than blocking the 50 Hz `FixedUpdate()` loop (`ARCHITECTURE.md` §2.3).
- **SpaceX Booster Landings & KSP Physics Bubble:** `kFSW`'s multi-CPU + IPC + non-active vessel staging supports automated booster landings; stock KSP unloads unfocused vessels `> 2.25 km` away below `23 km` altitude, so full simultaneous upper-stage + booster landings pair naturally with **FMRS** or **Physics Range Extender (PRE)**.
- **`mun_transfer_m5` Auto-Staging:** Intentionally omitted so the user can implement it as a personal `kRust` exercise.
- **M4/M7 Actuator Note:** M4 excluded `ModuleControlSurface` aero torque; M7 adds aerodynamic control-surface torque steering in `CookedSteeringController` + `CookedSteeringMath` (vacuum cutoff, Q ramp, `|authorityLimiter|` up to 150%, `ignorePitch/Yaw/Roll`, `deploy`/`ShieldedFromAirstream` guards) alongside the `ModuleReactionWheel.operational` fix.
- **KSP 1.12.5 Difficulty UI & `SetDifficultyPreset` Quirk (M7):** `GameParameters.CustomParameterNode.SetDifficultyPreset` runs while `HighLogic.CurrentGame` is `null` during New Game creation (never dereference `HighLogic.CurrentGame` inside `SetDifficultyPreset`), and `DifficultyOptionsMenu.CreateDifficultWindow()` supports contiguous `enum` fields via `DialogGUISlider` (IL-verified for `KFSWGameParameters.CapabilityGatingMode`).
- **Pending `C:\KSP_Dev` Manual Cleanup (M7):** Before running live M7 verification in `C:\KSP_Dev`, manually delete the stale `C:\KSP_Dev\GameData\kFSW\Parts\kfsw_core_t3_125.cfg` part file (replaced by `kfsw_core_t3_250.cfg`).

---

## 4. Cross-Machine Local Dev Setup

### Windows x64 (Primary Gaming PC)
- **Tools:** Git, GitHub CLI (`gh`), .NET 8 SDK, Rust (`rustup` with `wasm32-unknown-unknown` + `x86_64-pc-windows-msvc`), Visual Studio 2022 Build Tools (**Desktop development with C++**).
- **KSP Dev Install:** `C:\KSP_Dev` (Stock + ModuleManager `4.2.3`).
- **Build & Deploy:** `dotnet build kFSW.sln --no-restore -p:DeployToKsp=true -m:1`

### macOS Apple Silicon (M1–M4)
- **Tools:** Git, .NET 8 SDK, Rust (`rustup`):
  ```bash
  rustup target add wasm32-unknown-unknown
  rustup target add x86_64-apple-darwin   # KSP 1.12.5 runs as x86_64 under Rosetta 2
  ```
- **Headless Dev (No KSP Required):** `cargo test` (`src/kRust`, `src/kWASM.Native`), `cargo build-wasm`, and `dotnet test src/kWASM.Tests/kWASM.Tests.csproj` all run natively on Apple Silicon.
- **Optional Local KSP Override:** Create a gitignored `Directory.Build.props.user` in the repo root setting `<KspInstallDir>` and `<KspManagedDir>` (on macOS Steam, Managed DLLs live inside `KSP.app/Contents/Resources/Data/Managed`).
