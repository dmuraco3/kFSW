# Native Unit Testing (`cargo test`)

You do **not** need to boot KSP to verify your flight software. `krust` ships with `MockFlightContext` and `MockWorld`, allowing you to run full multi-tick ascent, staging, persistence, telecommand, Flash/IPC, and World API simulations directly under `cargo test` in milliseconds.

```text
+-------------------------------+       +------------------------------------+
|       On wasm32 (KSP)         |       |        Native cargo test           |
+-------------------------------+       +------------------------------------+
| FlightContext::new_wasm()     |       | MockFlightContext::new()           |
|   -> krust_sys host imports   |       |   -> MockState + MockWorld         |
|   -> real Vessel / Orbit / FS |       |   -> logs, hud_messages, status    |
|   -> real HandleTable         |       |   -> MockHandleTracker (leak check)|
+-------------------------------+       +------------------------------------+
```

---

## `MockFlightContext` Tour

`MockFlightContext` (`krust::MockFlightContext`, in `krust::prelude::*`) wraps an in-memory `FlightContext` and implements `Deref` / `DerefMut` to `FlightContext`, plus `Default`.

### Core Lifecycle & Observability

| Method | Signature | Purpose |
| :--- | :--- | :--- |
| `new` | `pub fn new() -> Self` | Creates a clean mock context with empty logs, Flash/Archive, IPC queues, and `MockWorld`. |
| `ctx` | `pub fn ctx(&mut self) -> &mut FlightContext` | Returns `&mut FlightContext` to pass directly into `init`, `tick`, `on_abort`, `restore`, or `handle_command`. |
| `logs` | `pub fn logs(&self) -> &[LogEntry]` | Returns all recorded `LogEntry { level: LogLevel, message: String }` items. |
| `last_log` | `pub fn last_log(&self) -> Option<&LogEntry>` | Convenience accessor for the most recent log entry. |
| `hud_messages` | `pub fn hud_messages(&self) -> &[HudMessage]` | Returns all `HudMessage { text, duration_s, style, rgba }` banners emitted via `ctx.hud(...)` / `ctx.hud_styled(...)`. |
| `status` | `pub fn status(&self) -> Option<&str>` | Returns the latest Flight Strip string written via `ctx.set_status(...)`. |
| `set_cycles_remaining` | `pub fn set_cycles_remaining(&mut self, cycles: u64)` | Configures the value returned by `ctx.cycles_remaining()`. |
| `clear` | `pub fn clear(&mut self)` | Clears logs, HUD messages, status, Flash/Archive files, and IPC inbox/outbox (leaves `MockWorld` intact). |

### Virtual Storage (`Fs`), IPC, and Handle Leak Tracking

