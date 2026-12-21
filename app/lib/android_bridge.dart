import 'dart:convert';

import 'package:flutter/services.dart' show MethodChannel;

import 'models.dart';
import 'rule_pack.dart';

class AndroidJunkGroupSpec {
  final String title;
  final String description;
  final List<String> paths;
  const AndroidJunkGroupSpec({required this.title, required this.description, required this.paths});
}

class AndroidJunkRoots {
  final bool allFiles;
  final List<AndroidJunkGroupSpec> groups;
  const AndroidJunkRoots({required this.allFiles, required this.groups});
}

/// Android 原生通道（Kotlin MainActivity，MethodChannel: protect_cleaner/platform）
class AndroidBridge {
  static const _ch = MethodChannel('protect_cleaner/platform');

  static Future<RiskScanResult> scanRisks() async {
    final raw = await _ch.invokeMethod<String>('scanRisks', {'keywords': RulePackStore.active.androidKeywords});
    final decoded = jsonDecode(raw ?? '[]');
    final items = <RiskItem>[];
    if (decoded is List) {
      for (final e in decoded) {
        if (e is! Map) continue;
        final lvl = e['riskLevel'] is num ? (e['riskLevel'] as num).toInt() : 1;
        items.add(RiskItem(
          id: (e['id'] ?? '').toString(),
          title: (e['title'] ?? '').toString(),
          category: (e['category'] ?? '').toString(),
          state: (e['state'] ?? '').toString(),
          detail: (e['detail'] ?? '').toString(),
          path: (e['path'] ?? '').toString(),
          risk: lvl >= 2 ? RiskLevel.high : (lvl == 1 ? RiskLevel.medium : RiskLevel.low),
        ));
      }
    }
    items.sort((a, b) => b.risk.index.compareTo(a.risk.index));
    return RiskScanResult(
      items: items,
      note: items.isEmpty
          ? '未发现风险项（无障碍 / 设备管理器 / 悬浮窗 / 安装未知应用 / 已知厂商应用均正常）。'
          : 'Android 风险项来自系统权限状态：无障碍服务、设备管理器、悬浮窗、安装未知应用、已知厂商应用。'
              '点击“处理”会打开对应系统设置页，关闭/停用后返回本应用点“重新扫描”即可更新。',
    );
  }

  static Future<String> remediate(String id) async {
    final r = await _ch.invokeMethod<String>('remediate', {'id': id});
    return r ?? '已打开系统设置';
  }

  static Future<AndroidJunkRoots?> junkRoots() async {
    try {
      final raw = await _ch.invokeMethod<String>('junkRoots');
      if (raw == null) return null;
      final m = jsonDecode(raw) as Map;
      final groups = <AndroidJunkGroupSpec>[];
      for (final g in (m['groups'] as List? ?? const [])) {
        if (g is! Map) continue;
        groups.add(AndroidJunkGroupSpec(
          title: (g['title'] ?? '').toString(),
          description: (g['description'] ?? '').toString(),
          paths: ((g['paths'] as List?) ?? const []).map((e) => e.toString()).toList(),
        ));
      }
      return AndroidJunkRoots(allFiles: m['allFiles'] == true, groups: groups);
    } catch (_) {
      return null;
    }
  }

  static Future<bool> hasAllFilesAccess() async {
    try {
      return await _ch.invokeMethod<bool>('hasAllFilesAccess') ?? false;
    } catch (_) {
      return false;
    }
  }

  static Future<void> requestAllFilesAccess() async {
    try {
      await _ch.invokeMethod('requestAllFilesAccess');
    } catch (_) {}
  }
}

/// Android 工具箱扩展方法
extension AndroidBridgeTools on AndroidBridge {
  static const MethodChannel _ch2 = MethodChannel('protect_cleaner/platform');

  static Future<List<FileEntry>> scanApks() async {
    try {
      final raw = await _ch2.invokeMethod<String>('scanApks');
      return _parseFiles(raw);
    } catch (_) {
      return const [];
    }
  }

  static Future<List<FileEntry>> scanLargeFiles(int minBytes) async {
    try {
      final raw = await _ch2.invokeMethod<String>('scanLargeFiles', {'minBytes': minBytes});
      return _parseFiles(raw);
    } catch (_) {
      return const [];
    }
  }

  static List<FileEntry> _parseFiles(String? raw) {
    final out = <FileEntry>[];
    try {
      final decoded = jsonDecode(raw ?? '[]');
      if (decoded is List) {
        for (final e in decoded) {
          if (e is! Map) continue;
          out.add(FileEntry(
            path: (e['path'] ?? '').toString(),
            name: (e['name'] ?? '').toString(),
            size: e['size'] is num ? (e['size'] as num).toInt() : 0,
          ));
        }
      }
    } catch (_) {}
    return out;
  }

  static Future<bool> hasUsageAccess() async {
    try {
      return await _ch2.invokeMethod<bool>('hasUsageAccess') ?? false;
    } catch (_) {
      return false;
    }
  }

  static Future<void> requestUsageAccess() async {
    try {
      await _ch2.invokeMethod('requestUsageAccess');
    } catch (_) {}
  }

  static Future<List<AppStorageInfo>> appStorage() async {
    final out = <AppStorageInfo>[];
    try {
      final raw = await _ch2.invokeMethod<String>('appStorage');
      final decoded = jsonDecode(raw ?? '[]');
      if (decoded is List) {
        for (final e in decoded) {
          if (e is! Map) continue;
          out.add(AppStorageInfo(
            package: (e['package'] ?? '').toString(),
            label: (e['label'] ?? '').toString(),
            total: e['total'] is num ? (e['total'] as num).toInt() : 0,
            cache: e['cache'] is num ? (e['cache'] as num).toInt() : 0,
          ));
        }
      }
    } catch (_) {}
    return out;
  }

  static Future<String?> filesDir() async {
    try {
      return await _ch2.invokeMethod<String>('filesDir');
    } catch (_) {
      return null;
    }
  }
}
