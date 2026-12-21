import 'dart:convert';
import 'dart:io';

import 'android_bridge.dart';
import 'util.dart';

/// 清理统计（本地 JSON 持久化）
class CleanHistory {
  int totalFreedBytes;
  int totalDeletedFiles;
  int cleanRuns;
  String? lastCleanAt;
  int largeFilesDeleted;
  int apksDeleted;

  CleanHistory({
    this.totalFreedBytes = 0,
    this.totalDeletedFiles = 0,
    this.cleanRuns = 0,
    this.lastCleanAt,
    this.largeFilesDeleted = 0,
    this.apksDeleted = 0,
  });

  Map<String, dynamic> toJson() => {
        'totalFreedBytes': totalFreedBytes,
        'totalDeletedFiles': totalDeletedFiles,
        'cleanRuns': cleanRuns,
        'lastCleanAt': lastCleanAt,
        'largeFilesDeleted': largeFilesDeleted,
        'apksDeleted': apksDeleted,
      };

  static CleanHistory fromJson(Map<String, dynamic> m) => CleanHistory(
        totalFreedBytes: (m['totalFreedBytes'] as num?)?.toInt() ?? 0,
        totalDeletedFiles: (m['totalDeletedFiles'] as num?)?.toInt() ?? 0,
        cleanRuns: (m['cleanRuns'] as num?)?.toInt() ?? 0,
        lastCleanAt: m['lastCleanAt'] as String?,
        largeFilesDeleted: (m['largeFilesDeleted'] as num?)?.toInt() ?? 0,
        apksDeleted: (m['apksDeleted'] as num?)?.toInt() ?? 0,
      );
}

class HistoryStore {
  static CleanHistory? _cache;

  static Future<String> dataDir() => _dirPath();

  static Future<String> _dirPath() async {
    if (Platform.isAndroid) {
      final fd = await AndroidBridgeTools.filesDir();
      if (fd != null) return fd;
      return Directory.systemTemp.path;
    }
    if (Platform.isWindows) {
      final la = Platform.environment['LOCALAPPDATA'] ?? homeDir;
      return joinPath(la, 'ProtectCleaner');
    }
    if (Platform.isMacOS) return joinPath(homeDir, 'Library/Application Support/ProtectCleaner');
    return joinPath(homeDir, '.local/share/protect-cleaner');
  }

  static Future<File> _file() async => File(joinPath(await _dirPath(), 'history.json'));

  static Future<CleanHistory> load() async {
    if (_cache != null) return _cache!;
    try {
      final f = await _file();
      if (f.existsSync()) {
        final m = jsonDecode(await f.readAsString());
        if (m is Map<String, dynamic>) {
          _cache = CleanHistory.fromJson(m);
          return _cache!;
        }
      }
    } catch (_) {}
    _cache = CleanHistory();
    return _cache!;
  }

  static Future<void> save() async {
    final h = _cache;
    if (h == null) return;
    try {
      final f = await _file();
      f.parent.createSync(recursive: true);
      await f.writeAsString(jsonEncode(h.toJson()));
    } catch (_) {}
  }

  static Future<CleanHistory> addJunkClean(int bytes, int files) async {
    final h = await load();
    h.totalFreedBytes += bytes;
    h.totalDeletedFiles += files;
    h.cleanRuns++;
    h.lastCleanAt = DateTime.now().toIso8601String();
    await save();
    return h;
  }

  static Future<CleanHistory> addFilesDeleted(int bytes, int count, {bool apk = false}) async {
    final h = await load();
    h.totalFreedBytes += bytes;
    h.totalDeletedFiles += count;
    if (apk) {
      h.apksDeleted += count;
    } else {
      h.largeFilesDeleted += count;
    }
    h.lastCleanAt = DateTime.now().toIso8601String();
    await save();
    return h;
  }

  static Future<void> reset() async {
    _cache = CleanHistory();
    await save();
  }
}
