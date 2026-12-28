import 'dart:async';
import 'dart:io';

// Flutter 3.50 moved Material to package:material_ui; migrate before it is removed here.
// ignore: deprecated_member_use
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'aether.dart';
import 'app_picker_page.dart';
import 'battery_guide.dart';
import 'auto_order_page.dart';
import 'protocol_order_sheet.dart';
import 'connection.dart';
import 'core_options.dart';
import 'core_settings_page.dart';
import 'diagnostics.dart';
import 'exit_info.dart';
import 'operators.dart';
import 'palette.dart';
import 'psiphon_countries.dart';
import 'release_notes.dart';
import 'route_memory.dart';
import 'sni_feed.dart';

export 'palette.dart' show Palette;

File get _settings => File('${Aether.dir}/settings.txt');

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  await Aether.init();
  runApp(const AetherApp());
}

class AetherApp extends StatefulWidget {
  const AetherApp({super.key});

  @override
  State<AetherApp> createState() => _AetherAppState();
}

class _AetherAppState extends State<AetherApp> {
  late bool _dark = _readDarkTheme();

  static bool _readDarkTheme() {
    try {
      return !RegExp(
        r'^Theme=light\r?$',
        multiLine: true,
      ).hasMatch(_settings.readAsStringSync());
    } on FileSystemException {
      return true;
    } on FormatException {
      return true;
    }
  }

  @override
  Widget build(BuildContext context) => MaterialApp(
    title: 'Aether VPN',
    debugShowCheckedModeBanner: false,
    theme: Palette.lightTheme,
    darkTheme: Palette.theme,
    themeMode: _dark ? ThemeMode.dark : ThemeMode.light,
    // Keeps layouts intact when the system font size is very large.
    builder: (context, child) => MediaQuery(
      data: MediaQuery.of(context).copyWith(
        textScaler: MediaQuery.textScalerOf(context).clamp(maxScaleFactor: 1.3),
      ),
      child: child!,
    ),
    home: HomePage(
      darkTheme: _dark,
      onThemeChanged: (dark) {
        setState(() => _dark = dark);
      },
    ),
  );
}

class ConnectionProgress extends StatelessWidget {
  const ConnectionProgress({
    super.key,
    required this.stage,
    this.detail,
    this.attempt,
    this.elapsed,
    this.limit,
  });

  final StartupStage stage;
  final String? detail, attempt;
  final Stream<int>? elapsed;
  final int? limit;

  @override
  Widget build(BuildContext context) {
    final label = detail ?? stage.label;
    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Text(
          label,
          textAlign: TextAlign.center,
          style: Theme.of(context).textTheme.titleSmall,
        ),
        const SizedBox(height: 8),
        LinearProgressIndicator(
          value: (stage.index + 1) / (StartupStage.values.length + 1),
          semanticsLabel: 'Connection progress',
          minHeight: 6,
          borderRadius: BorderRadius.circular(4),
        ),
        if (elapsed != null) ...[
          const SizedBox(height: 6),
          StreamBuilder<int>(
            stream: elapsed,
            initialData: 0,
            builder: (context, seconds) => Text(
              [
                if (attempt != null) attempt,
                '${seconds.data}s${limit == null ? '' : ' / ${limit}s'}',
              ].join(' · '),
              textAlign: TextAlign.center,
              style: Theme.of(context).textTheme.bodySmall,
            ),
          ),
        ],
      ],
    );
  }
}

class HomePage extends StatefulWidget {
  const HomePage({super.key, this.darkTheme = true, this.onThemeChanged});

  final bool darkTheme;
  final ValueChanged<bool>? onThemeChanged;

  @override
  State<HomePage> createState() => _HomePageState();
}

class _HomePageState extends State<HomePage> {
  static const maxSteps = 4; // lines kept in the connection report on Home
  static const startupDelayMs =
      1000; // pause before the automatic connect on startup
  static const red = Palette.disconnected,
      orange = Palette.connecting,
      seaGreen = Palette.connected;

  AetherProcess? _process;
  Cancel? _ct, _attempt;
  bool _nextRequested = false;
  bool _vpnStartedBySession = false;
  bool _autoConnect = false;
  CoreOptions _coreOptions = const CoreOptions();
  late final SniFeed _sniFeed = SniFeed(directory: Aether.dir);
  List<String>? _sniSuggestions;
  late final SniFeed _operatorFeed = SniFeed(
    directory: Aether.dir,
    url: Operators.url,
    cacheName: 'operators-cache.json',
    parse: Operators.feedLine,
  );
  var _operators = <Operator>[];
  String _operatorId = ''; // the internet provider picked for Wi-Fi
  late final Future<void> _operatorsLoaded = _loadOperators();
  Future<void>? _sniRefresh;
  Timer? _sniTimer, _updateTimer;
  (String, String)? _update; // a newer release as (tag, page)
  bool _updateChecked = false;
  String? _masqueSniError;
  var _routes = <NetworkRoute>[]; // what worked on each network
  String? _network; // the network the current tries are planned for
  // Gateways and server names that worked on the old network may be blocked on this one.
  bool _newNetwork = false;
  bool _attemptConnected = false;
  bool _attemptOffline = false;
  int _preset = -1; // index into Aether.presets, -1 = Auto (rotate through all)
  int _trySeconds = Aether.defaultTrySecs;
  String _scan = 'turbo'; // AETHER_SCAN: turbo or balanced
  bool _vpn = true; // full-device VPN (tun); false = only serve the local proxy
  bool _showActivity = true;
  bool _realDelayTest = Aether.defaultRealDelayTest;
  String _status = 'Disconnected';
  Color _statusColor = red;
  String _delay = ''; // e.g. '24 ms', shown beside the route while connected
  String? _appVersion, _lastSeenAppVersion;
  String? _route; // preset being tried or used right now
  ExitInfo? _exitInfo; // latest tunnel exit hop, shown while connected
  String? _error; // latest failure, shown on Home until connected or dismissed
  int? _busyPort,
      _freePort; // occupied port behind _error, and a free one to offer
  final _changes = ValueNotifier(0); // tells an open Settings page to rebuild
  final _connection = ConnectionController();
  final _diagnosticLog = DiagnosticLog();
  final _lines = <(String, Color?)>[];
  final _steps =
      <
        (String, Color?)
      >[]; // this connect's report on Home; no color = in progress
  final _scroll = ScrollController();
  final _httpPortText = TextEditingController(),
      _socksPortText = TextEditingController(),
      _testUrlText = TextEditingController(),
      _masqueSniText = TextEditingController(),
      _trySecondsText = TextEditingController();
  // preset index -> ms its last connect took, -1 = failed; orders Auto
  var _connectMs = <int, int>{};
  // 'network' (set by Android) or 'rescan' (New scan): the connected session's monitor stops and the
  // same protocol starts again with a fresh scan.
  String? _restart;
  String? _lastReason; // why the last connection ended, shown on Home
  bool _paused = false; // Pause closed the VPN; the core keeps running
  // Reconnecting turns the VPN back on, so a network change during Pause waits for Resume.
  bool get _restartNow => _restart != null && !_paused;
  String _splitMode =
      'off'; // split tunneling: off, include (only selected apps), exclude
  var _splitApps = <String>{};
  int? _rxBps, _txBps; // tunnel traffic per second while the VPN is on
  int _lastRxAt = 0; // when tunnel data last arrived (ms since epoch)
  Timer? _trafficTimer;
  // Kept, not rebuilt: the traffic timer rebuilds Settings every second.
  var _lanAddresses = Aether.lanAddresses();
  Preset?
  _retryPreset; // tried again right away instead of moving on in the order
  var _droppedPreset =
      -1; // its last session dropped, so its next attempt scans fresh
  // Auto's order as preset indexes, kept current after each connect and editable; empty = speed ranking
  var _order = <int>[];
  // Display order of every protocol in the main list, editable by dragging.
  var _menuOrder = <int>[];
  // Per-protocol history (successful connects, failures, speed), shown in the Auto order list.
  var _stats = <int, ProtocolStat>{};
  ProtocolStat? get _connectedStat => _statusColor == seaGreen
      ? _stats[Aether.presets.indexWhere((p) => p.name == _route)]
      : null;

  Color _ink(Color color) => Palette.foreground(context, color);

  @override
  void initState() {
    super.initState();
    Aether.setVpnHandlers(
      onRevoked: _vpnRevoked,
      onState: _vpnStateChanged,
      // Wi-Fi <-> mobile data: the old sockets and the saved gateway belong to the old network.
      onNetworkChanged: () => _restart = 'network',
      onLaunchAction: _launchAction,
    );
    var hadSettings = false;
    try {
      final s = _settings.readAsStringSync();
      hadSettings = s.isNotEmpty;
      final lastSeen = RegExp(
        r'^LastSeenAppVersion=(.+)$',
        multiLine: true,
      ).firstMatch(s)?.group(1);
      if (Aether.parseVersion(lastSeen) != null) _lastSeenAppVersion = lastSeen;
      _autoConnect = s.contains('AutoConnect=1');
      final i =
          int.tryParse(
            RegExp(r'Preset=(-?\d+)').firstMatch(s)?.group(1) ?? '',
          ) ??
          -1;
      _preset = i >= -1 && i < Aether.presets.length ? i : -1;
      final seconds = int.tryParse(
        RegExp(r'TrySeconds=(\d+)').firstMatch(s)?.group(1) ?? '',
      );
      if (seconds != null && seconds >= 5 && seconds <= 3600)
        _trySeconds = Aether.migrateTrySecs(
          seconds,
          s.contains('TryVersion=2'),
        );
      if (s.contains('Scan=balanced')) _scan = 'balanced';
      _vpn = !s.contains('Mode=proxy');
      _showActivity = !s.contains('ShowActivity=0');
      _realDelayTest = Aether.parseRealDelayTest(s);
      final split = RegExp(r'SplitMode=(\w+)').firstMatch(s)?.group(1);
      if (split == 'include' || split == 'exclude') _splitMode = split!;
      _splitApps = {
        ...?RegExp(
          r'SplitApps=(.+)',
        ).firstMatch(s)?.group(1)?.split(',').where((a) => a.isNotEmpty),
      };
      Aether.shareLan = s.contains('ShareLan=1');
      Aether.directIran = s.contains('DirectIran=1');
      final http = RegExp(r'HttpPort=(\d+)').firstMatch(s)?.group(1) ?? '';
      final socks = RegExp(r'SocksPort=(\d+)').firstMatch(s)?.group(1) ?? '';
      if (Aether.portError(http, int.tryParse(socks) ?? 0) == null &&
          Aether.portError(socks, int.parse(http)) == null) {
        Aether.httpPort = int.parse(http);
        Aether.socksPort = int.parse(socks);
      }
      final url = RegExp(r'TestUrl=(.*)').firstMatch(s)?.group(1)?.trim();
      if (url != null && Aether.testUrlError(url) == null) Aether.testUrl = url;
      _connectMs = Aether.parseConnectMs(
        RegExp(r'ConnectMs=(.*)').firstMatch(s)?.group(1),
      );
      _stats = Aether.parseStats(RegExp(r'Stats=(.*)').firstMatch(s)?.group(1));
      _order = s.contains('OrderVersion=6')
          ? Aether.parseOrder(RegExp(r'AutoOrder=(.*)').firstMatch(s)?.group(1))
          : [];
      _menuOrder = s.contains('OrderVersion=6')
          ? Aether.parseOrder(RegExp(r'MenuOrder=(.*)').firstMatch(s)?.group(1))
          : [];
      _operatorId =
          RegExp(
            r'^Operator=(.+)$',
            multiLine: true,
          ).firstMatch(s)?.group(1) ??
          '';
      final routes = RegExp(
        r'^Routes=(.+)$',
        multiLine: true,
      ).firstMatch(s)?.group(1);
      if (routes != null) {
        _routes = RouteMemory.parse(routes);
      } else {
        // Before 1.0.40 one route was saved for all networks.
        final sni =
            RegExp(r'LastMasqueSni=(.*)').firstMatch(s)?.group(1) ?? '';
        final protocol = RegExp(
          r'^LastProtocol=(.+)$',
          multiLine: true,
        ).firstMatch(s)?.group(1);
        _routes = RouteMemory.parse(
          RouteMemory.format([
            (network: '', protocol: protocol, sni: sni, names: sni),
          ]),
        );
      }
    } catch (_) {}
    try {
      _coreOptions = CoreOptions.load(Aether.dir);
    } catch (_) {
      _autoConnect = false;
      _logError(
        'Could not load core settings. Review settings before connecting.',
      );
    }
    // Fix the shuffled ties once, so the order shown in Settings does not jump on every rebuild.
    if (_order.isEmpty) _order = _autoIndexes();
    if (_menuOrder.length != Aether.presets.length ||
        _menuOrder.toSet().length != Aether.presets.length) {
      _menuOrder = [
        ..._order,
        ...Aether.menuPresetIndexes.where((i) => !_order.contains(i)),
      ];
    }
    _order = Aether.sortByStats(_order, _stats);
    _menuOrder = Aether.sortByStats(_menuOrder, _stats);
    _httpPortText.text = '${Aether.httpPort}';
    _socksPortText.text = '${Aether.socksPort}';
    _testUrlText.text = Aether.testUrl;
    _masqueSniText.text = _coreOptions.masqueSni;
    _trySecondsText.text = '$_trySeconds';
    // A stale core implies its VPN may still own native state. Without a session here that
    // TUN only black-holes the phone's traffic, so tear it down now rather than at the next connect.
    Aether.killStale();
    _connection.serialize(() async {
      if (_ct != null || !await Aether.vpnActive()) return;
      _log('Lifecycle: stopping a VPN left without a core.');
      if (!await Aether.vpnStop())
        _logError('Could not stop the VPN left without a core.');
    });
    _saveSettings(); // persist the one-time Auto-order migration and defaults
    _sniSuggestions = _sniFeed.readCache();
    unawaited(_operatorsLoaded);
    unawaited(_refreshSniFeed());
    _checkStartupUpdates(hadSettings);
    _launchAction(); // the app may have been opened by the tile, a shortcut or the widget
    if (_autoConnect) {
      _log('Auto-connecting in ${startupDelayMs ~/ 1000}s...');
      Future.delayed(const Duration(milliseconds: startupDelayMs), () {
        if (mounted && _autoConnect && _ct == null) _connect();
      });
    }
  }

