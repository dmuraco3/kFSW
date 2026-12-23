#![cfg_attr(not(test), no_std)]

//! Reference Milestone 6 `kRust` upper-stage flight software: `UpperM6`.
//!
//! Demonstrates `no_std` + `postcard` state persistence, `krust::task::Executor`
//! cooperative `async` tasks (auto-stager + tumble watchdog) re-armed on `restore()`,
//! virtual `Flash` flight logging, and Inter-CPU Messaging (IPC) stage handoff.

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

        // Coalesce with next block if contiguous.
        if !curr.is_null() && block_addr + (*block).total_size == (curr as usize) {
            (*block).total_size += (*curr).total_size;
            (*block).next = (*curr).next;
        }

        // Coalesce with previous block if contiguous.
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
use alloc::rc::Rc;
use alloc::string::String;
use core::cell::Cell;
use core::f64::consts::FRAC_PI_2;
use core::fmt::Write as _;
use krust::prelude::*;
use serde::{Deserialize, Serialize};

const FLASH_LOG_PATH: &str = "upper_log.txt";
const MAX_FLASH_LOG_BYTES: usize = 16 * 1024;
const BOOSTER_IPC_TARGET: &str = "booster";
const STAGE_SEP_CHANNEL: u32 = 1;
const STAGE_SEP_PAYLOAD: &[u8] = b"STAGE_SEP";

fn default_pitch_deg() -> f32 {
    90.0
}

#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum Phase {
    #[default]
    Ascent,
    Staged,
    WatchdogTriggered,
}

