# 界面、主题与联网更新（发布-订阅架构）

## 1. 界面设计（参考 Everything 风格与理念）

- **即时搜索**：顶部搜索框实时过滤（多关键字空格分隔、AND 匹配 名称/显示名/路径/签名者/备注/状态），Ctrl+F 聚焦、Esc 清空，输入即结果、无“搜索”按钮。
- **密集列表**：默认紧凑行（22px），可切“紧凑 / 舒适”；列可点击排序（默认 风险↓ / 状态 / 名称），列头 + 行 + 单元格全部走主题资源。
- **键盘优先**：F5 重新扫描；Ctrl+F 搜索；Ctrl+A 全选当前视图；空格 / Ctrl+D 切换当前行勾选；Delete 清理所选；Ctrl+E 导出 CSV；Ctrl+C 复制路径；Esc 清空搜索。
- **右键上下文菜单**：清理此项 / 清理所选 / 停止并禁用服务 / 打开文件所在位置 / 复制服务名 / 复制路径 / 复制签名者 / 查看详情。
- **状态栏**：显示/总数、高危数、运行中数、已选数、扫描耗时、更新状态、驱动状态胶囊、安装/卸载驱动按钮。
- **可折叠面板**：详情（右栏）与运行日志（底部）可勾选开关，状态自动保存。
- **双击行**：切换该行勾选。
- **导出**：CSV（UTF-8 BOM，Excel 可直接打开），导出当前过滤后的视图。
- **其它**：过滤开关（仅高危 / 仅运行中 / 隐藏普通）、“选中高危”“全选”“反选”、清理按钮显示已勾选数量、清理进度条（状态栏提示 `[n/N]`）。

## 2. 多主题与密度

`ui/ThemeManager.cs` 定义 6 套配色，运行时替换 `Application.Resources` 中的调色板键（`*Brush`），XAML 全部使用 `DynamicResource`，切换即时生效并自动保存。

| Id | 名称 | 明暗 | 特点 |
| --- | --- | --- | --- |
| `fluent-dark` | Fluent Dark（深色） | 暗 | 默认，现代深蓝灰 |
| `everything-light` | Everything 经典（浅色） | 亮 | 白底黑字、蓝色选中条（#CCE8FF），致敬 Everything |
| `nord-dark` | Nord Dark | 暗 | 低饱和蓝灰，护眼 |
| `solarized-light` | Solarized Light | 亮 | 米色暖纸底 |
| `midnight-purple` | Midnight Purple（暗紫） | 暗 | 紫罗兰强调色 |
| `oled-black` | OLED Black（纯黑高对比） | 暗 | 纯黑背景、高对比，省电/OLED 友好 |

调色板键（`ThemeDef.Colors`）：`BgBrush, SurfaceBrush, Surface2Brush, BorderBrush, TextBrush, MutedBrush, AccentBrush, AccentHoverBrush, DangerBrush, WarnBrush, OkBrush, RowAltBrush, RowHoverBrush, RowSelectedBrush, HeaderBrush, HeaderTextBrush, ScrollThumbBrush, InputBgBrush, PillBgBrush`。

密度 token（`ThemeManager.Apply` 同时写入）：`CellFontSize, GridFontSize, CellPadding, HeaderPadding, RowMinHeight, ControlHeight, ButtonPadding, InputPadding`。

标题栏深浅模式：切主题时调用 `DwmSetWindowAttribute(hwnd, 20, dark)`。

设置持久化：`%LOCALAPPDATA%\ProtectCleaner\settings.json`（主题、密度、面板开关、窗口尺寸、更新订阅源/频道/自动检查）。

## 3. 发布-订阅（EventBus）

`ui/EventBus.cs`：`EventBus.Default.Subscribe<T>(handler, onUiThread)` 返回 `IDisposable`；`Publish<T>(evt)` 广播；订阅者异常被隔离；`onUiThread` 时通过 Dispatcher 派发。模块间不直接引用。

事件类型：

| 事件 | 发布者 | 主要订阅者 |
| --- | --- | --- |
| `ScanStarted` / `ScanCompleted(items, ms)` | `Scanner.Scan()` | MainWindow |
| `CleanStarted` / `CleanProgress(i,total,name,msg)` / `ItemCleaned` / `CleanCompleted` | `Cleaner.CleanAsync()` | MainWindow |
| `LogMessage(text)` | `Cleaner` / `MainWindow` | MainWindow 日志框 |
| `DriverStatusChanged(available, text)` | `DriverClient` | MainWindow 状态栏胶囊 |
| `ThemeChanged(id, compact)` | MainWindow（切主题） | MainWindow 标题栏 |
| `UpdateCheckStarted` / `UpdateCheckCompleted` / `UpdateProgress` / `UpdateDownloadCompleted` | `UpdateService` | MainWindow、UpdateWindow |

## 4. 联网更新（发布-订阅式更新源）

- **订阅端（客户端）**：设置 `UpdateFeedUrl`（manifest JSON 地址）+ `UpdateChannel`（stable / beta）+ `AutoCheckUpdates`。启动后台自动检查（静默），或点“检查更新”在 `UpdateWindow` 中手动检查/下载/应用。
- **发布端（发布者）**：`scripts/Publish-Update.ps1`：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Publish-Update.ps1 `
    -Version 1.1.0 -Channel stable `
    -BaseUrl https://example.com/protect-cleaner `
    -Notes "更新说明"
