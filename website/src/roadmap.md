# Roadmap (Coming Soon)

`kFSW` is actively developed in verified milestones. **Milestones M0–M6 are live and complete**, bringing the full `kWASM` runtime, `kRust` SDK, cooked steering, full kOS World API, cooperative `async`/`.await` mission control, virtual Flash storage, and multi-CPU IPC into KSP 1.12.5.

---

## Milestone Overview & Test Baseline

| Milestone | Status | Commit | Summary |
| :---: | :---: | :---: | :--- |
| **M0** | **Live** | `0bf79ad` | Repo skeleton, `.NET 8` solution (`kFSW.sln`), Cargo workspace (`src/kRust`) |
| **Plan** | **Live** | `cc4fe2b` | 5-pass Planning Gauntlet across `docs/ARCHITECTURE.md`, `KWASM_ABI.md`, `KRUST_SDK.md`, `ROADMAP.md` |
| **M1** | **Live** | `8f3c002` | `kwasm_native` (`wasmi 2.0.6` `cdylib`) + `kWASM` managed bridge + `kWASM.Tests` (`0` B/tick GC, `< 1.2 µs/tick`) |
| **M2** | **Live** | `2a2910c` | `ModuleKFSWCore`, standalone parts (`kFSW-125`, `kFSW-R`), telemetry & raw FBW control, collapsible IMGUI Terminal (`CYCLES`, `CLEAR`, `RESUME`, `PARTS`, `INSPECT`, `TLM`, `ARCHIVE`) |
| **M3** | **Live** | `81c74a7` | `kRust` SDK (`krust-sys`, `krust-macros`, `krust`, `MockFlightContext`), Base64 `OnSave`/`OnLoad` state survival across `F5` → edit/recompile → `F9` |
| **M4** | **Live** | `311ea7e` | `CookedSteeringController` (`ITorqueProvider` + `vessel.MOI` cascaded PID), verified live in KSP (**85.88 km × 83.26 km** hands-free Kerbin orbit) |
| **M5** | **Live** | `c48feaf` | Full kOS World API (38 host imports): generational `HandleTable`, Parts/Modules, Orbits/Conic Patches, Nodes, Warp, Targets, `HUDTEXT`, `VECDRAW`, verified live (Kerbin → Mun orbit) |
| **M6** | **Live** | `d5df724` | `krust::task` cooperative `async`/`.await` (`wait_until`, `sleep_ut`, `join!`, `select!`), `FlashVolume` (512 KiB), `IpcRouter` multi-CPU bus, `TAG`/`LS`/`CAT`/`RM`, `upper_m6` + `booster_m6` |
| **M7** | **Coming Soon** | — | Career Tiers, CommNet enforcement, EC tier tuning & brownout hardening, `host_addon_call`, Aero spaceplane steering, lifecycle hardening & cross-platform CI |
| **M8** | **Coming Soon** | — | **Stretch Goal 1:** User-programmable retained-mode custom GUIs & 10–20 Hz `Texture2D` live telemetry plots |
| **M9** | **Coming Soon** | — | **Stretch Goal 2:** Toggleable Cosmic Radiation Bit-Flips (`SimulateCosmicSEU`) & 3-CPU 2-of-3 TMR Voting Groups |

### Verified Automated Test Baseline (0 Warnings, 0 Errors)

Every commit passes the full multi-language test suite:

- **`src/kRust`** (`cargo test --workspace`): **89 / 89 passed** (`no_std + alloc` `postcard` check also green)
- **`src/kWASM.Native`** (`cargo test`): **15 / 15 passed**
- **`src/kWASM.Tests`** (`dotnet test`): **196 / 196 passed**
- **Total:** **300 / 300 tests green**

---

## <span class="status-badge badge-soon">Coming Soon · M7</span> Career Tiers, CommNet, Aero Steering & Cross-Platform CI

Milestone 7 integrates `kFSW` into KSP's Career and Science progression, hardens power and vessel-lifecycle edge cases, adds atmospheric spaceplane steering, and automates native builds for all three desktop OSes.

### Tiered Flight Computer Hardware

`ModuleKFSWCore` parts scale across three Career/Science hardware tiers:

