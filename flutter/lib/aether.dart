import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:flutter/services.dart';

import 'connection.dart';
import 'core_options.dart';
import 'exit_info.dart';

class Preset {
  final String name, args, httpFlag;
  final int startupSecs;
  final bool autoByDefault;
  const Preset(
    this.name,
    this.args, [
    this.startupSecs = Aether.fastSecs,
    this.httpFlag = '--http-proxy',
    this.autoByDefault = false,
  ]);

  bool get manualOnly => startupSecs > Aether.fastSecs && !autoByDefault;
  String get label => manualOnly ? '$name (manual)' : name;
}

// Milestones within one attempt, not a time estimate. Some routes skip stages.
enum StartupStage {
  preparing('Preparing local ports'),
  starting('Starting core'),
  searching('Opening tunnel'),
  gateway('Gateway found, opening tunnel'),
  tunnel('Tunnel ready, waiting for proxy'),
  proxy('Local proxy ready'),
  vpn('Starting Android VPN'),
  internet('Testing internet access'),
  confirming('Confirming Android VPN');

  const StartupStage(this.label);
  final String label;
}

typedef Log = void Function(String);
typedef ExitSink = void Function(ExitInfo exit);

// How one protocol has done on this device: connects that worked, tries that failed, speed and recency.
class ProtocolStat {
  ProtocolStat({
    this.ok = 0,
    this.fail = 0,
    this.totalMs = 0,
    this.lastOk = 0,
    this.consecutiveFailures = 0,
    this.lastFailure = 0,
  });
  int ok, fail, totalMs, lastOk;
  int consecutiveFailures,
      lastFailure; // timestamps are epoch seconds, 0 = never

  Duration cooldown({DateTime? now}) {
    if (consecutiveFailures == 0 || lastFailure == 0) return Duration.zero;
    final exponent = (consecutiveFailures - 1).clamp(0, 5);
    final seconds = 5 * (1 << exponent); // 5s, 10s ... capped at 160s.
    final elapsed =
        (now ?? DateTime.now()).millisecondsSinceEpoch ~/ 1000 - lastFailure;
    return Duration(seconds: (seconds - elapsed).clamp(0, seconds));
  }

  void recordOk(int ms, {DateTime? now}) {
    _previousOk = lastOk;
    _previousFailures = consecutiveFailures;
    ok++;
    totalMs += ms;
    lastOk = (now ?? DateTime.now()).millisecondsSinceEpoch ~/ 1000;
    consecutiveFailures = 0;
    lastFailure = 0;
  }

  void recordFail({DateTime? now}) {
    fail++;
    consecutiveFailures++;
    lastFailure = (now ?? DateTime.now()).millisecondsSinceEpoch ~/ 1000;
  }

  // The success just recorded carried no internet: count that same try as a failure.
  void turnOkIntoFail(int ms, {DateTime? now}) {
    ok--;
    totalMs -= ms;
    lastOk = _previousOk;
    consecutiveFailures = _previousFailures;
    recordFail(now: now);
  }

  int _previousOk = 0, _previousFailures = 0;

  int get tries => ok + fail;
  int get avgMs => ok == 0 ? 0 : totalMs ~/ ok;

  // 'good' works for you, 'bad' mostly fails, 'maybe' too few tries, 'new' never tried.
  String get verdict {
    if (tries == 0) return 'new';
    if (ok == 0 && fail >= 2) return 'bad';
    if (tries < 3) return 'maybe';
    return ok / tries >= 0.6 ? 'good' : 'bad';
  }
}

class Cancelled implements Exception {}

// Stand-in for CancellationToken: delays wake up early and throw once cancelled.
class Cancel {
  final _done = Completer<void>();
  Cancel([Cancel? parent]) {
    parent?._done.future.then((_) => cancel());
  }
  bool get isCancelled => _done.isCompleted;
  void cancel() => isCancelled ? null : _done.complete();
  void check() => isCancelled ? throw Cancelled() : null;
  Future<void> delay(int ms) async {
    await Future.any([
      Future.delayed(Duration(milliseconds: ms)),
      _done.future,
    ]);
    check();
  }
}

// aether, running as a child process of the app (Android kills it together with the app).
class AetherProcess {
  final Process p;
  final File? pidFile;
  bool exited = false;
  Future<int>? _exit;
  AetherProcess(this.p, [this.pidFile]) {
    _exit = p.exitCode;
    _exit!.then((_) {
      exited = true;
      _deleteOwnedPidFile();
    });
  }

  void _deleteOwnedPidFile() {
    final file = pidFile;
    if (file == null) return;
    try {
      if (file.existsSync() && file.readAsStringSync().trim() == '${p.pid}') {
        file.deleteSync();
      }
    } catch (_) {}
  }

  Future<void> stop({Duration timeout = const Duration(seconds: 2)}) async {
    if (exited) return;
    p.stdin.close();
    p.kill(ProcessSignal.sigterm);
    try {
      await _exit!.timeout(timeout);
    } on TimeoutException {
      p.kill(ProcessSignal.sigkill);
      // Do not allow a replacement core when exit is unconfirmed: protocol
      // helpers (notably Psiphon's datastore) must have a single owner.
      await _exit!.timeout(timeout);
    }
  }
}

// Everything about the aether binary itself: where it lives, starting it, and testing its tunnel.
class Aether {
  static const defaultTestUrl = 'http://www.gstatic.com/generate_204';
  // Offered in Settings; the user may also type any http(s) URL.
  static const healthCheckFallbackUrls = [
    'https://www.google.com/generate_204',
    'http://www.msftconnecttest.com/connecttest.txt',
  ];
  static const testUrlSuggestions = [
    defaultTestUrl,
    'http://cp.cloudflare.com/generate_204',
    'https://www.google.com/generate_204',
    'https://www.cloudflare.com/cdn-cgi/trace',
    'http://www.msftconnecttest.com/connecttest.txt',
  ];
  static var testUrl = defaultTestUrl;

  static Iterable<String> healthCheckUrls(String selected) sync* {
    final seen = <String>{};
    for (final url in [selected.trim(), ...healthCheckFallbackUrls]) {
      if (seen.add(Uri.parse(url).host.toLowerCase())) yield url;
    }
  }