| Method | Signature | Purpose |
| :--- | :--- | :--- |
| `seed_file` | `pub fn seed_file(&mut self, vol: Volume, path: &str, data: &[u8])` | Pre-populates a file in `Volume::Flash` or `Volume::Archive` (panics if `path` fails virtual path validation). |
| `mock_file` | `pub fn mock_file(&self, vol: Volume, path: &str) -> Option<&[u8]>` | Inspects raw bytes stored in `Volume::Flash` or `Volume::Archive`. |
| `push_mock_ipc` | `pub fn push_mock_ipc(&mut self, sender: &str, channel: u32, data: &[u8])` | Enqueues an incoming IPC message for `ctx.ipc().recv()` / `recv_into()`. Empty/whitespace `sender` defaults to `"cpu_mock"`. |
| `mock_ipc_outbox` | `pub fn mock_ipc_outbox(&self) -> &[(String, u32, Vec<u8>)]` | Inspects `(target_tag, channel, payload)` messages sent via `ctx.ipc().send(...)`. |
| `clear_mock_ipc_outbox` | `pub fn clear_mock_ipc_outbox(&mut self)` | Clears recorded outbound IPC messages. |
| `register_addon_handler` | `pub fn register_addon_handler(&mut self, addon_id: u32, handler: impl Fn(u32, &[u8], &mut [u8]) -> Result<usize, AbiError> + 'static)` | Registers a mock handler for `ctx.addon_call(addon_id, op_id, input, out)` (overwrites any previous handler for `addon_id`). |
| `unregister_addon_handler` | `pub fn unregister_addon_handler(&mut self, addon_id: u32) -> bool` | Removes the mock handler for `addon_id`, returning `true` if one was present. |
| `clear_addon_handlers` | `pub fn clear_addon_handlers(&mut self)` | Clears all registered mock addon handlers. |
| `live_handle_count` | `pub fn live_handle_count(&self) -> usize` | Returns the number of currently live RAII handles (`Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, `Target`). |
| `released_handles` | `pub fn released_handles(&self) -> Vec<u64>` | Returns the raw IDs of all handles released via `Drop` (or explicit destroy). |

### `MockWorld` & World Simulation Helpers

| Method | Signature | Purpose |
| :--- | :--- | :--- |
| `mock_world` | `pub fn mock_world(&self) -> &MockWorld` | Immutable access to simulated parts, bodies, orbit, nodes, warp calls, target, vessels, and vecdraws. |
| `mock_world_mut` | `pub fn mock_world_mut(&mut self) -> &mut MockWorld` | Mutable access to populate or mutate world fixtures. |
| `clear_world` | `pub fn clear_world(&mut self)` | Resets `MockWorld` to default and clears the mock handle tracker. |
| `FlightContext::mock_set_node_burn_vector` | `pub fn mock_set_node_burn_vector(&mut self, node: &ManeuverNode, dv_eci: Vec3d, ut: f64)` | Native-only helper (`#[cfg(not(target_arch = "wasm32"))]`) to set the predicted burn vector returned by `ctx.nodes().burn_vector(&node)`. |

---

## `MockWorld` API Reference

`MockWorld` (`krust::MockWorld`) models all M5 World APIs in memory:

### Methods on `MockWorld`

- `add_part(&mut self, part: MockPart) -> usize`
- `set_vessel_resource(&mut self, name: impl Into<String>, amount: f64, max: f64)`
- `set_stage_resource(&mut self, name: impl Into<String>, amount: f64, max: f64)`
- `set_vessel_bounds(&mut self, min_frd: Vec3d, max_frd: Vec3d)`
- `add_body(&mut self, body: MockBody) -> usize` (the first body added becomes `current_body_index` automatically)
- `set_current_body(&mut self, name: &str) -> bool`
- `set_vessel_orbit(&mut self, pos_eci: Vec3d, vel_eci: Vec3d)`
- `set_vessel_orbit_predictor(&mut self, f: impl Fn(f64) -> OrbitState + 'static)`
- `set_vessel_patches(&mut self, patches: Vec<OrbitPatchInfo>)`
- `set_flight_planning_unlocked(&mut self, unlocked: bool)`
- `add_nearby_vessel(&mut self, vessel: MockVessel) -> usize`
- `set_node_burn_vector(&mut self, node: &ManeuverNode, dv_eci: Vec3d, ut: f64)`
- `active_nodes(&self) -> impl Iterator<Item = &MockManeuverNode>`

### Public Fields & Builder Types

- **Public `MockWorld` fields:** `parts`, `reference_part_index`, `vessel_resources`, `stage_resources`, `vessel_bounds`, `bodies`, `current_body_index`, `vessel_orbit`, `vessel_patches`, `flight_planning_unlocked`, `nodes`, `warp_status`, `warp_calls`, `target`, `nearby_vessels`, `vecdraws`.
- **Builders:**
  - `MockPart::new(tag, info)` with `.with_module(name, MockPartModule)`, `.with_resource(name, amount, max)`, `.with_docking_facing(DockingPortFacing)`.
  - `MockPartModule::new()` with `.with_f64(field, val)`, `.with_str(field, val)`, `.with_event(name)`, `.with_action(name)`.
  - `MockBody::new(name, info)` with `.with_terrain_altitude(alt_m)`, `.with_terrain_fn(f)`, `.with_orbit(pos, vel)`, `.with_orbit_predictor(f)`, `.with_patches(patches)`.
  - `MockVessel::new(name, distance_m)` with `.with_orbit(pos, vel)`, `.with_patches(patches)`.

---

## Testing Patterns & Recipes

### 1. Verifying Zero Leaked RAII Handles

Every `Part`, `PartModule`, `Body`, `Vessel`, `ManeuverNode`, `VecDraw`, and `Target` holds a host handle released in `Drop`. Assert `mock.live_handle_count() == 0` at the end of scoped World API operations so you never leak host handle slots across 50 Hz ticks:

```rust
use krust::prelude::*;
use krust::world::{MockBody, MockPart, MockPartModule};

#[test]
fn world_queries_release_all_handles() {
    let mut mock = MockFlightContext::new();
    mock.mock_world_mut().add_part(
        MockPart::new("solar_a", PartInfo::default())
            .with_module("ModuleDeployableSolarPanel", MockPartModule::new().with_event("Extend Panels")),
    );
    mock.mock_world_mut()
        .add_body(MockBody::new("Kerbin", BodyInfo { body_id: 1, mu: 3.5316e12, radius_m: 600_000.0, ..Default::default() }));

    {
        let parts = mock.parts().find_by_tag("solar_a").unwrap();
        let panel = mock.parts().get_module(&parts[0], "ModuleDeployableSolarPanel").unwrap();
        mock.parts().do_event(&panel, "Extend Panels").unwrap();
        let body = mock.bodies().current().unwrap();
        assert_eq!(mock.bodies().get_info(&body).unwrap().body_id, 1);
        assert_eq!(mock.live_handle_count(), 3);
    } // `body`, `panel`, and `parts` drop here

    assert_eq!(mock.live_handle_count(), 0);
    assert_eq!(mock.released_handles().len(), 3);
}
```

### 2. Testing `state()` / `restore()` Round-Trips (and `#[serde(default)]` Upgrades)

Test both exact round-trip preservation and backward compatibility with older JSON payloads:

```rust
#[test]
fn save_restore_and_forward_compat() {
    let mut mock = MockFlightContext::new();
    let mut app = GuidedAscent::init(mock.ctx());

    // Drive a tick to advance state, then serialize exactly as #[krust::app] does.
    let mut tlm = TelemetryFrame::new();
    tlm.situation = Situation::Prelaunch;
    let mut cmd = ControlCommand::new();
    app.tick(mock.ctx(), &tlm, &mut cmd);

    let saved_json = serde_json::to_vec(app.state()).unwrap();
    let decoded: GuidedAscentState = serde_json::from_slice(&saved_json).unwrap();
    let restored = GuidedAscent::restore(mock.ctx(), decoded);
    assert_eq!(restored.state(), app.state());

    // Simulate loading an older F5 save that predates `target_ap_m` / `abort_requested`:
    let legacy: GuidedAscentState = serde_json::from_str(r#"{"phase":"Ascent"}"#).unwrap();
    assert_eq!(legacy.phase, Phase::Ascent);
    assert_eq!(legacy.target_ap_m, 85_000.0);
    assert!(!legacy.abort_requested);
}
```

If your app uses `codec = "postcard"`, test with `postcard::to_allocvec(app.state())` and `postcard::from_bytes(&bytes)`.

### 3. Testing `#[krust::commands]` Dispatch via `CommandHandler::handle_command`

Because `#[krust::commands]` implements `krust::CommandHandler` on your struct, you can test tokenization, quoting, typed parsing, optional defaults, error formatting, and manifest output directly:

```rust
#[test]
fn telecommand_dispatch_and_validation() {
    let mut mock = MockFlightContext::new();
    let mut app = GuidanceComputer::init(mock.ctx());

    // Valid command with defaulted trailing argument `inc_deg = 0.0`
    let ok = app.handle_command(mock.ctx(), "set_ap 120").unwrap();
    assert!(ok.contains("Ap=120.0 km"));

    // Valid command overriding both arguments (case-insensitive command name)
    let ok2 = app.handle_command(mock.ctx(), "SET_AP 95 6.5").unwrap();
    assert!(ok2.contains("Inc=6.5 deg"));

    // Multi-word command with bool literal ("yes" / "off" / "true" / "false")
    assert!(app.handle_command(mock.ctx(), "arm staging off").is_ok());

    // Invalid value / out-of-range check returns Err(...)
    assert!(app.handle_command(mock.ctx(), "set_ap NaN").is_err());
    assert!(app.handle_command(mock.ctx(), "set_ap 40").is_err());
    assert!(GuidanceComputer::command_manifest().contains(r#""name":"set_ap""#));
}
```

### 4. Testing `async` Tasks Across Simulated Ticks

Advance `tlm.ut` (and `tlm.met` / `tlm.dt`) across successive `tick` or `Executor::poll` calls to verify debouncing, flicker reset in `wait_for_duration`, and clean task cancellation on completion or abort:

```rust
#[test]
fn async_watchdog_resets_on_flicker_and_trips_after_two_seconds() {
    let mut mock = MockFlightContext::new();
    let mut app = UpperStage::init(mock.ctx());
    assert_eq!(app.executor.active_count(), 2);

    let mut tlm = TelemetryFrame::new();
    tlm.situation = Situation::Flying;
    tlm.altitude_asl = 2_000.0;
    tlm.current_stage = 2;

    // 1. Tumble starts at UT = 20.0
    tlm.ut = 20.0;
    tlm.steering_error_rad = 45.0_f64.to_radians();
    let mut cmd = ControlCommand::new();
    app.tick(mock.ctx(), &tlm, &mut cmd);
    assert!(!app.state().watchdog_tripped);

    // 2. Recovers briefly at UT = 21.5 -> resets the 2.0s wait_for_duration timer!
    tlm.ut = 21.5;
    tlm.steering_error_rad = 5.0_f64.to_radians();
    cmd = ControlCommand::new();
    app.tick(mock.ctx(), &tlm, &mut cmd);
    assert!(!app.state().watchdog_tripped);

    // 3. Tumbles again at UT = 22.0, still pending at UT = 23.9, trips at UT = 24.0
    tlm.ut = 22.0;
    tlm.steering_error_rad = 50.0_f64.to_radians();
    cmd = ControlCommand::new();
    app.tick(mock.ctx(), &tlm, &mut cmd);
    assert!(!app.state().watchdog_tripped);

    tlm.ut = 24.0;
    cmd = ControlCommand::new();
    app.tick(mock.ctx(), &tlm, &mut cmd);
    assert!(app.state().watchdog_tripped);
    assert!(cmd.discrete_triggers.contains(DiscreteTriggers::ABORT));
    assert_eq!(cmd.throttle, 0.0);
    assert_eq!(app.executor.active_count(), 0);
}
```

### 5. Running the Full Test Suite

Run all native `kRust` tests (and verify `no_std` compilation) from `src/kRust/`:

```bash
cargo test --workspace
cargo check --package krust --no-default-features --features postcard
cargo build-wasm --package upper_m6
```
