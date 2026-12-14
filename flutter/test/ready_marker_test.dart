import 'package:aether_gui/aether.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  String? marker(String name) =>
      Aether.readyMarker(Aether.presets.firstWhere((p) => p.name == name));

  test('Psiphon and Tor exits wait for the core ready line', () {
    expect(marker('MASQUE HTTP/2 → Psiphon'), 'psiphon is ready');
    expect(marker('Psiphon alone'), 'psiphon is ready');
    expect(marker('MASQUE → Tor'), 'tor is ready');
    expect(marker('Tor alone'), 'tor is ready');
  });

  test('a fresh scan skips the remembered gateways', () {
    expect(
      Aether.coreEnvironment('turbo', false)['AETHER_QUICK_RECONNECT'],
      '1',
    );
    expect(
      Aether.coreEnvironment('turbo', true)['AETHER_QUICK_RECONNECT'],
      '0',
    );
  });

  test('a live tunnel drop is recognised, scan retries are not', () {
    expect(
      Aether.isTunnelDrop(
        '[2026-12-05T14:38:19.088Z WARN  aether] [-] MASQUE tunnel ended: other: '
        'tunnel exited: masque: h2 body: connection aborted; reconnecting',
      ),
      isTrue,
    );
    expect(
      Aether.isTunnelDrop('[-] psiphon lost its tunnel; it is reconnecting'),
      isTrue,
    );
    expect(
      Aether.isTunnelDrop(
        '[-] no usable MASQUE gateway found: prober: no clean endpoint found; rescanning shortly',
      ),
      isFalse,
    );
    expect(
      Aether.isTunnelDrop('[*] retrying last known-good gateway 1.2.3.4:443'),
      isFalse,
    );
  });

  test('warp exits, reverse modes included, trust the validated port', () {
    expect(marker('MASQUE'), isNull);
    expect(marker('WireGuard'), isNull);
    expect(marker('Psiphon + WARP'), isNull);
    expect(marker('Tor + WARP'), isNull);
  });
}
