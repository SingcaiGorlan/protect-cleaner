# 多平台架构（Flutter 单代码 · 本机风险检测 + 垃圾清理）

## 目标

**每个平台都在本机检测自己的风险项并清理垃圾**，一套代码覆盖 Windows / macOS / Linux / Android（HarmonyOS 走 OpenHarmony Flutter 分支或 ArkUI 壳）。
UI 与业务逻辑用 **Flutter（Dart）** 重写；Windows 端保留现有 C# WPF + Rust 内核驱动的“深度自保护清理”作为可选增强。

## 为什么用 Flutter

| 方案 | Win/mac/Linux 桌面 | Android | HarmonyOS | 复用现有 C# | 结论 |
| --- | --- | --- | --- | --- | --- |
| **Flutter** | ✅ | ✅ 成熟 | ⚠️ 社区 OpenHarmony 分支 / ArkUI 壳 | ❌ Dart 重写 UI | **采用**：唯一同时覆盖 5 端的单代码 UI 方案 |
| Avalonia (.NET) | ✅ | ✅ | ❌ | ✅ | 备选（放弃鸿蒙） |
| .NET MAUI | ✅ Win / macOS Catalyst | ✅ | ❌ | ✅ | Linux 桌面不支持 |
| Compose Multiplatform | ✅ | ✅ | ⚠️ | ❌ | 可行，移动端生态弱于 Flutter |

## Flutter 应用结构（`app/`）

```
app/
├── pubspec.yaml                 # 无第三方依赖（仅 flutter SDK），离线可 pub get
├── lib/
│   ├── main.dart                # Material 3 双主题（深色 SLATE / 浅色 PAPER + 琥珀强调）
│   │                            # 首页两个 Tab：风险检测 / 垃圾清理
│   ├── models.dart              # RiskItem / RiskLevel / JunkGroup / 结果模型
│   ├── util.dart                # 平台名、字节格式化、已知厂商关键字匹配
│   ├── junk_scanner.dart        # 跨平台垃圾扫描与清理（按 OS 给出安全目录集合）
│   └── risk_scanner.dart        # 跨平台风险项检测与处置
└── test/engine_test.dart        # 单元测试（字节格式化、关键字、扫描/清理临时目录）
```

### 风险检测（本机）

| 平台 | 数据来源 | 风险分级 | 处置动作 |
| --- | --- | --- | --- |
| **Windows** | 调用同目录 / PATH 的 `pctl.exe scan --json`（服务、内核驱动、已知自保护家族、启动类型、签名者） | 高危/关注/普通（与 WPF 版一致） | 调用 `pctl.exe clean <名> --yes`（停止→杀进程→删服务/注册表→删文件/计划重启删除；需管理员） |
| **macOS** | `~/Library/LaunchAgents`、`/Library/LaunchAgents`、`/Library/LaunchDaemons`、`StartupItems`（解析 plist `Label`） | 已知厂商关键字=高危；第三方 LaunchDaemon/StartupItem=关注；第三方用户代理=普通；Apple 系统项跳过 | 移入 `~/.protectcleaner/quarantine/` 隔离 + `launchctl bootout`（可恢复） |
| **Linux** | `~/.config/autostart`、`/etc/xdg/autostart` 的 `.desktop`；`/etc/systemd/system/*.wants` 中已启用的第三方 `.service` | 已知厂商关键字=高危；第三方用户自启=关注；系统级第三方=普通；内置系统单元白名单跳过 | 移入 `~/.protectcleaner/quarantine/` + `systemctl disable --now <unit>` |
| **Android** | 原生 MethodChannel（Kotlin）：无障碍服务开启（`ENABLED_ACCESSIBILITY_SERVICES`）、设备管理器（`activeAdmins`）、悬浮窗（`SYSTEM_ALERT_WINDOW`）、安装未知应用（`REQUEST_INSTALL_PACKAGES`）、已知厂商应用（用户安装包名/名称关键字）；需 `QUERY_ALL_PACKAGES` | 打开对应系统设置页（无障碍 / 悬浮窗授权 / 安装未知应用 / 应用详情），用户处理后返回重新扫描 |
| **HarmonyOS** | 同 Android 思路，经 OpenHarmony Flutter 分支或 ArkUI 壳 + 原生通道实现（后续迭代） | — | — |

### 垃圾清理（本机，仅当前用户有权限的目录）

| 平台 | 清理分组 |
| --- | --- |
| Windows | TEMP / `%LOCALAPPDATA%\Temp`、Chrome/Edge Cache + Code Cache、CrashDumps、npm/pip/NuGet 缓存、INetCache、Firefox Profiles |
| macOS | `~/Library/Caches`、`~/Library/Logs`、Xcode DerivedData、TMPDIR |
| Linux | `~/.cache`（XDG）、`~/.local/share/Trash/files`、npm/cargo/gradle 缓存、临时目录 |
| Android | 应用自身 cache/code_cache/外部 cache；授予 **所有文件访问（MANAGE_EXTERNAL_STORAGE）** 后：其他应用 `Android/data/*/cache`、`code_cache`、相册缩略图 `DCIM/.thumbnails`、`Pictures/.thumbnails`（界面有授权引导条） |

清理实现要点：`dart:io` 递归统计大小与文件数；删除时跳过符号链接、只删除目录内容不删根目录、统计失败（占用/无权限）数量；UI 默认全选并二次确认，展示释放空间/删除文件数/跳过数量。

## 构建与发布（`.github/workflows/flutter-app.yml`）

触发：推 `v*` tag 或手动 `workflow_dispatch`（输入 version / channel）。`subosito/flutter-action@v2`（Flutter 3.27.4），每个 job 先 `flutter analyze` + `flutter test`，再构建并上传 Release 资产：

| Job | 命令 | 产物 |
| --- | --- | --- |
| windows | `flutter build windows --release` | `ProtectCleaner-App-<ver>-windows-x64.zip` |
| linux | apt 装 clang/cmake/ninja/gtk3 → `flutter build linux --release` | `ProtectCleaner-App-<ver>-linux-x64.tar.gz` |
| macos | `flutter build macos --release` | `ProtectCleaner-App-<ver>-macos.zip` |
| android | `flutter build apk --release` | `ProtectCleaner-App-<ver>-android.apk` |

HarmonyOS：OpenHarmony Flutter SDK 需 DevEco/本地工具链打包 HAP（见 `platforms/harmony/README.md`）；或直接用发布页 PWA。

## 与现有 Windows 原生版的关系

- **Windows 原生（WPF + Rust 驱动）**：保留完整能力（内核态终止受保护进程、Everything 风格界面、安装版/便携版）。
- **Flutter 应用（全平台）**：统一的本机风险检测 + 垃圾清理界面；Windows 上检测/清理风险项时调用同目录 `pctl.exe`，其余平台用各自系统机制。
- 旧版 macOS/Linux 过渡 CLI（`cli-cross`）与 Android WebView 壳可被 Flutter 版逐步替代。

## 本地验证（本机）

- `flutter analyze` / `flutter test` / `flutter build windows`（Windows 桌面侧需 VS C++ 工具链，本机未安装 VS，故本地以 analyze/test 为主；CI 负责四端构建）。
- `pctl.exe` 的 `scan --json` / `clean <名> --yes --no-color` 输出格式即 Flutter 端解析的接口（见 `references/cli.md`）。
