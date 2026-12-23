//! Native `wasmi` interpreter runtime and C FFI bridge for `kFSW`/`kWASM`.

pub mod abi;
pub mod imports;

use core::{
    cell::UnsafeCell,
    ffi::{c_char, c_void},
    mem::size_of,
    ptr, slice,
    sync::atomic::{AtomicBool, Ordering},
};
use std::panic::{catch_unwind, AssertUnwindSafe};

use wasmi::{
    CompilationMode, Config, EnforcedLimits, Engine, ExternType, Instance, Linker, Memory, Module,
    Store, StoreLimitsBuilder, TrapCode, TypedFunc, ValType, WasmParams, WasmResults,
};

use abi::{
    ControlCommand, KwasmCaller, KwasmHostCallbacks, TelemetryFrame, ABI_VERSION_CURRENT,
    ABI_VERSION_MAJOR_MASK, CMD_INPUT_MAX, CMD_SIZE, DEFAULT_MAX_MEMORY_BYTES,
    DEFAULT_TABLE_ELEMENTS, ERR_BUFFER_TOO_SMALL, ERR_CAPABILITY_UNSUPPORTED, ERR_INTERNAL,
    ERR_INVALID_ARG, INIT_FUEL_BUDGET, KWASM_MISSING_EXPORT, KWASM_OK, KWASM_OUT_OF_FUEL,
    KWASM_REENTRANT, KWASM_TRAP, SCHEMA_SLOT_SIZE, SCRATCH_SIZE, TLM_SIZE,
};
use imports::HostState;

/// Opaque engine handle shared across compiled modules and instances.
pub struct KwasmEngine {
    engine: Engine,
    linker: Linker<HostState>,
}

/// Opaque compiled/validated module handle.
pub struct KwasmModule {
    module: Module,
}

struct KwasmInstanceInner {
    store: Store<HostState>,
    memory: Memory,
    tlm_ptr: u32,
    cmd_ptr: u32,
    schema_ptr: u32,
    scratch_ptr: u32,
    fn_init: TypedFunc<(), i32>,
    fn_tick: TypedFunc<(u32, u32), i32>,
    fn_on_command: Option<TypedFunc<(u32, u32, u32, u32), i32>>,
    fn_get_command_manifest: Option<TypedFunc<(u32, u32), i32>>,
    fn_on_abort: Option<TypedFunc<(u32, u32), i32>>,
    fn_save_state: Option<TypedFunc<(u32, u32, u32), i32>>,
    fn_load_state: Option<TypedFunc<(u32, u32, u32), i32>>,
}

/// Opaque per-CPU VM instance handle enforcing non-reentrancy and panic poisoning without UB.
pub struct KwasmInstance {
    in_call: AtomicBool,
    poisoned: AtomicBool,
    inner: UnsafeCell<KwasmInstanceInner>,
}

struct CallGuard<'a> {
    in_call: &'a AtomicBool,
    poisoned: &'a AtomicBool,
}

impl Drop for CallGuard<'_> {
    fn drop(&mut self) {
        if std::thread::panicking() {
            self.poisoned.store(true, Ordering::Release);
        }
        self.in_call.store(false, Ordering::Release);
    }
}

#[inline]
fn clear_err(err_buf: *mut c_char, err_cap: usize) {
    if !err_buf.is_null() && err_cap > 0 {
        // SAFETY: caller guarantees `err_buf` is valid for writes of `err_cap` bytes.
        unsafe {
            *err_buf = 0;
        }
    }
}

fn write_err_parts(err_buf: *mut c_char, err_cap: usize, prefix: &str, msg: &str) {
    if err_buf.is_null() || err_cap == 0 {
        return;
    }
    let max_bytes = err_cap - 1;
    let mut prefix_end = prefix.len().min(max_bytes);
    while prefix_end > 0 && !prefix.is_char_boundary(prefix_end) {
        prefix_end -= 1;
    }
    let remaining = max_bytes - prefix_end;
    let mut msg_end = msg.len().min(remaining);
    while msg_end > 0 && !msg.is_char_boundary(msg_end) {
        msg_end -= 1;
    }
    // SAFETY: `prefix_end + msg_end < err_cap` and caller guarantees `err_buf` is valid for `err_cap` bytes.
    unsafe {
        let dst = err_buf.cast::<u8>();
        if prefix_end > 0 {
            ptr::copy_nonoverlapping(prefix.as_ptr(), dst, prefix_end);
        }
        if msg_end > 0 {
            ptr::copy_nonoverlapping(msg.as_ptr(), dst.add(prefix_end), msg_end);
        }
        *dst.add(prefix_end + msg_end) = 0;
    }
}

#[inline]
fn write_err(err_buf: *mut c_char, err_cap: usize, msg: &str) {
    write_err_parts(err_buf, err_cap, msg, "");
}

fn write_panic_err(
    err_buf: *mut c_char,
    err_cap: usize,
    payload: Box<dyn core::any::Any + Send>,
) {
    if let Some(s) = payload.downcast_ref::<&str>() {
        write_err_parts(err_buf, err_cap, "internal panic: ", s);
    } else if let Some(s) = payload.downcast_ref::<String>() {
        write_err_parts(err_buf, err_cap, "internal panic: ", s.as_str());
    } else {
        write_err(err_buf, err_cap, "internal panic: unknown payload");
    }
}

fn catch_ffi_i32<F>(err_buf: *mut c_char, err_cap: usize, f: F) -> i32
where
    F: FnOnce() -> i32,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(code) => code,
        Err(payload) => {
            write_panic_err(err_buf, err_cap, payload);
            ERR_INTERNAL
        }
    }
}

fn catch_ffi_ptr<T, F>(err_buf: *mut c_char, err_cap: usize, f: F) -> *mut T
where
    F: FnOnce() -> *mut T,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(p) => p,
        Err(payload) => {
            write_panic_err(err_buf, err_cap, payload);
            ptr::null_mut()
        }
    }
}

#[inline]
fn write_fuel_out(out_fuel_consumed: *mut u64, consumed: u64) {
    if !out_fuel_consumed.is_null() {
        // SAFETY: caller guarantees valid writable pointer when non-null.
        unsafe {
            *out_fuel_consumed = consumed;
        }
    }
}

#[inline]
fn map_wasmi_error(err: &wasmi::Error) -> i32 {
    if err.as_trap_code() == Some(TrapCode::OutOfFuel) {
        KWASM_OUT_OF_FUEL
    } else {
        KWASM_TRAP
    }
}

#[inline]
fn fuel_used(store: &Store<HostState>, budget: u64) -> u64 {
    budget.saturating_sub(store.get_fuel().unwrap_or(0))
}

#[inline]
fn sanitize_guest_status(
    rc: i32,
    fn_name: &str,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    if rc < ERR_CAPABILITY_UNSUPPORTED {
        write_err(
            err_buf,
            err_cap,
            &format!("{fn_name} returned reserved status code {rc}"),
        );
        ERR_INTERNAL
    } else {
        rc
    }
}

fn zero_control_command(cmd: *mut ControlCommand) {
    // SAFETY: caller validated `cmd` is non-null and writable for `size_of::<ControlCommand>()` bytes.
    unsafe {
        ptr::write_bytes(cmd, 0, 1);
        (*cmd).struct_size = CMD_SIZE;
    }
}

fn try_enter_instance<'a>(
    inst: *mut KwasmInstance,
    err_buf: *mut c_char,
    err_cap: usize,
) -> Result<(CallGuard<'a>, &'a mut KwasmInstanceInner), i32> {
    // SAFETY: caller guarantees `inst` is non-null and alive for the duration of the FFI call.
    // We only form a shared `&KwasmInstance` while testing `in_call` to prevent aliasing UB.
    let inst_ref: &'a KwasmInstance = unsafe { &*inst };
    if inst_ref
        .in_call
        .compare_exchange(false, true, Ordering::AcqRel, Ordering::Acquire)
        .is_err()
    {
        write_err(err_buf, err_cap, "re-entrant call into active KwasmInstance");
        return Err(KWASM_REENTRANT);
    }
    let guard = CallGuard {
        in_call: &inst_ref.in_call,
        poisoned: &inst_ref.poisoned,
    };
    if inst_ref.poisoned.load(Ordering::Acquire) {
        write_err(err_buf, err_cap, "instance is poisoned after an internal panic");
        return Err(ERR_INTERNAL);
    }
    // SAFETY: `compare_exchange` established exclusive access to `inner` until `guard` drops.
    let inner: &'a mut KwasmInstanceInner = unsafe { &mut *inst_ref.inner.get() };
    Ok((guard, inner))
}

fn check_func_export(
    name: &str,
    ty: &ExternType,
    expected_params: &[ValType],
    expected_results: &[ValType],
    required: bool,
) -> Result<(), String> {
    let kind = if required { "required" } else { "optional" };
    let ExternType::Func(func_ty) = ty else {
        return Err(format!("{kind} export '{name}' is not a function"));
    };
    if func_ty.params() != expected_params || func_ty.results() != expected_results {
        return Err(format!(
            "{kind} export '{name}' has invalid signature: params={:?}, results={:?}",
            func_ty.params(),
            func_ty.results()
        ));
    }
    Ok(())
}

/// Validates `"memory"`, all required exports, and any present optional exports before running `start`.
fn validate_module_exports(module: &Module) -> Result<(), String> {
    const I32_1: &[ValType] = &[ValType::I32];
    const I32_2: &[ValType] = &[ValType::I32, ValType::I32];
    const I32_3: &[ValType] = &[ValType::I32, ValType::I32, ValType::I32];
    const I32_4: &[ValType] = &[ValType::I32, ValType::I32, ValType::I32, ValType::I32];

    let mut has_memory = false;
    let mut has_abi_version = false;
    let mut has_alloc = false;
    let mut has_free = false;
    let mut has_init = false;
    let mut has_tick = false;

    for export in module.exports() {
        let name = export.name();
        let ty = export.ty();
        match name {
            "memory" => {
                let ExternType::Memory(mem_ty) = ty else {
                    return Err("required export 'memory' is not a linear memory".to_string());
                };
                if mem_ty.is_64() {
                    return Err("required export 'memory' must be a 32-bit linear memory".to_string());
                }
                has_memory = true;
            }
            "kfsw_abi_version" => {
                check_func_export(name, ty, &[], I32_1, true)?;
                has_abi_version = true;
            }
            "kfsw_alloc" => {
                check_func_export(name, ty, I32_2, I32_1, true)?;
                has_alloc = true;
            }
            "kfsw_free" => {
                check_func_export(name, ty, I32_3, &[], true)?;
                has_free = true;
            }
            "kfsw_init" => {
                check_func_export(name, ty, &[], I32_1, true)?;
                has_init = true;
            }
            "kfsw_tick" => {
                check_func_export(name, ty, I32_2, I32_1, true)?;
                has_tick = true;
            }
            "kfsw_on_command" => check_func_export(name, ty, I32_4, I32_1, false)?,
            "kfsw_get_command_manifest" => check_func_export(name, ty, I32_2, I32_1, false)?,
            "kfsw_on_abort" => check_func_export(name, ty, I32_2, I32_1, false)?,
            "kfsw_save_state" => check_func_export(name, ty, I32_3, I32_1, false)?,
            "kfsw_load_state" => check_func_export(name, ty, I32_3, I32_1, false)?,
            _ => {}
        }
    }

    if !has_memory {
        return Err("missing required linear memory export 'memory'".to_string());
    }
    if !has_abi_version {
        return Err("missing required export 'kfsw_abi_version'".to_string());
    }
    if !has_alloc {
        return Err("missing required export 'kfsw_alloc'".to_string());
    }
    if !has_free {
        return Err("missing required export 'kfsw_free'".to_string());
    }
    if !has_init {
        return Err("missing required export 'kfsw_init'".to_string());
    }
    if !has_tick {
        return Err("missing required export 'kfsw_tick'".to_string());
    }
    Ok(())
}

