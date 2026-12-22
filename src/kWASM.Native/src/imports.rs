//! Host import IDs, transient `KwasmCaller` memory accessors, and `env.*` linker registration.

use core::{ffi::c_void, marker::PhantomData};

use wasmi::{errors::LinkerError, Caller, Extern, Linker, Memory, StoreLimits};

use crate::abi::{self, KwasmCaller};

/// Non-null host import dispatcher stored inside [`HostState`].
pub type DispatchFn = unsafe extern "C" fn(
    caller: *mut KwasmCaller,
    user_data: *mut c_void,
    import_id: u32,
    args: *const u64,
    arg_count: u32,
) -> i64;

/// Per-instance host state owned by `wasmi::Store<HostState>`.
pub struct HostState {
    pub dispatch: DispatchFn,
    /// Opaque host pointer (`GCHandle` in C#), stored as `usize` so `HostState` remains `Send + Sync`.
    pub user_data: usize,
    /// Copyable handle to the guest's exported linear memory (populated right after instantiation).
    pub memory: Option<Memory>,
    /// Resource limits enforcing linear memory, instance, memory, and table bounds.
    pub limits: StoreLimits,
    /// Set `true` once `kfsw_abi_version()` passes; gates side-effecting imports during `start`.
    pub ready: bool,
}

// Host import IDs matching the C# bridge.
pub const HOST_LOG: u32 = 100;
pub const HOST_HUD_TEXT: u32 = 101;
pub const HOST_SET_STATUS: u32 = 102;
pub const HOST_FUEL_REMAINING: u32 = 103;

pub const HOST_HANDLE_RELEASE: u32 = 200;
pub const HOST_HANDLE_IS_VALID: u32 = 201;

pub const HOST_PART_LIST: u32 = 300;
pub const HOST_PART_FIND_BY_TAG: u32 = 301;
pub const HOST_PART_GET_INFO: u32 = 302;
pub const HOST_PART_MAKE_REFERENCE: u32 = 303;
pub const HOST_PART_GET_MODULE: u32 = 304;
pub const HOST_MODULE_GET_FIELD_F64: u32 = 305;
pub const HOST_MODULE_SET_FIELD_F64: u32 = 306;
pub const HOST_MODULE_GET_FIELD_STR: u32 = 307;
pub const HOST_MODULE_DO_EVENT: u32 = 308;
pub const HOST_MODULE_DO_ACTION: u32 = 309;
pub const HOST_RESOURCE_QUERY: u32 = 310;
pub const HOST_VESSEL_GET_BOUNDS: u32 = 311;

pub const HOST_BODY_CURRENT: u32 = 400;
pub const HOST_BODY_FIND: u32 = 401;
pub const HOST_BODY_GET_INFO: u32 = 402;
pub const HOST_BODY_TERRAIN_ALTITUDE: u32 = 403;
pub const HOST_ORBIT_PREDICT_POS_VEL: u32 = 404;
pub const HOST_ORBIT_GET_PATCH_COUNT: u32 = 405;
pub const HOST_ORBIT_GET_PATCH_INFO: u32 = 406;
pub const HOST_NODE_CREATE: u32 = 407;
pub const HOST_NODE_UPDATE: u32 = 408;
pub const HOST_NODE_REMOVE: u32 = 409;
pub const HOST_NODE_GET_NEXT: u32 = 410;
pub const HOST_NODE_GET_BURN_VECTOR: u32 = 411;
pub const HOST_WARP_SET_RATE: u32 = 412;
pub const HOST_WARP_TO: u32 = 413;
pub const HOST_WARP_CANCEL: u32 = 414;
pub const HOST_WARP_GET_STATUS: u32 = 415;

pub const HOST_TARGET_CURRENT: u32 = 500;
pub const HOST_TARGET_SET: u32 = 501;
pub const HOST_TARGET_CLEAR: u32 = 502;
pub const HOST_VESSEL_LIST: u32 = 503;
pub const HOST_DOCKING_PORT_GET_FACING: u32 = 504;

