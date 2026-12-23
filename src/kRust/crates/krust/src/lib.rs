#![cfg_attr(not(feature = "std"), no_std)]
//! kRust — Rust SDK for kFSW (Kerbal Flight Software) on kWASM (`docs/KRUST_SDK.md`).

extern crate alloc;

pub mod app;
pub mod context;
pub mod fs_ipc;
pub mod handles;
pub mod math;
pub mod task;
pub mod types;
pub mod world;

#[doc(hidden)]
#[path = "private.rs"]
pub mod __private;

#[cfg(test)]
mod tests;

pub use krust_macros::{app, commands};

pub use krust_sys::{
    AbiError, BodyInfo, BodyInfoFlags, CookedFlags, DiscreteTriggers, GuiEvent, GuiEventType,
    KwasmStatus, ModeFlags, OrbitEndTransition, OrbitPatchInfo, PartInfo, PartInfoFlags, SasMode,
    Situation, TargetType, TlmFlags, ToggleMask, VesselBounds, ABORT_HANDLED, ABORT_UNHANDLED,
    ABI_VERSION_CURRENT, ABI_VERSION_MAJOR_MASK, BODY_INFO_SIZE, CMD_SIZE,
    ERR_BUFFER_TOO_SMALL, ERR_CAPABILITY_UNSUPPORTED, ERR_INTERNAL, ERR_INVALID_ARG,
    ERR_INVALID_HANDLE, ERR_NOT_FOUND, ERR_NO_COMMNET, ERR_PERMISSION_DENIED, ERR_STORAGE_FULL,
    ERR_UNSUPPORTED, FS_VOL_ARCHIVE, FS_VOL_FLASH, GUI_EVENT_SIZE, GUI_WIDGET_BUTTON,
    GUI_WIDGET_HGROUP, GUI_WIDGET_LABEL, GUI_WIDGET_SLIDER, GUI_WIDGET_TEXT_INPUT,
    GUI_WIDGET_TOGGLE, GUI_WIDGET_VGROUP, INVALID_HANDLE, KWASM_MISSING_EXPORT, KWASM_OK,
    KWASM_OUT_OF_FUEL, KWASM_REENTRANT, KWASM_TRAP, LOG_DEBUG, LOG_ERROR, LOG_INFO, LOG_TRACE,
    LOG_WARN, ORBIT_PATCH_INFO_SIZE, PART_INFO_SIZE, RESOURCE_SCOPE_PART, RESOURCE_SCOPE_STAGE,
    RESOURCE_SCOPE_VESSEL, TLM_SIZE, VECDRAW_FRAME_BODY_INERTIAL_BODY,
    VECDRAW_FRAME_BODY_INERTIAL_VESSEL, VECDRAW_FRAME_TOPOCENTRIC_ENU, VESSEL_BOUNDS_SIZE,
};

pub use crate::app::{AbortAction, CommandHandler, FlightSoftware};
pub use crate::context::{FlightContext, HudMessage, LogEntry, LogLevel, MockFlightContext};
#[cfg(feature = "json")]
pub use crate::fs_ipc::FsEntry;
pub use crate::fs_ipc::{Fs, Ipc, IpcMessage, Volume};
pub use crate::handles::{Body, ManeuverNode, Part, PartModule, Target, VecDraw, Vessel};
pub use crate::math::{PidController, Quatd, Vec3d};
pub use crate::task::{
    join2, sleep_met, sleep_ut, wait_for_duration, wait_until, with_cmd, with_tlm, yield_now,
    Either, Executor, Select2, TaskHandle,
};
pub use crate::types::{ControlCommand, TelemetryFrame};
pub use crate::world::{
    BodiesApi, BurnVector, DockingPortFacing, MockBody, MockManeuverNode, MockPart,
    MockPartModule, MockTarget, MockVecDraw, MockVessel, MockWarpCall, MockWorld, NodesApi,
    OrbitApi, OrbitState, PartsApi, ResourceScope, ResourceTotals, ResourcesApi, TargetsApi,
    VecDrawApi, VecDrawFrame, VesselsApi, WarpApi, WarpStatus,
};

/// Common imports for flight software programs (`use krust::prelude::*;`).
pub mod prelude {
    pub use crate::app::{AbortAction, CommandHandler, FlightSoftware};
    pub use crate::context::{FlightContext, HudMessage, LogEntry, LogLevel, MockFlightContext};
    #[cfg(feature = "json")]
    pub use crate::fs_ipc::FsEntry;
    pub use crate::fs_ipc::{Fs, Ipc, IpcMessage, Volume};
    pub use crate::handles::{Body, ManeuverNode, Part, PartModule, Target, VecDraw, Vessel};
    pub use crate::math::{PidController, Quatd, Vec3d};
    pub use crate::task::{
        join, join2, select, sleep_met, sleep_ut, wait_for_duration, wait_until, with_cmd,
        with_tlm, yield_now, Either, Executor, TaskHandle,
    };
    pub use crate::types::{ControlCommand, TelemetryFrame};
    pub use crate::world::{
        BurnVector, DockingPortFacing, OrbitState, ResourceScope, ResourceTotals, VecDrawFrame,
        WarpStatus,
    };
    pub use crate::{
        app, commands, AbiError, BodyInfo, BodyInfoFlags, CookedFlags, DiscreteTriggers, GuiEvent,
        GuiEventType, KwasmStatus, ModeFlags, OrbitEndTransition, OrbitPatchInfo, PartInfo,
        PartInfoFlags, SasMode, Situation, TargetType, TlmFlags, ToggleMask, VesselBounds,
    };
}
