# Save/Load Persistence & Flight Lifecycle

kFSW preserves both your running guest flight software state and per-CPU virtual Flash files across KSP quicksaves (`F5`), quickloads (`F9`), scene switches, and reloads.

---

## Live Edit → Quickload Workflow (`F5` → Recompile → `F9`)

One of kFSW's signature workflows is iterating on flight software mid-mission without losing flight progress:

1. Press **`F5`** in flight to quicksave (e.g., mid-ascent or in parking orbit).
2. Edit your Rust flight software and recompile the `.wasm` binary (e.g., adding a new `#[serde(default)]` configuration or telemetry field—see [State Machine & Schema Evolution](../krust/state-machine.md)).
3. Press **`F9`** in KSP to quickload.
4. kFSW restores the saved state snapshot into the loaded `.wasm`; if your new `.wasm` wasn't already loaded from that path or you want to pick up a fresh build after quickloading, click **`RELOAD`** (or run `RELOAD --keep-state` / enable **`HOT`**).

---

## What `OnSave` / `OnLoad` Persist per `VmState`

During KSP persistence (`OnSave`), `StatePersistence.GetSaveAction` chooses a strict policy based on scene and `VmState`:

| Condition / `VmState` | Save Policy | Persisted Data |
| :--- | :--- | :--- |
| **VAB / SPH Editor** or **`IDLE`** | `MetadataOnly` | Part metadata (`bootFile`, `cpuTag`, `coreEnabled`, `programPath`, `programSha256`, `ecPerSecond`, cycle limit, `autoReloadOnRevert`, `hotReloadEnabled`) and `FLASH_FILE` nodes. Any prior VM state keys (`vmState`, `stateBase64`, `stateSchemaVersion`, `preBrownoutState`, `lastError`, `faultKind`) are removed. |
| **`RUNNING`**, **`PAUSED`**, or **`BROWNOUT`** | `SaveLiveVm` | Calls `kfsw_save_state` (`500,000` emergency cycles) up to **`262,144` bytes** (`ScratchSize`), encodes it as single-line Base64 (`stateBase64`, max `349,528` chars) with `stateSchemaVersion`, and stores `vmState`. In `BROWNOUT`, also stores `preBrownoutState` (`RUNNING` or `PAUSED`). |
| **`FAULTED`** | `UseCachedOnly` | **Never calls `kfsw_save_state` on a poisoned/faulted VM.** Persists `vmState = FAULTED`, `faultKind`, sanitized `lastError` (max 512 chars), and the **last known good** cached `stateBase64` + `stateSchemaVersion`. |

### Additional Save Rules

- **Virtual Flash (`FLASH_FILE` nodes):** Every file in a core's isolated Flash volume (`512 KiB` / `2 MiB` / `8 MiB` by hardware tier) is serialized as a `FLASH_FILE` child `ConfigNode` (`path` + Base64 `data`), with **up to `512` files restored per core on load** (`MaxFlashFileNodes = 512`, logging a warning and ignoring excess).
- **If `kfsw_save_state` fails during `OnSave`:** (for example, if the guest payload exceeds `262,144` bytes) kFSW logs an error, posts a red HUD warning (`kFSW save failed ... — snapshot may be stale`), and keeps the last cached snapshot rather than crashing KSP's save serializer.
- **Restoring on `OnLoad` → `OnStart`:**
  - If the saved `vmState` was `FAULTED`, the core restores directly into `FAULTED` and re-raises the fault alert; recover with `RELOAD` or `REBOOT`.
  - Otherwise, kFSW compiles the saved `programPath` (falling back to matching the bare filename in your active Archive directory if you moved your save across machines), decodes `stateBase64`, and calls `kfsw_load_state` (`500,000` emergency cycles).
  - If `stateBase64` is absent or `kfsw_load_state` fails, kFSW logs a warning/info message and falls back cleanly to `kfsw_init`.

---

## `autoReloadOnRevert` & Launchpad Boot

When a core starts in Flight with **no** saved VM snapshot (`State == IDLE`, such as launching from the VAB or choosing *Revert to Launch*):

1. If `programPath` is already populated, `autoReloadOnRevert` is `true` (default in both part `.cfg`s), and the file still resolves in Archive, kFSW automatically reloads `programPath` from `kfsw_init`.
2. Otherwise, if `bootFile` (selected in the VAB/SPH PAW) is set, kFSW loads `bootFile` from Archive.
3. If neither is set, the core remains `IDLE` at `0 EC/s` until you issue `LOAD <path>`.

---

## Execution & Command Behavior Matrix

KSP's physics loop (`FixedUpdate`) stops or returns early during pause and on-rails timewarp, while `Update()` continues running. `ModuleKFSWCore` handles each state explicitly:

| Core / Game Condition | `tick()` (50 Hz) | Layer 1 Commands (`STATUS`, `HALT`, `RELOAD`, …) | Layer 2 Guest Commands (`kfsw_on_command`) | `ABORT` | Power Draw & Controls |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Running** (`VmState.Running`, unpaused, unpacked) | **Runs** at 50 Hz in `FixedUpdate` | **Executes** immediately | **Executes** in `FixedUpdate` before `tick()` | Calls guest `kfsw_on_abort` (`500k` cycles); falls back to stock Abort if unhandled | Draws `ecPerSecond` (`0.05 EC/s`); applies controls if `AUTH: ACTIVE` |
| **HALTed** (`VmState.Paused`, unpaused) | **Paused** (idle telemetry sampled every 24 ticks) | **Executes** (`RESUME` returns to `RUNNING`) | **Rejected** (`Program is halted (PAUSED)`) | Skips guest handler; triggers **stock Abort** | Draws `ecPerSecond`; flight controls released |
| **Game PAUSED** (`Time.timeScale == 0` / `FlightDriver.Pause`) | **Paused** (Unity physics stopped) | **Executes** in `Update()` | **Blocked / deferred** in queue until game unpauses | Skips guest handler; triggers **stock Abort** | `0 EC` consumed while paused; controls frozen |
| **On-Rails Timewarp** (`vessel.packed == true`, unpaused) | **Paused** (cooked steering reset on entry & exit) | **Executes** in `Update()` | **Executes** in `Update()` (responsive during warp!) | Calls guest `kfsw_on_abort` if `RUNNING`; falls back to stock Abort | Cooked steering reset on entry/exit (KSP holds controls inactive while packed) |
| **Faulted** (`VmState.Faulted`) | **Stopped** | **Executes** (`RELOAD`/`REBOOT` recover; `RESUME` blocked) | **Ignored** (`CPU is Faulted`) | Skips guest handler; triggers **stock Abort** | Draws **`0 EC/s`**; flight controls released |
| **Brownout** (`VmState.Brownout`) | **Stopped** | **Executes** (`RESUME` blocked until power returns) | **Rejected** (`CPU in BROWNOUT`) | Skips guest handler; triggers **stock Abort** | Probes EC each physics tick; auto-recovers above `max(ecPerSecond * 2, 0.1)` EC |
