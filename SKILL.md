---
name: protect-cleaner
description: 识别并清理 Windows 上无法结束/无法删除的自保护服务、内核驱动和常驻进程（如 AlibabaProtect/AliPaladin、反作弊驱动等）。适用于：任务管理器结束进程失败、服务删除后仍运行、驱动文件删不掉、需要排查其他类似自保护组件，或需要使用/构建本技能附带的 Rust 内核驱动 + C# WPF 清理工具。
---

# ProtectCleaner — 顽固自保护组件清理

面向 Windows 的“自保护组件”排查与清理工作流。典型目标是国产客户端的常驻保护模块：
用户态服务（如 `AlibabaProtect`） + 内核驱动（如 `AliPaladin` / `AliPaladinEx64.sys`）组合，
驱动通过 `ObRegisterCallbacks` 拦截句柄访问，导致任务管理器无法结束进程、文件无法删除。

本技能目录同时包含一个完整工具：

| 路径 | 内容 |
| --- | --- |
| `bin/ui/ProtectCleaner.exe` | 现代 C# WPF 界面（需管理员，清单已 requireAdministrator） |
| `bin/ProtectCleaner.sys` | Rust 编写的 x64 内核驱动（WDM / no_std，无 WDK、无 VS 构建） |
| `bin/ui/pctl.exe` | 命令行接口（scan / clean / stop / kill / driver / update / export，`--json`、退出码） |
| `scripts/ProtectCleaner.ps1` | 通用命令行清理脚本（自动 UAC 提权，可独立使用） |
| `scripts/Scan-Similar.ps1` | 扫描系统里同类自保护/非微软签名的服务、驱动与进程 |
| `scripts/Publish-Update.ps1` | 更新发布端：打包 UI+CLI、算 SHA-256、合并 update-manifest.json |
| `docs/` | GitHub Pages 发布网页（明日方舟风格，实时读清单） |
| `.github/workflows/release.yml` | CI：tag v* → 构建驱动/UI/CLI → Release → 提交清单 |
| `driver/` | Rust 驱动源码与 `build.ps1` |
| `ui/` | C# WPF 界面源码（.NET 10）：Everything 风格 + 6 主题 + EventBus 发布订阅 + 联网更新 |
| `references/` | 方法论、已知家族清单、IOCTL 协议、本机工具链说明、实际扫描结果 |

## 何时使用

- 某个服务/进程结束不掉、禁用后仍运行、文件被占用或“拒绝访问”删不掉。
- 想把“清理这类问题”的流程复用到其他机器或其他同类组件。
- 想查看本机还有哪些类似的高权限常驻组件（反作弊驱动、更新器、厂商保护模块等）。

## 标准流程

1. **只读排查（不修改系统）**
   - 用 `scripts/Scan-Similar.ps1` 生成报告（写桌面 `similar-protect-scan.txt`），
     或直接打开 `ProtectCleaner.exe`（自动提权）点“重新扫描”，界面会把候选组件按
     高危 / 关注 / 普通 分类，并显示签名者、状态、启动类型、路径。
   - 判定“两层结构”：用户态服务（SCM 服务） + 常驻/内核驱动（`Win32_SystemDriver`）。
     驱动若为自动启动且非微软签名，几乎都具备自保护能力。
   - 同时检查计划任务、启动项、Run 键是否有拉起逻辑；检查 `RunOnce` 是否被占用。

2. **确认要清理的目标**（务必先和用户确认；见“安全守则”）。

3. **清理**（二选一）
   - 图形界面：运行 `bin\ui\ProtectCleaner.exe` → 顶部搜索框即时过滤 → 勾选项目（空格/双击）→ “清理所选”（Delete）。
     右键菜单可复制服务名/路径/签名者、打开位置、查看详情；主题与密度自动保存。
   - CLI（管理员终端）：`pctl scan --high` / `pctl clean <服务名> --yes` / `pctl kill <PID>` / `pctl update check`（见 `references/cli.md`）
   - PowerShell：`powershell -ExecutionPolicy Bypass -File scripts\ProtectCleaner.ps1 -Service <服务名,...> -Path <目录...> -ProcessName <进程名...>`
   - 顺序（界面与脚本一致）：
     1. 停止服务（`ControlService STOP` / `sc stop`）
     2. 结束关联进程（有内核驱动辅助时优先用驱动 IOCTL，否则 `Process.Kill`）
     3. 禁用并 `DeleteService` / `sc delete`，删不掉则删服务注册表项
     4. 删除文件/目录；失败则 `takeown` + `icacls` 接管权限后重试
     5. 仍被占用（典型是加载中的 `.sys`）→ `MoveFileEx(..., MOVEFILE_DELAY_UNTIL_REBOOT)` 计划重启后删除
     6. 重新扫描/复查，有残留则提示重启

