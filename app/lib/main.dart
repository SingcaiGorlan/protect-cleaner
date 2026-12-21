import 'dart:io';

import 'package:flutter/material.dart';

import 'android_bridge.dart';
import 'health.dart';
import 'history.dart';
import 'junk_scanner.dart';
import 'models.dart';
import 'quarantine.dart';
import 'risk_scanner.dart';
import 'rule_pack.dart';
import 'tools_scanner.dart';
import 'util.dart';

void main() {
  RulePackStore.applyBuiltin();
  runApp(const ProtectCleanerApp());
}

const _amber = Color(0xFFFFC400);

ThemeData _buildTheme(bool dark) {
  final amber = dark ? _amber : const Color(0xFFB98600);
  final scheme = ColorScheme.fromSeed(
    seedColor: _amber,
    brightness: dark ? Brightness.dark : Brightness.light,
  ).copyWith(
    primary: amber,
    onPrimary: const Color(0xFF0B0D10),
    surface: dark ? const Color(0xFF202834) : Colors.white,
  );
  return ThemeData(
    useMaterial3: true,
    colorScheme: scheme,
    scaffoldBackgroundColor: dark ? const Color(0xFF161B23) : const Color(0xFFE8ECF1),
    appBarTheme: AppBarTheme(
      backgroundColor: dark ? const Color(0xFF161B23) : const Color(0xFFF3F5F8),
      foregroundColor: dark ? const Color(0xFFF3F6FA) : const Color(0xFF0F141B),
      elevation: 0,
    ),
    dividerColor: dark ? const Color(0xFF3B4758) : const Color(0xFFC2CBD7),
    visualDensity: VisualDensity.compact,
  );
}

class ProtectCleanerApp extends StatefulWidget {
  const ProtectCleanerApp({super.key});

  @override
  State<ProtectCleanerApp> createState() => _ProtectCleanerAppState();
}

class _ProtectCleanerAppState extends State<ProtectCleanerApp> {
  ThemeMode _mode = ThemeMode.dark;

  @override
  Widget build(BuildContext context) {
    return MaterialApp(
      title: 'ProtectCleaner',
      debugShowCheckedModeBanner: false,
      themeMode: _mode,
      theme: _buildTheme(false),
      darkTheme: _buildTheme(true),
      home: HomePage(
        onToggleTheme: () => setState(() {
          _mode = _mode == ThemeMode.dark ? ThemeMode.light : ThemeMode.dark;
        }),
        isDark: _mode == ThemeMode.dark,
      ),
    );
  }
}

class HomePage extends StatelessWidget {
  final VoidCallback onToggleTheme;
  final bool isDark;
  const HomePage({super.key, required this.onToggleTheme, required this.isDark});

  @override
  Widget build(BuildContext context) {
    final cs = Theme.of(context).colorScheme;
    return DefaultTabController(
      length: 4,
      child: Scaffold(
        appBar: AppBar(
          titleSpacing: 16,
          title: Row(
            children: [
              Container(
                width: 26,
                height: 26,
                decoration: BoxDecoration(color: _amber, borderRadius: BorderRadius.circular(5)),
                alignment: Alignment.center,
                child: const Text('P', style: TextStyle(color: Color(0xFF0B0D10), fontWeight: FontWeight.w900)),
              ),
              const SizedBox(width: 10),
              const Text('ProtectCleaner', style: TextStyle(fontWeight: FontWeight.bold, fontSize: 18)),
              const SizedBox(width: 10),
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 2),
                decoration: BoxDecoration(
                  border: Border.all(color: cs.onSurface.withValues(alpha: 0.25)),
                  borderRadius: BorderRadius.circular(4),
                ),
                child: Text(platformName, style: const TextStyle(fontSize: 11)),
              ),
            ],
          ),
          actions: [
            IconButton(
              tooltip: isDark ? '切换浅色' : '切换深色',
              icon: Icon(isDark ? Icons.light_mode_outlined : Icons.dark_mode_outlined),
              onPressed: onToggleTheme,
            ),
          ],
          bottom: TabBar(
            indicatorColor: _amber,
            labelColor: cs.onSurface,
            unselectedLabelColor: cs.onSurface.withValues(alpha: 0.6),
            tabs: const [
              Tab(icon: Icon(Icons.health_and_safety_outlined), text: '体检'),
              Tab(icon: Icon(Icons.shield_outlined), text: '风险检测'),
              Tab(icon: Icon(Icons.cleaning_services_outlined), text: '垃圾清理'),
              Tab(icon: Icon(Icons.handyman_outlined), text: '工具箱'),
            ],
          ),
        ),
        body: const TabBarView(children: [_CheckupView(), _RiskView(), _JunkView(), _ToolsView()]),
      ),
    );
  }
}

String _levelLabel(RiskLevel l) => l.label;

Color _levelColor(RiskLevel l) => switch (l) {
      RiskLevel.high => const Color(0xFFFF6B6B),
      RiskLevel.medium => const Color(0xFFFFB84D),
      RiskLevel.low => const Color(0xFF9AA4B6),
    };

// ============================================================================
// 一键体检
// ============================================================================
class _CheckupView extends StatefulWidget {
  const _CheckupView();

  @override
  State<_CheckupView> createState() => _CheckupViewState();
}

