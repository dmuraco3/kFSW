//! Ergonomic M5 World API facades (`ctx.parts()`, `ctx.resources()`, `ctx.bodies()`,
//! `ctx.orbit()`, `ctx.nodes()`, `ctx.warp()`, `ctx.targets()`, `ctx.vessels()`, `ctx.vecdraw()`)
//! and in-memory [`MockWorld`] state for native `cargo test` simulations.

use alloc::boxed::Box;
use alloc::collections::{BTreeMap, BTreeSet};
use alloc::string::String;
use alloc::vec::Vec;
use core::fmt;

use krust_sys::{
    AbiError, BodyInfo, OrbitPatchInfo, PartInfo, VesselBounds, RESOURCE_SCOPE_PART,
    RESOURCE_SCOPE_STAGE, RESOURCE_SCOPE_VESSEL, VECDRAW_FRAME_BODY_INERTIAL_BODY,
    VECDRAW_FRAME_BODY_INERTIAL_VESSEL, VECDRAW_FRAME_TOPOCENTRIC_ENU,
};

use crate::context::{ContextBackend, FlightContext};
use crate::handles::{Body, ManeuverNode, Part, PartModule, Target, VecDraw, Vessel};
use crate::math::Vec3d;

#[cfg(not(target_arch = "wasm32"))]
use crate::handles::HandleKind;

#[cfg(target_arch = "wasm32")]
use alloc::vec;

#[cfg(target_arch = "wasm32")]
const HANDLE_LIST_INIT_CAP: usize = 64;
#[cfg(target_arch = "wasm32")]
const HANDLE_LIST_MAX_CAP: usize = 4096;
#[cfg(target_arch = "wasm32")]
const STRING_INIT_CAP: usize = 128;
#[cfg(target_arch = "wasm32")]
const STRING_MAX_CAP: usize = 16384;

#[cfg(target_arch = "wasm32")]
#[inline]
fn abi_check(rc: i32) -> Result<(), AbiError> {
    if rc >= 0 {
        Ok(())
    } else {
        Err(AbiError::from_i32(rc))
    }
}

#[cfg(target_arch = "wasm32")]
#[inline]
fn abi_count(rc: i32) -> Result<usize, AbiError> {
    if rc >= 0 {
        Ok(rc as usize)
    } else {
        Err(AbiError::from_i32(rc))
    }
}

#[cfg(target_arch = "wasm32")]
fn wasm_query_handle_list<T>(
    mut call: impl FnMut(u32, u32) -> i32,
    mut build: impl FnMut(u64) -> T,
) -> Result<Vec<T>, AbiError> {
    let mut cap = HANDLE_LIST_INIT_CAP;
    loop {
        let mut buf = vec![0u64; cap];
        let rc = call(buf.as_mut_ptr() as u32, cap as u32);
        if rc >= 0 {
            let count = (rc as usize).min(cap);
            let mut out = Vec::with_capacity(count);
            for &h in &buf[..count] {
                if h != 0 {
                    out.push(build(h));
                }
            }
            return Ok(out);
        }
        if rc == krust_sys::ERR_BUFFER_TOO_SMALL {
            if cap >= HANDLE_LIST_MAX_CAP {
                return Err(AbiError::BufferTooSmall);
            }
            cap = (cap * 2).min(HANDLE_LIST_MAX_CAP);
        } else {
            return Err(AbiError::from_i32(rc));
        }
    }
}

#[cfg(target_arch = "wasm32")]
fn wasm_query_string(mut call: impl FnMut(u32, u32) -> i32) -> Result<String, AbiError> {
    let mut cap = STRING_INIT_CAP;
    loop {
        let mut buf = vec![0u8; cap];
        let rc = call(buf.as_mut_ptr() as u32, cap as u32);
        if rc >= 0 {
            let len = (rc as usize).min(cap);
            buf.truncate(len);
            return String::from_utf8(buf).map_err(|_| AbiError::Internal);
        }
        if rc == krust_sys::ERR_BUFFER_TOO_SMALL {
            if cap >= STRING_MAX_CAP {
                return Err(AbiError::BufferTooSmall);
            }
            cap = (cap * 2).min(STRING_MAX_CAP);
        } else {
            return Err(AbiError::from_i32(rc));
        }
    }
}

// ---------------------------------------------------------------------------
// Public World Value Types
// ---------------------------------------------------------------------------

/// Query scope for [`ResourcesApi::query`].
#[repr(u32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum ResourceScope {
    #[default]
    Vessel = RESOURCE_SCOPE_VESSEL,
    Stage = RESOURCE_SCOPE_STAGE,
    Part = RESOURCE_SCOPE_PART,
}

/// Current and maximum capacity for a queried vessel/stage/part resource.
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct ResourceTotals {
    pub amount: f64,
    pub max: f64,
}

/// Predicted orbital position and velocity in `BodyInertial` (ECI) coordinates.
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct OrbitState {
    pub pos_eci: Vec3d,
    pub vel_eci: Vec3d,
}

/// Predicted maneuver burn vector in `BodyInertial` (ECI) coordinates and burn Universal Time.
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct BurnVector {
    pub dv_eci: Vec3d,
    pub ut: f64,
}

/// Current host timewarp status returned by [`WarpApi::status`].
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct WarpStatus {
    pub rate: f64,
    pub is_physics: bool,
}

/// Docking port position, outward facing unit direction (ECI), and KSP docking state.
#[derive(Copy, Clone, Debug, Default, PartialEq)]
pub struct DockingPortFacing {
    pub pos_eci: Vec3d,
    pub dir_eci: Vec3d,
    pub state: u32,
}

/// Reference frame for [`VecDrawApi::create`] and [`VecDrawApi::update`].
#[repr(u32)]
#[derive(Copy, Clone, Debug, Default, PartialEq, Eq, Hash)]
pub enum VecDrawFrame {
    #[default]
    BodyInertialVessel = VECDRAW_FRAME_BODY_INERTIAL_VESSEL,
    BodyInertialBody = VECDRAW_FRAME_BODY_INERTIAL_BODY,
    TopocentricEnu = VECDRAW_FRAME_TOPOCENTRIC_ENU,
}

// ---------------------------------------------------------------------------
// Mock World Simulation Data Structures
// ---------------------------------------------------------------------------

/// Mock `PartModule` state for [`MockWorld`].
#[derive(Clone, Debug, Default)]
pub struct MockPartModule {
    pub fields_f64: BTreeMap<String, f64>,
    pub fields_str: BTreeMap<String, String>,
    pub known_events: Option<BTreeSet<String>>,
    pub known_actions: Option<BTreeSet<String>>,
    pub events_triggered: Vec<String>,
    pub actions_triggered: Vec<(String, bool)>,
}

impl MockPartModule {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn with_f64(mut self, field: impl Into<String>, value: f64) -> Self {
        self.fields_f64.insert(field.into(), value);
        self
    }

    pub fn with_str(mut self, field: impl Into<String>, value: impl Into<String>) -> Self {
        self.fields_str.insert(field.into(), value.into());
        self
    }

    pub fn with_event(mut self, event: impl Into<String>) -> Self {
        self.known_events
            .get_or_insert_with(BTreeSet::new)
            .insert(event.into());
        self
    }

    pub fn with_action(mut self, action: impl Into<String>) -> Self {
        self.known_actions
            .get_or_insert_with(BTreeSet::new)
            .insert(action.into());
        self
    }
}

/// Mock vessel `Part` state for [`MockWorld`].
#[derive(Clone, Debug, Default)]
pub struct MockPart {
    pub tag: String,
    pub info: PartInfo,
    pub modules: BTreeMap<String, MockPartModule>,
    pub resources: BTreeMap<String, ResourceTotals>,
    pub docking_facing: Option<DockingPortFacing>,
    pub is_reference: bool,
}

impl MockPart {
    pub fn new(tag: impl Into<String>, info: PartInfo) -> Self {
        Self {
            tag: tag.into(),
            info,
            modules: BTreeMap::new(),
            resources: BTreeMap::new(),
            docking_facing: None,
            is_reference: false,
        }
    }

