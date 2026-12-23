# Terminal & Flight Strip

kFSW integrates its console and compact flight monitor into a single collapsible, opaque dark IMGUI window (`TerminalWindow`). Open or close it from the **kFSW toolbar button** (`FW` cyan/green circuit icon) in the Flight or Map View app launcher.

Your window open/closed state, collapsed/expanded mode, and Archive path are persisted across sessions in `GameData/kFSW/PluginData/settings.cfg` (`KFSW_SETTINGS` node: `terminalOpen`, `terminalCollapsed`, `archivePath`).

---

## Window Layouts

### Collapsed Flight Strip (`560 × 58`)

Use **STRIP** when you want a compact HUD bar during launch or orbital maneuvers while keeping the viewport clear:

```text
┌────────────────────────────────────────────────────────────────────────────┐
│ [EXPAND] upper          RUNNING  upper_m6.wasm   [████████░░] 82%      [X] │
│ MECO T-00:14 | Apoapsis 82.4 km                   [RELOAD] [HALT]  [ABORT]  │
└────────────────────────────────────────────────────────────────────────────┘
  560 px wide × 58 px tall
```

- **Top row:** `EXPAND` button, CPU display name (`cpuTag` or part title `#flightID`), color-coded `VmState` badge, loaded `.wasm` filename, live **CPU cycle bar** + percentage, and `X` close button.
- **Bottom row:** Current `host_set_status` line (or `ERR: <last error>` when `FAULTED`/`BROWNOUT`), plus one-click `RELOAD`, `HALT`/`RESUME`, and `ABORT` buttons.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/terminal-collapsed-strip.png`]**
>
> **Scene:** In-flight orbital ascent or coasting above Kerbin.
> **Camera:** Exterior rocket view with the Collapsed Flight Strip positioned cleanly near the top or bottom edge.
> **UI State:** Flight Strip visible (`560×58`), showing a `RUNNING` core with a status line, green/amber CPU cycle bar, and `RELOAD` / `HALT` / `ABORT` buttons.
> **Must Show:** The full two-row `560×58` strip without clipping, with the CPU cycle percentage and peak tick visible.

</div>

### Expanded Terminal (`760 × 440`)

Click **EXPAND** (or open the terminal while uncollapsed) to access the full command prompt, status telemetry bar, Archive selector, and 512-line scrollable log:

```text
┌──────────────────────────────── kFSW Terminal ──────────────────────────────┐
│ [STRIP] [<]       upper [Running]       [>] [RELOAD][HALT][ABORT][HOT][ARC][CLR][X] │
├─────────────────────────────────────────────────────────────────────────────┤
│ PRG: upper_m6.wasm | AUTH: ACTIVE | CPU: 412000/2000000 (20.6%) | Ascent [END] │
├─────────────────────────────────────────────────────────────────────────────┤
│ (Optional ARC bar) Archive: [C:\KSP_Dev\GameData\kFSW\FlightSoftware] [SET][DEF][x] │
├─────────────────────────────────────────────────────────────────────────────┤
│ [0.0] [INF] Loaded upper_m6.wasm [9f4a21c8e012].                          ▲ │
│ [12.4] [HST] > STATUS                                                     █ │
│ [12.4] [HST] CPU: upper | State: Running | Auth: ACTIVE                   ░ │
│ [12.4] [INF] Pitchover complete, holding prograde.                        ▼ │
├─────────────────────────────────────────────────────────────────────────────┤
│ > _                                                                   [RUN] │
└─────────────────────────────────────────────────────────────────────────────┘
  760 px wide × 440 px tall
```

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/terminal-expanded.png`]**
>
> **Scene:** In-flight on the launchpad or mid-ascent in Kerbin atmosphere.
> **Camera:** Exterior rocket view with the Expanded Terminal (`760×440`) open in the lower-center foreground.
> **UI State:** Terminal expanded, showing header toolbar, status sub-bar (`PRG`, `AUTH`, `CPU`), color-coded log lines (`[HST]`, `[INF]`), and command prompt input.
> **Must Show:** All toolbar buttons (`STRIP`, `<`, `>`, `RELOAD`, `HALT`, `ABORT`, `HOT`, `ARC`, `CLR`, `X`), `[END]` slot, and readable monospace logs.

</div>

---

## Button-by-Button Legend

