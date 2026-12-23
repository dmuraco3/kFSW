# Cyclic State Machine & App Lifecycle

`kRust` models flight software as a deterministic **50 Hz cyclic executive**: every physics tick (`FixedUpdate`), KSP feeds a fresh [`TelemetryFrame`](../api/telemetry-and-frames.md) into your program, and your program writes its desired actuator outputs into a zeroed [`ControlCommand`](../api/controls-and-steering.md). Mission state lives in an explicit, serializable `State` struct so your flight computer survives quicksaves (`F5`/`F9`), scene switches, and mid-mission hot-reloads.

```text
+-----------------------------------------------------------------------------+
|                        kFSW Guest Lifecycle (50 Hz)                         |
+-----------------------------------------------------------------------------+
|                                                                             |
|   LOAD / REBOOT ------------------> FlightSoftware::init(ctx)               |
|                                              |                              |
|                                              v                              |
|   +---> [50 Hz FixedUpdate] ------> FlightSoftware::tick(ctx, tlm, cmd)     |
|   |                                     |           |                       |
|   |                                     |           +--> ABORT ---------->  |
|   |                                     v                on_abort(ctx, rsn) |
|   |   F5 Quicksave / RELOAD ------> FlightSoftware::state(&self)            |
|   |                                     |                                   |
|   |                                     v (JSON or Postcard + schema ver)   |
|   |   F9 Quickload / RELOAD <------ FlightSoftware::restore(ctx, state)     |
|   +-------------------------------------------------------------------------+
|                                                                             |
+-----------------------------------------------------------------------------+
```

---

## The `FlightSoftware` Trait

Every `kRust` flight program implements `krust::FlightSoftware` (re-exported in `krust::prelude::*`):

```rust
pub trait FlightSoftware: Sized {
    /// Transparent, serializable flight state that survives KSP quicksave/quickload
    /// and mid-mission recompilation.
    type State: serde::Serialize + serde::de::DeserializeOwned + Default;

    /// Schema version bumped only on breaking `State` struct changes.
    const STATE_SCHEMA_VERSION: u32 = 1;

    /// Called once on fresh load or reboot.
    fn init(ctx: &mut FlightContext) -> Self;

    /// Called at 50 Hz `FixedUpdate`.
    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand);

    /// Optional emergency override hook invoked on host `ABORT`.
    fn on_abort(&mut self, _ctx: &mut FlightContext, _reason: &str) -> AbortAction {
        AbortAction::HostFallback
    }

    /// Accessor returning the state to persist on quicksave / hot-reload.
    fn state(&self) -> &Self::State;

    /// Reconstructs the flight software instance from a persisted state.
    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self;
}
```

### Method Responsibilities

| Item | When Called | Guidance |
| :--- | :--- | :--- |
| `type State` | Compile time | Put all persistent mission data (current `Phase`, targets, timers, flags) here. Keep non-serializable runtime objects (`PidController`, `Executor`, RAII handles) on `Self` instead. |
| `STATE_SCHEMA_VERSION` | `kfsw_save_state` / `kfsw_load_state` | Defaults to `1`. Keep it unchanged when adding `#[serde(default)]` fields in JSON mode; bump it only on breaking changes so incompatible saves are safely rejected. |
| `init(ctx)` | `LOAD`, boot-file startup, or `REBOOT` | Initialize `Self::State::default()`, configure non-serializable helpers, and log startup diagnostics. |
| `tick(ctx, tlm, cmd)` | Every physics tick (`FixedUpdate`, 50 Hz) | `cmd` starts zeroed each tick (fail-safe neutral). Compute steering/throttle/staging for the current phase and transition `self.state` cleanly. |
| `on_abort(ctx, reason)` | Host `ABORT` command or KSP abort action | Optional. Return `AbortAction::HostFallback` (default) or `AbortAction::Handled`. Runs with an emergency cycle budget. |
| `state(&self)` | `F5` quicksave or `RELOAD --keep-state` | Return `&self.state` so the `#[krust::app]` export can serialize it. |
| `restore(ctx, state)` | `F9` quickload or `RELOAD --keep-state` | Rebuild `Self` from the deserialized `state`, re-initializing `PidController`s, re-spawning async tasks, and recreating GUI/VecDraw handles. |

### `AbortAction`

```rust
#[repr(i32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum AbortAction {
    /// Let kFSW fire KSP's stock Abort action group and cut throttle to zero.
    #[default]
    HostFallback = 0, // krust_sys::ABORT_UNHANDLED
    /// Guest flight software has taken over abort guidance.
    Handled = 1,      // krust_sys::ABORT_HANDLED
}
```

