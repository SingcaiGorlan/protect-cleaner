# 多平台架构（Flutter 客户端 + Windows 远程代理）

## 为什么之前“其他平台只能打开发布页”

ProtectCleaner 的清理能力完全建立在 **Windows 专有机制** 上：SCM 服务控制（`OpenSCManager/DeleteService`）、
注册表（`HKLM\SYSTEM\CurrentControlSet\Services`）、内核驱动（`ProtectCleaner.sys`，WDM + `ObRegisterCallbacks` 对抗）、
Win32 句柄/进程 API。macOS / Linux / Android / HarmonyOS 上不存在这些对象，因此把现有 WPF 界面直接“打包”到那些平台
不可能获得可用的清理能力——之前的 dmg/deb/APK 只是发布页/更新客户端。

## 目标架构：一套 Flutter 代码 + Windows 代理

```
┌──────────────────────────── 跨平台客户端（Flutter，一套 Dart 代码）────────────────────────────┐
│  Windows 桌面 · macOS · Linux · Android · HarmonyOS(OpenHarmony Flutter / ArkUI 壳)            │
│  连接页(地址+Token/二维码) · 主机状态 · 扫描结果(风险分级/搜索) · 清理确认 · 清理日志 · 驱动/更新 │
└──────────────────────────────────────────┬──────────────────────────────────────────────────────┘
                                           │ 局域网 HTTP/JSON（X-PC-Token 鉴权）
┌──────────────────────────────────────────┴──────────────────────────────────────────────────────┐
│ Windows 主机：ProtectCleaner Agent                                                               │
│   pctl serve --port 8766 --bind 0.0.0.0 --token <token>                                          │
│   ├─ 复用现有 C# 核心：Scanner / Cleaner / DriverClient / UpdateService / EventBus                 │
│   ├─ 内核驱动 ProtectCleaner.sys（可选，内核态终止受保护进程）                                     │
│   └─ HTTP API: ping/status/scan/clean/stop/driver/update                                         │
└──────────────────────────────────────────────────────────────────────────────────────────────────┘
```

- **真正可用**：任意平台的手机/电脑连上局域网内自己的 Windows 主机，即可远程扫描、勾选清理、查看日志、安装驱动、检查更新。
- **单代码**：Flutter 覆盖 Windows/macOS/Linux/Android；HarmonyOS NEXT 走 OpenHarmony Flutter 分支或 ArkUI WebView/HTTP 壳。
- **可选增值**：macOS/Linux 客户端后续可加“本机自启动项管理”（launchd daemons/agents、systemd units）——与 Windows 清理互补，
  不依赖 Windows API，属于另一个模块。

### 为什么 Flutter（对比 Avalonia / MAUI / Compose Multiplatform）

| 方案 | Win/mac/Linux 桌面 | Android | HarmonyOS | 复用现有 C# 核心 | 结论 |
| --- | --- | --- | --- | --- | --- |
| **Flutter** | ✅ 官方桌面支持 | ✅ 成熟 | ⚠️ 社区 OpenHarmony 分支 / ArkUI 壳 | ❌ 需 Dart 重写 UI + HTTP 客户端 | **推荐：UI 一致、移动端成熟、唯一有鸿蒙路径** |
| Avalonia (.NET) | ✅ | ✅ | ❌ | ✅ 直接引用共享 C# 库 | 备选：不想引入 Dart 时选它，放弃鸿蒙 |
| .NET MAUI | ✅ Win/mac(Catalyst) | ✅ | ❌ | ✅ | Linux 桌面不支持，排除 |
| Compose Multiplatform | ✅ 桌面 | ✅ | ⚠️ 社区 | ❌ Kotlin 重写 | 可行但移动端生态弱于 Flutter |

结论：**用 Flutter 重构客户端 UI；引擎/驱动/清理核心保持 C# + Rust 不动**，通过 `pctl serve` 暴露 API。

## Windows Agent API（`pctl serve`）

启动：`pctl serve [--port 8766] [--bind 0.0.0.0|127.0.0.1] [--token <token>]`
（`--bind 0.0.0.0` 允许局域网连接；默认随机 8 位 hex token；清理类接口需要管理员权限终端）

