//! Host facade (`FlightContext`) and native test mock (`MockFlightContext`).

use alloc::boxed::Box;
use alloc::collections::{BTreeMap, VecDeque};
use alloc::format;
use alloc::string::String;
use alloc::vec::Vec;
use core::fmt::{self, Display, Write};
use core::ops::{Deref, DerefMut};

use krust_sys::AbiError;

use crate::fs_ipc::{validate_and_normalize_path, IpcMessage, Volume};

/// Diagnostic log severity matching `krust_sys::LOG_*`.
#[repr(u32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum LogLevel {
    Trace = krust_sys::LOG_TRACE,
    Debug = krust_sys::LOG_DEBUG,
    #[default]
    Info = krust_sys::LOG_INFO,
    Warn = krust_sys::LOG_WARN,
    Error = krust_sys::LOG_ERROR,
}

/// Recorded log message captured by [`MockFlightContext`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct LogEntry {
    pub level: LogLevel,
    pub message: String,
}

/// Recorded HUD banner message captured by [`MockFlightContext`].
#[derive(Clone, Debug, PartialEq)]
pub struct HudMessage {
    pub text: String,
    pub duration_s: f32,
    pub style: u32,
    pub rgba: u32,
}

#[inline]
pub(crate) fn truncate_utf8_len(s: &str, max_bytes: usize) -> usize {
    let mut end = s.len().min(max_bytes);
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    end
}

#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
const MAX_HOST_LOG_BYTES: usize = 4096;
#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
const MAX_HOST_HUD_BYTES: usize = 512;
#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
const MAX_HOST_STATUS_BYTES: usize = 4096;

/// Fixed-capacity UTF-8 writer avoiding heap allocation on the 50 Hz hot path.
#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
pub(crate) struct StackBuf<const N: usize> {
    buf: [u8; N],
    len: usize,
    overflow: bool,
}

#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
impl<const N: usize> StackBuf<N> {
    #[inline]
    pub(crate) const fn new() -> Self {
        Self {
            buf: [0u8; N],
            len: 0,
            overflow: false,
        }
    }

    #[inline]
    pub(crate) fn as_bytes(&self) -> &[u8] {
        &self.buf[..self.len]
    }
}

impl<const N: usize> Write for StackBuf<N> {
    fn write_str(&mut self, s: &str) -> fmt::Result {
        if self.overflow {
            return Err(fmt::Error);
        }
        let bytes = s.as_bytes();
        let avail = N - self.len;
        if bytes.len() <= avail {
            self.buf[self.len..self.len + bytes.len()].copy_from_slice(bytes);
            self.len += bytes.len();
            Ok(())
        } else {
            let take = truncate_utf8_len(s, avail);
            if take > 0 {
                self.buf[self.len..self.len + take].copy_from_slice(&bytes[..take]);
                self.len += take;
            }
            self.overflow = true;
            Err(fmt::Error)
        }
    }
}

/// Stack-first UTF-8 writer that spills once to heap (no double-formatting) and caps at `MAX`
/// bytes on a valid UTF-8 boundary.
#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
pub(crate) struct TruncatingHybridBuf<const STACK: usize, const MAX: usize> {
    stack: [u8; STACK],
    len: usize,
    heap: Option<Vec<u8>>,
    truncated: bool,
}

#[cfg_attr(not(target_arch = "wasm32"), allow(dead_code))]
impl<const STACK: usize, const MAX: usize> TruncatingHybridBuf<STACK, MAX> {
    #[inline]
    pub(crate) const fn new() -> Self {
        Self {
            stack: [0u8; STACK],
            len: 0,
            heap: None,
            truncated: false,
        }
    }

    #[inline]
    pub(crate) fn as_bytes(&self) -> &[u8] {
        match &self.heap {
            Some(buf) => buf.as_slice(),
            None => &self.stack[..self.len],
        }
    }
}

