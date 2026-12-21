# ProtectCleaner

清理 Windows 上“结束不掉、删不掉”的自保护服务与内核驱动（如 AlibabaProtect / AliPaladin）的小工具。
同时也是一个可复用的 **Agent Skill**（`SKILL.md`）。

- **Rust 内核驱动**（`driver/`, no_std / WDM x64）— 内核态枚举与结束受保护进程；无 WDK、无 Visual Studio 构建
- **C# WPF 界面**（`ui/`, .NET 10）— Everything 风格：即时搜索过滤、密集可排序列表、键盘快捷键、右键菜单、状态栏统计；6 套可切换主题 + 紧凑/舒适密度；发布-订阅事件总线；联网更新（订阅清单源 + 频道）
- **命令行接口 pctl.exe**（`cli/`）— 与界面同管线：scan / clean / stop / kill / driver / update / export，支持 `--json` 与脚本退出码
- **发布网页**（`docs/`，GitHub Pages）— 明日方舟风格发布终端，实时读取 `update-manifest.json`
- **PowerShell 脚本**（`scripts/`）— 命令行清理（自动 UAC 提权）、同类组件扫描、更新发布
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

界面操作：顶部搜索框实时过滤（Ctrl+F）→ 勾选项目（空格切换勾选 / 双击行）→ “清理所选”（Delete）。
右上角主题下拉可切换 6 套风格（Everything 经典 / Fluent Dark / Nord / Solarized / 紫 / OLED 黑），
“紧凑”切换行密度。状态栏右侧显示驱动状态与“安装驱动/卸载驱动”；“检查更新”打开联网更新窗口。

联网更新（发布-订阅）：更新订阅源填 GitHub Pages 上的清单直链
`https://singcaigorlan.github.io/protect-cleaner/update-manifest.json`，频道选 stable/beta。
发布：推 tag（`git tag v1.0.1 && git push origin v1.0.1`）触发 GitHub Actions 自动构建驱动 + 界面 + CLI、
创建 Release 并更新 `docs/update-manifest.json`；也可本地运行 `scripts/Publish-Update.ps1`。

命令行（`bin\ui\pctl.exe`，管理员终端）：

```powershell
pctl scan --high --running
pctl clean AlibabaProtect --yes --path "C:\Program Files (x86)\AlibabaProtect"
pctl update check        # 退出码 10 = 有新版本
pctl --help
```

内核驱动仍在内核中加载时，`.sys` 文件会被计划为**重启后删除**，重启后再次打开界面确认。

## 目录结构

```
protect-cleaner/
├── SKILL.md                     # Agent Skill 入口（可复制到 ~/.agents/skills/protect-cleaner/）
├── README.md
├── bin/
│   ├── ProtectCleaner.sys       # 已编译驱动（Rust）
│   └── ui/ProtectCleaner.exe    # 已发布 WPF 界面 + 同目录 ProtectCleaner.sys
├── scripts/Publish-Update.ps1   # 更新发布端：打包 UI+CLI + SHA-256 + 生成 update-manifest.json
├── cli/                         # 命令行接口 pctl（net10.0-windows 控制台）
├── assets/                      # 图标：icon.svg / icon.ico（16..256）/ icon.png / make-icon.ps1
├── docs/                        # GitHub Pages 发布网页（明日方舟风格）+ update-manifest.json
├── .github/workflows/release.yml# CI：打 tag v* 自动构建驱动/界面/CLI → Release → 更新清单
├── references/ui-and-updates.md # 界面/主题/快捷键/EventBus/联网更新协议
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
