import 'package:aether_gui/aether.dart';
import 'package:aether_gui/core_options.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  test('clearing the cache never touches a WARP identity', () {
    for (final name in [
      'aether.toml',
      'aether-masque.toml',
      'aether-masque-gool.toml',
      'settings.txt',
      'core-options.json',
    ]) {
      expect(Aether.isCacheEntry(name), isFalse, reason: name);
    }
    for (final name in [
      'aether-lastconn.toml',
      'aether-masque-lastconn.toml',
      'aether-tor',
      'aether-masque-psiphon',
      'psiphon-2',
    ]) {
      expect(Aether.isCacheEntry(name), isTrue, reason: name);
    }
    expect(Aether.isIdentityFile('aether-masque.toml'), isTrue);
    expect(Aether.isIdentityFile('aether-masque-lastconn.toml'), isFalse);
  });

  test('LAN sharing and the Psiphon retry folder reach the core', () {
    Aether.dir = '/data/app';
    Aether.psiphon = '/lib/libpsiphon.so';
    final psiphon = Aether.presets.firstWhere(
      (p) => p.args.contains('--masque --psiphon'),
    );
    addTearDown(() {
      Aether.shareLan = false;
      Aether.psiphonSlot = 0;
    });
    var args = Aether.launchArguments(psiphon, const CoreOptions());
    expect(args, contains('127.0.0.1:${Aether.socksPort}'));
    expect(args, isNot(contains('--psiphon-dir')));

    Aether.shareLan = true;
    Aether.psiphonSlot = 2;
    args = Aether.launchArguments(psiphon, const CoreOptions());
    expect(args, contains('0.0.0.0:${Aether.socksPort}'));
    expect(args, contains('0.0.0.0:${Aether.httpPort}'));
    // The internal hop to Psiphon stays on loopback.
    expect(args.where((a) => a.startsWith('0.0.0.0')), hasLength(2));
    expect(args.join(' '), contains('--psiphon-dir /data/app/psiphon-2'));
  });

  test('Iranian sites direct reaches the core', () {
    Aether.dir = '/data/app';
    Aether.psiphon = '/lib/libpsiphon.so';
    addTearDown(() => Aether.directIran = false);
    final masque = Aether.presets.first;
    expect(
      Aether.launchArguments(masque, const CoreOptions()),
      isNot(contains('--route-direct')),
    );
    Aether.directIran = true;
    final args = Aether.launchArguments(masque, const CoreOptions());
    expect(args[args.indexOf('--route-direct') + 1], Aether.iranDirectRoutes);
    // An expert routing setting wins.
    expect(
      Aether.launchArguments(
        masque,
        const CoreOptions(arguments: ['--routes', 'r.txt']),
      ).where((a) => a == '--route-direct'),
      isEmpty,
    );
  });
}