impl<const STACK: usize, const MAX: usize> Write for TruncatingHybridBuf<STACK, MAX> {
    fn write_str(&mut self, s: &str) -> fmt::Result {
        if self.truncated {
            return Err(fmt::Error);
        }
        let bytes = s.as_bytes();
        if let Some(heap) = &mut self.heap {
            let avail = MAX.saturating_sub(heap.len());
            if bytes.len() <= avail {
                heap.extend_from_slice(bytes);
                Ok(())
            } else {
                let take = truncate_utf8_len(s, avail);
                heap.extend_from_slice(&bytes[..take]);
                self.truncated = true;
                Err(fmt::Error)
            }
        } else {
            let stack_limit = STACK.min(MAX);
            let avail = stack_limit - self.len;
            if bytes.len() <= avail {
                self.stack[self.len..self.len + bytes.len()].copy_from_slice(bytes);
                self.len += bytes.len();
                Ok(())
            } else if STACK >= MAX {
                let take = truncate_utf8_len(s, avail);
                if take > 0 {
                    self.stack[self.len..self.len + take].copy_from_slice(&bytes[..take]);
                    self.len += take;
                }
                self.truncated = true;
                Err(fmt::Error)
            } else {
                let total_avail = MAX - self.len;
                let take = truncate_utf8_len(s, total_avail);
                let mut heap = Vec::with_capacity(self.len + take);
                heap.extend_from_slice(&self.stack[..self.len]);
                heap.extend_from_slice(&bytes[..take]);
                self.heap = Some(heap);
                if take < bytes.len() {
                    self.truncated = true;
                    Err(fmt::Error)
                } else {
                    Ok(())
                }
            }
        }
    }
}

#[cfg(target_arch = "wasm32")]
fn with_stack_formatted<const N: usize, R>(msg: impl Display, f: impl FnOnce(&[u8]) -> R) -> R {
    let mut stack = StackBuf::<N>::new();
    let _ = write!(&mut stack, "{msg}");
    f(stack.as_bytes())
}

#[cfg(target_arch = "wasm32")]
fn with_formatted_capped<const STACK: usize, const MAX: usize, R>(
    msg: impl Display,
    f: impl FnOnce(&[u8]) -> R,
) -> R {
    let mut buf = TruncatingHybridBuf::<STACK, MAX>::new();
    let _ = write!(&mut buf, "{msg}");
    f(buf.as_bytes())
}

/// Formats `msg` into a stack buffer with zero heap allocation (truncating on UTF-8 boundaries).
#[cfg(target_arch = "wasm32")]
pub(crate) fn wasm_log_stack_only(level: u32, msg: impl Display) {
    with_stack_formatted::<MAX_HOST_HUD_BYTES, _>(msg, |bytes| unsafe {
        let _ = krust_sys::host_log(level, bytes.as_ptr() as u32, bytes.len() as u32);
    });
}

type AddonHandler = Box<dyn Fn(u32, &[u8], &mut [u8]) -> Result<usize, AbiError>>;

#[derive(Default)]
pub(crate) struct MockState {
    logs: Vec<LogEntry>,
    hud_messages: Vec<HudMessage>,
    status: Option<String>,
    cycles_remaining: u64,
    pub(crate) world: crate::world::MockWorld,
    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) tracker: crate::handles::MockHandleTracker,
    pub(crate) flash_files: BTreeMap<String, Vec<u8>>,
    pub(crate) archive_files: BTreeMap<String, Vec<u8>>,
    pub(crate) ipc_inbox: VecDeque<IpcMessage>,
    pub(crate) ipc_outbox: Vec<(String, u32, Vec<u8>)>,
    pub(crate) addon_handlers: BTreeMap<u32, AddonHandler>,
}

pub(crate) enum ContextBackend {
    #[cfg(target_arch = "wasm32")]
    Wasm,
    Mock(MockState),
}

