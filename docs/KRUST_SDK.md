# kRust Guest SDK Specification

**Status:** Finalized (Pass 4 — Post-Gauntlet)  
**Target:** `wasm32-unknown-unknown` (Rust 2021+, `std` default; `no_std + alloc` opt-in via `--no-default-features`)

---

## 1. Crate Layout (`src/kRust/`)

```text
src/kRust/
├── Cargo.toml                  (workspace)
├── .cargo/config.toml          (aliases: build-wasm, check-wasm)
└── crates/
    ├── krust-sys/              (Raw #[repr(C)] ABI structs & extern "C" host imports)
    ├── krust-macros/           (Proc macros: #[krust::app], #[krust::commands])
    ├── krust/                  (Safe ergonomic SDK, FlightContext, math, PID, handles, async executor)
    └── krust-examples/         (Reference missions: gravity_turn, mun_transfer, gui_dashboard)
```

> **Compact `.wasm` Release Profile:** Starter templates ship with `[profile.release]` tuned for small flight binaries (`opt-level = "z"`, `lto = true`, `codegen-units = 1`, `panic = "abort"`, `strip = true`) so default `std` + `serde_json` programs comfortably fit within Tier 1's 512 KiB Flash quota.

---

## 2. Primary Paradigm: Explicit Cyclic State Machine (Style 2)

