# 60-Second Quickstart

You can fly your first WebAssembly flight program in under a minute using the prebuilt `.wasm` binaries in `GameData/kFSW/FlightSoftware/`.

## Step 1: Attach a kFSW Flight Computer in the VAB

kFSW provides four standalone Flight Computer parts across three Career tiers under the **Control** category (stock pods and probe cores are never modified). For your first flight, either Tier 1 starter core works out of the box:

- **`kFSW-125 Inline Flight Computer`** (`kfsw_core_125`) — Tier 1, 1.25 m inline stack avionics ring (`0.08 t`, `512 KiB` Flash, `100,000` cycles/tick).
- **`kFSW-R Radial Flight Computer`** (`kfsw_core_radial`) — Tier 1, compact surface-mounted avionics unit (`0.02 t`, `512 KiB` Flash, `100,000` cycles/tick).

*(Higher-tier parts—`kFSW-250` (`kfsw_core_t2_125`) and `kFSW-900` (`kfsw_core_t3_250`)—scale up Flash storage, `cyclesPerTick` ceilings, and unlocked capabilities; see [Flight Computer Parts](../in-game/parts.md).)*

1. Build any simple Kerbin rocket (or load a stock rocket) in the VAB.
2. Attach either `kFSW-125 Inline Flight Computer` or `kFSW-R Radial Flight Computer`.
3. Right-click the part in the VAB to open its PAW (Part Action Window) and optionally pick a **`kFSW Boot File`** (for example `telemetry_hello.wasm`, or `gravity_turn_m4.wasm` for a hands-free orbit).

> **Tip:** If you leave **`kFSW Boot File`** unset in the VAB, the CPU boots in `IDLE` (drawing `0 EC/s`) and you can load any `.wasm` live on the pad with `LOAD`.

---

## Step 2: Open the Terminal & Run `telemetry_hello.wasm`

Launch your vessel to the pad and click the **kFSW** app-launcher toolbar button to open the Terminal window (on multi-CPU vessels, switch cores with `<` / `>`).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/quickstart-telemetry-hello.png`]**
>
> **Scene:** Simple rocket on the Kerbin launchpad with a `kFSW-125 Inline Flight Computer` attached.
> **Camera:** Standard launchpad view showing the rocket and pad tower.
> **UI State:** Expanded kFSW Terminal window open on screen after running `LOAD telemetry_hello`, `ping`, `info`, `STATUS`, and `TLM`.
> **Must Show:** Terminal header showing `telemetry_hello.wasm` in `RUNNING` state, `ping` → `pong` reply, `info` telemetry line, `STATUS` cycle usage, and `TLM` snapshot.

</div>

If you did not select a boot file in the VAB, type `LOAD` in the terminal command box (press `Tab` to autocomplete `.wasm` filenames from your Archive):

```text
LOAD telemetry_hello
```

Try the guest's Layer 2 commands and the executive's Layer 1 commands:

```text
ping
info
STATUS
TLM
```

- **`ping`** — Calls the guest command registered in `telemetry_hello.wasm`, incrementing its persistent ping counter and replying `pong`.
- **`info`** — Prints the latest altitude, surface speed, stage, situation, and ping count.
- **`STATUS`** — Shows CPU state (`RUNNING`), loaded binary, cycle consumption vs. `cyclesPerTick`, control authority, and last fault.
- **`TLM`** — Prints a snapshot of the host `TelemetryFrame` sampled at 50 Hz.

---

## Step 3: Fly Hands-Free with `gravity_turn_m4.wasm`

Ready for a real launch? Either select **`gravity_turn_m4.wasm`** as the **`kFSW Boot File`** in the VAB, or load it directly on the pad:

```text
LOAD gravity_turn_m4
```

On a standard multi-stage Kerbin rocket with sufficient TWR and `~3,400 m/s` vacuum delta-v, `gravity_turn_m4.wasm` automatically activates the first stage, clears the pad, flies a pitch-over gravity turn, coasts to apoapsis, and circularizes into a `~85 km` Kerbin orbit hands-free.

> **Emergency Override:** Click the red **`ABORT`** button in the terminal header (or press KSP's `Abort` key / type `ABORT` in the terminal) at any time to invoke the guest's `on_abort` handler or fall back to stock throttle-cut + Abort action group.

---

## Diagnostic Fixtures Included

Two additional prebuilt `.wasm` programs in `GameData/kFSW/FlightSoftware/` are handy when verifying a new rocket or testing kFSW's sandbox:

| Fixture | What It Tests |
| :--- | :--- |
| `launchpad_sign_test.wasm` | Verify pitch, yaw, roll, RCS, and throttle sign conventions on the pad using `test pitch`, `test yaw`, `test roll`, `test rcs`, `test throttle`, and `stop`. |
| `infinite_loop_test.wasm` | Intentionally spins in an infinite loop during `tick()` to demonstrate deterministic `CycleLimitExceeded` trapping (`CPU CYCLES` terminal banner / internal `OutOfFuel` status): the CPU safely faults to neutral controls while KSP stays smooth at 60 FPS. |
