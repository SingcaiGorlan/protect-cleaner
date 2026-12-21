# ProtectCleaner

> **顽固自保护服务 / 内核驱动清理终端** —— Rust 内核驱动 × Everything 风格 WPF 界面 × 命令行 `pctl` × 发布-订阅式联网更新

[![Release](https://img.shields.io/github/v/release/SingcaiGorlan/protect-cleaner?label=release&color=ffc400&labelColor=161b23)](https://github.com/SingcaiGorlan/protect-cleaner/releases)
[![Release Page](https://img.shields.io/badge/page-singcaigorlan.github.io%2Fprotect--cleaner-ffc400?labelColor=161b23)](https://singcaigorlan.github.io/protect-cleaner/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-3b4758?labelColor=161b23)](#)
[![.NET](https://img.shields.io/badge/.NET-10-3b4758?labelColor=161b23)](#)

**发布页**：https://singcaigorlan.github.io/protect-cleaner/ ｜ **下载**：https://github.com/SingcaiGorlan/protect-cleaner/releases/latest ｜ **B站**：https://space.bilibili.com/ （占位，见[平台链接](#平台链接)）

![ProtectCleaner 演示](docs/demo.gif)

---

## 项目简介

**ProtectCleaner** 是一个面向 Windows 10 / 11 x64 的清理工具，针对国产客户端常见的“**自保护组件**”——
即由「用户态常驻服务 + 内核保护驱动」组成、通过 `ObRegisterCallbacks` 拦截句柄访问或直接守护进程，
导致任务管理器无法结束、服务删除后仍在运行、驱动文件删不掉的顽固组件（典型如 `AlibabaProtect` / `AliPaladin`、
反作弊驱动 `ACE` / `HoYoProtect` 等）。

工具把清理流程沉淀为可复用的工程：

- **只读扫描**：识别服务 / 内核驱动，按签名者、启动类型、路径与已知家族给出风险分级；
- **安全清理管线**：停止服务 → 结束关联进程（可借助内核驱动）→ 禁用并 `DeleteService` → 清理注册表 →
  删除文件（失败则 `takeown` / `icacls` 接管权限）→ 仍被占用则 `MoveFileEx` 计划重启后删除 → 复查；
- **图形界面**：Everything 风格 WPF 终端，即时搜索、密集可排序列表、键盘优先、右键菜单、6 套主题；
- **命令行 `pctl`**：与界面共享同一事件管线，支持 `--json` 与脚本退出码；
- **联网更新**：发布-订阅式清单源（GitHub Pages 上的 `update-manifest.json`）+ GitHub Releases 资产，SHA-256 校验后自动替换；
- **可复用的 Agent Skill**：本仓库同时是一份 `SKILL.md`，技能副本随附脚本与源码，可被 Pi 等 Agent 直接加载。

> 本项目是独立开源工具，与任何被清理组件的厂商无关；仅用于**本机授权设备**的维护场景。

## 功能特性

| 模块 | 说明 |
| --- | --- |
| Rust 内核驱动 | `ProtectCleaner.sys`（WDM / `no_std` / x64，约 11 KB，零 CRT 依赖）。通过 `IOCTL_PC_KILL_PROCESS` 在内核态结束受保护进程，`IOCTL_PC_ENUM_PROCESSES` 枚举进程；设备 SDDL 仅限管理员与 SYSTEM，并校验 `SeDebugPrivilege`。**无 WDK、无 Visual Studio 构建**（Rust GNU + mingw-w64 + 手写 `ntoskrnl.def`）。 |
| WPF 界面 | .NET 10，Everything 风格：即时搜索过滤（空格 AND 多关键字）、列头排序、紧凑/舒适密度、快捷键（F5 / Ctrl+F / Ctrl+A / Space / Del / Ctrl+E / Ctrl+C）、右键上下文菜单、CSV 导出、详情与日志面板。 |
| 多主题 | 6 套可实时切换并持久化：`Fluent Dark`、`Everything 经典`（白底蓝选中）、`Nord Dark`、`Solarized Light`、`Midnight Purple`、`OLED Black`。 |
| 发布-订阅事件总线 | `EventBus`：扫描 / 清理 / 驱动 / 主题 / 更新 / 日志事件；模块互不直接引用，界面与 CLI 共用同一管线。 |
| 命令行 `pctl` | `scan` / `clean` / `stop` / `kill` / `driver` / `update` / `export`，支持 `--json` 与退出码（0/1/2/3/10）。 |
| 联网更新 | 订阅 `update-manifest.json` 地址与频道（stable / beta）；流式下载 → SHA-256 校验 → staging → 退出后脚本替换重启。 |
| PowerShell 脚本 | `scripts/ProtectCleaner.ps1`（独立清理脚本，自动 UAC 提权）、`Scan-Similar.ps1`（同类组件扫描）、`Publish-Update.ps1`（发布端）。 |
| 自动构建发布 | GitHub Actions：推 `v*` tag 或手动触发 → 构建驱动 + 界面 + CLI → 创建 Release → 更新 Pages 清单。 |
| 发布网页 | `docs/index.html` 明日方舟风格发布终端（SLATE 深灰蓝 / PAPER 纸白双主题），实时读取清单渲染下载、SHA-256、更新日志。 |
| 图标 | 高对比琥珀黄底板 + 白盾 + 深色斜切带；`assets/icon.svg` → `icon.ico`（16..256）/ `icon.png`，已嵌入 `ProtectCleaner.exe`、`pctl.exe` 与网页 favicon。 |
| Skill | `SKILL.md` + `references/`：清理方法论、已知家族、IOCTL 协议、CLI、界面与更新协议、无 VS 构建环境说明。 |

## 清理管线（六步，界面与 CLI 共用）

| 步骤 | 做什么 | 作用 / 说明 |
| --- | --- | --- |
| 01 扫描识别 | 读取服务与驱动，按已知家族、签名者、启动方式、路径分级 | 输出高危 / 关注 / 普通，避免误删系统组件 |
| 02 停止服务 | `ControlService STOP` / `sc stop` | 停止用户态服务；停止失败通常意味着还有驱动保护 |
| 03 结束进程 | 结束服务 PID 与安装目录下的关联/守护进程 | 内核驱动已加载时优先内核态终止（`ZwTerminateProcess`），否则用户态 `Process.Kill` |
| 04 删除服务 | `Start=4` 禁用 → `DeleteService` / `sc delete` | 服务键残留时清理 `HKLM\SYSTEM\CurrentControlSet\Services\<名>` |
| 05 删除文件 | 删除安装目录 / 驱动文件 | 被拒绝时 `takeown` + `icacls` 接管权限重试 |
| 06 重启后清理 | `MoveFileEx(..., MOVEFILE_DELAY_UNTIL_REBOOT)` | 处理加载中的 `.sys` 等占用文件；复查并返回结果（CLI 退出码 3 = 需要重启） |

## 核心引擎 `pcl`（Everything 式文件索引与查询，Rust）

`core/` 是零第三方依赖的 Rust 核心（输出单个原生二进制 `pcl.exe`，约 437 KB）：并行遍历建立文件索引（大小/修改时间/类型，跳过符号链接与重解析点）并持久化，随后用 Everything 风格语法毫秒级查询。

```powershell
pcl index --root C:\                 # 建索引（本机实测：C:\ 79 万条目 / 656K 文件 / 97.6GB，17.4s，8 线程）
pcl query "ext:log size:>50MB" --sort size --desc --limit 10
pcl query "name:*.dll size:>100MB" --sort size --desc --json
pcl query "name:report date:week !temp" --stats
pcl query "is:dir" --foldersize --sort size --desc   # 目录递归大小（结果目录 size 返回子树合计）
pcl efu results.efu "ext:doc"                        # 导出 Everything 文件列表（EFU，可导入 Everything）
pcl http --port 8765 --bind 127.0.0.1               # HTTP 查询服务（GET /search 与 /info，ETP 替代）
pcl watch --root C:\                                 # 实时监控（ReadDirectoryChangesW），增量更新索引
pcl info
```

查询语法（对齐 Everything 核心）：空格 AND、`|` OR、`!`/`-` NOT、`( )`/`< >` 分组、`"带空格短语"`；`ext:log;tmp`、`size:>100MB`/`10MB..1GB`、`name:`、`path:`（全部支持 `*` `?` 通配）、`date:`/`dm:`、`dc:`（创建时间）、`da:`（访问时间）、`type:file|dir`、`len:`（文件名长度）、`empty:`（空文件）、`attrib:`（属性 R/H/S/A/D/C/E）、`content:`（文本子串，≤16MB 读前 2MB）、`dupe:`/`unique:`（按大小）、`case:`（区分大小写）、`whole:`/`ww:`（全词）、`regex:pattern`（正则：`^ $ . * + ? {m,n} [] () | \d \w \s`）；CLI 选项 `--case` `--whole` `--regex` `--foldersize`；PclSearch 工具栏有 **Aa / 全词 / 正则 / 文件夹大小 / 实时** 复选框与 **导出 EFU** 按钮，直接透传标志位。

实测（本机，索引 790,743 条目）：查询返回 **65–165 ms**（含读取 106MB 索引文件），索引建立 3.15s（用户目录 35 万条目）/ 17.4s（全盘 79 万条目）。`pcl.exe` 会随 Windows 便携包一起发布。

### PclSearch 桌面壳（Everything 风格，WPF 原生）

`shell/` 是基于 `pcl serve` 的 Everything 风格原型桌面壳（`PclSearch.exe`，随 Windows 便携包 `shell/` 目录发布）：

- 顶部搜索框置顶、边打字边出结果（110ms 防抖，常驻 `pcl serve` 进程免重复加载索引）
- 密集表格：名称 / 路径 / 大小 / 修改时间，列头点击排序（名称、大小、时间、路径），虚拟化支持大结果集（最多显示 1000 行）
- **命中高亮**：名称列对搜索词（普通词 / `name:` / `path:` / `content:` / `regex:` / 引号短语）自动高亮（金黄加粗）
- **文件夹大小**：勾选后目录项显示递归大小，并按目录大小参与 `size` 排序（`pcl --foldersize` / serve 标志位 `f`）
- **实时**：勾选后启动 `pcl watch` 子进程（ReadDirectoryChangesW 增量更新索引），`pcl serve` 每次查询前检测索引 mtime 自动重载，壳内每 2 秒自动刷新
- **导出 EFU**：把当前查询结果导出为 Everything 文件列表（`pcl efu`，SaveFileDialog），可导入 Everything 或其他工具
- 键盘：输入即搜、↑↓ 移动选中（焦点仍在搜索框）、Enter 打开、Ctrl+Enter 打开所在文件夹、Ctrl+C 复制路径、Ctrl+L 聚焦搜索、Esc 清空、F5 重建索引 `pcl index C:\`
- 快捷筛选按钮：全部 / 文件 / 目录 / 大文件>100MB / 今日修改 / 日志临时 / 缓存目录 / 安装包
- 右键菜单：打开 / 打开所在文件夹 / 复制路径 / 复制文件名；状态栏显示匹配数、总大小、查询耗时与索引条目数
- 刀片命令（壳内“空间 Top / 重复文件 / 垃圾清理”按钮，结果弹窗可复制）：
  - `pcl space --limit 20`：目录空间占用 Top（索引聚合，实测 298ms）
  - `pcl dup --min 5MB`：重复文件（大小 + 首尾 32KB 指纹；本机全盘 384 组 / 可节省 10.19GB）
  - `pcl junk [--clean]`：垃圾清理（基于索引匹配 Temp/浏览器缓存/开发缓存/崩溃转储/日志/回收站，默认预览，`--clean` 才删除；本机实测 636MB / 1294 文件，匹配 332ms）

## 下载与平台支持

从[发布页](https://singcaigorlan.github.io/protect-cleaner/)或 [Releases](https://github.com/SingcaiGorlan/protect-cleaner/releases/latest) 下载。每次发版由 GitHub Actions 自动产出：

| 平台 | 产物 | 功能范围 |
| --- | --- | --- |
| **Windows x64** | `ProtectCleaner-Setup-<ver>-win-x64.exe`（安装版：安装目录选择、快捷方式、卸载信息、静默 `/S /D=路径`）· `ProtectCleaner-<ver>-win-x64.zip`（便携版，解压即用） | **完整功能**：WPF 界面 + Rust 内核驱动 + `pctl.exe` + 联网更新 |
| **macOS / Linux / Android** | Flutter 应用 `ProtectCleaner-App-<ver>-*.zip/tar.gz/apk`（`app/`，CI 构建） | **本机**风险项检测（macOS launchd / Linux autostart+systemd）+ 垃圾清理（缓存/临时/日志） |
| **Android** | `ProtectCleaner-App-<ver>-android.apk`（Flutter） | 风险检测（无障碍/设备管理器/悬浮窗/安装未知应用/已知厂商应用）+ 垃圾清理（应用缓存、授权后其他应用外部缓存与缩略图）+ 工具箱 |
| **HarmonyOS** | PWA（“添加到主屏幕”）或 OpenHarmony Flutter / DevEco 套壳 | PWA / 壳应用 |

> 说明：清理/检测类工具需要面对各平台不同的系统机制。**Flutter 版应用（`app/`）在 Windows / macOS / Linux / Android 上本机检测并清理各自的风险项与垃圾文件**；Windows 额外保留原生 WPF + Rust 内核驱动的深度自保护清理（Flutter 版在 Windows 上调用同目录 `pctl.exe` 完成风险项处理）。架构与平台能力见 [`references/multi-platform.md`](references/multi-platform.md)。

## 快速开始

### 图形界面（推荐）

Windows 推荐运行**安装版** `ProtectCleaner-Setup-<ver>-win-x64.exe`（支持静默安装 `Setup.exe /S /D=C:\Path`，可从“应用和功能”卸载）；也可使用**便携版** `ProtectCleaner-<ver>-win-x64.zip`，解压后运行 `ProtectCleaner.exe`（自动请求管理员权限）。

1. 顶部搜索框实时过滤组件（`Ctrl+F` 聚焦、`Esc` 清空）；
2. 勾选目标（`空格` 切换勾选 / 双击行 / “选中高危” / 全选 / 反选）；
3. 点击 **清理所选（Del）** 或右键菜单执行单项操作；
4. 内核驱动仍加载时 `.sys` 会自动标记为“重启后删除”，重启后再次打开确认即可。

> 界面右上角状态栏显示驱动状态，可一键“安装驱动 / 卸载驱动”。驱动未签名，普通系统会拒绝加载（错误 577），
> 需要测试签名或正式签名；**不加载驱动时所有清理功能仍可正常使用**。

### 命令行 `pctl`

与界面同目录的 `pctl.exe`（管理员终端）——同一清理管线命令行化，支持 `--json` 与脚本退出码：

![pctl CLI 演示](docs/cli.png)

```powershell
pctl scan --high --running                        # 扫描（可 --json）
pctl clean AlibabaProtect --yes --path "C:\Program Files (x86)\AlibabaProtect"
pctl clean --high --yes                           # 清理全部高危项
pctl stop AliPaladin                              # 仅停止并禁用
pctl kill 2796                                    # 结束进程（优先内核态）
pctl driver status | install | uninstall
pctl update check | download | apply              # 联网更新（check 退出码 10 = 有新版本）
pctl export "$env:USERPROFILE\Desktop\report.csv" --high
```

完整命令、选项与退出码见 [`references/cli.md`](references/cli.md)。

### PowerShell 脚本

```powershell
powershell -ExecutionPolicy Bypass -File scripts\ProtectCleaner.ps1 `
    -Service AlibabaProtect,AliPaladin -Path 'C:\Program Files (x86)\AlibabaProtect' -ProcessName AlibabaProtect
powershell -ExecutionPolicy Bypass -File scripts\Scan-Similar.ps1
```

## 联网更新（发布-订阅式）

- **默认订阅源**：`https://singcaigorlan.github.io/protect-cleaner/update-manifest.json`
- **频道**：`stable` / `beta`
- 界面“检查更新”窗口或 CLI `--feed` 均可修改；必须填写清单 JSON 的**直链**。
- 发布端：`scripts/Publish-Update.ps1 -Version 1.0.3 -Channel stable -BaseUrl https://your-host/protect-cleaner`，
  或直接推送 tag 触发 GitHub Actions 自动发布：

```powershell
git tag v1.0.3
git push origin v1.0.3
```

清单格式、校验与应用流程见 [`references/ui-and-updates.md`](references/ui-and-updates.md)。

## 构建

无 Visual Studio / WDK 的完整构建链（本机工具链见 [`references/build-env.md`](references/build-env.md)）：

```powershell
# 内核驱动 -> bin\ProtectCleaner.sys
powershell -ExecutionPolicy Bypass -File driver\build.ps1

# 界面 + CLI -> bin\ui\ProtectCleaner.exe 与 pctl.exe
dotnet publish ui\ProtectCleaner.Ui.csproj -c Release -o bin\ui -p:Version=1.0.3
dotnet publish cli\ProtectCleaner.Cli.csproj -c Release -o bin\ui -p:Version=1.0.3

# 发布网页图标
powershell -ExecutionPolicy Bypass -File assets\make-icon.ps1
```

## 目录结构

```
protect-cleaner/
├── SKILL.md                     # Agent Skill 入口（Pi 可直接加载）
├── README.md
├── assets/                      # 图标源文件与生成脚本（svg / ico / png）
├── bin/                         # 本地构建产物（.gitignore 忽略）
├── cli/                         # Windows 命令行接口 pctl（含清理命令）
├── core/                        # Rust 核心：pcl 文件索引 + Everything 式查询引擎（零依赖）
├── shell/                       # PclSearch：Everything 风格 WPF 原生桌面壳（调用 pcl serve）
├── installer/                   # Windows 安装版（WinForms 安装器：安装/卸载/静默参数）
├── platforms/harmony/           # HarmonyOS 说明（PWA / DevEco 套壳）
├── docs/rules/rules.json        # 规则包（在线热更新：厂商关键字 + 平台垃圾目录规则）
├── app/                         # Flutter 应用（一套 Dart 代码：本机风险检测 + 垃圾清理，Win/mac/Linux/Android）
├── references/multi-platform.md # 多平台架构：Flutter 单代码 + 各平台本机检测/清理机制
├── docs/                        # GitHub Pages 发布网页 + demo.gif + update-manifest.json
├── driver/                      # Rust 内核驱动（Cargo.toml / ntoskrnl.def / build.ps1 / src/lib.rs）
├── ui/                          # C# WPF 界面源码（net10.0-windows）
├── scripts/                     # ProtectCleaner.ps1 / Scan-Similar.ps1 / Publish-Update.ps1
├── references/                  # 方法论、已知家族、IOCTL、CLI、界面与更新、构建环境、本机扫描结果
├── .github/workflows/release.yml# CI：构建 + Release + 更新 Pages 清单
└── NuGet.Config                 # 清除损坏的机器级 NuGet 回退目录
```

## 安全与免责声明

- 仅用于**你拥有或获授权维护**的设备；使用前请确认目标组件可以移除。
- **不要清理** Microsoft / Windows Defender / 系统自带服务，以及仍需使用的安全软件。
- 删除**反作弊驱动**（ACE / SGuard / HoYoProtect / BattlEye / Vanguard / EasyAntiCheat 等）后，
  对应游戏需要修复或重装才能启动；界面与 CLI 在执行前都会明确提示。
- 部分组件由仍安装的宿主客户端（旺旺 / 千牛 / 阿里云盘 / 游戏等）安装，客户端升级可能重新安装；
  根治方式是卸载宿主客户端或在其中关闭自启动/保护。
- 内核驱动为可选项，未签名驱动受系统签名策略限制；清理核心不依赖驱动。
- 工具不发起任何网络请求，联网仅发生在你主动“检查更新 / 下载更新”时；不写自启动项（除驱动服务本身，可一键卸载）。

## 平台链接

- **发布网页（GitHub Pages）**：https://singcaigorlan.github.io/protect-cleaner/
- **GitHub 仓库**：https://github.com/SingcaiGorlan/protect-cleaner
- **Releases / 下载**：https://github.com/SingcaiGorlan/protect-cleaner/releases
- **问题反馈（Issues）**：https://github.com/SingcaiGorlan/protect-cleaner/issues
- **GitHub 主页**：https://github.com/SingcaiGorlan
- **Bilibili（B站）**：https://space.bilibili.com/ <!-- TODO: 替换为作者 B 站主页或演示视频链接 -->
- **其他平台**：欢迎补充（博客 / 爱发电 / 公众号等）；发布网页顶部的 `SOCIAL_LINKS` 与本节链接保持同步即可。
