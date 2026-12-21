import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:protect_cleaner/junk_scanner.dart';
import 'package:protect_cleaner/util.dart';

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
}