- Return **`AbortAction::HostFallback`** (`0`, the default) when you want kFSW to cut throttle to `0.0` and trigger KSP's stock Abort action group (e.g., firing a launch escape tower).
- Return **`AbortAction::Handled`** (`1`) when your software takes responsibility for flying the abort sequence itself (for example, shutting down booster engines and steering the capsule away in subsequent `tick` calls).

---

## The `#[krust::app]` Macro

Annotate your concrete `impl FlightSoftware for MyApp` block with `#[krust::app]` (note: generic `impl<T> FlightSoftware for MyApp<T>` blocks and negative impls are rejected at compile time):

```rust
#[krust::app]
impl FlightSoftware for MyRocket {
    // ...
}
```

### Supported Macro Flags

`#[krust::app(...)]` accepts any non-duplicate combination of:

| Flag | Default | Effect |
| :--- | :--- | :--- |
| `commands` | off | Generates `kfsw_get_command_manifest` and `kfsw_on_command`, wiring them to `<Self as krust::CommandHandler>`. Requires an accompanying `#[krust::commands]` inherent `impl` block (see [Custom Telecommands](./commands.md)). |
| `no_std` | off | Emits a `#[panic_handler]` on `wasm32` that forwards panic messages to the kFSW terminal (`LOG_ERROR`) before trapping. Use alongside `#![no_std]` and a `#[global_allocator]`. |
| `codec = "json"` | `"json"` | Serializes/deserializes `Self::State` using `serde_json` (requires `krust` feature `json`, enabled by default). |
| `codec = "postcard"` | — | Serializes/deserializes `Self::State` using compact binary `postcard` (requires `krust` feature `postcard`). |

Examples:

```rust
#[krust::app]                                       // std + json, no custom commands
#[krust::app(commands)]                             // std + json + #[krust::commands]
#[krust::app(commands, codec = "postcard")]         // std + postcard + #[krust::commands]
#[krust::app(commands, no_std, codec = "postcard")] // no_std + postcard + #[krust::commands]
```

### What `#[krust::app]` Generates Under the Hood

When compiling for `target_arch = "wasm32"`, `#[krust::app]` emits a private `const _: () = { ... };` block containing:

1. **`WasmCell<T>` Singleton Storage (Zero `static mut`):**
   ```rust
   static __KFSW_APP: ::krust::__private::WasmCell<MyRocket> =
       ::krust::__private::WasmCell::new();
   ```
   `WasmCell<T>` wraps `core::cell::RefCell<Option<T>>` with a `Sync` implementation strictly scoped to single-threaded `wasm32`. Because it uses `try_borrow_mut()`, there is **zero `static mut`**, full Rust 2024 compatibility, and any accidental re-entrant guest call logs `"re-entrant guest call"` and traps cleanly.

2. **All Required `kfsw_*` WASM ABI Exports:**
   - `kfsw_abi_version() -> u32`
   - `kfsw_alloc(size: u32, align: u32) -> u32`
   - `kfsw_free(ptr: u32, size: u32, align: u32)`
   - `kfsw_init() -> i32`
   - `kfsw_tick(tlm_ptr: u32, cmd_ptr: u32) -> i32`
   - `kfsw_on_abort(reason_ptr: u32, reason_len: u32) -> i32`
   - `kfsw_save_state(buf_ptr: u32, buf_cap: u32, out_schema_ver_ptr: u32) -> i32`
   - `kfsw_load_state(buf_ptr: u32, buf_len: u32, schema_ver: u32) -> i32`
   - Plus `kfsw_get_command_manifest` and `kfsw_on_command` when `commands` is enabled.

3. **Panic Hook → kFSW Terminal:**
   - In **`std`** builds, `kfsw_init` and `kfsw_load_state` call `install_panic_hook()` once via `std::sync::Once`, installing a `std::panic::set_hook` that formats `PANIC: {info}` into a stack buffer and sends it to `host_log(LOG_ERROR, ...)` so panic locations appear directly in the in-game terminal before the VM traps.
   - In **`no_std`** builds, `#[krust::app(no_std, ...)]` generates a `#[panic_handler]` that logs `PANIC: {info}` via the same stack-only `host_log` path and executes `core::arch::wasm32::unreachable()`.

4. **Native Compile-Time Bound Check:**
   On non-`wasm32` targets (like `cargo test`), `#[krust::app]` does not emit `#[no_mangle]` C exports or `#[panic_handler]`, and instead verifies at compile time that your type implements `FlightSoftware` (and `CommandHandler` if `commands` is specified).