pub const HOST_VECDRAW_CREATE: u32 = 600;
pub const HOST_VECDRAW_UPDATE: u32 = 601;
pub const HOST_VECDRAW_DESTROY: u32 = 602;

pub const HOST_FS_READ: u32 = 700;
pub const HOST_FS_WRITE: u32 = 701;
pub const HOST_FS_DELETE: u32 = 702;
pub const HOST_FS_LIST: u32 = 703;

pub const HOST_IPC_SEND: u32 = 800;
pub const HOST_IPC_RECV: u32 = 801;
pub const HOST_ADDON_CALL: u32 = 802;

pub const HOST_GUI_WINDOW_CREATE: u32 = 900;
pub const HOST_GUI_WIDGET_ADD: u32 = 901;
pub const HOST_GUI_WIDGET_SET_TEXT: u32 = 902;
pub const HOST_GUI_WIDGET_GET_TEXT: u32 = 903;
pub const HOST_GUI_WIDGET_SET_F64: u32 = 904;
pub const HOST_GUI_POLL_EVENTS: u32 = 905;
pub const HOST_PLOT_CREATE: u32 = 906;
pub const HOST_PLOT_PUSH_SAMPLE: u32 = 907;
pub const HOST_PLOT_CLEAR: u32 = 908;

#[inline]
fn resolve_caller_memory(caller: &Caller<'_, HostState>) -> Option<Memory> {
    caller
        .data()
        .memory
        .or_else(|| caller.get_export("memory").and_then(Extern::into_memory))
}

struct CallerOps<'a>(PhantomData<fn(&'a ()) -> &'a ()>);