impl Phase {
    const fn as_str(self) -> &'static str {
        match self {
            Self::Ascent => "Ascent",
            Self::Staged => "Staged",
            Self::WatchdogTriggered => "WatchdogTriggered",
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct UpperState {
    #[serde(default)]
    pub phase: Phase,
    #[serde(default)]
    pub staged: bool,
    #[serde(default)]
    pub stage_sep_ut: Option<f64>,
    #[serde(default)]
    pub ipc_sent: bool,
    #[serde(default)]
    pub flash_logged: bool,
    #[serde(default)]
    pub watchdog_tripped: bool,
    #[serde(default)]
    pub pending_stage_trigger: bool,
    #[serde(default = "default_pitch_deg")]
    pub target_pitch_deg: f32,
    #[serde(default)]
    pub last_error: Option<String>,
}

impl Default for UpperState {
    fn default() -> Self {
        Self {
            phase: Phase::Ascent,
            staged: false,
            stage_sep_ut: None,
            ipc_sent: false,
            flash_logged: false,
            watchdog_tripped: false,
            pending_stage_trigger: false,
            target_pitch_deg: default_pitch_deg(),
            last_error: None,
        }
    }
}

pub struct UpperM6 {
    state: UpperState,
    executor: Executor,
    auto_stage_req: Rc<Cell<bool>>,
    watchdog_abort_req: Rc<Cell<bool>>,
    commanded_throttle: Rc<Cell<f32>>,
    auto_stage_handle: Option<TaskHandle>,
}

impl UpperM6 {
    const GRAVITY_TURN_END_ALT_M: f64 = 45_000.0;
    const MIN_PITCH_DEG: f64 = 5.0;
    const TARGET_AP_M: f64 = 85_000.0;
    const STAGE_DEBOUNCE_S: f64 = 0.5;
    const WATCHDOG_DURATION_S: f64 = 2.0;
    const WATCHDOG_MIN_ALT_M: f64 = 500.0;
    const WATCHDOG_MAX_ERR_DEG: f64 = 35.0;
    const WATCHDOG_MAX_RATE_RAD_S: f64 = 2.5;

    fn append_flash_log(&mut self, ctx: &mut FlightContext, line: &str) -> Option<String> {
        let mut content = match ctx.fs().read(Volume::Flash, FLASH_LOG_PATH) {
            Ok(bytes) => String::from_utf8(bytes).unwrap_or_default(),
            Err(AbiError::NotFound) => String::new(),
            Err(err) => {
                let msg = format!("flash_read:{err}");
                self.state.last_error = Some(msg.clone());
                return Some(msg);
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
            Ok(()) => {
                self.state.flash_logged = true;
                None
            }
            Err(err) => {
                let msg = format!("flash_write:{err}");
                self.state.last_error = Some(msg.clone());
                Some(msg)
            }
        }
    }

    fn spawn_background_tasks(
        state: &UpperState,
        executor: &mut Executor,
        auto_stage_req: &Rc<Cell<bool>>,
        watchdog_abort_req: &Rc<Cell<bool>>,
        commanded_throttle: &Rc<Cell<f32>>,
    ) -> Option<TaskHandle> {
        let tripped = state.watchdog_tripped || state.phase == Phase::WatchdogTriggered;
        let auto_stage_handle = if !state.staged && !tripped {
            let stage_flag = Rc::clone(auto_stage_req);
            let throttle_cmd = Rc::clone(commanded_throttle);
            let mut saw_thrust = false;
            Some(executor.spawn(async move {
                wait_for_duration(Self::STAGE_DEBOUNCE_S, move |tlm| {
                    if tlm.situation == Situation::Prelaunch || tlm.current_stage <= 0 {
                        return false;
                    }
                    let throttle_active =
                        tlm.apoapsis < Self::TARGET_AP_M && throttle_cmd.get() > 0.0;
                    if throttle_active
                        && tlm.max_thrust.is_finite()
                        && tlm.current_thrust.is_finite()
                        && tlm.max_thrust > 1.0
                        && tlm.current_thrust > 1.0
                    {
                        saw_thrust = true;
                    }
                    let thrust_dropped = throttle_active
                        && saw_thrust
                        && ((!tlm.current_thrust.is_finite() || tlm.current_thrust <= 1.0)
                            || (!tlm.max_thrust.is_finite() || tlm.max_thrust < 1.0));
                    tlm.flameout_detected() || thrust_dropped
                })
                .await;
                with_cmd(|cmd| cmd.trigger_stage());
                stage_flag.set(true);
            }))
        } else {
            None
        };

        if !tripped {
            let abort_flag = Rc::clone(watchdog_abort_req);
            let max_err_rad = Self::WATCHDOG_MAX_ERR_DEG.to_radians();
            let max_rate_sq = Self::WATCHDOG_MAX_RATE_RAD_S * Self::WATCHDOG_MAX_RATE_RAD_S;
            executor.spawn(async move {
                wait_for_duration(Self::WATCHDOG_DURATION_S, move |tlm| {
                    if tlm.situation == Situation::Prelaunch
                        || !tlm.altitude_asl.is_finite()
                        || tlm.altitude_asl <= Self::WATCHDOG_MIN_ALT_M
                    {
                        return false;
                    }
                    let err_tripped =
                        tlm.steering_error_rad.is_finite() && tlm.steering_error_rad > max_err_rad;
                    let rate_sq = tlm.ang_vel_body.norm_sq();
                    let rate_tripped = rate_sq.is_finite() && rate_sq > max_rate_sq;
                    err_tripped || rate_tripped
                })
                .await;
                with_cmd(|cmd| {
                    cmd.set_throttle(0.0);
                    cmd.trigger_stock_abort();
                });
                abort_flag.set(true);
            });
        }

        auto_stage_handle
    }

    fn build_from_state(_ctx: &mut FlightContext, state: UpperState) -> Self {
        let mut executor = Executor::new();
        let tripped = state.watchdog_tripped || state.phase == Phase::WatchdogTriggered;
        let auto_stage_req = Rc::new(Cell::new(state.staged));
        let watchdog_abort_req = Rc::new(Cell::new(tripped));
        let initial_throttle = if state.phase == Phase::Ascent && !tripped {
            1.0
        } else {
            0.0
        };
        let commanded_throttle = Rc::new(Cell::new(initial_throttle));
        let auto_stage_handle = Self::spawn_background_tasks(
            &state,
            &mut executor,
            &auto_stage_req,
            &watchdog_abort_req,
            &commanded_throttle,
        );
        Self {
            state,
            executor,
            auto_stage_req,
            watchdog_abort_req,
            commanded_throttle,
            auto_stage_handle,
        }
    }

    fn perform_stage_handoff(&mut self, ctx: &mut FlightContext, ut: Option<f64>, reason: &str) {
        self.state.staged = true;
        self.state.phase = Phase::Staged;
        self.state.stage_sep_ut = ut;
        if let Some(handle) = self.auto_stage_handle.take() {
            handle.cancel();
        }

        let log_line = match ut {
            Some(t) if t.is_finite() => format!("{reason} ut={t:.2}\n"),
            _ => format!("{reason}\n"),
        };
        let first_err = self.append_flash_log(ctx, &log_line);

        match ctx
            .ipc()
            .send(BOOSTER_IPC_TARGET, STAGE_SEP_CHANNEL, STAGE_SEP_PAYLOAD)
        {
            Ok(()) => {
                self.state.ipc_sent = true;
                self.state.last_error = first_err;
            }
            Err(err) => {
                self.state.ipc_sent = false;
                self.state.last_error = first_err.or_else(|| Some(format!("ipc:{err}")));
            }
        }

        ctx.info(format_args!(
            "UpperM6 {reason}: staged=true ipc_sent={} flash_logged={}",
            self.state.ipc_sent, self.state.flash_logged
        ));
        ctx.set_status("STAGED | IPC handoff");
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
        out.push_str("\",\"staged\":");
        out.push_str(if self.state.staged { "true" } else { "false" });
        out.push_str(",\"ipc_sent\":");
        out.push_str(if self.state.ipc_sent { "true" } else { "false" });
        out.push_str(",\"flash_logged\":");
        out.push_str(if self.state.flash_logged {
            "true"
        } else {
            "false"
        });
        out.push_str(",\"watchdog_tripped\":");
        out.push_str(if self.state.watchdog_tripped {
            "true"
        } else {
            "false"
        });
        let _ = write!(out, ",\"active_tasks\":{}", self.executor.active_count());
        out.push_str(",\"stage_sep_ut\":");
        match self.state.stage_sep_ut {
            Some(ut) if ut.is_finite() => {
                let _ = write!(out, "{ut:.3}");
            }
            _ => out.push_str("null"),
        }
        let pitch = if self.state.target_pitch_deg.is_finite() {
            self.state.target_pitch_deg
        } else {
            90.0
        };
        let _ = write!(out, ",\"target_pitch_deg\":{pitch:.2}");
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
impl UpperM6 {
    /// Return upper-stage flight computer status as JSON.
    #[krust::command(name = "upper_status")]
    fn upper_status(&mut self, _ctx: &mut FlightContext) -> Result<String, String> {
        Ok(self.format_status_json())
    }

    /// Trigger stage separation and booster IPC handoff immediately.
    #[krust::command(name = "stage_now")]
    fn stage_now(&mut self, ctx: &mut FlightContext) -> Result<String, String> {
        if self.state.watchdog_tripped || self.state.phase == Phase::WatchdogTriggered {
            return Err(String::from("Cannot stage after watchdog abort"));
        }
        if self.state.staged {
            return Ok(String::from("OK: already staged"));
        }
        self.auto_stage_req.set(true);
        self.state.pending_stage_trigger = true;
        self.perform_stage_handoff(ctx, self.state.stage_sep_ut, "STAGE_SEP_CMD");
        Ok(self.format_status_json())
    }
}

#[krust::app(commands, no_std, codec = "postcard")]
impl FlightSoftware for UpperM6 {
    type State = UpperState;
    const STATE_SCHEMA_VERSION: u32 = 1;

    fn init(ctx: &mut FlightContext) -> Self {
        let mut app = Self::build_from_state(ctx, UpperState::default());
        let _ = app.append_flash_log(ctx, "UPPER_BOOT\n");
        ctx.info("UpperM6 initialized (no_std + postcard). Commands: upper_status, stage_now");
        ctx.set_status("UPPER ASCENT | Armed");
        app
    }

    fn tick(&mut self, ctx: &mut FlightContext, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        if self.state.watchdog_tripped || self.state.phase == Phase::WatchdogTriggered {
            self.state.watchdog_tripped = true;
            self.state.phase = Phase::WatchdogTriggered;
            self.state.pending_stage_trigger = false;
            self.commanded_throttle.set(0.0);
            cmd.set_throttle(0.0);
            return;
        }

        match self.state.phase {
            Phase::Ascent | Phase::Staged => {
                if self.state.staged && self.state.stage_sep_ut.is_none() && tlm.ut.is_finite() {
                    self.state.stage_sep_ut = Some(tlm.ut);
                }

                if tlm.situation == Situation::Prelaunch {
                    self.state.target_pitch_deg = 90.0;
                    cmd.steer_heading_pitch(FRAC_PI_2, FRAC_PI_2, tlm);
                    self.commanded_throttle.set(1.0);
                    cmd.set_throttle(1.0);
                } else {
                    let alt = if tlm.altitude_asl.is_finite() {
                        tlm.altitude_asl.max(0.0)
                    } else {
                        0.0
                    };
                    let frac = (alt / Self::GRAVITY_TURN_END_ALT_M).clamp(0.0, 1.0);
                    let rem = 1.0 - frac;
                    let pitch_deg = (90.0 * (rem * (0.35 + 0.65 * rem))).max(Self::MIN_PITCH_DEG);
                    self.state.target_pitch_deg = pitch_deg as f32;
                    cmd.steer_heading_pitch(FRAC_PI_2, pitch_deg.to_radians(), tlm);

                    let throttle = if tlm.apoapsis.is_finite() && tlm.apoapsis >= Self::TARGET_AP_M
                    {
                        0.0
                    } else {
                        1.0
                    };
                    self.commanded_throttle.set(throttle);
                    cmd.set_throttle(throttle);
                }

                if self.state.pending_stage_trigger {
                    cmd.trigger_stage();
                    self.state.pending_stage_trigger = false;
                } else {
                    self.executor.poll(tlm, cmd);
                }

                if self.watchdog_abort_req.get() && !self.state.watchdog_tripped {
                    self.state.watchdog_tripped = true;
                    self.state.phase = Phase::WatchdogTriggered;
                    self.state.pending_stage_trigger = false;
                    self.executor.clear();
                    self.auto_stage_handle = None;
                    self.commanded_throttle.set(0.0);
                    cmd.discrete_triggers.remove(DiscreteTriggers::STAGE);
                    cmd.set_throttle(0.0);
                    let line = format!(
                        "WATCHDOG_ABORT ut={:.2} err_deg={:.1}\n",
                        tlm.ut,
                        tlm.steering_error_rad.to_degrees()
                    );
                    let _ = self.append_flash_log(ctx, &line);
                    ctx.warn("UpperM6 tumble watchdog triggered abort!");
                    ctx.set_status("WATCHDOG ABORT");
                } else if self.auto_stage_req.get() && !self.state.staged {
                    let ut = tlm.ut.is_finite().then_some(tlm.ut);
                    self.perform_stage_handoff(ctx, ut, "STAGE_SEP");
                } else if tlm.tick_count % 25 == 0 {
                    ctx.set_status(format_args!(
                        "UPPER {} | Pit {:.0} deg",
                        self.state.phase.as_str(),
                        self.state.target_pitch_deg
                    ));
                }
            }
            Phase::WatchdogTriggered => {
                self.commanded_throttle.set(0.0);
                cmd.set_throttle(0.0);
            }
        }
    }

    fn on_abort(&mut self, ctx: &mut FlightContext, reason: &str) -> AbortAction {
        self.state.watchdog_tripped = true;
        self.state.phase = Phase::WatchdogTriggered;
        self.state.pending_stage_trigger = false;
        self.commanded_throttle.set(0.0);
        self.executor.clear();
        self.auto_stage_handle = None;
        let _ = self.append_flash_log(ctx, "HOST_ABORT\n");
        ctx.warn(format_args!(
            "UpperM6 abort ({reason}); falling back to host abort."
        ));
        AbortAction::HostFallback
    }

    fn state(&self) -> &Self::State {
        &self.state
    }

    fn restore(ctx: &mut FlightContext, state: Self::State) -> Self {
        let app = Self::build_from_state(ctx, state);
        ctx.info(format_args!(
            "UpperM6 restored (phase={:?}, staged={}, active_tasks={}).",
            app.state.phase,
            app.state.staged,
            app.executor.active_count()
        ));
        app
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn flight_tlm(ut: f64, alt_m: f64) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::new();
        tlm.ut = ut;
        tlm.met = ut;
        tlm.dt = 0.02;
        tlm.altitude_asl = alt_m;
        tlm.pos_eci = Vec3d::new(600_000.0 + alt_m, 0.0, 0.0);
        tlm.vel_eci = Vec3d::new(0.0, 500.0, 0.0);
        tlm.vel_srf = Vec3d::new(0.0, 350.0, 0.0);
        tlm.current_stage = 2;
        tlm.situation = Situation::Flying;
        tlm.max_thrust = 100_000.0;
        tlm.current_thrust = 90_000.0;
        tlm
    }

    #[test]
    fn init_writes_boot_flash_log_and_arms_both_tasks() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());

        assert_eq!(app.state().phase, Phase::Ascent);
        assert!(app.state().flash_logged);
        assert_eq!(app.executor.active_count(), 2);
        assert_eq!(
            mock.mock_file(Volume::Flash, FLASH_LOG_PATH),
            Some(b"UPPER_BOOT\n".as_slice())
        );

        let status = app.upper_status(mock.ctx()).unwrap();
        assert!(status.contains(r#""phase":"Ascent""#));
        assert!(status.contains(r#""active_tasks":2"#));
        assert!(status.contains(r#""flash_logged":true"#));
    }

    #[test]
    fn async_auto_stager_fires_stage_writes_flash_and_sends_ipc() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());

        // Healthy thrust tick primes `saw_thrust`.
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &flight_tlm(10.0, 12_000.0), &mut cmd);
        assert!(!app.state().staged);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // Flameout/thrust drop for 0.3s (< 0.5s) does NOT trigger yet.
        let mut flameout = flight_tlm(10.5, 13_000.0);
        flameout.current_thrust = 0.0;
        flameout.flags = TlmFlags::FLAMEOUT_DETECTED;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &flameout, &mut cmd);
        assert!(!app.state().staged);

        flameout.ut = 10.8;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &flameout, &mut cmd);
        assert!(!app.state().staged);

        // Sustained >= 0.5s (10.5 -> 11.0) triggers stage + IPC + Flash!
        flameout.ut = 11.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &flameout, &mut cmd);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert_eq!(app.state().phase, Phase::Staged);
        assert!(app.state().staged);
        assert!(app.state().ipc_sent);
        assert_eq!(app.state().stage_sep_ut, Some(11.0));
        assert_eq!(app.executor.active_count(), 1);
        assert_eq!(
            mock.mock_ipc_outbox(),
            &[(
                String::from(BOOSTER_IPC_TARGET),
                STAGE_SEP_CHANNEL,
                STAGE_SEP_PAYLOAD.to_vec()
            )]
        );
        let log = core::str::from_utf8(mock.mock_file(Volume::Flash, FLASH_LOG_PATH).unwrap())
            .unwrap();
        assert!(log.contains("UPPER_BOOT"));
        assert!(log.contains("STAGE_SEP ut=11.00"));
    }

    #[test]
    fn async_watchdog_triggers_after_sustained_tumble_and_clears_tasks() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());

        let mut tumble = flight_tlm(20.0, 2_000.0);
        tumble.steering_error_rad = 45.0_f64.to_radians();
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tumble, &mut cmd);
        assert!(!app.state().watchdog_tripped);

        // Flicker back to safe clears the 2.0s timer.
        tumble.ut = 21.5;
        tumble.steering_error_rad = 5.0_f64.to_radians();
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tumble, &mut cmd);
        assert!(!app.state().watchdog_tripped);