class _CheckupViewState extends State<_CheckupView> {
  bool _loading = true;
  bool _working = false;
  String _status = '';
  String _ruleLabel = '';
  HealthSummary? _summary;
  RiskScanResult? _risk;
  List<JunkGroup> _junk = [];

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) => _run());
  }

  Future<void> _run() async {
    setState(() {
      _loading = true;
      _status = '正在加载规则库并体检…';
    });
    await RulePackStore.refresh();
    if (mounted) setState(() => _status = '正在检测风险项与扫描垃圾…');
    final risk = await RiskScanner.scan();
    final junk = await JunkScanner.scan();
    if (!mounted) return;
    setState(() {
      _risk = risk;
      _junk = junk;
      _summary = HealthSummary.from(risks: risk.items, junk: junk);
      _ruleLabel = RulePackStore.label;
      _loading = false;
      _status = '';
    });
  }

  Future<void> _fixAll() async {
    final s = _summary;
    final risk = _risk;
    if (s == null || risk == null) return;
    final riskTargets = (Platform.isAndroid ? risk.items.where((r) => r.risk == RiskLevel.high) : risk.items.where((r) => r.risk != RiskLevel.low)).toList();
    final junkTargets = _junk;
    final junkBytes = s.junkBytes;
    if (riskTargets.isEmpty && junkTargets.isEmpty) {
      ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('无需修复，当前状态良好。')));
      return;
    }
    // 预演（dry-run preview）
    final ok = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('修复预演（确认前不会改动系统）'),
        content: SizedBox(
          width: 520,
          child: SingleChildScrollView(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              mainAxisSize: MainAxisSize.min,
              children: [
                Text('将处理风险项 ${riskTargets.length} 个，清理垃圾 ${junkTargets.length} 组（${formatBytes(junkBytes)}）：',
                    style: const TextStyle(fontWeight: FontWeight.w600)),
                const SizedBox(height: 8),
                ...riskTargets.take(8).map((r) => Text('· [${r.risk.label}] ${r.title} — ${r.category}${r.path.isNotEmpty ? '\n    ${r.path}' : ''}',
                    style: const TextStyle(fontSize: 12.5))),
                if (riskTargets.length > 8) Text('… 其余 ${riskTargets.length - 8} 个风险项'),
                const SizedBox(height: 8),
                ...junkTargets.take(8).map((g) => Text('· ${g.title} — ${g.fileCount} 个文件 / ${formatBytes(g.sizeBytes)}',
                    style: const TextStyle(fontSize: 12.5))),
                const SizedBox(height: 10),
                Text(
                  Platform.isAndroid
                      ? 'Android：风险项会打开对应系统设置页由你确认关闭；垃圾清理会直接删除缓存文件。'
                      : Platform.isWindows
                          ? 'Windows：风险项通过 pctl clean 处理（需要管理员权限）；垃圾清理直接删除缓存/临时文件（不可恢复）。'
                          : '启动项将移入隔离区（可在工具箱一键恢复）；垃圾清理直接删除缓存/临时文件。',
                  style: const TextStyle(fontSize: 12),
                ),
              ],
            ),
          ),
        ),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('确认修复')),
        ],
      ),
    );
    if (ok != true) return;

    setState(() {
      _working = true;
      _status = '正在修复…';
    });
    final logs = <String>[];
    for (var i = 0; i < riskTargets.length; i++) {
      setState(() => _status = '[${i + 1}/${riskTargets.length}] ${riskTargets[i].title}');
      logs.add(await RiskScanner.remediate(riskTargets[i]));
      if (Platform.isAndroid) break; // Android 风险项需逐项在设置页操作
    }
    if (junkTargets.isNotEmpty) {
      setState(() => _status = '正在清理垃圾…');
      final res = await JunkScanner.clean(junkTargets);
      await HistoryStore.addJunkClean(res.freedBytes, res.deletedFiles);
      logs.add('清理垃圾 ${junkTargets.length} 组：释放 ${formatBytes(res.freedBytes)}，删除 ${res.deletedFiles} 个文件${res.errors > 0 ? '，跳过 ${res.errors} 个' : ''}');
    }
    if (!mounted) return;
    setState(() {
      _working = false;
      _status = '';
    });
    await showDialog<void>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('修复结果'),
        content: SizedBox(width: 520, child: SingleChildScrollView(child: Text(logs.join('\n'), style: const TextStyle(fontSize: 12.5)))),
        actions: [FilledButton(onPressed: () => Navigator.pop(ctx), child: const Text('好'))],
      ),
    );
    await _run();
  }

  @override
  Widget build(BuildContext context) {
    final cs = Theme.of(context).colorScheme;
    final s = _summary;
    return ListView(
      padding: const EdgeInsets.fromLTRB(14, 12, 14, 16),
      children: [
        Container(
          padding: const EdgeInsets.all(16),
          decoration: BoxDecoration(
            color: cs.surface,
            border: Border.all(color: _amber.withValues(alpha: 0.45)),
            borderRadius: BorderRadius.circular(10),
          ),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(
                crossAxisAlignment: CrossAxisAlignment.end,
                children: [
                  Text(s == null ? '--' : '${s.score}', style: const TextStyle(fontSize: 52, fontWeight: FontWeight.w800, height: 1, color: _amber)),
                  const SizedBox(width: 6),
                  Padding(
                    padding: const EdgeInsets.only(bottom: 6),
                    child: Text('/100  健康评分', style: TextStyle(fontSize: 12.5, color: cs.onSurface.withValues(alpha: 0.65))),
                  ),
                  const Spacer(),
                  if (s != null)
                    Container(
                      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 4),
                      decoration: BoxDecoration(color: _amber, borderRadius: BorderRadius.circular(4)),
                      child: Text(s.grade, style: const TextStyle(color: Color(0xFF0B0D10), fontWeight: FontWeight.w800, fontSize: 13)),
                    ),
                ],
              ),
              if (s != null) ...[
                const SizedBox(height: 8),
                Wrap(spacing: 14, runSpacing: 4, children: [
                  Text('高危 ${s.high}', style: const TextStyle(color: Color(0xFFFF6B6B), fontWeight: FontWeight.w600, fontSize: 12.5)),
                  Text('关注 ${s.medium}', style: const TextStyle(color: Color(0xFFFFB84D), fontWeight: FontWeight.w600, fontSize: 12.5)),
                  Text('普通 ${s.low}', style: TextStyle(fontSize: 12.5, color: cs.onSurface.withValues(alpha: 0.65))),
                  Text('可清理 ${formatBytes(s.junkBytes)}（${s.junkGroups} 组）', style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 12.5)),
                ]),
              ],
              const SizedBox(height: 10),
              Text('规则库：$_ruleLabel', style: TextStyle(fontSize: 11.5, color: cs.onSurface.withValues(alpha: 0.55))),
              if (_status.isNotEmpty)
                Padding(
                  padding: const EdgeInsets.only(top: 4),
                  child: Text(_status, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.7))),
                ),
              const SizedBox(height: 10),
              Row(
                children: [
                  OutlinedButton.icon(
                    onPressed: _loading || _working ? null : _run,
                    icon: const Icon(Icons.refresh, size: 18),
                    label: const Text('重新体检'),
                  ),
                  const SizedBox(width: 10),
                  FilledButton.icon(
                    onPressed: _loading || _working || s == null ? null : _fixAll,
                    icon: const Icon(Icons.auto_fix_high_outlined, size: 18),
                    label: const Text('一键修复（先预演）'),
                  ),
                ],
              ),
            ],
          ),
        ),
        if (_loading || _working) const Padding(padding: EdgeInsets.only(top: 6), child: LinearProgressIndicator(minHeight: 3)),
        if (s != null) ...[
          const SizedBox(height: 12),
          Text('主要问题（含证据）', style: TextStyle(fontWeight: FontWeight.w700, fontSize: 13.5, color: cs.onSurface)),
          const SizedBox(height: 4),
          if (s.topRisks.isEmpty && s.junk.isEmpty)
            Padding(
              padding: const EdgeInsets.symmetric(vertical: 8),
              child: Text('未发现需要处理的问题。', style: TextStyle(fontSize: 12.5, color: cs.onSurface.withValues(alpha: 0.6))),
            ),
          ...s.topRisks.map((r) => Container(
                margin: const EdgeInsets.symmetric(vertical: 3),
                padding: const EdgeInsets.all(10),
                decoration: BoxDecoration(
                  color: cs.surface,
                  border: Border.all(color: cs.onSurface.withValues(alpha: 0.1)),
                  borderRadius: BorderRadius.circular(8),
                ),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(children: [
                      Container(
                        padding: const EdgeInsets.symmetric(horizontal: 5, vertical: 1),
                        decoration: BoxDecoration(color: _levelColor(r.risk), borderRadius: BorderRadius.circular(3)),
                        child: Text(r.risk.label, style: const TextStyle(fontSize: 10.5, color: Color(0xFF0B0D10), fontWeight: FontWeight.w700)),
                      ),
                      const SizedBox(width: 6),
                      Expanded(child: Text(r.title, overflow: TextOverflow.ellipsis, style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 13))),
                      Text(r.category, style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.55))),
                    ]),
                    if (r.detail.isNotEmpty)
                      Padding(padding: const EdgeInsets.only(top: 3), child: Text(r.detail, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.78)))),
                    if (r.path.isNotEmpty)
                      Padding(
                        padding: const EdgeInsets.only(top: 2),
                        child: Text(r.path, maxLines: 1, overflow: TextOverflow.ellipsis, style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.5), fontFamily: 'monospace')),
                      ),
                  ],
                ),
              )),
          ...s.junk.map((g) => Container(
                margin: const EdgeInsets.symmetric(vertical: 3),
                padding: const EdgeInsets.all(10),
                decoration: BoxDecoration(
                  color: cs.surface,
                  border: Border.all(color: cs.onSurface.withValues(alpha: 0.1)),
                  borderRadius: BorderRadius.circular(8),
                ),
                child: Row(children: [
                  Expanded(child: Text('垃圾 · ${g.title}', style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 13))),
                  Text('${g.fileCount} 个文件 / ${formatBytes(g.sizeBytes)}', style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.7))),
                ]),
              )),
          if (_risk?.note != null && (_risk!.note ?? '').isNotEmpty)
            Padding(
              padding: const EdgeInsets.only(top: 8),
              child: Text(_risk!.note!, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.6))),
            ),
        ],
      ],
    );
  }
}