  static const defaultRealDelayTest = false;

  // Missing or malformed settings keep the safe default; only an explicit 1 enables the test.
  static bool parseRealDelayTest(String settings) {
    final value = RegExp(
      r'^RealDelayTest=([01])$',
      multiLine: true,
    ).firstMatch(settings)?.group(1);
    return value == null ? defaultRealDelayTest : value == '1';
  }

  // Why a typed delay-test URL can't be used, or null if it can.
  static String? testUrlError(String text) {
    final u = Uri.tryParse(text.trim());
    return u != null &&
            (u.scheme == 'http' || u.scheme == 'https') &&
            u.host.isNotEmpty
        ? null
        : 'Enter a full http:// or https:// URL';
  }

  // Ping color thresholds: below good is green, below slow is amber, else red.
  static const goodPingMs = 300, slowPingMs = 800;
  static const connectTimeoutMs =
      10000; // after the proxy is up, the internet test must pass within this
  static const defaultHttpPort = 1819, defaultSocksPort = 1818;
  static var httpPort =
      defaultHttpPort; // HTTP proxy: point Wi-Fi proxy / apps here
  static var socksPort =
      defaultSocksPort; // SOCKS5, free for apps that support it
  static const _internalPort =
      1822; // forward modes' WARP listener, see launchArguments

  // Why a typed port can't be used, or null if it can.
  static String? portError(String text, int other) {
    final p = int.tryParse(text);
    if (p == null || p < 1024 || p > 65535) return '1024 to 65535';
    if (p == other || p == _internalPort) return 'Port $p is already used';
    return null;
  }

  static const _warp = '--turbo -4 --quick-reconnect';
  // One limit for every try. A saved 60s (the old default) moves to it once; a 60 typed later stays.
  static const defaultTrySecs = 30;
  static int migrateTrySecs(int saved, bool migrated) =>
      saved == 60 && !migrated ? defaultTrySecs : saved;
  static const fastSecs =
      30; // default Auto attempt budget; slow Psiphon routes can also be included

  // The protocol menu aether itself offers. Tor/Psiphon bootstrap slowly (tor tries 75s plainly, then bridges;
  // psiphon waits up to 180s), so they get longer startup budgets. Four Psiphon routes are in Auto by request.
  // The "alone" modes don't serve --http-proxy, so they expose their own HTTP proxy flag on the same port.
  static const presets = <Preset>[
    Preset('MASQUE', '--masque $_warp'),
    Preset('WireGuard', '--wg $_warp'),
    // v2.3 renamed the classic carrier; preserve saved protocol semantics.
    Preset('WARP-in-WARP (gool)', '--gool-classic $_warp'),
    Preset('MASQUE-in-MASQUE', '--mim $_warp'),
    Preset('Tor alone', '--tor-only', 300, '--tor-http'),
    Preset(
      'Tor + WARP',
      '--tor-reverse $_warp',
      300,
    ), // warp reached via tor, exit via warp
    Preset('Psiphon alone', '--psiphon-only', 240, '--psiphon-http'),
    Preset(
      'Psiphon + WARP',
      '--psiphon-reverse $_warp',
      240,
    ), // warp reached via psiphon, exit via warp
    // Append to preserve existing saved preset indexes.
    Preset('MASQUE HTTP/2', '--masque --h2 $_warp'),
    Preset('MASQUE HTTP/2 + fragmentation', '--masque --h2 --fragment $_warp'),
    Preset('MASQUE-in-MASQUE HTTP/2', '--mim --h2 $_warp'),
    Preset('MASQUE → Tor', '--masque --tor $_warp', 300, '--tor-http'),
    Preset(
      'MASQUE HTTP/2 → Tor',
      '--masque --h2 --tor $_warp',
      300,
      '--tor-http',
    ),
    Preset('WireGuard → Tor', '--wg --tor $_warp', 300, '--tor-http'),
    Preset(
      'WARP-in-WARP → Tor',
      '--gool-classic --tor $_warp',
      300,
      '--tor-http',
    ),
    Preset('MASQUE-in-MASQUE → Tor', '--mim --tor $_warp', 300, '--tor-http'),
    Preset(
      'MASQUE → Psiphon',
      '--masque --psiphon $_warp',
      240,
      '--psiphon-http',
    ),
    Preset(
      'MASQUE HTTP/2 → Psiphon',
      '--masque --h2 --psiphon $_warp',
      240,
      '--psiphon-http',
      true,
    ),
    Preset(
      'WireGuard → Psiphon',
      '--wg --psiphon $_warp',
      240,
      '--psiphon-http',
      true,
    ),
    Preset(
      'WARP-in-WARP → Psiphon',
      '--gool-classic --psiphon $_warp',
      240,
      '--psiphon-http',
      true,
    ),
    Preset(
      'MASQUE-in-MASQUE → Psiphon',
      '--mim --psiphon $_warp',
      240,
      '--psiphon-http',
      true,
    ),
    Preset('WireGuard-in-MASQUE (gool)', '--gool $_warp'),
    Preset('WireGuard-in-MASQUE HTTP/2', '--gool --h2 $_warp'),
  ];

  static final menuPresetIndexes = [
    ...(() {
      final auto = [
        for (final (i, p) in presets.indexed)
          if (!p.manualOnly) i,
      ];
      auto.sort(
        (a, b) => _preferredPriority(
          presets[a].name,
        ).compareTo(_preferredPriority(presets[b].name)),
      );
      final manual = [
        for (final (i, p) in presets.indexed)
          if (p.manualOnly) i,
      ];
      return [...auto, ...manual];
    })(),
  ];

  static int nextPresetIndex(int current) {
    final position = menuPresetIndexes.indexOf(current);
    return menuPresetIndexes[(position + 1) % menuPresetIndexes.length];
  }

  static late String
  exe; // libaether.so in nativeLibraryDir, packed by fetch_aether.sh
  static late String
  lyrebird; // tor bridge transport (obfs4, webtunnel), packed beside it as liblyrebird.so
  static late String
  psiphon; // psiphon-tunnel-core, packed beside it as libpsiphon.so
  static late String
  dir; // app files dir: aether's working dir, holds its identity .toml files