fn get_optional_typed_func<Params, Results>(
    instance: &Instance,
    store: &Store<HostState>,
    name: &str,
) -> Result<Option<TypedFunc<Params, Results>>, String>
where
    Params: WasmParams,
    Results: WasmResults,
{
    match instance.get_export(store, name) {
        None => Ok(None),
        Some(_) => instance
            .get_typed_func::<Params, Results>(store, name)
            .map(Some)
            .map_err(|e| format!("optional export '{name}' has invalid signature: {e}")),
    }
}

fn alloc_checked(
    store: &mut Store<HostState>,
    memory: &Memory,
    fn_alloc: &TypedFunc<(u32, u32), u32>,
    size: u32,
    align: u32,
    label: &str,
    existing: &[(u32, u32)],
) -> Result<u32, String> {
    // Reset fuel per allocation so a heavy `start` or prior alloc cannot starve remaining slots.
    store
        .set_fuel(INIT_FUEL_BUDGET)
        .map_err(|e| format!("failed to set alloc fuel for {label}: {e}"))?;
    let ptr = fn_alloc
        .call(&mut *store, (size, align))
        .map_err(|e| format!("kfsw_alloc failed for {label}: {e}"))?;
    if ptr == 0 {
        return Err(format!("kfsw_alloc returned null (0) for {label} ({size} B)"));
    }
    if align > 0 && ptr % align != 0 {
        return Err(format!(
            "kfsw_alloc returned misaligned pointer 0x{ptr:x} for {label} (align {align})"
        ));
    }
    let end = ptr
        .checked_add(size)
        .ok_or_else(|| format!("kfsw_alloc overflow for {label}: ptr=0x{ptr:x}, size={size}"))?;
    let mem_len = memory.data(&*store).len();
    if (end as usize) > mem_len {
        return Err(format!(
            "kfsw_alloc out of bounds for {label}: range [0x{ptr:x}, 0x{end:x}) exceeds memory size {mem_len}"
        ));
    }
    for &(other_ptr, other_size) in existing {
        let other_end = other_ptr.saturating_add(other_size);
        if ptr < other_end && other_ptr < end {
            return Err(format!(
                "kfsw_alloc returned overlapping buffer for {label}: [0x{ptr:x}, 0x{end:x}) overlaps [0x{other_ptr:x}, 0x{other_end:x})"
            ));
        }
    }
    Ok(ptr)
}

#[inline]
fn guest_slice_mut<'a>(
    memory: &Memory,
    store: &'a mut Store<HostState>,
    ptr: u32,
    len: usize,
) -> Option<&'a mut [u8]> {
    let start = ptr as usize;
    let end = start.checked_add(len)?;
    memory.data_mut(store).get_mut(start..end)
}

#[inline]
fn guest_slice<'a>(
    memory: &Memory,
    store: &'a Store<HostState>,
    ptr: u32,
    len: usize,
) -> Option<&'a [u8]> {
    let start = ptr as usize;
    let end = start.checked_add(len)?;
    memory.data(store).get(start..end)
}

fn copy_guest_output(
    memory: &Memory,
    store: &Store<HostState>,
    guest_ptr: u32,
    n: i32,
    effective_cap: u32,
    out_buf: *mut u8,
    fn_name: &str,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    if n < 0 {
        return sanitize_guest_status(n, fn_name, err_buf, err_cap);
    }
    let count = n as usize;
    if count > (effective_cap as usize) {
        write_err(
            err_buf,
            err_cap,
            &format!("{fn_name} returned {count} bytes exceeding buffer capacity {effective_cap}"),
        );
        return ERR_INTERNAL;
    }
    if count > 0 {
        let Some(src) = guest_slice(memory, store, guest_ptr, count) else {
            write_err(
                err_buf,
                err_cap,
                &format!("{fn_name} output slice out of linear memory bounds"),
            );
            return ERR_INTERNAL;
        };
        // SAFETY: caller validated `out_buf` is non-null and writable for at least `effective_cap >= count` bytes.
        let dst = unsafe { slice::from_raw_parts_mut(out_buf, count) };
        dst.copy_from_slice(src);
    }
    n
}

// -----------------------------------------------------------------------------
// Transient Caller Memory Accessors
// -----------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn kwasm_caller_mem_read(
    caller: *mut KwasmCaller,
    guest_ptr: u32,
    dst: *mut u8,
    len: usize,
) -> i32 {
    catch_ffi_i32(ptr::null_mut(), 0, || {
        if caller.is_null() {
            return ERR_INVALID_ARG;
        }
        if len == 0 {
            return KWASM_OK;
        }
        if dst.is_null() || len > isize::MAX as usize {
            return ERR_INVALID_ARG;
        }
        // SAFETY: `caller` is valid for the duration of the host import callback,
        // and `dst` is non-null and valid for `len` bytes.
        let caller_ref = unsafe { &mut *caller };
        let dst_slice = unsafe { slice::from_raw_parts_mut(dst, len) };
        (caller_ref.read_fn)(caller_ref.ctx, guest_ptr, dst_slice)
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_caller_mem_write(
    caller: *mut KwasmCaller,
    guest_ptr: u32,
    src: *const u8,
    len: usize,
) -> i32 {
    catch_ffi_i32(ptr::null_mut(), 0, || {
        if caller.is_null() {
            return ERR_INVALID_ARG;
        }
        if len == 0 {
            return KWASM_OK;
        }
        if src.is_null() || len > isize::MAX as usize {
            return ERR_INVALID_ARG;
        }
        // SAFETY: `caller` is valid for the duration of the host import callback,
        // and `src` is non-null and valid for `len` bytes.
        let caller_ref = unsafe { &mut *caller };
        let src_slice = unsafe { slice::from_raw_parts(src, len) };
        (caller_ref.write_fn)(caller_ref.ctx, guest_ptr, src_slice)
    })
}

// -----------------------------------------------------------------------------
// Engine & Module Lifecycle
// -----------------------------------------------------------------------------

#[no_mangle]
pub extern "C" fn kwasm_engine_new() -> *mut KwasmEngine {
    catch_ffi_ptr(ptr::null_mut(), 0, || {
        let mut config = Config::default();
        config.consume_fuel(true);
        config.compilation_mode(CompilationMode::Eager);
        config.wasm_multi_memory(false);
        // `wasmi` 2.0.6 keeps `EnforcedLimits` fields `pub(crate)` with no builder API;
        // `strict()` enforces max_memories=1, max_functions=10_000, max_tables=100,
        // max_globals=1_000, max_data_segments=1_000, max_element_segments=1_000,
        // max_params=32, max_results=32 (and 40 B/func avg only when total code >= 1000 B).
        config.enforced_limits(EnforcedLimits::strict());
        let engine = Engine::new(&config);
        let mut linker = Linker::new(&engine);
        if imports::register_host_imports(&mut linker).is_err() {
            return ptr::null_mut();
        }
        Box::into_raw(Box::new(KwasmEngine { engine, linker }))
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_engine_free(engine: *mut KwasmEngine) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !engine.is_null() {
            // SAFETY: `engine` was created by `Box::into_raw` in `kwasm_engine_new`.
            drop(unsafe { Box::from_raw(engine) });
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_module_compile(
    engine: *mut KwasmEngine,
    wasm_bytes: *const u8,
    len: usize,
    err_buf: *mut c_char,
    err_cap: usize,
) -> *mut KwasmModule {
    catch_ffi_ptr(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        if engine.is_null() {
            write_err(err_buf, err_cap, "engine pointer is null");
            return ptr::null_mut();
        }
        if len > 0 && wasm_bytes.is_null() {
            write_err(err_buf, err_cap, "wasm_bytes pointer is null with non-zero length");
            return ptr::null_mut();
        }
        if len > isize::MAX as usize {
            write_err(err_buf, err_cap, "wasm module length exceeds isize::MAX");
            return ptr::null_mut();
        }
        // SAFETY: `engine` is valid and non-null; `wasm_bytes` is valid for `len` bytes when `len > 0`.
        let engine_ref = unsafe { &*engine };
        let bytes = if len == 0 {
            &[]
        } else {
            unsafe { slice::from_raw_parts(wasm_bytes, len) }
        };
        match Module::new(&engine_ref.engine, bytes) {
            Ok(module) => Box::into_raw(Box::new(KwasmModule { module })),
            Err(e) => {
                write_err(err_buf, err_cap, &format!("module compile failed: {e}"));
                ptr::null_mut()
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_module_free(module: *mut KwasmModule) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !module.is_null() {
            // SAFETY: `module` was created by `Box::into_raw` in `kwasm_module_compile`.
            drop(unsafe { Box::from_raw(module) });
        }
    }));
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_module_get_env_imports(
    module: *const KwasmModule,
    out_ptr: *mut u8,
    out_cap: u32,
    out_len: *mut u32,
) -> i32 {
    catch_ffi_i32(ptr::null_mut(), 0, || {
        if module.is_null() || out_len.is_null() {
            return ERR_INVALID_ARG;
        }
        if out_cap > 0 && out_ptr.is_null() {
            return ERR_INVALID_ARG;
        }
        // SAFETY: `module` was checked non-null and caller guarantees it points to a valid `KwasmModule`.
        let module_ref = unsafe { &*module };
        let mut seen = std::collections::HashSet::new();
        let mut joined = String::new();
        for import in module_ref.module.imports() {
            if import.module() == "env" && seen.insert(import.name()) {
                if !joined.is_empty() {
                    joined.push('\n');
                }
                joined.push_str(import.name());
            }
        }

        let bytes = joined.as_bytes();
        let Ok(total_len) = u32::try_from(bytes.len()) else {
            return ERR_INTERNAL;
        };
        // SAFETY: `out_len` was checked non-null and caller guarantees it is writable.
        unsafe {
            *out_len = total_len;
        }

        if out_ptr.is_null() || (out_cap as usize) < bytes.len() {
            return ERR_BUFFER_TOO_SMALL;
        }

        if !bytes.is_empty() {
            // SAFETY: `out_ptr` is non-null and caller guarantees at least `out_cap >= bytes.len()` writable bytes.
            let dst = unsafe { slice::from_raw_parts_mut(out_ptr, bytes.len()) };
            dst.copy_from_slice(bytes);
        }
        KWASM_OK
    })
}

// -----------------------------------------------------------------------------
// Instance Lifecycle
// -----------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn kwasm_instance_new(
    engine: *mut KwasmEngine,
    module: *const KwasmModule,
    callbacks: *const KwasmHostCallbacks,
    user_data: *mut c_void,
    max_memory_bytes: usize,
    err_buf: *mut c_char,
    err_cap: usize,
) -> *mut KwasmInstance {
    catch_ffi_ptr(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        if engine.is_null() || module.is_null() || callbacks.is_null() {
            write_err(err_buf, err_cap, "engine, module, or callbacks pointer is null");
            return ptr::null_mut();
        }
        // SAFETY: pointers were checked non-null and caller guarantees validity.
        let engine_ref = unsafe { &*engine };
        let module_ref = unsafe { &*module };
        let cb = unsafe { *callbacks };
        if cb.struct_size != size_of::<KwasmHostCallbacks>() as u32 {
            write_err(
                err_buf,
                err_cap,
                &format!(
                    "callbacks.struct_size mismatch: expected {}, got {}",
                    size_of::<KwasmHostCallbacks>(),
                    cb.struct_size
                ),
            );
            return ptr::null_mut();
        }
        let Some(dispatch_fn) = cb.dispatch else {
            write_err(err_buf, err_cap, "callbacks.dispatch is null");
            return ptr::null_mut();
        };

        if let Err(msg) = validate_module_exports(&module_ref.module) {
            write_err(err_buf, err_cap, &msg);
            return ptr::null_mut();
        }

        let mem_limit = if max_memory_bytes == 0 {
            DEFAULT_MAX_MEMORY_BYTES
        } else {
            max_memory_bytes
        };
        let limits = StoreLimitsBuilder::new()
            .memory_size(mem_limit)
            .table_elements(DEFAULT_TABLE_ELEMENTS)
            .instances(1)
            .memories(1)
            .tables(16)
            .trap_on_grow_failure(true)
            .build();

        let host_state = HostState {
            dispatch: dispatch_fn,
            user_data: user_data as usize,
            memory: None,
            limits,
            ready: false,
        };
        let mut store = Store::new(&engine_ref.engine, host_state);
        store.limiter(|state| &mut state.limits);
        if let Err(e) = store.set_fuel(INIT_FUEL_BUDGET) {
            write_err(err_buf, err_cap, &format!("failed to set init fuel: {e}"));
            return ptr::null_mut();
        }

        let instance = match engine_ref
            .linker
            .instantiate_and_start(&mut store, &module_ref.module)
        {
            Ok(inst) => inst,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("instantiation failed: {e}"));
                return ptr::null_mut();
            }
        };

        let Some(memory) = instance.get_memory(&store, "memory") else {
            write_err(err_buf, err_cap, "missing required linear memory export 'memory'");
            return ptr::null_mut();
        };
        store.data_mut().memory = Some(memory);

        let fn_abi_version = match instance.get_typed_func::<(), u32>(&store, "kfsw_abi_version") {
            Ok(f) => f,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("missing/invalid export 'kfsw_abi_version': {e}"));
                return ptr::null_mut();
            }
        };
        let fn_alloc = match instance.get_typed_func::<(u32, u32), u32>(&store, "kfsw_alloc") {
            Ok(f) => f,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("missing/invalid export 'kfsw_alloc': {e}"));
                return ptr::null_mut();
            }
        };
        if let Err(e) = instance.get_typed_func::<(u32, u32, u32), ()>(&store, "kfsw_free") {
            write_err(err_buf, err_cap, &format!("missing/invalid export 'kfsw_free': {e}"));
            return ptr::null_mut();
        }
        let fn_init = match instance.get_typed_func::<(), i32>(&store, "kfsw_init") {
            Ok(f) => f,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("missing/invalid export 'kfsw_init': {e}"));
                return ptr::null_mut();
            }
        };
        let fn_tick = match instance.get_typed_func::<(u32, u32), i32>(&store, "kfsw_tick") {
            Ok(f) => f,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("missing/invalid export 'kfsw_tick': {e}"));
                return ptr::null_mut();
            }
        };

        let fn_on_command =
            match get_optional_typed_func::<(u32, u32, u32, u32), i32>(&instance, &store, "kfsw_on_command") {
                Ok(f) => f,
                Err(msg) => {
                    write_err(err_buf, err_cap, &msg);
                    return ptr::null_mut();
                }
            };
        let fn_get_command_manifest = match get_optional_typed_func::<(u32, u32), i32>(
            &instance,
            &store,
            "kfsw_get_command_manifest",
        ) {
            Ok(f) => f,
            Err(msg) => {
                write_err(err_buf, err_cap, &msg);
                return ptr::null_mut();
            }
        };
        let fn_on_abort =
            match get_optional_typed_func::<(u32, u32), i32>(&instance, &store, "kfsw_on_abort") {
                Ok(f) => f,
                Err(msg) => {
                    write_err(err_buf, err_cap, &msg);
                    return ptr::null_mut();
                }
            };
        let fn_save_state =
            match get_optional_typed_func::<(u32, u32, u32), i32>(&instance, &store, "kfsw_save_state") {
                Ok(f) => f,
                Err(msg) => {
                    write_err(err_buf, err_cap, &msg);
                    return ptr::null_mut();
                }
            };
        let fn_load_state =
            match get_optional_typed_func::<(u32, u32, u32), i32>(&instance, &store, "kfsw_load_state") {
                Ok(f) => f,
                Err(msg) => {
                    write_err(err_buf, err_cap, &msg);
                    return ptr::null_mut();
                }
            };

        if let Err(e) = store.set_fuel(INIT_FUEL_BUDGET) {
            write_err(err_buf, err_cap, &format!("failed to set abi_version fuel: {e}"));
            return ptr::null_mut();
        }
        let guest_abi = match fn_abi_version.call(&mut store, ()) {
            Ok(v) => v,
            Err(e) => {
                write_err(err_buf, err_cap, &format!("kfsw_abi_version trapped: {e}"));
                return ptr::null_mut();
            }
        };
        if (guest_abi & ABI_VERSION_MAJOR_MASK) != (ABI_VERSION_CURRENT & ABI_VERSION_MAJOR_MASK) {
            write_err(
                err_buf,
                err_cap,
                &format!(
                    "incompatible guest ABI version: expected major 0x{:08x}, got 0x{guest_abi:08x}",
                    ABI_VERSION_CURRENT & ABI_VERSION_MAJOR_MASK
                ),
            );
            return ptr::null_mut();
        }
        store.data_mut().ready = true;

        let mut allocated = [(0u32, 0u32); 3];
        let tlm_ptr = match alloc_checked(&mut store, &memory, &fn_alloc, TLM_SIZE, 8, "tlm_ptr", &[]) {
            Ok(p) => p,
            Err(msg) => {
                write_err(err_buf, err_cap, &msg);
                return ptr::null_mut();
            }
        };
        allocated[0] = (tlm_ptr, TLM_SIZE);

        let cmd_ptr = match alloc_checked(
            &mut store,
            &memory,
            &fn_alloc,
            CMD_SIZE,
            8,
            "cmd_ptr",
            &allocated[..1],
        ) {
            Ok(p) => p,
            Err(msg) => {
                write_err(err_buf, err_cap, &msg);
                return ptr::null_mut();
            }
        };
        allocated[1] = (cmd_ptr, CMD_SIZE);

        let schema_ptr = match alloc_checked(
            &mut store,
            &memory,
            &fn_alloc,
            SCHEMA_SLOT_SIZE,
            8,
            "schema_ptr",
            &allocated[..2],
        ) {
            Ok(p) => p,
            Err(msg) => {
                write_err(err_buf, err_cap, &msg);
                return ptr::null_mut();
            }
        };
        allocated[2] = (schema_ptr, SCHEMA_SLOT_SIZE);

        let scratch_ptr = match alloc_checked(
            &mut store,
            &memory,
            &fn_alloc,
            SCRATCH_SIZE,
            8,
            "scratch_ptr",
            &allocated,
        ) {
            Ok(p) => p,
            Err(msg) => {
                write_err(err_buf, err_cap, &msg);
                return ptr::null_mut();
            }
        };

        Box::into_raw(Box::new(KwasmInstance {
            in_call: AtomicBool::new(false),
            poisoned: AtomicBool::new(false),
            inner: UnsafeCell::new(KwasmInstanceInner {
                store,
                memory,
                tlm_ptr,
                cmd_ptr,
                schema_ptr,
                scratch_ptr,
                fn_init,
                fn_tick,
                fn_on_command,
                fn_get_command_manifest,
                fn_on_abort,
                fn_save_state,
                fn_load_state,
            }),
        }))
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_instance_free(inst: *mut KwasmInstance) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !inst.is_null() {
            // SAFETY: `inst` was created by `Box::into_raw` in `kwasm_instance_new`.
            drop(unsafe { Box::from_raw(inst) });
        }
    }));
}