        // Sustained tumble for 2.0s (22.0 -> 24.0) trips watchdog abort.
        tumble.ut = 22.0;
        tumble.steering_error_rad = 50.0_f64.to_radians();
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tumble, &mut cmd);
        assert!(!app.state().watchdog_tripped);

        tumble.ut = 24.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &tumble, &mut cmd);
        assert!(app.state().watchdog_tripped);
        assert_eq!(app.state().phase, Phase::WatchdogTriggered);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::ABORT));
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(app.executor.active_count(), 0);
        let log = core::str::from_utf8(mock.mock_file(Volume::Flash, FLASH_LOG_PATH).unwrap())
            .unwrap();
        assert!(log.contains("WATCHDOG_ABORT"));
    }

    #[test]
    fn postcard_restore_rearms_only_applicable_tasks() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());
        let _ = app.stage_now(mock.ctx()).unwrap();
        assert!(app.state().staged);
        assert_eq!(app.executor.active_count(), 1);

        let bytes = postcard::to_allocvec(app.state()).unwrap();
        let restored_state: UpperState = postcard::from_bytes(&bytes).unwrap();
        let restored = UpperM6::restore(mock.ctx(), restored_state);
        assert_eq!(restored.state(), app.state());
        assert_eq!(restored.executor.active_count(), 1);

        let mut tripped = restored.state().clone();
        tripped.watchdog_tripped = true;
        tripped.phase = Phase::WatchdogTriggered;
        let restored_tripped = UpperM6::restore(mock.ctx(), tripped);
        assert_eq!(restored_tripped.executor.active_count(), 0);
    }

    #[test]
    fn meco_throttle_cut_does_not_stage_even_after_one_second() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());

        // Prime `saw_thrust` during powered ascent below TARGET_AP_M.
        let mut cmd = ControlCommand::new();
        app.tick(mock.ctx(), &flight_tlm(10.0, 35_000.0), &mut cmd);
        assert_eq!(cmd.throttle, 1.0);
        assert!(!app.state().staged);

        // MECO: apoapsis reaches TARGET_AP_M, thrust drops to 0.0, no FLAMEOUT_DETECTED.
        let mut meco = flight_tlm(11.0, 48_000.0);
        meco.apoapsis = 86_000.0;
        meco.current_thrust = 0.0;
        for step in 0..=60 {
            meco.ut = 11.0 + (step as f64) * 0.02;
            cmd = ControlCommand::new();
            app.tick(mock.ctx(), &meco, &mut cmd);
            assert_eq!(cmd.throttle, 0.0);
            assert!(!app.state().staged);
            assert_eq!(app.state().phase, Phase::Ascent);
            assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        }

        // Explicit FLAMEOUT_DETECTED still stages even while throttle is cut at MECO.
        meco.flags = TlmFlags::FLAMEOUT_DETECTED;
        meco.ut = 13.0;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &meco, &mut cmd);
        assert!(!app.state().staged);

        meco.ut = 13.6;
        cmd = ControlCommand::new();
        app.tick(mock.ctx(), &meco, &mut cmd);
        assert!(app.state().staged);
        assert_eq!(app.state().phase, Phase::Staged);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
    }

    #[test]
    fn stage_now_save_restore_preserves_pending_trigger_and_latches_ut() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());

        let _ = app.stage_now(mock.ctx()).unwrap();
        assert!(app.state().staged);
        assert!(app.state().pending_stage_trigger);
        assert_eq!(app.state().stage_sep_ut, None);

        let bytes = postcard::to_allocvec(app.state()).unwrap();
        let decoded: UpperState = postcard::from_bytes(&bytes).unwrap();
        assert!(decoded.pending_stage_trigger);
        let mut restored = UpperM6::restore(mock.ctx(), decoded);
        assert!(restored.state().pending_stage_trigger);

        // Next finite tick emits STAGE, clears pending_stage_trigger, and latches stage_sep_ut.
        let mut cmd = ControlCommand::new();
        restored.tick(mock.ctx(), &flight_tlm(42.5, 25_000.0), &mut cmd);
        assert!(cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::ABORT));
        assert!(!restored.state().pending_stage_trigger);
        assert_eq!(restored.state().stage_sep_ut, Some(42.5));

        // Subsequent tick does not re-emit STAGE.
        cmd = ControlCommand::new();
        restored.tick(mock.ctx(), &flight_tlm(42.52, 25_050.0), &mut cmd);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));

        // Inconsistent watchdog_tripped=true with phase=Ascent still forces safe abort state.
        let mut inconsistent = UpperState {
            phase: Phase::Ascent,
            watchdog_tripped: true,
            pending_stage_trigger: true,
            ..UpperState::default()
        };
        let mut guarded = UpperM6::restore(mock.ctx(), inconsistent.clone());
        cmd = ControlCommand::new();
        guarded.tick(mock.ctx(), &flight_tlm(50.0, 26_000.0), &mut cmd);
        assert_eq!(guarded.state().phase, Phase::WatchdogTriggered);
        assert_eq!(cmd.throttle, 0.0);
        assert!(!cmd.discrete_triggers.contains(DiscreteTriggers::STAGE));
        inconsistent.pending_stage_trigger = false;
        assert!(!guarded.state().pending_stage_trigger);
    }

    #[test]
    fn flash_write_error_during_handoff_is_not_cleared_by_ipc_success() {
        let mut mock = MockFlightContext::new();
        let mut app = UpperM6::init(mock.ctx());
        let boot_len = mock.mock_file(Volume::Flash, FLASH_LOG_PATH).unwrap().len();
        let filler = alloc::vec![0xAAu8; krust::fs_ipc::DEFAULT_FLASH_QUOTA_BYTES - boot_len];
        mock.seed_file(Volume::Flash, "quota_fill.bin", &filler);

        let _ = app.stage_now(mock.ctx()).unwrap();
        assert!(app.state().staged);
        assert!(app.state().ipc_sent);
        assert_eq!(mock.mock_ipc_outbox().len(), 1);
        let err = app
            .state()
            .last_error
            .as_deref()
            .expect("flash write error must be retained");
        assert!(err.starts_with("flash_write:"), "unexpected err: {err}");
    }
}