/// Owned facade providing access to host logging, HUD, status strip, cycle budget, and M5 world APIs.
///
/// On `wasm32-unknown-unknown`, [`FlightContext::new_wasm`] dispatches straight to `krust_sys`
/// host imports with zero heap allocation for messages that fit in the stack buffer.
pub struct FlightContext {
    pub(crate) backend: ContextBackend,
}

impl FlightContext {
    /// Creates a zero-allocation WASM-backed flight context.
    #[cfg(target_arch = "wasm32")]
    #[inline]
    pub const fn new_wasm() -> Self {
        Self {
            backend: ContextBackend::Wasm,
        }
    }

    #[inline]
    pub(crate) fn new_mock_internal() -> Self {
        Self {
            backend: ContextBackend::Mock(MockState::default()),
        }
    }

    /// Writes a formatted diagnostic line to the host terminal / log.
    pub fn log(&mut self, level: LogLevel, msg: impl Display) {
        match &mut self.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                with_formatted_capped::<512, MAX_HOST_LOG_BYTES, _>(msg, |bytes| unsafe {
                    let _ = krust_sys::host_log(
                        level as u32,
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                    );
                });
            }
            ContextBackend::Mock(state) => {
                state.logs.push(LogEntry {
                    level,
                    message: format!("{msg}"),
                });
            }
        }
    }

    #[inline]
    pub fn trace(&mut self, msg: impl Display) {
        self.log(LogLevel::Trace, msg);
    }

    #[inline]
    pub fn debug(&mut self, msg: impl Display) {
        self.log(LogLevel::Debug, msg);
    }

    #[inline]
    pub fn info(&mut self, msg: impl Display) {
        self.log(LogLevel::Info, msg);
    }

    #[inline]
    pub fn warn(&mut self, msg: impl Display) {
        self.log(LogLevel::Warn, msg);
    }

    #[inline]
    pub fn error(&mut self, msg: impl Display) {
        self.log(LogLevel::Error, msg);
    }

    /// Shows a brief HUD banner message using default style and opaque white tint.
    #[inline]
    pub fn hud(&mut self, msg: impl Display, duration_s: f32) {
        self.hud_styled(msg, duration_s, 0, 0xFFFF_FFFF);
    }

    /// Shows a brief styled HUD banner message (`rgba = 0xRRGGBBAA`).
    pub fn hud_styled(&mut self, msg: impl Display, duration_s: f32, style: u32, rgba: u32) {
        let duration = if duration_s.is_finite() && duration_s > 0.0 {
            duration_s
        } else {
            0.0
        };
        match &mut self.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                with_stack_formatted::<MAX_HOST_HUD_BYTES, _>(msg, |bytes| unsafe {
                    let _ = krust_sys::host_hud_text(
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                        duration,
                        style,
                        rgba,
                    );
                });
            }
            ContextBackend::Mock(state) => {
                state.hud_messages.push(HudMessage {
                    text: format!("{msg}"),
                    duration_s: duration,
                    style,
                    rgba,
                });
            }
        }
    }

    /// Updates the single-line status string displayed on the compact Flight Strip.
    pub fn set_status(&mut self, msg: impl Display) {
        match &mut self.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                with_formatted_capped::<160, MAX_HOST_STATUS_BYTES, _>(msg, |bytes| unsafe {
                    let _ = krust_sys::host_set_status(bytes.as_ptr() as u32, bytes.len() as u32);
                });
            }
            ContextBackend::Mock(state) => {
                state.status = Some(format!("{msg}"));
            }
        }
    }

    /// Returns the remaining instruction fuel/cycle budget for the current guest call.
    pub fn cycles_remaining(&self) -> u64 {
        match &self.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => unsafe { krust_sys::host_fuel_remaining() },
            ContextBackend::Mock(state) => state.cycles_remaining,
        }
    }

    /// Invokes a host-registered C# addon bridge endpoint (`docs/KWASM_ABI.md` §5.8).
    ///
    /// Passes `input` bytes to `(addon_id, op_id)` and writes any response bytes into `out`,
    /// returning the number of bytes written.
    pub fn addon_call(
        &self,
        addon_id: u32,
        op_id: u32,
        input: &[u8],
        out: &mut [u8],
    ) -> Result<usize, AbiError> {
        match &self.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let in_len = u32::try_from(input.len()).map_err(|_| AbiError::InvalidArg)?;
                let out_cap = u32::try_from(out.len()).map_err(|_| AbiError::InvalidArg)?;
                let in_ptr = if input.is_empty() { 0 } else { input.as_ptr() as u32 };
                let out_ptr = if out.is_empty() { 0 } else { out.as_mut_ptr() as u32 };
                let ret = unsafe {
                    krust_sys::host_addon_call(addon_id, op_id, in_ptr, in_len, out_ptr, out_cap)
                };
                if ret < 0 {
                    return Err(AbiError::from_i32(ret));
                }
                let written = ret as usize;
                if written > out.len() {
                    return Err(AbiError::Internal);
                }
                Ok(written)
            }
            ContextBackend::Mock(state) => {
                const MAX_ADDON_PAYLOAD_BYTES: usize = 262_144;
                if input.len() > MAX_ADDON_PAYLOAD_BYTES || out.len() > MAX_ADDON_PAYLOAD_BYTES {
                    return Err(AbiError::InvalidArg);
                }
                match state.addon_handlers.get(&addon_id) {
                    Some(handler) => {
                        let written = handler(op_id, input, out)?;
                        if written > out.len() {
                            return Err(AbiError::Internal);
                        }
                        Ok(written)
                    }
                    None => Err(AbiError::Unsupported),
                }
            }
        }
    }
}

