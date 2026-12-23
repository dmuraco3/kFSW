//! Safe Virtual Flash / Archive filesystem and Inter-CPU Messaging (IPC) APIs
//! (`docs/KWASM_ABI.md` §5.7, §5.8).

use alloc::collections::BTreeMap;
use alloc::string::String;
use alloc::vec;
use alloc::vec::Vec;
use core::fmt::Write as _;

use krust_sys::{AbiError, FS_VOL_ARCHIVE, FS_VOL_FLASH};

use crate::context::{ContextBackend, FlightContext};

/// Default per-CPU Flash storage quota in bytes (512 KiB).
pub const DEFAULT_FLASH_QUOTA_BYTES: usize = 512 * 1024;
/// Maximum file size read by [`Fs::read`] before returning [`AbiError::BufferTooSmall`].
pub const MAX_FS_READ_BYTES: usize = 16 * 1024 * 1024;
/// Maximum JSON listing size read by [`Fs::list`] before returning [`AbiError::BufferTooSmall`].
pub const MAX_FS_LIST_BYTES: usize = 1024 * 1024;
/// Maximum virtual path length in bytes.
pub const MAX_FS_PATH_BYTES: usize = 256;

/// Maximum IPC target/sender tag length in UTF-8 bytes (`IpcRouter.MaxTagBytes`).
pub const MAX_IPC_TAG_BYTES: usize = 64;
/// Maximum sender tag length grown by [`Ipc::recv`].
pub const MAX_IPC_SENDER_BYTES: usize = 1024;
/// Maximum IPC payload size grown by [`Ipc::recv`].
pub const MAX_IPC_DATA_BYTES: usize = 64 * 1024;
/// Maximum IPC payload size accepted by [`Ipc::send`] (16 KiB).
pub const MAX_IPC_PAYLOAD_BYTES: usize = 16 * 1024;

const FS_READ_INIT_CAP: usize = 4 * 1024;
#[cfg(target_arch = "wasm32")]
const FS_LIST_INIT_CAP: usize = 4 * 1024;
const IPC_SENDER_INIT_CAP: usize = 256;
const IPC_DATA_INIT_CAP: usize = 4 * 1024;

/// Virtual storage volume (`docs/KWASM_ABI.md` §5.7).
#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum Volume {
    /// Local per-CPU persistent Flash storage (512 KiB default quota).
    Flash = FS_VOL_FLASH,
    /// Shared KSC Mission Archive storage.
    Archive = FS_VOL_ARCHIVE,
}

/// File metadata entry returned by [`Fs::list_entries`].
#[cfg(feature = "json")]
#[derive(Debug, Clone, PartialEq, Eq, serde::Deserialize)]
pub struct FsEntry {
    pub name: String,
    pub size: usize,
}

/// Received Inter-CPU message returned by [`Ipc::recv`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IpcMessage {
    pub sender: String,
    pub channel: u32,
    pub data: Vec<u8>,
}

/// Virtual Flash & Archive filesystem facade (`ctx.fs()`).
pub struct Fs<'a> {
    ctx: &'a mut FlightContext,
}

/// Inter-CPU Messaging facade (`ctx.ipc()`).
pub struct Ipc<'a> {
    ctx: &'a mut FlightContext,
}

impl FlightContext {
    /// Returns a facade for virtual Flash (`0`) and Archive (`1`) storage operations.
    #[inline]
    pub fn fs(&mut self) -> Fs<'_> {
        Fs { ctx: self }
    }

    /// Returns a facade for inter-CPU messaging (IPC) operations.
    #[inline]
    pub fn ipc(&mut self) -> Ipc<'_> {
        Ipc { ctx: self }
    }
}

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
fn to_u32_len(len: usize) -> Result<u32, AbiError> {
    u32::try_from(len).map_err(|_| AbiError::InvalidArg)
}

/// Returns `true` if `seg` is a DOS/Windows reserved device name (case-insensitive, bare or
/// with any extension before the first `.`), e.g. `CON`, `NUL.txt`, `COM1`, `LPT9.cfg`.
fn is_windows_reserved_name(seg: &str) -> bool {
    let stem = seg.split('.').next().unwrap_or(seg);
    if stem.len() == 3 {
        stem.eq_ignore_ascii_case("CON")
            || stem.eq_ignore_ascii_case("PRN")
            || stem.eq_ignore_ascii_case("AUX")
            || stem.eq_ignore_ascii_case("NUL")
    } else if stem.len() == 4 {
        let bytes = stem.as_bytes();
        let digit = bytes[3];
        (b'1'..=b'9').contains(&digit)
            && (bytes[..3].eq_ignore_ascii_case(b"COM") || bytes[..3].eq_ignore_ascii_case(b"LPT"))
    } else {
        false
    }
}

