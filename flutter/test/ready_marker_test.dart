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

  test('warp exits, reverse modes included, trust the validated port', () {
    expect(marker('MASQUE'), isNull);
    expect(marker('WireGuard'), isNull);
    expect(marker('Psiphon + WARP'), isNull);
    expect(marker('Tor + WARP'), isNull);
  });
}