| Tier | Target Tech Node | Flash Volume | `cyclesPerTick` (`50 Hz`) | Hardware Capabilities (`capabilities` bitmask) |
| :---: | :--- | :---: | :---: | :--- |
| **Tier 1** *(Early Flight Computer)* | Flight Control / Electrics | **512 KiB** | **~100k** | `RAW_CONTROL`, **`COOKED_STEERING`**, basic telemetry, staging, terminal/telecommands, local `Flash` |
| **Tier 2** *(Guidance Computer)* | Precision Eng. / Automation | **2 MiB** | **~500k** | Adds `ORBIT_SOLVER`, `MANEUVER_NODES`, `TIMEWARP`, `PART_REFLECTION` |
| **Tier 3** *(Deep-Space Avionics Core)* | Large Probes / Unmanned Tech | **8 MiB** | **~2M+** | Adds `IPC_RADIO`, `TMR_VOTING` (M9), ultra-low power & mass |

- **`COOKED_STEERING` at Tier 1:** Attitude hold and steering helpers are available immediately at Tier 1 so early orbital rockets fly cleanly without requiring raw PID tuning.
- **`CUSTOM_GUI` Never Tech-Gated:** Custom user GUIs and live telemetry plots (M8) remain **ungated across all tiers** as a quality-of-life visualization tool.
- **`UnlockAllCapabilities` Toggle:** A KSP Difficulty Settings toggle (`false` in Career, `true` in Sandbox) unlocks **feature/capability gating only** — Flash volume and `cyclesPerTick` **continue to scale with hardware tier** so upgrading avionics stays meaningful.
- **Load-Time & Runtime Enforcement:** `kWASM` inspects a binary's `"env"` imports on `LOAD` and rejects modules requiring higher-tier capabilities with a clear error; gated runtime calls return `ERR_CAPABILITY_UNSUPPORTED (-10)`.

### Career Building Checks, Power Draw, CommNet & AddOns

- **Career Building-Unlock Guards:** `host_orbit_get_patch_*` and `host_node_*` verify `vessel.patchedConicSolver != null` and `GameVariables.Instance.UnlockedFlightPlanning`, returning `ERR_UNSUPPORTED (-7)` with a diagnostic until Tracking Station and Mission Control Level 2 are unlocked.
- **ElectricCharge Tier Tuning & Brownout Hardening:** `ModuleKFSWCore` already draws configurable EC (`0 EC/s` when `IDLE` so multi-pod craft never drain batteries), transitions cleanly to `BROWNOUT` if vessel EC hits `0`, and resumes when power returns; M7 tunes per-tier EC budgets and hardens brownout edge cases.
- **CommNet Blackout Enforcement:** Optional CommNet realism gates host `Archive` access and radio inter-CPU IPC behind an active KSC link (`ERR_NO_COMMNET = -5`), while onboard `Flash` and wired same-vessel IPC stay available in blackout.
- **`host_addon_call` Extension Registry:** Exposes `host_addon_call(addon_id, op_id, ...)` for third-party mod integrations (e.g., FAR, RealFuels, Trajectories, AGX).
- **Aerodynamic Spaceplane Steering:** Adds `ModuleControlSurface` aerodynamic torque aggregation and gain tuning to `CookedSteeringController` for atmospheric planes and spaceplane re-entry.
- **Lifecycle Stress Hardening & Cross-Platform CI:** Hardened handling of docking (`onPartCouple`), undocking, vessel switching, on-rails timewarp (`vessel.packed`), and vessel unload/reload — backed by automated CI builds for **Windows x64** (`kwasm_native.dll`), **Linux x64** (`libkwasm_native.so`), and **macOS `x86_64`** (`libkwasm_native.dylib`, running on both Intel and Apple Silicon Macs under Rosetta 2).

---

## <span class="status-badge badge-soon">Coming Soon · M8</span> Custom In-Game GUIs & Live Telemetry Plots

Milestone 8 (Stretch Goal 1) lets flight software build interactive dashboards and live flight plots directly inside KSP without recompiling C# mods.

