import 'dart:convert';
import 'dart:io';

import 'core_options.dart';

const sniFeedUrl =
    'https://raw.githubusercontent.com/g62862560-ctrl/AetherGui/main/sni.txt';
const _maxBytes = 64 * 1024;
const _maxEntries = 500;

List<String> parseSniFeed(String text) {
  if (utf8.encode(text).length > _maxBytes) {
    throw const FormatException('SNI feed too large');
  }
  final domains = <String>{};
  final domain = RegExp(r'^[a-zA-Z0-9.-]+$');
  for (final line in const LineSplitter().convert(text)) {
    if (line.trim().isEmpty) continue;
    final name = line.toLowerCase();
    if (!domain.hasMatch(line) || CoreOptions.normalizeMasqueSni(line) != name) {
      throw const FormatException('Invalid SNI feed entry');
    }
    domains.add(name);
    if (domains.length > _maxEntries) {
      throw const FormatException('Too many SNI feed entries');
    }
  }
  return domains.toList();
}

// A small list published on GitHub and cached here; the SNI names unless another url and parse are given.
class SniFeed {
  SniFeed({
    required this.directory,
    DateTime Function()? now,
    this.url = sniFeedUrl,
    this.cacheName = fileName,
    this.parse = parseSniFeed,
  }) : now = now ?? DateTime.now;

  final String directory;
  final DateTime Function() now;
  final String url, cacheName;
  final List<String> Function(String text) parse;
  static const fileName = 'sni-feed-cache.json';
  File get _file => File('$directory/$cacheName');

  (List<String>, DateTime)? _read() {
    try {
      if (_file.lengthSync() > 2 * _maxBytes) return null;
      final data = jsonDecode(_file.readAsStringSync()) as Map<String, dynamic>;
      if (data['version'] != 1) return null;
      final domains = (data['domains'] as List).cast<String>();
      if (domains.any((name) => name.trim().isEmpty || name.contains('\n') || name.contains('\r'))) {
        return null;
      }
      final parsed = parse(domains.join('\n'));
      return (parsed, DateTime.parse(data['successAt'] as String));
    } catch (_) {
      return null;
    }
  }

  List<String>? readCache() => _read()?.$1;

  static const interval = Duration(hours: 6);

  Duration get nextCheck {
    final cache = _read();
    if (cache == null) return Duration.zero;
    final age = now().difference(cache.$2);
    return age.isNegative || age >= interval ? Duration.zero : interval - age;
  }

  bool get shouldCheck => nextCheck == Duration.zero;

  Future<List<String>?> refresh({int? proxyPort}) async {
    final http = HttpClient();
    if (proxyPort != null) http.findProxy = (_) => 'PROXY 127.0.0.1:$proxyPort';
    Future<List<String>> download() async {
      final request = await http.getUrl(Uri.parse(url));
      request.followRedirects = false;
      final response = await request.close();
      if (response.statusCode != HttpStatus.ok) {
        throw const HttpException('Bad SNI feed response');
      }
      final bytes = <int>[];
      await for (final part in response) {
        if (bytes.length + part.length > _maxBytes) {
          throw const FormatException('SNI feed too large');
        }
        bytes.addAll(part);
      }
      return parse(utf8.decode(bytes));
    }

    try {
      final domains = await download().timeout(const Duration(seconds: 15));
      final temp = File('${_file.path}.tmp');
      await temp.writeAsString(
        jsonEncode({'version': 1, 'successAt': now().toUtc().toIso8601String(), 'domains': domains}),
        flush: true,
      );
      await temp.rename(_file.path);
      return domains;
    } catch (_) {
      return null;
    } finally {
      http.close(force: true);
    }
  }
}
