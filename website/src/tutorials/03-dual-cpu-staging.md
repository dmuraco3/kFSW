# Tutorial 3: Dual-CPU Staging Handoff & `async` Watchdogs (`upper_m6` + `booster_m6`)

In this tutorial you will build a two-stage rocket carrying **two independent `kFSW` flight computers**—an upper-stage core running `upper_m6.wasm` (`UpperM6`) and a booster-stage core running `booster_m6.wasm` (`BoosterM6`).

Together, these two `#![no_std]` + `postcard` programs demonstrate Milestone 6 features:

- Cooperative `async`/`.await` tasks via `krust::task::Executor` (auto-stager + tumble watchdog) and task re-arming across `restore()`
- Persistent per-CPU `Flash` logging (`upper_log.txt`, `booster_log.txt`)
- Tagged Inter-CPU Messaging (`TAG` + `ctx.ipc()`) across stage separation

---

## 1. Building the 2-Core Rocket & Tagging the CPUs

In the VAB, assemble a two-stage rocket with two separate `kFSW` cores:

1. **Upper Stage Core (`kFSW-125`):** Place a `kfsw_core_125` (`kFSW-125 Inline Flight Computer`) on the upper stage above the stage decoupler.
2. **Booster Stage Core (`kFSW-R`):** Surface-attach a `kfsw_core_radial` (`kFSW-R Radial Flight Computer`) directly to the lower booster stage below the decoupler (along with a probe core or control authority on the booster if you want attitude hold after separation).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial3-dual-cpu-rocket.png`]**
>
> **Scene:** Two-stage rocket in the VAB or on the Kerbin launchpad with both flight computers clearly visible on their respective stages.
> **Camera:** Side-three-quarter close-up framing the stage decoupler area so both the inline `kFSW-125` on the upper stage and the radially mounted `kFSW-R` on the booster stage are recognizable.
> **UI State:** The `kFSW` terminal window open showing either `upper` or `booster` active with the `<` / `>` core-switcher buttons visible in the terminal header (and optionally a PAW open on the other core showing its `kFSW CPU Tag` / `kFSW Boot File`), before launch.
> **Must Show:** Both `kFSW-125` (upper stage) and `kFSW-R` (booster stage) hardware parts mounted on separate stages, plus the single `kFSW` terminal with `<` / `>` core switching and `TAG` / `LOAD` configuration.

</div>

### Configuring Tags & Programs on the Pad

Open the `kFSW` terminal via the **kFSW** app-launcher toolbar button, then switch between the upper and booster cores using the **`<`** / **`>`** buttons in the terminal header.

On the **upper stage** `kFSW-125` core:

```text
TAG upper
LOAD upper_m6.wasm
```

Click **`<`** or **`>`** in the terminal header to cycle to the **booster stage** `kFSW-R` core, then run:

```text
TAG booster
LOAD booster_m6.wasm
```

> **About `TAG`:** Running `TAG` with no arguments prints the CPU's current IPC tag. Running `TAG ""` clears the tag. Tags are up to `64` UTF-8 bytes (`IpcRouter::MaxTagBytes`).

---

## 2. Why `#![no_std]` + `codec = "postcard"`?

Both `src/kRust/crates/krust-examples/upper_m6/src/lib.rs` and `booster_m6/src/lib.rs` opt out of the Rust standard library (`#![cfg_attr(not(test), no_std)]`), pair `extern crate alloc;` with a tiny free-list `GlobalAlloc` backed by `core::arch::wasm32::memory_grow`, and configure `krust` in `Cargo.toml` for binary `postcard` state serialization:

```toml
[dependencies]
krust = { path = "../../krust", default-features = false, features = ["postcard"] }
serde.workspace = true
```

In each crate's `#[krust::app]` attribute:

```rust
#[krust::app(commands, no_std, codec = "postcard")]
impl FlightSoftware for UpperM6 {
    type State = UpperState;
    const STATE_SCHEMA_VERSION: u32 = 1;
    // ...
}
```

Switching from `std` + JSON (`ascent_m3.wasm` at `153.6 KiB`) to `no_std` + `postcard` trims the compiled binaries to **`93.0 KiB`** (`upper_m6.wasm`) and **`80.5 KiB`** (`booster_m6.wasm`) while keeping `OnSave`/`OnLoad` state persistence compact and deterministic.

---

## 3. Dual-CPU Sequence: Watchdogs, Staging & IPC Handoff

