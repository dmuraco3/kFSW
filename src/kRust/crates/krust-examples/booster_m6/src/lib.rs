#![cfg_attr(not(test), no_std)]

//! Reference Milestone 6 `kRust` booster flight software: `BoosterM6`.
//!
//! Demonstrates `no_std` + `postcard` state persistence, bounded IPC receive loop
//! waiting for `"STAGE_SEP"` on channel `1`, virtual `Flash` handoff logging, and
//! independent cooked-steering retrograde separation burn.

extern crate alloc;

#[cfg(all(target_arch = "wasm32", not(test)))]
mod wasm_alloc {
    use core::alloc::{GlobalAlloc, Layout};
    use core::cell::UnsafeCell;
    use core::ptr;

    #[repr(C)]
    struct BlockHeader {
        total_size: usize,
        next: *mut BlockHeader,
    }

    struct FreeListHeap {
        head: *mut BlockHeader,
    }

    struct WasmAllocator(UnsafeCell<FreeListHeap>);

    // SAFETY: `wasm32-unknown-unknown` guest execution in `wasmi` is single-threaded.
    unsafe impl Sync for WasmAllocator {}

    #[global_allocator]
    static ALLOCATOR: WasmAllocator = WasmAllocator(UnsafeCell::new(FreeListHeap {
        head: ptr::null_mut(),
    }));

    const MIN_BLOCK_SIZE: usize = 16;
    const HEADER_TAG_BYTES: usize = 8;
    const WASM_PAGE_BYTES: usize = 65_536;

    #[inline]
    fn align_up(val: usize, align: usize) -> Option<usize> {
        let mask = align - 1;
        val.checked_add(mask).map(|v| v & !mask)
    }

    unsafe fn insert_free_block(heap: &mut FreeListHeap, block: *mut BlockHeader, size: usize) {
        (*block).total_size = size;
        let block_addr = block as usize;

        let mut prev: *mut BlockHeader = ptr::null_mut();
        let mut curr = heap.head;
        while !curr.is_null() && (curr as usize) < block_addr {
            prev = curr;
            curr = (*curr).next;
        }

        (*block).next = curr;
        if prev.is_null() {
            heap.head = block;
        } else {
            (*prev).next = block;
        }

        if !curr.is_null() && block_addr + (*block).total_size == (curr as usize) {
            (*block).total_size += (*curr).total_size;
            (*block).next = (*curr).next;
        }

        if !prev.is_null() && (prev as usize) + (*prev).total_size == block_addr {
            (*prev).total_size += (*block).total_size;
            (*prev).next = (*block).next;
        }
    }

    unsafe fn try_alloc_from_list(heap: &mut FreeListHeap, size: usize, align: usize) -> *mut u8 {
        let eff_align = align.max(8);
        let mut prev: *mut BlockHeader = ptr::null_mut();
        let mut curr = heap.head;

        while !curr.is_null() {
            let chunk_addr = curr as usize;
            let chunk_size = (*curr).total_size;
            let Some(min_user) = chunk_addr.checked_add(HEADER_TAG_BYTES) else {
                prev = curr;
                curr = (*curr).next;
                continue;
            };
            let Some(user_addr) = align_up(min_user, eff_align) else {
                return ptr::null_mut();
            };
            let Some(raw_end) = user_addr.checked_add(size) else {
                return ptr::null_mut();
            };
            let Some(aligned_end) = align_up(raw_end, 8) else {
                return ptr::null_mut();
            };
            let needed_total = (aligned_end - chunk_addr).max(MIN_BLOCK_SIZE);

            if chunk_size >= needed_total {
                let next_free = (*curr).next;
                let rem = chunk_size - needed_total;
                let used_total = if rem >= MIN_BLOCK_SIZE {
                    let tail = (chunk_addr + needed_total) as *mut BlockHeader;
                    (*tail).total_size = rem;
                    (*tail).next = next_free;
                    if prev.is_null() {
                        heap.head = tail;
                    } else {
                        (*prev).next = tail;
                    }
                    needed_total
                } else {
                    if prev.is_null() {
                        heap.head = next_free;
                    } else {
                        (*prev).next = next_free;
                    }
                    chunk_size
                };

                let tag_ptr = (user_addr - HEADER_TAG_BYTES) as *mut usize;
                tag_ptr.write(chunk_addr);
                tag_ptr.add(1).write(used_total);
                return user_addr as *mut u8;
            }

            prev = curr;
            curr = (*curr).next;
        }

        ptr::null_mut()
    }

