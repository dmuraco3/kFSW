# Flight Computer Parts & Multi-CPU Setups

kFSW provides dedicated, standalone WebAssembly flight computer parts. Unlike mods that patch avionics modules onto stock probe cores or crewed capsules, **kFSW never patches stock pods or probes**—you explicitly add a kFSW flight computer part to your vessel wherever you want programmable flight software.

---

## Hardware Parts

Both starter flight computers share the same `ModuleKFSWCore` runtime capabilities (`2,000,000` cycles per physics tick and `512 KiB` of persistent virtual Flash) and draw **0 EC/s while `IDLE` or `FAULTED`**.

| Property | `kFSW-125 Inline Flight Computer` | `kFSW-R Radial Flight Computer` |
| :--- | :--- | :--- |
| **Part Name (`.cfg`)** | `kfsw_core_125` | `kfsw_core_radial` |
| **Manufacturer** | `kFSW Avionics` | `kFSW Avionics` |
| **Category** | `Control` | `Control` |
| **Tech Required** | `flightControl` | `flightControl` |
| **Entry Cost** | `4,200` | `2,800` |
| **Cost** | `1,200` | `800` |
| **Mass** | `0.08 t` | `0.02 t` |
| **Bulkhead Profile** | `size1` (1.25 m inline stack) | `srf` (surface-attached radial) |
| **Attach Rules** | `1,0,1,1,0` (top/bottom stack nodes; allows surface/stack attachment onto it) | `0,1,0,0,1` (radial surface attachment via `node_attach`) |
| **Crash Tolerance** | `9 m/s` | `8 m/s` |
| **Max Temperature** | `2000 K` | `1200 K` |
| **Cargo Packed Volume** | `400 L` | `10 L` |
| **Onboard ElectricCharge** | `50 EC` (`amount = 50`, `maxAmount = 50`) | `None` (draws from vessel EC) |
| **Active Power Draw (`ecPerSecond`)** | `0.05 EC/s` (`0 EC/s` when `IDLE`/`FAULTED`) | `0.05 EC/s` (`0 EC/s` when `IDLE`/`FAULTED`) |
| **Default Cycle Budget** | `2,000,000` cycles/tick | `2,000,000` cycles/tick |
| **Virtual Flash Quota** | `512 KiB` (`524,288` bytes) | `512 KiB` (`524,288` bytes) |

> **Note on `.cfg` fields:** In `GameData/kFSW/Parts/kfsw_core_125.cfg` and `kfsw_core_radial.cfg`, the default per-tick cycle budget is `2000000` (stored internally under the legacy hidden KSPField key `fuelBudgetStr`), `coreEnabled` defaults to `true`, and `autoReloadOnRevert` defaults to `true`.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/vab-kfsw-parts.png`]**
>
> **Scene:** Vehicle Assembly Building (VAB), Control parts category open in the left parts list.
> **Camera:** Clean three-quarter view of a rocket with both `kFSW-125 Inline Flight Computer` and `kFSW-R Radial Flight Computer` mounted on the upper stage.
> **UI State:** Parts palette filtered or scrolled to Control showing the kFSW part thumbnails and tooltip/stats for one part.
> **Must Show:** Clear visual distinction between the 1.25 m inline stack core (`kfsw_core_125`) and the compact radial core (`kfsw_core_radial`).

</div>

---

## Career Hardware Tiers <span class="status-badge badge-soon">Coming Soon · M7</span>

In Milestone 7, kFSW expands into three Career avionics tiers with scaled Flash quotas, per-tick `cyclesPerTick` budgets, and capability gating:

- **Tier 1 (`512 KiB` Flash):** Basic flight control, raw & cooked steering (`COOKED_STEERING` is unlocked right at Tier 1).
- **Tier 2 (`2 MiB` Flash):** Higher `cyclesPerTick` budget and expanded orbital/maneuver/world capabilities.
- **Tier 3 (`8 MiB` Flash):** Full capability suite and maximum `cyclesPerTick` headroom for complex multi-phase guidance.
- **Difficulty Toggle (`UnlockAllCapabilities`):** Unlocks **feature/capability gating only** so sandbox-minded Career players can run any ABI import on any tier; Flash volume and `cyclesPerTick` still scale with hardware tier, and `CUSTOM_GUI` (M8) is never tech-gated.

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

Each `ModuleKFSWCore` runs an independent WebAssembly VM, its own `512 KiB` Flash volume, and its own 512-line log buffer. Click **`<`** or **`>`** in the [Expanded Terminal](./terminal-and-flight-strip.md) header bar to cycle between all kFSW cores on loaded vessels.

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

- **Same-vessel wired IPC:** Always available between cores on the same vessel.
- **Cross-vessel radio IPC:** Available between loaded vessels within KSP's physics range (e.g., separated booster and upper stage).
- If a core has no tag set, `IpcRouter` identifies it as `cpu_<IpcCoreId>`.
