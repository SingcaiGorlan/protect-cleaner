import 'dart:async';
import 'dart:io';

import 'android_bridge.dart';
import 'models.dart';
import 'rule_pack.dart';
import 'util.dart';

class JunkRoot {
  final String title;
  final String description;
  final List<String> paths;
  const JunkRoot(this.title, this.description, this.paths);
}

class JunkScanner {
  /// 按平台返回安全的垃圾目录列表（仅限当前用户可读写位置，避免影响他人/系统）
  static List<JunkRoot> defaultRoots() {
    final roots = <JunkRoot>[];
    if (Platform.isWindows) {
      final temp = Directory.systemTemp.path;
      roots.add(JunkRoot('系统临时文件', 'TEMP / TMP 目录中的临时文件', [temp]));
      final local = Platform.environment['LOCALAPPDATA'];
      if (local != null) {
        final l = local.toLowerCase();
        if (!temp.toLowerCase().startsWith(l) || temp.toLowerCase() != joinPath(local, 'Temp').toLowerCase()) {
          roots.add(JunkRoot('用户临时文件', r'%LOCALAPPDATA%\Temp（与系统 TEMP 不同位置）', [joinPath(local, 'Temp')]));
        }
        roots.add(JunkRoot('浏览器缓存', 'Chrome / Edge 的 Cache 与 Code Cache', [
          joinPath(local, r'Google\Chrome\User Data\Default\Cache'),
          joinPath(local, r'Google\Chrome\User Data\Default\Code Cache'),
          joinPath(local, r'Microsoft\Edge\User Data\Default\Cache'),
          joinPath(local, r'Microsoft\Edge\User Data\Default\Code Cache'),
        ]));
        roots.add(JunkRoot('崩溃转储', 'CrashDumps 转储文件', [joinPath(local, 'CrashDumps')]));
        roots.add(JunkRoot('开发工具缓存', 'npm / pip / NuGet 下载缓存', [
          joinPath(local, 'npm-cache'),
          joinPath(local, 'pip\Cache'),
          joinPath(joinPath(local, 'NuGet'), 'v3-cache'),
        ]));
      }
      final roaming = Platform.environment['APPDATA'];
      if (roaming != null) {
        roots.add(JunkRoot('浏览器/应用缓存 (Roaming)', 'INetCache、Firefox cache2', [
          joinPath(roaming, r'Microsoft\Windows\INetCache'),
          joinPath(local ?? roaming, r'Mozilla\Firefox\Profiles'),
        ]));
      }
    } else if (Platform.isMacOS) {
      final home = homeDir;
      roots.add(JunkRoot('应用缓存', '~/Library/Caches（各应用缓存，可重新生成）', [joinPath(home, 'Library/Caches')]));
      roots.add(JunkRoot('应用日志', '~/Library/Logs', [joinPath(home, 'Library/Logs')]));
      roots.add(JunkRoot('Xcode 派生数据', '~/Library/Developer/Xcode/DerivedData', [joinPath(home, 'Library/Developer/Xcode/DerivedData')]));
      roots.add(JunkRoot('临时文件', 'TMPDIR 临时目录', [Directory.systemTemp.path]));
    } else if (Platform.isLinux) {
      final home = homeDir;
      final xdg = Platform.environment['XDG_CACHE_HOME'] ?? joinPath(home, '.cache');
      roots.add(JunkRoot('用户缓存', r'~/.cache（XDG_CACHE_HOME）', [xdg]));
      roots.add(JunkRoot('回收站', '~/.local/share/Trash/files', [joinPath(home, '.local/share/Trash/files')]));
      roots.add(JunkRoot('开发工具缓存', 'npm / cargo / gradle / pip 缓存', [
        joinPath(home, '.npm/_cacache'),
        joinPath(home, '.cargo/registry/cache'),
        joinPath(home, '.gradle/caches'),
      ]));
      roots.add(JunkRoot('临时文件', '系统临时目录（仅删除当前用户有权限的文件）', [Directory.systemTemp.path]));
    } else if (Platform.isAndroid) {
      roots.add(JunkRoot('应用缓存与临时文件', '当前应用缓存目录', [Directory.systemTemp.path]));
    } else {
      roots.add(JunkRoot('临时文件', '系统临时目录', [Directory.systemTemp.path]));
    }
    return roots;
  }