    unsafe impl GlobalAlloc for WasmAllocator {
        unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
            if layout.size() == 0 {
                return layout.align() as *mut u8;
            }
            let heap = &mut *self.0.get();
            let ptr = try_alloc_from_list(heap, layout.size(), layout.align());
            if !ptr.is_null() {
                return ptr;
            }

            let eff_align = layout.align().max(8);
            let Some(worst_case) = HEADER_TAG_BYTES
                .checked_add(eff_align)
                .and_then(|v| v.checked_add(layout.size()))
                .and_then(|v| v.checked_add(8))
            else {
                return ptr::null_mut();
            };
            let pages = worst_case.div_ceil(WASM_PAGE_BYTES).max(1);
            let prev_pages = core::arch::wasm32::memory_grow(0, pages);
            if prev_pages == usize::MAX {
                return ptr::null_mut();
            }

            let new_addr = prev_pages * WASM_PAGE_BYTES;
            let new_bytes = pages * WASM_PAGE_BYTES;
            insert_free_block(heap, new_addr as *mut BlockHeader, new_bytes);
            try_alloc_from_list(heap, layout.size(), layout.align())
        }

        unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
            if ptr.is_null() || layout.size() == 0 {
                return;
            }
            let tag_ptr = (ptr as usize - HEADER_TAG_BYTES) as *const usize;
            let chunk_addr = tag_ptr.read();
            let total_size = tag_ptr.add(1).read();
            let heap = &mut *self.0.get();
            insert_free_block(heap, chunk_addr as *mut BlockHeader, total_size);
        }
    }
}

use alloc::format;
use alloc::string::String;
use core::fmt::Write as _;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

const FLASH_LOG_PATH: &str = "booster_log.txt";
const MAX_FLASH_LOG_BYTES: usize = 16 * 1024;
const STAGE_SEP_CHANNEL: u32 = 1;
const STAGE_SEP_PAYLOAD: &[u8] = b"STAGE_SEP";
const MAX_IPC_POLL_PER_TICK: usize = 16;
const SEP_BURN_THROTTLE: f32 = 0.25;

fn default_sep_burn_duration_s() -> f64 {
    3.0
}

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Standby,
    Active,
    BurnComplete,
}

