# Typed Custom Telecommands (`#[krust::commands]`)

`kFSW` uses a **two-layer terminal command model**:

- **Layer 1 (Host Executive):** Built-in commands handled directly by `KFSWExecutive` / `CommandProcessor` (`STATUS`, `LOAD`, `RELOAD`, `HALT`, `RESUME`, `REBOOT`, `ABORT`, `CYCLES`, `PARTS`, `INSPECT`, `TLM`, `LS`, `CAT`, `RM`, `ARCHIVE`, `TAG`, `CLEAR`, `HELP`). Note that `CLEAR` has **no** `CLS` alias.
- **Layer 2 (Guest Telecommands):** Custom typed commands defined in your Rust flight software via `#[krust::commands]` and exposed through the `krust::CommandHandler` trait.

```text
  Terminal Input Line
          |
          v
  +-----------------------+     matches built-in     +------------------------+
  | Layer 1 Parser        | -----------------------> | Execute Host Command   |
  | (always takes priority|                          | (STATUS, LOAD, CLEAR..) |
  +-----------------------+                          +------------------------+
          |
          | no built-in match
          v
  +-----------------------+   PAUSED / HALTed /      +------------------------+
  | VM Execution Check    |   Faulted / Brownout     | Ignored with warning   |
  |                       | -----------------------> | ("Run RESUME first...")|
  +-----------------------+                          +------------------------+
          |
          | Running (works in unpacked flight AND loaded on-rails timewarp)
          v
  +-----------------------+
  | kfsw_on_command ->    | ---> CommandHandler::handle_command(ctx, line)
  | #[krust::commands]    |
  +-----------------------+
```

---

## `CommandHandler` and Wiring `#[krust::app(commands)]`

The `krust::CommandHandler` trait connects your program's command parser and manifest metadata to the host:

```rust
pub trait CommandHandler: Sized {
    /// Returns the static UTF-8 JSON command manifest for `HELP` and tab-completion.
    fn command_manifest() -> &'static str;

    /// Parses and executes a single Layer 2 command line.
    fn handle_command(&mut self, ctx: &mut FlightContext, cmd_line: &str) -> Result<String, String>;
}
```

Because Rust procedural macros cannot inspect separate `impl` blocks, wiring requires two attributes on the same concrete type:

1. **`#[krust::commands]`** on an inherent `impl MyRocket` block containing your `#[krust::command]` methods — this generates `impl krust::CommandHandler for MyRocket`.
2. **`#[krust::app(commands)]`** (or `#[krust::app(commands, no_std, codec = "postcard")]`) on `impl FlightSoftware for MyRocket` — this generates the `kfsw_get_command_manifest` and `kfsw_on_command` WASM exports backed by `<MyRocket as krust::CommandHandler>`.

---

## Defining Commands with `#[krust::command]`

Annotate methods inside `#[krust::commands] impl MyRocket` with `#[krust::command]` or `#[krust::command(name = "...")]`:

- **`#[krust::command]`** uses the Rust method identifier as the command name (raw identifier prefixes like `r#type` are stripped automatically).
- **`#[krust::command(name = "multi word name")]`** sets an explicit single-word or multi-word command name. Multi-word commands are separated by ASCII spaces (repeated spaces collapse cleanly, and longest multi-word prefixes match before shorter prefixes — e.g., `burn prograde` matches before `burn`).
- **Case-insensitivity:** Command names are matched ASCII case-insensitively (`set_ap`, `SET_AP`, and `Set_Ap` all invoke the same method; duplicate case-insensitive names in the same `impl` block are rejected at compile time).
- **Quoting & escapes:** Callers in the terminal can pass quoted arguments (`"Kerbal X"`) with `\"`, `\\`, `\n`, `\r`, and `\t` escapes. Command lines are capped at `4096` UTF-8 bytes by the host.

### Supported Method Signature & Parameter Rules