- **Retained-Mode Widget Trees:** Guest code creates windows (`host_gui_window_create`) and attaches typed widgets (`Label`, `Button`, `Slider`, `Toggle`, `TextInput`, `HGroup`, `VGroup`) via `host_gui_widget_add`, holding safe RAII `GuiWindow` and `GuiWidget` handles on `Self`.
- **Ungated Across All Tiers:** `CUSTOM_GUI` is never gated behind Career tech nodes.
- **Shared `InputLockManager` Guard:** Focused `TextInput` widgets share the terminal's `InputLockManager` keyboard lock so typing into a custom mission dashboard can never accidentally stage or throttle the rocket.
- **Event Polling:** User interactions — including `CLICK`, `VALUE_CHANGED`, `TEXT_SUBMIT`, and `WINDOW_CLOSED` — queue per-window and drain deterministically via `host_gui_poll_events` on `FixedUpdate`.
- **10–20 Hz `Texture2D` Ring-Buffer Plots:** `host_plot_create`, `host_plot_push_sample`, and `host_plot_clear` maintain fixed-capacity host ring buffers rasterized into Unity `Texture2D` surfaces (`SetPixels32` + `Apply(false)`) at 10–20 Hz — zero custom shaders, clean `GUI.Window` clipping, and `< 0.2 ms` UI frame cost.

---

## <span class="status-badge badge-soon">Coming Soon · M9</span> Cosmic Radiation Bit-Flips & TMR Voting Groups

Milestone 9 (Stretch Goal 2) brings Apollo/Space Shuttle–style fault-tolerant flight computing to KSP.

```text
                       TelemetryFrame (416 B)
                                 |
           +---------------------+---------------------+
           |                     |                     |
           v                     v                     v
     +-----------+         +-----------+         +-----------+
     |  CPU #1   |         |  CPU #2   |         |  CPU #3   |
     | (Healthy) |         | (Healthy) |         | (SEU Bit) |
     +-----+-----+         +-----+-----+         +-----+-----+
           |                     |                     |
           +----------+----------+----------+----------+
                      |                     |
                      v                     v
       +------------------------------+   Peer State-Copy Scrub:
       | 2-of-3 TMR Majority Voter    |   kfsw_save_state(CPU #1)
       | - Votes on ControlCommand    |          |
       | - Deduplicates side-effect   |          v
       |   host imports (run once)    |   kfsw_load_state(CPU #3)
       +--------------+---------------+
                      |
                      v
         Vessel OnFlyByWire (Zero Glitch)
```

- **Toggleable `SimulateCosmicSEU`:** Difficulty setting (off by default) that injects periodic Single-Event Upsets — random bit-flips in `wasmi` linear memory or transient CPU faults — optionally scaled by altitude, radiation belts, or solar proximity.
- **3-CPU 2-of-3 TMR Voting Groups:** Link three `ModuleKFSWCore` computers running identical `.wasm` code on identical `TelemetryFrame` snapshots. If one CPU diverges or traps from a bit-flip, the two healthy CPUs outvote it every tick with zero attitude glitch.
- **Quorum-Deduplicated Host Imports:** Side-effecting imports (`host_node_create`, `host_module_do_event`, `host_fs_write`, `host_ipc_send`, `host_log`) buffer during the tick and execute **once** upon 2-of-3 quorum agreement, preventing 3× duplicate nodes, events, or log lines.
- **Peer State-Copy Scrub:** When a corrupted CPU is detected, `kFSW` recreates its `wasmi` store and restores it via `kfsw_save_state()` from a healthy majority peer → `kfsw_load_state()` into the scrubbed CPU (never calling `kfsw_init()`, which would desync its flight phase back to `Prelaunch`).

---

## Future Exploration (Off-Roadmap)

Some workloads — such as convex/MPC trajectory optimization solvers or onboard neural networks — are intentionally **not** placed synchronously inside KSP's 50 Hz `FixedUpdate()` physics loop:

- **Async Background Coprocessor:** Running heavy solvers on a dedicated background worker thread that exchanges snapshots and guidance solutions with `ModuleKFSWCore` over lock-free queues.
- **External WebSocket / RPC Bridge:** Offloading heavy compute to an external process on the user's machine while keeping the 50 Hz flight control loop strictly deterministic.
