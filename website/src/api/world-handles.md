# World API & RAII Handles

Beyond the fixed 50 Hz `TelemetryFrame`, kRust exposes KSP's world—parts, resources, celestial bodies, orbits, maneuver nodes, timewarp, targets, nearby vessels, and 3D vector drawing—through typed facades on `FlightContext` (`ctx.parts()`, `ctx.bodies()`, `ctx.orbit()`, etc.) backed by **generational `u64` RAII handles**.

---

## Generational Handles & RAII Ownership

KSP managed objects never cross the WASM boundary as pointers. Instead, the host stores them in a per-CPU `HandleTable` and hands the guest an opaque `u64` handle:

```text
  63                              32 31                               0
  ┌─────────────────────────────────┬─────────────────────────────────┐
  │         generation: u32         │           index: u32            │
  └─────────────────────────────────┴─────────────────────────────────┘
   Incremented every time a slot is      Index into per-CPU HandleTable
   reused -> catches stale handles!      (Handle 0 = INVALID_HANDLE)
```

- **Owned RAII types:** `Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, and `Target` each wrap a single `u64` handle.
- **Non-`Copy`, Non-`Clone`:** Handle types intentionally do **not** implement `Copy` or `Clone` so ownership stays unambiguous.
- **Automatic `Drop` cleanup:** When a handle goes out of scope, `Drop` automatically invokes `host_handle_release(handle)` on `wasm32-unknown-unknown` (or notifies `MockHandleTracker` in native `cargo test`). Store handles like `VecDraw` on `Self` for as long as they should stay alive!
- **Consuming methods:** Methods that destroy the underlying host object (`NodesApi::remove`, `VecDrawApi::destroy`) disarm `Drop` after releasing the object so no double-free can occur.
- **Inspecting handles:** Every handle type provides:
  ```rust
  pub fn raw(&self) -> u64;
  pub fn is_valid(&self) -> bool;
  ```
- **`Target` ownership conversions:** Because `ctx.targets().current()` returns an untyped `Target`, inspect `tlm.target_kind()` (`TargetType`) and transfer ownership without releasing the handle:
  ```rust
  // Target -> concrete handle
  Target::into_body(self) -> Body
  Target::into_vessel(self) -> Vessel
  Target::into_part(self) -> Part

  // Concrete handle -> Target
  Body::into_target(self) -> Target
  Vessel::into_target(self) -> Target
  Part::into_target(self) -> Target
  ```

---

## Error & Execution Status Codes

### `AbiError`

Fallible World, FS, and IPC methods return `Result<T, AbiError>` (`#[repr(i32)]`):

| Variant | Code | `as_str()` | Meaning |
| :--- | ---: | :--- | :--- |
| `AbiError::Ok` | `0` | `"OK"` | Operation succeeded |
| `AbiError::InvalidArg` | `-1` | `"ERR_INVALID_ARG"` | Invalid pointer, null/empty argument, `NaN`/`Inf`, or out-of-range value |
| `AbiError::InvalidHandle` | `-2` | `"ERR_INVALID_HANDLE"` | Handle is `0`, out of bounds, stale generation, or wrong object kind |
| `AbiError::NotFound` | `-3` | `"ERR_NOT_FOUND"` | Requested part, module, field, body, file, target, or CPU tag not found |
| `AbiError::BufferTooSmall` | `-4` | `"ERR_BUFFER_TOO_SMALL"` | Output buffer capacity insufficient (high-level `krust` helpers auto-grow buffers) |
| `AbiError::NoCommNet` | `-5` | `"ERR_NO_COMMNET"` | Operation requires a CommNet link to KSC and vessel is in blackout |
| `AbiError::StorageFull` | `-6` | `"ERR_STORAGE_FULL"` | Per-CPU `Flash` quota, Archive limit, or IPC queue depth (`64`) exceeded |
| `AbiError::Unsupported` | `-7` | `"ERR_UNSUPPORTED"` | Feature unavailable in current game state (e.g. Career flight planning locked) or not installed |
| `AbiError::PermissionDenied` | `-8` | `"ERR_PERMISSION_DENIED"` | Restricted mutation (e.g., mutating `ModuleKFSWCore` or writing/deleting Archive `.wasm`) |
| `AbiError::Internal` | `-9` | `"ERR_INTERNAL"` | Unexpected host exception or FFI boundary error |
| `AbiError::CapabilityUnsupported` | `-10` | `"ERR_CAPABILITY_UNSUPPORTED"` | CPU hardware tier lacks the required capability bit (when Career gating is enabled) |