Mirroring modern flight software (SpaceX Dragon/Falcon, NASA Orion, JPL F'), the core `kRust` model is a deterministic **50 Hz cyclic executive** with an explicit, serializable `State` struct and a mockable `FlightContext` facade (enabling native `cargo test` simulation of flight software outside KSP!):

```rust
pub trait FlightSoftware: Sized {
    /// Transparent, serializable flight state that survives KSP quicksave/quickload
    /// AND mid-mission recompilation!
    type State: serde::Serialize + serde::de::DeserializeOwned + Default;

    /// Schema version bumped only on breaking State struct changes.
    const STATE_SCHEMA_VERSION: u32 = 1;

    /// Called once on fresh load or reboot.
    fn init(ctx: &mut FlightContext) -> Self;

    /// Called at 50 Hz FixedUpdate.
    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand);

    /// Optional emergency override hook invoked on host `ABORT`.
    /// Return `AbortAction::Handled` to take control, or `AbortAction::HostFallback`
    /// to let kFSW fire KSP's stock Abort action group.
    fn on_abort(&mut self, _ctx: &mut FlightContext, _reason: &str) -> AbortAction {
        AbortAction::HostFallback
    }

    /// Accessors for automatic persistence.
    fn state(&self) -> &Self::State;
    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self;
}
```

### `FlightContext` — Host Facade & Native Unit Testing
`FlightContext` provides structured access to host services (`ctx.info(...)`, `ctx.warn(...)`, `ctx.hud(...)`, `ctx.parts()`, `ctx.fs()`, `ctx.ipc()`, `ctx.warp()`, `ctx.gui()`). On `wasm32-unknown-unknown`, it dispatches to `krust-sys` host imports; on native `cargo test`, it can be backed by `MockFlightContext` so users can unit-test ascent/landing guidance without launching KSP.

### What `#[krust::app]` Generates
Annotating `impl FlightSoftware for MyRocket` with `#[krust::app]` (or `#[krust::app(commands)]` when using custom telecommands) generates:
1. All required `extern "C"` WASM exports (`kfsw_abi_version`, `kfsw_alloc`, `kfsw_free`, `kfsw_init`, `kfsw_tick`, `kfsw_on_abort`, `kfsw_save_state`, `kfsw_load_state`).
2. Safe single-threaded singleton storage using `RefCell<Option<MyRocket>>` inside a `wasm32` `Sync` wrapper — **zero `static mut` references** (Rust 2024 compliant and traps cleanly on accidental re-entrancy).
3. A custom panic hook (using `std::panic::set_hook` in default `std` builds, or `#[panic_handler]` in `no_std` builds) that logs the panic message and file/line via `host_log(ERROR, ...)` before trapping.
4. Automatic `State` serialization via `serde_json` (default in `std` builds, tolerant of new `#[serde(default)]` fields added during mid-mission hot-reload!) or `postcard` (compact binary, required in `no_std` builds via `#[krust::app(codec = "postcard")]`).

---

## 3. Typed Custom Telecommands (`#[krust::commands]`)

Because Rust proc macros cannot inspect separate `impl` blocks, `#[krust::commands]` implements the `krust::CommandHandler` trait on `MyRocket`, and `#[krust::app(commands)]` wires `kfsw_on_command` and `kfsw_get_command_manifest` to `<MyRocket as krust::CommandHandler>` (zero duplicate symbols!):

```rust
#[krust::commands]
impl MyRocket {
    /// Set target apoapsis in kilometers and optional inclination in degrees.
    #[krust::command(name = "set_ap")]
    fn set_apoapsis(
        &mut self,
        ctx: &mut FlightContext,
        ap_km: f64,
        #[arg(default = 0.0)] inc_deg: f64,
    ) -> Result<String, String> {
        if ap_km < 70.0 {
            return Err("Apoapsis must be >= 70 km for Kerbin orbit".into());
        }
        self.state.target_ap_m = ap_km * 1000.0;
        self.state.target_inc_rad = inc_deg.to_radians();
        ctx.info(format_args!("Target updated: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"));
        Ok(format!("OK: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"))
    }
}
```

- Parses doc comments into `HELP` descriptions and generates JSON manifest metadata.
- Supports typed arguments (`f64`, `i32`, `bool`, `String`, enums) with clear error messages.
- Layer 1 host executive commands (`ABORT`, `HALT`, `REBOOT`, `LOAD`, `RELOAD`, `STATUS`, `HELP`) always take precedence.

---

## 4. Optional `async` / `.await` Layer (Style 1)

For sequential mission scripts, background auto-stagers, and event watchdogs, `krust::task` provides a **single-threaded cooperative executor** layered cleanly *on top of* `tick(dt)` — requiring zero changes to `kWASM`:

```rust
use krust::task::{Executor, wait_until, sleep_ut, with_cmd};

// Inside init() / restore():
executor.spawn(async {
    loop {
        wait_until(|tlm| tlm.flags.contains(TlmFlags::FLAMEOUT_DETECTED) || tlm.max_thrust < 1.0).await;
        with_cmd(|cmd| cmd.trigger_stage());
        sleep_ut(1.5).await; // Uses monotonic tlm.ut (Universal Time)
    }
});

// Inside tick():
self.executor.poll(tlm, cmd);
```

### Memory Safety & Semantics of `Executor::poll`
- **Scoped TLS Context (Zero Aliasing UB):** `Executor::poll(tlm, cmd)` exclusively borrows `cmd: &mut ControlCommand` for the duration of the poll and installs a drop-guarded TLS cell (`Cell<*const TelemetryFrame>`, `Cell<*mut ControlCommand>`) that is cleared on exit/unwind. Helpers (`wait_until`, `wait_for_duration`, `sleep_ut`, `sleep_met`, `with_cmd`) access this cell strictly inside `poll()`; calling `with_cmd` outside an active `Executor::poll` panics immediately with a clear diagnostic.
- **Combinators:** `wait_for_duration(seconds, predicate)` waits until `predicate(tlm)` remains continuously true for `seconds` of `tlm.ut` (resetting its internal timer whenever `predicate` becomes false — ideal for fault/tumble watchdogs without manual deadline bookkeeping!).
- **Clock Source:** `sleep_ut(seconds)` compares against `tlm.ut` (Universal Time, monotonic across physics ticks and warp). `sleep_met(seconds)` is also provided for mission-elapsed timing.
- **Explicit Persistence Boundary:** Rust `async` generator futures are opaque and not serializable across quicksave/recompile. Keep mission-critical phase/target state in `Self::State` and re-spawn background `async` helpers (like auto-stagers or watchdogs) in `restore()`.

---

## 5. Safe Wrappers & Math Utilities

- **RAII Handles:** `Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, `GuiWindow`, `GuiWidget`, `Plot` wrap owned `u64` handles and call `host_handle_release` in `Drop`. (Store GUI/VecDraw handles on `Self` for as long as they should stay visible!)
- **Right-Handed Double-Precision Math (`krust::math`):**
  - `Vec3d`, `Quatd` with aerospace constructors: `Quatd::from_heading_pitch_roll(heading_rad, pitch_rad, roll_rad, tlm)` (using `Topocentric` ENU → `BodyInertial` ECI).
  - `PidController` (anti-windup integral clamping + derivative-on-measurement).

---

## 6. End-to-End Examples

### Example 1: Full-Stack Gravity Turn (Cyclic State Machine + `#[krust::commands]` + `async` Auto-Stager & Watchdog)

This example combines every core `kRust` feature in one flight binary: an explicit serializable `Phase` state machine, a typed `set_ap` telecommand, concurrent `async` background tasks (auto-stager + tumble watchdog) re-spawned cleanly on quicksave/quickload, and an `on_abort()` hook.

```rust
use krust::prelude::*;
use krust::task::{Executor, sleep_ut, wait_for_duration, wait_until, with_cmd};
use serde::{Deserialize, Serialize};

#[derive(Default, Serialize, Deserialize)]
enum Phase { #[default] Prelaunch, Ascent, CoastToAp, Circularize, Orbit }

#[derive(Serialize, Deserialize)]
struct AscentState {
    phase: Phase,
    #[serde(default = "default_ap")]
    target_ap_m: f64,
    #[serde(default)]
    target_inc_rad: f64,
}
fn default_ap() -> f64 { 85_000.0 }
impl Default for AscentState {
    fn default() -> Self { Self { phase: Phase::Prelaunch, target_ap_m: default_ap(), target_inc_rad: 0.0 } }
}

pub struct AscentComputer {
    state: AscentState,
    executor: Executor, // Re-spawned on init() and restore()
}

impl AscentComputer {
    fn spawn_background_tasks(executor: &mut Executor) {
        // 1. Concurrent async auto-stager (waits until after liftoff & clamp release)
        executor.spawn(async {
            wait_until(|tlm| tlm.situation != Situation::Prelaunch && tlm.met > 2.0).await;
            loop {
                wait_until(|tlm| {
                    tlm.flags.contains(TlmFlags::FLAMEOUT_DETECTED) || tlm.max_thrust < 1.0
                }).await;
                with_cmd(|cmd| cmd.trigger_stage());
                sleep_ut(1.5).await; // Ullage/decoupler settle delay without blocking guidance
            }
        });

        // 2. Concurrent async tumble watchdog (fires stock abort if steering error > 35 deg for 2s)
        executor.spawn(async {
            let max_err_rad = 35.0_f64.to_radians();
            wait_for_duration(2.0, move |tlm| {
                tlm.altitude_asl > 1_000.0 && tlm.steering_error_rad > max_err_rad
            }).await;
            with_cmd(|cmd| cmd.trigger_stock_abort());
        });
    }
}

#[krust::commands]
impl AscentComputer {
    /// Update target apoapsis (km) and optional inclination (deg) mid-flight.
    #[krust::command(name = "set_ap")]
    fn set_apoapsis(
        &mut self,
        ctx: &mut FlightContext,
        ap_km: f64,
        #[arg(default = 0.0)] inc_deg: f64,
    ) -> Result<String, String> {
        if ap_km < 70.0 {
            return Err("Apoapsis must be >= 70 km for Kerbin orbit".into());
        }
        self.state.target_ap_m = ap_km * 1000.0;
        self.state.target_inc_rad = inc_deg.to_radians();
        ctx.info(format_args!("Target updated: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"));
        Ok(format!("OK: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"))
    }
}

#[krust::app(commands)]
impl FlightSoftware for AscentComputer {
    type State = AscentState;

    fn init(ctx: &mut FlightContext) -> Self {
        ctx.info("AscentComputer initialized. Type `set_ap <km>` to change target.");
        let mut executor = Executor::new();
        Self::spawn_background_tasks(&mut executor);
        Self { state: AscentState::default(), executor }
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        match self.state.phase {
            Phase::Prelaunch => {
                ctx.set_status("PRELAUNCH: Igniting");
                cmd.set_throttle(1.0);
                cmd.trigger_stage();
                self.state.phase = Phase::Ascent;
            }
            Phase::Ascent => {
                let pitch_rad = (core::f64::consts::FRAC_PI_2
                    * (1.0 - (tlm.altitude_asl / 45_000.0).clamp(0.0, 1.0)).powf(0.65))
                    .max(5.0_f64.to_radians());
                let heading_rad = core::f64::consts::FRAC_PI_2 - self.state.target_inc_rad;
                cmd.steer_heading_pitch(heading_rad, pitch_rad, tlm);
                cmd.set_throttle(1.0);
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
                if tlm.time_to_ap < 15.0 {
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
            Phase::Orbit => { /* ControlCommand is zeroed each tick -> controls released */ }
        }

        // Poll concurrent auto-stager & tumble watchdog only while actively ascending
        if matches!(self.state.phase, Phase::Ascent | Phase::Circularize) {
            self.executor.poll(tlm, cmd);
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        ctx.warn(format_args!("Abort requested ({reason}): firing stock LES!"));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State { &self.state }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        ctx.info("AscentComputer restored from save; re-arming watchdogs.");
        let mut executor = Executor::new();
        Self::spawn_background_tasks(&mut executor);
        Self { state, executor }
    }
}
```

### Example 2: Stretch Goal — Custom In-Game GUI & Live Telemetry Plot (Full Lifecycle)

You don't need a separate "launch GUI" step in KSP: as soon as you run `LOAD ascent_dashboard.wasm` (or set it as the part's boot file), `init()` (or `restore()` on quickload) creates the `AscentUi` handles and stores them on `Self`. The window appears automatically in-game and closes cleanly when the handles drop or the CPU is `HALT`/`REBOOT`ed.

