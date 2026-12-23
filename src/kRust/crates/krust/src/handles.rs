//! Owned RAII wrappers around generational `u64` host handles (`docs/KWASM_ABI.md` §1.3, §5.2).
//!
//! Each handle calls `host_handle_release` automatically in [`Drop`] on `wasm32-unknown-unknown`,
//! or notifies the mock handle tracker in native tests. Handle types intentionally do NOT
//! implement `Copy` or `Clone`.

use core::fmt;
use core::hash::{Hash, Hasher};

#[cfg(not(target_arch = "wasm32"))]
use alloc::{collections::BTreeMap, rc::Rc, vec::Vec};
#[cfg(not(target_arch = "wasm32"))]
use core::cell::RefCell;

#[cfg(not(target_arch = "wasm32"))]
use krust_sys::AbiError;

/// Object category associated with a mock handle.
#[cfg(not(target_arch = "wasm32"))]
#[derive(Copy, Clone, Debug, PartialEq, Eq, Hash)]
pub(crate) enum HandleKind {
    Part,
    PartModule,
    Body,
    Vessel,
    ManeuverNode,
    VecDraw,
}

#[cfg(not(target_arch = "wasm32"))]
#[derive(Default)]
struct HandleTrackerState {
    next_id: u64,
    live: BTreeMap<u64, (HandleKind, u64)>,
    released: Vec<u64>,
}

/// Shared mock handle registry used on non-`wasm32` targets to validate handles and detect leaks.
#[cfg(not(target_arch = "wasm32"))]
#[derive(Clone, Default)]
pub(crate) struct MockHandleTracker {
    inner: Rc<RefCell<HandleTrackerState>>,
}

#[cfg(not(target_arch = "wasm32"))]
impl MockHandleTracker {
    pub(crate) fn mint(&self, kind: HandleKind, object_id: u64) -> u64 {
        let mut state = self.inner.borrow_mut();
        state.next_id = state.next_id.wrapping_add(1).max(1);
        let handle = state.next_id;
        state.live.insert(handle, (kind, object_id));
        handle
    }

    pub(crate) fn release(&self, handle: u64) -> bool {
        if handle == 0 {
            return false;
        }
        let mut state = self.inner.borrow_mut();
        if state.live.remove(&handle).is_some() {
            state.released.push(handle);
            true
        } else {
            false
        }
    }

    pub(crate) fn is_valid(&self, handle: u64) -> bool {
        handle != 0 && self.inner.borrow().live.contains_key(&handle)
    }

    pub(crate) fn lookup(&self, handle: u64, expected: HandleKind) -> Result<u64, AbiError> {
        if handle == 0 {
            return Err(AbiError::InvalidHandle);
        }
        let state = self.inner.borrow();
        match state.live.get(&handle) {
            Some(&(kind, object_id)) if kind == expected => Ok(object_id),
            _ => Err(AbiError::InvalidHandle),
        }
    }

    pub(crate) fn lookup_any(&self, handle: u64) -> Result<(HandleKind, u64), AbiError> {
        if handle == 0 {
            return Err(AbiError::InvalidHandle);
        }
        self.inner
            .borrow()
            .live
            .get(&handle)
            .copied()
            .ok_or(AbiError::InvalidHandle)
    }

    pub(crate) fn live_count(&self) -> usize {
        self.inner.borrow().live.len()
    }

    pub(crate) fn released_handles(&self) -> Vec<u64> {
        self.inner.borrow().released.clone()
    }

    pub(crate) fn clear(&self) {
        let mut state = self.inner.borrow_mut();
        state.live.clear();
        state.released.clear();
    }
}