```text
Upper CPU (tag: "upper")                              Booster CPU (tag: "booster")
------------------------                              ----------------------------
init():                                               init():
  Write "UPPER_BOOT\n" -> Flash("upper_log.txt")        Write "BOOSTER_BOOT\n" -> Flash("booster_log.txt")
  Spawn async Task 1: Auto-Stager (0.5s debounce)       Phase = Standby
  Spawn async Task 2: Tumble Watchdog (2.0s sustain)
        |                                                     |
        | [Ascent ticks: poll executor]                       | [Standby ticks: recv_into loop, max 16/tick]
        |                                                     |
        |-- If err > 35° OR rate > 2.5 rad/s for 2.0s         |
        |   (above 500 m ASL):                                |
        |     cmd.set_throttle(0.0); trigger_stock_abort()    |
        |     Write "WATCHDOG_ABORT ..." -> upper_log.txt     |
        |     executor.clear(); Phase = WatchdogTriggered     |
        |                                                     |
        |-- Else on sustained flameout/thrust drop (0.5s):    |
        |     cmd.trigger_stage()                             |
        |     Phase = Staged; cancel auto-stage handle        |
        |     Write "STAGE_SEP ut=...\n" -> upper_log.txt     |
        |                                                     |
        |======== ctx.ipc().send("booster", 1, b"STAGE_SEP") ========>
                                                              | Match ch == 1 && payload == b"STAGE_SEP"
                                                              | Write "HANDOFF sender=upper ch=1 ut=...\n"
                                                              |   -> Flash("booster_log.txt")
                                                              | Phase = Active (handoff_ut = tlm.ut)
                                                              |
                                                              | [For 3.0s: steer_srf_retrograde + throttle 0.25]
                                                              v
                                                              | elapsed >= 3.0s -> throttle 0.0
                                                              | Phase = BurnComplete (holds srf retrograde)
```

---

## 4. Upper CPU Internals (`upper_m6`)

`UpperM6` tracks `UpperState` (`phase`, `staged`, `stage_sep_ut`, `ipc_sent`, `flash_logged`, `watchdog_tripped`, `pending_stage_trigger`, `target_pitch_deg`, `last_error`) across three phases (`Ascent`, `Staged`, `WatchdogTriggered`):

- **Cooperative `async` Auto-Stager:** Uses `wait_for_duration(0.5, ...)` (`STAGE_DEBOUNCE_S = 0.5`). Once the booster has produced thrust (`saw_thrust`), if `FLAMEOUT_DETECTED` or a thrust drop persists for `0.5 s` while `apoapsis < 85_000.0` m (`TARGET_AP_M`) and `commanded_throttle > 0.0`, the task invokes `with_cmd(|cmd| cmd.trigger_stage())` and signals `auto_stage_req`.
- **Cooperative `async` Tumble Watchdog:** Above `WATCHDOG_MIN_ALT_M` (`500.0` m ASL), `wait_for_duration(2.0, ...)` (`WATCHDOG_DURATION_S = 2.0`) monitors `steering_error_rad > 35.0°` (`WATCHDOG_MAX_ERR_DEG`) or `ang_vel_body.norm_sq() > 2.5^2` (`WATCHDOG_MAX_RATE_RAD_S = 2.5` rad/s). Momentary flickers reset the 2-second timer; a sustained 2-second tumble cuts throttle, fires `cmd.trigger_stock_abort()`, logs `WATCHDOG_ABORT`, and clears the `Executor`.
- **Smart `restore()` Re-Arming:** On quickload or hot-reload (`RELOAD --keep-state`), `UpperM6::restore` calls `build_from_state` and only spawns the tasks that still apply:
  - Auto-stager spawns **only** if `!state.staged && !tripped`.
  - Watchdog spawns **only** if `!tripped`.
- **Gravity Turn & MECO:** Pitches from `90°` down to `MIN_PITCH_DEG` (`5.0°`) over `GRAVITY_TURN_END_ALT_M` (`45_000.0` m), cutting throttle to `0.0` once `apoapsis >= 85_000.0` m.
- **Layer 2 Commands:**
  - `upper_status` — returns compact JSON (`phase`, `staged`, `ipc_sent`, `flash_logged`, `watchdog_tripped`, `active_tasks`, `stage_sep_ut`, `target_pitch_deg`, `last_error`).
  - `stage_now` — manually triggers stage separation and the `"STAGE_SEP"` IPC handoff immediately.

---

## 5. Booster CPU Internals (`booster_m6`)

