import 'models.dart';

/// 健康评分（0-100）：风险项 + 垃圾体积
int computeHealthScore({required int high, required int medium, required int low, required int junkBytes}) {
  var s = 100;
  s -= high * 8 + medium * 3 + low * 1;
  const mb = 1024 * 1024;
  if (junkBytes >= 5120 * mb) {
    s -= 20;
  } else if (junkBytes >= 1024 * mb) {
    s -= 15;
  } else if (junkBytes >= 100 * mb) {
    s -= 8;
  } else if (junkBytes >= 10 * mb) {
    s -= 3;
  }
  return s.clamp(0, 100);
}

String healthGrade(int score) {
  if (score >= 90) return '优秀';
  if (score >= 75) return '良好';
  if (score >= 55) return '待优化';
  return '较差';
}

class HealthSummary {
  final int score;
  final String grade;
  final int high;
  final int medium;
  final int low;
  final int junkBytes;
  final int junkGroups;
  final List<RiskItem> topRisks;
  final List<JunkGroup> junk;

  const HealthSummary({
    required this.score,
    required this.grade,
    required this.high,
    required this.medium,
    required this.low,
    required this.junkBytes,
    required this.junkGroups,
    required this.topRisks,
    required this.junk,
  });

  factory HealthSummary.from({required List<RiskItem> risks, required List<JunkGroup> junk}) {
    final high = risks.where((r) => r.risk == RiskLevel.high).length;
    final medium = risks.where((r) => r.risk == RiskLevel.medium).length;
    final low = risks.where((r) => r.risk == RiskLevel.low).length;
    final junkBytes = junk.fold<int>(0, (s, g) => s + g.sizeBytes);
    final score = computeHealthScore(high: high, medium: medium, low: low, junkBytes: junkBytes);
    final top = risks.where((r) => r.risk != RiskLevel.low).take(8).toList();
    return HealthSummary(
      score: score,
      grade: healthGrade(score),
      high: high,
      medium: medium,
      low: low,
      junkBytes: junkBytes,
      junkGroups: junk.length,
      topRisks: top,
      junk: junk,
    );
  }
}
