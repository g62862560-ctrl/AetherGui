import 'dart:convert';
import 'dart:io';
import 'dart:math';

// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:aether_gui/aether.dart';
import 'package:aether_gui/core_options.dart';
import 'package:aether_gui/main.dart';
import 'package:aether_gui/sni_feed.dart';

void main() {
  test(
    'SNI feed accepts intentional empty list and rejects invalid or oversized input',
    () {
      expect(parseSniFeed(' \n\n'), isEmpty);
      expect(parseSniFeed('Example.com\nexample.com\n'), ['example.com']);
      for (final invalid in [
        'https://example.com',
        '*.example.com',
        'localhost',
        'example.com extra',
      ]) {
        expect(() => parseSniFeed(invalid), throwsFormatException);
      }
      expect(() => parseSniFeed('a' * 65537), throwsFormatException);
    },
  );

  test(
    'SNI cache retains valid empty lists and ignores corrupt cache',
    () async {
      final dir = Directory.systemTemp.createTempSync('sni-cache-');
      addTearDown(() => dir.deleteSync(recursive: true));
      final cache = File('${dir.path}/${SniFeed.fileName}');
      cache.writeAsStringSync(
        jsonEncode({
          'version': 1,
          'successAt': DateTime.now().toUtc().toIso8601String(),
          'domains': [],
        }),
      );
      expect(SniFeed(directory: dir.path).readCache(), isEmpty);
      cache.writeAsStringSync('{bad');
      expect(SniFeed(directory: dir.path).readCache(), isNull);
    },
  );
  test('MASQUE SNI normalization, validation and persistence', () async {
    expect(
      CoreOptions.normalizeMasqueSni(
        ' ChatGPT.com, https://www.chatgpt.com/path ;chatgpt.com. ',
      ),
      'chatgpt.com,www.chatgpt.com',
    );
    expect(CoreOptions.normalizeMasqueSni(null), '');
    expect(CoreOptions.normalizeMasqueSni(' , '), '');
    for (final invalid in [
      'localhost',
      '-bad.com',
      'bad-.com',
      'bad_name.com',
      'https://',
      'a..com',
      '1.2',
    ]) {
      expect(
        () => CoreOptions.normalizeMasqueSni(invalid),
        throwsFormatException,
        reason: invalid,
      );
    }
    expect(const CoreOptions().isConfigured, isFalse);
    expect(const CoreOptions().autoMasqueSni, isTrue);
    expect(const CoreOptions(masqueSni: 'chatgpt.com').isConfigured, isTrue);

    final dir = Directory.systemTemp.createTempSync('sni-test-');
    addTearDown(() => dir.deleteSync(recursive: true));
    expect(CoreOptions.load(dir.path).masqueSni, '');
    expect(CoreOptions.load(dir.path).autoMasqueSni, isTrue);
    final file = File('${dir.path}/core-options.json');
    file.writeAsStringSync(
      '{"arguments":[],"environment":{},"startupSeconds":450}',
    );
    expect(CoreOptions.load(dir.path).masqueSni, '');
    expect(CoreOptions.load(dir.path).autoMasqueSni, isTrue);
    final options = CoreOptions.parse(
      '["--stats"]',
      '{"AETHER_MASQUE_SNI":""}',
      '450',
      psiphonRegion: 'DE',
      masqueSni: ' ChatGPT.com ',
    );
    await options.save(dir.path);
    final loaded = CoreOptions.load(dir.path);
    expect(loaded.masqueSni, 'chatgpt.com');
    expect(loaded.autoMasqueSni, isTrue);
    expect(loaded.psiphonRegion, 'DE');
    expect(loaded.arguments, options.arguments);
    expect(loaded.environment, options.environment);
    expect(loaded.startupSeconds, 450);
    CoreOptions.saveMasqueSni(dir.path, 'chess.com');
    expect(CoreOptions.load(dir.path).masqueSni, 'chess.com');
    expect(CoreOptions.load(dir.path).psiphonRegion, 'DE');
    expect(CoreOptions.load(dir.path).autoMasqueSni, isTrue);
    CoreOptions.saveAutoMasqueSni(dir.path, false);
    expect(CoreOptions.load(dir.path).autoMasqueSni, isFalse);
    expect(CoreOptions.load(dir.path).masqueSni, 'chess.com');
    final data = jsonDecode(file.readAsStringSync()) as Map<String, dynamic>;
    data['masqueSni'] = 'bad_name';
    file.writeAsStringSync(jsonEncode(data));
    expect(() => CoreOptions.load(dir.path), throwsFormatException);
  });

  test(
    'auto SNI candidates: last good, custom names, shuffled suggestions',
    () {
      final candidates = Aether.sniCandidates(
        lastGood: 'chatgpt.com',
        configured: 'github.com, chess.com',
        exclude: ['chess.com'],
        random: Random(7),
      );
      expect(candidates.take(2), ['chatgpt.com', 'github.com']);
      expect(candidates, isNot(contains('chess.com')));
      expect(candidates.toSet().length, candidates.length);
      expect(candidates.length, CoreOptions.masqueSniSuggestions.length - 1);
      expect(
        candidates,
        containsAll(
          CoreOptions.masqueSniSuggestions.where((name) => name != 'chess.com'),
        ),
      );
    },
  );

  test('an empty central feed keeps only personal names', () {
    final preset = Aether.presets.firstWhere(Aether.presetUsesMasque);
    expect(
      Aether.sniAttempts(
        preset,
        const CoreOptions(),
        'removed.example',
        {},
        [],
      ),
      [null],
    );
    expect(
      Aether.sniCandidates(
        lastGood: 'TWO.example',
        configured: 'one.example, two.example',
        suggestions: [],
      ),
      ['two.example', 'one.example'],
    );
  });

  test('resume the last enabled route once with its current SNI', () {
    final p = Aether.presets.firstWhere(Aether.presetUsesMasque);
    final wg = Aether.presets.firstWhere((p) => p.name == 'WireGuard');
    const options = CoreOptions();
    const names = ['ok.example'];
    expect(Aether.resumeSeconds, 30);
    expect(
      Aether.resumePreset(p.name, names.first, [wg, p], options, names),
      p,
    );
    expect(Aether.resumePreset(wg.name, '', [wg], options, []), wg);
    expect(
      Aether.resumePreset(p.name, names.first, [wg], options, names),
      isNull,
    );
    expect(Aether.resumePreset(p.name, names.first, [p], options, []), isNull);
    expect(
      Aether.resumePreset(
        p.name,
        names.first,
        [p],
        const CoreOptions(environment: {'AETHER_MASQUE_SNI': ''}),
        names,
      ),
      isNull,
    );
  });

  test('Psiphon routes go before a saved route without Psiphon', () {
    Preset named(String n) => Aether.presets.firstWhere((p) => p.name == n);
    final h2Psiphon = named('MASQUE HTTP/2 → Psiphon');
    final mimPsiphon = named('MASQUE-in-MASQUE → Psiphon');
    final h2 = named('MASQUE HTTP/2');
    final all = [h2, mimPsiphon, h2Psiphon];
    expect(Aether.psiphonFirst(h2, all), [h2Psiphon, mimPsiphon]);
    expect(Aether.psiphonFirst(h2, [h2, mimPsiphon]), [mimPsiphon]);
    expect(Aether.psiphonFirst(mimPsiphon, all), isEmpty);
  });

  test('each Auto MASQUE route gets two five-name scans unless overridden', () {
    Aether.lyrebird = '/native/liblyrebird.so';
    Aether.psiphon = '/native/libpsiphon.so';
    const options = CoreOptions(masqueSni: 'one.example,two.example');
    for (final preset in Aether.presets) {
      final names = Aether.sniAttempts(preset, options, 'last.example');
      if (Aether.presetUsesMasque(preset)) {
        expect(names, hasLength(2));
        expect(names.expand((n) => n!.split(',')).toSet(), hasLength(10));
        for (final batch in names) {
          expect(batch!.split(','), hasLength(5));
          final args = Aether.launchArguments(
            preset,
            options,
            masqueSniOverride: batch,
          );
          expect(args.where((a) => a == '--masque-sni'), hasLength(1));
          expect(args[args.indexOf('--masque-sni') + 1], batch);
        }
      } else {
        expect(names, [null]);
      }
      for (final override in const [
        CoreOptions(autoMasqueSni: false, masqueSni: 'manual.example'),
        CoreOptions(arguments: ['--masque-sni=expert.example']),
        CoreOptions(environment: {'AETHER_MASQUE_SNI': ''}),
      ]) {
        expect(Aether.sniAttempts(preset, override, 'last.example'), [null]);
      }
    }
  });

  test('manual protocol SNI batches still cap at five and avoid repeats', () {
    const options = CoreOptions(
      masqueSni:
          'one.example,two.example,three.example,four.example,five.example,six.example,seven.example',
    );
    final preset = Aether.presets.firstWhere(Aether.presetUsesMasque);
    final tried = <String>{};
    final pool = Aether.sniCandidates(
      lastGood: 'last.example',
      configured: options.masqueSni,
    ).toSet();
    final first = Aether.sniAttempts(
      preset,
      options,
      'last.example',
      tried,
      null,
      false,
    );
    expect(
      first.single,
      'last.example,one.example,two.example,three.example,four.example',
    );
    while (tried.length < pool.length) {
      final batch = Aether.sniAttempts(
        preset,
        options,
        'last.example',
        tried,
        null,
        false,
      ).single!.split(',');
      expect(batch.length, inInclusiveRange(1, 5));
      expect(batch.toSet().intersection(tried), isEmpty);
      tried.addAll(batch);
    }
    expect(
      Aether.sniAttempts(preset, options, 'last.example', tried, null, false),
      first,
    );
  });

  test('short pools use every name once per scan and rotate the lead', () {
    final preset = Aether.presets.firstWhere(Aether.presetUsesMasque);
    final tried = {'one.example', 'two.example'};
    final names = Aether.sniAttempts(
      preset,
      const CoreOptions(),
      'one.example',
      tried,
      ['one.example', 'two.example', 'three.example'],
    );
    expect(names.first, startsWith('three.example,'));
    expect(names.last, isNot(startsWith('three.example,')));
    for (final batch in names) {
      expect(
        batch!.split(','),
        unorderedEquals(['one.example', 'two.example', 'three.example']),
      );
    }
    expect(tried, isEmpty);
    expect(
      Aether.sniAttempts(preset, const CoreOptions(), null, {}, [
        'only.example',
      ]),
      ['only.example', 'only.example'],
    );
    expect(Aether.autoSniSeconds(300), 30);
    expect(Aether.autoSniSeconds(10), 10);
  });

  test(
    'Auto timeout cancels startup, not the session or a live tunnel',
    () async {
      final session = Cancel();
      late Cancel probe;
      final lateResult = await Aether.autoSniStartup(
        session,
        const Duration(milliseconds: 25),
        (token) async {
          probe = token;
          await token.delay(500);
          return (true, null);
        },
      );
      expect(lateResult.$1, isFalse);
      expect(probe.isCancelled, isTrue);
      expect(session.isCancelled, isFalse);
      final ok = await Aether.autoSniStartup(
        session,
        const Duration(seconds: 1),
        (_) async => (true, 23),
      );
      expect(ok, (true, 23));
      final pending = Aether.autoSniStartup(
        session,
        const Duration(seconds: 2),
        (_) => Future.delayed(const Duration(seconds: 1), () => (true, 23)),
      );
      session.cancel();
      await expectLater(
        pending.timeout(const Duration(milliseconds: 300)),
        throwsA(isA<Cancelled>()),
      );
      await expectLater(
        Aether.autoSniStartup(
          session,
          const Duration(seconds: 1),
          (_) async => (true, 0),
        ),
        throwsA(isA<Cancelled>()),
      );
    },
  );

  test('explicit SNI override wins and MASQUE validation needs end-to-end', () {
    final preset = Aether.presets.firstWhere((p) => p.name == 'MASQUE HTTP/2');
    expect(
      Aether.launchArguments(
        preset,
        const CoreOptions(masqueSni: 'chatgpt.com'),
      ),
      containsAll(['--masque-sni', 'chatgpt.com']),
    );
    final overridden = Aether.launchArguments(
      preset,
      const CoreOptions(masqueSni: 'chatgpt.com'),
      masqueSniOverride: 'github.com',
    );
    final index = overridden.indexOf('--masque-sni');
    expect(overridden[index + 1], 'github.com');
    expect(overridden, isNot(contains('chatgpt.com')));
    final suppressed = Aether.launchArguments(
      preset,
      const CoreOptions(masqueSni: 'chatgpt.com'),
      masqueSniOverride: '',
    );
    expect(suppressed, isNot(contains('--masque-sni')));
    expect(suppressed, isNot(contains('chatgpt.com')));
    expect(
      Aether.masqueTunnelValidated(
        '[h2] tunnel validated (end-to-end data confirmed); exposing socks5',
      ),
      isTrue,
    );
    expect(
      Aether.masqueTunnelValidated(
        '[+] masque tunnel validated (end-to-end data confirmed); exposing socks5',
      ),
      isTrue,
    );
    expect(
      Aether.masqueTunnelValidated(
        '[+] [?8] wireguard tunnel validated (end-to-end data confirmed)',
      ),
      isFalse,
    );
    expect(
      Aether.masqueTunnelValidated(
        '[h2] data-plane validation timed out; edge accepts control but drops traffic',
      ),
      isFalse,
    );
    expect(
      Aether.masqueTunnelValidated('[h2] connect-ip request sent to edge'),
      isFalse,
    );
  });

  test('all presets scope MASQUE SNI and preserve explicit overrides', () {
    Aether.lyrebird = '/native/liblyrebird.so';
    Aether.psiphon = '/native/libpsiphon.so';
    for (final preset in Aether.presets) {
      final relevant = preset.args
          .split(' ')
          .any(
            (a) => const [
              '--masque',
              '--mim',
              '--masque-in-masque',
              '--gool',
            ].contains(a),
          );
      final baseline = Aether.launchArguments(preset, const CoreOptions());
      expect(baseline, isNot(contains('--masque-sni')));
      final args = Aether.launchArguments(
        preset,
        const CoreOptions(masqueSni: ' chatgpt.com '),
      );
      expect(args.contains('--masque-sni'), relevant, reason: preset.name);
      if (relevant) {
        final index = args.indexOf('--masque-sni');
        expect(args[index + 1], 'chatgpt.com');
        args.removeRange(index, index + 2);
      }
      expect(args, baseline);
      for (final explicit in [
        const CoreOptions(
          arguments: ['--masque-sni', 'github.com'],
          masqueSni: 'chatgpt.com',
        ),
        const CoreOptions(
          arguments: ['--masque-sni='],
          masqueSni: 'chatgpt.com',
        ),
        const CoreOptions(
          environment: {'AETHER_MASQUE_SNI': ''},
          masqueSni: 'chatgpt.com',
        ),
        const CoreOptions(
          environment: {'aether_masque_sni': 'github.com'},
          masqueSni: 'chatgpt.com',
        ),
      ]) {
        expect(explicit.hasMasqueSniOverride, isTrue);
        final actual = Aether.launchArguments(preset, explicit);
        expect(actual, isNot(contains('chatgpt.com')));
        expect(actual, containsAll(explicit.arguments));
      }
    }
    expect(
      const CoreOptions(
        arguments: ['--masque-sni-extra=x'],
      ).hasMasqueSniOverride,
      isFalse,
    );
    expect(
      const CoreOptions(arguments: ['--MASQUE-SNI=x']).hasMasqueSniOverride,
      isFalse,
    );
  });

  testWidgets('settings saves MASQUE SNI and warns on invalid input', (
    tester,
  ) async {
    const channel = MethodChannel('aether');
    final messenger = tester.binding.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(channel, (_) async => null);
    final dir = Directory.systemTemp.createTempSync('sni-widget-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    final settings = File('${dir.path}/settings.txt')
      ..writeAsStringSync(
        'Preset=-1\nLastProtocol=MASQUE HTTP/2 → Psiphon\nLastMasqueSni=github.com\n',
      );
    addTearDown(() => messenger.setMockMethodCallHandler(channel, null));
    addTearDown(() async {
      await tester.runAsync(() async {
        for (var attempt = 0; ; attempt++) {
          try {
            dir.deleteSync(recursive: true);
            break;
          } on FileSystemException {
            if (attempt == 20) rethrow;
            await Future<void>.delayed(const Duration(milliseconds: 100));
          }
        }
      });
    });
    await tester.pumpWidget(
      MaterialApp(theme: Palette.theme, home: const HomePage()),
    );
    await tester.pumpAndSettle();
    expect(
      settings.readAsStringSync(),
      contains(
        'Routes=[{"network":"","protocol":"MASQUE HTTP/2 → Psiphon","sni":"github.com","names":"github.com"}]\n',
      ),
      reason: 'startup must preserve the working pair without changing Auto',
    );
    expect(settings.readAsStringSync(), contains('Preset=-1\n'));
    await tester.tap(find.byTooltip('Settings'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Server preferences'));
    await tester.pumpAndSettle();
    final field = find.byKey(const Key('masqueSniField'));
    expect(field, findsOneWidget);
    expect(find.textContaining('One or more domains'), findsOneWidget);
    await tester.ensureVisible(field);
    await tester.enterText(field, 'bad_name');
    await tester.pumpAndSettle();
    expect(find.textContaining('Invalid MASQUE SNI name'), findsOneWidget);
    expect(CoreOptions.load(dir.path).masqueSni, '');
    await tester.enterText(field, 'chatgpt.com\nexample.org\n');
    await tester.runAsync(() async {
      await Future<void>.delayed(const Duration(milliseconds: 100));
    });
    await tester.pumpAndSettle();
    expect(find.textContaining('Invalid MASQUE SNI name'), findsNothing);
    expect(CoreOptions.load(dir.path).masqueSni, 'chatgpt.com,example.org');
    Future<void> suggestGithub() async {
      await tester.tap(find.byTooltip('Suggested MASQUE server names'));
      await tester.pumpAndSettle();
      final suggestion = find.text('github.com').last;
      await tester.scrollUntilVisible(
        suggestion,
        100,
        scrollable: find.byType(Scrollable).last,
      );
      await tester.pumpAndSettle();
      await tester.tap(suggestion);
      await tester.pumpAndSettle();
    }

    const saved = 'chatgpt.com,example.org,github.com';
    await suggestGithub();
    expect(CoreOptions.load(dir.path).masqueSni, saved);
    await suggestGithub();
    expect(tester.widget<TextField>(field).controller!.text, saved);
    const draft = '$saved\nunfinished';
    await tester.enterText(field, draft);
    await tester.pumpAndSettle();
    await suggestGithub();
    expect(tester.widget<TextField>(field).controller!.text, draft);
    expect(find.textContaining('Invalid MASQUE SNI name'), findsOneWidget);
    expect(CoreOptions.load(dir.path).masqueSni, saved);
    await tester.enterText(field, saved);
    await tester.pumpAndSettle();
    final autoSwitch = find.byKey(const Key('autoMasqueSniSwitch'));
    await tester.ensureVisible(autoSwitch);
    await tester.tap(autoSwitch);
    await tester.pumpAndSettle();
    expect(CoreOptions.load(dir.path).autoMasqueSni, isFalse);
    expect(
      CoreOptions.load(dir.path).masqueSni,
      'chatgpt.com,example.org,github.com',
    );
    expect(tester.takeException(), isNull);
  });

  test('reads the server name the core switched to', () {
    expect(
      Aether.switchedSni(
        '[-] the scan reached gateways only with the server name github.com; switching to it',
      ),
      'github.com',
    );
    expect(
      Aether.switchedSni(
        '[-] the scan reached gateways only with the stun opener; switching to it',
      ),
      isNull,
    );
    expect(
      Aether.switchedSni('[+] selected MASQUE gateway 1.2.3.4:443'),
      isNull,
    );
  });

  test('try time defaults to 30s and moves an old saved 60s once', () {
    expect(Aether.defaultTrySecs, 30);
    expect(Aether.migrateTrySecs(60, false), 30);
    expect(Aether.migrateTrySecs(60, true), 60);
    expect(Aether.migrateTrySecs(45, false), 45);
  });
}
