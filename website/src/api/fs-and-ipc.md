# Virtual Filesystem (`Flash` / `Archive`) & Multi-CPU IPC

kFSW provides two persistent/shared communication primitives to flight software:

1. **Virtual Filesystem (`ctx.fs()`):** Per-CPU non-volatile `Flash` storage (persisted in `.sfs` save files) and shared host-side `Archive` storage (`GameData/kFSW/FlightSoftware/` or user-configured folder).
2. **Inter-CPU Messaging (`ctx.ipc()`):** Bounded FIFO message queues connecting multiple `ModuleKFSWCore` computers on the same vessel (wired bus) and across loaded vessels in physics range (radio bus).

---

## Constants & Limits

| Constant (`krust::fs_ipc`) | Value | Scope |
| :--- | :--- | :--- |
| `DEFAULT_FLASH_QUOTA_BYTES` | `512 * 1024` (`512 KiB`) | Default/Tier 1 `Volume::Flash` payload quota (`2 MiB` on Tier 2, `8 MiB` on Tier 3) |
| `MAX_FS_READ_BYTES` | `16 * 1024 * 1024` (`16 MiB`) | Max file size grown automatically by `Fs::read` |
| `MAX_FS_LIST_BYTES` | `1024 * 1024` (`1 MiB`) | Max JSON directory listing buffer grown by `Fs::list` |
| `MAX_FS_PATH_BYTES` | `256` bytes | Max virtual path length |
| `MAX_IPC_TAG_BYTES` | `64` UTF-8 bytes | Max `target_tag` / stored `cpuTag` length |
| `MAX_IPC_SENDER_BYTES` | `1024` bytes | Max sender tag buffer grown by `Ipc::recv` |
| `MAX_IPC_DATA_BYTES` | `64 * 1024` (`64 KiB`) | Max receive buffer grown by `Ipc::recv` |
| `MAX_IPC_PAYLOAD_BYTES` | `16 * 1024` (`16 KiB`) | Max payload accepted by `Ipc::send` (`IpcRouter.DefaultMaxPayloadBytes`) |
| Host IPC Queue Depth | `64` messages | Bounded FIFO depth per recipient CPU (`IpcRouter.DefaultMaxQueueDepth`) |

Host `Archive` writes are additionally bounded to **4 MiB per file**, **64 MiB total Archive size**, and **1,024 files**.

---

## Virtual Filesystem (`ctx.fs()`)

### Types & Signatures

```rust
#[repr(u32)]
pub enum Volume {
    Flash   = 0, // Per-CPU persistent Flash storage (FS_VOL_FLASH)
    Archive = 1, // Shared KSC Mission Archive directory (FS_VOL_ARCHIVE)
}

#[cfg(feature = "json")]
#[derive(Debug, Clone, PartialEq, Eq, serde::Deserialize)]
pub struct FsEntry {
    pub name: String,
    pub size: usize,
}

impl Fs<'_> {
    pub fn read(&self, vol: Volume, path: &str) -> Result<Vec<u8>, AbiError>;
    pub fn read_into(&self, vol: Volume, path: &str, buf: &mut [u8]) -> Result<usize, AbiError>;
    pub fn write(&mut self, vol: Volume, path: &str, data: &[u8]) -> Result<(), AbiError>;
    pub fn delete(&mut self, vol: Volume, path: &str) -> Result<(), AbiError>;
    pub fn list(&self, vol: Volume) -> Result<String, AbiError>;

    #[cfg(feature = "json")]
    pub fn list_entries(&self, vol: Volume) -> Result<Vec<FsEntry>, AbiError>;
}
```

- `Flash` tracks only payload bytes against `QuotaBytes` (overwriting an existing file checks the net size delta; exceeding quota returns `Err(AbiError::StorageFull)` without corrupting the existing file).
- `list` returns a sorted UTF-8 JSON array (`[{"name":"...","size":123}]`). With the default `json` feature enabled, `list_entries` parses it directly into `Vec<FsEntry>`.
- Players can also inspect and manage files from the kFSW terminal via `LS [flash|archive]`, `CAT <path> [--archive]`, and `RM <path>` (Flash-only).

### Archive `.wasm` Protection & Path Validation

- **Protected binaries:** Writing or deleting `.wasm` files (case-insensitive) or internal `.kXXXXXXXX.tmp` staging files on `Volume::Archive` returns **`Err(AbiError::PermissionDenied)`**. Flight software can share telemetry logs, calibration tables, or flight plans on `Archive`, while `.wasm` executables remain protected from guest self-modification.
- **Strict path validation:** Both `Flash` and `Archive` normalize `\` to `/` and reject with `Err(AbiError::InvalidArg)`:
  - Empty or whitespace-only paths, or paths `> 256` bytes
  - Leading or trailing `/` (e.g. `/cfg.bin`, `dir/`) or empty segments (`a//b`)
  - `.` or `..` traversal segments, segments starting or ending with whitespace, or segments ending with `.`
  - Characters `:`, `*`, `?`, `"`, `<`, `>`, `|`, `{`, `}`, `=`, or control characters
  - DOS/Windows reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`, bare or with any extension such as `nul.txt`)
  - Symlinks / reparse points inside `Archive` (`Err(AbiError::PermissionDenied)`)

---

## Multi-CPU IPC (`ctx.ipc()`)

Each `ModuleKFSWCore` has a `cpuTag` (editable in the PAW or via the terminal `TAG <name>` command, max `64` UTF-8 bytes). Multiple flight computers can coordinate stage separation, booster RTLS landings, or dual-computer guidance over `ctx.ipc()`.

### Types & Signatures

```rust
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IpcMessage {
    pub sender: String,
    pub channel: u32,
    pub data: Vec<u8>,
}

