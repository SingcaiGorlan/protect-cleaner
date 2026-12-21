# ProtectCleaner

清理 Windows 上“结束不掉、删不掉”的自保护服务与内核驱动（如 AlibabaProtect / AliPaladin）的小工具。
同时也是一个可复用的 **Agent Skill**（`SKILL.md`）。

- **Rust 内核驱动**（`driver/`, no_std / WDM x64）— 内核态枚举与结束受保护进程；无 WDK、无 Visual Studio 构建
- **C# WPF 界面**（`ui/`, .NET 10）— 暗色现代界面：扫描候选组件、风险分级、一键清理、详情与日志
- **PowerShell 脚本**（`scripts/`）— 命令行清理（自动 UAC 提权）与同类组件扫描
- **Skill 文档**（`SKILL.md` + `references/`）— 方法论、已知家族、IOCTL 协议、构建环境

## 快速使用

```powershell
# 图形界面（自动请求管理员权限）
C:\Users\Gorlan\Desktop\protect-cleaner\bin\ui\ProtectCleaner.exe

# 命令行清理某个服务（自动 UAC 提权）
powershell -ExecutionPolicy Bypass -File scripts\ProtectCleaner.ps1 `
    -Service AlibabaProtect,AliPaladin -Path 'C:\Program Files (x86)\AlibabaProtect' -ProcessName AlibabaProtect

# 扫描系统中同类自保护/非微软签名组件，输出到桌面 similar-protect-scan.txt
powershell -ExecutionPolicy Bypass -File scripts\Scan-Similar.ps1
```

界面操作：右上角显示内核驱动状态（“安装并加载驱动”为可选项）→ “重新扫描” → 勾选项目 →
“清理所选”。内核驱动仍在内核中加载时，`.sys` 文件会被计划为**重启后删除**，重启后再次打
开界面确认。

## 目录结构

```
protect-cleaner/
├── SKILL.md                     # Agent Skill 入口（可复制到 ~/.agents/skills/protect-cleaner/）
├── README.md
├── bin/
│   ├── ProtectCleaner.sys       # 已编译驱动（Rust）
│   └── ui/ProtectCleaner.exe    # 已发布 WPF 界面 + 同目录 ProtectCleaner.sys
├── driver/
│   ├── Cargo.toml
│   ├── ntoskrnl.def             # 内核导入表定义（无 WDK 时生成 ntoskrnl.a）
│   ├── build.ps1                # 一键构建（Rust GNU + mingw gcc/dlltool）
│   └── src/lib.rs               # 驱动程序源码
├── ui/
│   ├── ProtectCleaner.Ui.csproj # net10.0-windows / UseWPF
│   ├── app.manifest             # requireAdministrator
│   ├── NuGet.Config             # 清除坏掉的机器级 NuGet 回退目录
│   ├── App.xaml(.cs), Theme.xaml
│   ├── MainWindow.xaml(.cs)
│   ├── Models.cs, Scanner.cs, Cleaner.cs, DriverClient.cs, Native.cs
└── references/
    ├── workflow.md              # 清除方法论 + AlibabaProtect 真实案例
    ├── known-families.md        # 已知家族 + 本机扫描结论
    ├── driver-ioctl.md          # 驱动 IOCTL 协议与签名说明
    ├── build-env.md             # 无 VS 工具链与踩坑记录
    └── system-scan-result.txt   # 本机扫描原始输出
```

## 清理流程

1. 停止服务 → 结束关联进程（优先内核驱动 IOCTL，否则用户态 `Process.Kill`）
2. 禁用服务（`Start=4`）→ `DeleteService` / `sc delete` → 清理服务注册表项
3. 删除安装目录（失败则 `takeown` + `icacls` 接管权限重试）
4. 仍被占用/加载的文件用 `MoveFileEx(..., MOVEFILE_DELAY_UNTIL_REBOOT)` 计划重启后删除
5. 复查并提示重启

## 风险提示

- 清理**反作弊驱动**（ACE / HoYoProtect / BattlEye / Vanguard / EAC）后，对应游戏无法启动，需修复/重装。
- 不要删除 Microsoft / Defender / 仍需要使用的安全软件。
- 本工具不做网络请求、不写自启动项（除内核驱动服务本身，且可一键卸载）。
- 内核驱动未签名：普通系统会以 **577 / 1275** 拒绝加载；需测试签名（`bcdedit /set testsigning on`、
  关闭 Secure Boot 并重启）或正式签名。驱动未加载时界面仍可正常完成用户态清理。

## 重建

见 `references/build-env.md`（本机无 Visual Studio：Rust GNU 工具链 + msys2 mingw-w64 + .NET 10）。