// -----------------------------------------------------------------------------
// 50 Hz Hot Path
// -----------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn kwasm_tick(
    inst: *mut KwasmInstance,
    tlm: *const TelemetryFrame,
    cmd: *mut ControlCommand,
    fuel_budget: u64,
    out_fuel_consumed: *mut u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        write_fuel_out(out_fuel_consumed, 0);
        if inst.is_null() || tlm.is_null() || cmd.is_null() {
            if !cmd.is_null() {
                zero_control_command(cmd);
            }
            write_err(err_buf, err_cap, "inst, tlm, or cmd pointer is null");
            return ERR_INVALID_ARG;
        }
        // Reject identical or overlapping `tlm` and `cmd` buffers before zeroing `cmd`.
        let tlm_addr = tlm as usize;
        let cmd_addr = cmd as usize;
        let Some(tlm_end) = tlm_addr.checked_add(size_of::<TelemetryFrame>()) else {
            write_err(err_buf, err_cap, "tlm pointer range overflows address space");
            return ERR_INVALID_ARG;
        };
        let Some(cmd_end) = cmd_addr.checked_add(size_of::<ControlCommand>()) else {
            write_err(err_buf, err_cap, "cmd pointer range overflows address space");
            return ERR_INVALID_ARG;
        };
        if cmd_addr < tlm_end && tlm_addr < cmd_end {
            write_err(err_buf, err_cap, "tlm and cmd buffers must not overlap");
            return ERR_INVALID_ARG;
        }
        // Fail-safe zero before any validation failure or trap.
        zero_control_command(cmd);

        // SAFETY: `tlm` was validated non-null and caller guarantees validity.
        let tlm_struct_size = unsafe { (*tlm).struct_size };
        if tlm_struct_size != TLM_SIZE {
            write_err(err_buf, err_cap, "TelemetryFrame.struct_size mismatch");
            return ERR_INVALID_ARG;
        }

        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };

        // Write TelemetryFrame and zero-initialized ControlCommand (with struct_size = 112)
        // directly into live linear memory.
        {
            let data = inner.memory.data_mut(&mut inner.store);
            let tlm_start = inner.tlm_ptr as usize;
            let Some(tlm_end) = tlm_start.checked_add(TLM_SIZE as usize) else {
                return ERR_INTERNAL;
            };
            let Some(tlm_dst) = data.get_mut(tlm_start..tlm_end) else {
                write_err(err_buf, err_cap, "tlm_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            // SAFETY: `tlm` is valid for `TLM_SIZE` bytes and does not alias guest memory.
            let tlm_src = unsafe { slice::from_raw_parts(tlm.cast::<u8>(), TLM_SIZE as usize) };
            tlm_dst.copy_from_slice(tlm_src);

            let cmd_start = inner.cmd_ptr as usize;
            let Some(cmd_end) = cmd_start.checked_add(CMD_SIZE as usize) else {
                return ERR_INTERNAL;
            };
            let Some(cmd_dst) = data.get_mut(cmd_start..cmd_end) else {
                write_err(err_buf, err_cap, "cmd_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            cmd_dst.fill(0);
            cmd_dst[..4].copy_from_slice(&CMD_SIZE.to_le_bytes());
        }

        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set tick fuel: {e}"));
            return ERR_INTERNAL;
        }

        let result = inner
            .fn_tick
            .call(&mut inner.store, (inner.tlm_ptr, inner.cmd_ptr));
        write_fuel_out(out_fuel_consumed, fuel_used(&inner.store, fuel_budget));

        match result {
            Ok(status) if status >= 0 => {
                let Some(cmd_src) =
                    guest_slice(&inner.memory, &inner.store, inner.cmd_ptr, CMD_SIZE as usize)
                else {
                    write_err(err_buf, err_cap, "cmd_ptr out of linear memory bounds");
                    return ERR_INTERNAL;
                };
                // SAFETY: `cmd` is valid for `CMD_SIZE` bytes and does not alias guest memory.
                let cmd_dst =
                    unsafe { slice::from_raw_parts_mut(cmd.cast::<u8>(), CMD_SIZE as usize) };
                cmd_dst.copy_from_slice(cmd_src);
                unsafe {
                    (*cmd).struct_size = CMD_SIZE;
                    (*cmd)._pad0 = 0;
                }
                KWASM_OK
            }
            Ok(status) => sanitize_guest_status(status, "kfsw_tick", err_buf, err_cap),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_tick trapped: {e}"));
                code
            }
        }
    })
}