Helper methods: `AbiError::from_i32(code: i32) -> Self`, `is_ok(self) -> bool`, `as_str(self) -> &'static str`.

### `KwasmStatus`

Engine execution status returned by `kwasm_*` runtime calls (`#[repr(i32)]`):

| Variant | Code | `as_str()` | Meaning |
| :--- | ---: | :--- | :--- |
| `KwasmStatus::Ok` | `0` | `"KWASM_OK"` | Call completed normally |
| `KwasmStatus::OutOfFuel` | `-100` | `"KWASM_OUT_OF_FUEL"` | **CPU cycle exhaustion:** guest exceeded its `cyclesPerTick` (or emergency) cycle budget; CPU transitions to `FAULTED` |
| `KwasmStatus::Trap` | `-101` | `"KWASM_TRAP"` | WASM trap, Rust `panic!`, or out-of-bounds linear memory access |
| `KwasmStatus::MissingExport` | `-102` | `"KWASM_MISSING_EXPORT"` | Optional guest export not present in `.wasm` module |
| `KwasmStatus::Reentrant` | `-103` | `"KWASM_REENTRANT"` | Illegal re-entrant call into an active VM instance |
| `InvalidArg` .. `CapabilityUnsupported` | `-1..-10` | `"ERR_*"` | Standard ABI error codes propagated from engine/load validation |

> **Terminology Note:** The ABI enum variant `KwasmStatus::OutOfFuel` (and low-level import `krust_sys::host_fuel_remaining`) is an internal `wasmi` naming artifact. In kFSW UI, terminal commands (`CYCLES`), and flight software code (`ctx.cycles_remaining()`), this budget always measures **CPU cycles**, never rocket propellant.

---

## `PartsApi` (`ctx.parts()`)

Inspects vessel parts, discovers tagged parts, mutates KSP `PartModule` fields/events/actions dynamically, sets the control reference transform, and queries the vessel bounding box.

```rust
impl PartsApi<'_> {
    pub fn list(&self) -> Result<Vec<Part>, AbiError>;
    pub fn find_by_tag(&self, tag: &str) -> Result<Vec<Part>, AbiError>;
    pub fn get_info(&self, part: &Part) -> Result<PartInfo, AbiError>;
    pub fn make_reference(&mut self, part: &Part) -> Result<(), AbiError>;
    pub fn get_module(&mut self, part: &Part, module_name: &str) -> Result<PartModule, AbiError>;
    pub fn get_field_f64(&self, module: &PartModule, field: &str) -> Result<f64, AbiError>;
    pub fn set_field_f64(&mut self, module: &PartModule, field: &str, value: f64) -> Result<(), AbiError>;
    pub fn get_field_str(&self, module: &PartModule, field: &str) -> Result<String, AbiError>;
    pub fn do_event(&mut self, module: &PartModule, event: &str) -> Result<(), AbiError>;
    pub fn do_action(&mut self, module: &PartModule, action: &str, activate: bool) -> Result<(), AbiError>;
    pub fn vessel_bounds(&self) -> Result<VesselBounds, AbiError>;
}
```

- `find_by_tag` matches case-insensitively against `ModuleKFSWCore.cpuTag`, `part.partInfo.name`, or `part.name`.
- `set_field_f64`, `do_event`, and `do_action` return `AbiError::PermissionDenied` if targeting `ModuleKFSWCore` itself.
- Use the terminal command `INSPECT <part_idx>` to discover exact `PartModule`, `BaseField`, `BaseEvent`, and `BaseAction` names in-game.

### `PartInfo` (`56` bytes, align `8`), `PartInfoFlags`, `VesselBounds` (`48` bytes, align `8`)

```rust
#[repr(C)]
pub struct PartInfo {
    pub mass_kg: f64,       // wet mass (kg)
    pub dry_mass_kg: f64,   // dry mass (kg)
    pub temp_k: f64,        // part.temperature (K)
    pub max_temp_k: f64,    // part.maxTemp (K)
    pub flight_id: u64,     // KSP part.flightID
    pub stage: i32,         // part.inverseStage
    pub decouple_stage: i32,// stage at which part decouples (-1 if never)
    pub flags: u32,         // PartInfoFlags bits
    pub _pad0: u32,
}

// PartInfoFlags (u32 bitflags)
//   IS_ENGINE       = 1 << 0
//   IS_FLAMED_OUT   = 1 << 1
//   IS_DOCKING_PORT = 1 << 2
//   IS_ROOT         = 1 << 3

#[repr(C)]
pub struct VesselBounds {
    pub min_frd: Vec3d, // minimum corner in VesselBody FRD relative to CoM (m)
    pub max_frd: Vec3d, // maximum corner in VesselBody FRD relative to CoM (m)
}
```