macro_rules! define_handle {
    ($(#[$meta:meta])* $name:ident) => {
        $(#[$meta])*
        pub struct $name {
            handle: u64,
            #[cfg(not(target_arch = "wasm32"))]
            tracker: Option<MockHandleTracker>,
        }

        impl $name {
            /// Returns the underlying raw generational `u64` handle.
            #[inline]
            pub fn raw(&self) -> u64 {
                self.handle
            }

            /// Returns `true` if this handle is non-zero and still valid on the host.
            #[inline]
            pub fn is_valid(&self) -> bool {
                if self.handle == 0 {
                    return false;
                }
                #[cfg(target_arch = "wasm32")]
                {
                    unsafe { krust_sys::host_handle_is_valid(self.handle) == 1 }
                }
                #[cfg(not(target_arch = "wasm32"))]
                {
                    self.tracker
                        .as_ref()
                        .is_some_and(|t| t.is_valid(self.handle))
                }
            }

            #[cfg(target_arch = "wasm32")]
            #[inline]
            pub(crate) fn from_raw_wasm(handle: u64) -> Self {
                Self { handle }
            }

            #[cfg(not(target_arch = "wasm32"))]
            #[inline]
            pub(crate) fn from_raw_mock(handle: u64, tracker: MockHandleTracker) -> Self {
                Self {
                    handle,
                    tracker: Some(tracker),
                }
            }

            /// Disarms RAII `Drop` release and returns the raw handle (used when an explicit
            /// destroying host import or type conversion takes ownership).
            #[allow(dead_code)]
            #[inline]
            pub(crate) fn disarm(&mut self) -> u64 {
                let h = self.handle;
                self.handle = 0;
                #[cfg(not(target_arch = "wasm32"))]
                {
                    self.tracker = None;
                }
                h
            }

            #[cfg(not(target_arch = "wasm32"))]
            #[allow(dead_code)]
            #[inline]
            pub(crate) fn take_tracker(&mut self) -> Option<MockHandleTracker> {
                self.tracker.take()
            }
        }

        impl Drop for $name {
            fn drop(&mut self) {
                if self.handle != 0 {
                    #[cfg(target_arch = "wasm32")]
                    unsafe {
                        let _ = krust_sys::host_handle_release(self.handle);
                    }
                    #[cfg(not(target_arch = "wasm32"))]
                    if let Some(ref tracker) = self.tracker {
                        tracker.release(self.handle);
                    }
                }
            }
        }

        impl PartialEq for $name {
            #[inline]
            fn eq(&self, other: &Self) -> bool {
                self.handle == other.handle
            }
        }

        impl Eq for $name {}

        impl Hash for $name {
            #[inline]
            fn hash<H: Hasher>(&self, state: &mut H) {
                self.handle.hash(state);
            }
        }

        impl fmt::Debug for $name {
            fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                f.debug_tuple(stringify!($name))
                    .field(&self.handle)
                    .finish()
            }
        }
    };
}

define_handle!(
    /// Owned RAII handle to a vessel `Part`. Releases via `host_handle_release` on drop.
    Part
);

define_handle!(
    /// Owned RAII handle to a `PartModule` attached to a part. Releases on drop.
    PartModule
);

define_handle!(
    /// Owned RAII handle to a celestial `Body`. Releases on drop.
    Body
);

define_handle!(
    /// Owned RAII handle to a `Vessel`. Releases on drop.
    Vessel
);

define_handle!(
    /// Owned RAII handle to a planned `ManeuverNode`. Releases on drop.
    ManeuverNode
);

define_handle!(
    /// Owned RAII handle to an in-world 3D `VecDraw` arrow. Releases on drop.
    VecDraw
);

define_handle!(
    /// Owned RAII handle to the currently targeted object (`Body`, `Vessel`, or docking-port `Part`).
    ///
    /// Because `host_target_current()` returns an untagged handle, inspect `TelemetryFrame::target_kind()`
    /// and convert via [`Target::into_body`], [`Target::into_vessel`], or [`Target::into_part`] when needed.
    Target
);

macro_rules! impl_target_conversion {
    ($from:ident => $to:ident, $fn_name:ident) => {
        impl $from {
            /// Transfers ownership of the underlying handle without releasing it.
            #[inline]
            pub fn $fn_name(mut self) -> $to {
                #[cfg(not(target_arch = "wasm32"))]
                let tracker = self.take_tracker();
                let handle = self.disarm();
                #[cfg(target_arch = "wasm32")]
                {
                    $to::from_raw_wasm(handle)
                }
                #[cfg(not(target_arch = "wasm32"))]
                {
                    $to { handle, tracker }
                }
            }
        }
    };
}

impl_target_conversion!(Target => Body, into_body);
impl_target_conversion!(Target => Vessel, into_vessel);
impl_target_conversion!(Target => Part, into_part);
impl_target_conversion!(Body => Target, into_target);
impl_target_conversion!(Vessel => Target, into_target);
impl_target_conversion!(Part => Target, into_target);