// -----------------------------------------------------------------------------
// Lifecycle, Commands & State Persistence
// -----------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn kwasm_init(
    inst: *mut KwasmInstance,
    fuel_budget: u64,
    out_fuel_consumed: *mut u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        write_fuel_out(out_fuel_consumed, 0);
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set init fuel: {e}"));
            return ERR_INTERNAL;
        }
        let result = inner.fn_init.call(&mut inner.store, ());
        write_fuel_out(out_fuel_consumed, fuel_used(&inner.store, fuel_budget));
        match result {
            Ok(status) => sanitize_guest_status(status, "kfsw_init", err_buf, err_cap),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_init trapped: {e}"));
                code
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_get_command_manifest(
    inst: *mut KwasmInstance,
    out_buf: *mut u8,
    out_cap: usize,
    fuel_budget: u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        if out_cap > 0 && out_buf.is_null() {
            write_err(err_buf, err_cap, "out_buf pointer is null with non-zero capacity");
            return ERR_INVALID_ARG;
        }
        if out_cap > isize::MAX as usize {
            write_err(err_buf, err_cap, "out_cap exceeds isize::MAX");
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        let Some(func) = inner.fn_get_command_manifest.as_ref() else {
            return KWASM_MISSING_EXPORT;
        };
        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set manifest fuel: {e}"));
            return ERR_INTERNAL;
        }
        let effective_cap = out_cap.min(SCRATCH_SIZE as usize) as u32;
        match func.call(&mut inner.store, (inner.scratch_ptr, effective_cap)) {
            Ok(n) => copy_guest_output(
                &inner.memory,
                &inner.store,
                inner.scratch_ptr,
                n,
                effective_cap,
                out_buf,
                "kfsw_get_command_manifest",
                err_buf,
                err_cap,
            ),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_get_command_manifest trapped: {e}"));
                code
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_on_command(
    inst: *mut KwasmInstance,
    cmd: *const u8,
    cmd_len: usize,
    resp_buf: *mut u8,
    resp_cap: usize,
    fuel_budget: u64,
    out_fuel_consumed: *mut u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        write_fuel_out(out_fuel_consumed, 0);
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        if cmd_len > 0 && cmd.is_null() {
            write_err(err_buf, err_cap, "cmd pointer is null with non-zero length");
            return ERR_INVALID_ARG;
        }
        if cmd_len > CMD_INPUT_MAX as usize {
            write_err(
                err_buf,
                err_cap,
                &format!("command length {cmd_len} exceeds max {CMD_INPUT_MAX}"),
            );
            return ERR_INVALID_ARG;
        }
        if resp_cap > 0 && resp_buf.is_null() {
            write_err(err_buf, err_cap, "resp_buf pointer is null with non-zero capacity");
            return ERR_INVALID_ARG;
        }
        if resp_cap > isize::MAX as usize {
            write_err(err_buf, err_cap, "resp_cap exceeds isize::MAX");
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        let Some(func) = inner.fn_on_command.as_ref() else {
            return KWASM_MISSING_EXPORT;
        };

        if cmd_len > 0 {
            let Some(dst) = guest_slice_mut(&inner.memory, &mut inner.store, inner.scratch_ptr, cmd_len)
            else {
                write_err(err_buf, err_cap, "scratch_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            // SAFETY: `cmd` is valid for `cmd_len` bytes.
            let src = unsafe { slice::from_raw_parts(cmd, cmd_len) };
            dst.copy_from_slice(src);
        }

        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set command fuel: {e}"));
            return ERR_INTERNAL;
        }
        let resp_ptr = inner.scratch_ptr + CMD_INPUT_MAX;
        let effective_cap = resp_cap.min((SCRATCH_SIZE - CMD_INPUT_MAX) as usize) as u32;
        let result = func.call(
            &mut inner.store,
            (inner.scratch_ptr, cmd_len as u32, resp_ptr, effective_cap),
        );
        write_fuel_out(out_fuel_consumed, fuel_used(&inner.store, fuel_budget));

        match result {
            Ok(n) => copy_guest_output(
                &inner.memory,
                &inner.store,
                resp_ptr,
                n,
                effective_cap,
                resp_buf,
                "kfsw_on_command",
                err_buf,
                err_cap,
            ),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_on_command trapped: {e}"));
                code
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_on_abort(
    inst: *mut KwasmInstance,
    reason: *const u8,
    reason_len: usize,
    fuel_budget: u64,
    out_fuel_consumed: *mut u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        write_fuel_out(out_fuel_consumed, 0);
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        if reason_len > 0 && reason.is_null() {
            write_err(err_buf, err_cap, "reason pointer is null with non-zero length");
            return ERR_INVALID_ARG;
        }
        if reason_len > SCRATCH_SIZE as usize {
            write_err(
                err_buf,
                err_cap,
                &format!("abort reason length {reason_len} exceeds max {SCRATCH_SIZE}"),
            );
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        let Some(func) = inner.fn_on_abort.as_ref() else {
            return KWASM_MISSING_EXPORT;
        };

        if reason_len > 0 {
            let Some(dst) =
                guest_slice_mut(&inner.memory, &mut inner.store, inner.scratch_ptr, reason_len)
            else {
                write_err(err_buf, err_cap, "scratch_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            // SAFETY: `reason` is valid for `reason_len` bytes.
            let src = unsafe { slice::from_raw_parts(reason, reason_len) };
            dst.copy_from_slice(src);
        }

        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set abort fuel: {e}"));
            return ERR_INTERNAL;
        }
        let result = func.call(&mut inner.store, (inner.scratch_ptr, reason_len as u32));
        write_fuel_out(out_fuel_consumed, fuel_used(&inner.store, fuel_budget));

        match result {
            Ok(code) => sanitize_guest_status(code, "kfsw_on_abort", err_buf, err_cap),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_on_abort trapped: {e}"));
                code
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_save_state(
    inst: *mut KwasmInstance,
    out_buf: *mut u8,
    out_cap: usize,
    out_schema_ver: *mut u32,
    fuel_budget: u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        if !out_schema_ver.is_null() {
            let ver_addr = out_schema_ver as usize;
            let Some(ver_end) = ver_addr.checked_add(size_of::<u32>()) else {
                write_err(
                    err_buf,
                    err_cap,
                    "out_schema_ver pointer range overflows address space",
                );
                return ERR_INVALID_ARG;
            };
            if out_cap > 0 && !out_buf.is_null() && out_cap <= isize::MAX as usize {
                let buf_addr = out_buf as usize;
                let Some(buf_end) = buf_addr.checked_add(out_cap) else {
                    write_err(err_buf, err_cap, "out_buf pointer range overflows address space");
                    return ERR_INVALID_ARG;
                };
                if buf_addr < ver_end && ver_addr < buf_end {
                    write_err(
                        err_buf,
                        err_cap,
                        "out_buf and out_schema_ver buffers must not overlap",
                    );
                    return ERR_INVALID_ARG;
                }
            }
            // SAFETY: caller guarantees valid writable pointer when non-null.
            unsafe {
                *out_schema_ver = 0;
            }
        }
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        if out_cap > 0 && out_buf.is_null() {
            write_err(err_buf, err_cap, "out_buf pointer is null with non-zero capacity");
            return ERR_INVALID_ARG;
        }
        if out_cap > isize::MAX as usize {
            write_err(err_buf, err_cap, "out_cap exceeds isize::MAX");
            return ERR_INVALID_ARG;
        }
        if out_cap > 0 && (out_buf as usize).checked_add(out_cap).is_none() {
            write_err(err_buf, err_cap, "out_buf pointer range overflows address space");
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        let Some(func) = inner.fn_save_state.as_ref() else {
            return KWASM_MISSING_EXPORT;
        };

        // Zero schema version slot before guest call.
        {
            let Some(slot) = guest_slice_mut(&inner.memory, &mut inner.store, inner.schema_ptr, 4)
            else {
                write_err(err_buf, err_cap, "schema_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            slot.fill(0);
        }

        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set save_state fuel: {e}"));
            return ERR_INTERNAL;
        }
        let effective_cap = out_cap.min(SCRATCH_SIZE as usize) as u32;
        match func.call(
            &mut inner.store,
            (inner.scratch_ptr, effective_cap, inner.schema_ptr),
        ) {
            Ok(n) => {
                let status = copy_guest_output(
                    &inner.memory,
                    &inner.store,
                    inner.scratch_ptr,
                    n,
                    effective_cap,
                    out_buf,
                    "kfsw_save_state",
                    err_buf,
                    err_cap,
                );
                if status >= 0 && !out_schema_ver.is_null() {
                    let Some(slot) = guest_slice(&inner.memory, &inner.store, inner.schema_ptr, 4)
                    else {
                        write_err(err_buf, err_cap, "schema_ptr out of linear memory bounds");
                        return ERR_INTERNAL;
                    };
                    let mut bytes = [0u8; 4];
                    bytes.copy_from_slice(slot);
                    // SAFETY: caller guarantees valid writable pointer when non-null.
                    unsafe {
                        *out_schema_ver = u32::from_le_bytes(bytes);
                    }
                }
                status
            }
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_save_state trapped: {e}"));
                code
            }
        }
    })
}

#[no_mangle]
pub unsafe extern "C" fn kwasm_load_state(
    inst: *mut KwasmInstance,
    buf: *const u8,
    len: usize,
    schema_ver: u32,
    fuel_budget: u64,
    err_buf: *mut c_char,
    err_cap: usize,
) -> i32 {
    catch_ffi_i32(err_buf, err_cap, || {
        clear_err(err_buf, err_cap);
        if inst.is_null() {
            write_err(err_buf, err_cap, "inst pointer is null");
            return ERR_INVALID_ARG;
        }
        if len > 0 && buf.is_null() {
            write_err(err_buf, err_cap, "buf pointer is null with non-zero length");
            return ERR_INVALID_ARG;
        }
        if len > SCRATCH_SIZE as usize {
            write_err(
                err_buf,
                err_cap,
                &format!("state payload length {len} exceeds max {SCRATCH_SIZE}"),
            );
            return ERR_INVALID_ARG;
        }
        let (_guard, inner) = match try_enter_instance(inst, err_buf, err_cap) {
            Ok(v) => v,
            Err(code) => return code,
        };
        let Some(func) = inner.fn_load_state.as_ref() else {
            return KWASM_MISSING_EXPORT;
        };

        if len > 0 {
            let Some(dst) = guest_slice_mut(&inner.memory, &mut inner.store, inner.scratch_ptr, len)
            else {
                write_err(err_buf, err_cap, "scratch_ptr out of linear memory bounds");
                return ERR_INTERNAL;
            };
            // SAFETY: `buf` is valid for `len` bytes.
            let src = unsafe { slice::from_raw_parts(buf, len) };
            dst.copy_from_slice(src);
        }

        if let Err(e) = inner.store.set_fuel(fuel_budget) {
            write_err(err_buf, err_cap, &format!("failed to set load_state fuel: {e}"));
            return ERR_INTERNAL;
        }
        match func.call(&mut inner.store, (inner.scratch_ptr, len as u32, schema_ver)) {
            Ok(status) => sanitize_guest_status(status, "kfsw_load_state", err_buf, err_cap),
            Err(e) => {
                let code = map_wasmi_error(&e);
                write_err(err_buf, err_cap, &format!("kfsw_load_state trapped: {e}"));
                code
            }
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use abi::{
        BodyInfo, GuiEvent, OrbitPatchInfo, PartInfo, Quatd, Vec3d, VesselBounds,
        ERR_PERMISSION_DENIED,
    };
    use core::mem::{align_of, offset_of};
    use std::ffi::CStr;

    fn err_to_string(buf: &[c_char]) -> String {
        // SAFETY: `write_err`/`clear_err` always null-terminate `buf`.
        unsafe { CStr::from_ptr(buf.as_ptr()).to_string_lossy().into_owned() }
    }

    fn default_callbacks(dispatch: imports::DispatchFn) -> KwasmHostCallbacks {
        KwasmHostCallbacks {
            struct_size: size_of::<KwasmHostCallbacks>() as u32,
            _pad0: 0,
            dispatch: Some(dispatch),
        }
    }

    unsafe extern "C" fn noop_dispatch(
        _caller: *mut KwasmCaller,
        _user_data: *mut c_void,
        _import_id: u32,
        _args: *const u64,
        _arg_count: u32,
    ) -> i64 {
        0
    }

    /// Minimal bump-allocator preamble in WAT starting at offset 1024.
    const ALLOC_WAT: &str = r#"
        (global $heap (mut i32) (i32.const 1024))
        (func (export "kfsw_alloc") (param $size i32) (param $align i32) (result i32)
            (local $aligned i32)
            (local $mask i32)
            (local $end i32)
            (local $need_bytes i32)
            (local $cur_bytes i32)
            (local $add_pages i32)
            (local.set $mask (i32.sub (local.get $align) (i32.const 1)))
            (local.set $aligned
                (i32.and
                    (i32.add (global.get $heap) (local.get $mask))
                    (i32.xor (local.get $mask) (i32.const -1))))
            (local.set $end (i32.add (local.get $aligned) (local.get $size)))
            (local.set $cur_bytes (i32.mul (memory.size) (i32.const 65536)))
            (if (i32.gt_u (local.get $end) (local.get $cur_bytes))
                (then
                    (local.set $need_bytes (i32.sub (local.get $end) (local.get $cur_bytes)))
                    (local.set $add_pages
                        (i32.div_u
                            (i32.add (local.get $need_bytes) (i32.const 65535))
                            (i32.const 65536)))
                    (if (i32.eq (memory.grow (local.get $add_pages)) (i32.const -1))
                        (then (return (i32.const 0))))))
            (global.set $heap (local.get $end))
            (local.get $aligned)
        )
        (func (export "kfsw_free") (param i32) (param i32) (param i32))
    "#;

    struct TestEnv {
        engine: *mut KwasmEngine,
        module: *mut KwasmModule,
        inst: *mut KwasmInstance,
    }

    impl TestEnv {
        fn new(wat_src: &str, dispatch: imports::DispatchFn, user_data: *mut c_void) -> Result<Self, String> {
            let wasm = wat::parse_str(wat_src).map_err(|e| format!("wat error: {e}"))?;
            let engine = kwasm_engine_new();
            assert!(!engine.is_null());
            let mut err = [0 as c_char; 512];
            let module = unsafe {
                kwasm_module_compile(engine, wasm.as_ptr(), wasm.len(), err.as_mut_ptr(), err.len())
            };
            if module.is_null() {
                unsafe { kwasm_engine_free(engine) };
                return Err(err_to_string(&err));
            }
            let cb = default_callbacks(dispatch);
            let inst = unsafe {
                kwasm_instance_new(
                    engine,
                    module,
                    &cb,
                    user_data,
                    0,
                    err.as_mut_ptr(),
                    err.len(),
                )
            };
            if inst.is_null() {
                unsafe {
                    kwasm_module_free(module);
                    kwasm_engine_free(engine);
                }
                return Err(err_to_string(&err));
            }
            Ok(Self {
                engine,
                module,
                inst,
            })
        }
    }

    impl Drop for TestEnv {
        fn drop(&mut self) {
            unsafe {
                kwasm_instance_free(self.inst);
                kwasm_module_free(self.module);
                kwasm_engine_free(self.engine);
            }
        }
    }

    #[test]
    fn abi_struct_sizes_alignments_and_offsets() {
        assert_eq!(size_of::<Vec3d>(), 24);
        assert_eq!(align_of::<Vec3d>(), 8);
        assert_eq!(offset_of!(Vec3d, x), 0);
        assert_eq!(offset_of!(Vec3d, y), 8);
        assert_eq!(offset_of!(Vec3d, z), 16);

        assert_eq!(size_of::<Quatd>(), 32);
        assert_eq!(align_of::<Quatd>(), 8);
        assert_eq!(offset_of!(Quatd, x), 0);
        assert_eq!(offset_of!(Quatd, y), 8);
        assert_eq!(offset_of!(Quatd, z), 16);
        assert_eq!(offset_of!(Quatd, w), 24);

        assert_eq!(size_of::<TelemetryFrame>(), 416);
        assert_eq!(align_of::<TelemetryFrame>(), 8);
        assert_eq!(offset_of!(TelemetryFrame, struct_size), 0);
        assert_eq!(offset_of!(TelemetryFrame, tick_count), 4);
        assert_eq!(offset_of!(TelemetryFrame, ut), 8);
        assert_eq!(offset_of!(TelemetryFrame, met), 16);
        assert_eq!(offset_of!(TelemetryFrame, dt), 24);
        assert_eq!(offset_of!(TelemetryFrame, pos_eci), 32);
        assert_eq!(offset_of!(TelemetryFrame, vel_eci), 56);
        assert_eq!(offset_of!(TelemetryFrame, vel_srf), 80);
        assert_eq!(offset_of!(TelemetryFrame, attitude_eci), 104);
        assert_eq!(offset_of!(TelemetryFrame, ang_vel_body), 136);
        assert_eq!(offset_of!(TelemetryFrame, altitude_asl), 160);
        assert_eq!(offset_of!(TelemetryFrame, altitude_radar), 168);
        assert_eq!(offset_of!(TelemetryFrame, latitude), 176);
        assert_eq!(offset_of!(TelemetryFrame, longitude), 184);
        assert_eq!(offset_of!(TelemetryFrame, apoapsis), 192);
        assert_eq!(offset_of!(TelemetryFrame, periapsis), 200);
        assert_eq!(offset_of!(TelemetryFrame, time_to_ap), 208);
        assert_eq!(offset_of!(TelemetryFrame, time_to_pe), 216);
        assert_eq!(offset_of!(TelemetryFrame, inclination), 224);
        assert_eq!(offset_of!(TelemetryFrame, eccentricity), 232);
        assert_eq!(offset_of!(TelemetryFrame, semi_major_axis), 240);
        assert_eq!(offset_of!(TelemetryFrame, lan), 248);
        assert_eq!(offset_of!(TelemetryFrame, arg_pe), 256);
        assert_eq!(offset_of!(TelemetryFrame, true_anomaly), 264);
        assert_eq!(offset_of!(TelemetryFrame, mass), 272);
        assert_eq!(offset_of!(TelemetryFrame, max_thrust), 280);
        assert_eq!(offset_of!(TelemetryFrame, current_thrust), 288);
        assert_eq!(offset_of!(TelemetryFrame, isp), 296);
        assert_eq!(offset_of!(TelemetryFrame, dynamic_pressure), 304);
        assert_eq!(offset_of!(TelemetryFrame, static_pressure), 312);
        assert_eq!(offset_of!(TelemetryFrame, atm_density), 320);
        assert_eq!(offset_of!(TelemetryFrame, mach), 328);
        assert_eq!(offset_of!(TelemetryFrame, body_mu), 336);
        assert_eq!(offset_of!(TelemetryFrame, body_radius), 344);
        assert_eq!(offset_of!(TelemetryFrame, electric_charge), 352);
        assert_eq!(offset_of!(TelemetryFrame, electric_charge_max), 360);
        assert_eq!(offset_of!(TelemetryFrame, commnet_signal), 368);
        assert_eq!(offset_of!(TelemetryFrame, main_body_id), 376);
        assert_eq!(offset_of!(TelemetryFrame, target_type), 380);
        assert_eq!(offset_of!(TelemetryFrame, body_rot_angle), 384);
        assert_eq!(offset_of!(TelemetryFrame, current_stage), 392);
        assert_eq!(offset_of!(TelemetryFrame, situation), 396);
        assert_eq!(offset_of!(TelemetryFrame, flags), 400);
        assert_eq!(offset_of!(TelemetryFrame, action_groups), 404);
        assert_eq!(offset_of!(TelemetryFrame, steering_error_rad), 408);

        assert_eq!(size_of::<ControlCommand>(), 112);
        assert_eq!(align_of::<ControlCommand>(), 8);
        assert_eq!(offset_of!(ControlCommand, struct_size), 0);
        assert_eq!(offset_of!(ControlCommand, mode_flags), 4);
        assert_eq!(offset_of!(ControlCommand, pitch), 8);
        assert_eq!(offset_of!(ControlCommand, yaw), 12);
        assert_eq!(offset_of!(ControlCommand, roll), 16);
        assert_eq!(offset_of!(ControlCommand, throttle), 20);
        assert_eq!(offset_of!(ControlCommand, translate_x), 24);
        assert_eq!(offset_of!(ControlCommand, translate_y), 28);
        assert_eq!(offset_of!(ControlCommand, translate_z), 32);
        assert_eq!(offset_of!(ControlCommand, wheel_throttle), 36);
        assert_eq!(offset_of!(ControlCommand, wheel_steer), 40);
        assert_eq!(offset_of!(ControlCommand, discrete_triggers), 44);
        assert_eq!(offset_of!(ControlCommand, toggle_mask), 48);
        assert_eq!(offset_of!(ControlCommand, toggle_values), 52);
        assert_eq!(offset_of!(ControlCommand, custom_ag_mask), 56);
        assert_eq!(offset_of!(ControlCommand, custom_ag_values), 60);
        assert_eq!(offset_of!(ControlCommand, cooked_target_eci), 64);
        assert_eq!(offset_of!(ControlCommand, cooked_max_stopping_time), 96);
        assert_eq!(offset_of!(ControlCommand, cooked_flags), 100);
        assert_eq!(offset_of!(ControlCommand, sas_mode), 104);
        assert_eq!(offset_of!(ControlCommand, _pad0), 108);

        assert_eq!(size_of::<PartInfo>(), 56);
        assert_eq!(align_of::<PartInfo>(), 8);
        assert_eq!(offset_of!(PartInfo, mass_kg), 0);
        assert_eq!(offset_of!(PartInfo, dry_mass_kg), 8);
        assert_eq!(offset_of!(PartInfo, temp_k), 16);
        assert_eq!(offset_of!(PartInfo, max_temp_k), 24);
        assert_eq!(offset_of!(PartInfo, flight_id), 32);
        assert_eq!(offset_of!(PartInfo, stage), 40);
        assert_eq!(offset_of!(PartInfo, decouple_stage), 44);
        assert_eq!(offset_of!(PartInfo, flags), 48);
        assert_eq!(offset_of!(PartInfo, _pad0), 52);

        assert_eq!(size_of::<BodyInfo>(), 56);
        assert_eq!(align_of::<BodyInfo>(), 8);
        assert_eq!(offset_of!(BodyInfo, mu), 0);
        assert_eq!(offset_of!(BodyInfo, radius_m), 8);
        assert_eq!(offset_of!(BodyInfo, atm_height_m), 16);
        assert_eq!(offset_of!(BodyInfo, rotation_period_s), 24);
        assert_eq!(offset_of!(BodyInfo, soi_radius_m), 32);
        assert_eq!(offset_of!(BodyInfo, body_id), 40);
        assert_eq!(offset_of!(BodyInfo, parent_body_id), 44);
        assert_eq!(offset_of!(BodyInfo, flags), 48);
        assert_eq!(offset_of!(BodyInfo, _pad0), 52);

        assert_eq!(size_of::<OrbitPatchInfo>(), 88);
        assert_eq!(align_of::<OrbitPatchInfo>(), 8);
        assert_eq!(offset_of!(OrbitPatchInfo, apoapsis_m), 0);
        assert_eq!(offset_of!(OrbitPatchInfo, periapsis_m), 8);
        assert_eq!(offset_of!(OrbitPatchInfo, semi_major_axis_m), 16);
        assert_eq!(offset_of!(OrbitPatchInfo, eccentricity), 24);
        assert_eq!(offset_of!(OrbitPatchInfo, inclination_rad), 32);
        assert_eq!(offset_of!(OrbitPatchInfo, lan_rad), 40);
        assert_eq!(offset_of!(OrbitPatchInfo, arg_pe_rad), 48);
        assert_eq!(offset_of!(OrbitPatchInfo, start_ut), 56);
        assert_eq!(offset_of!(OrbitPatchInfo, end_ut), 64);
        assert_eq!(offset_of!(OrbitPatchInfo, body_id), 72);
        assert_eq!(offset_of!(OrbitPatchInfo, end_transition), 76);
        assert_eq!(offset_of!(OrbitPatchInfo, _reserved), 80);

        assert_eq!(size_of::<VesselBounds>(), 48);
        assert_eq!(align_of::<VesselBounds>(), 8);
        assert_eq!(offset_of!(VesselBounds, min_frd), 0);
        assert_eq!(offset_of!(VesselBounds, max_frd), 24);

        assert_eq!(size_of::<GuiEvent>(), 24);
        assert_eq!(align_of::<GuiEvent>(), 8);
        assert_eq!(offset_of!(GuiEvent, widget_h), 0);
        assert_eq!(offset_of!(GuiEvent, value_f64), 8);
        assert_eq!(offset_of!(GuiEvent, event_type), 16);
        assert_eq!(offset_of!(GuiEvent, text_len), 20);

        #[cfg(target_pointer_width = "64")]
        {
            assert_eq!(size_of::<KwasmHostCallbacks>(), 16);
            assert_eq!(align_of::<KwasmHostCallbacks>(), 8);
            assert_eq!(offset_of!(KwasmHostCallbacks, struct_size), 0);
            assert_eq!(offset_of!(KwasmHostCallbacks, _pad0), 4);
            assert_eq!(offset_of!(KwasmHostCallbacks, dispatch), 8);
        }
    }

    #[test]
    fn happy_path_init_tick_host_log_mem_rw_and_fuel() {
        struct LogCapture {
            logs: Vec<(u32, String)>,
            saw_zero_len_ok: bool,
        }

        unsafe extern "C" fn capture_dispatch(
            caller: *mut KwasmCaller,
            user_data: *mut c_void,
            import_id: u32,
            args: *const u64,
            arg_count: u32,
        ) -> i64 {
            let cap = &mut *user_data.cast::<LogCapture>();
            let slice = slice::from_raw_parts(args, arg_count as usize);
            match import_id {
                imports::HOST_LOG => {
                    let level = slice[0] as u32;
                    let ptr = slice[1] as u32;
                    let len = slice[2] as usize;
                    let mut buf = vec![0u8; len];
                    assert_eq!(kwasm_caller_mem_read(caller, ptr, buf.as_mut_ptr(), len), KWASM_OK);
                    // Zero-length read/write with null pointers must succeed.
                    assert_eq!(kwasm_caller_mem_read(caller, ptr, ptr::null_mut(), 0), KWASM_OK);
                    assert_eq!(kwasm_caller_mem_write(caller, ptr, ptr::null(), 0), KWASM_OK);
                    cap.saw_zero_len_ok = true;
                    cap.logs.push((level, String::from_utf8(buf).unwrap()));
                    // Overwrite guest message byte 'H' -> 'X' to verify caller_mem_write.
                    let patch = b"OK!";
                    assert_eq!(kwasm_caller_mem_write(caller, 64, patch.as_ptr(), patch.len()), KWASM_OK);
                    // Out-of-bounds read must fail safely without trapping.
                    let mut oob = [0u8; 8];
                    assert_eq!(
                        kwasm_caller_mem_read(caller, u32::MAX - 2, oob.as_mut_ptr(), oob.len()),
                        ERR_INVALID_ARG
                    );
                    42
                }
                _ => -7,
            }
        }

        let wat = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (import "env" "host_fuel_remaining" (func $fuel_rem (result i64)))
                (memory (export "memory") 6)
                (data (i32.const 16) "Hello kFSW")
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32)
                    (drop (call $host_log (i32.const 2) (i32.const 16) (i32.const 10)))
                    (i32.const 0)
                )
                (func (export "kfsw_tick") (param $tlm i32) (param $cmd i32) (result i32)
                    (local $rem i64)
                    ;; Read altitude_asl (offset 160) and compute throttle = 0.75 if > 100.0
                    (if (f64.gt (f64.load (i32.add (local.get $tlm) (i32.const 160))) (f64.const 100.0))
                        (then
                            (f32.store (i32.add (local.get $cmd) (i32.const 20)) (f32.const 0.75))
                            (i32.store (i32.add (local.get $cmd) (i32.const 4)) (i32.const 4))))
                    ;; Write host_fuel_remaining() into cooked_target_eci.x (offset 64) for assertion
                    (local.set $rem (call $fuel_rem))
                    (f64.store (i32.add (local.get $cmd) (i32.const 64)) (f64.convert_i64_u (local.get $rem)))
                    ;; Verify host_log wrote "OK!" at offset 64 by checking first byte == 'O' (79)
                    (i32.store (i32.add (local.get $cmd) (i32.const 104)) (i32.load8_u (i32.const 64)))
                    (i32.const 0)
                )
            )"#
        );

        let mut capture = LogCapture {
            logs: Vec::new(),
            saw_zero_len_ok: false,
        };
        let env = TestEnv::new(&wat, capture_dispatch, (&mut capture as *mut LogCapture).cast()).unwrap();

        let mut fuel_init = 0u64;
        let mut err = [0 as c_char; 256];
        assert_eq!(
            unsafe { kwasm_init(env.inst, 100_000, &mut fuel_init, err.as_mut_ptr(), err.len()) },
            KWASM_OK
        );
        assert!(fuel_init > 0 && fuel_init < 100_000);
        assert_eq!(capture.logs, vec![(2, "Hello kFSW".to_string())]);
        assert!(capture.saw_zero_len_ok);

        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            altitude_asl: 250.5,
            ..Default::default()
        };
        let mut cmd = ControlCommand {
            throttle: 999.0,
            ..Default::default()
        };
        let mut fuel_tick = 0u64;
        assert_eq!(
            unsafe {
                kwasm_tick(
                    env.inst,
                    &tlm,
                    &mut cmd,
                    100_000,
                    &mut fuel_tick,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_OK
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.mode_flags, 4);
        assert_eq!(cmd.throttle, 0.75);
        assert_eq!(cmd.sas_mode, b'O' as u32);
        assert!(cmd.cooked_target_eci.x > 0.0 && cmd.cooked_target_eci.x < 100_000.0);
        assert!(fuel_tick > 0 && fuel_tick < 100_000);
        assert_eq!(err_to_string(&err), "");
    }

    #[test]
    fn infinite_loop_out_of_fuel_and_failsafe_zeroing() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param $tlm i32) (param $cmd i32) (result i32)
                    (f32.store (i32.add (local.get $cmd) (i32.const 20)) (f32.const 1.0))
                    (i32.store (i32.add (local.get $cmd) (i32.const 4)) (i32.const 4))
                    (loop $inf
                        (br $inf))
                    (i32.const 0)
                )
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand {
            mode_flags: 0xFF,
            throttle: 1.0,
            pitch: 0.9,
            ..Default::default()
        };
        let mut consumed = 0u64;
        let mut err = [0 as c_char; 256];
        let budget = 5_000u64;
        let status = unsafe {
            kwasm_tick(env.inst, &tlm, &mut cmd, budget, &mut consumed, err.as_mut_ptr(), err.len())
        };
        assert_eq!(status, KWASM_OUT_OF_FUEL);
        assert!(consumed > 0 && consumed <= budget);
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.mode_flags, 0);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(cmd.pitch, 0.0);
        assert!(!err_to_string(&err).is_empty());
    }

    #[test]
    fn trap_and_negative_return_zero_control_command() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param $tlm i32) (param $cmd i32) (result i32)
                    (f32.store (i32.add (local.get $cmd) (i32.const 20)) (f32.const 1.0))
                    (i32.store (i32.add (local.get $cmd) (i32.const 4)) (i32.const 4))
                    ;; tick_count == 1 -> negative return, tick_count == 2 -> unreachable trap
                    (if (i32.eq (i32.load (i32.add (local.get $tlm) (i32.const 4))) (i32.const 1))
                        (then (return (i32.const -7))))
                    (unreachable)
                )
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let mut cmd = ControlCommand {
            throttle: 0.8,
            ..Default::default()
        };
        let mut err = [0 as c_char; 256];

        let tlm_neg = TelemetryFrame {
            struct_size: TLM_SIZE,
            tick_count: 1,
            ..Default::default()
        };
        assert_eq!(
            unsafe { kwasm_tick(env.inst, &tlm_neg, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len()) },
            -7
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.mode_flags, 0);
        assert_eq!(cmd.throttle, 0.0);

        cmd.throttle = 0.9;
        let tlm_trap = TelemetryFrame {
            struct_size: TLM_SIZE,
            tick_count: 2,
            ..Default::default()
        };
        assert_eq!(
            unsafe { kwasm_tick(env.inst, &tlm_trap, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len()) },
            KWASM_TRAP
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.mode_flags, 0);
        assert_eq!(cmd.throttle, 0.0);
        assert!(!err_to_string(&err).is_empty());
    }

    #[test]
    fn memory_grow_during_tick_and_host_callback_stays_sound() {
        unsafe extern "C" fn grow_check_dispatch(
            caller: *mut KwasmCaller,
            _user_data: *mut c_void,
            import_id: u32,
            args: *const u64,
            arg_count: u32,
        ) -> i64 {
            if import_id == imports::HOST_LOG {
                let slice = slice::from_raw_parts(args, arg_count as usize);
                let ptr = slice[1] as u32;
                let mut marker = [0u8; 4];
                assert_eq!(kwasm_caller_mem_read(caller, ptr, marker.as_mut_ptr(), 4), KWASM_OK);
                assert_eq!(&marker, b"GROW");
                assert_eq!(kwasm_caller_mem_write(caller, ptr, b"SAFE".as_ptr(), 4), KWASM_OK);
                return 0;
            }
            -1
        }

        let wat = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (memory (export "memory") 6)
                (data (i32.const 32) "GROW")
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param $tlm i32) (param $cmd i32) (result i32)
                    ;; Reset marker to "GROW" LE before each tick's grow + host round-trip.
                    (i32.store (i32.const 32) (i32.const 0x574F5247))
                    ;; Grow memory by 4 pages to force backing Vec reallocation before reading/writing.
                    (if (i32.eq (memory.grow (i32.const 4)) (i32.const -1))
                        (then (return (i32.const -9))))
                    (drop (call $host_log (i32.const 2) (i32.const 32) (i32.const 4)))
                    (if (i32.ne (i32.load (i32.const 32)) (i32.const 0x45464153)) ;; "SAFE" LE
                        (then (return (i32.const -1))))
                    (f32.store (i32.add (local.get $cmd) (i32.const 20)) (f32.const 0.5))
                    (i32.const 0)
                )
            )"#
        );
        let env = TestEnv::new(&wat, grow_check_dispatch, ptr::null_mut()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand::default();
        let mut err = [0 as c_char; 256];
        for _ in 0..3 {
            assert_eq!(
                unsafe {
                    kwasm_tick(env.inst, &tlm, &mut cmd, 200_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
                },
                KWASM_OK
            );
            assert_eq!(cmd.throttle, 0.5);
        }
    }

    #[test]
    fn memory_bomb_initial_and_dynamic_grow_rejected() {
        // Initial memory > 16 MiB (257 pages = 16.0625 MiB)
        let wat_initial = format!(
            r#"
            (module
                (memory (export "memory") 257)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let err = TestEnv::new(&wat_initial, noop_dispatch, ptr::null_mut()).err().unwrap();
        assert!(!err.is_empty());

        // Dynamic memory.grow past 16 MiB traps because trap_on_grow_failure(true) is set.
        let wat_dynamic = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32)
                    (drop (memory.grow (i32.const 260)))
                    (i32.const 0)
                )
            )"#
        );
        let env = TestEnv::new(&wat_dynamic, noop_dispatch, ptr::null_mut()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand::default();
        let mut err_buf = [0 as c_char; 256];
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, &tlm, &mut cmd, 200_000, ptr::null_mut(), err_buf.as_mut_ptr(), err_buf.len())
            },
            KWASM_TRAP
        );
    }

    #[test]
    fn abi_version_major_check() {
        let make_wat = |ver: u32| {
            format!(
                r#"
                (module
                    (memory (export "memory") 6)
                    (func (export "kfsw_abi_version") (result i32) (i32.const 0x{ver:08x}))
                    {ALLOC_WAT}
                    (func (export "kfsw_init") (result i32) (i32.const 0))
                    (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
                )"#
            )
        };
        assert!(TestEnv::new(&make_wat(0x0002_0000), noop_dispatch, ptr::null_mut()).is_err());
        assert!(TestEnv::new(&make_wat(0x0001_0005), noop_dispatch, ptr::null_mut()).is_ok());
    }

    #[test]
    fn reentrancy_guard_returns_kwasm_reentrant() {
        struct ReentryCtx {
            inst: *mut KwasmInstance,
            inner_status: i32,
        }

        unsafe extern "C" fn reenter_dispatch(
            _caller: *mut KwasmCaller,
            user_data: *mut c_void,
            import_id: u32,
            _args: *const u64,
            _arg_count: u32,
        ) -> i64 {
            if import_id == imports::HOST_LOG {
                let ctx = &mut *user_data.cast::<ReentryCtx>();
                let tlm = TelemetryFrame {
                    struct_size: TLM_SIZE,
                    ..Default::default()
                };
                let mut cmd = ControlCommand::default();
                let mut err = [0 as c_char; 256];
                ctx.inner_status = kwasm_tick(
                    ctx.inst,
                    &tlm,
                    &mut cmd,
                    10_000,
                    ptr::null_mut(),
                    err.as_mut_ptr(),
                    err.len(),
                );
            }
            0
        }

        let wat = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32)
                    (call $host_log (i32.const 2) (i32.const 0) (i32.const 0))
                )
            )"#
        );
        let mut ctx = ReentryCtx {
            inst: ptr::null_mut(),
            inner_status: 999,
        };
        let env = TestEnv::new(&wat, reenter_dispatch, (&mut ctx as *mut ReentryCtx).cast()).unwrap();
        ctx.inst = env.inst;

        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand::default();
        let mut err = [0 as c_char; 256];
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            KWASM_OK
        );
        assert_eq!(ctx.inner_status, KWASM_REENTRANT);
    }

    #[test]
    fn optional_exports_missing_return_missing_export() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let mut buf = [0u8; 64];
        let mut schema = 99u32;
        let mut err = [0 as c_char; 256];
        assert_eq!(
            unsafe {
                kwasm_get_command_manifest(
                    env.inst,
                    buf.as_mut_ptr(),
                    buf.len(),
                    10_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_MISSING_EXPORT
        );
        assert_eq!(
            unsafe {
                kwasm_on_command(
                    env.inst,
                    b"ping".as_ptr(),
                    4,
                    buf.as_mut_ptr(),
                    buf.len(),
                    10_000,
                    ptr::null_mut(),
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_MISSING_EXPORT
        );
        assert_eq!(
            unsafe {
                kwasm_on_abort(
                    env.inst,
                    b"test".as_ptr(),
                    4,
                    10_000,
                    ptr::null_mut(),
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_MISSING_EXPORT
        );
        assert_eq!(
            unsafe {
                kwasm_save_state(
                    env.inst,
                    buf.as_mut_ptr(),
                    buf.len(),
                    &mut schema,
                    10_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_MISSING_EXPORT
        );
        assert_eq!(
            unsafe {
                kwasm_load_state(
                    env.inst,
                    buf.as_ptr(),
                    4,
                    1,
                    10_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_MISSING_EXPORT
        );
    }

    #[test]
    fn command_manifest_abort_and_state_roundtrip() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (data (i32.const 128) "[{{\"name\":\"ping\"}}]")
                (global $saved_len (mut i32) (i32.const 0))
                (global $saved_ver (mut i32) (i32.const 0))
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
                (func (export "kfsw_get_command_manifest") (param $buf i32) (param $cap i32) (result i32)
                    (if (i32.lt_u (local.get $cap) (i32.const 17))
                        (then (return (i32.const -4))))
                    (memory.copy (local.get $buf) (i32.const 128) (i32.const 17))
                    (i32.const 17)
                )
                (func (export "kfsw_on_command") (param $cptr i32) (param $clen i32) (param $rptr i32) (param $rcap i32) (result i32)
                    (if (i32.lt_u (local.get $rcap) (local.get $clen))
                        (then (return (i32.const -4))))
                    (memory.copy (local.get $rptr) (local.get $cptr) (local.get $clen))
                    (local.get $clen)
                )
                (func (export "kfsw_on_abort") (param $rptr i32) (param $rlen i32) (result i32)
                    ;; Return 1 (HANDLED) if first byte is 'H', else 0 (FALLBACK)
                    (if (result i32)
                        (i32.and
                            (i32.gt_u (local.get $rlen) (i32.const 0))
                            (i32.eq (i32.load8_u (local.get $rptr)) (i32.const 72)))
                        (then (i32.const 1))
                        (else (i32.const 0)))
                )
                (func (export "kfsw_save_state") (param $bptr i32) (param $bcap i32) (param $ver_ptr i32) (result i32)
                    (if (i32.lt_u (local.get $bcap) (global.get $saved_len))
                        (then (return (i32.const -4))))
                    (i32.store (local.get $ver_ptr) (global.get $saved_ver))
                    (memory.copy (local.get $bptr) (i32.const 256) (global.get $saved_len))
                    (global.get $saved_len)
                )
                (func (export "kfsw_load_state") (param $bptr i32) (param $blen i32) (param $ver i32) (result i32)
                    (memory.copy (i32.const 256) (local.get $bptr) (local.get $blen))
                    (global.set $saved_len (local.get $blen))
                    (global.set $saved_ver (local.get $ver))
                    (i32.const 0)
                )
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let mut err = [0 as c_char; 256];

        // Command manifest
        let mut out = [0u8; 64];
        let n = unsafe {
            kwasm_get_command_manifest(
                env.inst,
                out.as_mut_ptr(),
                out.len(),
                50_000,
                err.as_mut_ptr(),
                err.len(),
            )
        };
        assert_eq!(n, 17);
        assert_eq!(&out[..17], br#"[{"name":"ping"}]"#);

        // Command echo
        let cmd_in = b"set_ap 120";
        let mut resp = [0u8; 64];
        let mut fuel = 0u64;
        let rn = unsafe {
            kwasm_on_command(
                env.inst,
                cmd_in.as_ptr(),
                cmd_in.len(),
                resp.as_mut_ptr(),
                resp.len(),
                50_000,
                &mut fuel,
                err.as_mut_ptr(),
                err.len(),
            )
        };
        assert_eq!(rn, cmd_in.len() as i32);
        assert_eq!(&resp[..cmd_in.len()], cmd_in);
        assert!(fuel > 0);

        // Abort handled vs fallback
        assert_eq!(
            unsafe {
                kwasm_on_abort(
                    env.inst,
                    b"HANDLE".as_ptr(),
                    6,
                    50_000,
                    &mut fuel,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            1
        );
        assert_eq!(
            unsafe {
                kwasm_on_abort(
                    env.inst,
                    b"STOCK".as_ptr(),
                    5,
                    50_000,
                    &mut fuel,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            0
        );

        // State load + save roundtrip
        let state_payload = b"PHASE=ASCENT;AP=85000";
        assert_eq!(
            unsafe {
                kwasm_load_state(
                    env.inst,
                    state_payload.as_ptr(),
                    state_payload.len(),
                    7,
                    50_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            KWASM_OK
        );
        let mut state_out = [0u8; 64];
        let mut schema_out = 0u32;
        let sn = unsafe {
            kwasm_save_state(
                env.inst,
                state_out.as_mut_ptr(),
                state_out.len(),
                &mut schema_out,
                50_000,
                err.as_mut_ptr(),
                err.len(),
            )
        };
        assert_eq!(sn, state_payload.len() as i32);
        assert_eq!(schema_out, 7);
        assert_eq!(&state_out[..state_payload.len()], state_payload);

        // Save state rejects overlapping out_buf / out_schema_ver before clobbering schema word.
        let mut overlap = [0x1234_5678u32; 8];
        let overlap_buf = overlap.as_mut_ptr().cast::<u8>();
        let overlap_ver = overlap.as_mut_ptr();
        assert_eq!(
            unsafe {
                kwasm_save_state(
                    env.inst,
                    overlap_buf,
                    size_of::<[u32; 8]>(),
                    overlap_ver,
                    50_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            ERR_INVALID_ARG
        );
        assert_eq!(overlap[0], 0x1234_5678u32);

        // Save state rejects address-space overflowing pointers.
        assert_eq!(
            unsafe {
                kwasm_save_state(
                    env.inst,
                    ptr::null_mut(),
                    0,
                    (usize::MAX - 1) as *mut u32,
                    50_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            ERR_INVALID_ARG
        );
        assert_eq!(
            unsafe {
                kwasm_save_state(
                    env.inst,
                    (usize::MAX - 2) as *mut u8,
                    8,
                    ptr::null_mut(),
                    50_000,
                    err.as_mut_ptr(),
                    err.len(),
                )
            },
            ERR_INVALID_ARG
        );
    }

    #[test]
    fn start_function_can_read_memory_and_bad_optional_signature_fails() {
        unsafe extern "C" fn start_log_dispatch(
            caller: *mut KwasmCaller,
            user_data: *mut c_void,
            import_id: u32,
            args: *const u64,
            arg_count: u32,
        ) -> i64 {
            if import_id == imports::HOST_LOG {
                let slice = slice::from_raw_parts(args, arg_count as usize);
                let ptr = slice[1] as u32;
                let len = slice[2] as usize;
                let mut buf = vec![0u8; len];
                let rc = kwasm_caller_mem_read(caller, ptr, buf.as_mut_ptr(), len);
                if rc == KWASM_OK && buf == b"BOOT" {
                    *user_data.cast::<bool>() = true;
                }
            }
            0
        }

        let wat_start = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (memory (export "memory") 6)
                (data (i32.const 8) "BOOT")
                (func $start
                    (drop (call $host_log (i32.const 2) (i32.const 8) (i32.const 4))))
                (start $start)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let mut saw_boot = false;
        let _env = TestEnv::new(&wat_start, start_log_dispatch, (&mut saw_boot as *mut bool).cast()).unwrap();
        assert!(saw_boot);

        // Wrong signature on optional export must fail before `start` runs.
        let wat_bad_opt = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (memory (export "memory") 6)
                (data (i32.const 8) "BOOT")
                (func $start
                    (drop (call $host_log (i32.const 2) (i32.const 8) (i32.const 4))))
                (start $start)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
                (func (export "kfsw_on_abort") (result i32) (i32.const 0))
            )"#
        );
        let mut bad_opt_saw_boot = false;
        assert!(
            TestEnv::new(
                &wat_bad_opt,
                start_log_dispatch,
                (&mut bad_opt_saw_boot as *mut bool).cast()
            )
            .is_err()
        );
        assert!(!bad_opt_saw_boot);
    }

    #[test]
    fn start_blocks_non_logging_imports_until_ready() {
        unsafe extern "C" fn start_gate_dispatch(
            _caller: *mut KwasmCaller,
            user_data: *mut c_void,
            import_id: u32,
            _args: *const u64,
            _arg_count: u32,
        ) -> i64 {
            if import_id != imports::HOST_LOG {
                *user_data.cast::<bool>() = true;
            }
            0
        }

        let wat = format!(
            r#"
            (module
                (import "env" "host_log" (func $host_log (param i32 i32 i32) (result i32)))
                (import "env" "host_set_status" (func $host_set_status (param i32 i32) (result i32)))
                (memory (export "memory") 6)
                (global $start_rc (mut i32) (i32.const 0))
                (func $start
                    (drop (call $host_log (i32.const 2) (i32.const 0) (i32.const 0)))
                    (global.set $start_rc (call $host_set_status (i32.const 0) (i32.const 0))))
                (start $start)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (global.get $start_rc))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let mut saw_non_log = false;
        let env = TestEnv::new(&wat, start_gate_dispatch, (&mut saw_non_log as *mut bool).cast()).unwrap();
        assert!(!saw_non_log);

        let mut err = [0 as c_char; 256];
        assert_eq!(
            unsafe { kwasm_init(env.inst, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len()) },
            ERR_PERMISSION_DENIED
        );
    }

    #[test]
    fn table_bomb_initial_and_dynamic_grow_rejected() {
        // Initial table > DEFAULT_TABLE_ELEMENTS (16_384)
        let wat_initial = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (table 16385 funcref)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let err = TestEnv::new(&wat_initial, noop_dispatch, ptr::null_mut()).err().unwrap();
        assert!(!err.is_empty());

        // Dynamic table.grow past DEFAULT_TABLE_ELEMENTS traps cleanly.
        let wat_dynamic = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (table $t 1 funcref)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32)
                    (drop (table.grow $t (ref.null func) (i32.const 16384)))
                    (i32.const 0)
                )
            )"#
        );
        let env = TestEnv::new(&wat_dynamic, noop_dispatch, ptr::null_mut()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand {
            throttle: 0.9,
            ..Default::default()
        };
        let mut err_buf = [0 as c_char; 256];
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, &tlm, &mut cmd, 200_000, ptr::null_mut(), err_buf.as_mut_ptr(), err_buf.len())
            },
            KWASM_TRAP
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.throttle, 0.0);
    }

    #[test]
    fn tick_null_overlap_and_reserved_guest_status() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32)
                    (i32.const -100)
                )
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand {
            throttle: 0.75,
            mode_flags: 9,
            ..Default::default()
        };
        let mut err = [0 as c_char; 256];

        // Null inst/tlm still fail-safe zeros non-null cmd.
        assert_eq!(
            unsafe {
                kwasm_tick(ptr::null_mut(), &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            ERR_INVALID_ARG
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.throttle, 0.0);
        assert_eq!(cmd.mode_flags, 0);

        cmd.throttle = 0.5;
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, ptr::null(), &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            ERR_INVALID_ARG
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.throttle, 0.0);

        // Overlapping tlm/cmd is rejected before zeroing cmd so tlm is never clobbered.
        let mut overlap = TelemetryFrame {
            struct_size: TLM_SIZE,
            tick_count: 123,
            ..Default::default()
        };
        let overlap_ptr: *mut TelemetryFrame = &mut overlap;
        let overlap_tlm: *const TelemetryFrame = overlap_ptr.cast_const();
        let overlap_cmd: *mut ControlCommand = overlap_ptr.cast();
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, overlap_tlm, overlap_cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            ERR_INVALID_ARG
        );
        assert_eq!(overlap.struct_size, TLM_SIZE);
        assert_eq!(overlap.tick_count, 123);

        // Guest returning reserved native status (-100) is sanitized to ERR_INTERNAL (-9).
        cmd.throttle = 0.8;
        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            ERR_INTERNAL
        );
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.throttle, 0.0);
        assert!(!err_to_string(&err).is_empty());
    }

    #[test]
    fn panic_inside_call_guard_poisons_instance() {
        let wat = format!(
            r#"
            (module
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let env = TestEnv::new(&wat, noop_dispatch, ptr::null_mut()).unwrap();
        let mut err = [0 as c_char; 128];
        let rc = catch_ffi_i32(err.as_mut_ptr(), err.len(), || {
            let (_guard, _inner) = try_enter_instance(env.inst, err.as_mut_ptr(), err.len()).unwrap();
            panic!("boom");
        });
        assert_eq!(rc, ERR_INTERNAL);
        assert_eq!(err_to_string(&err), "internal panic: boom");

        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand {
            throttle: 0.9,
            ..Default::default()
        };
        let status = unsafe {
            kwasm_tick(env.inst, &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
        };
        assert_eq!(status, ERR_INTERNAL);
        assert_eq!(cmd.struct_size, CMD_SIZE);
        assert_eq!(cmd.throttle, 0.0);
    }

    #[test]
    fn kwasm_module_get_env_imports_size_query_copy_dedup_and_nulls() {
        let wat_empty = format!(
            r#"
            (module
                (import "other" "ignored_fn" (func (result i32)))
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );
        let wat_imports = format!(
            r#"
            (module
                (import "other" "ignored_fn" (func (result i32)))
                (import "env" "host_log" (func (param i32 i32 i32) (result i32)))
                (import "env" "host_addon_call" (func (param i32 i32 i32 i32 i32 i32) (result i32)))
                (import "env" "host_log" (func (param i32 i32 i32) (result i32)))
                (import "env" "host_set_status" (func (param i32 i32) (result i32)))
                (memory (export "memory") 6)
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param i32) (param i32) (result i32) (i32.const 0))
            )"#
        );

        let engine = kwasm_engine_new();
        assert!(!engine.is_null());
        let mut err = [0 as c_char; 256];

        let wasm_empty = wat::parse_str(&wat_empty).unwrap();
        let mod_empty = unsafe {
            kwasm_module_compile(
                engine,
                wasm_empty.as_ptr(),
                wasm_empty.len(),
                err.as_mut_ptr(),
                err.len(),
            )
        };
        assert!(!mod_empty.is_null());

        let wasm_imports = wat::parse_str(&wat_imports).unwrap();
        let mod_imports = unsafe {
            kwasm_module_compile(
                engine,
                wasm_imports.as_ptr(),
                wasm_imports.len(),
                err.as_mut_ptr(),
                err.len(),
            )
        };
        assert!(!mod_imports.is_null());

        // Null pointer and invalid out_cap/out_ptr combinations.
        let mut len_out = 999u32;
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(ptr::null(), ptr::null_mut(), 0, &mut len_out) },
            ERR_INVALID_ARG
        );
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(mod_imports, ptr::null_mut(), 0, ptr::null_mut()) },
            ERR_INVALID_ARG
        );
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(mod_imports, ptr::null_mut(), 16, &mut len_out) },
            ERR_INVALID_ARG
        );

        // Empty env imports: null size query returns ERR_BUFFER_TOO_SMALL with out_len = 0;
        // non-null buffer returns KWASM_OK with out_len = 0.
        len_out = 999;
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(mod_empty, ptr::null_mut(), 0, &mut len_out) },
            ERR_BUFFER_TOO_SMALL
        );
        assert_eq!(len_out, 0);
        let mut one_byte = [0xAAu8; 1];
        len_out = 999;
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(mod_empty, one_byte.as_mut_ptr(), 1, &mut len_out) },
            KWASM_OK
        );
        assert_eq!(len_out, 0);

        // Non-empty env imports: deduplicated and ordered, excluding "other" module.
        let expected = b"host_log\nhost_addon_call\nhost_set_status";
        len_out = 0;
        assert_eq!(
            unsafe { kwasm_module_get_env_imports(mod_imports, ptr::null_mut(), 0, &mut len_out) },
            ERR_BUFFER_TOO_SMALL
        );
        assert_eq!(len_out as usize, expected.len());

        let mut too_small = vec![0u8; expected.len() - 1];
        len_out = 0;
        assert_eq!(
            unsafe {
                kwasm_module_get_env_imports(
                    mod_imports,
                    too_small.as_mut_ptr(),
                    too_small.len() as u32,
                    &mut len_out,
                )
            },
            ERR_BUFFER_TOO_SMALL
        );
        assert_eq!(len_out as usize, expected.len());

        let mut exact = vec![0u8; expected.len()];
        len_out = 0;
        assert_eq!(
            unsafe {
                kwasm_module_get_env_imports(
                    mod_imports,
                    exact.as_mut_ptr(),
                    exact.len() as u32,
                    &mut len_out,
                )
            },
            KWASM_OK
        );
        assert_eq!(len_out as usize, expected.len());
        assert_eq!(exact.as_slice(), expected);

        unsafe {
            kwasm_module_free(mod_imports);
            kwasm_module_free(mod_empty);
            kwasm_engine_free(engine);
        }
    }

    #[test]
    fn host_addon_call_forwards_six_args_and_returns_result_verbatim() {
        struct AddonCtx {
            captured_args: Vec<u64>,
            captured_input: Vec<u8>,
            return_code: i32,
        }

        unsafe extern "C" fn addon_dispatch(
            caller: *mut KwasmCaller,
            user_data: *mut c_void,
            import_id: u32,
            args: *const u64,
            arg_count: u32,
        ) -> i64 {
            assert_eq!(import_id, imports::HOST_ADDON_CALL);
            assert_eq!(arg_count, 6);
            let ctx = &mut *user_data.cast::<AddonCtx>();
            let slice = slice::from_raw_parts(args, arg_count as usize);
            ctx.captured_args = slice.to_vec();
            let in_ptr = slice[2] as u32;
            let in_len = slice[3] as usize;
            let out_ptr = slice[4] as u32;
            let out_cap = slice[5] as usize;

            let mut in_buf = vec![0u8; in_len];
            assert_eq!(
                kwasm_caller_mem_read(caller, in_ptr, in_buf.as_mut_ptr(), in_len),
                KWASM_OK
            );
            ctx.captured_input = in_buf;

            if ctx.return_code > 0 {
                let reply = b"ADDON_OK";
                assert!(out_cap >= reply.len());
                assert_eq!(
                    kwasm_caller_mem_write(caller, out_ptr, reply.as_ptr(), reply.len()),
                    KWASM_OK
                );
                return reply.len() as i64;
            }
            ctx.return_code as i64
        }

        let wat = format!(
            r#"
            (module
                (import "env" "host_addon_call" (func $addon (param i32 i32 i32 i32 i32 i32) (result i32)))
                (memory (export "memory") 6)
                (data (i32.const 64) "PING_ADDON")
                (func (export "kfsw_abi_version") (result i32) (i32.const 0x00010000))
                {ALLOC_WAT}
                (func (export "kfsw_init") (result i32) (i32.const 0))
                (func (export "kfsw_tick") (param $tlm i32) (param $cmd i32) (result i32)
                    (local $rc i32)
                    (local.set $rc
                        (call $addon
                            (i32.const 42)
                            (i32.const 7)
                            (i32.const 64)
                            (i32.const 10)
                            (i32.const 128)
                            (i32.const 32)))
                    ;; Stash verbatim rc in cmd.sas_mode (offset 104)
                    (i32.store (i32.add (local.get $cmd) (i32.const 104)) (local.get $rc))
                    ;; If positive, copy first 4 reply bytes into cmd.discrete_triggers (offset 44)
                    (if (i32.gt_s (local.get $rc) (i32.const 0))
                        (then
                            (i32.store
                                (i32.add (local.get $cmd) (i32.const 44))
                                (i32.load (i32.const 128)))))
                    (i32.const 0)
                )
            )"#
        );

        let mut ctx = AddonCtx {
            captured_args: Vec::new(),
            captured_input: Vec::new(),
            return_code: 8,
        };
        let env = TestEnv::new(&wat, addon_dispatch, (&mut ctx as *mut AddonCtx).cast()).unwrap();
        let tlm = TelemetryFrame {
            struct_size: TLM_SIZE,
            ..Default::default()
        };
        let mut cmd = ControlCommand::default();
        let mut err = [0 as c_char; 256];

        assert_eq!(
            unsafe {
                kwasm_tick(env.inst, &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
            },
            KWASM_OK
        );
        assert_eq!(ctx.captured_args, vec![42, 7, 64, 10, 128, 32]);
        assert_eq!(ctx.captured_input, b"PING_ADDON");
        assert_eq!(cmd.sas_mode as i32, 8);
        assert_eq!(cmd.discrete_triggers, u32::from_le_bytes(*b"ADDO"));

        // Negative error codes (e.g. ERR_NOT_FOUND = -3, ERR_CAPABILITY_UNSUPPORTED = -10) are forwarded verbatim.
        for neg_code in [abi::ERR_NOT_FOUND, abi::ERR_BUFFER_TOO_SMALL, abi::ERR_CAPABILITY_UNSUPPORTED] {
            ctx.return_code = neg_code;
            assert_eq!(
                unsafe {
                    kwasm_tick(env.inst, &tlm, &mut cmd, 50_000, ptr::null_mut(), err.as_mut_ptr(), err.len())
                },
                KWASM_OK
            );
            assert_eq!(cmd.sas_mode as i32, neg_code);
        }
    }
}
