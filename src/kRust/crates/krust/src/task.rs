//! Cooperative single-threaded `async`/`.await` task executor layered on top of
//! [`crate::FlightSoftware::tick`] (`docs/KRUST_SDK.md` §4).
//!
//! # Safety & Semantics
//! - [`Executor::poll`] borrows `tlm: &TelemetryFrame` and `cmd: &mut ControlCommand` for the
//!   duration of a single tick and installs them in a drop-guarded thread-local (or single-threaded
//!   `no_std` static) context.
//! - [`with_cmd`] uses a re-entrancy guard that temporarily clears the `ControlCommand` pointer
//!   while the closure runs, so nested `with_cmd` calls panic cleanly instead of creating aliasing
//!   `&mut ControlCommand` references.
//! - Calling [`with_cmd`], [`with_tlm`], or polling context-dependent futures outside
//!   [`Executor::poll`] panics with a diagnostic message.
//! - Futures are non-serializable across quicksave/quickload; persist mission phase/targets in
//!   [`crate::FlightSoftware::State`] and re-spawn background tasks in
//!   [`crate::FlightSoftware::restore`].

use alloc::boxed::Box;
use alloc::rc::Rc;
use alloc::vec::Vec;
use core::cell::Cell;
use core::future::Future;
use core::mem::ManuallyDrop;
use core::pin::Pin;
use core::task::{Context, Poll, RawWaker, RawWakerVTable, Waker};

use crate::types::{ControlCommand, TelemetryFrame};

// ---------------------------------------------------------------------------
// Scoped TLS / Single-Threaded Poll Context
// ---------------------------------------------------------------------------

#[derive(Copy, Clone)]
struct TaskContext {
    tlm: *const TelemetryFrame,
    cmd: *mut ControlCommand,
}

impl TaskContext {
    const fn empty() -> Self {
        Self {
            tlm: core::ptr::null(),
            cmd: core::ptr::null_mut(),
        }
    }
}

#[cfg(feature = "std")]
mod tls {
    use super::TaskContext;
    use core::cell::Cell;

    std::thread_local! {
        static TASK_CONTEXT: Cell<TaskContext> = const { Cell::new(TaskContext::empty()) };
    }

    #[inline]
    pub(super) fn get() -> TaskContext {
        TASK_CONTEXT.with(Cell::get)
    }

    #[inline]
    pub(super) fn set(ctx: TaskContext) {
        TASK_CONTEXT.with(|cell| cell.set(ctx));
    }
}

#[cfg(not(feature = "std"))]
mod tls {
    use super::TaskContext;
    use core::cell::Cell;

    #[repr(transparent)]
    struct SingleThreadTaskContext(Cell<TaskContext>);

    // SAFETY: `no_std` builds target single-threaded `wasm32-unknown-unknown` `wasmi`
    // instances (or single-threaded `no_std` executors). Concurrent `Executor::poll` across
    // multiple OS threads requires enabling the `std` feature.
    unsafe impl Sync for SingleThreadTaskContext {}

    static TASK_CONTEXT: SingleThreadTaskContext =
        SingleThreadTaskContext(Cell::new(TaskContext::empty()));

    #[inline]
    pub(super) fn get() -> TaskContext {
        TASK_CONTEXT.0.get()
    }

    #[inline]
    pub(super) fn set(ctx: TaskContext) {
        TASK_CONTEXT.0.set(ctx);
    }
}

struct PollContextGuard {
    prev: TaskContext,
}

impl PollContextGuard {
    fn enter(tlm: &TelemetryFrame, cmd: &mut ControlCommand) -> Self {
        let prev = tls::get();
        if !prev.tlm.is_null() || !prev.cmd.is_null() {
            panic!("krust::task::Executor::poll cannot be nested inside another active Executor::poll");
        }
        tls::set(TaskContext {
            tlm: tlm as *const TelemetryFrame,
            cmd: cmd as *mut ControlCommand,
        });
        Self { prev }
    }
}

impl Drop for PollContextGuard {
    fn drop(&mut self) {
        tls::set(self.prev);
    }
}

/// Executes `f` with exclusive mutable access to the current tick's [`ControlCommand`].
///
/// Must only be called synchronously inside a task polled by [`Executor::poll`]; do not hold
/// references across `.await` points.
///
/// # Panics
/// - Panics if called outside [`Executor::poll`].
/// - Panics if called recursively inside another `with_cmd` closure (prevents `&mut` aliasing).
#[inline]
pub fn with_cmd<R, F>(f: F) -> R
where
    F: FnOnce(&mut ControlCommand) -> R,
{
    let ctx = tls::get();
    if ctx.cmd.is_null() {
        if ctx.tlm.is_null() {
            panic!("krust::task::with_cmd called outside Executor::poll");
        } else {
            panic!("krust::task::with_cmd cannot be nested inside another with_cmd call");
        }
    }

    struct CmdReentrancyGuard {
        prev_cmd: *mut ControlCommand,
    }

    impl Drop for CmdReentrancyGuard {
        fn drop(&mut self) {
            let mut current = tls::get();
            current.cmd = self.prev_cmd;
            tls::set(current);
        }
    }

    // Clear `cmd` while `f` executes so nested `with_cmd` calls panic cleanly instead of aliasing.
    tls::set(TaskContext {
        tlm: ctx.tlm,
        cmd: core::ptr::null_mut(),
    });
    let _guard = CmdReentrancyGuard { prev_cmd: ctx.cmd };

    // SAFETY: `ctx.cmd` was installed from `&mut ControlCommand` in `Executor::poll`, and
    // `CmdReentrancyGuard` ensures no overlapping `&mut ControlCommand` reference can exist.
    let cmd = unsafe { &mut *ctx.cmd };
    f(cmd)
}

