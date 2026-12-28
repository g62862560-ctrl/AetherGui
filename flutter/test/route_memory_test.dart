import 'package:aether_gui/aether.dart';
import 'package:aether_gui/core_options.dart';
import 'package:aether_gui/route_memory.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  test('each network keeps its own route and server names', () {
    var routes = RouteMemory.parse(
      RouteMemory.format([
        (
          network: '',
          protocol: 'MASQUE',
          sni: 'old.example',
          names: 'old.example',
        ),
      ]),
    );
    expect(RouteMemory.find(routes, 'A').sni, 'old.example');
    routes = RouteMemory.connected(routes, 'A', 'MASQUE', 'a.example');
    routes = RouteMemory.connected(routes, 'B', 'WireGuard', '');
    expect(RouteMemory.find(routes, 'A').names, 'a.example,old.example');
    expect(RouteMemory.find(routes, 'B').names, '');
    expect(RouteMemory.find(routes, 'C').protocol, isNull);

    routes = RouteMemory.failed(routes, 'A');
    expect(routes.first.network, 'B');
    expect(RouteMemory.find(routes, 'A').protocol, isNull);
    expect(RouteMemory.find(routes, 'A').names, 'a.example,old.example');
    expect(RouteMemory.find(routes, 'B').protocol, 'WireGuard');

    for (final name in ['b.example', 'c.example', 'b.example']) {
      routes = RouteMemory.connected(routes, 'A', 'MASQUE', name);
    }
    expect(
      RouteMemory.find(routes, 'A').names,
      'b.example,c.example,a.example',
    );
    for (var i = 0; i < 30; i++) {
      routes = RouteMemory.connected(routes, 'N$i', 'MASQUE', '');
    }
    expect(routes, hasLength(20));
    expect(routes.first.network, 'N29');
    expect(RouteMemory.parse('broken'), isEmpty);
    expect(RouteMemory.parse('[{"network":"x","sni":"bad_name"}]'), isEmpty);
  });

  test('names that worked on this network lead the first batch', () {
    final preset = Aether.presets.firstWhere(Aether.presetUsesMasque);
    final pool = [for (var i = 0; i < 20; i++) 'n$i.example'];
    const known = 'n7.example,gone.example,n3.example';
    final runs = Aether.sniAttempts(
      preset,
      const CoreOptions(),
      known,
      {},
      pool,
    );
    expect(runs[0], startsWith('n7.example,n3.example,'));
    expect(runs[0]!.split(','), hasLength(5));
    expect(runs[1]!.split(','), isNot(contains('n7.example')));
    final manual = Aether.sniAttempts(
      preset,
      const CoreOptions(),
      known,
      {},
      pool,
      false,
    );
    expect(manual[0], startsWith('n7.example,n3.example,'));
  });
}
