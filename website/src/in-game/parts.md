# Flight Computer Parts & Multi-CPU Setups

kFSW provides dedicated, standalone WebAssembly flight computer parts. Unlike mods that patch avionics modules onto stock probe cores or crewed capsules, **kFSW never patches stock pods or probes**—you explicitly add a kFSW flight computer part to your vessel wherever you want programmable flight software.

---

## Hardware Parts

kFSW ships four standalone `ModuleKFSWCore` flight computer parts across three Career hardware tiers. Every core draws **0 EC/s while `IDLE` or `FAULTED`**.

| Property | `kFSW-125 Inline Flight Computer` | `kFSW-R Radial Flight Computer` | `kFSW-250 Guidance Computer` | `kFSW-900 Deep-Space Avionics Core` |
| :--- | :--- | :--- | :--- | :--- |
| **Part Name (`.cfg`)** | `kfsw_core_125` | `kfsw_core_radial` | `kfsw_core_t2_125` | `kfsw_core_t3_250` |
| **Hardware Tier** | **Tier 1** | **Tier 1** | **Tier 2** | **Tier 3** |
| **Tech Required** | `flightControl` | `flightControl` | `precisionEngineering` | `largeUnmanned` |
| **Entry Cost / Cost** | `4,200` / `1,200` | `2,800` / `800` | `9,600` / `2,800` | `22,000` / `6,400` |
| **Mass** | `0.08 t` | `0.02 t` | `0.06 t` | `0.08 t` |
| **Bulkhead Profile** | `size1` (1.25 m inline) | `srf` (surface-attached radial) | `size1` (1.25 m inline) | `size2` (2.5 m inline) |
| **Attach Rules** | `1,0,1,1,0` (stack + surface) | `0,1,0,0,1` (radial `node_attach`) | `1,0,1,1,0` (stack + surface) | `1,0,1,1,0` (stack + surface) |
| **Crash Tol. / Max Temp** | `9 m/s` / `2000 K` | `8 m/s` / `1200 K` | `9 m/s` / `2000 K` | `9 m/s` / `2000 K` |
| **Cargo Packed Volume** | `400 L` | `10 L` | `650 L` | Not packable (`-1`) |
| **Onboard ElectricCharge** | `50 EC` | `None` (draws from vessel EC) | `100 EC` | `250 EC` |
| **Active Power (`ecPerSecond`)** | `0.05 EC/s` (`0` when `IDLE`/`FAULTED`) | `0.05 EC/s` (`0` when `IDLE`/`FAULTED`) | `0.04 EC/s` (`0` when `IDLE`/`FAULTED`) | `0.02 EC/s` (`0` when `IDLE`/`FAULTED`) |
| **Default & Max `cyclesPerTick`** | `100,000` cycles/tick | `100,000` cycles/tick | `500,000` cycles/tick | `2,000,000` cycles/tick |
| **Virtual Flash Quota** | `512 KiB` (`524,288` B) | `512 KiB` (`524,288` B) | `2 MiB` (`2,097,152` B) | `8 MiB` (`8,388,608` B) |
| **Capabilities** | `RAW_CONTROL`, `COOKED_STEERING` | `RAW_CONTROL`, `COOKED_STEERING` | Adds `ORBIT_SOLVER`, `MANEUVER_NODES`, `TIMEWARP`, `PART_REFLECTION` | Adds `IPC_RADIO`, `TMR_VOTING` (M9) |

> **Note on `.cfg` fields:** All four parts live in `GameData/kFSW/Parts/` (Manufacturer: `kFSW Avionics`, Category: `Control`). Their default per-tick cycle budgets (`100000` / `500000` / `2000000`, stored internally under the legacy hidden KSPField key `fuelBudgetStr`) also act as each tier's `CYCLES` ceiling, while `coreEnabled` and `autoReloadOnRevert` default to `true`.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/vab-kfsw-parts.png`]**
>
> **Scene:** Vehicle Assembly Building (VAB), Control parts category open in the left parts list.
> **Camera:** Clean three-quarter view of a rocket with the tiered kFSW flight computers (`kFSW-125`, `kFSW-R`, `kFSW-250`, and `kFSW-900`) mounted for comparison.
> **UI State:** Parts palette filtered or scrolled to Control showing the kFSW part thumbnails and tooltip/stats for one part.
> **Must Show:** Clear visual distinction across the 1.25 m Tier 1 (`kfsw_core_125`), compact radial Tier 1 (`kfsw_core_radial`), 1.25 m Tier 2 (`kfsw_core_t2_125`), and 2.5 m Tier 3 (`kfsw_core_t3_250`) parts.