/// Executes `f` with shared access to the current tick's [`TelemetryFrame`].
///
/// # Panics
/// Panics if called outside [`Executor::poll`].
#[inline]
pub fn with_tlm<R, F>(f: F) -> R
where
    F: FnOnce(&TelemetryFrame) -> R,
{
    let ctx = tls::get();
    if ctx.tlm.is_null() {
        panic!("krust::task::with_tlm called outside Executor::poll");
    }
    // SAFETY: `ctx.tlm` was installed from `&TelemetryFrame` for the duration of `Executor::poll`,
    // and no mutable alias to that `TelemetryFrame` exists.
    let tlm = unsafe { &*ctx.tlm };
    f(tlm)
}

// ---------------------------------------------------------------------------
// No-Op Waker
// ---------------------------------------------------------------------------

fn noop_raw_waker() -> RawWaker {
    unsafe fn clone(_: *const ()) -> RawWaker {
        noop_raw_waker()
    }
    unsafe fn wake(_: *const ()) {}
    unsafe fn wake_by_ref(_: *const ()) {}
    unsafe fn drop(_: *const ()) {}

    static VTABLE: RawWakerVTable = RawWakerVTable::new(clone, wake, wake_by_ref, drop);
    RawWaker::new(core::ptr::null(), &VTABLE)
}

fn noop_waker() -> Waker {
    // SAFETY: All `RawWakerVTable` functions are no-ops operating on a null pointer.
    unsafe { Waker::from_raw(noop_raw_waker()) }
}

// ---------------------------------------------------------------------------
// Executor & TaskHandle
// ---------------------------------------------------------------------------

#[derive(Copy, Clone, Debug, PartialEq, Eq)]
enum TaskState {
    Running,
    Finished,
    Cancelled,
}

/// Handle returned by [`Executor::spawn`] allowing task cancellation and completion inspection.
#[derive(Clone, Debug)]
pub struct TaskHandle {
    state: Rc<Cell<TaskState>>,
}

impl TaskHandle {
    /// Marks the task for cancellation.
    ///
    /// Cancelled tasks are never polled again and are dropped on the next [`Executor::poll`]
    /// (or immediately reflected by [`Executor::active_count`]).
    #[inline]
    pub fn cancel(&self) {
        if self.state.get() == TaskState::Running {
            self.state.set(TaskState::Cancelled);
        }
    }

    /// Returns `true` if the task has completed, was cancelled, or its [`Executor`] was cleared/dropped.
    #[inline]
    pub fn is_finished(&self) -> bool {
        self.state.get() != TaskState::Running
    }

    /// Returns `true` if the task was cancelled (or its [`Executor`] was cleared/dropped before completion).
    #[inline]
    pub fn is_cancelled(&self) -> bool {
        self.state.get() == TaskState::Cancelled
    }
}

struct TaskEntry {
    future: Pin<Box<dyn Future<Output = ()> + 'static>>,
    state: Rc<Cell<TaskState>>,
}

impl Drop for TaskEntry {
    fn drop(&mut self) {
        if self.state.get() == TaskState::Running {
            self.state.set(TaskState::Cancelled);
        }
    }
}

/// Single-threaded cooperative task executor polled once per 50 Hz `tick`.
pub struct Executor {
    tasks: Vec<TaskEntry>,
}

impl Executor {
    /// Creates an empty executor with no spawned tasks.
    #[inline]
    pub fn new() -> Self {
        Self { tasks: Vec::new() }
    }

    /// Spawns a future to be polled once per [`Executor::poll`] call until completion or cancellation.
    pub fn spawn<F>(&mut self, future: F) -> TaskHandle
    where
        F: Future<Output = ()> + 'static,
    {
        let state = Rc::new(Cell::new(TaskState::Running));
        self.tasks.push(TaskEntry {
            future: Box::pin(future),
            state: Rc::clone(&state),
        });
        TaskHandle { state }
    }

    /// Polls every active, non-cancelled task once in spawn order, dropping completed and cancelled
    /// tasks before returning.
    ///
    /// # Panics
    /// Panics if called re-entrantly while another [`Executor::poll`] is already active on this thread.
    pub fn poll(&mut self, tlm: &TelemetryFrame, cmd: &mut ControlCommand) {
        let _ctx_guard = PollContextGuard::enter(tlm, cmd);
        let waker = noop_waker();
        let mut cx = Context::from_waker(&waker);

        struct RemoveOnPanic<'a> {
            tasks: &'a mut Vec<TaskEntry>,
            index: usize,
            armed: bool,
        }

        impl Drop for RemoveOnPanic<'_> {
            fn drop(&mut self) {
                if self.armed {
                    // Drop the panicking future so it can never be polled again after unwind.
                    let entry = self.tasks.remove(self.index);
                    if entry.state.get() == TaskState::Running {
                        entry.state.set(TaskState::Finished);
                    }
                }
            }
        }

        let mut i = 0;
        while i < self.tasks.len() {
            if self.tasks[i].state.get() != TaskState::Running {
                self.tasks.remove(i);
                continue;
            }

            let mut panic_guard = RemoveOnPanic {
                tasks: &mut self.tasks,
                index: i,
                armed: true,
            };
            let poll_res = panic_guard.tasks[panic_guard.index]
                .future
                .as_mut()
                .poll(&mut cx);
            panic_guard.armed = false;
            drop(panic_guard);

            match poll_res {
                Poll::Ready(()) => {
                    if self.tasks[i].state.get() == TaskState::Running {
                        self.tasks[i].state.set(TaskState::Finished);
                    }
                    self.tasks.remove(i);
                }
                Poll::Pending => {
                    if self.tasks[i].state.get() != TaskState::Running {
                        self.tasks.remove(i);
                    } else {
                        i += 1;
                    }
                }
            }
        }
    }

    /// Returns the number of currently active (non-cancelled, non-finished) tasks.
    #[inline]
    pub fn active_count(&self) -> usize {
        self.tasks
            .iter()
            .filter(|entry| entry.state.get() == TaskState::Running)
            .count()
    }

    /// Drops all queued tasks immediately, marking still-running handles as cancelled.
    #[inline]
    pub fn clear(&mut self) {
        self.tasks.clear();
    }
}

impl Default for Executor {
    #[inline]
    fn default() -> Self {
        Self::new()
    }
}