---

## `ResourcesApi` (`ctx.resources()`)

Queries current and maximum resource amounts across the whole vessel, active stage, or an individual part.

```rust
pub enum ResourceScope {
    Vessel = 0, // RESOURCE_SCOPE_VESSEL
    Stage  = 1, // RESOURCE_SCOPE_STAGE
    Part   = 2, // RESOURCE_SCOPE_PART
}

pub struct ResourceTotals {
    pub amount: f64,
    pub max: f64,
}

impl ResourcesApi<'_> {
    pub fn query(&self, scope: ResourceScope, part: Option<&Part>, name: &str) -> Result<ResourceTotals, AbiError>;
    pub fn vessel(&self, name: &str) -> Result<ResourceTotals, AbiError>;
    pub fn stage(&self, name: &str) -> Result<ResourceTotals, AbiError>;
    pub fn part(&self, part: &Part, name: &str) -> Result<ResourceTotals, AbiError>;
}
```

---

## `BodiesApi` (`ctx.bodies()`)

Queries celestial bodies, physical constants, and PQS terrain elevation.

```rust
impl BodiesApi<'_> {
    pub fn current(&self) -> Result<Body, AbiError>;
    pub fn find(&self, name: &str) -> Result<Body, AbiError>;
    pub fn get_info(&self, body: &Body) -> Result<BodyInfo, AbiError>;
    pub fn terrain_altitude(&self, body: &Body, lat_rad: f64, lon_rad: f64) -> Result<f64, AbiError>;
}
```

### `BodyInfo` (`56` bytes, align `8`) & `BodyInfoFlags`

```rust
#[repr(C)]
pub struct BodyInfo {
    pub mu: f64,                // m^3/s^2
    pub radius_m: f64,          // m
    pub atm_height_m: f64,      // m (0.0 if airless)
    pub rotation_period_s: f64, // s
    pub soi_radius_m: f64,      // m (f64::INFINITY for Sun)
    pub body_id: i32,           // FlightGlobals.Bodies index
    pub parent_body_id: i32,    // -1 for Sun
    pub flags: u32,             // BodyInfoFlags bits
    pub _pad0: u32,
}

// BodyInfoFlags (u32 bitflags)
//   HAS_ATM        = 1 << 0
//   HAS_OCEAN      = 1 << 1
//   TIDALLY_LOCKED = 1 << 2
```

> `terrain_altitude` takes **radians** (`lat_rad`, `lon_rad`) and returns altitude in **meters ASL** (clamped above ocean surface when `HAS_OCEAN` is set).

---

## `OrbitApi` (`ctx.orbit()`)

Predicts state vectors at arbitrary Universal Time (`ut`) and reads patched-conic trajectories.

```rust
pub struct OrbitState {
    pub pos_eci: Vec3d, // BodyInertial (m)
    pub vel_eci: Vec3d, // BodyInertial (m/s)
}

impl OrbitApi<'_> {
    /// Predicts ECI position and velocity at `ut`. `target_handle == 0` queries the active vessel;
    /// otherwise pass `body.raw()` or `vessel.raw()`.
    pub fn predict_pos_vel(&self, target_handle: u64, ut: f64) -> Result<OrbitState, AbiError>;
    pub fn predict_vessel(&self, ut: f64) -> Result<OrbitState, AbiError>;
    pub fn predict_body(&self, body: &Body, ut: f64) -> Result<OrbitState, AbiError>;

    pub fn patch_count(&self, target_handle: u64) -> Result<usize, AbiError>;
    pub fn patch_info(&self, target_handle: u64, patch_idx: u32) -> Result<OrbitPatchInfo, AbiError>;
    pub fn patches(&self, target_handle: u64) -> Result<Vec<OrbitPatchInfo>, AbiError>;
}
```

### `OrbitPatchInfo` (`88` bytes, align `8`) & `OrbitEndTransition`