/// Validates and normalizes a virtual FS path according to host rules:
/// - rejects empty paths and paths `> 256` bytes
/// - normalizes `\` to `/`
/// - rejects leading/trailing `/`, empty segments (`a//b`), `.` and `..` segments
/// - rejects leading/trailing whitespace and trailing `.` on segments
/// - rejects `:`, `*`, `?`, `"`, `<`, `>`, `|`, `{`, `}`, `=`, and control characters
/// - rejects DOS/Windows reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`-`COM9`, `LPT1`-`LPT9`)
pub(crate) fn validate_and_normalize_path(path: &str) -> Result<String, AbiError> {
    if path.is_empty() || path.trim().is_empty() || path.len() > MAX_FS_PATH_BYTES {
        return Err(AbiError::InvalidArg);
    }

    let mut norm = String::with_capacity(path.len());
    for ch in path.chars() {
        if ch.is_control()
            || matches!(ch, ':' | '*' | '?' | '"' | '<' | '>' | '|' | '{' | '}' | '=')
        {
            return Err(AbiError::InvalidArg);
        }
        if ch == '\\' {
            norm.push('/');
        } else {
            norm.push(ch);
        }
    }

    if norm.starts_with('/') || norm.ends_with('/') {
        return Err(AbiError::InvalidArg);
    }

    for seg in norm.split('/') {
        if seg.is_empty()
            || seg == "."
            || seg == ".."
            || seg.ends_with('.')
            || seg.starts_with(char::is_whitespace)
            || seg.ends_with(char::is_whitespace)
            || is_windows_reserved_name(seg)
        {
            return Err(AbiError::InvalidArg);
        }
    }

    Ok(norm)
}

fn validate_ipc_target_tag(target_tag: &str) -> Result<&str, AbiError> {
    if target_tag.chars().any(char::is_control) {
        return Err(AbiError::InvalidArg);
    }
    let trimmed = target_tag.trim();
    if trimmed.len() > MAX_IPC_TAG_BYTES {
        return Err(AbiError::InvalidArg);
    }
    Ok(trimmed)
}