impl core::fmt::Debug for Executor {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        f.debug_struct("Executor")
            .field("active_count", &self.active_count())
            .field("queued_entries", &self.tasks.len())
            .finish()
    }
}

// ---------------------------------------------------------------------------
// Telemetry & Timing Primitives
// ---------------------------------------------------------------------------

/// Future returned by [`wait_until`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct WaitUntil<F> {
    pred: F,
}

impl<F> Unpin for WaitUntil<F> {}

impl<F> Future for WaitUntil<F>
where
    F: FnMut(&TelemetryFrame) -> bool,
{
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
        if with_tlm(|tlm| (self.pred)(tlm)) {
            Poll::Ready(())
        } else {
            Poll::Pending
        }
    }
}

/// Resolves once `pred(tlm)` evaluates to `true`.
#[inline]
pub fn wait_until<F>(pred: F) -> WaitUntil<F>
where
    F: FnMut(&TelemetryFrame) -> bool,
{
    WaitUntil { pred }
}

/// Future returned by [`wait_for_duration`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct WaitForDuration<F> {
    seconds: f64,
    pred: F,
    since_ut: Option<f64>,
}

impl<F> Unpin for WaitForDuration<F> {}

impl<F> Future for WaitForDuration<F>
where
    F: FnMut(&TelemetryFrame) -> bool,
{
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
        let (matched, ut) = with_tlm(|tlm| ((self.pred)(tlm), tlm.ut));
        if !matched {
            self.since_ut = None;
            return Poll::Pending;
        }

        if self.seconds <= 0.0 {
            return Poll::Ready(());
        }

        if !ut.is_finite() {
            return Poll::Pending;
        }

        match self.since_ut {
            None => {
                self.since_ut = Some(ut);
                Poll::Pending
            }
            Some(start) => {
                if ut < start {
                    // Non-monotonic UT jump (e.g. scene reset): restart duration window.
                    self.since_ut = Some(ut);
                    Poll::Pending
                } else if ut - start >= self.seconds {
                    Poll::Ready(())
                } else {
                    Poll::Pending
                }
            }
        }
    }
}

/// Resolves once `pred(tlm)` has remained continuously `true` for at least `seconds` of `tlm.ut`.
///
/// Whenever `pred(tlm)` returns `false`, the internal timer resets. If `seconds <= 0.0`, resolves
/// immediately on the first tick where `pred(tlm)` is `true`.
///
/// # Panics
/// Panics if `seconds` is `NaN`.
#[inline]
pub fn wait_for_duration<F>(seconds: f64, pred: F) -> WaitForDuration<F>
where
    F: FnMut(&TelemetryFrame) -> bool,
{
    assert!(
        !seconds.is_nan(),
        "krust::task::wait_for_duration duration must not be NaN"
    );
    WaitForDuration {
        seconds,
        pred,
        since_ut: None,
    }
}

/// Future returned by [`sleep_ut`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct SleepUt {
    seconds: f64,
    start_ut: Option<f64>,
}

impl Future for SleepUt {
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
        let ut = with_tlm(|tlm| tlm.ut);
        if self.seconds <= 0.0 {
            return Poll::Ready(());
        }
        if !ut.is_finite() {
            return Poll::Pending;
        }
        match self.start_ut {
            None => {
                self.start_ut = Some(ut);
                Poll::Pending
            }
            Some(start) => {
                if ut < start {
                    self.start_ut = Some(ut);
                    Poll::Pending
                } else if ut - start >= self.seconds {
                    Poll::Ready(())
                } else {
                    Poll::Pending
                }
            }
        }
    }
}

/// Sleeps for `seconds` measured against monotonic Universal Time (`tlm.ut`).
///
/// If `seconds <= 0.0`, resolves immediately on its first poll.
///
/// # Panics
/// Panics if `seconds` is `NaN`.
#[inline]
pub fn sleep_ut(seconds: f64) -> SleepUt {
    assert!(
        !seconds.is_nan(),
        "krust::task::sleep_ut duration must not be NaN"
    );
    SleepUt {
        seconds,
        start_ut: None,
    }
}

/// Future returned by [`sleep_met`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct SleepMet {
    seconds: f64,
    start_met: Option<f64>,
}

impl Future for SleepMet {
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
        let met = with_tlm(|tlm| tlm.met);
        if self.seconds <= 0.0 {
            return Poll::Ready(());
        }
        if !met.is_finite() {
            return Poll::Pending;
        }
        match self.start_met {
            None => {
                self.start_met = Some(met);
                Poll::Pending
            }
            Some(start) => {
                if met < start {
                    self.start_met = Some(met);
                    Poll::Pending
                } else if met - start >= self.seconds {
                    Poll::Ready(())
                } else {
                    Poll::Pending
                }
            }
        }
    }
}

/// Sleeps for `seconds` measured against Mission Elapsed Time (`tlm.met`).
///
/// If `seconds <= 0.0`, resolves immediately on its first poll.
///
/// # Panics
/// Panics if `seconds` is `NaN`.
#[inline]
pub fn sleep_met(seconds: f64) -> SleepMet {
    assert!(
        !seconds.is_nan(),
        "krust::task::sleep_met duration must not be NaN"
    );
    SleepMet {
        seconds,
        start_met: None,
    }
}

/// Future returned by [`yield_now`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct YieldNow {
    yielded: bool,
}

impl Future for YieldNow {
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
        if self.yielded {
            Poll::Ready(())
        } else {
            self.yielded = true;
            Poll::Pending
        }
    }
}

/// Yields execution until the next [`Executor::poll`] tick (returns `Pending` once, then `Ready(())`).
#[inline]
pub fn yield_now() -> YieldNow {
    YieldNow { yielded: false }
}

// ---------------------------------------------------------------------------
// Combinators (`join2`, `select`, `Either`, `join!`, `select!`)
// ---------------------------------------------------------------------------

/// Result of [`select`] (or `select!(fut_a, fut_b)`), indicating which future completed first.
#[derive(Copy, Clone, Debug, PartialEq, Eq)]
pub enum Either<L, R> {
    Left(L),
    Right(R),
}

