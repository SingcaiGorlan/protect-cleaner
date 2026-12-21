# ProtectCleaner 内核驱动说明

源码：`driver/src/lib.rs`（Rust，`#![no_std]`，x64 WDM 驱动，无 CRT、无 WDK 头文件、无 Visual Studio）。
产物：`bin/ProtectCleaner.sys`（约 11 KB，Subsystem = Native，仅导入 `ntoskrnl.exe`）。

## 设备与安全

- 设备名：`\Device\ProtectCleaner`；符号链接：`\??\ProtectCleaner`（用户态 `\\.\ProtectCleaner`）
- 创建方式：`IoCreateDeviceSecure`，SDDL = `D:P(A;;GA;;;BA)(A;;GA;;;SY)`
  （仅 Administrators 与 SYSTEM 可打开；创建失败回退普通 `IoCreateDevice`）
- 每个 IOCTL 额外调用 `SeSinglePrivilegeCheck(LUID{LowPart=20}, Irp->RequestorMode)` 要求调用方
  持有**已启用**的 `SeDebugPrivilege`（提权管理员默认启用；界面启动时也会显式启用）
- 不创建线程、不发网络请求、不修改文件系统、不注册回调；卸载时删除符号链接与设备对象。

## IOCTL 协议（`CTL_CODE(FILE_DEVICE_UNKNOWN=0x22, fn, METHOD_BUFFERED=0, FILE_ANY_ACCESS=0)`）

| 名称 | 代码 | 输入 | 输出 |
| --- | --- | --- | --- |
| `IOCTL_PC_PING` | `0x0022E000` | 无 | `u32 version`（当前 `0x00010000` = 1.0） |
| `IOCTL_PC_KILL_PROCESS` | `0x0022E004` | `struct { u32 pid; u32 reserved; }` (8B) | `struct { i32 status; u32 reserved; }` (8B)，status 为 NTSTATUS（0 成功） |
| `IOCTL_PC_ENUM_PROCESSES` | `0x0022E008` | 可选 `struct { u32 maxEntries; u32 reserved; }` | 数组，每项 48 字节 |

进程枚举项（48 字节，小端）：
```
off 0  u32 pid
off 4  u32 ppid
off 8  u32 name_chars (<=15)
off 12 u32 reserved (0)
off 16 u16 name[16] (UTF-16, 0 填充)
```

## 实现要点

- `KILL`：`ZwOpenProcess(ProcessTerminate)`（内核态调用，`RequestorMode=KernelMode`，
  多数基于 `ObRegisterCallbacks` 的保护驱动不会对内核态句柄剥离权限）→ `ZwTerminateProcess` → `ZwClose`。
  拒绝 `pid==0/4`。失败时把 NTSTATUS 返回给用户态（界面会回退到 `Process.Kill`）。
- `ENUM`：`ZwQuerySystemInformation(SystemProcessInformation=5)`，解析
  `SYSTEM_PROCESS_INFORMATION`（x64：ImageName @0x38、UniqueProcessId @0x50、
  InheritedFromUniqueProcessId @0x58）。缓冲区用 `ExAllocatePoolWithTag(NonPagedPool)`。
- 结构体布局用编译期 `offset_of!` 断言锁死（x64 ABI）：
  `IRP.AssociatedIrp=0x18`、`IoStatus=0x30`、`RequestorMode=0x40`、`Tail=0x78`、
  `IRP.Tail.Overlay.CurrentStackLocation=0xB8`、`sizeof(IRP)=0xC8`、
  `IO_STACK_LOCATION.DeviceObject=0x20`、`sizeof=0x40`、`DRIVER_OBJECT.DriverUnload=0x68`、
  `MajorFunction=0x70`。布局参考 Wine `include/ddk/wdm.h`（与 Windows x64 一致）。
- 入口：`DriverEntry`（`#[no_mangle] extern "system"`），处理 `IRP_MJ_CREATE(0x00)`、
  `IRP_MJ_CLOSE(0x02)`、`IRP_MJ_DEVICE_CONTROL(0x0E)`，设置 `DriverUnload`。

## 构建（不需要 Visual Studio / WDK）

前提：Rust（`x86_64-pc-windows-gnu` 工具链）+ mingw-w64（gcc、dlltool、ld）。
本机路径见 `build-env.md`。执行：

```powershell
powershell -ExecutionPolicy Bypass -File driver\build.ps1
```

步骤：
1. `dlltool -m i386:x86-64 -k -d ntoskrnl.def -l ntoskrnl.a` 生成内核导入库
   （导出：IoCreateDevice(Secure)、IoCreateSymbolicLink、IoDeleteDevice/SymbolicLink、
   IofCompleteRequest、ZwOpenProcess、ZwTerminateProcess、ZwClose、ZwQuerySystemInformation、
   ExAllocatePoolWithTag、ExFreePoolWithTag、SeSinglePrivilegeCheck、RtlInitUnicodeString、DbgPrint）
2. `cargo build --release --target x86_64-pc-windows-gnu`（crate-type = staticlib）
3. `gcc -nostdlib -nostartfiles -Wl,--entry,DriverEntry -Wl,--subsystem,native -Wl,--image-base,0x140000000 ...`
   链接得到 `bin\ProtectCleaner.sys`

说明：PE 中无 `.reloc`（代码全部 RIP 相对寻址、无绝对地址重定位），
未设置 `RELOCS_STRIPPED`，加载器可将其映射到任意地址。

## 加载与签名

- 界面“安装并加载驱动”：复制到 `C:\Windows\System32\drivers\ProtectCleaner.sys`，
  创建内核服务 `ProtectCleaner`（`type= kernel`, `start= demand`,
  `binPath= \SystemRoot\System32\drivers\ProtectCleaner.sys`）并 `StartService`。
- 自签/未签名的驱动会被 DSE 拒绝：`sc start` 返回 **577 (ERROR_INVALID_IMAGE_HASH)**。
  测试途径：`bcdedit /set testsigning on`（需关闭 Secure Boot）并重启，
  可用自签证书 `signtool`/`makeappx`?（无 VS 时可用 `Inf2Cat`？不需要——测试模式下自签名即可，
  例如 `New-SelfSignedCertificate -Type CodeSigningCert` + `Set-AuthenticodeSignature`；
  注意 `Set-AuthenticodeSignature` 只签 PE 内嵌签名，测试模式接受自签名 PE 签名）。
- 驱动不可用时界面自动降级为纯用户态清理，功能不受影响（只是少了内核态结束进程能力）。

## 后续可扩展（按需）

- `IOCTL_PC_KILL_BY_NAME`、`IOCTL_PC_PROTECTED_QUERY`（检测哪些驱动注册了 Ob 回调）
- `IOCTL_PC_UNLOAD_DRIVER`（`ZwUnloadDriver`，用于卸载保护驱动而不重启）
- IOCTL 鉴权改为基于调用方令牌的 Administrators 组检查（当前 SDDL + SeDebugPrivilege 已足够）