鉴权：请求头 `X-PC-Token: <token>`（或查询参数 `?token=<token>`）。除 `/api/v1/ping` 外全部校验；失败返回 401 JSON。
CORS 已开放（`Access-Control-Allow-Origin: *`），Flutter Web/桌面/移动均可直接调用。

| 方法 | 路径 | 说明 | 返回（JSON） |
| --- | --- | --- | --- |
| GET | `/api/v1/ping` | 探活（无需 token） | `{ok,name,version,api}` |
| GET | `/api/v1/status` | 主机信息、驱动状态、订阅源 | `{ok,machine,user,os,arch,version,driverAvailable,driverVersion,driverText,feed}` |
| GET | `/api/v1/scan` | 扫描服务/驱动（同 CLI `scan --json`） | `{ok,count,items:[{name,displayName,kind,state,startMode,risk,riskLevel,pid,signer,path,note}]}` |
| POST | `/api/v1/clean` | 清理：`{"names":["ACE-GAME"]}` 或 `{"high":true}` | `{ok,rebootRequired,results:[{name,rebootRequired,summary}],logs:[...]}` |
| POST | `/api/v1/stop` | 仅停止并禁用：`{"name":"AliPaladin"}` | `{ok,name,stopped,disabled}` |
| GET | `/api/v1/driver` | 内核驱动状态 | `{ok,available,version,serviceState,text}` |
| POST | `/api/v1/driver/install` | 安装并加载驱动 | `{ok,message}` |
| POST | `/api/v1/driver/uninstall` | 卸载并删除驱动 | `{ok,message}` |
| GET | `/api/v1/update` | 检查更新（当前订阅源/频道） | `{ok,current,channel,hasUpdate,latest,released,notes,assets:[...]}` |

### 已验证（本地实测）

- `GET /api/v1/ping` → `{"ok":true,"name":"ProtectCleaner","version":"...","api":1}`
- 无 token 访问 `/api/v1/status` → `401`
- 带 `X-PC-Token` 访问 `/api/v1/status` → 返回主机名、OS、驱动状态等
- `GET /api/v1/scan` → `count=26`（与 CLI 一致）
- 未执行破坏性 clean；接口逻辑与 CLI 共用 `Cleaner.CleanAsync`

## Flutter 客户端规划（下一步）

目录：`app/`（Flutter 工程）

```
app/
├── pubspec.yaml
└── lib/
    ├── main.dart              # MaterialApp（暗色/纸白双主题，沿用发布页配色）
    ├── api/agent_client.dart  # HTTP 客户端（ping/status/scan/clean/...）
    ├── models/scan_item.dart
    ├── pages/connect_page.dart    # 输入 IP:端口 + Token（支持局域网扫描发现）
    ├── pages/host_page.dart       # 状态卡片 + 扫描 + 风险分级列表 + 搜索
    └── pages/clean_page.dart      # 勾选确认 + 清理日志 + 重启提示
```

构建矩阵（GitHub Actions，`subosito/flutter-action@v2`）：
- `flutter build windows`（windows runner）
- `flutter build macos`（macos runner）
- `flutter build linux`（ubuntu runner，apt 安装 clang cmake ninja-build libgtk-3-dev）
- `flutter build apk --release`（android）
- HarmonyOS：OpenHarmony Flutter SDK 在 DevEco / 本地打包 HAP；或 ArkUI 直接用 HTTP API 壳（`platforms/harmony`）

产物命名：`ProtectCleaner-<ver>-win-x64-flutter.zip` / `-macos.zip` / `-linux-x64.tar.gz` / `-android.apk`，
与现有 Windows 安装版/便携版并存（旧 WPF 版保留为 Windows 原生选项或逐步替换）。

## 现有产物定位（v1.1.x）

- Windows：WPF 界面 + `pctl` + 驱动 + 安装版/便携版（完整本机清理）
- macOS / Linux：`pctl` 跨平台 CLI（更新检查/下载）；**下一个版本起替换为 Flutter 客户端**
- Android：WebView 发布页（当前）；**下一个版本起替换为 Flutter 客户端 APK**
- HarmonyOS：PWA / DevEco 套壳；接入同一套 Flutter/ArkUI 客户端调用 Agent API