fn write_json_escaped_str(out: &mut String, s: &str) {
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\x08' => out.push_str("\\b"),
            '\x0c' => out.push_str("\\f"),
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

fn format_mock_fs_list(files: &BTreeMap<String, Vec<u8>>) -> String {
    let mut out = String::from("[");
    for (idx, (name, data)) in files.iter().enumerate() {
        if idx > 0 {
            out.push(',');
        }
        out.push_str("{\"name\":");
        write_json_escaped_str(&mut out, name);
        let _ = write!(out, ",\"size\":{}}}", data.len());
    }
    out.push(']');
    out
}

impl Fs<'_> {
    /// Reads an entire file from `vol` into a newly allocated buffer, growing automatically
    /// on [`AbiError::BufferTooSmall`] up to [`MAX_FS_READ_BYTES`].
    pub fn read(&self, vol: Volume, path: &str) -> Result<Vec<u8>, AbiError> {
        let mut cap = FS_READ_INIT_CAP;
        loop {
            let mut buf = vec![0u8; cap];
            match self.read_into(vol, path, &mut buf) {
                Ok(n) => {
                    buf.truncate(n);
                    return Ok(buf);
                }
                Err(AbiError::BufferTooSmall) => {
                    if cap >= MAX_FS_READ_BYTES {
                        return Err(AbiError::BufferTooSmall);
                    }
                    cap = (cap * 2).min(MAX_FS_READ_BYTES);
                }
                Err(e) => return Err(e),
            }
        }
    }

    /// Reads a file from `vol` into `buf`, returning the number of bytes written.
    pub fn read_into(&self, vol: Volume, path: &str, buf: &mut [u8]) -> Result<usize, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let path_bytes = path.as_bytes();
                let path_len = to_u32_len(path_bytes.len())?;
                let out_cap = to_u32_len(buf.len())?;
                let rc = unsafe {
                    krust_sys::host_fs_read(
                        vol as u32,
                        path_bytes.as_ptr() as u32,
                        path_len,
                        buf.as_mut_ptr() as u32,
                        out_cap,
                    )
                };
                if rc < 0 {
                    return Err(AbiError::from_i32(rc));
                }
                let len = rc as usize;
                if len > buf.len() {
                    return Err(AbiError::Internal);
                }
                Ok(len)
            }
            ContextBackend::Mock(state) => {
                let norm = validate_and_normalize_path(path)?;
                let files = match vol {
                    Volume::Flash => &state.flash_files,
                    Volume::Archive => &state.archive_files,
                };
                let data = files.get(&norm).ok_or(AbiError::NotFound)?;
                if data.len() > buf.len() {
                    return Err(AbiError::BufferTooSmall);
                }
                buf[..data.len()].copy_from_slice(data);
                Ok(data.len())
            }
        }
    }

    /// Writes `data` to `path` on `vol`, creating or overwriting the file.
    pub fn write(&mut self, vol: Volume, path: &str, data: &[u8]) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let path_bytes = path.as_bytes();
                let path_len = to_u32_len(path_bytes.len())?;
                let data_len = to_u32_len(data.len())?;
                let rc = unsafe {
                    krust_sys::host_fs_write(
                        vol as u32,
                        path_bytes.as_ptr() as u32,
                        path_len,
                        data.as_ptr() as u32,
                        data_len,
                    )
                };
                abi_check(rc)
            }
            ContextBackend::Mock(state) => {
                let norm = validate_and_normalize_path(path)?;
                match vol {
                    Volume::Flash => {
                        let used: usize = state.flash_files.values().map(Vec::len).sum();
                        let old_len = state.flash_files.get(&norm).map_or(0, Vec::len);
                        let new_total = used
                            .saturating_sub(old_len)
                            .checked_add(data.len())
                            .ok_or(AbiError::StorageFull)?;
                        if new_total > DEFAULT_FLASH_QUOTA_BYTES {
                            return Err(AbiError::StorageFull);
                        }
                        state.flash_files.insert(norm, data.to_vec());
                    }
                    Volume::Archive => {
                        state.archive_files.insert(norm, data.to_vec());
                    }
                }
                Ok(())
            }
        }
    }

    /// Deletes `path` from `vol`.
    pub fn delete(&mut self, vol: Volume, path: &str) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let path_bytes = path.as_bytes();
                let path_len = to_u32_len(path_bytes.len())?;
                let rc = unsafe {
                    krust_sys::host_fs_delete(vol as u32, path_bytes.as_ptr() as u32, path_len)
                };
                abi_check(rc)
            }
            ContextBackend::Mock(state) => {
                let norm = validate_and_normalize_path(path)?;
                let removed = match vol {
                    Volume::Flash => state.flash_files.remove(&norm),
                    Volume::Archive => state.archive_files.remove(&norm),
                };
                if removed.is_some() {
                    Ok(())
                } else {
                    Err(AbiError::NotFound)
                }
            }
        }
    }

    /// Lists all files on `vol` as a UTF-8 JSON array (`[{"name":"...","size":123}]`).
    pub fn list(&self, vol: Volume) -> Result<String, AbiError> {
        match &self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let mut cap = FS_LIST_INIT_CAP;
                loop {
                    let mut buf = vec![0u8; cap];
                    let out_cap = to_u32_len(buf.len())?;
                    let rc = unsafe {
                        krust_sys::host_fs_list(vol as u32, buf.as_mut_ptr() as u32, out_cap)
                    };
                    if rc >= 0 {
                        let len = rc as usize;
                        if len > buf.len() {
                            return Err(AbiError::Internal);
                        }
                        buf.truncate(len);
                        return String::from_utf8(buf).map_err(|_| AbiError::Internal);
                    }
                    if rc == krust_sys::ERR_BUFFER_TOO_SMALL {
                        if cap >= MAX_FS_LIST_BYTES {
                            return Err(AbiError::BufferTooSmall);
                        }
                        cap = (cap * 2).min(MAX_FS_LIST_BYTES);
                    } else {
                        return Err(AbiError::from_i32(rc));
                    }
                }
            }
            ContextBackend::Mock(state) => {
                let files = match vol {
                    Volume::Flash => &state.flash_files,
                    Volume::Archive => &state.archive_files,
                };
                Ok(format_mock_fs_list(files))
            }
        }
    }

    /// Lists and parses all file entries on `vol`.
    #[cfg(feature = "json")]
    pub fn list_entries(&self, vol: Volume) -> Result<Vec<FsEntry>, AbiError> {
        let json = self.list(vol)?;
        serde_json::from_str(&json).map_err(|_| AbiError::Internal)
    }
}

