# C, C++, & Zig (`kWASM` ABI Overview)

While **`kRust`** is the flagship Flight Software SDK for `kFSW`, the underlying **`kWASM` Binary ABI (`v1.0`)** is a strictly flat `extern "C"` / `#[repr(C)]` WebAssembly interface targeting 32-bit little-endian linear memory (`wasm32`). Any language capable of emitting freestanding WebAssembly — including **C**, **C++**, **Zig**, or raw `#![no_std]` **Rust** — can fly rockets in KSP 1.12.5 by exporting a handful of C-ABI functions and importing host functions from the `"env"` module.

> For every exact byte offset, flag bitmask, and C FFI signature, see the authoritative specification: [`docs/KWASM_ABI.md`](https://github.com/dmuraco3/kFSW/blob/main/docs/KWASM_ABI.md).

---

## Runtime Sandbox & Execution Guarantees

Every `ModuleKFSWCore` part owns an isolated WebAssembly instance hosted by `kwasm_native`, a Rust `cdylib` (`kwasm_native.dll` on Windows, `libkwasm_native.so` on Linux, `libkwasm_native.dylib` on macOS `x86_64`) placed inside `GameData/kFSW/Plugins/PluginData/x86_64/` so KSP's `AssemblyLoader` never attempts to inspect unmanaged binaries.

```text
+-------------------------------------------------------------------------+
| KSP 1.12.5 Process (Unity 2019.4 / Mono / .NET Framework 4.7.2)         |
|                                                                         |
|  +------------------+    50 Hz FixedUpdate     +---------------------+  |
|  |     kFSW.dll     | -----------------------> |      kWASM.dll      |  |
|  |  PartModule,     |  TelemetryFrame (416 B)  |  SafeHandle,        |  |
|  |  Handle Table,   | <----------------------- |  LoadLibraryW/dlopen|  |
|  |  Steering & UI   |  ControlCommand (112 B)  |  Zero-GC Marshaling |  |
|  +------------------+                          +----------+----------+  |
|                                                           |             |
|                                        1 Cdecl P/Invoke   |             |
|                                        per 50 Hz tick     v             |
|  +-------------------------------------------------------------------+  |
|  | kwasm_native (wasmi 2.0.6 Register-Machine Interpreter)           |  |
|  | - std::panic::catch_unwind FFI boundary + non-reentrancy guard    |  |
|  | - Deterministic CPU cycle metering (16 MiB RAM, 16,384 table cap) |  |
|  +--------------------------------+----------------------------------+  |
|                                   |                                     |
|                                   v                                     |
|  +-------------------------------------------------------------------+  |
|  | Guest Flight Software (.wasm — C, C++, Zig, or Rust)              |  |
|  | Exports: kfsw_abi_version, kfsw_alloc/free, kfsw_init, kfsw_tick  |  |
|  | Imports: "env".host_* (logging, handles, FS, IPC, GUI)            |  |
|  +-------------------------------------------------------------------+  |
+-------------------------------------------------------------------------+
```

Key sandbox invariants enforced by `kwasm_native`:

| Guarantee | Configuration / Behavior |
| :--- | :--- |
| **Interpreter Engine** | **`wasmi 2.0.6`** pure register-machine interpreter — zero JIT, zero `RWX` pages, zero VEH / `SIGSEGV` guard-page collisions with Unity 2019.4 Mono. |
| **Linear Memory Cap** | **16 MiB** default max (`256` WASM pages of 64 KiB, enforced via `StoreLimitsBuilder`; `memory.grow` past the cap traps cleanly). |
| **Table & Module Limits** | **16,384** table elements (`DEFAULT_TABLE_ELEMENTS`), 1 linear memory, max 10,000 functions, 100 tables, and 1,000 globals (`EnforcedLimits::strict()`). |
| **Deterministic Cycle Metering** | Every WASM instruction deducts CPU cycles (`100,000` / `500,000` / `2,000,000` default/max `cyclesPerTick` at 50 Hz across Tiers 1–3; `1,000,000` cycles on init/alloc; `500,000` emergency cycles on abort/save). Infinite loops trap deterministically without stalling Unity's `FixedUpdate()` thread (mapped to internal status `KwasmStatus::OutOfFuel` / `KWASM_OUT_OF_FUEL = -100`). |
| **Crash & Reentrancy Isolation** | Every native FFI boundary runs inside `std::panic::catch_unwind`, every C# callback runs inside `try/catch`, and an atomic `in_call` flag rejects re-entrant calls (`KWASM_REENTRANT = -103`). |
| **`memory.grow` Pointer Safety** | On `LOAD`, `kwasm_native` calls `kfsw_alloc` once to reserve fixed guest offsets (`u32`): `tlm_ptr` (`416` B), `cmd_ptr` (`112` B), `schema_ptr` (`8` B), and `scratch_ptr` (`262,144` B = 256 KiB). Host imports read/write guest memory strictly through `kwasm_caller_mem_read` / `kwasm_caller_mem_write`, so `memory.grow` can never cause use-after-free. |

---

## Guest Exports (`Required` vs `Optional`)

`kwasm_native` validates every exported symbol before calling the module's start section or `kfsw_init`.

| Export | WASM Signature | Required | Semantics |
| :--- | :--- | :---: | :--- |
| `memory` | 32-bit Linear Memory | **Yes** | Guest heap, stack, and static data. |
| `kfsw_abi_version` | `() -> u32` | **Yes** | Must return `0x0001_0000` (`v1.0`). Major version mismatches are rejected on `LOAD`. |
| `kfsw_alloc` | `(size: u32, align: u32) -> u32` | **Yes** | Allocates `size` bytes aligned to `align`. Return `0` on OOM. |
| `kfsw_free` | `(ptr: u32, size: u32, align: u32) -> ()` | **Yes** | Frees an allocation previously returned by `kfsw_alloc` (may be a no-op for bump allocators). |
| `kfsw_init` | `() -> i32` | **Yes** | Called once on fresh `LOAD` / `REBOOT` (when no saved state is restored). Return `0` on success. |
| `kfsw_tick` | `(tlm_ptr: u32, cmd_ptr: u32) -> i32` | **Yes** | Called at 50 Hz `FixedUpdate`. `tlm_ptr` points to a read-only `TelemetryFrame` (`416` B). `cmd_ptr` points to a **zero-initialized** `ControlCommand` (`112` B, fail-safe). |
| `kfsw_on_command` | `(cmd_ptr: u32, cmd_len: u32, resp_ptr: u32, resp_cap: u32) -> i32` | No | Layer 2 custom terminal command handler. Write UTF-8 reply to `resp_ptr` and return bytes written (`>= 0`) or a negative `ERR_*` code. |
| `kfsw_get_command_manifest` | `(buf_ptr: u32, buf_cap: u32) -> i32` | No | Writes a UTF-8 JSON array of commands (`[{"name":...,"summary":...,"args":...}]`) for `HELP` and tab-completion. Return `-4` (`ERR_BUFFER_TOO_SMALL`) if `buf_cap` is too small. |
| `kfsw_on_abort` | `(reason_ptr: u32, reason_len: u32) -> i32` | No | Invoked on `ABORT` with a 500,000-cycle emergency budget. Return `1` (`ABORT_HANDLED`) if guest handles abort guidance, or `0` (`ABORT_UNHANDLED`) for stock KSP abort fallback. |
| `kfsw_save_state` | `(buf_ptr: u32, buf_cap: u32, out_schema_ver_ptr: u32) -> i32` | No | Serializes guest state into `buf_ptr`, writes `u32` schema version to `out_schema_ver_ptr`, and returns bytes written (`>= 0`). |
| `kfsw_load_state` | `(buf_ptr: u32, buf_len: u32, schema_ver: u32) -> i32` | No | Restores guest state on quickload or `RELOAD --keep-state`. Returning `< 0` causes the host to fall back to `kfsw_init()`. |

> **Scratch Buffer Layout:** For `kfsw_on_command`, the host partitions the 256 KiB scratch allocation into `[0 .. 4096)` for the input command string and `[4096 .. 262144)` for the output response buffer.

---

## Core ABI Struct Sizes & Layouts

Every ABI struct is `align(8)` with explicit padding fields and **zero implicit compiler padding**, matching C# `[StructLayout(LayoutKind.Sequential)]` byte-for-byte.

### Primitive & 50 Hz Hot-Path Structs

| Struct | Size (Bytes) | Align | Key Fields & Offsets |
| :--- | :---: | :---: | :--- |
| `Vec3d` | `24` | `8` | `double x` (`0`), `double y` (`8`), `double z` (`16`) |
| `Quatd` | `32` | `8` | Active Hamilton `(x, y, z, w)`: `x` (`0`), `y` (`8`), `z` (`16`), `w` (`24`) |
| `TelemetryFrame` | **`416`** | `8` | `struct_size` (`0`, always `416`), `tick_count` (`4`), `ut` (`8`), `met` (`16`), `dt` (`24`), `pos_eci` (`32`), `vel_eci` (`56`), `vel_srf` (`80`), `attitude_eci` (`104`), `ang_vel_body` (`136`), `altitude_asl` (`160`), `altitude_radar` (`168`), `latitude` (`176`), `longitude` (`184`), `apoapsis` (`192`), `periapsis` (`200`), `mass` (`272`), `max_thrust` (`280`), `current_thrust` (`288`), `body_mu` (`336`), `body_radius` (`344`), `electric_charge` (`352`), `commnet_signal` (`368`), `main_body_id` (`376`), `target_type` (`380`), `body_rot_angle` (`384`), `current_stage` (`392`), `situation` (`396`), `flags` (`400`), `action_groups` (`404`), `steering_error_rad` (`408`) |
| `ControlCommand` | **`112`** | `8` | `struct_size` (`0`, always `112`), `mode_flags` (`4`), `pitch` (`8`), `yaw` (`12`), `roll` (`16`), `throttle` (`20`), `translate_x` (`24`), `translate_y` (`28`), `translate_z` (`32`), `wheel_throttle` (`36`), `wheel_steer` (`40`), `discrete_triggers` (`44`), `toggle_mask` (`48`), `toggle_values` (`52`), `custom_ag_mask` (`56`), `custom_ag_values` (`60`), `cooked_target_eci` (`64`), `cooked_max_stopping_time` (`96`), `cooked_flags` (`100`), `sas_mode` (`104`), `_pad0` (`108`) |

### Auxiliary World & GUI Query Structs

| Struct | Size (Bytes) | Align | Purpose |
| :--- | :---: | :---: | :--- |
| `PartInfo` | `56` | `8` | Wet/dry mass, temperatures, `flight_id`, `stage`, `decouple_stage`, flags (`IS_ENGINE`, `IS_FLAMED_OUT`, `IS_DOCKING_PORT`, `IS_ROOT`). |
| `BodyInfo` | `56` | `8` | `mu`, `radius_m`, `atm_height_m`, `rotation_period_s`, `soi_radius_m`, `body_id`, `parent_body_id`, atmosphere/ocean/tidal flags. |
| `OrbitPatchInfo` | `88` | `8` | Conic patch orbital elements, `start_ut`, `end_ut`, `body_id`, and `end_transition` (`FINAL`, `ENCOUNTER`, `ESCAPE`, `IMPACT`, `MANEUVER`). |
| `VesselBounds` | `48` | `8` | `min_frd` (`Vec3d`) and `max_frd` (`Vec3d`) bounding box in `VesselBody` FRD relative to CoM. |
| `GuiEvent` | `24` | `8` | `widget_h`, `value_f64`, `event_type` (`CLICK`, `VALUE_CHANGED`, `TEXT_SUBMIT`, `WINDOW_CLOSED`), `text_len`. |

> **Generational Handles (`u64`):** `TelemetryFrame` contains **no handles** so 50 Hz ticks never leak host objects. All world queries return opaque 64-bit generational handles (`bits 0..31` = slot index, `bits 32..63` = generation counter; `0` = `INVALID_HANDLE`). Release every non-zero handle via `host_handle_release(handle)` when done.

---

## Key `"env"` Host Import Families

All 58 host functions are imported from the WASM module `"env"`. Strings and byte buffers are passed as `(ptr: u32, len: u32)` into guest linear memory. Fallible functions return `>= 0` on success (or byte/item count) and `< 0` on error (`-1` `ERR_INVALID_ARG`, `-2` `ERR_INVALID_HANDLE`, `-3` `ERR_NOT_FOUND`, `-4` `ERR_BUFFER_TOO_SMALL`, `-5` `ERR_NO_COMMNET`, `-6` `ERR_STORAGE_FULL`, `-7` `ERR_UNSUPPORTED`, `-8` `ERR_PERMISSION_DENIED`, `-9` `ERR_INTERNAL`, `-10` `ERR_CAPABILITY_UNSUPPORTED`).

| Family | Host Imports | Summary |
| :--- | :--- | :--- |
| **Logging, HUD & Cycles** | `host_log`, `host_hud_text`, `host_set_status`, `host_fuel_remaining` | Terminal logging, screen HUD banners, 1-line Flight Strip status, and remaining CPU cycles in the active call. *(Note: `host_fuel_remaining` is the internal M1 ABI symbol name for querying remaining CPU cycles; it executes natively inside `kwasm_native` without entering C#.)* |
| **Handle Lifecycle** | `host_handle_release`, `host_handle_is_valid` | Explicitly release or validate `u64` generational handles. |
| **M5 World: Parts & Reflection** | `host_part_list`, `host_part_find_by_tag`, `host_part_get_info`, `host_part_make_reference`, `host_part_get_module`, `host_module_get_field_f64`, `host_module_set_field_f64`, `host_module_get_field_str`, `host_module_do_event`, `host_module_do_action`, `host_resource_query`, `host_vessel_get_bounds` | Query parts, tag lookups, `Control From Here`, dynamic `PartModule` fields/events/actions, resource scopes (`VESSEL`, `STAGE`, `PART`), and FRD bounding boxes. |
| **M5 World: Orbits, Bodies & Warp** | `host_body_current`, `host_body_find`, `host_body_get_info`, `host_body_terrain_altitude`, `host_orbit_predict_pos_vel`, `host_orbit_get_patch_count`, `host_orbit_get_patch_info`, `host_node_*` (5 fns), `host_warp_*` (4 fns) | Celestial bodies, terrain height, future orbital state vectors, conic-patch encounters, maneuver nodes, and automated timewarp. |
| **M5 World: Targets & `VECDRAW`** | `host_target_current`, `host_target_set`, `host_target_clear`, `host_vessel_list`, `host_docking_port_get_facing`, `host_vecdraw_create`, `host_vecdraw_update`, `host_vecdraw_destroy` | Target selection, physics-range vessels, docking-port alignment, and 3D `LineRenderer` debug vectors. |
| **M6/M7 Storage, IPC & AddOns** | `host_fs_read`, `host_fs_write`, `host_fs_delete`, `host_fs_list`, `host_ipc_send`, `host_ipc_recv`, `host_addon_call` | Per-CPU `Flash` (`vol=0`) and host `Archive` (`vol=1`, CommNet-gated when enabled) I/O, wired/radio inter-CPU messaging (`cpuTag` + `channel`), and third-party mod extension bridge (`host_addon_call`). |
| **M8 Custom GUI & Plots** | `host_gui_window_create`, `host_gui_widget_add`, `host_gui_widget_set_text`, `host_gui_widget_get_text`, `host_gui_widget_set_f64`, `host_gui_poll_events`, `host_plot_create`, `host_plot_push_sample`, `host_plot_clear` | Retained-mode custom IMGUI widget trees and 10–20 Hz `Texture2D` ring-buffer plots. |

---

## Minimal C & Zig Skeletons

### C (`clang --target=wasm32`)

```c
#include <stdint.h>
#include <stddef.h>

#define KFSW_ABI_V1 0x00010000u
#define TLM_SIZE    416u
#define CMD_SIZE    112u
#define MODE_THROTTLE (1u << 2)
#define LOG_INFO    2u

#define ENV_IMPORT(name) __attribute__((import_module("env"), import_name(name)))
#define WASM_EXPORT      __attribute__((visibility("default")))

ENV_IMPORT("host_log")            extern int32_t  host_log(uint32_t level, uint32_t ptr, uint32_t len);
ENV_IMPORT("host_set_status")     extern int32_t  host_set_status(uint32_t ptr, uint32_t len);
ENV_IMPORT("host_fuel_remaining") extern uint64_t host_fuel_remaining(void); // internal ABI name for CPU cycles

typedef struct { double x, y, z; } Vec3d;
typedef struct { double x, y, z, w; } Quatd;

typedef struct {
    uint32_t struct_size;
    uint32_t tick_count;
    double ut, met, dt;
    Vec3d pos_eci, vel_eci, vel_srf;
    Quatd attitude_eci;
    Vec3d ang_vel_body;
    double altitude_asl, altitude_radar, latitude, longitude;
    double apoapsis, periapsis, time_to_ap, time_to_pe;
    double inclination, eccentricity, semi_major_axis, lan, arg_pe, true_anomaly;
    double mass, max_thrust, current_thrust, isp;
    double dynamic_pressure, static_pressure, atm_density, mach;
    double body_mu, body_radius, electric_charge, electric_charge_max, commnet_signal;
    int32_t main_body_id;
    uint32_t target_type;
    double body_rot_angle;
    int32_t current_stage;
    uint32_t situation, flags, action_groups;
    double steering_error_rad;
} TelemetryFrame;

typedef struct {
    uint32_t struct_size, mode_flags;
    float pitch, yaw, roll, throttle;
    float translate_x, translate_y, translate_z;
    float wheel_throttle, wheel_steer;
    uint32_t discrete_triggers, toggle_mask, toggle_values;
    uint32_t custom_ag_mask, custom_ag_values;
    Quatd cooked_target_eci;
    float cooked_max_stopping_time;
    uint32_t cooked_flags, sas_mode, _pad0;
} ControlCommand;

_Static_assert(sizeof(TelemetryFrame) == TLM_SIZE, "TelemetryFrame size mismatch");
_Static_assert(sizeof(ControlCommand) == CMD_SIZE, "ControlCommand size mismatch");

static uint8_t heap[512 * 1024] __attribute__((aligned(16)));
static size_t heap_off = 0;

WASM_EXPORT uint32_t kfsw_abi_version(void) { return KFSW_ABI_V1; }

WASM_EXPORT uint32_t kfsw_alloc(uint32_t size, uint32_t align) {
    size_t a = align ? align : 1u;
    if ((a & (a - 1u)) != 0) return 0;
    size_t base = (uintptr_t)heap;
    size_t pad = (a - ((base + heap_off) % a)) % a;
    if (pad > sizeof(heap) - heap_off) return 0;
    if (size > sizeof(heap) - (heap_off + pad)) return 0;
    size_t addr = base + heap_off + pad;
    heap_off += pad + size;
    return (uint32_t)addr;
}

WASM_EXPORT void kfsw_free(uint32_t ptr, uint32_t size, uint32_t align) {
    (void)ptr; (void)size; (void)align;
}

WASM_EXPORT int32_t kfsw_init(void) {
    static const char msg[] = "C flight software ready";
    host_log(LOG_INFO, (uint32_t)(uintptr_t)msg, sizeof(msg) - 1);
    host_set_status((uint32_t)(uintptr_t)msg, sizeof(msg) - 1);
    return 0;
}

WASM_EXPORT int32_t kfsw_tick(uint32_t tlm_ptr, uint32_t cmd_ptr) {
    const TelemetryFrame *tlm = (const TelemetryFrame *)(uintptr_t)tlm_ptr;
    ControlCommand *cmd = (ControlCommand *)(uintptr_t)cmd_ptr;
    if (!tlm || !cmd || tlm->struct_size != TLM_SIZE || cmd->struct_size != CMD_SIZE) {
        return -1;
    }
    if (tlm->altitude_asl < 1000.0) {
        cmd->mode_flags |= MODE_THROTTLE;
        cmd->throttle = 1.0f;
    }
    (void)host_fuel_remaining(); // query remaining CPU cycles if needed
    return 0;
}
```

Compile to freestanding `wasm32`:

```bash
clang --target=wasm32 -O2 -nostdlib \
  -Wl,--no-entry -Wl,--export-dynamic -Wl,--allow-undefined \
  -o flight.wasm main.c
```

### Zig (`zig build-exe -target wasm32-freestanding`)

```zig
const std = @import("std");

const KFSW_ABI_V1: u32 = 0x0001_0000;
const TLM_SIZE: u32 = 416;
const CMD_SIZE: u32 = 112;
const MODE_THROTTLE: u32 = 1 << 2;

extern "env" fn host_log(level: u32, ptr: u32, len: u32) i32;
extern "env" fn host_set_status(ptr: u32, len: u32) i32;
extern "env" fn host_fuel_remaining() u64; // internal ABI name for CPU cycles

const Vec3d = extern struct { x: f64, y: f64, z: f64 };
const Quatd = extern struct { x: f64, y: f64, z: f64, w: f64 };

const TelemetryFrame = extern struct {
    struct_size: u32,
    tick_count: u32,
    ut: f64,
    met: f64,
    dt: f64,
    pos_eci: Vec3d,
    vel_eci: Vec3d,
    vel_srf: Vec3d,
    attitude_eci: Quatd,
    ang_vel_body: Vec3d,
    altitude_asl: f64,
    altitude_radar: f64,
    latitude: f64,
    longitude: f64,
    apoapsis: f64,
    periapsis: f64,
    time_to_ap: f64,
    time_to_pe: f64,
    inclination: f64,
    eccentricity: f64,
    semi_major_axis: f64,
    lan: f64,
    arg_pe: f64,
    true_anomaly: f64,
    mass: f64,
    max_thrust: f64,
    current_thrust: f64,
    isp: f64,
    dynamic_pressure: f64,
    static_pressure: f64,
    atm_density: f64,
    mach: f64,
    body_mu: f64,
    body_radius: f64,
    electric_charge: f64,
    electric_charge_max: f64,
    commnet_signal: f64,
    main_body_id: i32,
    target_type: u32,
    body_rot_angle: f64,
    current_stage: i32,
    situation: u32,
    flags: u32,
    action_groups: u32,
    steering_error_rad: f64,
};

const ControlCommand = extern struct {
    struct_size: u32,
    mode_flags: u32,
    pitch: f32,
    yaw: f32,
    roll: f32,
    throttle: f32,
    translate_x: f32,
    translate_y: f32,
    translate_z: f32,
    wheel_throttle: f32,
    wheel_steer: f32,
    discrete_triggers: u32,
    toggle_mask: u32,
    toggle_values: u32,
    custom_ag_mask: u32,
    custom_ag_values: u32,
    cooked_target_eci: Quatd,
    cooked_max_stopping_time: f32,
    cooked_flags: u32,
    sas_mode: u32,
    _pad0: u32,
};

comptime {
    std.debug.assert(@sizeOf(TelemetryFrame) == TLM_SIZE);
    std.debug.assert(@sizeOf(ControlCommand) == CMD_SIZE);
}

var heap: [512 * 1024]u8 align(16) = undefined;
var fba = std.heap.FixedBufferAllocator.init(&heap);

export fn kfsw_abi_version() u32 {
    return KFSW_ABI_V1;
}

export fn kfsw_alloc(size: u32, alignment: u32) u32 {
    const align_u = if (alignment == 0) 1 else alignment;
    if (!std.math.isPowerOfTwo(align_u)) return 0;
    // std.mem.Alignment.fromByteUnits requires Zig 0.14+
    const slice = fba.allocator().rawAlloc(size, std.mem.Alignment.fromByteUnits(align_u), @returnAddress()) orelse return 0;
    return @intFromPtr(slice);
}

export fn kfsw_free(_: u32, _: u32, _: u32) void {}

export fn kfsw_init() i32 {
    const msg = "Zig flight software ready";
    _ = host_log(2, @intFromPtr(msg.ptr), msg.len);
    _ = host_set_status(@intFromPtr(msg.ptr), msg.len);
    return 0;
}

export fn kfsw_tick(tlm_ptr: u32, cmd_ptr: u32) i32 {
    if (tlm_ptr == 0 or cmd_ptr == 0) return -1;
    const tlm: *const TelemetryFrame = @ptrFromInt(tlm_ptr);
    const cmd: *ControlCommand = @ptrFromInt(cmd_ptr);
    if (tlm.struct_size != TLM_SIZE or cmd.struct_size != CMD_SIZE) return -1;

    if (tlm.altitude_asl < 1000.0) {
        cmd.mode_flags |= MODE_THROTTLE;
        cmd.throttle = 1.0;
    }
    _ = host_fuel_remaining();
    return 0;
}
```

Compile with Zig:

```bash
zig build-exe main.zig -target wasm32-freestanding -O ReleaseSmall -fno-entry -rdynamic -femit-bin=flight.wasm
```

---

## Raw `#![no_std]` Rust Fixtures

If you want to inspect working, zero-dependency ABI guests in Rust without the `kRust` SDK, `src/kWASM.Tests/Fixtures/` includes three player-facing reference `#![no_std]` crates (among 7 total test fixtures, compiled to `.wasm` in `src/kWASM.Tests/Fixtures/bin/`):

- **`telemetry_hello`**: Minimal `#![no_std]` binary implementing every required and optional export (`kfsw_abi_version`, `kfsw_alloc`/`free`, `kfsw_init`, `kfsw_tick`, `kfsw_get_command_manifest`, `kfsw_on_command` for `ping`/`info`, `kfsw_on_abort`, `kfsw_save_state`, and `kfsw_load_state`).
- **`launchpad_sign_test`**: Raw `#![no_std]` fixture used to empirically verify FRD control signs (`pitch`, `yaw`, `roll`, RCS translation, and `throttle`) on the launchpad via Layer 2 commands (`test pitch`, `test yaw`, `test roll`, `test rcs`, `test throttle`, `stop`).
- **`infinite_loop_test`**: Deliberately commands full throttle (`MODE_THROTTLE`, `throttle = 1.0`) and enters an infinite loop inside `kfsw_tick`, proving deterministic `KWASM_OUT_OF_FUEL` cycle-limit trapping and host fail-safe command zeroing.
