import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:protect_cleaner/junk_scanner.dart';
import 'package:protect_cleaner/util.dart';
import 'package:protect_cleaner/health.dart';
import 'package:protect_cleaner/quarantine.dart';
import 'package:protect_cleaner/rule_pack.dart';

void main() {
  test('formatBytes', () {
    expect(formatBytes(0), '0 B');
    expect(formatBytes(512), '512 B');
    expect(formatBytes(1536), '1.5 KB');
    expect(formatBytes(1048576), '1.0 MB');
  });

  test('known family keyword matching', () {
    expect(matchesKnownFamily('AlibabaProtect'), isTrue);
    expect(matchesKnownFamily('AliPaladin driver'), isTrue);
    expect(matchesKnownFamily('Tencent QQProtect'), isTrue);
    expect(matchesKnownFamily('com.apple.finder'), isFalse);
    expect(matchesKnownFamily('systemd-resolved'), isFalse);
  });

  test('junk scan measures size and clean deletes contents but keeps roots', () async {
    final tmp = Directory.systemTemp.createTempSync('pc_junk_test_');
    try {
      final sub = Directory(joinPath(tmp.path, 'cache'))..createSync();
      File(joinPath(sub.path, 'a.bin')).writeAsBytesSync(List.filled(1000, 1));
      File(joinPath(sub.path, 'b.bin')).writeAsBytesSync(List.filled(500, 2));
      final roots = [JunkRoot('测试缓存', 'test', [tmp.path])];
      final groups = await JunkScanner.scan(roots: roots);
      expect(groups.length, 1);
      expect(groups.first.fileCount, 2);
      expect(groups.first.sizeBytes, 1500);

      final res = await JunkScanner.clean(groups);
      expect(res.freedBytes, 1500);
      expect(res.deletedFiles, 2);
      expect(res.errors, 0);
      expect(tmp.existsSync(), isTrue);
      expect(tmp.listSync().isEmpty, isTrue);
    } finally {
      if (tmp.existsSync()) tmp.deleteSync(recursive: true);
    }
  });

  test('health score and grade', () {
    expect(computeHealthScore(high: 0, medium: 0, low: 0, junkBytes: 0), 100);
    expect(computeHealthScore(high: 2, medium: 1, low: 0, junkBytes: 0), 81);
    expect(computeHealthScore(high: 10, medium: 0, low: 0, junkBytes: 6 * 1024 * 1024 * 1024), 0);
    expect(healthGrade(95), '优秀');
    expect(healthGrade(80), '良好');
    expect(healthGrade(60), '待优化');
    expect(healthGrade(30), '较差');
  });

  test('rule pack parsing', () {
    final pack = RulePack.fromJson({
      'schema': 1,
      'version': '2099.01.01',
      'risk': {
        'familyKeywords': ['alibaba', 'badware'],
        'androidFamilyKeywords': ['badapp']
      },
      'junk': {
        'windows': [
          {'title': 'X', 'description': 'd', 'paths': [r'%TEMP%\x']}
        ]
      }
    });
    expect(pack.version, '2099.01.01');
    expect(pack.familyKeywords, contains('badware'));
    expect(pack.androidKeywords, ['badapp']);
    expect(pack.junkForPlatform('windows').length, 1);
    expect(pack.junkForPlatform('linux'), isEmpty);
  });

  test('quarantine round-trip', () async {
    final tmp = Directory.systemTemp.createTempSync('pc_q_test_');
    final origDir = Directory(joinPath(tmp.path, 'orig'))..createSync();
    final orig = File(joinPath(origDir.path, 'item.plist'))..writeAsStringSync('x');
    QuarantineStore.debugOverrideDir = joinPath(tmp.path, 'q');
    try {
      await QuarantineStore.quarantineFile(orig, title: '测试启动项');
      expect(orig.existsSync(), isFalse);
      final list = await QuarantineStore.list();
      expect(list.length, 1);
      expect(list.first.title, '测试启动项');
      final msg = await QuarantineStore.restore(list.first);
      expect(msg, contains('已恢复'));
      expect(orig.existsSync(), isTrue);
      expect((await QuarantineStore.list()), isEmpty);
    } finally {
      QuarantineStore.debugOverrideDir = null;
      if (tmp.existsSync()) tmp.deleteSync(recursive: true);
    }
  });
}