/// Polls two futures concurrently until both complete, returning `(A::Output, B::Output)`.
pub async fn join2<A, B>(a: A, b: B) -> (A::Output, B::Output)
where
    A: Future,
    B: Future,
{
    let mut a = core::pin::pin!(a);
    let mut b = core::pin::pin!(b);
    let mut out_a: Option<A::Output> = None;
    let mut out_b: Option<B::Output> = None;

    core::future::poll_fn(|cx| {
        if out_a.is_none() {
            if let Poll::Ready(val) = a.as_mut().poll(cx) {
                out_a = Some(val);
            }
        }
        if out_b.is_none() {
            if let Poll::Ready(val) = b.as_mut().poll(cx) {
                out_b = Some(val);
            }
        }
        if out_a.is_some() && out_b.is_some() {
            Poll::Ready((
                out_a.take().expect("out_a checked Some"),
                out_b.take().expect("out_b checked Some"),
            ))
        } else {
            Poll::Pending
        }
    })
    .await
}

struct DropSlot<F> {
    fut: ManuallyDrop<F>,
    dropped: bool,
}

impl<F> DropSlot<F> {
    #[inline]
    fn new(fut: F) -> Self {
        Self {
            fut: ManuallyDrop::new(fut),
            dropped: false,
        }
    }

    #[inline]
    fn is_dropped(&self) -> bool {
        self.dropped
    }

    #[inline]
    fn as_pin_mut(self: Pin<&mut Self>) -> Option<Pin<&mut F>> {
        // SAFETY: `self` is structurally pinned inside `Select2`, which never moves `fut` out
        // of `ManuallyDrop` and only exposes it while `!self.dropped`.
        let this = unsafe { self.get_unchecked_mut() };
        if this.dropped {
            None
        } else {
            // SAFETY: `this.fut` is structurally pinned inside `self` and has not been dropped.
            Some(unsafe { Pin::new_unchecked(core::ops::DerefMut::deref_mut(&mut this.fut)) })
        }
    }

    #[inline]
    fn drop_in_place(&mut self) {
        if !self.dropped {
            self.dropped = true;
            // SAFETY: `self.dropped` was false, so `self.fut` has not been dropped yet. Setting
            // `self.dropped = true` first guarantees no double-drop if `F::drop` panics.
            unsafe {
                ManuallyDrop::drop(&mut self.fut);
            }
        }
    }
}

impl<F> Drop for DropSlot<F> {
    #[inline]
    fn drop(&mut self) {
        self.drop_in_place();
    }
}

/// Future returned by [`select`].
#[must_use = "futures do nothing unless you `.await` or poll them"]
pub struct Select2<A, B> {
    a: DropSlot<A>,
    b: DropSlot<B>,
}

/// Polls two futures in order (`a`, then `b`), resolving when the first completes and dropping the
/// losing future immediately before returning.
#[inline]
pub fn select<A, B>(a: A, b: B) -> Select2<A, B>
where
    A: Future,
    B: Future,
{
    Select2 {
        a: DropSlot::new(a),
        b: DropSlot::new(b),
    }
}

impl<A, B> Future for Select2<A, B>
where
    A: Future,
    B: Future,
{
    type Output = Either<A::Output, B::Output>;

    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
        // SAFETY: Neither `a` nor `b` is ever moved out of `self`; `drop_in_place` sets
        // `dropped = true` before dropping `fut` in place.
        let this = unsafe { self.get_unchecked_mut() };

        if this.a.is_dropped() && this.b.is_dropped() {
            panic!("krust::task::Select2 polled after completion");
        }

        // SAFETY: `this.a` is structurally pinned inside `self`.
        if let Some(pinned_a) = unsafe { Pin::new_unchecked(&mut this.a) }.as_pin_mut() {
            if let Poll::Ready(val) = pinned_a.poll(cx) {
                this.a.drop_in_place();
                this.b.drop_in_place();
                return Poll::Ready(Either::Left(val));
            }
        }

        // SAFETY: `this.b` is structurally pinned inside `self`.
        if let Some(pinned_b) = unsafe { Pin::new_unchecked(&mut this.b) }.as_pin_mut() {
            if let Poll::Ready(val) = pinned_b.poll(cx) {
                this.a.drop_in_place();
                this.b.drop_in_place();
                return Poll::Ready(Either::Right(val));
            }
        }

        Poll::Pending
    }
}

#[doc(hidden)]
#[macro_export]
macro_rules! __krust_join_pair {
    ($a:expr, $b:expr) => {
        $crate::task::join2($a, $b)
    };
    ($a:expr, $($rest:expr),+) => {
        $crate::task::join2($a, $crate::__krust_join_pair!($($rest),+))
    };
}

#[doc(hidden)]
#[macro_export]
macro_rules! __krust_join_unpack {
    ($val:expr; [$($acc:ident),*]; $_head:expr, $_tail:expr) => {{
        let (__h, __t) = $val;
        ($($acc,)* __h, __t)
    }};
    ($val:expr; [$($acc:ident),*]; $_head:expr, $($rest:expr),+) => {{
        let (__h, __rest_val) = $val;
        $crate::__krust_join_unpack!(__rest_val; [$($acc,)* __h]; $($rest),+)
    }};
}

/// Polls multiple futures concurrently inside an `async` block/function until all complete,
/// evaluating to a tuple `(out1, out2, ...)`.
#[macro_export]
macro_rules! join {
    ($a:expr $(,)?) => {
        ($a.await,)
    };
    ($($fut:expr),+ $(,)?) => {{
        let __val = $crate::__krust_join_pair!($($fut),+).await;
        $crate::__krust_join_unpack!(__val; []; $($fut),+)
    }};
}

#[doc(hidden)]
#[macro_export]
macro_rules! __krust_select_tree {
    ($f0:expr) => {
        $f0
    };
    ($f0:expr, $f1:expr) => {
        $crate::task::select($f0, $f1)
    };
    ($f0:expr, $($rest:expr),+) => {
        $crate::task::select($f0, $crate::__krust_select_tree!($($rest),+))
    };
}

