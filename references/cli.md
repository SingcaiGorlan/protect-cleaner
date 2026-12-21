# 命令行接口 pctl（CLI）

`pctl.exe` 与 `ProtectCleaner.exe` 同目录发布（`bin\ui\pctl.exe`，压缩包内同样包含）。
它与 WPF 界面共用同一套扫描器、清理管线、事件总线（EventBus）与更新服务（源码在 `ui/`，CLI 项目在 `cli/` 通过链接编译共享）。

## 全局约定

- 需要管理员权限的命令：`clean`、`stop`、`driver install/uninstall`（请从“以管理员身份运行”的终端执行）。
- 全局选项：`-q, --quiet`、`--no-color`（或环境变量 `NO_COLOR`）、`--json`（`scan` / `driver status` / `update check`）。
- 退出码：`0` 成功；`1` 失败或取消；`2` 用法错误；`3` 清理完成但有内容需要重启；`10` `update check` 发现新版本。
- 日志/进度通过 EventBus 事件（`LogMessage` / `CleanProgress` / `UpdateProgress` …）流式输出到控制台；`--quiet` 仅保留结果行。

## 命令

| 命令 | 说明 |
| --- | --- |
| `pctl scan [--json] [--high] [--running] [--filter <词>]` | 扫描服务/驱动并输出候选列表（风险、类型、状态、启动、PID、签名者、名称、路径） |
| `pctl clean <服务名...> [--yes] [--path <目录>]` | 清理指定服务/驱动（停止→杀进程→禁用→删除服务→删注册表→删文件，失败则计划重启删除） |
| `pctl clean --high [--yes]` | 清理当前扫描结果中的全部高危项（须 `--yes` 或交互确认） |
| `pctl stop <服务名...>` | 仅停止并设为禁用（不删文件/注册表） |
| `pctl kill <PID...>` | 结束进程（驱动已加载时优先内核态，否则用户态 `Process.Kill`） |
| `pctl driver <status\|install\|uninstall> [--json]` | 内核驱动状态/安装并加载/卸载 |
| `pctl update <check\|download\|apply> [--feed <url>] [--channel stable\|beta] [--json]` | 联网更新：检查 / 下载并校验（SHA-256）/ 应用（启动替换脚本并退出） |
| `pctl export <文件.csv> [--high] [--running] [--filter <词>]` | 导出扫描结果（UTF-8 BOM CSV） |
| `pctl serve [--port 8766] [--bind 0.0.0.0] [--token <token>]` | 启动局域网 HTTP JSON Agent（供 Flutter 跨平台客户端远程扫描/清理），接口见 `references/multi-platform.md` |
| `pctl --version` / `pctl --help` | 版本 / 帮助 |

## 示例

```powershell
pctl scan --high --running
pctl scan --json --filter ace
pctl clean AlibabaProtect --yes --path "C:\Program Files (x86)\AlibabaProtect"
pctl clean --high --yes
pctl stop AliPaladin
pctl kill 2796
pctl driver status
pctl driver install
pctl update check                     # 退出码 10 = 有新版本
pctl update download --channel stable
pctl update apply
pctl export "$env:USERPROFILE\Desktop\report.csv" --high
```

## 更新默认订阅源

`pctl update` 与界面默认订阅源均为：

```
https://singcaigorlan.github.io/protect-cleaner/update-manifest.json
```

可在 `--feed` 覆盖；也可在界面“检查更新”窗口或 `%LOCALAPPDATA%\ProtectCleaner\settings.json` 的
`UpdateFeedUrl` / `UpdateChannel` 中修改。填写的必须是 **update-manifest.json 的直链**（不是仓库网页地址）。