  static const _ch = MethodChannel('aether');
  static FutureOr<void> Function()? _onVpnRevoked;
  static FutureOr<void> Function(NativeVpnState)? _onVpnState;
  static void Function()? _onNetworkChanged;
  static void Function()? _onLaunchAction;

  static void setVpnHandlers({
    FutureOr<void> Function()? onRevoked,
    FutureOr<void> Function(NativeVpnState)? onState,
    void Function()? onNetworkChanged,
    void Function()? onLaunchAction,
  }) {
    _onLaunchAction = onLaunchAction;
    _onVpnRevoked = onRevoked;
    _onVpnState = onState;
    _onNetworkChanged = onNetworkChanged;
    _ch.setMethodCallHandler((call) async {
      if (call.method == 'vpnRevoked') {
        await _onVpnRevoked?.call();
      } else if (call.method == 'vpnState') {
        final state = NativeVpnState.from(call.arguments);
        if (state != null) await _onVpnState?.call(state);
      } else if (call.method == 'networkChanged') {
        _onNetworkChanged?.call();
      } else if (call.method == 'launchAction') {
        _onLaunchAction?.call();
      }
    });
  }

  static void setVpnRevokedHandler(FutureOr<void> Function()? handler) =>
      setVpnHandlers(onRevoked: handler);

  static Future<void> init() async {
    final dirs = await _ch.invokeListMethod<String>('dirs');
    exe = '${dirs![0]}/libaether.so';
    lyrebird = '${dirs[0]}/liblyrebird.so';
    psiphon = '${dirs[0]}/libpsiphon.so';
    dir = dirs[1];
  }

  // Full-device VPN (tun2socks onto the SOCKS port). Native returns true only
  // after the service owns a TUN and tun2socks has started, never on dispatch alone.
  // Split tunneling: with include, only [apps] use the VPN; otherwise [apps] bypass it.
  static Future<bool> vpnStart({
    List<String> apps = const [],
    bool include = false,
  }) async {
    try {
      return await _ch
              .invokeMethod<bool>('vpnStart', {
                'port': socksPort,
                'apps': apps,
                'include': include,
              })
              .timeout(const Duration(seconds: 15)) ??
          false;
    } catch (_) {
      return false;
    }
  }

  // Completes only after native tun2socks has stopped and the TUN is closed.
  static Future<bool> vpnStop() async {
    try {
      return await _ch
              .invokeMethod<bool>('vpnStop')
              .timeout(const Duration(seconds: 10)) ??
          false;
    } catch (_) {
      return false;
    }
  }

  // Closes the TUN but leaves the core running; the native state reports reason "paused".
  static Future<bool> vpnPause() async {
    try {
      return await _ch
              .invokeMethod<bool>('vpnPause')
              .timeout(const Duration(seconds: 10)) ??
          false;
    } catch (_) {
      return false;
    }
  }

  // hev counters since the TUN came up: (received bytes, sent bytes), null without an owned TUN.
  static Future<(int, int)?> vpnTraffic() async {
    try {
      final s = await _ch.invokeListMethod<int>('vpnStats');
      return s == null || s.length < 4 ? null : (s[3], s[1]);
    } catch (_) {
      return null;
    }
  }

  // The phone's own Wi-Fi or mobile network (the app is outside its VPN). True when unknown.
  static Future<bool> networkAvailable() async {
    try {
      return await _ch.invokeMethod<bool>('networkAvailable') ?? true;
    } catch (_) {
      return true;
    }
  }

  // Which mobile operator or Wi-Fi network the phone is on; empty when unknown.
  static Future<String> networkId() async {
    try {
      return await _ch.invokeMethod<String>('networkId') ?? '';
    } catch (_) {
      return '';
    }
  }

  // Launchable apps as (package, label), sorted by label.
  static Future<List<(String, String)>> installedApps() async {
    final apps = await _ch.invokeListMethod<List<Object?>>('installedApps');
    return [for (final a in apps ?? const []) (a[0] as String, a[1] as String)];
  }

  // 'connect', 'disconnect' or 'toggle' from the Quick Settings tile, a shortcut or the widget.
  static Future<String?> takeLaunchAction() async {
    try {
      return await _ch.invokeMethod<String>('takeLaunchAction');
    } catch (_) {
      return null;
    }
  }

  // What the core saved for one network (gateways that answered there) and the Tor/Psiphon caches.
  // Identity files (*.toml without -lastconn) hold private keys and are never touched here.
  static bool isCacheEntry(String name) =>
      name.endsWith('-lastconn.toml') ||
      name.endsWith('-tor') ||
      name.endsWith('-psiphon') ||
      RegExp(r'^psiphon-\d+$').hasMatch(name);

  // WARP identities: *.toml that are not the lastconn cache.
  static bool isIdentityFile(String name) =>
      name.endsWith('.toml') && !name.endsWith('-lastconn.toml');

  static int deleteEntries(bool Function(String name) match) {
    var n = 0;
    for (final e in Directory(dir).listSync(followLinks: false)) {
      if (!match(e.path.split('/').last)) continue;
      try {
        e.deleteSync(recursive: true);
        n++;
      } catch (_) {}
    }
    return n;
  }

  // Proxy mode: the same service without a tun, only so Android keeps the app alive in the background.
  static Future<bool> keepAlive() async =>
      await _ch.invokeMethod<bool>('keepAlive') ?? false;

  static const guiRepo = 'g62862560-ctrl/AetherGui';
  static Future<String?> appVersion() => _ch.invokeMethod<String>('appVersion');
  static Future<void> openUrl(String url) => _ch.invokeMethod('openUrl', url);
  static Future<bool> vpnActive() async {
    try {
      return await _ch.invokeMethod<bool>('vpnActive') ?? false;
    } catch (_) {
      return false;
    }
  }

  static Future<void> vpnSettings() => _ch.invokeMethod('vpnSettings');
  // [manufacturer, brand, sdk int, release] of this phone.
  static Future<List<String>> deviceInfo() async =>
      await _ch.invokeListMethod<String>('deviceInfo') ?? const [];
  static Future<bool> batteryIgnored() async {
    try {
      return await _ch.invokeMethod<bool>('batteryIgnored') ?? false;
    } catch (_) {
      return false;
    }
  }

