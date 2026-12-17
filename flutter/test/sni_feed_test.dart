import 'dart:convert';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:aether_gui/sni_feed.dart';

void main() {
  test('validates feed entries and permits empty lists', () {
    expect(parseSniFeed('One.example\n\none.example\ntwo.example\n'), ['one.example', 'two.example']);
    expect(parseSniFeed(''), isEmpty);
    expect(() => parseSniFeed('good.example\nbad_name.example'), throwsFormatException);
    expect(() => parseSniFeed('https://example.com'), throwsFormatException);
  });

  test('validates cached list before applying refresh throttle', () {
    final dir = Directory.systemTemp.createTempSync('sni-feed-test');
    addTearDown(() => dir.deleteSync(recursive: true));
    final now = DateTime.utc(2026, 1, 1);
    final file = File('${dir.path}/${SniFeed.fileName}');
    final feed = SniFeed(directory: dir.path, now: () => now);
    file.writeAsStringSync(jsonEncode({'version': 1, 'successAt': now.toIso8601String(), 'domains': ['bad_name']}));
    expect(feed.readCache(), isNull);
    expect(feed.shouldCheck, isTrue);
    file.writeAsStringSync(jsonEncode({'version': 1, 'successAt': now.add(const Duration(days: 1)).toIso8601String(), 'domains': ['good.example']}));
    expect(feed.readCache(), ['good.example']);
    expect(feed.shouldCheck, isTrue);
    file.writeAsStringSync(jsonEncode({'version': 1, 'successAt': now.toIso8601String(), 'domains': ['good.example\nother.example']}));
    expect(feed.readCache(), isNull);
    file.writeAsStringSync(jsonEncode({'version': 1, 'successAt': now.toIso8601String(), 'domains': ['']}));
    expect(feed.readCache(), isNull);
    expect(feed.shouldCheck, isTrue);
  });
}