    pub fn with_module(mut self, name: impl Into<String>, module: MockPartModule) -> Self {
        self.modules.insert(name.into(), module);
        self
    }

    pub fn with_resource(mut self, name: impl Into<String>, amount: f64, max: f64) -> Self {
        self.resources
            .insert(name.into(), ResourceTotals { amount, max });
        self
    }

    pub fn with_docking_facing(mut self, facing: DockingPortFacing) -> Self {
        self.docking_facing = Some(facing);
        self
    }
}

type TerrainFn = Box<dyn Fn(f64, f64) -> f64>;
type OrbitPredictorFn = Box<dyn Fn(f64) -> OrbitState>;

/// Mock celestial body state for [`MockWorld`].
pub struct MockBody {
    pub name: String,
    pub info: BodyInfo,
    pub terrain_altitude: f64,
    terrain_fn: Option<TerrainFn>,
    pub orbit_state: OrbitState,
    orbit_fn: Option<OrbitPredictorFn>,
    pub patches: Vec<OrbitPatchInfo>,
}

impl fmt::Debug for MockBody {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("MockBody")
            .field("name", &self.name)
            .field("info", &self.info)
            .field("terrain_altitude", &self.terrain_altitude)
            .field("orbit_state", &self.orbit_state)
            .field("patches", &self.patches)
            .finish()
    }
}

impl MockBody {
    pub fn new(name: impl Into<String>, info: BodyInfo) -> Self {
        Self {
            name: name.into(),
            info,
            terrain_altitude: 0.0,
            terrain_fn: None,
            orbit_state: OrbitState::default(),
            orbit_fn: None,
            patches: Vec::new(),
        }
    }

    pub fn with_terrain_altitude(mut self, alt_m: f64) -> Self {
        self.terrain_altitude = alt_m;
        self
    }

    pub fn with_terrain_fn(mut self, f: impl Fn(f64, f64) -> f64 + 'static) -> Self {
        self.terrain_fn = Some(Box::new(f));
        self
    }

    pub fn with_orbit(mut self, pos_eci: Vec3d, vel_eci: Vec3d) -> Self {
        self.orbit_state = OrbitState { pos_eci, vel_eci };
        self
    }

    pub fn with_orbit_predictor(mut self, f: impl Fn(f64) -> OrbitState + 'static) -> Self {
        self.orbit_fn = Some(Box::new(f));
        self
    }

    pub fn with_patches(mut self, patches: Vec<OrbitPatchInfo>) -> Self {
        self.patches = patches;
        self
    }

    #[cfg_attr(target_arch = "wasm32", allow(dead_code))]
    fn sample_terrain(&self, lat_rad: f64, lon_rad: f64) -> f64 {
        match &self.terrain_fn {
            Some(f) => f(lat_rad, lon_rad),
            None => self.terrain_altitude,
        }
    }

    #[cfg_attr(target_arch = "wasm32", allow(dead_code))]
    fn predict_orbit(&self, ut: f64) -> OrbitState {
        match &self.orbit_fn {
            Some(f) => f(ut),
            None => self.orbit_state,
        }
    }
}

/// Mock nearby vessel for [`MockWorld`].
#[derive(Clone, Debug, Default)]
pub struct MockVessel {
    pub name: String,
    pub distance_m: f64,
    pub orbit_state: OrbitState,
    pub patches: Vec<OrbitPatchInfo>,
}

impl MockVessel {
    pub fn new(name: impl Into<String>, distance_m: f64) -> Self {
        Self {
            name: name.into(),
            distance_m,
            orbit_state: OrbitState::default(),
            patches: Vec::new(),
        }
    }

    pub fn with_orbit(mut self, pos_eci: Vec3d, vel_eci: Vec3d) -> Self {
        self.orbit_state = OrbitState { pos_eci, vel_eci };
        self
    }

    pub fn with_patches(mut self, patches: Vec<OrbitPatchInfo>) -> Self {
        self.patches = patches;
        self
    }
}

/// Mock maneuver node record in [`MockWorld`].
#[derive(Clone, Debug, PartialEq)]
pub struct MockManeuverNode {
    pub id: u64,
    pub ut: f64,
    pub radial: f64,
    pub normal: f64,
    pub prograde: f64,
    pub burn_vector: Option<BurnVector>,
    pub removed: bool,
}

/// Recorded timewarp API invocation in [`MockWorld`].
#[derive(Clone, Debug, PartialEq)]
pub enum MockWarpCall {
    SetRate { rate_index: u32, physics_warp: bool },
    WarpTo { target_ut: f64 },
    Cancel,
}

/// Active target stored in [`MockWorld`].
#[derive(Copy, Clone, Debug, PartialEq, Eq)]
pub enum MockTarget {
    Body(usize),
    Vessel(usize),
    DockingPort(usize),
}

/// Mock 3D vector draw entry in [`MockWorld`].
#[derive(Clone, Debug, PartialEq)]
pub struct MockVecDraw {
    pub id: u64,
    pub frame: VecDrawFrame,
    pub start: Vec3d,
    pub vec: Vec3d,
    pub rgba: u32,
    pub width: f32,
    pub label: String,
    pub visible: bool,
    pub destroyed: bool,
}

/// In-memory simulation state backing [`crate::MockFlightContext`] for all M5 World APIs.
pub struct MockWorld {
    pub parts: Vec<MockPart>,
    pub reference_part_index: Option<usize>,
    pub vessel_resources: BTreeMap<String, ResourceTotals>,
    pub stage_resources: BTreeMap<String, ResourceTotals>,
    pub vessel_bounds: VesselBounds,

    pub bodies: Vec<MockBody>,
    pub current_body_index: Option<usize>,

    pub vessel_orbit: OrbitState,
    vessel_orbit_fn: Option<OrbitPredictorFn>,
    pub vessel_patches: Vec<OrbitPatchInfo>,
    pub flight_planning_unlocked: bool,

    pub nodes: Vec<MockManeuverNode>,
    pub warp_status: WarpStatus,
    pub warp_calls: Vec<MockWarpCall>,

    pub target: Option<MockTarget>,
    pub nearby_vessels: Vec<MockVessel>,
    pub vecdraws: Vec<MockVecDraw>,

    #[cfg_attr(target_arch = "wasm32", allow(dead_code))]
    module_refs: Vec<(usize, String)>,
    #[cfg(not(target_arch = "wasm32"))]
    tracker: Option<crate::handles::MockHandleTracker>,
}

impl Default for MockWorld {
    fn default() -> Self {
        Self {
            parts: Vec::new(),
            reference_part_index: None,
            vessel_resources: BTreeMap::new(),
            stage_resources: BTreeMap::new(),
            vessel_bounds: VesselBounds::default(),
            bodies: Vec::new(),
            current_body_index: None,
            vessel_orbit: OrbitState::default(),
            vessel_orbit_fn: None,
            vessel_patches: Vec::new(),
            flight_planning_unlocked: true,
            nodes: Vec::new(),
            warp_status: WarpStatus {
                rate: 1.0,
                is_physics: false,
            },
            warp_calls: Vec::new(),
            target: None,
            nearby_vessels: Vec::new(),
            vecdraws: Vec::new(),
            module_refs: Vec::new(),
            #[cfg(not(target_arch = "wasm32"))]
            tracker: None,
        }
    }
}

impl fmt::Debug for MockWorld {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("MockWorld")
            .field("parts", &self.parts.len())
            .field("bodies", &self.bodies.len())
            .field("nodes", &self.nodes.len())
            .field("warp_status", &self.warp_status)
            .field("target", &self.target)
            .field("nearby_vessels", &self.nearby_vessels.len())
            .field("vecdraws", &self.vecdraws.len())
            .finish()
    }
}

impl MockWorld {
    pub fn add_part(&mut self, part: MockPart) -> usize {
        let idx = self.parts.len();
        if part.is_reference {
            self.reference_part_index = Some(idx);
        }
        self.parts.push(part);
        idx
    }

