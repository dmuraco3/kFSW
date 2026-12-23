# Concurrent `async`/`.await` Tasks (`krust::task`)

While your primary mission phases belong in an explicit cyclic `State` struct, sequential background jobs — such as debounced auto-staging, tumble watchdogs, or multi-step ullage delays — are much cleaner when written with `async`/`.await`.

`krust::task` provides a **single-threaded cooperative executor** layered cleanly on top of `FlightSoftware::tick`, supporting both `std` and `no_std + alloc` builds.

```text
+-----------------------------------------------------------------------------+
|                Executor::poll(tlm, cmd)  (called inside tick)               |
+-----------------------------------------------------------------------------+
|                                                                             |
|  1. Enters drop-guarded PollContextGuard (installs tlm & cmd in TLS)        |
|  2. Polls each active, non-cancelled task once in spawn order:              |
|       - wait_until / wait_for_duration / sleep_ut / sleep_met read TLS tlm  |
|       - with_cmd(|cmd| ...) temporarily clears cmd pointer -> &mut cmd      |
|       - Poll::Ready(()) -> marks Finished and removes task                  |
|       - Poll::Pending   -> keeps task for next 50 Hz tick                   |
|  3. PollContextGuard drops on return OR unwind -> clears TLS pointers       |
|                                                                             |
+-----------------------------------------------------------------------------+
```

---

## `Executor` and `TaskHandle`

`Executor` (`krust::task::Executor`, also in `krust::prelude::*`) holds `Pin<Box<dyn Future<Output = ()> + 'static>>` tasks and drives them once per `poll()` call.

| Method | Signature | Behavior |
| :--- | :--- | :--- |
| `Executor::new` | `pub fn new() -> Self` | Creates an empty executor (`Default` is also implemented). |
| `Executor::spawn` | `pub fn spawn<F>(&mut self, future: F) -> TaskHandle where F: Future<Output = ()> + 'static` | Queues a future and returns a `TaskHandle`. |
| `Executor::poll` | `pub fn poll(&mut self, tlm: &TelemetryFrame, cmd: &mut ControlCommand)` | Polls every active, non-cancelled task once in spawn order, dropping completed and cancelled tasks before returning. Panics if nested inside another active `Executor::poll`. |
| `Executor::active_count` | `pub fn active_count(&self) -> usize` | Returns the count of currently running (non-cancelled, non-finished) tasks. |
| `Executor::clear` | `pub fn clear(&mut self)` | Drops all queued tasks immediately, marking still-running handles as cancelled. |

`TaskHandle` is `Clone` and lets you inspect or cancel a spawned task at any time:

| Method | Signature | Behavior |
| :--- | :--- | :--- |
| `TaskHandle::cancel` | `pub fn cancel(&self)` | Marks the task as cancelled. It will never be polled again, decrements `active_count()` immediately, and is dropped on the next `Executor::poll()`. |
| `TaskHandle::is_finished` | `pub fn is_finished(&self) -> bool` | Returns `true` if the task completed, was cancelled, or its `Executor` was cleared/dropped. |
| `TaskHandle::is_cancelled` | `pub fn is_cancelled(&self) -> bool` | Returns `true` if cancelled (or cleared/dropped before completion). |

---

## Drop-Guarded Context Accessors: `with_tlm` and `with_cmd`

Because an `async` block runs across multiple `tick()` calls, it cannot capture `&TelemetryFrame` or `&mut ControlCommand` directly in its future state. Instead, `Executor::poll(tlm, cmd)` installs those pointers in a drop-guarded thread-local slot (or single-threaded cell in `no_std`) for the duration of that single `poll()` call, and clears them automatically on return or panic unwind.

```rust
pub fn with_tlm<R, F>(f: F) -> R
where
    F: FnOnce(&TelemetryFrame) -> R;

pub fn with_cmd<R, F>(f: F) -> R
where
    F: FnOnce(&mut ControlCommand) -> R;
```

### Mandatory Safety & Panic Rules

1. **Never call `with_cmd`, `with_tlm`, or context-dependent futures outside `Executor::poll`:**
   Calling `with_cmd` or `with_tlm` outside `Executor::poll` panics immediately (`"krust::task::with_cmd called outside Executor::poll"` / `"krust::task::with_tlm called outside Executor::poll"`).
2. **Never nest `with_cmd` inside another `with_cmd`:**
   `with_cmd` uses a re-entrancy guard that temporarily clears the `ControlCommand` pointer while your closure runs, preventing `&mut ControlCommand` aliasing UB. Nesting `with_cmd` panics cleanly (`"krust::task::with_cmd cannot be nested inside another with_cmd call"`). Calling `with_tlm` *inside* `with_cmd` is allowed and safe.
