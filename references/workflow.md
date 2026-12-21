# 清理方法论与案例记录

## 1. 识别：什么是“自保护组件”

典型结构（两层，有时三层）：

| 层 | 例子 | 作用 |
| --- | --- | --- |
| 用户态服务（SCM 服务） | `AlibabaProtect`（Alibaba PC Safe Service） | 常驻、定时拉起、守护 |
| 内核驱动（SCM 内核服务） | `AliPaladin`（`\??\C:\WINDOWS\system32\drivers\AliPaladinEx64.sys`） | `ObRegisterCallbacks` 剥离 `PROCESS_TERMINATE` 等权限；拦截删除；自我保护 |
| 计划任务 / Run 键 / 服务恢复策略 | 少见，需逐一排查 | 拉起已停止的服务 |

判据（界面 `Scanner.cs` 即按此打分）：

- 家族名匹配（见 `known-families.md`）→ 高危
- 内核驱动 + Boot/System/Auto 启动 + 非微软签名（或目录签名不明）→ 高危
- 自动启动的 Win32 服务，位于 ProgramData/AppData/Users/Temp → 高危
- 自动启动的非微软签名服务（Program Files 等）→ 关注
- 其余非 Windows 目录的非微软组件 → 普通

注意：Windows 自带组件多为**目录签名（catalog）**，`X509Certificate.CreateFromSignedFile`
读不到签名者，不能据此判为“未签名”——要结合路径（`C:\Windows\...`）判断。

## 2. 只读排查命令（PowerShell）

```powershell
# 服务与内核驱动
Get-CimInstance Win32_Service | Where-Object { $_.Name -match 'Alibaba|AliPaladin' }
Get-CimInstance Win32_SystemDriver | Where-Object { $_.Name -match 'Alibaba|AliPaladin' }
sc.exe qc AlibabaProtect ; sc.exe qc AliPaladin
sc.exe query AliPaladin

# 对应注册表
Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\AliPaladin'

# 是否存在拉起（应为空）
Get-ScheduledTask | Where-Object { $_.Actions.Execute -match 'Alibaba' }
Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' |
  Get-Member -MemberType NoteProperty | Where-Object Name -match 'Alibaba'
```

## 3. 清理步骤（已验证）

1. `sc.exe delete <服务名>`（内核驱动会返回 SUCCESS 但标记删除，重启后真正消失）
2. 停止/结束用户态服务进程（`Stop-Process -Force` 或：`taskkill /F /PID <pid>`）
3. 删除服务注册表项 `HKLM\SYSTEM\CurrentControlSet\Services\<名>`（如仍存在）
4. 删除安装目录（如 `C:\Program Files (x86)\AlibabaProtect`）；失败则 `takeown` + `icacls` 再删
5. 删除残留厂商键（示例：`HKLM\SOFTWARE\AliPaladinConfig`、`HKLM\SOFTWARE\WOW6432Node\AlibabaProtect`、`HKCU\SOFTWARE\Alibaba`）——**先确认属于该组件再删**
6. 加载中的 `.sys` 文件：`MoveFileExW(path, NULL, MOVEFILE_DELAY_UNTIL_REBOOT)`（或界面“清理”自动做）
7. 重启 → 复查

## 4. 提权要点

- 当前 shell 往往是非管理员：脚本/界面自己处理提权。
- 有效方式：`Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File',"<ps1>" -Wait`
- 无效方式：`Start-Process -Verb RunAs -FilePath xxx.bat`（在本机验证 exit=0 但未执行或立即退出）
- 需要在 bash 里跑 PowerShell 时：先把命令写成 `.ps1` 文件（heredoc 用 `<<'EOF'` 防止 `$` 被展开），再 `powershell -NoProfile -ExecutionPolicy Bypass -File xxx.ps1`。
- 较长的下载/构建任务应放后台（`Start-Process ... -RedirectStandardOutput/Err`）并轮询日志，否则会被工具的超时/无输出中止。

## 5. 真实案例（本机，2026-12）

- 目标：`AlibabaProtect`（DisplayName `Alibaba PC Safe Service`，Running/Auto，PID 2796，
  `"C:\Program Files (x86)\AlibabaProtect\1.0.70.3194\AlibabaProtect.exe"`）
  + 内核驱动 `AliPaladin`（Running/Auto，`\??\C:\WINDOWS\system32\drivers\AliPaladinEx64.sys`，
  签名者 ALIBABA (CHINA) NETWORK TECHNOLOGY CO.，`Start=4` 后仍运行直到重启）。
- 执行：管理员脚本 → `[SC] DeleteService SUCCESS`（两个服务）；结束 PID 2796；
  `C:\Program Files (x86)\AlibabaProtect` 删除成功；驱动 `.sys` 无法删除 → 重启后删除。
- 结论：用户态部分可立即清理；内核驱动必须重启才能卸掉文件。
- 同机另发现（与本目标无关，未动）：`HoYoProtect`（米哈游，Stopped/Manual）、
  `ACE-*`/`AntiCheatExpert`（腾讯 ACE，Stopped/Manual）、`npcap`、`VBoxDrv` 系列、`VMware` 服务等。

## 6. 复查清单

- `Get-Service AlibabaProtect, AliPaladin` → 均不存在
- `HKLM:\SYSTEM\CurrentControlSet\Services` 无匹配 `Alibaba|AliPaladin` 的键
- `Get-Process` 无匹配进程
- `Test-Path 'C:\Program Files (x86)\AlibabaProtect'` → False
- `Test-Path 'C:\Windows\System32\drivers\AliPaladinEx64.sys'` → False
- 无遗留 `RunOnce` 项
