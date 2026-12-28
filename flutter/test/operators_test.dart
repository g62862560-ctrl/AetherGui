import 'dart:io';

import 'package:aether_gui/aether.dart';
import 'package:aether_gui/operators.dart';
import 'package:aether_gui/sni_feed.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  final text = File('assets/operators.json').readAsStringSync();
  final operators = Operators.parse(text);
  Preset named(String name) =>
      Aether.presets.singleWhere((p) => p.name == name);
  final h2Psiphon = named('MASQUE HTTP/2 → Psiphon');
  final mimPsiphon = named('MASQUE-in-MASQUE → Psiphon');
  final h2 = named('MASQUE HTTP/2');
  final all = [h2Psiphon, mimPsiphon, h2];
  final mci = operators.singleWhere((o) => o.id == 'mci');

  test('the SIM picks the provider on mobile data, the user elsewhere', () {
    String? id(String network, String chosen) =>
        Operators.find(operators, network, chosen)?.id;
    expect(id('cell:43235', 'mci'), 'irancell');
    expect(id('cell:43211', ''), 'mci');
    expect(id('cell:99999', 'mci'), isNull);
    expect(id('lan:192.168.1.1', 'shatel'), 'shatel');
    expect(id('lan:192.168.1.1', ''), isNull);
  });

  test('provider routes lead a new network and follow a saved route', () {
    expect(Operators.plan(null, all, mci), [mimPsiphon]);
    expect(Operators.plan(null, all, null), isEmpty);
    expect(Operators.plan(null, [h2Psiphon], mci), isEmpty);
    expect(Operators.plan(h2, all, mci), [mimPsiphon, h2Psiphon, h2]);
    expect(Operators.plan(h2Psiphon, all, mci), [h2Psiphon, mimPsiphon]);
    expect(Operators.plan(mimPsiphon, all, mci), [mimPsiphon]);
  });

  test('own names come first and broken lists are rejected', () {
    final op = (
      id: 'x',
      name: 'X',
      codes: <String>[],
      routes: <String>[],
      sni: ['a.example', 'b.example', 'c.example'],
    );
    expect(
      Operators.names('own.example', op),
      'own.example,a.example,b.example',
    );
    expect(Operators.names('', null), '');
    for (final bad in ['', 'null', '{}', '[null]', '[{"id":"x"}]']) {
      expect(() => Operators.parse(bad), throwsFormatException, reason: bad);
    }
  });

  test('the downloaded list survives a restart', () {
    final dir = Directory.systemTemp.createTempSync('operators-');
    addTearDown(() => dir.deleteSync(recursive: true));
    final line = Operators.feedLine(text).single;
    final feed = SniFeed(
      directory: dir.path,
      cacheName: 'operators-cache.json',
      parse: Operators.feedLine,
    );
    File('${dir.path}/operators-cache.json').writeAsStringSync(
      '{"version":1,"successAt":"${DateTime.now().toUtc().toIso8601String()}","domains":[${_quote(line)}]}',
    );
    expect(feed.readCache(), [line]);
    expect(feed.shouldCheck, isFalse);
  });
}

String _quote(String s) => '"${s.replaceAll('"', r'\"')}"';