impl<'a> CallerOps<'a> {
    fn read(ctx: *mut c_void, guest_ptr: u32, dst: &mut [u8]) -> i32 {
        if dst.is_empty() {
            return abi::KWASM_OK;
        }
        // SAFETY: `ctx` points to a live `Caller<'a, HostState>` exclusively accessible
        // for the synchronous duration of the host dispatch callback.
        let caller = unsafe { &mut *ctx.cast::<Caller<'a, HostState>>() };
        let Some(memory) = resolve_caller_memory(caller) else {
            return abi::ERR_INTERNAL;
        };
        let start = guest_ptr as usize;
        let Some(end) = start.checked_add(dst.len()) else {
            return abi::ERR_INVALID_ARG;
        };
        let data = memory.data(&*caller);
        let Some(slice) = data.get(start..end) else {
            return abi::ERR_INVALID_ARG;
        };
        dst.copy_from_slice(slice);
        abi::KWASM_OK
    }

    fn write(ctx: *mut c_void, guest_ptr: u32, src: &[u8]) -> i32 {
        if src.is_empty() {
            return abi::KWASM_OK;
        }
        // SAFETY: `ctx` points to a live `Caller<'a, HostState>` exclusively accessible
        // for the synchronous duration of the host dispatch callback.
        let caller = unsafe { &mut *ctx.cast::<Caller<'a, HostState>>() };
        let Some(memory) = resolve_caller_memory(caller) else {
            return abi::ERR_INTERNAL;
        };
        let start = guest_ptr as usize;
        let Some(end) = start.checked_add(src.len()) else {
            return abi::ERR_INVALID_ARG;
        };
        let data = memory.data_mut(caller);
        let Some(slice) = data.get_mut(start..end) else {
            return abi::ERR_INVALID_ARG;
        };
        slice.copy_from_slice(src);
        abi::KWASM_OK
    }
}

#[inline]
fn dispatch<'a>(mut caller: Caller<'a, HostState>, import_id: u32, args: &[u64]) -> i64 {
    // Only diagnostic logging is permitted before `kfsw_abi_version()` succeeds (e.g. during `start`).
    if !caller.data().ready && import_id != HOST_LOG {
        return abi::ERR_PERMISSION_DENIED as i64;
    }
    let dispatch_fn = caller.data().dispatch;
    let user_data = caller.data().user_data as *mut c_void;
    let mut kwasm_caller = KwasmCaller {
        ctx: (&mut caller as *mut Caller<'a, HostState>).cast::<c_void>(),
        read_fn: CallerOps::<'a>::read,
        write_fn: CallerOps::<'a>::write,
    };
    // SAFETY: `dispatch_fn` stays valid for the lifetime of `KwasmInstance`, and
    // `kwasm_caller` is strictly stack-scoped to this synchronous callback invocation.
    unsafe {
        dispatch_fn(
            &mut kwasm_caller,
            user_data,
            import_id,
            args.as_ptr(),
            args.len() as u32,
        )
    }
}

/// Registers all 58 `"env"` host imports defined in `docs/KWASM_ABI.md` §5.
pub fn register_host_imports(linker: &mut Linker<HostState>) -> Result<(), LinkerError> {
    // §5.1 Logging, HUD & Diagnostics
    linker.func_wrap(
        "env",
        "host_log",
        |c: Caller<'_, HostState>, level: u32, ptr: u32, len: u32| -> i32 {
            dispatch(c, HOST_LOG, &[level as u64, ptr as u64, len as u64]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_hud_text",
        |c: Caller<'_, HostState>, ptr: u32, len: u32, duration_s: f32, style: u32, rgba: u32| -> i32 {
            dispatch(
                c,
                HOST_HUD_TEXT,
                &[
                    ptr as u64,
                    len as u64,
                    duration_s.to_bits() as u64,
                    style as u64,
                    rgba as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_set_status",
        |c: Caller<'_, HostState>, ptr: u32, len: u32| -> i32 {
            dispatch(c, HOST_SET_STATUS, &[ptr as u64, len as u64]) as i32
        },
    )?;
    // Handled directly inside Rust with zero host round-trip.
    linker.func_wrap(
        "env",
        "host_fuel_remaining",
        |c: Caller<'_, HostState>| -> u64 { c.get_fuel().unwrap_or(0) },
    )?;

    // §5.2 Handle Lifecycle
    linker.func_wrap(
        "env",
        "host_handle_release",
        |c: Caller<'_, HostState>, handle: u64| -> i32 {
            dispatch(c, HOST_HANDLE_RELEASE, &[handle]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_handle_is_valid",
        |c: Caller<'_, HostState>, handle: u64| -> i32 {
            dispatch(c, HOST_HANDLE_IS_VALID, &[handle]) as i32
        },
    )?;

    // §5.3 Parts, Dynamic PartModule Reflection, Bounds & Resources
    linker.func_wrap(
        "env",
        "host_part_list",
        |c: Caller<'_, HostState>, out_handles_ptr: u32, cap_count: u32| -> i32 {
            dispatch(c, HOST_PART_LIST, &[out_handles_ptr as u64, cap_count as u64]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_part_find_by_tag",
        |c: Caller<'_, HostState>, tag_ptr: u32, tag_len: u32, out_handles_ptr: u32, cap_count: u32| -> i32 {
            dispatch(
                c,
                HOST_PART_FIND_BY_TAG,
                &[
                    tag_ptr as u64,
                    tag_len as u64,
                    out_handles_ptr as u64,
                    cap_count as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_part_get_info",
        |c: Caller<'_, HostState>, part_h: u64, out_info_ptr: u32| -> i32 {
            dispatch(c, HOST_PART_GET_INFO, &[part_h, out_info_ptr as u64]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_part_make_reference",
        |c: Caller<'_, HostState>, part_h: u64| -> i32 {
            dispatch(c, HOST_PART_MAKE_REFERENCE, &[part_h]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_part_get_module",
        |c: Caller<'_, HostState>, part_h: u64, name_ptr: u32, name_len: u32| -> u64 {
            dispatch(
                c,
                HOST_PART_GET_MODULE,
                &[part_h, name_ptr as u64, name_len as u64],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_module_get_field_f64",
        |c: Caller<'_, HostState>, mod_h: u64, field_ptr: u32, field_len: u32, out_val_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_MODULE_GET_FIELD_F64,
                &[mod_h, field_ptr as u64, field_len as u64, out_val_ptr as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_module_set_field_f64",
        |c: Caller<'_, HostState>, mod_h: u64, field_ptr: u32, field_len: u32, val: f64| -> i32 {
            dispatch(
                c,
                HOST_MODULE_SET_FIELD_F64,
                &[mod_h, field_ptr as u64, field_len as u64, val.to_bits()],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_module_get_field_str",
        |c: Caller<'_, HostState>,
         mod_h: u64,
         field_ptr: u32,
         field_len: u32,
         out_ptr: u32,
         out_cap: u32|
         -> i32 {
            dispatch(
                c,
                HOST_MODULE_GET_FIELD_STR,
                &[
                    mod_h,
                    field_ptr as u64,
                    field_len as u64,
                    out_ptr as u64,
                    out_cap as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_module_do_event",
        |c: Caller<'_, HostState>, mod_h: u64, event_ptr: u32, event_len: u32| -> i32 {
            dispatch(
                c,
                HOST_MODULE_DO_EVENT,
                &[mod_h, event_ptr as u64, event_len as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_module_do_action",
        |c: Caller<'_, HostState>, mod_h: u64, action_ptr: u32, action_len: u32, activate: u32| -> i32 {
            dispatch(
                c,
                HOST_MODULE_DO_ACTION,
                &[mod_h, action_ptr as u64, action_len as u64, activate as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_resource_query",
        |c: Caller<'_, HostState>,
         scope: u32,
         scope_h: u64,
         res_name_ptr: u32,
         res_name_len: u32,
         out_amount_ptr: u32,
         out_max_ptr: u32|
         -> i32 {
            dispatch(
                c,
                HOST_RESOURCE_QUERY,
                &[
                    scope as u64,
                    scope_h,
                    res_name_ptr as u64,
                    res_name_len as u64,
                    out_amount_ptr as u64,
                    out_max_ptr as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_vessel_get_bounds",
        |c: Caller<'_, HostState>, out_bounds_ptr: u32| -> i32 {
            dispatch(c, HOST_VESSEL_GET_BOUNDS, &[out_bounds_ptr as u64]) as i32
        },
    )?;

    // §5.4 Bodies, Terrain, Orbits, Conic Patches, Timewarp & Maneuver Nodes
    linker.func_wrap(
        "env",
        "host_body_current",
        |c: Caller<'_, HostState>| -> u64 { dispatch(c, HOST_BODY_CURRENT, &[]) as u64 },
    )?;
    linker.func_wrap(
        "env",
        "host_body_find",
        |c: Caller<'_, HostState>, name_ptr: u32, name_len: u32| -> u64 {
            dispatch(c, HOST_BODY_FIND, &[name_ptr as u64, name_len as u64]) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_body_get_info",
        |c: Caller<'_, HostState>, body_h: u64, out_info_ptr: u32| -> i32 {
            dispatch(c, HOST_BODY_GET_INFO, &[body_h, out_info_ptr as u64]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_body_terrain_altitude",
        |c: Caller<'_, HostState>, body_h: u64, lat_rad: f64, lon_rad: f64, out_alt_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_BODY_TERRAIN_ALTITUDE,
                &[body_h, lat_rad.to_bits(), lon_rad.to_bits(), out_alt_ptr as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_orbit_predict_pos_vel",
        |c: Caller<'_, HostState>, target_h: u64, ut: f64, out_pos_ptr: u32, out_vel_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_ORBIT_PREDICT_POS_VEL,
                &[target_h, ut.to_bits(), out_pos_ptr as u64, out_vel_ptr as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_orbit_get_patch_count",
        |c: Caller<'_, HostState>, target_h: u64| -> i32 {
            dispatch(c, HOST_ORBIT_GET_PATCH_COUNT, &[target_h]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_orbit_get_patch_info",
        |c: Caller<'_, HostState>, target_h: u64, patch_idx: u32, out_patch_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_ORBIT_GET_PATCH_INFO,
                &[target_h, patch_idx as u64, out_patch_ptr as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_node_create",
        |c: Caller<'_, HostState>, ut: f64, radial: f64, normal: f64, prograde: f64| -> u64 {
            dispatch(
                c,
                HOST_NODE_CREATE,
                &[
                    ut.to_bits(),
                    radial.to_bits(),
                    normal.to_bits(),
                    prograde.to_bits(),
                ],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_node_update",
        |c: Caller<'_, HostState>, node_h: u64, ut: f64, radial: f64, normal: f64, prograde: f64| -> i32 {
            dispatch(
                c,
                HOST_NODE_UPDATE,
                &[
                    node_h,
                    ut.to_bits(),
                    radial.to_bits(),
                    normal.to_bits(),
                    prograde.to_bits(),
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_node_remove",
        |c: Caller<'_, HostState>, node_h: u64| -> i32 {
            dispatch(c, HOST_NODE_REMOVE, &[node_h]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_node_get_next",
        |c: Caller<'_, HostState>| -> u64 { dispatch(c, HOST_NODE_GET_NEXT, &[]) as u64 },
    )?;
    linker.func_wrap(
        "env",
        "host_node_get_burn_vector",
        |c: Caller<'_, HostState>, node_h: u64, out_vec_ptr: u32, out_ut_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_NODE_GET_BURN_VECTOR,
                &[node_h, out_vec_ptr as u64, out_ut_ptr as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_warp_set_rate",
        |c: Caller<'_, HostState>, rate_index: u32, physics_warp: u32| -> i32 {
            dispatch(c, HOST_WARP_SET_RATE, &[rate_index as u64, physics_warp as u64]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_warp_to",
        |c: Caller<'_, HostState>, target_ut: f64| -> i32 {
            dispatch(c, HOST_WARP_TO, &[target_ut.to_bits()]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_warp_cancel",
        |c: Caller<'_, HostState>| -> i32 { dispatch(c, HOST_WARP_CANCEL, &[]) as i32 },
    )?;
    linker.func_wrap(
        "env",
        "host_warp_get_status",
        |c: Caller<'_, HostState>, out_rate_ptr: u32, out_is_physics_ptr: u32| -> i32 {
            dispatch(
                c,
                HOST_WARP_GET_STATUS,
                &[out_rate_ptr as u64, out_is_physics_ptr as u64],
            ) as i32
        },
    )?;

    // §5.5 Targets, Nearby Vessels & Docking Ports
    linker.func_wrap(
        "env",
        "host_target_current",
        |c: Caller<'_, HostState>| -> u64 { dispatch(c, HOST_TARGET_CURRENT, &[]) as u64 },
    )?;
    linker.func_wrap(
        "env",
        "host_target_set",
        |c: Caller<'_, HostState>, handle: u64| -> i32 {
            dispatch(c, HOST_TARGET_SET, &[handle]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_target_clear",
        |c: Caller<'_, HostState>| -> i32 { dispatch(c, HOST_TARGET_CLEAR, &[]) as i32 },
    )?;
    linker.func_wrap(
        "env",
        "host_vessel_list",
        |c: Caller<'_, HostState>, max_range_m: f64, out_handles_ptr: u32, cap_count: u32| -> i32 {
            dispatch(
                c,
                HOST_VESSEL_LIST,
                &[max_range_m.to_bits(), out_handles_ptr as u64, cap_count as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_docking_port_get_facing",
        |c: Caller<'_, HostState>,
         part_h: u64,
         out_pos_eci_ptr: u32,
         out_dir_eci_ptr: u32,
         out_state_ptr: u32|
         -> i32 {
            dispatch(
                c,
                HOST_DOCKING_PORT_GET_FACING,
                &[
                    part_h,
                    out_pos_eci_ptr as u64,
                    out_dir_eci_ptr as u64,
                    out_state_ptr as u64,
                ],
            ) as i32
        },
    )?;

    // §5.6 3D Vector Drawing (VECDRAW)
    linker.func_wrap(
        "env",
        "host_vecdraw_create",
        |c: Caller<'_, HostState>,
         frame: u32,
         start_ptr: u32,
         vec_ptr: u32,
         rgba: u32,
         width: f32,
         label_ptr: u32,
         label_len: u32|
         -> u64 {
            dispatch(
                c,
                HOST_VECDRAW_CREATE,
                &[
                    frame as u64,
                    start_ptr as u64,
                    vec_ptr as u64,
                    rgba as u64,
                    width.to_bits() as u64,
                    label_ptr as u64,
                    label_len as u64,
                ],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_vecdraw_update",
        |c: Caller<'_, HostState>,
         vd_h: u64,
         frame: u32,
         start_ptr: u32,
         vec_ptr: u32,
         rgba: u32,
         visible: u32|
         -> i32 {
            dispatch(
                c,
                HOST_VECDRAW_UPDATE,
                &[
                    vd_h,
                    frame as u64,
                    start_ptr as u64,
                    vec_ptr as u64,
                    rgba as u64,
                    visible as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_vecdraw_destroy",
        |c: Caller<'_, HostState>, vd_h: u64| -> i32 {
            dispatch(c, HOST_VECDRAW_DESTROY, &[vd_h]) as i32
        },
    )?;

    // §5.7 Virtual Flash & Archive Storage
    linker.func_wrap(
        "env",
        "host_fs_read",
        |c: Caller<'_, HostState>, vol: u32, path_ptr: u32, path_len: u32, out_ptr: u32, out_cap: u32| -> i32 {
            dispatch(
                c,
                HOST_FS_READ,
                &[
                    vol as u64,
                    path_ptr as u64,
                    path_len as u64,
                    out_ptr as u64,
                    out_cap as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_fs_write",
        |c: Caller<'_, HostState>, vol: u32, path_ptr: u32, path_len: u32, data_ptr: u32, data_len: u32| -> i32 {
            dispatch(
                c,
                HOST_FS_WRITE,
                &[
                    vol as u64,
                    path_ptr as u64,
                    path_len as u64,
                    data_ptr as u64,
                    data_len as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_fs_delete",
        |c: Caller<'_, HostState>, vol: u32, path_ptr: u32, path_len: u32| -> i32 {
            dispatch(
                c,
                HOST_FS_DELETE,
                &[vol as u64, path_ptr as u64, path_len as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_fs_list",
        |c: Caller<'_, HostState>, vol: u32, out_json_ptr: u32, out_cap: u32| -> i32 {
            dispatch(
                c,
                HOST_FS_LIST,
                &[vol as u64, out_json_ptr as u64, out_cap as u64],
            ) as i32
        },
    )?;

    // §5.8 Inter-CPU Messaging (IPC) & AddOn Bridge
    linker.func_wrap(
        "env",
        "host_ipc_send",
        |c: Caller<'_, HostState>,
         target_tag_ptr: u32,
         target_tag_len: u32,
         channel: u32,
         data_ptr: u32,
         data_len: u32|
         -> i32 {
            dispatch(
                c,
                HOST_IPC_SEND,
                &[
                    target_tag_ptr as u64,
                    target_tag_len as u64,
                    channel as u64,
                    data_ptr as u64,
                    data_len as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_ipc_recv",
        |c: Caller<'_, HostState>,
         out_sender_ptr: u32,
         out_sender_cap: u32,
         out_sender_len_ptr: u32,
         out_channel_ptr: u32,
         out_data_ptr: u32,
         out_data_cap: u32|
         -> i32 {
            dispatch(
                c,
                HOST_IPC_RECV,
                &[
                    out_sender_ptr as u64,
                    out_sender_cap as u64,
                    out_sender_len_ptr as u64,
                    out_channel_ptr as u64,
                    out_data_ptr as u64,
                    out_data_cap as u64,
                ],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_addon_call",
        |c: Caller<'_, HostState>,
         addon_id: u32,
         op_id: u32,
         in_ptr: u32,
         in_len: u32,
         out_ptr: u32,
         out_cap: u32|
         -> i32 {
            dispatch(
                c,
                HOST_ADDON_CALL,
                &[
                    addon_id as u64,
                    op_id as u64,
                    in_ptr as u64,
                    in_len as u64,
                    out_ptr as u64,
                    out_cap as u64,
                ],
            ) as i32
        },
    )?;

    // §5.9 Retained-Mode Custom GUI & Live Telemetry Plots
    linker.func_wrap(
        "env",
        "host_gui_window_create",
        |c: Caller<'_, HostState>, title_ptr: u32, title_len: u32, width: f32, height: f32| -> u64 {
            dispatch(
                c,
                HOST_GUI_WINDOW_CREATE,
                &[
                    title_ptr as u64,
                    title_len as u64,
                    width.to_bits() as u64,
                    height.to_bits() as u64,
                ],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_gui_widget_add",
        |c: Caller<'_, HostState>,
         parent_h: u64,
         widget_type: u32,
         label_ptr: u32,
         label_len: u32,
         min_val: f64,
         max_val: f64,
         init_val: f64|
         -> u64 {
            dispatch(
                c,
                HOST_GUI_WIDGET_ADD,
                &[
                    parent_h,
                    widget_type as u64,
                    label_ptr as u64,
                    label_len as u64,
                    min_val.to_bits(),
                    max_val.to_bits(),
                    init_val.to_bits(),
                ],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_gui_widget_set_text",
        |c: Caller<'_, HostState>, widget_h: u64, ptr: u32, len: u32| -> i32 {
            dispatch(
                c,
                HOST_GUI_WIDGET_SET_TEXT,
                &[widget_h, ptr as u64, len as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_gui_widget_get_text",
        |c: Caller<'_, HostState>, widget_h: u64, out_ptr: u32, out_cap: u32| -> i32 {
            dispatch(
                c,
                HOST_GUI_WIDGET_GET_TEXT,
                &[widget_h, out_ptr as u64, out_cap as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_gui_widget_set_f64",
        |c: Caller<'_, HostState>, widget_h: u64, val: f64| -> i32 {
            dispatch(c, HOST_GUI_WIDGET_SET_F64, &[widget_h, val.to_bits()]) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_gui_poll_events",
        |c: Caller<'_, HostState>, window_h: u64, out_events_ptr: u32, cap_count: u32| -> i32 {
            dispatch(
                c,
                HOST_GUI_POLL_EVENTS,
                &[window_h, out_events_ptr as u64, cap_count as u64],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_plot_create",
        |c: Caller<'_, HostState>,
         parent_h: u64,
         title_ptr: u32,
         title_len: u32,
         capacity: u32,
         y_min: f64,
         y_max: f64,
         auto_scale: u32|
         -> u64 {
            dispatch(
                c,
                HOST_PLOT_CREATE,
                &[
                    parent_h,
                    title_ptr as u64,
                    title_len as u64,
                    capacity as u64,
                    y_min.to_bits(),
                    y_max.to_bits(),
                    auto_scale as u64,
                ],
            ) as u64
        },
    )?;
    linker.func_wrap(
        "env",
        "host_plot_push_sample",
        |c: Caller<'_, HostState>, plot_h: u64, series_idx: u32, x: f64, y: f64| -> i32 {
            dispatch(
                c,
                HOST_PLOT_PUSH_SAMPLE,
                &[plot_h, series_idx as u64, x.to_bits(), y.to_bits()],
            ) as i32
        },
    )?;
    linker.func_wrap(
        "env",
        "host_plot_clear",
        |c: Caller<'_, HostState>, plot_h: u64| -> i32 {
            dispatch(c, HOST_PLOT_CLEAR, &[plot_h]) as i32
        },
    )?;

    Ok(())
}