/// Native unit-test wrapper owning an in-memory mock [`FlightContext`].
pub struct MockFlightContext {
    inner: FlightContext,
}

impl Default for MockFlightContext {
    fn default() -> Self {
        Self::new()
    }
}

impl MockFlightContext {
    pub fn new() -> Self {
        Self {
            inner: FlightContext::new_mock_internal(),
        }
    }

    #[inline]
    pub fn ctx(&mut self) -> &mut FlightContext {
        &mut self.inner
    }

    #[inline]
    fn mock_state(&self) -> &MockState {
        match &self.inner.backend {
            ContextBackend::Mock(state) => state,
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => unreachable!("MockFlightContext always uses mock backend"),
        }
    }

    #[inline]
    fn mock_state_mut(&mut self) -> &mut MockState {
        match &mut self.inner.backend {
            ContextBackend::Mock(state) => state,
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => unreachable!("MockFlightContext always uses mock backend"),
        }
    }

    #[inline]
    pub fn logs(&self) -> &[LogEntry] {
        &self.mock_state().logs
    }

    #[inline]
    pub fn hud_messages(&self) -> &[HudMessage] {
        &self.mock_state().hud_messages
    }

    #[inline]
    pub fn status(&self) -> Option<&str> {
        self.mock_state().status.as_deref()
    }

    #[inline]
    pub fn last_log(&self) -> Option<&LogEntry> {
        self.mock_state().logs.last()
    }

    #[inline]
    pub fn set_cycles_remaining(&mut self, cycles: u64) {
        self.mock_state_mut().cycles_remaining = cycles;
    }

    #[inline]
    pub fn mock_world(&self) -> &crate::world::MockWorld {
        &self.mock_state().world
    }

    #[inline]
    pub fn mock_world_mut(&mut self) -> &mut crate::world::MockWorld {
        &mut self.mock_state_mut().world
    }

    #[inline]
    pub fn live_handle_count(&self) -> usize {
        #[cfg(not(target_arch = "wasm32"))]
        {
            self.mock_state().tracker.live_count()
        }
        #[cfg(target_arch = "wasm32")]
        {
            0
        }
    }