  // kind: battery | saver | app | oem. False = this phone has no such screen.
  static Future<bool> openSetting(String kind) async {
    try {
      return await _ch.invokeMethod<bool>('openSetting', kind) ?? false;
    } catch (_) {
      return false;
    }
  }

  // "v1.2.0" or "1.2.0+3" -> [1, 2, 0]; null if it is not a version.
  // Psiphon routes stay first; MASQUE over HTTP/2 with Psiphon leads the default Auto order.
  // The default Auto order, chosen by the user. Only the first _pinnedPresets (the Psiphon routes) stay
  // on top after tries; the rest move by their stats.
  static const _preferredAutoPresets = [
    'MASQUE HTTP/2 → Psiphon',
    'MASQUE-in-MASQUE → Psiphon',
    'WireGuard → Psiphon',
    'WARP-in-WARP → Psiphon',
    'WireGuard-in-MASQUE (gool)',
    'WireGuard',
    'MASQUE HTTP/2',
    'MASQUE HTTP/2 + fragmentation',
    'MASQUE-in-MASQUE HTTP/2',
    'WireGuard-in-MASQUE HTTP/2',
    'MASQUE',
    'MASQUE-in-MASQUE',
    'WARP-in-WARP (gool)',
  ];

  static const _pinnedPresets = 4;

  static int _preferredPriority(String name) {
    final i = _preferredAutoPresets.indexOf(name);
    return i < 0 ? _preferredAutoPresets.length : i;
  }

  static int _speedKey(Map<int, int> connectMs, int i) =>
      switch (connectMs[i]) {
        null => fastSecs * 1000,
        < 0 => 1 << 31,
        final ms => ms,
      };

  // Start with the two enabled MASQUE → Psiphon routes, keeping the rest of the saved order. Otherwise the preferred
  // Psiphon routes come first, then from past connects (preset index -> ms to connect, negative = failures in a row):
  // fastest first, then never tried (WireGuard first), then failed; other ties shuffled (List.sort is not
  // stable, so ties use the shuffle position).
  static List<Preset> autoOrder(Map<int, int> connectMs, [List<int>? saved]) {
    if (saved != null && saved.isNotEmpty) {
      final order = [for (final i in saved) presets[i]];
      return [
        for (final name in _preferredAutoPresets.take(2))
          ...order.where((p) => p.name == name),
        ...order.where((p) => _preferredPriority(p.name) >= 2),
      ];
    }
    int key(int i) => _speedKey(connectMs, i);
    final shuffled = [
      for (final (i, p) in presets.indexed)
        if (!p.manualOnly) i,
    ]..shuffle();
    final rank = {for (final (pos, i) in shuffled.indexed) i: pos};
    shuffled.sort((a, b) {
      final aPreferred = _preferredPriority(presets[a].name);
      final bPreferred = _preferredPriority(presets[b].name);
      if (aPreferred != bPreferred) return aPreferred.compareTo(bPreferred);
      final c = key(a).compareTo(key(b));
      if (c != 0) return c;
      final aDefault =
          presets[a].name == 'WireGuard' && !connectMs.containsKey(a);
      final bDefault =
          presets[b].name == 'WireGuard' && !connectMs.containsKey(b);
      if (aDefault != bDefault) return aDefault ? -1 : 1;
      return rank[a]!.compareTo(rank[b]!);
    });
    return [for (final i in shuffled) presets[i]];
  }

  // After a connect attempt only the tested preset moves: before the first one that was slower (to the end if it failed).
  // Everything else keeps its place, so the user's own moves survive.
  static List<int> rerank(
    List<int> order,
    Map<int, int> connectMs,
    int tested,
  ) {
    if (!order.contains(tested)) return order;
    final rest = [
      for (final i in order)
        if (i != tested) i,
    ];
    final key = _speedKey(connectMs, tested);
    final at = rest.indexWhere((i) => _speedKey(connectMs, i) > key);
    return rest..insert(at < 0 ? rest.length : at, tested);
  }

  // Saved as "3,0,8"; unknown, malformed and repeated indexes are dropped.
  static List<int> parseOrder(String? s) => [
    ...{
      for (final i in (s ?? '').split(',').map(int.tryParse))
        if (i != null && i >= 0 && i < presets.length) i,
    },
  ];

  // The value to store after a try: the time of a success, or minus the number of failures in a row.
  static int nextConnectMs(int previous, int ms) =>
      ms >= 0 ? ms : min(previous, 0) - 1;

  // One failure can be chance, so the remembered gateways get a second try before a full scan.
  static bool needsFreshScan(int connectMs) => connectMs <= -2;

  // Saved as "0:4200,8:-1"; unknown or malformed entries are dropped.
  static Map<int, int> parseConnectMs(String? s) => {
    for (final m in RegExp(r'(\d+):(-?\d+)').allMatches(s ?? ''))
      if (int.parse(m.group(1)!) < presets.length)
        int.parse(m.group(1)!): int.parse(m.group(2)!),
  };

  static String formatConnectMs(Map<int, int> connectMs) =>
      connectMs.entries.map((e) => '${e.key}:${e.value}').join(',');

  // Saved as "0:5:2:21000:1762850000;..." = preset:ok:fail:totalOkMs:lastOkEpochSeconds.
  static Map<int, ProtocolStat> parseStats(String? s) => {
    for (final m in RegExp(
      r'(\d+):(\d+):(\d+):(\d+):(\d+)(?::(\d+):(\d+))?',
    ).allMatches(s ?? ''))
      if (int.parse(m.group(1)!) < presets.length)
        int.parse(m.group(1)!): ProtocolStat(
          ok: int.parse(m.group(2)!),
          fail: int.parse(m.group(3)!),
          totalMs: int.parse(m.group(4)!),
          lastOk: int.parse(m.group(5)!),
          consecutiveFailures: int.parse(m.group(6) ?? '0'),
          lastFailure: int.parse(m.group(7) ?? '0'),
        ),
  };

