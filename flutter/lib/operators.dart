import 'dart:convert';

import 'aether.dart';
import 'core_options.dart';

// What usually connects on one internet provider. codes: its SIM operator codes; routes: protocol names, best first.
typedef Operator = ({
  String id,
  String name,
  List<String> codes,
  List<String> routes,
  List<String> sni,
});

// assets/operators.json: bundled with both apps and re-read from GitHub, so it can change without a release.
class Operators {
  static const asset = 'assets/operators.json';
  static const url =
      'https://raw.githubusercontent.com/g62862560-ctrl/AetherGui/main/flutter/assets/operators.json';

  // A route or server name this version does not know is skipped later; a broken entry rejects the whole file.
  static List<Operator> parse(String text) {
    try {
      final list = <Operator>[
        for (final o in jsonDecode(text) as List)
          (
            id: (o['id'] as String).trim(),
            name: (o['name'] as String).trim(),
            codes: (o['codes'] as List).cast<String>().toList(),
            routes: (o['routes'] as List).cast<String>().toList(),
            sni: (o['sni'] as List).cast<String>().toList(),
          ),
      ];
      if (list.length > 100 ||
          list.any(
            (o) => o.id.isEmpty || o.name.isEmpty || o.name.length > 60,
          ) ||
          list.map((o) => o.id).toSet().length != list.length) {
        throw const FormatException('Invalid operator list');
      }
      for (final o in list) {
        CoreOptions.normalizeMasqueSni(o.sni.join(','));
      }
      return list;
    } on FormatException {
      rethrow;
    } catch (_) {
      throw const FormatException('Invalid operator list');
    }
  }

  // The feed cache keeps lines, so the checked file is stored as one.
  static List<String> feedLine(String text) {
    parse(text);
    return [jsonEncode(jsonDecode(text))];
  }

  // The SIM decides on mobile data; elsewhere only the user knows the provider.
  static Operator? find(List<Operator> list, String network, String chosen) =>
      list
          .where(
            (o) => network.startsWith('cell:')
                ? o.codes.contains(network.substring(5))
                : o.id == chosen,
          )
          .firstOrNull;

  // Tries before the ordinary rotation: Psiphon routes ahead of a saved route without Psiphon, the saved route,
  // then what usually works on this provider. Only enabled protocols, each once.
  static List<Preset> plan(Preset? saved, List<Preset> enabled, Operator? op) {
    final advised = [
      for (final name in op?.routes ?? const <String>[])
        ...enabled.where((p) => p.name == name),
    ];
    final psiphon = saved == null
        ? const <Preset>[]
        : Aether.psiphonFirst(saved, enabled);
    return {
      ...advised.where(psiphon.contains),
      ...psiphon,
      ?saved,
      ...advised,
    }.toList();
  }

  // This device's own working names first, then the provider's; three leave room for new ones in a batch of five.
  static String names(String own, Operator? op) => {
    ...own.split(',').where((n) => n.isNotEmpty),
    ...?op?.sni,
  }.take(3).join(',');
}