```rust
#[repr(C)]
pub struct OrbitPatchInfo {
    pub apoapsis_m: f64,
    pub periapsis_m: f64,
    pub semi_major_axis_m: f64,
    pub eccentricity: f64,
    pub inclination_rad: f64,
    pub lan_rad: f64,
    pub arg_pe_rad: f64,
    pub start_ut: f64,
    pub end_ut: f64,
    pub body_id: i32,
    pub end_transition: u32, // OrbitEndTransition value
    pub _reserved: u64,
}

// OrbitEndTransition(pub u32):
//   OrbitEndTransition::FINAL     = Self(0)
//   OrbitEndTransition::ENCOUNTER = Self(1)
//   OrbitEndTransition::ESCAPE    = Self(2)
//   OrbitEndTransition::IMPACT    = Self(3)
//   OrbitEndTransition::MANEUVER  = Self(4)
```

> **Career Mode Note:** For vessel targets (`target_handle == 0` or a `Vessel` handle), `patch_count`, `patch_info`, and `patches` require `ORBIT_SOLVER` (Tier 2+) and **Tracking Station Level 2** (`PatchedConics`), returning `Err(AbiError::Unsupported)` until unlocked. Body orbit queries remain available once `ORBIT_SOLVER` is unlocked.

---

## `NodesApi` (`ctx.nodes()`)

Creates, updates, queries, and removes KSP maneuver nodes.

```rust
pub struct BurnVector {
    pub dv_eci: Vec3d, // BodyInertial Δv vector (m/s)
    pub ut: f64,       // Scheduled burn UT (s)
}

impl NodesApi<'_> {
    pub fn create(&mut self, ut: f64, radial: f64, normal: f64, prograde: f64) -> Result<ManeuverNode, AbiError>;
    pub fn update(&mut self, node: &ManeuverNode, ut: f64, radial: f64, normal: f64, prograde: f64) -> Result<(), AbiError>;
    pub fn remove(&mut self, node: ManeuverNode) -> Result<(), AbiError>;
    pub fn next(&self) -> Option<ManeuverNode>;
    pub fn burn_vector(&self, node: &ManeuverNode) -> Result<BurnVector, AbiError>;
}
```

- Notice parameter order in `create`/`update`: `(ut, radial, normal, prograde)` in `s` and `m/s`.
- Requires `MANEUVER_NODES` (Tier 2+) and Career Flight Planning unlocked (**Tracking Station Level 2 and Mission Control Level 2**, returning `Err(AbiError::Unsupported)` otherwise; `create` returns `Err(AbiError::NotFound)` on raw ABI handle `0` if creation fails).

---

## `WarpApi` (`ctx.warp()`)

Controls KSP on-rails and physics timewarp.

```rust
pub struct WarpStatus {
    pub rate: f64,
    pub is_physics: bool,
}

impl WarpApi<'_> {
    pub fn set_rate(&mut self, rate_index: u32, physics_warp: bool) -> Result<(), AbiError>;
    pub fn warp_to(&mut self, target_ut: f64) -> Result<(), AbiError>;
    pub fn cancel(&mut self) -> Result<(), AbiError>;
    pub fn status(&self) -> Result<WarpStatus, AbiError>;
}
```

- Rails warp (`physics_warp = false`, `rate_index > 0`, or `warp_to`) requires the vessel to be outside the atmosphere (or landed/splashed), throttle `<= 1e-4`, and no active ignited engine producing thrust—otherwise the host returns `Err(AbiError::Unsupported)`.

---

## `TargetsApi` (`ctx.targets()`)

Reads, sets, and clears the active vessel target.

```rust
impl TargetsApi<'_> {
    pub fn current(&self) -> Option<Target>;
    pub fn set_target(&mut self, target: &Target) -> Result<(), AbiError>;
    pub fn set_body(&mut self, body: &Body) -> Result<(), AbiError>;
    pub fn set_vessel(&mut self, vessel: &Vessel) -> Result<(), AbiError>;
    pub fn set_docking_port(&mut self, part: &Part) -> Result<(), AbiError>;
    pub fn clear(&mut self) -> Result<(), AbiError>;
}
```

- Targeting self (`vessel == current_vessel`) or a part without `ModuleDockingNode` (or on the current vessel) returns `Err(AbiError::InvalidArg)`.

---

## `VesselsApi` (`ctx.vessels()`)