  // Successful and recently proven routes first; cooling-down failures last.
  // Bayesian smoothing avoids one lucky attempt outranking established routes.
  static List<int> sortByStats(
    List<int> order,
    Map<int, ProtocolStat> stats, {
    DateTime? now,
  }) {
    final clock = now ?? DateTime.now();
    final nowSeconds = clock.millisecondsSinceEpoch ~/ 1000;
    final pos = {for (final (n, i) in order.indexed) i: n};
    double score(int i) {
      final s = stats[i];
      if (s == null || s.tries == 0) return 0.5;
      final success = (s.ok + 1) / (s.tries + 2);
      final recency = s.lastOk == 0
          ? 0.0
          : 1 / (1 + ((nowSeconds - s.lastOk).clamp(0, 1 << 30) / 86400));
      final speed = s.avgMs == 0 ? 0.0 : 1 / (1 + s.avgMs / 3000);
      return success * 0.65 + recency * 0.25 + speed * 0.10;
    }

    return [...order]..sort((a, b) {
      final aCooling =
          (stats[a]?.cooldown(now: clock) ?? Duration.zero) > Duration.zero;
      final bCooling =
          (stats[b]?.cooldown(now: clock) ?? Duration.zero) > Duration.zero;
      if (aCooling != bCooling) return aCooling ? 1 : -1;
      // Psiphon-first Auto routes lead unless cooling down.
      final aPri = _preferredPriority(presets[a].name);
      final bPri = _preferredPriority(presets[b].name);
      final aPref = aPri < _pinnedPresets;
      final bPref = bPri < _pinnedPresets;
      if (aPref != bPref) return aPref ? -1 : 1;
      if (aPref && aPri != bPri) return aPri.compareTo(bPri);
      final byScore = score(b).compareTo(score(a));
      return byScore != 0 ? byScore : pos[a]!.compareTo(pos[b]!);
    });
  }

  static String formatStats(Map<int, ProtocolStat> stats) => stats.entries
      .map(
        (e) =>
            '${e.key}:${e.value.ok}:${e.value.fail}:${e.value.totalMs}:'
            '${e.value.lastOk}:${e.value.consecutiveFailures}:${e.value.lastFailure}',
      )
      .join(';');

  static List<int>? parseVersion(String? s) {
    final m = RegExp(r'(\d+)\.(\d+)(?:\.(\d+))?').firstMatch(s ?? '');
    return m == null
        ? null
        : [for (var g = 1; g <= 3; g++) int.parse(m.group(g) ?? '0')];
  }

  static bool isNewer(List<int> a, List<int> b) {
    for (var i = 0; i < 3; i++) {
      if (a[i] != b[i]) return a[i] > b[i];
    }
    return false;
  }

  // The latest GitHub release as (tag, page), or null when none is published yet (404).
  // The core is packed in the APK, so on Android a new core arrives with a new app release.
  static var latestGuiRelease = _latestGuiRelease; // replaced in tests
  static Future<(String, String)?> _latestGuiRelease({int? proxyPort}) async {
    final http = HttpClient()..connectionTimeout = const Duration(seconds: 15);
    if (proxyPort != null) {
      http.findProxy = (_) => 'PROXY 127.0.0.1:$proxyPort';
    }
    try {
      final req = await http.getUrl(
        Uri.parse('https://api.github.com/repos/$guiRepo/releases/latest'),
      );
      req.headers.set('User-Agent', 'AetherGui');
      final res = await req.close().timeout(const Duration(seconds: 15));
      final body = await res.transform(utf8.decoder).join();
      if (res.statusCode == 404) return null;
      if (res.statusCode != 200)
        throw HttpException('GitHub answered ${res.statusCode}');
      final json = jsonDecode(body) as Map<String, dynamic>;
      return (json['tag_name'] as String, json['html_url'] as String);
    } finally {
      http.close();
    }
  }

  static final _ansi = RegExp(r'\x1B\[[0-9;]*[A-Za-z]');
  static final _errorLine = RegExp(
    r'^Error:\s*(.+)$|\bERROR\b[:\s]+(.+)$|(\bpanicked at\b.*)$',
  );
  static final _wrapped = RegExp(r'^Other\("(.*)"\)$');

  // The message of a core output line that reports an error, or null for any other line.
  static int? torBootstrapProgress(String line) {
    final match = RegExp(
      r'\b(?:Bootstrapped\s+|tor\s+reaching\s+the\s+network:\s*)(\d{1,3})%',
      caseSensitive: false,
    ).firstMatch(line);
    final percent = int.tryParse(match?.group(1) ?? '');
    return percent != null && percent <= 100 ? percent : null;
  }

  static String? coreError(String line) {
    final m = _errorLine.firstMatch(line.replaceAll(_ansi, '').trim());
    if (m == null) return null;
    final text = (m.group(1) ?? m.group(2) ?? m.group(3))!.trim();
    final inner = _wrapped.firstMatch(text)?.group(1);
    return inner?.replaceAll(r'\"', '"') ?? text;
  }

  // The port named by a core error about an occupied local listener, or null for any other error.
  static int? busyPort(String error) {
    if (!error.contains('Address already in use')) return null;
    return int.tryParse(
      RegExp(r'127\.0\.0\.1:(\d+)').firstMatch(error)?.group(1) ?? '',
    );
  }

  // The foreground service keeps the app process alive after its screen is destroyed, but dispose() may not run,
  // so the previous core lives on holding the ports ("port in use" with no other app involved). True if one was killed.
  // shortcut: kills only aether itself, not the tor/psiphon helpers it spawned; they exit when their parent link closes.
  static bool killStale() {
    final pidFile = File('$dir/core.pid');
    try {
      final pid = int.parse(pidFile.readAsStringSync().trim());
      // The pid may have been reused by another process since: only kill what really is our core.
      if (!File(
        '/proc/$pid/cmdline',
      ).readAsStringSync().contains('libaether')) {
        pidFile.deleteSync();
        return false;
      }
      final killed = Process.killPid(pid, ProcessSignal.sigkill);
      if (pidFile.existsSync()) pidFile.deleteSync();
      return killed;
    } catch (_) {
      try {
        if (pidFile.existsSync()) pidFile.deleteSync();
      } catch (_) {}
      return false;
    }
  }

  // True for a bundled Psiphon/Tor-transport process, from its raw /proc/<pid>/cmdline (NUL-separated argv).
  static bool isHelperCmdline(String cmdline) {
    final argv0 = cmdline.split('\x00').first;
    return argv0 == psiphon || argv0 == lyrebird;
  }

