import 'dart:io';

// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:aether_gui/aether.dart';
import 'package:aether_gui/main.dart';

void main() {
  testWidgets('time advances but only a real stage moves the connection bar', (
    tester,
  ) async {
    final elapsed = Stream<int>.periodic(
      const Duration(seconds: 1),
      (i) => i + 1,
    );
    Future<void> show(StartupStage stage) => tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: SizedBox(
            width: 240,
            child: ConnectionProgress(
              stage: stage,
              attempt: 'SNI 2/2',
              elapsed: elapsed,
              limit: 20,
            ),
          ),
        ),
      ),
    );
    double value() => tester
        .widget<LinearProgressIndicator>(find.byType(LinearProgressIndicator))
        .value!;
    await show(StartupStage.proxy);
    final proxy = value();
    await tester.pump(const Duration(seconds: 3));
    expect(find.textContaining('SNI 2/2'), findsOneWidget);
    expect(find.textContaining('3s / 20s'), findsOneWidget);
    expect(value(), proxy);
    await show(StartupStage.internet);
    expect(find.text('Testing internet access'), findsOneWidget);
    expect(value(), greaterThan(proxy));
    expect(value(), lessThan(1));
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('every launch checks for updates and shows an icon on Home', (
    tester,
  ) async {
    final dir = Directory.systemTemp.createTempSync('aether-update-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    final messenger = tester.binding.defaultBinaryMessenger;
    const channel = MethodChannel('aether');
    messenger.setMockMethodCallHandler(
      channel,
      (call) async => call.method == 'appVersion' ? '1.0.38' : null,
    );
    final real = Aether.latestGuiRelease;
    tester.view.physicalSize = const Size(320, 640);
    tester.view.devicePixelRatio = 1;
    // The test font is about twice as wide as Roboto, so this also stands for large text.
    addTearDown(() {
      Aether.latestGuiRelease = real;
      messenger.setMockMethodCallHandler(channel, null);
      tester.view.reset();
      dir.deleteSync(recursive: true);
    });
    final notice = find.byKey(const Key('updateNotice'));
    var tag = 'v1.0.39', checks = 0;
    Aether.latestGuiRelease = ({int? proxyPort}) async {
      checks++;
      if (tag.isEmpty) throw const SocketException('blocked');
      return (tag, 'https://github.com/x/releases/tag/$tag');
    };
    Future<void> launch() async {
      await tester.pumpWidget(const SizedBox.shrink());
      await tester.pumpWidget(
        MaterialApp(theme: Palette.theme, home: const HomePage()),
      );
      await tester.pumpAndSettle();
      await tester.pump(const Duration(seconds: 6));
      await tester.pumpAndSettle();
    }

    for (var i = 1; i <= 3; i++) {
      await launch();
      expect(checks, i);
      expect(notice, findsOneWidget);
      expect(find.text('Update 1.0.39'), findsOneWidget);
      expect(find.byType(AlertDialog), findsNothing);
    }
    expect(tester.takeException(), isNull);
    expect(tester.getRect(notice).left, greaterThanOrEqualTo(0));
    await tester.tap(notice);
    await tester.pumpAndSettle();
    expect(find.text('Update available'), findsOneWidget);
    await tester.tap(find.text('Later'));
    await tester.pumpAndSettle();

    for (tag in ['v1.0.38', '']) {
      await launch();
      expect(notice, findsNothing);
    }
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('bundled release notes appear once after an upgrade', (
    tester,
  ) async {
    final dir = Directory.systemTemp.createTempSync('aether-upgrade-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    final settings = File('${dir.path}/settings.txt');
    final messenger = tester.binding.defaultBinaryMessenger;
    const channel = MethodChannel('aether');
    messenger.setMockMethodCallHandler(
      channel,
      (call) async => call.method == 'appVersion' ? '1.0.29' : null,
    );
    addTearDown(() {
      messenger.setMockMethodCallHandler(channel, null);
      dir.deleteSync(recursive: true);
    });
    Future<void> launch() async {
      await tester.pumpWidget(
        MaterialApp(theme: Palette.theme, home: const HomePage()),
      );
      await tester.pumpAndSettle();
    }

    final title = find.text('تازه‌های نسخهٔ 1.0.29');
    await launch();
    expect(title, findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
    settings.writeAsStringSync('LastSeenAppVersion=1.0.28\nRealDelayTest=1\n');
    await launch();
    expect(title, findsOneWidget);
    expect(find.textContaining('آزمایش تأخیر واقعی'), findsOneWidget);
    expect(Directionality.of(tester.element(title)), TextDirection.rtl);
    await tester.tap(find.text('باشه'));
    await tester.pumpAndSettle();
    expect(settings.readAsStringSync(), contains('LastSeenAppVersion=1.0.29'));
    expect(
      tester
          .widget<CheckboxListTile>(find.byKey(const Key('realDelayTest')))
          .value,
      isTrue,
    );
    await tester.pumpWidget(const SizedBox.shrink());
    await launch();
    expect(title, findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
  });
  testWidgets(
    'VPN revocation offers a manual retry that starts a new attempt',
    (tester) async {
      final dir = Directory.systemTemp.createTempSync('aether-revoked-');
      Aether.dir = dir.path;
      Aether.exe = '${dir.path}/missing-core';
      const channel = MethodChannel('aether');
      final messenger = tester.binding.defaultBinaryMessenger;
      messenger.setMockMethodCallHandler(channel, (_) async => null);
      addTearDown(() {
        messenger.setMockMethodCallHandler(channel, null);
        dir.deleteSync(recursive: true);
      });
      await tester.pumpWidget(
        MaterialApp(theme: Palette.theme, home: const HomePage()),
      );
      await tester.pumpAndSettle();

      await messenger.handlePlatformMessage(
        'aether',
        const StandardMethodCodec().encodeMethodCall(
          const MethodCall('vpnState', {
            'state': 'disconnected',
            'owned': false,
            'reason': 'revoked',
          }),
        ),
        (_) {},
      );
      await tester.pumpAndSettle();

      final takeover = find.textContaining('Another VPN took over');
      final reconnect = find.byKey(const Key('reconnectVpn'));
      final missingCore = find.textContaining('aether binary missing');
      expect(takeover, findsWidgets);
      expect(reconnect, findsOneWidget);
      expect(find.text('Reconnect Aether'), findsOneWidget);
      expect(missingCore, findsNothing);

      await tester.ensureVisible(reconnect);
      await tester.tap(reconnect);
      await tester.pumpAndSettle();

      expect(missingCore, findsOneWidget);
      expect(takeover, findsNothing);
      expect(reconnect, findsNothing);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );

  testWidgets(
    'native VPN lifecycle reports phases without takeover on requested stop',
    (tester) async {
      final dir = Directory.systemTemp.createTempSync('aether-vpn-stop-');
      Aether.dir = dir.path;
      Aether.exe = '${dir.path}/missing-core';
      const channel = MethodChannel('aether');
      final messenger = tester.binding.defaultBinaryMessenger;
      messenger.setMockMethodCallHandler(channel, (_) async => null);
      String? report;
      messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
        if (call.method == 'Clipboard.setData') {
          report = (call.arguments as Map)['text'] as String;
        }
        return null;
      });
      addTearDown(() {
        messenger.setMockMethodCallHandler(channel, null);
        messenger.setMockMethodCallHandler(SystemChannels.platform, null);
        dir.deleteSync(recursive: true);
      });
      await tester.pumpWidget(
        MaterialApp(theme: Palette.theme, home: const HomePage()),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.byTooltip('Settings'));
      await tester.pumpAndSettle();
      final diagnostics = find.text('Diagnostics');
      await tester.scrollUntilVisible(
        diagnostics,
        200,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.tap(diagnostics);
      await tester.pumpAndSettle();
      final copyReport = find.byKey(const Key('copyDiagnostics'));
      await tester.scrollUntilVisible(
        copyReport,
        300,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.pumpAndSettle();
      await tester.ensureVisible(copyReport);
      await tester.pumpAndSettle();

      for (final (state, phase) in [
        ('starting', 'startingVpn'),
        ('connected', 'connected'),
        ('stopping', 'stopping'),
        ('disconnected', 'disconnected'),
      ]) {
        await messenger.handlePlatformMessage(
          'aether',
          const StandardMethodCodec().encodeMethodCall(
            MethodCall('vpnState', {
              'state': state,
              'owned': state == 'connected',
              'error': null,
              'reason': state == 'disconnected' ? 'requested' : null,
            }),
          ),
          (_) {},
        );
        report = null;
        await tester.tap(copyReport);
        await tester.pump();
        expect(report, contains('Connection state: $phase\n'));
        expect(report, isNot(contains('Another VPN took over')));
      }

      await tester.pageBack();
      await tester.pumpAndSettle();
      await tester.pageBack();
      await tester.pumpAndSettle();
      expect(find.bySemanticsLabel('Connect'), findsOneWidget);
      expect(find.textContaining('Another VPN took over'), findsNothing);
      expect(find.byKey(const Key('reconnectVpn')), findsNothing);
      expect(find.textContaining('aether binary missing'), findsNothing);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );

  testWidgets('a failed connect shows its error on home until dismissed', (
    tester,
  ) async {
    final dir = Directory.systemTemp.createTempSync('aether-error-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    const channel = MethodChannel('aether');
    final messenger = tester.binding.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(channel, (_) async => null);
    addTearDown(() {
      messenger.setMockMethodCallHandler(channel, null);
      dir.deleteSync(recursive: true);
    });
    await tester.pumpWidget(
      MaterialApp(theme: Palette.theme, home: const HomePage()),
    );
    await tester.pumpAndSettle();

    await tester.tap(find.bySemanticsLabel('Connect'));
    await tester.pumpAndSettle();
    expect(find.textContaining('aether binary missing'), findsOneWidget);

    await tester.tap(find.byTooltip('Dismiss error'));
    await tester.pumpAndSettle();
    expect(find.textContaining('aether binary missing'), findsNothing);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('protocol can be selected on Home and is saved', (tester) async {
    final dir = Directory.systemTemp.createTempSync('aether-protocol-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    addTearDown(() => dir.deleteSync(recursive: true));
    await tester.pumpWidget(
      MaterialApp(theme: Palette.theme, home: const HomePage()),
    );
    await tester.pumpAndSettle();

    // Near the top of the sheet: lazy lists build only what is on screen.
    const name = 'MASQUE HTTP/2 + fragmentation';
    final picked = Aether.presets.indexWhere((p) => p.name == name);
    await tester.tap(find.byKey(const Key('connectionProtocol')));
    await tester.pumpAndSettle();
    await tester.tap(find.text(name).last);
    await tester.pumpAndSettle();
    await tester.tap(find.text('Done'));
    await tester.pumpAndSettle();

    expect(
      find.descendant(
        of: find.byKey(const Key('connectionProtocol')),
        matching: find.text(name),
      ),
      findsOneWidget,
    );
    expect(
      File('${dir.path}/settings.txt').readAsStringSync(),
      contains('Preset=$picked'),
    );
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('Auto try seconds are saved only in range', (tester) async {
    final dir = Directory.systemTemp.createTempSync('aether-try-seconds-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    addTearDown(() => dir.deleteSync(recursive: true));
    await tester.pumpWidget(
      MaterialApp(theme: Palette.theme, home: const HomePage()),
    );
    await tester.pumpAndSettle();

    final field = find.byKey(const Key('autoTrySeconds'));
    final delay = find.byKey(const Key('realDelayTest'));
    expect(
      tester.getRect(delay).left,
      greaterThan(tester.getRect(field).right),
    );
    expect(tester.widget<CheckboxListTile>(delay).value, isFalse);
    await tester.tap(delay);
    await tester.pumpAndSettle();
    expect(tester.widget<CheckboxListTile>(delay).value, isTrue);
    expect(
      File('${dir.path}/settings.txt').readAsStringSync(),
      contains('RealDelayTest=1'),
    );
    // Skip appears only while a protocol is being tried.
    expect(find.byKey(const Key('nextProtocol')), findsNothing);
    await tester.enterText(field, '45');
    await tester.pump();
    expect(
      File('${dir.path}/settings.txt').readAsStringSync(),
      contains('TrySeconds=45'),
    );
    await tester.enterText(field, '2');
    await tester.pump();
    expect(
      File('${dir.path}/settings.txt').readAsStringSync(),
      contains('TrySeconds=45'),
    );
    expect(find.text('5–3600'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  for (final size in [
    const Size(320, 568),
    const Size(844, 390),
    const Size(1200, 800),
  ]) {
    testWidgets('home stays simple and settings hold the rest at $size', (
      tester,
    ) async {
      final dir = Directory.systemTemp.createTempSync('aether-layout-');
      Aether.dir = dir.path;
      Aether.exe = '${dir.path}/missing-core';
      tester.view.devicePixelRatio = 1;
      tester.view.physicalSize = size;
      addTearDown(() {
        tester.view.resetPhysicalSize();
        tester.view.resetDevicePixelRatio();
        dir.deleteSync(recursive: true);
      });
      await tester.pumpWidget(
        MaterialApp(theme: Palette.theme, home: const HomePage()),
      );
      await tester.pumpAndSettle();

      // Home: connect, the full protocol list in stable order, and quick settings.
      expect(find.bySemanticsLabel('Connect'), findsOneWidget);
      expect(find.text('Auto - fastest route'), findsOneWidget);
      expect(find.text('You are not protected'), findsNothing);
      expect(find.byKey(const Key('resetOrderConnect')), findsNothing);
      expect(find.byKey(const Key('connectionProtocol')), findsOneWidget);
      expect(find.text('Waiting for logs...'), findsNothing);
      expect(tester.takeException(), isNull);

      // Settings keeps Auto order, the log, and core settings; Protocol stays on Home.
      await tester.tap(find.byTooltip('Settings'));
      await tester.pumpAndSettle();
      expect(find.byType(DropdownMenu<int>), findsNothing);
      expect(find.text('VPN & connection').hitTestable(), findsOneWidget);
      expect(find.text('Psiphon server country'), findsNothing);
      expect(find.byType(ExpansionTile), findsNothing);
      await tester.scrollUntilVisible(
        find.text('Connection'),
        200,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.pumpAndSettle();
      await tester.tap(find.text('Connection'));
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('Auto order'),
        200,
        scrollable: find.byType(Scrollable).first,
      );
      expect(find.text('Auto order'), findsOneWidget);
      expect(find.text('Auto (learns after first connect)'), findsOneWidget);
      // Reset lives beside Auto order now that Home has one button.
      expect(find.byKey(const Key('resetOrderConnect')), findsOneWidget);
      await tester.tap(find.byKey(const Key('openActivity')));
      await tester.pumpAndSettle();
      expect(find.textContaining('SNI feed unavailable'), findsOneWidget);
      expect(find.byKey(const Key('activityLog')), findsOneWidget);
      expect(tester.takeException(), isNull);
      await tester.pageBack();
      await tester.pumpAndSettle();

      await tester.pageBack();
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('Advanced'),
        200,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.ensureVisible(find.text('Advanced'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('Advanced'));
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('Core settings'),
        100,
        scrollable: find.byType(Scrollable).first,
      );
      await tester.tap(find.text('Core settings'));
      await tester.pumpAndSettle();
      await tester.scrollUntilVisible(
        find.text('Additional arguments (JSON array)'),
        150,
        scrollable: find.byType(Scrollable).first,
      );
      expect(find.text('Additional arguments (JSON array)'), findsOneWidget);
      expect(tester.takeException(), isNull);
      await tester.pumpWidget(const SizedBox.shrink());
    });
  }
}