    pub fn set_vessel_resource(&mut self, name: impl Into<String>, amount: f64, max: f64) {
        self.vessel_resources
            .insert(name.into(), ResourceTotals { amount, max });
    }

    pub fn set_stage_resource(&mut self, name: impl Into<String>, amount: f64, max: f64) {
        self.stage_resources
            .insert(name.into(), ResourceTotals { amount, max });
    }

    pub fn set_vessel_bounds(&mut self, min_frd: Vec3d, max_frd: Vec3d) {
        self.vessel_bounds = VesselBounds {
            min_frd: min_frd.to_raw(),
            max_frd: max_frd.to_raw(),
        };
    }

    pub fn add_body(&mut self, body: MockBody) -> usize {
        let idx = self.bodies.len();
        if self.current_body_index.is_none() {
            self.current_body_index = Some(idx);
        }
        self.bodies.push(body);
        idx
    }

    pub fn set_current_body(&mut self, name: &str) -> bool {
        if let Some(idx) = self.bodies.iter().position(|b| b.name == name) {
            self.current_body_index = Some(idx);
            true
        } else {
            false
        }
    }

    pub fn set_vessel_orbit(&mut self, pos_eci: Vec3d, vel_eci: Vec3d) {
        self.vessel_orbit = OrbitState { pos_eci, vel_eci };
    }

    pub fn set_vessel_orbit_predictor(&mut self, f: impl Fn(f64) -> OrbitState + 'static) {
        self.vessel_orbit_fn = Some(Box::new(f));
    }

    pub fn set_vessel_patches(&mut self, patches: Vec<OrbitPatchInfo>) {
        self.vessel_patches = patches;
    }

    pub fn set_flight_planning_unlocked(&mut self, unlocked: bool) {
        self.flight_planning_unlocked = unlocked;
    }

    pub fn add_nearby_vessel(&mut self, vessel: MockVessel) -> usize {
        let idx = self.nearby_vessels.len();
        self.nearby_vessels.push(vessel);
        idx
    }

    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) fn ensure_tracker(&mut self, tracker: &crate::handles::MockHandleTracker) {
        if self.tracker.is_none() {
            self.tracker = Some(tracker.clone());
        }
    }

    #[cfg(not(target_arch = "wasm32"))]
    pub(crate) fn set_node_burn_vector_with_tracker(
        &mut self,
        raw: u64,
        tracker: &crate::handles::MockHandleTracker,
        dv_eci: Vec3d,
        ut: f64,
    ) {
        if let Ok(idx) = tracker.lookup(raw, HandleKind::ManeuverNode) {
            if let Some(entry) = self.nodes.get_mut(idx as usize).filter(|n| !n.removed) {
                entry.burn_vector = Some(BurnVector { dv_eci, ut });
            }
        }
    }

    #[cfg(not(target_arch = "wasm32"))]
    pub fn set_node_burn_vector(&mut self, node: &ManeuverNode, dv_eci: Vec3d, ut: f64) {
        if let Some(tracker) = self.tracker.clone() {
            self.set_node_burn_vector_with_tracker(node.raw(), &tracker, dv_eci, ut);
            return;
        }
        if let Some(n) = self
            .nodes
            .iter_mut()
            .find(|n| !n.removed && n.id == node.raw())
        {
            n.burn_vector = Some(BurnVector { dv_eci, ut });
        }
    }

    #[cfg(target_arch = "wasm32")]
    pub fn set_node_burn_vector(&mut self, _node: &ManeuverNode, _dv_eci: Vec3d, _ut: f64) {}

    pub fn active_nodes(&self) -> impl Iterator<Item = &MockManeuverNode> {
        self.nodes.iter().filter(|n| !n.removed)
    }

    #[cfg_attr(target_arch = "wasm32", allow(dead_code))]
    fn predict_vessel_orbit(&self, ut: f64) -> OrbitState {
        match &self.vessel_orbit_fn {
            Some(f) => f(ut),
            None => self.vessel_orbit,
        }
    }

    #[cfg_attr(target_arch = "wasm32", allow(dead_code))]
    fn get_or_register_module_ref(&mut self, part_idx: usize, module_name: &str) -> u64 {
        if let Some(pos) = self
            .module_refs
            .iter()
            .position(|(p, m)| *p == part_idx && m == module_name)
        {
            return pos as u64;
        }
        let idx = self.module_refs.len();
        self.module_refs
            .push((part_idx, String::from(module_name)));
        idx as u64
    }
}

#[cfg(not(target_arch = "wasm32"))]
impl FlightContext {
    /// Sets a custom burn vector override for a mock maneuver node (native tests only).
    pub fn mock_set_node_burn_vector(&mut self, node: &ManeuverNode, dv_eci: Vec3d, ut: f64) {
        #[allow(irrefutable_let_patterns)]
        if let ContextBackend::Mock(state) = &mut self.backend {
            state.world.ensure_tracker(&state.tracker);
            state
                .world
                .set_node_burn_vector_with_tracker(node.raw(), &state.tracker, dv_eci, ut);
        }
    }
}

// ---------------------------------------------------------------------------
// FlightContext Accessors
// ---------------------------------------------------------------------------

impl FlightContext {
    #[inline]
    pub fn parts(&mut self) -> PartsApi<'_> {
        PartsApi { ctx: self }
    }

    #[inline]
    pub fn resources(&mut self) -> ResourcesApi<'_> {
        ResourcesApi { ctx: self }
    }

    #[inline]
    pub fn bodies(&mut self) -> BodiesApi<'_> {
        BodiesApi { ctx: self }
    }

    #[inline]
    pub fn orbit(&mut self) -> OrbitApi<'_> {
        OrbitApi { ctx: self }
    }

    #[inline]
    pub fn nodes(&mut self) -> NodesApi<'_> {
        NodesApi { ctx: self }
    }

    #[inline]
    pub fn warp(&mut self) -> WarpApi<'_> {
        WarpApi { ctx: self }
    }

    #[inline]
    pub fn targets(&mut self) -> TargetsApi<'_> {
        TargetsApi { ctx: self }
    }

    #[inline]
    pub fn vessels(&mut self) -> VesselsApi<'_> {
        VesselsApi { ctx: self }
    }

    #[inline]
    pub fn vecdraw(&mut self) -> VecDrawApi<'_> {
        VecDrawApi { ctx: self }
    }
}

// ---------------------------------------------------------------------------
// Parts & PartModule Reflection API
// ---------------------------------------------------------------------------

pub struct PartsApi<'a> {
    ctx: &'a mut FlightContext,
}