  void _scheduleSniCheck(Duration delay) {
    _sniTimer?.cancel();
    _sniTimer = Timer(delay, () {
      unawaited(_refreshSniFeed(connected: _attemptConnected && _ct != null));
    });
  }

  Future<void> _loadOperators() async {
    try {
      final text =
          _operatorFeed.readCache()?.first ??
          await rootBundle.loadString(Operators.asset);
      if (mounted) setState(() => _operators = Operators.parse(text));
    } catch (e) {
      _log('Provider list unavailable: $e');
    }
  }

  // Both lists share one schedule: the one due first decides.
  Duration get _nextFeedCheck {
    final sni = _sniFeed.nextCheck, operators = _operatorFeed.nextCheck;
    return sni < operators ? sni : operators;
  }

  Future<void> _refreshSniFeed({bool connected = false}) async {
    if (_sniRefresh != null) {
      if (!connected) return;
      await _sniRefresh;
      if (!mounted ||
          _sniRefresh != null ||
          !_attemptConnected ||
          _ct == null) {
        return;
      }
    }
    final delay = _nextFeedCheck;
    if (delay > Duration.zero) {
      _scheduleSniCheck(delay);
      return;
    }
    final refresh = () async {
      final proxyPort = connected ? Aether.httpPort : null;
      final sniDue = _sniFeed.shouldCheck, listDue = _operatorFeed.shouldCheck;
      final (suggestions, operators) = await (
        sniDue ? _sniFeed.refresh(proxyPort: proxyPort) : Future.value(null),
        listDue
            ? _operatorFeed.refresh(proxyPort: proxyPort)
            : Future.value(null),
      ).wait;
      if (!mounted) return;
      if (suggestions != null) {
        setState(() => _sniSuggestions = suggestions);
        _log('SNI feed updated (${suggestions.length} names).');
      } else if (sniDue) {
        _log('SNI feed unavailable; keeping the last good list.');
      }
      if (operators != null) {
        setState(() => _operators = Operators.parse(operators.first));
        _log('Provider list updated.');
      } else if (listDue) {
        _log('Provider list unavailable; keeping the last good list.');
      }
    }();
    _sniRefresh = refresh;
    try {
      await refresh;
    } finally {
      if (identical(_sniRefresh, refresh)) _sniRefresh = null;
      if (mounted) {
        final delay = _nextFeedCheck;
        _scheduleSniCheck(delay == Duration.zero ? SniFeed.interval : delay);
      }
    }
  }

  @override
  void dispose() {
    Aether.setVpnHandlers();
    _trafficTimer?.cancel();
    _sniTimer?.cancel();
    _updateTimer?.cancel();
    _ct?.cancel();
    _killProcess();
    _scroll.dispose();
    _httpPortText.dispose();
    _socksPortText.dispose();
    _testUrlText.dispose();
    _masqueSniText.dispose();
    _trySecondsText.dispose();
    _changes.dispose();
    _connection.dispose();
    super.dispose();
  }

  // The Quick Settings tile, a launcher shortcut or the widget asked to connect, disconnect or toggle.
  Future<void> _launchAction() async {
    final action = await Aether.takeLaunchAction();
    if (!mounted || action == null) return;
    if (action == 'toggle' || (action == 'connect') != (_ct != null)) {
      _connect();
    }
  }

  Future<bool> _startVpn() => Aether.vpnStart(
    apps: _splitMode == 'off' ? const [] : _splitApps.toList(),
    include: _splitMode == 'include',
  );

  void _startTraffic() {
    _trafficTimer?.cancel();
    _lastRxAt = 0;
    (int, int)? last;
    _trafficTimer = Timer.periodic(const Duration(seconds: 1), (_) async {
      final now = await Aether.vpnTraffic();
      if (!mounted) return;
      final prev = last;
      last = now;
      // Counters restart with the TUN (Pause/Resume): skip that one step.
      if (now == null || prev == null || now.$1 < prev.$1) return;
      // hev answers DNS and TCP handshakes itself, so only a real amount of download proves the upstream.
      if (now.$1 - prev.$1 >= 16384) {
        _lastRxAt = DateTime.now().millisecondsSinceEpoch;
      }
      setState(() {
        _rxBps = now.$1 - prev.$1;
        _txBps = now.$2 - prev.$2;
      });
    });
  }

  void _stopTraffic() {
    _trafficTimer?.cancel();
    _trafficTimer = null;
    _rxBps = _txBps = null;
  }

  static String _rate(int? bps) => bps == null
      ? '-'
      : bps >= 1 << 20
      ? '${(bps / (1 << 20)).toStringAsFixed(1)} MB/s'
      : '${(bps / 1024).toStringAsFixed(bps < 10240 ? 1 : 0)} KB/s';

  // Both lists follow the history: what worked on top, what only failed at the bottom. ms is -1 after a failure.
  void _rankAfterTry(int presetIndex, int ms) {
    _connectMs[presetIndex] = Aether.nextConnectMs(
      _connectMs[presetIndex] ?? 0,
      ms,
    );
    _order = Aether.rerank(_autoIndexes(_order), _connectMs, presetIndex);
    _order = Aether.sortByStats(_order, _stats);
    _menuOrder = Aether.sortByStats(_menuOrder, _stats);
    _saveSettings();
  }

  // The automatic ping after connecting, tried twice. True only when the tunnel itself carries nothing:
  // a missing network, a pause, a restart or real downloads are not the protocol's failure.
  Future<bool> _firstPingFailed(
    Cancel ct, {
    bool requireInternet = false,
    VoidCallback? onSuccess,
  }) async {
    _setDelay('testing');
    try {
      for (var i = 0; i < 2; i++) {
        if (i > 0) await ct.delay(3000);
        final ms = await Aether.ping(ct, timeout: const Duration(seconds: 10));
        ct.check();
        if (ms != null) {
          onSuccess?.call();
          _setDelay('$ms ms');
          return false;
        }
      }
      _setDelay('timeout');
      if (requireInternet) return true;
      final recentData =
          DateTime.now().millisecondsSinceEpoch - _lastRxAt < 20000;
      return !recentData &&
          !_paused &&
          _restart == null &&
          await Aether.networkAvailable();
    } on Cancelled {
      return false; // disconnected meanwhile
    }
  }

  Future<void> _pingTest() async {
    final ct = _ct;
    if (ct == null) return;
    _setDelay('testing');
    try {
      final ms = await Aether.ping(ct, timeout: const Duration(seconds: 10));
      _setDelay(ms == null ? 'timeout' : '$ms ms');
    } on Cancelled {
      // disconnected meanwhile
    }
  }

  void _newScan() {
    if (_ct == null || _paused || _statusColor != seaGreen) return;
    _restart = 'rescan';
    _step('New scan requested.', orange);
  }

  // Pause closes only the TUN, so apps use the normal internet; the core stays connected for an instant resume.
  Future<void> _togglePause() async {
    if (_ct == null) return;
    if (_paused) {
      if (await _startVpn()) {
        _vpnStartedBySession = true;
        setState(() => _paused = false);
        _startTraffic();
        _step('VPN resumed.', seaGreen);
      } else {
        _logError('Could not resume the VPN.');
      }
      return;
    }
    setState(
      () => _paused = true,
    ); // set first: the native state updates arrive during the call
    _stopTraffic();
    if (await Aether.vpnPause()) {
      _vpnStartedBySession = false;
      // The VPN service stopped with the TUN; keep a foreground service so Android keeps the core alive.
      await Aether.keepAlive();
      _step('VPN paused: apps use the normal internet.', orange);
    } else {
      setState(() => _paused = false);
      _logError('Could not pause the VPN.');
    }
  }

  Future<void> _clearCache() async {
    final n = Aether.deleteEntries(Aether.isCacheEntry);
    _log('Cleared $n saved gateway/cache entries.');
    ScaffoldMessenger.of(
      context,
    ).showSnackBar(const SnackBar(content: Text('Cache cleared.')));
  }

