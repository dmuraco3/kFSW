# kFSW — Kerbal Flight Software

<p class="kfsw-lead">
<strong>kFSW</strong> is a programmable onboard flight computer mod for <strong>Kerbal Space Program 1.12.5</strong> powered by <strong>WebAssembly (<code>kWASM</code>)</strong> and <strong>Rust (<code>kRust</code>)</strong>. Write real, statically typed, unit-tested flight software and run it onboard standalone flight computer parts at a deterministic 50 Hz.
</p>

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/hero-orbit-terminal.png`]**
>
> **Scene:** Active vessel in circular Kerbin orbit (~85 km) after a hands-free ascent using `gravity_turn_m4.wasm`.
> **Camera:** Exterior chase view showing Kerbin horizon, vessel in sunlight, and the attached `kFSW-125 Inline Flight Computer` part.
> **UI State:** Unified kFSW Terminal open in expanded mode showing `ORBIT ACHIEVED`, green cycles bar, and `STATUS` / `TLM` output.
> **Must Show:** Vessel in orbit, attached `kFSW-125` part, terminal log output, cycle budget meter, and clean KSP HUD.

</div>

---

## Why Compiled Rust & WebAssembly?

Traditional KSP scripting tools interpret dynamic scripts line-by-line inside Unity's frame loop. **kFSW** brings real aerospace software engineering practices into KSP without sacrificing fast iteration:

- **No Typo Crashes at Eve:** Syntax errors, misspelled telemetry fields, and unhandled enum variants fail at compile time on your workstation—never 40 minutes into a deep-space transfer burn.
- **Compile-Time Units & Types:** Strongly typed `TelemetryFrame`, `ControlCommand`, `Vec3d`, `Quatd`, and RAII world handles (`Part`, `OrbitState`, `ManeuverNode`, `VecDraw`) prevent silent type mismatches.
- **Deterministic 50 Hz `cycles` Budget:** Every WASM guest runs inside an isolated sandbox with bounded memory (16 MiB cap), bounded call tables, and strict per-tick `cyclesPerTick` metering. Infinite loops or traps halt cleanly without freezing KSP or generating GC pauses on the host bridge.
- **Real Unit Tests Without KSP:** Run `cargo test` against `MockFlightContext` and `MockWorld` in milliseconds—verify staging logic, circularization math, and abort handlers before launching KSP.
- **Seamless Hot-Reload & State Survival:** Toggle `HOT` or run `RELOAD --keep-state` after `cargo build-wasm` to swap updated `.wasm` binaries in mid-flight, with Serde state persistence across both hot-reloads and `F5`/`F9` quicksaves.

---

## Architecture Overview

```text
+-----------------------------------------------------------------------------+
|  Kerbal Space Program 1.12.5 (Unity 2019.4 / Mono .NET Framework 4.7.2)     |
|                                                                             |
|  +-----------------------------------------------------------------------+  |
|  |  kFSW Host Mod (C# / net472)                                          |  |
|  |  ModuleKFSWCore · TelemetrySampler · CookedSteering · IMGUI Terminal  |  |
|  |  PartWorldService · OrbitWorldService · FlashVolume · IpcRouter       |  |
|  +-----------------------------------+-----------------------------------+  |
|                                      |  Managed <-> Native FFI              |
|  +-----------------------------------v-----------------------------------+  |
|  |  kWASM Runtime Bridge (C# net472 + kwasm_native via wasmi 2.0.6)      |  |
|  |  Sandboxed WASM VM · Deterministic cyclesPerTick · 0 B/tick Host GC   |  |
|  +-----------------------------------+-----------------------------------+  |
|                                      |  kWASM ABI (init / tick / cmds)    |
|  +-----------------------------------v-----------------------------------+  |
|  |  Guest Flight Software (.wasm / wasm32-unknown-unknown)               |  |
|  |  kRust SDK: #[krust::app], #[krust::commands], krust::task async      |  |
|  |  (or any language targeting the C ABI: C, C++, Zig)                   |  |
|  +-----------------------------------------------------------------------+  |
+-----------------------------------------------------------------------------+
```

---

## Feature Matrix

| Milestone | Scope | Status |
| :---: | :--- | :---: |
| **M0 – M1** | `kwasm_native` (`wasmi 2.0.6`) + `kWASM` managed bridge, deterministic `cycles` metering, zero-GC 50 Hz `Tick` | <span class="status-badge badge-live">Live</span> |
| **M2** | `ModuleKFSWCore`, standalone `kFSW-125` & `kFSW-R` parts, `TelemetrySampler`, `FlightControlInjector`, unified IMGUI terminal & flight strip | <span class="status-badge badge-live">Live</span> |
| **M3** | `kRust` SDK (`#[krust::app]`, `#[krust::commands]`, `MockFlightContext`), Base64 `OnSave`/`OnLoad` state persistence, hot-reload | <span class="status-badge badge-live">Live</span> |
| **M4** | `CookedSteeringController` (`ITorqueProvider` + `vessel.MOI` cascaded PID), `kRust` steering helpers, hands-free Kerbin orbit | <span class="status-badge badge-live">Live</span> |
| **M5** | Full kOS World API (38 host imports): generational `HandleTable`, parts, orbits, conic patches, targets, maneuver nodes, `VECDRAW`, timewarp | <span class="status-badge badge-live">Live</span> |
| **M6** | Cooperative `krust::task` (`async`/`.await`, `wait_until`, `join!`, `select!`), 512 KiB persistent `FlashVolume`, `IpcRouter` multi-CPU bus | <span class="status-badge badge-live">Live</span> |
| **M7** | Career hardware tiers (`kFSW-125`/`-R`, `kFSW-250`, `kFSW-900`), `Capability Gating` & CommNet difficulty settings, `ModuleControlSurface` aero steering, `host_addon_call` | <span class="status-badge badge-live">Live</span> |
| **M8** | User-programmable custom in-game GUIs (ungated on all tiers) & live `Texture2D` telemetry plots | <span class="status-badge badge-soon">Coming Soon</span> |
| **M9** | Toggleable Cosmic Radiation Bit-Flips (`SimulateCosmicSEU`) & 3-CPU 2-of-3 TMR Voting Groups | <span class="status-badge badge-soon">Coming Soon</span> |

---

## Quick Look: `kRust` Flight Software

A complete flight program implements `FlightSoftware` with `#[krust::app]`. Here is a minimal ascent monitor that ignites on the launchpad, steers surface prograde, and persists its phase across `F5`/`F9` and hot-reloads:

```rust
use krust::prelude::*;
use serde::{Deserialize, Serialize};

#[derive(Default, Serialize, Deserialize)]
pub struct AscentState {
    launched: bool,
}

pub struct AscentMonitor {
    state: AscentState,
}

#[krust::app]
impl FlightSoftware for AscentMonitor {
    type State = AscentState;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("AscentMonitor online.");
        Self { state: AscentState::default() }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if !self.state.launched && tlm.situation == Situation::Prelaunch {
            cmd.set_throttle(1.0);
            cmd.trigger_stage();
            self.state.launched = true;
            ctx.set_status("IGNITION");
            return;
        }

        if self.state.launched && tlm.apoapsis < 85_000.0 {
            cmd.set_throttle(1.0);
            cmd.steer_srf_prograde(tlm);
            ctx.set_status(format_args!("ASCENT Ap={:.1} km", tlm.apoapsis / 1000.0));
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        ctx.warn(format_args!("Abort requested: {reason}"));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(_ctx: &mut FlightContext, state: Self::State) -> Self {
        Self { state }
    }
}
```

---

## Project Links & Licensing

- **GitHub Repository:** [https://github.com/dmuraco3/kFSW](https://github.com/dmuraco3/kFSW)
- **License:**
  - **kFSW Mod & `kWASM` Host (`src/kFSW`, `src/kWASM`):** GNU General Public License v3.0 (`GPL-3.0`)
  - **`kwasm_native` Native Engine (`src/kWASM.Native`):** MIT License (`MIT`)
  - **kRust Guest SDK & Examples (`src/kRust`):** MIT License (`MIT`)

Ready to launch? Head to [Installation](getting-started/installation.md) or jump straight into the [60-Second Quickstart](getting-started/quickstart.md).
