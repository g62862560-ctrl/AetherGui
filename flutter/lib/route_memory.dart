import 'dart:convert';

import 'core_options.dart';

// What last worked on one network. names: the newest server names that connected there, comma separated.
typedef NetworkRoute = ({
  String network,
  String? protocol,
  String sni,
  String names,
});

// One entry per network, the last connected first. Network '' is an unknown one, or the single route older versions saved.
class RouteMemory {
  static const _maxNetworks = 20;
  static const _maxNames =
      3; // leaves room for new names in the first batch of five

  static List<NetworkRoute> parse(String? json) {
    try {
      return [
        for (final r in jsonDecode(json ?? '[]') as List)
          (
            network: r['network'] as String,
            protocol: r['protocol'] as String?,
            sni: CoreOptions.normalizeMasqueSni(r['sni'] as String?),
            names: CoreOptions.normalizeMasqueSni(r['names'] as String?),
          ),
      ];
    } catch (_) {
      return [];
    }
  }

  static String format(List<NetworkRoute> routes) => jsonEncode([
    for (final r in routes)
      {
        'network': r.network,
        'protocol': r.protocol,
        'sni': r.sni,
        'names': r.names,
      },
  ]);

  static NetworkRoute find(List<NetworkRoute> routes, String network) =>
      routes.where((r) => r.network == network).firstOrNull ??
      routes.where((r) => r.network.isEmpty).firstOrNull ??
      (network: network, protocol: null, sni: '', names: '');

  static List<NetworkRoute> connected(
    List<NetworkRoute> routes,
    String network,
    String protocol,
    String sni,
  ) {
    final names = {
      sni,
      ...find(routes, network).names.split(','),
    }.where((n) => n.isNotEmpty).take(_maxNames);
    return [
      (network: network, protocol: protocol, sni: sni, names: names.join(',')),
      ...routes
          .where((r) => r.network != network && r.network.isNotEmpty)
          .take(_maxNetworks - 1),
    ];
  }

  // The route stopped working; the names that connected before still lead the next search.
  static List<NetworkRoute> failed(List<NetworkRoute> routes, String network) {
    final failed = find(routes, network);
    return [
      for (final r in routes)
        r == failed
            ? (network: r.network, protocol: null, sni: '', names: r.names)
            : r,
    ];
  }
}
