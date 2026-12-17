import 'dart:io';
import 'dart:ui' show Tristate;

import 'package:aether_gui/aether.dart';
import 'package:aether_gui/main.dart';
// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  testWidgets('Theme switch is accessible and its choice survives relaunch', (
    tester,
  ) async {
    final dir = Directory.systemTemp.createTempSync('aether-theme-');
    Aether.dir = dir.path;
    Aether.exe = '${dir.path}/missing-core';
    final settings = File('${dir.path}/settings.txt')
      ..writeAsStringSync('TrySeconds=31\nShowActivity=0\n');
    final messenger = tester.binding.defaultBinaryMessenger;
    const channel = MethodChannel('aether');
    messenger.setMockMethodCallHandler(channel, (_) async => null);
    tester.binding.platformDispatcher.platformBrightnessTestValue =
        Brightness.light;
    final semantics = tester.ensureSemantics();
    addTearDown(() {
      tester.binding.platformDispatcher.clearPlatformBrightnessTestValue();
      messenger.setMockMethodCallHandler(channel, null);
      dir.deleteSync(recursive: true);
    });

    Future<void> launch() async {
      await tester.pumpWidget(const AetherApp());
      await tester.pumpAndSettle();
    }

    Future<void> openSettings() async {
      await tester.tap(find.byTooltip('Settings'));
      await tester.pumpAndSettle();
    }

    Brightness brightness() =>
        Theme.of(tester.element(find.byType(Scaffold).first)).brightness;

    await launch();
    expect(brightness(), Brightness.dark);
    await openSettings();
    final theme = find.widgetWithText(SwitchListTile, 'Theme');
    await tester.scrollUntilVisible(
      theme,
      200,
      scrollable: find.byType(Scrollable).first,
    );
    expect(
      find.descendant(of: theme, matching: find.text('Dark')),
      findsOneWidget,
    );
    expect(find.bySemanticsLabel('Theme\nDark'), findsOneWidget);
    expect(
      tester
          .getSemantics(find.bySemanticsLabel('Theme\nDark'))
          .getSemanticsData()
          .flagsCollection
          .isToggled,
      Tristate.isTrue,
    );
    await tester.tap(theme);
    await tester.pumpAndSettle();
    expect(
      find.descendant(of: theme, matching: find.text('Light')),
      findsOneWidget,
    );
    expect(
      tester
          .getSemantics(find.bySemanticsLabel('Theme\nLight'))
          .getSemanticsData()
          .flagsCollection
          .isToggled,
      Tristate.isFalse,
    );
    expect(brightness(), Brightness.light);
    expect(settings.readAsStringSync(), contains('TrySeconds=31\n'));
    expect(settings.readAsStringSync(), contains('ShowActivity=0\n'));

    await tester.pumpWidget(const SizedBox.shrink());
    await launch();
    expect(brightness(), Brightness.light);
    await openSettings();
    await tester.scrollUntilVisible(theme, 200, scrollable: find.byType(Scrollable).first);
    await tester.tap(theme);
    await tester.pumpAndSettle();
    expect(brightness(), Brightness.dark);

    await tester.pumpWidget(const SizedBox.shrink());
    await launch();
    expect(brightness(), Brightness.dark);
    await tester.pumpWidget(const SizedBox.shrink());
    semantics.dispose();
  });
}