Lists loaded vessels within physics range and inspects docking port geometry and state.

```rust
pub struct DockingPortFacing {
    pub pos_eci: Vec3d, // Port position relative to mainBody (BodyInertial, m)
    pub dir_eci: Vec3d, // Outward port normal unit vector (BodyInertial)
    pub state: u32,     // KSP docking state code (0..=5)
}

impl VesselsApi<'_> {
    /// Returns owned handles for loaded vessels within `max_range_m` meters (excludes self;
    /// pass `f64::INFINITY` for all loaded vessels).
    pub fn list(&self, max_range_m: f64) -> Result<Vec<Vessel>, AbiError>;

    pub fn docking_port_facing(&self, part: &Part) -> Result<DockingPortFacing, AbiError>;
}
```

### `DockingPortFacing.state` Codes (`0..=5`)

| Code | KSP `ModuleDockingNode.state` | Meaning |
| :---: | :--- | :--- |
| `0` | `Ready` | Undocked and ready to acquire |
| `1` | `Docked*` | Docked to a mate |
| `2` | `PreAttached` | Pre-attached in VAB/SPH |
| `3` | `Acquire` | Magnetic capture active |
| `4` | `Disengage` | Undocked, clearing magnet range |
| `5` | `Disabled` | Port disabled |

---

## `VecDrawApi` (`ctx.vecdraw()`)

Draws live 3D vector arrows in the KSP flight scene using Unity `LineRenderer`s (up to `128` concurrent arrows).

```rust
#[repr(u32)]
pub enum VecDrawFrame {
    BodyInertialVessel = 0, // `start` is an ECI offset from vessel CoM
    BodyInertialBody   = 1, // `start` is an ECI offset from mainBody center
    TopocentricEnu     = 2, // `start` and `vec` are in local ENU meters from vessel CoM
}

impl VecDrawApi<'_> {
    /// `rgba` is packed `0xRRGGBBAA`. Keep the returned `VecDraw` handle alive to keep the arrow visible!
    pub fn create(
        &mut self,
        frame: VecDrawFrame,
        start: Vec3d,
        vec: Vec3d,
        rgba: u32,
        width: f32,
        label: &str,
    ) -> Result<VecDraw, AbiError>;

    pub fn update(
        &mut self,
        vd: &VecDraw,
        frame: VecDrawFrame,
        start: Vec3d,
        vec: Vec3d,
        rgba: u32,
        visible: bool,
    ) -> Result<(), AbiError>;

    pub fn destroy(&mut self, vd: VecDraw) -> Result<(), AbiError>;
}
```

> **Lifecycle Trap:** If you ignore the returned `VecDraw` handle (`let _ = ctx.vecdraw().create(...)?;`), Rust immediately drops it at the end of the statement and calls `host_handle_release`, removing the arrow on the very same tick. Store your `VecDraw` handles in `Self` and update them with `ctx.vecdraw().update(...)`!

---

## AddOn Extension Bridge (`ctx.addon_call`)

Guest programs can invoke host-side third-party C# mod integrations registered with `AddonRegistry` / `AddonCallRegistry` (`host_addon_call`):

```rust
impl FlightContext {
    pub fn addon_call(
        &self,
        addon_id: u32,
        op_id: u32,
        input: &[u8],
        out: &mut [u8],
    ) -> Result<usize, AbiError>;
}
```

- Passes up to `262,144` bytes (`256 KiB`) in `input` to `(addon_id, op_id)` and writes the response into `out`, returning the byte count written (`Ok(n)`).
- Returns `Err(AbiError::Unsupported)` when no handler is registered for `addon_id`.
- In native unit tests, register mock handlers with [`MockFlightContext::register_addon_handler`](../krust/testing.md).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/api-vecdraw-vectors.png`]**
>
> **Scene:** Spacecraft in Kerbin orbit (or rendezvous approach) with multiple colored 3D `VecDraw` arrows radiating from the vessel CoM.
> **Camera:** 3/4 orbital exterior view showing the spacecraft, Kerbin horizon behind it, and at least two clearly distinguishable `VecDraw` arrows (e.g., green prograde/burn vector and cyan/magenta nose or target vector).
> **UI State:** Optional compact kFSW Flight Strip visible; scene should look crisp and uncluttered so the 3D arrows stand out.
> **Must Show:** Live rendered `VecDraw` shaft + arrowhead geometry anchored to the vessel in KSP flight view.

</div>