3. **Never nest `Executor::poll` inside another `Executor::poll`:**
   `PollContextGuard` panics if an inner `Executor::poll` is invoked while an outer `poll` is active.
4. **Do not hold references across `.await`:**
   Only read telemetry or mutate `cmd` synchronously inside the closure passed to `with_tlm` / `with_cmd`.

---

## Timing & Telemetry Primitives

All timing and predicate futures are in `krust::task` and re-exported in `krust::prelude::*`:

| Function | Signature | Semantics |
| :--- | :--- | :--- |
| `wait_until` | `pub fn wait_until<F>(pred: F) -> WaitUntil<F> where F: FnMut(&TelemetryFrame) -> bool` | Polls `pred(tlm)` each tick and resolves once it returns `true`. |
| `wait_for_duration` | `pub fn wait_for_duration<F>(seconds: f64, pred: F) -> WaitForDuration<F> where F: FnMut(&TelemetryFrame) -> bool` | Resolves once `pred(tlm)` stays **continuously `true`** for at least `seconds` of `tlm.ut`. **Resets its timer whenever `pred(tlm)` flickers to `false`** (or if `tlm.ut` jumps backward). Resolves immediately when `seconds <= 0.0` and `pred(tlm)` is `true`. **Panics if `seconds` is `NaN`.** |
| `sleep_ut` | `pub fn sleep_ut(seconds: f64) -> SleepUt` | Sleeps for `seconds` measured against monotonic Universal Time (`tlm.ut`). Resolves on first poll if `seconds <= 0.0`. **Panics if `seconds` is `NaN`.** |
| `sleep_met` | `pub fn sleep_met(seconds: f64) -> SleepMet` | Sleeps for `seconds` measured against Mission Elapsed Time (`tlm.met`). Resolves on first poll if `seconds <= 0.0`. **Panics if `seconds` is `NaN`.** |
| `yield_now` | `pub fn yield_now() -> YieldNow` | Yields execution for exactly one `Executor::poll` tick (`Pending` once, then `Ready(())`). |

> **Non-finite Clock Protection:** `wait_for_duration`, `sleep_ut`, and `sleep_met` ignore non-finite `ut`/`met` ticks (`NaN`, `±Inf`) so bad frames neither latch a bogus baseline nor false-trigger early.

---

## Combinators: `join2`, `select`, `join!`, and `select!`

### Functions

- **`join2(a, b)`**: `pub async fn join2<A, B>(a: A, b: B) -> (A::Output, B::Output)`
  Polls both futures concurrently until both complete, returning their outputs as a tuple.
- **`select(a, b)`**: `pub fn select<A, B>(a: A, b: B) -> Select2<A, B>` (resolves to `Either<A::Output, B::Output>`)
  Polls `a`, then `b`. Whichever completes first wins, and the **losing future is dropped immediately** before returning `Either::Left(val)` or `Either::Right(val)`.

```rust
pub enum Either<L, R> {
    Left(L),
    Right(R),
}
```

### Macros

- **`join!(fut1, fut2, ...)`** — Polls any number of futures concurrently inside an `async` block until all complete, evaluating to a tuple `(out1, out2, ...)`.
- **`select!`** — Supports two forms:
  1. **Braced match arms:** Races N futures in declaration order and drops all losing futures immediately before executing the winning branch:
     ```rust
     let outcome = select! {
         _ = wait_until(|tlm| tlm.apoapsis >= 85_000.0) => "ap_reached",
         _ = sleep_ut(180.0) => "burn_timeout",
     };
     ```
  2. **2-future shorthand:** `select!(fut1, fut2)` evaluates directly to `Either<A::Output, B::Output>`:
     ```rust
     match select!(wait_until(|tlm| tlm.altitude_asl > 10_000.0), sleep_ut(60.0)) {
         Either::Left(()) => { /* cleared 10 km */ }
         Either::Right(()) => { /* timed out */ }
     }
     ```

---

## Persistence Boundary: Re-Arming Tasks in `restore()`

Rust `async` futures are opaque compiler-generated state machines — they **cannot** be serialized with `serde` across `F5`/`F9` quicksaves or `RELOAD --keep-state`.

