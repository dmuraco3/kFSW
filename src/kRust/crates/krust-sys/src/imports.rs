//! Raw `"env"` host import declarations for `wasm32-unknown-unknown` guests.
//!
//! Matches `src/kWASM.Native/src/imports.rs` and `docs/KWASM_ABI.md` §5 (58 imports).

#[cfg(target_arch = "wasm32")]
#[link(wasm_import_module = "env")]
extern "C" {
    // §5.1 Logging, HUD & Diagnostics (4)
    pub fn host_log(level: u32, ptr: u32, len: u32) -> i32;
    pub fn host_hud_text(ptr: u32, len: u32, duration_s: f32, style: u32, rgba: u32) -> i32;
    pub fn host_set_status(ptr: u32, len: u32) -> i32;
    pub fn host_fuel_remaining() -> u64;

    // §5.2 Handle Lifecycle (2)
    pub fn host_handle_release(handle: u64) -> i32;
    pub fn host_handle_is_valid(handle: u64) -> i32;

    // §5.3 Parts, Dynamic PartModule Reflection, Bounds & Resources (12)
    pub fn host_part_list(out_handles_ptr: u32, cap_count: u32) -> i32;
    pub fn host_part_find_by_tag(
        tag_ptr: u32,
        tag_len: u32,
        out_handles_ptr: u32,
        cap_count: u32,
    ) -> i32;
    pub fn host_part_get_info(part_h: u64, out_info_ptr: u32) -> i32;
    pub fn host_part_make_reference(part_h: u64) -> i32;
    pub fn host_part_get_module(part_h: u64, name_ptr: u32, name_len: u32) -> u64;
    pub fn host_module_get_field_f64(
        mod_h: u64,
        field_ptr: u32,
        field_len: u32,
        out_val_ptr: u32,
    ) -> i32;
    pub fn host_module_set_field_f64(
        mod_h: u64,
        field_ptr: u32,
        field_len: u32,
        val: f64,
    ) -> i32;
    pub fn host_module_get_field_str(
        mod_h: u64,
        field_ptr: u32,
        field_len: u32,
        out_ptr: u32,
        out_cap: u32,
    ) -> i32;
    pub fn host_module_do_event(mod_h: u64, event_ptr: u32, event_len: u32) -> i32;
    pub fn host_module_do_action(
        mod_h: u64,
        action_ptr: u32,
        action_len: u32,
        activate: u32,
    ) -> i32;
    pub fn host_resource_query(
        scope: u32,
        scope_h: u64,
        res_name_ptr: u32,
        res_name_len: u32,
        out_amount_ptr: u32,
        out_max_ptr: u32,
    ) -> i32;
    pub fn host_vessel_get_bounds(out_bounds_ptr: u32) -> i32;

    // §5.4 Bodies, Terrain, Orbits, Conic Patches, Timewarp & Maneuver Nodes (16)
    pub fn host_body_current() -> u64;
    pub fn host_body_find(name_ptr: u32, name_len: u32) -> u64;
    pub fn host_body_get_info(body_h: u64, out_info_ptr: u32) -> i32;
    pub fn host_body_terrain_altitude(
        body_h: u64,
        lat_rad: f64,
        lon_rad: f64,
        out_alt_ptr: u32,
    ) -> i32;
    pub fn host_orbit_predict_pos_vel(
        target_h: u64,
        ut: f64,
        out_pos_ptr: u32,
        out_vel_ptr: u32,
    ) -> i32;
    pub fn host_orbit_get_patch_count(target_h: u64) -> i32;
    pub fn host_orbit_get_patch_info(
        target_h: u64,
        patch_idx: u32,
        out_patch_ptr: u32,
    ) -> i32;
    pub fn host_node_create(ut: f64, radial: f64, normal: f64, prograde: f64) -> u64;
    pub fn host_node_update(
        node_h: u64,
        ut: f64,
        radial: f64,
        normal: f64,
        prograde: f64,
    ) -> i32;
    pub fn host_node_remove(node_h: u64) -> i32;
    pub fn host_node_get_next() -> u64;
    pub fn host_node_get_burn_vector(node_h: u64, out_vec_ptr: u32, out_ut_ptr: u32) -> i32;
    pub fn host_warp_set_rate(rate_index: u32, physics_warp: u32) -> i32;
    pub fn host_warp_to(target_ut: f64) -> i32;
    pub fn host_warp_cancel() -> i32;
    pub fn host_warp_get_status(out_rate_ptr: u32, out_is_physics_ptr: u32) -> i32;

    // §5.5 Targets, Nearby Vessels & Docking Ports (5)
    pub fn host_target_current() -> u64;
    pub fn host_target_set(handle: u64) -> i32;
    pub fn host_target_clear() -> i32;
    pub fn host_vessel_list(max_range_m: f64, out_handles_ptr: u32, cap_count: u32) -> i32;
    pub fn host_docking_port_get_facing(
        part_h: u64,
        out_pos_eci_ptr: u32,
        out_dir_eci_ptr: u32,
        out_state_ptr: u32,
    ) -> i32;

    // §5.6 3D Vector Drawing (3)
    pub fn host_vecdraw_create(
        frame: u32,
        start_ptr: u32,
        vec_ptr: u32,
        rgba: u32,
        width: f32,
        label_ptr: u32,
        label_len: u32,
    ) -> u64;
    pub fn host_vecdraw_update(
        vd_h: u64,
        frame: u32,
        start_ptr: u32,
        vec_ptr: u32,
        rgba: u32,
        visible: u32,
    ) -> i32;
    pub fn host_vecdraw_destroy(vd_h: u64) -> i32;

    // §5.7 Virtual Flash & Archive Storage (4)
    pub fn host_fs_read(
        vol: u32,
        path_ptr: u32,
        path_len: u32,
        out_ptr: u32,
        out_cap: u32,
    ) -> i32;
    pub fn host_fs_write(
        vol: u32,
        path_ptr: u32,
        path_len: u32,
        data_ptr: u32,
        data_len: u32,
    ) -> i32;
    pub fn host_fs_delete(vol: u32, path_ptr: u32, path_len: u32) -> i32;
    pub fn host_fs_list(vol: u32, out_json_ptr: u32, out_cap: u32) -> i32;

    // §5.8 Inter-CPU Messaging (IPC) & AddOn Bridge (3)
    pub fn host_ipc_send(
        target_tag_ptr: u32,
        target_tag_len: u32,
        channel: u32,
        data_ptr: u32,
        data_len: u32,
    ) -> i32;
    pub fn host_ipc_recv(
        out_sender_ptr: u32,
        out_sender_cap: u32,
        out_sender_len_ptr: u32,
        out_channel_ptr: u32,
        out_data_ptr: u32,
        out_data_cap: u32,
    ) -> i32;
    pub fn host_addon_call(
        addon_id: u32,
        op_id: u32,
        in_ptr: u32,
        in_len: u32,
        out_ptr: u32,
        out_cap: u32,
    ) -> i32;

    // §5.9 Retained-Mode Custom GUI & Live Telemetry Plots (9)
    pub fn host_gui_window_create(
        title_ptr: u32,
        title_len: u32,
        width: f32,
        height: f32,
    ) -> u64;
    pub fn host_gui_widget_add(
        parent_h: u64,
        widget_type: u32,
        label_ptr: u32,
        label_len: u32,
        min_val: f64,
        max_val: f64,
        init_val: f64,
    ) -> u64;
    pub fn host_gui_widget_set_text(widget_h: u64, ptr: u32, len: u32) -> i32;
    pub fn host_gui_widget_get_text(widget_h: u64, out_ptr: u32, out_cap: u32) -> i32;
    pub fn host_gui_widget_set_f64(widget_h: u64, val: f64) -> i32;
    pub fn host_gui_poll_events(window_h: u64, out_events_ptr: u32, cap_count: u32) -> i32;
    pub fn host_plot_create(
        parent_h: u64,
        title_ptr: u32,
        title_len: u32,
        capacity: u32,
        y_min: f64,
        y_max: f64,
        auto_scale: u32,
    ) -> u64;
    pub fn host_plot_push_sample(plot_h: u64, series_idx: u32, x: f64, y: f64) -> i32;
    pub fn host_plot_clear(plot_h: u64) -> i32;
}
