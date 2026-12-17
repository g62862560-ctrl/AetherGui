import 'dart:convert';
import 'dart:io';

import 'psiphon_countries.dart';

/// Expert settings use JSON arrays, not shell splitting: spaces in bridge lines,
/// routing expressions, tokens and paths must reach the core unchanged.
class CoreOptions {
  final List<String> arguments;
  final Map<String, String> environment;
  final int startupSeconds;
  final String psiphonRegion;
  final String masqueSni;
  final bool autoMasqueSni;

  // Working server names shared in the Telegram Aether guide (Iran); users may type others.
  static const masqueSniSuggestions = [
    'chatgpt.com',
    'www.chatgpt.com',
    'chat.openai.com',
    'ws.chatgpt.com',
    'android.chat.openai.com',
    'tcr9i.chat.openai.com',
    'chess.com',
    'cloudflareinsights.com',
    'grok.com',
    'elsevier.com',
    'qaraati.ir',
    'iranva.ir',
    'app.hubspot.com',
    'masterwow.ir',
    'ilovepdf.com',
    'tgju.org',
    'hcaptcha.com',
    'github.com',
    'sciencedirect.com',
    'researchgate.net',
    'hyundai.com',
    'verizon.com',
    'scopus.com',
    'sourceforge.net',
    'speedtest.net',
    'npmjs.com',
    'tandfonline.com',
    'speedtest.org',
    'yahoo.com',
  ];

  // Empty = core automatic; otherwise one or more valid domain names, comma separated.
  static String normalizeMasqueSni(String? names) {
    final list = <String>[];
    for (final raw in (names ?? '').split(RegExp(r'[,،\s;؛]+'))) {
      if (raw.trim().isEmpty) continue;
      final name = raw.trim().toLowerCase().replaceFirst(
        RegExp(r'^https?://'),
        '',
      ).split('/').first.replaceAll(RegExp(r'\.+$'), '');
      final labels = name.split('.');
      final valid =
          name.length <= 253 &&
          labels.length >= 2 &&
          labels.every(
            (l) =>
                l.isNotEmpty &&
                l.length <= 63 &&
                !l.startsWith('-') &&
                !l.endsWith('-') &&
                RegExp(r'^[a-z0-9-]+$').hasMatch(l),
          ) &&
          RegExp(r'[a-z]').hasMatch(labels.last);
      if (!valid) {
        throw FormatException('Invalid MASQUE SNI name: $raw');
      }
      if (!list.contains(name)) list.add(name);
    }
    return list.join(',');
  }

  static String normalizePsiphonRegion(String? region) {
    final code = (region ?? '').trim().toUpperCase();
    if (!psiphonCountries.any((c) => c.code == code)) {
      throw const FormatException(
        'Unknown Psiphon country. Choose Automatic or a listed country.',
      );
    }
    return code;
  }

  bool get hasPsiphonRegionOverride =>
      arguments.any(
        (a) => a == '--psiphon-region' || a.startsWith('--psiphon-region='),
      ) ||
      environment.keys.any((k) => k.toUpperCase() == 'AETHER_PSIPHON_REGION');

  bool get hasMasqueSniOverride =>
      arguments.any(
        (a) => a == '--masque-sni' || a.startsWith('--masque-sni='),
      ) ||
      environment.keys.any((k) => k.toUpperCase() == 'AETHER_MASQUE_SNI');

  const CoreOptions({
    this.arguments = const [],
    this.environment = const {},
    this.startupSeconds = 300,
    this.psiphonRegion = '',
    this.masqueSni = '',
    this.autoMasqueSni = true,
  });

  static const managedFlags = {
    '--bind',
    '--http-proxy',
    '--tor-bind',
    '--tor-http',
    '--psiphon-bind',
    '--psiphon-http',
    '--tor-pt',
    '--tor-pt-dir',
    '--psiphon-bin',
    '--masque',
    '--wg',
    '--wireguard',
    '--warp',
    '--gool',
    '--gool-classic',
    '--wiw',
    '--mim',
    '--masque-in-masque',
    '--protocol',
    '--tor',
    '--tor-only',
    '--tor-reverse',
    '--psiphon',
    '--psiphon-only',
    '--psiphon-reverse',
    '--help',
    'help',
    '--register',
    '--version',
  };
  static const managedEnvironment = {
    'AETHER_SOCKS',
    'AETHER_HTTP_PROXY',
    'AETHER_TOR_BIND',
    'AETHER_TOR_HTTP',
    'AETHER_PSIPHON_BIND',
    'AETHER_PSIPHON_HTTP',
    'AETHER_PROTOCOL',
    'AETHER_TOR',
    'AETHER_PSIPHON',
    'AETHER_TOR_PT',
    'AETHER_TOR_PT_DIR',
    'AETHER_PSIPHON_BIN',
  };

