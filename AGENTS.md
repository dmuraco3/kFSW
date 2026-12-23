# AGENTS.md — kFSW Workspace Instructions

This file defines standing rules and engineering conventions for any AI coding agent working on **kFSW (Kerbal Flight Software)** across any machine or fresh conversation.

---

## 1. Read First on Every Fresh Session
Before starting work, read [docs/MASTER.md](docs/MASTER.md) for current milestone progress, changelog, and hard-won KSP 1.12.5 lessons. Refer to the detailed specs in `docs/` as needed:
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- [docs/KWASM_ABI.md](docs/KWASM_ABI.md)
- [docs/KRUST_SDK.md](docs/KRUST_SDK.md)
- [docs/ROADMAP.md](docs/ROADMAP.md)
- [docs/GAUNTLET_LOG.md](docs/GAUNTLET_LOG.md)

## 2. Keep `docs/MASTER.md` & `website/` Up to Date (Mandatory)
- **`docs/MASTER.md`:** Whenever a milestone is completed, a design decision changes, a notable bug/KSP quirk is discovered, or a release/commit lands, **update `docs/MASTER.md`** (Milestone Tracker, Changelog, and Important Notes) before committing so any machine or fresh chat always sees accurate project state.
- **Public Documentation (`website/`):** Whenever user-facing features, parts, terminal commands, settings, or `kRust` APIs are added or changed, **update the corresponding pages in `website/src/`** (and `website/SCREENSHOT_CHECKLIST.md` if new screenshots are needed) so the GitHub Pages site (`https://dmuraco3.github.io/kFSW/`) stays in sync with the codebase.

---

## 3. Delegation & Multi-Agent Operating Model
Follow the **CEO → Manager → Workers** hierarchy to keep the main chat context clean and conserve Pro quota:
1. **Main Chat (CEO):** Coordinates with the user, delegates milestone implementation, debugging, log inspection, and doc-sync tasks to a Manager subagent. Do **not** do heavy code analysis, log debugging, or bulk edits directly in the main chat.
2. **Milestone Manager (`Model: "pro"` for big milestones; `Model: "flash"` for small tweaks/docs):** Plans, integrates, and coordinates—does **not** do bulk file editing, building, or test labor itself.
3. **Implementation & Fix Workers (`Model: "flash"`):** Fan out parallel `flash` workers aggressively across independent subsystems/files.
4. **Gauntlet Loop:** For major milestones, after workers build and pass all tests, run **1× fresh Adversarial Code Reviewer (`Model: "pro"`)** to audit the changes, then dispatch `flash` fix workers for every Critical/Major finding and re-verify until **0 warnings, 0 errors, 100% tests green** (skip a Round 2 `pro` re-audit unless Round 1 surfaced Critical issues).
5. **Never auto-commit/push inside subagents:** Subagents leave verified changes in the working tree; the main chat commits and pushes only after user sign-off.

---

## 4. Git & Terminal Conventions
- Run `git add`, `git commit`, and `git push` as **separate single commands** (never chained with `;`, `&&`, or newlines) so prefix-based command auto-approval works smoothly.
- Keep compiled binaries (`GameData/kFSW/Plugins/**/*.dll`, `*.pdb`, `*.so`, `*.dylib`, `target/`, `bin/`, `obj/`) gitignored; starter `.wasm` fixtures in `GameData/kFSW/FlightSoftware/*.wasm` and `src/kWASM.Tests/Fixtures/bin/*.wasm` are tracked.

---

## 5. Locked-In Naming, Terminology & UX Rules
- **Project Names:** Mod = `kFSW`, WASM runtime/ABI = `kWASM`, Rust SDK = `kRust`.
- **User-Facing CPU Budget Terminology:** Always use **`cycles`** / **`cyclesPerTick`** / **`CYCLES`** in user-facing UI, terminal output, and docs—**never** "fuel" (which players confuse with rocket propellant). Internal `wasmi` fuel APIs and M1 ABI symbols (`KwasmStatus.OutOfFuel`, `host_fuel_remaining`) stay intact under the hood.
- **Terminal Commands:** Layer 1 `CLEAR` has **no** `CLS` alias. Built-in executive commands (`STATUS`, `LOAD`, `RELOAD`, `HALT`, `RESUME`, `REBOOT`, `ABORT`, `CYCLES`, `PARTS`, `INSPECT`, `TLM`, `ARCHIVE`, `TAG`, `LS`, `CAT`, `RM`, `HELP`) always take precedence over guest commands. Layer 2 guest commands are blocked while `PAUSED`, and remain responsive during loaded on-rails timewarp (`vessel.packed == true`).
- **Standalone Hardware Parts:** `kFSW` uses its own standalone Flight Computer parts (`GameData/kFSW/Parts/kfsw_core_125.cfg`, `kfsw_core_radial.cfg`)—**never** patch `ModuleKFSWCore` onto stock pods/probes.
- **Career Tier Toggle (`UnlockAllCapabilities`):** Unlocks **feature/capability gating only**; Flash volume and `cyclesPerTick` still scale with hardware tier. `COOKED_STEERING` is unlocked at Tier 1; `CUSTOM_GUI` is never tech-gated.

---

## 6. Hard-Won KSP 1.12.5 Engineering Invariants (Do Not Regress!)
1. **No `netstandard2.0` in KSP DLLs:** KSP 1.12.5's Unity 2019.4 Mono does **not** ship `netstandard.dll`. `src/kWASM/kWASM.csproj` must stay multi-targeted (`net472;net8.0`) so `kFSW` deploys a pure `net472` `kWASM.dll` with zero `netstandard` reference.
2. **Native Binaries Must Live in `PluginData/`:** Place `kwasm_native.{dll,so,dylib}` under `GameData/kFSW/Plugins/PluginData/x86_64/`—KSP's `AssemblyLoader` skips `PluginData/` and crashes (`ArgumentNullException` in `Version.Parse`) if it scans an unmanaged Rust DLL outside `PluginData/`.
3. **KSP 1.12.5 Coordinate Frame (`.xzy`):** `Orbit.pos` and `Orbit.vel` are already in Unity world `.xzy` at all altitudes (KSP's internal `LocalToWorld`/`WorldToLocal` cancel). Convert Unity world vectors to `BodyInertial` strictly via `TelemetryMath.ConvertUnityWorldToEci` (`.xzy`)—do **not** apply `Planetarium.Zup.WorldToLocal`.
4. **Idle `ModuleReactionWheel.operational` Deadlock:** KSP 1.12.5 sets `rw.operational = false` whenever `inputSum == 0`. Never gate reaction wheel torque aggregation on `rw.operational` (check `wheelState == Active` and `actuatorModeCycle != 2` instead).
5. **macOS Apple Silicon Runs KSP 1.12.5 Under Rosetta 2 (`x86_64`):** `libkwasm_native.dylib` must target `x86_64-apple-darwin` for KSP 1.12.5 on both Intel and Apple Silicon Macs.