1. **First parameter:** Must be `&mut self`.
2. **Optional context parameter:** Immediately after `&mut self`, you may optionally take `ctx: &mut FlightContext`. It cannot be `&FlightContext`, owned `FlightContext`, or placed after regular arguments.
3. **Typed arguments:** Remaining parameters must use simple identifier patterns (no destructuring) and one of the 9 supported types:

| Type | Parsing Rules |
| :--- | :--- |
| `f64`, `f32` | Parsed via `.parse()`, and **must be finite** (`NaN` and `Inf` / `-Inf` are rejected). |
| `i32`, `i64`, `u32`, `u64`, `usize` | Standard integer `.parse::<T>()`. |
| `bool` | ASCII case-insensitive `"true"`, `"1"`, `"yes"`, `"on"` → `true`; `"false"`, `"0"`, `"no"`, `"off"` → `false`. |
| `String` | Any single tokenized argument (use quotes `"..."` in the terminal for spaces). |

4. **Optional trailing arguments (`#[arg(default = <expr>)]`):**
   Any trailing argument may carry `#[arg(default = <expr>)]`. Required arguments cannot follow an argument that has a default.
5. **Required return type:**
   Every command method must return `Result<String, String>`. Returning `Ok(msg)` logs `msg` at `Info` level in the terminal; returning `Err(msg)` is automatically prefixed with `"ERR: "` (unless it already starts with `"ERR:"`) and logged at `Warn` level without faulting the VM.
6. **Method constraints:**
   Command methods **cannot** be `const`, `async`, `unsafe`, generic, variadic, or carry `#[cfg]` / `#[cfg_attr]` attributes (if conditional compilation is needed, gate the entire `#[krust::commands]` `impl` block instead). Helper methods without `#[krust::command]` in the same `impl` block are left untouched, though placing `#[arg(...)]` on non-command helpers is rejected.

---

## Doc Comments, JSON Manifest, `HELP`, and Tab-Completion

`#[krust::commands]` extracts `///` and `/** ... */` doc comments on each `#[krust::command]` method, joins non-empty trimmed lines with spaces, and embeds a static JSON manifest array into `CommandHandler::command_manifest()`:

```json
[
  {
    "name": "set_ap",
    "summary": "Update target apoapsis (km) and optional inclination (deg).",
    "args": ["ap_km: f64", "inc_deg: f64 = 0.0"]
  },
  {
    "name": "burn prograde",
    "summary": "Schedule a prograde burn at apoapsis.",
    "args": ["dv_mps: f64"]
  }
]
```

When the program loads, `ModuleKFSWCore` queries `kfsw_get_command_manifest` and automatically feeds your commands into:

- **`HELP`** — lists `Layer 1 Host Commands:` followed by `Layer 2 Guest Commands:` with full argument signatures and doc-comment summaries.
- **`HELP <command>`** — prints the signature, `(guest)` tag, and summary for that command.

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/krust-custom-commands-help.png`]**
>
> **Scene:** Flight scene with a kFSW Flight Computer running a program compiled with `#[krust::commands]` and `#[krust::app(commands)]`.
> **Camera:** Any flight camera angle with the kFSW terminal expanded.
> **UI State:** User has just typed `HELP` in the terminal.
> **Must Show:** Both `Layer 1 Host Commands:` and `Layer 2 Guest Commands:` sections rendered in the terminal log, displaying typed guest arguments, defaults, and doc-comment summaries.

</div>

- **Tab-completion:** Pressing `Tab` in the terminal completes:
  - Top-level command names (both Layer 1 built-ins and Layer 2 guest command names),
  - `HELP <command>` targets, and
  - Multi-word guest command names (e.g. typing `burn ` + `Tab` completes `burn prograde`).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/krust-tab-completion.png`]**
>
> **Scene:** Flight scene with the kFSW terminal active and a `#[krust::commands]` program loaded.
> **Camera:** Any flight camera angle with the kFSW terminal visible.
> **UI State:** User is typing a partial command (or `HELP ` prefix / multi-word guest command prefix) and has pressed `Tab` to complete it.
> **Must Show:** The terminal input field showing the completed command name / candidate match list in the terminal log.

