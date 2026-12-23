# kFSW Master Project Tracker

> **Living Source of Truth** — Keep this file up to date whenever a milestone finishes, a design decision changes, or a new KSP/runtime lesson is discovered (see [AGENTS.md](../AGENTS.md)).

**Repository:** `https://github.com/dmuraco3/kFSW`  
**Target Platform:** Kerbal Space Program 1.12.5 (`Unity 2019.4.18f1 LTS` / Mono / `.NET Framework 4.7.2`)  
**Last Updated:** 2026-12-23 (post-Milestone 6, commit `d5df724`)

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
| **M7** | **Next** | — | Career Tiers (Tier 1/2/3 parts: 512 KiB / 2 MiB / 8 MiB Flash, `cyclesPerTick`, capability gating + `UnlockAllCapabilities`), CommNet enforcement, Aero spaceplane steering, `host_addon_call`, lifecycle hardening, cross-platform CI |
| **M8** | Planned | — | **Stretch Goal 1:** User-programmable custom in-game GUIs (ungated on all tiers, shared `InputLockManager`) & 10–20 Hz `Texture2D` live telemetry plots |
| **M9** | Planned | — | **Stretch Goal 2:** Toggleable Cosmic Radiation Bit-Flips (`SimulateCosmicSEU`) & 3-CPU 2-of-3 TMR Voting Groups (quorum-deduplicated host imports + peer state-copy scrub) |

### Current Automated Test Baseline (All 0 Warnings, 0 Errors)
- `src/kRust` (`cargo test --workspace`): **89 / 89 passed** (`no_std + alloc` `postcard` check also green)
- `src/kWASM.Native` (`cargo test`): **15 / 15 passed**
- `src/kWASM.Tests` (`dotnet test`): **196 / 196 passed**
- **Total:** **300 / 300 tests green**

---

## 2. Changelog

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
- **M4/M7 Actuator Note:** `ModuleControlSurface` aero torque is intentionally excluded in M4 and scheduled for M7's spaceplane/aero steering pass.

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