// ============================================================================
// 风险检测
// ============================================================================
class _RiskView extends StatefulWidget {
  const _RiskView();

  @override
  State<_RiskView> createState() => _RiskViewState();
}

class _RiskViewState extends State<_RiskView> {
  bool _scanning = false;
  bool _working = false;
  RiskScanResult? _result;
  final Set<String> _selected = {};
  String _status = '';

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) => _scan());
  }

  Future<void> _scan() async {
    setState(() {
      _scanning = true;
      _status = '正在检测本机启动项 / 服务 / 守护进程…';
    });
    final result = await RiskScanner.scan();
    if (!mounted) return;
    setState(() {
      _result = result;
      _scanning = false;
      _status = '';
      _selected.clear();
      for (final it in result.items) {
        if (it.risk == RiskLevel.high) _selected.add(it.id);
      }
    });
  }

  Future<void> _remediate() async {
    final result = _result;
    if (result == null || _selected.isEmpty) return;
    final targets = result.items.where((i) => _selected.contains(i.id)).toList();
    final confirm = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('确认处理所选风险项'),
        content: SingleChildScrollView(
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: [
              Text('将处理 ${targets.length} 项：'),
              const SizedBox(height: 8),
              ...targets.take(12).map((t) => Text('· ${t.title}  [${_levelLabel(t.risk)}]')),
              if (targets.length > 12) Text('… 以及其余 ${targets.length - 12} 项'),
              const SizedBox(height: 10),
              Text(
                Platform.isAndroid
                    ? 'Android：将打开对应系统设置页（无障碍 / 悬浮窗 / 安装未知应用 / 应用详情），请在其中关闭权限、停用或卸载，返回后点“重新扫描”。'
                    : Platform.isWindows
                        ? 'Windows：通过 pctl clean 停止并删除服务/驱动/文件（需要以管理员身份运行本应用；反作弊驱动删除后对应游戏需修复）。'
                        : '将把启动项配置文件移动到 ~/.protectcleaner/quarantine 隔离，并尝试禁用对应服务（可恢复）。',
                style: const TextStyle(fontSize: 12),
              ),
            ],
          ),
        ),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('确认处理')),
        ],
      ),
    );
    if (confirm != true) return;

    setState(() {
      _working = true;
      _status = '正在处理…';
    });
    final logs = <String>[];
    for (var i = 0; i < targets.length; i++) {
      setState(() => _status = '[${i + 1}/${targets.length}] ${targets[i].title}');
      final msg = await RiskScanner.remediate(targets[i]);
      logs.add(msg);
    }
    if (!mounted) return;
    setState(() {
      _working = false;
      _status = '';
    });
    await showDialog<void>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('处理结果'),
        content: SizedBox(
          width: 520,
          child: SingleChildScrollView(child: Text(logs.join('\n'), style: const TextStyle(fontSize: 12.5))),
        ),
        actions: [FilledButton(onPressed: () => Navigator.pop(ctx), child: const Text('好'))],
      ),
    );
    await _scan();
  }

  @override
  Widget build(BuildContext context) {
    final cs = Theme.of(context).colorScheme;
    final items = _result?.items ?? const <RiskItem>[];
    return Column(
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(16, 12, 16, 6),
          child: Row(
            children: [
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      _result == null
                          ? '检测本机风险项（启动项 / 服务 / 守护进程 / 已知常驻组件）'
                          : '共 ${items.length} 项 · 高危 ${items.where((e) => e.risk == RiskLevel.high).length} · 已选 ${_selected.length}',
                      style: const TextStyle(fontSize: 13.5, fontWeight: FontWeight.w600),
                    ),
                    if (_status.isNotEmpty)
                      Padding(
                        padding: const EdgeInsets.only(top: 3),
                        child: Text(_status, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.65))),
                      ),
                  ],
                ),
              ),
              OutlinedButton.icon(
                onPressed: _scanning || _working ? null : _scan,
                icon: const Icon(Icons.refresh, size: 18),
                label: const Text('重新扫描'),
              ),
            ],
          ),
        ),
        if (_scanning || _working) const LinearProgressIndicator(minHeight: 3),
        if (_result?.note != null && (_result!.note ?? '').isNotEmpty)
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 4),
            child: Container(
              width: double.infinity,
              padding: const EdgeInsets.all(10),
              decoration: BoxDecoration(
                color: cs.surface,
                border: Border.all(color: cs.onSurface.withValues(alpha: 0.12)),
                borderRadius: BorderRadius.circular(8),
              ),
              child: Text(_result!.note!, style: TextStyle(fontSize: 12.5, color: cs.onSurface.withValues(alpha: 0.8))),
            ),
          ),
        Expanded(
          child: items.isEmpty
              ? Center(
                  child: Text(
                    _scanning ? '扫描中…' : '未发现风险项',
                    style: TextStyle(color: cs.onSurface.withValues(alpha: 0.6)),
                  ),
                )
              : ListView.builder(
                  padding: const EdgeInsets.fromLTRB(12, 4, 12, 8),
                  itemCount: items.length,
                  itemBuilder: (ctx, i) {
                    final it = items[i];
                    final color = _levelColor(it.risk);
                    final checked = _selected.contains(it.id);
                    return Container(
                      margin: const EdgeInsets.symmetric(vertical: 4),
                      decoration: BoxDecoration(
                        color: cs.surface,
                        border: Border.all(color: checked ? _amber.withValues(alpha: 0.7) : cs.onSurface.withValues(alpha: 0.12)),
                        borderRadius: BorderRadius.circular(8),
                      ),
                      child: InkWell(
                        borderRadius: BorderRadius.circular(8),
                        onTap: () => setState(() {
                          if (checked) {
                            _selected.remove(it.id);
                          } else {
                            _selected.add(it.id);
                          }
                        }),
                        child: Padding(
                          padding: const EdgeInsets.fromLTRB(8, 8, 12, 8),
                          child: Row(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Checkbox(
                                value: checked,
                                activeColor: _amber,
                                checkColor: const Color(0xFF0B0D10),
                                onChanged: (v) => setState(() {
                                  if (v == true) {
                                    _selected.add(it.id);
                                  } else {
                                    _selected.remove(it.id);
                                  }
                                }),
                              ),
                              Expanded(
                                child: Column(
                                  crossAxisAlignment: CrossAxisAlignment.start,
                                  children: [
                                    Row(
                                      children: [
                                        Container(
                                          padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 1),
                                          decoration: BoxDecoration(
                                            color: color.withValues(alpha: 0.18),
                                            border: Border.all(color: color),
                                            borderRadius: BorderRadius.circular(4),
                                          ),
                                          child: Text(_levelLabel(it.risk),
                                              style: TextStyle(fontSize: 10.5, color: color, fontWeight: FontWeight.w700)),
                                        ),
                                        const SizedBox(width: 8),
                                        Expanded(
                                          child: Text(it.title,
                                              overflow: TextOverflow.ellipsis,
                                              style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 14)),
                                        ),
                                        Text(it.category, style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.55))),
                                      ],
                                    ),
                                    if (it.state.isNotEmpty)
                                      Padding(
                                        padding: const EdgeInsets.only(top: 3),
                                        child: Text(it.state, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.75))),
                                      ),
                                    if (it.detail.isNotEmpty)
                                      Padding(
                                        padding: const EdgeInsets.only(top: 2),
                                        child: Text(it.detail, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.75))),
                                      ),
                                    if (it.path.isNotEmpty)
                                      Padding(
                                        padding: const EdgeInsets.only(top: 2),
                                        child: Text(it.path,
                                            maxLines: 1,
                                            overflow: TextOverflow.ellipsis,
                                            style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.5), fontFamily: 'monospace')),
                                      ),
                                  ],
                                ),
                              ),
                            ],
                          ),
                        ),
                      ),
                    );
                  },
                ),
        ),
        SafeArea(
          top: false,
          child: Padding(
            padding: const EdgeInsets.fromLTRB(16, 4, 16, 10),
            child: Row(
              children: [
                TextButton(
                  onPressed: items.isEmpty
                      ? null
                      : () => setState(() {
                            if (_selected.length == items.length) {
                              _selected.clear();
                            } else {
                              _selected
                                ..clear()
                                ..addAll(items.map((e) => e.id));
                            }
                          }),
                  child: Text(_selected.length == items.length && items.isNotEmpty ? '清空选择' : '全选'),
                ),
                const Spacer(),
                FilledButton.icon(
                  onPressed: _selected.isEmpty || _working || _scanning ? null : _remediate,
                  icon: const Icon(Icons.build_circle_outlined, size: 18),
                  label: Text('处理所选 (${_selected.length})'),
                ),
              ],
            ),
          ),
        ),
      ],
    );
  }
}

