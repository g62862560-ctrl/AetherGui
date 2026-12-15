// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';

import 'aether.dart';

// Split tunneling: pick the apps by name; returns the selected package names on Done.
class AppPickerPage extends StatefulWidget {
  const AppPickerPage({super.key, required this.selected});
  final Set<String> selected;

  @override
  State<AppPickerPage> createState() => _AppPickerPageState();
}

class _AppPickerPageState extends State<AppPickerPage> {
  late final _selected = {...widget.selected};
  final _apps = Aether.installedApps();
  var _query = '';

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(
      title: Text('Apps (${_selected.length})'),
      actions: [
        TextButton(
          onPressed: () => Navigator.pop(context, _selected),
          child: const Text('Done'),
        ),
      ],
    ),
    body: Column(
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(16, 8, 16, 8),
          child: TextField(
            decoration: const InputDecoration(
              prefixIcon: Icon(Icons.search_rounded),
              hintText: 'Search apps',
            ),
            onChanged: (v) => setState(() => _query = v.trim().toLowerCase()),
          ),
        ),
        Expanded(
          child: FutureBuilder<List<(String, String)>>(
            future: _apps,
            builder: (context, snap) {
              if (snap.hasError) {
                return const Center(child: Text('Could not list apps.'));
              }
              if (!snap.hasData) {
                return const Center(child: CircularProgressIndicator());
              }
              // Selected first, so they stay easy to find and remove.
              final apps =
                  snap.data!
                      .where(
                        (a) =>
                            _query.isEmpty ||
                            a.$2.toLowerCase().contains(_query) ||
                            a.$1.contains(_query),
                      )
                      .toList()
                    ..sort((a, b) {
                      final picked =
                          (_selected.contains(a.$1) ? 0 : 1) -
                          (_selected.contains(b.$1) ? 0 : 1);
                      return picked != 0
                          ? picked
                          : a.$2.toLowerCase().compareTo(b.$2.toLowerCase());
                    });
              return ListView.builder(
                itemCount: apps.length,
                itemBuilder: (_, i) {
                  final (package, label) = apps[i];
                  return CheckboxListTile(
                    title: Text(label),
                    subtitle: Text(package),
                    value: _selected.contains(package),
                    onChanged: (on) => setState(
                      () => on == true
                          ? _selected.add(package)
                          : _selected.remove(package),
                    ),
                  );
                },
              );
            },
          ),
        ),
      ],
    ),
  );
}
