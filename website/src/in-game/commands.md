# Terminal Command Reference

The kFSW terminal processes commands in two layers:

1. **Layer 1 (Host Executive & Inspection):** 18 built-in commands handled directly by `KFSWExecutive` / `CommandProcessor`.
2. **Layer 2 (Guest Program Commands):** Custom commands exported by the loaded `.wasm` via `kfsw_on_command` and advertised in `kfsw_get_command_manifest`.

> **Important Precedence & Alias Rules:**
> - **Layer 1 always takes precedence** over Layer 2. If a guest `.wasm` defines a command with the same name as any of the 18 built-in commands, the Layer 1 command wins.
> - **`CLEAR` has NO `CLS` alias.** Type `CLEAR` (or click **`CLR`**) to clear the log.
> - Use **`CYCLES [limit]`** to inspect or adjust the CPU cycle budget.

---

## Quick Reference Table

| Command | Syntax | Summary |
| :--- | :--- | :--- |
| [`STATUS`](#status) | `STATUS` | Show CPU name, `VmState`, `AUTH`, program SHA-256, cycle stats, and last fault. |
| [`LOAD`](#load) | `LOAD <path>` | Load and start a `.wasm` program from Archive or an absolute disk path. |
| [`RELOAD`](#reload) | `RELOAD [--keep-state\|--clean]` | Reload the active `.wasm` (defaults to `--keep-state`). |
| [`HALT`](#halt) | `HALT` | Pause execution (`PAUSED`) and release flight controls. |
| [`RESUME`](#resume) | `RESUME` | Resume a `PAUSED` program back to `RUNNING`. |
| [`REBOOT`](#reboot) | `REBOOT` | Unload VM, reset counters/cached state, and re-run `bootFile` if configured. |
| [`ABORT`](#abort) | `ABORT [reason]` | Invoke guest `kfsw_on_abort` (`500,000` cycles) or fall back to stock Abort. |
| [`CYCLES`](#cycles) | `CYCLES [limit]` | Show current/peak/limit cycles or set a positive per-tick cycle limit. |
| [`PARTS`](#parts) | `PARTS [filter]` | List all parts on the vessel (with optional case-insensitive substring filter). |
| [`INSPECT`](#inspect) | `INSPECT <part_idx>` | Dump `PartModule`s, `Fields`, `Events`, and `Actions` for a part index. |
| [`TLM`](#tlm) | `TLM` | Print a formatted snapshot of the latest `TelemetryFrame`. |
| [`LS`](#ls) | `LS [flash\|archive]` | List files and byte sizes on virtual Flash (default) or Archive. |
| [`CAT`](#cat) | `CAT <path> [--archive]` | Print a UTF-8 text file from Flash (default) or Archive (`8,192` B max). |
| [`RM`](#rm) | `RM <path>` | Delete a file from virtual Flash (**Flash-only**). |
| [`ARCHIVE`](#archive) | `ARCHIVE [path\|default]` | Show or update the active Archive folder for `.wasm` programs. |
| [`TAG`](#tag) | `TAG [name]` | Show or set this CPU's IPC tag (`TAG ""` clears the tag). |
| [`CLEAR`](#clear) | `CLEAR` | Clear the terminal log output (no `CLS` alias). |
| [`HELP`](#help) | `HELP [command]` | List Layer 1 & Layer 2 commands, or show usage for one command. |

---

## Executive & Lifecycle Commands

### `STATUS`
`STATUS` *(takes no arguments)*

Prints a multi-line diagnostic summary for the selected core:
- CPU display name, hardware tier (`Tier 1`–`3`), current `VmState`, and control authority (`ACTIVE` or `PASSIVE`).
- Effective hardware capabilities (`Caps:`, appending `[ALL UNLOCKED]` when `Capability Gating` unlocks all).
- Full loaded program path and 12-character SHA-256 prefix.
- Flash usage vs. tier quota and live CommNet link state (`HOME LINK`, `BLACKOUT`, or `Disabled`).
- Last tick cycles, peak cycles since load/reboot, and configured `cycles/tick` limit.
- `LastFaultKind` (`CycleLimitExceeded` when `OutOfFuel`) and `LastError`.

### `LOAD`
`LOAD <path>`

Loads and starts a `.wasm` module (max `16 MiB`, validated for the `\0asm` magic header) from scratch (`kfsw_init`, `500,000` emergency cycles).
- **Relative paths** resolve inside the active Archive directory; `.wasm` extension is optional if unambiguous (e.g., `LOAD gravity_turn_m4` or `LOAD gravity_turn_m4.wasm`). Quote paths containing spaces (`LOAD "my flight.wasm"`).
- **Absolute paths** can load directly from anywhere on disk.
- **CommNet & Capability Checks:** When `CommNet Required for Archive` and KSP CommNet are enabled, relative Archive loads require a KSC home link (`ERR_NO_COMMNET`). Modules whose `"env"` imports exceed the core's effective hardware capabilities are rejected before instantiation with a tier diagnostic.
- **Failure Safety:** If a healthy VM is already running and the new `LOAD` fails (missing file, bad WASM, missing capability, or `kfsw_init` trap), kFSW logs an error and **keeps the existing program running** rather than faulting. If no healthy VM exists, the core transitions to `FAULTED` (`LoadError`).

### `RELOAD`
`RELOAD [--keep-state|--clean]`

Reloads the currently loaded `programPath` (or `bootFile` if nothing is loaded yet):
- `--keep-state` *(default)*: Calls `kfsw_save_state` on the live VM (when not `IDLE` or `FAULTED`), compiles the updated `.wasm`, and calls `kfsw_load_state` on the new instance before resuming. Falls back to `kfsw_init` if the module does not export `kfsw_save_state` or restoration fails.
- `--clean`: Skips state transfer and starts fresh from `kfsw_init`.
- **Recovering from `FAULTED`:** `RELOAD` clears `FAULTED` and restarts cleanly from `kfsw_init` (never calling `kfsw_save_state` on a faulted VM).

### `HALT`
`HALT` *(takes no arguments)*

Immediately releases all held flight controls (`OnFlyByWire`) and moves `RUNNING` or `BROWNOUT` to `PAUSED` (or `IDLE` if no module is loaded). Preserves VM memory and guest state in place.

### `RESUME`
`RESUME` *(takes no arguments)*

Resumes a `PAUSED` program back to `RUNNING`. Refuses to resume if the core is disabled, `FAULTED` (use `RELOAD` or `REBOOT`), or in `BROWNOUT` (waiting for ElectricCharge recovery).

### `REBOOT`
`REBOOT` *(takes no arguments)*

Hard-resets the core: releases controls, disposes the current WASM instance and module, clears handles/visuals/cached save state/cycle counters/status line, sets state to `IDLE`, and—if `coreEnabled` and `bootFile` is configured—loads `bootFile` cleanly.

### `ABORT`
`ABORT [reason]`

Triggers the two-stage fail-safe abort sequence:
1. If the core is unpaused and `RUNNING`, kFSW invokes `kfsw_on_abort` with the optional UTF-8 `reason` string (up to `4,096` bytes) and an emergency budget of **`500,000` cycles**.
2. If the guest returns `1` (`AbortHandled`), the guest handles the abort cleanly and stock Abort is **not** fired.
3. If the guest returns `0` (`AbortUnhandled`), does not export `kfsw_on_abort`, traps/faults, or the CPU is `PAUSED`/`IDLE`/`FAULTED`/`BROWNOUT` (or the game is paused), kFSW releases flight controls, triggers **stock KSP Abort**, and notifies sibling kFSW cores on the vessel (which release controls and pause).

### `CYCLES`
`CYCLES [limit]`

- With no argument: prints `Cycles: last=<N> (<pct>%), peak=<P>, limit=<L>, max=<M>`.
- With a positive integer `limit` (e.g., `CYCLES 250000`): updates the per-tick cycle limit (`cyclesPerTick`) immediately and persists it to the part module. Zero, non-numeric values, and values exceeding the hardware tier's ceiling (`100,000` on Tier 1, `500,000` on Tier 2, `2,000,000` on Tier 3) are rejected.

---

## Vessel & Telemetry Inspection Commands

### `PARTS`
`PARTS [filter]`

Lists every part on the active core's vessel with its array index, internal part name, localized title, `inverseStage`, `flightID`, and `cpuTag` (if it hosts a `ModuleKFSWCore`):

```text
> PARTS engine
[3] liquidEngine2 (LV-T45 "Swivel" Liquid Fuel Engine) | stage 2 | flightID 184290112
[7] liquidEngine3_v2 (LV-909 "Terrier" Liquid Fuel Engine) | stage 1 | flightID 184290455
```

Pass an optional case-insensitive substring `filter` to match against either `part.name` or the part title.

### `INSPECT`
`INSPECT <part_idx>`

Dumps every `PartModule` attached to vessel part `[<part_idx>]`, listing:
- `F:` **Fields** (`field.name (guiName) = value`)
- `E:` **Events** (`evt.name (guiName) [active|inactive]`)
- `A:` **Actions** (`act.name (guiName)`)

Use `PARTS` to find the index, then `INSPECT <idx>` to discover exact field/event/action names for `PartModule` automation in `kRust`.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/commands-parts-inspect.png`]**
>
> **Scene:** In-flight vessel on launchpad or orbit.
> **Camera:** Exterior view with Expanded Terminal open.
> **UI State:** Output of `PARTS` followed by `INSPECT <idx>` visible in the cyan `[HST]` log stream.
> **Must Show:** Part indices, `flightID` values, `Module:` headers, and `F:` / `E:` / `A:` reflection lines.

</div>

### `TLM`
`TLM` *(takes no arguments)*

Prints a six-line snapshot of the core's latest sampled `TelemetryFrame`:
- `ALT ASL`, `RADAR` altitude, `LAT`, `LON` (degrees)
- `POS` magnitude (m), orbital `VEL` (m/s), surface `SRF` speed (m/s)
- `Ap`, `Pe`, `Ecc`, `Inc` (deg), `T-Ap`, `T-Pe`
- `ATT` ECI quaternion `(x, y, z, w)` and body angular velocity `W` (`rad/s`)
- `MASS` (kg), `THRUST` (`current/max N`), dynamic pressure `q` (Pa), static pressure `P` (Pa)
- `EC` (`current/max`), `STAGE`, `SIT` (`Prelaunch`, `Flying`, `Orbiting`, etc.)

---

## Storage, Archive & Multi-CPU Commands

### `LS`
`LS [flash|archive]`

- `LS` or `LS flash` *(default)*: Lists files and byte sizes on this CPU's isolated virtual Flash volume alongside total used bytes and tier quota (e.g., `Flash: 2 file(s), 418 B / 512 KiB`, or `2048 KiB` / `8192 KiB` on Tier 2/3). Always accessible even during CommNet blackout.
- `LS archive`: Lists all visible files (both `.wasm` and data files) and byte sizes recursively inside the configured Archive directory (excluding hidden/system/temp files). Blocked with `ERR_NO_COMMNET` during CommNet blackout when `CommNet Required for Archive` is enabled.

### `CAT`
`CAT <path> [--archive]`

Prints a UTF-8 text file to the terminal log:
- Defaults to virtual **Flash** (always accessible offline); pass `--archive` to read from the host **Archive** directory instead (subject to `CommNet Required for Archive`).
- **Safety Caps:** Payloads larger than **`8,192` bytes (`8 KiB`)** are truncated with `... [truncated, <total> B total]`. Control characters are stripped and `<`/`>` are escaped so they never render as Unity rich text.
- **Binary & `.wasm` Skip:** Any `.wasm` file or payload containing NUL bytes (`0x00`) or >10% control bytes is skipped with:
  `Binary file (<N> B) — use LOAD for .wasm or inspect externally.`

### `RM`
`RM <path>`

Deletes a file from this CPU's **virtual Flash** volume.
- **Flash-only:** Host Archive files **cannot** be deleted from the terminal (`RM foo --archive` is explicitly rejected with an error).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/commands-tlm-ls-cat.png`]**
>
> **Scene:** In-flight vessel with a `kRust` program that has written a log/config file to virtual Flash.
> **Camera:** Exterior view with Expanded Terminal open.
> **UI State:** Output of `TLM`, `LS`, and `CAT <file>` visible in the terminal log.
> **Must Show:** Formatted telemetry lines, Flash quota summary (`B / 512 KiB`), and UTF-8 text file output.

</div>

### `ARCHIVE`
`ARCHIVE [path|default]`

- `ARCHIVE`: Prints the active Archive path and lists top-level `.wasm` programs available for `LOAD`.
- `ARCHIVE <path>`: Switches the Archive directory (supports full paths, paths relative to KSP's install folder, quoted paths, and environment variables), validates that the directory exists, and saves it to `GameData/kFSW/PluginData/settings.cfg`.
- `ARCHIVE default` *(or `ARCHIVE reset`)*: Resets the Archive directory back to `<KSP>/GameData/kFSW/FlightSoftware`.

### `TAG`
`TAG [name]`

- `TAG`: Prints this CPU's current IPC tag (or `(untagged)`).
- `TAG <name>`: Sets `cpuTag` (max `64` UTF-8 bytes; control characters, `{`, `}`, `=`, and `//` are sanitized out) and immediately updates `IpcRouter` and the terminal header display name.
- `TAG ""`: Clears the CPU's IPC tag back to untagged.

---

## Utility Commands

### `CLEAR`
`CLEAR` *(takes no arguments — **no `CLS` alias**)*

Clears the selected core's terminal log ring buffer and resets scroll position to the bottom.

### `HELP`
`HELP [command]`

- `HELP`: Lists all 18 Layer 1 Host Commands, followed by any Layer 2 Guest Commands advertised by the currently loaded program's manifest.
- `HELP <command>`: Displays syntax and summary for a specific Layer 1 or Layer 2 command (case-insensitive).