// ============================================================================
// 垃圾清理
// ============================================================================
class _JunkView extends StatefulWidget {
  const _JunkView();

  @override
  State<_JunkView> createState() => _JunkViewState();
}

class _JunkViewState extends State<_JunkView> {
  bool _scanning = false;
  bool _cleaning = false;
  List<JunkGroup> _groups = [];
  final Set<String> _selected = {};
  String _status = '';
  bool _androidNeedsAllFiles = false;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addPostFrameCallback((_) => _scan());
  }

  Future<void> _scan() async {
    if (Platform.isAndroid) {
      final ok = await AndroidBridge.hasAllFilesAccess();
      if (mounted) setState(() => _androidNeedsAllFiles = !ok);
    }
    setState(() {
      _scanning = true;
      _status = '正在统计缓存 / 临时文件…';
    });
    final groups = await JunkScanner.scan(onProgress: (p) {
      if (mounted) setState(() => _status = '正在统计: $p');
    });
    if (!mounted) return;
    setState(() {
      _groups = groups;
      _selected
        ..clear()
        ..addAll(groups.map((g) => g.id));
      _scanning = false;
      _status = '';
    });
  }

  int get _selectedBytes {
    return _groups.where((g) => _selected.contains(g.id)).fold<int>(0, (s, g) => s + g.sizeBytes);
  }

  Future<void> _clean() async {
    final targets = _groups.where((g) => _selected.contains(g.id)).toList();
    if (targets.isEmpty) return;
    final confirm = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('确认清理垃圾文件'),
        content: Text('将删除 ${targets.length} 组（${formatBytes(_selectedBytes)}）缓存/临时文件。\n'
            '仅清理当前用户目录下的缓存与临时文件，不会删除个人文档。'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('确认清理')),
        ],
      ),
    );
    if (confirm != true) return;
    setState(() {
      _cleaning = true;
      _status = '正在清理…';
    });
    final res = await JunkScanner.clean(targets, onProgress: (deleted, errors) {
      if (mounted) setState(() => _status = '已删除 $deleted 个文件${errors > 0 ? '，$errors 个被占用/无权限' : ''}');
    });
    await HistoryStore.addJunkClean(res.freedBytes, res.deletedFiles);
    if (!mounted) return;
    setState(() {
      _cleaning = false;
      _status = '';
    });
    await showDialog<void>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: const Text('清理完成'),
        content: Text('已释放 ${formatBytes(res.freedBytes)}\n删除文件 ${res.deletedFiles} 个'
            '${res.errors > 0 ? '\n跳过 ${res.errors} 个（正在使用或无权限）' : ''}'),
        actions: [FilledButton(onPressed: () => Navigator.pop(ctx), child: const Text('好'))],
      ),
    );
    await _scan();
  }

  @override
  Widget build(BuildContext context) {
    final cs = Theme.of(context).colorScheme;
    return Column(
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(16, 12, 16, 6),
          child: Row(
            children: [
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      _groups.isEmpty
                          ? '扫描缓存、临时文件与回收站等可安全清理的内容'
                          : '可清理 ${formatBytes(_groups.fold<int>(0, (s, g) => s + g.sizeBytes))} · 已选 ${formatBytes(_selectedBytes)}',
                      style: const TextStyle(fontSize: 13.5, fontWeight: FontWeight.w600),
                    ),
                    if (_status.isNotEmpty)
                      Padding(
                        padding: const EdgeInsets.only(top: 3),
                        child: Text(_status, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.65))),
                      ),
                  ],
                ),
              ),
              OutlinedButton.icon(
                onPressed: _scanning || _cleaning ? null : _scan,
                icon: const Icon(Icons.refresh, size: 18),
                label: const Text('重新扫描'),
              ),
            ],
          ),
        ),
        if (_scanning || _cleaning) const LinearProgressIndicator(minHeight: 3),
        if (Platform.isAndroid && _androidNeedsAllFiles)
          Padding(
            padding: const EdgeInsets.fromLTRB(12, 8, 12, 4),
            child: Container(
              padding: const EdgeInsets.all(12),
              decoration: BoxDecoration(
                color: cs.surface,
                border: Border.all(color: _amber.withValues(alpha: 0.55)),
                borderRadius: BorderRadius.circular(8),
              ),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  const Text('授予“所有文件访问权限”可清理更多垃圾',
                      style: TextStyle(fontWeight: FontWeight.w700, fontSize: 13.5)),
                  const SizedBox(height: 4),
                  Text(
                    '当前仅能清理本应用缓存。授权后可扫描并清理其他应用的 Android/data/*/cache、code_cache 与相册缩略图 .thumbnails（不会删除个人照片/文档）。',
                    style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.78)),
                  ),
                  const SizedBox(height: 8),
                  Row(
                    children: [
                      FilledButton.icon(
                        onPressed: () async {
                          await AndroidBridge.requestAllFilesAccess();
                          if (!mounted) return;
                          ScaffoldMessenger.of(context).showSnackBar(
                            const SnackBar(content: Text('请在系统设置中开启“所有文件访问”，返回后点击“重新扫描”')),
                          );
                        },
                        icon: const Icon(Icons.folder_shared_outlined, size: 18),
                        label: const Text('去授权所有文件访问'),
                      ),
                    ],
                  ),
                ],
              ),
            ),
          ),
        Expanded(
          child: _groups.isEmpty
              ? Center(
                  child: Text(
                    _scanning ? '扫描中…' : '未发现可清理的垃圾文件',
                    style: TextStyle(color: cs.onSurface.withValues(alpha: 0.6)),
                  ),
                )
              : ListView.builder(
                  padding: const EdgeInsets.fromLTRB(12, 4, 12, 8),
                  itemCount: _groups.length,
                  itemBuilder: (ctx, i) {
                    final g = _groups[i];
                    final checked = _selected.contains(g.id);
                    return Container(
                      margin: const EdgeInsets.symmetric(vertical: 4),
                      decoration: BoxDecoration(
                        color: cs.surface,
                        border: Border.all(color: checked ? _amber.withValues(alpha: 0.7) : cs.onSurface.withValues(alpha: 0.12)),
                        borderRadius: BorderRadius.circular(8),
                      ),
                      child: Padding(
                        padding: const EdgeInsets.fromLTRB(4, 4, 12, 4),
                        child: Row(
                          children: [
                            Checkbox(
                              value: checked,
                              activeColor: _amber,
                              checkColor: const Color(0xFF0B0D10),
                              onChanged: (v) => setState(() {
                                if (v == true) {
                                  _selected.add(g.id);
                                } else {
                                  _selected.remove(g.id);
                                }
                              }),
                            ),
                            Expanded(
                              child: Column(
                                crossAxisAlignment: CrossAxisAlignment.start,
                                children: [
                                  Text(g.title, style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 14)),
                                  const SizedBox(height: 2),
                                  Text(g.description, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.7))),
                                  const SizedBox(height: 2),
                                  Text('${g.fileCount} 个文件 · ${g.paths.length} 个位置',
                                      style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.5))),
                                ],
                              ),
                            ),
                            const SizedBox(width: 8),
                            Text(formatBytes(g.sizeBytes),
                                style: const TextStyle(fontWeight: FontWeight.w700, fontSize: 14)),
                          ],
                        ),
                      ),
                    );
                  },
                ),
        ),
        SafeArea(
          top: false,
          child: Padding(
            padding: const EdgeInsets.fromLTRB(16, 4, 16, 10),
            child: Row(
              children: [
                TextButton(
                  onPressed: _groups.isEmpty
                      ? null
                      : () => setState(() {
                            if (_selected.length == _groups.length) {
                              _selected.clear();
                            } else {
                              _selected
                                ..clear()
                                ..addAll(_groups.map((g) => g.id));
                            }
                          }),
                  child: Text(_selected.length == _groups.length && _groups.isNotEmpty ? '清空选择' : '全选'),
                ),
                const Spacer(),
                FilledButton.icon(
                  onPressed: _selected.isEmpty || _cleaning || _scanning ? null : _clean,
                  icon: const Icon(Icons.delete_sweep_outlined, size: 18),
                  label: Text('清理所选 (${formatBytes(_selectedBytes)})'),
                ),
              ],
            ),
          ),
        ),
      ],
    );
  }
}