4. **验证**：重启后再运行界面或 `scripts/ProtectCleaner.ps1` 的检查段，确认服务、驱动、文件、注册表项全部消失。
   已加载的内核驱动无法在运行期删除自身文件，**重启是必需步骤**，不要反复重试删除。

5. **可选：启用内核驱动**（用于结束被保护驱动拦截、用户态杀不掉的进程）
   - 界面右上角“安装并加载驱动”，或手动 `sc create ProtectCleaner type= kernel binPath= \SystemRoot\System32\drivers\ProtectCleaner.sys` + `sc start`。
   - 驱动未签名，普通系统会报 **错误 577 / 1275**。需要测试签名（`bcdedit /set testsigning on` + 关闭 Secure Boot + 重启）
     或给 `.sys` 正式签名。**未加载驱动时界面/脚本仍能完成绝大多数清理**，驱动只是增强项。

## 安全守则（必须遵守）

- **不要碰** Microsoft / Windows Defender / 系统自带服务，以及用户明确需要保留的安全软件。
- **反作弊驱动**（ACE / SGuard / HoYoProtect / BattlEye / Vanguard / EasyAntiCheat 等）删除后，
  对应游戏将无法启动（需修复或重装游戏）。清理前必须提示用户并得到确认。
- 不要批量删除启动类型为“手动/已停止”且没有已知家族特征的组件；界面中它们默认只是“关注/普通”。
- 每次清理前先记录：服务名、DisplayName、ImagePath、驱动路径、签名者、PID。日志写到
  `%USERPROFILE%\Desktop\protect-cleaner-cleanup.log`（UI 日志在窗口底部，可复制）。
- 只在本机用户授权下操作；脚本/驱动不发任何网络请求、不写启动项、不驻留。
- 若某组件来自仍安装着的阿里/腾讯/米哈游客户端，删除后客户端升级可能重新安装它；
  根治办法是卸载对应客户端或在客户端设置里关闭“开机启动/安全保护”。

## 常见坑

- **bash 传 PowerShell 单行命令会被展开**（`$_`、引号、`$var` 被吞）：写成 `.ps1` 文件再 `powershell -File` 执行。
- **提权**：`Start-Process -Verb RunAs -FilePath xxx.bat` 经常无效；改成
  `Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File',...` 并让脚本自己再跑一遍。
- **驱动已加载时 `sc delete` 成功但服务仍显示 Running**：正常（标记删除），重启后消失。
- **`MoveFileEx` 推迟删除**比 RunOnce 可靠（smss 以 SYSTEM 身份在重启时执行，无需提权）。
- **不要用 RunOnce 跑需要管理员的清理命令**：RunOnce 以普通用户权限登录执行，会静默失败。
- **目录已删但进程仍在**：先杀进程再删文件；若保护驱动仍在运行，需先禁用/删除驱动并重启。

## 参考文档

- `references/workflow.md` — 详细方法论与真实案例（AlibabaProtect/AliPaladin）逐步记录
- `references/known-families.md` — 已知自保护/反作弊家族及本机扫描结论
- `references/driver-ioctl.md` — 驱动 IOCTL 协议、安全检查、构建与签名说明
- `references/ui-and-updates.md` — 界面风格/主题、快捷键、EventBus 事件、联网更新（清单订阅/发布）协议
- `references/cli.md` — pctl 命令行接口：命令、选项、退出码与示例
- `references/build-env.md` — 本机无 VS 工具链（Rust GNU + mingw + dotnet）与重建命令
- `references/system-scan-result.txt` — 本机最近一次系统扫描原始报告
