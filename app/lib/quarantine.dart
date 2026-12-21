import 'dart:convert';
import 'dart:io';

import 'history.dart';
import 'util.dart';

class QuarantineEntry {
  final String file;
  final String originalPath;
  final String title;
  final String at;
  final bool isDirectory;

  const QuarantineEntry({
    required this.file,
    required this.originalPath,
    required this.title,
    required this.at,
    this.isDirectory = false,
  });

  Map<String, dynamic> toJson() => {
        'file': file,
        'originalPath': originalPath,
        'title': title,
        'at': at,
        'isDirectory': isDirectory,
      };

  static QuarantineEntry fromJson(Map<String, dynamic> m) => QuarantineEntry(
        file: (m['file'] ?? '').toString(),
        originalPath: (m['originalPath'] ?? '').toString(),
        title: (m['title'] ?? '').toString(),
        at: (m['at'] ?? '').toString(),
        isDirectory: m['isDirectory'] == true,
      );
}

/// 隔离区：被处置的启动项/文件统一移动到隔离目录，并记录原路径以支持一键恢复
class QuarantineStore {
  /// 测试可覆盖目录
  static String? debugOverrideDir;

  static Future<String> directory() async {
    if (debugOverrideDir != null) return debugOverrideDir!;
    return joinPath(await HistoryStore.dataDir(), 'quarantine');
  }

  static Future<File> _manifest() async => File(joinPath(await directory(), 'manifest.json'));

  static Future<List<QuarantineEntry>> list() async {
    try {
      final dir = await directory();
      final f = File(joinPath(dir, 'manifest.json'));
      if (!f.existsSync()) return const [];
      final decoded = jsonDecode(await f.readAsString());
      if (decoded is List) {
        final out = <QuarantineEntry>[];
        for (final e in decoded) {
          if (e is! Map) continue;
          final entry = QuarantineEntry.fromJson(Map<String, dynamic>.from(e));
          if (File(joinPath(dir, entry.file)).existsSync()) out.add(entry);
        }
        out.sort((a, b) => b.at.compareTo(a.at));
        return out;
      }
    } catch (_) {}
    return const [];
  }

  static Future<void> _save(List<QuarantineEntry> entries) async {
    final f = await _manifest();
    f.parent.createSync(recursive: true);
    await f.writeAsString(jsonEncode(entries.map((e) => e.toJson()).toList()));
  }

  /// 把文件移入隔离区；返回条目
  static Future<QuarantineEntry> quarantineFile(File src, {String title = ''}) async {
    final dir = await directory();
    Directory(dir).createSync(recursive: true);
    final stamp = DateTime.now().millisecondsSinceEpoch;
    final dstName = '${stamp}_${src.uri.pathSegments.last}';
    final dst = joinPath(dir, dstName);
    await src.rename(dst);
    final entry = QuarantineEntry(
      file: dstName,
      originalPath: src.path,
      title: title.isEmpty ? src.uri.pathSegments.last : title,
      at: DateTime.now().toIso8601String(),
    );
    final entries = List<QuarantineEntry>.from(await list());
    entries.insert(0, entry);
    await _save(entries);
    return entry;
  }

  /// 从隔离区恢复到原路径（若已存在则加 .restored 后缀）
  static Future<String> restore(QuarantineEntry entry) async {
    final dir = await directory();
    final src = File(joinPath(dir, entry.file));
    if (!src.existsSync()) return '文件已不存在';
    var target = entry.originalPath;
    if (File(target).existsSync() || Directory(target).existsSync()) {
      target = '$target.restored';
    }
    try {
      final parent = File(target).parent;
      if (!parent.existsSync()) parent.createSync(recursive: true);
      await src.rename(target);
      final entries = (await list()).where((e) => e.file != entry.file).toList();
      await _save(entries);
      return '已恢复到 $target';
    } catch (e) {
      return '恢复失败：$e';
    }
  }
}