    #[inline]
    pub fn released_handles(&self) -> Vec<u64> {
        #[cfg(not(target_arch = "wasm32"))]
        {
            self.mock_state().tracker.released_handles()
        }
        #[cfg(target_arch = "wasm32")]
        {
            Vec::new()
        }
    }

    pub fn clear_world(&mut self) {
        let state = self.mock_state_mut();
        state.world = crate::world::MockWorld::default();
        #[cfg(not(target_arch = "wasm32"))]
        state.tracker.clear();
    }

    pub fn seed_file(&mut self, vol: Volume, path: &str, data: &[u8]) {
        let norm = validate_and_normalize_path(path).expect("seed_file: invalid virtual path");
        let state = self.mock_state_mut();
        match vol {
            Volume::Flash => {
                state.flash_files.insert(norm, data.to_vec());
            }
            Volume::Archive => {
                state.archive_files.insert(norm, data.to_vec());
            }
        }
    }

    pub fn mock_file(&self, vol: Volume, path: &str) -> Option<&[u8]> {
        let norm = validate_and_normalize_path(path).ok()?;
        let state = self.mock_state();
        match vol {
            Volume::Flash => state.flash_files.get(&norm).map(Vec::as_slice),
            Volume::Archive => state.archive_files.get(&norm).map(Vec::as_slice),
        }
    }

    pub fn push_mock_ipc(&mut self, sender: &str, channel: u32, data: &[u8]) {
        assert!(
            !sender.chars().any(char::is_control),
            "push_mock_ipc: sender must not contain control characters"
        );
        let trimmed = sender.trim();
        assert!(
            trimmed.len() <= crate::fs_ipc::MAX_IPC_TAG_BYTES,
            "push_mock_ipc: sender exceeds MAX_IPC_TAG_BYTES"
        );
        assert!(
            data.len() <= crate::fs_ipc::MAX_IPC_PAYLOAD_BYTES,
            "push_mock_ipc: payload exceeds MAX_IPC_PAYLOAD_BYTES"
        );
        let effective_sender = if trimmed.is_empty() {
            "cpu_mock"
        } else {
            trimmed
        };
        self.mock_state_mut().ipc_inbox.push_back(IpcMessage {
            sender: String::from(effective_sender),
            channel,
            data: data.to_vec(),
        });
    }

    pub fn mock_ipc_outbox(&self) -> &[(String, u32, Vec<u8>)] {
        &self.mock_state().ipc_outbox
    }

    pub fn clear_mock_ipc_outbox(&mut self) {
        self.mock_state_mut().ipc_outbox.clear();
    }

    /// Registers a mock handler for [`FlightContext::addon_call`] under `addon_id`.
    ///
    /// Overwrites any previously registered handler for the same `addon_id`.
    pub fn register_addon_handler(
        &mut self,
        addon_id: u32,
        handler: impl Fn(u32, &[u8], &mut [u8]) -> Result<usize, AbiError> + 'static,
    ) {
        self.mock_state_mut()
            .addon_handlers
            .insert(addon_id, Box::new(handler));
    }

    /// Unregisters the mock addon handler for `addon_id`, returning `true` if one was present.
    pub fn unregister_addon_handler(&mut self, addon_id: u32) -> bool {
        self.mock_state_mut()
            .addon_handlers
            .remove(&addon_id)
            .is_some()
    }

    /// Removes all registered mock addon handlers.
    pub fn clear_addon_handlers(&mut self) {
        self.mock_state_mut().addon_handlers.clear();
    }

    pub fn clear(&mut self) {
        let state = self.mock_state_mut();
        state.logs.clear();
        state.hud_messages.clear();
        state.status = None;
        state.flash_files.clear();
        state.archive_files.clear();
        state.ipc_inbox.clear();
        state.ipc_outbox.clear();
    }
}

impl Deref for MockFlightContext {
    type Target = FlightContext;

    #[inline]
    fn deref(&self) -> &Self::Target {
        &self.inner
    }
}

impl DerefMut for MockFlightContext {
    #[inline]
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.inner
    }
}