```

  脚本做四件事：`dotnet publish -p:Version=<Version>` → 打包 `ProtectCleaner-<Version>-win-x64.zip` →
  计算 SHA-256/大小并合并进 `update-manifest.json` 的对应频道 → 输出到 `dist\`（上传该目录到任意静态 HTTP(S) 即可）。

- **清单格式**（`update-manifest.json`，UTF-8 无 BOM）：

```json
{
  "schema": 1,
  "channels": {
    "stable": {
      "version": "1.2.0",
      "released": "2026-12-21T00:14:59Z",
      "notes": "更新说明",
      "assets": [
        { "rid": "win-x64", "file": "ProtectCleaner-1.2.0-win-x64.zip",
          "url": "http://127.0.0.1:8765/ProtectCleaner-1.2.0-win-x64.zip",
          "sha256": "<64 位小写 hex>", "size": 163815 }
      ]
    }
  }
}
```

- **客户端流程**（`ui/UpdateService.cs`）：
  1. `CheckAsync(url, channel)`：拉清单 → 取频道 → `Version > 当前程序集版本` 判定有新版本 → 发布 `UpdateCheckCompleted(HasUpdate, Info, Message)`。
  2. `DownloadAndStageAsync(info)`：流式下载并每 80KB 发布 `UpdateProgress(percent, status)` → 计算 SHA-256 与清单比对（不一致抛错拒绝）→ 解压到 `%LOCALAPPDATA%\ProtectCleaner\update\staging`（若 zip 只有一层目录会自动拍平）→ 校验 `ProtectCleaner.exe` 存在 → 写 `ready.txt` → 发布 `UpdateDownloadCompleted`。
  3. `ApplyAndExit()`：生成 `apply-update.ps1`（等待当前 PID 退出 → `robocopy staging install /E` → 重启 `ProtectCleaner.exe` → 自删除），隐藏启动它，然后 `Application.Shutdown()`。
- **已验证**（本地 `python -m http.server 8765` + `Publish-Update.ps1 -SkipBuild`）：
  清单 1.2.0 被识别 → 下载进度事件 0/50/100% → SHA-256 通过 → staging 中生成 `ProtectCleaner.exe` 与 `ready.txt`；
  把清单 sha256 改为全 0 时被拒绝（`SHA-256 校验失败`）；不存在的频道返回明确提示。
- **安全说明**：更新源建议使用 HTTPS；SHA-256 防传输/存储损坏；生产分发建议再对 zip 或 exe 做代码签名校验。更新包内同目录的 `ProtectCleaner.sys` 会随更新一起替换（驱动仍受系统签名策略约束）。
- **官方订阅源（默认）**：`https://singcaigorlan.github.io/protect-cleaner/update-manifest.json`（界面/CLI 默认已填；频道 `stable` / `beta`）。必须填 **update-manifest.json 直链**，填仓库网页地址会报“不是有效 JSON 清单”。
- **GitHub 自动化发布**（`.github/workflows/release.yml`）：推 `v*` tag 或手动 `workflow_dispatch`（输入 version/channel/notes）→
  windows-latest 安装 .NET 10 + MSYS2 mingw-w64 + Rust GNU target → `driver/build.ps1` 构建 `.sys` →
  `scripts/Publish-Update.ps1` 构建 UI+CLI、打包 zip、生成清单（资产 URL 指向 GitHub Release）→
  `softprops/action-gh-release` 创建 Release → 提交 `docs/update-manifest.json` 回 main（GitHub Pages 源为 main:/docs）。
- **发布网页**：`docs/index.html`（明日方舟风格：硬切角/警示条纹/终端读数/琥珀强调），提供 **SLATE 深灰蓝**（默认，避免纯黑看不清）
  与 **PAPER 纸白** 双主题（右上角切换，localStorage 记忆）；运行时 fetch 同目录 `update-manifest.json`
  渲染版本、下载按钮、大小、SHA-256、频道切换与更新日志；离线时回退到内置数据。站点 favicon/icon 来自 `assets/icon.png`、`docs/favicon.ico`。
- **演示 GIF 与社交链接**：`docs/demo.gif`（真实界面渲染合成，615KB）展示 4 个画面；页面顶部/`SOCIAL_LINKS` 与 README「平台链接」统一维护 GitHub / Releases / Issues / B站 / 其他平台链接。
- **图标**：`assets/icon.svg` 为设计源（切角深灰蓝底板 + 白色盾牌 + 琥珀斜切带），`assets/make-icon.ps1` 用 System.Drawing
  生成 `icon.ico`（16/24/32/48/64/128/256，PNG 压缩条目）与 `icon.png` / `icon-512.png`；已通过 `<ApplicationIcon>` 嵌入
  `ProtectCleaner.exe` 与 `pctl.exe`，WPF 窗口图标为 `Resources/icon.ico`。
- **CLI**：见 `references/cli.md`（`pctl.exe` 与界面同目录）。
- **注意**：更新流程只替换程序目录文件，不动 `settings.json` 与清理日志。
