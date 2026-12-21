import 'dart:convert';
import 'dart:io';

import 'android_bridge.dart';
import 'models.dart';
import 'util.dart';

/// 跨平台本机风险项检测与处置。
/// - Windows：优先调用同目录 / PATH 中的 pctl.exe（读取服务、驱动、已知自保护组件）
/// - macOS：/Library 与 ~/Library 下的 LaunchAgents / LaunchDaemons / StartupItems
/// - Linux：autostart .desktop 与 systemd 已启用单元
/// - Android / HarmonyOS：当前版本暂不支持风险项枚举（仅垃圾清理）
class RiskScanner {
  // ------------------------------------------------------------ scan

  static Future<RiskScanResult> scan() async {
    if (Platform.isWindows) return _scanWindows();
    if (Platform.isMacOS) return _scanMac();
    if (Platform.isLinux) return _scanLinux();
    if (Platform.isAndroid) return _scanAndroid();
    return const RiskScanResult(
      items: [],
      note: '当前平台暂不支持本机风险项枚举；可使用“垃圾清理”。',
    );
  }

  // ------------------------------------------------------------ Windows (via pctl.exe)

  static String? _findPctl() {
    final exeDir = File(Platform.resolvedExecutable).parent.path;
    final candidates = <String>[
      joinPath(exeDir, 'pctl.exe'),
      joinPath(joinPath(exeDir, '..'), 'pctl.exe'),
      joinPath(Directory.current.path, 'pctl.exe'),
    ];
    for (final c in candidates) {
      if (File(c).existsSync()) return c;
    }
    try {
      final r = Process.runSync('where', ['pctl']);
      if (r.exitCode == 0) {
        final first = (r.stdout as String).split(RegExp(r'\r?\n')).firstWhere(
              (l) => l.trim().isNotEmpty,
              orElse: () => '',
            );
        if (first.trim().isNotEmpty) return first.trim();
      }
    } catch (_) {}
    return null;
  }

  static Future<RiskScanResult> _scanWindows() async {
    final pctl = _findPctl();
    if (pctl == null) {
      return const RiskScanResult(
        items: [],
        note: '未找到 pctl.exe（Windows 版 ProtectCleaner 命令行）。请将本应用与 Windows 版 ProtectCleaner 放在同一目录。',
      );
    }
    try {
      final r = await Process.run(pctl, ['scan', '--json', '--no-color']);
      if (r.exitCode != 0) {
        return RiskScanResult(items: [], note: 'pctl 扫描失败：${(r.stderr as String).trim()}');
      }
      final raw = (r.stdout as String).trim();
      if (raw.isEmpty) return const RiskScanResult(items: [], note: '扫描完成，未发现风险项。');
      final data = jsonDecode(raw);
      final items = <RiskItem>[];
      if (data is List) {
        for (final e in data) {
          if (e is! Map) continue;
          final lvl = e['riskLevel'] is num ? (e['riskLevel'] as num).toInt() : 1;
          final risk = lvl >= 2 ? RiskLevel.high : (lvl == 1 ? RiskLevel.medium : RiskLevel.low);
          final name = (e['name'] ?? '').toString();
          final kind = (e['kind'] ?? '').toString();
          final state = (e['state'] ?? '').toString();
          final startMode = (e['startMode'] ?? '').toString();
          final note = (e['note'] ?? '').toString();
          final signer = (e['signer'] ?? '').toString();
          items.add(RiskItem(
            id: name,
            title: (e['displayName'] ?? name).toString().isEmpty ? name : (e['displayName'] ?? name).toString(),
            category: kind,
            state: [state, if (startMode.isNotEmpty) '启动:$startMode', if (signer.isNotEmpty) '签名:$signer'].join(' · '),
            detail: note,
            path: (e['path'] ?? '').toString(),
            risk: risk,
          ));
        }
      }
      return RiskScanResult(items: items, note: null);
    } catch (err) {
      return RiskScanResult(items: [], note: '调用 pctl 失败：$err');
    }
  }

  // ------------------------------------------------------------ macOS launchd