impl Phase {
    const fn as_str(self) -> &'static str {
        match self {
            Self::Standby => "Standby",
            Self::Active => "Active",
            Self::BurnComplete => "BurnComplete",
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct BoosterState {
    #[serde(default)]
    pub phase: Phase,
    #[serde(default)]
    pub handoff_received: bool,
    #[serde(default)]
    pub handoff_sender: String,
    #[serde(default)]
    pub handoff_ut: Option<f64>,
    #[serde(default)]
    pub handoff_channel: u32,
    #[serde(default)]
    pub flash_logged: bool,
    #[serde(default = "default_sep_burn_duration_s")]
    pub sep_burn_duration_s: f64,
    #[serde(default)]
    pub last_error: Option<String>,
}

impl Default for BoosterState {
    fn default() -> Self {
        Self {
            phase: Phase::Standby,
            handoff_received: false,
            handoff_sender: String::new(),
            handoff_ut: None,
            handoff_channel: 0,
            flash_logged: false,
            sep_burn_duration_s: default_sep_burn_duration_s(),
            last_error: None,
        }
    }
}

pub struct BoosterM6 {
    state: BoosterState,
}

impl BoosterM6 {
    fn append_flash_log(&mut self, ctx: &mut FlightContext, line: &str) {
        let mut content = match ctx.fs().read(Volume::Flash, FLASH_LOG_PATH) {
            Ok(bytes) => String::from_utf8(bytes).unwrap_or_default(),
            Err(AbiError::NotFound) => String::new(),
            Err(err) => {
                self.state.last_error = Some(format!("flash_read:{err}"));
                return;
            }
        };

        if content.len().saturating_add(line.len()) > MAX_FLASH_LOG_BYTES {
            content.clear();
        }
        content.push_str(line);

        match ctx
            .fs()
            .write(Volume::Flash, FLASH_LOG_PATH, content.as_bytes())
        {
            Ok(()) => self.state.flash_logged = true,
            Err(err) => self.state.last_error = Some(format!("flash_write:{err}")),
        }
    }

    fn accept_handoff(
        &mut self,
        ctx: &mut FlightContext,
        tlm: &TelemetryFrame,
        sender: String,
        channel: u32,
    ) {
        self.state.handoff_received = true;
        self.state.handoff_sender = sender;
        self.state.handoff_ut = tlm.ut.is_finite().then_some(tlm.ut);
        self.state.handoff_channel = channel;
        self.state.phase = Phase::Active;
        self.state.last_error = None;

        let line = format!(
            "HANDOFF sender={} ch={} ut={:.2}\n",
            self.state.handoff_sender, self.state.handoff_channel, tlm.ut
        );
        self.append_flash_log(ctx, &line);
        ctx.info(format_args!(
            "BoosterM6 received STAGE_SEP from '{}' on channel {} at UT={:.2}",
            self.state.handoff_sender, self.state.handoff_channel, tlm.ut
        ));
    }

    fn push_json_escaped(out: &mut String, s: &str) {
        out.push('"');
        for ch in s.chars() {
            match ch {
                '"' => out.push_str("\\\""),
                '\\' => out.push_str("\\\\"),
                '\n' => out.push_str("\\n"),
                '\r' => out.push_str("\\r"),
                '\t' => out.push_str("\\t"),
                c if (c as u32) < 0x20 => {
                    let _ = write!(out, "\\u{:04x}", c as u32);
                }
                c => out.push(c),
            }
        }
        out.push('"');
    }

    fn format_status_json(&self) -> String {
        let mut out = String::with_capacity(224);
        out.push_str("{\"phase\":\"");
        out.push_str(self.state.phase.as_str());
        out.push_str("\",\"handoff_received\":");
        out.push_str(if self.state.handoff_received {
            "true"
        } else {
            "false"
        });
        out.push_str(",\"handoff_sender\":");
        Self::push_json_escaped(&mut out, &self.state.handoff_sender);
        let _ = write!(out, ",\"handoff_channel\":{}", self.state.handoff_channel);
        out.push_str(",\"handoff_ut\":");
        match self.state.handoff_ut {
            Some(ut) if ut.is_finite() => {
                let _ = write!(out, "{ut:.3}");
            }
            _ => out.push_str("null"),
        }
        out.push_str(",\"flash_logged\":");
        out.push_str(if self.state.flash_logged {
            "true"
        } else {
            "false"
        });
        let dur = if self.state.sep_burn_duration_s.is_finite() {
            self.state.sep_burn_duration_s
        } else {
            default_sep_burn_duration_s()
        };
        let _ = write!(out, ",\"sep_burn_duration_s\":{dur:.2}");
        out.push_str(",\"last_error\":");
        match &self.state.last_error {
            Some(err) => Self::push_json_escaped(&mut out, err),
            None => out.push_str("null"),
        }
        out.push('}');
        out
    }
}

#[krust::commands]
impl BoosterM6 {
    /// Return booster flight computer status as JSON.
    #[krust::command(name = "booster_status")]
    fn booster_status(&mut self, _ctx: &mut FlightContext) -> Result<String, String> {
        Ok(self.format_status_json())
    }
}

#[krust::app(commands, no_std, codec = "postcard")]
impl FlightSoftware for BoosterM6 {
    type State = BoosterState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        let mut app = Self {
            state: BoosterState::default(),
            };
        app.append_flash_log(ctx, "BOOSTER_BOOT\n");
        ctx.info("BoosterM6 initialized (no_std + postcard). Commands: booster_status");
        ctx.set_status("STANDBY | Waiting IPC");
        app
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if !self.state.handoff_received {
            let mut sender_buf = [0u8; 128];
            let mut data_buf = [0u8; 256];
            for _ in 0..MAX_IPC_POLL_PER_TICK {
                match ctx.ipc().recv_into(&mut sender_buf, &mut data_buf) {
                    Ok(Some((s_len, channel, d_len))) => {
                        if channel == STAGE_SEP_CHANNEL && &data_buf[..d_len] == STAGE_SEP_PAYLOAD {
                            let sender = String::from(
                                core::str::from_utf8(&sender_buf[..s_len]).unwrap_or("unknown"),
                            );
                            self.accept_handoff(ctx, tlm, sender, channel);
                            break;
                        }
                    }
                    Ok(None) => break,
                    Err(AbiError::BufferTooSmall) => match ctx.ipc().recv() {
                        Ok(Some(msg)) => {
                            if msg.channel == STAGE_SEP_CHANNEL
                                && msg.data.as_slice() == STAGE_SEP_PAYLOAD
                            {
                                self.accept_handoff(ctx, tlm, msg.sender, msg.channel);
                                break;
                            }
                        }
                        Ok(None) => break,
                        Err(err) => {
                            self.state.last_error = Some(format!("ipc_recv:{err}"));
                            break;
                        }
                    },
                    Err(err) => {
                        self.state.last_error = Some(format!("ipc_recv:{err}"));
                        break;
                    }
                }
            }
        }

        match self.state.phase {
            Phase::Standby => {
                if tlm.tick_count % 25 == 0 {
                    ctx.set_status("STANDBY | Waiting IPC");
                }
            }
            Phase::Active => {
                cmd.steer_srf_retrograde(tlm);
                let Some(start) = self.state.handoff_ut.filter(|ut| ut.is_finite()) else {
                    cmd.set_throttle(0.0);
                    self.state.phase = Phase::BurnComplete;
                    ctx.warn("BoosterM6 active phase missing valid handoff_ut; completing burn safely.");
                    ctx.set_status("BOOSTER | Burn Complete");
                    return;
                };
                let burn_dur = if self.state.sep_burn_duration_s.is_finite() {
                    self.state.sep_burn_duration_s.max(0.0)
                } else {
                    default_sep_burn_duration_s()
                };
                let elapsed = if tlm.ut.is_finite() {
                    (tlm.ut - start).max(0.0)
                } else {
                    burn_dur
                };
                if elapsed < burn_dur {
                    cmd.set_throttle(SEP_BURN_THROTTLE);
                    ctx.set_status(format_args!(
                        "BOOSTER ACTIVE | Retro {:.1}s",
                        (burn_dur - elapsed).max(0.0)
                    ));
                } else {
                    cmd.set_throttle(0.0);
                    self.state.phase = Phase::BurnComplete;
                    ctx.info("BoosterM6 separation burn complete.");
                    ctx.set_status("BOOSTER | Burn Complete");
                }
            }
            Phase::BurnComplete => {
                cmd.steer_srf_retrograde(tlm);
                cmd.set_throttle(0.0);
                if tlm.tick_count % 50 == 0 {
                    ctx.set_status("BOOSTER | Burn Complete");
                }
            }
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        ctx.warn(format_args!(
            "BoosterM6 abort ({reason}); falling back to host abort."
        ));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        ctx.info(format_args!(
            "BoosterM6 restored (phase={:?}, handoff_received={}).",
            state.phase, state.handoff_received
        ));
        Self { state }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn retro_tlm(ut: f64) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::new();
        tlm.ut = ut;
        tlm.met = ut;
        tlm.dt = 0.02;
        tlm.altitude_asl = 20_000.0;
        tlm.pos_eci = Vec3d::new(620_000.0, 0.0, 0.0);
        tlm.vel_srf = Vec3d::new(0.0, 400.0, 0.0);
        tlm.vel_eci = Vec3d::new(0.0, 575.0, 0.0);
        tlm.situation = Situation::Flying;
        tlm
    }

    #[test]
    fn standby_ignores_unrelated_ipc_and_drains_bounded_spam() {
        let mut mock = MockFlightContext::new();
        let mut app = BoosterM6::init(mock.ctx());
        assert_eq!(app.state().phase, Phase::Standby);
        assert!(app.state().flash_logged);
        assert_eq!(
            mock.mock_file(Volume::Flash, FLASH_LOG_PATH),
            Some(b"BOOSTER_BOOT\n".as_slice())
        );

        // Push 20 noise messages followed by a valid STAGE_SEP on channel 1.
        for i in 0..20 {
            mock.push_mock_ipc("spammer", 2, format!("noise-{i}").as_bytes());
        }
        mock.push_mock_ipc("upper", STAGE_SEP_CHANNEL, STAGE_SEP_PAYLOAD);

        // Tick 1 drains at most 16 messages -> still Standby, no throttle/steering commanded.
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &retro_tlm(10.0), &mut cmd);
        assert_eq!(app.state().phase, Phase::Standby);
        assert!(!app.state().handoff_received);
        assert_eq!(cmd.mode_flags, ModeFlags::empty());

        // Tick 2 drains the remaining 4 noise messages + STAGE_SEP -> Active!
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &retro_tlm(12.0), &mut cmd);
        assert_eq!(app.state().phase, Phase::Active);
        assert!(app.state().handoff_received);
        assert_eq!(app.state().handoff_sender, "upper");
        assert_eq!(app.state().handoff_channel, 1);
        assert_eq!(app.state().handoff_ut, Some(12.0));
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));
        assert!((cmd.throttle - SEP_BURN_THROTTLE).abs() < 1e-6);

        let nose = cmd.cooked_target_eci.rotate_vec(Vec3d::UNIT_X);
        assert!(nose.y < -0.99);

        let log = core::str::from_utf8(mock.mock_file(Volume::Flash, FLASH_LOG_PATH).unwrap())
            .unwrap();
        assert!(log.contains("BOOSTER_BOOT"));
        assert!(log.contains("HANDOFF sender=upper ch=1 ut=12.00"));
    }

    #[test]
    fn separation_burn_completes_after_duration_and_cuts_throttle() {
        let mut mock = MockFlightContext::new();
        let mut app = BoosterM6::init(mock.ctx());
        mock.push_mock_ipc("upper", 1, b"STAGE_SEP");

        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &retro_tlm(50.0), &mut cmd);
        assert_eq!(app.state().phase, Phase::Active);
        assert!((cmd.throttle - SEP_BURN_THROTTLE).abs() < 1e-6);

        // Mid-burn at +1.5s keeps burning.
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &retro_tlm(51.5), &mut cmd);
        assert_eq!(app.state().phase, Phase::Active);
        assert!((cmd.throttle - SEP_BURN_THROTTLE).abs() < 1e-6);

        // At +3.0s transitions to BurnComplete and cuts throttle while keeping retrograde hold.
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &retro_tlm(53.0), &mut cmd);
        assert_eq!(app.state().phase, Phase::BurnComplete);
        assert_eq!(cmd.throttle, 0.0);
        assert!(cmd.mode_flags.contains(ModeFlags::COOKED_STEERING));

        let status = app.booster_status(mock.ctx()).unwrap();
        assert!(status.contains(r#""phase":"BurnComplete""#));
        assert!(status.contains(r#""handoff_received":true"#));
        assert!(status.contains(r#""handoff_sender":"upper""#));

        // Postcard round-trip preserves state cleanly.
        let bytes = postcard::to_allocvec(app.state()).unwrap();
        let decoded: BoosterState = postcard::from_bytes(&bytes).unwrap();
        let restored = BoosterM6::restore(mock.ctx(), decoded);
        assert_eq!(restored.state(), app.state());
    }

    #[test]
    fn restored_active_without_valid_handoff_ut_completes_burn_safely() {
        for bad_ut in [None, Some(f64::NAN), Some(f64::INFINITY)] {
            let mut mock = MockFlightContext::new();
            let state = BoosterState {
                phase: Phase::Active,
                handoff_received: true,
                handoff_sender: String::from("upper"),
                handoff_ut: bad_ut,
                handoff_channel: STAGE_SEP_CHANNEL,
                ..BoosterState::default()
            };
            let mut restored = BoosterM6::restore(mock.ctx(), state);

            let mut cmd = ControlCommand::new();
            restored.tick(mock.ctx(), &retro_tlm(100.0), &mut cmd);
            assert_eq!(restored.state().phase, Phase::BurnComplete);
            assert_eq!(cmd.throttle, 0.0);
        }
    }
}
