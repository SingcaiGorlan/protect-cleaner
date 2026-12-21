# 本机工具链与重建说明（无 Visual Studio）

本机没有 VS / WDK，按以下方式搭好了完整构建链（2026-12-21 实测通过）：

## 组件与路径

| 组件 | 路径 | 版本 / 备注 |
| --- | --- | --- |
| Rust（rustup + GNU 工具链） | `D:\Program File\SDKs\Rust`（`RUSTUP_HOME=...\rustup`、`CARGO_HOME=...\cargo`） | 1.100.1 `stable-x86_64-pc-windows-gnu`，minimal profile；安装使用了 USTC 镜像 `https://mirrors.ustc.edu.cn/rust-static` |
| mingw-w64（gcc/ld/dlltool） | `D:\Program File\Tools\msys64\mingw64\bin` | 通过 msys2 `pacman -Sy --noconfirm --needed mingw-w64-x86_64-gcc` 安装（gcc 16.2.0） |
| .NET SDK | `C:\Program Files\dotnet` | 10.0.301，含 WPF 模板与 `Microsoft.WindowsDesktop.App.Ref` |
| LLVM（仅参考，未参与构建） | `D:\Program File\SDKs\LLVM` | 缺少 clang.exe / lld-link.exe |
| Windows Kits | `D:\Program File\SDKs\Windows Kits\10` | 只有 UM/UCRT 头，无 `km`（WDK 头/库），所以驱动不依赖 WDK |

## 环境变量（每次构建/运行命令行）

```powershell
$env:RUSTUP_HOME = 'D:\Program File\SDKs\Rust\rustup'
$env:CARGO_HOME  = 'D:\Program File\SDKs\Rust\cargo'
$env:RUSTUP_TOOLCHAIN = 'stable-x86_64-pc-windows-gnu'
$env:PATH = 'D:\Program File\SDKs\Rust\cargo\bin;D:\Program File\Tools\msys64\mingw64\bin;' + $env:PATH
```

## 重建

```powershell
# 1) 内核驱动（输出 ..\bin\ProtectCleaner.sys）
powershell -ExecutionPolicy Bypass -File "C:\Users\Gorlan\Desktop\protect-cleaner\driver\build.ps1"

# 2) WPF 界面（输出 ..\bin\ui\ProtectCleaner.exe）
cd "C:\Users\Gorlan\Desktop\protect-cleaner\ui"
dotnet publish -c Release -o ..\bin\ui
```

## 踩过的坑

1. **NuGet 回退目录错误**：机器级配置
   `C:\Program Files (x86)\NuGet\Config\Microsoft.VisualStudio.FallbackLocation.config`
   指向不存在的 `E:\Microsoft Visual Studio\NuGetPackages`，导致
   `ResolvePackageAssets` 报 `MSB4018 PackagingException`。
   解决：在项目目录放 `NuGet.Config`，内容 `<configuration><fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>`。
   （`ui\NuGet.Config` 已包含。）
2. **rustup 下载停在 24MB**：默认 `static.rust-lang.org` 很慢/挂起；
   用 `RUSTUP_DIST_SERVER=https://mirrors.ustc.edu.cn/rust-static`、
   `RUSTUP_UPDATE_ROOT=https://mirrors.ustc.edu.cn/rust-static/rustup` 后秒下 272MB。
   下载/构建放后台并轮询日志，避免被工具超时中止。
3. **PowerShell 5.1 传参**：`-Wl,--entry,DriverEntry` 会被 PS 当成逗号分隔的参数数组，必须加引号
   `'-Wl,--entry,DriverEntry'`。
4. **`D:\Program File\SDKs\Rust` 起初是空目录**（未真正安装过 Rust），是后来重新装的。
5. **`D:\Program File\Tools\msys64\mingw64` 是一个 52KB 的普通文件**（残留），导致 pacman 报
   “/mingw64 exists in filesystem”；删除该文件后安装成功。msys64 无 /dev/shm 的告警可忽略。
6. **Rust 结构体布局**：因无 WDK 头，x64 `IRP`/`IO_STACK_LOCATION`/`DRIVER_OBJECT` 字段偏移
   通过 Wine `include/ddk/wdm.h`（`https://raw.githubusercontent.com/wine-mirror/wine/master/include/ddk/wdm.h`）
   核对，并在 `lib.rs` 中用 `const _: () = { assert!(offset_of!(...) == ...) }` 固化。
7. **签名检测**：.NET `X509Certificate.CreateFromSignedFile` 对目录签名的 Windows 系统文件会失败，
   所以扫描器先按 `%SystemRoot%` 路径把系统组件过滤掉，再对其它文件读取内嵌签名。

## 验证产物

- `bin\ProtectCleaner.sys`：11,405 字节；`objdump -p` 显示 Subsystem=NT native、
  AddressOfEntryPoint=0x1000（DriverEntry）、导入表仅 `ntoskrnl.exe` 的 13 个函数、
  `.pdata/.xdata` 展开信息完整、无 `.reloc`（全 RIP 相对，无需重定位）。
- `bin\ui\ProtectCleaner.exe`：.NET 10 WPF，`app.manifest` 为 `requireAdministrator`，
  依赖 `ProtectCleaner.sys` 同目录部署。
- 扫描器已在控制台冒烟测试：本机 26 项候选（高危 10：ACE 系列 + HoYoProtect；
  其余为 Intel/Autodesk/VMware/Google/HP/FlexNet/usbipd 等正常运行的服务）。
