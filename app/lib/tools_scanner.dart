import 'dart:io';

import 'models.dart';
import 'util.dart';

/// 桌面端（Windows / macOS / Linux）工具箱扫描：大文件查找
class ToolsScanner {
  static const _skipDirs = <String>{
    'node_modules', '.git', '.cache', 'Cache', 'Caches', 'Code Cache', 'Temp', 'tmp',
    'Library', 'AppData', 'Windows', '.gradle', '.cargo', '.rustup', 'site-packages',
    '.dart_tool', 'build', 'DerivedData', 'Android', 'Program Files', 'Program Files (x86)',
    'ProgramData', 'System Volume Information', '\$RECYCLE.BIN',
  };

  /// 在用户主目录中查找 >= minBytes 的文件（最多 maxResults 个，按大小降序）
  static Future<List<FileEntry>> scanLargeFiles({int minBytes = 50 * 1024 * 1024, int maxDepth = 4, int maxResults = 50}) async {
    final roots = <Directory>[
      Directory(homeDir),
    ];
    final found = <FileEntry>[];
    for (final r in roots) {
      if (!r.existsSync()) continue;
      await _walk(r, 0, maxDepth, minBytes, found);
    }
    found.sort((a, b) => b.size.compareTo(a.size));
    return found.take(maxResults).toList();
  }

  static Future<void> _walk(Directory dir, int depth, int maxDepth, int minBytes, List<FileEntry> out) async {
    if (depth > maxDepth || out.length > 800) return;
    List<FileSystemEntity> entries;
    try {
      entries = await dir.list(recursive: false, followLinks: false).toList();
    } catch (_) {
      return;
    }
    for (final e in entries) {
      if (e is Link) continue;
      if (e is Directory) {
        final name = e.uri.pathSegments.where((s) => s.isNotEmpty).last;
        if (name.startsWith('.') || _skipDirs.contains(name)) continue;
        await _walk(e, depth + 1, maxDepth, minBytes, out);
      } else if (e is File) {
        try {
          final len = await e.length();
          if (len >= minBytes) {
            out.add(FileEntry(path: e.path, name: e.uri.pathSegments.last, size: len));
          }
        } catch (_) {}
      }
    }
  }
}
