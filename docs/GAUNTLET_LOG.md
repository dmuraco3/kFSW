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
