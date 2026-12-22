# kFSW — Kerbal Flight Software

A programmable onboard flight computer mod for **Kerbal Space Program 1 (1.12.5)** powered by WebAssembly (**kWASM**) and Rust (**kRust**).

## Architecture Overview

| Layer | Name | Language | Role |
| :--- | :--- | :--- | :--- |
| **KSP Mod / Host** | `kFSW` | C# (`.NET Framework 4.7.2`) | KSP `PartModule`, telemetry/command bus, cooked steering, handles, UI/terminal |
| **Runtime & ABI** | `kWASM` | C# + WASM Runtime | Loads compiled `.wasm` flight binaries, executes `init()` & 50 Hz `tick(dt)` with deterministic fuel metering |
| **Guest SDK** | `kRust` | Rust (`wasm32-unknown-unknown`) | Safe, statically typed flight software crate (`TelemetryFrame`, `ControlCommand`, handles, `async/await` support) |

## Local Dev Setup

- **KSP Dev Install:** `C:\KSP_Dev` (stock + ModuleManager for fast ~10–15s test boots)
- **Toolchain:**
  - Git
  - .NET 8 SDK (targeting `net472` for KSP 1.12.5)
  - Rust (`rustup`) with `wasm32-unknown-unknown` target
  - Visual Studio Build Tools (C++)