// ============================================================================
// 工具箱：清理统计 / 大文件清理 / 残留安装包 / 应用占用排行
// ============================================================================
class _ToolsView extends StatefulWidget {
  const _ToolsView();

  @override
  State<_ToolsView> createState() => _ToolsViewState();
}

class _ToolsViewState extends State<_ToolsView> {
  CleanHistory? _history;
  List<FileEntry> _largeFiles = [];
  List<FileEntry> _apks = [];
  List<AppStorageInfo> _appStorage = [];
  bool _usageOk = true;
  bool _scanningLarge = false;
  bool _scanningApks = false;
  bool _scanningStorage = false;
  final Set<String> _selLarge = {};
  final Set<String> _selApks = {};
  List<QuarantineEntry> _quarantine = [];

  @override
  void initState() {
    super.initState();
    _loadHistory();
    _loadQuarantine();
    if (Platform.isAndroid) _refreshUsage();
  }

  Future<void> _loadQuarantine() async {
    final list = await QuarantineStore.list();
    if (mounted) setState(() => _quarantine = list);
  }

  Future<void> _loadHistory() async {
    final h = await HistoryStore.load();
    if (mounted) setState(() => _history = h);
  }

  Future<void> _refreshUsage() async {
    final ok = await AndroidBridgeTools.hasUsageAccess();
    if (mounted) setState(() => _usageOk = ok);
  }