</div>

---

## Career Hardware Tiers & Difficulty Settings

kFSW integrates into Career and Science progression through hardware capabilities, facility checks, and configurable options under KSP's **`kFSW Flight Software`** Difficulty Settings section:

### Capability Gating & `CYCLES` Ceilings

- **Tier 1 (`512 KiB` Flash, `100,000` cycles/tick max):** `RAW_CONTROL`, **`COOKED_STEERING`**, telemetry, staging, terminal/telecommands, local `Flash`, and same-vessel wired IPC (`COOKED_STEERING` is unlocked right at Tier 1).
- **Tier 2 (`2 MiB` Flash, `500,000` cycles/tick max):** Adds `ORBIT_SOLVER` (`ctx.orbit()`), `MANEUVER_NODES` (`ctx.nodes()`), `TIMEWARP` (`ctx.warp()`), and `PART_REFLECTION` (`ctx.parts()` `PartModule` field/event/action calls).
- **Tier 3 (`8 MiB` Flash, `2,000,000` cycles/tick max):** Adds `IPC_RADIO` (cross-vessel radio IPC) and `TMR_VOTING` (M9).
- **`CUSTOM_GUI` (M8):** Never tech-gated on any hardware tier.
- **Load-Time & Runtime Enforcement:** On `LOAD`, kFSW inspects the module's `"env"` imports and rejects binaries requiring higher-tier capabilities with a clear tier error; any gated runtime call or disallowed control mode returns `ERR_CAPABILITY_UNSUPPORTED (-10)`. The `CYCLES` command also enforces the active tier's `cyclesPerTick` ceiling.
- **Career Facility Guards:** Even on Tier 2/3 hardware, Career mode requires **Tracking Station Level 2** (`PatchedConics`) for vessel conic-patch queries and both **Tracking Station Level 2 and Mission Control Level 2** (`UnlockedFlightPlanning`) for maneuver-node operations (`ERR_UNSUPPORTED = -7` until upgraded).

### `kFSW Flight Software` Difficulty Settings

| Setting | Options & Default | Effect |
| :--- | :--- | :--- |
| **`Capability Gating`** | `AutoByGameMode` *(default)* / `AlwaysUnlockAll` / `AlwaysEnforceTiers` | `AutoByGameMode` unlocks all capabilities in Sandbox and enforces hardware tiers in Career/Science. `AlwaysUnlockAll` disables **feature/capability gating only** — Flash volume (`512 KiB` / `2 MiB` / `8 MiB`) and `cyclesPerTick` ceilings (`100k` / `500k` / `2M`) still scale with hardware tier. |
| **`CommNet Required for Archive`** | `true` *(default)* / `false` | When stock KSP CommNet is enabled, requires an active CommNet home link to KSC for host `Archive` access (`LOAD`, `RELOAD`, `LS archive`, `CAT ... --archive`, `HOT` auto-reload, and guest `Volume::Archive`), returning `ERR_NO_COMMNET (-5)` during blackout. Per-CPU local `Flash` is always accessible. |
| **`CommNet Required for Radio IPC`** | `true` *(default)* / `false` | When stock KSP CommNet is enabled, requires an active CommNet path (direct/relay link or both vessels connected to KSC) for cross-vessel radio IPC, returning `ERR_NO_COMMNET (-5)` during blackout. Same-vessel wired IPC is always accessible. |

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/difficulty-settings-kfsw.png`]**
>
> **Scene:** KSP Difficulty Options dialog open to the `kFSW Flight Software` section.
> **UI State:** Showing `Capability Gating` (`AutoByGameMode` / `AlwaysUnlockAll` / `AlwaysEnforceTiers`), `CommNet Required for Archive`, and `CommNet Required for Radio IPC`.
> **Must Show:** All three `kFSW Flight Software` settings clearly legible.

</div>

---

## Part Action Window (PAW) Fields

Right-clicking a kFSW Flight Computer in the VAB/SPH or in Flight exposes its `ModuleKFSWCore` PAW controls:

| PAW Label | Availability | Behavior |
| :--- | :--- | :--- |
| **`kFSW Boot File`** | VAB / SPH Editor | Choose-option selector listing `<None>` plus every `.wasm` file currently in your configured Archive folder (`GameData/kFSW/FlightSoftware/` by default). On launch, the selected program loads and starts automatically. If a saved craft references a `.wasm` file that is no longer in Archive, it displays `<filename> (missing)`. |
| **`kFSW CPU Tag`** | Flight | Displays this CPU's logical IPC tag (blank if untagged). Update it in flight with the [`TAG`](./commands.md#tag) terminal command (up to 64 UTF-8 bytes). |
| **`kFSW Core`** | Editor & Flight | `Enabled` / `Disabled` toggle. Disabling a core in flight immediately releases any held flight controls, transitions `RUNNING`/`BROWNOUT` to `PAUSED` (or `IDLE` if no program is loaded), draws `0 EC/s`, and triggers control-authority re-arbitration across remaining cores. Re-enabling an `IDLE` core triggers its boot/auto-reload sequence. |

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/vab-paw-bootfile.png`]**
>
> **Scene:** Vehicle Assembly Building (VAB), upper stage zoomed in.
> **Camera:** Close-up on a mounted `kFSW-125 Inline Flight Computer` with its right-click Part Action Window (PAW) open.
> **UI State:** `kFSW Boot File` selector showing a selected `.wasm` file (e.g., `gravity_turn_m4.wasm`) and `kFSW Core` toggled `Enabled`.
> **Must Show:** Both `kFSW Boot File` and `kFSW Core` fields clearly legible in the PAW.

