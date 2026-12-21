//! ProtectCleaner kernel driver (WDM, no_std, x64).
//!
//! Provides a privileged device `\\.\ProtectCleaner` with three IOCTLs:
//!   * IOCTL_PC_PING           (0x0022E000) - returns driver version
//!   * IOCTL_PC_KILL_PROCESS   (0x0022E004) - terminates a process from kernel mode
//!   * IOCTL_PC_ENUM_PROCESSES (0x0022E008) - lists processes via SystemProcessInformation
//!
//! Access control: the device is created with SDDL "D:P(A;;GA;;;BA)(A;;GA;;;SY)"
//! (Administrators / SYSTEM only) and every IOCTL additionally requires the caller
//! to hold an enabled SeDebugPrivilege.
//!
//! Built without the WDK or Visual Studio: the `ntoskrnl.exe` import library is
//! generated from `ntoskrnl.def` with mingw-w64 `dlltool`, the crate is built with
//! the `x86_64-pc-windows-gnu` Rust target and linked with mingw-w64 `gcc`.

#![no_std]
#![allow(non_snake_case, non_camel_case_types, dead_code)]

use core::ffi::c_void;
use core::panic::PanicInfo;
use core::ptr::{null_mut, read_unaligned, write_unaligned};

pub type NTSTATUS = i32;
type ULONG = u32;
type UCHAR = u8;
type BOOLEAN = u8;

const STATUS_SUCCESS: NTSTATUS = 0;
const STATUS_INVALID_PARAMETER: NTSTATUS = 0xC000_000Du32 as i32;
const STATUS_ACCESS_DENIED: NTSTATUS = 0xC000_0022u32 as i32;
const STATUS_INFO_LENGTH_MISMATCH: NTSTATUS = 0xC000_0004u32 as i32;
const STATUS_INSUFFICIENT_RESOURCES: NTSTATUS = 0xC000_009Au32 as i32;
const STATUS_BUFFER_TOO_SMALL: NTSTATUS = 0xC000_0023u32 as i32;

const PROCESS_TERMINATE: u32 = 0x0001;
const SE_DEBUG_PRIVILEGE: u32 = 20;
const FILE_DEVICE_UNKNOWN: u32 = 0x22;
const METHOD_BUFFERED: u32 = 0;
const FILE_ANY_ACCESS: u32 = 0;

const fn ctl_code(device_type: u32, function: u32, method: u32, access: u32) -> u32 {
    (device_type << 16) | (access << 14) | (function << 2) | method
}

const IOCTL_PC_PING: u32 = ctl_code(FILE_DEVICE_UNKNOWN, 0x800, METHOD_BUFFERED, FILE_ANY_ACCESS);
const IOCTL_PC_KILL_PROCESS: u32 =
    ctl_code(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);
const IOCTL_PC_ENUM_PROCESSES: u32 =
    ctl_code(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS);

pub const DRIVER_VERSION: u32 = 0x0001_0000;

const PROC_ENTRY_SIZE: usize = 48;
const PROC_NAME_CHARS: usize = 16;
const POOL_TAG: u32 = u32::from_le_bytes(*b"PCdr");