---

## State Persistence & Forward-Compatible Hot-Reload (`F5` → `F9`)

Whenever KSP saves the flight (`F5` quicksave or auto-save), kFSW calls `kfsw_save_state` (for `Running`, `Paused`, or `Brownout` VMs), captures `T::STATE_SCHEMA_VERSION` and the serialized payload (up to the 256 KiB scratch buffer limit), and stores them Base64-encoded inside the part's `ConfigNode`.

With the default `"json"` codec, you can evolve your `State` struct **mid-mission without losing flight progress**:

1. Press **`F5`** in flight (or pause mid-ascent).
2. Add a new field to `State` annotated with `#[serde(default)]` or `#[serde(default = "default_fn")]` — keeping `STATE_SCHEMA_VERSION` unchanged.
3. Recompile your `.wasm` (`cargo build-wasm`) and copy it to your Archive folder (or let auto-hot-reload detect the update).
4. Press **`F9`** to quickload, or run **`RELOAD --keep-state`** (note: `RELOAD` with no flags defaults to `--keep-state`; use `RELOAD --clean` for a fresh `init()`).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/krust-state-reload-f5-f9.png`]**
>
> **Scene:** Active Kerbin ascent in KSP 1.12.5 after `F9` quickload and `RELOAD --keep-state` of an updated `.wasm` binary with a newly added `#[serde(default)]` state field.
> **Camera:** Exterior view of ascending rocket in flight, with the kFSW terminal open to the side.
> **UI State:** kFSW terminal visible showing the `RELOAD --keep-state` / `State preserved across reload` log line and `restore()` info message, plus updated telemetry/status strip.
> **Must Show:** Terminal output confirming preserved byte count and schema version (`schema v1`) alongside active `Running` VM status.

</div>

```rust
fn default_target_ap_m() -> f64 {
    85_000.0
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct AscentState {
    pub phase: Phase,
    // Added mid-mission! Old saves missing this key still deserialize cleanly.
    #[serde(default = "default_target_ap_m")]
    pub target_ap_m: f64,
    // Uses f64::default() (0.0) when absent in older saves.
    #[serde(default)]
    pub target_inc_rad: f64,
}
```