</div>

---

## Multi-CPU Vessel Setups

You can mount multiple kFSW Flight Computers on a single rocket—for example, a dedicated core on an upper stage (`TAG upper`) and a second core on a reusable first-stage booster (`TAG booster`).

### Switching Cores in the Terminal

Each `ModuleKFSWCore` runs an independent WebAssembly VM, its own isolated Flash volume (`512 KiB` / `2 MiB` / `8 MiB` by tier), and its own 512-line log buffer. Click **`<`** or **`>`** in the [Expanded Terminal](./terminal-and-flight-strip.md) header bar to cycle between all kFSW cores on loaded vessels.

### Control Authority (`AUTH: ACTIVE` vs `AUTH: PASSIVE`)

To prevent two flight computers on the same vessel from fighting over `OnFlyByWire`, `KFSWExecutive` grants **Active Control Authority** (`AUTH: ACTIVE`) to at most **one** enabled core per vessel:

```text
  Multi-CPU Control Authority Arbitration (per vessel)
  ────────────────────────────────────────────────────
  Priority 1: Enabled core on the active "Control From Here" reference part
  Priority 2: Enabled core on the vessel's root part
  Priority 3: Enabled core with the lowest part.flightID

  Winner      ──▶ AUTH: ACTIVE   (steering, throttle, RCS, staging applied)
  Other cores ──▶ AUTH: PASSIVE  (tick(), telemetry, Flash & IPC still run;
                                  flight control outputs are ignored)
```

- When stages separate or dock (`onStageSeparation`, `onUndock`, `onPartCouple`), `KFSWExecutive` automatically recomputes control authority for every resulting vessel—so a `PASSIVE` booster core immediately becomes `AUTH: ACTIVE` on its own decoupled stage!
- Disabled cores (`kFSW Core: Disabled`) are skipped during arbitration and always stay `PASSIVE`.

### Inter-CPU Messaging (IPC Tags)

Give each core a short name with [`TAG <name>`](./commands.md#tag) (such as `TAG upper` and `TAG booster`) so programs can address each other deterministically via `IpcRouter`:

- **Same-vessel wired IPC:** Always available between cores on the same vessel (even on Tier 1 hardware and during CommNet blackout).
- **Cross-vessel radio IPC:** Available between loaded vessels within KSP's physics range (e.g., separated booster and upper stage) when the sending core has `IPC_RADIO` (Tier 3, or when `Capability Gating` unlocks all) and CommNet connectivity satisfies `CommNet Required for Radio IPC` (`ERR_NO_COMMNET` during blackout).
- If a core has no tag set, `IpcRouter` identifies it as `cpu_<IpcCoreId>`.