impl Ipc<'_> {
    /// Sends an IPC message on `channel` to all CPUs matching `target_tag`.
    pub fn send(&mut self, target_tag: &str, channel: u32, data: &[u8]) -> Result<(), AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let tag_bytes = target_tag.as_bytes();
                let tag_len = to_u32_len(tag_bytes.len())?;
                let data_len = to_u32_len(data.len())?;
                let rc = unsafe {
                    krust_sys::host_ipc_send(
                        tag_bytes.as_ptr() as u32,
                        tag_len,
                        channel,
                        data.as_ptr() as u32,
                        data_len,
                    )
                };
                abi_check(rc)
            }
            ContextBackend::Mock(state) => {
                let trimmed = validate_ipc_target_tag(target_tag)?;
                if data.len() > MAX_IPC_PAYLOAD_BYTES {
                    return Err(AbiError::InvalidArg);
                }
                state
                    .ipc_outbox
                    .push((String::from(trimmed), channel, data.to_vec()));
                Ok(())
            }
        }
    }

    /// Receives the next pending IPC message from the FIFO queue, growing buffers on
    /// [`AbiError::BufferTooSmall`] up to [`MAX_IPC_SENDER_BYTES`] / [`MAX_IPC_DATA_BYTES`].
    pub fn recv(&mut self) -> Result<Option<IpcMessage>, AbiError> {
        let mut sender_cap = IPC_SENDER_INIT_CAP;
        let mut data_cap = IPC_DATA_INIT_CAP;
        loop {
            let mut sender_buf = vec![0u8; sender_cap];
            let mut data_buf = vec![0u8; data_cap];
            match self.recv_into(&mut sender_buf, &mut data_buf) {
                Ok(None) => return Ok(None),
                Ok(Some((sender_len, channel, data_len))) => {
                    if sender_len > sender_buf.len() || data_len > data_buf.len() {
                        return Err(AbiError::Internal);
                    }
                    let sender = core::str::from_utf8(&sender_buf[..sender_len])
                        .map_err(|_| AbiError::Internal)?;
                    data_buf.truncate(data_len);
                    return Ok(Some(IpcMessage {
                        sender: String::from(sender),
                        channel,
                        data: data_buf,
                    }));
                }
                Err(AbiError::BufferTooSmall) => {
                    if sender_cap >= MAX_IPC_SENDER_BYTES && data_cap >= MAX_IPC_DATA_BYTES {
                        return Err(AbiError::BufferTooSmall);
                    }
                    sender_cap = (sender_cap * 2).min(MAX_IPC_SENDER_BYTES);
                    data_cap = (data_cap * 2).min(MAX_IPC_DATA_BYTES);
                }
                Err(e) => return Err(e),
            }
        }
    }

    /// Receives the next pending IPC message into caller-supplied buffers, returning
    /// `Ok(Some((sender_len, channel, data_len)))` or `Ok(None)` if the queue is empty.
    pub fn recv_into(
        &mut self,
        sender_buf: &mut [u8],
        data_buf: &mut [u8],
    ) -> Result<Option<(usize, u32, usize)>, AbiError> {
        match &mut self.ctx.backend {
            #[cfg(target_arch = "wasm32")]
            ContextBackend::Wasm => {
                let sender_cap = to_u32_len(sender_buf.len())?;
                let data_cap = to_u32_len(data_buf.len())?;
                let mut sender_len: u32 = 0;
                let mut channel: u32 = 0;
                let rc = unsafe {
                    krust_sys::host_ipc_recv(
                        sender_buf.as_mut_ptr() as u32,
                        sender_cap,
                        (&mut sender_len as *mut u32) as u32,
                        (&mut channel as *mut u32) as u32,
                        data_buf.as_mut_ptr() as u32,
                        data_cap,
                    )
                };
                if rc < 0 {
                    return Err(AbiError::from_i32(rc));
                }
                let s_len = sender_len as usize;
                let d_len = rc as usize;
                // Subtle 0-byte payload rule: empty queue yields rc == 0 && sender_len == 0;
                // a 0-byte payload message yields rc == 0 with sender_len > 0.
                if rc == 0 && s_len == 0 {
                    return Ok(None);
                }
                if s_len > sender_buf.len() || d_len > data_buf.len() {
                    return Err(AbiError::Internal);
                }
                Ok(Some((s_len, channel, d_len)))
            }
            ContextBackend::Mock(state) => {
                let Some(head) = state.ipc_inbox.front() else {
                    return Ok(None);
                };
                let s_len = head.sender.len();
                let d_len = head.data.len();
                if s_len > sender_buf.len() || d_len > data_buf.len() {
                    return Err(AbiError::BufferTooSmall);
                }
                let msg = state.ipc_inbox.pop_front().expect("checked front");
                sender_buf[..s_len].copy_from_slice(msg.sender.as_bytes());
                data_buf[..d_len].copy_from_slice(&msg.data);
                Ok(Some((s_len, msg.channel, d_len)))
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::context::MockFlightContext;

    #[test]
    fn fs_write_read_overwrite_delete_and_quota() {
        let mut mock = MockFlightContext::new();

        // Write & read on Flash and Archive
        mock.fs()
            .write(Volume::Flash, "cfg\\boot.bin", b"v1")
            .unwrap();
        mock.fs()
            .write(Volume::Archive, "shared/nav.dat", &[1, 2, 3, 4])
            .unwrap();

        assert_eq!(mock.fs().read(Volume::Flash, "cfg/boot.bin"), Ok(b"v1".to_vec()));
        assert_eq!(
            mock.mock_file(Volume::Flash, "cfg/boot.bin"),
            Some(b"v1".as_slice())
        );
        assert_eq!(
            mock.fs().read(Volume::Archive, "shared/nav.dat"),
            Ok(vec![1, 2, 3, 4])
        );

        // Overwrite near Flash quota uses net delta rather than rejecting gross size
        let fill = vec![0xAAu8; DEFAULT_FLASH_QUOTA_BYTES - 2];
        mock.fs().write(Volume::Flash, "big.bin", &fill).unwrap();
        // Currently used = 2 + (QUOTA - 2) = QUOTA.
        // Overwriting "cfg/boot.bin" with 2 bytes succeeds (net delta = 0).
        mock.fs()
            .write(Volume::Flash, "cfg/boot.bin", b"v2")
            .unwrap();
        assert_eq!(mock.fs().read(Volume::Flash, "cfg/boot.bin"), Ok(b"v2".to_vec()));

        // Growing by 1 byte over quota fails with StorageFull without corrupting file
        assert_eq!(
            mock.fs().write(Volume::Flash, "cfg/boot.bin", b"v3!"),
            Err(AbiError::StorageFull)
        );
        assert_eq!(mock.fs().read(Volume::Flash, "cfg/boot.bin"), Ok(b"v2".to_vec()));

        // New file when full fails with StorageFull
        assert_eq!(
            mock.fs().write(Volume::Flash, "extra.bin", b"x"),
            Err(AbiError::StorageFull)
        );

        // Delete & NotFound
        mock.fs().delete(Volume::Flash, "cfg/boot.bin").unwrap();
        assert_eq!(
            mock.fs().read(Volume::Flash, "cfg/boot.bin"),
            Err(AbiError::NotFound)
        );
        assert_eq!(
            mock.fs().delete(Volume::Flash, "cfg/boot.bin"),
            Err(AbiError::NotFound)
        );

        // Seed large file > initial 4 KiB buffer to verify growable read loop
        let large = vec![0x5Au8; 10_000];
        mock.seed_file(Volume::Archive, "large.bin", &large);
        assert_eq!(mock.fs().read(Volume::Archive, "large.bin"), Ok(large));
    }

    #[test]
    fn fs_read_into_buffer_too_small() {
        let mut mock = MockFlightContext::new();
        mock.seed_file(Volume::Flash, "data.bin", b"12345678");

        let mut small = [0u8; 4];
        assert_eq!(
            mock.fs().read_into(Volume::Flash, "data.bin", &mut small),
            Err(AbiError::BufferTooSmall)
        );

        let mut exact = [0u8; 8];
        assert_eq!(
            mock.fs().read_into(Volume::Flash, "data.bin", &mut exact),
            Ok(8)
        );
        assert_eq!(&exact, b"12345678");
    }

    #[test]
    fn fs_rejects_invalid_and_traversal_paths() {
        let mut mock = MockFlightContext::new();
        let bad_paths = [
            "",
            "   ",
            "../x",
            "a/../b",
            ".",
            "a/./b",
            "foo.",
            "dir /file.txt",
            "/abs",
            "\\abs",
            "dir/",
            "dir\\",
            "a//b",
            "c:x",
            "bad*name",
            "bad?name",
            "bad\"name",
            "bad<name",
            "bad>name",
            "bad|name",
            "bad{name",
            "bad}name",
            "bad=name",
            "dir/a=b.cfg",
            " foo.txt",
            "a/ b.txt",
            "CON",
            "con",
            "PRN",
            "AUX",
            "NUL",
            "nul.txt",
            "sub/aux.cfg",
            "COM1",
            "sub/COM1.bin",
            "LPT9",
            "lpt5.dat",
            "bad\0name",
        ];

        for path in bad_paths {
            assert_eq!(
                mock.fs().write(Volume::Flash, path, b"x"),
                Err(AbiError::InvalidArg),
                "write should reject {path:?}"
            );
            assert_eq!(
                mock.fs().read(Volume::Flash, path),
                Err(AbiError::InvalidArg),
                "read should reject {path:?}"
            );
            assert_eq!(
                mock.fs().delete(Volume::Flash, path),
                Err(AbiError::InvalidArg),
                "delete should reject {path:?}"
            );
        }

        // Look-alikes that are valid filenames must still succeed.
        for ok_path in ["console.txt", "null.txt", "COM0", "COM10", ".nul", "a b.txt"] {
            mock.fs().write(Volume::Flash, ok_path, b"ok").unwrap();
            assert_eq!(mock.fs().read(Volume::Flash, ok_path), Ok(b"ok".to_vec()));
        }

        let too_long = "a".repeat(MAX_FS_PATH_BYTES + 1);
        assert_eq!(
            mock.fs().write(Volume::Flash, &too_long, b"x"),
            Err(AbiError::InvalidArg)
        );
    }

    #[test]
    fn fs_list_sorted_json_and_escaping() {
        let mut mock = MockFlightContext::new();
        mock.seed_file(Volume::Flash, "z.txt", b"1");
        mock.seed_file(Volume::Flash, "a'b.txt", b"12");
        mock.seed_file(Volume::Flash, "sub/file.bin", b"123");

        let json = mock.fs().list(Volume::Flash).unwrap();
        assert_eq!(
            json,
            r#"[{"name":"a'b.txt","size":2},{"name":"sub/file.bin","size":3},{"name":"z.txt","size":1}]"#
        );

        // Verify JSON escaping helper directly (since `"` and `\` are rejected in virtual paths)
        let mut special = BTreeMap::new();
        special.insert(String::from("a\"b\\c\n"), vec![1, 2, 3]);
        assert_eq!(
            format_mock_fs_list(&special),
            r#"[{"name":"a\"b\\c\n","size":3}]"#
        );

        #[cfg(feature = "json")]
        {
            let entries = mock.fs().list_entries(Volume::Flash).unwrap();
            assert_eq!(
                entries,
                vec![
                    FsEntry {
                        name: String::from("a'b.txt"),
                        size: 2
                    },
                    FsEntry {
                        name: String::from("sub/file.bin"),
                        size: 3
                    },
                    FsEntry {
                        name: String::from("z.txt"),
                        size: 1
                    },
                ]
            );
        }
    }

    #[test]
    fn ipc_send_recv_fifo_and_zero_byte_payload() {
        let mut mock = MockFlightContext::new();

        // Send validation & outbox capture (empty / whitespace-only tags act as broadcast)
        mock.ipc().send("booster-1", 42, b"ignite").unwrap();
        mock.ipc().send("", 1, b"x").unwrap();
        mock.ipc().send("   ", 2, b"y").unwrap();
        let max_tag = "a".repeat(MAX_IPC_TAG_BYTES);
        let padded_max_tag = alloc::format!("  {max_tag}  ");
        mock.ipc().send(&padded_max_tag, 3, b"z").unwrap();
        assert_eq!(
            mock.mock_ipc_outbox(),
            &[
                (String::from("booster-1"), 42, b"ignite".to_vec()),
                (String::new(), 1, b"x".to_vec()),
                (String::new(), 2, b"y".to_vec()),
                (max_tag, 3, b"z".to_vec()),
            ]
        );
        let over_tag = "a".repeat(MAX_IPC_TAG_BYTES + 1);
        assert_eq!(
            mock.ipc().send(&over_tag, 1, b"x"),
            Err(AbiError::InvalidArg)
        );
        assert_eq!(
            mock.ipc().send("bad\0tag", 1, b"x"),
            Err(AbiError::InvalidArg)
        );
        assert_eq!(
            mock.ipc().send(" \n ", 1, b"x"),
            Err(AbiError::InvalidArg)
        );
        let oversized = vec![0u8; MAX_IPC_PAYLOAD_BYTES + 1];
        assert_eq!(
            mock.ipc().send("booster-1", 1, &oversized),
            Err(AbiError::InvalidArg)
        );
        mock.clear_mock_ipc_outbox();
        assert!(mock.mock_ipc_outbox().is_empty());

        // Empty queue returns Ok(None)
        assert_eq!(mock.ipc().recv(), Ok(None));

        // Empty / whitespace sender falls back to non-empty "cpu_mock" so 0-byte payload still yields Ok(Some(...))
        mock.push_mock_ipc("", 1, b"");
        let fallback_msg = mock.ipc().recv().unwrap().unwrap();
        assert!(!fallback_msg.sender.is_empty());
        assert_eq!(fallback_msg.sender, "cpu_mock");
        assert_eq!(fallback_msg.channel, 1);
        assert!(fallback_msg.data.is_empty());

        mock.push_mock_ipc("   ", 2, b"ws");
        let ws_fallback_msg = mock.ipc().recv().unwrap().unwrap();
        assert_eq!(ws_fallback_msg.sender, "cpu_mock");
        assert_eq!(ws_fallback_msg.channel, 2);
        assert_eq!(ws_fallback_msg.data, b"ws");

        // FIFO ordering + 0-byte payload with non-empty sender
        mock.push_mock_ipc("stage-1", 7, b"");
        mock.push_mock_ipc("stage-2", 9, b"hello");

        // recv_into returning BufferTooSmall does NOT drop head message
        let mut tiny_sender = [0u8; 2];
        let mut data_buf = [0u8; 16];
        assert_eq!(
            mock.ipc().recv_into(&mut tiny_sender, &mut data_buf),
            Err(AbiError::BufferTooSmall)
        );

        let first = mock.ipc().recv().unwrap().unwrap();
        assert_eq!(
            first,
            IpcMessage {
                sender: String::from("stage-1"),
                channel: 7,
                data: Vec::new(),
            }
        );

        // recv_into with too-small data_buf preserves stage-2 head message
        let mut sender_buf = [0u8; 32];
        let mut tiny_data = [0u8; 2];
        assert_eq!(
            mock.ipc().recv_into(&mut sender_buf, &mut tiny_data),
            Err(AbiError::BufferTooSmall)
        );
        let second = mock.ipc().recv().unwrap().unwrap();
        assert_eq!(
            second,
            IpcMessage {
                sender: String::from("stage-2"),
                channel: 9,
                data: b"hello".to_vec(),
            }
        );
        assert_eq!(mock.ipc().recv(), Ok(None));

        // Large IPC message > initial 4 KiB data_buf grows cleanly
        let big_payload = vec![0x7Eu8; 10_000];
        mock.push_mock_ipc("relay", 99, &big_payload);
        let big_msg = mock.ipc().recv().unwrap().unwrap();
        assert_eq!(big_msg.sender, "relay");
        assert_eq!(big_msg.channel, 99);
        assert_eq!(big_msg.data, big_payload);

        // clear() wipes FS and IPC mock state
        mock.seed_file(Volume::Flash, "keep.txt", b"1");
        mock.push_mock_ipc("x", 1, b"y");
        mock.ipc().send("z", 2, b"w").unwrap();
        mock.clear();
        assert_eq!(mock.mock_file(Volume::Flash, "keep.txt"), None);
        assert_eq!(mock.ipc().recv(), Ok(None));
        assert!(mock.mock_ipc_outbox().is_empty());
    }
}
