# kFSW Planning Gauntlet Log

**Date:** 2026-12-22  
**Process:** 4-Pass Unattended Engineering Gauntlet (Pass 1 Research → Pass 2 Draft Specs → Pass 3 Fresh Adversarial Red-Team Critique → Pass 4 Patch & Finalize)

---

## Executive Summary

A fresh, independent Red-Team Spec Critic reviewed all four Pass 2 draft documents (`ARCHITECTURE.md`, `KWASM_ABI.md`, `KRUST_SDK.md`, `ROADMAP.md`) and surfaced **24 concrete engineering issues** (9 Critical, 10 Major, 5 Minor). **All 24 issues were resolved directly in Pass 4.**

---

## Resolution Log

### CRITICAL Findings (9/9 Resolved)

| # | Issue Identified by Red-Team Critic | Resolution Applied in Pass 4 |
| :---: | :--- | :--- |
| **1** | **Missing panic/exception boundaries across `extern "C"` FFI** (Rust panic unwinding into Mono or C# exception crossing Rust frames = UB/crash). | Mandated `std::panic::catch_unwind` on every `kwasm_native` C export and `try/catch` inside every static C# host callback (`ARCHITECTURE.md` §3.3, `KWASM_ABI.md` §6). |
| **2** | **No safe `wasmi::Caller` memory access + `memory.grow` UAF risk** (no read/write exports in C FFI; raw pointers invalidate on `memory.grow`). | Added opaque transient `KwasmCaller*` + bounds-checked `kwasm_caller_mem_read`/`write` exports and specified `u32` offset caching with fresh `memory.data_mut` borrows (`ARCHITECTURE.md` §3.3, `KWASM_ABI.md` §3, §6). |
| **3** | **50 Hz handle leak / singleton premature-free trap** (`main_body_handle`/`target_handle` inside `TelemetryFrame`). | Replaced handles in `TelemetryFrame` with non-owning `main_body_id: i32` and `target_type: u32`; added explicit owning queries (`host_body_current()`, `host_target_current()`) (`KWASM_ABI.md` §1, §4.2, §5.4–5.5). |
| **4** | **`BodyInertial` (ECI) broken below 100 km (`Planetarium.InverseRotation`) & `BodyFixed` degrees/radians bug.** | Specified `Orbit.pos`/`vel` and `Planetarium.Zup.WorldToLocal(...).xzy` for ECI (handling rotating world space below `inverseRotThresholdAltitude`) and `body.GetSurfaceNVector` / `directRotAngle` (deg→rad) for ECEF (`ARCHITECTURE.md` §5). |
| **5** | **`attitude_eci` unspecified, `ang_vel_body` missing sign inversion, RCS translation axes not FRD.** | Defined active Hamilton `attitude_eci` from `[ToEci(Ref.up) \| ToEci(Ref.right) \| ToEci(Ref.forward)]`, exact `ang_vel_body = (-w.y, -w.x, -w.z)`, and FRD-aligned `translate_x/y/z` with exact `FlightCtrlState` sign mapping (`ARCHITECTURE.md` §5, `KWASM_ABI.md` §4.3). |
| **6** | **`PartModule.OnLoad` runs on prefabs at KSP boot & before `OnStart` (`vessel == null`).** | Strictly separated `OnLoad` (caches raw `ConfigNode` strings only) from `OnStart` (Flight-only VM init, `.wasm` load, `OnFlyByWire` registration) (`ARCHITECTURE.md` §7.1). |
| **7** | **Rust proc-macro impossibility:** `#[kfsw::app]` cannot see `#[kfsw::commands]` on a separate `impl` block. | Standardized on `#[krust::commands]` implementing `krust::CommandHandler` and `#[krust::app(commands)]` wiring the exports — zero duplicate symbols (`KRUST_SDK.md` §2–3). |
| **8** | **`async` `krust::cmd::trigger_stage()` aliasing UB & unspecified `sleep` clock.** | Specified drop-guarded TLS cell active strictly during `Executor::poll(tlm, cmd)` via `with_cmd(...)`, and explicit `sleep_ut` (`tlm.ut`) / `sleep_met` (`KRUST_SDK.md` §4). |
| **9** | **`GuiWindow` RAII handles dropped at end of `init()` in Example 2 + global vs per-window event polling.** | Stored GUI handles on `Self` (`AscentUi` created in `init()`/`restore()`) and added `window_h` parameter to `host_gui_poll_events` (`KWASM_ABI.md` §5.9, `KRUST_SDK.md` §6). |

### MAJOR Findings (10/10 Resolved)

| # | Issue Identified by Red-Team Critic | Resolution Applied in Pass 4 |
| :---: | :--- | :--- |
| **10** | Unspecified struct layouts (`PartInfo`, `BodyInfo`, `GuiEvent`, `KwasmHostCallbacks`), missing `host_gui_widget_get_text`, missing `out_sender_len_ptr` in `host_ipc_recv`, unspecified `VecDraw` frame. | Added exact `#[repr(C)]` offset tables for all structs, added `host_gui_widget_get_text` and `out_sender_len_ptr`, and added explicit `frame` enum to `host_vecdraw_*` (`KWASM_ABI.md` §4.4, §5.6, §5.8, §5.9, §6). |
| **11** | `kwasm_native` C FFI missing `kwasm_get_command_manifest`, `KwasmStatus` enum, unified `err_buf`, and 64 KiB vs 256 KiB scratch contradiction. | Added `kwasm_get_command_manifest`, defined `KwasmStatus`, unified `err_buf`/`out_fuel_consumed`, and standardized 256 KiB scratch buffer with explicit `[0..4096)` / `[4096..262144)` command partitioning (`KWASM_ABI.md` §2.2, §3, §6). |
| **12** | `GCHandle` pinning & native library/engine disposal lifecycle unspecified. | Documented `GCHandle` freed strictly after `kwasm_instance_free`, `SafeHandle` wrappers, process-lifetime native DLL, and `onGameSceneLoadRequested` disposal (`ARCHITECTURE.md` §3.2–3.3, §7.3). |
| **13** | `ControlCommand` "zeroed/previous" contradiction & `ABORT` recursion ambiguity. | Mandated host zero-initializes `ControlCommand` before every `kfsw_tick`, and `discrete_triggers.ABORT` fires stock Abort directly without re-entering `kfsw_on_abort` (`ARCHITECTURE.md` §4.3, `KWASM_ABI.md` §3, §4.3). |
| **14** | `OnSave` called when VM is `FAULTED`, `IDLE`, or in Editor. | Guarded `kfsw_save_state` to Flight `RUNNING`/`PAUSED` only; `FAULTED` persists last good cached blob without calling into poisoned VM (`ARCHITECTURE.md` §7.2). |
| **15** | `FixedUpdate` vs `OnFlyByWire` ordering, non-active vessel staging (`StageManager` stages active vessel!), and throttle snap-back. | Buffered `ControlCommand` for `OnFlyByWire`, added per-vessel stage activation for non-active vessels, and documented `FlightInputHandler.state.mainThrottle` sync on release (`ARCHITECTURE.md` §4.3). |
| **16** | IMGUI `GUI.Window` ID collisions & sticky `InputLockManager` on `F2` / scene change. | Allocated dedicated `0x4B460000` window ID namespace and added lock cleanup on `onHideUI`, `onGameSceneLoadRequested`, `OnDisable`, and `OnDestroy` (`ARCHITECTURE.md` §9.1). |
| **17** | `FlightContext` undefined/unused, `serde_json` vs `no_std` contradiction, `static mut` Rust 2024 hazard. | Defined `FlightContext` as mockable host facade (`MockFlightContext` for `cargo test`), clarified `std` (`serde_json`) vs `no_std` (`postcard`), and mandated `RefCell<Option<T>>` singleton (`KRUST_SDK.md` §2). |
| **18** | Core kOS parity gaps blocking M5/M6 (conic patches, timewarp, targets/vessels/docking ports, terrain height, `sas_mode`, vessel bounds, EC brownout). | Added `OrbitPatchInfo`, `host_warp_*`, `host_target_*`/`host_vessel_list`/`host_docking_port_*`, `host_body_terrain_altitude`, `ControlCommand.sas_mode`, `VesselBounds`, and `ecPerSecond` brownout policy (`ARCHITECTURE.md` §4.1, §4.3, §10; `KWASM_ABI.md` §4.3–4.4, §5.3–5.5). |
| **19** | Roadmap sequencing/realism (M2 before M3 `kRust`, spaceplane aero in M4, stock KSP 2.25 km physics range in M6 RTLS). | Added raw fixture `.wasm` in M2, moved aero spaceplane steering to M7, and scoped M6 dual-CPU IPC test to KSP's orbital/upper-atmosphere physics range (`ROADMAP.md` M2, M4, M6, M7). |

### MINOR Findings (5/5 Resolved)

| # | Issue | Resolution |
| :---: | :--- | :--- |
| **20** | Stale line anchor in `KWASM_ABI.md`. | Updated to heading anchor `#5-coordinate-frames-attitude--sign-conventions`. |
| **21** | ENU pole singularity & KSP `trueAnomaly` already in radians. | Added pole fallback (`sqrMagnitude < 1e-12`) and explicit degree-vs-radian table note (`ARCHITECTURE.md` §5). |
| **22** | Hard-pinned `wasmi` `v2.0.5` version string. | Specified latest stable register-machine `wasmi` release verified against crates.io at M1 (`ARCHITECTURE.md` §2.1, `ROADMAP.md` M1). |
| **23** | Layout verification of `TelemetryFrame` (`416` B) & `ControlCommand` (`112` B). | Re-verified after Pass 4 field updates (`main_body_id`/`target_type`/`body_rot_angle`, `sas_mode`/`_pad0`): both remain exact `416` B and `112` B, align `8`, zero implicit padding. |
| **24** | Single-thread / non-reentrancy invariant on `KwasmInstance`. | Added explicit invariant and `KWASM_REENTRANT` status code (`ARCHITECTURE.md` §3.3, `KWASM_ABI.md` §2.2, §6). |

---

## Pass 5: Player & Rust DX Outsider Critic Review (9/9 Resolved)

A second independent critic (persona: veteran KSP + kOS player & intermediate Rust developer) audited the finalized specs for Career balance, onboarding friction, SDK ergonomics, and QoL. All 9 findings were resolved:

| # | Severity | Issue Identified | Resolution Applied |
| :---: | :---: | :--- | :--- |
| **25** | HIGH | Tier 1 Flash (64 KiB) cannot fit default `std` + `serde_json` Rust `.wasm` binaries (~150–400 KiB). | Increased Flash tiers to **512 KiB / 2 MiB / 8 MiB** and documented size-optimized `[profile.release]` (`ARCHITECTURE.md` §8.1, `KRUST_SDK.md` §1). |
| **26** | HIGH | Gating `COOKED_STEERING` at Tier 2 and `CUSTOM_GUI` at Tier 3 hurts early Career fun and QoL. | Moved `COOKED_STEERING` to Tier 1 and made `CUSTOM_GUI` ungated across all tiers (`ARCHITECTURE.md` §8.1, `ROADMAP.md` M7). |
| **27** | HIGH | Phantom APIs & footguns in `KRUST_SDK.md` Example 1 (`steering_error_deg()`, `current_ut()`, ambiguous `steer_prograde`, `trigger_abort()` vs `on_abort()`, launch clamp staging). | Added `steering_error_rad: f64` at `TelemetryFrame` offset 408, added `wait_for_duration(...)`, split `steer_srf_prograde` / `steer_orb_prograde`, renamed `trigger_stock_abort()`, and guarded prelaunch staging (`KWASM_ABI.md` §4.2, `KRUST_SDK.md` §4 & §6). |
| **28** | HIGH | Onboarding friction: manual `.wasm` copy to `GameData`, `bootFile` deferred until M6. | Made `Archive` configurable to any host directory (e.g., Cargo `target/`), added precompiled starter `.wasm` fixtures, and pulled `bootFile` / Revert auto-reload forward to M2 (`ARCHITECTURE.md` §8, `ROADMAP.md` M2). |
| **29** | MEDIUM | Silent faults when terminal is closed & no compact status HUD before M8. | Added red `ScreenMessage` fault banner + red toolbar tint + compact collapsible Flight Strip (`host_set_status`) in M2 (`ARCHITECTURE.md` §9.1, `KWASM_ABI.md` §5.1). |
| **30** | MEDIUM | Missing Layer 1 inspection commands to discover KSP `PartModule` field/event string names without compiling a `.wasm`. | Added `PARTS [filter]`, `INSPECT <part_idx>`, and `TLM` Layer 1 terminal commands (`ARCHITECTURE.md` §6, `ROADMAP.md` M2). |
| **31** | MEDIUM | Career `patchedConicSolver == null` before Tracking Station Lv2 & idle multi-pod EC drain. | Guarded `patchedConicSolver` / `UnlockedFlightPlanning` (`ERR_UNSUPPORTED`) and set `IDLE` EC draw to `0 EC/s` (`ARCHITECTURE.md` §4.1, `KWASM_ABI.md` §5.4). |
| **32** | MEDIUM | M9 TMR voting: 3× duplicate side-effecting host imports & `kfsw_init()` scrub desyncing phase back to `Prelaunch`. | Specified quorum-deduplicated side effects and peer state-copy scrub (`kfsw_save_state` → `kfsw_load_state`) (`ARCHITECTURE.md` §9.3, `ROADMAP.md` M9). |
| **33** | LOW | M8 `TEXT_INPUT` widgets need `InputLockManager` focus guard & `WINDOW_CLOSED` handling. | Shared terminal's `InputLockManager` guard across `TEXT_INPUT`, added `WINDOW_CLOSED` event, and updated Example 2 to return `Result` (`ARCHITECTURE.md` §9.2, `KWASM_ABI.md` §4.4, `KRUST_SDK.md` §6). |

---

## Milestone 7 Implementation Gauntlet (Round 1)

**Date:** 2026-12-23  
**Process:** `1× fresh Adversarial Code Reviewer (Model: "pro")` → `flash` fix workers → full build & automated test re-verification (Round 2 `pro` re-audit skipped per policy since Round 1 surfaced **0 Critical** findings).

### Executive Summary
- **Round 1 Review Findings:** **0 Critical, 6 Major, 9 Minor**
- **Fixes Applied:** All **6 Major** findings, quick **Minor** items, and **2 xUnit analyzer warnings** were resolved and re-verified at **0 warnings, 0 errors, 416 / 416 tests green** (`src/kRust`: 90/90 including `no_std + alloc` `postcard` & `wasm32-unknown-unknown`; `src/kWASM.Native`: 17/17; `src/kWASM.Tests`: 309/309 across +113 new tests in `M7CareerTests.cs`, `AddonRegistryTests.cs`, `LifecycleStressTests.cs`).
- **Binary & Deployment Parity:** `GameData/kFSW/Plugins/PluginData/x86_64/kwasm_native.dll` SHA-256 verified against `target/release/kwasm_native.dll` (`D262AA6AC7D1CB15FE5AFED08A7FBD3082A379CF59323EDD0CCA5172D0A29987`, exports `kwasm_module_get_env_imports`); `kWASM` (`net472;net8.0`, zero `netstandard` ref) & `kFSW` (`net472`) built with **0 warnings, 0 errors** and deployed to `C:\KSP_Dev` (live in-game verification pending; stale `C:\KSP_Dev\GameData\kFSW\Parts\kfsw_core_t3_125.cfg` requires manual removal).

### KSP 1.12.5 Discoveries Verified During M7
- **`SetDifficultyPreset` Runs With `HighLogic.CurrentGame == null`:** During New Game creation, KSP invokes `GameParameters.CustomParameterNode.SetDifficultyPreset` before `HighLogic.CurrentGame` is initialized.
- **Difficulty Menu Enum Slider Support:** `DifficultyOptionsMenu.CreateDifficultWindow()` supports contiguous `enum` fields via `DialogGUISlider` (IL-verified for `KFSWGameParameters.CapabilityGatingMode`: `AutoByGameMode` / `AlwaysUnlockAll` / `AlwaysEnforceTiers`).
