# 已知自保护 / 反作弊 / 常驻家族

`ui/Scanner.cs` 的 `KnownFamilies` 与 `scripts/Scan-Similar.ps1` 使用同一份思路：按服务名 /
显示名 / 路径匹配。命中即标为“高危”，但**不代表一定要删除**（特别是反作弊驱动）。

| 匹配模式 | 家族 | 组件示例 | 说明 |
| --- | --- | --- | --- |
| `AlibabaProtect`, `AliPaladin` | 阿里自保护组件 | 服务 `AlibabaProtect`（Alibaba PC Safe Service）；驱动 `AliPaladin`（`AliPaladinEx64.sys`）；残留键 `HKLM\SOFTWARE\AliPaladinConfig`、`HKLM\SOFTWARE\WOW6432Node\AlibabaProtect`、`HKCU\SOFTWARE\Alibaba` | 由阿里旺旺/千牛/阿里云盘等安装；删除后宿主软件升级可能重装 |
| `HoYo`, `mhyprot` | 米哈游反作弊 | 驱动 `HoYoProtect`（`HoYoKProtect.sys`） | 原神/星铁等游戏使用；删除后游戏需修复 |
| `ACE-`, `AntiCheatExpert`, `SGuard` | 腾讯 ACE 反作弊 | 服务 `AntiCheatExpert Service`（`SGuardSvc64.exe`）、`AntiCheatExpert Protection`；驱动 `ACE-GAME`、`ACE-ADVT`、`ACE-SSC-DRV64`、`ACE-CORE*`、`ace-game-0` | 腾讯游戏使用；删后对应游戏需修复 |
| `TenProtect`, `TenTP`, `QQProtect`, `QQPC`, `QQPCTray` | 腾讯游戏保护 / 电脑管家 | `QQProtect.exe`、`QQPCRTP` | 视是否仍用 QQ/管家而定 |
| `qutmdrv`, `sysdiag`, `\b360\b`, `360[A-Za-z]` | 360 安全组件 | `360Safe`、`qutmdrv.sys`、`sysdiag.sys` | 安全软件，通常不应强删（先卸载） |
| `Kingsoft`, `ksafe`, `\bkav\b` | 金山毒霸 | `ksafe.exe`、`kav` 驱动 | 同上 |
| `BaiduProtect`, `baidup`, `Baidu` | 百度组件 | `BaiduProtect` | — |
| `Xunlei`, `ThunderPlatform` | 迅雷 | 迅雷下载引擎/更新服务 | 注意不要误匹配 “Thunderbolt”（已用 `ThunderPlatform` 规避） |
| `Sogou` | 搜狗输入法组件 | `SogouCloud.exe` 等 | 通常无需清理 |
| `Alipay`, `Aliedr`, `alibiz` | 支付宝安全组件 | `Aliedr.sys` 等 | — |
| `npgg`, `EasyAntiCheat`, `BEService`, `vgk`, `Vanguard`, `BattlEye`, `PGL` | 网游反作弊驱动 | EAC、BattlEye、Vanguard(`vgk.sys`) | 删后对应游戏无法启动 |

## 本机扫描结论（2026-12-21，详见 `system-scan-result.txt`）

1. **原目标已清理**：`AlibabaProtect` 服务/进程/目录已删除；`AliPaladin` 服务键已删、
   驱动已设为 Disabled，但 `.sys` 仍在内核中加载（重启后释放）。
2. **其他同类（均为 Stopped/Manual，非运行中）**：
   - 腾讯 ACE：服务 `AntiCheatExpert Service`、`AntiCheatExpert Protection`，
     驱动 `ACE-ADVT`、`ACE-GAME`、`ACE-SSC-DRV64`、`ACE-CORE10405`、`ACE-CORE20405`、`ACE-CORE30405`、`ace-game-0`
   - 米哈游：驱动 `HoYoProtect`（`C:\Windows\system32\HoYoKProtect.sys`）
3. **无其他正在运行的自保护驱动**。运行中的非微软内核驱动仅：
   `npcap`（Nmap）、`VBoxDrv/VBoxNetAdp/VBoxNetLwf/VBoxUSBMon`（Oracle, VirtualBox）——均为正常软件。
4. **常驻更新/许可服务（非自保护，未动）**：GoogleUpdater×2、Autodesk(AdskLicensing/CER)、
   Intel DSA/Collector/Telemetry/PresentMon/SUR、FlexNet Licensing、HPPrintScanDoctor、
   VMware USB 仲裁、usbipd、NI 的 LkCitadelServer/lkClassAds/lkTimeSync/niSvcLoc 等。
5. 与清理无关但识别到的：`TbtP2pShortcutService`、`nhi`（Intel Thunderbolt，曾因 “thunder”
   子串被误判为迅雷，已修正规则）、以及大量 Windows 目录签名组件（已按路径过滤）。

> 若要清理本机的 ACE / HoYoProtect，请先确认用户不再玩依赖它们的游戏。