  static Future<RiskScanResult> _scanMac() async {
    final home = homeDir;
    final dirs = <MapEntry<String, String>>[
      MapEntry(joinPath(home, 'Library/LaunchAgents'), '用户启动代理'),
      MapEntry('/Library/LaunchAgents', '全局启动代理'),
      MapEntry('/Library/LaunchDaemons', '系统守护进程'),
      MapEntry(joinPath(home, 'Library/StartupItems'), '旧式启动项'),
      MapEntry('/Library/StartupItems', '旧式系统启动项'),
    ];
    final items = <RiskItem>[];
    for (final d in dirs) {
      final dir = Directory(d.key);
      if (!dir.existsSync()) continue;
      List<FileSystemEntity> entries;
      try {
        entries = dir.listSync(followLinks: false);
      } catch (_) {
        continue;
      }
      for (final e in entries) {
        if (e is! File) continue;
        final base = e.uri.pathSegments.last;
        if (!base.endsWith('.plist') && !base.endsWith('.sh')) continue;
        String label = base;
        try {
          final text = await e.readAsString();
          final m = RegExp(r'<key>\s*Label\s*</key>\s*<string>([^<]+)</string>').firstMatch(text);
          if (m != null) label = m.group(1)!.trim();
        } catch (_) {}
        if (label.startsWith('com.apple.') || base.startsWith('com.apple.')) continue;
        final family = matchesKnownFamily('$base $label');
        RiskLevel risk;
        if (family) {
          risk = RiskLevel.high;
        } else if (d.key.contains('LaunchDaemons') || d.key.contains('StartupItems')) {
          risk = RiskLevel.medium;
        } else {
          risk = RiskLevel.low;
        }
        items.add(RiskItem(
          id: e.path,
          title: label,
          category: d.value,
          state: '开机自启',
          detail: family ? '匹配已知常驻/推广类厂商关键字' : '第三方启动项（非 Apple 系统项）',
          path: e.path,
          risk: risk,
        ));
      }
    }
    items.sort((a, b) => b.risk.index.compareTo(a.risk.index));
    return RiskScanResult(items: items, note: items.isEmpty ? '未发现第三方启动项。' : null);
  }

  // ------------------------------------------------------------ Linux autostart + systemd

  static const _linuxSystemUnitPrefixes = <String>[
    'systemd-', 'dbus', 'NetworkManager', 'snap', 'bluetooth', 'cups', 'gdm', 'lightdm', 'sddm',
    'display-manager', 'ssh', 'cron', 'rsyslog', 'polkit', 'udisks', 'upower', 'ModemManager',
    'wpa_supplicant', 'apparmor', 'firewalld', 'auditd', 'chrony', 'getty', 'user@', 'accounts-',
    'avahi', 'colord', 'switcheroo', 'packagekit', 'rtkit', 'thermald', 'irqbalance', 'smartd',
    'docker', 'containerd', 'ollama', ' cups-browsed', 'unattended-upgrades', 'apt-daily',
  ];

  static bool _isLinuxSystemUnit(String unit) {
    final u = unit.toLowerCase();
    return _linuxSystemUnitPrefixes.any((p) => u.startsWith(p.trim().toLowerCase()));
  }