`BoosterM6` persists `BoosterState` (`phase`, `handoff_received`, `handoff_sender`, `handoff_ut`, `handoff_channel`, `flash_logged`, `sep_burn_duration_s`, `last_error`) across `Standby`, `Active`, and `BurnComplete`:

- **Bounded Zero-Alloc IPC Polling:** In `tick()`, while `!handoff_received`, `BoosterM6` polls up to `MAX_IPC_POLL_PER_TICK` (`16`) messages per tick using fixed stack buffers (`[0u8; 128]` sender, `[0u8; 256]` payload) via `ctx.ipc().recv_into(...)`, falling back to `ctx.ipc().recv()` only on `AbiError::BufferTooSmall`.
- **Handoff & Separation Burn:** When it receives `b"STAGE_SEP"` (`STAGE_SEP_PAYLOAD`) on channel `1` (`STAGE_SEP_CHANNEL`), it logs `HANDOFF sender=<tag> ch=1 ut=<ut>\n` to `booster_log.txt`, switches to `Phase::Active`, steers `cmd.steer_srf_retrograde(tlm)`, and burns at `SEP_BURN_THROTTLE` (`0.25`) for `sep_burn_duration_s` (`3.0 s`) before cutting throttle to `0.0` in `Phase::BurnComplete`.
- **Layer 2 Command:**
  - `booster_status` — returns JSON (`phase`, `handoff_received`, `handoff_sender`, `handoff_channel`, `handoff_ut`, `flash_logged`, `sep_burn_duration_s`, `last_error`).

---

## 6. Inspecting `Flash` Logs in the Terminal

Each Tier 1 `kFSW` core owns an isolated **`512 KiB`** persistent `FlashVolume` (`2 MiB` on Tier 2, `8 MiB` on Tier 3), surviving quicksaves and vessel reloads. Both `upper_m6` and `booster_m6` cap their own log files at `16 KiB` (`MAX_FLASH_LOG_BYTES = 16 * 1024`).

After stage separation, inspect each core in the `kFSW` terminal (using **`<`** / **`>`** in the terminal header to switch cores):

```text
LS
CAT upper_log.txt
upper_status
```

Expected `upper_log.txt` contents:

```text
UPPER_BOOT
STAGE_SEP ut=142.38
```

Then cycle with **`<`** / **`>`** to the booster core:

```text
LS
CAT booster_log.txt
booster_status
```

Expected `booster_log.txt` contents:

```text
BOOSTER_BOOT
HANDOFF sender=upper ch=1 ut=142.38
```

> **Flash Terminal Commands:** `LS` (or `LS flash`) lists files on that core's Flash volume, `CAT <path>` prints up to `8 KiB` of UTF-8 text from Flash (add `--archive` to read from Archive), and `RM <path>` deletes files from Flash only.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/tutorial3-stage-sep-ipc-log.png`]**
>
> **Scene:** Mid-flight just after stage separation as the upper stage pulls away and the separated booster performs its 3.0 s retrograde separation burn.
> **Camera:** External view showing both the ascending upper stage and the separated booster behind/below it.
> **UI State:** The `kFSW` terminal window open with the `<` / `>` core switcher visible in the header—showing either `booster` (`CAT booster_log.txt` with `BOOSTER_BOOT`, `HANDOFF sender=upper ch=1 ut=...`, and `BOOSTER ACTIVE | Retro ...s` or `Burn Complete`) or `upper` (`CAT upper_log.txt` with `UPPER_BOOT`, `STAGE_SEP ut=...`, and `STAGED | IPC handoff`). Optionally include a second shot (or side-by-side composite) after cycling `<` / `>` to show both cores' logs.
> **Must Show:** Separated stages in flight and the `kFSW` terminal with `<` / `>` core switcher and `CAT` log output confirming the `"STAGE_SEP"` IPC handoff.

</div>

---

## 7. Practical Note: KSP's Physics Bubble & Booster Recovery

Once decoupled, the booster continues running its own `kFSW-R` flight software independently as long as KSP keeps the vessel loaded. However, **stock KSP unloads unfocused vessels once they drift more than `2.25 km` away below `23 km` altitude**.

- Short separation burns (`3.0 s` in `booster_m6`) complete well inside the stock physics bubble.
- If you extend `booster_m6` into a full SpaceX-style boostback and propulsive landing controller, pair `kFSW` with **FMRS (Flight Manager for Reusable Stages)** or **Physics Range Extender (PRE)** so KSP keeps the booster loaded all the way to touchdown.