impl Ipc<'_> {
    /// Sends an IPC message on `channel` to all reachable CPUs matching `target_tag`
    /// (case-insensitive; empty or whitespace-only `target_tag` broadcasts to all others).
    pub fn send(&mut self, target_tag: &str, channel: u32, data: &[u8]) -> Result<(), AbiError>;

    /// Pops the next message from this CPU's FIFO queue, auto-growing buffers if needed.
    pub fn recv(&mut self) -> Result<Option<IpcMessage>, AbiError>;

    /// Zero-allocation receive into caller buffers; returns `Ok(Some((sender_len, channel, data_len)))`
    /// or `Ok(None)` when empty. If either buffer is too small, returns `Err(AbiError::BufferTooSmall)`
    /// WITHOUT dropping the head message.
    pub fn recv_into(
        &mut self,
        sender_buf: &mut [u8],
        data_buf: &mut [u8],
    ) -> Result<Option<(usize, u32, usize)>, AbiError>;
}
```

### Routing & Addressing Rules

```text
  ┌───────────────────────── Vessel A ─────────────────────────┐
  │  [CPU: "upper"] ───── Wired Bus (always reachable) ────▶ [CPU: "booster"]
  └─────────┬──────────────────────────────────────────────────┘
            │
            │  Radio Bus (loaded vessels in physics range)
            ▼
  ┌───────────────────────── Vessel B (loaded) ────────────────┐
  │  [CPU: "tanker"]   (after decouple or separate launch)     │
  └────────────────────────────────────────────────────────────┘
```

- **Targeted vs. broadcast:** `target_tag` matching is case-insensitive (`"booster"` matches `"BOOSTER"`). Passing `""` (or whitespace) broadcasts to **all** other reachable, enabled CPUs (excluding the sender itself).
- **Untagged sender fallback:** If the sending CPU has no `cpuTag`, the host supplies `"cpu_<coreId>"` (and `MockFlightContext` uses `"cpu_mock"`).
- **Non-destructive `recv_into`:** If `sender_buf` or `data_buf` is too small, `recv_into` returns `Err(AbiError::BufferTooSmall)` and leaves the message at the head of the FIFO queue.
- **0-byte payloads:** Sending `data: &[]` is valid—`recv_into` distinguishes a 0-byte message (`rc == 0 && sender_len > 0`) from an empty queue (`rc == 0 && sender_len == 0`).
- **Delivery errors:** Returns `Err(AbiError::NotFound)` if no enabled reachable recipient matches `target_tag`, `Err(AbiError::CapabilityUnsupported)` if a cross-vessel send is attempted without `IPC_RADIO` (Tier 3, unless `Capability Gating` unlocks all), `Err(AbiError::NoCommNet)` during a CommNet blackout when `CommNet Required for Radio IPC` is active, or `Err(AbiError::StorageFull)` if all matching recipients already have `64` queued messages.

> **CommNet Blackout Enforcement (`kFSW Flight Software` Difficulty Settings)**
>
> When stock KSP CommNet is enabled:
> - **`CommNet Required for Archive`** *(default `true`)*: `Volume::Archive` operations (`read`, `read_into`, `write`, `delete`, `list`, `list_entries`) require an active KSC home link, returning `Err(AbiError::NoCommNet)` (`-5`) during blackout. Per-CPU `Volume::Flash` is always accessible offline.
> - **`CommNet Required for Radio IPC`** *(default `true`)*: Cross-vessel `ctx.ipc().send(...)` requires `IPC_RADIO` and either a direct/relay CommNet link between the vessels or both vessels connected to KSC, returning `Err(AbiError::NoCommNet)` (`-5`) during blackout. Same-vessel wired IPC is always available offline (even on Tier 1).

<div class="screenshot-placeholder">

> **[SCREENSHOT NEEDED: `images/api-ipc-dual-cpu-tags.png`]**
>
> **Scene:** Two-stage rocket on the launchpad or immediately after stage separation in flight, equipped with two `ModuleKFSWCore` computers (one on the booster, one on the upper stage).
> **Camera:** Exterior side view showing both `kFSW` flight computer parts (or the separating booster and upper stage) with the PAW open on one core showing its `kFSW CPU Tag` field.
> **UI State:** kFSW Terminal open displaying `TAG` / `LS` output or IPC log messages exchanged between `"booster"` and `"upper"` CPUs.
> **Must Show:** Dual-CPU configuration (`cpuTag` identity) and active IPC communication between cores.

</div>