  static Future<RiskScanResult> _scanLinux() async {
    final home = homeDir;
    final items = <RiskItem>[];

    // 1) XDG autostart
    final autostartDirs = <MapEntry<String, String>>[
      MapEntry(joinPath(home, '.config/autostart'), '用户自启动 (.desktop)'),
      MapEntry('/etc/xdg/autostart', '系统级自启动 (.desktop)'),
    ];
    for (final d in autostartDirs) {
      final dir = Directory(d.key);
      if (!dir.existsSync()) continue;
      List<FileSystemEntity> entries;
      try {
        entries = dir.listSync(followLinks: false);
      } catch (_) {
        continue;
      }
      for (final e in entries) {
        if (e is! File || !e.path.endsWith('.desktop')) continue;
        final base = e.uri.pathSegments.last;
        String name = base.replaceAll('.desktop', '');
        String exec = '';
        try {
          final text = await e.readAsString();
          final nm = RegExp(r'^Name\s*=\s*(.+)$', multiLine: true).firstMatch(text);
          if (nm != null) name = nm.group(1)!.trim();
          final ex = RegExp(r'^Exec\s*=\s*(.+)$', multiLine: true).firstMatch(text);
          if (ex != null) exec = ex.group(1)!.trim();
        } catch (_) {}
        final family = matchesKnownFamily('$base $name $exec');
        final isUser = d.key.startsWith(home);
        final risk = family
            ? RiskLevel.high
            : (isUser ? RiskLevel.medium : RiskLevel.low);
        items.add(RiskItem(
          id: e.path,
          title: name,
          category: d.value,
          state: '桌面自启动',
          detail: family ? '匹配已知常驻/推广类厂商关键字' : (exec.isNotEmpty ? 'Exec: $exec' : '第三方自启动项'),
          path: e.path,
          risk: risk,
        ));
      }
    }

    // 2) enabled systemd units (symlinks in *.wants)
    final wantsDirs = <Directory>[];
    final sysDir = Directory('/etc/systemd/system');
    if (sysDir.existsSync()) {
      try {
        for (final e in sysDir.listSync(followLinks: false)) {
          if (e is Directory && e.path.endsWith('.wants')) wantsDirs.add(e);
        }
      } catch (_) {}
    }
    final seen = <String>{};
    for (final wd in wantsDirs) {
      List<FileSystemEntity> entries;
      try {
        entries = wd.listSync(followLinks: false);
      } catch (_) {
        continue;
      }
      for (final e in entries) {
        final unit = e.uri.pathSegments.last;
        if (!unit.endsWith('.service')) continue;
        if (!seen.add(unit)) continue;
        if (_isLinuxSystemUnit(unit)) continue;
        final family = matchesKnownFamily(unit);
        items.add(RiskItem(
          id: unit,
          title: unit,
          category: 'systemd 已启用服务',
          state: '开机自启',
          detail: family ? '匹配已知常驻/推广类厂商关键字' : '第三方已启用 systemd 服务',
          path: e.path,
          risk: family ? RiskLevel.high : RiskLevel.medium,
        ));
      }
    }

    items.sort((a, b) => b.risk.index.compareTo(a.risk.index));
    return RiskScanResult(items: items, note: items.isEmpty ? '未发现第三方自启动项。' : null);
  }

  // ------------------------------------------------------------ Android (native channel)

  static Future<RiskScanResult> _scanAndroid() async {
    try {
      return await AndroidBridge.scanRisks();
    } catch (e) {
      return RiskScanResult(items: [], note: 'Android 原生通道调用失败：$e');
    }
  }

  // ------------------------------------------------------------ remediate

  /// 处置单个风险项：Windows 走 pctl clean；macOS/Linux 隔离启动项并尝试禁用
  static Future<String> remediate(RiskItem item) async {
    if (Platform.isAndroid) {
      try {
        return await AndroidBridge.remediate(item.id);
      } catch (e) {
        return '打开系统设置失败：$e';
      }
    }
    if (Platform.isWindows) {
      final pctl = _findPctl();
      if (pctl == null) return '未找到 pctl.exe，无法清理 ${item.id}';
      try {
        final r = await Process.run(pctl, ['clean', item.id, '--yes', '--no-color']);
        final out = '${r.stdout}\n${r.stderr}'.trim();
        return r.exitCode == 0
            ? '已清理 ${item.id}'
            : '清理 ${item.id} 返回 ${r.exitCode}：$out';
      } catch (e) {
        return '清理 ${item.id} 失败：$e';
      }
    }
    if (Platform.isMacOS || Platform.isLinux) {
      return _quarantine(item);
    }
    return '当前平台暂不支持自动处理。';
  }

  static Future<String> _quarantine(RiskItem item) async {
    final src = File(item.path);
    if (!src.existsSync()) return '${item.title}: 文件已不存在';
    final qDir = Directory(joinPath(homeDir, '.protectcleaner/quarantine'));
    try {
      qDir.createSync(recursive: true);
      final stamp = DateTime.now().millisecondsSinceEpoch;
      final dst = joinPath(qDir.path, '${stamp}_${src.uri.pathSegments.last}');
      await src.rename(dst);
      var extra = '';
      if (Platform.isLinux) {
        final unit = item.title;
        if (unit.endsWith('.service') && item.category.contains('systemd')) {
          try {
            final r = await Process.run('systemctl', ['disable', '--now', unit]);
            extra = r.exitCode == 0 ? '，systemctl disable 成功' : '（systemctl disable 需要 root：${(r.stderr as String).trim()}）';
          } catch (_) {}
        }
      } else if (Platform.isMacOS) {
        final label = item.title;
        try {
          final r = await Process.run('launchctl', ['bootout', 'gui/${Platform.environment['UID'] ?? ''}/$label']);
          if (r.exitCode == 0) extra = '，已 bootout';
        } catch (_) {}
      }
      return '${item.title}: 已隔离到 $dst$extra';
    } catch (e) {
      return '${item.title}: 隔离失败：$e';
    }
  }
}