  // aether's Psiphon/lyrebird children outlive a core that crashed or was SIGKILLed. A leftover Psiphon keeps its
  // single-owner datastore, so the next Psiphon route fails until the app process dies. Call only while no core
  // of ours runs. SIGTERM, wait, then SIGKILL. Returns how many helpers were found.
  static Future<int> stopHelpers({
    Duration timeout = const Duration(seconds: 2),
  }) async {
    final pids = <int>[];
    try {
      for (final e in Directory('/proc').listSync(followLinks: false)) {
        final pid = int.tryParse(e.path.split('/').last);
        if (pid == null) continue;
        try {
          if (isHelperCmdline(File('/proc/$pid/cmdline').readAsStringSync())) {
            pids.add(pid);
          }
        } catch (_) {} // exited meanwhile, or not ours
      }
    } catch (_) {
      return 0;
    }
    bool alive(int pid) => Directory('/proc/$pid').existsSync();
    for (final pid in pids) {
      Process.killPid(pid, ProcessSignal.sigterm);
    }
    final sw = Stopwatch()..start();
    while (pids.any(alive) && sw.elapsed < timeout) {
      await Future<void>.delayed(const Duration(milliseconds: 100));
    }
    for (final pid in pids.where(alive)) {
      Process.killPid(pid, ProcessSignal.sigkill);
    }
    return pids.length;
  }

  static Future<bool> portFree(int port) async {
    try {
      await (await ServerSocket.bind('127.0.0.1', port)).close();
      return true;
    } catch (_) {
      return false;
    }
  }

  // The nearest usable port above an occupied one, or null if none of the next 100 is free.
  static Future<int?> freePort(int busy, int other) async {
    for (var p = busy + 1; p <= busy + 100; p++) {
      if (portError('$p', other) == null && await portFree(p)) return p;
    }
    return null;
  }

  static bool presetUsesMasque(Preset p) => p.args
      .split(' ')
      .any(
        (a) => const [
          '--masque',
          '--mim',
          '--masque-in-masque',
          '--gool',
        ].contains(a),
      );

  static const resumeSeconds = defaultTrySecs;

  static Preset? resumePreset(
    String? name,
    String sni,
    Iterable<Preset> enabled,
    CoreOptions options,
    List<String>? suggestions,
  ) {
    final p = enabled.where((p) => p.name == name).firstOrNull;
    if (p == null) return null;
    if (!presetUsesMasque(p) ||
        options.hasMasqueSniOverride ||
        !options.autoMasqueSni) {
      return sni.isEmpty ? p : null;
    }
    final personal = CoreOptions.normalizeMasqueSni(options.masqueSni);
    final published = suggestions ?? CoreOptions.masqueSniSuggestions;
    if (sni.isEmpty) return personal.isEmpty && published.isEmpty ? p : null;
    return personal.split(',').contains(sni) || published.contains(sni)
        ? p
        : null;
  }

  // Psiphon exits open more sites than WARP alone, so a saved route without Psiphon must not keep Auto from
  // trying the two leading Psiphon routes again.
  static List<Preset> psiphonFirst(Preset saved, Iterable<Preset> enabled) => [
    if (!saved.args
        .split(' ')
        .any((a) => a == '--psiphon' || a == '--psiphon-only'))
      for (final name in _preferredAutoPresets.take(2))
        ...enabled.where((p) => p.name == name),
  ];

  static int autoSniSeconds(int seconds) => min(seconds, defaultTrySecs);

  // Bound proxy/VPN startup and the internet probe, not the connected session.
  static Future<(bool, int?)> autoSniStartup(
    Cancel attempt,
    Duration limit,
    Future<(bool, int?)> Function(Cancel) start,
  ) async {
    attempt.check();
    final startup = Cancel(attempt);
    try {
      final result = await Future.any<(bool, int?)>([
        start(startup),
        attempt._done.future.then((_) => throw Cancelled()),
      ]).timeout(limit, onTimeout: () => (false, null));
      attempt.check();
      return result;
    } finally {
      startup.cancel();
    }
  }

  static List<String?> sniAttempts(
    Preset p,
    CoreOptions options, [
    String? lastGood,
    Set<String>? tried,
    List<String>? suggestions,
    bool auto = true,
  ]) {
    if (!options.autoMasqueSni ||
        options.hasMasqueSniOverride ||
        !presetUsesMasque(p)) {
      return [null];
    }
    if (auto) {
      // Names that connected on this network lead; the rest of the personal and published names are shuffled.
      final names = <String>{
        ...CoreOptions.normalizeMasqueSni(options.masqueSni).split(','),
        ...suggestions ?? CoreOptions.masqueSniSuggestions,
      }.where((n) => n.isNotEmpty).toList()..shuffle();
      if (names.isEmpty) return [null];
      final pool = <String>{
        ...CoreOptions.normalizeMasqueSni(
          lastGood,
        ).split(',').where(names.contains),
        ...names,
      };
      final ordered = pool
          .where((n) => tried?.contains(n) != true)
          .take(10)
          .toList();
      if (ordered.length < 10 && tried != null && tried.isNotEmpty) {
        ordered.addAll(pool.where(tried.contains).take(10 - ordered.length));
        tried.clear();
      }
      // One comma-separated list per core scan. Rotate the lead even for short feeds.
      final offset = ordered.length > 5 ? 5 : 1;
      final second = ordered.skip(offset).followedBy(ordered.take(offset));
      return [ordered.take(5).join(','), second.take(5).join(',')];
    }
    var names = sniCandidates(
      lastGood: lastGood,
      configured: options.masqueSni,
      exclude: tried ?? const [],
      suggestions: suggestions,
    );
    if (names.isEmpty && tried != null && tried.isNotEmpty) {
      tried.clear();
      names = sniCandidates(
        lastGood: lastGood,
        configured: options.masqueSni,
        suggestions: suggestions,
      );
    }
    return [names.isEmpty ? null : names.take(5).join(',')];
  }