#[doc(hidden)]
#[macro_export]
macro_rules! __krust_select_match {
    ($val:expr; $p0:pat_param => $h0:expr) => {{
        let $p0 = $val;
        $h0
    }};
    ($val:expr; $p0:pat_param => $h0:expr, $p1:pat_param => $h1:expr) => {
        match $val {
            $crate::task::Either::Left($p0) => $h0,
            $crate::task::Either::Right($p1) => $h1,
        }
    };
    ($val:expr; $p0:pat_param => $h0:expr, $($p:pat_param => $h:expr),+) => {
        match $val {
            $crate::task::Either::Left($p0) => $h0,
            $crate::task::Either::Right(__rest) => {
                $crate::__krust_select_match!(__rest; $($p => $h),+)
            }
        }
    };
}

#[doc(hidden)]
#[macro_export]
macro_rules! __krust_select_norm {
    ([$($p:pat_param = $fut:expr => $handler:expr),+ $(,)?]) => {{
        let __res = $crate::__krust_select_tree!($($fut),+).await;
        $crate::__krust_select_match!(__res; $($p => $handler),+)
    }};
    ([$($acc:tt)*] $p:pat_param = $fut:expr => $handler:expr , $($rest:tt)+) => {
        $crate::__krust_select_norm!([$($acc)* $p = $fut => $handler,] $($rest)+)
    };
    ([$($acc:tt)*] $p:pat_param = $fut:expr => $handler:block $($rest:tt)+) => {
        $crate::__krust_select_norm!([$($acc)* $p = $fut => { $handler },] $($rest)+)
    };
    ([$($acc:tt)*] $p:pat_param = $fut:expr => $handler:expr $(,)?) => {
        $crate::__krust_select_norm!([$($acc)* $p = $fut => $handler])
    };
}

/// Races multiple futures inside an `async` block/function, polling arms in declaration order and
/// dropping all losing futures immediately before executing the winning branch.
///
/// Supports both:
/// - Arm syntax: `select! { a = fut1 => expr1, b = fut2 => expr2, ... }`
/// - Shorthand 2-future form: `select!(fut1, fut2)` (evaluates to [`Either`])
#[macro_export]
macro_rules! select {
    ($f0:expr, $f1:expr $(,)?) => {
        $crate::task::select($f0, $f1).await
    };
    ($($p:pat_param = $fut:expr => $handler:expr),+ $(,)?) => {{
        let __res = $crate::__krust_select_tree!($($fut),+).await;
        $crate::__krust_select_match!(__res; $($p => $handler),+)
    }};
    ($($tt:tt)+) => {
        $crate::__krust_select_norm!([] $($tt)+)
    };
}

pub use crate::{join, select};