  /// Android：通过原生通道获取垃圾根目录（其他应用外部缓存 / 缩略图需授予“所有文件访问权限”）
  static Future<List<JunkRoot>> _androidRoots() async {
    final native = await AndroidBridge.junkRoots();
    if (native != null && native.groups.isNotEmpty) {
      final out = <JunkRoot>[];
      for (final g in native.groups) {
        if (g.paths.isNotEmpty) out.add(JunkRoot(g.title, g.description, g.paths));
      }
      if (out.isNotEmpty) return out;
    }
    return defaultRoots();
  }

  /// 规则包（在线热更新）提供的额外垃圾目录
  static List<JunkRoot> ruleRoots() {
    final rules = RulePackStore.active.junkForPlatform(platformKey);
    final out = <JunkRoot>[];
    for (final r in rules) {
      final paths = r.paths.map(RulePack.expandPath).where((p) => p.isNotEmpty).toList();
      if (paths.isNotEmpty) out.add(JunkRoot(r.title, r.description.isEmpty ? '规则库目录' : r.description, paths));
    }
    return out;
  }

  static Future<List<JunkGroup>> scan({List<JunkRoot>? roots, void Function(String path)? onProgress}) async {
    final base = roots ?? (Platform.isAndroid ? await _androidRoots() : defaultRoots());
    final source = roots != null ? base : [...base, ...ruleRoots()];
    final groups = <JunkGroup>[];
    for (var i = 0; i < source.length; i++) {
      final r = source[i];
      final existing = r.paths.where((p) => Directory(p).existsSync()).toList();
      if (existing.isEmpty) continue;
      final group = JunkGroup(
        id: 'junk_$i',
        title: r.title,
        description: r.description,
        paths: existing,
      );
      onProgress?.call(r.title);
      for (final p in existing) {
        await _measure(Directory(p), group);
      }
      if (group.fileCount > 0) groups.add(group);
    }
    groups.sort((a, b) => b.sizeBytes.compareTo(a.sizeBytes));
    return groups;
  }

  static Future<void> _measure(Directory dir, JunkGroup group) async {
    try {
      await for (final e in dir.list(recursive: false, followLinks: false)) {
        if (e is Link) continue;
        if (e is File) {
          try {
            group.sizeBytes += await e.length();
            group.fileCount++;
          } catch (_) {}
        } else if (e is Directory) {
          await _measure(e, group);
        }
      }
    } catch (_) {
      // 权限不足 / 文件已消失：忽略
    }
  }

  /// 删除所选分组中的文件与空目录；跳过符号链接；统计释放空间与失败次数
  static Future<JunkCleanResult> clean(List<JunkGroup> groups, {void Function(int deleted, int errors)? onProgress}) async {
    var bytes = 0;
    var files = 0;
    var errors = 0;
    for (final g in groups) {
      for (final root in g.paths) {
        final dir = Directory(root);
        if (!dir.existsSync()) continue;
        final stat = await _deleteChildren(dir);
        bytes += stat.bytes;
        files += stat.files;
        errors += stat.errors;
        onProgress?.call(files, errors);
      }
    }
    return JunkCleanResult(freedBytes: bytes, deletedFiles: files, errors: errors);
  }

  static Future<_DelStat> _deleteChildren(Directory dir) async {
    final stat = _DelStat();
    List<FileSystemEntity> entries;
    try {
      entries = await dir.list(recursive: false, followLinks: false).toList();
    } catch (_) {
      stat.errors++;
      return stat;
    }
    for (final e in entries) {
      if (e is Link) continue;
      if (e is File) {
        try {
          final size = await e.length();
          await e.delete();
          stat.bytes += size;
          stat.files++;
        } catch (_) {
          stat.errors++;
        }
      } else if (e is Directory) {
        final sub = await _deleteChildren(e);
        stat.bytes += sub.bytes;
        stat.files += sub.files;
        stat.errors += sub.errors;
        try {
          if (await e.list(recursive: false, followLinks: false).isEmpty) {
            await e.delete();
          }
        } catch (_) {}
      }
    }
    return stat;
  }
}

class _DelStat {
  int bytes = 0;
  int files = 0;
  int errors = 0;
}
