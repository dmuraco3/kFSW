# kWASM Binary ABI Specification (v1.0)

**Status:** Finalized (Pass 4 — Post-Gauntlet)  
**Target Architecture:** `wasm32-unknown-unknown` (32-bit linear memory, little-endian)  
**Language Compatibility:** Rust (`kRust`), C, C++, Zig (strictly flat `extern "C"` / `#[repr(C)]`)

---

## 1. Design Principles

1. **Zero-Allocation 50 Hz Hot Path:** `TelemetryFrame` and `ControlCommand` are fixed-size, `#[repr(C)]` blittable structs copied directly between pinned C# memory and pre-allocated WASM linear memory in a single `kwasm_tick` native call.
2. **Explicit Alignment & Zero Implicit Padding:** Every struct is aligned to 8 bytes (`align(8)`). All `f64`/`u64`/`i64` fields sit on 8-byte boundaries; all padding bytes are declared explicitly as `_pad*` fields and zero-initialized so C# `[StructLayout(LayoutKind.Sequential)]` and Rust `#[repr(C)]` are **100% bit-identical** (verified by automated layout tests in `kWASM.Tests`).
3. **Explicit Ownership of Generational Handles (`u64`):** KSP objects (`Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, `GuiWindow`, `GuiWidget`, `Plot`) never cross into WASM as pointers. They are represented as `u64` handles:
   - Bits `0..31`: `index: u32` (slot in per-CPU handle table)
   - Bits `32..63`: `generation: u32` (monotonically incremented on slot reuse to detect use-after-free)
   - Handle `0` is always `INVALID_HANDLE`.
   - **Ownership Rule:** `TelemetryFrame` contains **no** handles (preventing 50 Hz handle leaks). Every non-zero `u64` handle returned by a `host_*` query function is **owned** by the guest and must be freed via `host_handle_release(handle)` (or automatically cleaned up when the CPU reboots/unloads).
4. **Deterministic Fuel & Memory Bounds:**
   - Default per-tick fuel budget: **`2,000,000` fuel units** (configurable per CPU).
   - Default linear memory cap: **16 MiB** (`256` WASM pages of 64 KiB), enforced via `wasmi::StoreLimitsBuilder`.
5. **ABI Versioning:** Every guest module must export `kfsw_abi_version() -> u32`, returning `(MAJOR << 16) | MINOR`. Current version: `0x0001_0000` (`v1.0`). Host rejects incompatible major versions on `LOAD`.

---

## 2. Status & Error Codes (`i32`)

### 2.1 Host Import Error Codes (`env.*`)
Fallible host imports return `>= 0` (success or bytes/items written) or `< 0` (error):

| Code | Name | Meaning |
| ---: | :--- | :--- |
| `0` | `OK` | Operation succeeded |
| `-1` | `ERR_INVALID_ARG` | Invalid pointer, null slice, NaN/Inf, or out-of-range parameter |
| `-2` | `ERR_INVALID_HANDLE` | Handle is `0`, out of bounds, stale generation, or wrong object type |
| `-3` | `ERR_NOT_FOUND` | Requested part, field, file, body, target, or CPU tag not found |
| `-4` | `ERR_BUFFER_TOO_SMALL` | Output buffer capacity insufficient (pass `out_cap = 0` or inspect `out_required_ptr` where provided) |
| `-5` | `ERR_NO_COMMNET` | Operation requires CommNet connection to KSC and vessel is in blackout |
| `-6` | `ERR_STORAGE_FULL` | Per-CPU `Flash` quota exceeded |
| `-7` | `ERR_UNSUPPORTED` | Feature/AddOn not installed or unavailable in current game state |
| `-8` | `ERR_PERMISSION_DENIED` | CPU lacks control authority or attempted restricted write |
| `-9` | `ERR_INTERNAL` | Unexpected host exception or Rust panic caught at FFI boundary |
| `-10` | `ERR_CAPABILITY_UNSUPPORTED` | CPU hardware tier lacks required capability bit (when Career capability gating is active) |

### 2.2 Native Engine Execution Status (`KwasmStatus`, `i32`)
Returned by `kwasm_tick`, `kwasm_init`, `kwasm_on_command`, `kwasm_on_abort`, `kwasm_save_state`, `kwasm_load_state`:

| Code | Name | Meaning |
| ---: | :--- | :--- |
| `>= 0` | `KWASM_OK` | Succeeded (for buffer-returning calls, equals bytes written; for `on_abort`, `0` = HostFallback, `1` = Handled) |
| `-100` | `KWASM_OUT_OF_FUEL` | Guest exhausted per-call fuel budget (CPU transitions to `FAULTED`) |
| `-101` | `KWASM_TRAP` | Guest executed WASM trap / panic / out-of-bounds memory access (details in `err_buf`) |
| `-102` | `KWASM_MISSING_EXPORT` | Optional guest export not present in `.wasm` module |
| `-103` | `KWASM_REENTRANT` | Illegal re-entrant call into an active `KwasmInstance` |
| `-1..-10` | `ERR_*` | Standard ABI error codes (e.g., `ERR_BUFFER_TOO_SMALL`, `ERR_INTERNAL`, `ERR_CAPABILITY_UNSUPPORTED`) |

---

## 3. Guest Exported Functions (Required & Optional)

Guest `.wasm` modules **must** export linear `memory` and the following `extern "C"` functions:

| Export Name | Signature | Required | Semantics |
| :--- | :--- | :---: | :--- |
| `memory` | WASM Linear Memory | Yes | Guest heap & static data |
| `kfsw_abi_version` | `() -> u32` | Yes | Returns `0x0001_0000` |
| `kfsw_alloc` | `(size: u32, align: u32) -> u32` | Yes | Allocates `size` bytes in guest linear memory (returns `0` on OOM) |
| `kfsw_free` | `(ptr: u32, size: u32, align: u32)` | Yes | Frees memory allocated by `kfsw_alloc` |
| `kfsw_init` | `() -> i32` | Yes | Called once on fresh `LOAD` / `REBOOT` (when no saved state is restored). Returns `0` on success. |
| `kfsw_tick` | `(tlm_ptr: u32, cmd_ptr: u32) -> i32` | Yes | Called at 50 Hz `FixedUpdate`. `tlm_ptr` points to `TelemetryFrame` (read-only). `cmd_ptr` points to a **zero-initialized** `ControlCommand` (read-write, fail-safe). |
| `kfsw_on_command` | `(cmd_ptr: u32, cmd_len: u32, resp_ptr: u32, resp_cap: u32) -> i32` | No | Invoked for Layer 2 custom telecommands. Writes UTF-8 response to `resp_ptr`, returns bytes written (`>= 0`) or negative error code. |
| `kfsw_get_command_manifest` | `(buf_ptr: u32, buf_cap: u32) -> i32` | No | Writes UTF-8 JSON command manifest for `HELP` & tab-completion. Returns bytes written or `-4` (`ERR_BUFFER_TOO_SMALL`). |
| `kfsw_on_abort` | `(reason_ptr: u32, reason_len: u32) -> i32` | No | Invoked on host `ABORT` with dedicated emergency fuel (500k). Return `1` (`ABORT_HANDLED`) if guest handles abort; `0` for host stock abort fallback. |
| `kfsw_save_state` | `(buf_ptr: u32, buf_cap: u32, out_schema_ver_ptr: u32) -> i32` | No | Serializes guest `State` struct into `buf_ptr`, writes `u32` schema version to `out_schema_ver_ptr`, returns bytes written (`>= 0`). |
| `kfsw_load_state` | `(buf_ptr: u32, buf_len: u32, schema_ver: u32) -> i32` | No | Restores guest `State` struct on quickload / hot-reload. Returns `0` on success; `< 0` causes host to fall back to `kfsw_init()`. |

> **Hot-Path Allocation & `memory.grow` Safety:** On `LOAD`, `kwasm_native` calls `kfsw_alloc` **once** to reserve persistent guest offsets (`u32`, never raw host pointers): `tlm_ptr` (`416` B), `cmd_ptr` (`112` B), and `scratch_ptr` (`262,144` B = **256 KiB**). For `kfsw_on_command`, the scratch buffer is partitioned as: `[0 .. 4096)` = input command string, `[4096 .. 262144)` = output response buffer. `kwasm_native` re-borrows `memory.data_mut(&mut store)` fresh around every WASM call so `memory.grow` never invalidates pointers.

---

## 4. Core Shared Structs (Exact Binary Layout)

### 4.1 Primitive Vector & Quaternion Types

```c
// Size: 24 bytes, Align: 8
typedef struct Vec3d {
    double x; // offset 0
    double y; // offset 8
    double z; // offset 16
} Vec3d;

// Size: 32 bytes, Align: 8 (Active Hamilton convention: v_dst = q * v_src * q*)
typedef struct Quatd {
    double x; // offset 0
    double y; // offset 8
    double z; // offset 16
    double w; // offset 24
} Quatd;
```

### 4.2 `TelemetryFrame` (Total Size: `416` bytes, Align: `8`)

All vectors follow the right-handed SI frames defined in [ARCHITECTURE.md](file:///c:/Users/omgda/OneDrive/Desktop/Kerbal_Space_Program/docs/ARCHITECTURE.md#5-coordinate-frames-attitude--sign-conventions).

| Offset | Type | Field | Units / Frame / Description |
| ---: | :--- | :--- | :--- |
| `0` | `u32` | `struct_size` | Always `416` (sanity check) |
| `4` | `u32` | `tick_count` | Monotonic 50 Hz tick counter for this CPU |
| `8` | `f64` | `ut` | Universal Time (`Planetarium.GetUniversalTime()`), `s` |
| `16` | `f64` | `met` | Mission Elapsed Time (`vessel.missionTime`), `s` |
| `24` | `f64` | `dt` | Fixed physics delta time (`TimeWarp.fixedDeltaTime`), `s` |
| `32` | `Vec3d` | `pos_eci` | Position relative to `mainBody` center (`BodyInertial`), `m` |
| `56` | `Vec3d` | `vel_eci` | Orbital velocity (`BodyInertial`), `m/s` |
| `80` | `Vec3d` | `vel_srf` | Surface-relative velocity (`BodyInertial` basis), `m/s` |
| `104` | `Quatd` | `attitude_eci` | Active Hamilton rotation from `VesselBody` (FRD) to `BodyInertial` (ECI) |
| `136` | `Vec3d` | `ang_vel_body` | Angular velocity in `VesselBody` (FRD: `+x` roll, `+y` pitch, `+z` yaw), `rad/s` |
| `160` | `f64` | `altitude_asl` | Altitude above sea level, `m` |
| `168` | `f64` | `altitude_radar` | Radar altitude above terrain/water, `m` |
| `176` | `f64` | `latitude` | Geodetic latitude, `rad` (`[-π/2, +π/2]`) |
| `184` | `f64` | `longitude` | Geodetic longitude, `rad` (`[-π, +π]`) |
| `192` | `f64` | `apoapsis` | Current orbit apoapsis altitude ASL, `m` |
| `200` | `f64` | `periapsis` | Current orbit periapsis altitude ASL, `m` |
| `208` | `f64` | `time_to_ap` | Time to apoapsis, `s` |
| `216` | `f64` | `time_to_pe` | Time to periapsis, `s` |
| `224` | `f64` | `inclination` | Orbital inclination, `rad` |
| `232` | `f64` | `eccentricity` | Orbital eccentricity, dimensionless |
| `240` | `f64` | `semi_major_axis` | Semi-major axis, `m` |
| `248` | `f64` | `lan` | Longitude of ascending node, `rad` |
| `256` | `f64` | `arg_pe` | Argument of periapsis, `rad` |
| `264` | `f64` | `true_anomaly` | True anomaly, `rad` |
| `272` | `f64` | `mass` | Total vessel mass, `kg` |
| `280` | `f64` | `max_thrust` | Current available max thrust (active engines), `N` |
| `288` | `f64` | `current_thrust` | Current actual thrust, `N` |
| `296` | `f64` | `isp` | Combined effective specific impulse of active engines, `s` |
| `304` | `f64` | `dynamic_pressure` | Dynamic pressure `q`, `Pa` |
| `312` | `f64` | `static_pressure` | Static atmospheric pressure, `Pa` |
| `320` | `f64` | `atm_density` | Atmospheric density `ρ`, `kg/m³` |
| `328` | `f64` | `mach` | Mach number, dimensionless |
| `336` | `f64` | `body_mu` | Current `mainBody.gravParameter` (`GM`), `m³/s²` |
| `344` | `f64` | `body_radius` | Current `mainBody.Radius`, `m` |
| `352` | `f64` | `electric_charge` | Current vessel ElectricCharge |
| `360` | `f64` | `electric_charge_max` | Max vessel ElectricCharge |
| `368` | `f64` | `commnet_signal` | CommNet signal strength (`[0.0, 1.0]`, `0.0` if disconnected) |
| `376` | `i32` | `main_body_id` | Non-owning `FlightGlobals.Bodies` index (`-1` if none); use `host_body_current()` for handle |
| `380` | `u32` | `target_type` | `0=NONE, 1=VESSEL, 2=BODY, 3=PART/DOCKING_PORT`; use `host_target_current()` for handle |
| `384` | `f64` | `body_rot_angle` | Current `mainBody.directRotAngle` converted to `rad` (ECI↔ECEF angle) |
| `392` | `i32` | `current_stage` | Current KSP stage index (`vessel.currentStage`) |
| `396` | `u32` | `situation` | `PRELAUNCH=0, LANDED=1, SPLASHED=2, FLYING=3, SUB_ORBITAL=4, ORBITING=5, ESCAPING=6, DOCKED=7` |
| `400` | `u32` | `flags` | `BIT0=SAS_ON, BIT1=RCS_ON, BIT2=GEAR_ON, BIT3=BRAKES_ON, BIT4=LIGHTS_ON, BIT5=HAS_CONTROL_AUTH, BIT6=RESUMED_FROM_WARP, BIT7=FLAMEOUT_DETECTED` |
| `404` | `u32` | `action_groups` | Bitmask of Custom01–Custom10 (`BIT0..BIT9`) |
| `408` | `f64` | `steering_error_rad` | Angular error between vessel attitude and active cooked-steering target, `rad` (`0.0` if cooked steering inactive) |

**Total size:** `416` bytes (`416 % 8 == 0`, zero implicit padding).

### 4.3 `ControlCommand` (Total Size: `112` bytes, Align: `8`)

Zero-initialized by the host before every `kfsw_tick`.

| Offset | Type | Field | Description |
| ---: | :--- | :--- | :--- |
| `0` | `u32` | `struct_size` | Always `112` |
| `4` | `u32` | `mode_flags` | `BIT0=RAW_ATTITUDE, BIT1=COOKED_STEERING, BIT2=THROTTLE, BIT3=TRANSLATION, BIT4=WHEEL, BIT5=OVERRIDE_SAS` |
| `8` | `f32` | `pitch` | Raw pitch `[-1, 1]` (`+1` = pitch nose up) |
| `12` | `f32` | `yaw` | Raw yaw `[-1, 1]` (`+1` = yaw starboard/right) |
| `16` | `f32` | `roll` | Raw roll `[-1, 1]` (`+1` = roll clockwise/right) |
| `20` | `f32` | `throttle` | Main throttle `[0, 1]` |
| `24` | `f32` | `translate_x` | FRD Fore/Aft `[-1, 1]` (`+1` = forward) |
| `28` | `f32` | `translate_y` | FRD Starboard/Port `[-1, 1]` (`+1` = starboard/right) |
| `32` | `f32` | `translate_z` | FRD Ventral/Dorsal `[-1, 1]` (`+1` = ventral/down) |
| `36` | `f32` | `wheel_throttle` | Rover throttle `[-1, 1]` |
| `40` | `f32` | `wheel_steer` | Rover steering `[-1, 1]` |
| `44` | `u32` | `discrete_triggers` | One-shot actions: `BIT0=STAGE`, `BIT1=ABORT` (fires stock Abort directly; does NOT re-enter `kfsw_on_abort`) |
| `48` | `u32` | `toggle_mask` | Which standard groups to set (`BIT0=SAS, BIT1=RCS, BIT2=GEAR, BIT3=BRAKES, BIT4=LIGHTS`) |
| `52` | `u32` | `toggle_values` | Desired on/off value for bits set in `toggle_mask` |
| `56` | `u32` | `custom_ag_mask` | Which Custom01–Custom10 action groups to set (`BIT0..BIT9`) |
| `60` | `u32` | `custom_ag_values` | Desired on/off value for bits set in `custom_ag_mask` |
| `64` | `Quatd` | `cooked_target_eci` | Target attitude (`VesselBody` → `BodyInertial`) when `COOKED_STEERING` is set |
| `96` | `f32` | `cooked_max_stopping_time` | Steering tuning parameter (`0.0` = default `2.0 s`) |
| `100` | `u32` | `cooked_flags` | `BIT0=LOCK_ROLL` (`0` = roll-free pointing) |
| `104` | `u32` | `sas_mode` | `0=UNCHANGED, 1=STABILITY_ASSIST, 2=PROGRADE, 3=RETROGRADE, 4=NORMAL, 5=ANTINORMAL, 6=RADIAL_OUT, 7=RADIAL_IN, 8=TARGET, 9=ANTITARGET, 10=MANEUVER` |
| `108` | `u32` | `_pad0` | Explicit padding (must be `0`) |

**Total size:** `112` bytes (`112 % 8 == 0`, zero implicit padding).

### 4.4 Auxiliary Query Structs (Exact `#[repr(C)]` Layouts)

```c
// PartInfo — Size: 56 bytes, Align: 8
typedef struct PartInfo {
    double mass_kg;        // offset 0  (wet mass)
    double dry_mass_kg;    // offset 8
    double temp_k;         // offset 16
    double max_temp_k;     // offset 24
    uint64_t flight_id;    // offset 32 (KSP part.flightID, non-owning ID)
    int32_t stage;         // offset 40 (inverseStage)
    int32_t decouple_stage;// offset 44
    uint32_t flags;        // offset 48 (BIT0=IS_ENGINE, BIT1=IS_FLAMED_OUT, BIT2=IS_DOCKING_PORT, BIT3=IS_ROOT)
    uint32_t _pad0;        // offset 52
} PartInfo;

// BodyInfo — Size: 56 bytes, Align: 8
typedef struct BodyInfo {
    double mu;               // offset 0  (m^3/s^2)
    double radius_m;         // offset 8
    double atm_height_m;     // offset 16 (0 if airless)
    double rotation_period_s;// offset 24
    double soi_radius_m;     // offset 32 (Inf for Sun)
    int32_t body_id;         // offset 40 (FlightGlobals.Bodies index)
    int32_t parent_body_id;  // offset 44 (-1 for Sun)
    uint32_t flags;          // offset 48 (BIT0=HAS_ATM, BIT1=HAS_OCEAN, BIT2=TIDALLY_LOCKED)
    uint32_t _pad0;          // offset 52
} BodyInfo;

// OrbitPatchInfo — Size: 88 bytes, Align: 8
typedef struct OrbitPatchInfo {
    double apoapsis_m;       // offset 0
    double periapsis_m;      // offset 8
    double semi_major_axis_m;// offset 16
    double eccentricity;     // offset 24
    double inclination_rad;  // offset 32
    double lan_rad;          // offset 40
    double arg_pe_rad;       // offset 48
    double start_ut;         // offset 56
    double end_ut;           // offset 64
    int32_t body_id;         // offset 72
    uint32_t end_transition; // offset 76 (0=FINAL, 1=ENCOUNTER, 2=ESCAPE, 3=IMPACT, 4=MANEUVER)
    uint64_t _reserved;      // offset 80
} OrbitPatchInfo;

// VesselBounds — Size: 48 bytes, Align: 8 (in VesselBody FRD, relative to CoM)
typedef struct VesselBounds {
    Vec3d min_frd;           // offset 0
    Vec3d max_frd;           // offset 24
} VesselBounds;

// GuiEvent — Size: 24 bytes, Align: 8
typedef struct GuiEvent {
    uint64_t widget_h;       // offset 0
    double value_f64;        // offset 8
    uint32_t event_type;     // offset 16 (0=CLICK, 1=VALUE_CHANGED, 2=TEXT_SUBMIT, 3=WINDOW_CLOSED)
    uint32_t text_len;       // offset 20 (call host_gui_widget_get_text to read UTF-8)
} GuiEvent;
```

---

## 5. Host Import Functions (`env` Module)

All host functions are imported from module `"env"`. Strings and byte slices are passed as `(ptr: u32, len: u32)`. Unless noted, slice-writing functions return bytes/items written (`>= 0`) or `ERR_BUFFER_TOO_SMALL (-4)` if capacity is insufficient.

### 5.1 Logging, HUD & Diagnostics
- `host_log(level: u32, ptr: u32, len: u32) -> i32` (`0=TRACE, 1=DEBUG, 2=INFO, 3=WARN, 4=ERROR`)
- `host_hud_text(ptr: u32, len: u32, duration_s: f32, style: u32, rgba: u32) -> i32`
- `host_set_status(ptr: u32, len: u32) -> i32` (sets the 1-line status string displayed on the compact Flight Strip)
- `host_fuel_remaining() -> u64` *(native fast path: handled directly inside `kwasm_native` via `caller.get_fuel()` without invoking `IKwasmHostDispatcher.Dispatch`)*

### 5.2 Handle Lifecycle
- `host_handle_release(handle: u64) -> i32`
- `host_handle_is_valid(handle: u64) -> i32` (`1` valid, `0` invalid)

### 5.3 Parts, Dynamic `PartModule` Reflection, Bounds & Resources
- `host_part_list(out_handles_ptr: u32, cap_count: u32) -> i32` (returns owned `Part` handles)
- `host_part_find_by_tag(tag_ptr: u32, tag_len: u32, out_handles_ptr: u32, cap_count: u32) -> i32`
- `host_part_get_info(part_h: u64, out_info_ptr: u32) -> i32` (writes `PartInfo`)
- `host_part_make_reference(part_h: u64) -> i32` (`Control From Here`)
- `host_part_get_module(part_h: u64, name_ptr: u32, name_len: u32) -> u64` (returns owned `PartModule` handle or `0`)
- `host_module_get_field_f64(mod_h: u64, field_ptr: u32, field_len: u32, out_val_ptr: u32) -> i32`
- `host_module_set_field_f64(mod_h: u64, field_ptr: u32, field_len: u32, val: f64) -> i32`
- `host_module_get_field_str(mod_h: u64, field_ptr: u32, field_len: u32, out_ptr: u32, out_cap: u32) -> i32`
- `host_module_do_event(mod_h: u64, event_ptr: u32, event_len: u32) -> i32`
- `host_module_do_action(mod_h: u64, action_ptr: u32, action_len: u32, activate: u32) -> i32`
- `host_resource_query(scope: u32, scope_h: u64, res_name_ptr: u32, res_name_len: u32, out_amount_ptr: u32, out_max_ptr: u32) -> i32` (`scope: 0=VESSEL, 1=STAGE, 2=PART`)
- `host_vessel_get_bounds(out_bounds_ptr: u32) -> i32` (writes `VesselBounds`)

### 5.4 Bodies, Terrain, Orbits, Conic Patches, Timewarp & Maneuver Nodes
*(Note: In Career mode, `host_orbit_get_patch_*` and `host_node_*` guard `vessel.patchedConicSolver != null` and `GameVariables.Instance.UnlockedFlightPlanning`, returning `ERR_UNSUPPORTED` with a clear diagnostic before Tracking Station / Mission Control Level 2 are unlocked.)*
- `host_body_current() -> u64` (returns owned `Body` handle)
- `host_body_find(name_ptr: u32, name_len: u32) -> u64`
- `host_body_get_info(body_h: u64, out_info_ptr: u32) -> i32` (writes `BodyInfo`)
- `host_body_terrain_altitude(body_h: u64, lat_rad: f64, lon_rad: f64, out_alt_ptr: u32) -> i32`
- `host_orbit_predict_pos_vel(target_h: u64, ut: f64, out_pos_ptr: u32, out_vel_ptr: u32) -> i32` (`target_h == 0` = active vessel; returns `BodyInertial` vectors)
- `host_orbit_get_patch_count(target_h: u64) -> i32`
- `host_orbit_get_patch_info(target_h: u64, patch_idx: u32, out_patch_ptr: u32) -> i32` (writes `OrbitPatchInfo`)
- `host_node_create(ut: f64, radial: f64, normal: f64, prograde: f64) -> u64`
- `host_node_update(node_h: u64, ut: f64, radial: f64, normal: f64, prograde: f64) -> i32`
- `host_node_remove(node_h: u64) -> i32`
- `host_node_get_next() -> u64` (returns owned `ManeuverNode` handle or `0`)
- `host_node_get_burn_vector(node_h: u64, out_vec_ptr: u32, out_ut_ptr: u32) -> i32` (`BodyInertial` Δv vector)
- `host_warp_set_rate(rate_index: u32, physics_warp: u32) -> i32`
- `host_warp_to(target_ut: f64) -> i32`
- `host_warp_cancel() -> i32`
- `host_warp_get_status(out_rate_ptr: u32, out_is_physics_ptr: u32) -> i32`

### 5.5 Targets, Nearby Vessels & Docking Ports
- `host_target_current() -> u64` (returns owned target handle or `0`)
- `host_target_set(handle: u64) -> i32` (`Body`, `Vessel`, or docking-port `Part` handle)
- `host_target_clear() -> i32`
- `host_vessel_list(max_range_m: f64, out_handles_ptr: u32, cap_count: u32) -> i32`
- `host_docking_port_get_facing(part_h: u64, out_pos_eci_ptr: u32, out_dir_eci_ptr: u32, out_state_ptr: u32) -> i32`

### 5.6 3D Vector Drawing (`VECDRAW`)
- `host_vecdraw_create(frame: u32, start_ptr: u32, vec_ptr: u32, rgba: u32, width: f32, label_ptr: u32, label_len: u32) -> u64`
  - `frame`: `0=BODY_INERTIAL_VESSEL_ORIGIN` (start offset from vessel CoM in ECI), `1=BODY_INERTIAL_BODY_ORIGIN`, `2=TOPOCENTRIC_ENU`
- `host_vecdraw_update(vd_h: u64, frame: u32, start_ptr: u32, vec_ptr: u32, rgba: u32, visible: u32) -> i32`
- `host_vecdraw_destroy(vd_h: u64) -> i32`

### 5.7 Virtual Flash & Archive Storage
- `host_fs_read(vol: u32, path_ptr: u32, path_len: u32, out_ptr: u32, out_cap: u32) -> i32` (`vol: 0=FLASH, 1=ARCHIVE`)
- `host_fs_write(vol: u32, path_ptr: u32, path_len: u32, data_ptr: u32, data_len: u32) -> i32`
- `host_fs_delete(vol: u32, path_ptr: u32, path_len: u32) -> i32`
- `host_fs_list(vol: u32, out_json_ptr: u32, out_cap: u32) -> i32`

### 5.8 Inter-CPU Messaging (IPC) & AddOn Bridge
- `host_ipc_send(target_tag_ptr: u32, target_tag_len: u32, channel: u32, data_ptr: u32, data_len: u32) -> i32`
- `host_ipc_recv(out_sender_ptr: u32, out_sender_cap: u32, out_sender_len_ptr: u32, out_channel_ptr: u32, out_data_ptr: u32, out_data_cap: u32) -> i32` (returns data bytes written, `0` if queue empty, or `< 0` error)
- `host_addon_call(addon_id: u32, op_id: u32, in_ptr: u32, in_len: u32, out_ptr: u32, out_cap: u32) -> i32`

### 5.9 Stretch Goal: Retained-Mode Custom GUI & Live Telemetry Plots
- `host_gui_window_create(title_ptr: u32, title_len: u32, width: f32, height: f32) -> u64`
- `host_gui_widget_add(parent_h: u64, widget_type: u32, label_ptr: u32, label_len: u32, min_val: f64, max_val: f64, init_val: f64) -> u64`
  - `widget_type`: `0=LABEL, 1=BUTTON, 2=SLIDER, 3=TOGGLE, 4=TEXT_INPUT, 5=HGROUP, 6=VGROUP`
- `host_gui_widget_set_text(widget_h: u64, ptr: u32, len: u32) -> i32`
- `host_gui_widget_get_text(widget_h: u64, out_ptr: u32, out_cap: u32) -> i32`
- `host_gui_widget_set_f64(widget_h: u64, val: f64) -> i32`
- `host_gui_poll_events(window_h: u64, out_events_ptr: u32, cap_count: u32) -> i32` (`window_h == 0` drains all windows; non-zero drains only that window; writes `GuiEvent` array)
- `host_plot_create(parent_h: u64, title_ptr: u32, title_len: u32, capacity: u32, y_min: f64, y_max: f64, auto_scale: u32) -> u64`
- `host_plot_push_sample(plot_h: u64, series_idx: u32, x: f64, y: f64) -> i32`
- `host_plot_clear(plot_h: u64) -> i32`

---

## 6. Native `kwasm_native.dll` C FFI Surface (C# ↔ Rust)

All exports use `CallingConvention.Cdecl`, wrap execution in `std::panic::catch_unwind`, and enforce single-threaded non-reentrancy on `KwasmInstance*` (returning `KWASM_REENTRANT` if violated).

```c
// Opaque handles
typedef struct KwasmEngine   KwasmEngine;
typedef struct KwasmModule   KwasmModule;
typedef struct KwasmInstance KwasmInstance;
typedef struct KwasmCaller   KwasmCaller; // Transient; valid ONLY inside host import callbacks

// Host import dispatch callback (single unified dispatcher keeps C#↔Rust table small and ABI-stable!)
// Returns i64 (host imports returning i32 sign-extend; u64 handles cast directly).
typedef int64_t (*KwasmHostDispatchFn)(
    KwasmCaller* caller,
    void*        user_data,
    uint32_t     import_id,
    const uint64_t* args,
    uint32_t     arg_count
);

typedef struct KwasmHostCallbacks {
    uint32_t             struct_size;   // offset 0
    uint32_t             _pad0;         // offset 4
    KwasmHostDispatchFn  dispatch;      // offset 8 (static pinned C# delegate)
} KwasmHostCallbacks;

// Transient Caller Memory Accessors (safe across memory.grow; bounds-checked!)
int32_t        kwasm_caller_mem_read(KwasmCaller* caller, uint32_t guest_ptr, uint8_t* dst, size_t len);
int32_t        kwasm_caller_mem_write(KwasmCaller* caller, uint32_t guest_ptr, const uint8_t* src, size_t len);

// Engine & Module
KwasmEngine*   kwasm_engine_new(void);
void           kwasm_engine_free(KwasmEngine* engine);
KwasmModule*   kwasm_module_compile(KwasmEngine* engine, const uint8_t* wasm_bytes, size_t len, char* err_buf, size_t err_cap);
void           kwasm_module_free(KwasmModule* module);

// Instance (one per ModuleKFSWCore; user_data is a GCHandle freed AFTER kwasm_instance_free)
KwasmInstance* kwasm_instance_new(KwasmEngine* engine, const KwasmModule* module, const KwasmHostCallbacks* callbacks, void* user_data, size_t max_memory_bytes, char* err_buf, size_t err_cap);
void           kwasm_instance_free(KwasmInstance* inst);

// 50 Hz Hot Path (single P/Invoke crossing!)
int32_t        kwasm_tick(KwasmInstance* inst, const TelemetryFrame* tlm, ControlCommand* cmd, uint64_t fuel_budget, uint64_t* out_fuel_consumed, char* err_buf, size_t err_cap);

// Lifecycle, Commands & Persistence (all return KwasmStatus and populate err_buf on failure)
int32_t        kwasm_init(KwasmInstance* inst, uint64_t fuel_budget, uint64_t* out_fuel_consumed, char* err_buf, size_t err_cap);
int32_t        kwasm_get_command_manifest(KwasmInstance* inst, uint8_t* out_buf, size_t out_cap, uint64_t fuel_budget, char* err_buf, size_t err_cap);
int32_t        kwasm_on_command(KwasmInstance* inst, const uint8_t* cmd, size_t cmd_len, uint8_t* resp_buf, size_t resp_cap, uint64_t fuel_budget, uint64_t* out_fuel_consumed, char* err_buf, size_t err_cap);
int32_t        kwasm_on_abort(KwasmInstance* inst, const uint8_t* reason, size_t reason_len, uint64_t fuel_budget, uint64_t* out_fuel_consumed, char* err_buf, size_t err_cap);
int32_t        kwasm_save_state(KwasmInstance* inst, uint8_t* out_buf, size_t out_cap, uint32_t* out_schema_ver, uint64_t fuel_budget, char* err_buf, size_t err_cap);
int32_t        kwasm_load_state(KwasmInstance* inst, const uint8_t* buf, size_t len, uint32_t schema_ver, uint64_t fuel_budget, char* err_buf, size_t err_cap);
```