  factory CoreOptions.parse(
    String arguments,
    String environment,
    String timeout, {
    String? psiphonRegion,
    String? masqueSni,
    bool? autoMasqueSni,
  }) {
    final args = jsonDecode(arguments);
    final env = jsonDecode(environment);
    final seconds = int.tryParse(timeout);
    if (args is! List || args.any((v) => v is! String)) {
      throw const FormatException('Arguments must be a JSON array of strings.');
    }
    if (env is! Map ||
        env.entries.any((e) => e.key is! String || e.value is! String)) {
      throw const FormatException(
        'Environment must be a JSON object of string values.',
      );
    }
    if (seconds == null || seconds < 30 || seconds > 3600) {
      throw const FormatException('Startup timeout must be 30–3600 seconds.');
    }
    for (final arg in args.cast<String>()) {
      if (managedFlags.contains(arg.split('=').first) ||
          arg.contains('\u0000')) {
        throw FormatException('App-managed or unsupported argument: $arg');
      }
    }
    for (final entry in env.entries) {
      final key = entry.key as String;
      if ((!key.startsWith('AETHER_') && key != 'RUST_LOG') ||
          managedEnvironment.contains(key) ||
          key.contains('=') ||
          key.contains('\u0000') ||
          (entry.value as String).contains('\u0000')) {
        throw FormatException(
          'App-managed or unsupported environment key: $key',
        );
      }
    }
    return CoreOptions(
      arguments: args.cast<String>(),
      environment: env.cast<String, String>(),
      startupSeconds: seconds,
      psiphonRegion: normalizePsiphonRegion(psiphonRegion),
      masqueSni: normalizeMasqueSni(masqueSni),
      autoMasqueSni: autoMasqueSni ?? true,
    );
  }

  bool get isConfigured =>
      arguments.isNotEmpty ||
      environment.isNotEmpty ||
      psiphonRegion.isNotEmpty ||
      masqueSni.isNotEmpty;
  String get argumentsJson =>
      const JsonEncoder.withIndent('  ').convert(arguments);
  String get environmentJson =>
      const JsonEncoder.withIndent('  ').convert(environment);

  static CoreOptions load(String directory) {
    final file = File('$directory/core-options.json');
    if (!file.existsSync()) return const CoreOptions();
    final data = jsonDecode(file.readAsStringSync()) as Map<String, dynamic>;
    return CoreOptions.parse(
      jsonEncode(data['arguments']),
      jsonEncode(data['environment']),
      '${data['startupSeconds']}',
      psiphonRegion: data['psiphonRegion'] as String?,
      masqueSni: data['masqueSni'] as String?,
      autoMasqueSni: data['autoMasqueSni'] as bool?,
    );
  }

  CoreOptions withPsiphonRegion(String region) => CoreOptions(
    arguments: arguments,
    environment: environment,
    startupSeconds: startupSeconds,
    psiphonRegion: normalizePsiphonRegion(region),
    masqueSni: masqueSni,
    autoMasqueSni: autoMasqueSni,
  );

  CoreOptions withMasqueSni(String sni) => CoreOptions(
    arguments: arguments,
    environment: environment,
    startupSeconds: startupSeconds,
    psiphonRegion: psiphonRegion,
    masqueSni: normalizeMasqueSni(sni),
    autoMasqueSni: autoMasqueSni,
  );

  CoreOptions withAutoMasqueSni(bool auto) => CoreOptions(
    arguments: arguments,
    environment: environment,
    startupSeconds: startupSeconds,
    psiphonRegion: psiphonRegion,
    masqueSni: masqueSni,
    autoMasqueSni: auto,
  );

  // Merge and write without yielding: independent settings owners cannot write
  // stale snapshots over each other's fields.
  static CoreOptions savePsiphonRegion(String directory, String region) {
    final options = load(directory).withPsiphonRegion(region);
    options._writeSync(directory);
    return options;
  }

  static CoreOptions saveMasqueSni(String directory, String sni) {
    final options = load(directory).withMasqueSni(sni);
    options._writeSync(directory);
    return options;
  }

  static CoreOptions saveAutoMasqueSni(String directory, bool auto) {
    final options = load(directory).withAutoMasqueSni(auto);
    options._writeSync(directory);
    return options;
  }

  CoreOptions saveAdvanced(String directory) {
    final saved = load(directory);
    final options = withPsiphonRegion(
      saved.psiphonRegion,
    ).withMasqueSni(saved.masqueSni).withAutoMasqueSni(saved.autoMasqueSni);
    options._writeSync(directory);
    return options;
  }

  void _writeSync(String directory) =>
      File('$directory/core-options.json').writeAsStringSync(
        jsonEncode({
          'arguments': arguments,
          'environment': environment,
          'startupSeconds': startupSeconds,
          'psiphonRegion': psiphonRegion,
          'masqueSni': masqueSni,
          'autoMasqueSni': autoMasqueSni,
        }),
        flush: true,
      );

  Future<void> save(String directory) => File('$directory/core-options.json')
      .writeAsString(
        jsonEncode({
          'arguments': arguments,
          'environment': environment,
          'startupSeconds': startupSeconds,
          'psiphonRegion': normalizePsiphonRegion(psiphonRegion),
          'masqueSni': normalizeMasqueSni(masqueSni),
          'autoMasqueSni': autoMasqueSni,
        }),
      )
      .then((_) {});
}