| Control | Where | Action |
| :--- | :--- | :--- |
| **`EXPAND` / `STRIP`** | Header / Strip | Toggles between the compact `560×58` Flight Strip and the `760×440` Expanded Terminal. |
| **`<` / `>`** | Header | Cycles `SelectedCore` across all loaded kFSW CPUs (useful on multi-CPU rockets or docked craft). |
| **`RELOAD`** | Header & Strip | Re-reads the active `.wasm` from disk with `--keep-state` (preserves guest state via `kfsw_save_state` → `kfsw_load_state`). |
| **`HALT` / `RESUME`** | Header & Strip | `HALT` pauses VM execution (`PAUSED`) and zeroes flight controls; when paused, the button turns green as `RESUME` to continue execution. |
| **`ABORT`** | Header & Strip | Sends an emergency abort (`"Operator abort"` in Terminal, `"Flight strip abort"` in Strip) to `kfsw_on_abort` (`500,000` emergency cycles), falling back to stock KSP Abort if unhandled. |
| **`HOT`** | Header | Toggles automatic hot-reload file watching (cyan highlight when active). Polls every `0.2 s` with a `0.2 s` debounce. |
| **`ARC`** | Header | Toggles the inline Archive directory bar (`SET` applies path, `DEF` resets to `GameData/kFSW/FlightSoftware`, `x` hides bar). |
| **`CLR`** | Header | Clears the selected core's terminal log ring buffer and jumps to bottom. |
| **`END`** | Status Sub-Bar | Re-enables auto-scrolling and jumps to the newest log line (active whenever you scroll up to inspect older logs). |
| **`X`** | Header & Strip | Closes the terminal window and releases all input locks. |
| **`RUN`** | Input Bar | Submits the current command line (equivalent to pressing `Enter`). |

---

## CPU Cycle Bar & Authority Readout

### CPU Cycle Meter (`cyclesPerTick`)

Both the Flight Strip and the Terminal status sub-bar track per-tick cycle consumption against the core's configured `cyclesPerTick` limit (`100,000` default/max on Tier 1, `500,000` on Tier 2, `2,000,000` on Tier 3):

- **Green bar (`< 60%`):** Comfortable headroom (`last / limit < 0.60`).
- **Amber bar (`60%–85%`):** Elevated cycle usage (`0.60` to `< 0.85`).
- **Red bar (`>= 85%`):** Near the per-tick cycle ceiling; an infinite loop or spike past `100%` will trap with `OutOfFuel` (`CPU CYCLES` alert).
- **White vertical peak tick:** Marks the highest single-tick cycle ratio (`peak / limit`) observed since load or reboot.

### `AUTH: ACTIVE` vs `AUTH: PASSIVE`