impl PartsApi<'_> {
    /// Returns owned RAII handles for every part on the active vessel.
    pub fn list(&self) -> Result<Vec<Part>, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => wasm_query_handle_list(
                |ptr, cap| unsafe { krust_sys::host_part_list(ptr, cap) },
                Part::from_raw_wasm,
            ),
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let mut out = Vec::with_capacity(state.world.parts.len());
                for idx in 0..state.world.parts.len() {
                    let h = state.tracker.mint(HandleKind::Part, idx as u64);
                    out.push(Part::from_raw_mock(h, state.tracker.clone()));
                }
                Ok(out)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Finds vessel parts whose kOS/kFSW tag matches `tag`.
    pub fn find_by_tag(&self, tag: &str) -> Result<Vec<Part>, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = tag.as_bytes();
                wasm_query_handle_list(
                    |ptr, cap| unsafe {
                        krust_sys::host_part_find_by_tag(
                            bytes.as_ptr() as u32,
                            bytes.len() as u32,
                            ptr,
                            cap,
                        )
                    },
                    Part::from_raw_wasm,
                )
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if tag.is_empty() {
                    return Err(AbiError::InvalidArg);
                }
                let mut out = Vec::new();
                for (idx, p) in state.world.parts.iter().enumerate() {
                    if p.tag.eq_ignore_ascii_case(tag) {
                        let h = state.tracker.mint(HandleKind::Part, idx as u64);
                        out.push(Part::from_raw_mock(h, state.tracker.clone()));
                    }
                }
                Ok(out)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads structural/thermal/stage metadata for `part`.
    pub fn get_info(&self, part: &Part) -> Result<PartInfo, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut info = PartInfo::default();
                let rc = unsafe {
                    krust_sys::host_part_get_info(
                        part.raw(),
                        (&mut info as *mut PartInfo) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(info)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let idx = state.tracker.lookup(part.raw(), HandleKind::Part)? as usize;
                state
                    .world
                    .parts
                    .get(idx)
                    .map(|p| p.info)
                    .ok_or(AbiError::InvalidHandle)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Sets `part` as the vessel's reference transform ("Control From Here").
    pub fn make_reference(&mut self, part: &Part) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_part_make_reference(part.raw()) };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let idx = state.tracker.lookup(part.raw(), HandleKind::Part)? as usize;
                if idx >= state.world.parts.len() {
                    return Err(AbiError::InvalidHandle);
                }
                for (i, p) in state.world.parts.iter_mut().enumerate() {
                    p.is_reference = i == idx;
                }
                state.world.reference_part_index = Some(idx);
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Looks up a named `PartModule` on `part`, returning `Err(AbiError::NotFound)` if absent.
    pub fn get_module(&mut self, part: &Part, module_name: &str) -> Result<PartModule, AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = module_name.as_bytes();
                let h = unsafe {
                    krust_sys::host_part_get_module(
                        part.raw(),
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                    )
                };
                if h == 0 {
                    Err(AbiError::NotFound)
                } else {
                    Ok(PartModule::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if module_name.is_empty() {
                    return Err(AbiError::NotFound);
                }
                let part_idx = state.tracker.lookup(part.raw(), HandleKind::Part)? as usize;
                let part_entry = state
                    .world
                    .parts
                    .get(part_idx)
                    .ok_or(AbiError::InvalidHandle)?;
                let canonical_name = part_entry
                    .modules
                    .get_key_value(module_name)
                    .map(|(k, _)| k.clone())
                    .or_else(|| {
                        part_entry
                            .modules
                            .keys()
                            .find(|k| k.eq_ignore_ascii_case(module_name))
                            .cloned()
                    })
                    .ok_or(AbiError::NotFound)?;
                let ref_id = state
                    .world
                    .get_or_register_module_ref(part_idx, &canonical_name);
                let h = state.tracker.mint(HandleKind::PartModule, ref_id);
                Ok(PartModule::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads a numeric (`f64`) KSPField on `module`.
    pub fn get_field_f64(&self, module: &PartModule, field: &str) -> Result<f64, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = field.as_bytes();
                let mut val = 0.0_f64;
                let rc = unsafe {
                    krust_sys::host_module_get_field_f64(
                        module.raw(),
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                        (&mut val as *mut f64) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(val)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let ref_id = state
                    .tracker
                    .lookup(module.raw(), HandleKind::PartModule)? as usize;
                let (part_idx, mod_name) = state
                    .world
                    .module_refs
                    .get(ref_id)
                    .ok_or(AbiError::InvalidHandle)?;
                let mod_entry = state
                    .world
                    .parts
                    .get(*part_idx)
                    .and_then(|p| p.modules.get(mod_name))
                    .ok_or(AbiError::InvalidHandle)?;
                mod_entry
                    .fields_f64
                    .get(field)
                    .copied()
                    .ok_or(AbiError::NotFound)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Writes a numeric (`f64`) KSPField on `module`.
    pub fn set_field_f64(
        &mut self,
        module: &PartModule,
        field: &str,
        value: f64,
    ) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = field.as_bytes();
                let rc = unsafe {
                    krust_sys::host_module_set_field_f64(
                        module.raw(),
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                        value,
                    )
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if field.is_empty() || !value.is_finite() {
                    return Err(AbiError::InvalidArg);
                }
                let ref_id = state
                    .tracker
                    .lookup(module.raw(), HandleKind::PartModule)? as usize;
                let (part_idx, mod_name) = state
                    .world
                    .module_refs
                    .get(ref_id)
                    .ok_or(AbiError::InvalidHandle)?;
                let mod_entry = state
                    .world
                    .parts
                    .get_mut(*part_idx)
                    .and_then(|p| p.modules.get_mut(mod_name))
                    .ok_or(AbiError::InvalidHandle)?;
                let slot = mod_entry
                    .fields_f64
                    .get_mut(field)
                    .ok_or(AbiError::NotFound)?;
                *slot = value;
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads a string KSPField on `module`, growing the temporary buffer if needed.
    pub fn get_field_str(&self, module: &PartModule, field: &str) -> Result<String, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let fbytes = field.as_bytes();
                wasm_query_string(|out_ptr, out_cap| unsafe {
                    krust_sys::host_module_get_field_str(
                        module.raw(),
                        fbytes.as_ptr() as u32,
                        fbytes.len() as u32,
                        out_ptr,
                        out_cap,
                    )
                })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let ref_id = state
                    .tracker
                    .lookup(module.raw(), HandleKind::PartModule)? as usize;
                let (part_idx, mod_name) = state
                    .world
                    .module_refs
                    .get(ref_id)
                    .ok_or(AbiError::InvalidHandle)?;
                let mod_entry = state
                    .world
                    .parts
                    .get(*part_idx)
                    .and_then(|p| p.modules.get(mod_name))
                    .ok_or(AbiError::InvalidHandle)?;
                mod_entry
                    .fields_str
                    .get(field)
                    .cloned()
                    .ok_or(AbiError::NotFound)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Invokes a KSPEvent by name (e.g., `"Extend Solar Panel"`) on `module`.
    pub fn do_event(&mut self, module: &PartModule, event: &str) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = event.as_bytes();
                let rc = unsafe {
                    krust_sys::host_module_do_event(
                        module.raw(),
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                    )
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let ref_id = state
                    .tracker
                    .lookup(module.raw(), HandleKind::PartModule)? as usize;
                let (part_idx, mod_name) = state
                    .world
                    .module_refs
                    .get(ref_id)
                    .ok_or(AbiError::InvalidHandle)?;
                let mod_entry = state
                    .world
                    .parts
                    .get_mut(*part_idx)
                    .and_then(|p| p.modules.get_mut(mod_name))
                    .ok_or(AbiError::InvalidHandle)?;
                if let Some(known) = &mod_entry.known_events {
                    if !known.contains(event) {
                        return Err(AbiError::NotFound);
                    }
                }
                mod_entry.events_triggered.push(String::from(event));
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Invokes a KSPAction by name on `module`.
    pub fn do_action(
        &mut self,
        module: &PartModule,
        action: &str,
        activate: bool,
    ) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = action.as_bytes();
                let rc = unsafe {
                    krust_sys::host_module_do_action(
                        module.raw(),
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                        u32::from(activate),
                    )
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let ref_id = state
                    .tracker
                    .lookup(module.raw(), HandleKind::PartModule)? as usize;
                let (part_idx, mod_name) = state
                    .world
                    .module_refs
                    .get(ref_id)
                    .ok_or(AbiError::InvalidHandle)?;
                let mod_entry = state
                    .world
                    .parts
                    .get_mut(*part_idx)
                    .and_then(|p| p.modules.get_mut(mod_name))
                    .ok_or(AbiError::InvalidHandle)?;
                if let Some(known) = &mod_entry.known_actions {
                    if !known.contains(action) {
                        return Err(AbiError::NotFound);
                    }
                }
                mod_entry
                    .actions_triggered
                    .push((String::from(action), activate));
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Queries the axis-aligned vessel bounding box in `VesselBody` FRD coordinates.
    pub fn vessel_bounds(&self) -> Result<VesselBounds, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut bounds = VesselBounds::default();
                let rc = unsafe {
                    krust_sys::host_vessel_get_bounds((&mut bounds as *mut VesselBounds) as u32)
                };
                abi_check(rc)?;
                Ok(bounds)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => Ok(state.world.vessel_bounds),
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// Resources API
// ---------------------------------------------------------------------------

pub struct ResourcesApi<'a> {
    ctx: &'a mut FlightContext,
}

impl ResourcesApi<'_> {
    /// Queries resource amount and max capacity for the specified scope.
    pub fn query(
        &self,
        scope: ResourceScope,
        part: Option<&Part>,
        name: &str,
    ) -> Result<ResourceTotals, AbiError> {
        let scope_h = match scope {
            ResourceScope::Part => part.ok_or(AbiError::InvalidArg)?.raw(),
            ResourceScope::Vessel | ResourceScope::Stage => 0,
        };
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = name.as_bytes();
                let mut amount = 0.0_f64;
                let mut max = 0.0_f64;
                let rc = unsafe {
                    krust_sys::host_resource_query(
                        scope as u32,
                        scope_h,
                        bytes.as_ptr() as u32,
                        bytes.len() as u32,
                        (&mut amount as *mut f64) as u32,
                        (&mut max as *mut f64) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(ResourceTotals { amount, max })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => match scope {
                ResourceScope::Vessel => state
                    .world
                    .vessel_resources
                    .get(name)
                    .copied()
                    .ok_or(AbiError::NotFound),
                ResourceScope::Stage => state
                    .world
                    .stage_resources
                    .get(name)
                    .copied()
                    .ok_or(AbiError::NotFound),
                ResourceScope::Part => {
                    let idx = state.tracker.lookup(scope_h, HandleKind::Part)? as usize;
                    let part_entry = state
                        .world
                        .parts
                        .get(idx)
                        .ok_or(AbiError::InvalidHandle)?;
                    part_entry
                        .resources
                        .get(name)
                        .copied()
                        .ok_or(AbiError::NotFound)
                }
            },
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    #[inline]
    pub fn vessel(&self, name: &str) -> Result<ResourceTotals, AbiError> {
        self.query(ResourceScope::Vessel, None, name)
    }

    #[inline]
    pub fn stage(&self, name: &str) -> Result<ResourceTotals, AbiError> {
        self.query(ResourceScope::Stage, None, name)
    }

    #[inline]
    pub fn part(&self, part: &Part, name: &str) -> Result<ResourceTotals, AbiError> {
        self.query(ResourceScope::Part, Some(part), name)
    }
}

// ---------------------------------------------------------------------------
// Bodies & Terrain API
// ---------------------------------------------------------------------------

pub struct BodiesApi<'a> {
    ctx: &'a mut FlightContext,
}

impl BodiesApi<'_> {
    /// Returns an owned handle to the vessel's current main celestial body.
    pub fn current(&self) -> Result<Body, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let h = unsafe { krust_sys::host_body_current() };
                if h == 0 {
                    Err(AbiError::NotFound)
                } else {
                    Ok(Body::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let idx = state.world.current_body_index.ok_or(AbiError::NotFound)?;
                if idx >= state.world.bodies.len() {
                    return Err(AbiError::NotFound);
                }
                let h = state.tracker.mint(HandleKind::Body, idx as u64);
                Ok(Body::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Finds a celestial body by name (e.g., `"Kerbin"`, `"Mun"`).
    pub fn find(&self, name: &str) -> Result<Body, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let bytes = name.as_bytes();
                let h = unsafe {
                    krust_sys::host_body_find(bytes.as_ptr() as u32, bytes.len() as u32)
                };
                if h == 0 {
                    Err(AbiError::NotFound)
                } else {
                    Ok(Body::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if name.is_empty() {
                    return Err(AbiError::NotFound);
                }
                let idx = state
                    .world
                    .bodies
                    .iter()
                    .position(|b| b.name == name)
                    .or_else(|| {
                        state
                            .world
                            .bodies
                            .iter()
                            .position(|b| b.name.eq_ignore_ascii_case(name))
                    })
                    .ok_or(AbiError::NotFound)?;
                let h = state.tracker.mint(HandleKind::Body, idx as u64);
                Ok(Body::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads physical and atmospheric metadata for `body`.
    pub fn get_info(&self, body: &Body) -> Result<BodyInfo, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut info = BodyInfo::default();
                let rc = unsafe {
                    krust_sys::host_body_get_info(
                        body.raw(),
                        (&mut info as *mut BodyInfo) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(info)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let idx = state.tracker.lookup(body.raw(), HandleKind::Body)? as usize;
                state
                    .world
                    .bodies
                    .get(idx)
                    .map(|b| b.info)
                    .ok_or(AbiError::InvalidHandle)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Samples terrain altitude (meters ASL) at geodetic `(lat_rad, lon_rad)` on `body`.
    pub fn terrain_altitude(
        &self,
        body: &Body,
        lat_rad: f64,
        lon_rad: f64,
    ) -> Result<f64, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut alt = 0.0_f64;
                let rc = unsafe {
                    krust_sys::host_body_terrain_altitude(
                        body.raw(),
                        lat_rad,
                        lon_rad,
                        (&mut alt as *mut f64) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(alt)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !lat_rad.is_finite() || !lon_rad.is_finite() {
                    return Err(AbiError::InvalidArg);
                }
                let idx = state.tracker.lookup(body.raw(), HandleKind::Body)? as usize;
                state
                    .world
                    .bodies
                    .get(idx)
                    .map(|b| b.sample_terrain(lat_rad, lon_rad))
                    .ok_or(AbiError::InvalidHandle)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// Orbit & Conic Patches API
// ---------------------------------------------------------------------------

pub struct OrbitApi<'a> {
    ctx: &'a mut FlightContext,
}

impl OrbitApi<'_> {
    /// Predicts ECI position and velocity at `ut` (`target_handle == 0` queries the active vessel).
    pub fn predict_pos_vel(&self, target_handle: u64, ut: f64) -> Result<OrbitState, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut raw_pos = krust_sys::Vec3d::default();
                let mut raw_vel = krust_sys::Vec3d::default();
                let rc = unsafe {
                    krust_sys::host_orbit_predict_pos_vel(
                        target_handle,
                        ut,
                        (&mut raw_pos as *mut krust_sys::Vec3d) as u32,
                        (&mut raw_vel as *mut krust_sys::Vec3d) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(OrbitState {
                    pos_eci: Vec3d::from_raw(raw_pos),
                    vel_eci: Vec3d::from_raw(raw_vel),
                })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !ut.is_finite() {
                    return Err(AbiError::InvalidArg);
                }
                if target_handle == 0 {
                    return Ok(state.world.predict_vessel_orbit(ut));
                }
                let (kind, idx) = state.tracker.lookup_any(target_handle)?;
                match kind {
                    HandleKind::Body => state
                        .world
                        .bodies
                        .get(idx as usize)
                        .map(|b| b.predict_orbit(ut))
                        .ok_or(AbiError::InvalidHandle),
                    HandleKind::Vessel => state
                        .world
                        .nearby_vessels
                        .get(idx as usize)
                        .map(|v| v.orbit_state)
                        .ok_or(AbiError::InvalidHandle),
                    _ => Err(AbiError::InvalidHandle),
                }
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    #[inline]
    pub fn predict_vessel(&self, ut: f64) -> Result<OrbitState, AbiError> {
        self.predict_pos_vel(0, ut)
    }

    #[inline]
    pub fn predict_body(&self, body: &Body, ut: f64) -> Result<OrbitState, AbiError> {
        self.predict_pos_vel(body.raw(), ut)
    }

    /// Returns the number of conic patches for `target_handle` (`0` = active vessel).
    pub fn patch_count(&self, target_handle: u64) -> Result<usize, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_orbit_get_patch_count(target_handle) };
                abi_count(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if target_handle == 0 {
                    if !state.world.flight_planning_unlocked {
                        return Err(AbiError::Unsupported);
                    }
                    return Ok(state.world.vessel_patches.len());
                }
                let (kind, idx) = state.tracker.lookup_any(target_handle)?;
                match kind {
                    HandleKind::Body => state
                        .world
                        .bodies
                        .get(idx as usize)
                        .map(|b| b.patches.len())
                        .ok_or(AbiError::InvalidHandle),
                    HandleKind::Vessel => {
                        if !state.world.flight_planning_unlocked {
                            return Err(AbiError::Unsupported);
                        }
                        state
                            .world
                            .nearby_vessels
                            .get(idx as usize)
                            .map(|v| v.patches.len())
                            .ok_or(AbiError::InvalidHandle)
                    }
                    _ => Err(AbiError::InvalidHandle),
                }
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads conic patch metadata at `patch_idx` for `target_handle` (`0` = active vessel).
    pub fn patch_info(
        &self,
        target_handle: u64,
        patch_idx: u32,
    ) -> Result<OrbitPatchInfo, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut patch = OrbitPatchInfo::default();
                let rc = unsafe {
                    krust_sys::host_orbit_get_patch_info(
                        target_handle,
                        patch_idx,
                        (&mut patch as *mut OrbitPatchInfo) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(patch)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let patches: &[OrbitPatchInfo] = if target_handle == 0 {
                    if !state.world.flight_planning_unlocked {
                        return Err(AbiError::Unsupported);
                    }
                    &state.world.vessel_patches
                } else {
                    let (kind, idx) = state.tracker.lookup_any(target_handle)?;
                    match kind {
                        HandleKind::Body => state
                            .world
                            .bodies
                            .get(idx as usize)
                            .map(|b| b.patches.as_slice())
                            .ok_or(AbiError::InvalidHandle)?,
                        HandleKind::Vessel => {
                            if !state.world.flight_planning_unlocked {
                                return Err(AbiError::Unsupported);
                            }
                            state
                                .world
                                .nearby_vessels
                                .get(idx as usize)
                                .map(|v| v.patches.as_slice())
                                .ok_or(AbiError::InvalidHandle)?
                        }
                        _ => return Err(AbiError::InvalidHandle),
                    }
                };
                patches
                    .get(patch_idx as usize)
                    .copied()
                    .ok_or(AbiError::InvalidArg)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Collects all conic patches for `target_handle` (`0` = active vessel).
    pub fn patches(&self, target_handle: u64) -> Result<Vec<OrbitPatchInfo>, AbiError> {
        let count = self.patch_count(target_handle)?;
        let mut out = Vec::with_capacity(count);
        for i in 0..count {
            out.push(self.patch_info(target_handle, i as u32)?);
        }
        Ok(out)
    }
}

// ---------------------------------------------------------------------------
// Maneuver Nodes API
// ---------------------------------------------------------------------------

pub struct NodesApi<'a> {
    ctx: &'a mut FlightContext,
}

impl NodesApi<'_> {
    /// Creates a new maneuver node at `ut` with `(radial, normal, prograde)` components (m/s).
    pub fn create(
        &mut self,
        ut: f64,
        radial: f64,
        normal: f64,
        prograde: f64,
    ) -> Result<ManeuverNode, AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let h = unsafe { krust_sys::host_node_create(ut, radial, normal, prograde) };
                if h == 0 {
                    Err(AbiError::NotFound)
                } else {
                    Ok(ManeuverNode::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !state.world.flight_planning_unlocked {
                    return Err(AbiError::Unsupported);
                }
                if !ut.is_finite()
                    || !radial.is_finite()
                    || !normal.is_finite()
                    || !prograde.is_finite()
                {
                    return Err(AbiError::InvalidArg);
                }
                state.world.ensure_tracker(&state.tracker);
                let idx = state.world.nodes.len();
                let h = state.tracker.mint(HandleKind::ManeuverNode, idx as u64);
                state.world.nodes.push(MockManeuverNode {
                    id: h,
                    ut,
                    radial,
                    normal,
                    prograde,
                    burn_vector: None,
                    removed: false,
                });
                Ok(ManeuverNode::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Updates an existing maneuver node's burn time and Δv components.
    pub fn update(
        &mut self,
        node: &ManeuverNode,
        ut: f64,
        radial: f64,
        normal: f64,
        prograde: f64,
    ) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe {
                    krust_sys::host_node_update(node.raw(), ut, radial, normal, prograde)
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !state.world.flight_planning_unlocked {
                    return Err(AbiError::Unsupported);
                }
                if !ut.is_finite()
                    || !radial.is_finite()
                    || !normal.is_finite()
                    || !prograde.is_finite()
                {
                    return Err(AbiError::InvalidArg);
                }
                let idx = state
                    .tracker
                    .lookup(node.raw(), HandleKind::ManeuverNode)? as usize;
                let entry = state
                    .world
                    .nodes
                    .get_mut(idx)
                    .filter(|n| !n.removed)
                    .ok_or(AbiError::InvalidHandle)?;
                entry.ut = ut;
                entry.radial = radial;
                entry.normal = normal;
                entry.prograde = prograde;
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Removes a maneuver node from the flight plan and consumes its handle without double-free.
    pub fn remove(&mut self, mut node: ManeuverNode) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_node_remove(node.raw()) };
                abi_check(rc)?;
                node.disarm();
                Ok(())
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !state.world.flight_planning_unlocked {
                    return Err(AbiError::Unsupported);
                }
                let h = node.raw();
                let idx = state.tracker.lookup(h, HandleKind::ManeuverNode)? as usize;
                let entry = state
                    .world
                    .nodes
                    .get_mut(idx)
                    .filter(|n| !n.removed)
                    .ok_or(AbiError::InvalidHandle)?;
                entry.removed = true;
                state.tracker.release(h);
                node.disarm();
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => {
                let _ = node.raw();
                Err(AbiError::Unsupported)
            }
        }
    }

    /// Returns an owned handle to the earliest upcoming maneuver node, if any.
    pub fn next(&self) -> Option<ManeuverNode> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let h = unsafe { krust_sys::host_node_get_next() };
                if h == 0 {
                    None
                } else {
                    Some(ManeuverNode::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !state.world.flight_planning_unlocked {
                    return None;
                }
                let (idx, _) = state
                    .world
                    .nodes
                    .iter()
                    .enumerate()
                    .filter(|(_, n)| !n.removed)
                    .min_by(|(_, a), (_, b)| a.ut.total_cmp(&b.ut))?;
                let h = state.tracker.mint(HandleKind::ManeuverNode, idx as u64);
                Some(ManeuverNode::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => None,
        }
    }

    /// Returns the ECI burn vector and scheduled burn UT for `node`.
    pub fn burn_vector(&self, node: &ManeuverNode) -> Result<BurnVector, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut raw_vec = krust_sys::Vec3d::default();
                let mut ut = 0.0_f64;
                let rc = unsafe {
                    krust_sys::host_node_get_burn_vector(
                        node.raw(),
                        (&mut raw_vec as *mut krust_sys::Vec3d) as u32,
                        (&mut ut as *mut f64) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(BurnVector {
                    dv_eci: Vec3d::from_raw(raw_vec),
                    ut,
                })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !state.world.flight_planning_unlocked {
                    return Err(AbiError::Unsupported);
                }
                let idx = state
                    .tracker
                    .lookup(node.raw(), HandleKind::ManeuverNode)? as usize;
                let entry = state
                    .world
                    .nodes
                    .get(idx)
                    .filter(|n| !n.removed)
                    .ok_or(AbiError::InvalidHandle)?;
                Ok(entry.burn_vector.unwrap_or(BurnVector {
                    dv_eci: Vec3d::new(entry.prograde, entry.normal, entry.radial),
                    ut: entry.ut,
                }))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// Timewarp API
// ---------------------------------------------------------------------------

pub struct WarpApi<'a> {
    ctx: &'a mut FlightContext,
}

impl WarpApi<'_> {
    /// Commands a specific KSP warp rate index (`0` = 1x).
    pub fn set_rate(&mut self, rate_index: u32, physics_warp: bool) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe {
                    krust_sys::host_warp_set_rate(rate_index, u32::from(physics_warp))
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                const RAILS_RATES: [f64; 8] =
                    [1.0, 5.0, 10.0, 50.0, 100.0, 1_000.0, 10_000.0, 100_000.0];
                const PHYS_RATES: [f64; 4] = [1.0, 2.0, 3.0, 4.0];
                let rate = if physics_warp {
                    PHYS_RATES
                        .get(rate_index as usize)
                        .copied()
                        .ok_or(AbiError::InvalidArg)?
                } else {
                    RAILS_RATES
                        .get(rate_index as usize)
                        .copied()
                        .ok_or(AbiError::InvalidArg)?
                };
                state
                    .world
                    .warp_calls
                    .push(MockWarpCall::SetRate {
                        rate_index,
                        physics_warp,
                    });
                state.world.warp_status = WarpStatus {
                    rate,
                    is_physics: physics_warp,
                };
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Initiates host-managed timewarp toward `target_ut`.
    pub fn warp_to(&mut self, target_ut: f64) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_warp_to(target_ut) };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !target_ut.is_finite() {
                    return Err(AbiError::InvalidArg);
                }
                state
                    .world
                    .warp_calls
                    .push(MockWarpCall::WarpTo { target_ut });
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Cancels active timewarp immediately.
    pub fn cancel(&mut self) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_warp_cancel() };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                state.world.warp_calls.push(MockWarpCall::Cancel);
                state.world.warp_status = WarpStatus {
                    rate: 1.0,
                    is_physics: false,
                };
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads the current warp multiplier and whether physics warp is active.
    pub fn status(&self) -> Result<WarpStatus, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut rate = 0.0_f64;
                let mut is_physics = 0_u32;
                let rc = unsafe {
                    krust_sys::host_warp_get_status(
                        (&mut rate as *mut f64) as u32,
                        (&mut is_physics as *mut u32) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(WarpStatus {
                    rate,
                    is_physics: is_physics != 0,
                })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => Ok(state.world.warp_status),
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// Targets API
// ---------------------------------------------------------------------------

pub struct TargetsApi<'a> {
    ctx: &'a mut FlightContext,
}

impl TargetsApi<'_> {
    /// Returns an owned RAII handle to the current target, if one is selected.
    pub fn current(&self) -> Option<Target> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let h = unsafe { krust_sys::host_target_current() };
                if h == 0 {
                    None
                } else {
                    Some(Target::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let target = state.world.target?;
                let (kind, idx) = match target {
                    MockTarget::Body(i) => (HandleKind::Body, i),
                    MockTarget::Vessel(i) => (HandleKind::Vessel, i),
                    MockTarget::DockingPort(i) => (HandleKind::Part, i),
                };
                let h = state.tracker.mint(kind, idx as u64);
                Some(Target::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => None,
        }
    }

    /// Sets the active target from a [`Target`] handle.
    pub fn set_target(&mut self, target: &Target) -> Result<(), AbiError> {
        self.set_raw(target.raw())
    }

    /// Sets the active target to celestial `body`.
    pub fn set_body(&mut self, body: &Body) -> Result<(), AbiError> {
        self.set_raw(body.raw())
    }

    /// Sets the active target to `vessel`.
    pub fn set_vessel(&mut self, vessel: &Vessel) -> Result<(), AbiError> {
        self.set_raw(vessel.raw())
    }

    /// Sets the active target to a docking-port `part`.
    pub fn set_docking_port(&mut self, part: &Part) -> Result<(), AbiError> {
        self.set_raw(part.raw())
    }

    fn set_raw(&mut self, handle: u64) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_target_set(handle) };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let (kind, idx) = state.tracker.lookup_any(handle)?;
                let idx = idx as usize;
                let mock_target = match kind {
                    HandleKind::Body if idx < state.world.bodies.len() => MockTarget::Body(idx),
                    HandleKind::Vessel if idx < state.world.nearby_vessels.len() => {
                        MockTarget::Vessel(idx)
                    }
                    HandleKind::Part if idx < state.world.parts.len() => {
                        let has_dock = state.world.parts[idx]
                            .modules
                            .keys()
                            .any(|k| k.eq_ignore_ascii_case("ModuleDockingNode"));
                        if !has_dock {
                            return Err(AbiError::InvalidArg);
                        }
                        MockTarget::DockingPort(idx)
                    }
                    _ => return Err(AbiError::InvalidHandle),
                };
                state.world.target = Some(mock_target);
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => {
                let _ = handle;
                Err(AbiError::Unsupported)
            }
        }
    }

    /// Clears the current vessel target.
    pub fn clear(&mut self) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_target_clear() };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                state.world.target = None;
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// Nearby Vessels & Docking Ports API
// ---------------------------------------------------------------------------

pub struct VesselsApi<'a> {
    ctx: &'a mut FlightContext,
}

impl VesselsApi<'_> {
    /// Returns owned handles for loaded vessels within `max_range_m` meters.
    pub fn list(&self, max_range_m: f64) -> Result<Vec<Vessel>, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => wasm_query_handle_list(
                |ptr, cap| unsafe { krust_sys::host_vessel_list(max_range_m, ptr, cap) },
                Vessel::from_raw_wasm,
            ),
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if max_range_m.is_nan() || max_range_m < 0.0 {
                    return Err(AbiError::InvalidArg);
                }
                let mut out = Vec::new();
                for (idx, v) in state.world.nearby_vessels.iter().enumerate() {
                    if max_range_m.is_infinite() || v.distance_m <= max_range_m {
                        let h = state.tracker.mint(HandleKind::Vessel, idx as u64);
                        out.push(Vessel::from_raw_mock(h, state.tracker.clone()));
                    }
                }
                Ok(out)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Reads a docking port's ECI position, outward facing direction, and KSP docking state.
    pub fn docking_port_facing(&self, part: &Part) -> Result<DockingPortFacing, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut raw_pos = krust_sys::Vec3d::default();
                let mut raw_dir = krust_sys::Vec3d::default();
                let mut state = 0_u32;
                let rc = unsafe {
                    krust_sys::host_docking_port_get_facing(
                        part.raw(),
                        (&mut raw_pos as *mut krust_sys::Vec3d) as u32,
                        (&mut raw_dir as *mut krust_sys::Vec3d) as u32,
                        (&mut state as *mut u32) as u32,
                    )
                };
                abi_check(rc)?;
                Ok(DockingPortFacing {
                    pos_eci: Vec3d::from_raw(raw_pos),
                    dir_eci: Vec3d::from_raw(raw_dir),
                    state,
                })
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let idx = state.tracker.lookup(part.raw(), HandleKind::Part)? as usize;
                let part_entry = state
                    .world
                    .parts
                    .get(idx)
                    .ok_or(AbiError::InvalidHandle)?;
                part_entry.docking_facing.ok_or(AbiError::Unsupported)
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }
}

// ---------------------------------------------------------------------------
// 3D Vector Drawing (VECDRAW) API
// ---------------------------------------------------------------------------

pub struct VecDrawApi<'a> {
    ctx: &'a mut FlightContext,
}

impl VecDrawApi<'_> {
    /// Creates an in-world 3D vector arrow (`rgba = 0xRRGGBBAA`). Keep the returned [`VecDraw`]
    /// handle alive for as long as the arrow should remain visible.
    pub fn create(
        &mut self,
        frame: VecDrawFrame,
        start: Vec3d,
        vec: Vec3d,
        rgba: u32,
        width: f32,
        label: &str,
    ) -> Result<VecDraw, AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let raw_start = start.to_raw();
                let raw_vec = vec.to_raw();
                let lbytes = label.as_bytes();
                let h = unsafe {
                    krust_sys::host_vecdraw_create(
                        frame as u32,
                        (&raw_start as *const krust_sys::Vec3d) as u32,
                        (&raw_vec as *const krust_sys::Vec3d) as u32,
                        rgba,
                        width,
                        lbytes.as_ptr() as u32,
                        lbytes.len() as u32,
                    )
                };
                if h == 0 {
                    Err(AbiError::NotFound)
                } else {
                    Ok(VecDraw::from_raw_wasm(h))
                }
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !width.is_finite()
                    || width <= 0.0
                    || !is_finite_vec3(start)
                    || !is_finite_vec3(vec)
                {
                    return Err(AbiError::InvalidArg);
                }
                let idx = state.world.vecdraws.len();
                let h = state.tracker.mint(HandleKind::VecDraw, idx as u64);
                state.world.vecdraws.push(MockVecDraw {
                    id: h,
                    frame,
                    start,
                    vec,
                    rgba,
                    width,
                    label: String::from(label),
                    visible: true,
                    destroyed: false,
                });
                Ok(VecDraw::from_raw_mock(h, state.tracker.clone()))
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Updates an existing `VecDraw`'s frame, origin, direction, color, and visibility.
    pub fn update(
        &mut self,
        vd: &VecDraw,
        frame: VecDrawFrame,
        start: Vec3d,
        vec: Vec3d,
        rgba: u32,
        visible: bool,
    ) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let raw_start = start.to_raw();
                let raw_vec = vec.to_raw();
                let rc = unsafe {
                    krust_sys::host_vecdraw_update(
                        vd.raw(),
                        frame as u32,
                        (&raw_start as *const krust_sys::Vec3d) as u32,
                        (&raw_vec as *const krust_sys::Vec3d) as u32,
                        rgba,
                        u32::from(visible),
                    )
                };
                abi_check(rc)
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                if !is_finite_vec3(start) || !is_finite_vec3(vec) {
                    return Err(AbiError::InvalidArg);
                }
                let idx = state.tracker.lookup(vd.raw(), HandleKind::VecDraw)? as usize;
                let entry = state
                    .world
                    .vecdraws
                    .get_mut(idx)
                    .filter(|v| !v.destroyed)
                    .ok_or(AbiError::InvalidHandle)?;
                entry.frame = frame;
                entry.start = start;
                entry.vec = vec;
                entry.rgba = rgba;
                entry.visible = visible;
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => Err(AbiError::Unsupported),
        }
    }

    /// Destroys a `VecDraw` arrow immediately and consumes its handle without double-free.
    pub fn destroy(&mut self, mut vd: VecDraw) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let rc = unsafe { krust_sys::host_vecdraw_destroy(vd.raw()) };
                abi_check(rc)?;
                vd.disarm();
                Ok(())
            }
            #[cfg(not(target_arch = "wasm32"))]
            ContextBackend::Mock(state) => {
                let h = vd.raw();
                let idx = state.tracker.lookup(h, HandleKind::VecDraw)? as usize;
                let entry = state
                    .world
                    .vecdraws
                    .get_mut(idx)
                    .filter(|v| !v.destroyed)
                    .ok_or(AbiError::InvalidHandle)?;
                entry.visible = false;
                entry.destroyed = true;
                state.tracker.release(h);
                vd.disarm();
                Ok(())
            }
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Mock(_) => {
                let _ = vd.raw();
                Err(AbiError::Unsupported)
            }
        }
    }
}

#[cfg(not(target_arch = "wasm32"))]
#[inline]
fn is_finite_vec3(v: Vec3d) -> bool {
    v.x.is_finite() && v.y.is_finite() && v.z.is_finite()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::context::MockFlightContext;

    #[test]
    fn mock_world_fidelity_and_node_lookup() {
        let mut mock = MockFlightContext::new();

        // #28: find_by_tag rejects empty tag & matches case-insensitively
        assert_eq!(mock.parts().find_by_tag(""), Err(AbiError::InvalidArg));

        let dock_mod = MockPartModule::new().with_f64("range", 1.0);
        let bare_part = MockPart::new("Core_Part", PartInfo::default());
        let dock_part = MockPart::new("Dock_Port", PartInfo::default())
            .with_module("ModuleDockingNode", dock_mod);

        mock.mock_world_mut().add_part(bare_part);
        mock.mock_world_mut().add_part(dock_part);

        let bare = mock.parts().find_by_tag("core_part").unwrap();
        assert_eq!(bare.len(), 1);
        assert_eq!(
            mock.vessels().docking_port_facing(&bare[0]),
            Err(AbiError::Unsupported)
        );
        assert_eq!(
            mock.targets().set_docking_port(&bare[0]),
            Err(AbiError::InvalidArg)
        );

        let docks = mock.parts().find_by_tag("DOCK_PORT").unwrap();
        assert_eq!(docks.len(), 1);
        let module = mock
            .parts()
            .get_module(&docks[0], "moduledockingnode")
            .unwrap();
        assert_eq!(
            mock.parts().set_field_f64(&module, "missing", 2.0),
            Err(AbiError::NotFound)
        );
        mock.parts().set_field_f64(&module, "range", 2.5).unwrap();
        assert_eq!(mock.parts().get_field_f64(&module, "range"), Ok(2.5));
        mock.targets().set_docking_port(&docks[0]).unwrap();
        assert!(mock.targets().current().is_some());
        drop(module);
        drop(bare);
        drop(docks);

        // #28: bodies.find case-insensitive & patch_count/patch_info on body without flight planning
        let mut body_info = BodyInfo::default();
        body_info.body_id = 1;
        mock.mock_world_mut().add_body(
            MockBody::new("Kerbin", body_info).with_patches(vec![OrbitPatchInfo::default()]),
        );
        mock.mock_world_mut().set_flight_planning_unlocked(false);
        let kerbin = mock.bodies().find("kerbin").unwrap();
        assert_eq!(mock.orbit().patch_count(0), Err(AbiError::Unsupported));
        assert_eq!(mock.orbit().patch_count(kerbin.raw()), Ok(1));
        assert!(mock.orbit().patch_info(kerbin.raw(), 0).is_ok());
        drop(kerbin);
        mock.mock_world_mut().set_flight_planning_unlocked(true);

        // #28: vessels().list allows INFINITY, rejects NaN / negative
        mock.mock_world_mut()
            .add_nearby_vessel(MockVessel::new("Station", 25_000.0));
        assert_eq!(mock.vessels().list(f64::NAN), Err(AbiError::InvalidArg));
        assert_eq!(mock.vessels().list(-1.0), Err(AbiError::InvalidArg));
        let all_vessels = mock.vessels().list(f64::INFINITY).unwrap();
        assert_eq!(all_vessels.len(), 1);
        drop(all_vessels);

        // #28: vecdraw validation
        assert_eq!(
            mock.vecdraw().create(
                VecDrawFrame::BodyInertialVessel,
                Vec3d::ZERO,
                Vec3d::UNIT_X,
                0xFFFF_FFFF,
                0.0,
                "zero"
            ),
            Err(AbiError::InvalidArg)
        );
        assert_eq!(
            mock.vecdraw().create(
                VecDrawFrame::BodyInertialVessel,
                Vec3d::new(f64::NAN, 0.0, 0.0),
                Vec3d::UNIT_X,
                0xFFFF_FFFF,
                0.2,
                "nan"
            ),
            Err(AbiError::InvalidArg)
        );
        let vd = mock
            .vecdraw()
            .create(
                VecDrawFrame::BodyInertialVessel,
                Vec3d::ZERO,
                Vec3d::UNIT_X,
                0xFFFF_FFFF,
                0.2,
                "ok",
            )
            .unwrap();
        assert_eq!(
            mock.vecdraw().update(
                &vd,
                VecDrawFrame::BodyInertialVessel,
                Vec3d::ZERO,
                Vec3d::new(f64::INFINITY, 0.0, 0.0),
                0xFFFF_FFFF,
                true
            ),
            Err(AbiError::InvalidArg)
        );
        mock.vecdraw().destroy(vd).unwrap();

        // #27: MockWorld::set_node_burn_vector resolves freshly minted handle via tracker
        let n_orig = mock.nodes().create(500.0, 0.0, 0.0, 100.0).unwrap();
        let n_next = mock.nodes().next().unwrap();
        assert_ne!(n_orig.raw(), n_next.raw());
        mock.mock_world_mut()
            .set_node_burn_vector(&n_next, Vec3d::new(1.0, 2.0, 3.0), 500.0);
        let bv = mock.nodes().burn_vector(&n_orig).unwrap();
        assert_eq!(bv.dv_eci, Vec3d::new(1.0, 2.0, 3.0));
        drop(n_next);
        mock.nodes().remove(n_orig).unwrap();

        assert_eq!(mock.live_handle_count(), 0);
    }
}