</div>

---

## Precedence, Shadowing & Execution Rules

- **Never name a guest command after a Layer 1 built-in:** Built-in commands (`STATUS`, `LOAD`, `RELOAD`, `HALT`, `RESUME`, `REBOOT`, `ABORT`, `CYCLES`, `PARTS`, `INSPECT`, `TLM`, `LS`, `CAT`, `RM`, `ARCHIVE`, `TAG`, `CLEAR`, `HELP`) **always take precedence** over Layer 2 guest commands. If you name a guest command `status` or `abort`, typing it in the terminal will always invoke the Layer 1 host command and never reach your guest code! Pick distinct names like `mission_status` or `upper_status`.
- **Blocked while `PAUSED` or `HALT`ed:** Layer 2 guest commands are blocked while KSP is `PAUSED` or while the CPU is halted via `HALT` (`VmState::Paused`), as well as when `Faulted` or in `Brownout`. Run `RESUME` (and unpause KSP) before sending guest commands.
- **Works during loaded on-rails timewarp:** While a vessel is loaded and packed (`vessel.packed == true`) and the game is not paused, `ModuleKFSWCore.Update()` continues draining Layer 1 and Layer 2 commands so you can still inspect status or adjust targets mid-warp.

---

## Complete Example

```rust
use krust::prelude::*;
use serde::{Deserialize, Serialize};

#[derive(Default, Serialize, Deserialize)]
pub struct GuidanceState {
    pub target_ap_m: f64,
    pub target_inc_rad: f64,
    pub armed: bool,
}

pub struct GuidanceComputer {
    state: GuidanceState,
}

#[krust::commands]
impl GuidanceComputer {
    /// Update target apoapsis (km) and optional inclination (deg).
    #[krust::command(name = "set_ap")]
    fn set_apoapsis(
        &mut self,
        ctx: &mut FlightContext,
        ap_km: f64,
        #[arg(default = 0.0)] inc_deg: f64,
    ) -> Result<String, String> {
        if ap_km < 70.0 || ap_km > 80_000.0 {
            return Err("ap_km must be between 70 and 80000".into());
        }
        self.state.target_ap_m = ap_km * 1000.0;
        self.state.target_inc_rad = inc_deg.to_radians();
        ctx.info(format_args!("Updated Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"));
        Ok(format!("OK: Ap={ap_km:.1} km, Inc={inc_deg:.1} deg"))
    }

    /// Arm or disarm automatic staging.
    #[krust::command(name = "arm staging")]
    fn arm_staging(&mut self, armed: bool) -> Result<String, String> {
        self.state.armed = armed;
        Ok(format!("OK: staging armed={armed}"))
    }

    /// Print current guidance configuration (avoids shadowing Layer 1 STATUS).
    #[krust::command]
    fn mission_status(&mut self, _ctx: &mut FlightContext) -> Result<String, String> {
        Ok(format!(
            "ap_km={:.1} inc_deg={:.1} armed={}",
            self.state.target_ap_m / 1000.0,
            self.state.target_inc_rad.to_degrees(),
            self.state.armed
        ))
    }
}

#[krust::app(commands)]
impl FlightSoftware for GuidanceComputer {
    type State = GuidanceState;

    fn init(_ctx: &mut FlightContext) -> Self {
        Self {
            state: GuidanceState {
                target_ap_m: 85_000.0,
                target_inc_rad: 0.0,
                armed: true,
            },
        }
    }

    fn tick(&mut self, _ctx: &mut FlightContext, _tlm: &TelemetryFrame, _cmd: &mut ControlCommand) {
        // Guidance logic reads self.state.target_ap_m / target_inc_rad / armed...
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(_ctx: &mut FlightContext, state: Self::State) -> Self {
        Self { state }
    }
}
```