The canonical `kRust` pattern (used in [`upper_m6`](https://github.com/dmuraco3/kFSW/blob/main/src/kRust/crates/krust-examples/upper_m6/src/lib.rs)) separates durable state from transient tasks:

1. Keep all mission progress flags (`phase`, `staged`, `watchdog_tripped`, target altitudes) in `Self::State` (`Serialize + Deserialize`).
2. Keep `executor: Executor` (and any `TaskHandle` / shared `Rc<Cell<bool>>` flags) on `Self`, **not** inside `Self::State` — or if stored in a struct with `#[derive(Serialize, Deserialize)]`, exclude `Executor` via `#[serde(skip)]`.
3. Centralize task spawning in a helper like `Self::spawn_background_tasks(&state, &mut executor, ...)` that inspects `state` to spawn **only the tasks still applicable** to the current mission phase.
4. Call that helper from **both** `init()` and `restore()`.

Notice how `upper_m6` uses shared `Rc<Cell<bool>>` flags to bridge `async` tasks back to `Self::State` safely:

```rust
use std::rc::Rc;
use core::cell::Cell;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Ascent,
    Staged,
    WatchdogTriggered,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
pub struct UpperState {
    #[serde(default)]
    pub phase: Phase,
    #[serde(default)]
    pub staged: bool,
    #[serde(default)]
    pub watchdog_tripped: bool,
}

pub struct UpperStage {
    state: UpperState,
    executor: Executor, // Never serialized; re-armed in init() and restore()
    auto_stage_req: Rc<Cell<bool>>,
    watchdog_abort_req: Rc<Cell<bool>>,
    auto_stage_handle: Option<TaskHandle>,
}

impl UpperStage {
    fn spawn_background_tasks(
        state: &UpperState,
        executor: &mut Executor,
        auto_stage_req: &Rc<Cell<bool>>,
        watchdog_abort_req: &Rc<Cell<bool>>,
    ) -> Option<TaskHandle> {
        let tripped = state.watchdog_tripped || state.phase == Phase::WatchdogTriggered;

        // Only arm the auto-stager if we haven't staged yet and haven't aborted.
        let auto_stage_handle = if !state.staged && !tripped {
            let stage_flag = Rc::clone(auto_stage_req);
            Some(executor.spawn(async move {
                wait_for_duration(0.5, |tlm| {
                    tlm.situation != Situation::Prelaunch
                        && tlm.current_stage > 0
                        && tlm.flameout_detected()
                })
                .await;
                with_cmd(|cmd| cmd.trigger_stage());
                stage_flag.set(true);
            }))
        } else {
            None
        };

        // Only arm the tumble watchdog if it hasn't already tripped.
        if !tripped {
            let abort_flag = Rc::clone(watchdog_abort_req);
            let max_err_rad = 35.0_f64.to_radians();
            executor.spawn(async move {
                wait_for_duration(2.0, move |tlm| {
                    tlm.situation != Situation::Prelaunch
                        && tlm.altitude_asl > 500.0
                        && tlm.steering_error_rad > max_err_rad
                })
                .await;
                with_cmd(|cmd| {
                    cmd.set_throttle(0.0);
                    cmd.trigger_stock_abort();
                });
                abort_flag.set(true);
            });
        }

        auto_stage_handle
    }

    fn build_from_state(state: UpperState) -> Self {
        let mut executor = Executor::new();
        let tripped = state.watchdog_tripped || state.phase == Phase::WatchdogTriggered;
        let auto_stage_req = Rc::new(Cell::new(state.staged));
        let watchdog_abort_req = Rc::new(Cell::new(tripped));
        let auto_stage_handle = Self::spawn_background_tasks(
            &state,
            &mut executor,
            &auto_stage_req,
            &watchdog_abort_req,
        );
        Self {
            state,
            executor,
            auto_stage_req,
            watchdog_abort_req,
            auto_stage_handle,
        }
    }
}

#[krust::app]
impl FlightSoftware for UpperStage {
    type State = UpperState;

    fn init(_ctx: &mut FlightContext) -> Self {
        Self::build_from_state(UpperState::default())
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if self.state.watchdog_tripped || self.state.phase == Phase::WatchdogTriggered {
            cmd.set_throttle(0.0);
            return;
        }

        // Run guidance, then poll background tasks once per tick:
        self.executor.poll(tlm, cmd);

        if self.watchdog_abort_req.get() {
            self.state.watchdog_tripped = true;
            self.state.phase = Phase::WatchdogTriggered;
            self.executor.clear();
            self.auto_stage_handle = None;
            ctx.warn("Tumble watchdog triggered stock abort!");
        } else if self.auto_stage_req.get() && !self.state.staged {
            self.state.staged = true;
            self.state.phase = Phase::Staged;
            if let Some(h) = self.auto_stage_handle.take() {
                h.cancel();
            }
        }
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        let app = Self::build_from_state(state);
        ctx.info(format_args!(
            "Restored UpperStage (active_tasks={})",
            app.executor.active_count()
        ));
        app
    }
}
```

Because `UpperStage::restore` delegates to `Self::build_from_state(state)`:
- Before staging, both the auto-stager and tumble watchdog are re-armed (`active_count() == 2`).
- After staging (`state.staged == true`), only the tumble watchdog is re-armed (`active_count() == 1`).
- After an abort (`state.watchdog_tripped == true`), zero tasks are spawned (`active_count() == 0`).