  // Last known working names first, then custom names, then a shuffled suggestion list.
  static List<String> sniCandidates({
    String? lastGood,
    String configured = '',
    Iterable<String> exclude = const [],
    Random? random,
    List<String>? suggestions,
  }) {
    final list = <String>[];
    void add(String name) {
      if (name.isNotEmpty && !exclude.contains(name) && !list.contains(name)) {
        list.add(name);
      }
    }

    final personal = CoreOptions.normalizeMasqueSni(configured).split(',');
    for (final last in CoreOptions.normalizeMasqueSni(lastGood).split(',')) {
      if (suggestions == null ||
          suggestions.contains(last) ||
          personal.contains(last)) {
        add(last);
      }
    }
    for (final name in personal) {
      add(name);
    }
    final rest =
        (suggestions ?? CoreOptions.masqueSniSuggestions)
            .where((n) => !exclude.contains(n) && !list.contains(n))
            .toList()
          ..shuffle(random ?? Random());
    list.addAll(rest);
    return list;
  }

  // "[-] the scan reached gateways only with the server name X; switching to it" (core 2.5.0 prober).
  static String? switchedSni(String line) {
    const marker = 'only with the server name ';
    final at = line.indexOf(marker);
    if (at < 0) return null;
    final name = line.substring(at + marker.length).split(RegExp('[; ]')).first;
    try {
      final n = CoreOptions.normalizeMasqueSni(name);
      return n.isNotEmpty && !n.contains(',') ? n : null;
    } on FormatException {
      return null;
    }
  }

  static bool masqueTunnelValidated(String line) =>
      line.contains('tunnel validated') &&
      !line.contains('wireguard tunnel validated');

  static List<String> launchArguments(
    Preset p,
    CoreOptions options, {
    String? masqueSniOverride,
  }) {
    final args = p.args
        .split(' ')
        .where((a) => !['--turbo', '-4', '--quick-reconnect'].contains(a))
        .toList();
    final torExit = args.contains('--tor');
    final psiphonExit = args.contains('--psiphon');
    final usesPsiphon = args.any(
      (a) => const [
        '--psiphon',
        '--psiphon-only',
        '--psiphon-reverse',
      ].contains(a),
    );
    final region = CoreOptions.normalizePsiphonRegion(options.psiphonRegion);
    final usesMasque = args.any(
      (a) => const [
        '--masque',
        '--mim',
        '--masque-in-masque',
        '--gool',
      ].contains(a),
    );
    final sni = CoreOptions.normalizeMasqueSni(
      masqueSniOverride ?? options.masqueSni,
    );
    return [
      ...args,
      // Expert overrides retain precedence, including explicit empty values.
      if (usesPsiphon &&
          region.isNotEmpty &&
          !options.hasPsiphonRegionOverride) ...[
        '--psiphon-region',
        region,
      ],
      if (usesMasque && sni.isNotEmpty && !options.hasMasqueSniOverride) ...[
        '--masque-sni',
        sni,
      ],
      ...options.arguments,
      if (directIran &&
          !options.arguments.any((a) => a.startsWith('--route')) &&
          !options.environment.keys.any(
            (k) => k.toUpperCase().startsWith('AETHER_ROUTE'),
          )) ...[
        '--route-direct',
        iranDirectRoutes,
      ],
      if (p.args.contains('--tor')) ...['--tor-pt', lyrebird],
      if (p.args.contains('--psiphon')) ...['--psiphon-bin', psiphon],
      // After a datastore failure Psiphon gets a fresh folder; the broken one may still be locked.
      if (usesPsiphon &&
          psiphonSlot > 0 &&
          !options.arguments.contains('--psiphon-dir')) ...[
        '--psiphon-dir',
        '$dir/psiphon-$psiphonSlot',
      ],
      // Forward modes have TWO listeners: the VPN and latency test must use
      // the second (Tor/Psiphon) exit, not silently stay on the WARP exit.
      '--bind',
      torExit || psiphonExit
          ? '127.0.0.1:$_internalPort'
          : '$listenHost:$socksPort',
      if (torExit) ...['--tor-bind', '$listenHost:$socksPort'],
      if (psiphonExit) ...['--psiphon-bind', '$listenHost:$socksPort'],
      p.httpFlag, '$listenHost:$httpPort',
    ];
  }

  static var psiphonSlot = 0;

  // Hotspot/LAN sharing: the user-facing proxies listen on every interface. They have no password.
  static var shareLan = false;

  // Iranian sites skip the tunnel: banks and payment gateways refuse foreign addresses.
  // The core runs outside the VPN (the app is excluded), so its direct connections do not loop back.
  static var directIran = false;
  static const iranDirectRoutes =
      r'regexp:\.ir$,digikala.com,aparat.com,filimo.com,torob.com,snapp.taxi,eitaa.com,bale.ai';
  static String get listenHost => shareLan ? '0.0.0.0' : '127.0.0.1';

  // This phone's addresses other devices can reach (Wi-Fi, hotspot); the VPN's own 198.18.x is left out.
  static Future<List<String>> lanAddresses() async {
    try {
      return [
        for (final i in await NetworkInterface.list(
          type: InternetAddressType.IPv4,
        ))
          for (final a in i.addresses)
            if (!a.isLoopback && !a.address.startsWith('198.18.')) a.address,
      ];
    } catch (_) {
      return [];
    }
  }

  // Psiphon and Tor answer slowly and often stall one new request while the rest of the traffic flows.
  static bool isSlowRoute(Preset p) =>
      RegExp(r'--(psiphon|tor)').hasMatch(p.args);

  // Psiphon could not open its datastore (locked by a leftover, or corrupt).
  static bool isDatastoreFailure(String line) =>
      line.contains('tryDatastoreOpenDB') || line.contains('openDataStore');

  static Map<String, String> coreEnvironment(String scan, bool freshScan) => {
    'AETHER_SCAN': scan,
    'AETHER_IP': 'v4', // the core accepts v4, v6 or both
    // The core tries every remembered gateway (5s each) before scanning, so dead ones can use up the whole try time.
    'AETHER_QUICK_RECONNECT': freshScan ? '0' : '1',
  };

  // Psiphon is a Go program: Android gives it no system resolver, so it would ask 127.0.0.1:53 and be refused.
  static const psiphonConfig =
      '{"DNSResolverAlternateServers":["1.1.1.1","8.8.8.8","9.9.9.9","1.0.0.1","8.8.4.4"]}';