```rust
use krust::prelude::*;

struct AscentUi {
    win: GuiWindow,
    ap_slider: GuiWidget,
    abort_btn: GuiWidget,
    alt_plot: Plot,
}

impl AscentUi {
    fn create(ctx: &mut FlightContext, init_ap_km: f64) -> Result<Self, AbiError> {
        let win = ctx.gui().window("Ascent Guidance", 320.0, 260.0)?;
        let ap_slider = win.add_slider("Target Ap (km)", 75.0, 250.0, init_ap_km)?;
        let abort_btn = win.add_button("Trigger Abort")?;
        let alt_plot = win.add_plot("Altitude (km)", 300, 0.0, 100.0, false)?;
        Ok(Self { win, ap_slider, abort_btn, alt_plot })
    }
}

pub struct DashboardRocket {
    state: AscentState,
    ui: Option<AscentUi>, // Stored on Self so RAII handles stay alive & visible!
}

#[krust::app]
impl FlightSoftware for DashboardRocket {
    type State = AscentState;

    fn init(ctx: &mut FlightContext) -> Self {
        let state = AscentState::default();
        let ui = AscentUi::create(ctx, state.target_ap_m / 1000.0).ok();
        Self { state, ui }
    }

    fn tick(&mut self, _ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if let Some(ui) = &mut self.ui {
            // 1. Drain widget interactions from the on-screen window
            let mut closed = false;
            for ev in ui.win.poll_events() {
                if ev.kind == GuiEventKind::WindowClosed {
                    closed = true;
                } else if ev.widget == ui.ap_slider {
                    self.state.target_ap_m = ev.value_f64 * 1000.0;
                } else if ev.widget == ui.abort_btn {
                    cmd.trigger_stock_abort();
                }
            }
            if closed {
                self.ui = None; // Drops RAII handles cleanly
                return;
            }

            // 2. Push 10 Hz live altitude samples to the plot
            if tlm.tick_count % 5 == 0 {
                let _ = ui.alt_plot.push(0, tlm.met, tlm.altitude_asl / 1000.0);
            }
        }

        // 3. Run normal guidance using self.state.target_ap_m ...
    }

    fn state(&self) -> &Self::State { &self.state }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        // Recreate the GUI window on F9 quickload / hot-reload using the saved target!
        let ui = AscentUi::create(ctx, state.target_ap_m / 1000.0).ok();
        Self { state, ui }
    }
}
```