If you make a **breaking** change (renaming/removing required fields, changing a field's type, or using `postcard` and changing field layout), bump `const STATE_SCHEMA_VERSION: u32 = 2;` so old saves emit a clean schema mismatch warning instead of silently misinterpreting data.

---

## `std` + `json` vs `no_std` + `postcard`

Choose the profile that fits your hardware tier and iteration style:

| Aspect | `std` + `codec = "json"` (Default) | `no_std` + `codec = "postcard"` |
| :--- | :--- | :--- |
| **`Cargo.toml` (`krust`)** | `krust = { ... }` (uses default `["std", "json", "postcard"]`) | `krust = { ..., default-features = false, features = ["postcard"] }` |
| **App macro** | `#[krust::app]` or `#[krust::app(commands)]` | `#[krust::app(no_std, codec = "postcard")]` (plus `commands` if needed) |
| **Binary size** | ~150 KiB release `.wasm` (e.g. `ascent_m3.wasm` is `153.6 KiB`, comfortably inside Tier 1's 512 KiB Flash) | ~80–95 KiB release `.wasm` (e.g. `upper_m6.wasm` is `93.0 KiB`, `booster_m6.wasm` is `80.5 KiB`) |
| **Heap / Allocator** | Provided automatically by Rust `std` (`dlmalloc` on `wasm32`) | Requires `extern crate alloc;` and a `#[global_allocator]` on `wasm32` (such as a compact free-list allocator over `memory_grow`) |
| **State evolution (`F5`→`F9`)** | Self-describing field names; `#[serde(default)]` lets you add fields mid-flight without bumping `STATE_SCHEMA_VERSION` | Compact positional binary; much smaller save payloads, but schema-sensitive — bump `STATE_SCHEMA_VERSION` whenever fields are added or reordered |
| **Formatting & collections** | Full `std` ergonomics | Uses `core::*` and `alloc::*` (`alloc::format!`, `alloc::string::String`, `alloc::vec::Vec`) |

> **Tip:** Both profiles test identically on your host machine with `cargo test`! In `no_std` crates, gate `#![cfg_attr(not(test), no_std)]` and guard your `#[global_allocator]` with `#[cfg(all(target_arch = "wasm32", not(test)))]`, and pull in `krust` with `std` under `[dev-dependencies]` if your tests need `serde_json` or `std` test helpers.

---

## Complete Compiling Example

Here is a complete, idiomatic `std` + `json` flight program implementing all `FlightSoftware` methods with exact `krust` signatures:

```rust
use core::f64::consts::FRAC_PI_2;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

fn default_target_ap_m() -> f64 {
    85_000.0
}

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Prelaunch,
    Ascent,
    CoastToAp,
    Circularize,
    Orbit,
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct GuidedAscentState {
    pub phase: Phase,
    #[serde(default = "default_target_ap_m")]
    pub target_ap_m: f64,
    #[serde(default)]
    pub abort_requested: bool,
}

impl Default for GuidedAscentState {
    fn default() -> Self {
        Self {
            phase: Phase::Prelaunch,
            target_ap_m: default_target_ap_m(),
            abort_requested: false,
        }
    }
}

pub struct GuidedAscent {
    state: GuidedAscentState,
    // Non-serializable controller lives on Self and is rebuilt in init() / restore().
    throttle_pid: PidController,
}

impl GuidedAscent {
    fn new_throttle_pid() -> PidController {
        PidController::new(0.00008, 0.00001, 0.00002, -0.65, 0.0)
    }
}

#[krust::app]
impl FlightSoftware for GuidedAscent {
    type State = GuidedAscentState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("GuidedAscent initialized.");
        ctx.set_status("PRELAUNCH: ready");
        Self {
            state: GuidedAscentState::default(),
            throttle_pid: Self::new_throttle_pid(),
        }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if self.state.abort_requested {
            cmd.set_throttle(0.0);
            return;
        }

        match self.state.phase {
            Phase::Prelaunch => {
                if tlm.situation == Situation::Prelaunch {
                    cmd.steer_heading_pitch(FRAC_PI_2, FRAC_PI_2, tlm);
                    cmd.set_throttle(1.0);
                    cmd.trigger_stage();
                    self.state.phase = Phase::Ascent;
                    ctx.set_status("ASCENT: liftoff");
                }
            }
            Phase::Ascent => {
                let frac = (tlm.altitude_asl / 45_000.0).clamp(0.0, 1.0);
                let pitch_rad = (FRAC_PI_2 * (1.0 - frac).powf(0.65)).max(5.0_f64.to_radians());
                cmd.steer_heading_pitch(FRAC_PI_2, pitch_rad, tlm);

                let dt = if tlm.dt > 0.0 && tlm.dt.is_finite() { tlm.dt } else { 0.02 };
                let throttle = if tlm.dynamic_pressure > 25_000.0 {
                    let adj = self.throttle_pid.update(35_000.0, tlm.dynamic_pressure, dt);
                    (1.0 + adj).clamp(0.35, 1.0) as f32
                } else {
                    self.throttle_pid.reset();
                    1.0
                };
                cmd.set_throttle(throttle);

                if tlm.flameout_detected() && tlm.current_stage > 0 {
                    cmd.trigger_stage();
                }

                ctx.set_status(format_args!("ASCENT | Ap {:.1} km", tlm.apoapsis / 1000.0));
                if tlm.apoapsis >= self.state.target_ap_m {
                    cmd.set_throttle(0.0);
                    self.state.phase = Phase::CoastToAp;
                }
            }
            Phase::CoastToAp => {
                cmd.steer_orb_prograde(tlm);
                cmd.set_throttle(0.0);
                ctx.set_status(format_args!("COAST | T-Ap {:.1}s", tlm.time_to_ap));
                if tlm.time_to_ap.is_finite() && tlm.time_to_ap <= 12.0 && tlm.altitude_asl > 65_000.0 {
                    self.state.phase = Phase::Circularize;
                }
            }
            Phase::Circularize => {
                cmd.steer_orb_prograde(tlm);
                cmd.set_throttle(1.0);
                ctx.set_status(format_args!("CIRC | Pe {:.1} km", tlm.periapsis / 1000.0));
                if tlm.periapsis >= self.state.target_ap_m - 2_000.0 {
                    cmd.set_throttle(0.0);
                    ctx.hud("Orbit achieved!", 5.0);
                    ctx.set_status("ORBIT ACHIEVED");
                    self.state.phase = Phase::Orbit;
                }
            }
            Phase::Orbit => {
                // `cmd` stays zeroed each tick -> controls released cleanly.
            }
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        self.state.abort_requested = true;
        ctx.warn(format_args!("Abort triggered ({reason}); firing stock LES."));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        ctx.info("GuidedAscent restored from saved state.");
        Self {
            state,
            throttle_pid: Self::new_throttle_pid(),
        }
    }
}
```