  Future<void> _scanLarge() async {
    setState(() {
      _scanningLarge = true;
      _selLarge.clear();
    });
    List<FileEntry> list;
    if (Platform.isAndroid) {
      list = await AndroidBridgeTools.scanLargeFiles(20 * 1024 * 1024);
    } else {
      list = await ToolsScanner.scanLargeFiles(minBytes: 50 * 1024 * 1024);
    }
    if (!mounted) return;
    setState(() {
      _largeFiles = list;
      _scanningLarge = false;
    });
  }

  Future<void> _deleteLarge() async {
    final targets = _largeFiles.where((f) => _selLarge.contains(f.path)).toList();
    if (targets.isEmpty) return;
    final ok = await _confirm('删除选中大文件', '将永久删除 ${targets.length} 个文件（${formatBytes(targets.fold<int>(0, (s, f) => s + f.size))}），不可恢复。确认继续？');
    if (!ok) return;
    var freed = 0;
    var count = 0;
    for (final f in targets) {
      try {
        final file = File(f.path);
        if (file.existsSync()) {
          await file.delete();
          freed += f.size;
          count++;
        }
      } catch (_) {}
    }
    await HistoryStore.addFilesDeleted(freed, count);
    await _loadHistory();
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(content: Text('已删除 $count 个文件，释放 ${formatBytes(freed)}')),
    );
    await _scanLarge();
  }

  Future<void> _scanApks() async {
    setState(() {
      _scanningApks = true;
      _selApks.clear();
    });
    final list = await AndroidBridgeTools.scanApks();
    if (!mounted) return;
    setState(() {
      _apks = list;
      _scanningApks = false;
    });
  }

  Future<void> _deleteApks() async {
    final targets = _apks.where((f) => _selApks.contains(f.path)).toList();
    if (targets.isEmpty) return;
    final ok = await _confirm('删除选中安装包', '将永久删除 ${targets.length} 个 APK 文件（${formatBytes(targets.fold<int>(0, (s, f) => s + f.size))}）。确认继续？');
    if (!ok) return;
    var freed = 0;
    var count = 0;
    for (final f in targets) {
      try {
        final file = File(f.path);
        if (file.existsSync()) {
          await file.delete();
          freed += f.size;
          count++;
        }
      } catch (_) {}
    }
    await HistoryStore.addFilesDeleted(freed, count, apk: true);
    await _loadHistory();
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(content: Text('已删除 $count 个安装包，释放 ${formatBytes(freed)}')),
    );
    await _scanApks();
  }

  Future<void> _loadAppStorage() async {
    setState(() => _scanningStorage = true);
    final list = await AndroidBridgeTools.appStorage();
    if (!mounted) return;
    setState(() {
      _appStorage = list;
      _scanningStorage = false;
    });
  }

  Future<bool> _confirm(String title, String message) async {
    final r = await showDialog<bool>(
      context: context,
      builder: (ctx) => AlertDialog(
        title: Text(title),
        content: Text(message),
        actions: [
          TextButton(onPressed: () => Navigator.pop(ctx, false), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(ctx, true), child: const Text('确认')),
        ],
      ),
    );
    return r == true;
  }

  Widget _card({required BuildContext context, required String title, required String subtitle, required Widget child}) {
    final cs = Theme.of(context).colorScheme;
    return Container(
      margin: const EdgeInsets.symmetric(vertical: 5),
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        color: cs.surface,
        border: Border.all(color: cs.onSurface.withValues(alpha: 0.12)),
        borderRadius: BorderRadius.circular(8),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(title, style: const TextStyle(fontWeight: FontWeight.w700, fontSize: 14.5)),
          const SizedBox(height: 2),
          Text(subtitle, style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.68))),
          const SizedBox(height: 8),
          child,
        ],
      ),
    );
  }

  Widget _fileList(BuildContext context, List<FileEntry> files, Set<String> sel, VoidCallback onChanged) {
    final cs = Theme.of(context).colorScheme;
    return Column(
      children: files.map((f) {
        final checked = sel.contains(f.path);
        return InkWell(
          onTap: () {
            if (checked) {
              sel.remove(f.path);
            } else {
              sel.add(f.path);
            }
            onChanged();
          },
          child: Row(
            children: [
              Checkbox(
                value: checked,
                activeColor: _amber,
                checkColor: const Color(0xFF0B0D10),
                onChanged: (v) {
                  if (v == true) {
                    sel.add(f.path);
                  } else {
                    sel.remove(f.path);
                  }
                  onChanged();
                },
              ),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(f.name, overflow: TextOverflow.ellipsis, style: const TextStyle(fontSize: 13)),
                    Text(f.path,
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.5), fontFamily: 'monospace')),
                  ],
                ),
              ),
              const SizedBox(width: 8),
              Text(formatBytes(f.size), style: const TextStyle(fontWeight: FontWeight.w600, fontSize: 12.5)),
            ],
          ),
        );
      }).toList(),
    );
  }

  @override
  Widget build(BuildContext context) {
    final cs = Theme.of(context).colorScheme;
    final h = _history;
    return ListView(
      padding: const EdgeInsets.fromLTRB(12, 10, 12, 16),
      children: [
        _card(
          context: context,
          title: '隔离区（可恢复）',
          subtitle: Platform.isAndroid
              ? 'Android 端风险项通过系统设置处理，不使用文件隔离'
              : '被处置的启动项/文件会移到这里，可一键恢复到原路径',
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(children: [
                OutlinedButton.icon(
                  onPressed: _loadQuarantine,
                  icon: const Icon(Icons.refresh, size: 18),
                  label: const Text('刷新隔离区'),
                ),
                const SizedBox(width: 10),
                Text('共 ${_quarantine.length} 项', style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.6))),
              ]),
              ..._quarantine.take(20).map((q) => Padding(
                    padding: const EdgeInsets.only(top: 6),
                    child: Row(
                      children: [
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(q.title, style: const TextStyle(fontSize: 12.5, fontWeight: FontWeight.w600)),
                              Text(q.originalPath, maxLines: 1, overflow: TextOverflow.ellipsis, style: TextStyle(fontSize: 11, color: cs.onSurface.withValues(alpha: 0.5), fontFamily: 'monospace')),
                            ],
                          ),
                        ),
                        TextButton(
                          onPressed: () async {
                            final msg = await QuarantineStore.restore(q);
                            if (!mounted) return;
                            ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(msg)));
                            await _loadQuarantine();
                          },
                          child: const Text('恢复'),
                        ),
                      ],
                    ),
                  )),
            ],
          ),
        ),
        _card(
          context: context,
          title: '清理统计',
          subtitle: '记录本机清理释放的空间与文件数量',
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Wrap(spacing: 18, runSpacing: 6, children: [
                Text('累计释放：${formatBytes(h?.totalFreedBytes ?? 0)}', style: const TextStyle(fontWeight: FontWeight.w600)),
                Text('删除文件：${h?.totalDeletedFiles ?? 0} 个'),
                Text('清理次数：${h?.cleanRuns ?? 0} 次'),
              ]),
              if (h?.lastCleanAt != null)
                Padding(
                  padding: const EdgeInsets.only(top: 4),
                  child: Text('上次清理：${h!.lastCleanAt!.replaceFirst('T', ' ').split('.').first}',
                      style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.65))),
                ),
            ],
          ),
        ),
        _card(
          context: context,
          title: '大文件查找',
          subtitle: Platform.isAndroid
              ? '扫描共享存储中 ≥20MB 的文件（需授予“所有文件访问”）'
              : '扫描用户主目录中 ≥50MB 的文件（跳过缓存/系统目录）',
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Row(children: [
                OutlinedButton.icon(
                  onPressed: _scanningLarge ? null : _scanLarge,
                  icon: const Icon(Icons.search, size: 18),
                  label: Text(_scanningLarge ? '扫描中…' : '扫描大文件'),
                ),
                const SizedBox(width: 10),
                if (_largeFiles.isNotEmpty)
                  FilledButton.icon(
                    onPressed: _selLarge.isEmpty ? null : _deleteLarge,
                    icon: const Icon(Icons.delete_outline, size: 18),
                    label: Text('删除所选 (${_selLarge.length})'),
                  ),
              ]),
              if (_largeFiles.isEmpty && !_scanningLarge)
                Padding(
                  padding: const EdgeInsets.only(top: 6),
                  child: Text('尚未扫描', style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.55))),
                ),
              if (_largeFiles.isNotEmpty) ...[
                Row(children: [
                  TextButton(
                    onPressed: () => setState(() {
                      if (_selLarge.length == _largeFiles.length) {
                        _selLarge.clear();
                      } else {
                        _selLarge
                          ..clear()
                          ..addAll(_largeFiles.map((e) => e.path));
                      }
                    }),
                    child: Text(_selLarge.length == _largeFiles.length ? '清空选择' : '全选'),
                  ),
                  Text('共 ${_largeFiles.length} 个', style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.6))),
                ]),
                _fileList(context, _largeFiles, _selLarge, () => setState(() {})),
              ],
            ],
          ),
        ),
        if (Platform.isAndroid) ...[
          _card(
            context: context,
            title: '残留安装包清理',
            subtitle: '查找共享存储中的 .apk 文件（下载目录、根目录等）',
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(children: [
                  OutlinedButton.icon(
                    onPressed: _scanningApks ? null : _scanApks,
                    icon: const Icon(Icons.search, size: 18),
                    label: Text(_scanningApks ? '扫描中…' : '扫描 APK'),
                  ),
                  const SizedBox(width: 10),
                  if (_apks.isNotEmpty)
                    FilledButton.icon(
                      onPressed: _selApks.isEmpty ? null : _deleteApks,
                      icon: const Icon(Icons.delete_outline, size: 18),
                      label: Text('删除所选 (${_selApks.length})'),
                    ),
                ]),
                if (_apks.isNotEmpty) ...[
                  Row(children: [
                    TextButton(
                      onPressed: () => setState(() {
                        if (_selApks.length == _apks.length) {
                          _selApks.clear();
                        } else {
                          _selApks
                            ..clear()
                            ..addAll(_apks.map((e) => e.path));
                        }
                      }),
                      child: Text(_selApks.length == _apks.length ? '清空选择' : '全选'),
                    ),
                    Text('共 ${_apks.length} 个', style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.6))),
                  ]),
                  _fileList(context, _apks, _selApks, () => setState(() {})),
                ],
              ],
            ),
          ),
          _card(
            context: context,
            title: '应用占用排行',
            subtitle: '统计用户安装应用的数据与缓存占用（需“使用情况访问”权限）',
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                if (!_usageOk)
                  FilledButton.icon(
                    onPressed: () async {
                      await AndroidBridgeTools.requestUsageAccess();
                      if (mounted) {
                        ScaffoldMessenger.of(context).showSnackBar(
                          const SnackBar(content: Text('请在“使用情况访问”列表中允许 ProtectCleaner，返回后点“刷新”')),
                        );
                      }
                    },
                    icon: const Icon(Icons.lock_open_outlined, size: 18),
                    label: const Text('去授权“使用情况访问”'),
                  )
                else
                  Row(children: [
                    OutlinedButton.icon(
                      onPressed: _scanningStorage ? null : _loadAppStorage,
                      icon: const Icon(Icons.refresh, size: 18),
                      label: Text(_scanningStorage ? '统计中…' : '刷新占用排行'),
                    ),
                  ]),
                ..._appStorage.map((a) => Padding(
                      padding: const EdgeInsets.only(top: 6),
                      child: Row(
                        children: [
                          Expanded(child: Text('${a.label}  (${a.package})', overflow: TextOverflow.ellipsis, style: const TextStyle(fontSize: 12.5))),
                          Text('${formatBytes(a.total)}（缓存 ${formatBytes(a.cache)}）',
                              style: TextStyle(fontSize: 12, color: cs.onSurface.withValues(alpha: 0.75))),
                        ],
                      ),
                    )),
              ],
            ),
          ),
        ],
      ],
    );
  }
}