The status sub-bar displays `AUTH: ACTIVE` when the selected CPU currently owns vessel flight control (`OnFlyByWire`), or `AUTH: PASSIVE` when another enabled core on the same vessel holds priority (see [Multi-CPU Vessel Setups](./parts.md#multi-cpu-vessel-setups)).

---

## Input & Scroll Locks (`InputLockManager`)

Terminal interaction uses two separate `InputLockManager` guards so typing and reading logs never interfere with your vessel:

- **Hover Scroll Lock (`CAMERACONTROLS`):** Whenever the mouse cursor hovers over the visible terminal or flight strip, camera zoom is locked so mouse-wheel scrolling only scrolls the terminal log.
- **Keyboard Input Lock:** Whenever the Expanded Terminal is open and either the command prompt or Archive path field is focused, kFSW locks `ALL_SHIP_CONTROLS`, `STAGING`, `ACTIONS_ALL`, `TIMEWARP`, `VESSEL_SWITCHING`, `MAP_TOGGLE`, `CAMERACONTROLS`, `QUICKSAVE`, and `QUICKLOAD`. Typing `Space`, `X`, `Z`, `WASD`, `F5`, or `F9` stays inside the text box.
- **Automatic Lock Cleanup:** Clicking outside the terminal, pressing `Esc`, collapsing to the Flight Strip, pressing `F2` (`onHideUI`), closing the window, or changing scenes immediately clears the locks.
- **Focus Stability:** Log lines are rendered in a single layout block (`GUIStyle.Draw`) allocating zero Unity control IDs, so fast-streaming telemetry logs never steal keyboard focus mid-command.

---

## VM Lifecycle States & Fault Alerts

### `VmState` Values

| State | Badge Color | Power Draw | Meaning |
| :--- | :--- | :--- | :--- |
| **`IDLE`** | Cool Gray | `0 EC/s` | No program loaded (or after `REBOOT` with no `bootFile`). |
| **`RUNNING`** | Green | `ecPerSecond` (`0.05 EC/s`) | Executing `tick()` at 50 Hz in `FixedUpdate`. |
| **`PAUSED`** | Amber | `ecPerSecond` (`0.05 EC/s`) | Halted via `HALT` or disabled mid-flight; VM state is intact and ready for `RESUME`. |
| **`BROWNOUT`** | Orange | Probing | Vessel ElectricCharge exhausted (`<= 1e-6`); controls released until EC recovers. |
| **`FAULTED`** | Red | `0 EC/s` | VM stopped due to a trap, cycle exhaustion, load error, or runtime exception. Recover with `RELOAD` or `REBOOT`. |

### Fault Alerts (`FaultKind`)

When any core enters `FAULTED` or `BROWNOUT`:

1. **Red Toolbar `!` Icon:** The kFSW app-launcher button switches to a red `!` alert badge until all faulted/browned-out cores recover or are cleared.
2. **Red Screen Banner:** KSP posts a red `UPPER_CENTER` screen message for `8 s`:
   `[kFSW <KIND>] <DisplayName>: <message>`
   Fault classifications include `Trap`, `CPU CYCLES` (internal `OutOfFuel` when a guest exceeds its per-tick cycle limit), `Brownout`, `LoadError`, and `RuntimeError`.
3. **Terminal Log & Status Bar:** Both the terminal log (`[ERR]`) and the strip/sub-bar (`ERR: ...`) display the diagnostic message.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/fault-alert-banner.png`]**
>
> **Scene:** In-flight vessel with a faulted or out-of-cycles kFSW core.
> **Camera:** Exterior view showing both the top-center KSP HUD and the right/top app-launcher toolbar.
> **UI State:** Red `[kFSW CPU CYCLES]` or `[kFSW Trap]` screen message visible at upper-center, app-launcher button displaying the red `!` fault icon, and terminal/strip showing the red `FAULTED` badge.
> **Must Show:** Red screen banner, red `!` toolbar icon, and `FAULTED` status readout simultaneously.

</div>

### EC Brownout & Recovery Thresholds

- `IDLE` and `FAULTED` cores consume **0 EC/s**.
- `RUNNING` and `PAUSED` cores request `ecPerSecond * fixedDeltaTime` EC per physics tick (`0.05 EC/s` by default).
- **Brownout Trigger:** If `part.RequestResource` receives less than half the tick's demand *and* connected vessel ElectricCharge drops to `<= 1e-6`, the core saves its pre-brownout state (`Running` or `Paused`), enters `BROWNOUT`, releases flight controls, and raises a `Brownout` fault alert.
- **Automatic Recovery:** While in `BROWNOUT`, as soon as connected vessel EC rises above `max(ecPerSecond * 2.0, 0.1)` (i.e., `> 0.1 EC` at the default `0.05 EC/s`), the core clears the fault alert and automatically restores its pre-brownout state (`RUNNING` or `PAUSED`).

---

## Command History, Tab-Completion & Hot-Reload

### Command History (`Up` / `Down`)

- Stores the last **64** non-empty commands (`CommandHistory(64)`), automatically skipping consecutive duplicate entries.
- Press **`Up Arrow`** / **`Down Arrow`** to walk backward and forward through previous commands.
- **Draft Preservation:** If you start typing a new command and press `Up` to inspect an earlier command, pressing `Down` past the newest history item restores your unfinished draft verbatim.

### `Tab`-Completion Rules

Press **`Tab`** in the command input bar for context-aware completion:

| Context | What `Tab` Completes |
| :--- | :--- |
| **First token** | All 18 Layer 1 commands plus any Layer 2 commands declared in the loaded guest's `kfsw_get_command_manifest`. |
| **`LOAD <prefix>`** | `.wasm` filenames found in the active Archive directory (automatically wrapping names with spaces in `"..."`). |
| **`RELOAD <prefix>`** | `--keep-state` and `--clean`. |
| **`LS <prefix>`** | `flash` and `archive`. |
| **`CAT <path> -...`** | `--archive` when the active token begins with `-`. |
| **`HELP <prefix>`** | All Layer 1 and guest Layer 2 command names. |
| **Multi-word guest input** | Full multi-word guest command signatures from the guest manifest (e.g., `test ` → `test pitch`, `test yaw`). |

If multiple candidates match, `Tab` expands to the longest common prefix and prints `Matches: ...` in the terminal log.

### Hot-Reload (`HOT`)

When **`HOT`** is enabled in the terminal header and a program is loaded (`State != Idle`):

- `KFSWExecutive` polls the active `.wasm` file's UTC write timestamp every **`0.2 s`**.
- After detecting a change, it waits a **`0.2 s` debounce** window, verifies the file can be opened cleanly and starts with a valid WASM `\0asm` header (`>= 8` bytes), and then automatically queues `RELOAD --keep-state`.
- If `CommNet Required for Archive` is active during a CommNet blackout, `HOT` logs `[ERR_NO_COMMNET]` once and automatically triggers the reload as soon as a KSC home link returns.
- Point your Archive (`ARCHIVE <path>`) directly at Cargo's `target/wasm32-unknown-unknown/release` directory for instant `cargo build` → live in-flight reload!
