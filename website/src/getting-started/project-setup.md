# Project Setup & Hot-Reload

This guide walks through creating your own `kRust` flight software crate, compiling it to `wasm32-unknown-unknown`, and pointing `kFSW`'s `ARCHIVE` directly at Cargo's output directory for instant hot-reload inside KSP.

---

## Prerequisites

Install the WebAssembly target once via `rustup`:

```bash
rustup target add wasm32-unknown-unknown
```

---

## 1. Crate Layout & `Cargo.toml`

Every `kRust` flight program is a Rust library crate with `crate-type = ["cdylib", "rlib"]`:
- `cdylib` produces the `.wasm` binary loaded by `kFSW`.
- `rlib` lets `cargo test` link your flight software natively on your host CPU against `MockFlightContext`.

Below is the exact configuration pattern used by `src/kRust/crates/krust-examples/gravity_turn_m4/Cargo.toml` and the workspace `[profile.release]` in `src/kRust/Cargo.toml`:

```toml
[package]
name = "my-flight-software"
version = "0.1.0"
edition = "2021"

[lib]
name = "my_flight_software"
crate-type = ["cdylib", "rlib"]

[dependencies]
krust = { path = "/path/to/kFSW/src/kRust/crates/krust" }
serde = { version = "1.0", default-features = false, features = ["derive", "alloc"] }

[dev-dependencies]
serde_json = "1.0"

[profile.release]
opt-level = "z"
lto = true
codegen-units = 1
panic = "abort"
strip = true
```

> **Why these release settings?** `opt-level = "z"`, `lto = true`, `codegen-units = 1`, `panic = "abort"`, and `strip = true` shrink typical flight software binaries from several megabytes down to `~80–185 KiB` while removing panic unwinding tables.

---

## 2. `.cargo/config.toml` Build Alias

Create `.cargo/config.toml` in your project (matching `src/kRust/.cargo/config.toml`):

```toml
[alias]
build-wasm = "build --target wasm32-unknown-unknown --release"
check-wasm = "check --target wasm32-unknown-unknown"
```

Now you can type-check and compile your flight binary with short commands:

```bash
cargo check-wasm
cargo build-wasm
```

Your compiled binary lands at:

```text
target/wasm32-unknown-unknown/release/my_flight_software.wasm
```

---

## 3. Pointing `ARCHIVE` at Cargo Output & Hot-Reloading

Instead of manually copying `.wasm` files into `GameData/kFSW/FlightSoftware/` after every edit, point `kFSW`'s **Archive** directly at your Cargo release folder.

In the kFSW terminal (or by clicking the **`ARC`** button in the terminal header):

```text
ARCHIVE C:/path/to/my-project/target/wasm32-unknown-unknown/release
```

(To restore the default `GameData/kFSW/FlightSoftware` folder at any time, run `ARCHIVE default` or click **DEF** in the `ARC` bar.)

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/archive-hot-reload.png`]**
>
> **Scene:** Active vessel in flight or on the launchpad with a `kFSW` Flight Computer running a custom `.wasm`.
> **Camera:** Exterior vessel view with the expanded kFSW Terminal window visible.
> **UI State:** `HOT` toggle button highlighted active, `ARC` bar open showing a Cargo `target/wasm32-unknown-unknown/release` path, and terminal log showing `Hot-reload detected file change` followed by state restoration.
> **Must Show:** Highlighted `HOT` button, `Archive:` path input bar (`ARC`), and hot-reload log entries in the terminal.

</div>

### Automatic Hot-Reload (`HOT`)

1. Load your program once: `LOAD my_flight_software`
2. Click the **`HOT`** button in the terminal header so it stays highlighted.
3. Edit your Rust code and run `cargo build-wasm`.

When `HOT` is enabled, `KFSWExecutive` polls the active `.wasm` file's timestamp every **`0.2 s`** and waits a **`0.2 s`** debounce window (verifying the file is readable and starts with valid WASM magic bytes before swapping) so partially written builds are never loaded.

### Manual Reload (`RELOAD`)

If you prefer manual reloads with `HOT` turned off:

- **`RELOAD`** or **`RELOAD --keep-state`** — Swaps in the newly compiled `.wasm` binary while serializing and restoring your `FlightSoftware::State` (`restore()`). As long as new fields carry `#[serde(default)]` and `STATE_SCHEMA_VERSION` matches, your mission keeps flying seamlessly without resetting phase or state!
- **`RELOAD --clean`** — Swaps in the new `.wasm` binary and starts fresh from `FlightSoftware::init()`.
