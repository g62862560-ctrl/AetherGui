// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';

import 'aether.dart';
import 'palette.dart';

typedef AutoOrderResult = ({List<int> order, List<int> checked});

String _ago(int epochSeconds) {
  final s = DateTime.now().millisecondsSinceEpoch ~/ 1000 - epochSeconds;
  if (s < 3600) return s < 60 ? 'just now' : '${s ~/ 60}m ago';
  if (s < 86400) return '${s ~/ 3600}h ago';
  return '${s ~/ 86400}d ago';
}

// Verdict first (the answer), then the numbers behind it; used in this list and on Home once connected.
Widget protocolStatLine(
  BuildContext context,
  ProtocolStat st, {
  double fontSize = 12,
}) {
  final green = Palette.foreground(context, Palette.connected);
  final red = Palette.foreground(context, Palette.disconnected);
  final amber = Palette.foreground(context, Palette.connecting);
  final dark = Theme.of(context).brightness == Brightness.dark;
  final muted = dark
      ? const Color(0xFFA9A4B8)
      : Palette.foreground(context, Palette.secondaryText);
  final (verdict, color) = switch (st.verdict) {
    'good' => ('Works for you', green),
    'bad' => ('Often fails', red),
    'maybe' => ('Too few tries', amber),
    _ => ('Not tried yet', dark ? Colors.grey : muted),
  };
  // Each number carries its own meaning color: ok green, failures red, success rate and speed by thresholds.
  TextSpan part(String text, Color c) => TextSpan(
    text: text,
    style: TextStyle(color: c, fontWeight: FontWeight.w600),
  );
  final dot = TextSpan(
    text: ' · ',
    style: TextStyle(color: muted),
  );
  final rate = st.tries == 0 ? 0 : st.ok * 100 ~/ st.tries;
  final avg = st.avgMs / 1000;
  return Text.rich(
    TextSpan(
      children: [
        TextSpan(
          text: verdict,
          style: TextStyle(color: color, fontWeight: FontWeight.w600),
        ),
        if (st.tries > 0) ...[
          const TextSpan(text: '\n'),
          part('${st.ok} ok', st.ok > 0 ? green : muted),
          dot,
          part('${st.fail} failed', st.fail > 0 ? red : muted),
          dot,
          part(
            '$rate% success',
            rate >= 60
                ? green
                : rate >= 30
                ? amber
                : red,
          ),
          if (st.ok > 0) ...[
            dot,
            part(
              'avg ${avg.toStringAsFixed(1)}s',
              avg < 5
                  ? green
                  : avg < 15
                  ? amber
                  : red,
            ),
          ],
          if (st.lastOk > 0)
            TextSpan(
              text: ' · last ok ${_ago(st.lastOk)}',
              style: TextStyle(color: muted),
            ),
        ],
      ],
    ),
    style: TextStyle(fontSize: fontSize),
  );
}

// Which protocols Auto tries, top first. The app keeps this order current after each connect;
// the user may drag or uncheck any of them. Pops the full list order and checked indexes on Save.
class AutoOrderPage extends StatefulWidget {
  const AutoOrderPage({
    super.key,
    required this.order,
    required this.checked,
    required this.ranking,
    this.stats = const {},
    this.onChanged,
  });
  // Called on every edit so the main list follows at once, not only on Save.
  final void Function(AutoOrderResult)? onChanged;
  final Map<int, ProtocolStat> stats; // how each protocol did on this device
  final List<int> order; // full main-list order
  final List<int> checked; // what Auto uses now
  final List<int> ranking; // the plain speed ranking, for Reset
  @override
  State<AutoOrderPage> createState() => _AutoOrderPageState();
}

class _AutoOrderPageState extends State<AutoOrderPage> {
  late List<int> _items;
  late Set<int> _on;

  @override
  void initState() {
    super.initState();
    _fill(widget.order, widget.checked);
  }

  void _fill(List<int> order, List<int> checked) {
    _on = {...checked};
    final items = <int>[];
    for (final i in order) {
      if (i >= 0 && i < Aether.presets.length && !items.contains(i)) {
        items.add(i);
      }
    }
    items.addAll(Aether.menuPresetIndexes.where((i) => !items.contains(i)));
    _items = items;
  }

  void _reset() {
    final auto = [...widget.ranking];
    _fill([
      ...auto,
      ...Aether.menuPresetIndexes.where((i) => !auto.contains(i)),
    ], auto);
  }

  List<int> get _checked => [
    for (final i in _items)
      if (_on.contains(i)) i,
  ];

  void _notify() {
    final checked = _checked;
    if (checked.isNotEmpty) {
      widget.onChanged?.call((order: [..._items], checked: checked));
    }
  }

  void _save() {
    final checked = _checked;
    if (checked.isEmpty) {
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('Check at least one protocol for Auto.')),
      );
      return;
    }
    Navigator.pop(context, (order: _items, checked: checked));
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(
      title: const Text('Auto order'),
      actions: [
        TextButton(
          onPressed: () => setState(() {
            _reset();
            _notify();
          }),
          child: const Text('Reset'),
        ),
        TextButton(onPressed: _save, child: const Text('Save')),
      ],
    ),
    body: Column(
      children: [
        const Padding(
          padding: EdgeInsets.fromLTRB(24, 8, 24, 8),
          child: Text(
            'Auto tries the checked protocols from the top. After each try the app puts the '
            'protocols that worked on top (best success rate, then fastest) and the ones that only '
            'failed at the bottom; your own moves stay otherwise. '
            'Drag the handle to reorder. Reset restores the speed ranking.',
            style: TextStyle(fontSize: 13),
          ),
        ),
        Expanded(
          child: ReorderableListView(
            padding: const EdgeInsets.fromLTRB(16, 0, 16, 24),
            buildDefaultDragHandles: false,
            onReorderItem: (from, to) => setState(() {
              _items.insert(to, _items.removeAt(from));
              _notify();
            }),
            children: [
              for (final (index, i) in _items.indexed)
                CheckboxListTile(
                  key: ValueKey(i),
                  controlAffinity: ListTileControlAffinity.leading,
                  title: Text(Aether.presets[i].label),
                  subtitle: protocolStatLine(
                    context,
                    widget.stats[i] ?? ProtocolStat(),
                  ),
                  value: _on.contains(i),
                  onChanged: (v) => setState(() {
                    v == true ? _on.add(i) : _on.remove(i);
                    _notify();
                  }),
                  secondary: ReorderableDragStartListener(
                    index: index,
                    child: const Icon(Icons.drag_handle_rounded),
                  ),
                ),
            ],
          ),
        ),
      ],
    ),
  );
}