  static String _writePsiphonConfig() {
    final file = File('$dir/psiphon-config.json')
      ..writeAsStringSync(psiphonConfig);
    return file.path;
  }

  static Future<AetherProcess?> start(
    Preset p,
    Log log, [
    CoreOptions options = const CoreOptions(),
    String scan = 'turbo',
    ExitSink? onExit,
    bool freshScan = false,
    String? masqueSniOverride,
  ]) async {
    try {
      final proc = await Process.start(
        exe,
        launchArguments(p, options, masqueSniOverride: masqueSniOverride),
        workingDirectory: dir,
        environment: {
          'HOME': dir,
          ...coreEnvironment(scan, freshScan),
          if (p.args.contains('--psiphon'))
            'AETHER_PSIPHON_CONFIG': _writePsiphonConfig(),
          ...options.environment,
        },
      );
      for (final s in [proc.stdout, proc.stderr]) {
        // Prompts (including email OTP) may not end with a newline.
        s.transform(const Utf8Decoder(allowMalformed: true)).listen((chunk) {
          for (final line in chunk.split(RegExp(r'[\r\n]+'))) {
            if (line.trim().isNotEmpty) {
              final exit = parseExit(line);
              if (exit != null) onExit?.call(exit);
              log(line);
            }
          }
        }, onError: (_) => log('Core output stream failed.'));
      }
      final pidFile = File('$dir/core.pid')..writeAsStringSync('${proc.pid}');
      return AetherProcess(proc, pidFile);
    } catch (_) {
      // ProcessException can include arguments containing access tokens.
      log('Core start failed. Check bundled binaries and core settings.');
      return null;
    }
  }

  // Tor/Psiphon exits listen on the SOCKS port before they can carry traffic, so without the internet test
  // only the core's own "is ready" line proves them. Warp exits open the port only after end-to-end validation.
  // Reverse modes exit through warp, so they count as warp.
  // The core logs "[-] MASQUE tunnel ended: ...; reconnecting" (and similar) when a live tunnel drops.
  static bool isTunnelDrop(String line) =>
      line.contains('[-]') && line.contains('reconnecting');

  static String? readyMarker(Preset p) {
    final args = p.args.split(' ');
    if (args.contains('--psiphon') || args.contains('--psiphon-only')) {
      return 'psiphon is ready';
    }
    if (args.contains('--tor') || args.contains('--tor-only')) {
      return 'tor is ready';
    }
    return null;
  }

  // Waits for the proxy and, unless disabled, a passing internet test; with the test disabled, for the core's
  // ready signal (isReady). Gives up once the startup budget is spent and the proxy has been up for
  // connectTimeoutMs without passing (tor opens its port long before it can carry traffic).
  static Future<(bool, int?)> waitConnected(
    AetherProcess proc,
    int startupSecs,
    Cancel ct, [
    Log? step,
    bool realDelayTest = defaultRealDelayTest,
    bool Function()? isReady,
    int? validationTimeoutSecs,
    bool Function()? validated,
    Future<bool> Function()? firstPingFailed,
    void Function(StartupStage)? progress,
  ]) async {
    final sw = Stopwatch()..start();
    int? upAt;
    var reportAt = 15000;
    while (!proc.exited) {
      if (upAt == null && await _portOpen()) {
        ct.check();
        upAt = sw.elapsedMilliseconds;
        progress?.call(StartupStage.proxy);
        step?.call('Local proxy ready.');
      }
      final tunnelValidated =
          validationTimeoutSecs == null || validated?.call() == true;
      if (upAt != null && tunnelValidated && !realDelayTest) {
        if (isReady?.call() ?? true) {
          if (firstPingFailed != null) progress?.call(StartupStage.internet);
          final failed = firstPingFailed != null && await firstPingFailed();
          ct.check();
          return (!failed && !proc.exited, null);
        }
      } else if (upAt != null && tunnelValidated) {
        progress?.call(StartupStage.internet);
        progress = null; // retries are still the same stage
        final ms = await ping(ct);
        if (ms != null) return (true, ms);
      }
      final t = sw.elapsedMilliseconds;
      if (validationTimeoutSecs != null &&
          !tunnelValidated &&
          t > validationTimeoutSecs * 1000) {
        return (false, null);
      }
      if (t > startupSecs * 1000 &&
          (upAt == null || t - upAt > connectTimeoutMs))
        return (false, null);
      if (t >= reportAt) {
        reportAt += 15000;
        step?.call('Still connecting: ${t ~/ 1000}s of ${startupSecs}s...');
      }
      await ct.delay(500);
    }
    return (false, null);
  }

  // Whether aether's local SOCKS port is accepting connections.
  static Future<bool> portOpen() => _portOpen();

  static Future<bool> _portOpen() async {
    try {
      (await Socket.connect(
        '127.0.0.1',
        socksPort,
        timeout: const Duration(seconds: 1),
      )).destroy();
      return true;
    } catch (_) {
      return false;
    }
  }

  static Future<int?> ping(
    Cancel ct, {
    Duration timeout = const Duration(seconds: 3),
  }) async {
    ct.check();
    final sw = Stopwatch()..start();
    // A timed-out Future does not cancel its HTTP request. Never retain probe
    // sockets across a network outage or a replacement proxy/core session.
    final http = HttpClient()
      ..findProxy = ((_) => 'PROXY 127.0.0.1:$httpPort')
      ..connectionTimeout = timeout;
    Future<int?> get(String url) async {
      final req = await http.getUrl(Uri.parse(url));
      req.persistentConnection = false;
      final res = await req.close();
      await res.drain<void>();
      // Any success counts, since user URLs may answer 200 rather than 204.
      return res.statusCode < 400 ? sw.elapsedMilliseconds : null;
    }

    int? ms;
    try {
      for (final url in healthCheckUrls(testUrl)) {
        ms = await Future.any<int?>([
          get(url).timeout(timeout),
          ct._done.future.then<int?>((_) => null),
        ]);
        ct.check();
        if (ms != null) break;
      }
    } catch (_) {
      // A failed probe is represented by null, not a retained pending request.
    } finally {
      http.close(force: true);
    }
    ct.check();
    return ms;
  }
}
