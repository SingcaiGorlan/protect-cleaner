import 'dart:convert';
import 'dart:io';

import 'history.dart';
import 'util.dart';

class JunkRule {
  final String title;
  final String description;
  final List<String> paths;
  const JunkRule({required this.title, required this.description, required this.paths});

  static JunkRule? fromJson(Map<String, dynamic> m) {
    final title = (m['title'] ?? '').toString();
    final paths = (m['paths'] as List?)?.map((e) => e.toString()).toList() ?? const <String>[];
    if (title.isEmpty || paths.isEmpty) return null;
    return JunkRule(title: title, description: (m['description'] ?? '').toString(), paths: paths);
  }
}

/// 规则包（在线 JSON，可热更新）：厂商关键字 + 平台垃圾目录规则
class RulePack {
  final String version;
  final String updated;
  final List<String> familyKeywords;
  final List<String> androidKeywords;
  final Map<String, List<JunkRule>> junk;

  const RulePack({
    required this.version,
    required this.updated,
    required this.familyKeywords,
    required this.androidKeywords,
    required this.junk,
  });

  static const builtinAndroidKeywords = <String>[
    'alibaba', 'taobao', 'aliyun', 'alipay', 'aliworkbench', 'wangwang', 'qianniu',
    '360', 'qihoo', 'baidu', 'kingsoft', 'wps', 'xunlei', 'thunder', 'sogou',
    'tencent', 'qq', 'netease', 'mhy', 'hoyo',
  ];

  factory RulePack.builtin() => RulePack(
        version: 'builtin',
        updated: '',
        familyKeywords: List<String>.from(defaultFamilyKeywords),
        androidKeywords: List<String>.from(builtinAndroidKeywords),
        junk: const {},
      );

  factory RulePack.fromJson(Map<String, dynamic> m) {
    final risk = (m['risk'] is Map) ? Map<String, dynamic>.from(m['risk'] as Map) : const <String, dynamic>{};
    final family = (risk['familyKeywords'] as List?)?.map((e) => e.toString()).where((e) => e.isNotEmpty).toList() ?? const <String>[];
    final android = (risk['androidFamilyKeywords'] as List?)?.map((e) => e.toString()).where((e) => e.isNotEmpty).toList() ?? const <String>[];
    final junkMap = <String, List<JunkRule>>{};
    if (m['junk'] is Map) {
      final jm = Map<String, dynamic>.from(m['junk'] as Map);
      for (final key in jm.keys) {
        final list = jm[key];
        if (list is List) {
          final rules = <JunkRule>[];
          for (final e in list) {
            if (e is Map) {
              final r = JunkRule.fromJson(Map<String, dynamic>.from(e));
              if (r != null) rules.add(r);
            }
          }
          if (rules.isNotEmpty) junkMap[key.toString()] = rules;
        }
      }
    }
    return RulePack(
      version: (m['version'] ?? 'unknown').toString(),
      updated: (m['updated'] ?? '').toString(),
      familyKeywords: family.isEmpty ? List<String>.from(defaultFamilyKeywords) : family,
      androidKeywords: android.isEmpty ? List<String>.from(builtinAndroidKeywords) : android,
      junk: junkMap,
    );
  }

  /// 将规则包中的路径变量（~、%LOCALAPPDATA% 等）展开
  static String expandPath(String p) {
    var s = p;
    s = s.replaceAll('~', homeDir);
    s = s.replaceAll('%LOCALAPPDATA%', Platform.environment['LOCALAPPDATA'] ?? '');
    s = s.replaceAll('%APPDATA%', Platform.environment['APPDATA'] ?? '');
    s = s.replaceAll('%TEMP%', Directory.systemTemp.path);
    s = s.replaceAll('%TMP%', Directory.systemTemp.path);
    s = s.replaceAll('%USERPROFILE%', Platform.environment['USERPROFILE'] ?? homeDir);
    s = s.replaceAll('%HOME%', homeDir);
    return s;
  }

  List<JunkRule> junkForPlatform(String platformKey) => junk[platformKey] ?? const [];
}

/// 规则包存储：在线拉取 -> 本地缓存 -> 内置兜底
class RulePackStore {
  static const rulesUrl = 'https://singcaigorlan.github.io/protect-cleaner/rules/rules.json';
  static RulePack _active = RulePack.builtin();
  static String _source = '内置';

  static RulePack get active => _active;
  static String get source => _source;
  static String get label => 'v${_active.version}（$_source）';

  static Future<File> _cacheFile() async => File(joinPath(await HistoryStore.dataDir(), 'rules_cache.json'));

  /// 在线刷新（失败自动回退缓存/内置）；无论成败都会把关键字应用到匹配器
  static Future<RulePack> refresh() async {
    // 1) online
    try {
      final client = HttpClient()..connectionTimeout = const Duration(seconds: 4);
      try {
        final req = await client.getUrl(Uri.parse(rulesUrl));
        final resp = await req.close().timeout(const Duration(seconds: 6));
        if (resp.statusCode == 200) {
          final text = await resp.transform(utf8.decoder).join();
          final m = jsonDecode(text);
          if (m is Map) {
            final pack = RulePack.fromJson(Map<String, dynamic>.from(m));
            _active = pack;
            _source = '在线';
            setFamilyKeywords(pack.familyKeywords);
            try {
              final f = await _cacheFile();
              f.parent.createSync(recursive: true);
              await f.writeAsString(text);
            } catch (_) {}
            return pack;
          }
        }
      } finally {
        client.close(force: true);
      }
    } catch (_) {}

    // 2) cache
    try {
      final f = await _cacheFile();
      if (f.existsSync()) {
        final m = jsonDecode(await f.readAsString());
        if (m is Map) {
          final pack = RulePack.fromJson(Map<String, dynamic>.from(m));
          _active = pack;
          _source = '缓存';
          setFamilyKeywords(pack.familyKeywords);
          return pack;
        }
      }
    } catch (_) {}

    // 3) builtin
    _active = RulePack.builtin();
    _source = '内置';
    setFamilyKeywords(_active.familyKeywords);
    return _active;
  }

  /// 启动时同步应用内置/缓存关键字（不阻塞网络）
  static void applyBuiltin() {
    setFamilyKeywords(_active.familyKeywords);
  }
}