const IRP_MJ_CREATE: usize = 0x00;
const IRP_MJ_CLOSE: usize = 0x02;
const IRP_MJ_DEVICE_CONTROL: usize = 0x0e;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct UNICODE_STRING {
    pub Length: u16,
    pub MaximumLength: u16,
    pub Buffer: *mut u16,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct LUID {
    pub LowPart: u32,
    pub HighPart: i32,
}

#[repr(C)]
pub struct OBJECT_ATTRIBUTES {
    pub Length: u32,
    pub RootDirectory: *mut c_void,
    pub ObjectName: *mut UNICODE_STRING,
    pub Attributes: u32,
    pub SecurityDescriptor: *mut c_void,
    pub SecurityQualityOfService: *mut c_void,
}

#[repr(C)]
pub struct CLIENT_ID {
    pub UniqueProcess: *mut c_void,
    pub UniqueThread: *mut c_void,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct IO_STATUS_BLOCK {
    pub StatusOrPointer: usize,
    pub Information: usize,
}

#[repr(C)]
pub struct IO_STACK_LOCATION {
    pub MajorFunction: u8,
    pub MinorFunction: u8,
    pub Flags: u8,
    pub Control: u8,
    /// Raw parameter union (24 bytes at offset 8).
    pub Parameters: [u64; 3],
    pub DeviceObject: *mut c_void,
    pub FileObject: *mut c_void,
    pub CompletionRoutine: *mut c_void,
    pub Context: *mut c_void,
}

impl IO_STACK_LOCATION {
    #[inline]
    fn ioctl_output_len(&self) -> u32 {
        self.Parameters[0] as u32
    }
    #[inline]
    fn ioctl_input_len(&self) -> u32 {
        (self.Parameters[0] >> 32) as u32
    }
    #[inline]
    fn ioctl_code(&self) -> u32 {
        self.Parameters[1] as u32
    }
}

#[repr(C)]
pub struct IRP_TAIL_OVERLAY {
    /// DeviceQueueEntry / DriverContext[4] union (0x20 bytes).
    pub DeviceQueueEntry: [u64; 4],
    pub Thread: *mut c_void,
    pub AuxiliaryBuffer: *mut c_void,
    pub ListEntry: [*mut c_void; 2],
    pub CurrentStackLocation: *mut IO_STACK_LOCATION,
    pub OriginalFileObject: *mut c_void,
}

#[repr(C)]
pub struct IRP {
    pub Type: i16,
    pub Size: u16,
    pub MdlAddress: *mut c_void,
    pub Flags: u32,
    /// AssociatedIrp union: SystemBuffer for buffered IRPs.
    pub AssociatedIrp: *mut c_void,
    pub ThreadListEntry: [*mut c_void; 2],
    pub IoStatus: IO_STATUS_BLOCK,
    pub RequestorMode: u8,
    pub PendingReturned: u8,
    pub StackCount: i8,
    pub CurrentLocation: i8,
    pub Cancel: u8,
    pub CancelIrql: u8,
    pub ApcEnvironment: i8,
    pub AllocationFlags: u8,
    pub UserIosb: *mut c_void,
    pub UserEvent: *mut c_void,
    pub Overlay: [u64; 2],
    pub CancelRoutine: *mut c_void,
    pub UserBuffer: *mut c_void,
    pub Tail: IRP_TAIL_OVERLAY,
}

// Layout guard rails (x64 Windows ABI).
const _: () = {
    assert!(core::mem::offset_of!(IRP, AssociatedIrp) == 0x18);
    assert!(core::mem::offset_of!(IRP, IoStatus) == 0x30);
    assert!(core::mem::offset_of!(IRP, RequestorMode) == 0x40);
    assert!(core::mem::offset_of!(IRP, Tail) == 0x78);
    assert!(core::mem::offset_of!(IRP_TAIL_OVERLAY, CurrentStackLocation) == 0x40);
    assert!(core::mem::offset_of!(IRP, Tail) + core::mem::offset_of!(IRP_TAIL_OVERLAY, CurrentStackLocation) == 0xB8);
    assert!(core::mem::size_of::<IRP>() == 0xC8);
    assert!(core::mem::offset_of!(IO_STACK_LOCATION, DeviceObject) == 0x20);
    assert!(core::mem::size_of::<IO_STACK_LOCATION>() == 0x40);
};

#[repr(C)]
pub struct DRIVER_OBJECT {
    pub Type: i16,
    pub Size: u16,
    pub DeviceObject: *mut c_void,
    pub Flags: u32,
    pub DriverStart: *mut c_void,
    pub DriverSize: u32,
    pub DriverSection: *mut c_void,
    pub DriverExtension: *mut c_void,
    pub DriverName: UNICODE_STRING,
    pub HardwareDatabase: *mut UNICODE_STRING,
    pub FastIoDispatch: *mut c_void,
    pub DriverInit: *mut c_void,
    pub DriverStartIo: *mut c_void,
    pub DriverUnload: *mut c_void,
    pub MajorFunction: [*mut c_void; 28],
}

const _: () = {
    assert!(core::mem::offset_of!(DRIVER_OBJECT, DriverUnload) == 0x68);
    assert!(core::mem::offset_of!(DRIVER_OBJECT, MajorFunction) == 0x70);
    assert!(core::mem::size_of::<DRIVER_OBJECT>() == 0x150);
};

extern "system" {
    fn RtlInitUnicodeString(DestinationString: *mut UNICODE_STRING, SourceString: *const u16);
    fn IoCreateDevice(
        DriverObject: *mut DRIVER_OBJECT,
        DeviceExtensionSize: u32,
        DeviceName: *mut UNICODE_STRING,
        DeviceType: u32,
        DeviceCharacteristics: u32,
        Exclusive: u8,
        DeviceObject: *mut *mut c_void,
    ) -> NTSTATUS;
    fn IoCreateDeviceSecure(
        DriverObject: *mut DRIVER_OBJECT,
        DeviceExtensionSize: u32,
        DeviceName: *mut UNICODE_STRING,
        DeviceType: u32,
        DeviceCharacteristics: u32,
        Exclusive: u8,
        DefaultSDDLString: *mut UNICODE_STRING,
        DeviceClassGuid: *const GUID,
        DeviceObject: *mut *mut c_void,
    ) -> NTSTATUS;
    fn IoCreateSymbolicLink(
        SymbolicLinkName: *mut UNICODE_STRING,
        DeviceName: *mut UNICODE_STRING,
    ) -> NTSTATUS;
    fn IoDeleteDevice(DeviceObject: *mut c_void);
    fn IoDeleteSymbolicLink(SymbolicLinkName: *mut UNICODE_STRING) -> NTSTATUS;
    fn IofCompleteRequest(Irp: *mut IRP, PriorityBoost: u8);
    fn ZwOpenProcess(
        ProcessHandle: *mut *mut c_void,
        DesiredAccess: u32,
        ObjectAttributes: *mut OBJECT_ATTRIBUTES,
        ClientId: *mut CLIENT_ID,
    ) -> NTSTATUS;
    fn ZwTerminateProcess(ProcessHandle: *mut c_void, ExitStatus: NTSTATUS) -> NTSTATUS;
    fn ZwClose(Handle: *mut c_void) -> NTSTATUS;
    fn ZwQuerySystemInformation(
        SystemInformationClass: u32,
        SystemInformation: *mut c_void,
        SystemInformationLength: u32,
        ReturnLength: *mut u32,
    ) -> NTSTATUS;
    fn ExAllocatePoolWithTag(PoolType: u32, NumberOfBytes: usize, Tag: u32) -> *mut c_void;
    fn ExFreePoolWithTag(P: *mut c_void, Tag: u32);
    fn SeSinglePrivilegeCheck(PrivilegeValue: LUID, RequestorMode: u8) -> u8;
}

static mut DEVICE_OBJECT: *mut c_void = null_mut();

const DEVICE_NAME: &str = "\\Device\\ProtectCleaner";
const SYMLINK_NAME: &str = "\\??\\ProtectCleaner";
const DEVICE_SDDL: &str = "D:P(A;;GA;;;BA)(A;;GA;;;SY)";
#[repr(C)]
pub struct GUID {
    pub Data1: u32,
    pub Data2: u16,
    pub Data3: u16,
    pub Data4: [u8; 8],
}

const DEVICE_CLASS_GUID: GUID = GUID {
    Data1: 0x9d1b1d7c,
    Data2: 0x5e2a,
    Data3: 0x4c1a,
    Data4: [0x9f, 0x1b, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55],
};

unsafe fn init_unicode(dst: &mut UNICODE_STRING, buf: &mut [u16], s: &str) {
    let bytes = s.as_bytes();
    let n = bytes.len();
    let mut i = 0;
    while i < n {
        buf[i] = bytes[i] as u16;
        i += 1;
    }
    buf[n] = 0;
    dst.Length = (n * 2) as u16;
    dst.MaximumLength = ((n + 1) * 2) as u16;
    dst.Buffer = buf.as_mut_ptr();
}

unsafe fn complete(irp: *mut IRP, status: NTSTATUS, info: usize) -> NTSTATUS {
    let p = &mut *irp;
    p.IoStatus.StatusOrPointer = status as usize;
    p.IoStatus.Information = info;
    IofCompleteRequest(irp, 0 /* IO_NO_INCREMENT */);
    status
}

unsafe fn kill_process(pid: u32) -> NTSTATUS {
    if pid == 0 || pid == 4 {
        return STATUS_INVALID_PARAMETER;
    }
    let mut handle: *mut c_void = null_mut();
    let mut client_id = CLIENT_ID {
        UniqueProcess: pid as usize as *mut c_void,
        UniqueThread: null_mut(),
    };
    let mut oa = OBJECT_ATTRIBUTES {
        Length: 0x30,
        RootDirectory: null_mut(),
        ObjectName: null_mut(),
        Attributes: 0,
        SecurityDescriptor: null_mut(),
        SecurityQualityOfService: null_mut(),
    };
    let mut status = ZwOpenProcess(&mut handle, PROCESS_TERMINATE, &mut oa, &mut client_id);
    if status >= 0 {
        status = ZwTerminateProcess(handle, 0);
        ZwClose(handle);
    }
    status
}

/// Enumerates processes via SystemProcessInformation (class 5) into a packed array of
/// 48-byte entries: { pid: u32, ppid: u32, name_chars: u32, reserved: u32, name: [u16;16] }.
unsafe fn enum_processes(out: *mut u8, out_len: u32, limit: u32) -> (NTSTATUS, usize) {
    let max_entries = (out_len as usize) / PROC_ENTRY_SIZE;
    if max_entries == 0 || out.is_null() {
        return (STATUS_BUFFER_TOO_SMALL, 0);
    }
    let max_entries = if limit > 0 && (limit as usize) < max_entries {
        limit as usize
    } else {
        max_entries
    };

    let mut buf_size: u32 = 0x20000;
    let mut info: *mut c_void;
    let mut status: NTSTATUS;
    loop {
        info = ExAllocatePoolWithTag(0 /* NonPagedPool */, buf_size as usize, POOL_TAG);
        if info.is_null() {
            return (STATUS_INSUFFICIENT_RESOURCES, 0);
        }
        let mut ret_len: u32 = 0;
        status = ZwQuerySystemInformation(5, info, buf_size, &mut ret_len);
        if status == STATUS_INFO_LENGTH_MISMATCH {
            ExFreePoolWithTag(info, POOL_TAG);
            let next = if ret_len > buf_size { ret_len + 0x8000 } else { buf_size * 2 };
            if next > 0x800000 {
                return (status, 0);
            }
            buf_size = next;
            continue;
        }
        break;
    }
    if status < 0 {
        ExFreePoolWithTag(info, POOL_TAG);
        return (status, 0);
    }

    let mut cur = info as *const u8;
    let mut written = 0usize;
    let mut count = 0usize;
    loop {
        let next_off = read_unaligned(cur as *const u32) as usize;
        let pid = read_unaligned(cur.add(0x50) as *const u64) as u32;
        let ppid = read_unaligned(cur.add(0x58) as *const u64) as u32;
        let name_len = read_unaligned(cur.add(0x38) as *const u16) as usize;
        let name_ptr = read_unaligned(cur.add(0x40) as *const *const u16);

        if pid != 0 && count < max_entries {
            let e = out.add(written);
            write_unaligned(e as *mut u32, pid);
            write_unaligned(e.add(4) as *mut u32, ppid);
            let chars = core::cmp::min(name_len / 2, PROC_NAME_CHARS - 1);
            write_unaligned(e.add(8) as *mut u32, chars as u32);
            write_unaligned(e.add(12) as *mut u32, 0u32);
            let dst_name = e.add(16) as *mut u16;
            let mut i = 0;
            while i < PROC_NAME_CHARS {
                write_unaligned(dst_name.add(i), 0u16);
                i += 1;
            }
            let mut i = 0;
            while i < chars {
                write_unaligned(dst_name.add(i), read_unaligned(name_ptr.add(i)));
                i += 1;
            }
            written += PROC_ENTRY_SIZE;
            count += 1;
        } else if count >= max_entries {
            break;
        }
        if next_off == 0 || next_off > 0x100000 {
            break;
        }
        cur = cur.add(next_off);
    }
    ExFreePoolWithTag(info, POOL_TAG);
    (STATUS_SUCCESS, written)
}

unsafe extern "system" fn dispatch_create(_device: *mut c_void, irp: *mut IRP) -> NTSTATUS {
    complete(irp, STATUS_SUCCESS, 0)
}

unsafe extern "system" fn dispatch_ioctl(_device: *mut c_void, irp: *mut IRP) -> NTSTATUS {
    let p = &mut *irp;
    let requestor_mode = p.RequestorMode;
    let debug_priv = LUID { LowPart: SE_DEBUG_PRIVILEGE, HighPart: 0 };
    if SeSinglePrivilegeCheck(debug_priv, requestor_mode) == 0 {
        return complete(irp, STATUS_ACCESS_DENIED, 0);
    }

    let stack = p.Tail.CurrentStackLocation;
    if stack.is_null() {
        return complete(irp, STATUS_INVALID_PARAMETER, 0);
    }
    let s = &*stack;
    let code = s.ioctl_code();
    let in_len = s.ioctl_input_len() as usize;
    let out_len = s.ioctl_output_len() as usize;
    let sysbuf = p.AssociatedIrp as *mut u8;

    match code {
        IOCTL_PC_PING => {
            if out_len >= 4 && !sysbuf.is_null() {
                write_unaligned(sysbuf as *mut u32, DRIVER_VERSION);
                complete(irp, STATUS_SUCCESS, 4)
            } else {
                complete(irp, STATUS_BUFFER_TOO_SMALL, 0)
            }
        }
        IOCTL_PC_KILL_PROCESS => {
            if in_len < 8 || sysbuf.is_null() {
                return complete(irp, STATUS_INVALID_PARAMETER, 0);
            }
            let pid = read_unaligned(sysbuf as *const u32);
            let status = kill_process(pid);
            if out_len >= 8 {
                write_unaligned(sysbuf as *mut i32, status);
                write_unaligned(sysbuf.add(4) as *mut u32, 0u32);
                complete(irp, STATUS_SUCCESS, 8)
            } else {
                complete(irp, if status >= 0 { STATUS_SUCCESS } else { status }, 0)
            }
        }
        IOCTL_PC_ENUM_PROCESSES => {
            if sysbuf.is_null() {
                return complete(irp, STATUS_INVALID_PARAMETER, 0);
            }
            let limit = if in_len >= 4 {
                read_unaligned(sysbuf as *const u32)
            } else {
                0
            };
            let (status, written) = enum_processes(sysbuf, out_len as u32, limit);
            complete(irp, status, written)
        }
        _ => complete(irp, STATUS_INVALID_PARAMETER, 0),
    }
}

unsafe extern "system" fn driver_unload(_driver: *mut DRIVER_OBJECT) {
    let mut buf = [0u16; 64];
    let mut s = UNICODE_STRING { Length: 0, MaximumLength: 0, Buffer: null_mut() };
    init_unicode(&mut s, &mut buf, SYMLINK_NAME);
    IoDeleteSymbolicLink(&mut s);
    if !DEVICE_OBJECT.is_null() {
        IoDeleteDevice(DEVICE_OBJECT);
        DEVICE_OBJECT = null_mut();
    }
}

#[no_mangle]
pub unsafe extern "system" fn DriverEntry(
    driver_object: *mut DRIVER_OBJECT,
    _registry_path: *mut UNICODE_STRING,
) -> NTSTATUS {
    let drv = &mut *driver_object;

    let mut dev_buf = [0u16; 64];
    let mut dev_name = UNICODE_STRING { Length: 0, MaximumLength: 0, Buffer: null_mut() };
    init_unicode(&mut dev_name, &mut dev_buf, DEVICE_NAME);

    let mut sddl_buf = [0u16; 128];
    let mut sddl = UNICODE_STRING { Length: 0, MaximumLength: 0, Buffer: null_mut() };
    init_unicode(&mut sddl, &mut sddl_buf, DEVICE_SDDL);

    let mut device: *mut c_void = null_mut();
    let mut status = IoCreateDeviceSecure(
        driver_object,
        0,
        &mut dev_name,
        FILE_DEVICE_UNKNOWN,
        0,
        0,
        &mut sddl,
        &DEVICE_CLASS_GUID,
        &mut device,
    );
    if status < 0 {
        // Fallback for environments where IoCreateDeviceSecure is unavailable.
        status = IoCreateDevice(
            driver_object,
            0,
            &mut dev_name,
            FILE_DEVICE_UNKNOWN,
            0,
            0,
            &mut device,
        );
    }
    if status < 0 {
        return status;
    }
    DEVICE_OBJECT = device;

    let mut link_buf = [0u16; 64];
    let mut link_name = UNICODE_STRING { Length: 0, MaximumLength: 0, Buffer: null_mut() };
    init_unicode(&mut link_name, &mut link_buf, SYMLINK_NAME);
    status = IoCreateSymbolicLink(&mut link_name, &mut dev_name);
    if status < 0 {
        IoDeleteDevice(device);
        DEVICE_OBJECT = null_mut();
        return status;
    }

    drv.DriverUnload = driver_unload as *mut c_void;
    drv.MajorFunction[IRP_MJ_CREATE] = dispatch_create as *mut c_void;
    drv.MajorFunction[IRP_MJ_CLOSE] = dispatch_create as *mut c_void;
    drv.MajorFunction[IRP_MJ_DEVICE_CONTROL] = dispatch_ioctl as *mut c_void;
    let _ = RtlInitUnicodeString; // keep import referenced for future use
    STATUS_SUCCESS
}

#[panic_handler]
fn panic(_info: &PanicInfo) -> ! {
    loop {
        core::hint::spin_loop();
    }
}

// ---------------------------------------------------------------------------
// Freestanding mem intrinsics (no CRT is linked into a kernel driver).
// ---------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn memcpy(dst: *mut c_void, src: *const c_void, n: usize) -> *mut c_void {
    let d = dst as *mut u8;
    let s = src as *const u8;
    let mut i = 0;
    while i < n {
        *d.add(i) = *s.add(i);
        i += 1;
    }
    dst
}

#[no_mangle]
pub unsafe extern "C" fn memmove(dst: *mut c_void, src: *const c_void, n: usize) -> *mut c_void {
    let d = dst as *mut u8;
    let s = src as *const u8;
    if (dst as usize) < (src as usize) {
        let mut i = 0;
        while i < n {
            *d.add(i) = *s.add(i);
            i += 1;
        }
    } else {
        let mut i = n;
        while i > 0 {
            i -= 1;
            *d.add(i) = *s.add(i);
        }
    }
    dst
}

#[no_mangle]
pub unsafe extern "C" fn memset(dst: *mut c_void, c: i32, n: usize) -> *mut c_void {
    let d = dst as *mut u8;
    let mut i = 0;
    while i < n {
        *d.add(i) = c as u8;
        i += 1;
    }
    dst
}

#[no_mangle]
pub unsafe extern "C" fn memcmp(a: *const c_void, b: *const c_void, n: usize) -> i32 {
    let x = a as *const u8;
    let y = b as *const u8;
    let mut i = 0;
    while i < n {
        let xa = *x.add(i);
        let yb = *y.add(i);
        if xa != yb {
            return if xa < yb { -1 } else { 1 };
        }
        i += 1;
    }
    0
}