  Future<void> _resetIdentity() async {
    final ok = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Reset WARP identity?'),
        content: const Text(
          'This deletes the WARP accounts stored on this phone. A new one is registered on the next '
          'connect. A Zero Trust team sign-in must be done again. This cannot be undone.',
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('Cancel'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, true),
            child: const Text('Reset'),
          ),
        ],
      ),
    );
    if (ok != true || !mounted) return;
    final n = Aether.deleteEntries(Aether.isIdentityFile);
    _log('Deleted $n WARP identity file(s).');
    ScaffoldMessenger.of(
      context,
    ).showSnackBar(const SnackBar(content: Text('WARP identity reset.')));
  }

  Future<void> _pickApps() async {
    final picked = await Navigator.push<Set<String>>(
      context,
      MaterialPageRoute(builder: (_) => AppPickerPage(selected: _splitApps)),
    );
    if (picked == null) return;
    setState(() => _splitApps = picked);
    _saveSettings();
  }

  Future<void> _vpnRevoked() async {
    if (!mounted) return;
    _lastReason = 'VPN revoked (another VPN started)';
    _connection.transition(
      ConnectionPhase.recovering,
      message: 'VPN permission or ownership was revoked.',
      reconnectAvailable: true,
    );
    _logError(
      'Another VPN took over. Aether stopped, or VPN permission was revoked. '
      'Disable the other VPN, then reconnect.',
    );
    _addStep('VPN access was revoked; Aether stopped.', red);
    _ct?.cancel();
    // onRevoke already stopped native tun2socks and closed the TUN.
    _vpnStartedBySession = false;
    await _killProcessAndWait();
    if (!mounted) return;
    setState(() {
      _status = 'VPN access lost';
      _statusColor = red;
      _delay = '';
      _route = null;
      _exitInfo = null;
    });
  }

  Future<void> _vpnStateChanged(NativeVpnState state) async {
    if (!mounted) return;
    switch (state.state) {
      case 'stopping' || 'disconnected'
          when _paused && state.reason != 'revoked':
        _log('VPN paused; core still running.');
      case 'starting':
        _connection.transition(ConnectionPhase.startingVpn, clearMessage: true);
      case 'connected':
        _connection.transition(
          ConnectionPhase.connected,
          clearMessage: true,
          reconnectAvailable: false,
        );
      case 'stopping':
        _connection.transition(ConnectionPhase.stopping);
      case 'disconnected':
        if (state.reason == 'revoked' && _vpn) {
          await _vpnRevoked();
        } else {
          _connection.transition(
            ConnectionPhase.disconnected,
            clearMessage: state.reason == 'requested',
            reconnectAvailable: false,
          );
        }
      case 'error':
        final message = state.error ?? 'The Android VPN could not start.';
        _connection.transition(
          ConnectionPhase.error,
          message: message,
          reconnectAvailable: true,
        );
        _logError(message);
        _ct?.cancel();
      default:
        _log('Ignored unknown VPN state: ${state.state}.');
    }
  }

  Future<void> _connect() async {
    if (_ct != null) {
      _connection.transition(ConnectionPhase.stopping);
      _ct!.cancel();
      return;
    }
    return _connection.serialize(() async {
      if (_ct != null) return;
      final ct = _ct = Cancel();
      _connection.transition(
        ConnectionPhase.preparing,
        clearMessage: true,
        reconnectAvailable: false,
      );
      setState(() {
        _clearError();
        _steps.clear();
        _exitInfo = null;
      });
      // Psiphon folders from an earlier session's datastore retries; no core runs now.
      Aether.psiphonSlot = 0;
      try {
        Aether.deleteEntries((n) => RegExp(r'^psiphon-\d+$').hasMatch(n));
      } catch (_) {}
      try {
        await _run(ct);
      } finally {
        _ct = null;
        _paused = false;
        _stopTraffic();
      }
      _connection.transition(ConnectionPhase.disconnected);
      if (mounted) setState(() {});
    });
  }

  void _saveRoutes(List<NetworkRoute> routes) {
    _routes = routes;
    _saveSettings();
  }

  void _saveSettings({bool? darkTheme}) => _settings.writeAsStringSync(
    'AutoConnect=${_autoConnect ? 1 : 0}\nPreset=$_preset\nScan=$_scan\n'
    'Theme=${(darkTheme ?? widget.darkTheme) ? 'dark' : 'light'}\n'
    'Mode=${_vpn ? 'vpn' : 'proxy'}\n'
    'ShowActivity=${_showActivity ? 1 : 0}\n'
    'HttpPort=${Aether.httpPort}\nSocksPort=${Aether.socksPort}\n'
    'TestUrl=${Aether.testUrl}\n'
    'RealDelayTest=${_realDelayTest ? 1 : 0}\n'
    'LastSeenAppVersion=${_lastSeenAppVersion ?? ''}\n'
    'ConnectMs=${Aether.formatConnectMs(_connectMs)}\n'
    'AutoOrder=${_order.join(',')}\n'
    'MenuOrder=${_menuOrder.join(',')}\n'
    'Stats=${Aether.formatStats(_stats)}\n'
    'Operator=$_operatorId\n'
    'Routes=${RouteMemory.format(_routes)}\n'
    'OrderVersion=6\n'
    'TrySeconds=$_trySeconds\nTryVersion=2\n'
    'SplitMode=$_splitMode\nSplitApps=${_splitApps.join(',')}\n'
    'ShareLan=${Aether.shareLan ? 1 : 0}\n'
    'DirectIran=${Aether.directIran ? 1 : 0}\n',
  );

  List<int> _autoIndexes([List<int>? saved]) => [
    for (final p in Aether.autoOrder(_connectMs, saved))
      Aether.presets.indexOf(p),
  ];

  void _nextProtocol() {
    if (_ct == null) return;
    _nextRequested = true;
    _attempt?.cancel();
  }

  // Auto: try the default presets, fastest past connect first; one that times out or drops is not retried until all others were tried.
  // A chosen preset is retried unless Next protocol is pressed.
  Future<bool> _stopAttempt({Cancel? ct}) async {
    if (_progress != null) {
      _setStatus(
        ct == null
            ? 'Stopping'
            : _attemptOffline
            ? 'Waiting for network'
            : 'Preparing next attempt',
        orange,
      );
    }
    _connection.transition(ConnectionPhase.stopping);
    _stopTraffic();
    _paused = false;
    _log(
      'Lifecycle: stopping attempt; core=${_process?.p.pid}, vpnOwned=$_vpnStartedBySession.',
    );
    if (_vpn &&
        (_vpnStartedBySession ||
            _process != null ||
            await Aether.vpnActive())) {
      final stopped = await Aether.vpnStop();
      final active = await Aether.vpnActive();
      if (!stopped || active) {
        _logError(
          'VPN teardown did not complete; retry blocked to avoid reusing stale native state.',
        );
        // Do not leave the core and its protocol helpers alive after a failed
        // native stop. The next explicit connect will reconcile native state.
        await _killProcessAndWait();
        return false;
      }
      _vpnStartedBySession = false;
    }
    await _killProcessAndWait();
    ct?.check();
    return true;
  }

  Future<void> _run(Cancel ct) async {
    final untried = <Preset>[];
    final triedSnis = <Preset, Set<String>>{};
    var chosen = _preset;
    Preset? saved;
    var savedSni = '';
    // Tried once each before the ordinary rotation; the saved route is one of them.
    final leads = <Preset>[];
    Operator? operator;
    _network = null;
    try {
      if (!File(Aether.exe).existsSync())
        return _logError(
          'aether binary missing: run fetch_aether.sh and rebuild.',
        );
      // Started now, while the app is in front: Android refuses to start services from the background.
      if (!_vpn) await Aether.keepAlive();
      await _operatorsLoaded;
      while (true) {
        // Offline: wait instead of spending protocols on a network that is not there.
        if (!await Aether.networkAvailable()) {
          _setStatus('Waiting for network', orange);
          _step('No network; waiting for Wi-Fi or mobile data...', orange);
          while (!await Aether.networkAvailable()) {
            await ct.delay(2000);
          }
        }
        // Start with what worked on this network, at connect and again whenever the network changes.
        final network = await Aether.networkId();
        ct.check();
        if (network != _network) {
          _network = network;
          leads.clear();
          triedSnis.clear();
          // The core's remembered gateways belong to the network that connected last.
          final last = _routes.firstOrNull?.network ?? '';
          if (last.isNotEmpty && network.isNotEmpty && last != network) {
            _newNetwork = true;
          }
          final route = RouteMemory.find(_routes, network);
          final enabled = chosen < 0
              ? Aether.autoOrder(_connectMs, _order)
              : [Aether.presets[chosen]];
          operator = Operators.find(_operators, network, _operatorId);
          savedSni = route.sni;
          saved = Aether.resumePreset(
            route.protocol,
            route.sni,
            enabled,
            _coreOptions,
            _sniSuggestions,
          );
          leads.addAll(
            chosen < 0
                ? Operators.plan(saved, enabled, operator)
                : [?saved],
          );
        }
        if (leads.isEmpty && untried.isEmpty) {
          untried.addAll(
            chosen < 0
                ? Aether.autoOrder(_connectMs, _order)
                : [Aether.presets[chosen]],
          );
        }
        final first = leads.isNotEmpty;
        final p = first ? leads.removeAt(0) : untried.removeAt(0);
        final resuming = first && p == saved;
        final leading = first && !resuming;
        final tried = triedSnis[p] ??= <String>{};
        final runs = resuming
            ? [savedSni.isEmpty ? null : savedSni]
            : Aether.sniAttempts(
                p,
                _coreOptions,
                Operators.names(
                  RouteMemory.find(_routes, network).names,
                  operator,
                ),
                tried,
                _sniSuggestions,
                chosen < 0,
              ).take(leading ? 1 : 2).toList();
        final autoSni = chosen < 0 && runs.first != null;
        for (var i = 0; i < runs.length; i++) {
          final sni = runs[i];
          if (!await _stopAttempt(ct: ct)) {
            _connection.transition(
              ConnectionPhase.error,
              message: 'The previous VPN session could not be released.',
              reconnectAvailable: true,
            );
            return;
          }
          final attempt = _attempt = Cancel(ct);
          try {
            if (_nextRequested) attempt.cancel();
            attempt.check();
            final seconds = _coreOptions.isConfigured
                ? _coreOptions.startupSeconds
                : _trySeconds;
            final limit = resuming
                ? Aether.resumeSeconds
                : autoSni || leading
                ? Aether.autoSniSeconds(seconds)
                : seconds;
            if (resuming) {
              _step('Trying saved route: ${p.name} ${sni ?? ''} (${limit}s).');
            } else if (sni != null) {
              _step(
                '${p.name}: SNI $sni (${i + 1}/${runs.length}, ${limit}s).',
              );
            }
            await _connectAndMonitor(
              p,
              limit,
              attempt,
              sni: sni,
              strictDeadline: resuming || leading || autoSni,
              attemptLabel: resuming
                  ? 'Saved route'
                  : leading
                  ? 'First choice'
                  : autoSni
                  ? 'SNI ${i + 1}/${runs.length}'
                  : null,
            );
            attempt.check();
            if (resuming && !_attemptConnected && !_attemptOffline) {
              // Another network by now: the route is not to blame, its own one comes next.
              if (await Aether.networkId() != network) break;
              _saveRoutes(RouteMemory.failed(_routes, network));
              _droppedPreset = Aether.presets.indexOf(p);
              _step('Saved route failed. Starting a fresh search.', orange);
              break;
            }
            if (!autoSni || _attemptConnected || _attemptOffline) {
              await attempt.delay(1000);
            }
            if (_attemptOffline) {
              _step(
                '${p.name}: network outage; retrying ${sni == null ? 'this route' : 'these server names'}.',
                orange,
              );
              while (!await Aether.networkAvailable()) {
                await attempt.delay(2000);
              }
              attempt.check();
              if (await Aether.networkId() != network) {
                // Another network came back: its own route goes first.
                if (!resuming && !leading) untried.insert(0, p);
                break;
              }
              i--; // retry the same batch once the network returns
              continue;
            }
            if (!_attemptConnected && sni != null) {
              tried.addAll(sni.split(','));
              _step('${p.name}: SNI $sni failed.', orange);
            }
            final retry = _retryPreset;
            if (retry != null) {
              untried.insert(0, retry);
              break;
            }
            if (_attemptConnected) break;
          } on Cancelled {
            if (ct.isCancelled) rethrow;
            if (!await _stopAttempt(ct: ct)) return;
            if (chosen >= 0)
              chosen = Aether.nextPresetIndex(Aether.presets.indexOf(p));
            _step(
              'Next protocol: ${chosen < 0 ? 'Auto order' : Aether.presets[chosen].name}.',
              orange,
            );
            break;
          } finally {
            if (_attemptConnected) {
              leads.clear();
            }
            attempt.cancel();
            _attempt = null;
            _nextRequested = false;
            _retryPreset = null;
          }
        }
      }
    } on Cancelled {
      // user pressed Disconnect, or a port conflict stopped the rotation
      if (_busyPort == null) _addStep('Stopped.', orange);
    } catch (e) {
      _logError('Connection failed: $e');
      _addStep('Connection failed.', red);
    } finally {
      _attempt = null;
      _nextRequested = false;
      await _stopAttempt();
      _setStatus('Disconnected', red);
      _setDelay('');
      _route = null;
      _exitInfo = null;
    }
  }

  // Returns when the preset fails to connect within the timeout, or after a connected session drops.
  Future<void> _connectAndMonitor(
    Preset p,
    int startupSeconds,
    Cancel ct, {
    String? sni,
    required bool strictDeadline,
    String? attemptLabel,
  }) async {
    ct.check();
    _exitInfo = null;
    var masqueValidated = false;
    String? workingSni = sni
        ?.split(',')
        .first; // the core leads with the first name
    _attemptConnected = false;
    _attemptOffline = false;
    _step('Trying ${p.name}...');
    _route = p.name;
    _setStatus('Connecting: ${p.name}', orange);
    var coreFailed = false;
    final session = _ct!;
    final readyMarker = Aether.readyMarker(p);
    var coreReady = readyMarker == null;
    var dropped = false, datastoreFailed = false;
    var stage = StartupStage.preparing;
    var vpnStarting = false;
    int? torProgress;
    Stream<int>? elapsed;
    void report(StartupStage next) {
      if (!mounted ||
          ct.isCancelled ||
          (_progress == null && next != StartupStage.preparing)) {
        return;
      }
      // A proxy can open before the core finishes its tunnel or Tor bootstrap.
      if (next.index > stage.index) stage = next;
      final detail = switch (stage) {
        StartupStage.confirming => null,
        StartupStage.vpn when vpnStarting => null,
        _ when !coreReady && torProgress != null && torProgress! < 100 =>
          'Tor bootstrap: $torProgress%',
        StartupStage.internet => null,
        StartupStage.proxy || StartupStage.vpn
            when sni != null && !masqueValidated =>
          'Validating tunnel',
        StartupStage.tunnel || StartupStage.proxy || StartupStage.vpn
            when !coreReady =>
          readyMarker == 'psiphon is ready'
              ? 'Waiting for Psiphon'
              : 'Waiting for Tor',
        StartupStage.searching when Aether.presetUsesMasque(p) =>
          'Finding a gateway',
        StartupStage.vpn => 'Local proxy ready',
        _ => null,
      };
      setState(
        () => _progress = ConnectionProgress(
          key: ValueKey(ct),
          stage: stage,
          detail: detail,
          attempt: attemptLabel,
          elapsed: elapsed,
          limit: strictDeadline ? startupSeconds : null,
        ),
      );
    }

    report(stage);
    void coreLog(String line) {
      if (Aether.isDatastoreFailure(line)) datastoreFailed = true;
      if (!coreReady && line.contains(readyMarker!)) {
        coreReady = true;
        report(stage);
      }
      if (line.contains('selected MASQUE gateway'))
        report(StartupStage.gateway);
      if (!masqueValidated && Aether.masqueTunnelValidated(line)) {
        masqueValidated = true;
        report(StartupStage.tunnel);
      }
      workingSni = Aether.switchedSni(line) ?? workingSni;
      if (_statusColor == seaGreen && Aether.isTunnelDrop(line)) dropped = true;
      final progress = Aether.torBootstrapProgress(line);
      if (!ct.isCancelled &&
          mounted &&
          _statusColor == orange &&
          progress != null &&
          progress != torProgress) {
        torProgress = progress;
        report(stage);
        _step('Tor bootstrap: $progress%');
      }
      final error = Aether.coreError(line);
      _log(line, error == null ? null : red);
      // A working session can log passing errors; those stay in the activity log.
      if (error == null || _statusColor == seaGreen) return;
      coreFailed = true;
      final port = Aether.busyPort(error);
      if (port != null &&
          (port == Aether.socksPort || port == Aether.httpPort)) {
        _portInUse(port, session);
      } else if (mounted) {
        setState(() => _error = '${p.name}: $error');
        _addStep('${p.name}: core reported an error.', red);
      }
    }

    _connection.transition(ConnectionPhase.preparing);
    // Let an old aether process release its ports before starting a new one.
    Aether.killStale();
    final helpers = await Aether.stopHelpers();
    if (helpers > 0)
      _log('Lifecycle: stopped $helpers leftover Psiphon/Tor helper(s).');
    int? blockedPort;
    for (var i = 0; i < 25; i++) {
      ct.check();
      blockedPort = !await Aether.portFree(Aether.socksPort)
          ? Aether.socksPort
          : !await Aether.portFree(Aether.httpPort)
          ? Aether.httpPort
          : null;
      if (blockedPort == null) break;
      await ct.delay(200);
    }
    if (blockedPort != null) {
      ct.check();
      unawaited(_portInUse(blockedPort, _ct!));
      throw Cancelled();
    }

    ct.check();
    _connection.transition(ConnectionPhase.startingCore);
    report(StartupStage.starting);
    // Remembered gateways failed twice in a row or dropped here: scan for a new one instead of retrying them.
    final presetIndex = Aether.presets.indexOf(p);
    final freshScan =
        _newNetwork ||
        _droppedPreset == presetIndex ||
        Aether.needsFreshScan(_connectMs[presetIndex] ?? 0);
    final proc = _process = await Aether.start(
      p,
      coreLog,
      _coreOptions,
      _scan,
      _onExit,
      freshScan,
      sni,
    );
    ct.check();
    if (proc == null) {
      if (mounted) {
        setState(
          () => _error =
              '${p.name}: core start failed. Check bundled binaries and core settings.',
        );
      }
      _addStep('${p.name}: core start failed.', red);
      _setStatus('Preparing next attempt', orange);
      return;
    }
    _step('Core started, waiting for local proxy...');
    _connection.transition(ConnectionPhase.waitingForProxy);

    final clock = Stopwatch()..start();
    elapsed = Stream.periodic(
      const Duration(seconds: 1),
      (_) => clock.elapsed.inSeconds,
    );
    report(StartupStage.searching);
    final took = Stopwatch()..start();
    final realDelayTest = _realDelayTest;
    final probeBeforeConnect = sni != null || strictDeadline;
    var vpnStarted = false;
    Future<(bool, int?)> start(Cancel startup) async {
      // Never establish the VPN before the owned local proxy is accepting.
      var proxyReady = false;
      for (var i = 0; !proc.exited && (strictDeadline || i < 25); i++) {
        startup.check();
        if (await Aether.portOpen()) {
          proxyReady = true;
          break;
        }
        await startup.delay(200);
      }
      startup.check();
      if (proc.exited) return (false, null);
      if (proxyReady) report(StartupStage.proxy);
      if (_vpn && proxyReady) {
        vpnStarting = true;
        report(StartupStage.vpn);
        _connection.transition(ConnectionPhase.startingVpn);
        final active = await Aether.vpnActive();
        startup.check();
        vpnStarted = active || await _startVpn();
        startup.check();
        if (vpnStarted) _vpnStartedBySession = true;
        vpnStarting = false;
        report(stage);
      }
      _connection.transition(
        proxyReady
            ? ConnectionPhase.testingConnectivity
            : ConnectionPhase.waitingForProxy,
      );
      if (!strictDeadline) took.reset();
      return Aether.waitConnected(
        proc,
        startupSeconds,
        startup,
        _step,
        realDelayTest,
        () => coreReady,
        sni == null ? null : startupSeconds,
        () => masqueValidated,
        probeBeforeConnect
            ? () => _firstPingFailed(startup, requireInternet: true)
            : null,
        report,
      );
    }

    var (connected, ms) = strictDeadline
        ? await Aether.autoSniStartup(
            ct,
            Duration(seconds: startupSeconds),
            start,
          )
        : await start(ct);
    session.check();
    ct.check();
    final tookMs = took.elapsedMilliseconds;
    if (connected && _vpn) {
      report(StartupStage.confirming);
      final owned = vpnStarted && await Aether.vpnActive();
      ct.check();
      if (!owned) {
        _logError(
          'VPN did not establish; stopping to avoid an unprotected session.',
        );
        _addStep('VPN did not establish; connection stopped.', red);
        _connection.transition(
          ConnectionPhase.error,
          message: 'Android did not confirm ownership of the VPN tunnel.',
          reconnectAvailable: true,
        );
        await _stopAttempt(ct: ct);
        return;
      }
    }
    final stat = _stats.putIfAbsent(
      Aether.presets.indexOf(p),
      () => ProtocolStat(),
    );
    final msBefore = _connectMs[presetIndex] ?? 0;
    if (connected) {
      unawaited(_refreshSniFeed(connected: true));
      stat.recordOk(tookMs);
      _rankAfterTry(presetIndex, tookMs);
    } else {
      stat.recordFail();
      _rankAfterTry(presetIndex, -1);
    }
    if (!connected) {
      _attemptOffline = !await Aether.networkAvailable();
      ct.check();
      final failure = proc.exited
          ? '${p.name}: process exited.'
          : '${p.name}: no internet, switching.';
      // Keep the core's own message: it says why, this line only says what happened.
      coreFailed ? _log(failure) : _logError(failure);
      _addStep(failure, red);
      // Auto SNI already has its own retry; don't enqueue a third attempt.
      if (datastoreFailed && Aether.psiphonSlot < 3) {
        Aether.psiphonSlot++;
        if (!strictDeadline) _retryPreset = p;
        _log(
          '${p.name}: Psiphon datastore failed; next try uses a fresh data folder.',
        );
      }
      await _stopAttempt(ct: ct);
      return;
    }

    _droppedPreset = -1;
    _newNetwork = false;
    _restart = null;
    _lastReason = null;
    _connection.transition(ConnectionPhase.connected);
    _setStatus('Connected: ${p.name}', seaGreen);
    if (mounted) setState(() => _error = null);
    _step(
      realDelayTest
          ? 'Connected via ${p.name} in ${(took.elapsedMilliseconds / 1000).toStringAsFixed(1)}s, delay $ms ms.'
          : 'Connected via ${p.name} in ${(took.elapsedMilliseconds / 1000).toStringAsFixed(1)}s; local proxy ready${probeBeforeConnect ? '' : ', internet not tested'}.',
      seaGreen,
    );
    _step(
      '${p.name} on this device: ${stat.ok} ok, ${stat.fail} failed, '
      '${stat.ok * 100 ~/ stat.tries}% success, avg ${(stat.avgMs / 1000).toStringAsFixed(1)}s.',
      seaGreen,
    );
    if (!_vpn) {
      _step(
        'Proxy only: HTTP 127.0.0.1:${Aether.httpPort}, SOCKS5 127.0.0.1:${Aether.socksPort}.',
        seaGreen,
      );
    } else {
      _step('VPN on: all apps go through aether.', seaGreen);
    }
    ct.check();
    _attemptConnected = true;
    unawaited(
      _checkUpdatesQuietly(),
    ); // GitHub may be reachable only through the tunnel
    if (_vpn) _startTraffic();
    if (workingSni case final name?) {
      _step('${p.name}: server name $name connected.', seaGreen);
    }
    final network = _network ?? '';
    void rememberRoute() => _saveRoutes(
      RouteMemory.connected(
        _routes,
        network,
        p.name,
        sni == null ? '' : workingSni ?? '',
      ),
    );
    if (probeBeforeConnect || realDelayTest) rememberRoute();
    final slow = Aether.isSlowRoute(p);
    final probeTimeout = Duration(seconds: slow ? 15 : 3);
    var noInternet = false;
    if (!realDelayTest) {
      // One check right after connecting: an open local proxy alone does not prove the tunnel works.
      if (!probeBeforeConnect) {
        unawaited(
          _firstPingFailed(
            ct,
            onSuccess: rememberRoute,
          ).then((failed) => noInternet = failed),
        );
      }
      while (!proc.exited) {
        await ct.delay(1000);
        if (_restartNow) break;
        if (noInternet && !dropped) {
          stat.turnOkIntoFail(tookMs);
          _connectMs[presetIndex] = msBefore; // keep counting failures in a row
          _rankAfterTry(presetIndex, -1);
          if (_preset < 0) break; // Auto moves on
          // The user picked this protocol: keep it, but say that it carries nothing.
          noInternet = false;
          _logError(
            '${p.name}: no internet through the tunnel. Pick another protocol or Auto.',
          );
        }
        if (!dropped) continue;
        // The core reconnects on its own, but a Psiphon exit may never print "ready" again,
        // so only a working light check proves the tunnel is back.
        _connection.transition(ConnectionPhase.testingConnectivity);
        _setStatus('Reconnecting: ${p.name}', orange);
        _step(
          '${p.name}: tunnel dropped; waiting for the core to reconnect...',
          orange,
        );
        var deadline = DateTime.now().add(const Duration(seconds: 60));
        var back = false;
        while (!back &&
            !_restartNow &&
            !proc.exited &&
            DateTime.now().isBefore(deadline)) {
          await ct.delay(5000);
          // Offline time does not count: the core cannot reconnect without a network.
          if (!await Aether.networkAvailable()) {
            deadline = DateTime.now().add(const Duration(seconds: 60));
            continue;
          }
          back = await Aether.ping(ct, timeout: probeTimeout) != null;
        }
        if (!back) break;
        dropped = noInternet = false;
        _connection.transition(ConnectionPhase.connected);
        _setStatus('Connected: ${p.name}', seaGreen);
        if (mounted) setState(() => _error = null);
        _step('${p.name}: tunnel is back.', seaGreen);
      }
    } else {
      // Slow routes get more patience; data that arrived in the last 20s proves the link is alive.
      final limit = slow ? 5 : 2;
      for (var fails = 0; fails < limit;) {
        _setDelay(ms == null ? 'timeout' : '$ms ms');
        for (var i = 0; i < (slow ? 8 : 5) && !_restartNow; i++) {
          await ct.delay(1000);
        }
        if (proc.exited || _restartNow) break;
        ms = await Aether.ping(ct, timeout: probeTimeout);
        final recentData =
            DateTime.now().millisecondsSinceEpoch - _lastRxAt < 20000;
        fails = ms == null && !recentData ? fails + 1 : 0;
      }
    }
    _droppedPreset = presetIndex;
    if (_restart case final restart?) {
      _restart = null;
      _retryPreset = p;
      final why = restart == 'network' ? 'network changed' : 'new scan';
      if (restart == 'network') {
        _lastReason = 'The network changed';
        _newNetwork = true;
        _log(
          'New network: starting with what worked there before, if anything did.',
        );
      }
      _log('${p.name}: $why; reconnecting with a fresh scan.');
      _addStep('${p.name}: $why; reconnecting.', orange);
      _exitInfo = null;
      await _stopAttempt(ct: ct);
      return;
    }
    _lastReason = proc.exited
        ? 'The core stopped'
        : noInternet
        ? '${p.name} had no internet'
        : realDelayTest
        ? 'The delay test failed repeatedly'
        : 'The tunnel dropped and did not come back';
    _logError('${p.name}: connection lost, resetting VPN before switching.');
    _exitInfo = null;
    _addStep('${p.name}: connection lost; resetting VPN.', red);
    await _stopAttempt(ct: ct);
  }

  // Every preset needs this port, so rotating on cannot help: stop and let the user choose.
  Future<void> _portInUse(int port, Cancel ct) async {
    final other = port == Aether.socksPort ? Aether.httpPort : Aether.socksPort;
    _logError(
      'Port $port is in use by another app. Close it or pick a new port.',
    );
    _addStep('Port $port is in use.', red);
    if (mounted) setState(() => _busyPort = port);
    ct.cancel();
    final free = await Aether.freePort(port, other);
    if (mounted && _busyPort == port) setState(() => _freePort = free);
  }

  void _usePort(int busy, int port) {
    if (busy == Aether.socksPort) {
      Aether.socksPort = port;
      _socksPortText.text = '$port';
    } else {
      Aether.httpPort = port;
      _httpPortText.text = '$port';
    }
    _saveSettings();
    _connect();
  }

  Future<void> _enterPort(int busy) async {
    final other = busy == Aether.socksPort ? Aether.httpPort : Aether.socksPort;
    final input = TextEditingController(text: _freePort?.toString() ?? '');
    final port = await showDialog<int>(
      context: context,
      builder: (context) {
        String? error;
        return StatefulBuilder(
          builder: (context, setDialog) {
            Future<void> submit() async {
              final problem = Aether.portError(input.text, other);
              final port = int.tryParse(input.text);
              final taken = problem == null && !await Aether.portFree(port!);
              if (!context.mounted) return;
              if (problem == null && !taken) {
                Navigator.pop(context, port);
              } else {
                setDialog(() => error = problem ?? 'Port $port is in use');
              }
            }

            return AlertDialog(
              title: const Text('Choose a port'),
              content: TextField(
                controller: input,
                autofocus: true,
                keyboardType: TextInputType.number,
                decoration: InputDecoration(
                  labelText: 'Port',
                  errorText: error,
                ),
                onSubmitted: (_) => submit(),
              ),
              actions: [
                TextButton(
                  onPressed: () => Navigator.pop(context),
                  child: const Text('Cancel'),
                ),
                FilledButton(
                  onPressed: submit,
                  child: const Text('Use and connect'),
                ),
              ],
            );
          },
        );
      },
    );
    // Let the closing dialog finish before disposing its controller.
    await Future<void>.delayed(const Duration(milliseconds: 300));
    input.dispose();
    if (mounted && port != null && _ct == null) _usePort(busy, port);
  }

  void _killProcess() {
    final proc = _process;
    _process = null;
    proc?.p.kill(ProcessSignal.sigterm);
  }

  Future<void> _killProcessAndWait() async {
    final proc = _process;
    if (proc == null) return;
    _log('Lifecycle: stopping core pid=${proc.p.pid}.');
    await proc.stop();
    if (identical(_process, proc)) _process = null;
    final helpers = await Aether.stopHelpers();
    if (helpers > 0)
      _log(
        'Lifecycle: stopped $helpers Psiphon/Tor helper(s) left by the core.',
      );
    _log('Lifecycle: core pid=${proc.p.pid} exited; resources released.');
  }

  Future<void> _showCoreSettings() async {
    final options = await Navigator.push<CoreOptions>(
      context,
      MaterialPageRoute(
        builder: (_) => CoreSettingsPage(options: _coreOptions),
      ),
    );
    if (mounted && options != null) {
      setState(() {
        _coreOptions = options;
        _masqueSniText.text = options.masqueSni;
        _masqueSniError = null;
      });
    }
  }

  void _saveMasqueSni(String value) {
    String? error;
    try {
      _coreOptions = CoreOptions.saveMasqueSni(Aether.dir, value);
    } on FormatException catch (e) {
      error = e.message;
    } catch (_) {
      error = 'Could not save MASQUE SNI.';
    }
    if (mounted) setState(() => _masqueSniError = error);
  }

  void _setAutoMasqueSni(bool value) {
    try {
      final saved = CoreOptions.saveAutoMasqueSni(Aether.dir, value);
      setState(() => _coreOptions = saved);
    } catch (_) {
      setState(() {});
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('Could not save auto SNI setting.')),
      );
    }
  }

  Future<void> _showAutoOrder() async {
    final result = await Navigator.push<AutoOrderResult>(
      context,
      MaterialPageRoute(
        builder: (_) => AutoOrderPage(
          order: _menuOrder,
          checked: _order,
          ranking: _autoIndexes(),
          stats: _stats,
          onChanged: _applyAutoOrder,
        ),
      ),
    );
    if (!mounted || result == null) return;
    _applyAutoOrder(result);
  }

  void _applyAutoOrder(AutoOrderResult r) {
    setState(() {
      _menuOrder = [...r.order];
      _order = [...r.checked];
    });
    _saveSettings();
  }

  Future<void> _sendCoreInput() async {
    final proc = _process;
    if (proc == null || proc.exited) return;
    final input = TextEditingController();
    final value = await showDialog<String>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Core input'),
        content: TextField(
          controller: input,
          autofocus: true,
          obscureText: true,
          autocorrect: false,
          enableSuggestions: false,
          decoration: const InputDecoration(
            labelText: 'Code or prompt response',
          ),
          onSubmitted: (value) => Navigator.pop(context, value),
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context),
            child: const Text('Cancel'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, input.text),
            child: const Text('Send'),
          ),
        ],
      ),
    );
    // Let the closing dialog finish before disposing its controller.
    await Future<void>.delayed(const Duration(milliseconds: 300));
    input.dispose();
    if (!mounted || value == null || value.isEmpty) return;
    if (_process != proc || proc.exited) {
      _log('Core changed while input was open. Input was not sent.');
      return;
    }
    try {
      proc.p.stdin.writeln(value);
      await proc.p.stdin.flush();
      _log('Input sent to core.');
    } catch (_) {
      _log('Could not send input to core.');
    }
  }

  // The published release as (tag, page) when it is newer than this app. Also shows or hides the Home icon.
  Future<(String, String)?> _findUpdate({int? proxyPort}) async {
    final mine = Aether.parseVersion(await Aether.appVersion());
    final latest = await Aether.latestGuiRelease(proxyPort: proxyPort);
    final theirs = Aether.parseVersion(latest?.$1);
    final newer =
        latest != null &&
        mine != null &&
        theirs != null &&
        Aether.isNewer(theirs, mine) &&
        latest.$2.startsWith('https://github.com/');
    if (!mounted) return null;
    _updateChecked = true;
    setState(() => _update = newer ? latest : null);
    return _update;
  }

  // Every launch, and again once connected if that failed: shows the Home icon, never a dialog.
  Future<void> _checkUpdatesQuietly() async {
    if (_updateChecked) return;
    try {
      // This app is outside its own VPN, so the tunnel is reached through the local proxy.
      final found = await _findUpdate(
        proxyPort: _attemptConnected && _ct != null ? Aether.httpPort : null,
      );
      if (found != null) _log('Aether ${found.$1} is available.', Colors.blue);
    } catch (_) {} // offline or blocked: the next connect or launch tries again
  }

  Future<void> _checkUpdates() async {
    void tell(String msg) {
      _log(msg);
      if (mounted) {
        ScaffoldMessenger.of(
          context,
        ).showSnackBar(SnackBar(content: Text(msg)));
      }
    }

    _log('Checking for updates...');
    try {
      final found = await _findUpdate();
      if (!mounted) return;
      if (found == null) return tell('Up to date: Aether $_appVersion.');
      await _offerUpdate(found);
    } catch (e) {
      tell('Update check failed: $e');
    }
  }

  Future<void> _offerUpdate((String, String) release) async {
    final open = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Update available'),
        content: Text(
          'Aether ${release.$1} is available (you have $_appVersion). Open the download page?',
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(context, false),
            child: const Text('Later'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(context, true),
            child: const Text('Open'),
          ),
        ],
      ),
    );
    if (open == true) await Aether.openUrl(release.$2);
  }

  void _showProxyInfo() {
    if (!_showActivity) {
      setState(() => _showActivity = true); // the info is written to the log
      _saveSettings();
    }
    const head = Colors.blue, info = null, tip = Colors.orange;
    final secrets = Directory(Aether.dir)
        .listSync()
        .where((f) => RegExp(r'[/\\]aether[^/\\]*\.toml$').hasMatch(f.path))
        .length;
    _log('=== Proxy info ===', head);
    _log(
      'HTTP 127.0.0.1:${Aether.httpPort} | SOCKS5 127.0.0.1:${Aether.socksPort}',
      info,
    );
    _log(
      'aether: ${_process != null && !_process!.exited ? 'running' : 'stopped'} | $_status | delay $_delay',
      info,
    );
    _log('Presets: ${Aether.presets.map((p) => p.name).join(', ')}', info);
    _log(
      'Cleanup: Disconnect, or Android stops aether together with the app.',
      info,
    );
    _log(
      'Credits: aether by CluvexStudio (github.com/CluvexStudio) | VPN via hev-socks5-tunnel (heiher)',
      info,
    );
    _log('=== Recommendations ===', head);
    _log(
      '1. Allow the VPN prompt: it routes browsers/most apps through aether on any network.',
      tip,
    );
    _log(
      '2. $secrets aether*.toml file(s) in app storage hold private keys/tokens: rotate keys if the device is shared.',
      tip,
    );
    _log(
      '3. Auto retries the last working route for ${Aether.resumeSeconds}s; if it does not use Psiphon, the two MASQUE Psiphon routes get one try first. A fresh search starts with MASQUE HTTP/2 → Psiphon and MASQUE-in-MASQUE → Psiphon if enabled. Automatic SNI: two batches of up to five names, up to ${Aether.defaultTrySecs}s each. Other protocols: $_trySeconds s each.',
      tip,
    );
  }

  Future<void> _checkStartupUpdates(bool hadSettings) async {
    try {
      final version = await Aether.appVersion();
      if (!mounted) return;
      setState(() => _appVersion = version);
      final current = Aether.parseVersion(version);
      if (current != null) {
        final show = shouldShowReleaseNotes(
          current,
          _lastSeenAppVersion,
          hadSettings,
        );
        if (show) {
          final bundled = await rootBundle.loadString(
            'assets/release_notes.txt',
          );
          if (!mounted) return;
          final notes = notesForVersion(bundled, current);
          if (notes.isNotEmpty) {
            await showDialog<void>(
              context: context,
              builder: (context) => Directionality(
                textDirection: TextDirection.rtl,
                child: AlertDialog(
                  title: Text('تازه‌های نسخهٔ ${current.join('.')}'),
                  scrollable: true,
                  content: Text(notes),
                  actions: [
                    FilledButton(
                      onPressed: () => Navigator.pop(context),
                      child: const Text('باشه'),
                    ),
                  ],
                ),
              ),
            );
          }
        }
        if (!mounted) return;
        if (_lastSeenAppVersion == null || show) {
          _lastSeenAppVersion = current.join('.');
          _saveSettings();
        }
      }
    } catch (e) {
      if (mounted) _log('Could not load local release information: $e');
    }
    if (!mounted) return;
    // Lets the screen settle and an automatic connect start first.
    _updateTimer = Timer(const Duration(seconds: 5), _checkUpdatesQuietly);
  }

  ConnectionProgress? _progress;

  void _setStatus(String text, Color color) {
    if (mounted)
      setState(() {
        _progress = null;
        _status = text;
        _statusColor = color;
      });
  }

  // Green when fast, amber when slow, red when very slow or timed out.
  static Color _pingColor(String delay) {
    final ms = int.tryParse(delay.split(' ').first);
    return ms == null || ms >= Aether.slowPingMs
        ? Palette.disconnected
        : ms < Aether.goodPingMs
        ? Palette.connected
        : Palette.connecting;
  }

  void _setDelay(String text) {
    if (mounted) setState(() => _delay = text);
  }

  void _onExit(ExitInfo exit) {
    if (mounted) setState(() => _exitInfo = exit);
  }

  @override
  void setState(VoidCallback fn) {
    super.setState(fn);
    _changes.value++;
  }

  void _log(String msg, [Color? color]) {
    if (!mounted) return;
    final t = DateTime.now().toIso8601String().substring(11, 19);
    final safe = _diagnosticLog.add('[$t] $msg');
    setState(() {
      _lines.add((safe, color));
      if (_lines.length > _diagnosticLog.maxLines) {
        _lines.removeRange(0, _lines.length - _diagnosticLog.maxLines);
      }
    });
    // Don't pull readers away from older entries when new messages arrive.
    if (_scroll.hasClients && _scroll.position.extentAfter < 48) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (_scroll.hasClients)
          _scroll.jumpTo(_scroll.position.maxScrollExtent);
      });
    }
  }

  String _diagnosticReport() => buildDiagnosticReport(
    connectionState: _connection.value.phase.name,
    mode: _vpn ? 'Full-device VPN' : 'Local proxy',
    lines: _diagnosticLog.lines,
    appVersion: _appVersion,
  );

  Future<void> _copyDiagnosticReport() async {
    await Clipboard.setData(ClipboardData(text: _diagnosticReport()));
    if (mounted) {
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('Redacted diagnostic report copied')),
      );
    }
  }

  Future<void> _saveDiagnosticReport() async {
    try {
      final file = await writeDiagnosticReport(Aether.dir, _diagnosticReport());
      if (!mounted) return;
      ScaffoldMessenger.of(
        context,
      ).showSnackBar(SnackBar(content: Text('Saved locally: ${file.path}')));
    } catch (_) {
      if (!mounted) return;
      ScaffoldMessenger.of(context).showSnackBar(
        const SnackBar(content: Text('Could not save diagnostic report')),
      );
    }
  }

  void _step(String text, [Color? color]) {
    _log(text, color);
    _addStep(text, color);
  }

  void _addStep(String text, Color? color) {
    if (!mounted) return;
    setState(() {
      _steps.add((text, color));
      // Auto can rotate for a long time; the full history stays in the activity log.
      if (_steps.length > maxSteps) _steps.removeAt(0);
    });
  }

  void _clearError() {
    _error = null;
    _busyPort = null;
    _freePort = null;
  }

  void _logError(String msg) {
    _log(msg, red);
    if (mounted) setState(() => _error = msg);
  }

  void _openSettings() => Navigator.push(
    context,
    MaterialPageRoute(
      builder: (_) => ListenableBuilder(
        listenable: _changes,
        builder: (context, _) => _settingsPage(context),
      ),
    ),
  );

  // ---------- Home ----------

  @override
  Widget build(BuildContext context) {
    final busy = _ct != null;
    return Scaffold(
      appBar: AppBar(
        title: const Text(
          'Aether',
          style: TextStyle(fontWeight: FontWeight.w700),
        ),
        actions: [
          if (_update case final update?)
            // Like the title beside it, limited so large text cannot push the bar off a small screen.
            MediaQuery.withClampedTextScaling(
              maxScaleFactor: 1.3,
              child: Tooltip(
                message: 'Aether ${update.$1} is available',
                child: TextButton.icon(
                  key: const Key('updateNotice'),
                  onPressed: () => _offerUpdate(update),
                  icon: const Icon(Icons.arrow_circle_up_rounded),
                  label: Text('Update ${update.$1.replaceFirst('v', '')}'),
                ),
              ),
            ),
          IconButton(
            tooltip: 'Settings',
            icon: const Icon(Icons.settings_outlined),
            onPressed: _openSettings,
          ),
          const SizedBox(width: 8),
        ],
      ),
      body: SafeArea(
        child: Align(
          alignment: Alignment.topCenter,
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(16),
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 480),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Center(child: _powerButton(busy)),
                  const SizedBox(height: 4),
                  Center(child: _statusPill()),
                  const SizedBox(height: 10),
                  Center(child: _routeLine()),
                  if (busy && _statusColor != seaGreen) ...[
                    if (_progress case final progress?) ...[
                      const SizedBox(height: 12),
                      progress,
                    ],
                    const SizedBox(height: 12),
                    Center(child: _nextButton()),
                  ],
                  if (_lastReason != null && _statusColor != seaGreen) ...[
                    const SizedBox(height: 8),
                    Row(
                      key: const Key('lastReason'),
                      children: [
                        Icon(
                          Icons.history_rounded,
                          size: 18,
                          color: _ink(Palette.secondaryText),
                        ),
                        const SizedBox(width: 8),
                        Expanded(
                          child: Text(
                            'Last disconnect: $_lastReason',
                            style: TextStyle(
                              color: _ink(Palette.secondaryText),
                            ),
                          ),
                        ),
                      ],
                    ),
                  ],
                  // Once connected, stats sit in small cards; the exit country flag is on the route row.
                  if (_statusColor == seaGreen) ...[
                    const SizedBox(height: 12),
                    _statCards(),
                    const SizedBox(height: 8),
                    _connectedActions(),
                    if (_paused) ...[
                      const SizedBox(height: 8),
                      Text(
                        'Paused: the VPN is off and apps use the normal internet. '
                        'The core stays connected, so Resume is instant.',
                        key: const Key('pausedWarning'),
                        style: TextStyle(color: _ink(orange)),
                      ),
                    ],
                  ],
                  const SizedBox(height: 12),
                  _protocolMenu(busy),
                  const SizedBox(height: 16),
                  Row(
                    children: [
                      Expanded(
                        child: TextField(
                          key: const Key('autoTrySeconds'),
                          controller: _trySecondsText,
                          enabled: !busy,
                          keyboardType: TextInputType.number,
                          decoration: InputDecoration(
                            labelText: 'Auto try (seconds)',
                            errorText:
                                (int.tryParse(_trySecondsText.text) ?? 0) >=
                                        5 &&
                                    (int.tryParse(_trySecondsText.text) ?? 0) <=
                                        3600
                                ? null
                                : '5–3600',
                          ),
                          onChanged: (value) {
                            final seconds = int.tryParse(value);
                            if (seconds != null &&
                                seconds >= 5 &&
                                seconds <= 3600) {
                              _trySeconds = seconds;
                              _saveSettings();
                            }
                            setState(() {});
                          },
                        ),
                      ),
                      const SizedBox(width: 12),
                      Expanded(
                        child: Tooltip(
                          message:
                              'Verify internet access and measure delay through the tunnel.',
                          child: CheckboxListTile(
                            key: const Key('realDelayTest'),
                            contentPadding: EdgeInsets.zero,
                            controlAffinity: ListTileControlAffinity.leading,
                            title: const Text('Real delay test'),
                            value: _realDelayTest,
                            onChanged: busy
                                ? null
                                : (value) {
                                    setState(() => _realDelayTest = value!);
                                    _saveSettings();
                                  },
                          ),
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 12),
                  if (_error != null) ...[
                    _errorCard(_error!, busy),
                    const SizedBox(height: 8),
                  ],
                  if (_connection.value.reconnectAvailable && !busy) ...[
                    FilledButton.icon(
                      key: const Key('reconnectVpn'),
                      onPressed: _connect,
                      icon: const Icon(Icons.refresh_rounded),
                      label: const Text('Reconnect Aether'),
                    ),
                    const SizedBox(height: 8),
                  ],
                  if (_steps.isNotEmpty) ...[
                    _stepsCard(busy),
                    const SizedBox(height: 8),
                  ],
                  if (!_vpn) ...[_proxyCard(), const SizedBox(height: 8)],
                  Row(
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      if (_appVersion != null)
                        Text(
                          'Aether $_appVersion',
                          style: TextStyle(
                            color: _ink(Palette.secondaryText),
                            fontSize: 12,
                          ),
                        ),
                      IconButton(
                        tooltip: 'Source code on GitHub',
                        onPressed: () => Aether.openUrl(
                          'https://github.com/${Aether.guiRepo}',
                        ),
                        icon: Image.asset(
                          'assets/github.png',
                          width: 20,
                          height: 20,
                          color: _ink(Palette.secondaryText),
                        ),
                      ),
                    ],
                  ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
  }

  // One big round on/off button, as in 8vpn: red when off, cycling light colors with pulsing rings while
  // connecting (tap to cancel), green when on. The icon and the screen-reader label carry the state too.
  static const _lightColors = [
    Color(0xFFFDE68A), // amber
    Color(0xFFFBCFE8), // pink
    Color(0xFFDDD6FE), // lilac
    Color(0xFFBAE6FD), // sky
    Color(0xFFBBF7D0), // mint
  ];
  static Color _lightColorAt(double t) {
    final x = t * _lightColors.length;
    final i = x.floor() % _lightColors.length;
    return Color.lerp(
      _lightColors[i],
      _lightColors[(i + 1) % _lightColors.length],
      x - x.floor(),
    )!;
  }

  Widget _powerButton(bool busy) {
    final connected = _statusColor == seaGreen;
    final connecting = busy && !connected;
    Widget button(Color color, double t) {
      // Rings breathe while connecting; still otherwise.
      final pulse = connecting ? (1 - (2 * t - 1).abs()) : 0.0;
      Widget ring(double size, double alpha) => Container(
        width: size,
        height: size,
        decoration: BoxDecoration(
          shape: BoxShape.circle,
          color: color.withValues(alpha: alpha),
        ),
      );
      return SizedBox(
        width: 210,
        height: 210,
        child: Stack(
          alignment: Alignment.center,
          children: [
            ring(184 + 26 * pulse, 0.10),
            ring(164 + 10 * pulse, 0.18),
            SizedBox(
              width: 140,
              height: 140,
              child: FilledButton(
                onPressed: _connect,
                style: FilledButton.styleFrom(
                  backgroundColor: color,
                  foregroundColor: Palette.background,
                  shape: const CircleBorder(),
                  padding: EdgeInsets.zero,
                  elevation: 6,
                ),
                child: ExcludeSemantics(
                  child: Column(
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      Icon(
                        _paused
                            ? Icons.pause_rounded
                            : connected
                            ? Icons.shield_rounded
                            : connecting
                            ? Icons.close_rounded
                            : Icons.power_settings_new_rounded,
                        size: 52,
                      ),
                      const SizedBox(height: 4),
                      Text(
                        _paused
                            ? 'Paused'
                            : connected
                            ? 'Connected'
                            : connecting
                            ? 'Cancel'
                            : 'Connect',
                        style: const TextStyle(
                          fontSize: 13,
                          fontWeight: FontWeight.w600,
                        ),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ],
        ),
      );
    }

    return Semantics(
      button: true,
      label: _paused
          ? 'Paused, the VPN is off'
          : connected
          ? 'Connected'
          : connecting
          ? 'Connecting, tap to cancel'
          : 'Connect',
      child: connecting
          ? _Loop(
              period: const Duration(seconds: 4),
              builder: (t) => button(_lightColorAt(t), (t * 2) % 1),
            )
          : button(_paused ? orange : _statusColor, 0),
    );
  }

  // Small pill under the button: a colored dot and what is happening now.
  Widget _statusPill() {
    // Paused means the VPN is off: it must never look connected.
    final color = _paused ? orange : _statusColor;
    final text = _paused
        ? 'Paused, VPN is off'
        : _statusColor == seaGreen
        ? 'Connected'
        : _status;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
      decoration: BoxDecoration(
        color: color.withValues(alpha: 0.14),
        borderRadius: BorderRadius.circular(20),
      ),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          Container(
            width: 8,
            height: 8,
            decoration: BoxDecoration(color: color, shape: BoxShape.circle),
          ),
          const SizedBox(width: 8),
          Flexible(
            child: Text(
              text,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(color: _ink(color), fontWeight: FontWeight.w600),
            ),
          ),
        ],
      ),
    );
  }

  // Only while connecting: give up on the protocol being tried and move to the next one.
  Widget _nextButton() => FilledButton.tonalIcon(
    key: const Key('nextProtocol'),
    onPressed: _nextProtocol,
    icon: const Icon(Icons.skip_next_rounded),
    label: const Text('Skip to next protocol'),
  );

  // Which route is used: the one running now, else the saved choice.
  Widget _routeLine() {
    final route =
        _route ??
        (_preset < 0 ? 'Auto - fastest route' : Aether.presets[_preset].name);
    final flag = _statusColor == seaGreen && _exitInfo != null
        ? formatExitFlag(_exitInfo!)
        : null;
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        Icon(Icons.bolt_rounded, size: 20, color: _ink(Palette.accent)),
        const SizedBox(width: 8),
        Flexible(child: Text(route, overflow: TextOverflow.ellipsis)),
        if (flag != null) ...[
          const SizedBox(width: 8),
          Semantics(
            label: 'Exit country: ${exitCountryName(_exitInfo!.countryCode)}',
            child: Text(flag, style: const TextStyle(fontSize: 20)),
          ),
        ],
      ],
    );
  }

  Future<void> _resetOrderAndConnect() async {
    setState(() {
      _connectMs = {};
      _order = _autoIndexes();
      _menuOrder = [
        ..._order,
        ...Aether.menuPresetIndexes.where((i) => !_order.contains(i)),
      ];
      _preset = -1;
    });
    _saveRoutes([]);
    await _connect();
  }

  // The main connection choice stays on Home; Auto's detailed order remains in Settings.
  Widget _protocolMenu(bool busy) {
    final label = _preset < 0
        ? 'Auto (order in Settings)'
        : Aether.presets[_preset].label;
    return ListTile(
      key: const Key('connectionProtocol'),
      enabled: !busy,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(4),
        side: BorderSide(color: Theme.of(context).dividerColor),
      ),
      leading: const Icon(Icons.vpn_lock_outlined),
      title: Text(label),
      subtitle: const Text('Tap to choose or drag to reorder'),
      trailing: const Icon(Icons.unfold_more_rounded),
      onTap: busy ? null : _editProtocolOrder,
    );
  }

  Future<void> _editProtocolOrder() async {
    final result = await showModalBottomSheet<ProtocolOrderResult>(
      context: context,
      isScrollControlled: true,
      builder: (_) => ProtocolOrderSheet(
        order: _menuOrder,
        selected: _preset,
        onReorder: _applyMenuOrder,
      ),
    );
    if (!mounted || result == null) return;
    setState(() => _preset = result.selected);
    _applyMenuOrder(result.order);
  }

  // Main-list order edits: Auto's checked set keeps its members and follows the new order.
  void _applyMenuOrder(List<int> order) {
    setState(() {
      _menuOrder = [...order];
      final checked = _order.toSet();
      _order = [
        for (final i in _menuOrder)
          if (checked.contains(i)) i,
      ];
    });
    _saveSettings();
  }

  // Proxy mode: nothing is routed for the user, so show where to point apps, ready to copy.
  Widget _proxyCard() {
    Widget row(String name, int port, String hint) => ListTile(
      leading: const Icon(Icons.lan_outlined),
      title: Text('$name  127.0.0.1:$port'),
      subtitle: Text(hint),
      trailing: IconButton(
        tooltip: 'Copy $name address',
        icon: const Icon(Icons.copy_rounded, size: 20),
        onPressed: () {
          Clipboard.setData(ClipboardData(text: '127.0.0.1:$port'));
          ScaffoldMessenger.of(
            context,
          ).showSnackBar(SnackBar(content: Text('Copied 127.0.0.1:$port')));
        },
      ),
    );
    return Card(
      child: Padding(
        padding: const EdgeInsets.fromLTRB(20, 16, 20, 8),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            const Text(
              'Proxy address',
              style: TextStyle(fontSize: 16, fontWeight: FontWeight.w600),
            ),
            const SizedBox(height: 4),
            Text(
              'Only apps set to this proxy use Aether. Wi-Fi: long-press your network > '
              'Modify > Proxy: Manual > host 127.0.0.1, port ${Aether.httpPort}.',
              style: TextStyle(
                color: _ink(Palette.secondaryText),
                fontSize: 13,
              ),
            ),
            row('HTTP', Aether.httpPort, 'Wi-Fi proxy, browsers'),
            row('SOCKS5', Aether.socksPort, 'Telegram and apps with SOCKS'),
          ],
        ),
      ),
    );
  }

  // Ping, success rate, average connect time and tries for the connected protocol; each value colored by meaning.
  // One card: Ping, and the live download/upload in VPN mode; this protocol's history on one quiet line.
  Widget _statCards() {
    final muted = _ink(Palette.secondaryText);
    final st = _connectedStat;
    final tested = _delay.isNotEmpty && _delay != 'not tested';
    Widget cell(String label, String value, Color color) => Expanded(
      child: Column(
        children: [
          Text(label, style: TextStyle(fontSize: 12, color: muted)),
          const SizedBox(height: 4),
          FittedBox(
            child: Text(
              value,
              style: TextStyle(
                fontSize: 18,
                fontWeight: FontWeight.w700,
                color: _ink(color),
              ),
            ),
          ),
        ],
      ),
    );
    final divider = VerticalDivider(
      width: 24,
      color: Theme.of(context).dividerColor,
    );
    return Card(
      key: const Key('connectedStats'),
      child: Padding(
        padding: const EdgeInsets.fromLTRB(16, 14, 16, 12),
        child: Column(
          children: [
            IntrinsicHeight(
              child: Row(
                children: [
                  cell(
                    'Ping',
                    tested ? _delay : '-',
                    tested ? _pingColor(_delay) : Palette.secondaryText,
                  ),
                  if (_vpn) ...[
                    divider,
                    cell('Download', _rate(_rxBps), Palette.connected),
                    divider,
                    cell('Upload', _rate(_txBps), Palette.accent),
                  ],
                ],
              ),
            ),
            if (st != null && st.tries > 0) ...[
              const SizedBox(height: 10),
              Text(
                '${st.ok * 100 ~/ st.tries}% success · '
                '${st.ok == 0 ? '-' : '${(st.avgMs / 1000).toStringAsFixed(1)}s'} avg · '
                '${st.ok}/${st.tries} tries',
                style: TextStyle(fontSize: 12, color: muted),
              ),
            ],
          ],
        ),
      ),
    );
  }

  Widget _connectedActions() {
    Widget action(Key key, IconData icon, String label, VoidCallback? onTap) =>
        Expanded(
          child: SizedBox(
            height: 44,
            child: FilledButton.tonalIcon(
              key: key,
              onPressed: onTap,
              style: FilledButton.styleFrom(
                padding: const EdgeInsets.symmetric(horizontal: 8),
                shape: RoundedRectangleBorder(
                  borderRadius: BorderRadius.circular(12),
                ),
              ),
              icon: Icon(icon, size: 18),
              label: FittedBox(child: Text(label, maxLines: 1)),
            ),
          ),
        );
    const gap = SizedBox(width: 8);
    return Row(
      children: [
        action(const Key('pingTest'), Icons.speed_rounded, 'Ping', _pingTest),
        if (_vpn) ...[
          gap,
          action(
            const Key('pauseVpn'),
            _paused ? Icons.play_arrow_rounded : Icons.pause_rounded,
            _paused ? 'Resume' : 'Pause',
            _togglePause,
          ),
        ],
        gap,
        action(
          const Key('newScan'),
          Icons.radar_rounded,
          'Rescan',
          _paused ? null : _newScan,
        ),
      ],
    );
  }

  // Startup and background options; kept in Settings so Home holds only the connection.
  List<Widget> _startupTiles() => [
    SwitchListTile(
      contentPadding: EdgeInsets.zero,
      secondary: Icon(Icons.bolt_outlined, color: _ink(Palette.accent)),
      title: const Text('Auto-Connect on Startup'),
      value: _autoConnect,
      onChanged: (v) {
        setState(() => _autoConnect = v);
        _saveSettings();
      },
    ),
    // Android, not the app, can block traffic while the VPN is down, so this opens its setting.
    ListTile(
      contentPadding: EdgeInsets.zero,
      leading: Icon(Icons.block_rounded, color: _ink(red)),
      title: const Text('Kill Switch'),
      subtitle: const Text(
        'Turn on "Always-on VPN" and "Block connections without VPN"',
      ),
      trailing: const Icon(Icons.open_in_new_rounded, size: 20),
      onTap: Aether.vpnSettings,
    ),
    ListTile(
      contentPadding: EdgeInsets.zero,
      leading: const Icon(Icons.battery_saver_rounded),
      title: const Text('Background running'),
      subtitle: const Text(
        'Step-by-step guide for your phone to keep the VPN running with the screen off',
      ),
      trailing: const Icon(Icons.chevron_right_rounded),
      onTap: () => Navigator.push(
        context,
        MaterialPageRoute(builder: (_) => const BatteryGuidePage()),
      ),
    ),
  ];

  // What the current connect is doing, step by step, so a slow route does not look stuck.
  Widget _stepsCard(bool busy) => Card(
    clipBehavior: Clip.antiAlias,
    child: Theme(
      data: Theme.of(context).copyWith(dividerColor: Colors.transparent),
      child: ExpansionTile(
        key: const Key('connectionSteps'),
        initiallyExpanded: true,
        tilePadding: const EdgeInsets.fromLTRB(20, 0, 12, 0),
        childrenPadding: const EdgeInsets.fromLTRB(20, 0, 12, 12),
        title: const Text(
          'Connection steps',
          style: TextStyle(fontSize: 16, fontWeight: FontWeight.w600),
        ),
        // Collapsed, the latest step still says what is happening.
        subtitle: Text(
          _steps.last.$1,
          maxLines: 1,
          overflow: TextOverflow.ellipsis,
          style: TextStyle(
            color: _ink(_steps.last.$2 ?? Palette.secondaryText),
          ),
        ),
        children: [
          for (final (i, (text, color)) in _steps.indexed)
            Padding(
              padding: const EdgeInsets.only(top: 8),
              child: Row(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  SizedBox.square(
                    dimension: 20,
                    child: _stepIcon(color, busy && i == _steps.length - 1),
                  ),
                  const SizedBox(width: 12),
                  Expanded(child: Text(text)),
                ],
              ),
            ),
          Align(
            alignment: Alignment.centerRight,
            child: TextButton.icon(
              onPressed: busy ? null : () => setState(_steps.clear),
              icon: const Icon(Icons.close_rounded, size: 18),
              label: const Text('Clear'),
            ),
          ),
        ],
      ),
    ),
  );

  // 1 at the start of each cycle, fading to 0 by its middle; t may be negative.
  static double _pulse(double t) {
    final p = t - t.floorToDouble();
    return p < 0.5 ? 1 - p * 2 : 0;
  }

  // Color is never the only signal: running, done and failed each have their own icon.
  Widget _stepIcon(Color? color, bool current) {
    if (color == null) {
      // Three dots pulsing one after another for the running step.
      return current
          ? _Loop(
              period: const Duration(milliseconds: 1200),
              builder: (t) => Row(
                mainAxisAlignment: MainAxisAlignment.spaceEvenly,
                children: [
                  for (var d = 0; d < 3; d++)
                    Opacity(
                      opacity: 0.3 + 0.7 * _pulse(t - d / 3),
                      child: SizedBox.square(
                        dimension: 5,
                        child: DecoratedBox(
                          decoration: BoxDecoration(
                            color: _ink(orange),
                            shape: BoxShape.circle,
                          ),
                        ),
                      ),
                    ),
                ],
              ),
            )
          : Icon(Icons.check_rounded, size: 20, color: _ink(seaGreen));
    }
    return color == red
        ? Icon(Icons.close_rounded, size: 20, color: _ink(red))
        : color == orange
        ? Icon(Icons.stop_rounded, size: 20, color: _ink(orange))
        : Icon(Icons.check_rounded, size: 20, color: _ink(seaGreen));
  }

  // The latest failure, in the core's own words: selectable and copyable for reporting.
  // A port conflict also offers the fix: a free port, or one typed by hand.
  Widget _errorCard(String error, bool busy) => Semantics(
    liveRegion: true,
    child: Container(
      padding: const EdgeInsets.fromLTRB(20, 8, 8, 8),
      decoration: BoxDecoration(
        color: _ink(red).withValues(alpha: 0.10),
        borderRadius: BorderRadius.circular(24),
        border: Border.all(color: _ink(red).withValues(alpha: 0.5)),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              Icon(Icons.error_outline_rounded, color: _ink(red)),
              const SizedBox(width: 12),
              Expanded(child: SelectableText(error)),
              IconButton(
                tooltip: 'Copy error',
                icon: const Icon(Icons.copy_rounded, size: 20),
                onPressed: () {
                  Clipboard.setData(ClipboardData(text: error));
                  ScaffoldMessenger.of(
                    context,
                  ).showSnackBar(const SnackBar(content: Text('Error copied')));
                },
              ),
              IconButton(
                tooltip: 'Dismiss error',
                icon: const Icon(Icons.close_rounded, size: 20),
                onPressed: () => setState(_clearError),
              ),
            ],
          ),
          if (_busyPort != null && !busy)
            Padding(
              padding: const EdgeInsets.fromLTRB(0, 4, 12, 8),
              child: Wrap(
                spacing: 8,
                runSpacing: 8,
                alignment: WrapAlignment.end,
                children: [
                  OutlinedButton(
                    onPressed: () => _enterPort(_busyPort!),
                    child: const Text('Enter port'),
                  ),
                  if (_freePort != null)
                    FilledButton(
                      onPressed: () => _usePort(_busyPort!, _freePort!),
                      child: Text('Use port $_freePort'),
                    ),
                ],
              ),
            ),
        ],
      ),
    ),
  );

  // ---------- Settings: everything technical lives here ----------

  // Saved only while valid; an invalid entry shows why and keeps the last good port.
  Widget _portField(
    String label,
    TextEditingController text,
    int Function() other,
    void Function(int) set,
    bool busy,
  ) => TextField(
    controller: text,
    enabled: !busy,
    keyboardType: TextInputType.number,
    decoration: InputDecoration(
      labelText: label,
      errorText: Aether.portError(text.text, other()),
    ),
    onChanged: (v) {
      if (Aether.portError(v, other()) == null) {
        set(int.parse(v));
        _saveSettings();
      }
      setState(() {});
    },
  );

  void _openActivity() {
    Navigator.push(
      context,
      MaterialPageRoute(
        builder: (_) => ListenableBuilder(
          listenable: _changes,
          builder: (context, _) => _activityPage(context),
        ),
      ),
    );
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (_scroll.hasClients) _scroll.jumpTo(_scroll.position.maxScrollExtent);
    });
  }

  Widget _activityPage(BuildContext context) => Scaffold(
    appBar: AppBar(
      title: const Text('Activity'),
      actions: [
        TextButton.icon(
          key: const Key('clearActivity'),
          onPressed: _lines.isEmpty
              ? null
              : () => setState(() {
                  _lines.clear();
                  _diagnosticLog.clear();
                }),
          icon: const Icon(Icons.delete_outline_rounded),
          label: const Text('Clear'),
        ),
      ],
    ),
    body: Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(16, 8, 16, 12),
          child: Text(
            'Clearing activity also clears the diagnostic log.',
            style: TextStyle(color: _ink(Palette.secondaryText)),
          ),
        ),
        Expanded(
          child: SelectionArea(
            child: ListView.builder(
              key: const Key('activityLog'),
              controller: _scroll,
              padding: const EdgeInsets.fromLTRB(16, 0, 16, 16),
              itemCount: _lines.isEmpty ? 1 : _lines.length,
              itemBuilder: (_, i) => Padding(
                padding: const EdgeInsets.only(bottom: 4),
                child: Text(
                  _lines.isEmpty ? 'Waiting for logs...' : _lines[i].$1,
                  style: TextStyle(
                    color: _ink(
                      (_lines.isEmpty ? null : _lines[i].$2) ??
                          Palette.secondaryText,
                    ),
                    fontFamily: 'monospace',
                    fontSize: 12,
                    height: 1.45,
                  ),
                ),
              ),
            ),
          ),
        ),
      ],
    ),
  );

  Widget _settingsPage(BuildContext context, {_Setting? section}) {
    final theme = Theme.of(context);
    final colors = theme.colorScheme;
    Widget category(_Setting item, String summary) => ListTile(
      leading: Icon(item.icon, color: colors.primary),
      title: Text(item.title),
      subtitle: Text(summary),
      trailing: const Icon(Icons.chevron_right_rounded, size: 20),
      onTap: () => Navigator.push(
        context,
        MaterialPageRoute(
          builder: (_) => ListenableBuilder(
            listenable: _changes,
            builder: (context, _) => _settingsPage(context, section: item),
          ),
        ),
      ),
    );

    Widget group(String label, List<Widget> rows) => Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Padding(
          padding: const EdgeInsets.fromLTRB(12, 12, 12, 6),
          child: Semantics(
            header: true,
            child: Text(
              label,
              style: theme.textTheme.labelLarge?.copyWith(
                color: colors.primary,
              ),
            ),
          ),
        ),
        Card(
          margin: EdgeInsets.zero,
          clipBehavior: Clip.antiAlias,
          child: Column(children: rows),
        ),
      ],
    );

    final split = switch (_splitMode) {
      'include' => 'VPN only for ${_splitApps.length} selected',
      'exclude' => '${_splitApps.length} bypass VPN',
      _ => 'All apps',
    };
    return Scaffold(
      appBar: AppBar(
        title: Text(section?.title ?? 'Settings'),
        actions: [
          if (_showActivity)
            TextButton.icon(
              key: const Key('openActivity'),
              onPressed: _openActivity,
              icon: const Icon(Icons.receipt_long_outlined),
              label: const Text('Activity'),
            ),
        ],
      ),
      body: SafeArea(
        child: Center(
          child: ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 640),
            child: ListTileTheme.merge(
              minLeadingWidth: 24,
              horizontalTitleGap: 12,
              contentPadding: section == null
                  ? const EdgeInsets.symmetric(horizontal: 12)
                  : EdgeInsets.zero,
              titleTextStyle: theme.textTheme.titleSmall,
              subtitleTextStyle: theme.textTheme.bodySmall?.copyWith(
                color: colors.onSurfaceVariant,
              ),
              child: ListView(
                padding: const EdgeInsets.fromLTRB(16, 8, 16, 24),
                children: section != null
                    ? _settingsControls(context, section)
                    : [
                        Padding(
                          padding: const EdgeInsets.fromLTRB(12, 4, 12, 4),
                          child: Text(
                            'Connection changes apply after reconnecting.',
                            style: theme.textTheme.bodySmall?.copyWith(
                              color: colors.onSurfaceVariant,
                            ),
                          ),
                        ),
                        group('VPN & connection', [
                          category(
                            _Setting.servers,
                            'Psiphon country · MASQUE names',
                          ),
                          category(
                            _Setting.connection,
                            '${_vpn ? 'VPN' : 'Proxy only'} · ${_scan == 'turbo' ? 'Fast' : 'Balanced'} search',
                          ),
                          category(
                            _Setting.startup,
                            'Auto-connect · Kill switch · Battery',
                          ),
                          category(
                            _Setting.sharing,
                            '$split · LAN sharing ${Aether.shareLan ? 'on' : 'off'}',
                          ),
                        ]),
                        group('Tools', [
                          category(
                            _Setting.advanced,
                            'Core settings · Updates',
                          ),
                          category(_Setting.data, 'Cache · WARP identity'),
                          category(
                            _Setting.diagnostics,
                            'Copy or save a redacted report',
                          ),
                        ]),
                        if (widget.onThemeChanged case final onThemeChanged?)
                          group('Appearance', [
                            SwitchListTile(
                              secondary: const Icon(
                                Icons.brightness_6_outlined,
                              ),
                              title: const Text('Theme'),
                              subtitle: Text(
                                widget.darkTheme ? 'Dark' : 'Light',
                              ),
                              value: widget.darkTheme,
                              onChanged: (dark) {
                                try {
                                  _saveSettings(darkTheme: dark);
                                } on FileSystemException {
                                  ScaffoldMessenger.of(context).showSnackBar(
                                    const SnackBar(
                                      content: Text('Could not save theme.'),
                                    ),
                                  );
                                  return;
                                }
                                onThemeChanged(dark);
                              },
                            ),
                          ]),
                      ],
              ),
            ),
          ),
        ),
      ),
    );
  }

  List<Widget> _settingsControls(BuildContext context, _Setting section) {
    final busy = _ct != null;
    return [
      if (section == _Setting.servers) ...[
        const SizedBox(height: 8),
        DropdownButtonFormField<String>(
          key: ValueKey('psiphon-country-${_coreOptions.psiphonRegion}'),
          initialValue: _coreOptions.psiphonRegion,
          isExpanded: true,
          decoration: const InputDecoration(
            labelText: 'Psiphon server country',
            border: OutlineInputBorder(),
          ),
          items: [
            for (final country in psiphonCountries)
              DropdownMenuItem(value: country.code, child: Text(country.label)),
          ],
          onChanged: (value) {
            if (value == null) return;
            try {
              final saved = CoreOptions.savePsiphonRegion(Aether.dir, value);
              setState(() => _coreOptions = saved);
              ScaffoldMessenger.of(context).showSnackBar(
                const SnackBar(
                  content: Text('Country saved. Reconnect to apply changes.'),
                ),
              );
            } catch (_) {
              setState(() {});
              ScaffoldMessenger.of(context).showSnackBar(
                const SnackBar(
                  content: Text('Could not save country. Please try again.'),
                ),
              );
            }
          },
        ),
        const SizedBox(height: 12),
        const Text(
          'Psiphon only; reconnect to apply. In Psiphon + WARP this selects the carrier, not the final WARP exit. '
          'Availability is not guaranteed. Core settings can override this choice.',
        ),
        if (_coreOptions.hasPsiphonRegionOverride)
          const Text('An advanced Psiphon region override is active.'),
        const SizedBox(height: 16),
        TextField(
          key: const Key('masqueSniField'),
          controller: _masqueSniText,
          enabled: !busy,
          autocorrect: false,
          enableSuggestions: false,
          keyboardType: TextInputType.multiline,
          minLines: 1,
          maxLines: 4,
          decoration: InputDecoration(
            labelText: 'MASQUE server names (SNI)',
            helperText:
                'One or more domains, separated by commas, spaces, or new lines. Blank = automatic.',
            helperMaxLines: 3,
            errorText: _masqueSniError,
            errorMaxLines: 3,
            suffixIcon: PopupMenuButton<String>(
              tooltip: 'Suggested MASQUE server names',
              icon: const Icon(Icons.arrow_drop_down_rounded),
              enabled: !busy,
              itemBuilder: (_) => [
                for (final name
                    in _sniSuggestions ?? CoreOptions.masqueSniSuggestions)
                  PopupMenuItem(value: name, child: Text(name)),
              ],
              onSelected: (name) {
                final current = _masqueSniText.text;
                try {
                  final names = CoreOptions.normalizeMasqueSni(
                    '$current,$name',
                  );
                  _masqueSniText.text = names;
                  _saveMasqueSni(names);
                } on FormatException catch (e) {
                  setState(() => _masqueSniError = e.message);
                }
              },
            ),
          ),
          onChanged: _saveMasqueSni,
        ),
        if (_coreOptions.hasMasqueSniOverride)
          const Text('An advanced MASQUE SNI override is active.'),
        SwitchListTile(
          key: const Key('autoMasqueSniSwitch'),
          contentPadding: EdgeInsets.zero,
          title: const Text('Automatic SNI'),
          subtitle: const Text(
            'Auto tries up to five random names together per MASQUE protocol, then retries with a second batch (up to 30s each). Manual mode uses one batch.',
          ),
          value: _coreOptions.autoMasqueSni,
          onChanged: busy ? null : _setAutoMasqueSni,
        ),
      ],
      if (section == _Setting.connection) ...[
        const SizedBox(height: 8),
        DropdownButtonFormField<String>(
          key: const Key('operatorField'),
          initialValue: _operators.any((o) => o.id == _operatorId)
              ? _operatorId
              : '',
          isExpanded: true,
          decoration: InputDecoration(
            labelText: 'Internet provider on Wi-Fi',
            helperText: busy
                ? 'Disconnect to change.'
                : 'Optional: makes the first connect on a new Wi-Fi faster. On mobile data the SIM decides.',
            helperMaxLines: 3,
            border: const OutlineInputBorder(),
          ),
          items: [
            const DropdownMenuItem(
              value: '',
              child: Text('Auto (learns after first connect)'),
            ),
            for (final o in _operators)
              DropdownMenuItem(value: o.id, child: Text(o.name)),
          ],
          onChanged: busy
              ? null
              : (value) {
                  setState(() => _operatorId = value ?? '');
                  _saveSettings();
                },
        ),
        ListTile(
          leading: const Icon(Icons.low_priority_rounded),
          title: const Text('Auto order'),
          subtitle: Text(
            Aether.autoOrder(
              _connectMs,
              _order,
            ).take(3).map((p) => p.name).join(' > '),
            overflow: TextOverflow.ellipsis,
          ),
          enabled: !busy,
          onTap: _showAutoOrder,
        ),
        ListTile(
          key: const Key('resetOrderConnect'),
          leading: const Icon(Icons.restart_alt_rounded),
          title: const Text('Reset order and connect'),
          subtitle: const Text('Forget learned speeds, then connect with Auto'),
          enabled: !busy,
          onTap: () {
            Navigator.of(context).popUntil((route) => route.isFirst);
            _resetOrderAndConnect();
          },
        ),
        const SizedBox(height: 16),
        const Text('Server search'),
        const SizedBox(height: 8),
        SegmentedButton<String>(
          segments: const [
            ButtonSegment(
              value: 'turbo',
              label: Text('Fast'),
              tooltip: 'First server that answers',
            ),
            ButtonSegment(
              value: 'balanced',
              label: Text('Balanced'),
              tooltip: 'Tries a few servers, keeps the fastest',
            ),
          ],
          selected: {_scan},
          onSelectionChanged: busy
              ? null
              : (v) {
                  setState(() => _scan = v.first);
                  _saveSettings();
                },
        ),
        const SizedBox(height: 16),
        // Typed URLs are saved once valid; the menu offers well-known ones.
        TextField(
          controller: _testUrlText,
          enabled: !busy,
          keyboardType: TextInputType.url,
          decoration: InputDecoration(
            labelText: 'Delay test URL',
            helperText: 'Used when Real delay test is on',
            errorText: Aether.testUrlError(_testUrlText.text),
            suffixIcon: PopupMenuButton<String>(
              tooltip: 'Suggested URLs',
              icon: const Icon(Icons.arrow_drop_down_rounded),
              itemBuilder: (_) => [
                for (final u in Aether.testUrlSuggestions)
                  PopupMenuItem(value: u, child: Text(u)),
              ],
              enabled: !busy,
              onSelected: (u) {
                _testUrlText.text = Aether.testUrl = u;
                _saveSettings();
                setState(() {});
              },
            ),
          ),
          onChanged: (v) {
            if (Aether.testUrlError(v) == null) {
              Aether.testUrl = v.trim();
              _saveSettings();
            }
            setState(() {});
          },
        ),
        const SizedBox(height: 16),
        const Text('Mode'),
        const SizedBox(height: 8),
        SegmentedButton<bool>(
          segments: const [
            ButtonSegment(
              value: true,
              label: Text('VPN (all apps)'),
              tooltip: 'Full-device tunnel: every app goes through aether',
            ),
            ButtonSegment(
              value: false,
              label: Text('Proxy only'),
              tooltip: 'No VPN: only apps set to the local proxy use aether',
            ),
          ],
          selected: {_vpn},
          onSelectionChanged: busy
              ? null
              : (v) {
                  setState(() => _vpn = v.first);
                  _saveSettings();
                },
        ),
        if (!_vpn) ...[
          const SizedBox(height: 16),
          Row(
            children: [
              Expanded(
                child: _portField(
                  'HTTP port',
                  _httpPortText,
                  () => Aether.socksPort,
                  (p) => Aether.httpPort = p,
                  busy,
                ),
              ),
              const SizedBox(width: 16),
              Expanded(
                child: _portField(
                  'SOCKS5 port',
                  _socksPortText,
                  () => Aether.httpPort,
                  (p) => Aether.socksPort = p,
                  busy,
                ),
              ),
            ],
          ),
        ],
      ],
      if (section == _Setting.startup) ..._startupTiles(),
      if (section == _Setting.sharing) ...[
        const Text('Split tunneling (VPN mode)'),
        const SizedBox(height: 8),
        SegmentedButton<String>(
          segments: const [
            ButtonSegment(value: 'off', label: Text('All apps')),
            ButtonSegment(value: 'include', label: Text('Only selected')),
            ButtonSegment(value: 'exclude', label: Text('Bypass selected')),
          ],
          selected: {_splitMode},
          onSelectionChanged: busy
              ? null
              : (v) {
                  setState(() => _splitMode = v.first);
                  _saveSettings();
                },
        ),
        ListTile(
          key: const Key('chooseApps'),
          contentPadding: EdgeInsets.zero,
          leading: const Icon(Icons.apps_rounded),
          title: const Text('Choose apps'),
          subtitle: Text('${_splitApps.length} selected'),
          enabled: !busy && _splitMode != 'off',
          onTap: _pickApps,
        ),
        SwitchListTile(
          key: const Key('directIran'),
          contentPadding: EdgeInsets.zero,
          secondary: const Icon(Icons.account_balance_rounded),
          title: const Text('Iranian sites direct'),
          subtitle: const Text(
            '.ir sites, banks and Iranian apps skip the tunnel. Applies from the next connection.',
          ),
          value: Aether.directIran,
          onChanged: busy
              ? null
              : (v) {
                  setState(() => Aether.directIran = v);
                  _saveSettings();
                },
        ),
        const Divider(),
        SwitchListTile(
          key: const Key('shareLan'),
          contentPadding: EdgeInsets.zero,
          secondary: const Icon(Icons.wifi_tethering_rounded),
          title: const Text('Share proxy on local network'),
          subtitle: const Text(
            'No password: anyone on the same Wi-Fi or hotspot can use this proxy.',
          ),
          value: Aether.shareLan,
          onChanged: busy
              ? null
              : (v) {
                  setState(() {
                    Aether.shareLan = v;
                    _lanAddresses = Aether.lanAddresses();
                  });
                  _saveSettings();
                },
        ),
        if (Aether.shareLan)
          FutureBuilder<List<String>>(
            future: _lanAddresses,
            builder: (_, s) => Text(
              (s.data ?? const []).isEmpty
                  ? 'No local network address found.'
                  : [
                      for (final ip in s.data!)
                        'SOCKS5 $ip:${Aether.socksPort}  ·  HTTP $ip:${Aether.httpPort}',
                    ].join('\n'),
            ),
          ),
      ],
      if (section == _Setting.advanced) ...[
        ListTile(
          leading: const Icon(Icons.tune_rounded),
          title: const Text('Core settings'),
          enabled: !busy,
          onTap: _showCoreSettings,
        ),
        ListTile(
          leading: const Icon(Icons.keyboard_outlined),
          title: const Text('Core input'),
          subtitle: const Text('Send a sign-in code the core asks for'),
          enabled: busy,
          onTap: _sendCoreInput,
        ),
        ListTile(
          leading: const Icon(Icons.info_outline_rounded),
          title: const Text('Proxy info'),
          onTap: () {
            _showProxyInfo();
            _openActivity();
          },
        ),
        ListTile(
          leading: const Icon(Icons.system_update_outlined),
          title: const Text('Check for updates'),
          onTap: _checkUpdates,
        ),
        SwitchListTile(
          contentPadding: EdgeInsets.zero,
          secondary: const Icon(Icons.receipt_long_outlined),
          title: const Text('Show activity log'),
          subtitle: const Text(
            'Show the shortcut in Settings. Diagnostics still keep recent entries.',
          ),
          value: _showActivity,
          onChanged: (value) {
            setState(() => _showActivity = value);
            _saveSettings();
          },
        ),
      ],
      if (section == _Setting.data) ...[
        ListTile(
          key: const Key('clearCache'),
          contentPadding: EdgeInsets.zero,
          leading: const Icon(Icons.cleaning_services_outlined),
          title: const Text('Clear cache'),
          subtitle: const Text(
            'Forget saved gateways and the Tor/Psiphon caches. Accounts stay.',
          ),
          enabled: !busy,
          onTap: _clearCache,
        ),
        ListTile(
          key: const Key('resetIdentity'),
          contentPadding: EdgeInsets.zero,
          leading: Icon(Icons.key_off_outlined, color: _ink(red)),
          title: const Text('Reset WARP identity'),
          subtitle: const Text(
            'Delete the WARP accounts; a new one is registered on the next connect.',
          ),
          enabled: !busy,
          onTap: _resetIdentity,
        ),
      ],
      if (section == _Setting.diagnostics) ...[
        Text(
          'Reports stay on this device unless you copy them. Credentials and common tokens are redacted, and only recent activity is retained.',
          style: TextStyle(color: _ink(Palette.secondaryText)),
        ),
        const SizedBox(height: 8),
        Wrap(
          spacing: 8,
          runSpacing: 8,
          children: [
            OutlinedButton.icon(
              key: const Key('copyDiagnostics'),
              onPressed: _copyDiagnosticReport,
              icon: const Icon(Icons.copy_rounded),
              label: const Text('Copy report'),
            ),
            OutlinedButton.icon(
              key: const Key('saveDiagnostics'),
              onPressed: _saveDiagnosticReport,
              icon: const Icon(Icons.save_alt_rounded),
              label: const Text('Save locally'),
            ),
          ],
        ),
      ],
    ];
  }
}

enum _Setting {
  servers('Server preferences', Icons.dns_outlined),
  connection('Connection', Icons.route_outlined),
  startup('Startup & background', Icons.bolt_outlined),
  sharing('Apps & sharing', Icons.apps_rounded),
  advanced('Advanced', Icons.tune_rounded),
  data('Data', Icons.storage_outlined),
  diagnostics('Diagnostics', Icons.fact_check_outlined);

  const _Setting(this.title, this.icon);
  final String title;
  final IconData icon;
}

// Rebuilds with t running 0..1 again and again; holds still at 0 when the system asks for reduced motion.
class _Loop extends StatefulWidget {
  const _Loop({required this.period, required this.builder});
  final Duration period;
  final Widget Function(double t) builder;

  @override
  State<_Loop> createState() => _LoopState();
}

class _LoopState extends State<_Loop> with SingleTickerProviderStateMixin {
  late final _c = AnimationController(vsync: this, duration: widget.period);

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    MediaQuery.disableAnimationsOf(context) ? _c.stop() : _c.repeat();
  }

  @override
  void dispose() {
    _c.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => AnimatedBuilder(
    animation: _c,
    builder: (_, _) => widget.builder(_c.value),
  );
}