// ---------------------------------------------------------------------------
// Unit Tests
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use core::cell::Cell;

    fn frame_at(ut: f64, met: f64) -> TelemetryFrame {
        let mut tlm = TelemetryFrame::new();
        tlm.ut = ut;
        tlm.met = met;
        tlm
    }

    struct DropFlagFuture {
        drops: Rc<Cell<usize>>,
        polls: Rc<Cell<usize>>,
        ready_after_polls: Option<usize>,
        value: i32,
    }

    impl DropFlagFuture {
        fn pending_forever(drops: Rc<Cell<usize>>, polls: Rc<Cell<usize>>) -> Self {
            Self {
                drops,
                polls,
                ready_after_polls: None,
                value: 0,
            }
        }

        fn ready_on(
            poll_num: usize,
            value: i32,
            drops: Rc<Cell<usize>>,
            polls: Rc<Cell<usize>>,
        ) -> Self {
            Self {
                drops,
                polls,
                ready_after_polls: Some(poll_num),
                value,
            }
        }
    }

    impl Future for DropFlagFuture {
        type Output = i32;

        fn poll(self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
            let count = self.polls.get() + 1;
            self.polls.set(count);
            if let Some(target) = self.ready_after_polls {
                if count >= target {
                    return Poll::Ready(self.value);
                }
            }
            Poll::Pending
        }
    }

    impl Drop for DropFlagFuture {
        fn drop(&mut self) {
            self.drops.set(self.drops.get() + 1);
        }
    }

    #[test]
    fn wait_until_resolves_only_when_predicate_true() {
        let mut exec = Executor::new();
        let done = Rc::new(Cell::new(false));
        let done_task = Rc::clone(&done);

        let handle = exec.spawn(async move {
            wait_until(|tlm| tlm.altitude_asl > 1_000.0).await;
            done_task.set(true);
        });

        let mut cmd = ControlCommand::new();
        let mut tlm = frame_at(0.0, 0.0);
        tlm.altitude_asl = 500.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!done.get());
        assert_eq!(exec.active_count(), 1);
        assert!(!handle.is_finished());

        tlm.altitude_asl = 1_000.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!done.get());

        tlm.altitude_asl = 1_001.0;
        exec.poll(&tlm, &mut cmd);
        assert!(done.get());
        assert_eq!(exec.active_count(), 0);
        assert!(handle.is_finished());
    }

    #[test]
    fn wait_for_duration_continuous_resets_on_flicker_and_zero_duration() {
        let mut exec = Executor::new();
        let triggered = Rc::new(Cell::new(false));
        let triggered_task = Rc::clone(&triggered);

        exec.spawn(async move {
            wait_for_duration(2.0, |tlm| tlm.steering_error_rad > 0.5).await;
            triggered_task.set(true);
        });

        let mut cmd = ControlCommand::new();
        let mut tlm = frame_at(10.0, 0.0);

        // False initially: timer must stay unset.
        tlm.steering_error_rad = 0.1;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // True at UT=11.0 -> starts timer.
        tlm.ut = 11.0;
        tlm.steering_error_rad = 0.8;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // Still true at UT=12.5 (1.5s < 2.0s).
        tlm.ut = 12.5;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // Flickers false at UT=12.6 -> resets timer!
        tlm.ut = 12.6;
        tlm.steering_error_rad = 0.2;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // True again at UT=13.0 -> starts fresh timer at 13.0.
        tlm.ut = 13.0;
        tlm.steering_error_rad = 0.9;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // At UT=14.9 (1.9s since 13.0) -> still pending even though > 2.0s since 11.0.
        tlm.ut = 14.9;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        // Non-monotonic UT jump backward -> resets timer start to 8.0.
        tlm.ut = 8.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        tlm.ut = 9.9;
        exec.poll(&tlm, &mut cmd);
        assert!(!triggered.get());

        tlm.ut = 10.0;
        exec.poll(&tlm, &mut cmd);
        assert!(triggered.get());

        // Zero / negative duration resolves immediately when predicate becomes true.
        let immediate = Rc::new(Cell::new(false));
        let immediate_task = Rc::clone(&immediate);
        exec.spawn(async move {
            wait_for_duration(0.0, |tlm| tlm.altitude_asl > 10.0).await;
            immediate_task.set(true);
        });

        tlm.altitude_asl = 5.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!immediate.get());

        tlm.altitude_asl = 11.0;
        exec.poll(&tlm, &mut cmd);
        assert!(immediate.get());
    }

    #[test]
    fn sleep_ut_and_sleep_met_track_independent_clocks() {
        let mut exec = Executor::new();
        let ut_done = Rc::new(Cell::new(false));
        let met_done = Rc::new(Cell::new(false));
        let ut_flag = Rc::clone(&ut_done);
        let met_flag = Rc::clone(&met_done);

        exec.spawn(async move {
            sleep_ut(5.0).await;
            ut_flag.set(true);
        });
        exec.spawn(async move {
            sleep_met(5.0).await;
            met_flag.set(true);
        });

        let mut cmd = ControlCommand::new();

        // First poll captures start_ut = 100.0 and start_met = 10.0.
        exec.poll(&frame_at(100.0, 10.0), &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());

        // Advance only MET past 5s while UT stays fixed at 100.0.
        exec.poll(&frame_at(100.0, 15.0), &mut cmd);
        assert!(!ut_done.get());
        assert!(met_done.get());

        // Advance UT by 4.9s -> still pending.
        exec.poll(&frame_at(104.9, 15.0), &mut cmd);
        assert!(!ut_done.get());

        // Advance UT to 105.0 -> resolves.
        exec.poll(&frame_at(105.0, 15.0), &mut cmd);
        assert!(ut_done.get());
        assert_eq!(exec.active_count(), 0);

        // Zero / negative sleeps resolve on first poll.
        let z_done = Rc::new(Cell::new(false));
        let z_flag = Rc::clone(&z_done);
        exec.spawn(async move {
            sleep_ut(0.0).await;
            sleep_met(-1.0).await;
            z_flag.set(true);
        });
        exec.poll(&frame_at(105.0, 15.0), &mut cmd);
        assert!(z_done.get());
    }

    #[test]
    fn yield_now_yields_exactly_one_tick() {
        let mut exec = Executor::new();
        let stage = Rc::new(Cell::new(0u32));
        let stage_task = Rc::clone(&stage);

        exec.spawn(async move {
            stage_task.set(1);
            yield_now().await;
            stage_task.set(2);
        });

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();

        exec.poll(&tlm, &mut cmd);
        assert_eq!(stage.get(), 1);
        assert_eq!(exec.active_count(), 1);

        exec.poll(&tlm, &mut cmd);
        assert_eq!(stage.get(), 2);
        assert_eq!(exec.active_count(), 0);
    }

    #[test]
    fn join_macro_with_2_and_3_futures_returns_exact_tuples() {
        let mut exec = Executor::new();
        let out2 = Rc::new(Cell::new(None));
        let out3 = Rc::new(Cell::new(None));
        let out2_task = Rc::clone(&out2);
        let out3_task = Rc::clone(&out3);

        let d1 = Rc::new(Cell::new(0));
        let p1 = Rc::new(Cell::new(0));
        let d2 = Rc::new(Cell::new(0));
        let p2 = Rc::new(Cell::new(0));
        let f1 = DropFlagFuture::ready_on(1, 10, Rc::clone(&d1), Rc::clone(&p1));
        let f2 = DropFlagFuture::ready_on(3, 20, Rc::clone(&d2), Rc::clone(&p2));

        exec.spawn(async move {
            let res = join!(f1, f2);
            out2_task.set(Some(res));
        });

        exec.spawn(async move {
            let a = async {
                sleep_ut(2.0).await;
                "alpha"
            };
            let b = async {
                sleep_ut(1.0).await;
                42_u64
            };
            let c = async {
                sleep_ut(4.0).await;
                true
            };
            let res = join!(a, b, c);
            out3_task.set(Some(res));
        });

        let mut cmd = ControlCommand::new();

        exec.poll(&frame_at(0.0, 0.0), &mut cmd);
        assert_eq!(out2.get(), None);
        assert_eq!(out3.get(), None);
        assert_eq!(p1.get(), 1);
        assert_eq!(p2.get(), 1);

        exec.poll(&frame_at(2.0, 0.0), &mut cmd);
        assert_eq!(out2.get(), None);
        assert_eq!(out3.get(), None);
        // `f1` already completed on poll 1 and must not be polled again.
        assert_eq!(p1.get(), 1);
        assert_eq!(p2.get(), 2);

        exec.poll(&frame_at(3.0, 0.0), &mut cmd);
        assert_eq!(out2.get(), Some((10, 20)));
        assert_eq!(out3.get(), None);

        exec.poll(&frame_at(4.0, 0.0), &mut cmd);
        assert_eq!(out3.get(), Some(("alpha", 42, true)));
        assert_eq!(exec.active_count(), 0);
    }

    #[test]
    fn select_drops_loser_immediately_and_respects_order() {
        let mut exec = Executor::new();
        let winner = Rc::new(Cell::new(None));
        let winner_task = Rc::clone(&winner);

        let fast_drops = Rc::new(Cell::new(0));
        let fast_polls = Rc::new(Cell::new(0));
        let slow_drops = Rc::new(Cell::new(0));
        let slow_polls = Rc::new(Cell::new(0));
        let third_drops = Rc::new(Cell::new(0));
        let third_polls = Rc::new(Cell::new(0));

        let fast = DropFlagFuture::ready_on(2, 77, Rc::clone(&fast_drops), Rc::clone(&fast_polls));
        let slow = DropFlagFuture::pending_forever(Rc::clone(&slow_drops), Rc::clone(&slow_polls));
        let third =
            DropFlagFuture::pending_forever(Rc::clone(&third_drops), Rc::clone(&third_polls));

        let slow_drops_check = Rc::clone(&slow_drops);
        let third_drops_check = Rc::clone(&third_drops);

        exec.spawn(async move {
            let chosen = select! {
                _ = slow => {
                    -1
                }
                val = fast => {
                    // Both losers must already be dropped before the winning handler executes.
                    assert_eq!(slow_drops_check.get(), 1);
                    assert_eq!(third_drops_check.get(), 1);
                    val + 1
                }
                _ = third => {
                    -2
                }
            };
            winner_task.set(Some(chosen));
        });

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();

        exec.poll(&tlm, &mut cmd);
        assert_eq!(winner.get(), None);
        assert_eq!(slow_drops.get(), 0);
        assert_eq!(third_drops.get(), 0);
        assert_eq!(slow_polls.get(), 1);
        assert_eq!(fast_polls.get(), 1);
        assert_eq!(third_polls.get(), 1);

        exec.poll(&tlm, &mut cmd);
        assert_eq!(winner.get(), Some(78));
        assert_eq!(fast_drops.get(), 1);
        assert_eq!(slow_drops.get(), 1);
        assert_eq!(third_drops.get(), 1);
        // Arm 3 (`third`) was after winning arm 2 (`fast`), so it was dropped without poll #2.
        assert_eq!(third_polls.get(), 1);
        assert_eq!(exec.active_count(), 0);

        // Also verify shorthand `select!(a, b)` returning `Either`.
        let either_out = Rc::new(Cell::new(None));
        let either_flag = Rc::clone(&either_out);
        let d_loser = Rc::new(Cell::new(0));
        let p_loser = Rc::new(Cell::new(0));
        let loser = DropFlagFuture::pending_forever(Rc::clone(&d_loser), Rc::clone(&p_loser));
        exec.spawn(async move {
            let res = select!(async { 99_i32 }, loser);
            either_flag.set(Some(res));
        });
        exec.poll(&tlm, &mut cmd);
        assert_eq!(either_out.get(), Some(Either::Left(99)));
        assert_eq!(d_loser.get(), 1);
        assert_eq!(p_loser.get(), 0);
    }

    #[test]
    fn task_handle_cancel_prevents_polling_and_decrements_active_count() {
        let mut exec = Executor::new();
        let polls_a = Rc::new(Cell::new(0usize));
        let polls_b = Rc::new(Cell::new(0usize));
        let drops_a = Rc::new(Cell::new(0usize));
        let drops_b = Rc::new(Cell::new(0usize));

        let fut_a = DropFlagFuture::pending_forever(Rc::clone(&drops_a), Rc::clone(&polls_a));
        let fut_b = DropFlagFuture::pending_forever(Rc::clone(&drops_b), Rc::clone(&polls_b));

        let h_a = exec.spawn(async move {
            let _ = fut_a.await;
        });
        let h_b = exec.spawn(async move {
            let _ = fut_b.await;
        });

        assert_eq!(exec.active_count(), 2);

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();
        exec.poll(&tlm, &mut cmd);
        assert_eq!(polls_a.get(), 1);
        assert_eq!(polls_b.get(), 1);

        h_a.cancel();
        assert!(h_a.is_finished());
        assert!(h_a.is_cancelled());
        assert!(!h_b.is_finished());
        assert_eq!(exec.active_count(), 1);

        exec.poll(&tlm, &mut cmd);
        assert_eq!(polls_a.get(), 1);
        assert_eq!(drops_a.get(), 1);
        assert_eq!(polls_b.get(), 2);
        assert_eq!(exec.active_count(), 1);

        exec.clear();
        assert!(h_b.is_finished());
        assert!(h_b.is_cancelled());
        assert_eq!(drops_b.get(), 1);
        assert_eq!(exec.active_count(), 0);
    }

    #[test]
    fn with_tlm_inside_with_cmd_succeeds() {
        let mut exec = Executor::new();
        exec.spawn(async {
            with_cmd(|cmd| {
                with_tlm(|tlm| {
                    cmd.set_throttle((tlm.ut / 10.0) as f32);
                });
            });
        });

        let tlm = frame_at(5.0, 0.0);
        let mut cmd = ControlCommand::new();
        exec.poll(&tlm, &mut cmd);
        assert!((cmd.throttle - 0.5).abs() < 1e-6);
    }

    #[test]
    #[should_panic(expected = "outside Executor::poll")]
    fn with_cmd_outside_poll_panics() {
        with_cmd(|_| {});
    }

    #[test]
    #[should_panic(expected = "outside Executor::poll")]
    fn with_tlm_outside_poll_panics() {
        with_tlm(|_| {});
    }

    #[test]
    #[should_panic(expected = "nested inside another with_cmd")]
    fn nested_with_cmd_panics() {
        let mut exec = Executor::new();
        exec.spawn(async {
            with_cmd(|_| {
                with_cmd(|_| {});
            });
        });

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();
        exec.poll(&tlm, &mut cmd);
    }

    #[test]
    #[should_panic(expected = "cannot be nested")]
    fn nested_executor_poll_panics() {
        let mut exec = Executor::new();
        exec.spawn(async {
            let mut inner = Executor::new();
            let tlm = frame_at(0.0, 0.0);
            let mut cmd = ControlCommand::new();
            inner.poll(&tlm, &mut cmd);
        });

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();
        exec.poll(&tlm, &mut cmd);
    }

    #[cfg(feature = "std")]
    #[test]
    fn tls_drop_guard_restores_context_after_task_panic() {
        let mut exec = Executor::new();
        let healthy_ran = Rc::new(Cell::new(false));
        let healthy_flag = Rc::clone(&healthy_ran);

        exec.spawn(async {
            with_cmd(|_| {
                panic!("simulated task fault");
            });
        });
        exec.spawn(async move {
            yield_now().await;
            with_cmd(|cmd| cmd.set_throttle(0.75));
            healthy_flag.set(true);
        });

        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();

        let first = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            exec.poll(&tlm, &mut cmd);
        }));
        assert!(first.is_err());

        // TLS pointers must have been cleared on unwind.
        assert!(std::panic::catch_unwind(|| with_cmd(|_| {})).is_err());
        assert!(std::panic::catch_unwind(|| with_tlm(|_| {})).is_err());

        // Panicking task was dropped; healthy task wasn't polled before the unwind, so it
        // yields on the next tick and completes on the following tick.
        assert_eq!(exec.active_count(), 1);
        exec.poll(&tlm, &mut cmd);
        assert!(!healthy_ran.get());
        assert_eq!(exec.active_count(), 1);
        exec.poll(&tlm, &mut cmd);
        assert!(healthy_ran.get());
        assert!((cmd.throttle - 0.75).abs() < 1e-6);
        assert_eq!(exec.active_count(), 0);
    }

    #[test]
    fn non_finite_ut_and_met_do_not_hang_or_false_trigger() {
        let mut exec = Executor::new();
        let ut_done = Rc::new(Cell::new(false));
        let met_done = Rc::new(Cell::new(false));
        let wait_done = Rc::new(Cell::new(false));

        let ut_flag = Rc::clone(&ut_done);
        let met_flag = Rc::clone(&met_done);
        let wait_flag = Rc::clone(&wait_done);

        exec.spawn(async move {
            sleep_ut(5.0).await;
            ut_flag.set(true);
        });
        exec.spawn(async move {
            sleep_met(5.0).await;
            met_flag.set(true);
        });
        exec.spawn(async move {
            wait_for_duration(2.0, |tlm| tlm.altitude_asl > 100.0).await;
            wait_flag.set(true);
        });

        let mut cmd = ControlCommand::new();
        let mut tlm = frame_at(f64::NAN, f64::NAN);
        tlm.altitude_asl = 200.0;

        // First polls with NaN, -inf, and +inf must neither latch nor false-trigger.
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        tlm.ut = f64::NEG_INFINITY;
        tlm.met = f64::NEG_INFINITY;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        tlm.ut = f64::INFINITY;
        tlm.met = f64::INFINITY;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        // First finite telemetry latches the baseline without immediately firing.
        tlm.ut = 100.0;
        tlm.met = 10.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        // Mid-sleep NaN / -inf ticks must not corrupt or reset latched baselines.
        tlm.ut = f64::NAN;
        tlm.met = f64::NEG_INFINITY;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        // Just before each deadline: still pending.
        tlm.ut = 101.9;
        tlm.met = 14.9;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(!met_done.get());
        assert!(!wait_done.get());

        // At UT=102.0 (2.0s elapsed) and MET=15.0 (5.0s elapsed): wait_for_duration and sleep_met finish.
        tlm.ut = 102.0;
        tlm.met = 15.0;
        exec.poll(&tlm, &mut cmd);
        assert!(!ut_done.get());
        assert!(met_done.get());
        assert!(wait_done.get());

        // At UT=105.0 (5.0s elapsed): sleep_ut finishes.
        tlm.ut = 105.0;
        exec.poll(&tlm, &mut cmd);
        assert!(ut_done.get());
        assert_eq!(exec.active_count(), 0);
    }

    #[cfg(feature = "std")]
    #[test]
    fn select2_panic_in_drop_never_double_drops() {
        struct PanicDropFuture {
            drops: Rc<Cell<usize>>,
            ready: bool,
            panic_on_drop: bool,
        }

        impl Future for PanicDropFuture {
            type Output = ();

            fn poll(self: Pin<&mut Self>, _cx: &mut Context<'_>) -> Poll<Self::Output> {
                if self.ready {
                    Poll::Ready(())
                } else {
                    Poll::Pending
                }
            }
        }

        impl Drop for PanicDropFuture {
            fn drop(&mut self) {
                self.drops.set(self.drops.get() + 1);
                if self.panic_on_drop {
                    panic!("simulated panic in future Drop");
                }
            }
        }

        // Case 1: winner (`a`) panics inside `Drop` while `Select2::poll` drops it.
        let drops_a = Rc::new(Cell::new(0));
        let drops_b = Rc::new(Cell::new(0));
        let fut_a = PanicDropFuture {
            drops: Rc::clone(&drops_a),
            ready: true,
            panic_on_drop: true,
        };
        let fut_b = PanicDropFuture {
            drops: Rc::clone(&drops_b),
            ready: false,
            panic_on_drop: false,
        };

        let mut exec = Executor::new();
        exec.spawn(async move {
            let _ = select(fut_a, fut_b).await;
        });
        let tlm = frame_at(0.0, 0.0);
        let mut cmd = ControlCommand::new();

        let res_winner_panic = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            exec.poll(&tlm, &mut cmd);
        }));
        assert!(res_winner_panic.is_err());
        assert_eq!(drops_a.get(), 1);
        assert_eq!(drops_b.get(), 1);

        // Case 2: loser (`b`) panics inside `Drop` after winner (`a`) is dropped cleanly.
        let drops_a2 = Rc::new(Cell::new(0));
        let drops_b2 = Rc::new(Cell::new(0));
        let fut_a2 = PanicDropFuture {
            drops: Rc::clone(&drops_a2),
            ready: true,
            panic_on_drop: false,
        };
        let fut_b2 = PanicDropFuture {
            drops: Rc::clone(&drops_b2),
            ready: false,
            panic_on_drop: true,
        };

        let mut exec2 = Executor::new();
        exec2.spawn(async move {
            let _ = select(fut_a2, fut_b2).await;
        });

        let res_loser_panic = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            exec2.poll(&tlm, &mut cmd);
        }));
        assert!(res_loser_panic.is_err());
        assert_eq!(drops_a2.get(), 1);
        assert_eq!(drops_b2.get(), 1);
    }
}
