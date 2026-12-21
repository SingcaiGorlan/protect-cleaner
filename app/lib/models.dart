/// 风险等级
enum RiskLevel { high, medium, low }

extension RiskLevelText on RiskLevel {
  String get label => switch (this) {
        RiskLevel.high => '高危',
        RiskLevel.medium => '关注',
        RiskLevel.low => '普通',
      };
}

/// 本机风险项（启动项 / 服务 / 守护进程 / 驱动 / 已知常驻组件）
class RiskItem {
  final String id;
  final String title;
  final String category;
  final String state;
  final String detail;
  final String path;
  final RiskLevel risk;

  const RiskItem({
    required this.id,
    required this.title,
    required this.category,
    this.state = '',
    this.detail = '',
    this.path = '',
    this.risk = RiskLevel.medium,
  });
}

class RiskScanResult {
  final List<RiskItem> items;
  final String? note;
  const RiskScanResult({required this.items, this.note});
}

/// 垃圾清理分组
class JunkGroup {
  final String id;
  final String title;
  final String description;
  final List<String> paths;
  int sizeBytes;
  int fileCount;

  JunkGroup({
    required this.id,
    required this.title,
    required this.description,
    required this.paths,
    this.sizeBytes = 0,
    this.fileCount = 0,
  });
}

class JunkCleanResult {
  final int freedBytes;
  final int deletedFiles;
  final int errors;
  const JunkCleanResult({required this.freedBytes, required this.deletedFiles, required this.errors});
}

/// 大文件 / 安装包条目
class FileEntry {
  final String path;
  final String name;
  final int size;
  const FileEntry({required this.path, required this.name, required this.size});
}

/// 应用占用（Android，需“使用情况访问”权限）
class AppStorageInfo {
  final String package;
  final String label;
  final int total;
  final int cache;
  const AppStorageInfo({required this.package, required this.label, required this.total, required this.cache});
}
