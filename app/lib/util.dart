import 'dart:io';

String formatBytes(int bytes) {
  if (bytes < 0) return '0 B';
  if (bytes < 1024) return '$bytes B';
  const units = ['KB', 'MB', 'GB', 'TB'];
  double v = bytes / 1024;
  int i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return '${v.toStringAsFixed(v >= 100 ? 0 : 1)} ${units[i]}';
}

String get platformName {
  if (Platform.isWindows) return 'Windows';
  if (Platform.isMacOS) return 'macOS';
  if (Platform.isLinux) return 'Linux';
  if (Platform.isAndroid) return 'Android';
  if (Platform.isIOS) return 'iOS';
  return Platform.operatingSystem;
}

String get platformKey {
  if (Platform.isWindows) return 'windows';
  if (Platform.isMacOS) return 'macos';
  if (Platform.isLinux) return 'linux';
  if (Platform.isAndroid) return 'android';
  return Platform.operatingSystem;
}

String get homeDir => Platform.environment['HOME'] ??
    Platform.environment['USERPROFILE'] ??
    Directory.current.path;

String joinPath(String a, String b) {
  if (a.endsWith(Platform.pathSeparator) || a.endsWith('/')) return '$a$b';
  return '$a${Platform.pathSeparator}$b';
}

/// 已知"国产常驻/自保护/推广类"厂商关键字（内置默认值；可由规则包热更新覆盖）
const defaultFamilyKeywords = <String>[
  'alibaba', 'alipaladin', 'aliyun', 'taobao', 'aliworkbench', 'wangwang', 'qianniu', 'aliprotect',
  '360', 'qihoo', 'qutmdrv', 'sysdiag',
  'tencent', 'qqprotect', 'qqpc', 'tenprotect', 'sguard', 'ace-game', 'anticheatexpert',
  'baidu', 'baidup',
  'wps', 'kingsoft', 'ksafe',
  'xunlei', 'thunderplatform',
  'sogou', 'netease', 'netease', 'mhyprot', 'hoyoprotect', 'alipay', 'aliedr',
];

List<String> _familyKeywords = List<String>.from(defaultFamilyKeywords);

void setFamilyKeywords(List<String> keywords) {
  if (keywords.isEmpty) return;
  _familyKeywords = keywords.map((e) => e.toLowerCase()).toList();
}

bool matchesKnownFamily(String text) {
  final t = text.toLowerCase();
  return _familyKeywords.any(t.contains);
}
